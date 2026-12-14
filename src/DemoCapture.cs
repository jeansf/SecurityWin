using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SecurityWin
{
    /// <summary>
    /// Modos escondidos para manutenção:
    /// <c>--captura &lt;pasta&gt;</c> salva mosaico.png, tela-grande.png, gerenciar.png e camera.png com câmeras de exemplo
    /// (imagens desenhadas aqui, sem rede, sem tocar na configuração real) — use para regerar os prints de docs/;
    /// <c>--autoteste &lt;endereço&gt; &lt;arquivo.txt&gt;</c> toca um endereço por 10 s e grava quantos quadros chegaram.
    /// </summary>
    internal static class DemoCapture
    {
        public static void Run(App app, string folder)
        {
            string log = Path.Combine(folder, "captura-erro.txt");
            try
            {
                Directory.CreateDirectory(folder);
                Settings.FolderOverride = Path.Combine(Path.GetTempPath(), "SecurityWin-captura-" + Guid.NewGuid().ToString("N"));

                var cams = new List<Camera>
                {
                    new() { Name = "Sala", Kind = "tapo", Host = "192.168.0.21", User = "camera" },
                    new() { Name = "Garagem", Kind = "tapo", Host = "192.168.0.22", User = "camera" },
                    new() { Name = "Portaria do condomínio", Kind = "p2p", Host = "9AB1234567CDE", Channel = 1, User = "morador" },
                    new() { Name = "Quintal", Kind = "rtsp", MainUrl = "rtsp://192.168.0.50:554/live/main", SubUrl = "rtsp://192.168.0.50:554/live/sub" },
                    new() { Name = "Escada", Kind = "p2p", Host = "9AB1234567CDE", Channel = 4, User = "morador", Enabled = false }
                };
                foreach (var c in cams) c.Password = "exemplo";
                App.Settings = new Settings { Cameras = cams };

                var demo = new List<(Camera, BitmapSource?, CameraState, string)>
                {
                    (cams[0], Scene(0), CameraState.Live, "Ao vivo"),
                    (cams[1], Scene(1), CameraState.Live, "Ao vivo"),
                    (cams[2], Scene(2), CameraState.Live, "Ao vivo"),
                    (cams[3], null, CameraState.Retrying, "Sem conexão · tentando de novo em 6 s")
                };

                var steps = new List<Action>();
                MainWindow? main = null;
                steps.Add(() =>
                {
                    main = new MainWindow { Width = 1180, Height = 720, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
                    main.ShowDemo(demo, null);
                    main.Show();
                });
                steps.Add(() => main!.SaveImage(Path.Combine(folder, "mosaico.png")));
                steps.Add(() => main!.ShowDemo(demo, cams[2].Id));
                steps.Add(() => main!.SaveImage(Path.Combine(folder, "tela-grande.png")));
                ManageWindow? manage = null;
                steps.Add(() => { manage = new ManageWindow(); manage.Show(); });
                steps.Add(() => manage!.SaveImage(Path.Combine(folder, "gerenciar.png")));
                CameraEditWindow? edit = null;
                steps.Add(() => { edit = new CameraEditWindow(cams[2]); edit.Show(); });
                steps.Add(() => edit!.SaveImage(Path.Combine(folder, "camera.png")));
                steps.Add(() => app.Shutdown());

                RunSteps(app, steps, 0, log);
            }
            catch (Exception ex)
            {
                File.WriteAllText(log, ex.ToString());
                app.Shutdown();
            }
        }

        /// <summary>Um passo por vez, esperando a interface terminar de desenhar entre eles.</summary>
        static void RunSteps(App app, List<Action> steps, int i, string log)
        {
            if (i >= steps.Count) return;
            app.Dispatcher.BeginInvoke(() =>
            {
                try { steps[i](); }
                catch (Exception ex)
                {
                    File.AppendAllText(log, $"passo {i}: {ex}\n\n");
                }
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                t.Tick += (_, _) => { t.Stop(); RunSteps(app, steps, i + 1, log); };
                t.Start();
            }, DispatcherPriority.ApplicationIdle);
        }

        /// <summary>Cena inventada no lugar do vídeo (cômodo, garagem, portaria), com data/hora no canto como nas câmeras.</summary>
        static BitmapSource Scene(int kind)
        {
            const int w = 1280, h = 720;
            var dv = new DrawingVisual();
            using (var g = dv.RenderOpen())
            {
                Color top, bottom, floor;
                switch (kind)
                {
                    case 0: top = Color.FromRgb(0x5A, 0x52, 0x4A); bottom = Color.FromRgb(0x8A, 0x7C, 0x6A); floor = Color.FromRgb(0x6B, 0x4E, 0x36); break;
                    case 1: top = Color.FromRgb(0x2E, 0x33, 0x38); bottom = Color.FromRgb(0x4A, 0x50, 0x56); floor = Color.FromRgb(0x55, 0x58, 0x5C); break;
                    default: top = Color.FromRgb(0x6E, 0x9B, 0xC8); bottom = Color.FromRgb(0xB9, 0xCF, 0xE2); floor = Color.FromRgb(0x7A, 0x78, 0x72); break;
                }
                g.DrawRectangle(new LinearGradientBrush(top, bottom, 90), null, new Rect(0, 0, w, h * 0.62));
                g.DrawRectangle(new LinearGradientBrush(floor, Color.FromRgb((byte)(floor.R * 0.6), (byte)(floor.G * 0.6), (byte)(floor.B * 0.6)), 90), null, new Rect(0, h * 0.62, w, h * 0.38));

                var dark = new SolidColorBrush(Color.FromArgb(150, 20, 20, 24));
                var light = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
                if (kind == 0)
                {
                    g.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x3C, 0x46, 0x5A)), null, new Rect(160, 300, 520, 170), 18, 18); // sofá
                    g.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x46, 0x52, 0x68)), null, new Rect(140, 250, 560, 90), 18, 18);
                    g.DrawRectangle(dark, null, new Rect(860, 150, 300, 200)); // TV
                    g.DrawRectangle(light, null, new Rect(80, 60, 220, 150));  // janela
                    g.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x4E, 0x3A, 0x2A)), null, new Rect(820, 380, 380, 40));
                }
                else if (kind == 1)
                {
                    g.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x8C, 0x1E, 0x24)), null, new Rect(330, 330, 620, 210), 60, 60); // carro
                    g.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x6E, 0x16, 0x1B)), null, new Rect(450, 250, 380, 130), 50, 50);
                    g.DrawEllipse(Brushes.Black, null, new Point(460, 545), 62, 62);
                    g.DrawEllipse(Brushes.Black, null, new Point(820, 545), 62, 62);
                    g.DrawRectangle(light, null, new Rect(40, 40, 140, 380));
                    for (int i = 0; i < 6; i++) g.DrawRectangle(dark, null, new Rect(1080, 90 + i * 60, 160, 10)); // prateleira
                }
                else
                {
                    g.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xD8, 0xD2, 0xC4)), null, new Rect(0, 140, 420, 310)); // prédio
                    for (int y = 0; y < 3; y++) for (int x = 0; x < 3; x++)
                        g.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x4A, 0x5D, 0x70)), null, new Rect(40 + x * 130, 175 + y * 90, 80, 55));
                    for (int i = 0; i < 14; i++) g.DrawRectangle(dark, null, new Rect(520 + i * 52, 260, 10, 190)); // portão
                    g.DrawRectangle(dark, null, new Rect(510, 250, 720, 12));
                    g.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x3E, 0x6B, 0x3A)), null, new Point(1180, 360), 110, 130); // árvore
                }

                var face = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var stamp = new FormattedText("13-12-2026 sáb 14:32:0" + kind, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 30, Brushes.White, 1.0);
                g.DrawText(stamp, new Point(24, 72)); // abaixo da barra da tela grande, para não se sobrepor ao nome
            }
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);
            bmp.Freeze();
            return bmp;
        }

        /// <summary>Como o SelfTest, mas por câmera (passa pelo resolvedor real, inclusive P2P). Para diagnóstico.</summary>
        public static void SelfTestCamera(App app, Camera cam, string outFile)
        {
            try
            {
                Settings.FolderOverride = Path.Combine(Path.GetTempPath(), "SecurityWin-teste-" + Guid.NewGuid().ToString("N"));
                VideoEngine.DebugLogFile = outFile + ".vlc.log";
                var player = new CameraPlayer(app.Dispatcher) { BufferKey = "teste" };
                bool high = (Environment.GetEnvironmentVariable("SECURITYWIN_P2P_HIGH") ?? "1") != "0";
                player.Start(() => CameraSource.Get(cam, high), audio: false, maxWidth: 2560);
                int seconds = int.TryParse(Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_SEGUNDOS"), out int s) ? Math.Clamp(s, 3, 120) : 18;

                // Fluidez: intervalos entre quadros novos, contados a partir do primeiro quadro.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int lastCount = 0; long lastAt = -1, firstAt = -1, maxGap = 0; int gaps250 = 0, gaps500 = 0;
                var allGaps = new List<long>();
                var sampler = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(10) };
                sampler.Tick += (_, _) =>
                {
                    int n = player.FramesShown;
                    if (n == lastCount) return;
                    long now = clock.ElapsedMilliseconds;
                    if (lastAt >= 0)
                    {
                        long gap = now - lastAt;
                        if (gap > maxGap) maxGap = gap;
                        if (gap > 250) gaps250++;
                        if (gap > 500) gaps500++;
                        if (now - firstAt > 3000) allGaps.Add(gap); // depois de 3 s (sem o início)
                    }
                    else firstAt = now;
                    lastAt = now; lastCount = n;
                };
                sampler.Start();

                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                // Pulos: intervalo acima de 1,7x o normal (um quadro que faltou), depois do aquecimento.
                string Jumps()
                {
                    if (allGaps.Count < 10) return "pulos=?";
                    var sorted = allGaps.OrderBy(g => g).ToList();
                    long median = sorted[sorted.Count / 2];
                    int jumps = allGaps.Count(g => g > median * 1.7);
                    return $"intervaloNormalMs={median}\npulos={jumps}\npulosPorMin={jumps * 60000.0 / Math.Max(1, allGaps.Sum()):0.0}";
                }
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    sampler.Stop();
                    double secs = firstAt >= 0 ? (clock.ElapsedMilliseconds - firstAt) / 1000.0 : 0;
                    File.WriteAllText(outFile,
                        $"quadros={player.FramesShown}\nresolucao={player.Resolution}\nestado={player.State}\ntexto={player.StatusText}\n" +
                        $"primeiroQuadroMs={firstAt}\nfps={(secs > 0 ? player.FramesShown / secs : 0):0.0}\n" +
                        $"maiorIntervaloMs={maxGap}\ntravadas250={gaps250}\ntravadas500={gaps500}\n" +
                        $"bufferMs={player.BufferMs}\nbufferSubiu={player.BufferRaises}\nentreguesVlc={player.FramesDelivered}\npulosVlc={player.FrameJumps}\n{Jumps()}\n");
                    string? photo = Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_FOTO");
                    if (!string.IsNullOrEmpty(photo)) { try { player.SavePng(photo); } catch { /* sem quadro */ } }
                    player.Dispose();
                    P2pTunnel.CloseAll();
                    app.Shutdown();
                };
                t.Start();
            }
            catch (Exception ex)
            {
                File.WriteAllText(outFile, "erro=" + ex);
                app.Shutdown();
            }
        }

        /// <summary>
        /// Toca ao mesmo tempo todas as câmeras do mosaico (configuração real, qualidade baixa como no
        /// mosaico, ou alta com SECURITYWIN_TESTE_ALTA=1) e grava a fluidez de cada uma. Sem janela e sem
        /// imagens; o arquivo não tem nome, endereço nem senha das câmeras. Para diagnóstico.
        /// </summary>
        public static void SelfTestMosaic(App app, string outFile)
        {
            try
            {
                VideoEngine.DebugLogFile = outFile + ".vlc.log";
                bool high = Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_ALTA") == "1";
                var players = new List<(Camera cam, CameraPlayer player, int[] stat)>(); // stat: último, maiorGap, >250, >500
                MainWindow? window = null;
                if (Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_JANELA") == "1")
                {
                    // Janela real: mede também o custo de desenhar os vídeos na tela.
                    window = new MainWindow();
                    window.Show();
                    foreach (var (c, p) in window.DebugPlayers()) players.Add((c, p, new int[4]));
                }
                else
                {
                    foreach (var c in App.Settings.Cameras.Where(c => c.Enabled))
                    {
                        var p = new CameraPlayer(app.Dispatcher) { BufferKey = c.Id + (high ? ":alta" : ":baixa") };
                        var cam = c;
                        p.Start(() => CameraSource.Get(cam, high), audio: false, maxWidth: high ? 1920u : 960u);
                        players.Add((c, p, new int[4]));
                    }
                }
                int renders = 0;
                EventHandler onRender = (_, _) => renders++;
                System.Windows.Media.CompositionTarget.Rendering += onRender;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var cams = players.Select(x => x.cam).ToList();
                var lastAt = new long[cams.Count];
                int seconds = int.TryParse(Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_SEGUNDOS"), out int s) ? Math.Clamp(s, 5, 300) : 40;
                var first = new long[cams.Count];
                for (int i = 0; i < first.Length; i++) { first[i] = -1; lastAt[i] = -1; }
                var sampler = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(10) };
                sampler.Tick += (_, _) =>
                {
                    long now = clock.ElapsedMilliseconds;
                    for (int i = 0; i < players.Count; i++)
                    {
                        var (_, p, st) = players[i];
                        int n = p.FramesShown;
                        if (n == st[0]) continue;
                        if (n < st[0]) { st[0] = n; lastAt[i] = now; continue; } // reconectou
                        if (lastAt[i] >= 0)
                        {
                            long gap = now - lastAt[i];
                            if (gap > st[1]) st[1] = (int)gap;
                            if (gap > 250) st[2]++;
                            if (gap > 500) st[3]++;
                        }
                        else first[i] = now;
                        lastAt[i] = now; st[0] = n;
                    }
                };
                sampler.Start();
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    sampler.Stop();
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < players.Count; i++)
                    {
                        var (c, p, st) = players[i];
                        double secs = first[i] >= 0 ? (clock.ElapsedMilliseconds - first[i]) / 1000.0 : 0;
                        sb.Append($"#{i + 1} {c.Kind} canal={c.Channel} estado={p.State} res={p.Resolution} ")
                          .Append($"fps={(secs > 0 ? p.FramesShown / secs : 0):0.0} vlc={p.FramesDelivered} tela={p.FramesShown} pulosChegada={p.FrameJumps} pulosTela={p.ShownJumps} ")
                          .Append($"maiorIntervaloMs={st[1]} travadas250={st[2]} travadas500={st[3]} ")
                          .Append($"bufferMs={p.BufferMs} bufferSubiu={p.BufferRaises}\n");
                        if (window == null) p.Dispose();
                    }
                    System.Windows.Media.CompositionTarget.Rendering -= onRender;
                    sb.Append($"desenhos/s={renders / clock.Elapsed.TotalSeconds:0.0} janela={(window != null ? $"{window.ActualWidth:0}x{window.ActualHeight:0}" : "nenhuma")}\n");
                    File.WriteAllText(outFile, sb.ToString());
                    window?.Close();
                    P2pTunnel.CloseAll();
                    app.Shutdown();
                };
                t.Start();
            }
            catch (Exception ex)
            {
                File.WriteAllText(outFile, "erro=" + ex);
                app.Shutdown();
            }
        }

        /// <summary>Toca um endereço por 10 s (sem janela) e grava o resultado. Para conferir o caminho do vídeo.</summary>
        public static void SelfTest(App app, string mrl, string outFile)
        {
            try
            {
                Settings.FolderOverride = Path.Combine(Path.GetTempPath(), "SecurityWin-teste-" + Guid.NewGuid().ToString("N"));
                VideoEngine.DebugLogFile = outFile + ".vlc.log";
                var player = new CameraPlayer(app.Dispatcher);
                // endereço|:opção|:opção (ex.: screen://|:screen-width=1280|:screen-height=720)
                var parts = mrl.Split('|');
                player.Start(new StreamAddress(parts[0], "", "", parts[0], "", parts[1..]), audio: false, maxWidth: 1280);
                int seconds = int.TryParse(Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_SEGUNDOS"), out int s) ? Math.Clamp(s, 3, 120) : 10;
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    File.WriteAllText(outFile,
                        $"quadros={player.FramesShown}\nresolucao={player.Resolution}\nestado={player.State}\ntexto={player.StatusText}\nerroInicio={VideoEngine.InitError}\n");
                    // SECURITYWIN_TESTE_FOTO=<arquivo.png>: guarda o último quadro (para medir se há imagem de verdade)
                    string? photo = Environment.GetEnvironmentVariable("SECURITYWIN_TESTE_FOTO");
                    if (!string.IsNullOrEmpty(photo)) { try { player.SavePng(photo); } catch { /* sem quadro */ } }
                    player.Dispose();
                    app.Shutdown();
                };
                t.Start();
            }
            catch (Exception ex)
            {
                File.WriteAllText(outFile, "erro=" + ex);
                app.Shutdown();
            }
        }
    }
}
