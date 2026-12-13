using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SecurityWin
{
    /// <summary>Linha da lista de câmeras (só exibição; as ações mexem em App.Settings).</summary>
    internal sealed class ManageRow
    {
        public ManageRow(Camera c, int index, int count, bool confirmDelete)
        {
            Id = c.Id;
            Name = c.Name;
            Detail = CameraSource.Describe(c);
            Glyph = CameraSource.Glyph(c.Kind);
            Enabled = c.Enabled;
            CanMoveUp = index > 0;
            CanMoveDown = index < count - 1;
            ConfirmDelete = confirmDelete;
        }

        public string Id { get; }
        public string Name { get; }
        public string Detail { get; }
        public string Glyph { get; }
        public bool Enabled { get; }
        public bool CanMoveUp { get; }
        public bool CanMoveDown { get; }
        public bool ConfirmDelete { get; }
        public string DeleteTip => ConfirmDelete ? "Clique de novo para remover" : "Remover";
    }

    /// <summary>Todas as câmeras cadastradas: ligar/desligar no mosaico, ordem, editar, remover.</summary>
    public partial class ManageWindow : Window
    {
        string? _confirmDeleteId;
        readonly DispatcherTimer _confirmTimer;

        public ManageWindow()
        {
            InitializeComponent();
            _confirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _confirmTimer.Tick += (_, _) => { _confirmTimer.Stop(); _confirmDeleteId = null; Refresh(); };
            foreach (var rb in TransportGroup.Children.OfType<RadioButton>())
                rb.IsChecked = (string)rb.Tag == App.Settings.Transport;
            Loaded += (_, _) => Refresh();
            App.Current.CamerasChanged += OnChanged;
            Closed += (_, _) => App.Current.CamerasChanged -= OnChanged;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Close();
            };
        }

        void OnChanged()
        {
            if (IsLoaded) Refresh();
        }

        void Refresh()
        {
            var all = App.Settings.Cameras;
            string q = Search.Text.Trim();
            var rows = all.Select((c, i) => new ManageRow(c, i, all.Count, c.Id == _confirmDeleteId))
                .Where(r => q.Length == 0
                    || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                    || r.Detail.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                .ToList();

            List.ItemsSource = rows;
            EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = q.Length > 0 ? "Nenhuma câmera encontrada para essa busca."
                : "Nenhuma câmera cadastrada.\nClique em \"Adicionar câmera\" para começar.";

            int on = all.Count(c => c.Enabled);
            CountText.Text = all.Count == 0 ? "Nenhuma câmera"
                : all.Count == 1 ? (on == 1 ? "1 câmera, no mosaico" : "1 câmera, desligada")
                : $"{all.Count} câmeras · {on} no mosaico";
        }

        Camera? Find(object sender) =>
            (sender as FrameworkElement)?.Tag is string id ? App.Settings.Cameras.FirstOrDefault(c => c.Id == id) : null;

        void Row_Click(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is ManageRow row)
            {
                var cam = App.Settings.Cameras.FirstOrDefault(c => c.Id == row.Id);
                if (cam != null) App.Current.OpenEditor(cam, this);
            }
        }

        void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (Find(sender) is not { } cam || sender is not CheckBox cb) return;
            cam.Enabled = cb.IsChecked == true;
            App.Current.SaveSettings();
        }

        void Up_Click(object sender, RoutedEventArgs e) => Move(sender, -1);
        void Down_Click(object sender, RoutedEventArgs e) => Move(sender, 1);

        void Move(object sender, int delta)
        {
            if (Find(sender) is not { } cam) return;
            var list = App.Settings.Cameras;
            int i = list.IndexOf(cam), j = i + delta;
            if (i < 0 || j < 0 || j >= list.Count) return;
            list.RemoveAt(i);
            list.Insert(j, cam);
            App.Current.SaveSettings();
        }

        void Edit_Click(object sender, RoutedEventArgs e)
        {
            if (Find(sender) is { } cam) App.Current.OpenEditor(cam, this);
        }

        /// <summary>Remover pede um segundo clique (o ícone fica vermelho por 3 s).</summary>
        void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (Find(sender) is not { } cam) return;
            _confirmTimer.Stop();
            if (_confirmDeleteId == cam.Id)
            {
                _confirmDeleteId = null;
                App.Settings.Cameras.Remove(cam);
                App.Current.SaveSettings();
                return;
            }
            _confirmDeleteId = cam.Id;
            _confirmTimer.Start();
            Refresh();
        }

        void Add_Click(object sender, RoutedEventArgs e) => App.Current.OpenEditor(null, this);

        void Transport_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || sender is not RadioButton { Tag: string t } || t == App.Settings.Transport) return;
            App.Settings.Transport = t;
            App.Current.SaveSettings(); // reconecta as câmeras com o transporte novo
        }

        void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (IsLoaded) Refresh();
        }

        void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        void Close_Click(object sender, RoutedEventArgs e) => Close();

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
