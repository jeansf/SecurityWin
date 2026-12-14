using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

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
            if (_dragged) { _dragged = false; return; } // acabou de arrastar: não abrir o editor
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

        // --- Arrastar para reordenar (além das setas) ---
        Point _dragStart;
        bool _mouseDown, _dragged;
        string? _dragId;

        static string? RowId(object sender) => (sender as FrameworkElement)?.DataContext is ManageRow r ? r.Id : null;

        void Row_MouseDown(object sender, MouseButtonEventArgs e)
        {
            _mouseDown = true;
            _dragged = false;
            _dragStart = e.GetPosition(null);
            _dragId = RowId(sender);
        }

        void Row_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_mouseDown || e.LeftButton != MouseButtonState.Pressed || _dragId == null) return;
            var p = e.GetPosition(null);
            if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _mouseDown = false;
            _dragged = true;
            try { DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("camId", _dragId), DragDropEffects.Move); }
            finally { _dragId = null; }
        }

        void Row_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent("camId") ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        void Row_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("camId")) return;
            MoveCameraBefore((string)e.Data.GetData("camId"), RowId(sender));
            e.Handled = true;
        }

        /// <summary>Move a câmera srcId para a posição da dstId (antes dela). dstId nulo = para o fim.</summary>
        void MoveCameraBefore(string srcId, string? dstId)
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

        /// <summary>Exporta as câmeras para um .json portável (senhas em texto; avisa antes).</summary>
        void Export_Click(object sender, RoutedEventArgs e)
        {
            if (App.Settings.Cameras.Count == 0)
            {
                MessageBox.Show(this, "Não há câmeras para exportar.", "Exportar", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var ok = MessageBox.Show(this,
                "O arquivo vai conter as senhas das câmeras em texto legível, para poder ser usado em outro computador. " +
                "Guarde-o em local seguro e não compartilhe.\n\nContinuar?",
                "Exportar configurações", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (ok != MessageBoxResult.OK) return;

            var dlg = new SaveFileDialog
            {
                Title = "Exportar câmeras",
                FileName = "securitywin-cameras.json",
                DefaultExt = ".json",
                Filter = "Configuração do SecurityWin (*.json)|*.json",
                AddExtension = true,
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dlg.FileName, ConfigTransfer.Export(App.Settings));
                MessageBox.Show(this, $"{App.Settings.Cameras.Count} câmera(s) exportada(s) para\n{dlg.FileName}",
                    "Exportar", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                MessageBox.Show(this, "Não foi possível salvar o arquivo.", "Exportar", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Importa câmeras de um .json exportado: substituir todas ou adicionar às atuais.</summary>
        void Import_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Importar câmeras",
                DefaultExt = ".json",
                Filter = "Configuração do SecurityWin (*.json)|*.json|Todos os arquivos (*.*)|*.*",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog(this) != true) return;

            ConfigTransfer.ImportResult imported;
            try
            {
                if (!ConfigTransfer.TryImport(File.ReadAllText(dlg.FileName), out imported) || imported.Cameras.Count == 0)
                {
                    MessageBox.Show(this, "O arquivo não parece ser uma exportação de câmeras do SecurityWin.",
                        "Importar", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                MessageBox.Show(this, "Não foi possível ler o arquivo.", "Importar", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var choice = MessageBox.Show(this,
                $"Importar {imported.Cameras.Count} câmera(s) de \"{Path.GetFileName(dlg.FileName)}\".\n\n" +
                "Sim = substituir todas as câmeras atuais.\n" +
                "Não = adicionar às câmeras atuais.\n" +
                "Cancelar = não fazer nada.",
                "Importar configurações", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;

            if (choice == MessageBoxResult.Yes)
            {
                App.Settings.Cameras.Clear();
                App.Settings.Columns = imported.Columns;
                App.Settings.Transport = imported.Transport;
                App.Settings.BufferMs = imported.BufferMs;
            }
            foreach (var c in imported.Cameras) App.Settings.Cameras.Add(c);
            App.Current.SaveSettings();
            MessageBox.Show(this, $"{imported.Cameras.Count} câmera(s) importada(s).",
                "Importar", MessageBoxButton.OK, MessageBoxImage.Information);
        }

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
