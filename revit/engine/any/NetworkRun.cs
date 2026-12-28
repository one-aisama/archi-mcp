using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>A run by its points with the fittings at every turn, size change and branch.</summary>
sealed class NetworkRun : Job
{
    static readonly string[] Sorts = ["duct", "pipe", "cable_tray", "conduit"];
    static readonly string[] Sizes = ["diameter_mm", "width_mm", "height_mm"];
    static Field[] Sized(string where) => [Field.Mm("diameter_mm", $"Diameter of a round run {where}", 1, 10000) with { Optional = true },
        Field.Mm("width_mm", $"Width of a rectangular run or cable tray {where}", 1, 10000) with { Optional = true }, Field.Mm("height_mm", $"Height of its section {where}", 1, 10000) with { Optional = true }];
    static readonly Field[] Points =
    [
        new("point_mm", Kind.Point, "Plan point [x, y], mm"),
        Field.Mm("z_mm", "Height here from the level: needed at the first point of the run, later points without it follow the slope or keep the previous one") with { Optional = true },
        .. Sized("from this point on, if it changes"),
    ];

    static Field Slope(string where) => new("slope_permille", Kind.Number, $"Slope {where}, ‰: plus: down from point to point, minus: up. Heights of points without z_mm are calculated from it") { Optional = true, Min = -1000, Max = 1000 };

    public override string Name => "network.run";
    public override string Title => "A run by points in one command: segments, elbows at turns, transitions at size changes, tees or taps at branches";
    public override string Synonyms => "run drains, waste stack, soil stack from floor to floor, "
        + "run a pipe, run duct, pipe run, route pipe, ventilation run, drainage piping, heating pipes, "
        + "run cable tray, riser, water supply piping, main line, route with turns";
    public override Field[] Fields =>
    [
        Id with { Title = "Id of the run: the segments get ids <id>.1, <id>.2…, the branches <id>.b1.1…" },
        new("sort", Kind.Choice, "What to lay") { Options = Sorts },
        new("type", Kind.Text, "Type: id or name"),
        Field.Ref<Level>("level", "Level the heights are measured from"),
        new("system", Kind.Text, "System type: id or name. Pipes and ducts need it, cable trays and conduits do not") { Optional = true },
        new("z_at", Kind.Choice, "What is at the given heights: the section axis (usual), the top or the bottom") { Options = ["axis", "top", "bottom"], Optional = true },
        .. Sized("from its start"), Slope("of the pipe"),
        new("points", Kind.List, "Points in order, at least two") { Item = Points },
        new("branches", Kind.List, "Branches. The first point of each lies on the run: at its point or in the middle of a segment; a size not named is that of the run there")
        {
            Optional = true, Item = [new("points", Kind.List, "Branch points, the first one on the run") { Item = Points }, Slope("of the branch, going from the run")],
        },
    ];

    sealed record Piece(string Id, XYZ Start, XYZ End, JsonObject Args);

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (id, sort) = (a.Text("id"), a.Text("sort"));
        var level = work.Get<Level>(a, "level");
        var z = level.ProjectElevation;
        var first = a.List("points").FirstOrDefault()?.Has("z_mm") == true ? a.List("points")[0].Number("z_mm")
            : throw new Refusal("bad_args", "The first point of the run needs a height z_mm", a.Where("points"));
        List<Piece> Lay(string prefix, Args way, Dictionary<string, double> sizes, double height)
        {
            var points = way.List("points");
            if (points.Length < 2) throw new Refusal("bad_args", "At least two points are needed", way.Where("points"));
            if (way.Has("slope_permille") && sort != "pipe") throw new Refusal("bad_args", "A slope is set for pipes; for the rest name the point heights z_mm", way.Where("slope_permille"));
            var falls = way.Has("slope_permille") ? way.Number("slope_permille") / 1000 : 0;
            var pieces = new List<Piece>();
            for (var i = 0; i + 1 < points.Length; i++)
            {
                var (from, to) = (points[i], points[i + 1]);
                foreach (var size in Sizes.Where(from.Has)) sizes[size] = from.Number(size);
                var z0 = from.Has("z_mm") ? from.Number("z_mm") : height;
                height = to.Has("z_mm") ? to.Number("z_mm") : Wire.Tidy(z0 - falls * Placed.Plan3(from, "point_mm", 0).DistanceTo(Placed.Plan3(to, "point_mm", 0)).Mm());
                var segment = new JsonObject
                {
                    ["id"] = $"{prefix}.{i + 1}", ["type"] = a.Text("type"), ["level"] = level.UniqueId, ["start_mm"] = from.Json["point_mm"]!.DeepClone(), ["end_mm"] = to.Json["point_mm"]!.DeepClone(),
                    ["z_mm"] = z0, ["end_z_mm"] = height,
                };
                if (a.Has("system")) segment["system"] = a.Text("system");
                if (a.Has("z_at")) segment["z_at"] = a.Text("z_at");
                foreach (var (name, value) in sizes) segment[name] = value;
                pieces.Add(new($"{prefix}.{i + 1}", Placed.Plan3(from, "point_mm", z + z0.Ft()), Placed.Plan3(to, "point_mm", z + height.Ft()), segment));
            }
            return pieces;
        }

        var main = Lay(id, a, Sizes.Where(a.Has).ToDictionary(s => s, a.Number), first);
        var branches = new List<List<Piece>>();
        foreach (var (branch, n) in a.List("branches").Select((b, n) => (b, n)))
        {
            var points = branch.List("points");
            var at = Placed.Plan3(points[0], "point_mm", 0);
            // The branch starts at the height of the run where it leaves it.
            var on = main.Select(p => (p, Line.CreateBound(p.Start, p.End))).Select(x => (x.p, Spot: Nearest(x.p, at))).FirstOrDefault(x => Plan.Near(x.Spot, at));
            if (on.p is null) throw new Refusal("bad_args", "The first point of the branch is not on the run", branch.Where("points"));
            // What the branch does not say of its size is as of the length it leaves.
            var sizes = Sizes.Where(s => on.p.Args.ContainsKey(s)).ToDictionary(s => s, s => on.p.Args[s]!.GetValue<double>());
            branches.Add(Lay($"{id}.b{n + 1}", branch, sizes, points[0].Has("z_mm") ? points[0].Number("z_mm") : (on.Spot.Z - z).Mm()));
        }
        Check(work, a, main, branches);

        // Revit turns every riser alike, whatever comes to it: the elbow would join a wide side to a narrow one.
        if (sort is "cable_tray" or "duct") foreach (var way in branches.Prepend(main)) Upright(way);

        // Where a tee goes in the middle of a length the run is laid as two lengths, so that a repeat finds them as they were.
        if (!Taps(work, a)) main = Split(id, main, branches.Select(b => b[0].Start).ToList());
        var runs = main.Concat(branches.SelectMany(b => b)).ToList();
        foreach (var piece in runs) yield return new JobStep(sort + ".create", piece.Args) { Loose = true };
        if (runs.Count > 1) yield return new JobStep("network.connect", new() { ["elements"] = new JsonArray(runs.Select(r => (JsonNode)new JsonObject { ["element"] = r.Id }).ToArray()) });
    }

    /// <summary>A riser of a tray is open to where the bend of the length beside it leaves it open; the wide side of a duct goes across that length.</summary>
    static void Upright(List<Piece> way)
    {
        static XYZ Flat(Piece p) => Plan.Down(p.End - p.Start);
        static bool Rises(Piece p) => Flat(p).GetLength().Mm() < 1;
        for (var i = 0; i < way.Count; i++)
        {
            if (!Rises(way[i]) || (way.Take(i).LastOrDefault(p => !Rises(p)) ?? way.Skip(i).FirstOrDefault(p => !Rises(p))) is not { } beside) continue;
            var open = Flat(beside) * (way[i].End.Z > way[i].Start.Z ? -1 : 1);
            var turned = Placed.Degrees(XYZ.BasisY.AngleOnPlaneTo(open, XYZ.BasisZ));
            if (!way[i].Args.ContainsKey("height_mm")) continue;
            way[i].Args["turn_deg"] = way[i].Args.ContainsKey("system") ? turned % 180 : turned;
        }
    }

    static bool Taps(Work work, Args a) => a.Text("sort") is "duct" or "pipe"
        && work.Find(a.Text("type"), typeof(MEPCurveType), at: a.Where("type")) is MEPCurveType { RoutingPreferenceManager.PreferredJunctionType: PreferredJunctionType.Tap };

    /// <summary>The lengths cut at the points that fall inside them, numbered anew along the run.</summary>
    static List<Piece> Split(string id, List<Piece> main, List<XYZ> at)
    {
        var parts = main.SelectMany(p =>
        {
            var inside = at.Where(q => Line.CreateBound(p.Start, p.End).Distance(q).Mm() <= Sheet.LengthTolerance && q.DistanceTo(p.Start).Mm() > 1 && q.DistanceTo(p.End).Mm() > 1)
                .OrderBy(q => q.DistanceTo(p.Start)).ToList();
            var ends = inside.Prepend(p.Start).Append(p.End).ToList();
            double Height(XYZ q) => p.Args["z_mm"]!.GetValue<double>() + (p.Args["end_z_mm"]!.GetValue<double>() - p.Args["z_mm"]!.GetValue<double>()) * p.Start.DistanceTo(q) / p.Start.DistanceTo(p.End);
            return ends.Zip(ends.Skip(1)).Select(x =>
            {
                var args = p.Args.DeepClone().AsObject();
                if (inside.Count > 0) (args["start_mm"], args["end_mm"], args["z_mm"], args["end_z_mm"]) = (Plan.Point(x.First), Plan.Point(x.Second), Height(x.First), Height(x.Second));
                return p with { Start = x.First, End = x.Second, Args = args };
            });
        }).ToList();
        return parts.Select((p, i) =>
        {
            p.Args["id"] = $"{id}.{i + 1}";
            return p with { Id = $"{id}.{i + 1}" };
        }).ToList();
    }

    static XYZ Nearest(Piece p, XYZ flat)
    {
        var (a, b) = (Plan.Down(p.Start), Plan.Down(p.End));
        var length = a.DistanceTo(b);
        var t = length < 1e-9 ? 0 : Math.Clamp((flat - a).DotProduct(b - a) / (length * length), 0, 1);
        return p.Start + (p.End - p.Start) * t;
    }

    /// <summary>What the type cannot do is told before anything is laid.</summary>
    static void Check(Work work, Args a, List<Piece> main, List<List<Piece>> branches)
    {
        var sort = a.Text("sort");
        var needsSystem = sort is "duct" or "pipe";
        if (needsSystem != a.Has("system")) throw new Refusal("bad_args", needsSystem ? "Pipes and ducts need a system type" : "Cable trays and conduits have no system", a.Where("system"));
        if (sort == "cable_tray" && branches.Count > 0 && work.Find(a.Text("type"), typeof(CableTrayType), at: a.Where("type")) is CableTrayType tray
            && !(tray.get_Parameter(BuiltInParameter.RBS_CURVETYPE_DEFAULT_TEE_PARAM) is { } tee && tee.AsElementId() != ElementId.InvalidElementId))
            throw new Refusal("not_supported", $"Cable tray type '{tray.Name}' has no tee: take a type 'with fittings' or set the tee in its properties (element.set)", a.Where("type"));
        if (sort is not ("duct" or "pipe")) return;
        var type = work.Find(a.Text("type"), sort == "pipe" ? typeof(PipeType) : typeof(DuctType), at: a.Where("type")) as MEPCurveType
            ?? throw new Refusal("not_found", $"Type '{a.Text("type")}' does not exist", a.Where("type"));
        var rules = type.RoutingPreferenceManager;
        var all = branches.Prepend(main).ToList();
        void Need(bool needed, string what, params RoutingPreferenceRuleGroupType[] groups)
        {
            if (needed && groups.All(g => rules.GetNumberOfRules(g) == 0))
                throw new Refusal("not_supported", $"The settings of type '{type.Name}' have no '{what}' fitting: load a family and add it to the type, or take another type", a.Where("type"));
        }
        var turns = all.Any(r => r.Zip(r.Skip(1)).Any(p => (p.First.End - p.First.Start).Normalize().DotProduct((p.Second.End - p.Second.Start).Normalize()) < 0.999999));
        var resizes = all.Any(r => r.Zip(r.Skip(1)).Any(p => Sizes.Any(s => (double?)p.First.Args[s] != (double?)p.Second.Args[s])));
        Need(turns, "elbow", RoutingPreferenceRuleGroupType.Elbows);
        Need(resizes, "transition", RoutingPreferenceRuleGroupType.Transitions);
        Need(branches.Count > 0, "tee or tap", RoutingPreferenceRuleGroupType.Junctions);
    }
}
