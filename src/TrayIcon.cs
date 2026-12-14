using System;
using System.Linq;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SecurityWin
{
    /// <summary>Ícone da bandeja: clique abre o mosaico; botão direito mostra o menu com as câmeras.</summary>
    internal sealed class TrayIcon : IDisposable
    {
        readonly App _app;
        readonly WinForms.NotifyIcon _icon;
        bool _disposed;

        public TrayIcon(App app)
        {
            _app = app;

            var menu = new WinForms.ContextMenuStrip
            {
                Renderer = new DarkRenderer(),
                ShowImageMargin = true,
                Font = new Drawing.Font("Segoe UI", 9.5f)
            };

            var startup = new WinForms.ToolStripMenuItem("Iniciar com o Windows (na bandeja)");
            startup.Click += (_, _) => AutoStart.Set(!AutoStart.IsEnabled());
            var autoUpdate = new WinForms.ToolStripMenuItem("Atualizar automaticamente");
            autoUpdate.Click += (_, _) => _app.ToggleAutoUpdate();
            var version = new WinForms.ToolStripMenuItem("SecurityWin  v" + Updater.CurrentText) { Enabled = false };

            var open = new WinForms.ToolStripMenuItem("Abrir", null, (_, _) => _app.ShowMain());
            open.Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold);

            // itens fixos (as câmeras entram na frente, montadas a cada abertura)
            var fixedItems = new WinForms.ToolStripItem[]
            {
                new WinForms.ToolStripSeparator(),
                open,
                new WinForms.ToolStripMenuItem("Adicionar câmera…", null, (_, _) => { _app.ShowMain(); _app.OpenEditor(null, null); }),
                new WinForms.ToolStripMenuItem("Gerenciar câmeras…", null, (_, _) => _app.OpenManage()),
                new WinForms.ToolStripSeparator(),
                startup,
                autoUpdate,
                new WinForms.ToolStripMenuItem("Procurar atualizações", null, (_, _) => _app.CheckForUpdates()),
                new WinForms.ToolStripMenuItem("Abrir pasta das fotos", null, (_, _) => OpenPhotos()),
                new WinForms.ToolStripSeparator(),
                new WinForms.ToolStripMenuItem("Sair", null, (_, _) => _app.Quit())
            };
            var dynamicItems = new System.Collections.Generic.List<WinForms.ToolStripItem>();

            menu.Opening += (_, _) =>
            {
                startup.Checked = AutoStart.IsEnabled();
                autoUpdate.Checked = App.Settings.AutoUpdate;
                menu.SuspendLayout();
                menu.Items.Clear();
                foreach (var old in dynamicItems) old.Dispose();
                dynamicItems.Clear();
                menu.Items.Add(version); // versão instalada no topo
                var sep = new WinForms.ToolStripSeparator();
                menu.Items.Add(sep);
                dynamicItems.Add(sep);
                try { AddCameras(menu, dynamicItems); }
                catch (Exception ex) { Log.Error(ex); }
                menu.Items.AddRange(fixedItems);
                menu.ResumeLayout();
            };

            _icon = new WinForms.NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "SecurityWin",
                ContextMenuStrip = menu,
                Visible = true
            };
            _icon.MouseClick += (_, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left) _app.ShowMain();
            };
        }

        /// <summary>Seção CÂMERAS: clique abre a câmera em tela grande.</summary>
        void AddCameras(WinForms.ContextMenuStrip menu, System.Collections.Generic.List<WinForms.ToolStripItem> created)
        {
            var header = new WinForms.ToolStripMenuItem("CÂMERAS")
            {
                Enabled = false,
                Font = new Drawing.Font(menu.Font.FontFamily, 8f, Drawing.FontStyle.Bold)
            };
            menu.Items.Add(header);
            created.Add(header);

            var cams = App.Settings.Cameras.Where(c => c.Enabled).ToList();
            if (cams.Count == 0)
            {
                var none = new WinForms.ToolStripMenuItem("Nenhuma câmera ativa") { Enabled = false };
                menu.Items.Add(none);
                created.Add(none);
                return;
            }
            foreach (var c in cams)
            {
                string id = c.Id;
                var item = new WinForms.ToolStripMenuItem(c.Name.Replace("&", "&&"))
                {
                    ShortcutKeyDisplayString = CameraSource.KindName(c.Kind),
                    ToolTipText = CameraSource.Describe(c)
                };
                item.Click += (_, _) => _app.ShowMain(id);
                menu.Items.Add(item);
                created.Add(item);
            }
        }

        static void OpenPhotos()
        {
            string folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SecurityWin");
            System.IO.Directory.CreateDirectory(folder);
            Native.OpenUri(folder);
        }

        static Drawing.Icon LoadIcon()
        {
            try
            {
                var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
                if (res != null)
                {
                    using var s = res.Stream;
                    return new Drawing.Icon(s, WinForms.SystemInformation.SmallIconSize);
                }
            }
            catch (Exception ex) { Log.Error(ex); }
            return Drawing.SystemIcons.Application;
        }

        /// <summary>Balão/notificação do Windows saindo do ícone da bandeja.</summary>
        public void ShowBalloon(string title, string text)
        {
            if (_disposed) return;
            try { _icon.ShowBalloonTip(5000, title, text, WinForms.ToolTipIcon.Info); }
            catch (Exception ex) { Log.Error(ex); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _icon.Visible = false;
            _icon.Dispose();
        }

        // ----- menu escuro (igual ao do NotchyWin e do AudioWin)

        sealed class DarkColors : WinForms.ProfessionalColorTable
        {
            static readonly Drawing.Color Bg = Drawing.Color.FromArgb(30, 30, 32);
            static readonly Drawing.Color Hover = Drawing.Color.FromArgb(52, 52, 57);
            static readonly Drawing.Color Line = Drawing.Color.FromArgb(58, 58, 62);

            public override Drawing.Color ToolStripDropDownBackground => Bg;
            public override Drawing.Color ImageMarginGradientBegin => Bg;
            public override Drawing.Color ImageMarginGradientMiddle => Bg;
            public override Drawing.Color ImageMarginGradientEnd => Bg;
            public override Drawing.Color MenuBorder => Line;
            public override Drawing.Color MenuItemBorder => Hover;
            public override Drawing.Color MenuItemSelected => Hover;
            public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
            public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
            public override Drawing.Color SeparatorDark => Line;
            public override Drawing.Color SeparatorLight => Bg;
            public override Drawing.Color CheckBackground => Bg;
            public override Drawing.Color CheckSelectedBackground => Hover;
            public override Drawing.Color CheckPressedBackground => Hover;
        }

        sealed class DarkRenderer : WinForms.ToolStripProfessionalRenderer
        {
            public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

            protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Drawing.Color.FromArgb(240, 240, 244) : Drawing.Color.FromArgb(140, 140, 146);
                base.OnRenderItemText(e);
            }

            protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
            {
                var r = e.ImageRectangle;
                var g = e.Graphics;
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(10, 132, 255), 2f);
                g.DrawLines(pen, new[]
                {
                    new Drawing.PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
                    new Drawing.PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
                    new Drawing.PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.30f)
                });
            }
        }
    }
}
