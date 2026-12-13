using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SecurityWin
{
    /// <summary>Cadastro de uma câmera, com teste de conexão (prévia em qualidade baixa).</summary>
    public partial class CameraEditWindow : Window
    {
        readonly Camera? _existing;
        readonly CameraPlayer _test;

        /// <summary>Câmeras montadas ao salvar (DialogResult = true). Mais de uma só no Intelbras com vários canais ("1-8").</summary>
        internal List<Camera> Results { get; private set; } = new();

        internal CameraEditWindow(Camera? existing)
        {
            _existing = existing;
            InitializeComponent();
            _test = new CameraPlayer(Dispatcher);
            _test.PropertyChanged += OnTestChanged;
            DataContext = _test;

            HeaderTitle.Text = existing == null ? "Nova câmera" : "Editar câmera";
            var c = existing ?? new Camera();
            NameBox.Text = c.Name;
            HostBox.Text = c.Host;
            PortBox.Text = c.Port.ToString();
            ChannelBox.Text = c.Channel.ToString();
            MainUrlBox.Text = c.MainUrl;
            SubUrlBox.Text = c.SubUrl;
            UserBox.Text = c.User;
            PassBox.Password = existing == null ? "" : c.Password;
            foreach (var rb in KindGroup.Children.OfType<RadioButton>())
                rb.IsChecked = (string)rb.Tag == c.Kind;
            ApplyKind();

            Loaded += (_, _) => { NameBox.Focus(); Keyboard.Focus(NameBox); };
            Closed += (_, _) => { _test.PropertyChanged -= OnTestChanged; _test.Dispose(); };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { DialogResult = false; }
            };
        }

        string Kind => KindGroup.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "tapo";

        void Kind_Checked(object sender, RoutedEventArgs e)
        {
            if (IsLoaded || HostRow != null) ApplyKind();
        }

        void ApplyKind()
        {
            if (HostRow == null) return; // ainda montando a janela
            string kind = Kind;
            bool rtsp = kind == "rtsp";
            bool p2p = kind == "p2p";
            HostRow.Visibility = rtsp ? Visibility.Collapsed : Visibility.Visible;
            UrlRow.Visibility = rtsp ? Visibility.Visible : Visibility.Collapsed;
            bool channel = kind == "intelbras" || p2p;
            ChannelPanel.Visibility = channel ? Visibility.Visible : Visibility.Collapsed;
            ChannelGap.Width = new GridLength(channel ? 12 : 0);
            ChannelCol.Width = new GridLength(channel ? 90 : 0);
            // P2P: o aparelho é achado pelo ID da nuvem (serial), não tem porta RTSP para informar
            PortPanel.Visibility = p2p ? Visibility.Collapsed : Visibility.Visible;
            PortGap.Width = new GridLength(p2p ? 0 : 12);
            PortCol.Width = new GridLength(p2p ? 0 : 110);
            HeaderGlyph.Text = CameraSource.Glyph(kind);
            PreviewGlyph.Text = CameraSource.Glyph(kind);
            UserLabel.Text = rtsp ? "Usuário (se a câmera pedir)" : kind == "tapo" ? "Usuário da conta da câmera" : "Usuário";
            HostLabel.Text = p2p ? "ID da nuvem (nº de série)" : "Endereço (IP ou DDNS)";
            HostBox.Tag = p2p ? "Ex.: ABC1234567DEF" : kind == "intelbras" ? "192.168.1.108 ou nome.ddns-intelbras.com.br" : "192.168.0.20";
            KindHelp.Text = kind switch
            {
                "tapo" => "No app Tapo, abra a câmera › Configurações › Configurações avançadas › Conta da câmera e crie um usuário e uma senha. " +
                          "Use esses dados aqui (não a sua conta TP-Link). Modelos a bateria não têm RTSP. Dica: reserve um IP fixo para a câmera no roteador.",
                "intelbras" => "Gravadores (DVR/NVR) e câmeras Intelbras na rede local, por DDNS ou porta liberada. Informe o IP ou o DDNS, a porta RTSP " +
                               "(padrão 554) e o canal (use 1-8 ou 1,3,5 para vários de uma vez). Prefira um usuário só de visualização.",
                "p2p" => "Gravador Intelbras pela nuvem (Intelbras Cloud / SIM Play / SIM Next), SEM precisar do app e sem liberar portas. " +
                         "Informe o ID da nuvem (o número de série que aparece no app, em Intelbras Cloud) e o usuário e senha do gravador. " +
                         "O canal aceita vários (1-8, 1,3,5). A conexão passa pelos servidores da Intelbras; pode levar alguns segundos para subir.",
                _ => "Qualquer câmera com endereço RTSP. Se o endereço já tiver usuário e senha embutidos, deixe os campos de usuário e senha vazios."
            };
            StopTest();
        }

        /// <summary>Monta a câmera a partir do formulário (mantém id e "ativa" da original).</summary>
        Camera Build()
        {
            var c = _existing?.Clone() ?? new Camera();
            c.Kind = Kind;
            c.Name = NameBox.Text.Trim();
            c.Host = CameraSource.CleanHost(HostBox.Text);
            c.Port = int.TryParse(PortBox.Text.Trim(), out int port) ? port : 0;
            var channels = ParseChannels(ChannelBox.Text);
            c.Channel = channels.Count > 0 ? channels[0] : 0;
            c.MainUrl = MainUrlBox.Text.Trim();
            c.SubUrl = SubUrlBox.Text.Trim();
            c.User = UserBox.Text.Trim();
            c.Password = PassBox.Password;
            if (c.Kind == "rtsp") { c.Host = ""; }
            else { c.MainUrl = ""; c.SubUrl = ""; }
            if (c.Kind != "intelbras" && c.Kind != "p2p") c.Channel = Math.Max(1, c.Channel);
            return c;
        }

        /// <summary>"3" → [3]; "1-8" → [1..8]; "1,3,5-6" → [1,3,5,6]. Inválido → lista vazia.</summary>
        static List<int> ParseChannels(string text)
        {
            var list = new List<int>();
            foreach (string part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] range = part.Split('-');
                if (range.Length == 1 && int.TryParse(range[0], out int one)) list.Add(one);
                else if (range.Length == 2 && int.TryParse(range[0], out int a) && int.TryParse(range[1], out int b) && a <= b && b - a < 64)
                    for (int i = a; i <= b; i++) list.Add(i);
                else return new List<int>();
            }
            return list.Distinct().Take(64).ToList();
        }

        bool ShowError(Camera c, bool forTest)
        {
            // no teste o nome ainda pode estar vazio
            string? error = CameraSource.Validate(forTest && string.IsNullOrWhiteSpace(c.Name) ? WithName(c) : c);
            ErrorText.Text = error ?? "";
            ErrorText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
            return error != null;
        }

        static Camera WithName(Camera c)
        {
            var copy = c.Clone();
            copy.Name = "teste";
            return copy;
        }

        void Test_Click(object sender, RoutedEventArgs e)
        {
            if (_test.IsRunning) { StopTest(); return; }
            var c = Build();
            if (ShowError(c, forTest: true)) return;
            // resolvedor: no P2P sobe o túnel fora da thread da interface (pode demorar alguns segundos)
            _test.Start(() => CameraSource.Get(c, high: false), audio: false, maxWidth: 640);
            TestLabel.Text = "Parar";
            TestGlyph.Text = "";
            UpdateTestText();
        }

        void StopTest()
        {
            if (_test == null || TestLabel == null) return;
            if (_test.IsRunning) _test.Stop();
            TestLabel.Text = "Testar";
            TestGlyph.Text = "";
            TestText.Text = "Confira se a imagem aparece antes de salvar.";
            PreviewGlyph.Visibility = Visibility.Visible;
        }

        void OnTestChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!_test.IsRunning) return;
            if (e.PropertyName is nameof(CameraPlayer.StatusText) or nameof(CameraPlayer.Resolution) or nameof(CameraPlayer.HasFrame))
                UpdateTestText();
        }

        void UpdateTestText()
        {
            PreviewGlyph.Visibility = _test.HasFrame ? Visibility.Collapsed : Visibility.Visible;
            TestText.Text = _test.IsLive
                ? $"Funcionou! Imagem chegando ({_test.Resolution}, qualidade baixa)."
                : _test.State == CameraState.AuthFailed && Kind == "tapo"
                ? "A câmera recusou o usuário ou a senha. Use a \"Conta da câmera\" criada no app Tapo (não a sua conta TP-Link)."
                : _test.StatusText;
        }

        void Save_Click(object sender, RoutedEventArgs e)
        {
            var c = Build();
            if (ShowError(c, forTest: false)) return;
            var channels = (c.Kind == "intelbras" || c.Kind == "p2p") ? ParseChannels(ChannelBox.Text) : new List<int>();
            if (channels.Count > 1)
            {
                if (_existing != null)
                {
                    ErrorText.Text = "Ao editar, use um canal só. Para adicionar vários canais, use \"Adicionar câmera\".";
                    ErrorText.Visibility = Visibility.Visible;
                    return;
                }
                // vários canais do mesmo gravador: uma câmera para cada ("Nome · canal N")
                Results = channels.Select(ch =>
                {
                    var copy = c.Clone();
                    copy.Id = Guid.NewGuid().ToString("N");
                    copy.Channel = ch;
                    copy.Name = $"{c.Name} · canal {ch}";
                    return copy;
                }).ToList();
            }
            else Results = new List<Camera> { c };
            DialogResult = true;
        }

        void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        /// <summary>Modo --captura.</summary>
        internal void SaveImage(string file)
        {
            UpdateLayout();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerInchX;
            double scale = dpi / 96.0;
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth * scale), (int)Math.Ceiling(ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
            bmp.Render(this);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = System.IO.File.Create(file);
            enc.Save(fs);
        }
    }
}
