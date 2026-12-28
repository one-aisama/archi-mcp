using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>An opening that the sun looks into a room through: a rectangle in the inner plane of its frame.</summary>
/// <param name="Right">To the right of the one who looks out.</param>
/// <param name="Out">To the street.</param>
/// <param name="Depth">From the outer face of the wall to this plane.</param>
/// <param name="Own">Its frame, leaves and panels: they do not hide the sun from it.</param>
/// <param name="Guess">What could not be measured and was taken for granted.</param>
sealed record Light(Element Of, XYZ Middle, XYZ Right, XYZ Up, XYZ Out, double Width, double Height, double Depth, HashSet<ElementId> Own, string? Guess);

/// <summary>Finds the openings of rooms: windows, doors with glass, curtain walls. What leads to another room does not count, unless that is a balcony.</summary>
sealed class Lights
{
    /// <summary>The frame reaches into the room no farther from its glass than this.</summary>
    const double Frame = 100;

    /// <summary>One thing with glass: its clear faces, the others, and the way across the glass.</summary>
    sealed record Glazed(Element Of, List<Surface> Glass, List<Surface> Rest, XYZ Across);

    readonly Work work;
    readonly double? depth;
    readonly Func<Room, bool> open;
    readonly Panes panes;
    readonly Dictionary<ElementId, List<(FamilyInstance Of, Room? Beyond)>> inserts = [];
    readonly Dictionary<ElementId, Holes?> walls = [];
    readonly Dictionary<ElementId, List<Glazed>> curtains = [];
    /// <summary>Windows that no room is known for.</summary>
    public readonly List<FamilyInstance> Loose = [];

    /// <param name="depth">How deep the frame stands, feet, when the request tells it.</param>
    /// <param name="open">A room that lets the sun through: a balcony, a loggia.</param>
    public Lights(Work work, double? depth, int clear, Func<Room, bool> open)
    {
        (this.work, this.depth, this.open, panes) = (work, depth, open, new(work.Doc, clear));
        foreach (var sort in new[] { BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors })
            foreach (var e in new FilteredElementCollector(work.Doc).OfCategory(sort).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                if (!work.Stage.Has(e) || e.SuperComponent is not null || e.DesignOption is { IsPrimary: false } || e.Host is Wall { WallType.Kind: WallKind.Curtain }) continue;
                var (from, to) = Beside(e);
                if (from is not null) Add(from, e, to);
                if (to is not null) Add(to, e, from);
                if (from is null && to is null && sort == BuiltInCategory.OST_Windows) Loose.Add(e);
            }
    }

    void Add(Room room, FamilyInstance e, Room? beyond)
    {
        if (!inserts.TryGetValue(room.Id, out var known)) inserts[room.Id] = known = [];
        known.Add((e, beyond));
    }

    /// <summary>The rooms on both sides. A window in a roof, or one that Revit has given no room, is asked by a point on each side of it.</summary>
    (Room?, Room?) Beside(FamilyInstance e)
    {
        var (from, to) = (e.get_FromRoom(work.Stage.Phase), e.get_ToRoom(work.Stage.Phase));
        if (from is not null || to is not null || e.get_BoundingBox(null) is not { } box) return (from, to);
        var middle = (box.Min + box.Max) / 2;
        var roof = e.Host is RoofBase;
        if (roof) middle = new(middle.X, middle.Y, box.Min.Z);
        XYZ[] ways = roof ? [-XYZ.BasisZ] : [e.FacingOrientation, -e.FacingOrientation];
        var found = ways.Select(w => new[] { 300.0, 700, 1200 }.Select(far => work.Doc.GetRoomAtPoint(middle + w * far.Ft(), work.Stage.Phase)).FirstOrDefault(r => r is not null)).ToList();
        return (found[0], found.ElementAtOrDefault(1));
    }

    /// <summary>The window by itself, seen from the room that it lights.</summary>
    public Light? Of(FamilyInstance e)
    {
        var (from, to) = Beside(e);
        return Seen(e, new[] { from, to }.FirstOrDefault(r => r is not null && !open(r)) ?? from ?? to);
    }

    /// <summary>Openings of the room that lead outside or to a balcony. Those that lead to other rooms are counted apart.</summary>
    public (List<Light> Out, int In) Of(Room room)
    {
        var (found, inner) = (new List<Light>(), 0);
        foreach (var (e, beyond) in inserts.GetValueOrDefault(room.Id) ?? [])
            if (beyond is not null && beyond.Id != room.Id && !open(beyond)) inner++;
            else if (Seen(e, room) is { } light) found.Add(light);
        found.AddRange(Curtains(room));
        return (found, inner);
    }

    static List<Element> Whole(FamilyInstance e) => [e, .. e.GetSubComponentIds().Select(e.Document.GetElement).OfType<FamilyInstance>().SelectMany(Whole)];

    Glazed Look(IEnumerable<Element> parts, Element of, XYZ? across)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        var (glass, rest) = (new List<Surface>(), new List<Surface>());
        foreach (var p in parts)
        {
            var drawn = p.get_Geometry(options);
            if (Surface.Of(drawn, but: (m, s) => !panes.Clear(m, s, p)) is { } clear) glass.Add(clear);
            if (Surface.Of(drawn, but: (m, s) => panes.Clear(m, s, p)) is { } other) rest.Add(other);
        }
        return new(of, glass, rest, across ?? Across(glass));
    }

    /// <summary>The way across the glass: that of the greatest of its faces.</summary>
    static XYZ Across(List<Surface> glass)
    {
        var way = XYZ.Zero;
        foreach (var (_, _, _, n) in glass.SelectMany(Triangles)) if (n.GetLength() > way.GetLength()) way = n;
        return way.IsZeroLength() ? XYZ.BasisZ : way.Normalize();
    }

    static IEnumerable<(XYZ A, XYZ B, XYZ C, XYZ Out)> Triangles(Surface s)
    {
        var p = s.Points;
        for (int i = 0; i < p.Length; i += 9)
        {
            XYZ a = new(p[i], p[i + 1], p[i + 2]), b = new(p[i + 3], p[i + 4], p[i + 5]), c = new(p[i + 6], p[i + 7], p[i + 8]);
            yield return (a, b, c, (b - a).CrossProduct(c - a));
        }
    }

    static (double From, double To)? Along(IEnumerable<Surface> all, XYZ way) => all.Select(s => s.Along(way)).ToList() is { Count: > 0 } ends ? (ends.Min(x => x.From), ends.Max(x => x.To)) : null;

    /// <summary>The window as the room looks through it; without a room, as its wall tells where the street is. Null when it lets no sun through.</summary>
    Light? Seen(FamilyInstance e, Room? room)
    {
        var wall = e.Host as Wall;
        var it = Look(Whole(e), e, wall is null ? null : e.FacingOrientation.Normalize());
        // A door without glass is no opening for the sun, but a window is one, whatever its family is drawn of.
        if (it.Glass.Count == 0 && e.Category.BuiltInCategory == BuiltInCategory.OST_Doors) return null;
        List<Surface> all = [.. it.Glass, .. it.Rest];
        if (all.Count == 0 && e.get_BoundingBox(null) is { } box) all.Add(Surface.Of(box));
        if (all.Count == 0) return null;
        var middle = (new XYZ(all.Min(s => s.Min.X), all.Min(s => s.Min.Y), all.Min(s => s.Min.Z)) + new XYZ(all.Max(s => s.Max.X), all.Max(s => s.Max.Y), all.Max(s => s.Max.Z))) / 2;
        var way = it.Across;
        // Glass in a roof looks up; the height limit of the room may lie on either side of it, so the room is not asked.
        if (wall is null && Math.Abs(way.Z) > 0.1) way *= Math.Sign(way.Z);
        else if (room is not null ? Within(room, middle, way) : wall is not null && way.DotProduct(wall.Orientation) < 0) way = -way;
        var (hole, face) = wall is null ? default : Hole(wall, e, way);
        var (right, _) = Sides(way);
        var glass = Along(it.Glass, way);
        var (guess, pane) = ((string?)null, 0.0);
        if (glass is { } ends) pane = Inner(it.Rest, ends.From, way);
        else (guess, pane) = ("the family has no transparent glass: the frame is taken in the middle of its thickness", Along(all, way) is var (from, to) ? (from + to) / 2 : 0);
        // The leaf of a door is glazed only in part, but the hole of a window is all light.
        List<Surface> around = glass is not null && e.Category.BuiltInCategory == BuiltInCategory.OST_Doors ? it.Glass : all;
        var outer = face?.DotProduct(way) ?? Along(all, way)!.Value.To;
        if (depth is { } told) pane = outer - told;
        return Rectangle(e, way, pane, Math.Max(outer - pane, 0), around, ReferenceEquals(around, all) ? hole : null, [.. Whole(e).Select(x => x.Id)], guess);
    }

    static (XYZ Right, XYZ Up) Sides(XYZ way)
    {
        var right = Math.Abs(way.Z) > 0.999 ? XYZ.BasisX : way.CrossProduct(XYZ.BasisZ).Normalize();
        return (right, right.CrossProduct(way));
    }

    static Light Rectangle(Element of, XYZ way, double pane, double deep, List<Surface> around, (XYZ Low, XYZ High)? hole, HashSet<ElementId> own, string? guess)
    {
        var (right, up) = Sides(way);
        var (left, wide) = hole is var (low, high) ? (Math.Min(low.DotProduct(right), high.DotProduct(right)), Math.Abs((high - low).DotProduct(right)))
            : Along(around, right) is var (a, b) ? (a, b - a) : default;
        var (bottom, tall) = hole is var (under, over) ? (under.DotProduct(up), (over - under).DotProduct(up)) : Along(around, up) is var (c, d) ? (c, d - c) : default;
        return new(of, right * (left + wide / 2) + up * (bottom + tall / 2) + way * pane, right, up, way, wide, tall, deep, own, guess);
    }

    /// <summary>The room is on the side that the way looks to.</summary>
    static bool Within(Room room, XYZ middle, XYZ way)
    {
        // A room may end lower than the middle of its window, so it is asked over its floor too.
        double[] heights = [middle.Z, room.Level.ProjectElevation + 300.0.Ft(), room.Level.ProjectElevation + 1000.0.Ft()];
        foreach (var far in new[] { 300.0, 500, 800, 1200 })
            foreach (var z in heights)
                foreach (var side in new[] { 1, -1 })
                    if (room.IsPointInRoom(new XYZ(middle.X, middle.Y, z) + way * side * far.Ft())) return side > 0;
        return room.Location is LocationPoint p && (p.Point - middle).DotProduct(way) > 0;
    }

    /// <summary>Two corners of the hole that the window makes in the face of its wall on this side, and a point of that face. Nothing where Revit's wall cannot be measured.</summary>
    ((XYZ, XYZ)? Corners, XYZ? Face) Hole(Wall wall, FamilyInstance e, XYZ way)
    {
        if (!walls.TryGetValue(wall.Id, out var holes)) walls[wall.Id] = holes = Holes.In(wall);
        if (holes is not { Shape: { LeanDeg: 0 } shape } || holes.Of(e) is not { } hole) return default;
        var (left, up) = (hole.Left + hole.Width / 2, hole.Bottom + hole.Height / 2);
        var (street, middle) = ((shape.Aside(left, 0) - shape.Aside(left, 1000)).Normalize(), shape.OnFace(left, up));
        // The street of the room may be on what the wall calls its inner side.
        if (street.DotProduct(way) < 0) middle -= street * shape.ThicknessMm.Ft();
        var (right, _) = Sides(way);
        var half = right * (hole.Width / 2).Ft() + XYZ.BasisZ * (hole.Height / 2).Ft();
        return ((middle - half, middle + half), middle);
    }

    /// <summary>The inner plane of the frame: the greatest flat side of it that looks along or against the way close behind the glass.</summary>
    static double Inner(List<Surface> frame, double glass, XYZ way)
    {
        var sides = new Dictionary<int, double>();
        foreach (var (a, _, _, n) in frame.SelectMany(Triangles))
        {
            var (deep, area) = ((glass - a.DotProduct(way)).Mm(), n.GetLength());
            if (area > 1e-9 && deep is > -1 and < Frame && Math.Abs(n.DotProduct(way)) > 0.999 * area) sides[(int)Math.Round(deep)] = sides.GetValueOrDefault((int)Math.Round(deep)) + area;
        }
        return sides.Count == 0 ? glass : glass - ((double)sides.MaxBy(s => s.Value).Key).Ft();
    }

    /// <summary>Curtain walls around the room and those set into its walls: all the glass of the room in one plane is one opening.</summary>
    IEnumerable<Light> Curtains(Room room)
    {
        using var options = new SpatialElementBoundaryOptions();
        var around = room.GetBoundarySegments(options).SelectMany(l => l).Select(s => s.ElementId).Distinct().Select(work.Doc.GetElement).OfType<Wall>()
            .SelectMany(w => w.WallType.Kind == WallKind.Curtain ? [w] : w.FindInserts(false, false, true, false).Select(work.Doc.GetElement).OfType<Wall>())
            .Where(w => w.WallType.Kind == WallKind.Curtain && work.Stage.Has(w)).DistinctBy(w => w.Id).ToList();
        foreach (var wall in around)
        {
            if (!curtains.TryGetValue(wall.Id, out var panels)) curtains[wall.Id] = panels = Panels(wall).Select(p => Look([p], p, null)).Where(p => p.Glass.Count > 0).ToList();
            var mine = new List<(XYZ Way, double At, Surface Glass)>();
            foreach (var p in panels)
                foreach (var g in p.Glass)
                {
                    var middle = (g.Min + g.Max) / 2;
                    if (new[] { 1, -1 }.Where(s => new[] { 200.0, 500 }.Any(far => room.IsPointInRoom(middle - p.Across * s * far.Ft()))).Cast<int?>().FirstOrDefault() is not { } side) continue;
                    if (work.Doc.GetRoomAtPoint(middle + p.Across * side * 300.0.Ft(), work.Stage.Phase) is { } beyond && beyond.Id != room.Id && !open(beyond)) continue;
                    mine.Add((p.Across * side, middle.DotProduct(p.Across * side), g));
                }
            // Glass from the floor to the ceiling of two storeys may still be one wall: only what is by this room is taken.
            foreach (var plane in mine.GroupBy(m => (Math.Round(m.Way.X, 2), Math.Round(m.Way.Y, 2), Math.Round(m.Way.Z, 2), Math.Round(m.At, 1))))
                yield return Rectangle(wall, plane.First().Way, plane.Average(m => m.At), 0, plane.Select(m => m.Glass).ToList(), null, [wall.Id, .. Panels(wall, true).Select(p => p.Id)], null);
        }
    }

    static List<Element> Panels(Wall wall, bool bars = false)
    {
        using var grid = wall.CurtainGrid;
        return grid is null ? [] : grid.GetPanelIds().Concat(bars ? grid.GetMullionIds() : []).Select(wall.Document.GetElement).Where(e => e is not null).ToList();
    }
}
