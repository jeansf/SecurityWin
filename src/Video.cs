using System;
using System.Collections.Generic;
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

                    var args = new System.Collections.Generic.List<string>
                    {
                        "--no-osd", "--no-video-title-show", "--no-snapshot-preview", "--no-stats",
                        "--no-sub-autodetect-file", "--no-lua", "--no-metadata-network-access",
                        // Não descartar quadro "atrasado": câmeras com carimbos de tempo irregulares (testado num
                        // canal de 30 qps do iMHDX) perdiam ~1 em 8 quadros. Quem dá o ritmo na tela é a fila de
                        // exibição do FrameSink, que absorve a irregularidade.
                        "--no-drop-late-frames", "--no-skip-frames"
                    };
                    _vlc = new LibVLC(enableDebugLogs: DebugLogFile != null, args.ToArray());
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

        /// <summary>
        /// Chave para lembrar o buffer aprendido (ex.: id da câmera + qualidade). Sem chave, o ajuste vale
        /// só enquanto este player existir.
        /// </summary>
        public string? BufferKey { get; set; }
        /// <summary>Buffer de rede em uso, em ms (ajustado sozinho).</summary>
        public int BufferMs => _bufferMs;
        /// <summary>Quantas vezes o buffer subiu por engasgo desde o Start (diagnóstico).</summary>
        public int BufferRaises { get; private set; }
        /// <summary>Quadros que o VLC entregou na conexão atual (diagnóstico: comparar com FramesShown).</summary>
        public int FramesDelivered => _sink?.Delivered ?? 0;
        /// <summary>Pulos curtos (quadro faltando) na conexão atual (diagnóstico).</summary>
        public int FrameJumps => _sink?.Jumps ?? 0;

        // ----- buffer automático
        // Começa em StartBufferMs (ou no que a câmera aprendeu). Se a imagem engasgar (quadro que demora bem
        // mais que o ritmo normal) StutterLimit vezes em StutterWindowMs, o buffer sobe 60% e o vídeo
        // reconecta com ele. Estável por StableMs, a próxima conexão usa 20% a menos (não reconecta só para
        // baixar). Os valores aprendidos ficam na memória enquanto o app estiver aberto.
        const int StartBufferMs = 1000, MinBufferMs = 400, MaxBufferMs = 5000;
        const int StutterLimit = 3, StutterWindowMs = 30000, RaiseCooldownMs = 20000, StableMs = 180000;
        static readonly Dictionary<string, int> Learned = new();
        int _bufferMs = StartBufferMs;
        int _stuttersSeen;
        readonly Queue<long> _stutterTimes = new();
        long _liveSince, _lastStutter, _lastRaise;
        bool _stableNoted;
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
            BufferRaises = 0;
            int initial = Math.Max(StartBufferMs, App.Settings.BufferMs);
            lock (Learned) if (BufferKey != null && Learned.TryGetValue(BufferKey, out int learned)) initial = learned;            _bufferMs = Math.Clamp(initial, MinBufferMs, MaxBufferMs);
            Restart();
        }

        /// <summary>Para e solta a imagem.</summary>
        public void Stop()
        {
            _resolver = null;
            _addr = null;
            _retryTimer.Stop();
            _watchdog.Stop();
            SetRendering(false); // sem vídeo, não precisa acompanhar a atualização da tela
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
            ShownJumps = 0; _lastShownMs = 0; _avgShownMs = 0;
            _stuttersSeen = 0; _stutterTimes.Clear(); _lastStutter = 0; _stableNoted = false; // sink novo, contagem nova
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
            SetRendering(true);
            var media = new Media(vlc, addr.Mrl, FromType.FromLocation);
            // Buffer de rede, ajustado sozinho (ver AdaptBuffer). O live555 (RTSP) usa live-caching;
            // network-caching é o geral. O clock-jitter acompanha o buffer: o padrão do VLC (5000 ms) adia a
            // imagem em até 5 s, e zero faz qualquer oscilação da rede virar quadro descartado (engasgo).
            media.AddOption(":network-caching=" + _bufferMs);
            media.AddOption(":live-caching=" + _bufferMs);
            media.AddOption(":clock-jitter=" + _bufferMs);            if (App.Settings.Transport == "tcp") media.AddOption(":rtsp-tcp");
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

        // Os quadros vão para a tela no ritmo de atualização do monitor (CompositionTarget.Rendering), e o
        // FrameSink decide a cada atualização se já é a hora do próximo (ver FrameSink.Present).
        static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        bool _rendering;
        double _lastShownMs, _avgShownMs;
        /// <summary>Pulos na tela desde o Start (diagnóstico; compare com FrameJumps, os da chegada).</summary>
        public int ShownJumps { get; private set; }

        void SetRendering(bool on)
        {
            if (on == _rendering) return;
            _rendering = on;
            if (on) CompositionTarget.Rendering += OnRendering;
            else CompositionTarget.Rendering -= OnRendering;
        }

        void OnRendering(object? sender, EventArgs e)
        {
            var sink = _sink;
            if (sink == null || _disposed) return;
            double now = Clock.Elapsed.TotalMilliseconds;
            int copied = sink.Present(ref _bitmap, now);
            if (copied < 0) return;
            FramesShown++;
            // Diagnóstico: pulos na tela (intervalo entre quadros mostrados > 1,7x a média).
            if (_lastShownMs > 0)
            {
                double gap = now - _lastShownMs;
                if (FramesShown > 30 && gap > 1.7 * _avgShownMs) ShownJumps++;
                _avgShownMs = _avgShownMs == 0 ? gap : _avgShownMs * 0.95 + Math.Min(gap, 1000) * 0.05;
            }
            _lastShownMs = now;
            if (copied > 0) { Notify(nameof(Frame)); Notify(nameof(HasFrame)); Notify(nameof(Resolution)); }
            if (_state != CameraState.Live)
            {
                _liveSince = Environment.TickCount64;
                _failures = 0;
                SetState(CameraState.Live, "Ao vivo");
            }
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
            else if (_state == CameraState.Live && _sink != null)
                AdaptBuffer(_sink);
        }

        /// <summary>Buffer automático (chamado pelo vigia, a cada 2 s, com a câmera ao vivo).</summary>
        void AdaptBuffer(FrameSink sink)
        {
            long now = Environment.TickCount64;
            int total = sink.Stutters;
            for (int i = _stuttersSeen; i < total; i++) { _stutterTimes.Enqueue(now); _lastStutter = now; }
            _stuttersSeen = total;
            while (_stutterTimes.Count > 0 && now - _stutterTimes.Peek() > StutterWindowMs) _stutterTimes.Dequeue();

            if (_stutterTimes.Count >= StutterLimit && _bufferMs < MaxBufferMs && now - _lastRaise > RaiseCooldownMs)
            {
                int old = _bufferMs;
                _bufferMs = Math.Min(MaxBufferMs, (int)Math.Round(_bufferMs * 1.6 / 100) * 100);
                _lastRaise = now;
                BufferRaises++;
                Remember(_bufferMs);
                Log.Info($"Vídeo: imagem engasgando ({_stutterTimes.Count} em {StutterWindowMs / 1000} s); buffer de {old} para {_bufferMs} ms");
                Restart(); // o VLC só aplica o buffer novo numa conexão nova; o último quadro continua na tela
                return;
            }

            // Estável há bastante tempo: a próxima conexão pode usar um buffer menor (menos atraso).
            if (!_stableNoted && _bufferMs > MinBufferMs && now - Math.Max(_liveSince, _lastStutter) > StableMs)
            {
                _stableNoted = true;
                Remember(Math.Max(MinBufferMs, (int)Math.Round(_bufferMs * 0.8 / 100) * 100));
            }
        }

        void Remember(int ms)
        {
            if (BufferKey == null) return;
            lock (Learned) Learned[BufferKey] = ms;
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
            SetRendering(false);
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
            IntPtr _decode;
            int _w, _h, _pitch, _size;
            bool _closed, _sizeChanged;

            public readonly MediaPlayer.LibVLCVideoFormatCb Format;
            public readonly MediaPlayer.LibVLCVideoCleanupCb Cleanup;
            public readonly MediaPlayer.LibVLCVideoLockCb Lock;
            public readonly MediaPlayer.LibVLCVideoDisplayCb Display;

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

            // Fluidez, medida aqui (thread do VLC), longe de qualquer atraso da interface.
            long _lastDisplay;
            double _avgGapMs;
            int _frames, _stutters, _jumps;
            /// <summary>Pulos curtos (quadro faltando) desde o início da conexão.</summary>
            public int Jumps => Volatile.Read(ref _jumps);
            /// <summary>Engasgos vistos: quadro que demorou bem mais que o ritmo normal da câmera.</summary>
            public int Stutters => Volatile.Read(ref _stutters);
            /// <summary>Quadros que o VLC entregou (antes da interface).</summary>
            public int Delivered => Volatile.Read(ref _frames);
            // Teste (SECURITYWIN_TESTE_ENGASGO=1): segura um quadro a cada ~3 s, para ver o buffer subir.
            static readonly bool FakeStutter = Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_ENGASGO") == "1";

            unsafe void OnDisplay(IntPtr opaque, IntPtr picture)
            {
                long now = Environment.TickCount64;
                if (FakeStutter && _frames > 0 && _frames % 45 == 0) { Thread.Sleep(700); now = Environment.TickCount64; }
                if (_lastDisplay > 0)
                {
                    long gap = now - _lastDisplay;
                    // Depois de ~2 s de aquecimento: engasgo = intervalo acima de 4x a média (e de 400 ms).
                    if (_frames > 30 && gap > Math.Max(400, 4 * _avgGapMs)) Interlocked.Increment(ref _stutters);
                    // Pulo: faltou pelo menos um quadro (intervalo > 1,7x o normal). Na tela, o movimento "salta".
                    if (_frames > 30 && gap > 1.7 * _avgGapMs) Interlocked.Increment(ref _jumps);
                    double g = Math.Min(gap, 1000); // um engasgo não pode puxar a média para cima
                    _avgGapMs = _avgGapMs == 0 ? g : _avgGapMs * 0.95 + g * 0.05;
                }
                _lastDisplay = now;
                _frames++;
                lock (_gate)
                {
                    if (_closed || _decode == IntPtr.Zero) return;
                    // Pega um buffer livre; com a fila cheia, descarta o quadro mais antigo (a exibição atrasou).
                    IntPtr buf;
                    if (_free.Count > 0) buf = _free.Pop();
                    else if (_ready.Count < MaxQueued) buf = Marshal.AllocHGlobal(_size);
                    else buf = _ready.Dequeue();
                    Buffer.MemoryCopy((void*)_decode, (void*)buf, _size, _size);
                    _ready.Enqueue(buf);
                    LastFrameAt = DateTime.Now;
                }
            }

            // ----- exibição em ritmo constante
            // A câmera (ou o VLC, seguindo os carimbos de tempo dela) entrega quadros em ritmo irregular:
            // dois colados, depois um intervalo dobrado. Na tela isso vira movimento aos saltos. Os quadros
            // ficam numa fila curta e saem um a um no intervalo médio da câmera, a cada atualização da tela;
            // a fila mantém ~TargetQueueMs de reserva (acelera um pouco se cresce, segura se esvazia).
            const int MaxQueued = 10, TargetQueueMs = 250;
            readonly Queue<IntPtr> _ready = new();
            readonly Stack<IntPtr> _free = new();
            double _nextDue;
            bool _primed;

            /// <summary>
            /// Thread da interface, a cada atualização da tela: mostra o próximo quadro se for a hora.
            /// -1 = nada a mostrar agora; 0 = copiou; 1 = copiou num bitmap novo (tamanho mudou).
            /// </summary>
            public int Present(ref WriteableBitmap? bitmap, double nowMs)
            {
                lock (_gate)
                {
                    if (_closed || _ready.Count == 0) return -1;
                    double interval = Math.Clamp(_avgGapMs, 10, 500);
                    int target = Math.Clamp((int)Math.Round(TargetQueueMs / interval), 1, MaxQueued - 2);
                    if (!_primed)
                    {
                        // Começo (e depois de esvaziar): junta a reserva antes de soltar, para o ritmo ficar contínuo.
                        if (_ready.Count < target && _frames > 1 && _avgGapMs > 0) return -1;
                        _primed = true;
                        _nextDue = nowMs;
                    }
                    if (nowMs + 4 < _nextDue) return -1; // ainda não é a hora (4 ms de folga para o vsync)

                    IntPtr buf = _ready.Dequeue();
                    bool replaced = false;
                    if (bitmap == null || _sizeChanged || bitmap.PixelWidth != _w || bitmap.PixelHeight != _h)
                    {
                        bitmap = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Bgr32, null);
                        replaced = true;
                        _sizeChanged = false;
                    }
                    bitmap.WritePixels(new Int32Rect(0, 0, _w, _h), buf, _size, _pitch);
                    _free.Push(buf);

                    // Próximo quadro: no ritmo da câmera, corrigido pelo tamanho da reserva.
                    int depth = _ready.Count;
                    double factor = depth > target + 1 ? 0.85 : depth < target - 1 ? 1.15 : 1.0;
                    _nextDue = Math.Max(_nextDue + interval * factor, nowMs - interval);
                    if (depth == 0) _primed = false;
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
                _decode = IntPtr.Zero;
                while (_ready.Count > 0) Marshal.FreeHGlobal(_ready.Dequeue());
                while (_free.Count > 0) Marshal.FreeHGlobal(_free.Pop());
                _primed = false;
            }
        }
    }
}
