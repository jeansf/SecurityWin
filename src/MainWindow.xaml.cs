using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace SecurityWin
{
    /// <summary>Uma câmera na tela: o cadastro e o player dela.</summary>
    internal sealed class CameraTile : INotifyPropertyChanged
    {
        public CameraTile(Camera camera, CameraPlayer player)
        {
            Camera = camera;
            Player = player;
        }

        public Camera Camera { get; }
        public CameraPlayer Player { get; }
        public string Name => Camera.Name;
        public string Glyph => CameraSource.Glyph(Camera.Kind);
        public string Detail => CameraSource.Describe(Camera);

        bool _selected;
        /// <summary>Quadro selecionado no mosaico (um clique). Dois cliques abrem em tela grande.</summary>
        public bool IsSelected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// Janela principal: mosaico com todas as câmeras ativas (qualidade baixa) e o modo "tela grande"
    /// de uma câmera (qualidade alta, com som). Fechar esconde na bandeja e desconecta tudo.
    /// </summary>
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        /// <summary>Acima dessa largura (DIP) o mosaico usa a qualidade alta.</summary>
        const double HighQualityTileWidth = 900;

        readonly ObservableCollection<CameraTile> _tiles = new();
        CameraTile? _focus;
        bool _tilesHigh;
        bool _fullscreen;
        WindowState _restoreState;
        Rect _restoreBounds;
        string? _bannerFolder;
        readonly DispatcherTimer _bannerTimer;
        double _tileWidth = 400, _tileHeight = 235;
        bool _demo; // modo --captura: imagens fixas, nada conecta

        public event PropertyChangedEventHandler? PropertyChanged;

        public double TileWidth => _tileWidth;
        public double TileHeight => _tileHeight;

        public MainWindow()
        {
            InitializeComponent();
            Tiles.ItemsSource = _tiles;
            _bannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _bannerTimer.Tick += (_, _) => { _bannerTimer.Stop(); Banner.Visibility = Visibility.Collapsed; };

            foreach (var rb in ColumnsGroup.Children.OfType<RadioButton>())
                rb.IsChecked = (string)rb.Tag == App.Settings.Columns;

            SourceInitialized += (_, _) => Native.StyleWindow(new WindowInteropHelper(this).Handle);
            StateChanged += (_, _) => OnWindowStateChanged();
            IsVisibleChanged += (_, _) => UpdatePlayback();
            PreviewKeyDown += OnKey;
            App.Current.CamerasChanged += Rebuild;
            Rebuild();
        }

        internal void ShowAndActivate()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = _fullscreen ? WindowState.Normal : _restoreState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            Activate();
        }

        // ----- câmeras

        /// <summary>Remonta o mosaico a partir da configuração (câmera nova, editada, removida, reordenada).</summary>
        void Rebuild()
        {
            string? focusId = _focus?.Camera.Id;
            CloseFocus(restart: false);
            foreach (var t in _tiles) { t.Player.StateChanged -= UpdateSummary; t.Player.Dispose(); }
            _tiles.Clear();

            foreach (var cam in App.Settings.Cameras.Where(c => c.Enabled))
            {
                var player = new CameraPlayer(Dispatcher);
                player.StateChanged += UpdateSummary;
                _tiles.Add(new CameraTile(cam.Clone(), player));
            }

            EmptyPanel.Visibility = _tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MosaicScroll.Visibility = _tiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ColumnsBox.Visibility = _tiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            ApplyLayout();
            UpdateSummary();

            if (focusId != null && _tiles.Any(t => t.Camera.Id == focusId)) OpenFocus(focusId);
            else UpdatePlayback();
        }

        bool ShouldPlay => IsVisible && WindowState != WindowState.Minimized;

        /// <summary>Liga os players que devem estar tocando e desliga os outros.</summary>
        void UpdatePlayback()
        {
            if (_demo) return;
            bool play = ShouldPlay;
            foreach (var t in _tiles)
            {
                bool want = play && _focus == null;
                if (want && !t.Player.IsRunning)
                {
                    var cam = t.Camera; bool high = _tilesHigh;
                    t.Player.BufferKey = cam.Id + (high ? ":alta" : ":baixa"); // buffer aprendido por câmera e qualidade
                    t.Player.Start(() => CameraSource.Get(cam, high), audio: false, maxWidth: high ? 1920u : 960u);
                }
                else if (!want && t.Player.IsRunning) t.Player.Stop();
            }
            if (_focus != null)
            {
                if (play && !_focus.Player.IsRunning)
                {
                    var cam = _focus.Camera;
                    _focus.Player.BufferKey = cam.Id + ":alta";
                    _focus.Player.Start(() => CameraSource.Get(cam, true), audio: true, maxWidth: 2560);
                }
                else if (!play && _focus.Player.IsRunning) _focus.Player.Stop();
            }
            UpdateSummary();
        }

        void UpdateSummary()
        {
            int n = _tiles.Count;
            if (n == 0) { SummaryText.Text = "Nenhuma câmera"; return; }
            int live = _focus != null ? (_focus.Player.IsLive ? 1 : 0) : _tiles.Count(t => t.Player.IsLive);
            string cams = n == 1 ? "1 câmera" : $"{n} câmeras";
            SummaryText.Text = !ShouldPlay ? cams
                : _focus != null ? $"{cams} · vendo {_focus.Name}"
                : live == 0 ? $"{cams} · conectando…"
                : $"{cams} · {live} ao vivo";
        }

        internal void ShutdownPlayers()
        {
            CloseFocus(restart: false);
            foreach (var t in _tiles) t.Player.Dispose();
        }

        // ----- mosaico

        void Mosaic_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout();

        void Columns_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || sender is not RadioButton { Tag: string cols }) return;
            App.Settings.Columns = cols;
            App.Settings.Save();
            ApplyLayout();
        }

        /// <summary>
        /// "Auto": escolhe o número de colunas que deixa as câmeras maiores sem rolagem.
        /// Colunas fixas: largura dividida igualmente, com rolagem vertical se não couber.
        /// Os quadros são 16:9 (a imagem fica centralizada se a câmera tiver outra proporção).
        /// </summary>
        void ApplyLayout()
        {
            int n = _tiles.Count;
            double width = MosaicScroll.ActualWidth, height = MosaicScroll.ActualHeight;
            if (n == 0 || width < 50 || height < 50) return;
            const double m = 10; // margem de cada quadro (5 de cada lado)

            double w;
            if (App.Settings.Columns == "auto")
            {
                MosaicScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                w = 0;
                for (int c = 1; c <= n; c++)
                {
                    int rows = (int)Math.Ceiling(n / (double)c);
                    double byWidth = width / c;
                    double byHeight = (height / rows - m) * 16 / 9 + m;
                    w = Math.Max(w, Math.Min(byWidth, byHeight));
                }
            }
            else
            {
                MosaicScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                int cols = int.Parse(App.Settings.Columns);
                w = (width - 10) / cols;
            }

            w = Math.Floor(w - 0.5);
            double h = Math.Floor((w - m) * 9 / 16 + m);
            if (Math.Abs(w - _tileWidth) > 0.5 || Math.Abs(h - _tileHeight) > 0.5)
            {
                _tileWidth = Math.Max(120, w);
                _tileHeight = Math.Max(76, h);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileWidth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileHeight)));
            }

            // quadros grandes (1 ou 2 câmeras): troca para a qualidade alta
            bool high = _tileWidth >= HighQualityTileWidth;
            if (high != _tilesHigh)
            {
                _tilesHigh = high;
                if (_focus == null) foreach (var t in _tiles) t.Player.Stop();
                UpdatePlayback();
            }
        }

        static CameraTile? TileOf(object sender) => (sender as FrameworkElement)?.DataContext as CameraTile;

        /// <summary>Um clique só seleciona o quadro; dois cliques abrem em tela grande.</summary>
        void Tile_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (TileOf(sender) is not { } t) return;
            if (e.ClickCount >= 2) { OpenFocus(t.Camera.Id); return; }
            SelectTile(t);
            _tileMouseDown = true;
            _tileDragStart = e.GetPosition(null);
            _tileDragId = t.Camera.Id;
        }

        void SelectTile(CameraTile? t)
        {
            foreach (var x in _tiles) x.IsSelected = x == t;
        }

        // --- Arrastar para reordenar o mosaico ---
        Point _tileDragStart;
        bool _tileMouseDown;
        string? _tileDragId;

        void Tile_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_tileMouseDown || e.LeftButton != MouseButtonState.Pressed || _tileDragId == null) return;
            var p = e.GetPosition(null);
            if (Math.Abs(p.X - _tileDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - _tileDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _tileMouseDown = false;
            try { DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("tileCamId", _tileDragId), DragDropEffects.Move); }
            finally { _tileDragId = null; }
        }

        void Tile_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent("tileCamId") ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        void Tile_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("tileCamId")) return;
            MoveCameraBefore((string)e.Data.GetData("tileCamId"), TileOf(sender)?.Camera.Id);
            e.Handled = true;
        }

        /// <summary>Move a câmera srcId para a posição da dstId (antes dela) e salva. dstId nulo = fim.</summary>
        static void MoveCameraBefore(string srcId, string? dstId)
        {
            if (srcId == dstId) return;
            var list = App.Settings.Cameras;
            var src = list.FirstOrDefault(c => c.Id == srcId);
            if (src == null) return;
            list.Remove(src);
            int to = dstId == null ? list.Count : list.FindIndex(c => c.Id == dstId);
            if (to < 0) to = list.Count;
            list.Insert(to, src);
            App.Current.SaveSettings();
        }

        void TileFocus_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is { } t) OpenFocus(t.Camera.Id);
        }

        void TileSnapshot_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is { } t) Snapshot(t);
        }

        void MenuFocus_Click(object sender, RoutedEventArgs e) => TileFocus_Click(sender, e);
        void MenuSnapshot_Click(object sender, RoutedEventArgs e) => TileSnapshot_Click(sender, e);

        void MenuReconnect_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is { } t) t.Player.Reconnect();
        }

        void MenuEdit_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is not { } t) return;
            var cam = App.Settings.Cameras.FirstOrDefault(c => c.Id == t.Camera.Id);
            if (cam != null) App.Current.OpenEditor(cam, this);
        }

        // ----- tela grande

        internal void OpenFocus(string cameraId)
        {
            var tile = _tiles.FirstOrDefault(t => t.Camera.Id == cameraId);
            if (tile == null) return;
            CloseFocus(restart: false);
            var player = new CameraPlayer(Dispatcher);
            player.StateChanged += UpdateSummary;
            _focus = new CameraTile(tile.Camera, player);
            FocusPanel.DataContext = _focus;
            FocusPanel.Visibility = Visibility.Visible;
            MosaicScroll.Visibility = Visibility.Collapsed;
            ColumnsBox.Visibility = Visibility.Collapsed;
            UpdateMuteButton();
            UpdatePlayback(); // para o mosaico e liga a câmera em qualidade alta
        }

        void CloseFocus(bool restart)
        {
            if (_focus == null) return;
            _focus.Player.StateChanged -= UpdateSummary;
            _focus.Player.Dispose();
            _focus = null;
            FocusPanel.DataContext = null;
            FocusPanel.Visibility = Visibility.Collapsed;
            MosaicScroll.Visibility = _tiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ColumnsBox.Visibility = _tiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (restart) UpdatePlayback();
        }

        void MoveFocus(int delta)
        {
            if (_focus == null || _tiles.Count < 2) return;
            int i = _tiles.ToList().FindIndex(t => t.Camera.Id == _focus.Camera.Id);
            int next = ((i + delta) % _tiles.Count + _tiles.Count) % _tiles.Count;
            OpenFocus(_tiles[next].Camera.Id);
        }

        void Back_Click(object sender, RoutedEventArgs e) => CloseFocus(restart: true);
        void Prev_Click(object sender, RoutedEventArgs e) => MoveFocus(-1);
        void Next_Click(object sender, RoutedEventArgs e) => MoveFocus(1);

        void Focus_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) ToggleFullscreen();
        }

        void Mute_Click(object sender, RoutedEventArgs e)
        {
            if (_focus == null) return;
            _focus.Player.Muted = !_focus.Player.Muted;
            UpdateMuteButton();
        }

        void UpdateMuteButton()
        {
            bool muted = _focus?.Player.Muted ?? true;
            MuteBtn.Content = muted ? "" : "";
            MuteBtn.ToolTip = muted ? "Ligar o som" : "Desligar o som";
        }

        void FocusSnapshot_Click(object sender, RoutedEventArgs e)
        {
            if (_focus != null) Snapshot(_focus);
        }

        // ----- fotos

        void Snapshot(CameraTile tile)
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SecurityWin");
                string safeName = string.Concat(tile.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
                if (safeName.Length == 0) safeName = "camera";
                string file = Path.Combine(folder, $"{safeName} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
                if (!tile.Player.SavePng(file))
                {
                    ShowBanner("Ainda não há imagem dessa câmera.", null);
                    return;
                }
                ShowBanner("Foto salva em Imagens\\SecurityWin", folder);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                ShowBanner("Não foi possível salvar a foto.", null);
            }
        }

        void ShowBanner(string text, string? folder)
        {
            BannerText.Text = text;
            _bannerFolder = folder;
            BannerAction.Content = "Abrir pasta";
            BannerAction.Visibility = folder != null ? Visibility.Visible : Visibility.Collapsed;
            Banner.Visibility = Visibility.Visible;
            _bannerTimer.Stop();
            _bannerTimer.Start();
        }

        void BannerAction_Click(object sender, RoutedEventArgs e)
        {
            if (_bannerFolder != null) Native.OpenUri(_bannerFolder);
            Banner.Visibility = Visibility.Collapsed;
        }

        // ----- janela

        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is TextBox) return;
            switch (e.Key)
            {
                case Key.Escape:
                    if (_fullscreen) ToggleFullscreen();
                    else if (_focus != null) CloseFocus(restart: true);
                    else return;
                    break;
                case Key.F11:
                    ToggleFullscreen();
                    break;
                case Key.Left when _focus != null:
                    MoveFocus(-1);
                    break;
                case Key.Right when _focus != null:
                    MoveFocus(1);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            if (e.ButtonState == MouseButtonState.Pressed && !_fullscreen)
            {
                try { DragMove(); } catch { /* botão já solto */ }
            }
        }

        void Add_Click(object sender, RoutedEventArgs e) => App.Current.OpenEditor(null, this);
        void Manage_Click(object sender, RoutedEventArgs e) => App.Current.OpenManage();
        void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
        void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

        void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            // fechar = esconder na bandeja (Sair fica no menu da bandeja)
            e.Cancel = true;
            if (_fullscreen) ToggleFullscreen();
            CloseFocus(restart: false);
            Hide();
            UpdatePlayback();
        }

        void ToggleMaximize()
        {
            if (_fullscreen) return;
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        void OnWindowStateChanged()
        {
            // sem borda nativa, a janela maximizada passa um pouco da tela: compensa com margem
            Root.Margin = WindowState == WindowState.Maximized && !_fullscreen ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
            MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
            MaxBtn.ToolTip = WindowState == WindowState.Maximized ? "Restaurar" : "Maximizar";
            if (WindowState != WindowState.Minimized && !_fullscreen) _restoreState = WindowState;
            UpdatePlayback();
        }

        /// <summary>Tela cheia no monitor onde a janela está: some o cabeçalho, só o vídeo.</summary>
        void ToggleFullscreen()
        {
            if (!_fullscreen)
            {
                _restoreState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
                _restoreBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
                _fullscreen = true;
                var screen = WinForms.Screen.FromHandle(new WindowInteropHelper(this).Handle).Bounds;
                var source = PresentationSource.FromVisual(this);
                var m = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var topLeft = m.Transform(new Point(screen.Left, screen.Top));
                var size = m.Transform(new Point(screen.Width, screen.Height));
                WindowState = WindowState.Normal;
                ResizeMode = ResizeMode.NoResize;
                HeaderBar.Visibility = Visibility.Collapsed;
                Body.Margin = new Thickness(0);
                Root.Margin = new Thickness(0);
                Left = topLeft.X; Top = topLeft.Y; Width = size.X; Height = size.Y;
                Topmost = true;
                FullBtn.ToolTip = "Sair da tela cheia (Esc)";
            }
            else
            {
                _fullscreen = false;
                Topmost = false;
                ResizeMode = ResizeMode.CanResize;
                HeaderBar.Visibility = Visibility.Visible;
                Body.Margin = new Thickness(12, 0, 12, 12);
                Left = _restoreBounds.Left; Top = _restoreBounds.Top; Width = _restoreBounds.Width; Height = _restoreBounds.Height;
                WindowState = _restoreState;
                OnWindowStateChanged();
                FullBtn.ToolTip = "Tela cheia (F11)";
            }
        }

        // ----- prints da documentação

        internal void ShowDemo(System.Collections.Generic.IList<(Camera camera, BitmapSource? image, CameraState state, string status)> demo, string? focusId)
        {
            _demo = true;
            App.Current.CamerasChanged -= Rebuild;
            CloseFocus(restart: false);
            foreach (var t in _tiles) t.Player.Dispose();
            _tiles.Clear();
            foreach (var (camera, image, state, status) in demo)
            {
                var p = new CameraPlayer(Dispatcher);
                if (image != null) p.ShowStill(image); else p.ShowStatus(state, status);
                _tiles.Add(new CameraTile(camera, p));
            }
            EmptyPanel.Visibility = _tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MosaicScroll.Visibility = _tiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ColumnsBox.Visibility = _tiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (focusId != null)
            {
                var (camera, image, _, _) = demo.First(d => d.camera.Id == focusId);
                var p = new CameraPlayer(Dispatcher);
                if (image != null) p.ShowStill(image);
                _focus = new CameraTile(camera, p);
                FocusPanel.DataContext = _focus;
                FocusPanel.Visibility = Visibility.Visible;
                MosaicScroll.Visibility = Visibility.Collapsed;
                ColumnsBox.Visibility = Visibility.Collapsed;
                FocusBar.Opacity = 1; // no print, mostra a barra que normalmente só aparece com o mouse em cima
            }
            int live = _tiles.Count(t => t.Player.IsLive);
            SummaryText.Text = _focus != null ? $"{_tiles.Count} câmeras · vendo {_focus.Name}" : $"{_tiles.Count} câmeras · {live} ao vivo";
            ApplyLayout();
        }

        /// <summary>Players do mosaico (diagnóstico --mosaico-teste).</summary>
        internal System.Collections.Generic.List<(Camera camera, CameraPlayer player)> DebugPlayers()
            => _tiles.Select(t => (t.Camera, t.Player)).ToList();

        internal void SaveImage(string file)
        {
            UpdateLayout();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerInchX;
            double scale = dpi / 96.0;
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth * scale), (int)Math.Ceiling(ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
            bmp.Render(this);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(file);
            enc.Save(fs);
        }
    }
}
