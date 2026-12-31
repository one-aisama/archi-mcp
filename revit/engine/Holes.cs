using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.IFC;

namespace Archi.Revit.Engine;

/// <summary>The rectangle around a hole in a wall, mm: along the wall from its start, and absolute heights.</summary>
sealed record Hole(double Left, double Bottom, double Width, double Height)
{
    public double Right => Wire.Tidy(Left + Width);
    public double Top => Wire.Tidy(Bottom + Height);
    public bool Holds((double Left, double Height) p) => p.Left > Left && p.Left < Right && p.Height > Bottom && p.Height < Top;
    /// <summary>The two touch or cover each other.</summary>
    public bool Meets(Hole other) => Left <= other.Right + Sheet.LengthTolerance && other.Left <= Right + Sheet.LengthTolerance && Bottom <= other.Top + Sheet.LengthTolerance && other.Bottom <= Top + Sheet.LengthTolerance;
}

/// <summary>Holes of doors, windows and openings as they really are in the street face of a wall.</summary>
sealed class Holes
{
    public readonly WallShape Shape;
    /// <summary>Height of the level of the wall, mm.</summary>
    public readonly double Zero;
    readonly Stack stack;
    readonly List<Element> inserts;
    /// <summary>Something joined with the wall cuts it. A concrete belt right over a window makes one void with its hole.</summary>
    readonly bool under;
    /// <summary>Closed lines inside the faces, with their corners as (left, height).</summary>
    readonly List<(List<Curve> Lines, List<(double Left, double Height)> Corners)> rings;
    readonly List<((double Left, double Height) A, (double Left, double Height) B, Curve Line)> edges;

    public Holes(Wall wall)
    {
        stack = Stack.Of(wall);
        Shape = new WallShape(stack);
        Zero = stack.Zero;
        under = stack.Walls.Any(Joints.Under);
        inserts = stack.Walls.SelectMany(w => w.FindInserts(true, false, true, true)).Distinct().Select(wall.Document.GetElement).ToList();
        // A column that goes through the wall parts its face, and each part has a loop around it: a hole is what lies inside of one.
        var loops = Shape.Outer.Select(f => f.GetEdgesAsCurveLoops().Select(l => (Lines: l.ToList(), Corners: l.SelectMany(c => c.Tessellate().SkipLast(1)).Select(Shape.Along).ToList())).ToList()).ToList();
        rings = loops.SelectMany(l => l.Where(r => l.Count(o => o.Lines != r.Lines && Inside(o.Corners, r.Corners[0])) % 2 == 1)).ToList();
        edges = loops.SelectMany(l => l).SelectMany(l => l.Lines).Select(c => (Shape.Along(c.GetEndPoint(0)), Shape.Along(c.GetEndPoint(1)), c)).ToList();
    }

    /// <summary>The wall that has to bear what begins at this height: of walls one above another the one that stands there.</summary>
    public Wall Host(double heightMm) => stack.At(heightMm);

    /// <summary>The same, or nothing when no place can be measured in this wall, for example in a slanted one.</summary>
    public static Holes? In(Wall wall)
    {
        try { return new Holes(wall); }
        catch (Refusal) { return null; }
    }

    /// <summary>The hole that the element makes. Null when it has none of its own: it runs into another one, goes out of the wall or is not one hole.</summary>
    public Hole? Of(Element e)
    {
        if (e is Opening { IsRectBoundary: true } opening) return Asked(opening);
        if (e is not FamilyInstance insert || Middle(e) is not { } at) return null;
        var found = rings.Where(r => Inside(r.Corners, at)).Select(r => Around(r.Lines)).FirstOrDefault() ?? (under ? Cutout(insert) : null)
            // The middle of a door with a window beside it may lie under that window.
            ?? new[] { at.Height, Shape.At(at.Left).Bottom + 1, Shape.At(at.Left).Top - 1, (at.Height + insert.get_BoundingBox(null).Max.Z.Mm()) / 2 }.Select(height => Open(at.Left, height)).FirstOrDefault(h => h?.Holds(at) == true);
        return found is null || inserts.Any(o => o.Id != e.Id && Middle(o) is { } other && found.Holds(other)) ? null : Shape.Flat(found, at.Height, insert.FacingOrientation);
    }

    /// <summary>What the family itself takes out of the wall, whatever else does.</summary>
    Hole? Cutout(FamilyInstance insert)
    {
        if (insert.Host is not Wall wall) return null;
        try { return ExporterIFCUtils.GetInstanceCutoutFromWall(insert.Document, wall, insert, out _) is { } loop && loop.Any() ? Around([.. loop]) : null; }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>
    /// The hole goes out through a sloping top of the wall. Only its corner may be cut off there, and then the rectangle around it is still as large as the type names it.
    /// </summary>
    public bool OutAtTop(Hole hole) => Shape.Outline is not null
        && Enumerable.Range(0, 11).Select(i => hole.Left + 1 + (hole.Width - 2) * i / 10).Any(x => Shape.At(x).Top is var top && hole.Top > top - 1 && !Solid(x, top - 1));

    /// <summary>The rectangle that an opening was given, whether it cuts the wall there or not.</summary>
    public Hole Asked(Opening opening)
    {
        var p = opening.BoundaryRect.Select(Shape.Along).ToList();
        double left = p.Min(q => q.Left), bottom = p.Min(q => q.Height);
        return new(left, bottom, Wire.Tidy(p.Max(q => q.Left) - left), Wire.Tidy(p.Max(q => q.Height) - bottom));
    }

    /// <summary>
    /// Refuses a place outside the wall and one where another hole is: two that touch or cover each other become one,
    /// and then neither can be measured. Slanted: the hole may follow the outline, as a window under a gable, and its
    /// rectangle goes out of the wall though the hole does not; whoever says so looks at the real hole later.
    /// </summary>
    public void Fits(Work work, Element? self, Hole wanted, Args a, string along = "left_mm", string up = "bottom_mm", bool slanted = false)
    {
        if (wanted.Right > Shape.LengthMm + Sheet.LengthTolerance) throw new Refusal("bad_args", $"The hole ends at {wanted.Right} mm, but the wall length is {Shape.LengthMm} mm", a.Where(along));
        if (wanted.Bottom < Shape.BottomMm - Sheet.LengthTolerance || wanted.Top > Shape.TopMm + Sheet.LengthTolerance)
            throw new Refusal("bad_args", $"The hole goes beyond the bottom or top of the wall: the hole is {Heights(wanted.Bottom, wanted.Top)}, the wall {Heights(Shape.BottomMm, Shape.TopMm)}", a.Where(up));
        if (wanted is { Width: 0 } or { Height: 0 }) return;
        if (Shape.Outline is { } outline)
        {
            Figure Box(double off) => Figure.Box((wanted.Left - off).Ft(), (wanted.Bottom - off).Ft(), (wanted.Right + off).Ft(), (wanted.Top + off).Ft());
            // It may come to the outline, as a door comes to the bottom of the wall.
            if (!slanted && !outline.Holds(Box(-2 * Sheet.LengthTolerance))) throw new Refusal("bad_args", $"The hole goes beyond the wall profile: the hole is {Heights(wanted.Bottom, wanted.Top)}, and the wall under and over it is {string.Join(", ", new[] { wanted.Left, wanted.Left + wanted.Width / 2, wanted.Right }.Select(x => $"at {Wire.Tidy(x)} mm {Heights(Shape.At(x).Bottom, Shape.At(x).Top)}"))}", a.Where(along));
            if (Shape.Cuts.Any(c => Box(2 * Sheet.LengthTolerance) is var around && !c.Apart(around))) throw new Refusal("bad_args", "The place is taken: there is a hole of the wall itself here, field holes", a.Where("left_mm"));
        }
        foreach (var other in inserts.Where(o => o.Id != self?.Id))
            if (Of(other) is { } taken && taken.Meets(wanted))
                throw new Refusal("bad_args", $"The place is taken: '{work.Words(other)}' is here, {taken.Left}–{taken.Right} mm along the wall, {Heights(taken.Bottom, taken.Top)}. Needed: {wanted.Left}–{wanted.Right} mm, {Heights(wanted.Bottom, wanted.Top)}. Holes must not overlap or touch", a.Where("left_mm"));
    }

    string Heights(double bottom, double top) => $"from {Wire.Tidy(bottom - Zero)} to {Wire.Tidy(top - Zero)} mm in height from the level";

    Hole Around(List<Curve> lines) => Shape.Around(lines) is var (left, right, bottom, top) ? new(left, bottom, Wire.Tidy(right - left), Wire.Tidy(top - bottom)) : null!;

    /// <summary>A point that belongs to the insert, about the middle of it.</summary>
    (double Left, double Height)? Middle(Element e) => e switch
    {
        Opening { IsRectBoundary: true } o => Asked(o) is var h ? (h.Left + h.Width / 2, h.Bottom + h.Height / 2) : null,
        FamilyInstance { Location: LocationPoint at } when e.get_BoundingBox(null) is { } box => (Shape.Along(at.Point).Left, Math.Max(Shape.Along((box.Min + box.Max) / 2).Height, Shape.At(Shape.Along(at.Point).Left).Bottom + 1)),
        _ => null,
    };

    static bool Inside(List<(double Left, double Height)> corners, (double Left, double Height) p)
    {
        bool inside = false;
        for (int i = 0, j = corners.Count - 1; i < corners.Count; j = i++)
        {
            var (a, b) = (corners[i], corners[j]);
            if (a.Height > p.Height != b.Height > p.Height && p.Left < a.Left + (b.Left - a.Left) * (p.Height - a.Height) / (b.Height - a.Height)) inside = !inside;
        }
        return inside;
    }

    /// <summary>
    /// A hole without a closed line of its own: it goes out through the edge of the wall, as of a door, or lies over
    /// several faces. Its sides are the nearest edges around the point.
    /// </summary>
    Hole? Open(double u, double v)
    {
        if (Solid(u, v)) return null;
        var across = edges.Where(s => Math.Abs(s.A.Left - s.B.Left) <= Sheet.LengthTolerance && Between(v, s.A.Height, s.B.Height)).Select(s => s.A.Left).ToList();
        var before = across.Where(x => x < u).ToList();
        var after = across.Where(x => x > u).ToList();
        if (before.Count == 0 || after.Count == 0) return null;
        double left = before.Max(), right = after.Min(), width = Wire.Tidy(right - left), aside = 1 + Shape.Spread(width);
        // No edge below or above means the hole goes out through the bottom or the top of the wall.
        var level = edges.Where(s => Math.Abs(s.A.Height - s.B.Height) <= Sheet.LengthTolerance && Between(u, s.A.Left, s.B.Left)).Select(s => (Ends: s.A.Height, Reach: Shape.Around([s.Line]))).ToList();
        var (bottom, low) = level.Where(s => s.Ends < v).Select(s => (s.Ends, s.Reach.Bottom)).DefaultIfEmpty((Shape.At(u).Bottom, Shape.At(u).Bottom)).MaxBy(s => s.Item1);
        var (top, high) = level.Where(s => s.Ends > v).Select(s => (s.Ends, s.Reach.Top)).DefaultIfEmpty((Shape.At(u).Top, Shape.At(u).Top)).MinBy(s => s.Item1);
        // Around something else than a rectangle the nearest straight edges may be those of the wall itself: the corners are still wall then.
        if (new[] { (left + aside, bottom + 1), (right - aside, bottom + 1), (left + aside, top - 1), (right - aside, top - 1) }.Any(c => Solid(c.Item1, c.Item2))) return null;
        // An arch begins where the jambs end, and the hole goes on up to its highest point.
        return Shape.IsCut(left, bottom, width, Wire.Tidy(top - bottom)) ? new Hole(left, low, width, Wire.Tidy(high - low)) : Stepped(left, v);
    }

    /// <summary>The rectangle around a hole with a step in it, as of a door with a window beside it: all its lines that hang together with this side of it.</summary>
    Hole? Stepped(double left, double v)
    {
        static bool Near(double a, double b) => Math.Abs(a - b) <= 2 * Sheet.LengthTolerance;
        bool Meet((double Left, double Height) a, (double Left, double Height) b) => Near(a.Left, b.Left) && Near(a.Height, b.Height);
        // Its lines have wall on one side of them and on the other nothing, still between the edges of the wall.
        var own = edges.Where(s =>
        {
            var (at, way) = (Shape.Along(s.Line.Evaluate(0.5, true)), Math.Sqrt(Math.Pow(s.B.Left - s.A.Left, 2) + Math.Pow(s.B.Height - s.A.Height, 2)));
            if (way == 0) return false;
            var (across, up) = ((s.A.Height - s.B.Height) / way, (s.B.Left - s.A.Left) / way);
            var free = new[] { 1, -1 }.Select(side => (Left: at.Left + side * across, Height: at.Height + side * up)).Where(p => !Solid(p.Left, p.Height)).ToList();
            return free is [var one] && one.Left > 0 && one.Left < Shape.LengthMm && Shape.At(one.Left) is var (bottom, top) && one.Height > bottom && one.Height < top;
        }).ToList();
        var chain = own.Where(s => Near(s.A.Left, left) && Near(s.B.Left, left) && Between(v, s.A.Height, s.B.Height)).ToList();
        for (int i = 0; i < chain.Count; i++) chain.AddRange(own.Except(chain).Where(s => Meet(s.A, chain[i].B) || Meet(s.B, chain[i].A) || Meet(s.A, chain[i].A) || Meet(s.B, chain[i].B)).ToList());
        return chain.Count == 0 ? null : Around(chain.Select(s => s.Line).ToList());
    }

    bool Solid(double along, double height) => Shape.Outer.Any(f => f.Project(Shape.OnFace(along, height)) is { Distance: < 1e-6 });

    /// <summary>The first place, in words, where the street face does not end as the wall is drawn.</summary>
    public string? Astray()
    {
        var doors = inserts.Select(Of).ToList();
        // What another element cuts off is not to be seen in the drawing.
        var wall = stack.Lead;
        bool whole = doors.All(d => d is not null) && JoinGeometryUtils.GetJoinedElements(wall.Document, wall).Count == 0;
        // Next to a corner the face ends at the other wall.
        var ends = Enumerable.Range(0, 2).Where(end => WallShape.Meets(wall, end)).Select(end => end * Shape.LengthMm).ToList();
        string? Wrong(Curve side, double t)
        {
            var on = side.Evaluate(t, true);
            var (left, height) = (on.X.Mm(), on.Y.Mm());
            var there = Shape.OnFace(left, height);
            if (ends.Any(e => Math.Abs(left - e) < 1) || edges.Any(e => e.Line.Distance(there).Mm() <= 2 * Sheet.LengthTolerance)) return null;
            // Next to an edge that is an arc a face calls points of the void its own up to a millimetre away, so this only tells the two failures apart.
            if (Solid(left, height)) return $"{At(left, height)} there is wall where there must be none";
            return !whole || ends.Any(e => Math.Abs(left - e) < 3 * Shape.ThicknessMm) || doors.Any(d => d!.Meets(new(left, height, 0, 0))) ? null : $"{At(left, height)} there is no wall where there must be one";
        }
        string At(double left, double height) => $"at {Wire.Tidy(left)} mm from the start at a height of {Wire.Tidy(height - Zero)} mm from the level";
        return (Shape.Outline?.Sides ?? []).Concat(Shape.Cuts.SelectMany(f => f.Sides)).SelectMany(side => new[] { 0.1, 0.5, 0.9 }.Select(t => Wrong(side, t))).FirstOrDefault(w => w is not null);
    }

    static bool Between(double x, double a, double b) => x >= Math.Min(a, b) && x <= Math.Max(a, b);
}
