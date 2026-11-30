using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("round")]
[assembly: System.Reflection.AssemblyProduct("round")]
[assembly: System.Reflection.AssemblyDescription("Analisi dello spazio su disco")]

namespace Round
{
    internal sealed class MainWindow : Form, IMessageFilter
    {
        private readonly ComboBox drives = new ComboBox();
        private readonly Button scan, back, overview, details, reload, theme;
        private readonly Label capacity, used, free, pathLabel, heading, chartFoot, status;
        private readonly Ring ring = new Ring();
        private sealed class FileList : ListView
        {
            internal FileList() { DoubleBuffered = true; }
        }
        private readonly ListView table = new FileList();
        private readonly ImageList dots = new ImageList();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 300 };
        private const int MaxSearchResults = 1000;
        private readonly TextBox search = new TextBox();
        private readonly System.Windows.Forms.Timer searchDelay = new System.Windows.Forms.Timer { Interval = 250 };
        private List<Entry> found;
        private volatile int searchVersion;
        private bool Searching { get { return found != null; } }
        private readonly Stack<Entry> trail = new Stack<Entry>();
        private readonly ToolTip hints = new ToolTip();
        private List<Entry> rows = new List<Entry>();
        private Dictionary<Entry, Color> colors = new Dictionary<Entry, Color>();
        private readonly HashSet<Entry> excluded = new HashSet<Entry>();
        private readonly Dictionary<Entry, long> reductions = new Dictionary<Entry, long>();
        private readonly Dictionary<Entry, List<Entry>> ordered = new Dictionary<Entry, List<Entry>>();
        private int hoveredRow = -1;
        private int selectedRow = -1;
        private bool ascending;
        private CancellationTokenSource cancellation;
        private Scanner scanner;
        private ScanResult result;
        private Entry folder, unknown;
        private string rootPath, currentPath, idleStatus;
        private long totalBytes, freeBytes, viewTotal;
        private bool loading, validVolume;
        private DateTime finished;

        internal MainWindow()
        {
            Text = "round · Analisi del disco";
            using (var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("round.ico"))
            using (var icon = new Icon(stream, 48, 48))
                Icon = (Icon)icon.Clone();
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1160, 700);
            MinimumSize = new Size(780, 560);
            BackColor = Style.Canvas;
            ForeColor = Style.Ink;
            Font = Style.Font(10, false);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;

            var layout = Grid(1, 5);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 71));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            Controls.Add(layout);

            var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Style.Header, Tag = "brand" };
            var mark = new PictureBox();
            mark.Paint += delegate(object sender, PaintEventArgs e) { e.Graphics.DrawIcon(Icon, mark.ClientRectangle); };
            mark.SetBounds(19, 14, 48, 48);
            var brand = LabelOf("round", 21, true);
            brand.Dock = DockStyle.None;
            brand.ForeColor = Color.White; brand.SetBounds(70, 12, 148, 50);
            header.Controls.AddRange(new Control[] { mark, brand });
            layout.Controls.Add(header, 0, 0);

            var toolbar = Grid(5, 1);
            toolbar.Tag = "surface"; toolbar.Padding = new Padding(22, 13, 22, 13);
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 215));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 156));
            toolbar.Controls.Add(LabelOf("Unità", 10, true), 0, 0);
            drives.DropDownStyle = ComboBoxStyle.DropDownList; drives.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            drives.Font = Style.Font(11, false); drives.AccessibleName = "Unità di archiviazione";
            drives.FlatStyle = FlatStyle.Flat;
            drives.DrawMode = DrawMode.OwnerDrawFixed;
            drives.ItemHeight = drives.Font.Height + 4;
            drives.DrawItem += delegate(object sender, DrawItemEventArgs e) {
                bool selected = (e.State & DrawItemState.Selected) != 0 && drives.DroppedDown;
                Color background = selected ? Style.Accent : Style.Surface;
                using (var brush = new SolidBrush(background)) e.Graphics.FillRectangle(brush, e.Bounds);
                if (e.Index >= 0 && e.Index < drives.Items.Count)
                    TextRenderer.DrawText(e.Graphics, drives.Items[e.Index].ToString(), drives.Font, e.Bounds,
                        selected ? Color.White : Style.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                e.DrawFocusRectangle();
            };
            toolbar.Controls.Add(drives, 1, 0);
            reload = ButtonOf("Aggiorna", false); toolbar.Controls.Add(reload, 2, 0);
            theme = ButtonOf("Tema chiaro", false); theme.Dock = DockStyle.None;
            theme.Anchor = AnchorStyles.Right; theme.Size = new Size(115, 38);
            toolbar.Controls.Add(theme, 3, 0);
            scan = ButtonOf("Analizza unità", true); toolbar.Controls.Add(scan, 4, 0);
            layout.Controls.Add(toolbar, 0, 1);

            var metrics = Grid(3, 1);
            metrics.Padding = new Padding(19, 12, 19, 9);
            for (int i = 0; i < 3; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
            capacity = AddMetric(metrics, 0, "Capacità totale");
            used = AddMetric(metrics, 1, "Spazio occupato");
            free = AddMetric(metrics, 2, "Spazio libero");
            layout.Controls.Add(metrics, 0, 2);

            var body = new SplitContainer { Dock = DockStyle.Fill, Margin = new Padding(19, 0, 19, 5),
                SplitterWidth = 9, Size = new Size(1100, 400), SplitterDistance = 390,
                Panel1MinSize = 160, Panel2MinSize = 400, FixedPanel = FixedPanel.Panel1 };
            layout.Controls.Add(body, 0, 3);
            var chart = Card(2);
            chart.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            chart.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            ring.Dock = DockStyle.Fill; chart.Controls.Add(ring, 0, 0);
            chartFoot = LabelOf("", 9, false);
            chartFoot.TextAlign = ContentAlignment.MiddleCenter;
            chart.Controls.Add(chartFoot, 0, 1); body.Panel1.Controls.Add(chart);

            var listing = Card(3);
            listing.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            listing.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            listing.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var navigation = Grid(3, 1);
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 144));
            heading = LabelOf("Panoramica unità", 13, true);
            back = ButtonOf("←  Risali", false);
            overview = ButtonOf("Panoramica", false);
            navigation.Controls.Add(heading, 0, 0); navigation.Controls.Add(back, 1, 0);
            navigation.Controls.Add(overview, 2, 0);
            listing.Controls.Add(navigation, 0, 0);
            pathLabel = LabelOf("", 9, false); pathLabel.ForeColor = Style.Muted;
            var pathRow = Grid(2, 1);
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 240));
            pathRow.Controls.Add(pathLabel, 0, 0);
            search.Anchor = AnchorStyles.Left | AnchorStyles.Right; search.Font = Style.Font(10, false);
            search.BorderStyle = BorderStyle.FixedSingle; search.AccessibleName = "Cerca file e cartelle";
            search.Enabled = false; search.Tag = "surface";
            search.HandleCreated += delegate { SendMessage(search.Handle, 0x1501, new IntPtr(1), "Cerca file e cartelle…"); };
            search.TextChanged += delegate { searchDelay.Stop(); searchDelay.Start(); };
            search.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Escape && search.TextLength > 0) { search.Clear(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Enter) { searchDelay.Stop(); RunSearch(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Down && rows.Count > 0)
                {
                    table.Focus(); table.SelectedIndices.Clear(); table.SelectedIndices.Add(0); e.SuppressKeyPress = true;
                }
            };
            searchDelay.Tick += delegate { searchDelay.Stop(); RunSearch(); };
            hints.SetToolTip(search, "Cerca per nome in tutta l'unità analizzata (Ctrl+F). Esc per tornare alla cartella.");
            pathRow.Controls.Add(search, 1, 0);
            listing.Controls.Add(pathRow, 0, 1);
            table.Dock = DockStyle.Fill; table.Margin = Padding.Empty; table.BorderStyle = BorderStyle.None;
            table.View = View.Details; table.FullRowSelect = true; table.MultiSelect = false;
            table.HeaderStyle = ColumnHeaderStyle.Clickable; table.VirtualMode = true;
            table.HideSelection = false; table.AccessibleName = "Elementi ordinati per spazio occupato";
            dots.ImageSize = new Size(16, 34); dots.ColorDepth = ColorDepth.Depth32Bit;
            foreach (var c in Style.Colors.Concat(new[] { Style.Rest, Style.Unknown }))
            {
                var bmp = new Bitmap(16, 34);
                using (var g = Graphics.FromImage(bmp))
                using (var brush = new SolidBrush(c)) {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(brush, 2, 11, 12, 12);
                }
                dots.Images.Add(c.ToArgb().ToString(), bmp);
            }
            table.SmallImageList = dots;
            table.Font = Style.Font(11, false);
            table.Columns.Add("Nome"); table.Columns.Add("Su disco", 110, HorizontalAlignment.Right);
            table.Columns.Add("Quota", 82, HorizontalAlignment.Right);
            table.Columns.Add("Ultimo accesso", 175, HorizontalAlignment.Left);
            table.Columns.Add("Tag", 108);
            table.OwnerDraw = true;
            table.DrawColumnHeader += DrawHeader;
            table.DrawSubItem += DrawCell;
            table.MouseDown += ToggleCheckbox;
            table.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Space && table.SelectedIndices.Count > 0 && result != null && !Searching)
                { ToggleEntry(rows[table.SelectedIndices[0]]); e.SuppressKeyPress = true; }
            };
            table.ColumnClick += delegate(object sender, ColumnClickEventArgs e) {
                if (e.Column == 1 && result != null && cancellation == null) ToggleOrder();
            };
            table.MouseMove += delegate(object sender, MouseEventArgs e) { HoverAt(e.Location); };
            table.MouseLeave += delegate { HighlightRow(-1); };
            table.MouseWheel += delegate { BeginInvoke((Action)(() => HoverAt(table.PointToClient(Cursor.Position)))); };
            table.RetrieveVirtualItem += Retrieve;
            var folderMenu = new ContextMenuStrip();
            var explore = folderMenu.Items.Add("Apri in Esplora file");
            explore.Click += delegate {
                string target = folderMenu.Tag as string;
                if (target == null) return;
                try {
                    if (Directory.Exists(target)) System.Diagnostics.Process.Start("explorer.exe", "\"" + target + "\"");
                    else if (File.Exists(target)) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + target + "\"");
                    else SetStatus("Elemento non disponibile: " + target);
                }
                catch (System.ComponentModel.Win32Exception ex) { SetStatus(ex.Message); }
            };
            table.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button != MouseButtons.Right || result == null || cancellation != null) return;
                var hit = table.HitTest(e.Location).Item;
                if (hit == null || hit.Index < 0 || hit.Index >= rows.Count) return;
                var item = rows[hit.Index];
                if (item == unknown) return;
                explore.Text = item.Children != null ? "Apri in Esplora file" : "Mostra in Esplora file";
                table.SelectedIndices.Clear();
                table.SelectedIndices.Add(hit.Index);
                folderMenu.Tag = ChildPath(item);
                folderMenu.Show(table, e.Location);
            };
            table.Disposed += delegate { folderMenu.Dispose(); };
            table.Resize += delegate { ResizeColumns(); };
            table.ItemActivate += delegate { if (table.SelectedIndices.Count > 0) Open(rows[table.SelectedIndices[0]]); };
            table.SelectedIndexChanged += delegate {
                var index = table.SelectedIndices;
                selectedRow = index.Count > 0 ? index[0] : -1;
                table.Invalidate();
                if (cancellation != null) return;
                if (index.Count > 0 && index[0] < rows.Count && result != null && rows[index[0]] != unknown)
                {
                    var item = rows[index[0]];
                    SetStatus(ChildPath(item) + "   ·   " + Style.Num(item.Bytes) + " B");
                }
                else if (idleStatus != null && cancellation == null) SetStatus(idleStatus);
            };
            listing.Controls.Add(table, 0, 2); body.Panel2.Controls.Add(listing);

            var foot = Grid(2, 1); foot.Padding = new Padding(23, 0, 20, 5);
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
            status = LabelOf("", 9, false); status.ForeColor = Style.Muted;
            foot.Controls.Add(status, 0, 0);
            details = ButtonOf("Dettagli analisi", false); foot.Controls.Add(details, 1, 0);
            layout.Controls.Add(foot, 0, 4);
            drives.SelectedIndexChanged += delegate { if (!loading) SelectDrive(); };
            reload.Click += delegate { LoadDrives(); };
            scan.Click += delegate { if (cancellation != null) CancelScan(); else StartScan(); };
            back.Click += delegate { GoUp(); };
            overview.Click += delegate {
                if (result == null || cancellation != null) return;
                trail.Clear(); folder = result.Root; currentPath = rootPath; ClearSearch(); ShowFolder();
            };
            KeyPreview = true;
            KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyData == (Keys.Control | Keys.F) && search.Enabled) { search.Focus(); search.SelectAll(); e.SuppressKeyPress = true; }
            };
            theme.Click += delegate {
                Style.Dark = !Style.Dark; ApplyTheme();
                try { Microsoft.Win32.Registry.SetValue(ThemeKey, "Dark", Style.Dark ? 1 : 0); }
                catch (System.Security.SecurityException) { } catch (UnauthorizedAccessException) { } catch (IOException) { }
            };
            details.Click += delegate { ShowDetails(); };
            ring.Describe = item => { var info = Describe(item); return info.Tag + " - " + info.Text; };
            ring.Choose = delegate(Slice part) { if (part.Item != null) Open(part.Item); };
            timer.Tick += delegate {
                if (scanner != null && !cancellation.IsCancellationRequested)
                    SetStatus("Analisi in corso  ·  " + Style.Num(Interlocked.Read(ref scanner.Visited)) + " elementi  ·  " + scanner.Current);
            };
            FormClosing += delegate { if (cancellation != null) cancellation.Cancel(); timer.Stop(); };
            Style.Dark = true;
            try { Style.Dark = !Equals(Microsoft.Win32.Registry.GetValue(ThemeKey, "Dark", 1), 0); }
            catch (System.Security.SecurityException) { } catch (UnauthorizedAccessException) { } catch (IOException) { }
            ApplyTheme();
            Shown += delegate { Application.AddMessageFilter(this); LoadDrives(); };
            hints.SetToolTip(back, "Risali di un livello (MOUSE4)");
        }

        public bool PreFilterMessage(ref Message message)
        {
            const int buttonDown = 0x020B, buttonUp = 0x020C, doubleClick = 0x020D;
            if (message.Msg != buttonDown && message.Msg != buttonUp && message.Msg != doubleClick) return false;
            if (((message.WParam.ToInt64() >> 16) & 0xffff) != 1 || ActiveForm != this) return false;
            var target = Control.FromChildHandle(message.HWnd);
            if (target == null || target.FindForm() != this) return false;
            if (message.Msg == buttonUp && back.Enabled) GoUp();
            return true;
        }

        private const string ThemeKey = @"HKEY_CURRENT_USER\Software\round";
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private static void ThemeTitle(Form window)
        {
            int dark = Style.Dark ? 1 : 0;
            DwmSetWindowAttribute(window.Handle, 20, ref dark, sizeof(int));
        }

        private void ApplyTheme()
        {
            BackColor = Style.Canvas; ForeColor = Style.Ink;
            theme.Text = Style.Dark ? "Tema chiaro" : "Tema scuro";
            ApplyColors(this);
            ThemeTitle(this);
            Invalidate(true);
        }

        private void ApplyColors(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (Equals(c.Tag, "brand")) continue;
                if (Equals(c.Tag, "surface") || c == table || c == ring || c == drives)
                    c.BackColor = c == table && Style.Dark ? Color.Black : Style.Surface;
                if (c is Button)
                {
                    c.BackColor = c == scan ? Style.Accent : Style.ButtonFace;
                    c.ForeColor = c == scan ? Color.White : Style.Ink;
                }
                else c.ForeColor = c == chartFoot || c == pathLabel || c == status || Equals(c.Tag, "muted") ? Style.Muted : Style.Ink;
                ApplyColors(c);
            }
        }

        private void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var brush = new SolidBrush(Style.ButtonFace)) e.Graphics.FillRectangle(brush, e.Bounds);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            if (e.Header.TextAlign == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
            TextRenderer.DrawText(e.Graphics, e.Header.Text, table.Font, Rectangle.Inflate(e.Bounds, -4, 0), Style.Ink, flags);
        }

        private void HoverAt(Point point)
        {
            ListViewHitTestInfo hit = table.ClientRectangle.Contains(point) ? table.HitTest(point) : null;
            HighlightRow(hit == null || hit.Item == null ? -1 : hit.Item.Index);
        }

        private void HighlightRow(int index)
        {
            if (index < 0 || index >= rows.Count || cancellation != null) index = -1;
            if (index == hoveredRow) return;
            hoveredRow = index;
            if (index < 0)
            {
                ring.Highlight(null);
                chartFoot.Text = "";
                return;
            }
            Entry item = rows[index];
            ring.Highlight(item);
            chartFoot.Text = item.Name + "  ·  " + Style.Size(item.Bytes) + "  ·  " + Share(item) + Environment.NewLine + Describe(item).Text;
        }

        private static TableLayoutPanel Grid(int columns, int rows)
        {
            return new TableLayoutPanel { ColumnCount = columns, RowCount = rows, Dock = DockStyle.Fill, Margin = Padding.Empty };
        }
        private static TableLayoutPanel Card(int rows)
        {
            var p = Grid(1, rows); p.Tag = "surface"; p.Padding = new Padding(14, 9, 14, 8); p.Margin = new Padding(4);
            return p;
        }
        private static Label LabelOf(string text, float size, bool bold)
        {
            return new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                Font = Style.Font(size, bold), AutoEllipsis = true, UseMnemonic = false, Margin = Padding.Empty };
        }
        private static Button ButtonOf(string text, bool primary)
        {
            var b = new Button { Text = text, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
                BackColor = primary ? Style.Accent : Color.FromArgb(231, 238, 244),
                ForeColor = primary ? Color.White : Style.Ink, Font = Style.Font(10, primary), Margin = new Padding(3, 3, 3, 3) };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }
        private static Label AddMetric(TableLayoutPanel grid, int col, string title)
        {
            var box = Card(2); box.Padding = new Padding(14, 6, 10, 5);
            box.RowStyles.Add(new RowStyle(SizeType.Percent, 42)); box.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            var label = LabelOf(title, 9, false); label.Tag = "muted";
            var value = LabelOf("—", 18, true);
            box.Controls.Add(label, 0, 0); box.Controls.Add(value, 0, 1); grid.Controls.Add(box, col, 0);
            return value;
        }
        private void ResizeColumns()
        {
            if (table.Columns.Count != 5) return;
            int padding = TextRenderer.MeasureText("MM", table.Font).Width;
            string[] samples = { "", "999,99 GiB", "100%", "29/11/2026 23:59", "Non attribuito" };
            int available = table.ClientSize.Width;
            for (int i = 1; i < samples.Length; i++)
            {
                int width = Math.Max(TextRenderer.MeasureText(samples[i], table.Font).Width,
                    TextRenderer.MeasureText(table.Columns[i].Text, table.Font).Width) + padding;
                if (table.Columns[i].Width != width) table.Columns[i].Width = width;
                available -= width;
            }
            int nameWidth = Math.Max(padding * 8, available);
            if (table.Columns[0].Width != nameWidth) table.Columns[0].Width = nameWidth;
        }
        private void SetStatus(string value) { status.Text = value; hints.SetToolTip(status, value); }
        private sealed class Volume
        {
            internal string Path, Name;
            public override string ToString() { return Name; }
        }
        private void LoadDrives()
        {
            string previous = rootPath;
            loading = true; drives.Items.Clear();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        string label = drive.VolumeLabel;
                        drives.Items.Add(new Volume { Path = drive.Name, Name = drive.Name + (label.Length == 0 ? "" : "    " + label) });
                    }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                if (drives.Items.Count > 0)
                {
                    var previousDrive = drives.Items.Cast<Volume>().FirstOrDefault(x => x.Path == previous);
                    drives.SelectedItem = previousDrive ?? drives.Items[0];
                }
            }
            finally { loading = false; }
            SelectDrive();
        }
        private void SelectDrive()
        {
            var v = drives.SelectedItem as Volume;
            rootPath = v == null ? null : v.Path;
            currentPath = rootPath; trail.Clear(); result = null; folder = null; unknown = null; ClearSearch();
            excluded.Clear(); reductions.Clear(); ordered.Clear();
            validVolume = false; totalBytes = freeBytes = 0;
            idleStatus = "Seleziona Analizza unità per individuare le cartelle più grandi.";
            try { if (v != null) ReadSpace(); else idleStatus = "Nessuna unità disponibile. Collega un disco e premi Aggiorna."; }
            catch (Exception ex) { idleStatus = ex.Message; }
            ShowPreview(); SetStatus(idleStatus);
        }
        private void ReadSpace()
        {
            var disk = new DriveInfo(rootPath);
            long t = disk.TotalSize, f = disk.TotalFreeSpace;
            totalBytes = t; freeBytes = f; validVolume = true;
        }
        private void UpdateMetrics()
        {
            capacity.Text = validVolume ? Style.Size(totalBytes) : "—";
            used.Text = validVolume ? Style.Size(totalBytes - freeBytes) : "—";
            free.Text = validVolume ? Style.Size(freeBytes) : "—";
            hints.SetToolTip(capacity, Style.Num(totalBytes) + " B");
            hints.SetToolTip(used, Style.Num(totalBytes - freeBytes) + " B");
            hints.SetToolTip(free, Style.Num(freeBytes) + " B");
        }
        private void ShowPreview()
        {
            UpdateMetrics();
            heading.Text = "Panoramica unità"; pathLabel.Text = rootPath ?? "";
            chartFoot.Text = "";
            ring.Caption = "occupati"; ring.CenterBytes = totalBytes - freeBytes;
            var list = new List<Entry>();
            if (validVolume)
            {
                list.Add(new Entry("Spazio occupato", false) { Bytes = totalBytes - freeBytes });
                list.Add(new Entry("Spazio libero", false) { Bytes = freeBytes });
            }
            Populate(list, false);
            details.Enabled = back.Enabled = overview.Enabled = search.Enabled = false; scan.Enabled = validVolume;
        }
        private void CancelScan()
        {
            cancellation.Cancel(); scan.Enabled = false; SetStatus("Interruzione dell’analisi in corso…");
        }
        private async void StartScan()
        {
            string selected = rootPath;
            if (selected == null) return;
            var tokenSource = new CancellationTokenSource();
            cancellation = tokenSource; scanner = new Scanner();
            var worker = scanner;
            HighlightRow(-1);
            ClearSearch(); search.Enabled = false;
            // La tabella resta abilitata: una ListView nativa disabilitata dipinge l'area vuota con lo sfondo chiaro di sistema.
            scan.Text = "Interrompi"; drives.Enabled = reload.Enabled = details.Enabled = back.Enabled = overview.Enabled = ring.Enabled = false;
            ring.SetScanning(true);
            SetStatus("Lettura delle cartelle…"); timer.Start();
            try
            {
                ScanResult completed = await Task.Run(() => worker.Run(selected, tokenSource.Token), tokenSource.Token);
                tokenSource.Token.ThrowIfCancellationRequested();
                if (IsDisposed || Disposing) return;
                ReadSpace();
                result = completed; excluded.Clear(); reductions.Clear(); ordered.Clear(); unknown = null; folder = result.Root; currentPath = rootPath; trail.Clear();
                finished = DateTime.Now;
                idleStatus = "Analisi delle " + finished.ToString("HH:mm") + "  ·  " + Style.Num(result.Files) + " file misurati";
                if (result.Errors > 0) idleStatus += "  ·  " + Style.Num(result.Errors) + " errori di lettura";
                if (result.Reparse > 0) idleStatus += "  ·  Punti di reparse esclusi: " + Style.Num(result.Reparse);
                if (result.Root.Bytes > totalBytes - freeBytes) idleStatus += "  ·  Totali discordanti (vedi dettagli)";
            }
            catch (OperationCanceledException) { idleStatus = "Analisi interrotta." + (result == null ? "" : " È visualizzata l’analisi precedente."); }
            catch (AggregateException ex)
            {
                var inner = ex.Flatten().InnerExceptions;
                if (inner.Count > 0 && inner.All(x => x is OperationCanceledException))
                    idleStatus = "Analisi interrotta." + (result == null ? "" : " È visualizzata l’analisi precedente.");
                else idleStatus = "Analisi non riuscita. " + (inner.Count > 0 ? inner[0].Message : ex.Message);
            }
            catch (Exception ex) { idleStatus = "Analisi non riuscita. " + ex.Message; }
            finally
            {
                timer.Stop(); cancellation = null; scanner = null; tokenSource.Dispose();
                if (!IsDisposed && !Disposing)
                {
                    ring.SetScanning(false);
                    scan.Text = "Analizza unità"; scan.Enabled = drives.Enabled = reload.Enabled = ring.Enabled = true;
                    if (result == null) ShowPreview(); else ShowFolder();
                    SetStatus(idleStatus);
                }
            }
        }
        private void ShowFolder()
        {
            ClearSearch();
            UpdateMetrics();
            List<Entry> entries;
            if (!ordered.TryGetValue(folder, out entries))
            {
                entries = new List<Entry>(folder.Children);
                if (folder == result.Root && totalBytes - freeBytes > folder.Bytes)
                {
                    unknown = new Entry("Spazio non attribuito", false) { Bytes = totalBytes - freeBytes - folder.Bytes };
                    entries.Add(unknown);
                }
                entries.Sort((a, b) => CompareSize(a, b, false));
                ordered.Add(folder, entries);
            }
            chartFoot.Text = "";
            heading.Text = "Cartelle e file";
            pathLabel.Text = currentPath; hints.SetToolTip(pathLabel, currentPath);
            back.Enabled = overview.Enabled = trail.Count > 0; details.Enabled = search.Enabled = true;
            Populate(entries, true);
            SetStatus(idleStatus);
        }
        private static int CompareSize(Entry a, Entry b, bool increasing)
        {
            int n = increasing ? a.Bytes.CompareTo(b.Bytes) : b.Bytes.CompareTo(a.Bytes);
            return n != 0 ? n : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        }

        private void ToggleOrder()
        {
            ascending = !ascending;
            HighlightRow(-1);
            table.BeginUpdate();
            try
            {
                table.SelectedIndices.Clear();
                table.VirtualListSize = 0;
                rows = new List<Entry>(Searching ? found : ordered[folder]);
                if (ascending) rows.Sort((a, b) => CompareSize(a, b, true));
                table.VirtualListSize = rows.Count;
                table.Columns[1].Text = ascending ? "Su disco ↑" : "Su disco ↓";
                if (rows.Count > 0) table.EnsureVisible(0);
            }
            finally { table.EndUpdate(); }
            table.Invalidate();
        }
        private void Populate(List<Entry> entries, bool measured)
        {
            table.BeginUpdate();
            try
            {
                table.VirtualListSize = 0; table.SelectedIndices.Clear();
                rows = measured && ascending ? new List<Entry>(entries) : entries;
                if (measured && ascending) rows.Sort((a, b) => CompareSize(a, b, true));
                table.Columns[1].Text = !measured ? "Su disco" : ascending ? "Su disco ↑" : "Su disco ↓";
                table.VirtualListSize = rows.Count;
                hoveredRow = -1;
                if (!Searching) RefreshChart();
            }
            finally { table.EndUpdate(); }
            if (rows.Count > 0) table.EnsureVisible(0);
            table.Refresh(); ResizeColumns();
        }
        private long VisibleBytes(Entry item)
        {
            long reduction;
            return item.Bytes - (reductions.TryGetValue(item, out reduction) ? reduction : 0);
        }

        private void RefreshChart()
        {
            var entries = result == null ? rows : ordered[folder];
            colors.Clear();
            viewTotal = 0;
            var parts = new List<Slice>();
            for (int i = 0; i < entries.Count; i++)
            {
                Entry item = entries[i];
                Color color = item == unknown ? Style.Unknown : Style.Colors[i % Style.Colors.Length];
                colors[item] = color;
                if (excluded.Contains(item)) continue;
                long bytes = VisibleBytes(item);
                viewTotal += bytes;
                if (bytes > 0 || item.LogicalBytes > 0)
                    parts.Add(new Slice(item.Name, bytes, color, result != null ? item : null) { Source = item });
            }
            ring.CenterBytes = result == null ? totalBytes - freeBytes : viewTotal;
            ring.Caption = "";
            ring.SetData(parts, viewTotal);
            ring.Highlight(null);
        }

        private void ToggleCheckbox(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.X < 0 || e.X >= 34 || result == null || cancellation != null || Searching) return;
            var item = table.HitTest(e.Location).Item;
            if (item != null) ToggleEntry(rows[item.Index]);
        }

        private void ToggleEntry(Entry item)
        {
            if (cancellation != null) return;
            bool removed = excluded.Add(item);
            if (!removed) excluded.Remove(item);
            long delta = VisibleBytes(item) * (removed ? 1 : -1);
            Entry parent = folder;
            foreach (Entry ancestor in trail.Concat(new[] { (Entry)null }))
            {
                long old;
                reductions.TryGetValue(parent, out old);
                reductions[parent] = old + delta;
                if (excluded.Contains(parent) || ancestor == null) break;
                parent = ancestor;
            }
            hoveredRow = -1;
            chartFoot.Text = "";
            RefreshChart();
            table.Invalidate();
        }

        private void DrawCell(object sender, DrawListViewSubItemEventArgs e)
        {
            Entry item = rows[e.ItemIndex];
            bool selected = e.ItemIndex == selectedRow;
            Color background = selected ? Style.ButtonFace : table.BackColor;
            using (var brush = new SolidBrush(background)) e.Graphics.FillRectangle(brush, e.Bounds);
            Rectangle area = Rectangle.Inflate(e.Bounds, -5, 0);
            if (e.ColumnIndex == 0)
            {
                Color color;
                if (result != null && !Searching)
                {
                    var box =new Rectangle(area.X + 3, area.Y + (area.Height - 16) / 2, 16, 16);
                    using (var pen = new Pen(Style.Muted)) e.Graphics.DrawRectangle(pen, box);
                    if (!excluded.Contains(item))
                        using (var pen = new Pen(Style.Ink, 2))
                            e.Graphics.DrawLines(pen, new[] { new Point(box.X + 3, box.Y + 8), new Point(box.X + 7, box.Y + 12), new Point(box.X + 13, box.Y + 4) });
                    area.X += 28; area.Width -= 28;
                }
                if (colors.TryGetValue(item, out color))
                    using (var dot = new SolidBrush(color)) e.Graphics.FillEllipse(dot, area.X, area.Y + (area.Height - 10) / 2, 10, 10);
                area.X += 16; area.Width -= 16;
            }
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            if (e.Header.TextAlign == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
            if (area.Width > 0) TextRenderer.DrawText(e.Graphics, e.SubItem.Text, table.Font, area, Style.Ink, flags);
        }

        private void Retrieve(object sender, RetrieveVirtualItemEventArgs e)
        {
            var item = rows[e.ItemIndex];
            Color color;
            if (!colors.TryGetValue(item, out color)) color = Style.Rest;
            string name = Searching ? RelativePath(item) : item.Name;
            if (item.Children != null) name += @"\";
            if (item.Partial) name += "  (parziale)";
            var li = new ListViewItem(name, dots.Images.IndexOfKey(color.ToArgb().ToString()));
            li.SubItems.Add(Style.Size(item.Bytes)); li.SubItems.Add(Share(item));
            li.SubItems.Add(item.AccessFileTime > 0 && item.AccessFileTime <= 2650467743999999999L
                ? DateTime.FromFileTimeUtc(item.AccessFileTime).ToLocalTime().ToString(result.AccessDateOnly ? "dd/MM/yyyy" : "dd/MM/yyyy HH:mm", Style.Italian) : "—");
            var info = Describe(item);
            li.SubItems.Add(info.Tag);
            e.Item = li;
        }
        private sealed class Description
        {
            internal readonly string Tag, Text;
            internal Description(string tag, string text) { Tag = tag; Text = text; }
        }
        private static readonly Dictionary<string, Description> known = KnownFolders();
        private static Dictionary<string, Description> KnownFolders()
        {
            // Percorsi correnti delle cartelle note documentate in Microsoft Learn, KNOWNFOLDERID.
            var map = new Dictionary<string, Description>(StringComparer.OrdinalIgnoreCase);
            Action<Environment.SpecialFolder, string, string> add = (folderId, tag, text) => {
                string path = Environment.GetFolderPath(folderId);
                if (path.Length > 0) map[path] = new Description(tag, text);
            };
            add(Environment.SpecialFolder.Windows, "Sistema", "Cartella di installazione di Windows.");
            add(Environment.SpecialFolder.System, "Sistema", "Componenti e librerie di sistema di Windows.");
            add(Environment.SpecialFolder.ProgramFiles, "Programmi", "Cartella di installazione delle applicazioni.");
            add(Environment.SpecialFolder.ProgramFilesX86, "Programmi", "Cartella di installazione dei programmi x86.");
            add(Environment.SpecialFolder.UserProfile, "Profilo", "Cartella personale dell'utente corrente.");
            add(Environment.SpecialFolder.LocalApplicationData, "Dati app", "Dati delle applicazioni locali a questo profilo.");
            add(Environment.SpecialFolder.ApplicationData, "Dati app", "Dati e impostazioni delle app nel profilo roaming.");
            add(Environment.SpecialFolder.CommonApplicationData, "Dati app", "Dati delle applicazioni condivisi tra gli utenti.");
            add(Environment.SpecialFolder.MyDocuments, "Documenti", "Cartella Documenti del profilo corrente.");
            add(Environment.SpecialFolder.DesktopDirectory, "Desktop", "File e cartelle del desktop personale.");
            add(Environment.SpecialFolder.MyPictures, "Immagini", "Raccolta personale delle immagini.");
            add(Environment.SpecialFolder.MyMusic, "Musica", "Cartella della musica del profilo corrente.");
            add(Environment.SpecialFolder.MyVideos, "Video", "Cartella dei video del profilo corrente.");
            return map;
        }
        private Description Describe(Entry item)
        {
            if (result == null) return item.Name == "Spazio libero"
                ? new Description("Disponibile", "Spazio che Windows segnala come libero sull'unità.")
                : new Description("Occupato", "Spazio complessivamente in uso secondo Windows.");
            if (item == unknown) return new Description("Non attribuito", "Differenza tra lo spazio occupato e i file misurati. Può includere metadati e percorsi inaccessibili.");
            if (item.Children != null)
            {
                Description info;
                string path = ChildPath(item);
                if (known.TryGetValue(path, out info)) return info;
                if (path.EndsWith(@"\steamapps\common", StringComparison.OrdinalIgnoreCase))
                    return new Description("Giochi", "Percorso tipico delle installazioni dei giochi di Steam.");
                if ((item.Name.Equals("Steam", StringComparison.OrdinalIgnoreCase) || item.Name.Equals("SteamLibrary", StringComparison.OrdinalIgnoreCase))
                    && item.Children.Exists(c => c.Children != null && c.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)))
                    return new Description("Steam", "Installazione o libreria Steam con una cartella steamapps.");
                return new Description("Cartella", "Contiene " + Style.Num(item.Children.Count) + " elementi diretti rilevati. La dimensione include le sottocartelle.");
            }
            string ext = Path.GetExtension(item.Name).ToLowerInvariant();
            switch (ext)
            {
                case ".jpg": case ".jpeg": case ".png": case ".gif": case ".webp": case ".heic": case ".svg":
                    return new Description("Immagine", "File con estensione immagine " + ext + ".");
                case ".mp4": case ".mkv": case ".avi": case ".mov": return new Description("Video", "File video in formato " + ext + ".");
                case ".wav": case ".flac": case ".mp3": case ".ogg": return new Description("Audio", "File audio in formato " + ext + ".");
                case ".zip": case ".rar": case ".7z": case ".tar": case ".gz": return new Description("Archivio", "Archivio di file con estensione " + ext + ".");
                case ".pdf": case ".docx": case ".txt": case ".xlsx": case ".pptx": return new Description("Documento", "Documento con estensione " + ext + ".");
                case ".exe": case ".msi": return new Description("Software", "Programma o pacchetto di installazione Windows.");
                case ".dll": return new Description("Libreria", "Libreria che può essere caricata da un programma.");
                default: return new Description("File", ext.Length == 0 ? "File senza estensione." : "File con estensione " + ext + ".");
            }
        }
        /// <summary>Percorso completo ricostruito risalendo i genitori fino alla radice dell'analisi.</summary>
        private string ChildPath(Entry item)
        {
            if (item.Parent == null) return item.Name;
            return ChildPath(item.Parent).TrimEnd('\\') + "\\" + item.Name;
        }
        private string RelativePath(Entry item)
        {
            if (item.Parent == null) return "";
            string parent = RelativePath(item.Parent);
            return parent.Length == 0 ? item.Name : parent + "\\" + item.Name;
        }
        /// <summary>Quota nella cartella corrente oppure, durante una ricerca, sull'intera analisi.</summary>
        private string Share(Entry item)
        {
            if (Searching) return Style.Percent(item.Bytes, result.Root.Bytes);
            return Style.Percent(excluded.Contains(item) ? 0 : VisibleBytes(item), viewTotal);
        }
        private void Open(Entry item)
        {
            if (cancellation != null || result == null) return;
            if (item == unknown) { ShowDetails(); return; }
            if (Searching)
            {
                // Apre la cartella trovata, oppure la cartella che contiene il file e lo seleziona.
                Entry target = item.Children != null ? item : item.Parent;
                if (target == null) return;
                trail.Clear();
                var ancestors = new List<Entry>();
                for (Entry p = target.Parent; p != null; p = p.Parent) ancestors.Add(p);
                for (int i = ancestors.Count - 1; i >= 0; i--) trail.Push(ancestors[i]);
                folder = target; currentPath = ChildPath(target); ShowFolder();
                int index = rows.IndexOf(item);
                if (index >= 0)
                {
                    table.SelectedIndices.Add(index); table.EnsureVisible(index); table.Focus();
                }
                return;
            }
            if (item.Children != null)
            {
                trail.Push(folder); folder = item; currentPath = ChildPath(item); ShowFolder();
            }
            else ShowText("Dettagli file", ChildPath(item) + Environment.NewLine + Environment.NewLine +
                "Spazio allocato su disco   " + Style.Num(item.Bytes) + " byte" + Environment.NewLine +
                "Quota nella cartella   " + Share(item));
        }
        private void GoUp()
        {
            if (Searching) { ShowFolder(); return; }
            if (trail.Count == 0) return;
            folder = trail.Pop();
            currentPath = trail.Count == 0 ? rootPath : ChildPath(folder);
            ShowFolder();
        }

        private void ClearSearch()
        {
            searchDelay.Stop();
            searchVersion++;
            found = null;
            if (search.TextLength > 0) { search.Text = ""; searchDelay.Stop(); }
        }

        private async void RunSearch()
        {
            if (result == null || cancellation != null) return;
            string query = search.Text.Trim();
            if (query.Length == 0)
            {
                if (Searching) ShowFolder();
                return;
            }
            int version = ++searchVersion;
            Entry root = result.Root;
            SetStatus("Ricerca di “" + query + "”…");
            var matches = await Task.Run(() => {
                var list = new List<Entry>();
                var stack = new Stack<Entry>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    if (version != searchVersion) return null;
                    foreach (Entry child in stack.Pop().Children)
                    {
                        if (child.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) list.Add(child);
                        if (child.Children != null) stack.Push(child);
                    }
                }
                return list;
            });
            if (matches == null || version != searchVersion || IsDisposed || result == null || result.Root != root) return;
            int total = matches.Count;
            matches.Sort((a, b) => CompareSize(a, b, false));
            if (matches.Count > MaxSearchResults) matches.RemoveRange(MaxSearchResults, matches.Count - MaxSearchResults);
            found = matches;
            HighlightRow(-1);
            heading.Text = "Risultati della ricerca";
            pathLabel.Text = total == 0 ? "Nessun elemento contiene “" + query + "”"
                : Style.Num(total) + (total == 1 ? " risultato" : " risultati") + " in " + rootPath
                  + (total > MaxSearchResults ? "  ·  mostrati i " + Style.Num(MaxSearchResults) + " più grandi" : "");
            hints.SetToolTip(pathLabel, pathLabel.Text);
            back.Enabled = overview.Enabled = true;
            Populate(found, true);
            SetStatus(idleStatus);
        }
        private void ShowDetails()
        {
            if (result == null) return;
            long occupied = totalBytes - freeBytes;
            var lines = new List<string> {
                rootPath + "   ·   " + finished.ToString("g", Style.Italian), "",
                "Occupati secondo Windows   " + Style.Num(occupied) + " B",
                "Attribuiti ai file   " + Style.Num(result.Root.Bytes) + " B",
                "Spazio non attribuito   " + Style.Num(Math.Max(0, occupied - result.Root.Bytes)) + " B", "",
                "File misurati   " + Style.Num(result.Files), "Cartelle individuate   " + Style.Num(result.Folders),
                "Errori di lettura   " + Style.Num(result.Errors), "Punti di reparse esclusi   " + Style.Num(result.Reparse),
                "Collegamenti fisici già contati   " + Style.Num(result.Duplicates), "",
                "Le dimensioni indicano i byte allocati dal file system al momento della lettura. " + (result.FromDirectoryListing
                    ? "Sono lette dagli elenchi delle cartelle senza aprire i singoli file: i flussi di dati alternativi non sono inclusi e un file in scrittura può risultare con una dimensione non ancora aggiornata."
                    : "I flussi di dati alternativi sono inclusi sui volumi che li supportano.")
                    + " Un file con più collegamenti fisici è attribuito al primo percorso misurato.",
                "", "Ultimo accesso mostra la data e l’ora locali registrate da Windows. Anche un programma può accedere a un elemento. Il file system può aggiornare questa data in ritardo o conservarne una precedente.",
                "", "Lo spazio non attribuito è la differenza tra l’occupato del volume a fine scansione e i file misurati. Può includere metadati, cartelle protette ed elementi esclusi. Giunzioni, collegamenti simbolici e altri punti di reparse vengono saltati.",
                "", "L’analisi avviene su un disco attivo. Scritture durante la lettura o blocchi condivisi dal file system possono produrre differenze."
            };
            if (result.Root.Bytes > occupied) lines.Add("I byte misurati superano l’occupato di " + Style.Num(result.Root.Bytes - occupied) + " B. Le quote del grafico si riferiscono ai byte misurati.");
            if (result.Examples.Count > 0) { lines.Add(""); lines.Add("Errori di lettura (primi 30)"); lines.AddRange(result.Examples); }
            if (result.SkippedExamples.Count > 0) { lines.Add(""); lines.Add("Punti di reparse esclusi (primi 12)"); lines.AddRange(result.SkippedExamples); }
            ShowText("Dettagli analisi", string.Join(Environment.NewLine, lines));
        }
        private void ShowText(string title, string text)
        {
            using (var dialog = new Form { Text = title, Icon = Icon, ClientSize = new Size(610, 410), MinimumSize = new Size(420, 260),
                StartPosition = FormStartPosition.CenterParent, BackColor = Style.Surface, Font = Font, Padding = new Padding(18) })
            using (var content = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Style.Surface, ForeColor = Style.Ink, Text = text })
            {
                var close = ButtonOf("Chiudi", true); close.Dock = DockStyle.Bottom; close.Height = 36; close.DialogResult = DialogResult.OK;
                dialog.Controls.Add(content); dialog.Controls.Add(close); dialog.CancelButton = close;
                ThemeTitle(dialog); content.Select(0, 0); dialog.ShowDialog(this);
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Application.RemoveMessageFilter(this);
            if (disposing) { timer.Dispose(); searchDelay.Dispose(); hints.Dispose(); }
            base.Dispose(disposing);
            if (disposing) dots.Dispose();
        }
    }

    internal static class Program
    {
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [STAThread] private static void Main()
        {
            SetProcessDPIAware(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow());
        }
    }
}
