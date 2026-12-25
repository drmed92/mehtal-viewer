// Checks the reader on files whose contents are known, and the geometry of the pictures.
// Run with: dotnet build csharp/tests, then csharp\tests\bin\Debug\net472\Tests.exe samples
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MehtalViewer;

static class Tests
{
    static readonly double[][] Edges = { new[] { -1.5, -0.5, 0.5, 1.5 }, new[] { 0.0, 2, 4, 7, 8 }, new[] { 10.0, 20, 30 } };
    static readonly int Blue = Color.FromArgb(0, 0, 128).ToArgb(), Red = Color.FromArgb(128, 0, 0).ToArgb();
    static string samples;

    static int Main(string[] arguments)
    {
        samples = arguments[0];
        foreach (Action test in new Action[] { Formats, CompressedAndDamaged, OddNumbers, TransformAndCombine, Scales, SliceOrientation, ViewsFromAbove,
                                              IsoSurfaceIsABall, Transparency, Extremes, Speed })
        {
            test();
            Console.WriteLine("ok " + test.Method.Name);
        }
        return 0;
    }

    static void Check(bool good, string what = "")
    {
        if (!good) throw new Exception("Test failed: " + what + "\n" + new StackTrace(1, false).GetFrame(0));
    }

    static bool Near(double a, double b, double tolerance = 1e-12) => Math.Abs(a - b) <= tolerance * Math.Max(1, Math.Abs(b));

    static double[] Unit(int cells) => Enumerable.Range(0, cells + 1).Select(i => (double)i).ToArray();

    static Mesh Made(double[][] edges, double[] values, double[] errors = null) => new Mesh
    {
        Edges = edges, Groups = new[] { new Group("Total") }, Values = new[] { values }, Errors = new[] { errors ?? new double[values.Length] },
    };

    /// <summary>What samples/make_samples.py writes in every cell.</summary>
    static (double Value, double Error) Expected(int g, int x, int y, int z)
    {
        double value = (1000 * g + 100 * x + 10 * y + z + 1) * 1e-6;
        return (g + x + y + z == 0 ? 1.5e-104 : (x + y + z) % 2 == 1 ? -value : value, (g + 1) * 0.01 + 0.001 * (x + y + z));
    }

    static void Formats()
    {
        string[] files = Directory.GetFiles(Path.Combine(samples, "formats"));
        Check(files.Length == 9);
        foreach (string file in files)
        {
            Mesh mesh = MeshFile.Open(file, out _).Single();
            Check(mesh.Problem == null, file + mesh.Problem);
            for (int axis = 0; axis < 3; axis++) Check(mesh.Edges[axis].Zip(Edges[axis], (a, b) => Near(a, b)).All(same => same), file);
            for (int g = 0; g < mesh.Groups.Length; g++)
                for (int x = 0; x < 3; x++)
                    for (int y = 0; y < 4; y++)
                        for (int z = 0; z < 2; z++)
                        {
                            var (value, error) = Expected(g, x, y, z);
                            Check(Math.Abs(mesh.Values[g][mesh.Index(x, y, z)] / value - 1) < 1e-12, $"{file} {g} {x} {y} {z}");
                            Check(Math.Abs(mesh.Errors[g][mesh.Index(x, y, z)] - error) < 6e-5, $"{file} {g} {x} {y} {z}");
                        }
        }
        Mesh energies = MeshFile.Open(Path.Combine(samples, "formats", "fmesh_ij"), out _).Single();
        Check(string.Join("|", energies.Groups.Select(g => g.ToString())) == "0.0 eV - 0.625 eV|0.625 eV - 100.0 keV|100.0 keV - 20.0 MeV|Total");
    }

    static void CompressedAndDamaged()
    {
        byte[] data = File.ReadAllBytes(Path.Combine(samples, "formats", "fmesh_ij"));
        string path = Path.GetTempFileName();
        Mesh Read(byte[] content)
        {
            File.WriteAllBytes(path, content);
            return MeshFile.Open(path, out _).Single();
        }
        byte[] Packed(Func<Stream, Stream> pack)
        {
            var memory = new MemoryStream();
            using (Stream stream = pack(memory)) stream.Write(data, 0, data.Length);
            return memory.ToArray();
        }
        try
        {
            double[] reference = Read(data).Values.SelectMany(v => v).ToArray();
            bool Same(byte[] content) => Read(content).Values.SelectMany(v => v).SequenceEqual(reference);
            Check(Same(Packed(memory => new GZipStream(memory, CompressionMode.Compress))) && MeshFile.TextSize(path) == data.Length);
            Check(Same(Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(data).Replace("\n", "\r\n"))));
            Check(Same(Encoding.ASCII.GetBytes(string.Join("\n", Encoding.ASCII.GetString(data).Split('\n').Where(line => !line.Contains("in: "))))));
            var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create))
            using (Stream entry = archive.CreateEntry("meshtal").Open()) entry.Write(data, 0, data.Length);
            Check(Same(zip.ToArray()) && MeshFile.TextSize(path) == data.Length);
            bool Refused(byte[] content)
            {
                try { return Read(content).Problem != null; }
                catch (InvalidDataException) { return true; }
            }
            Check(Refused(Encoding.ASCII.GetBytes("nothing to see here")) && MeshFile.TextSize(path) == 19);
            Check(Refused(new byte[1000].Concat(data).ToArray()), "accepted a file that is not text");
            foreach (string file in Directory.GetFiles(Path.Combine(samples, "formats")))
                foreach (double part in new[] { 0.5, 0.7, 0.95 })
                {
                    byte[] whole = File.ReadAllBytes(file), note = Encoding.ASCII.GetBytes("\n A note 1 2 3\n");
                    double[] Values(IEnumerable<byte> content)
                    {
                        File.WriteAllBytes(path, content.ToArray());
                        return MeshFile.Open(path, out _)[0].Values.SelectMany(v => v).ToArray();
                    }
                    Check(Values(whole.Concat(note)).SequenceEqual(Values(whole)), "note after " + file);
                    if (file.Contains("fmesh")) Check(Values(whole.Concat(whole)).SequenceEqual(Values(whole)), file + " twice");
                    Check(Refused(whole.Take((int)(part * whole.Length)).ToArray()), $"accepted {part} of {file}");
                }
            byte[] serpent = File.ReadAllBytes(Path.Combine(samples, "formats", "serpent_det0.m"));
            Check(Refused(serpent.Take(serpent.Length - 20).ToArray()), "accepted 3.0 as the last edge, cut from 3.00000E+01");
        }
        finally { File.Delete(path); }
    }

    /// <summary>A value that is no number gives an empty cell; an impossible edge has the tally refused.</summary>
    static void OddNumbers()
    {
        string text = File.ReadAllText(Path.Combine(samples, "formats", "fmesh_col")), path = Path.GetTempFileName();
        Mesh Read(string old, string changed)
        {
            Check(text.Split(new[] { old }, StringSplitOptions.None).Length == 2, old);
            File.WriteAllText(path, text.Replace(old, changed));
            return MeshFile.Open(path, out _).Single();
        }
        try
        {
            foreach (string word in new[] { "NaN", "Infinity", "-Infinity", "************" })
            {
                Mesh mesh = Read("-2.00000E-06 1.10000E-02", $" {word} 1.10000E-02");
                for (int i = 0; i < 24; i++)
                {
                    double value = mesh.Values[0][i];
                    Check(i == 1 ? double.IsNaN(value) : Math.Abs(value / Expected(0, i / 8, i / 2 % 4, i % 2).Value - 1) < 1e-12, $"{word} {i} {value}");
                }
            }
            foreach (string edges in new[] { "1.5 0.5 -0.5 -1.5", "1 1 1 1", "-1.5 NaN 0.5 1.5", "-1.5 ******** 0.5 1.5", "-1.5 -0.5 one 1.5", "-1E+308 0 0.5 1E+308", "0 1E-310 2E-310 3E-310" })
                Check(Read("-1.50     -0.50      0.50      1.50", edges).Problem != null, edges);
        }
        finally { File.Delete(path); }
    }

    static void TransformAndCombine()
    {
        Mesh sample = MeshFile.Open(Path.Combine(samples, "formats", "fmesh_col"), out _).Single();
        var by = new Factors();
        (by.A[1], by.B[1], by.A[4]) = (-2, 1, 10);
        Mesh moved = sample.Transform(by);
        Check(moved.Edges[1].SequenceEqual(new double[] { -15, -13, -7, -3, 1 }));
        Check(Near(moved.Values[2][moved.Index(1, 0, 1)], 10 * sample.Values[2][sample.Index(1, 3, 1)]));
        Check(Near(moved.Errors[2][moved.Index(1, 0, 1)], sample.Errors[2][sample.Index(1, 3, 1)]));

        double[] one = Unit(1);
        Mesh a = Made(new[] { Unit(4), one, one }, new double[] { 6, 6, 6, 6 }, new[] { 0.3, 0.3, 0.3, 0.3 });
        Mesh b = Made(new[] { new double[] { 0, 2, 3 }, one, one }, new double[] { 2, 3 }, new[] { 0.4, 0.4 });
        Mesh ratio = Mesh.Combine(a, b, "A / B");           // other cells, and the last one of A is outside B
        Check(ratio.Values[0].Take(3).SequenceEqual(new double[] { 3, 3, 2 }) && double.IsNaN(ratio.Values[0][3]));
        Check(Near(ratio.Errors[0][0], 0.5) && Near(ratio.Errors[0][2], 0.5));
        Check(Near(Mesh.Combine(a, b, "A - B").Errors[0][0], Math.Sqrt(1.8 * 1.8 + 0.8 * 0.8) / 4));
        Check(Mesh.Combine(a, b, "(A - B) / B").Values[0].Take(3).SequenceEqual(new double[] { 2, 2, 1 }));
    }

    static void Scales()
    {
        var log = new ColorScale(0, 100, decades: 2);
        Check(new[] { 0.5, 1, 10, 100, 1000 }.Select(log.Fraction).SequenceEqual(new[] { 0, 0, 0.5, 1, 1 }));
        Check(Near(log.Value(0.5), 10) && log.Ticks().Zip(new double[] { 1, 2, 5, 10, 20, 50, 100 }, (a, b) => Near(a, b)).Count(same => same) == 7);
        var centred = new ColorScale(-1, 4, "RED_BLUE");
        Check(new double[] { -4, 0, 4 }.Select(centred.Fraction).SequenceEqual(new[] { 0, 0.5, 1 }));
        Check(new ColorScale(0, 1.67061e-6).Ticks().Count == 17);
        Check(new ColorScale(0, 0).Argb(0) == Blue && new ColorScale(0, 0).Argb(double.NaN) == ColorScale.Empty);
        Check(string.Join(" ", new[] { 1.67061e-6, 0, 100, 0.625, 1e36 }.Select(Format.Number)) == "1.67061E-6 0.0 100.0 0.625 1.0E36");
    }

    static void SliceOrientation()
    {
        double[] u = Unit(4), v = Unit(2);
        var frame = new Frame(new Size(400, 200), u, v);
        Bitmap picture = Views.Slice(new Size(400, 200), new double[] { 0, 0, 0, 0, 0, 0, 0, 1 }, u, v, new ColorScale(0, 1), frame);     // right, top
        Check(picture.GetPixel(350, 50).ToArgb() == Red && picture.GetPixel(350, 150).ToArgb() == Blue);
        var (across, up) = frame.ToMesh(10, 20);
        Check(frame.ToScreen(across, up).Equals((10.0, 20.0)));
    }

    /// <summary>Seen from straight above, X runs down the screen and Y to the right.</summary>
    static void ViewsFromAbove()
    {
        var camera = new Camera { Azimuth = 0, Elevation = 90 };
        var size = new Size(300, 300);
        var scale = new ColorScale(0, 1);
        Mesh mesh = Made(new[] { Unit(3), Unit(3), Unit(3) }, new double[27]);
        mesh.Values[0][mesh.Index(2, 0, 2)] = mesh.Values[0][mesh.Index(1, 1, 1)] = 1;      // one corner on top, and the very centre
        int Pixel(int x, int y, params int[] cut) => Views.Box(size, mesh.Values[0], mesh, scale, camera, cut).GetPixel(x, y).ToArgb();
        Check(Pixel(150, 150, 3, 0, 3) == Blue && Pixel(80, 220, 3, 0, 3) == Red && Pixel(220, 80, 3, 0, 3) == Blue);
        Check(Pixel(150, 150, 0, 3, 2) == Red);             // the top layer removed shows the centre
        double[] top = Enumerable.Range(0, 9).Select(i => mesh.Values[0][mesh.Index(i / 3, i % 3, 2)]).ToArray();
        foreach (string style in new[] { "LEGO_PLOT", "FLYING_SURFACE" })
        {
            Bitmap picture = Views.Surface(size, top, mesh.Edges[0], mesh.Edges[1], "XY", scale, camera, style);
            Check(picture.GetPixel(80, 220).ToArgb() == Red && picture.GetPixel(150, 150).ToArgb() == Blue, style);
        }
    }

    static Mesh Ball(int n, Func<double, double> value = null)
    {
        double[] edges = Enumerable.Range(0, n + 1).Select(i => (double)i / n - 0.5).ToArray();
        Mesh ball = Made(new[] { edges, edges, edges }, new double[n * n * n]);
        double Middle(int i) => (i + 0.5) / n - 0.5;
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; y++)
                for (int z = 0; z < n; z++)
                {
                    double radius = Math.Sqrt(Middle(x) * Middle(x) + Middle(y) * Middle(y) + Middle(z) * Middle(z));
                    ball.Values[0][ball.Index(x, y, z)] = value?.Invoke(radius) ?? 1 - radius;
                }
        return ball;
    }

    static void IsoSurfaceIsABall()
    {
        Mesh ball = Ball(40);
        var scale = new ColorScale(0, 1);
        float[] table = Views.IsoTable(ball.Values[0], ball, scale, out int[] cells);
        const double Radius = 0.3;
        Bitmap picture = Views.Iso(new Size(400, 400), table, cells, ball, scale, 1 - Radius, new Camera());
        int blue = Enumerable.Range(0, 400 * 400).Select(i => picture.GetPixel(i % 400, i / 400)).Count(c => c.B > 60 && c.R * 1.5 < c.B);
        double focal = 0.4 * 400 * Math.Sqrt(8), distance = 3 * Math.Sqrt(0.75);
        double seen = Math.PI * focal * focal * Radius * Radius / (distance * distance - Radius * Radius);
        Check(Math.Abs(blue / seen - 1) < 0.03, (blue / seen).ToString());
    }

    /// <summary>Through a half transparent surface, the one inside of it shows.</summary>
    static void Transparency()
    {
        var scale = new ColorScale(0, 1);
        double Shell(double radius) => Math.Exp(-Math.Pow((radius - 0.4) / 0.05, 2));
        string Picture(Mesh mesh, double opacity)
        {
            float[] table = Views.IsoTable(mesh.Values[0], mesh, scale, out int[] cells);
            Bitmap picture = Views.Iso(new Size(100, 100), table, cells, mesh, scale, 0.5, new Camera(), opacity: opacity);
            return string.Join(" ", Enumerable.Range(0, 100 * 100).Select(i => picture.GetPixel(i % 100, i / 100).ToArgb()));
        }
        Mesh hollow = Ball(40, Shell), filled = Ball(40, radius => radius < 0.2 ? 1 : Shell(radius));
        Check(Picture(hollow, 1) == Picture(filled, 1) && Picture(hollow, 0.5) != Picture(filled, 0.5));
    }

    /// <summary>Whatever is typed, turned or measured, the views can still be drawn.</summary>
    static void Extremes()
    {
        double inf = double.PositiveInfinity;
        foreach (var (low, high) in new[] { (-inf, inf), (0, inf), (1e308, 1.7e308), (1e-320, 1e-310), (1e20, 1.0000000000000002e20), (0, 1e-300) })
            foreach (double? decades in new double?[] { null, 2, 30, inf })
                foreach (string colormap in new[] { "RAINBOW", "RED_BLUE" })
                {
                    var any = new ColorScale(low, high, colormap, decades);
                    Check(any.Ticks().Count < 1000 && any.Fraction(1) >= 0 && any.Fraction(1) <= 1, $"{low} {high} {decades}");
                }
        var size = new Size(90, 80);
        var scale = new ColorScale(0, 1);
        var random = new Random(1);
        double[][] points = { new[] { 0.5, 0.5, 0.5, 1 }, new[] { 1e100, -1e100, 1e100, 1 } };
        foreach (double thin in new[] { 1e-3, 1e-6, 1e-12 })
            for (int axis = 0; axis < 3; axis++)
                for (int turn = 0; turn < 3; turn++)
                {
                    var camera = new Camera { Azimuth = 40 + 100 * turn, Elevation = 89 * (turn - 1), Zoom = new[] { 0.05, 1, 50 }[turn] };
                    double[][] edges = Enumerable.Range(0, 3).Select(a => Unit(5 + a).Select(e => e / (5 + a) * (a == axis ? thin : 1)).ToArray()).ToArray();
                    Mesh mesh = Made(edges, Enumerable.Range(0, 210).Select(_ => random.NextDouble()).ToArray());
                    double[] layer = mesh.Values[0].Take(42).ToArray();
                    Views.Box(size, mesh.Values[0], mesh, scale, camera, new[] { 2, 3, 3 }, points).Dispose();
                    Views.Iso(size, Views.IsoTable(mesh.Values[0], mesh, scale, out int[] cells), cells, mesh, scale, 0.5, camera, points).Dispose();
                    Views.Surface(size, layer, edges[1], edges[2], "YZ", scale, camera, points: points).Dispose();
                    Views.Slice(size, layer, edges[1], edges[2], scale, new Frame(size, edges[1], edges[2]), points: points).Dispose();
                }
    }

    /// <summary>Nothing to pass here: prints how long a 1000 x 800 view of a million cells takes.</summary>
    static void Speed()
    {
        Mesh ball = Ball(100);
        var size = new Size(1000, 800);
        var scale = new ColorScale(0, 1);
        double[] layer = Enumerable.Range(0, 100 * 100).Select(i => ball.Values[0][ball.Index(i / 100, i % 100, 50)]).ToArray();
        float[] table = Views.IsoTable(ball.Values[0], ball, scale, out int[] cells);
        var views = new Dictionary<string, Func<Bitmap>>
        {
            { "slice", () => Views.Slice(size, layer, ball.Edges[0], ball.Edges[1], scale, new Frame(size, ball.Edges[0], ball.Edges[1])) },
            { "surface", () => Views.Surface(size, layer, ball.Edges[0], ball.Edges[1], "XY", scale, new Camera()) },
            { "lego", () => Views.Surface(size, layer, ball.Edges[0], ball.Edges[1], "XY", scale, new Camera(), "LEGO_PLOT") },
            { "box", () => Views.Box(size, ball.Values[0], ball, scale, new Camera(), new[] { 50, 50, 50 }) },
            { "iso", () => Views.Iso(size, table, cells, ball, scale, 0.7, new Camera()) },
        };
        foreach (var view in views)
        {
            view.Value().Dispose();
            Stopwatch watch = Stopwatch.StartNew();
            for (int i = 0; i < 5; i++) view.Value().Dispose();
            Console.WriteLine($"   {view.Key}: {watch.ElapsedMilliseconds / 5} ms");
        }
    }
}
