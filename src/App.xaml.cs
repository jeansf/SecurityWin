using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace SecurityWin
{
    public partial class App : Application
    {
        const string MutexName = "SecurityWin.SingleInstance";
        const string ShowEventName = "SecurityWin.Abrir";

        Mutex? _mutex;
        bool _ownsMutex;
        EventWaitHandle? _showEvent;
        TrayIcon? _tray;
        MainWindow? _main;
        ManageWindow? _manage;
        Updater? _updater;

        /// <summary>Configuração atual (só mexer na thread da interface).</summary>
        internal static Settings Settings { get; set; } = new();

        /// <summary>A lista de câmeras ou as opções mudaram (já salvas).</summary>
        internal event Action? CamerasChanged;

        internal static new App Current => (App)Application.Current;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += (_, args) =>
            {
                Log.Error(args.Exception);
                args.Handled = true;
            };

            // --captura <pasta>: prints da documentação com câmeras de exemplo (sem rede), depois fecha
            int cap = Array.FindIndex(e.Args, a => a.Equals("--captura", StringComparison.OrdinalIgnoreCase));
            if (cap >= 0 && cap + 1 < e.Args.Length)
            {
                DemoCapture.Run(this, e.Args[cap + 1]);
                return;
            }
            // --autoteste <endereço> <arquivo.txt>: toca um endereço por 10 s e grava quantos quadros chegaram
            int test = Array.FindIndex(e.Args, a => a.Equals("--autoteste", StringComparison.OrdinalIgnoreCase));
            if (test >= 0 && test + 2 < e.Args.Length)
            {
                DemoCapture.SelfTest(this, e.Args[test + 1], e.Args[test + 2]);
                return;
            }
            // --p2p-teste <serial> <canal> <saida.txt>: testa o túnel P2P integrado (usuário/senha via env). Diagnóstico.
            int pt = Array.FindIndex(e.Args, a => a.Equals("--p2p-teste", StringComparison.OrdinalIgnoreCase));
            if (pt >= 0 && pt + 3 < e.Args.Length)
            {
                var cam = new Camera
                {
                    Kind = "p2p",
                    Name = "teste",
                    Host = e.Args[pt + 1],
                    Channel = int.TryParse(e.Args[pt + 2], out int ch) ? ch : 1,
                    User = Environment.GetEnvironmentVariable("SECURITYWIN_P2P_USER") ?? "admin",
                    Password = Environment.GetEnvironmentVariable("SECURITYWIN_P2P_PASS") ?? "",
                };
                DemoCapture.SelfTestCamera(this, cam, e.Args[pt + 3]);
                return;
            }
            // --mosaico-teste <saida.txt>: toca todas as câmeras do mosaico juntas e grava a fluidez de cada uma.
            int mt = Array.FindIndex(e.Args, a => a.Equals("--mosaico-teste", StringComparison.OrdinalIgnoreCase));
            if (mt >= 0 && mt + 1 < e.Args.Length)
            {
                Settings = Settings.Load(out _);
                DemoCapture.SelfTestMosaic(this, e.Args[mt + 1]);
                return;
            }
            // --exportar <arquivo.json>: salva as câmeras num arquivo portável (backup), sem janela.
            int ex = Array.FindIndex(e.Args, a => a.Equals("--exportar", StringComparison.OrdinalIgnoreCase));
            if (ex >= 0 && ex + 1 < e.Args.Length)
            {
                Settings = Settings.Load(out _);
                try { File.WriteAllText(e.Args[ex + 1], ConfigTransfer.Export(Settings)); }
                catch (Exception x) { Log.Error(x); }
                Shutdown();
                return;
            }
            // --importar <arquivo.json>: substitui as câmeras pelas do arquivo (backup), sem janela.
            int im = Array.FindIndex(e.Args, a => a.Equals("--importar", StringComparison.OrdinalIgnoreCase));
            if (im >= 0 && im + 1 < e.Args.Length)
            {
                Settings = Settings.Load(out _);
                try
                {
                    if (ConfigTransfer.TryImport(File.ReadAllText(e.Args[im + 1]), out var r) && r.Cameras.Count > 0)
                    {
                        Settings.Cameras.Clear();
                        Settings.Columns = r.Columns;
                        Settings.Transport = r.Transport;
                        Settings.BufferMs = r.BufferMs;
                        foreach (var c in r.Cameras) Settings.Cameras.Add(c);
                        Settings.Save();
                    }
                }
                catch (Exception x) { Log.Error(x); }
                Shutdown();
                return;
            }

            _mutex = new Mutex(true, MutexName, out _ownsMutex);
            if (!_ownsMutex)
            {
                // já está rodando: pede para a outra cópia abrir a janela e sai
                try
                {
                    if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev)) { ev.Set(); ev.Dispose(); }
                }
                catch { /* ignore */ }
                Shutdown();
                return;
            }

            Settings = Settings.Load(out _);
            _tray = new TrayIcon(this);
            ListenForSecondInstance();

            if (AutoStart.IsEnabled()) AutoStart.Set(true); // regrava o caminho: se o exe mudou de pasta, continua iniciando
            bool trayOnly = e.Args.Any(a => a.Equals("--bandeja", StringComparison.OrdinalIgnoreCase));

            _updater = new Updater(() => Settings.AutoUpdate, Notify, Quit, windowOpen: () => _main?.IsVisible == true);
            _updater.Start();
            // o MSI reabre o app sem argumentos: depois de uma atualização automática, só reabre o mosaico se ele estava aberto
            if (Updater.TakeUpdatedMarker(out bool windowWasOpen))
            {
                trayOnly = !windowWasOpen;
                Notify("SecurityWin atualizado", "Versão " + Updater.CurrentText + " instalada.");
            }

            if (!trayOnly) ShowMain();
        }

        /// <summary>Aviso do próprio app (balão da bandeja), usado pelo atualizador.</summary>
        internal void Notify(string title, string body) => _tray?.ShowBalloon(title, body);

        internal void CheckForUpdates() => _ = _updater?.CheckAsync(manual: true);

        /// <summary>Liga/desliga a atualização automática (salva no config.json).</summary>
        internal void ToggleAutoUpdate()
        {
            Settings.AutoUpdate = !Settings.AutoUpdate;
            Settings.Save();
        }

        void ListenForSecondInstance()
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var thread = new Thread(() =>
            {
                try
                {
                    while (_showEvent.WaitOne())
                        Dispatcher.BeginInvoke(() => ShowMain());
                }
                catch { /* fechando */ }
            }) { IsBackground = true, Name = "SecurityWin.Abrir" };
            thread.Start();
        }

        /// <summary>Abre (ou traz para frente) o mosaico. Com cameraId, abre essa câmera em tela grande.</summary>
        internal void ShowMain(string? cameraId = null)
        {
            _main ??= new MainWindow();
            _main.ShowAndActivate();
            if (cameraId != null) _main.OpenFocus(cameraId);
        }

        internal void OpenManage()
        {
            if (_manage != null)
            {
                if (_manage.WindowState == WindowState.Minimized) _manage.WindowState = WindowState.Normal;
                _manage.Activate();
                return;
            }
            _manage = new ManageWindow();
            _manage.Closed += (_, _) => _manage = null;
            _manage.Show();
            _manage.Activate();
        }

        /// <summary>Cadastro de câmera (nova se existing == null). Salva ao confirmar.</summary>
        internal void OpenEditor(Camera? existing, Window? owner)
        {
            var w = new CameraEditWindow(existing);
            owner ??= _main;
            if (owner != null && owner.IsVisible) w.Owner = owner;
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (w.ShowDialog() != true || w.Results.Count == 0) return;
            int i = existing == null ? -1 : Settings.Cameras.FindIndex(c => c.Id == existing.Id);
            if (i >= 0) Settings.Cameras[i] = w.Results[0];
            else Settings.Cameras.AddRange(w.Results);
            SaveSettings();
        }

        internal void SaveSettings()
        {
            Settings.Save();
            CamerasChanged?.Invoke();
        }

        public void Quit()
        {
            _tray?.Dispose();
            _tray = null;
            _main?.ShutdownPlayers();
            P2pTunnel.CloseAll();
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _tray?.Dispose();
            _showEvent?.Dispose();
            // O LibVLC não é liberado aqui: players podem ainda estar parando em segundo plano e o processo já vai fechar.
            if (_ownsMutex)
            {
                try { _mutex?.ReleaseMutex(); } catch { /* ignore */ }
            }
            _mutex?.Dispose();
            base.OnExit(e);
        }
    }
}
