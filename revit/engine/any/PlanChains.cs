using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The chains a plan is dimensioned with, as commands of dimension.create. Outside, on every side: openings and piers with the steps
/// of the outline, then the axes with the corners bound to the outer ones, then the overall size. Partitions that neither an axis nor
/// a room holds get a row of their own, unless the rooms are named: then nobody asks for the others. Inside: across the rooms between the faces of their walls, and along each wall whose openings
/// nothing measures yet. Walls at an angle to the others are measured along their own directions. What is held by no chain in the end is named.
/// </summary>
/// <param name="named">The rooms to be measured inside, by numbers or names; null for all.</param>
/// <param name="full">The sides of the view that get the axes and the overall size; null for all.</param>
sealed class PlanChains(Work work, ViewPlan plan, double offsetMm, double stepMm, string[]? named, string[]? full, List<string> also) : Chains(work, plan, offsetMm, stepMm, also)
{
    static readonly string[] Winds = ["east", "northeast", "north", "northwest", "west", "southwest", "south", "southeast"];

    /// <summary>A face of an outer wall at the height of the cut: its street side, its other side or its end.</summary>
    sealed record Flank(Wall Wall, XYZ Normal, List<XYZ> Corners)
    {
        public double Reach(XYZ way) => Corners.Max(p => p.DotProduct(way)).Mm();
    }

    /// <summary>Such a face as a side of the building shows it: from where to where it goes and how far out it stands, mm. At a corner of two walls the end of one goes on where the other ends.</summary>
    sealed record Front(Wall Wall, double From, double To, double Far, bool Street);

    /// <summary>One piece of the outline of a room and the wall it runs along.</summary>
    sealed record Rim(Line Line, Wall Wall);

    readonly double cut = Cut(plan);
    /// <summary>The outer walls that make the outline of the building on this plan, and their upright faces.</summary>
    readonly HashSet<ElementId> outline = [];
    /// <summary>The walls around the rooms that are measured inside.</summary>
    readonly HashSet<ElementId> within = [];
    readonly Dictionary<ElementId, List<Flank>> flanks = [];

    static double Cut(ViewPlan plan)
    {
        using var range = plan.GetViewRange();
        return (plan.Document.GetElement(range.GetLevelId(PlanViewPlane.CutPlane)) as Level ?? plan.GenLevel).ProjectElevation + range.GetOffset(PlanViewPlane.CutPlane);
    }

    static Line Axis(Wall w) => (Line)((LocationCurve)w.Location).Curve;
    static XYZ Way(Wall w) => Axis(w).Direction;
    bool IsOuter(Wall w) => outline.Contains(w.Id);
    static PlanarFace? Street(Wall w) => HostObjectUtils.GetSideFaces(w, ShellLayerType.Exterior).Select(r => w.GetGeometryObjectFromReference(r)).OfType<PlanarFace>().FirstOrDefault();
    static XYZ Middle(Element opening) => opening switch { Opening o => (o.BoundaryRect[0] + o.BoundaryRect[1]) / 2, Wall w => Axis(w).Evaluate(0.5, true), _ => ((LocationPoint)opening.Location).Point };

    /// <summary>The way itself or the one at right angles to it that goes to the right and not down: all walls of one building give the same.</summary>
    static XYZ Right(XYZ way)
    {
        var d = new XYZ(way.X, way.Y, 0).Normalize();
        while (d.X < 1e-6 || d.Y < -1e-6) d = XYZ.BasisZ.CrossProduct(d);
        return d;
    }

    List<Flank> Flanks(Wall wall)
    {
        if (flanks.TryGetValue(wall.Id, out var known)) return known;
        var all = Plan.Faces(wall).OfType<PlanarFace>().Where(f => Math.Abs(f.FaceNormal.Z) < 0.001).Select(f => new Flank(wall, f.FaceNormal, f.GetEdgesAsCurveLoops().SelectMany(l => l).Select(c => c.GetEndPoint(0)).ToList())).ToList();
        var cutThere = all.Where(f => f.Corners.Min(p => p.Z) <= cut && cut <= f.Corners.Max(p => p.Z)).ToList();
        return flanks[wall.Id] = cutThere.Count > 0 ? cutThere : all;
    }

    /// <summary>What a chain may hold at a corner of the outline: the face of the wall that turns there, the street side before the others, and of several walls in one line the nearest to this side.</summary>
    Spot? Corner(double at, List<Wall> group, XYZ along, XYZ out_, double far)
    {
        foreach (var flank in group.Where(IsOuter).SelectMany(Flanks).Where(f => Math.Abs(f.Normal.DotProduct(along)) > 0.999 && Math.Abs(f.Reach(along) - at) <= 1)
            .OrderByDescending(f => Math.Round(f.Normal.DotProduct(f.Wall.Orientation))).ThenBy(f => Math.Abs(far - f.Reach(out_))))
        {
            var turn = flank.Normal.DotProduct(flank.Wall.Orientation);
            var part = turn > 0.999 ? "outside" : turn < -0.999 ? "inside" : flank.Normal.DotProduct(Way(flank.Wall)) > 0 ? "end" : "start";
            if (Find(Item("wall", flank.Wall, part), along, quiet: true) is { } spot && Math.Abs(spot.At - at) <= 1) return spot;
        }
        return null;
    }

    bool IsCut(Element e)
    {
        var (low, high) = e is Opening o ? (o.BoundaryRect.Min(p => p.Z), o.BoundaryRect.Max(p => p.Z)) : e.get_BoundingBox(null) is { } box ? (box.Min.Z, box.Max.Z) : (cut, cut);
        return low <= cut + 0.001 && cut <= high + 0.001;
    }

    /// <summary>A wall may go through several storeys: the windows of the others are not on this plan.</summary>
    protected override bool Shows(Element opening) => IsCut(opening);

    /// <summary>Both jambs of an opening.</summary>
    IEnumerable<Spot?> Jambs(Element e, XYZ along) => (e is Wall ? new[] { "start", "end" } : ["left", "right"]).Select(part => Find(Item(OpeningKey(e), e, part), along));

    public override IEnumerable<Wanted> All() => Every().Select(c => new Wanted("dimension.create", c));

    IEnumerable<JsonObject> Every()
    {
        var all = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().ToList();
        var walls = all.Where(w => w.WallType.Kind == WallKind.Basic && w.Location is LocationCurve { Curve: Line }).ToList();
        if (walls.Count == 0) throw new Refusal("not_found", "There are no straight walls in the view", "view");

        // Walls stand in families of directions: those at right angles to each other are dimensioned together.
        var families = new List<(XYZ Way, List<Wall> Walls)>();
        foreach (var wall in walls.OrderByDescending(w => Axis(w).Length))
            if (families.FirstOrDefault(f => Math.Min(Math.Abs(f.Way.DotProduct(Way(wall))), f.Way.CrossProduct(Way(wall)).GetLength()) < 0.001) is { Walls: { } same }) same.Add(wall);
            else families.Add((Right(Way(wall)), [wall]));
        families = families.OrderByDescending(f => f.Walls.Sum(w => Axis(w).Length)).ToList();
        var outer = walls.Where(w => w.WallType.Function == WallFunction.Exterior).ToList();
        if (outer.Count == 0) also.Add("There are no exterior walls (no wall type is set as exterior): there are no chains outside");
        // A fence or a parapet below the cut is not a wall of the house, unless the plan looks at everything from above.
        outline.UnionWith((outer.Any(IsCut) ? outer.Where(IsCut) : outer).Select(w => w.Id));
        var rooms = Rooms();
        within.UnionWith(rooms.SelectMany(r => r.Rims).Select(r => r.Wall.Id));
        foreach (var wall in families.Skip(1).SelectMany(f => f.Walls).Where(IsOuter))
            foreach (var chain in Beside(wall))
                yield return chain;
        var (u, main) = families[0];
        foreach (var (name, out_) in new[] { ("a", u), ("b", XYZ.BasisZ.CrossProduct(u)), ("c", -u), ("d", -XYZ.BasisZ.CrossProduct(u)) })
            foreach (var chain in Outside(main, out_, $"0{name}"))
                yield return chain;
        foreach (var (room, rims) in rooms)
        {
            // A room in a wing at an angle is measured along its own walls.
            var way = Right(rims.MaxBy(r => r.Line.Length)!.Line.Direction);
            foreach (var (name, along) in new[] { ("x", way), ("y", XYZ.BasisZ.CrossProduct(way)) })
                foreach (var chain in Across(room, rims, along, name))
                    yield return chain;
        }

        // A stacked wall is measured by the walls it is put together of.
        var others = all.Where(w => !walls.Contains(w) && !held.Contains(w.UniqueId) && !(w.IsStackedWall && w.GetStackedWallMemberIds().Any(i => walls.Any(x => x.Id == i)))).ToList();
        if (others.Count > 0) also.Add($"Curved walls and freestanding curtain walls are not taken into chains: {Named(work, others)}");
        // Named, so that nobody takes the plan for finished.
        var above = walls.SelectMany(w => w.FindInserts(true, false, false, false)).Distinct().Where(shown.Contains).Select(doc.GetElement).Where(e => e is Opening { IsRectBoundary: true } or FamilyInstance && !Shows(e)).ToList();
        if (above.Count > 0) also.Add($"The plan's cut plane does not pass through them, they were left out of the dimensions: {Named(work, above)}");
        // Where the rooms are named, nobody has asked for the walls of the others.
        var asked = named is null ? walls : walls.Where(w => IsOuter(w) || within.Contains(w.Id)).ToList();
        var loose = asked.Concat(asked.SelectMany(Inserts)).DistinctBy(e => e.Id).Where(e => !held.Contains(e.UniqueId) && !(e is Wall w && InLine(w))).ToList();
        if (loose.Count > 0) also.Add($"Not tied by any chain: {Named(work, loose)}. dimension.create puts a dimension to them");
    }

    /// <summary>A chain holds a place inside this wall by another one that stands in the same line.</summary>
    bool InLine(Wall wall) => Street(wall) is { } face && places.Any(p => Math.Abs(p.Along.DotProduct(wall.Orientation)) > 0.999
        && (face.Origin.DotProduct(p.Along).Mm() - p.At) * Math.Sign(p.Along.DotProduct(wall.Orientation)) is var deep && deep > -1 && deep < wall.Width.Mm() + 1);

    IEnumerable<JsonObject> Outside(List<Wall> group, XYZ out_, string id)
    {
        var along = XYZ.BasisZ.CrossProduct(out_);
        var fronts = group.Where(IsOuter).SelectMany(Flanks).Where(f => f.Normal.DotProduct(out_) > 0.999)
            .Select(f => new Front(f.Wall, -f.Reach(-along), f.Reach(along), f.Reach(out_), f.Normal.DotProduct(f.Wall.Orientation) > 0.999)).ToList();
        if (!fronts.Any(f => f.Street)) yield break;
        // A yard, and a wing behind another one, are not seen from this side: something of the building stands farther out there.
        bool Open(double at, double far) => !fronts.Any(f => f.Far > far + 1 && f.From < at && at < f.To);
        var side = $"On the {Winds[(int)Math.Round(Math.Atan2(out_.Y, out_.X) / (Math.PI / 4) + 8) % 8]} side";

        // Where the outline of the building ends or steps back: a face ends there and none goes on beside it.
        var steps = new List<Spot?>();
        foreach (var f in fronts)
            foreach (var (at, beyond) in new[] { (f.From, f.From - 2), (f.To, f.To + 2) })
            {
                if (!Open(2 * at - beyond, f.Far) || fronts.Any(g => g != f && Math.Abs(g.Far - f.Far) <= 1 && g.From <= beyond && beyond <= g.To)) continue;
                var step = Corner(at, group, along, out_, f.Far);
                if (step is null) Miss($"{side} there is no face at the corners of the building to take hold of, the chains do not hold them:", Called(work, f.Wall));
                steps.Add(step);
            }
        var ends = Ordered(steps);
        if (ends.Count < 2) { also.Add($"{side} there are no outside corners, there are no chains there"); yield break; }

        var jambs = fronts.Where(f => f.Street).SelectMany(f => Inserts(f.Wall).Where(e => Open(Middle(e).DotProduct(along).Mm(), f.Far))).SelectMany(e => Jambs(e, along)).ToList();
        var (first, last, whole) = (ends[0], ends[^1], full is null || full.Contains(ViewSide.Of(view, out_)));
        var axes = Ordered(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Cast<Grid>().Where(g => g.Curve is Line l && Math.Abs(l.Direction.DotProduct(out_)) > 0.999).Select(g => Find(Item("grid", g), along)));
        // Walls of the storeys above and below are seen on a plan as well, and are not its walls.
        var here = fronts.Any(f => IsCut(f.Wall));
        var loose = named is not null ? [] : group.Where(w => !IsOuter(w) && !within.Contains(w.Id) && IsCut(w) == here && Math.Abs(Way(w).DotProduct(out_)) > 0.999 && fronts.Any(f => f.Street && Touches(w, f.Wall) && Open(Axis(w).Origin.DotProduct(along).Mm(), f.Far)))
            .Select(w => Find(Item("wall", w, "center"), along)).OfType<Spot>().Where(s => !axes.Any(x => Math.Abs(x.At - s.At) <= 1)).ToList();
        // The steps of the outline are summed up in a row of their own only where no axes do it.
        List<Spot> inner = whole && axes.Count == 0 ? Ordered([.. ends, .. loose]) : Ordered([first, .. loose, last]);
        // The corners are bound to the outer axes by dimensions of their own: one chain through them all would repeat the axes with other numbers at its ends.
        List<List<Spot>> between = !whole || axes.Count == 0 ? [] : axes.Count == 1 || axes[0].At < first.At - 1 || axes[^1].At > last.At + 1 ? [Ordered([first, .. axes, last])]
            : [axes, Ordered([first, axes[0]]), Ordered([axes[^1], last])];

        var passed = new List<(DatumPlane, XYZ, Patch)>();
        var (far, free) = (fronts.Max(f => f.Far), offsetMm * Scale);
        var row = far + free;
        foreach (var (kind, chains) in Different(("openings", whole || ends.Count > 2 || jambs.Count > 0 ? [Ordered([.. ends, .. jambs])] : []), ("walls", inner.Count > 2 ? [inner] : []),
            ("axes", between), ("overall", whole ? [[first, last]] : [])))
        {
            row = Past(row, chains.SelectMany(c => c).OrderBy(s => s.At).ToList(), along, out_, passed);
            var at = along * ((first.At + last.At) / 2).Ft() + out_ * row.Ft();
            foreach (var chain in chains)
            {
                var beside = chain == chains[0] ? "" : chain[0] == first ? "-from" : "-to";
                yield return Command($"{id}-{kind}{beside}", chain, along, at, out_ * far.Ft(), beside == "" ? null : along * (beside == "-from" ? -1 : 1));
            }
            (row, free) = (row + stepMm * Scale, free + stepMm * Scale);
        }
        Tell(side, passed, out_, far, free - stepMm * Scale);
    }

    /// <summary>A wall that stands at an angle to the building is measured along itself, beside itself: its ends and openings.</summary>
    IEnumerable<JsonObject> Beside(Wall wall)
    {
        var along = Way(wall);
        var spots = Ordered(new[] { "start", "end" }.Select(part => Find(Item("wall", wall, part), along)).Concat(Inserts(wall).SelectMany(e => Jambs(e, along))));
        if (spots.Count < 2) yield break;
        yield return Command($"s{wall.Id.Value}-openings", spots, along, Axis(wall).Evaluate(0.5, true) + wall.Orientation * (wall.Width / 2 + (offsetMm * Scale).Ft()));
    }

    static bool Touches(Wall wall, Wall other)
    {
        var line = Axis(other);
        var reach = (wall.Width + other.Width) / 2 + 0.01;
        return new[] { 0, 1 }.Any(i => Axis(wall).GetEndPoint(i) is var p && line.Distance(new XYZ(p.X, p.Y, line.GetEndPoint(0).Z)) <= reach);
    }

    /// <summary>The rooms to be measured inside and the pieces of their outlines that run along straight walls.</summary>
    List<(Room Room, List<Rim> Rims)> Rooms()
    {
        var rooms = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Area > 0 && r.Location is LocationPoint).ToList();
        static string Title(Room room) => room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "";
        bool Asked(Room room, string name) => Work.Same(room.Number, name) || Work.Same(Title(room), name);
        if (named is not null)
        {
            if (named.FirstOrDefault(n => !rooms.Any(r => Asked(r, n))) is { } odd)
                throw new Refusal("not_found", $"There is no room '{odd}' in the view. There are: {string.Join(", ", rooms.Select(r => $"{r.Number} {Title(r)}").Order(StringComparer.Ordinal))}", "rooms");
            rooms = rooms.Where(r => named.Any(n => Asked(r, n))).ToList();
        }
        else if (rooms.Count == 0) also.Add("There are no rooms in the view: there are no interior chains");
        var found = new List<(Room, List<Rim>)>();
        foreach (var room in rooms)
        {
            var rims = room.GetBoundarySegments(new SpatialElementBoundaryOptions()).SelectMany(l => l).Select(s => (Curve: s.GetCurve(), Element: doc.GetElement(s.ElementId)))
                .Where(s => s.Curve is Line && s.Element is Wall { WallType.Kind: WallKind.Basic, Location: LocationCurve { Curve: Line } }).Select(s => new Rim((Line)s.Curve, (Wall)s.Element)).ToList();
            if (rims.Count > 0) found.Add((room, rims));
            else Miss("Rooms without straight walls around them, there are no chains in them:", room.Number);
        }
        return found;
    }

    /// <summary>The face of a wall that a room touches along a piece of its outline, and the way from it into the room.</summary>
    static (JsonObject Face, XYZ Into) Touched(Rim rim)
    {
        var middle = rim.Line.Evaluate(0.5, true);
        if (Math.Abs(rim.Line.Direction.DotProduct(Way(rim.Wall))) < 0.5)
        {
            var end = middle.DistanceTo(Axis(rim.Wall).GetEndPoint(1)) < middle.DistanceTo(Axis(rim.Wall).GetEndPoint(0));
            return (Item("wall", rim.Wall, end ? "end" : "start"), Way(rim.Wall) * (end ? 1 : -1));
        }
        var inside = Street(rim.Wall) is { } street && (street.Origin - middle).DotProduct(rim.Wall.Orientation) > rim.Wall.Width / 2;
        return (Item("wall", rim.Wall, inside ? "inside" : "outside"), rim.Wall.Orientation * (inside ? -1 : 1));
    }

    /// <summary>
    /// How far from its wall a line inside a room goes, millimetres of paper: the middle of the room is left for its name. Numbers that
    /// stand between the line and the wall need room there, for a second row of them when there are short segments.
    /// </summary>
    const double Away = 5, OneRow = 6, TwoRows = 8.5;

    /// <summary>One way across a room: from wall to wall with all the steps between, and along each wall with openings that no chain holds yet.</summary>
    IEnumerable<JsonObject> Across(Room room, List<Rim> rims, XYZ along, string name)
    {
        var across = XYZ.BasisZ.CrossProduct(along);
        var found = new Dictionary<string, Spot?>();
        Spot? Known(JsonObject face) => found.TryGetValue(face.ToJsonString(), out var spot) ? spot : found[face.ToJsonString()] = Find(face, along);
        double Deep(Rim r, int end) => r.Line.GetEndPoint(end).DotProduct(across).Mm();
        var ends = rims.Where(r => Math.Abs(r.Line.Direction.DotProduct(along)) < 0.001).Select(r => (Spot: Known(Touched(r).Face), Low: Math.Min(Deep(r, 0), Deep(r, 1)), High: Math.Max(Deep(r, 0), Deep(r, 1)))).Where(e => e.Spot is not null).ToList();
        var faces = Ordered(ends.Select(e => e.Spot)).Select(s => s.At).ToList();
        if (faces.Count < 2) { Miss($"Rooms that have no two walls across {name}, there is no chain there:", room.Number); yield break; }
        // Where several walls end in one line, a chain holds on to the one it runs past.
        Spot Held(double at, double line) => ends.Where(e => Math.Abs(e.Spot!.At - at) <= 1).MinBy(e => Math.Max(0, Math.Max(e.Low - line, line - e.High))).Spot!;

        var sides = rims.Where(r => Math.Abs(r.Line.Direction.DotProduct(along)) > 0.999).GroupBy(r => Touched(r).Face.ToJsonString()).Select(g =>
        {
            var (rim, reach) = (g.First(), g.SelectMany(r => new[] { 0, 1 }.Select(i => r.Line.GetEndPoint(i).DotProduct(along).Mm())).ToList());
            return (rim.Wall, From: reach.Min(), To: reach.Max(), Face: Deep(rim, 0), Into: Math.Sign(Touched(rim).Into.DotProduct(across)));
        }).ToList();
        var (rows, met) = (new List<(string Id, List<double> Ends, List<Spot> Jambs, double Face, int Into, int Nth)>(), new HashSet<ElementId>());
        foreach (var side in sides.Where(s => Math.Abs(Way(s.Wall).DotProduct(along)) > 0.999))
        {
            var jambs = Inserts(side.Wall).Where(e => !held.Contains(e.UniqueId) && Middle(e).DotProduct(along).Mm() is var at && side.From < at && at < side.To && met.Add(e.Id)).SelectMany(e => Jambs(e, along)).OfType<Spot>().ToList();
            if (jambs.Count > 0) rows.Add(($"-{side.Wall.Id.Value}", [.. faces.Where(f => f <= side.From + 1).TakeLast(1), .. faces.Where(f => f >= side.To - 1).Take(1)], jambs, side.Face, side.Into, 1));
        }
        var middle = ((LocationPoint)room.Location).Point;
        // To this side of a line Revit writes its numbers.
        var over = Math.Sign(view.ViewDirection.CrossProduct(Holds.Forward(view, along)).DotProduct(across));
        if (!rows.Any(r => faces.All(r.Ends.Contains)))
        {
            // A room without steps is as wide everywhere: its number goes between the line and a wall. Another one is that wide along its longest wall only.
            var plain = faces.Count == 2 && rows.Count == 0;
            var widest = sides.OrderByDescending(s => plain && s.Into != over).ThenByDescending(s => s.To - s.From).FirstOrDefault();
            rows.Add(("", faces, [], widest.Wall is null ? middle.DotProduct(across).Mm() : widest.Face, widest.Into, rows.Any(r => r.Face == widest.Face) ? 2 : 1));
        }
        // In a narrow room the lines share its depth, or they would come out behind the opposite wall.
        var share = (sides.Count > 1 ? sides.Max(s => s.Face) - sides.Min(s => s.Face) : double.MaxValue) / (rows.Count + 1);
        foreach (var r in rows)
        {
            var away = r.Into == over ? Away : r.Jambs.Count > 0 || r.Ends.Count > 2 ? TwoRows : OneRow;
            var line = r.Face + r.Into * (Math.Min(Math.Min(offsetMm, away) * Scale, share) + (r.Nth == 1 ? 0 : Math.Min(stepMm * Scale, share)));
            var from = along * middle.DotProduct(along);
            yield return Command($"r{room.Id.Value}-{name}{r.Id}", Ordered([.. r.Ends.Select(at => Held(at, line)), .. r.Jambs]), along, from + across * line.Ft(), from + across * r.Face.Ft());
        }
    }
}
