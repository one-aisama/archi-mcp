using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Archi.Revit.Engine;

/// <summary>
/// The pages of a PDF, to tell whether two of them draw the same and to put pages of several files into one. It reads what Revit and this class
/// itself write: open tables of objects, no passwords. A file of another make is not understood, and that is told by null.
/// </summary>
sealed class PdfPages
{
    sealed record Ref(int To);
    /// <summary>Names, numbers and strings are kept letter for letter.</summary>
    sealed record Thing(object Value, byte[]? Stream);

    const string Mine = "/ArchiAlbum", Whose = "/ArchiSheet", Number = "/revit_metadata_view_sheet_number";
    const int Deep = 60;

    readonly byte[] bytes;
    readonly Dictionary<int, int> places = [];
    readonly Dictionary<int, Thing> read = [];
    readonly List<int> pages = [];
    /// <summary>Made by <see cref="Join"/>.</summary>
    public bool Ours { get; }
    public int Count => pages.Count;

    public static PdfPages? Of(byte[] file)
    {
        try { return new(file); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or FormatException or OverflowException or KeyNotFoundException or InvalidCastException or InvalidDataException) { return null; }
    }

    PdfPages(byte[] file)
    {
        bytes = file;
        var tail = Encoding.Latin1.GetString(file);
        var next = int.Parse(Regex.Match(tail[tail.LastIndexOf("startxref", StringComparison.Ordinal)..], @"\d+").Value);
        Dictionary<string, object>? first = null;
        for (var seen = new HashSet<int>(); seen.Add(next);)
        {
            var trailer = Table(next);
            first ??= trailer;
            if (trailer.ContainsKey("/Encrypt") || trailer.ContainsKey("/XRefStm")) throw new InvalidDataException();
            if (!trailer.TryGetValue("/Prev", out var before)) break;
            next = int.Parse((string)before);
        }
        Ours = first!.TryGetValue("/Info", out var info) && Dict(info).ContainsKey(Mine);
        Walk(Dict(first["/Root"])["/Pages"], 0);
    }

    /// <summary>One table of objects and what stands after it. A newer table goes before an older one.</summary>
    Dictionary<string, object> Table(int i)
    {
        if (Word(ref i) != "xref") throw new InvalidDataException();
        while (true)
        {
            if (Word(ref i) is var from && from == "trailer") return (Dictionary<string, object>)Parse(ref i, 0);
            var (start, count) = (int.Parse(from), int.Parse(Word(ref i)));
            for (int n = 0; n < count; n++)
            {
                var place = int.Parse(Word(ref i));
                Word(ref i);
                if (Word(ref i) == "n") places.TryAdd(start + n, place);
            }
        }
    }

    void Walk(object node, int depth)
    {
        if (depth > Deep) throw new InvalidDataException();
        var d = Dict(node);
        if ((string)d["/Type"] == "/Page") pages.Add(((Ref)node).To);
        else foreach (var kid in (List<object>)d["/Kids"]) Walk(kid, depth + 1);
    }

    Dictionary<string, object> Dict(object value) => (Dictionary<string, object>)(value is Ref r ? Get(r.To).Value : value);

    Thing Get(int number)
    {
        if (read.TryGetValue(number, out var known)) return known;
        // A number that no table has means nothing by the rules of PDF.
        if (!places.TryGetValue(number, out var i)) return new("null", null);
        if (Word(ref i) != $"{number}") throw new InvalidDataException();
        Word(ref i);
        if (Word(ref i) != "obj") throw new InvalidDataException();
        var value = Parse(ref i, 0);
        byte[]? stream = null;
        if (value is Dictionary<string, object> d && Word(ref i) == "stream")
        {
            i += bytes[i] == '\r' ? 2 : 1;
            var length = int.Parse((string)(d["/Length"] is Ref r ? Get(r.To).Value : d["/Length"]));
            stream = bytes.AsSpan(i, length).ToArray();
        }
        return read[number] = new(value, stream);
    }

    static bool Blank(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    static bool Ends(byte b) => Blank(b) || "()<>[]{}/%".Contains((char)b);

    void Skip(ref int i)
    {
        while (Blank(bytes[i]) || bytes[i] == '%')
            if (bytes[i] != '%') i++;
            else while (bytes[i] is not (10 or 13)) i++;
    }

    string Word(ref int i)
    {
        Skip(ref i);
        var from = i++;
        while (i < bytes.Length && !Ends(bytes[i])) i++;
        return Encoding.Latin1.GetString(bytes, from, i - from);
    }

    object Parse(ref int i, int depth)
    {
        if (depth > Deep) throw new InvalidDataException();
        Skip(ref i);
        var from = i;
        switch ((char)bytes[i])
        {
            case '<' when bytes[i + 1] == '<':
                i += 2;
                var d = new Dictionary<string, object>();
                for (Skip(ref i); bytes[i] != '>'; Skip(ref i)) d[Word(ref i)] = Parse(ref i, depth + 1);
                i += 2;
                return d;
            case '[':
                i++;
                var list = new List<object>();
                for (Skip(ref i); bytes[i] != ']'; Skip(ref i)) list.Add(Parse(ref i, depth + 1));
                i++;
                return list;
            case '<':
                while (bytes[i++] != '>') { }
                return Encoding.Latin1.GetString(bytes, from, i - from);
            case '(':
                for (int open = 0; ; i++)
                {
                    if (bytes[i] == '\\') { i++; continue; }
                    if (bytes[i] == '(') open++;
                    if (bytes[i] == ')' && --open == 0) break;
                }
                i++;
                return Encoding.Latin1.GetString(bytes, from, i - from);
        }
        var word = Word(ref i);
        if (!word.All(char.IsAsciiDigit)) return word;
        // Two numbers and a letter R name another object.
        var ahead = i;
        if (!char.IsAsciiDigit((char)bytes[Past(i)]) || !Word(ref ahead).All(char.IsAsciiDigit) || bytes[Past(ahead)] != 'R' || Word(ref ahead) != "R") return word;
        i = ahead;
        return new Ref(int.Parse(word));
    }
    int Past(int i) { Skip(ref i); return i; }

    /// <summary>Which sheet Archi has put on the page, or null.</summary>
    public string? SheetOf(int page) => Dict(new Ref(pages[page])).TryGetValue(Whose, out var said) ? Said((string)said) : null;
    /// <summary>The number of the sheet as Revit has written it into the page.</summary>
    public string? NumberOf(int page) => Dict(new Ref(pages[page])).TryGetValue(Number, out var said) ? Said((string)said) : null;

    static string Said(string raw)
    {
        byte[] all;
        if (raw[0] == '<') all = Convert.FromHexString(raw[1..^1]);
        else
        {
            var got = new List<byte>();
            for (int i = 1; i < raw.Length - 1; i++)
                if (raw[i] != '\\') got.Add((byte)raw[i]);
                else if (raw[++i] is >= '0' and <= '7')
                {
                    var octal = Regex.Match(raw[i..], "^[0-7]{1,3}").Value;
                    got.Add((byte)Convert.ToInt32(octal, 8));
                    i += octal.Length - 1;
                }
                else got.Add((byte)(raw[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', var c => c }));
            all = [.. got];
        }
        return (all is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode.GetString(all, 2, all.Length - 2) : all is [0xFF, 0xFE, ..] ? Encoding.Unicode.GetString(all, 2, all.Length - 2) : Encoding.Latin1.GetString(all)).TrimEnd('\0');
    }

    static byte[] Unpacked(Thing thing)
    {
        if (((Dictionary<string, object>)thing.Value).GetValueOrDefault("/Filter") is not "/FlateDecode" || ((Dictionary<string, object>)thing.Value).ContainsKey("/DecodeParms")) return thing.Stream!;
        using var plain = new MemoryStream();
        using (var packed = new ZLibStream(new MemoryStream(thing.Stream!), CompressionMode.Decompress)) packed.CopyTo(plain);
        return plain.ToArray();
    }

    /// <summary>Which letters the signs of a font stand for.</summary>
    Dictionary<int, char> Letters(object font)
    {
        var letters = new Dictionary<int, char>();
        if (Dict(font).GetValueOrDefault("/ToUnicode") is not Ref r || Get(r.To) is not { Stream: not null } table) return letters;
        foreach (Match part in Regex.Matches(Encoding.Latin1.GetString(Unpacked(table)), @"beginbf(char|range)(.*?)endbf", RegexOptions.Singleline))
            foreach (Match m in Regex.Matches(part.Groups[2].Value, part.Groups[1].Value == "char" ? @"<(?<a>[0-9A-Fa-f]+)>\s*<(?<to>[0-9A-Fa-f]{4})>" : @"<(?<a>[0-9A-Fa-f]+)>\s*<(?<b>[0-9A-Fa-f]+)>\s*<(?<to>[0-9A-Fa-f]{4})>"))
            {
                var (a, to) = (Convert.ToInt32(m.Groups["a"].Value, 16), Convert.ToInt32(m.Groups["to"].Value, 16));
                for (int n = 0, last = m.Groups["b"].Success ? Convert.ToInt32(m.Groups["b"].Value, 16) - a : 0; n <= last && n < 0x10000; n++) letters[a + n] = (char)(to + n);
            }
        return letters;
    }

    static readonly Regex Written = new(@"\[[^\]]*\]\s*TJ|<[0-9A-Fa-f]+>\s*Tj"), Moment = new(@"^\s*\d{1,4}[./-]\d{1,2}[./-]\d{1,4}\.?,?\s+\d{1,2}:\d{2}(:\d{2})?(\s?[AaPp][Mm])?\s*$"),
        Chance = new(@"/(?:(Element|ViewRegion)[\d-]+|[A-Z][A-Za-z]*\d*_?\d+)(?=\s)"), Rings = new(@"(?<=\s)(?:-?[\d.]+ -?[\d.]+ m(?:\s+-?[\d.]+ -?[\d.]+ l)+\s+h\s+)+"), Pair = new(@"(\S+) (\S+) [ml]");

    /// <summary>Closed outlines told by corners alone, each from its first one from the left: Revit starts them wherever it happens to.</summary>
    static string Corners(Match rings) => string.Join("\n", rings.Value.Split('h', StringSplitOptions.RemoveEmptyEntries).Where(r => r.Contains('m')).Select(Corners).Order(StringComparer.Ordinal)) + "\n";
    static string Corners(string ring)
    {
        var all = Pair.Matches(ring).Select(m => (X: double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Y: double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).ToList();
        for (int i = 0; i < all.Count && all.Count > 3;)
        {
            var (a, b, c) = (all[(i + all.Count - 1) % all.Count], all[i], all[(i + 1) % all.Count]);
            var (x, y) = (c.X - a.X, c.Y - a.Y);
            var (length, off) = (Math.Sqrt(x * x + y * y), Math.Abs(x * (b.Y - a.Y) - y * (b.X - a.X)));
            if (b == a || (length > 0 && off < 0.001 * length)) { all.RemoveAt(i); i = Math.Max(0, i - 1); } else i++;
        }
        var first = all.IndexOf(all.Min());
        return string.Join(" ", all.Skip(first).Concat(all.Take(first)).Select(p => $"{p.X:0.##} {p.Y:0.##}"));
    }

    /// <summary>
    /// What the page draws, in a few letters. Four things in it are no change for whoever holds the sheet: the fonts, which get names of chance
    /// in each file, the numbers of elements, for a line may be drawn anew at its old place, the corner an outline starts from, and the moment of
    /// printing in the stamp.
    /// </summary>
    public string Look(int page)
    {
        var (said, met) = (new MemoryStream(), new Dictionary<int, int>());
        void Tell(string text) => said.Write(Encoding.Latin1.GetBytes(text + "\n"));
        var own = Dict(new Ref(pages[page]));
        var used = own.TryGetValue("/Resources", out var held) && Dict(held).TryGetValue("/Font", out var all) ? Dict(all) : [];
        var fonts = used.ToDictionary(f => f.Key, f => "/" + Regex.Replace(Dict(f.Value).TryGetValue("/BaseFont", out var name) ? (string)name : f.Key, @"^/([A-Z]{6}\+)?", ""));
        List<Dictionary<int, char>> letters = used.Values.Select(Letters).ToList();
        string Still(Match m)
        {
            var signs = string.Concat(Regex.Matches(m.Value, "<([0-9A-Fa-f]+)>").Select(x => x.Groups[1].Value));
            if (signs.Length is < 44 or > 100 || signs.Length % 4 != 0) return m.Value;
            var codes = Enumerable.Range(0, signs.Length / 4).Select(i => Convert.ToInt32(signs.Substring(i * 4, 4), 16)).ToList();
            return letters.Any(l => Moment.IsMatch(string.Concat(codes.Select(c => l.GetValueOrDefault(c, '?'))))) ? "moment" : m.Value;
        }
        // The drawing itself may be cut into several streams between any two of its words.
        IEnumerable<byte[]> Parts(object value) => value switch
        {
            Ref r when Get(r.To) is { Stream: not null } its => [Unpacked(its)],
            Ref r => Parts(Get(r.To).Value),
            List<object> list => list.SelectMany(Parts),
            _ => [],
        };
        string Drawn(object value) => Written.Replace(Rings.Replace(Chance.Replace(Regex.Replace(string.Join(" ", Parts(value).Select(Encoding.Latin1.GetString)), @"\s+", " "),
            m => m.Groups[1].Success ? "/" + m.Groups[1].Value : fonts.GetValueOrDefault(m.Value, m.Value)), Corners), Still);
        void Feed(object value)
        {
            switch (value)
            {
                case Ref r:
                    if (!met.TryAdd(r.To, met.Count)) { Tell($"#{met[r.To]}"); return; }
                    var its = Get(r.To);
                    if (its.Stream is null) { Feed(its.Value); return; }
                    Feed(((Dictionary<string, object>)its.Value).Where(p => p.Key is not ("/Length" or "/Filter")).ToDictionary());
                    said.Write(Unpacked(its));
                    return;
                case Dictionary<string, object> d:
                    foreach (var (key, v) in d.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        if (key is "/Parent" or "/Font" or Whose or "/Metadata") continue;
                        Tell(key);
                        if (key == "/Contents") Tell(Drawn(v)); else Feed(v);
                    }
                    return;
                case List<object> list: Tell("["); foreach (var v in list) Feed(v); return;
                default: Tell((string)value); return;
            }
        }
        Feed(own);
        foreach (var font in fonts.Values.Order(StringComparer.Ordinal)) Tell(font);
        return Convert.ToHexString(SHA256.HashData(said.ToArray()));
    }

    /// <summary>One file of these pages, with a bookmark to each.</summary>
    public static byte[] Join(string title, IReadOnlyList<(PdfPages Of, int Page, string Sheet, string Name)> all)
    {
        const int Root = 1, Tree = 2, Info = 3, Marks = 4;
        var (file, starts, last) = (new MemoryStream(), new Dictionary<int, long>(), Marks);
        void Put(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        void Begin(int number) { starts[number] = file.Position; Put($"{number} 0 obj\n"); }
        static string Text(string said) => $"<FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(said))}>";

        Put("%PDF-1.6\n%\u00E2\u00E3\u00CF\u00D3\n");
        var numbers = all.Select(p => p.Of).Distinct().ToDictionary(f => f, _ => new Dictionary<int, int>());
        var own = all.Select(p => numbers[p.Of][p.Of.pages[p.Page]] = ++last).ToList();
        var marks = all.Select(_ => ++last).ToList();
        var left = new Queue<(PdfPages Of, int From, int To)>();
        void Write(PdfPages of, object value)
        {
            switch (value)
            {
                case Ref r:
                    if (!numbers[of].TryGetValue(r.To, out var to))
                    {
                        // A link to a page that is not taken leads nowhere.
                        if (of.pages.Contains(r.To)) { Put("null"); return; }
                        left.Enqueue((of, r.To, numbers[of][r.To] = to = ++last));
                    }
                    Put($"{to} 0 R");
                    return;
                case Dictionary<string, object> d:
                    Put("<<");
                    foreach (var (key, v) in d) { Put(key + " "); Write(of, v); }
                    Put(">>");
                    return;
                case List<object> list:
                    Put("[");
                    foreach (var v in list) { Write(of, v); Put(" "); }
                    Put("]");
                    return;
                default: Put((string)value); return;
            }
        }
        foreach (var ((of, page, sheet, _), number) in all.Zip(own))
        {
            Begin(number);
            Put($"<</Parent {Tree} 0 R {Whose} {Text(sheet)}");
            foreach (var (key, v) in of.Dict(new Ref(of.pages[page]))) if (key is not ("/Parent" or Whose or "/StructParents")) { Put(key + " "); Write(of, v); }
            Put(">>\nendobj\n");
        }
        while (left.TryDequeue(out var next))
        {
            var (value, stream) = next.Of.Get(next.From);
            Begin(next.To);
            Write(next.Of, stream is null ? value : ((Dictionary<string, object>)value).ToDictionary(p => p.Key, p => p.Key == "/Length" ? $"{stream.Length}" : p.Value));
            if (stream is not null) { Put("\nstream\n"); file.Write(stream); Put("\nendstream"); }
            Put("\nendobj\n");
        }
        for (int i = 0; i < marks.Count; i++)
        {
            Begin(marks[i]);
            Put($"<</Title {Text(all[i].Name)}/Parent {Marks} 0 R/Dest[{own[i]} 0 R/Fit]{(i > 0 ? $"/Prev {marks[i - 1]} 0 R" : "")}{(i < marks.Count - 1 ? $"/Next {marks[i + 1]} 0 R" : "")}>>\nendobj\n");
        }
        Begin(Tree);
        Put($"<</Type/Pages/Count {own.Count}/Kids[{string.Join(" ", own.Select(n => $"{n} 0 R"))}]>>\nendobj\n");
        Begin(Marks);
        Put($"<</Type/Outlines/Count {marks.Count}/First {marks[0]} 0 R/Last {marks[^1]} 0 R>>\nendobj\n");
        Begin(Info);
        Put($"<</Title {Text(title)}/Creator {Text("Archi, Autodesk Revit")}/CreationDate(D:{DateTime.Now:yyyyMMddHHmmss}){Mine} true>>\nendobj\n");
        Begin(Root);
        Put($"<</Type/Catalog/Pages {Tree} 0 R/Outlines {Marks} 0 R/PageLabels<</Nums[{string.Join(" ", all.Select((p, i) => $"{i}<</P {Text(p.Name)}>>"))}]>>>>\nendobj\n");
        var table = file.Position;
        Put($"xref\n0 {last + 1}\n0000000000 65535 f \n");
        for (int n = 1; n <= last; n++) Put($"{starts[n]:0000000000} 00000 n \n");
        var id = Convert.ToHexString(MD5.HashData(file.ToArray()));
        Put($"trailer\n<</Size {last + 1}/Root {Root} 0 R/Info {Info} 0 R/ID[<{id}><{id}>]>>\nstartxref\n{table}\n%%EOF\n");
        return file.ToArray();
    }
}
