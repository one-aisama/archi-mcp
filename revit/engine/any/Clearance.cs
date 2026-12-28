using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>Whether the place that a thing needs is free. How big it has to be, the agent says: no norm is known here.</summary>
sealed class ClearanceCheck : CheckCommand
{
    public override string Name => "check.clearance";
    public override string Title => "Clear zones: what is in the way in front of a door, panel or fixture, in the swing of a door, above steps, under a beam or pipe, in a room by height; by how much and where. You set the zone sizes";
    public override string Synonyms => "will I hit my head, headroom under stairs, room in front of a door, free space in front of a panel, service zone, "
        + "access to a cabinet, door hits a cabinet, will a gurney fit, will a wheelchair pass, does the door open fully, passage width, clearance, "
        + "headroom, maintenance zone, enough space in front";

    /// <summary>Zones that begin at a side of a thing and go away from it.</summary>
    static readonly string[] Aside = ["front", "back", "left", "right", "both", "around", "pull", "push"];

    public override Field[] Fields =>
    [
        new("a", Kind.Group, "Near what to check") { Item = Chosen.Fields },
        new("b", Kind.Group, "What may be in the way; not named: everything that stands in the model") { Optional = true, Item = Chosen.ByKind },
        new("where", Kind.Choice, "Where the zone is: front means before the face, back behind the back, left and right to the side of one who looks at the face, both in front and behind, around on all four sides; for a door, pull is where it is pulled from, push where it is pushed from, swing where the leaf passes; "
            + "over is above the top (steps, landings, floor), under below the bottom (stair run, beam, conduit, ceiling): the floor is in the way too; inside is inside a room, doors and windows in its walls are not in the way. For a wall, front is the street side, back the other one")
        { Options = [.. Aside, "swing", "over", "under", "inside"] },
        Field.Mm("front_mm", "Depth of the zone from the door, wall or object", 1, 50_000) with { Optional = true },
        Field.Mm("side_mm", "How much wider than the object or opening itself the zone is on each side", 0, 10_000) with { Optional = true },
        Field.Mm("latch_mm", "For a door: how much wider still the zone is on the handle side", 0, 10_000) with { Optional = true },
        Field.Mm("height_mm", "Zone height: from the floor, and for over and under from the surface. Not named for swing: the door height", 1, 50_000) with { Optional = true },
        Field.Mm("bottom_mm", "Height from which the zone starts: what is lower, for example a baseboard and a threshold, is not in the way", 0, 50_000) with { Optional = true, Otherwise = 50 },
        Field.Mm("tolerance_mm", "Do not count intrusions smaller than this", 0, 1000) with { Optional = true, Otherwise = 20 },
        new("in_links", Kind.Bool, "What stands in loaded linked files may be in the way too") { Optional = true },
        new("from", Kind.Number, "From which element of a, by count, to continue") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many obstructions to return") { Optional = true, Otherwise = 100, Whole = true, Min = 0, Max = 1000 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;

    protected override JsonObject Tell(Work work, Args a)
    {
        var clock = Stopwatch.StartNew();
        var (where, from, limit) = (a.Text("where"), a.Whole("from", 0), a.Whole("limit", 100));
        void Takes(string field, bool needed, bool may)
        {
            if (needed && !a.Has(field)) throw new Refusal("bad_args", $"For where = {where}, {field} is needed: the command does not know the codes and does not choose the zone size", a.Where(field));
            if (!may && a.Has(field)) throw new Refusal("bad_args", $"For where = {where}, the field {field} means nothing", a.Where(field));
        }
        Takes("front_mm", Aside.Contains(where), Aside.Contains(where));
        Takes("side_mm", false, Aside.Contains(where));
        Takes("latch_mm", false, where is "front" or "back" or "both" or "pull" or "push");
        Takes("height_mm", where != "swing", true);
        if (a.Has("height_mm") && a.Number("height_mm") <= a.Number("bottom_mm")) throw new Refusal("bad_args", "The top of the zone is not above its bottom bottom_mm", a.Where("height_mm"));

        var all = Chosen.Of(work, a.Group("a")!);
        var first = all.Where(work.Stage.Has).ToList();
        var reply = new JsonObject();
        var zones = new Zones(work, a, new Around(work, a.Group("b"), a.Flag("in_links") ? a.Where("in_links") : null, reply));
        // All kinds of doors at once: leaves are looked at together with those of the doors beside.
        if (Aside.Contains(where) && first.Any(Zones.IsDoor) || where == "swing") zones.Doors.Look(new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>());

        var (rows, skipped, total, clear, looked, at) = (new JsonArray(), new List<JsonNode>(), 0, 0, 0, from);
        for (; at < first.Count && clock.Elapsed.TotalSeconds < Seconds; at++)
        {
            List<JsonObject> met;
            try { met = zones.Met(first[at]); }
            catch (Refusal r) when (r.Code == "not_supported")
            {
                skipped.Add(new JsonObject { ["a"] = Thing.Told(first[at]), ["why"] = r.Message });
                continue;
            }
            looked++;
            total += met.Count;
            if (met.Count == 0) clear++;
            foreach (var row in met.Take(limit - rows.Count)) rows.Add((JsonNode)row);
        }
        reply["elements_a"] = first.Count;
        reply["checked_a"] = looked;
        reply["clear_a"] = clear;
        reply["total"] = total;
        reply["obstacles"] = rows;
        if (skipped.Count > 0) (reply["skipped_total"], reply["skipped"]) = (skipped.Count, new JsonArray(skipped.Take(20).ToArray()));
        if (all.Count > first.Count) reply["other_stage"] = all.Count - first.Count;
        if (at < first.Count) reply["next_from"] = at;
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }
}

/// <summary>The places that have to be free beside one thing after another, and what gets into them.</summary>
sealed class Zones(Work work, Args a, Around around)
{
    /// <param name="Edges">Its edges by name: the way out of each and how far the zone goes that way. Empty where only the free height is asked.</param>
    /// <param name="Way">The way in which the free depth is measured from the start of the zone.</param>
    /// <param name="Part">The run or the landing of a stair that the zone is over or under.</param>
    sealed record Zone(string Name, List<Cell> Cells, List<(string Name, XYZ Out, double To)> Edges, XYZ? Way = null, double Start = 0, Leaf? Leaf = null, Element? Part = null);

    public readonly Doorways Doors = new(work);
    readonly double front = Ft(a, "front_mm"), aside = Ft(a, "side_mm"), latch = Ft(a, "latch_mm"), height = Ft(a, "height_mm"), bottom = Ft(a, "bottom_mm"), tolerance = Ft(a, "tolerance_mm");
    readonly string where = a.Text("where");

    /// <summary>Nearer than this to a run of a stair is the run itself, and not its upper or lower turn.</summary>
    static readonly double Itself = 1000.0.Ft();
    const string Near = "near";
    /// <summary>At the edges of a stair a wall or its own stringer may lean over the steps a little, mm.</summary>
    const double Edge = 50;

    static double Ft(Args a, string field) => a.Has(field) ? a.Number(field).Ft() : 0;
    static Refusal No(string why) => new("not_supported", why);
    /// <summary>What stands in the walls beside a room or a floor does not take of its place, unless it is asked about.</summary>
    static bool InWall(Element e) => e.Category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;

    /// <summary>What is in the way of this thing, nearest first.</summary>
    public List<JsonObject> Met(Element e)
    {
        // The thing itself, what it stands in and what it is put together of are never in its own way.
        var own = new HashSet<ElementId> { e.Id };
        var zones = where switch
        {
            "over" or "under" => Heights(e, own),
            "inside" => [Inside(e)],
            "swing" => Swings(e, own),
            _ => Sides(e, own),
        };
        var met = new List<(JsonObject Row, double Free)>();
        foreach (var zone in zones)
        {
            var (min, max) = (Least(zone.Cells.Select(c => c.Min)), -Least(zone.Cells.Select(c => -c.Max)));
            bool Own(Thing t) => t.Link is null && (own.Contains(t.Element.Id) || e is FamilyInstance && Thing.Whole(t.Element).Id == Thing.Whole(e).Id) || where is "inside" or "over" or "under" && !a.Has("b") && InWall(t.Element);
            var things = around.Near(min, max, option: e.DesignOption).Where(t => !Own(t)).ToList();
            // Of a stair, its other runs and landings are over and under this one, and a spiral run is so to itself.
            var near = new HashSet<ElementId>();
            if (zone.Part is not null && things.RemoveAll(t => t.Link is null && t.Element.Id == e.Id) > 0)
            {
                near = [zone.Part.Id, .. zone.Part is StairsRun run ? run.GetAllSupports() : ((StairsLanding)zone.Part).GetAllSupports()];
                things.AddRange(((Stairs)e).GetStairsSupports().Select(work.Doc.GetElement).Concat(Parts((Stairs)e)).Select(p => around.Of(p) is { } s ? new Thing(p, null, s) : null).OfType<Thing>());
            }
            foreach (var g in things.SelectMany(t => zone.Cells.SelectMany(c => t.Surface.In(c).Select(p => (Thing: t, P: p, Rise: c.Rise(p))))).Where(x => !near.Contains(x.Thing.Element.Id) || Math.Abs(x.Rise) > Itself)
                .GroupBy(x => (x.Thing.Link, Thing.Whole(x.Thing.Element).Id)))
                if (Row(zone, g.Select(x => (x.P, x.Rise)).ToList()) is var (told, free))
                {
                    var row = new JsonObject { ["a"] = Thing.Told(e), ["zone"] = zone.Name };
                    if (zone.Part is not null) row["part"] = Thing.Told(zone.Part);
                    row["b"] = (g.First().Thing with { Element = Thing.Whole(g.First().Thing.Element) }).Told();
                    foreach (var (name, value) in told) row[name] = value?.DeepClone();
                    met.Add((row, free));
                }
            if (zone.Leaf is not null) met.AddRange(Leaves(e, zone, min, max));
        }
        return met.OrderBy(m => m.Free).Select(m => m.Row).ToList();
    }

    static XYZ Least(IEnumerable<XYZ> points) => points.Aggregate((p, q) => new(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), Math.Min(p.Z, q.Z)));

    /// <summary>What a thing takes of a zone, or null when it is no more than the tolerance.</summary>
    (JsonObject Told, double Free)? Row(Zone zone, List<(XYZ P, double Rise)> inside)
    {
        var points = inside.Select(x => x.P).ToList();
        var told = new JsonObject();
        double free;
        if (zone.Leaf is { } leaf)
        {
            // Right at the hinge anything is at any angle.
            var met = points.Where(p => Plan.Down(p - leaf.Hinge).GetLength() > 20.0.Ft()).ToList();
            if (met.Count == 0) return null;
            var turn = Math.Max(0, met.Min(leaf.Turn));
            var near = met.Min(p => Plan.Down(p - leaf.Hinge).GetLength());
            var into = Math.Min(leaf.Width - near, (leaf.Degrees - turn) * Math.PI / 180 * leaf.Width);
            if (into <= tolerance) return null;
            free = turn * Math.PI / 180 * leaf.Width;
            (told["opens_deg"], told["of_deg"], told["from_hinge_mm"], told["into_mm"]) = (Math.Round(turn, 1), Math.Round(leaf.Degrees, 1), Round(near), Round(into));
        }
        else if (zone.Way is { } way)
        {
            free = Math.Max(0, points.Min(way.DotProduct) - zone.Start);
            // The least move of an edge of the zone that would leave the thing outside. Only what is at the wall itself can be told to stick out of it.
            var (edge, into) = zone.Edges.Where(s => s.Name != Near || free <= tolerance).Select(s => (s.Name, Into: s.To - points.Min(s.Out.DotProduct))).MinBy(s => s.Into);
            if (into <= tolerance || inside.Max(x => x.Rise) - bottom <= tolerance) return null;
            (told["into_mm"], told["from"], told["free_mm"]) = (Round(into), edge, Round(free));
        }
        else
        {
            if (Thickness(points) <= tolerance) return null;
            var (at, rise) = where == "under" ? inside.MaxBy(x => x.Rise) : inside.MinBy(x => x.Rise);
            free = Math.Abs(rise) <= bottom + 1e-6 ? 0 : Math.Abs(rise);
            if (height - free <= tolerance) return null;
            (told["free_mm"], told["at_mm"]) = (Round(free), Facts.Mm(at));
        }
        if (where is not ("over" or "under")) told["above_floor_mm"] = new JsonArray(Lowest(inside.Min(x => x.Rise)), Round(inside.Max(x => x.Rise)));
        told["box_mm"] = new JsonObject { ["min"] = Facts.Mm(Least(points)), ["max"] = Facts.Mm(-Least(points.Select(p => -p))) };
        return (told, free);
    }

    /// <summary>On the plan, across its length. What only touches the edge of the zone is a sliver along it, however long and high.</summary>
    static double Thickness(List<XYZ> points)
    {
        XYZ Farthest(XYZ from) => points.MaxBy(p => Plan.Down(p - from).GetLength())!;
        var one = Farthest(points[0]);
        var along = Plan.Down(Farthest(one) - one);
        if (along.GetLength() < 1e-6) return 0;
        var across = XYZ.BasisZ.CrossProduct(along.Normalize());
        return points.Max(across.DotProduct) - points.Min(across.DotProduct);
    }

    static double Round(double ft) => Math.Round(ft.Mm(), 1);
    /// <summary>What goes on below the zone is taken to stand on the floor.</summary>
    double Lowest(double rise) => rise <= bottom + 1e-6 ? 0 : Round(rise);

    /// <summary>Leaves of other doors that this one can hit on its way.</summary>
    IEnumerable<(JsonObject, double)> Leaves(Element e, Zone zone, XYZ min, XYZ max)
    {
        var reach = new XYZ(1, 1, 0) * 1500.0.Ft();
        foreach (var other in around.Near(min - reach, max + reach, BuiltInCategory.OST_Doors, e.DesignOption).Where(t => t.Link is null && t.Element.Id != e.Id).Select(t => t.Element).OfType<FamilyInstance>().Where(d => d.SuperComponent is null))
        {
            Doorway door;
            try { door = Doors.Of(other); }
            catch (Refusal r) when (r.Code == "not_supported") { continue; }
            var high = Math.Min(door.Middle.Z + door.Height, zone.Cells[0].Max.Z) - 1e-3;
            if (high <= Math.Max(door.Middle.Z, zone.Cells[0].Min.Z)) continue;
            foreach (var leaf in door.Leaves)
            {
                var (shared, sweep) = (new List<XYZ>(), leaf.Sweep());
                for (int i = 1; i + 1 < sweep.Count; i++) zone.Cells[0].Cut([.. new[] { sweep[0], sweep[i], sweep[i + 1] }.SelectMany(p => new[] { p.X, p.Y, high })], 0, shared);
                if (shared.Count == 0 || (Least(shared) + Least(shared.Select(p => -p))).GetLength() <= tolerance) continue;
                yield return (new JsonObject
                {
                    ["a"] = Thing.Told(e), ["zone"] = zone.Name, ["b"] = Thing.Told(other), ["leaves_meet"] = true,
                    ["box_mm"] = new JsonObject { ["min"] = Plan.Point(Least(shared)), ["max"] = Plan.Point(-Least(shared.Select(p => -p))) },
                }, 0);
            }
        }
    }

    public static bool IsDoor(Element e) => e is FamilyInstance { SuperComponent: null } && e.Category?.BuiltInCategory == BuiltInCategory.OST_Doors;

    List<Zone> Swings(Element e, HashSet<ElementId> own)
    {
        if (!IsDoor(e)) throw No("this is not a door: it has no leaf");
        var door = Doors.Of((FamilyInstance)e);
        if (door.Leaves.Count == 0) throw No("in plan the door family does not show with an arc where it opens: from the model it cannot be told whether it is sliding or swinging");
        foreach (var way in new[] { door.Across, -door.Across }) Face(door, way, own);
        var top = a.Has("height_mm") ? height : door.Height;
        return door.Leaves.Select(l => new Zone("swing", [new Cell(l.Sweep(), door.Middle, bottom, top)], [], Leaf: l)).ToList();
    }

    List<Zone> Sides(Element e, HashSet<ElementId> own)
    {
        if (IsDoor(e)) return Before(Doors.Of((FamilyInstance)e), own);
        if (where is "pull" or "push") throw No("this is not a door");
        return e switch
        {
            Wall wall => Along(wall, own),
            FamilyInstance thing => Beside(thing, own),
            _ => throw No("it has no face and back: a side zone is computed for families, doors and walls"),
        };
    }

    /// <summary>A strip or a rectangle before a side. Left and right are those of who stands in front and looks at the thing.</summary>
    /// <param name="near">Where the side begins, on the plan, and its middle.</param>
    Zone Strip(string name, XYZ near, XYZ way, double left, double right, double floor, string toLeft = "left", string toRight = "right")
    {
        var across = XYZ.BasisZ.CrossProduct(way);
        XYZ At(double side, double ahead) => near + across * side + way * ahead;
        var cell = new Cell([At(-left, 0), At(right, 0), At(right, front), At(-left, front)], new(near.X, near.Y, floor), bottom, height);
        double start = way.DotProduct(near), middle = across.DotProduct(near);
        return new(name, [cell],
        [
            (Near, -way, -start), ("front", way, start + front), (toLeft, -across, left - middle), (toRight, across, middle + right), ("above", XYZ.BasisZ, floor + height),
        ], way, start);
    }

    List<Zone> Before(Doorway door, HashSet<ElementId> own)
    {
        if (where is "left" or "right" or "around") throw No("a door has a zone in front and behind: front, back, both, pull, push, swing");
        if (where is "pull" or "push" && door.Leaves.Count == 0) throw No("in plan the door family does not show with an arc where it opens: name the side yourself, front or back");
        List<(string Name, XYZ Way)> ways = where switch
        {
            "pull" => [.. new[] { door.Across, -door.Across }.Where(door.OpensTo).Select(w => ("pull", w))],
            "push" => [.. new[] { door.Across, -door.Across }.Where(w => !door.OpensTo(w)).Select(w => ("push", w))],
            "both" => [("front", door.Across), ("back", -door.Across)],
            _ => [(where, where == "front" ? door.Across : -door.Across)],
        };
        return ways.Select(w =>
        {
            var (across, face, wide) = (XYZ.BasisZ.CrossProduct(w.Way), Face(door, w.Way, own), door.Width / 2 + aside);
            var toRight = door.Handle?.DotProduct(across) ?? 0;
            return Strip(w.Name, Plan.Down(door.Middle) + w.Way * face, w.Way, wide + (toRight < 0 ? latch : 0), wide + (toRight > 0 ? latch : 0), door.Middle.Z,
                toRight == 0 ? "left" : toRight < 0 ? "handle" : "hinge", toRight == 0 ? "right" : toRight > 0 ? "handle" : "hinge");
        }).ToList();
    }

    /// <summary>
    /// How far from the middle of the hole its wall goes to this side, beside the hole. Finishes made as walls of their own go on from
    /// it, when the hole goes through them too. All these are parts of what the door stands in.
    /// </summary>
    double Face(Doorway door, XYZ way, HashSet<ElementId> own)
    {
        const double Deep = 6;
        Cell Around(double half, double top) => XYZ.BasisZ.CrossProduct(way) * half is var w && way * Deep is var d
            ? new([door.Middle - w - d, door.Middle + w - d, door.Middle + w + d, door.Middle - w + d], door.Middle, 0, top) : null!;
        var (beside, through) = (Around(door.Width / 2 + 100.0.Ft(), door.Height + 200.0.Ft()), Around(door.Width / 2 - 50.0.Ft(), door.Height - 50.0.Ft()));
        double? Far(Element e, Cell cell) => around.Of(e)?.In(cell) is { Count: > 0 } points ? points.Max(p => way.DotProduct(p - door.Middle)) : null;
        List<Element> body = door.Door.Host switch
        {
            Wall { CurtainGrid: { } grid } wall => [wall, .. grid.GetPanelIds().Concat(grid.GetMullionIds()).Where(i => i != door.Door.Id).Select(work.Doc.GetElement).OfType<Element>()],
            Wall wall when Stack.Of(wall) is var stack => [stack.Whole, .. stack.Walls],
            { } host => [host],
            null => [],
        };
        own.UnionWith(body.Select(e => e.Id));
        var face = body.Max(e => Far(e, beside)) ?? 0;
        var finishes = around.Near(beside.Min, beside.Max, BuiltInCategory.OST_Walls, door.Door.DesignOption)
            .Where(t => t.Link is null && !own.Contains(t.Element.Id) && Way((Wall)t.Element, door.Middle) is { } line && Math.Abs(line.DotProduct(way)) < 0.05 && t.Surface.In(through).Count == 0)
            .Select(t => (t.Element.Id, Near: -t.Surface.In(beside).Select(p => -way.DotProduct(p - door.Middle)).DefaultIfEmpty(-Deep).Max(), Far: Far(t.Element, beside) ?? -Deep)).OrderBy(f => f.Near);
        foreach (var (id, near, far) in finishes)
        {
            if (Math.Abs(near - face) > 5.0.Ft()) continue;
            own.Add(id);
            face = far;
        }
        return face;
    }

    static XYZ? Way(Wall wall, XYZ at) => wall.Location is LocationCurve { Curve: { } line } && line.Project(at) is { } there ? line.ComputeDerivatives(there.Parameter, false).BasisX.Normalize() : null;

    List<Zone> Along(Wall wall, HashSet<ElementId> own)
    {
        if (where is "left" or "right" or "around") throw No("a wall has a zone in front and behind: front, back, both");
        if (wall.WallType.Kind == WallKind.Curtain || wall.Location is not LocationCurve { Curve: Line line } || around.Of(wall) is not { } body) throw No("only straight walls are computed, not curtain walls");
        var way = Plan.Down(wall.Orientation).Normalize();
        var step = new XYZ(1, 1, 0) * 200.0.Ft();
        var walls = around.Near(body.Min - step, body.Max + step, BuiltInCategory.OST_Walls, wall.DesignOption).Where(t => t.Link is null && t.Element.Id != wall.Id).ToList();
        // Walls that begin or end at this one, or in which it ends, are meant to touch it. One that goes beside it is not.
        own.UnionWith(walls.Where(t => Meets(line, (Wall)t.Element, wall.Width / 2 + 5.0.Ft())).Select(t => t.Element.Id));
        return new[] { ("front", way), ("back", -way) }.Where(w => where == "both" || where == w.Item1).Select(w =>
        {
            var (across, near) = (XYZ.BasisZ.CrossProduct(w.Item2), body.Along(w.Item2).To);
            var (left, right) = body.Along(across);
            // Finishes that go along nearly all of it; a short one is a thing at the wall.
            foreach (var t in walls.Where(t => Way((Wall)t.Element, line.GetEndPoint(0)) is { } other && Math.Abs(other.DotProduct(across)) > 0.999).OrderBy(t => t.Surface.Along(w.Item2).From))
            {
                var ((from, to), (begin, end)) = (t.Surface.Along(w.Item2), t.Surface.Along(across));
                if (Math.Abs(from - near) > 5.0.Ft() || Math.Min(end, right) - Math.Max(begin, left) < 0.8 * (right - left)) continue;
                own.Add(t.Element.Id);
                near = to;
            }
            var middle = (left + right) / 2;
            var start = across * middle + w.Item2 * near;
            return Strip(w.Item1, start, w.Item2, middle - left + aside, right - middle + aside, Ground(wall, start + w.Item2 * 100.0.Ft(), body.Min.Z));
        }).ToList();
    }

    static bool Meets(Line line, Wall other, double reach)
    {
        if (other.Location is not LocationCurve { Curve: { IsBound: true } curve }) return false;
        var (one, two) = (Flat(line), Flat(curve));
        // Side by side: one of them goes on from the other, or they only lie beside.
        if (two is Line { Direction: var way } && Math.Abs(way.DotProduct(line.Direction)) > 0.999 && Math.Abs((two.GetEndPoint(0) - one.GetEndPoint(0)).DotProduct(XYZ.BasisZ.CrossProduct(line.Direction))) > 5.0.Ft()) return false;
        return Enumerable.Range(0, 2).Any(end => two.Distance(one.GetEndPoint(end)) < reach + other.Width / 2 || one.Distance(two.GetEndPoint(end)) < reach);
    }

    static Curve Flat(Curve c) => c.CreateTransformed(Transform.CreateTranslation(XYZ.BasisZ * -c.GetEndPoint(0).Z));

    List<Zone> Beside(FamilyInstance thing, HashSet<ElementId> own)
    {
        var bodies = Whole(thing).Select(around.Of).OfType<Surface>().ToList();
        if (bodies.Count == 0) throw No("it has no solid");
        if (thing.Host is { } host) own.Add(host.Id);
        var face = Front(thing, (Least(bodies.Select(b => b.Min)) - Least(bodies.Select(b => -b.Max))) / 2);
        var left = -XYZ.BasisZ.CrossProduct(face);
        var low = bodies.Min(b => b.Min.Z);
        (double From, double To) Reach(XYZ way) => bodies.Select(b => b.Along(way)).Aggregate((p, q) => (Math.Min(p.From, q.From), Math.Max(p.To, q.To)));
        return new[] { ("front", face), ("back", -face), ("left", left), ("right", -left) }.Where(w => where == w.Item1 || where == "around" || where == "both" && w.Item1 is "front" or "back").Select(w =>
        {
            var (across, near) = (XYZ.BasisZ.CrossProduct(w.Item2), Reach(w.Item2).To);
            var (from, to) = Reach(across);
            var (middle, half) = ((from + to) / 2, (to - from) / 2 + aside);
            var start = across * middle + w.Item2 * near;
            return Strip(w.Item1, start, w.Item2, half, half, Ground(thing, start + w.Item2 * 100.0.Ft(), low));
        }).ToList();
    }

    IEnumerable<Element> Whole(FamilyInstance i) => i.GetSubComponentIds().Select(work.Doc.GetElement).OfType<FamilyInstance>().SelectMany(Whole).Prepend(i);

    /// <summary>The way a thing looks: from the wall it hangs on, else where its family has its front, which is against its facing in Revit.</summary>
    static XYZ Front(FamilyInstance thing, XYZ middle)
    {
        if (thing.HostFace is not null && Doorways.Flat(thing.GetTransform().BasisZ) is { } out_) return out_;
        if (Doorways.Flat(thing.FacingOrientation) is not { } way) throw No("it is lying down: it has no face in plan");
        if (thing.Host is Wall { Location: LocationCurve { Curve: { } line } } && line.Project(middle) is { } at) return Plan.Down(middle - at.XYZPoint).DotProduct(way) >= 0 ? way : -way;
        return -way;
    }

    /// <summary>The top of the floor in this place, or the level where there is none.</summary>
    /// <param name="low">The lowest point of the thing: a floor above it is of another storey.</param>
    double Ground(Element e, XYZ at, double low)
    {
        var level = Facts.LevelOf(e)?.ProjectElevation ?? low;
        var (from, to) = (Math.Min(level, low) - 500.0.Ft(), Math.Max(level, low) + 100.0.Ft());
        var tops = around.Near(new(at.X - 0.01, at.Y - 0.01, from), new(at.X + 0.01, at.Y + 0.01, to), BuiltInCategory.OST_Floors, e.DesignOption).SelectMany(t => t.Surface.Heights(at.X, at.Y)).Where(z => z >= from && z <= to).ToList();
        return tops.Count > 0 ? tops.Max() : level;
    }

    static IEnumerable<Element> Parts(Stairs stairs) => stairs.GetStairsRuns().Concat(stairs.GetStairsLandings()).Select(stairs.Document.GetElement);

    /// <summary>The space plumb over all that looks up, or under all that looks down. A stair is taken by its runs and landings.</summary>
    List<Zone> Heights(Element e, HashSet<ElementId> own)
    {
        if (e is Stairs) own.UnionWith(new FilteredElementCollector(e.Document).OfClass(typeof(Railing)).Cast<Railing>().Where(r => r.HasHost && r.HostId == e.Id).Select(r => r.Id));
        // Told apart from the whole stair below: its other parts count.
        if (e is Stairs) own.Remove(e.Id);
        var (low, high) = where == "over" ? (bottom, height) : (-height, -bottom);
        var shape = e is Stairs && where == "over" ? new StairShape((Stairs)e) : null;
        var zones = (e is Stairs stairs ? Parts(stairs) : [e]).Select(part =>
        {
            var ground = part is StairsRun && shape is not null ? Steps(shape.Runs.First(r => r.Run.Id == part.Id), shape.Low) : (around.Of(part) ?? throw No("it has no solid")).Facing(where == "over");
            var cells = ground.Where(t => Plan.Area([.. t.Corners]) > 1e-3).Select(t => new Cell(t.Corners, t.Corners[0], low, high, t.Out)).ToList();
            if (cells.Count > 3000) throw No("the surface is too complex, check its parts or set the zone another way");
            return new Zone(where, cells, [], Part: e is Stairs ? part : null);
        }).Where(z => z.Cells.Count > 0).ToList();
        return zones.Count > 0 ? zones : throw No(where == "over" ? "it has no surface on top" : "it has no surface at the bottom");
    }

    /// <summary>Over a run the height is measured from the line over the edges of its steps, as the free height of the stair is.</summary>
    static IEnumerable<(XYZ[] Corners, XYZ Out)> Steps(Flight run, double low)
    {
        var edges = run.Edges(Edge);
        for (int k = 0; k < run.Treads; k++)
        {
            var (from, to, under, rise) = (edges[k], edges[k + 1], low + run.Run.BaseElevation + ((k + 1) * run.Riser).Ft(), k < run.Risers - 1 ? run.Riser.Ft() : 0);
            XYZ On(XYZ c) => new(c.X, c.Y, under + Winding.Share(from, to, c) * rise);
            // Between two risers that are not parallel the line of the steps is twisted, so it is taken in small pieces.
            var parts = run.Bend is null ? 1 : 4;
            XYZ At(double ahead, double aside) => On((from.Left * (1 - aside) + from.Right * aside) * (1 - ahead) + (to.Left * (1 - aside) + to.Right * aside) * ahead);
            var pieces = run.Wound is { } wound ? [wound.Treads[k].Select(On).ToList()] : Enumerable.Range(0, parts * parts).Select(n => ((double)(n / parts) / parts, (double)(n % parts) / parts, 1.0 / parts))
                .Select(s => new List<XYZ> { At(s.Item1, s.Item2), At(s.Item1, s.Item2 + s.Item3), At(s.Item1 + s.Item3, s.Item2 + s.Item3), At(s.Item1 + s.Item3, s.Item2) });
            foreach (var p in pieces)
                for (int i = 1; i + 1 < p.Count; i++)
                    if ((p[i] - p[0]).CrossProduct(p[i + 1] - p[0]) is var way && Math.Abs(way.Z) > 1e-6) yield return ([p[0], p[i], p[i + 1]], way.Z > 0 ? way : -way);
        }
    }

    Zone Inside(Element e)
    {
        if (Surface.Of(e switch { Room { Area: > 0 } room => room.ClosedShell, Space { Area: > 0 } space => space.ClosedShell, _ => null }) is not { } shell) throw No("this is not a room or it is not bounded");
        var outline = shell.Facing(false).Select(t => t.Corners).Where(t => t.All(p => p.Z < shell.Min.Z + 1e-3) && Plan.Area([.. t]) > 1e-3).ToList();
        if (outline.Count == 0) throw No("the room has no flat bottom");
        // The floor at a place that is surely inside.
        var largest = outline.MaxBy(t => Plan.Area([.. t]))!;
        var floor = Ground(e, (largest[0] + largest[1] + largest[2]) / 3, shell.Min.Z);
        return new("inside", outline.Select(t => new Cell(t, new(0, 0, floor), bottom, height)).ToList(), []);
    }
}
