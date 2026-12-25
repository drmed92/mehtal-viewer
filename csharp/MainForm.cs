// The application window, laid out like the NEA's MeshTal Viewer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MehtalViewer
{
    static class Program
    {
        [STAThread]
        static void Main(string[] paths)
        {
            CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;    // 0.5, not 0,5
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(paths));
        }
    }

    /// <summary>One of the two files, A or B, and its controls.</summary>
    sealed class Slot
    {
        public List<Mesh> Meshes = new List<Mesh>();
        public Factors Factors = new Factors();
        public string Name, Title = "";
        public TextBox Path;
        public Button Transform;
        public ListBox List;

        public bool Loaded => Meshes.Count > 0;
        public Mesh Selected => Meshes[Math.Max(List.SelectedIndex, 0)];
    }

    sealed class MainForm : Form
    {
        public const string App = "Mehtal Viewer";
        const string Welcome = "Open a mesh tally file with the ... button.";
        const int SliceView = 0, SurfaceView = 1, BoxView = 2, IsoView = 3;
        const long Large = 300000000;                   // bytes of text, read in several seconds
        static readonly string[] Hints =
        {
            "Left button: move the cross-hair    Right button: pan    Wheel: zoom    Right click: save",
            "Left button: rotate    Right button: move    Wheel: zoom    Right click: save",
        };
        static readonly Dictionary<string, int[]> Povs = new Dictionary<string, int[]>      // the axes across, up and sliced
            { { "TOP (X-Y)", new[] { 0, 1, 2 } }, { "FRONT (X-Z)", new[] { 0, 2, 1 } }, { "SIDE (Y-Z)", new[] { 1, 2, 0 } } };

        readonly Slot[] slots = { new Slot { Name = "A" }, new Slot { Name = "B" } };
        Mesh mesh;                                      // what is displayed
        string message = Welcome;                       // shown instead when there is nothing to display
        string reading;                                 // shown while a file is read
        int group;
        int[] at = new int[3], cut = new int[3];        // the cell of the cross-hair, and the cell boundaries of the 3D view's cut
        double level = 0.3, zoom = 1;
        (double U, double V)? centre;
        Camera camera = new Camera();
        List<double[]> points = new List<double[]>();
        readonly Dictionary<double[], (double, double)> ranges = new Dictionary<double[], (double, double)>();
        (object, float[] Cells, int[] Size) isoTable;

        Bitmap image;
        bool stale = true;
        int detail = 1;                                 // 3D views are drawn coarsely while something moves
        double fullTime = 100;                          // milliseconds that a whole 3D view takes, measured as we go
        ColorScale scale = new ColorScale(0, 1);
        Point mouse;
        bool moved, updating;

        readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill };
        readonly PictureBox display = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.Black, Cursor = Cursors.Cross };
        readonly PictureBox bar = new PictureBox { Dock = DockStyle.Right };
        readonly Slider energy = new Slider { Dock = DockStyle.Right };
        readonly Slider[] sliders = { new Slider(), new Slider(), new Slider() };       // one, or three for the 3D view's cut
        readonly TableLayoutPanel sliderRows = new TableLayoutPanel { Dock = DockStyle.Right, RowCount = 3 };
        readonly Panel right = new Panel { Dock = DockStyle.Right };
        readonly Label status = new Label { Dock = DockStyle.Bottom, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0) };
        readonly Label info = new Label { Dock = DockStyle.Bottom };
        readonly SplitContainer lists = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, TabStop = false };
        readonly Panel operationRow = new Panel { Dock = DockStyle.Top };
        readonly Timer refine = new Timer { Interval = 250 };
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        ComboBox operation, pov, plotAxis, style, colormap;
        CheckBox showErrors, showGrid, custom, perSlice, log;
        TextBox[] bounds;
        NumericUpDown decades;
        TrackBar zoomBar, transparency;
        Button pasteButton;
        Label plotAxisLabel, styleLabel, transparencyLabel;

        public MainForm(string[] paths)
        {
            using (Graphics g = CreateGraphics()) Views.Dpi = g.DpiX / 96;
            Font = SystemFonts.MessageBoxFont;
            Text = App;
            ClientSize = new Size(Px(1040), Px(760));
            Size screen = Screen.PrimaryScreen.WorkingArea.Size;
            Size = new Size(Math.Min(Width, screen.Width), Math.Min(Height, screen.Height));
            StartPosition = FormStartPosition.CenterScreen;

            status.Height = Px(22);
            Controls.AddRange(new Control[] { tabs, BuildRight(), BuildLeft(), status });
            foreach (string name in new[] { "2D Slice", "2D Surf.", "3D View", "3D Iso-surface" }) tabs.TabPages.Add(name);
            tabs.SelectedIndexChanged += (_, __) => ChangeView();

            display.Paint += (_, e) => PaintDisplay(e.Graphics);
            display.Resize += (_, __) => Redraw();
            display.MouseDown += (_, e) => Press(e);
            display.MouseMove += (_, e) => MoveMouse(e);
            display.MouseUp += (_, e) => Release(e);
            display.MouseWheel += (_, e) => Wheel(e);
            refine.Tick += (_, __) => Redraw();
            menu.Items.Add("Save as...", null, (_, __) => Save());
            ShowSlots();
            ChangeView();
            Shown += async (_, __) =>
            {
                for (int i = 0; i < Math.Min(paths.Length, 2); i++) await Open(slots[i], paths[i]);
            };
        }

        // ---------------------------------------------------------------- widgets

        public static int Px(double size) => (int)Math.Round(size * Views.Dpi);

        public static T Place<T>(Control parent, T control, int x, int y, int width, int height = 23) where T : Control
        {
            control.SetBounds(Px(x), Px(y), Px(width), Px(height));
            parent.Controls.Add(control);
            return control;
        }

        public static Label Caption(Control parent, string text, int x, int y, int width) =>
            Place(parent, new Label { Text = text, TextAlign = ContentAlignment.MiddleLeft }, x, y, width);

        public static Button Push(Control parent, string text, int x, int y, int width, Action click)
        {
            Button button = Place(parent, new Button { Text = text, UseVisualStyleBackColor = true }, x, y, width, 25);
            button.Click += (_, __) => click();
            return button;
        }

        public static ComboBox Choice(Control parent, IEnumerable<string> values, int x, int y, int width, Action changed)
        {
            ComboBox box = Place(parent, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }, x, y, width);
            box.Items.AddRange(values.ToArray());
            box.SelectedIndex = 0;
            box.SelectedIndexChanged += (_, __) => changed();
            return box;
        }

        /// <summary>A box to type in, that calls `done` when Enter is pressed.</summary>
        public static TextBox Entry(Control parent, int x, int y, int width, Action done)
        {
            TextBox box = Place(parent, new TextBox(), x, y, width);
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;              // no beep
                done();
            };
            return box;
        }

        CheckBox Check(Control parent, string text, int x, int y, int width)
        {
            CheckBox box = Place(parent, new CheckBox { Text = text }, x, y, width);
            box.CheckedChanged += (_, __) => Redraw();
            return box;
        }

        static TrackBar Track(Control parent, int maximum, int x, int y, int width, Action moved)
        {
            TrackBar bar = Place(parent, new TrackBar { AutoSize = false, Maximum = maximum, LargeChange = 10, TickStyle = TickStyle.None }, x, y, width);
            bar.ValueChanged += (_, __) => moved();
            return bar;
        }

        Control BuildLeft()
        {
            var left = new Panel { Dock = DockStyle.Left, Width = Px(308), Padding = new Padding(Px(4)) };
            GroupBox Group(string title, DockStyle dock, int height) => new GroupBox { Text = title, Dock = dock, Height = Px(height) };

            GroupBox files = Group("Files", DockStyle.Top, 77);
            for (int i = 0; i < 2; i++)
            {
                Slot slot = slots[i];
                Caption(files, slot.Name + ":", 4, 20 + 27 * i, 22);
                slot.Path = Entry(files, 26, 20 + 27 * i, 226, async () => await Open(slot, slot.Path.Text.Trim(' ', '"')));
                Push(files, "...", 256, 19 + 27 * i, 36, () => Browse(slot));
            }

            GroupBox shown = Group("Display", DockStyle.Fill, 0);
            shown.Padding = new Padding(Px(6), Px(3), Px(6), Px(3));
            var buttons = new Panel { Dock = DockStyle.Top, Height = Px(27) };
            for (int i = 0; i < 2; i++)
            {
                Slot slot = slots[i];
                slot.Transform = Push(buttons, $"XForm {slot.Name} coord.", 116 * i, 1, 112, () => EditTransform(slot));
                slot.List = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
                slot.List.SelectedIndexChanged += (_, __) => ShowTally();
                (i == 0 ? lists.Panel1 : lists.Panel2).Controls.Add(slot.List);
            }
            operationRow.Height = Px(28);
            Caption(operationRow, "Show:", 0, 1, 40);
            operation = Choice(operationRow, Mesh.Operations, 42, 1, 110, ShowTally);
            info.Height = Px(50);
            shown.Controls.AddRange(new Control[] { lists, operationRow, buttons, info });

            GroupBox data = Group("Data", DockStyle.Bottom, 48);
            pasteButton = Push(data, "Paste X,Y,Z,Value data", 64, 17, 172, Paste);

            GroupBox view = Group("View", DockStyle.Bottom, 154);
            Caption(view, "PoV:", 6, 19, 100);
            pov = Choice(view, Povs.Keys, 110, 19, 182, () => { ResetZoom(); UpdateSliders(); });
            Caption(view, "Zoom:", 6, 46, 100);
            zoomBar = Track(view, 100, 104, 47, 146, () =>
            {
                if (updating) return;
                zoom = Math.Pow(30, zoomBar.Value / 100.0);
                if (zoomBar.Value == 0) centre = null;
                Redraw();
            });
            Push(view, "Fit", 252, 45, 40, () => { camera = new Camera(); ResetZoom(); });
            showErrors = Check(view, "Show Rel.Err.", 9, 73, 110);
            showGrid = Check(view, "Show grid", 122, 73, 110);
            plotAxisLabel = Caption(view, "Plot horiz. axis:", 6, 100, 104);
            plotAxis = Choice(view, new[] { "X", "Y", "Z", "Energy" }, 110, 100, 182, () => Redraw());
            styleLabel = Caption(view, "3D render:", 6, 100, 104);
            style = Choice(view, new[] { "SURFACE", "LEGO_PLOT", "FLYING_SURFACE" }, 110, 100, 182, () => Redraw());
            transparencyLabel = Caption(view, "3D transparency:", 6, 127, 104);
            transparency = Track(view, 95, 104, 128, 194, () => Redraw(true));

            GroupBox color = Group("Color scale", DockStyle.Bottom, 127);
            colormap = Choice(color, ColorScale.Colormaps.Keys, 8, 20, 284, () => Redraw());
            custom = Check(color, "Custom bounds:", 9, 48, 122);
            bounds = new[] { Entry(color, 132, 48, 73, () => Redraw()), Entry(color, 219, 48, 73, () => Redraw()) };
            Caption(color, "-", 206, 48, 12);
            foreach (TextBox box in bounds) box.Leave += (_, __) => Redraw();
            perSlice = Check(color, "Per slice color scale", 9, 74, 250);
            log = Check(color, "Log color scale", 9, 100, 122);
            decades = Place(color, new NumericUpDown { DecimalPlaces = 1, Increment = 0.5m, Minimum = 0.1m, Maximum = 30, Value = 2 }, 132, 100, 60);
            decades.ValueChanged += (_, __) => Redraw();
            Caption(color, "decades", 196, 99, 60);

            left.Controls.AddRange(new Control[] { shown, data, view, color, files });      // the last ones are docked first
            return left;
        }

        Control BuildRight()
        {
            bar.Width = TextRenderer.MeasureText("8.64121E-7", Font).Width;
            sliderRows.Width = Px(26) + TextRenderer.MeasureText("100.0 keV", Font).Width;
            bar.Paint += (_, e) => PaintBar(e.Graphics);
            bar.Resize += (_, __) => bar.Invalidate();
            energy.Moved += index => { group = index; Redraw(true); };
            for (int i = 0; i < 3; i++)
            {
                int which = i;
                sliders[i].Dock = DockStyle.Fill;
                sliders[i].Margin = Padding.Empty;
                sliders[i].Moved += index => Slide(which, index);
                sliderRows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                sliderRows.Controls.Add(sliders[i], 0, i);
            }
            right.Padding = new Padding(Px(2), Px(24), Px(6), Px(2));
            right.Controls.AddRange(new Control[] { sliderRows, energy, bar });
            SetEnergies(new[] { "" });
            return right;
        }

        /// <summary>Labels the energy slider, and makes room for them.</summary>
        void SetEnergies(string[] labels)
        {
            energy.Set(labels, group);
            energy.Width = Math.Max(sliderRows.Width, Px(26) + labels.Max(label => TextRenderer.MeasureText(label, Font).Width));
            right.Width = bar.Width + energy.Width + sliderRows.Width + right.Padding.Horizontal;
        }

        // ---------------------------------------------------------------- files and tallies

        async void Browse(Slot slot)
        {
            using (var dialog = new OpenFileDialog { Title = "Mesh tally file " + slot.Name, Filter = "All files|*.*" })
                if (dialog.ShowDialog(this) == DialogResult.OK) await Open(slot, dialog.FileName);
        }

        /// <summary>Asks before a file that takes a while to read.</summary>
        bool Accept(string path)
        {
            long bytes = MeshFile.TextSize(path);
            if (bytes < Large) return true;
            string size = bytes < 1000000000 ? $"{bytes / 1e6:F0} MB" : $"{bytes / 1e9:F1} GB", name = System.IO.Path.GetFileName(path);
            if (name.Length > 60) name = name.Substring(0, 57) + "...";
            using (var dialog = new Form
            {
                Text = App, Font = Font, ClientSize = new Size(Px(400), Px(128)), StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
            })
            {
                Place(dialog, new PictureBox { Image = SystemIcons.Warning.ToBitmap() }, 16, 20, 40, 40);
                Place(dialog, new Label { UseMnemonic = false, Text = $"{name} is a large file: {size} of text.\n\nIt might take some time to open." },
                      64, 18, 324, 66);
                Button open = Push(dialog, "Open", 216, 92, 80, () => { }), cancel = Push(dialog, "Cancel", 304, 92, 80, () => { });
                (open.DialogResult, cancel.DialogResult) = (DialogResult.OK, DialogResult.Cancel);
                (dialog.AcceptButton, dialog.CancelButton) = (open, cancel);
                return dialog.ShowDialog(this) == DialogResult.OK;
            }
        }

        /// <summary>While a file is read, the window can be moved or closed, but its controls do nothing.</summary>
        async Task<T> WaitFor<T>(string path, Func<T> work)
        {
            Control focused = ActiveControl;
            void Show(string text)
            {
                reading = text;
                foreach (Control part in Controls) part.Enabled = text == null;
                UseWaitCursor = text != null;
                display.Invalidate();
            }
            Show($"Reading {path} ...");
            try { return await Task.Run(work); }
            finally
            {
                Show(null);
                focused?.Select();
            }
        }

        /// <summary>Loads a file into a slot; an empty path unloads it.</summary>
        async Task Open(Slot slot, string path)
        {
            string title = "";
            var meshes = new List<Mesh>();
            if (path != "")
            {
                try
                {
                    if (!Accept(path)) return;
                    meshes = await WaitFor(path, () => MeshFile.Open(path, out title));
                }
                catch (Exception error)                 // whatever is wrong with the file, say so and carry on
                {
                    string problem = error is OutOfMemoryException ? "Not enough memory." : error.Message;
                    MessageBox.Show(this, $"Cannot open {path}\n\n{problem}", App, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }
            (slot.Meshes, slot.Title, slot.Factors) = (meshes, title, new Factors());
            slot.Path.Text = path;
            slot.Path.Select(path.Length, 0);
            slot.List.BeginUpdate();
            updating = true;
            slot.List.Items.Clear();
            slot.List.Items.AddRange(meshes.Select(m => m.Name).ToArray());
            if (slot.Loaded) slot.List.SelectedIndex = 0;
            updating = false;
            slot.List.EndUpdate();
            Text = string.Join(" / ", slots.Select(s => s.Title).Where(t => t != "").Distinct().DefaultIfEmpty(App));
            if (Text != App) Text += " - " + App;
            ShowSlots();
            ShowTally();
        }

        /// <summary>Shows the controls of the files that are loaded.</summary>
        void ShowSlots()
        {
            bool a = slots[0].Loaded || !slots[1].Loaded, b = slots[1].Loaded;
            slots[0].Transform.Visible = a;
            slots[1].Transform.Visible = b;
            lists.Panel1Collapsed = !a;
            lists.Panel2Collapsed = !b;
            operationRow.Visible = a && b;
        }

        /// <summary>Displays what is selected in the lists.</summary>
        void ShowTally()
        {
            if (updating) return;
            Mesh before = mesh;
            mesh = null;
            message = Welcome;
            ranges.Clear();
            isoTable = default;
            Cursor = Cursors.WaitCursor;
            try
            {
                Mesh[] picked = slots.Where(s => s.Loaded).Select(s => s.Selected.Transform(s.Factors)).ToArray();
                if (picked.Length > 0) mesh = picked.Length == 2 ? Mesh.Combine(picked[0], picked[1], operation.Text) : picked[0];
            }
            catch (Exception error) { message = error is OutOfMemoryException ? "Not enough memory for this tally." : error.Message; }
            Cursor = Cursors.Default;
            if (mesh == null)
            {
                info.Text = message == Welcome ? "" : message;
                Redraw();
                return;
            }
            if (!mesh.SameCells(before))
            {
                at = mesh.Sizes.Select(n => n / 2).ToArray();
                cut = mesh.Sizes.Select(n => n / 2).ToArray();
                ResetZoom();
            }
            if (before?.Groups.Length != mesh.Groups.Length) group = mesh.Groups.Length - 1;
            string Span(double[][] arrays)
            {
                double low = arrays.Min(a => Range(a).Low), high = arrays.Max(a => Range(a).High);
                return low <= high ? $"[{Format.Number(low)} , {Format.Number(high)}]" : "-";
            }
            info.Text = $"{string.Join("x", mesh.Sizes)}\nValues range = {Span(mesh.Values)}\nRel.Err. range = {Span(mesh.Errors)}";
            SetEnergies(mesh.Groups.Select(g => string.Join("\n", Regex.Split(g.ToString(), " - ").Reverse())).ToArray());
            UpdateSliders();
            Redraw();
        }

        void EditTransform(Slot slot)
        {
            if (!slot.Loaded || slot.Selected.Problem != null) return;
            using (var dialog = new TransformDialog(slot, ShowTally)) dialog.ShowDialog(this);
        }

        /// <summary>Overlays X, Y, Z, value rows from the clipboard as dots; a second click removes them.</summary>
        void Paste()
        {
            if (points.Count > 0) points = new List<double[]>();
            else
            {
                string text = "";
                try { text = Clipboard.GetText(); }
                catch (System.Runtime.InteropServices.ExternalException) { }    // another program is busy with it
                foreach (string line in text.Split('\n'))
                {
                    // Where columns are separated otherwise, a comma can only be a decimal one.
                    string row = line.Contains('\t') || line.Contains(';') ? line.Replace(',', '.') : line;
                    double[] numbers = Regex.Split(row.Trim(), @"[\s;,]+").Take(4).Select(Parse).ToArray();
                    if (numbers.Length == 4 && numbers.All(Usable)) points.Add(numbers);    // not a heading
                }
                if (points.Count == 0)
                    MessageBox.Show(this, "Copy rows of X, Y, Z and value first, from a spreadsheet or a text file.", App);
            }
            pasteButton.Text = points.Count > 0 ? "Remove X,Y,Z,Value data" : "Paste X,Y,Z,Value data";
            Redraw();
        }

        /// <summary>The number that a text holds, or NaN.</summary>
        public static double Parse(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : double.NaN;

        public static bool Usable(double number) => Math.Abs(number) < 1e150;       // not NaN either

        // ---------------------------------------------------------------- what is displayed

        int View => Math.Max(tabs.SelectedIndex, 0);    // Windows says -1 until the tabs are on the screen

        /// <summary>The mesh axes shown across, shown up, and sliced.</summary>
        int[] Axes => Povs[pov.Text];

        /// <summary>The values, or their errors, of the current energy bin.</summary>
        double[] Data => showErrors.Checked && View != IsoView ? mesh.Errors[group] : mesh.Values[group];

        /// <summary>The current slice, with the axis shown up varying fastest.</summary>
        double[] Cells()
        {
            int[] axes = Axes, cell = (int[])at.Clone();
            double[] data = Data, cells = new double[mesh.Size(axes[0]) * mesh.Size(axes[1])];
            for (int i = 0; i < cells.Length; i++)
            {
                cell[axes[0]] = i / mesh.Size(axes[1]);
                cell[axes[1]] = i % mesh.Size(axes[1]);
                cells[i] = data[mesh.Index(cell[0], cell[1], cell[2])];
            }
            return cells;
        }

        /// <summary>The lowest and highest of some values, which are remembered; low > high if there are none.</summary>
        (double Low, double High) Range(double[] values)
        {
            if (ranges.TryGetValue(values, out var known)) return known;
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            foreach (double value in values)
            {
                if (value < low) low = value;
                if (value > high) high = value;
            }
            return ranges[values] = (low, high);
        }

        ColorScale CurrentScale()
        {
            double[] data = Data;
            var (low, high) = Range(data);
            if (perSlice.Checked && (View == SliceView || View == SurfaceView))
            {
                double[] cells = Cells().Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).ToArray();
                (low, high) = (cells.Min(), cells.Max());
            }
            if (!(low <= high)) (low, high) = (0, 1);
            double? depth = log.Checked ? (double)decades.Value : (double?)null;
            double from = Parse(bounds[0].Text), to = Parse(bounds[1].Text);
            if (custom.Checked && from < to)
            {
                (low, high) = (from, to);
                if (log.Checked && low > 0) depth = Math.Log10(high / low);
            }
            return new ColorScale(low, high, colormap.Text, depth);
        }

        IEnumerable<double[]> SlicePoints()
        {
            int[] axes = Axes;
            double low = mesh.Edges[axes[2]][at[axes[2]]], high = mesh.Edges[axes[2]][at[axes[2]] + 1];
            return points.Where(p => p[axes[2]] >= low && p[axes[2]] <= high).Select(p => new[] { p[axes[0]], p[axes[1]], p[3] });
        }

        Frame SliceFrame() => new Frame(SliceSize(display.ClientSize), mesh.Edges[Axes[0]], mesh.Edges[Axes[1]], zoom, centre);

        /// <summary>The part of the display that the slice takes, the rest being for the plot under it.</summary>
        static Size SliceSize(Size size) => new Size(size.Width, size.Height - (int)Math.Min(160 * Views.Dpi, size.Height * 0.35));

        /// <summary>The current view as an image.</summary>
        Bitmap Picture(Size size, int detail = 1)
        {
            int[] axes = Axes;
            double[] u = mesh.Edges[axes[0]], v = mesh.Edges[axes[1]], w = mesh.Edges[axes[2]];
            Bitmap picture;
            string extra;
            if (View == SliceView)
            {
                picture = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
                Size top = SliceSize(size), under = new Size(size.Width, size.Height - top.Height);
                (double, double) Middle(double[] a, int i, double[] b, int j) => ((a[i] + a[i + 1]) / 2, (b[j] + b[j + 1]) / 2);
                using (Bitmap slice = Views.Slice(top, Cells(), u, v, scale, SliceFrame(), Middle(u, at[axes[0]], v, at[axes[1]]), showGrid.Checked, SlicePoints()))
                using (Bitmap plot = Plot(under))
                using (Graphics g = Graphics.FromImage(picture))
                {
                    g.DrawImage(slice, new Rectangle(Point.Empty, top));
                    g.DrawImage(plot, new Rectangle(new Point(0, top.Height), under));
                }
                return picture;
            }
            if (View == SurfaceView)
            {
                picture = Views.Surface(size, Cells(), u, v, "" + "XYZ"[axes[0]] + "XYZ"[axes[1]], scale, camera, style.Text,
                                        1 - transparency.Value / 100.0, showGrid.Checked, SlicePoints(), detail);
                extra = $"{"XYZ"[axes[2]]}: [{Format.Number(w[at[axes[2]]])},{Format.Number(w[at[axes[2]] + 1])}]";
            }
            else if (View == BoxView)
            {
                picture = Views.Box(size, Data, mesh, scale, camera, cut, points, detail);
                string[] cuts = mesh.Edges.Select((e, axis) => Format.Number(e[cut[axis]])).ToArray();
                extra = $"Cut: X > {cuts[0]}, Y < {cuts[1]}, Z > {cuts[2]}";
            }
            else
            {
                object key = (group, scale.Low, scale.High, scale.Log);
                if (!key.Equals(isoTable.Item1)) isoTable = (key, Views.IsoTable(Data, mesh, scale, out int[] cells), cells);
                picture = Views.Iso(size, isoTable.Cells, isoTable.Size, mesh, scale, level, camera, points, detail, 1 - transparency.Value / 100.0);
                extra = $"Threshold: {Format.Number(scale.Value(level))}";
            }
            string[] lines = { mesh.Name, mesh.Info, "E: " + mesh.Groups[group], extra };
            using (Graphics g = Views.Paint(picture)) Views.Text(g, string.Join("\n", lines.Where(line => line != "")), 8, 4, Color.White);
            return picture;
        }

        /// <summary>The values through the cross-hair, along the chosen axis.</summary>
        Bitmap Plot(Size size)
        {
            double? depth = scale.Log ? Math.Log10(scale.High / scale.Low) : (double?)null;
            string quantity = showErrors.Checked ? "Rel.Err." : "Value";
            if (plotAxis.Text == "Energy")
            {
                int[] bins = Enumerable.Range(0, mesh.Groups.Length).Where(g => mesh.Groups[g].IsEnergy).ToArray();
                double[] energies = bins.Take(1).Select(g => mesh.Groups[g].Low).Concat(bins.Select(g => mesh.Groups[g].High)).ToArray();
                if (Mesh.Possible(energies) && energies.Last() > 0)
                {
                    double[][] all = showErrors.Checked ? mesh.Errors : mesh.Values;
                    return Views.Plot(size, energies, bins.Select(g => all[g][mesh.Index(at[0], at[1], at[2])]).ToArray(),
                                      Array.IndexOf(bins, group), "Energy", quantity, true, depth);
                }
                var nothing = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Views.Paint(nothing))
                {
                    g.Clear(Color.White);
                    Views.Text(g, "This tally has no plain energy bins.", 8, 8, Color.Black);
                }
                return nothing;
            }
            int axis = plotAxis.SelectedIndex;
            int[] cell = (int[])at.Clone();
            double[] line = Enumerable.Range(0, mesh.Size(axis)).Select(i =>
            {
                cell[axis] = i;
                return Data[mesh.Index(cell[0], cell[1], cell[2])];
            }).ToArray();
            return Views.Plot(size, mesh.Edges[axis], line, at[axis], plotAxis.Text + " (cm)", quantity, false, depth);
        }

        /// <summary>Has the view drawn once all clicks and turns of the wheel are dealt with.</summary>
        void Redraw(bool moving = false)
        {
            refine.Stop();
            detail = moving && View != SliceView ? Math.Max(1, (int)Math.Ceiling(Math.Sqrt(fullTime / 40))) : 1;
            stale = true;
            display.Invalidate();
        }

        void PaintDisplay(Graphics g)
        {
            Size size = display.ClientSize;
            if (size.Width < 50 || size.Height < 50) return;
            if (stale)
            {
                stale = false;
                image?.Dispose();
                image = null;
                if (mesh != null)
                    try
                    {
                        scale = CurrentScale();
                        Stopwatch watch = Stopwatch.StartNew();
                        image = Picture(size, detail);
                        if (detail > 1) refine.Start();
                        else if (View != SliceView) fullTime = watch.ElapsedMilliseconds;
                    }
                    catch (Exception error)             // an error box would come back at every redraw
                    {
                        message = "This view cannot be drawn.\n\n" + error.GetBaseException().Message;
                    }
                bar.Invalidate();
            }
            if (image != null && reading == null) g.DrawImage(image, new Rectangle(Point.Empty, image.Size));
            else TextRenderer.DrawText(g, reading ?? message, Font, new Rectangle(Point.Empty, size), Color.White,
                                       TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }

        void PaintBar(Graphics g)
        {
            if (mesh == null) return;
            int w = bar.Width, h = bar.Height, line = Font.Height;
            for (int y = 0; y < h; y++)
                using (var pen = new Pen(Color.FromArgb(ColorScale.Pack(scale.Colors[255 - 255 * y / h]))))
                    g.DrawLine(pen, 0, y, w, y);
            int free = 0;                               // where there is room for the next label
            foreach (double tick in Enumerable.Reverse(scale.Ticks(Math.Max(3, h / (line + Px(10))))))
            {
                double fraction = scale.Fraction(tick);
                int y = (int)(h - 1 - fraction * (h - 1));
                Vector3 color = scale.Colors[(int)Math.Round(fraction * 255)];
                Color ink = Vector3.Dot(color, new Vector3(0.3f, 0.59f, 0.11f)) > 90 ? Color.Black : Color.White;
                using (var pen = new Pen(ink)) g.DrawLine(pen, 0, y, w, y);
                int top = y > line ? y - line : y + 1;
                if (top < free) continue;
                TextRenderer.DrawText(g, Format.Number(tick), Font, new Point(0, top), ink);
                free = top + line;
            }
        }

        // ---------------------------------------------------------------- controls

        /// <summary>Shows the controls that go with the selected view.</summary>
        void ChangeView()
        {
            tabs.TabPages[View].Controls.Add(display);
            plotAxis.Visible = plotAxisLabel.Visible = zoomBar.Enabled = View == SliceView;
            style.Visible = styleLabel.Visible = View == SurfaceView;
            transparency.Visible = transparencyLabel.Visible = View == SurfaceView || View == IsoView;
            pov.Enabled = showGrid.Enabled = perSlice.Enabled = View == SliceView || View == SurfaceView;
            showErrors.Enabled = View != IsoView;
            for (int i = 1; i < 3; i++)
            {
                sliders[i].Visible = View == BoxView;
                sliderRows.RowStyles[i].Height = View == BoxView ? 100 : 0;
            }
            status.Text = Hints[Math.Min(View, 1)];
            UpdateSliders();
            Redraw();
        }

        void UpdateSliders()
        {
            if (mesh == null) return;
            if (View == BoxView)
                for (int axis = 0; axis < 3; axis++)
                    sliders[axis].Set(mesh.Edges[axis].Select(e => $"{"XYZ"[axis]} {Format.Number(e)}").ToArray(), cut[axis]);
            else if (View == IsoView) sliders[0].Set(Enumerable.Repeat("", 201).ToArray(), (int)Math.Round(level * 200));
            else
            {
                string[] edges = mesh.Edges[Axes[2]].Select(Format.Number).ToArray();
                sliders[0].Set(edges.Skip(1).Select((high, i) => high + "\n" + edges[i]).ToArray(), at[Axes[2]]);
            }
        }

        void Slide(int which, int index)
        {
            if (mesh == null) return;
            if (View == BoxView) cut[which] = Math.Min(index, mesh.Size(which));
            else if (View == IsoView) level = Math.Max(index, 1) / 200.0;
            else at[Axes[2]] = Math.Min(index, mesh.Size(Axes[2]) - 1);
            Redraw(true);
        }

        void ResetZoom()
        {
            zoom = 1;
            centre = null;
            SetZoomBar();
            Redraw();
        }

        void SetZoomBar()
        {
            updating = true;
            zoomBar.Value = (int)Math.Round(100 * Math.Log(zoom, 30));
            updating = false;
        }

        // ---------------------------------------------------------------- mouse

        void Press(MouseEventArgs e)
        {
            display.Focus();
            mouse = e.Location;
            moved = false;
            MoveMouse(e);
        }

        void MoveMouse(MouseEventArgs e)
        {
            if (mesh == null) return;
            int dx = e.X - mouse.X, dy = e.Y - mouse.Y;
            if (View == SliceView && e.Button != MouseButtons.Right)
            {
                if (e.Button == MouseButtons.Left && mouse.Y < SliceSize(display.ClientSize).Height)    // not in the plot
                {
                    if (CellAt(e.X, e.Y, true) is int[] cell) (at[Axes[0]], at[Axes[1]]) = (cell[0], cell[1]);
                    Redraw(true);
                }
                Hover(e);
                return;
            }
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            moved |= Math.Abs(dx) + Math.Abs(dy) > 3;
            if (!moved) return;
            mouse = e.Location;
            if (View == SliceView)
            {
                Frame frame = SliceFrame();
                centre = (frame.U - dx / frame.PerCm, frame.V + dy / frame.PerCm);
            }
            else if (e.Button == MouseButtons.Left)
            {
                camera.Azimuth -= 0.4 * dx;
                camera.Elevation = Math.Min(Math.Max(camera.Elevation + 0.4 * dy, -90), 90);
            }
            else
            {
                double size = Math.Min(display.Width, display.Height);
                camera.Dx = Math.Min(Math.Max(camera.Dx + dx / size, -50), 50);
                camera.Dy = Math.Min(Math.Max(camera.Dy + dy / size, -50), 50);
            }
            Redraw(true);
        }

        void Wheel(MouseEventArgs e)
        {
            if (mesh == null) return;
            double turns = e.Delta / 120.0;
            if (View == SliceView)
            {
                var (u, v) = SliceFrame().ToMesh(e.X, e.Y);
                zoom = Math.Min(Math.Max(zoom * Math.Pow(1.2, turns), 1), 30);
                Frame frame = SliceFrame();
                var (x, y) = frame.ToMesh(e.X, e.Y);            // keep the same point under the mouse
                centre = zoom > 1 ? (frame.U + u - x, frame.V + v - y) : ((double, double)?)null;
                SetZoomBar();
            }
            else camera.Zoom = Math.Min(Math.Max(camera.Zoom * Math.Pow(1.1, turns), 0.05), 50);
            Redraw(true);
        }

        void Release(MouseEventArgs e)
        {
            if (mesh != null && !moved && e.Button == MouseButtons.Right) menu.Show(display, e.Location);
        }

        /// <summary>The cell of the slice under a screen position, or null outside of it unless clipped.</summary>
        int[] CellAt(int x, int y, bool clip = false)
        {
            var (u, v) = SliceFrame().ToMesh(x, y);
            int Cell(double[] edges, double at) => clip && at < edges[0] ? 0 : clip && at >= edges.Last() ? edges.Length - 2 : Mesh.Find(edges, at);
            int i = Cell(mesh.Edges[Axes[0]], u), j = Cell(mesh.Edges[Axes[1]], v);
            return i < 0 || j < 0 ? null : new[] { i, j };
        }

        /// <summary>Writes the position and the value under the mouse in the status bar.</summary>
        void Hover(MouseEventArgs e)
        {
            int[] cell = e.Y < SliceSize(display.ClientSize).Height ? CellAt(e.X, e.Y) : null;
            if (cell == null)
            {
                status.Text = Hints[0];
                return;
            }
            int[] where = (int[])at.Clone();
            (where[Axes[0]], where[Axes[1]]) = (cell[0], cell[1]);
            int index = mesh.Index(where[0], where[1], where[2]);
            string place = string.Join("   ", mesh.Edges.Select((edges, axis) =>
                $"{"XYZ"[axis]}: [{Format.Number(edges[where[axis]])}, {Format.Number(edges[where[axis] + 1])}]"));
            status.Text = $"{place}      Value = {Format.Number(mesh.Values[group][index])}      Rel.Err. = {Format.Number(mesh.Errors[group][index])}";
        }

        void Save()
        {
            using (var dialog = new SaveFileDialog { Filter = "PNG image|*.png", DefaultExt = "png" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (Bitmap picture = Picture(display.ClientSize)) picture.Save(dialog.FileName, ImageFormat.Png);
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, $"Cannot save the image.\n\n{error.Message}", App, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
    }

    /// <summary>A vertical slider with one position per label, the first at the bottom.</summary>
    sealed class Slider : Control
    {
        public event Action<int> Moved;
        string[] labels = { "" };
        int index;

        public Slider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        public void Set(string[] labels, int index)
        {
            (this.labels, this.index) = (labels, index);
            Invalidate();
        }

        void Go(int to)
        {
            to = Math.Min(Math.Max(to, 0), labels.Length - 1);
            if (to == index) return;
            index = to;
            Invalidate();
            Moved?.Invoke(to);
        }

        static int Px(double size) => MainForm.Px(size);
        int Margins => Font.Height + 4;                 // room for half a label above and below
        int Length => Height - 2 * Margins;

        void Drag(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) Go((int)Math.Round((double)(Height - Margins - e.Y) / Math.Max(Length, 1) * (labels.Length - 1)));
        }

        protected override void OnMouseDown(MouseEventArgs e) { Focus(); Drag(e); }
        protected override void OnMouseMove(MouseEventArgs e) => Drag(e);
        protected override void OnMouseWheel(MouseEventArgs e) => Go(index + Math.Sign(e.Delta));
        protected override bool IsInputKey(Keys key) => key == Keys.Up || key == Keys.Down || base.IsInputKey(key);
        protected override void OnKeyDown(KeyEventArgs e) => Go(index + (e.KeyCode == Keys.Up ? 1 : e.KeyCode == Keys.Down ? -1 : 0));
        protected override void OnGotFocus(EventArgs e) => Invalidate();
        protected override void OnLostFocus(EventArgs e) => Invalidate();

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int bottom = Height - Margins, last = labels.Length - 1, line = Font.Height;        // which is slow to ask for
            double gap = last > 0 ? (double)Length / last : Length;
            int every = Math.Max(1, (int)Math.Ceiling((2 * line + 4) / Math.Max(gap, 0.01)));
            var groove = new Rectangle(Px(8), bottom - Length, Px(4), Math.Max(Length, 0));
            g.FillRectangle(Brushes.Gainsboro, groove);
            g.DrawRectangle(Pens.DarkGray, groove);
            for (int i = 0; i <= last; i++)
            {
                bool near = Math.Abs(i - index) * gap < 2 * line;       // the current position always has its label
                if (labels[i] == "" || i != index && (near || i % every != 0)) continue;
                int y = (int)(bottom - i * gap);
                g.DrawLine(Pens.Gray, Px(20), y, Px(24), y);
                TextRenderer.DrawText(g, labels[i], Font, new Rectangle(Px(24), y - line, Width, 2 * line), ForeColor,
                                      TextFormatFlags.VerticalCenter | (labels[i].Contains("\n") ? 0 : TextFormatFlags.SingleLine));
            }
            int at = (int)(bottom - index * gap);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var blue = new SolidBrush(Color.FromArgb(0, 120, 215)))
                g.FillPolygon(blue, new[] { new Point(Px(3), at - Px(6)), new Point(Px(13), at - Px(6)), new Point(Px(19), at), new Point(Px(13), at + Px(6)), new Point(Px(3), at + Px(6)) });
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        }
    }

    /// <summary>Edits the transforms x' = a x + b of one file.</summary>
    sealed class TransformDialog : Form
    {
        readonly Slot slot;
        readonly Mesh original;
        readonly Action changed;
        readonly ComboBox axis;
        readonly TextBox a, b;
        readonly TextBox[] olds = new TextBox[2], news = new TextBox[2];
        readonly ListView table = new ListView { View = View.Details, HeaderStyle = ColumnHeaderStyle.Nonclickable, FullRowSelect = true };

        public TransformDialog(Slot slot, Action changed)
        {
            (this.slot, this.changed, original) = (slot, changed, slot.Selected);
            Text = $"XForm {slot.Name} coord.";
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(MainForm.Px(456), MainForm.Px(334));

            GroupBox top = MainForm.Place(this, new GroupBox { Text = "X' = a X + b" }, 8, 6, 190, 112);
            axis = MainForm.Choice(top, Factors.Names, 10, 22, 170, Display);
            MainForm.Caption(top, "a =", 10, 50, 26);
            a = MainForm.Entry(top, 38, 50, 142, Apply);
            MainForm.Caption(top, "b =", 10, 78, 26);
            b = MainForm.Entry(top, 38, 78, 142, Apply);

            GroupBox helper = MainForm.Place(this, new GroupBox { Text = "Helper" }, 8, 126, 190, 134);
            MainForm.Caption(helper, "X", 44, 18, 30);
            MainForm.Caption(helper, "X'", 132, 18, 30);
            for (int i = 0; i < 2; i++)
            {
                olds[i] = MainForm.Entry(helper, 10, 42 + 27 * i, 82, Compute);
                news[i] = MainForm.Entry(helper, 98, 42 + 27 * i, 82, Compute);
            }
            MainForm.Push(helper, "Compute a and b", 10, 98, 170, Compute);

            MainForm.Push(this, "Apply", 8, 300, 190, Apply);
            Button close = MainForm.Push(this, "Close", 372, 300, 76, Close);
            CancelButton = close;                       // Escape closes
            MainForm.Place(this, table, 208, 12, 240, 280);
            foreach (string title in new[] { "X", "X'" }) table.Columns.Add(title, MainForm.Px(108), HorizontalAlignment.Right);
            Display();
        }

        /// <summary>What the transform applies to: the cell edges, the energies or the range of values.</summary>
        double[] Positions()
        {
            if (axis.SelectedIndex < 3) return original.Edges[axis.SelectedIndex];
            if (axis.SelectedIndex == 3)
                return original.Groups.Where(g => g.IsEnergy).SelectMany(g => new[] { g.Low, g.High }).Distinct().OrderBy(e => e).ToArray();
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            foreach (double[] cells in original.Values)
                foreach (double value in cells)
                {
                    if (value < low) low = value;
                    if (value > high) high = value;
                }
            return low <= high ? new[] { low, high } : new double[0];
        }

        void Display()
        {
            int which = axis.SelectedIndex;
            double[] positions = Positions();
            string Text(double value) => value.ToString("G10", CultureInfo.InvariantCulture);
            a.Text = Text(slot.Factors.A[which]);
            b.Text = Text(slot.Factors.B[which]);
            if (positions.Length > 0)
                for (int i = 0; i < 2; i++)
                {
                    double x = i == 0 ? positions.First() : positions.Last();
                    olds[i].Text = Text(x);
                    news[i].Text = Text(slot.Factors.Apply(which, x));
                }
            table.BeginUpdate();
            table.Items.Clear();
            table.Items.AddRange(positions.Select(x => new ListViewItem(new[] { Format.Number(x), Format.Number(slot.Factors.Apply(which, x)) })).ToArray());
            table.EndUpdate();
        }

        void Complain(string problem) => MessageBox.Show(this, problem, MainForm.App, MessageBoxButtons.OK, MessageBoxIcon.Error);

        void Apply()
        {
            double newA = MainForm.Parse(a.Text), newB = MainForm.Parse(b.Text);
            int which = axis.SelectedIndex;
            if (!MainForm.Usable(newA) || !MainForm.Usable(newB)) Complain("Please enter numbers.");
            else if (newA == 0) Complain("a cannot be 0.");
            else
            {
                var (oldA, oldB) = (slot.Factors.A[which], slot.Factors.B[which]);
                (slot.Factors.A[which], slot.Factors.B[which]) = (newA, newB);
                try { original.Transform(slot.Factors); }
                catch (System.IO.InvalidDataException problem)
                {
                    (slot.Factors.A[which], slot.Factors.B[which]) = (oldA, oldB);
                    Complain(problem.Message);
                    return;
                }
                Display();
                changed();
            }
        }

        void Compute()
        {
            double x1 = MainForm.Parse(olds[0].Text), x2 = MainForm.Parse(olds[1].Text), y1 = MainForm.Parse(news[0].Text), y2 = MainForm.Parse(news[1].Text);
            if (!new[] { x1, x2, y1, y2 }.All(MainForm.Usable)) Complain("Please enter numbers.");
            else if (x1 == x2 || y1 == y2) Complain("The two rows must have different values.");
            else
            {
                double slope = (y2 - y1) / (x2 - x1);
                a.Text = slope.ToString("G10", CultureInfo.InvariantCulture);
                b.Text = (y1 - slope * x1).ToString("G10", CultureInfo.InvariantCulture);
                Apply();
            }
        }
    }
}
