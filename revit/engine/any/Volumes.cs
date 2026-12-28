using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// How much there is to build: pieces, metres, square and cubic metres by types and by the materials of their layers, and
/// what that takes by the rates the request brings. Revit counts it from the bodies, so openings and joints are taken off.
/// </summary>
sealed class VolumesJob : CheckCommand
{
    static readonly (string Name, string Title)[] Keys = [("type", "by types and sizes"), ("material", "by layer materials"), ("level", "by levels")];
    static readonly string[] States = ["new", "demolished", "existing", "future"];
    static readonly BuiltInCategory[] OneBody =
    [
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Columns, BuiltInCategory.OST_GenericModel,
        BuiltInCategory.OST_Stairs, BuiltInCategory.OST_Ramps,
    ];

    public override string Name => "job.volumes";
    public override string Group => "ready jobs";
    public override string Title => "Quantity takeoff: counts, meters, square and cubic meters by types, layers and levels, openings subtracted; by the named rates, material consumption with waste and packs. Does not change the model";
    public override string Synonyms => "how much tile, square meters of tile, how many bricks, tonnes of steel, square meters of plaster, area net of openings, "
        + "material takeoff, quantity takeoff, "
        + "cost estimate, paint area, "
        + "concrete volume, steel weight, "
        + "how much concrete, wall area, brick count, bill of quantities, "
        + "tonnage, drywall area";
    public override Field[] Fields =>
    [
        new("categories", Kind.Texts, "Categories; if not named: everything that is built, installed and placed, without terrain") { Optional = true },
        new("type", Kind.Text, "Only this type") { Optional = true }, new("level", Kind.Text, "Only this level") { Optional = true },
        new("by", Kind.Texts, $"How to break it down: {string.Join(", ", Keys.Select(k => $"{k.Name} — {k.Title}"))}. By default [\"type\", \"material\"]") { Optional = true },
        new("states", Kind.Texts, "What to count in the request's phase: new — being built, demolished — being demolished, existing — existing. By default [\"new\", \"demolished\"], as separate rows") { Optional = true },
        new("use", Kind.List, "Material consumption for what is being built. The rates come from a standard or from the manufacturer")
        {
            Optional = true,
            Item =
            [
                new("name", Kind.Text, "What is consumed: 'Block adhesive'"),
                new("of", Kind.Group, "For what: matches what has all the named words")
                {
                    Item = [new("category", Kind.Text, "Category") { Optional = true }, new("type", Kind.Text, "Word from the type") { Optional = true }, new("material", Kind.Text, "Word from the layer material") { Optional = true }],
                },
                new("per", Kind.Choice, "The rate is given per cubic meter, square meter, meter or piece") { Options = ["m3", "m2", "m", "pcs"] },
                new("rate", Kind.Number, "Rate: how much per this unit") { Min = 0 }, new("unit", Kind.Text, "Unit of the consumption: kg, L, pcs"),
                new("waste_percent", Kind.Number, "Waste, %") { Optional = true, Otherwise = 0, Min = 0, Max = 100 },
                new("pack", Kind.Number, "How much is in one pack: to count whole packs") { Optional = true, Min = 1e-6 },
            ],
        },
        new("limit", Kind.Number, "How many rows to return") { Optional = true, Otherwise = 300, Whole = true, Min = 1, Max = 5000 },
    ];

    /// <summary>An element as a whole, or one material of it. In feet.</summary>
    sealed record Piece(Element Of, Category Category, string State, string Type, string? Size, Level? Level, double? Length, double? Area, double? Volume, string? Material = null, bool Paint = false)
    {
        public double? In(string unit) => unit switch
        {
            "pcs" => 1, "m" => Length * 0.3048, "m2" => Area is { } a ? UnitUtils.ConvertFromInternalUnits(a, UnitTypeId.SquareMeters) : null, _ => Volume is { } v ? UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.CubicMeters) : null,
        };
    }

    protected override JsonObject Tell(Work work, Args a)
    {
        string[] Some(string field, string[] of, string[] usual) => !a.Names(field) ? usual : a.Texts(field).Select((x, i) => of.Contains(x) ? x : throw new Refusal("bad_args", $"'{x}' is not allowed here: {string.Join(", ", of)}", $"{a.Where(field)}[{i}]")).ToArray();
        var (by, states) = (Some("by", Keys.Select(k => k.Name).ToArray(), ["type", "material"]), Some("states", States, ["new", "demolished"]));
        var (whole, split, left) = (new List<Piece>(), new List<Piece>(), new Dictionary<string, int>());
        // The ground is there before the house: it counts only when it is asked about.
        foreach (var e in Query.Filter(work.Doc, a).Where(e => Built(e) && (e is not Toposolid || a.Names("categories"))))
        {
            if (State(e, work.Stage.Phase) is not { } state) continue;
            if (!states.Contains(state)) { left[state] = left.GetValueOrDefault(state) + 1; continue; }
            var all = Whole(work, e, state);
            whole.Add(all);
            split.AddRange(Split(all));
        }

        bool types = by.Contains("type"), levels = by.Contains("level");
        var rows = (by.Contains("material") ? split : whole)
            .GroupBy(p => (p.State, Level: levels ? p.Level?.Name : null, Category: p.Category.Name, Type: types ? p.Type : null, Size: types ? p.Size : null, p.Material, p.Paint))
            .OrderBy(g => Array.IndexOf(States, g.Key.State)).ThenBy(g => levels ? g.First().Level?.ProjectElevation ?? double.MinValue : 0).ThenBy(g => g.Key.Category, StringComparer.CurrentCulture)
            .ThenBy(g => Pattern.Ordered(g.Key.Type ?? ""), StringComparer.Ordinal).ThenBy(g => Pattern.Ordered(g.Key.Size ?? ""), StringComparer.Ordinal).ThenBy(g => g.Key.Paint).ThenByDescending(g => g.Sum(p => p.Volume ?? 0)).ToList();
        var told = new JsonObject
        {
            ["rows"] = new JsonArray(rows.Take(a.Whole("limit", 300)).Select(g =>
            {
                var row = new JsonObject { ["category"] = g.Key.Category };
                foreach (var (name, value) in new[] { ("type", g.Key.Type), ("size", g.Key.Size), ("material", g.Key.Material), ("level", g.Key.Level), ("state", g.Key.State == "new" ? null : g.Key.State) }) if (value is not null) row[name] = value;
                if (g.Key.Paint) row["painted"] = true;
                row["count"] = g.Select(p => p.Of.Id).Distinct().Count();
                foreach (var (name, unit, digits) in new[] { ("length_m", "m", 2), ("area_m2", "m2", 2), ("volume_m3", "m3", 3) })
                    if (g.Any(p => p.In(unit) is not null)) row[name] = Math.Round(g.Sum(p => p.In(unit) ?? 0), digits, MidpointRounding.AwayFromZero);
                return (JsonNode)row;
            }).ToArray()),
            ["rows_total"] = rows.Count,
        };
        if (left.Count > 0) told["left_out"] = new JsonObject(left.OrderBy(x => Array.IndexOf(States, x.Key)).Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value)));
        if (a.Names("use")) told["use"] = new JsonArray(a.List("use").Select(u => (JsonNode)Used(work, u, whole, split)).ToArray());
        return told;
    }

    static JsonObject Used(Work work, Args u, List<Piece> whole, List<Piece> split)
    {
        var of = u.Group("of")!;
        if (!of.Has("category") && !of.Has("type") && !of.Has("material")) throw new Refusal("bad_args", "What the rate is for is not said: name a category, a word from the type or from the material", u.Where("of"));
        var sorts = of.Has("category") ? Terms.Categories(work.Doc, of.Text("category"), of.Where("category")).ToHashSet() : null;
        bool Said(string field, string? value) => !of.Has(field) || value?.Contains(of.Text(field), StringComparison.OrdinalIgnoreCase) == true;
        var from = (of.Has("material") ? split : whole).Where(p => p.State == "new" && sorts?.Contains(p.Category.Id) != false && Said("type", p.Type) && Said("material", p.Material)).ToList();
        if (from.Count == 0) throw new Refusal("not_found", "There is nothing like this among what was counted", u.Where("of"));
        var per = u.Text("per");
        if (from.FirstOrDefault(p => p.In(per) is null) is { } without) throw new Refusal("bad_args", $"For '{without.Type}'{(without.Material is null ? "" : $", {without.Material},")} Revit does not compute this measure: {per}", u.Where("per"));
        var amount = per == "pcs" ? from.Select(p => p.Of.Id).Distinct().Count() : from.Sum(p => p.In(per)!.Value);
        var need = amount * u.Number("rate") * (1 + u.Number("waste_percent") / 100);
        var told = new JsonObject { ["name"] = u.Text("name"), ["on"] = Math.Round(amount, 3), ["per"] = per, ["amount"] = Math.Round(need, 3), ["unit"] = u.Text("unit") };
        if (u.Has("pack")) told["packs"] = Math.Ceiling(need / u.Number("pack") - 1e-9);
        return told;
    }

    /// <summary>What is built, mounted or put in place. A stacked wall is told by the walls it is made of.</summary>
    static bool Built(Element e) => e.Category is { CategoryType: CategoryType.Model } && e.OwnerViewId == ElementId.InvalidElementId && e switch
    {
        Wall wall => !wall.IsStackedWall,
        WallSweep sweep => !sweep.GetWallSweepInfo().IsFixed,
        FamilyInstance => e.Category.BuiltInCategory is not (BuiltInCategory.OST_Entourage or BuiltInCategory.OST_Mass),
        HostObject or Stairs or Railing or MEPCurve or Rebar or RebarInSystem or DirectShape => true,
        _ => e.Category.BuiltInCategory == BuiltInCategory.OST_Ramps,
    };

    static string? State(Element e, Phase phase) => e.GetPhaseStatus(phase.Id) switch
    {
        ElementOnPhaseStatus.New or ElementOnPhaseStatus.Temporary or ElementOnPhaseStatus.None => "new",
        ElementOnPhaseStatus.Demolished => "demolished", ElementOnPhaseStatus.Existing => "existing", ElementOnPhaseStatus.Future => "future", _ => null,
    };

    /// <summary>Things whose bodies are the material itself. Of a door or a tap nobody buys the cubic metres.</summary>
    static bool Solid(Element e) => e is Wall { WallType.Kind: not WallKind.Curtain } || e is HostObject and not (Wall or CurtainSystem) || OneBody.Contains(e.Category.BuiltInCategory);

    static Piece Whole(Work work, Element e, string state)
    {
        double? Of(params BuiltInParameter[] some) => some.Select(p => e.get_Parameter(p)).FirstOrDefault(p => p is { HasValue: true, StorageType: StorageType.Double } && p.AsDouble() > 0)?.AsDouble();
        var type = work.Doc.GetElement(e.GetTypeId()) as ElementType;
        var hole = e is FamilyInstance { Host: Wall { WallType.Kind: WallKind.Basic } wall } insert && e.Category.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows ? Holes.In(wall)?.Of(insert) : null;
        return new(e, e.Category, state, type is null ? e.Name : Facts.TypeName(type), e.get_Parameter(BuiltInParameter.RBS_CALCULATED_SIZE)?.AsString() is { Length: > 0 } size ? size : null, Facts.LevelOf(e),
            Of(BuiltInParameter.STRUCTURAL_FRAME_CUT_LENGTH, BuiltInParameter.INSTANCE_LENGTH_PARAM, BuiltInParameter.CONTINUOUS_FOOTING_LENGTH, BuiltInParameter.REBAR_ELEM_TOTAL_LENGTH, BuiltInParameter.CURVE_ELEM_LENGTH),
            hole is { } h ? h.Width.Ft() * h.Height.Ft() : e is HostObject or Panel ? Of(BuiltInParameter.HOST_AREA_COMPUTED) : Of(BuiltInParameter.RBS_CURVE_SURFACE_AREA),
            Solid(e) ? Of(BuiltInParameter.HOST_VOLUME_COMPUTED) : Of(BuiltInParameter.REINFORCEMENT_VOLUME));
    }

    /// <summary>The materials of an element. What stands in layers has an area in each of them.</summary>
    static IEnumerable<Piece> Split(Piece whole)
    {
        var e = whole.Of;
        var ids = Solid(e) ? e.GetMaterialIds(false) : [];
        string Called(ElementId id) => e.Document.GetElement(id).Name;
        if (ids.Count == 0) yield return whole;
        else
        {
            bool layered = (e.Document.GetElement(e.GetTypeId()) as HostObjAttributes)?.GetCompoundStructure() is not null;
            double known = 0;
            foreach (var id in ids)
            {
                var volume = e.GetMaterialVolume(id);
                known += volume;
                yield return whole with { Material = Called(id), Volume = volume, Area = layered ? e.GetMaterialArea(id, false) : null, Length = ids.Count == 1 ? whole.Length : null };
            }
            if (whole.Volume is { } all && all - known > 0.01 * all) yield return whole with { Material = "no material assigned", Volume = all - known, Area = null, Length = null };
        }
        foreach (var id in e.GetMaterialIds(true)) yield return whole with { Material = Called(id), Paint = true, Volume = null, Length = null, Area = e.GetMaterialArea(id, true) };
    }
}
