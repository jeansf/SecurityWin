using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer; // o WPF também tem um MediaPlayer

namespace SecurityWin
{
    /// <summary>
    /// Instância única do LibVLC. Os diálogos do VLC (login, erro) não aparecem para o usuário:
    /// viram eventos que cada <see cref="CameraPlayer"/> associa à sua câmera pelo endereço.
    /// </summary>
    internal static class VideoEngine
    {
        static LibVLC? _vlc;
        static bool _tried;

        public static string? InitError { get; private set; }

        /// <summary>Se definido antes do primeiro uso, grava o log completo do VLC nesse arquivo (modo --autoteste).</summary>
        public static string? DebugLogFile { get; set; }

        /// <summary>Texto de um diálogo de login (senha recusada) ou de erro do VLC. Chega em outra thread.</summary>
        public static event Action<bool, string>? DialogRaised;

        public static LibVLC? Instance
        {
            get
            {
                if (_tried) return _vlc;
                _tried = true;
                try
                {
                    // O pacote VideoLAN.LibVLC.Windows coloca as DLLs em libvlc\win-x64 ao lado do exe
                    // (no arquivo único, na pasta de extração, que é o AppContext.BaseDirectory).
                    string dir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
                    if (File.Exists(Path.Combine(dir, "libvlc.dll"))) Core.Initialize(dir);
                    else Core.Initialize();

                    _vlc = new LibVLC(enableDebugLogs: DebugLogFile != null,
                        "--no-osd", "--no-video-title-show", "--no-snapshot-preview", "--no-stats",
                        "--no-sub-autodetect-file", "--no-lua", "--no-metadata-network-access");
                    _vlc.SetDialogHandlers(
                        (title, text) => { DialogRaised?.Invoke(false, (title ?? "") + " " + (text ?? "")); return Task.CompletedTask; },
                        (dialog, title, text, defaultUser, askStore, token) =>
                        {
                            DialogRaised?.Invoke(true, (title ?? "") + " " + (text ?? ""));
                            dialog.Dismiss();
                            return Task.CompletedTask;
                        },
                        (dialog, title, text, type, cancelText, firstAction, secondAction, token) =>
                        {
                            dialog.Dismiss();
                            return Task.CompletedTask;
                        },
                        (dialog, title, text, indeterminate, position, cancelText, token) => Task.CompletedTask,
                        (dialog, position, text) => Task.CompletedTask);
                    Log.Info("LibVLC " + _vlc.Version);
                    string? file = DebugLogFile; // só no --autoteste: o log do VLC pode conter o endereço com a senha
                    var gate = new object();
                    _vlc.Log += (_, e) =>
                    {
                        if (file != null)
                        {
                            try { lock (gate) File.AppendAllText(file, $"{e.Level} {e.Module}: {e.Message}{Environment.NewLine}"); }
                            catch { /* ignore */ }
                        }
                        WatchAuthFailure(e.Module, e.Message);
                    };
                }
                catch (Exception ex)
                {
                    InitError = ex.Message;
                    Log.Error(ex);
                    _vlc = null;
                }
                return _vlc;
            }
        }

        [ThreadStatic] static DateTime _authFailedAt;

        /// <summary>
        /// Com usuário e senha já informados, o VLC não abre diálogo de login quando a câmera recusa: só registra
        /// "authentication failed" e, na mesma thread, "Failed to connect with rtsp://host:porta/...".
        /// Junta as duas mensagens e avisa como se fosse o diálogo (o host identifica a câmera).
        /// </summary>
        static void WatchAuthFailure(string? module, string? message)
        {
            if (module != "live555" || message == null) return;
            if (message.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
                _authFailedAt = DateTime.UtcNow;
            else if (message.StartsWith("Failed to connect with", StringComparison.OrdinalIgnoreCase)
                     && (DateTime.UtcNow - _authFailedAt).TotalSeconds < 5)
            {
                _authFailedAt = default;
                DialogRaised?.Invoke(true, message);
            }
        }

        public static void Shutdown()
        {
            try { _vlc?.Dispose(); } catch { /* fechando */ }
            _vlc = null;
        }
    }

    internal enum CameraState { Idle, Connecting, Live, Retrying, AuthFailed }

    /// <summary>
    /// Toca um fluxo e entrega os quadros num <see cref="WriteableBitmap"/> (<see cref="Frame"/>), sem janela nativa:
    /// assim o vídeo convive com cantos arredondados, sobreposições e janelas transparentes do WPF.
    /// Reconecta sozinho (3 s, 6 s, 12 s… até 30 s). Use só na thread da interface.
    /// </summary>
    internal sealed class CameraPlayer : INotifyPropertyChanged, IDisposable
    {
        const int WatchdogSeconds = 20;

        readonly Dispatcher _ui;
        MediaPlayer? _mp;
        FrameSink? _sink;
        StreamAddress? _addr;
        Func<StreamAddress>? _resolver; // resolve o endereço a cada tentativa (P2P: pode subir túnel e demorar)
        bool _audio;
        uint _maxWidth = 1280;
        int _session;
        int _failures;
        bool _disposed;
        DateTime _connectingSince;
        readonly DispatcherTimer _retryTimer;
        readonly DispatcherTimer _watchdog;
        WriteableBitmap? _bitmap;
        CameraState _state = CameraState.Idle;
        string _statusText = "Parado";
        bool _muted = true;

        public event PropertyChangedEventHandler? PropertyChanged;
        /// <summary>Mudou o estado (Live, Retrying…).</summary>
        public event Action? StateChanged;

        public CameraPlayer(Dispatcher ui)
        {
            _ui = ui;
            _retryTimer = new DispatcherTimer(DispatcherPriority.Background, ui);
            _retryTimer.Tick += (_, _) => { _retryTimer.Stop(); Restart(); };
            _watchdog = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(2) };
            _watchdog.Tick += (_, _) => CheckWatchdog();
            VideoEngine.DialogRaised += OnDialog;
        }

        public ImageSource? Frame => _bitmap;
        public CameraState State => _state;
        public bool IsLive => _state == CameraState.Live;
        public bool HasFrame => _bitmap != null;
        public string StatusText => _statusText;
        /// <summary>Quadros mostrados desde o último Start (modo --autoteste).</summary>
        public int FramesShown { get; private set; }
        public string Resolution => _bitmap == null ? "" : $"{_bitmap.PixelWidth}×{_bitmap.PixelHeight}";
        public bool IsRunning => _resolver != null;

        public bool Muted
        {
            get => _muted;
            set
            {
                if (_muted == value) return;
                _muted = value;
                var mp = _mp;
                if (mp != null) Task.Run(() => { try { mp.Mute = value; } catch { /* ignore */ } });
                Notify(nameof(Muted));
            }
        }

        /// <summary>Começa a tocar. maxWidth limita a resolução entregue (o VLC reduz antes de copiar).</summary>
        public void Start(StreamAddress address, bool audio, uint maxWidth)
            => Start(() => address, audio, maxWidth);

        /// <summary>
        /// Começa a tocar resolvendo o endereço a cada tentativa. O resolvedor roda fora da thread da
        /// interface, então pode bloquear (ex.: P2P subindo o túnel) sem travar a janela.
        /// </summary>
        public void Start(Func<StreamAddress> resolver, bool audio, uint maxWidth)
        {
            if (_disposed) return;
            _resolver = resolver;
            _audio = audio;
            _maxWidth = Math.Max(160, maxWidth);
            _failures = 0;
            Restart();
        }

        /// <summary>Para e solta a imagem.</summary>
        public void Stop()
        {
            _resolver = null;
            _addr = null;
            _retryTimer.Stop();
            _watchdog.Stop();
            _session++;
            ReleasePlayer();
            _bitmap = null;
            SetState(CameraState.Idle, "Parado");
            Notify(nameof(Frame)); Notify(nameof(HasFrame)); Notify(nameof(Resolution));
        }

        /// <summary>Reconecta agora (menu "Reconectar").</summary>
        public void Reconnect()
        {
            if (_resolver == null) return;
            _failures = 0;
            Restart();
        }

        void Restart()
        {
            _retryTimer.Stop();
            var resolver = _resolver;
            var vlc = VideoEngine.Instance;
            if (resolver == null || _disposed) return;
            if (vlc == null)
            {
                SetState(CameraState.Retrying, "Não foi possível carregar o player de vídeo");
                return;
            }

            ReleasePlayer();
            int session = ++_session;
            FramesShown = 0;
            SetState(CameraState.Connecting, "Conectando…");
            _connectingSince = DateTime.Now;
            _watchdog.Start();

            // Resolve o endereço fora da thread da interface (P2P pode subir o túnel e demorar).
            Task.Run(() =>
            {
                StreamAddress addr;
                try { addr = resolver(); }
                catch (Exception ex) { Log.Error(ex); addr = new StreamAddress("", "", "", "", "", null, "Erro ao preparar a conexão"); }
                _ui.BeginInvoke(() =>
                {
                    if (session != _session || _disposed) return;
                    _addr = addr;
                    if (!string.IsNullOrEmpty(addr.Unavailable)) { ScheduleRetryFixed(addr.Unavailable!); return; }
                    BuildAndPlay(session, vlc, addr);
                });
            });
        }

        /// <summary>Monta o player e começa a tocar (na thread da interface, com o endereço já resolvido).</summary>
        void BuildAndPlay(int session, LibVLC vlc, StreamAddress addr)
        {
            var sink = new FrameSink(_maxWidth);
            sink.FrameReady += () => OnFrameReady(session, sink);
            var media = new Media(vlc, addr.Mrl, FromType.FromLocation);
            // Buffer de rede. O live555 (RTSP) usa live-caching; network-caching é o geral.
            media.AddOption(":network-caching=" + App.Settings.BufferMs);
            media.AddOption(":live-caching=" + App.Settings.BufferMs);
            // Ao vivo com baixa latência: o VLC, por padrão, adia a exibição em até clock-jitter=5000 ms
            // (os ~5 s de atraso). Zerar o jitter e o sincronismo de relógio deixa a imagem perto do tempo real.
            media.AddOption(":clock-jitter=0");
            media.AddOption(":clock-synchro=0");
            if (App.Settings.Transport == "tcp") media.AddOption(":rtsp-tcp");
            if (addr.User.Length > 0)
            {
                media.AddOption(":rtsp-user=" + addr.User);
                media.AddOption(":rtsp-pwd=" + addr.Password);
            }
            // Nunca usar ":no-audio": gravadores Intelbras/Dahua só mandam vídeo pelo RTSP se a faixa de áudio
            // também for configurada (com ":no-audio" a sessão abre, mas não chega nenhum dado). Sem som = saída muda.
            if (addr.Options != null) foreach (var o in addr.Options) media.AddOption(o);

            var mp = new MediaPlayer(media) { EnableHardwareDecoding = true };
            if (!_audio) mp.SetAudioOutput("adummy");
            mp.SetVideoFormatCallbacks(sink.Format, sink.Cleanup);
            mp.SetVideoCallbacks(sink.Lock, null, sink.Display);
            mp.EncounteredError += (_, _) => _ui.BeginInvoke(() => OnFailure(session, "Sem conexão"));
            mp.EndReached += (_, _) => _ui.BeginInvoke(() => OnFailure(session, "A transmissão terminou"));
            // o VLC ignora o "mudo" antes de a saída de áudio existir: reaplica quando começa a tocar
            // (fora da thread do evento, senão trava o VLC)
            mp.Playing += (_, _) => Task.Run(() => { try { mp.Mute = _muted; } catch { /* já liberado */ } });
            _mp = mp;
            _sink = sink;
            bool mute = _muted;
            Task.Run(() =>
            {
                try
                {
                    mp.Mute = mute;
                    mp.Play();
                }
                catch (Exception ex) { Log.Error(ex); }
                finally { media.Dispose(); }
            });
        }

        /// <summary>Para e libera o player atual fora da thread da interface (Stop pode demorar e travaria a janela).</summary>
        void ReleasePlayer()
        {
            var mp = _mp;
            var sink = _sink;
            _mp = null;
            _sink = null;
            sink?.Close();
            if (mp == null) return;
            Task.Run(() =>
            {
                try { mp.Stop(); } catch (Exception ex) { Log.Error(ex); }
                try { mp.Dispose(); } catch (Exception ex) { Log.Error(ex); }
                sink?.Free();
            });
        }

        void OnFrameReady(int session, FrameSink sink)
        {
            _ui.BeginInvoke(DispatcherPriority.Render, () =>
            {
                sink.FramePending = 0;
                if (session != _session || _disposed) return;
                int copied = sink.CopyTo(ref _bitmap);
                if (copied < 0) return;
                FramesShown++;
                if (copied > 0) { Notify(nameof(Frame)); Notify(nameof(HasFrame)); Notify(nameof(Resolution)); }
                if (_state != CameraState.Live)
                {
                    _failures = 0;
                    SetState(CameraState.Live, "Ao vivo");
                }
            });
        }

        void OnFailure(int session, string reason)
        {
            if (session != _session || _addr == null || _disposed) return;
            if (_state == CameraState.AuthFailed) { ScheduleRetry(null); return; }
            ScheduleRetry(reason);
        }

        void ScheduleRetry(string? reason)
        {
            ReleasePlayer();
            _session++;
            _watchdog.Stop();
            _failures++;
            int seconds = Math.Min(30, 3 * (1 << Math.Min(_failures - 1, 4)));
            if (_state == CameraState.AuthFailed) seconds = 30;
            if (reason != null) SetState(CameraState.Retrying, $"{reason} · tentando de novo em {seconds} s");
            _retryTimer.Interval = TimeSpan.FromSeconds(seconds);
            _retryTimer.Start();
        }

        /// <summary>Indisponível por enquanto (ex.: P2P sem conseguir o túnel): tenta de novo rápido e fixo.</summary>
        void ScheduleRetryFixed(string reason)
        {
            ReleasePlayer();
            _watchdog.Stop();
            SetState(CameraState.Retrying, reason);
            _retryTimer.Interval = TimeSpan.FromSeconds(5);
            _retryTimer.Start();
        }

        void CheckWatchdog()
        {
            if (_resolver == null) { _watchdog.Stop(); return; }
            if (_state == CameraState.Connecting && (DateTime.Now - _connectingSince).TotalSeconds > WatchdogSeconds)
                ScheduleRetry("Sem resposta");
            else if (_state == CameraState.Live && _sink != null && (DateTime.Now - _sink.LastFrameAt).TotalSeconds > WatchdogSeconds)
                ScheduleRetry("Imagem parou");
        }

        void OnDialog(bool login, string text)
        {
            _ui.BeginInvoke(() =>
            {
                var addr = _addr;
                if (addr == null || _disposed || _state == CameraState.Live) return;
                if (addr.Host.Length == 0 || text.IndexOf(addr.Host, StringComparison.OrdinalIgnoreCase) < 0) return;
                if (login)
                {
                    SetState(CameraState.AuthFailed, "Usuário ou senha recusados pela câmera");
                    ScheduleRetry(null);
                }
            });
        }

        void SetState(CameraState state, string text)
        {
            bool changed = _state != state;
            _state = state;
            if (_statusText != text) { _statusText = text; Notify(nameof(StatusText)); }
            if (changed)
            {
                Notify(nameof(State)); Notify(nameof(IsLive));
                StateChanged?.Invoke();
            }
        }

        /// <summary>Quadro atual em PNG (ou false se ainda não há imagem).</summary>
        public bool SavePng(string file)
        {
            if (_bitmap == null) return false;
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(_bitmap.Clone()));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var fs = File.Create(file);
            enc.Save(fs);
            return true;
        }

        /// <summary>Imagem fixa no lugar do vídeo (só para os prints da documentação).</summary>
        internal void ShowStill(BitmapSource image)
        {
            _bitmap = new WriteableBitmap(new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0));
            Notify(nameof(Frame)); Notify(nameof(HasFrame)); Notify(nameof(Resolution));
            SetState(CameraState.Live, "Ao vivo");
        }

        internal void ShowStatus(CameraState state, string text) => SetState(state, text);

        void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
            VideoEngine.DialogRaised -= OnDialog;
        }

        /// <summary>
        /// Recebe os quadros do VLC (threads do VLC) num buffer e copia para um segundo buffer na exibição;
        /// a interface copia desse segundo buffer para o bitmap. Os delegates ficam em campos para o GC não coletá-los.
        /// </summary>
        sealed class FrameSink
        {
            readonly object _gate = new();
            readonly uint _maxWidth;
            IntPtr _decode, _front;
            int _w, _h, _pitch, _size;
            bool _hasNew, _closed, _sizeChanged;

            public readonly MediaPlayer.LibVLCVideoFormatCb Format;
            public readonly MediaPlayer.LibVLCVideoCleanupCb Cleanup;
            public readonly MediaPlayer.LibVLCVideoLockCb Lock;
            public readonly MediaPlayer.LibVLCVideoDisplayCb Display;

            public event Action? FrameReady;
            public int FramePending;
            public DateTime LastFrameAt { get; private set; } = DateTime.Now;

            public FrameSink(uint maxWidth)
            {
                _maxWidth = maxWidth;
                Format = OnFormat;
                Cleanup = OnCleanup;
                Lock = OnLock;
                Display = OnDisplay;
            }

            uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
            {
                // RV32 = BGRX de 32 bits (PixelFormats.Bgr32 no WPF)
                Marshal.Copy(new byte[] { (byte)'R', (byte)'V', (byte)'3', (byte)'2' }, 0, chroma, 4);
                uint w = width, h = height;
                if (w == 0 || h == 0) return 0;
                if (w > _maxWidth)
                {
                    h = (uint)Math.Max(2, Math.Round(h * (_maxWidth / (double)w)));
                    w = _maxWidth;
                }
                w &= ~1u; h &= ~1u;
                width = w; height = h;
                pitches = w * 4;
                lines = h;
                lock (_gate)
                {
                    FreeBuffers();
                    _w = (int)w; _h = (int)h; _pitch = (int)w * 4; _size = _pitch * _h;
                    _decode = Marshal.AllocHGlobal(_size);
                    _front = Marshal.AllocHGlobal(_size);
                    _sizeChanged = true;
                }
                return 1;
            }

            void OnCleanup(ref IntPtr opaque) { /* buffers são liberados em Free(), depois do Stop */ }

            IntPtr OnLock(IntPtr opaque, IntPtr planes)
            {
                Marshal.WriteIntPtr(planes, _decode);
                return IntPtr.Zero;
            }

            unsafe void OnDisplay(IntPtr opaque, IntPtr picture)
            {
                lock (_gate)
                {
                    if (_closed || _decode == IntPtr.Zero) return;
                    Buffer.MemoryCopy((void*)_decode, (void*)_front, _size, _size);
                    _hasNew = true;
                    LastFrameAt = DateTime.Now;
                }
                if (Interlocked.Exchange(ref FramePending, 1) == 0) FrameReady?.Invoke();
            }

            /// <summary>Thread da interface. -1 = nada novo; 0 = copiou; 1 = copiou num bitmap novo (tamanho mudou).</summary>
            public int CopyTo(ref WriteableBitmap? bitmap)
            {
                lock (_gate)
                {
                    if (_closed || !_hasNew || _front == IntPtr.Zero) return -1;
                    bool replaced = false;
                    if (bitmap == null || _sizeChanged || bitmap.PixelWidth != _w || bitmap.PixelHeight != _h)
                    {
                        bitmap = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Bgr32, null);
                        replaced = true;
                        _sizeChanged = false;
                    }
                    bitmap.WritePixels(new Int32Rect(0, 0, _w, _h), _front, _size, _pitch);
                    _hasNew = false;
                    return replaced ? 1 : 0;
                }
            }

            public void Close()
            {
                lock (_gate) _closed = true;
            }

            /// <summary>Depois do Stop do player (o VLC não chama mais Lock/Display).</summary>
            public void Free()
            {
                lock (_gate)
                {
                    _closed = true;
                    FreeBuffers();
                }
            }

            void FreeBuffers()
            {
                if (_decode != IntPtr.Zero) Marshal.FreeHGlobal(_decode);
                if (_front != IntPtr.Zero) Marshal.FreeHGlobal(_front);
                _decode = _front = IntPtr.Zero;
            }
        }
    }
}
