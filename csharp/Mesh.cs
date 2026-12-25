// Reads mesh tallies: MCNP FMESH files (meshtal), MCNPX/MCNP6 TMESH tallies (text mctal file)
// and Serpent Cartesian detectors (_det0.m).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MehtalViewer
{
    /// <summary>An energy bin in MeV, or a bin that only has a name, such as "Total".</summary>
    sealed class Group
    {
        public readonly double Low, High;
        public readonly string Label;

        public Group(double low, double high) { Low = low; High = high; }
        public Group(string label) { Label = label; }

        public bool IsEnergy => Label == null;
        public override string ToString() => Label ?? Format.Energy(Low) + " - " + Format.Energy(High);
    }

    static class Format
    {
        /// <summary>1.67061E-6, 0.625, 20.0: the way the NEA viewer writes numbers.</summary>
        public static string Number(double value)
        {
            string[] parts = value.ToString("G6", CultureInfo.InvariantCulture).Split('E');
            string mantissa = parts[0];
            if (!mantissa.Contains(".") && char.IsDigit(mantissa[mantissa.Length - 1])) mantissa += ".0";
            return parts.Length == 1 ? mantissa : mantissa + "E" + int.Parse(parts[1], CultureInfo.InvariantCulture);
        }

        public static string Energy(double mev)
        {
            if (mev >= 1) return Number(mev) + " MeV";
            return mev * 1e3 >= 1 ? Number(mev * 1e3) + " keV" : Number(mev * 1e6) + " eV";
        }
    }

    /// <summary>The coefficients of x' = a x + b for X, Y, Z, energy and value, in this order.</summary>
    sealed class Factors
    {
        public static readonly string[] Names = { "X", "Y", "Z", "Energy", "Value" };
        public readonly double[] A = { 1, 1, 1, 1, 1 }, B = new double[5];

        public double Apply(int which, double x) => A[which] * x + B[which];
    }

    sealed class Mesh
    {
        public static readonly string[] Operations = { "A", "B", "A - B", "A / B", "(A - B) / B", "A + B", "A * B" };

        public string Name = "", Info = "";
        public string Problem;              // why the tally cannot be shown, if it cannot
        public double[][] Edges;            // cell boundaries along X, Y and Z
        public Group[] Groups;              // energy bins, lowest first, then the total if there is one
        public double[][] Values, Errors;   // for each group, the cells with Z varying fastest; errors are relative

        public int Size(int axis) => Edges[axis].Length - 1;
        public int[] Sizes => new[] { Size(0), Size(1), Size(2) };
        public int Index(int x, int y, int z) => (x * Size(1) + y) * Size(2) + z;

        public bool SameCells(Mesh other) => other != null && Enumerable.Range(0, 3).All(i => Edges[i].SequenceEqual(other.Edges[i]));

        /// <summary>Whether edges can bound cells: rising, finite, and not lost in rounding far from the origin.</summary>
        public static bool Possible(double[] edges)
        {
            if (edges.Length < 2 || edges.Any(e => !(Math.Abs(e) < 1e100)) || edges.Skip(1).Where((e, i) => e < edges[i]).Any()) return false;
            double size = edges.Last() - edges[0];
            return size > Math.Max(1e-100, 1e-9 * edges.Max(e => Math.Abs(e)));
        }

        /// <summary>Refuses impossible edges, and gives NaN (an empty cell) for Infinity and other values that no scale can hold.</summary>
        public Mesh Check()
        {
            if (!Edges.All(Possible)) throw new InvalidDataException("This mesh has impossible cell edges.");
            foreach (double[] cells in Values.Concat(Errors))
                for (int i = 0; i < cells.Length; i++)
                    if (!(Math.Abs(cells[i]) < 1e150)) cells[i] = double.NaN;
            return this;
        }

        Mesh With(double[][] edges, Group[] groups, double[][] values, double[][] errors) =>
            new Mesh { Name = Name, Info = Info, Edges = edges, Groups = groups, Values = values, Errors = errors };

        public Mesh Transform(Factors by)
        {
            if (Problem != null) throw new InvalidDataException(Problem);
            if (by.A.All(a => a == 1) && by.B.All(b => b == 0)) return this;
            var edges = new double[3][];
            var from = new int[3][];
            for (int axis = 0; axis < 3; axis++)
            {
                int n = Size(axis);
                bool flip = by.A[axis] < 0;
                edges[axis] = Edges[axis].Select(x => by.Apply(axis, x)).ToArray();
                if (flip) Array.Reverse(edges[axis]);
                from[axis] = Enumerable.Range(0, n).Select(i => flip ? n - 1 - i : i).ToArray();
            }
            var groups = Groups.Select(g => !g.IsEnergy ? g : new Group(
                Math.Min(by.Apply(3, g.Low), by.Apply(3, g.High)), Math.Max(by.Apply(3, g.Low), by.Apply(3, g.High)))).ToArray();
            double[][] old = Values.Select(v => Pick(v, from)).ToArray(), values = old, errors = Errors.Select(e => Pick(e, from)).ToArray();
            if (by.A[4] != 1 || by.B[4] != 0)
            {
                values = old.Select(v => v.Select(x => by.Apply(4, x)).ToArray()).ToArray();
                for (int g = 0; g < values.Length; g++)
                    for (int i = 0; i < values[g].Length; i++)
                        errors[g][i] = Relative(Math.Abs(by.A[4] * old[g][i]) * errors[g][i], values[g][i]);
            }
            return With(edges, groups, values, errors).Check();
        }

        /// <summary>One of the Operations on two tallies, on the mesh of A. B is read at the centres of A's
        /// cells, so the meshes may differ; cells of A outside B are left empty (NaN).</summary>
        public static Mesh Combine(Mesh a, Mesh b, string operation)
        {
            if (operation == "A") return a;
            if (operation == "B") return b;
            if (a.Groups.Length != b.Groups.Length)
                throw new InvalidDataException($"A has {a.Groups.Length} energy bins and B has {b.Groups.Length}: they cannot be combined.");
            var from = new int[3][];
            for (int axis = 0; axis < 3; axis++)
                from[axis] = Enumerable.Range(0, a.Size(axis)).Select(
                    i => Find(b.Edges[axis], (a.Edges[axis][i] + a.Edges[axis][i + 1]) / 2)).ToArray();
            double[][] values = b.Values.Select(v => b.Pick(v, from)).ToArray(), errors = b.Errors.Select(e => b.Pick(e, from)).ToArray();
            for (int g = 0; g < values.Length; g++)
                for (int i = 0; i < values[g].Length; i++)
                {
                    double v1 = a.Values[g][i], e1 = a.Errors[g][i], v2 = values[g][i], e2 = errors[g][i];
                    double value, error, both = Math.Sqrt(e1 * e1 + e2 * e2);
                    if (operation == "A - B" || operation == "A + B")
                    {
                        value = operation == "A - B" ? v1 - v2 : v1 + v2;
                        error = Relative(Math.Sqrt(v1 * e1 * v1 * e1 + v2 * e2 * v2 * e2), value);
                    }
                    else if (operation == "A * B") { value = v1 * v2; error = both; }
                    else
                    {
                        double ratio = v2 == 0 ? double.NaN : v1 / v2;
                        value = operation == "A / B" ? ratio : ratio - 1;
                        error = Relative(Math.Abs(ratio) * both, value);
                    }
                    values[g][i] = value;
                    errors[g][i] = error;
                }
            Mesh result = a.With(a.Edges, a.Groups, values, errors);
            result.Name = $"{operation}   A: {a.Name}   B: {b.Name}";
            return result.Check();
        }

        static double Relative(double error, double value) => value == 0 ? 0 : error / Math.Abs(value);

        /// <summary>Rearranges cells: cell i of the result comes from cell from[axis][i], or is NaN if that is negative.</summary>
        double[] Pick(double[] cells, int[][] from)
        {
            var result = new double[(long)from[0].Length * from[1].Length * from[2].Length];
            int at = 0;
            foreach (int x in from[0])
                foreach (int y in from[1])
                    foreach (int z in from[2])
                        result[at++] = x < 0 || y < 0 || z < 0 ? double.NaN : cells[Index(x, y, z)];
            return result;
        }

        /// <summary>The cell that contains a position, or -1 outside of the edges.</summary>
        public static int Find(double[] edges, double at)
        {
            if (!(at >= edges[0] && at < edges[edges.Length - 1])) return -1;
            int i = Array.BinarySearch(edges, at);
            return i >= 0 ? i : ~i - 1;
        }
    }

    /// <summary>Reads lines of text, or of numbers, from a stream of any length.</summary>
    sealed class LineReader
    {
        static readonly double[] Powers = Enumerable.Range(0, 23).Select(i => double.Parse("1e" + i, CultureInfo.InvariantCulture)).ToArray();
        static readonly Encoding Latin = Encoding.GetEncoding(28591);
        static readonly string[] NotFinite = { "nan", "inf", "infinity" };
        readonly Stream stream;
        byte[] buffer = new byte[1 << 20];
        int start, end, last;               // the unread bytes, and where the last line began

        public LineReader(Stream stream)
        {
            this.stream = stream;
            end = stream.Read(buffer, 0, 65536);
            if (buffer.Take(end).Count(b => b < 9 || b > 13 && b < 32) > end / 50)
                throw new InvalidDataException("This is not a text file, so it cannot be a mesh tally.");
        }

        bool Next(out int from, out int to)
        {
            int scan = start;
            while (true)
            {
                int found = Array.IndexOf(buffer, (byte)'\n', scan, end - scan);
                if (found >= 0)
                {
                    last = from = start;
                    to = found;
                    start = found + 1;
                    return true;
                }
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                scan = end -= start;
                start = 0;
                if (end >= 1 << 27) throw new InvalidDataException("This cannot be a mesh tally: it has a line of over 100 MB.");
                if (end == buffer.Length) Array.Resize(ref buffer, 2 * buffer.Length);
                int read = stream.Read(buffer, end, buffer.Length - end);
                if (read == 0)
                {
                    last = from = 0;
                    to = start = end;
                    return end > 0;
                }
                end += read;
            }
        }

        /// <summary>The next line, or null at the end of the file.</summary>
        public string Line() => Next(out int from, out int to) ? Latin.GetString(buffer, from, to - from) : null;

        /// <summary>Makes the last line be read again.</summary>
        public void Back() { start = last; }

        /// <summary>Whether the last line read by Numbers() is a text: rows of tables start with a number or "Total".</summary>
        public bool IsText { get; private set; }

        /// <summary>All the numbers of the next line; words are skipped.</summary>
        public int Numbers(List<double> into)
        {
            into.Clear();
            IsText = false;
            if (!Next(out int from, out int to)) return 0;
            Parse(buffer, from, to, into);
            while (from < to && buffer[from] <= ' ') from++;
            IsText = from < to && buffer[from] >= 'A' && buffer[from] != 'T';
            return into.Count;
        }

        public static List<double> Parse(string text)
        {
            var found = new List<double>();
            byte[] bytes = Latin.GetBytes(text);
            Parse(bytes, 0, bytes.Length, found);
            return found;
        }

        /// <summary>Handles three Fortran habits: columns with no space before a minus sign (73.000-1.5E-05), exponents
        /// of three digits without the E (1.5-104), and asterisks for numbers too wide for their column, which give NaN.</summary>
        static void Parse(byte[] b, int i, int to, List<double> into)
        {
            bool Digit(int at) => at < to && b[at] >= '0' && b[at] <= '9';
            bool Word(int at) => at < to && ((b[at] | 32) >= 'a' && (b[at] | 32) <= 'z' || b[at] == '*');
            while (i < to)
            {
                if (b[i] == ' ') { i++; continue; }
                if (Word(i))
                {
                    int start = i;
                    while (Word(i)) i++;
                    if (b[start] == '*' || (b[start] | 32) is 'n' or 'i' && NotFinite.Contains(Latin.GetString(b, start, i - start).ToLowerInvariant()))
                        into.Add(double.NaN);
                    continue;
                }
                bool negative = b[i] == '-';
                int d = negative || b[i] == '+' ? i + 1 : i;
                if (!Digit(d) && !(d < to && b[d] == '.' && Digit(d + 1))) { i++; continue; }

                long mantissa = 0;
                int power = 0;
                bool point = false;
                for (; Digit(d) || !point && d < to && b[d] == '.'; d++)
                {
                    if (b[d] == '.') point = true;
                    else if (mantissa < 100000000000000000)
                    {
                        mantissa = 10 * mantissa + b[d] - '0';
                        if (point) power--;
                    }
                    else if (!point) power++;
                }
                int e = d;
                if (e < to && (b[e] | 32) is 'e' or 'd') e++;
                bool letter = e > d, minus = e < to && b[e] == '-', sign = minus || e < to && b[e] == '+';
                if (sign) e++;
                if (letter || sign)
                {
                    int exponent = 0, stop = e;
                    for (; Digit(stop) && stop < e + 4; stop++) exponent = 10 * exponent + b[stop] - '0';
                    bool nextNumber = !letter && stop < to && b[stop] == '.';
                    if (stop > e && !nextNumber)
                    {
                        power += minus ? -exponent : exponent;
                        d = stop;
                    }
                }
                double value = power < -22 || power > 22 ? mantissa * Math.Pow(10, power)
                    : power < 0 ? mantissa / Powers[-power] : mantissa * Powers[power];
                into.Add(negative ? -value : value);
                i = d;
            }
        }
    }

    static class MeshFile
    {
        // Tally numbers that the NEA viewer names (the convention of its IDAT database).
        static readonly Dictionary<int, string> IdatNames = new Dictionary<int, string>
            { { 4, "Flux" }, { 14, "Capture" }, { 24, "Fission" }, { 34, "Elastic Scattering" } };
        static readonly Regex Head = new Regex(@"^ *Mesh Tally Number +(\d+)");
        static readonly Regex DetectorArray = new Regex(@"^\s*DET(\w+)\s*=\s*\[");

        static InvalidDataException Damaged() =>
            new InvalidDataException("The file is damaged or incomplete: some mesh values are missing.");

        /// <summary>What is wrong with a tally: anything the reader did not expect means that it is damaged.</summary>
        static string InWords(Exception problem) => (problem as InvalidDataException ?? Damaged()).Message;

        /// <summary>Opens a file without keeping other programs, such as a running MCNP, from writing to it.</summary>
        static FileStream Share(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>How many bytes a file has once unpacked.</summary>
        public static long TextSize(string path)
        {
            using (FileStream file = Share(path))
            {
                long size = file.Length;
                int first = file.ReadByte(), second = file.ReadByte();
                file.Position = 0;
                if (first == 'P' && second == 'K') return new ZipArchive(file).Entries.Sum(e => e.Length);
                if (first != 0x1f || second != 0x8b || size <= 18) return size;
                file.Seek(-4, SeekOrigin.End);          // gzip ends with it, but only modulo 4 GB
                long unpacked = new BinaryReader(file).ReadUInt32();
                return unpacked > size && unpacked < 1100 * size ? unpacked : size;
            }
        }

        /// <summary>Reads all the mesh tallies of any supported file, zipped or not.</summary>
        public static List<Mesh> Open(string path, out string title)
        {
            using (FileStream file = Share(path))
            {
                Stream stream = file;
                int first = file.ReadByte(), second = file.ReadByte();
                file.Position = 0;
                if (first == 0x1f && second == 0x8b) stream = new GZipStream(file, CompressionMode.Decompress);
                else if (first == 'P' && second == 'K')
                {
                    var entries = new ZipArchive(file).Entries.Where(e => e.Name != "").ToList();
                    if (entries.Count != 1)
                        throw new InvalidDataException($"The ZIP must contain a single file, this one has {entries.Count}.");
                    stream = entries[0].Open();
                }
                List<Mesh> meshes = Read(new LineReader(stream), out title);
                title = title == "" ? Path.GetFileName(path) : title.Substring(0, Math.Min(title.Length, 250));
                foreach (Mesh mesh in meshes)
                {
                    mesh.Name = mesh.Name.Substring(0, Math.Min(mesh.Name.Length, 250));
                    mesh.Info = mesh.Info.Substring(0, Math.Min(mesh.Info.Length, 250));
                }
                return meshes;
            }
        }

        static List<Mesh> Read(LineReader reader, out string title)
        {
            var meshes = new List<Mesh>();
            var arrays = new Dictionary<string, List<double[]>>();
            bool mctal = false;
            string before = "";
            title = "";
            for (string line = reader.Line(); line != null; before = line, line = reader.Line())
            {
                if (line == "") continue;
                Match match;
                if (line.Contains("Number of histories") && title == "") title = before.Trim();
                else if ((match = Head.Match(line)).Success) meshes.Add(ReadFmesh(reader, int.Parse(match.Groups[1].Value)));
                else if (line.StartsWith("ntal"))
                {
                    mctal = true;
                    title = before.Trim();
                }
                else if (mctal && line.StartsWith("tally "))
                {
                    List<double> head = LineReader.Parse(line);
                    if (head.Count > 2 && head[2] < 0) meshes.Add(ReadTmesh(reader, head));     // a mesh tally
                }
                else if ((match = DetectorArray.Match(line)).Success)
                {
                    var row = new List<double>();
                    var rows = new List<double[]>();
                    while (reader.Numbers(row) > 0) rows.Add(row.ToArray());
                    reader.Back();
                    if ((reader.Line() ?? "").Contains("]")) arrays[match.Groups[1].Value] = rows;      // else it was cut short
                }
            }
            foreach (string name in arrays.Keys)
                if ("XYZ".All(axis => arrays.ContainsKey(name + axis)))
                    try { meshes.AddRange(ReadDetector(arrays, name)); }
                    catch (Exception error) when (!(error is OutOfMemoryException))
                    {
                        throw new InvalidDataException($"Detector {name} is damaged or incomplete: some mesh values are missing.", error);
                    }
            if (meshes.Count == 0)
                throw new InvalidDataException("There is no Cartesian mesh tally in this file. Supported: MCNP meshtal and mctal files, Serpent _det0.m files.");
            return meshes;
        }

        // ---------------------------------------------------------------- MCNP FMESH

        static Mesh ReadFmesh(LineReader reader, int number)
        {
            var mesh = new Mesh { Name = $"Mesh Tally Number {number,4}" };
            string NextLine()
            {
                string line = reader.Line();
                if (line == null) throw Damaged();
                if (!Head.IsMatch(line)) return line;
                reader.Back();
                throw Damaged();
            }
            try
            {
                string line, comment = IdatNames.TryGetValue(number, out string known) ? known : null;
                bool commented = false;
                while (!(line = NextLine()).Contains("Tally bin boundaries:"))
                {
                    line = line.Trim();
                    if (line == "") continue;
                    if (line.Contains("mesh tally") || line.Contains("user bin")) mesh.Info += (mesh.Info == "" ? "" : " ") + line;
                    else if (!commented) { comment = line; commented = true; }
                }
                if (comment != null) mesh.Name += " - " + comment;

                // Bin boundaries, one "name: numbers" line each, up to a blank line.
                var edges = new Dictionary<string, double[]>();
                double[] energies = { }, times = { };
                while ((line = NextLine()).Trim() != "")
                {
                    int colon = line.LastIndexOf(':');
                    string key = line.Substring(0, colon + 1);
                    if (key.Contains("direction"))
                    {
                        if (line.Skip(colon + 1).Any(c => char.IsLetter(c) && !"EeDd".Contains(c))) throw Damaged();    // a word
                        edges[key.Trim().Split(' ')[0]] = Even(Numbers(line, colon));
                    }
                    else if (key.Contains("Energy bin boundaries")) energies = Numbers(line, colon);
                    else if (key.Contains("Time bin boundaries")) times = Numbers(line, colon);
                }
                if (!edges.Keys.SequenceEqual(new[] { "X", "Y", "Z" }))
                    throw edges.ContainsKey("R") ? new InvalidDataException("Cylindrical mesh: only Cartesian meshes (GEOM=xyz) are supported.") : Damaged();
                mesh.Edges = edges.Values.ToArray();

                var values = new List<double[]>();
                var errors = new List<double[]>();
                while ((line = NextLine()).Trim() == "") { }
                if (line.Contains("Rel Error")) ReadColumns(reader, mesh, line.Contains("Volume") ? 4 : 2, values, errors);
                else
                {
                    reader.Back();
                    ReadMatrices(reader, mesh, values, errors);
                }
                mesh.Values = values.ToArray();
                mesh.Errors = errors.ToArray();
                mesh.Groups = GroupNames(energies, times, values.Count);
                mesh.Check();
            }
            catch (Exception problem) when (!(problem is OutOfMemoryException)) { mesh.Problem = InWords(problem); }
            return mesh;
        }

        static double[] Numbers(string line, int from) => LineReader.Parse(line.Substring(from + 1)).ToArray();

        /// <summary>MCNP rounds the edges to 2 decimals: gives evenly spaced ones their exact values back.</summary>
        static double[] Even(double[] edges)
        {
            if (edges.Length < 2) throw Damaged();
            int n = edges.Length - 1;
            double[] exact = edges.Select((_, i) => edges[0] + (edges[n] - edges[0]) * i / n).ToArray();
            return edges.Zip(exact, (a, b) => Math.Abs(a - b)).All(difference => difference < 0.0101) ? exact : edges;
        }

        /// <summary>OUT=col and cf: one row per cell, energy varying slowest and Z fastest.</summary>
        static void ReadColumns(LineReader reader, Mesh mesh, int columns, List<double[]> values, List<double[]> errors)
        {
            int cells = mesh.Size(0) * mesh.Size(1) * mesh.Size(2), at = cells;
            var row = new List<double>();
            while (reader.Numbers(row) > columns && !reader.IsText)
            {
                if (at == cells)
                {
                    values.Add(new double[cells]);
                    errors.Add(new double[cells]);
                    at = 0;
                }
                // The value and its error are counted from the right: what is before may run together.
                values[values.Count - 1][at] = row[row.Count - columns];
                errors[errors.Count - 1][at++] = row[row.Count - columns + 1];
            }
            if (row.Count > 0) reader.Back();
            if (values.Count == 0 || at != cells) throw Damaged();
        }

        /// <summary>OUT=ij, ik and jk: a table of values then one of errors for each layer and energy.</summary>
        static void ReadMatrices(LineReader reader, Mesh mesh, List<double[]> values, List<double[]> errors)
        {
            int[] size = mesh.Sizes, stride = { size[1] * size[2], size[2], 1 };
            var row = new List<double>();
            int tables = 0, across = 0, down = 1, layer = 2;
            void Table(double[] into)
            {
                // A line of column centres, then rows made of the row centre and its values.
                if (reader.Numbers(row) != size[across]) throw Damaged();
                for (int d = 0; d < size[down]; d++)
                {
                    if (reader.Numbers(row) != size[across] + 1) throw Damaged();
                    int at = tables % size[layer] * stride[layer] + d * stride[down];
                    for (int a = 0; a < size[across]; a++) into[at + a * stride[across]] = row[a + 1];
                }
            }
            for (string line = reader.Line(); line != null; line = reader.Line())
            {
                if (Head.IsMatch(line)) { reader.Back(); break; }
                Match match = Regex.Match(line, @"Tally Results: +([XYZ]) \(across\) by ([XYZ]) \(down\)");
                if (!match.Success) continue;
                across = "XYZ".IndexOf(match.Groups[1].Value);
                down = "XYZ".IndexOf(match.Groups[2].Value);
                layer = 3 - across - down;
                if (tables % size[layer] == 0)
                {
                    values.Add(new double[size[0] * stride[0]]);
                    errors.Add(new double[size[0] * stride[0]]);
                }
                Table(values[values.Count - 1]);
                while ((line = reader.Line()) != null && !line.Contains("Relative Errors"))
                    if (line.Trim() != "") throw Damaged();
                Table(errors[errors.Count - 1]);
                tables++;
            }
            if (tables == 0) throw new InvalidDataException("This tally has no values.");
            if (tables % size[layer] != 0) throw Damaged();
        }

        static Group[] GroupNames(double[] energies, double[] times, int count)
        {
            var names = energies.Skip(1).Select((high, i) => new Group(energies[i], high)).ToList();
            if (names.Count > 1) names.Add(new Group("Total"));
            if (times.Length > 0)
            {
                var spans = times.Skip(1).Select((high, i) => $"{Format.Number(times[i])} to {Format.Number(high)} shakes").ToList();
                if (spans.Count > 1) spans.Add("all times");
                names = names.SelectMany(energy => spans.Select(span => new Group($"{energy}, {span}"))).ToList();
            }
            // Anything else, such as D1SUNED's nuclide bins, is just numbered.
            return names.Count == count ? names.ToArray() : Enumerable.Range(1, count).Select(i => new Group("Bin " + i)).ToArray();
        }

        // ---------------------------------------------------------------- MCNPX TMESH

        static Mesh ReadTmesh(LineReader reader, List<double> head)
        {
            var mesh = new Mesh { Name = $"Mesh Tally Number {head[0],4}", Info = "TMESH mesh tally." };
            var row = new List<double>();
            double[] Fill(int count)
            {
                var found = new List<double>();
                while (found.Count < count)
                {
                    if (reader.Numbers(row) == 0) throw Damaged();
                    found.AddRange(row);
                }
                if (found.Count > count) throw Damaged();
                return found.ToArray();
            }
            try
            {
                if (head[2] != -1)
                    throw new InvalidDataException("Cylindrical or spherical mesh: only Cartesian meshes (RMESH) are supported.");
                string line;
                while (!(line = reader.Line() ?? throw Damaged()).StartsWith("f ")) { }
                int[] size = LineReader.Parse(line).Skip(2).Select(n => (int)n).ToArray();
                if (size.Length != 3) throw Damaged();
                double[] bounds = Fill(size.Sum() + 3);
                mesh.Edges = new[] { bounds.Take(size[0] + 1).ToArray(), bounds.Skip(size[0] + 1).Take(size[1] + 1).ToArray(),
                                     bounds.Skip(size[0] + size[1] + 2).ToArray() };
                while (!(line = reader.Line() ?? throw Damaged()).StartsWith("vals"))
                    if ("dusmcet".IndexOf(line[0]) >= 0 && LineReader.Parse(line).FirstOrDefault() > 1)
                        throw new InvalidDataException("RMESH tallies with several keywords are not supported: use one keyword per RMESH card.");
                double[] pairs = Fill(2 * size[0] * size[1] * size[2]);
                double[] values = new double[pairs.Length / 2], errors = new double[pairs.Length / 2];
                int at = 0;
                for (int z = 0; z < size[2]; z++)       // here X varies fastest
                    for (int y = 0; y < size[1]; y++)
                        for (int x = 0; x < size[0]; x++)
                        {
                            values[mesh.Index(x, y, z)] = pairs[at++];
                            errors[mesh.Index(x, y, z)] = pairs[at++];
                        }
                mesh.Values = new[] { values };
                mesh.Errors = new[] { errors };
                mesh.Groups = new[] { new Group("All energies") };
                mesh.Check();
            }
            catch (Exception problem) when (!(problem is OutOfMemoryException)) { mesh.Problem = InWords(problem); }
            return mesh;
        }

        // ---------------------------------------------------------------- Serpent

        static IEnumerable<Mesh> ReadDetector(Dictionary<string, List<double[]>> arrays, string name)
        {
            List<double[]> rows = arrays[name];
            double[][] edges = "XYZ".Select(axis => arrays[name + axis]).Select(
                e => e.Select(r => r[0]).Concat(new[] { e[e.Count - 1][1] }).ToArray()).ToArray();
            Group[] groups = arrays.TryGetValue(name + "E", out var energies)
                ? energies.Select(r => new Group(r[0], r[1])).ToArray() : new[] { new Group(1e-11, 20) };
            int cells = edges.Aggregate(1, (n, e) => n * (e.Length - 1)), bins = rows.Count / (groups.Length * cells);
            if (bins == 0 || rows.Count != bins * groups.Length * cells || rows.Any(r => r.Length < 12)) throw Damaged();
            for (int bin = 0; bin < bins; bin++)
            {
                var mesh = new Mesh
                {
                    Name = $"DET {name}" + (bins > 1 ? $" - bin {bin + 1}" : ""), Info = "Serpent detector.", Edges = edges, Groups = groups,
                    Values = groups.Select(_ => new double[cells]).ToArray(), Errors = groups.Select(_ => new double[cells]).ToArray(),
                };
                // Energy varies slowest, then the reaction, material or cell bins, then Z, Y and X.
                for (int g = 0; g < groups.Length; g++)
                    for (int i = 0; i < cells; i++)
                    {
                        double[] row = rows[(g * bins + bin) * cells + i];      // ten bin numbers, value, error
                        int x = i % mesh.Size(0), y = i / mesh.Size(0) % mesh.Size(1), z = i / mesh.Size(0) / mesh.Size(1);
                        mesh.Values[g][mesh.Index(x, y, z)] = row[10];
                        mesh.Errors[g][mesh.Index(x, y, z)] = row[11];
                    }
                yield return mesh.Check();
            }
        }
    }
}
