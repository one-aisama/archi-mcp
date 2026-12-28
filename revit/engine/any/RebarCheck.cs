using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>How the reinforcement of concrete elements lies, measured bar by bar, and how much steel there is in them.</summary>
sealed class RebarCheck : CheckCommand
{
    public override string Name => "check.rebar";
    public override string Title => "Check the reinforcement of concrete elements: cover, bars that overlap, stand too close or stick out of the concrete, stirrup corners without a bar, pieces without stirrups, steel mass and consumption";
    public override string Synonyms => "check reinforcement, check rebar cover, bars intersect, rebar clash, steel per cubic meter of concrete, reinforcement ratio, "
        + "cage does not fit the column, stirrup corner without bar";
    public override Field[] Fields =>
    [
        new("elements", Kind.Texts, "Concrete elements: numbers in the project or uid. If not named, all that have reinforcement") { Optional = true },
        Field.Mm("clear_mm", "Also name bars with a clear distance less than this. Touching does not count: that is how tied bars lie", 1, 1000) with { Optional = true },
        new("rows", Kind.Bool, "List the sets themselves too") { Optional = true },
        new("from", Kind.Number, "Which element in the count to continue from") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many findings to return (100 by default). For a bar of a neighboring element the element is named too: with_in; bars that have passed through each other crosswise are listed separately, in crosswise") { Optional = true, Whole = true, Min = 0, Max = 1000 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;

    /// <summary>What may have bars: the concrete elements of the model.</summary>
    static readonly BuiltInCategory[] Concrete =
        [BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_EdgeSlab, BuiltInCategory.OST_Parts, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_Ramps];

    /// <summary>And whatever else has bars, be it of any category.</summary>
    static List<Element> Everything(Document doc) => new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(Concrete)).WhereElementIsNotElementType()
        .Concat(new FilteredElementCollector(doc).WherePasses(Cage.Bars).Select(Cage.HostOf).Distinct().Select(doc.GetElement).Where(e => e is not null)).DistinctBy(e => e.Id)
        .Where(e => RebarHostData.IsValidHost(e)).OrderBy(e => e.Id.Value).ToList();

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, clock) = (work.Doc, Stopwatch.StartNew());
        var named = a.Texts("elements").Select((name, i) => work.Find(name, typeof(Element), RebarHostData.IsValidHost, $"{a.Where("elements")}[{i}]")
            ?? throw new Refusal("not_found", $"There is no concrete element '{name}' in the model", $"{a.Where("elements")}[{i}]")).DistinctBy(e => e.Id).ToList();
        var all = named.Count > 0 ? named : Everything(doc);
        var (from, limit) = (a.Whole("from", 0), a.Whole("limit", 100));
        var (rows, faults, bare, at, total) = (new JsonArray(), new JsonArray(), new List<string>(), from, 0);
        double steel = 0, concrete = 0;
        var (weightless, away) = (new HashSet<string>(), new List<Elsewhere>());
        // Bars of two elements are told once, where the first of the two is looked at.
        var (read, place) = (new Dictionary<ElementId, Cage.Row>(), all.Select((e, i) => (e.Id, i)).ToDictionary(p => p.Id, p => p.i));
        bool Before(Cage.Fault f) => f.With is { } with && place.TryGetValue(Cage.HostOf(with.Of), out var other) && other < at;
        var (across, crossings) = (new JsonArray(), 0);
        JsonObject In(Cage.Fault f)
        {
            var told = Cage.Told(work, f);
            told["in"] = work.NameOf(all[at]);
            return told;
        }
        for (; at < all.Count && clock.Elapsed.TotalSeconds < Seconds; at++)
        {
            var cage = new Cage(all[at], read: read);
            if (cage.Rows.Count == 0) { bare.Add(work.Words(all[at])); if (named.Count == 0) continue; }
            var found = cage.Bare().Concat(cage.Tight(a.Has("clear_mm") ? a.Number("clear_mm").Ft() : 0)).Concat(cage.Loose()).Where(f => !Before(f)).ToList();
            total += found.Count;
            away.AddRange(found.Select(f => f.Away).OfType<Elsewhere>());
            foreach (var f in found.Take(limit - faults.Count)) faults.Add((JsonNode)In(f));
            foreach (var f in cage.Crossing().Where(f => !Before(f))) if (crossings++ < Math.Min(limit, 20)) across.Add((JsonNode)In(f));
            foreach (var r in cage.Rows.Where(r => r.Mass is null)) weightless.Add(doc.GetElement(r.Of.GetTypeId())?.Name ?? r.Of.Name);
            (steel, concrete) = (steel + (cage.Kilogrammes ?? 0), concrete + cage.Volume);
            var row = new JsonObject
            {
                ["element"] = work.NameOf(all[at]), ["words"] = work.Words(all[at]), ["concrete_m3"] = Math.Round(cage.Volume, 3), ["kg"] = cage.Kilogrammes is { } kg ? Math.Round(kg, 2) : null,
                ["kg_m3"] = cage.Kilogrammes is { } mass && cage.Volume > 0 ? Math.Round(mass / cage.Volume, 1) : null, ["covers"] = Covers(all[at]), ["faults"] = found.Count,
            };
            if (a.Flag("rows")) row["rows"] = cage.Listed(work);
            rows.Add((JsonNode)row);
        }
        var reply = new JsonObject { ["elements"] = rows, ["faults"] = faults, ["faults_total"] = total, ["kg"] = Math.Round(steel, 1), ["concrete_m3"] = Math.Round(concrete, 3) };
        // One command for all that has to be joined the other way round, not one for every row.
        if (Elsewhere.Mend(work, away.DistinctBy(x => (x.Host.Id, string.Join(' ', x.In.Select(e => e.Id))))) is { } mend) reply["mend"] = mend;
        if (crossings > 0) reply["crosswise"] = new JsonObject { ["count"] = crossings, ["some"] = across };
        if (weightless.Count > 0) reply["no_mass"] = new JsonArray(weightless.Order(StringComparer.CurrentCulture).Take(30).Select(t => (JsonNode)t).ToArray());
        if (bare.Count > 0) reply["without_bars"] = new JsonObject { ["count"] = bare.Count, ["some"] = new JsonArray(bare.Take(20).Select(b => (JsonNode)b).ToArray()) };
        if (at < all.Count) reply["next_from"] = at;
        return reply;
    }

    /// <summary>The covers of its faces, those that are alike put together.</summary>
    public static JsonArray Covers(Element e) => new(Skin.Named(e).GroupBy(s => (s.Name, Cover: s.Side.Cover?.Name)).OrderBy(g => Array.FindIndex(Surfaces.Names, n => n.Key == g.Key.Name))
        .Select(g => (JsonNode)new JsonObject { ["faces"] = g.Key.Name, ["cover"] = g.Key.Cover, ["cover_mm"] = g.First().Side.Cover?.CoverDistance.Mm() }).ToArray());
}
