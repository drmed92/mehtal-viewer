// Draws the views. The 3D ones are ray cast on the processor, all cores at once, so no graphics card,
// OpenGL or Java3D is needed.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MehtalViewer
{
    /// <summary>Maps values to colours, linearly or, with decades, logarithmically below the maximum.</summary>
    sealed class ColorScale
    {
        public static readonly Dictionary<string, Vector3[]> Colormaps = new Dictionary<string, Vector3[]>
        {
            { "RAINBOW", Ramp(0x000080, 0x00ffff, 0x00ff00, 0xffff00, 0xff0000, 0x800000) },
            { "PLUS_MINUS", Ramp(0x00ffff, 0x0000ff, 0x000000, 0xff0000, 0xffff00) },
            { "RED_BLUE", Ramp(0x0000ff, 0xffffff, 0xff0000) },
            { "BLACK_WHITE", Ramp(0x000000, 0xffffff) },
            { "WHITE_BLACK", Ramp(0xffffff, 0x000000) },
        };
        static readonly string[] Centred = { "PLUS_MINUS", "RED_BLUE" };    // these two always have 0 in the middle
        public static readonly int Empty = Color.FromArgb(90, 90, 90).ToArgb();     // cells without a value

        public readonly double Low, High;
        public readonly bool Log;
        public readonly Vector3[] Colors;       // 256 of them, red, green and blue being 0 to 255

        public ColorScale(double low, double high, string colormap = "RAINBOW", double? decades = null)
        {
            Colors = Colormaps[colormap];
            low = Math.Min(Math.Max(low, -1e150), 1e150);       // so that nothing below overflows
            high = Math.Min(Math.Max(high, -1e150), 1e150);
            if (Centred.Contains(colormap))
            {
                high = Math.Max(Math.Abs(low), Math.Abs(high));
                low = -high;
                decades = null;
            }
            if (!(high - low > 1e-150)) high = low + (Math.Abs(low) > 1e-150 ? Math.Abs(low) : 1);      // a constant mesh still needs a range
            double floor = decades == null ? 0 : high / Math.Pow(10, Math.Min(decades.Value, 300));
            Log = floor > 1e-300;
            Low = Log ? floor : low;
            High = high;
        }

        static Vector3[] Ramp(params int[] stops)
        {
            Vector3 Stop(int i) => new Vector3(stops[i] >> 16, stops[i] >> 8 & 255, stops[i] & 255);
            return Enumerable.Range(0, 256).Select(i =>
            {
                float at = i * (stops.Length - 1) / 255f;
                int stop = Math.Min((int)at, stops.Length - 2);
                return Vector3.Lerp(Stop(stop), Stop(stop + 1), at - stop);
            }).ToArray();
        }

        /// <summary>Where a value falls on the scale, from 0 to 1. NaN stays NaN.</summary>
        public double Fraction(double value)
        {
            double at = Log ? Math.Log10(Math.Max(value, Low) / Low) / Math.Log10(High / Low) : (value - Low) / (High - Low);
            return at < 0 ? 0 : at > 1 ? 1 : at;
        }

        public double Value(double fraction) => Log ? Low * Math.Pow(High / Low, fraction) : Low + (High - Low) * fraction;

        public int Argb(double value)
        {
            double at = Fraction(value);
            return double.IsNaN(at) ? Empty : Pack(Colors[(int)Math.Round(at * 255)]);
        }

        /// <summary>A colour already multiplied by its opacity, as one integer.</summary>
        public static int Pack(Vector3 color, float opacity = 1) =>
            (int)(255 * opacity + 0.5f) << 24 | (int)(color.X + 0.5f) << 16 | (int)(color.Y + 0.5f) << 8 | (int)(color.Z + 0.5f);

        /// <summary>Round values along the scale, no more than about `most`.</summary>
        public List<double> Ticks(int most = 20)
        {
            double span = High - Low, slack = 1e-9 * span;
            IEnumerable<double> marks;
            if (Log)
            {
                int first = (int)Math.Floor(Math.Log10(Low)), count = (int)Math.Ceiling(Math.Log10(High)) - first + 1;
                int[] steps = 3 * count <= most ? new[] { 1, 2, 5 } : new[] { 1 };
                marks = Enumerable.Range(first, count).SelectMany(power => steps.Select(m => m * Math.Pow(10, power)));
            }
            else
            {
                double power = Math.Pow(10, Math.Floor(Math.Log10(span / most)));
                double step = power * new[] { 1, 2, 5, 10, 20 }.First(m => span / (m * power) <= most);
                double first = Math.Ceiling(Low / step);
                marks = Enumerable.Range(0, most + 2).Select(i => (first + i) * step);
            }
            return marks.Where(m => m >= Low - slack && m <= High + slack).ToList();
        }
    }

    /// <summary>Places a slice on the screen: at zoom 1 it just fits.</summary>
    sealed class Frame
    {
        public readonly double PerCm, U, V;
        readonly Size size;

        public Frame(Size size, double[] u, double[] v, double zoom = 1, (double U, double V)? centre = null)
        {
            this.size = size;
            PerCm = zoom * Math.Min(size.Width / (u.Last() - u[0]), size.Height / (v.Last() - v[0]));
            (U, V) = centre ?? ((u[0] + u.Last()) / 2, (v[0] + v.Last()) / 2);
        }

        public (double U, double V) ToMesh(double x, double y) => (U + (x - size.Width / 2.0) / PerCm, V - (y - size.Height / 2.0) / PerCm);
        public (double X, double Y) ToScreen(double u, double v) => (size.Width / 2.0 + (u - U) * PerCm, size.Height / 2.0 - (v - V) * PerCm);
    }

    sealed class Camera
    {
        public double Azimuth = -55, Elevation = 30;    // degrees
        public double Zoom = 1, Dx, Dy;                 // shifts are fractions of the view size
    }

    static class Views
    {
        public static float Dpi = 1;                    // Windows display scaling, set by the application

        // ---------------------------------------------------------------- drawing

        public static Bitmap ToBitmap(int[] pixels, Size size, PixelFormat format = PixelFormat.Format32bppRgb)
        {
            var image = new Bitmap(size.Width, size.Height, format);
            BitmapData data = image.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, format);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            image.UnlockBits(data);
            return image;
        }

        public static Graphics Paint(Image image)
        {
            Graphics g = Graphics.FromImage(image);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            return g;
        }

        /// <summary>alongX and alongY say which point of the text goes to x, y: from 0 (left, top) to 1 (right, bottom).
        /// The text is kept inside of a view `within` pixels wide.</summary>
        public static void Text(Graphics g, string text, double x, double y, Color color, double alongX = 0, double alongY = 0,
                                int size = 12, int within = 0)
        {
            using (var font = new Font("Segoe UI", size * Dpi, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            {
                SizeF area = g.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic);
                x -= alongX * area.Width;
                if (within > 0) x = Math.Min(Math.Max(x, 2), within - area.Width - 2);
                g.DrawString(text, font, brush, (float)x, (float)(y - alongY * area.Height), StringFormat.GenericTypographic);
            }
        }

        public static void Dot(Graphics g, double x, double y, int argb)
        {
            if (!(Math.Abs(x) < 1e5 && Math.Abs(y) < 1e5)) return;      // far outside, or NaN: behind the viewer
            foreach (var (radius, color) in new[] { (6, Color.Black), (5, Color.White), (4, Color.FromArgb(argb)) })
                using (var brush = new SolidBrush(color))
                    g.FillEllipse(brush, (float)x - radius * Dpi, (float)y - radius * Dpi, 2 * radius * Dpi, 2 * radius * Dpi);
        }

        // ---------------------------------------------------------------- 2D slice and its plot

        /// <summary>The cells, V varying fastest, as a colour map. Points are (u, v, value).</summary>
        public static Bitmap Slice(Size size, double[] cells, double[] u, double[] v, ColorScale scale, Frame frame,
                                   (double U, double V)? cross = null, bool grid = false, IEnumerable<double[]> points = null)
        {
            int w = size.Width, h = size.Height, outside = Color.FromArgb(240, 240, 240).ToArgb(), dark = Color.FromArgb(40, 40, 40).ToArgb();
            int[] colors = cells.Select(scale.Argb).ToArray(), pixels = new int[w * h];
            int[] across = Enumerable.Range(0, w).Select(x => Mesh.Find(u, frame.ToMesh(x + 0.5, 0).U)).ToArray();
            int[] down = Enumerable.Range(0, h).Select(y => Mesh.Find(v, frame.ToMesh(0, y + 0.5).V)).ToArray();
            var (crossX, crossY) = cross == null ? (-1, -1) : frame.ToScreen(cross.Value.U, cross.Value.V);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = across[x], j = down[y], color = i < 0 || j < 0 ? outside : colors[i * (v.Length - 1) + j];
                    if (grid && (x > 0 && i != across[x - 1] && j >= 0 || y > 0 && j != down[y - 1] && i >= 0)) color = dark;
                    if (x == (int)crossX || y == (int)crossY) color ^= 0x808080;        // stays visible on any colour
                    pixels[y * w + x] = color;
                }
            Bitmap image = ToBitmap(pixels, size);
            using (Graphics g = Paint(image))
                foreach (double[] p in points ?? new double[0][])
                {
                    var (x, y) = frame.ToScreen(p[0], p[1]);
                    Dot(g, x, y, scale.Argb(p[2]));
                }
            return image;
        }

        /// <summary>The step plot under the slice. `edges` bound the bins of `line`, `here` is the current bin or -1.</summary>
        public static Bitmap Plot(Size size, double[] edges, double[] line, int here, string axis, string quantity,
                                  bool log = false, double? decades = null)
        {
            var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            double left = 72 * Dpi, right = size.Width - 16 * Dpi, top = 10 * Dpi, bottom = size.Height - 34 * Dpi;
            line = line.Select(value => double.IsNaN(value) || double.IsInfinity(value) ? 0 : value).ToArray();
            var scale = new ColorScale(Math.Min(line.Min(), 0), Math.Max(line.Max(), 0), decades: decades);
            if (log)                                    // energies may start at 0
            {
                double first = edges[0] > 0 ? edges[0] : edges.First(e => e > 0) / 1e3;
                edges = edges.Select(e => Math.Log10(Math.Max(e, first))).ToArray();
            }
            float X(double at) => (float)(left + (at - edges[0]) / (edges.Last() - edges[0]) * (right - left));
            float Y(double value) => (float)(bottom - scale.Fraction(value) * (bottom - top));

            using (Graphics g = Paint(image))
            using (Pen pale = new Pen(Color.FromArgb(0xe0, 0xe0, 0xe0)), blue = new Pen(Color.FromArgb(0x40, 0x60, 0xff)), red = new Pen(Color.Red, 2))
            {
                g.Clear(Color.White);
                if (right - left < 40 || bottom - top < 20) return image;
                foreach (double tick in scale.Ticks(5))
                {
                    g.DrawLine(pale, (float)left, Y(tick), (float)right, Y(tick));
                    Text(g, Format.Number(tick), left - 6, Y(tick), Color.Black, 1, 0.5, 11);
                }
                int fit = Math.Max(2, (int)((right - left) / (65 * Dpi)));      // labels side by side
                IEnumerable<double> marks = new ColorScale(edges[0], edges.Last()).Ticks(fit);
                if (log)
                {
                    int first = (int)Math.Ceiling(edges[0]), count = (int)Math.Floor(edges.Last()) - first + 1;
                    int every = Math.Max(1, (int)Math.Ceiling((double)count / fit));
                    marks = Enumerable.Range(0, count).Where(i => i % every == 0).Select(i => (double)first + i);
                }
                foreach (double tick in marks)
                {
                    g.DrawLine(pale, X(tick), (float)top, X(tick), (float)bottom);
                    Text(g, log ? Format.Energy(Math.Pow(10, tick)) : Format.Number(tick), X(tick), bottom + 3 * Dpi, Color.Black, 0.5, 0, 11);
                }
                g.DrawRectangle(Pens.Gray, (float)left, (float)top, (float)(right - left), (float)(bottom - top));
                if (here >= 0)
                {
                    float x = (X(edges[here]) + X(edges[here + 1])) / 2;
                    g.DrawLine(blue, x, (float)top, x, (float)bottom);
                }
                g.DrawLines(red, line.SelectMany((value, i) => new[] { new PointF(X(edges[i]), Y(value)), new PointF(X(edges[i + 1]), Y(value)) }).ToArray());
                Text(g, axis, (left + right) / 2, size.Height - 1, Color.Black, 0.5, 1, 11);
                g.TranslateTransform(2, (float)(top + bottom) / 2);
                g.RotateTransform(-90);
                Text(g, quantity, 0, 0, Color.Black, 0.5, 0, 11);
            }
            return image;
        }

        // ---------------------------------------------------------------- 3D views

        static readonly Vector3 White = new Vector3(255);

        static float At(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

        static Vector3 Unit(int axis) => axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;

        /// <summary>Half the size of the box, its longest side being 1. Without a third axis, the height is that of a landscape.</summary>
        static Vector3 Half(params double[][] edges)
        {
            double[] size = edges.Select(e => e.Last() - e[0]).ToArray();
            // A very thin mesh must stay visible, and wider than rounding.
            float[] half = size.Select(s => (float)(Math.Max(s / size.Max(), 0.002) / 2)).ToArray();
            return new Vector3(half[0], half[1], half.Length > 2 ? half[2] : 0.17f);
        }

        /// <summary>A mesh coordinate as one of the box, which is centred on the origin.</summary>
        static float ToBox(double at, double[] edges, float half) => (float)(((at - edges[0]) / (edges.Last() - edges[0]) * 2 - 1) * half);

        static (string, string, string) Labels(string name, double[] edges) => (name, Format.Number(edges[0]), Format.Number(edges.Last()));

        /// <summary>The outside of the mesh, minus the corner beyond the cell boundaries cut[x], cut[y], cut[z]:
        /// everything above x, below y and above z. Points are (x, y, z, value).</summary>
        public static Bitmap Box(Size size, double[] values, Mesh mesh, ColorScale scale, Camera camera, int[] cut,
                                 IEnumerable<double[]> points = null, int detail = 1)
        {
            double[][] edges = mesh.Edges;
            Vector3 half = Half(edges);
            var stage = new Stage(size, half, camera);
            Size grid = stage.Grid(detail);
            var corner = new Vector3(ToBox(edges[0][cut[0]], edges[0], half.X), ToBox(edges[1][cut[1]], edges[1], half.Y), ToBox(edges[2][cut[2]], edges[2], half.Z));
            Vector3 cutLow = new Vector3(corner.X, -half.Y, corner.Z), cutHigh = new Vector3(half.X, corner.Y, half.Z);
            var sides = new sbyte[grid.Width * grid.Height];        // which face each pixel shows
            int[] pixels = stage.Cast(grid, (pixel, d) =>
            {
                sides[pixel] = -1;
                if (!stage.Cross(d, -half, half, out float near, out float far, out int face, out _)) return 0;
                bool through = stage.Cross(d, cutLow, cutHigh, out float cutNear, out float cutFar, out _, out int cutFace)
                    && cutNear <= near + 1e-6f;                     // meets the missing corner first
                if (through && cutFar >= far - 1e-6f) return 0;     // and nothing behind it
                Vector3 at = stage.Eye + d * (through ? cutFar : near);
                sides[pixel] = (sbyte)(through ? 3 + cutFace : face);
                int Cell(int axis)
                {
                    int last = edges[axis].Length - 2;
                    if (through && axis == cutFace) return axis == 1 ? Math.Min(cut[1], last) : Math.Max(cut[axis] - 1, 0);
                    if (!through && axis == face) return At(stage.Eye, axis) > 0 ? last : 0;
                    double part = (At(at, axis) / At(half, axis) + 1) / 2;
                    int i = Mesh.Find(edges[axis], edges[axis][0] + part * (edges[axis][last + 1] - edges[axis][0]));
                    return i >= 0 ? i : part < 0.5 ? 0 : last;
                }
                return scale.Argb(values[mesh.Index(Cell(0), Cell(1), Cell(2))]);
            });
            // Outline the faces, wherever neighbouring pixels are on different ones.
            int line = Color.FromArgb(200, 200, 200).ToArgb();
            for (int i = 0; i < pixels.Length; i++)
                if (sides[i] >= 0 && (i % grid.Width > 0 && sides[i] != sides[i - 1] || i >= grid.Width && sides[i] != sides[i - grid.Width]))
                    pixels[i] = line;
            return stage.Compose(pixels, grid, Dots(points, edges, half, scale), Labels("X", edges[0]), Labels("Y", edges[1]), Labels("Z", edges[2]));
        }

        static IEnumerable<(Vector3, int)> Dots(IEnumerable<double[]> points, double[][] edges, Vector3 half, ColorScale scale) =>
            (points ?? new double[0][]).Select(p => (new Vector3(
                ToBox(p[0], edges[0], half.X), ToBox(p[1], edges[1], half.Y), ToBox(p[2], edges[2], half.Z)), scale.Argb(p[3])));

        /// <summary>To sample a line of cells evenly in `count` places, linearly between their centres:
        /// the cells on both sides of each place, and the weight of the second one.</summary>
        static (int Low, int High, float Weight)[] Resample(double[] edges, int count)
        {
            int n = edges.Length - 1;
            double[] middles = Enumerable.Range(0, n).Select(i => (edges[i] + edges[i + 1]) / 2).ToArray();
            return Enumerable.Range(0, count).Select(i =>
            {
                double place = edges[0] + (i + 0.5) / count * (edges[n] - edges[0]);
                if (place <= middles[0]) return (0, 0, 0f);
                int low = Mesh.Find(middles, place);
                return low < 0 ? (n - 1, n - 1, 0f) : (low, low + 1, (float)((place - middles[low]) / (middles[low + 1] - middles[low])));
            }).ToArray();
        }

        /// <summary>The fractions of the scale resampled on an even grid of size[0] x size[1] x size[2], ready for Iso.</summary>
        public static float[] IsoTable(double[] values, Mesh mesh, ColorScale scale, out int[] size)
        {
            var fractions = new float[values.Length];
            Parallel.For(0, mesh.Size(0), x =>
            {
                for (int i = mesh.Index(x, 0, 0), end = mesh.Index(x + 1, 0, 0); i < end; i++)
                    fractions[i] = double.IsNaN(values[i]) ? -1 : (float)scale.Fraction(values[i]);
            });
            int[] n = size = mesh.Sizes.Select(cells => Math.Min(Math.Max(2 * cells, 32), 200)).ToArray();
            var at = mesh.Edges.Select((e, axis) => Resample(e, n[axis])).ToArray();
            var table = new float[n[0] * n[1] * n[2]];
            Parallel.For(0, n[0], x =>
            {
                var (x1, x2, wx) = at[0][x];
                for (int y = 0, i = x * n[1] * n[2]; y < n[1]; y++)
                {
                    var (y1, y2, wy) = at[1][y];
                    int a = mesh.Index(x1, y1, 0), b = mesh.Index(x1, y2, 0), c = mesh.Index(x2, y1, 0), d = mesh.Index(x2, y2, 0);
                    float Line(int z) => (1 - wx) * ((1 - wy) * fractions[a + z] + wy * fractions[b + z]) + wx * ((1 - wy) * fractions[c + z] + wy * fractions[d + z]);
                    foreach (var (z1, z2, wz) in at[2]) table[i++] = (1 - wz) * Line(z1) + wz * Line(z2);
                }
            });
            return table;
        }

        /// <summary>The surface where the table reaches `level`; both are fractions of the colour scale.</summary>
        public static Bitmap Iso(Size size, float[] table, int[] cells, Mesh mesh, ColorScale scale, double level, Camera camera,
                                 IEnumerable<double[]> points = null, int detail = 1, double opacity = 1)
        {
            Vector3 half = Half(mesh.Edges);
            var stage = new Stage(size, half, camera);
            Vector3 light = Vector3.Normalize(stage.Back + 0.5f * stage.Up - 0.4f * stage.Right);
            Size grid = stage.Grid(detail);
            int[] pixels = Trace(stage, grid, new Vector3(cells[0], cells[1], cells[2]), cells.Max(), new IsoField
            {
                Table = table, NX = cells[0], NY = cells[1], NZ = cells[2], Level = (float)level, Opacity = (float)opacity,
                Light = light, Back = stage.Back, Shine = Vector3.Normalize(light + stage.Back), PerSize = new Vector3(cells[0], cells[1], cells[2]) / half,
            });
            return stage.Compose(pixels, grid, Dots(points, mesh.Edges, half, scale), Labels("X", mesh.Edges[0]), Labels("Y", mesh.Edges[1]), Labels("Z", mesh.Edges[2]));
        }

        /// <summary>The cells, V varying fastest, as a landscape whose height is the value. Points are (u, v, value).</summary>
        public static Bitmap Surface(Size size, double[] cells, double[] u, double[] v, string names, ColorScale scale, Camera camera,
                                     string style = "SURFACE", double opacity = 1, bool grid = false,
                                     IEnumerable<double[]> points = null, int detail = 1)
        {
            int nu = u.Length - 1, nv = v.Length - 1;
            // A whole number of table cells per mesh cell.
            int mu = Math.Max(1024 / nu, 1) * nu, mv = Math.Max(1024 / nv, 1) * nv;
            Vector3 half = Half(u, v);
            var stage = new Stage(size, half, camera);
            float[] fractions = cells.Select(c => double.IsNaN(c) ? -1 : (float)Math.Max(scale.Fraction(c), 0.0015)).ToArray();   // a floor, even at zero
            int[] Owner(double[] e, int m) => Enumerable.Range(0, m).Select(i => Mesh.Find(e, e[0] + (i + 0.5) / m * (e.Last() - e[0]))).ToArray();
            float[] Bounds(double[] e, int m) => e.Select(at => (float)((at - e[0]) / (e.Last() - e[0]) * m)).ToArray();
            var field = new SurfaceField
            {
                Heights = new float[mu * mv], NU = mu, NV = mv, Colors = scale.Colors, Opacity = (float)opacity,
                Smooth = style == "SURFACE", Flying = style == "FLYING_SURFACE", Grid = grid,
                OwnerU = Owner(u, mu), OwnerV = Owner(v, mv), BoundsU = Bounds(u, mu), BoundsV = Bounds(v, mv),
            };
            float[] heights = field.Heights;
            if (field.Smooth)
            {
                var atU = Resample(u, mu);
                var atV = Resample(v, mv);
                Parallel.For(0, mu, i =>
                {
                    var (u1, u2, wu) = atU[i];
                    for (int j = 0; j < mv; j++)
                    {
                        var (v1, v2, wv) = atV[j];
                        heights[i * mv + j] = (1 - wu) * ((1 - wv) * fractions[u1 * nv + v1] + wv * fractions[u1 * nv + v2])
                            + wu * ((1 - wv) * fractions[u2 * nv + v1] + wv * fractions[u2 * nv + v2]);
                    }
                });
                float[] bright = field.Bright = new float[mu * mv];
                float perU = mu / (2 * half.X) * 0.34f, perV = mv / (2 * half.Y) * 0.34f;
                Parallel.For(0, mu, i =>
                {
                    int i1 = Math.Max(i - 1, 0), i2 = Math.Min(i + 1, mu - 1);
                    for (int j = 0; j < mv; j++)
                    {
                        int j1 = Math.Max(j - 1, 0), j2 = Math.Min(j + 1, mv - 1);
                        float du = i2 == i1 ? 0 : (heights[i2 * mv + j] - heights[i1 * mv + j]) / (i2 - i1) * perU;
                        float dv = j2 == j1 ? 0 : (heights[i * mv + j2] - heights[i * mv + j1]) / (j2 - j1) * perV;
                        bright[i * mv + j] = 0.35f + 0.65f * Math.Abs(0.35f * du + 0.3f * dv + 0.88f) / (float)Math.Sqrt(du * du + dv * dv + 1);
                    }
                });
            }
            else Parallel.For(0, mu, i => { for (int j = 0; j < mv; j++) heights[i * mv + j] = fractions[field.OwnerU[i] * nv + field.OwnerV[j]]; });

            Size rays = stage.Grid(detail);
            int[] pixels = Trace(stage, rays, new Vector3(mu, mv, 1), Math.Min(Math.Max(2 * Math.Max(nu, nv), 128), 600), field);
            var dots = (points ?? new double[0][]).Select(p => (
                new Vector3(ToBox(p[0], u, half.X), ToBox(p[1], v, half.Y), (float)(2 * scale.Fraction(p[2]) - 1) * half.Z), scale.Argb(p[2])));
            return stage.Compose(pixels, rays, dots, Labels(names.Substring(0, 1), u), Labels(names.Substring(1), v),
                                 ("val", Format.Number(scale.Low), Format.Number(scale.High)));
        }

        /// <summary>Something that rays can enter and leave. Positions are in cells of its table.</summary>
        interface IField
        {
            bool Inside(float x, float y, float z);

            /// <summary>The colour (0 to 255) and the opacity of what is crossed between two positions.</summary>
            Vector4 Paint(Vector3 before, Vector3 after, bool entering, bool first);
        }

        struct IsoField : IField
        {
            public float[] Table;
            public int NX, NY, NZ;
            public float Level, Opacity;
            public Vector3 Light, Back, Shine, PerSize;

            public bool Inside(float x, float y, float z) => Table[((int)x * NY + (int)y) * NZ + (int)z] >= Level;

            float Cell(int x, int y, int z) =>
                Table[(Math.Min(Math.Max(x, 0), NX - 1) * NY + Math.Min(Math.Max(y, 0), NY - 1)) * NZ + Math.Min(Math.Max(z, 0), NZ - 1)];

            public Vector4 Paint(Vector3 before, Vector3 after, bool entering, bool first)
            {
                Vector3 at = entering ? after : before, normal;
                if (first)                              // cut open by the side of the mesh
                {
                    Vector3 place = at / new Vector3(NX, NY, NZ) * 2 - Vector3.One, far = Vector3.Abs(place);
                    int face = far.X >= far.Y && far.X >= far.Z ? 0 : far.Y >= far.Z ? 1 : 2;
                    normal = Unit(face) * Math.Sign(At(place, face));
                }
                else                                    // the surface faces the way the values fall
                {
                    int x = (int)at.X, y = (int)at.Y, z = (int)at.Z;
                    normal = new Vector3(Cell(x - 2, y, z) - Cell(x + 2, y, z), Cell(x, y - 2, z) - Cell(x, y + 2, z),
                                         Cell(x, y, z - 2) - Cell(x, y, z + 2)) * PerSize;
                    normal /= normal.Length() + 1e-12f;
                }
                if (Vector3.Dot(Back, normal) < 0) normal = -normal;    // seen from inside, through the front
                float diffuse = Math.Max(Vector3.Dot(Light, normal), 0), gloss = (float)Math.Pow(Math.Max(Vector3.Dot(Shine, normal), 0), 40);
                float rim = 1 - Math.Max(Vector3.Dot(Back, normal), 0);     // rims stay more solid, like those of glass
                return new Vector4(new Vector3(75, 75, 255) * (0.25f + 0.75f * diffuse) + new Vector3(160 * gloss), Opacity + (1 - Opacity) * 0.8f * rim * rim);
            }
        }

        struct SurfaceField : IField
        {
            public float[] Heights, Bright, BoundsU, BoundsV;
            public int[] OwnerU, OwnerV;                // the mesh cell of each table cell
            public int NU, NV;
            public Vector3[] Colors;
            public float Opacity;
            public bool Smooth, Flying, Grid;

            public bool Inside(float x, float y, float z) => z < Heights[(int)x * NV + (int)y];

            public Vector4 Paint(Vector3 before, Vector3 after, bool entering, bool first)
            {
                Vector3 at = entering ? after : before, other = entering ? before : after;
                int i = (int)at.X, j = (int)at.Y, u = OwnerU[i], v = OwnerV[j];
                float level = at.Z, shade = 1, opacity = Opacity;
                bool side = first && level < 0.999f, top = true;        // entered through a side of the box, not its top
                if (Smooth)
                {
                    shade = Bright[i * NV + j];
                    if (side) opacity = 0;                              // looking under the surface
                }
                else
                {
                    bool wallU = u != OwnerU[(int)other.X], wallV = v != OwnerV[(int)other.Y];
                    top = !(wallU || wallV || side);
                    if (top) level = Heights[i * NV + j];
                    else shade = wallV ? 0.65f : 0.8f;
                    if (Flying && !top) opacity = 0;
                }
                if (Grid && top && (Near(at.X, BoundsU, u) || Near(at.Y, BoundsV, v))) shade *= 0.35f;
                return new Vector4(Colors[(int)Math.Round(Math.Min(Math.Max(level, 0), 1) * 255)] * shade, opacity);
            }

            static bool Near(float at, float[] bounds, int cell) =>
                Math.Min(at - bounds[cell], bounds[cell + 1] - at) < 0.05f * (bounds[cell + 1] - bounds[cell]);
        }

        /// <summary>Walks along every ray in `count` steps and blends Paint() wherever Inside() changes.
        /// (A struct for T lets the compiler inline both, which makes this several times faster.)</summary>
        static int[] Trace<T>(Stage stage, Size grid, Vector3 cells, int count, T field) where T : struct, IField
        {
            // To table cells, keeping clear of the ends so that rounding cannot leave the table.
            Vector3 perLength = cells / (2 * stage.Half);
            float Margin(int axis) => At(cells, axis) > 1 ? 0.02f + 1e-6f * At(perLength, axis) : 0;
            var margin = new Vector3(Margin(0), Margin(1), Margin(2));
            Vector3 factor = (cells - 2 * margin) / (2 * stage.Half);
            return stage.Cast(grid, (_, d) =>
            {
                if (!stage.Cross(d, -stage.Half, stage.Half, out float near, out float far, out int _, out int _)) return 0;
                Vector3 start = (stage.Eye + d * near + stage.Half) * factor + margin, step = d * ((far - near) / count) * factor;
                Vector3 color = Vector3.Zero;
                float clear = 1, x = start.X, y = start.Y, z = start.Z, dx = step.X, dy = step.Y, dz = step.Z;
                bool was = false;
                for (int i = 0; i <= count; i++)        // nearly all the time is spent here, hence plain numbers
                {
                    bool now = field.Inside(x + dx * i, y + dy * i, z + dz * i);
                    if (now == was) continue;
                    Vector3 b = start + step * i, a = i == 0 ? b : b - step;
                    for (int k = 0; k < 7; k++)         // close in on the crossing
                    {
                        Vector3 middle = (a + b) / 2;
                        if (field.Inside(middle.X, middle.Y, middle.Z) == now) b = middle;
                        else a = middle;
                    }
                    Vector4 paint = field.Paint(a, b, now, i == 0);
                    color += Vector3.Min(new Vector3(paint.X, paint.Y, paint.Z), White) * (clear * paint.W);
                    clear *= 1 - paint.W;
                    if (clear < 0.02f) break;
                    was = now;
                }
                return ColorScale.Pack(color, 1 - clear);
            });
        }

        /// <summary>A box centred on the origin, seen in perspective: casts the rays and draws the frame.</summary>
        sealed class Stage
        {
            public readonly Vector3 Half, Back, Right, Up, Eye;
            readonly Size size;
            readonly float focal, centreX, centreY;

            public Stage(Size size, Vector3 half, Camera camera)
            {
                double a = camera.Azimuth * Math.PI / 180, e = camera.Elevation * Math.PI / 180;
                int smaller = Math.Min(size.Width, size.Height);
                this.size = size;
                Half = half;
                Back = new Vector3((float)(Math.Cos(e) * Math.Cos(a)), (float)(Math.Cos(e) * Math.Sin(a)), (float)Math.Sin(e));
                Right = new Vector3((float)-Math.Sin(a), (float)Math.Cos(a), 0);
                Up = Vector3.Cross(Back, Right);
                Eye = Back * (3 * half.Length());
                focal = (float)(camera.Zoom * 0.4 * smaller * Math.Sqrt(8));        // the whole box fits at zoom 1
                centreX = (float)(size.Width / 2.0 + camera.Dx * smaller);
                centreY = (float)(size.Height / 2.0 + camera.Dy * smaller);
            }

            /// <summary>How many rays to cast, for one per `detail` x `detail` pixels.</summary>
            public Size Grid(int detail) => new Size(Math.Max(1, size.Width / detail), Math.Max(1, size.Height / detail));

            /// <summary>The colour of every ray, from its number and its direction.</summary>
            public int[] Cast(Size grid, Func<int, Vector3, int> color)
            {
                var pixels = new int[grid.Width * grid.Height];
                Parallel.For(0, grid.Height, y =>
                {
                    for (int x = 0; x < grid.Width; x++)
                    {
                        Vector3 d = Right * (((x + 0.5f) * size.Width / grid.Width - centreX) / focal)
                            + Up * ((centreY - (y + 0.5f) * size.Height / grid.Height) / focal) - Back;
                        if (d.X == 0) d.X = 1e-12f;
                        if (d.Y == 0) d.Y = 1e-12f;
                        if (d.Z == 0) d.Z = 1e-12f;
                        pixels[y * grid.Width + x] = color(y * grid.Width + x, d);
                    }
                });
                return pixels;
            }

            /// <summary>The distances at which a ray enters and leaves a box, and the axis of the faces it uses.</summary>
            public bool Cross(Vector3 d, Vector3 low, Vector3 high, out float near, out float far, out int nearFace, out int farFace)
            {
                Vector3 t1 = (low - Eye) / d, t2 = (high - Eye) / d, n = Vector3.Min(t1, t2), f = Vector3.Max(t1, t2);
                nearFace = n.X >= n.Y && n.X >= n.Z ? 0 : n.Y >= n.Z ? 1 : 2;
                farFace = f.X <= f.Y && f.X <= f.Z ? 0 : f.Y <= f.Z ? 1 : 2;
                near = At(n, nearFace);
                far = At(f, farFace);
                return far > near;
            }

            /// <summary>Where a point appears on the screen: NaN if it is beside or behind the viewer.</summary>
            PointF Project(Vector3 at)
            {
                float depth = Eye.Length() - Vector3.Dot(at, Back);
                if (!(depth > 0.01f)) depth = float.NaN;
                return new PointF(centreX + focal * Vector3.Dot(at, Right) / depth, centreY - focal * Vector3.Dot(at, Up) / depth);
            }

            /// <summary>Puts the ray cast picture inside the frame, with dots and a (name, low, high) label per axis.</summary>
            public Bitmap Compose(int[] pixels, Size grid, IEnumerable<(Vector3 At, int Argb)> dots, params (string Name, string Low, string High)[] labels)
            {
                var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Paint(image))
                using (Bitmap picture = ToBitmap(pixels, grid, PixelFormat.Format32bppPArgb))
                {
                    g.Clear(Color.Black);
                    Frame(g, false, Color.FromArgb(0x60, 0x60, 0x30));
                    g.InterpolationMode = grid == size ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(picture, new Rectangle(Point.Empty, size), new Rectangle(Point.Empty, grid), GraphicsUnit.Pixel);
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    Frame(g, true, Color.FromArgb(0xa0, 0xa0, 0x50));
                    Label(g, labels);
                    foreach (var (at, argb) in dots) Dot(g, Project(at).X, Project(at).Y, argb);
                }
                return image;
            }

            /// <summary>The edges of the box that are in front of its contents, or those behind.</summary>
            void Frame(Graphics g, bool front, Color color)
            {
                bool Seen(int axis, int side) => side * At(Eye, axis) > At(Half, axis);     // a face towards us
                using (var pen = new Pen(color))
                    for (int axis = 0; axis < 3; axis++)
                        foreach (int i in new[] { -1, 1 })
                            foreach (int j in new[] { -1, 1 })
                            {
                                int b = (axis + 1) % 3, c = (axis + 2) % 3;
                                if ((Seen(b, i) || Seen(c, j)) != front) continue;
                                Vector3 middle = i * Unit(b) + j * Unit(c);
                                g.DrawLine(pen, Project((middle - Unit(axis)) * Half), Project((middle + Unit(axis)) * Half));
                            }
            }

            void Label(Graphics g, (string Name, string Low, string High)[] labels)
            {
                Color[] colors = { Color.FromArgb(255, 70, 70), Color.FromArgb(70, 230, 70), Color.FromArgb(110, 110, 255) };
                Vector3 side = new Vector3(Eye.X > 0 ? 1 : -1, Eye.Y > 0 ? 1 : -1, -1);
                Vector3[] corners = { new Vector3(-1, -1, -1), new Vector3(-1, 1, -1), new Vector3(1, -1, -1), new Vector3(1, 1, -1) };
                for (int axis = 0; axis < 3; axis++)
                {
                    // On the box edges that face the viewer, or the upright edge furthest to the left.
                    Vector3 edge = axis < 2 ? side : corners.OrderBy(corner => Project(corner * Half).X).First();
                    edge -= Unit(axis) * At(edge, axis);
                    PointF low = Project((edge - Unit(axis)) * Half), high = Project((edge + Unit(axis)) * Half);
                    double alongX = high.X - low.X, alongY = high.Y - low.Y, length = Math.Sqrt(alongX * alongX + alongY * alongY) + 1e-9;
                    double outX = -alongY / length, outY = alongX / length;
                    PointF centre = Project(Vector3.Zero);          // labels go on the outside of their edge
                    if (outX * ((low.X + high.X) / 2 - centre.X) + outY * ((low.Y + high.Y) / 2 - centre.Y) < 0) (outX, outY) = (-outX, -outY);
                    // The upright edge has its labels a little higher, above those of the other axes at its foot.
                    foreach (var (at, text, up) in new[] { (low, labels[axis].Low, 15), (high, labels[axis].High, 7) })
                    {
                        double gap = (axis == 2 ? 8 : 17) * Dpi;
                        Text(g, text, at.X + outX * gap, at.Y + outY * gap - (axis == 2 ? up * Dpi : 0), colors[axis],
                             0.5 - 0.5 * Math.Min(Math.Max(outX * 1.6, -1), 1), 0.5, within: size.Width);
                    }
                    // Small axes in the bottom left corner.
                    float x = 50 * Dpi, y = size.Height - 55 * Dpi, dx = At(Right, axis) * Dpi, dy = -At(Up, axis) * Dpi;
                    using (var pen = new Pen(colors[axis])) g.DrawLine(pen, x, y, x + 34 * dx, y + 34 * dy);
                    Text(g, labels[axis].Name, x + 46 * dx, y + 46 * dy, colors[axis], 0.5, 0.5);
                }
            }
        }
    }
}
