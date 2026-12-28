using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Asked and got, side by side. The only place where the two are compared.</summary>
sealed class Sheet
{
    public const double LengthTolerance = 0.1; // mm
    readonly List<(string Field, JsonNode? Asked, JsonNode? Got, bool Ok)> rows = [];
    /// <summary>Both sides are states of the element: nothing that only one of them has goes unsaid.</summary>
    bool states;

    public bool Ok => rows.All(r => r.Ok);
    /// <summary>Fields of the element in which something differs.</summary>
    public HashSet<string> Different => rows.Where(r => !r.Ok).Select(r => Top(r.Field)).ToHashSet();
    /// <summary>The same without the rows about these fields.</summary>
    public Sheet Without(ICollection<string> fields) { var rest = new Sheet(); rest.rows.AddRange(rows.Where(r => !fields.Contains(Top(r.Field)))); return rest; }
    static string Top(string field) => field.Split('.', '[')[0];
    public void Add(string field, JsonNode? asked, JsonNode? got, bool ok) => rows.Add((field, asked, got, ok));

    /// <summary>
    /// Compares every asked value with the element as it was read from the model. A field that is not named is not
    /// asked about; a null says that there must be nothing.
    /// </summary>
    public static Sheet Compare(Work work, Field[] fields, JsonObject asked, JsonObject got, bool states = false)
    {
        var sheet = new Sheet { states = states };
        sheet.Walk(work, fields, asked, got, "");
        return sheet;
    }

    void Walk(Work work, Field[] fields, JsonObject asked, JsonObject got, string at)
    {
        foreach (var f in fields)
        {
            if (!asked.TryGetPropertyValue(f.Name, out var a)) continue;
            var (g, name) = (got[f.Name], at + f.Name);
            if (a is null || g is null)
            {
                if (!IsNothing(a) || !IsNothing(g)) Add(name, work.Show(f, a), work.Show(f, g), false);
                continue;
            }
            if (f.IsWords(a) || f.IsWords(g)) { Add(name, a.DeepClone(), g.DeepClone(), JsonNode.DeepEquals(a, g)); continue; }
            if (f.Kind == Kind.Group) { Walk(work, f.Item, a.AsObject(), g.AsObject(), name + "."); continue; }
            if (f.Kind != Kind.List) { Add(name, work.Show(f, a), work.Show(f, g), Same(work, f, a, g) || f.OnArc is not null && SameArc(f, asked, got)); continue; }
            var (x, y) = (a.AsArray(), g.AsArray());
            // Of a state nothing is left out; of a request only what it names is asked about.
            JsonObject Asks(JsonNode item) => states ? Whole(work, f, item.AsObject()) : item.AsObject();
            if (f.Key is { } key)
            {
                // Mostly both call it by the same word. Only what is not found so is looked for under other names: such lists may be hundreds long.
                var (asks, gets) = (ByKey(x, key), ByKey(y, key));
                foreach (var item in x)
                {
                    var called = Args.KeyOf(item!, key);
                    // What nothing is told about is as usual, and that is a whole item without its name.
                    var same = (gets.GetValueOrDefault(called) ?? y.FirstOrDefault(o => Args.Alike(work, f, item!, o!))) is { } found ? Whole(work, f, found.AsObject()) : Usual(work, f, called);
                    if (same is not null) Walk(work, f.Item, Without(Asks(item!), key), same, $"{name}[{called}].");
                    else Add($"{name}[{called}]", work.Show(f.Item, item!.AsObject()), null, false);
                }
                if (states) foreach (var item in y.Where(o => !asks.ContainsKey(Args.KeyOf(o!, key)) && x.All(i => !Args.Alike(work, f, i!, o!))))
                    if (Usual(work, f, Args.KeyOf(item!, key)) is { } usual) Walk(work, f.Item, usual, Whole(work, f, item!.AsObject()), $"{name}[{Args.KeyOf(item!, key)}].");
                    else if (f.Sparse) Add($"{name}[{Args.KeyOf(item!, key)}]", null, work.Show(f.Item, item!.AsObject()), false);
                continue;
            }
            Add(name + ".count", x.Count, y.Count, x.Count == y.Count);
            if (f.AnyOrder)
            {
                var free = y.ToList();
                for (int i = 0; i < x.Count; i++)
                    if (free.FindIndex(o => Compare(work, f.Item, Asks(x[i]!), Whole(work, f, o!.AsObject())).Ok) is var found and >= 0) free.RemoveAt(found);
                    else Add($"{name}[{i}]", work.Show(f.Item, x[i]!.AsObject()), null, false);
                continue;
            }
            for (int i = 0; i < Math.Min(x.Count, y.Count); i++) Walk(work, f.Item, Asks(x[i]!), Whole(work, f, y[i]!.AsObject()), $"{name}[{i}].");
        }
    }

    static Dictionary<string, JsonNode> ByKey(JsonArray list, string key) => list.GroupBy(i => Args.KeyOf(i!, key)).ToDictionary(g => g.Key, g => g.First()!);

    static JsonObject? Usual(Work work, Field list, string called) => list.Usual?.Invoke(work, called);

    /// <summary>The item with all that goes without saying, where the list leaves that out.</summary>
    static JsonObject Whole(Work work, Field list, JsonObject item)
    {
        return Usual(work, list, list.Key is { } key ? Args.KeyOf(item, key) : "") is { } whole ? Over(whole, item) : item;
    }

    /// <summary>Puts these values over the others, group by group.</summary>
    public static JsonObject Over(JsonObject all, JsonObject these)
    {
        foreach (var (name, value) in these)
            if (value is JsonObject part && all[name] is JsonObject group) Over(group, part);
            else all[name] = value?.DeepClone();
        return all;
    }

    /// <summary>What an item is about has been compared already, maybe under two names of it.</summary>
    static JsonObject Without(JsonObject item, string key)
    {
        var rest = item.DeepClone().AsObject();
        rest.Remove(key);
        return rest;
    }

    /// <summary>No items and no list at all are the same, and so are an empty text and none.</summary>
    static bool IsNothing(JsonNode? value) => value is null or JsonArray { Count: 0 } || value is JsonValue v && v.TryGetValue(out string? text) && text.Length == 0;

    static bool Same(Work work, Field f, JsonNode a, JsonNode g) => f.Kind switch
    {
        // A whole turn changes nothing: half a turn is 180 and -180 alike.
        Kind.Number when f.Name.EndsWith("_deg") && f.Max - f.Min > 359 => Math.Abs(Math.IEEERemainder(a.GetValue<double>() - g.GetValue<double>(), 360)) <= 0.001,
        Kind.Number => Math.Abs(a.GetValue<double>() - g.GetValue<double>()) <= Tolerance(f.Name, a.GetValue<double>()),
        Kind.Point => f.Alike?.Invoke(work, a.ToJsonString(), g) ?? Near(a, g),
        // A line is the same from either end, unless its direction matters.
        Kind.Contour when f.Open && !f.Ordered => SameLine(a.AsArray(), g.AsArray()) || SameLine(a.AsArray(), new(g.AsArray().Reverse().Select(p => p!.DeepClone()).ToArray())),
        Kind.Contour => f.Ordered ? SameLine(a.AsArray(), g.AsArray()) : SameContour(a.AsArray(), g.AsArray(), f.Dims),
        Kind.Bool => a.GetValue<bool>() == g.GetValue<bool>(),
        // What is read from the model names elements by their permanent ids.
        Kind.Ref => a.ToString() == g.ToString() || work.Find(a.ToString(), f.Target, f.Fits)?.UniqueId == g.ToString(),
        Kind.Choice => a.ToString() == g.ToString(),
        _ => string.Equals(Plain(a.ToString()), Plain(g.ToString()), f.AnyCase ? StringComparison.CurrentCultureIgnoreCase : StringComparison.Ordinal) || f.Alike?.Invoke(work, Plain(a.ToString()), g) == true,
    };

    /// <summary>The same arc, whichever of its points tells it: then the middles are the same.</summary>
    static bool SameArc(Field mid, JsonObject asked, JsonObject got)
    {
        static XYZ At(JsonNode p) => new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p.AsArray().Count > 2 ? p[2]!.GetValue<double>().Ft() : 0);
        XYZ? Middle(JsonObject values)
        {
            var ends = mid.OnArc!.Split(' ').Select(n => values[n] ?? got[n]).OfType<JsonArray>().SelectMany(v => v[0] is JsonArray ? v.Select(p => At(p!)) : [At(v)]).ToList();
            try { return ends.Count == 2 ? Arc.Create(ends[0], ends[1], At(values[mid.Name]!)).Evaluate(0.5, true) : null; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }
        return Middle(asked) is { } a && Middle(got) is { } g && a.DistanceTo(g).Mm() <= LengthTolerance;
    }

    /// <summary>Revit ends lines its own way, may add one at the end and drops spaces around a text.</summary>
    public static string Plain(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    /// <summary>Lengths to 0.1 mm, angles to 0.001 degree, everything else to one part in a million.</summary>
    static double Tolerance(string name, double asked) => name.EndsWith("_mm") ? LengthTolerance : name.EndsWith("_deg") ? 0.001 : 1e-6 * Math.Max(1, Math.Abs(asked));

    static bool Corner(JsonNode? a, JsonNode? g, int dims) => Math.Sqrt(Enumerable.Range(0, dims).Sum(i => Math.Pow(a![i]!.GetValue<double>() - g![i]!.GetValue<double>(), 2))) <= LengthTolerance;
    static bool Near(JsonNode? a, JsonNode? g) =>
        a!.AsArray().Count == g!.AsArray().Count && Math.Sqrt(a.AsArray().Zip(g.AsArray(), (x, y) => Math.Pow(x!.GetValue<double>() - y!.GetValue<double>(), 2)).Sum()) <= LengthTolerance;

    /// <summary>The same closed line, from whichever corner and in whichever direction it is listed.</summary>
    static bool SameContour(JsonArray a, JsonArray g, int dims)
    {
        int n = a.Count;
        // The side from a corner to the next one may be an arc. In the other direction it is the side that comes before.
        double Bulge(JsonNode? p) => p!.AsArray() is var c && c.Count > dims ? c[dims]!.GetValue<double>() : 0;
        bool Side(int i, int j) => Math.Abs(Bulge(a[i]) - Bulge(g[(j + 2 * n) % n])) <= LengthTolerance;
        return n == g.Count && Enumerable.Range(0, n).Any(s => Enumerable.Range(0, n).All(i => Corner(a[i], g[(s + i) % n], dims) && Side(i, s + i)) || Enumerable.Range(0, n).All(i => Corner(a[i], g[(s - i + n) % n], dims) && Side(i, s - i - 1)));
    }

    /// <summary>The same points one after another. A line that ends where it begins may be listed from any of them.</summary>
    static bool SameLine(JsonArray a, JsonArray g)
    {
        int n = a.Count, round = n > 1 && n == g.Count && Near(a[0], a[n - 1]) && Near(g[0], g[n - 1]) ? n - 1 : 0;
        return n == g.Count && Enumerable.Range(0, Math.Max(1, round)).Any(s => Enumerable.Range(0, n).All(i => Near(a[i], g[round == 0 ? i : (s + i) % round])));
    }

    public JsonArray ToJson(bool onlyDifferent = false, string asked = "asked", string got = "got") => new(rows.Where(r => !onlyDifferent || !r.Ok)
        .Select(r => (JsonNode)new JsonObject { ["field"] = r.Field, [asked] = r.Asked?.DeepClone(), [got] = r.Got?.DeepClone(), ["ok"] = r.Ok }).ToArray());
}
