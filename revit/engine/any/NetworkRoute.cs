using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Finds a way at one height between two points round what stands there, with right turns only, and lays it.</summary>
sealed class NetworkRoute : Job
{
    static readonly Dictionary<string, BuiltInCategory[]> Obstacles = new()
    {
        ["walls"] = [BuiltInCategory.OST_Walls], ["columns"] = [BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns], ["framing"] = [BuiltInCategory.OST_StructuralFraming],
        ["networks"] = [BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_CableTray, BuiltInCategory.OST_Conduit],
    };

    public override string Name => "network.route";
    public override string Title => "Lay a run from point to point at one height around walls, columns, beams and other MEP systems, with 90° turns";
    public override string Synonyms => "route around, automatic routing, auto route, avoid columns, avoid obstacles, run a pipe around walls, "
        + "shortest path, route around obstacles";
    public override Field[] Fields =>
    [
        .. new NetworkRun().Fields.Where(f => f.Name is not ("points" or "branches" or "slope_permille")),
        new("from_mm", Kind.Point, "From [x, y], mm"), new("to_mm", Kind.Point, "To [x, y], mm"),
        Field.Mm("z_mm", "Run height from the level"),
        new("avoid", Kind.Texts, $"What to go around (without this: everything): {string.Join(", ", Obstacles.Keys)}") { Optional = true },
        Field.Mm("gap_mm", "Clearance from the run to an obstacle (default 100)", 0, 5000) with { Optional = true },
        Field.Mm("step_mm", "Search step: smaller is more precise and slower (default 250)", 50, 2000) with { Optional = true },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var level = work.Get<Level>(a, "level");
        var z = level.ProjectElevation + a.Number("z_mm").Ft();
        XYZ from = Placed.Plan3(a, "from_mm", z), to = Placed.Plan3(a, "to_mm", z);
        var size = new[] { "diameter_mm", "width_mm", "height_mm" }.Where(a.Has).Select(a.Number).DefaultIfEmpty(100).Max().Ft();
        var clear = size / 2 + (a.Has("gap_mm") ? a.Number("gap_mm") : 100).Ft();
        var avoid = a.Has("avoid") ? a.Texts("avoid") : Obstacles.Keys.ToArray();
        if (avoid.FirstOrDefault(x => !Obstacles.ContainsKey(x)) is { } unknown) throw new Refusal("bad_args", $"I do not know what '{unknown}' is. There are: {string.Join(", ", Obstacles.Keys)}", a.Where("avoid"));
        var blocked = Blocked(work.Doc, avoid.SelectMany(x => Obstacles[x]).ToList(), z, size / 2, clear);
        var way = Find(from, to, (a.Has("step_mm") ? a.Number("step_mm") : 250).Ft(), blocked)
            ?? throw new Refusal("not_found", "There is no path at this height: everything is blocked. Reduce gap_mm or step_mm, change the height or do not go around walls (avoid)", a.Where("to_mm"));

        var run = a.Json.DeepClone().AsObject();
        foreach (var own in new[] { "from_mm", "to_mm", "z_mm", "avoid", "gap_mm", "step_mm" }) run.Remove(own);
        run["points"] = new JsonArray(way.Select((p, i) =>
        {
            var point = new JsonObject { ["point_mm"] = Plan.Point(p) };
            if (i == 0) point["z_mm"] = a.Number("z_mm");
            return (JsonNode)point;
        }).ToArray());
        also.Add($"Path found: turns: {way.Count - 2}");
        var lay = new NetworkRun();
        foreach (var step in lay.Steps(work, Args.Check(JsonNode.Parse(run.ToJsonString()), lay.Fields, a.At), also)) yield return step;
    }

    /// <summary>Whether a point of the plan at this height is taken: straight elements by their axis, the rest by their box.</summary>
    static Func<XYZ, bool> Blocked(Document doc, List<BuiltInCategory> categories, double z, double half, double clear)
    {
        var tests = new List<Func<XYZ, bool>>();
        if (categories.Count > 0)
            foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(categories)).WhereElementIsNotElementType())
            {
                if (e.get_BoundingBox(null) is not { } box || box.Max.Z < z - half || box.Min.Z > z + half) continue;
                if (e.Location is LocationCurve { Curve: Line line })
                {
                    var (p, q) = (Plan.Down(line.GetEndPoint(0)), Plan.Down(line.GetEndPoint(1)));
                    if (p.DistanceTo(q) < 1e-3) continue;
                    var flat = Line.CreateBound(p, q);
                    var thick = e is Wall wall ? wall.Width / 2 : Math.Min(box.Max.X - box.Min.X, box.Max.Y - box.Min.Y) / 2;
                    tests.Add(at => flat.Distance(at) < thick + clear);
                }
                else tests.Add(at => at.X > box.Min.X - clear && at.X < box.Max.X + clear && at.Y > box.Min.Y - clear && at.Y < box.Max.Y + clear);
            }
        return at => tests.Any(t => t(Plan.Down(at)));
    }

    /// <summary>A* over a grid whose lines pass through both ends; a turn costs as much as a few steps.</summary>
    static List<XYZ>? Find(XYZ from, XYZ to, double step, Func<XYZ, bool> blocked)
    {
        const double Around = 20; // feet
        double[] Lines(double a, double b)
        {
            var (low, high) = (Math.Min(a, b) - Around, Math.Max(a, b) + Around);
            var count = (int)((high - low) / step) + 1;
            if (count > 700) throw new Refusal("bad_args", "The points are too far apart for this step: increase step_mm");
            return Enumerable.Range(0, count).Select(i => a + Math.Ceiling((low - a) / step) * step + i * step).Where(v => Math.Abs(v - a) > 1e-6 && Math.Abs(v - b) > step / 3).Append(a).Append(b).Distinct().Order().ToArray();
        }
        var (xs, ys) = (Lines(from.X, to.X), Lines(from.Y, to.Y));
        var start = (X: System.Array.IndexOf(xs, from.X), Y: System.Array.IndexOf(ys, from.Y), Way: -1);
        var goal = (X: System.Array.IndexOf(xs, to.X), Y: System.Array.IndexOf(ys, to.Y));
        (int X, int Y)[] moves = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        var (cost, back, open, taken) = (new Dictionary<(int, int, int), double> { [start] = 0 }, new Dictionary<(int, int, int), (int X, int Y, int Way)>(), new PriorityQueue<(int X, int Y, int Way), double>(), new Dictionary<(int, int), bool>());
        open.Enqueue(start, 0);
        while (open.TryDequeue(out var now, out _))
        {
            if ((now.X, now.Y) == goal)
            {
                var path = new List<(int X, int Y, int Way)> { now };
                while (back.TryGetValue(path[^1], out var before)) path.Add(before);
                path.Reverse();
                // Only the ends and the turns are points of the run.
                return path.Where((p, i) => i == 0 || i == path.Count - 1 || path[i + 1].Way != p.Way).Select(p => new XYZ(xs[p.X], ys[p.Y], from.Z)).ToList();
            }
            for (var m = 0; m < moves.Length; m++)
            {
                var next = (X: now.X + moves[m].X, Y: now.Y + moves[m].Y, Way: m);
                if (next.X < 0 || next.Y < 0 || next.X >= xs.Length || next.Y >= ys.Length || now.Way >= 0 && moves[now.Way].X == -moves[m].X && moves[now.Way].Y == -moves[m].Y) continue;
                var cell = (next.X, next.Y);
                if (!taken.TryGetValue(cell, out var there)) taken[cell] = there = cell != goal && blocked(new XYZ(xs[next.X], ys[next.Y], from.Z));
                if (there) continue;
                var total = cost[now] + Math.Abs(xs[next.X] - xs[now.X]) + Math.Abs(ys[next.Y] - ys[now.Y]) + (now.Way >= 0 && now.Way != m ? 3 : 0);
                if (cost.TryGetValue(next, out var known) && known <= total) continue;
                (cost[next], back[next]) = (total, now);
                open.Enqueue(next, total + Math.Abs(xs[next.X] - to.X) + Math.Abs(ys[next.Y] - to.Y));
            }
        }
        return null;
    }
}
