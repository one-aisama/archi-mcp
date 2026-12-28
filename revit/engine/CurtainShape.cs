using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The grid of a curtain wall as it stands in the model. Places are told from the start of the wall and from its bottom,
/// mm, along an arc as if it were straightened. Columns and rows are counted from 1 the same way. A line consists of
/// pieces between the lines that cross it; where a piece is taken away, the cells on both sides are one. A wall with an
/// outline of its own has the same columns and rows, only some of their cells are cut by it and others are not there.
/// Whatever holds the inner grid of Revit is let go at once: the garbage collector must not find it after the file is closed.
/// </summary>
sealed class CurtainShape
{
    public sealed record GridLine(CurtainGridLine Element, double At)
    {
        /// <summary>The type has laid it, so Revit does not let it go, even when it has been moved.</summary>
        public bool IsLaid => !DocumentValidation.CanDeleteElement(Element.Document, Element.Id);
        /// <summary>And it keeps its place by the rule.</summary>
        public bool ByType => Element.Lock && IsLaid;
    }

    /// <summary>The line the wall stands on.</summary>
    public readonly Curve Axis;
    public readonly double LengthMm, BottomMm, HeightMm;
    public readonly IReadOnlyList<GridLine> Verticals, Horizontals;
    /// <summary>What is drawn for one that is no plain rectangle, feet along the wall from its start and absolute heights.</summary>
    public readonly Figure? Outline;
    /// <summary>The pieces of the border between the lines that come to it.</summary>
    readonly List<(string Name, Curve At)> rim;
    /// <summary>Pieces of the lines that the wall has room for, and those of them that are taken away.</summary>
    readonly HashSet<string> pieces = [], gaps = [];
    /// <summary>The places of the grid that are within the wall. One that has become a part of another cell is told by that.</summary>
    readonly HashSet<(int Column, int Row)> there = [];
    /// <summary>What fills a cell, by column and row: a panel, a door or a window of a family, or a wall.</summary>
    readonly Dictionary<(int Column, int Row), Element> fills = [];
    public readonly Dictionary<string, Mullion> Mullions = [];
    /// <summary>Mullions whose piece of a line has gone out of the outline: Revit still counts them, though they have no place.</summary>
    public readonly List<Mullion> Astray = [];
    /// <summary>Every line and everything that fills a cell.</summary>
    public HashSet<ElementId> Parts => Verticals.Concat(Horizontals).Select(l => (Element)l.Element).Concat(fills.Values).Select(e => e.Id).ToHashSet();

    public int Columns => Verticals.Count + 1;
    public int Rows => Horizontals.Count + 1;

    public CurtainShape(Wall wall)
    {
        Axis = ((LocationCurve)wall.Location).Curve;
        LengthMm = Axis.Length.Mm();
        using var grid = wall.CurtainGrid ?? throw No(wall, "has no grid");
        (Verticals, var across) = (Lines(wall, grid.GetVGridLineIds(), true), Lines(wall, grid.GetUGridLineIds(), false));
        var loops = new List<List<Curve>>();
        for (int c = 0; c <= Verticals.Count; c++)
            for (int r = 0; r <= across.Count; r++)
            {
                var (u, v) = (r == 0 ? ElementId.InvalidElementId : across[r - 1].Element.Id, c == 0 ? ElementId.InvalidElementId : Verticals[c - 1].Element.Id);
                using var cell = grid.GetCell(u, v);
                if (Loops(cell) is not { Count: > 0 } found) continue;
                loops.AddRange(found);
                there.Add((c + 1, r + 1));
                // What GetPanel gives is a Panel by its class even for a door.
                if (grid.GetPanel(u, v)?.Id is { } id && wall.Document.GetElement(id) is { } fill) fills[(c + 1, r + 1)] = wall.Document.GetElement(Inside(fill)) ?? fill;
            }
        if (loops.Count == 0) throw No(wall, "has no cells");
        var corners = loops.SelectMany(l => l).Select(c => Told(c.GetEndPoint(0))).ToList();
        if (corners.Any(p => p.Off > 1)) throw No(wall, "is slanted");
        Outline = Drawn(wall);
        (BottomMm, HeightMm) = Outline is null ? (corners.Min(p => p.Up), corners.Max(p => p.Up) - corners.Min(p => p.Up)) : (Outline.Low.Mm(), (Outline.High - Outline.Low).Mm());
        var around = Outline ?? Figure.Box(0, BottomMm.Ft(), LengthMm.Ft(), (BottomMm + HeightMm).Ft());
        // The drawing only says what was asked for. Where the wall is led under a roof, that cuts it.
        double glass = loops.Sum(l => Outline is null ? Area(l.Select(c => Told(c.GetEndPoint(0))).ToList()) : Figure.Drawn(l.Select(Seen), Transform.Identity).Sum(f => f.Area));
        if (Math.Abs(glass - around.Area) > 1e-4 * around.Area) throw No(wall, "is trimmed by a roof or another element");
        Horizontals = across.Select(l => l with { At = Wire.Tidy(l.At - BottomMm) }).ToList();
        foreach (var (lines, upright) in new[] { (Verticals, true), (Horizontals, false) })
            for (int i = 0; i < lines.Count; i++)
            {
                // Revit tells the pieces of a line all over the rectangle, also those that the outline has cut off.
                bool Within(Curve c) => Outline is null || Figure.Cut(Seen(c), Outline.Sides).Select(p => p.Evaluate(0.5, true)).Any(p => Outline.Holds(p.X, p.Y));
                IEnumerable<string> Named(CurveArray all) { using (all) return all.Cast<Curve?>().OfType<Curve>().Where(Within).Select(c => Name(LineName(upright, i), Middle(c), upright)).ToList(); }
                pieces.UnionWith(Named(lines[i].Element.AllSegmentCurves));
                gaps.UnionWith(Named(lines[i].Element.SkippedSegmentCurves));
            }
        pieces.UnionWith(gaps);
        rim = Rim(around);
        foreach (var id in grid.GetMullionIds())
        {
            var mullion = (Mullion)wall.Document.GetElement(id);
            if (mullion.LocationCurve is { } along) Mullions.TryAdd(Under(along), mullion);
            else Astray.Add(mullion);
        }
    }

    /// <summary>The outline of its own. Null for a plain rectangle.</summary>
    Figure? Drawn(Wall wall)
    {
        if (Axis is not Line line || wall.Document.GetElement(wall.SketchId) is not Sketch sketch) return null;
        var drawn = Figure.Drawn(WallShape.Drawn(sketch), WallShape.Flat(sketch, line.GetEndPoint(0), line.Direction).Inverse);
        return drawn is [var one] ? one.IsBox ? null : one : throw No(wall, "has a hole or consists of several pieces");
    }

    /// <summary>A line on a straight wall: feet from the start and absolute heights.</summary>
    Curve Seen(Curve c)
    {
        XYZ At(XYZ p) => Told(p) is var t ? new(t.At.Ft(), t.Up.Ft(), 0) : XYZ.Zero;
        return c is Line ? Line.CreateBound(At(c.GetEndPoint(0)), At(c.GetEndPoint(1))) : Arc.Create(At(c.GetEndPoint(0)), At(c.GetEndPoint(1)), At(c.Evaluate(0.5, true)));
    }

    static readonly string[] Sides = ["bottom", "end", "top", "start"];

    /// <summary>
    /// The border between the lines: "top:2" is what the second column has above it. A slope belongs to the side it is nearer
    /// to, as Revit has it: a flat one to the top, one steeper than 45 degrees to the start or the end, and an arc goes as the
    /// straight line between its ends would. There may be several pieces over one column, then the next ones are "top:2/2", "top:2/3".
    /// </summary>
    List<(string Name, Curve At)> Rim(Figure around)
    {
        double low = BottomMm.Ft() - 1, high = (BottomMm + HeightMm).Ft() + 1, end = LengthMm.Ft() + 1;
        var lines = Verticals.Select(v => Line.CreateBound(new(v.At.Ft(), low, 0), new(v.At.Ft(), high, 0))).Concat(Horizontals.Select(h => (h.At + BottomMm).Ft()).Select(y => Line.CreateBound(new(-1, y, 0), new(end, y, 0)))).ToList();
        var (named, count) = (new List<(string, Curve)>(), new Dictionary<string, int>());
        // The wall is on the left of its sides, and a quarter of a turn further is the next one.
        string SideOf(Curve c) => c.GetEndPoint(1) - c.GetEndPoint(0) is var way ? Sides[(int)Math.Floor(Math.Atan2(way.Y, way.X) / (Math.PI / 2) + 4.5 + 1e-9) % 4] : "";
        foreach (var (side, piece, middle) in around.Sides.SelectMany(s => Figure.Cut(s, lines), (s, c) => (SideOf(s), c, c.Evaluate(0.5, true))).OrderBy(p => Math.Round(p.Item3.X, 3)).ThenBy(p => p.Item3.Y))
        {
            var name = Name(side, (middle.X.Mm(), middle.Y.Mm()), side is "start" or "end");
            count[name] = count.GetValueOrDefault(name) + 1;
            named.Add((count[name] == 1 ? name : $"{name}/{count[name]}", piece));
        }
        return named;
    }

    /// <summary>The piece that a mullion stands on. It is shorter than the piece, and on a border it lies along it.</summary>
    string Under(Curve mullion)
    {
        var (at, up) = Middle(mullion);
        var middle = new XYZ(at.Ft(), up.Ft(), 0);
        var lines = Verticals.Select((v, i) => (Name: Name(LineName(true, i), (at, up), true), Off: Math.Abs(v.At - at))).Concat(Horizontals.Select((h, i) => (Name: Name(LineName(false, i), (at, up), false), Off: Math.Abs(h.At + BottomMm - up))));
        return rim.Select(r => (r.Name, Off: r.At.Distance(middle).Mm())).Concat(lines).MinBy(p => p.Off).Name;
    }

    /// <summary>The wall that stands in a cell instead of its panel.</summary>
    static ElementId Inside(Element fill) => (fill as Panel)?.FindHostPanel() ?? ElementId.InvalidElementId;

    /// <summary>Everything that stands in the grid of a curtain wall, the lines too.</summary>
    public static IEnumerable<ElementId> PartsOf(Wall wall)
    {
        using var grid = wall.CurtainGrid;
        if (grid is null) return [];
        var fills = grid.GetPanelIds();
        return [.. grid.GetUGridLineIds(), .. grid.GetVGridLineIds(), .. grid.GetMullionIds(), .. fills, .. fills.Select(wall.Document.GetElement).Select(Inside)];
    }

    static Refusal No(Wall wall, string why) => new("not_supported", $"Curtain wall '{wall.WallType.Name}' {why}. The grid can be read only on a vertical curtain wall, rectangular or with its own profile");

    /// <summary>The lines around a cell. None for a place that has become a part of another cell: Revit still counts it and gives a panel that is not there.</summary>
    static List<List<Curve>> Loops(CurtainCell? cell)
    {
        var all = new List<List<Curve>>();
        if (cell is null) return all;
        try
        {
            using var loops = cell.CurveLoops;
            foreach (CurveArray loop in loops)
                using (loop) all.Add(loop.Cast<Curve>().ToList());
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { }
        return all;
    }
    /// <summary>The same by their corners.</summary>
    public static List<List<XYZ>> Outlines(CurtainCell? cell) => Loops(cell).Select(l => l.Select(c => c.GetEndPoint(0)).ToList()).ToList();

    /// <summary>Square feet.</summary>
    static double Area(List<(double At, double Up, double Off)> p) => Math.Abs(p.Select((a, i) => p[(i + 1) % p.Count] is var b ? a.At.Ft() * b.Up.Ft() - b.At.Ft() * a.Up.Ft() : 0).Sum()) / 2;

    /// <summary>In order, the ones that lie flat by their absolute heights.</summary>
    IReadOnlyList<GridLine> Lines(Wall wall, ICollection<ElementId> ids, bool upright)
    {
        var lines = new List<GridLine>();
        foreach (var line in ids.Select(wall.Document.GetElement).Cast<CurtainGridLine>())
        {
            var full = line.FullCurve;
            var (from, to) = (Told(full.GetEndPoint(0)), Told(full.GetEndPoint(1)));
            if (Math.Abs(upright ? from.At - to.At : from.Up - to.Up) > Sheet.LengthTolerance) throw No(wall, "has grid lines at an angle");
            lines.Add(new(line, Wire.Tidy(upright ? from.At : from.Up)));
        }
        return lines.OrderBy(l => l.At).ToList();
    }

    /// <summary>Distance along the wall, absolute height and distance from the wall, mm.</summary>
    (double At, double Up, double Off) Told(XYZ p)
    {
        var zero = Axis.GetEndPoint(0);
        var on = new XYZ(p.X, p.Y, zero.Z);
        if (Axis is Line line) return line.Direction is var way && (on - zero).DotProduct(way) is var far ? (far.Mm(), p.Z.Mm(), (on - zero - way * far).GetLength().Mm()) : default;
        using var hit = Axis.Project(on);
        return ((Axis.ComputeNormalizedParameter(hit.Parameter) * Axis.Length).Mm(), p.Z.Mm(), hit.Distance.Mm());
    }
    (double At, double Up) Middle(Curve c) => Told(c.Evaluate(0.5, true)) is var m ? (m.At, m.Up) : default;

    /// <summary>A point on the wall.</summary>
    public XYZ Point(double atMm, double upMm) => Axis.Evaluate(Math.Clamp(atMm / LengthMm, 0, 1), true) is var p ? new(p.X, p.Y, (BottomMm + upMm).Ft()) : p;

    /// <summary>A point of a line that goes across the whole wall, where the wall is. Null when the line goes past it.</summary>
    public XYZ? On(bool upright, double atMm)
    {
        if (Outline is null) return upright ? Point(atMm, HeightMm / 2) : Point(LengthMm / 2, atMm);
        const int Tries = 64;
        var inside = Enumerable.Range(1, Tries - 1).Select(i => (upright ? HeightMm : LengthMm) * i / Tries).Where(x => upright ? Outline.Holds(atMm.Ft(), (BottomMm + x).Ft()) : Outline.Holds(x.Ft(), (BottomMm + atMm).Ft())).ToList();
        return inside.Count == 0 ? null : upright ? Point(atMm, inside[inside.Count / 2]) : Point(inside[inside.Count / 2], atMm);
    }

    public IReadOnlyList<GridLine> Of(bool upright) => upright ? Verticals : Horizontals;
    static string LineName(bool upright, int i) => (upright ? "v" : "h") + (i + 1);

    /// <summary>The piece of a line where its middle is: "v2:3" is the second vertical line in the third row.</summary>
    string Name(string line, (double At, double Up) middle, bool upright) => $"{line}:{1 + (upright ? Horizontals.Count(h => h.At + BottomMm < middle.Up) : Verticals.Count(v => v.At < middle.At))}";

    /// <summary>All pieces of a line or of a border that are there.</summary>
    public IEnumerable<string> Pieces(string line) => line[0] is not ('v' or 'h') ? rim.Select(r => r.Name).Where(n => n.StartsWith(line + ":"))
        : Enumerable.Range(1, line[0] == 'v' ? Rows : Columns).Select(i => $"{line}:{i}").Where(p => pieces.Contains(p) && !gaps.Contains(p));

    /// <summary>A piece of a line with its middle within the wall: where the outline cuts it, what is left of it.</summary>
    public Curve Within(string piece)
    {
        var whole = Segment(piece);
        bool Holds(Curve c) => c.Evaluate(0.5, true) is var p && Outline.Holds(p.X, p.Y);
        if (Outline is null || Holds(Seen(whole)) || Figure.Cut(Seen(whole), Outline.Sides).Where(Holds).MaxBy(c => c.Length) is not { } left) return whole;
        XYZ At(XYZ p) => Point(p.X.Mm(), p.Y.Mm() - BottomMm);
        return Line.CreateBound(At(left.GetEndPoint(0)), At(left.GetEndPoint(1)));
    }

    /// <summary>The curve of a piece, there or taken away.</summary>
    public Curve Segment(string piece)
    {
        var (line, upright) = (piece[..piece.IndexOf(':')], piece[0] == 'v');
        using var all = Of(upright)[int.Parse(line[1..]) - 1].Element.AllSegmentCurves;
        return all.Cast<Curve?>().OfType<Curve>().First(c => Name(line, Middle(c), upright) == piece);
    }

    /// <summary>The pieces between neighbouring cells, with the two cells.</summary>
    public IEnumerable<(string Piece, (int Column, int Row) A, (int Column, int Row) B)> Between() =>
        Enumerable.Range(1, Columns).SelectMany(c => Enumerable.Range(1, Rows).SelectMany(r => new[] { ($"v{c}:{r}", (c, r), (c + 1, r)), ($"h{r}:{c}", (c, r), (c, r + 1)) })).Where(p => pieces.Contains(p.Item1));
    public bool IsThere(string piece) => !gaps.Contains(piece);

    List<List<(int Column, int Row)>>? cells;
    /// <summary>The cells as they are seen: each with all the places of the grid it takes, from the lowest column and row on.</summary>
    public IReadOnlyList<List<(int Column, int Row)>> Cells() => cells ??= Together();

    List<List<(int Column, int Row)>> Together()
    {
        var open = Between().Where(p => gaps.Contains(p.Piece)).ToList();
        var (left, all) = (Enumerable.Range(1, Columns).SelectMany(c => Enumerable.Range(1, Rows).Select(r => (Column: c, Row: r))).ToHashSet(), new List<List<(int, int)>>());
        while (left.Count > 0)
        {
            var cell = new List<(int Column, int Row)> { left.OrderBy(p => p.Row).ThenBy(p => p.Column).First() };
            left.Remove(cell[0]);
            for (int i = 0; i < cell.Count; i++)
                foreach (var next in open.Where(p => p.A == cell[i] || p.B == cell[i]).Select(p => p.A == cell[i] ? p.B : p.A)) if (left.Remove(next)) cell.Add(next);
            if (cell.Any(there.Contains)) all.Add(cell);
        }
        return all;
    }

    /// <summary>What fills a cell. Null when Revit does not tell.</summary>
    public Element? Fill(List<(int Column, int Row)> cell) => cell.Select(p => fills.GetValueOrDefault(p)).FirstOrDefault(f => f is not null);
}
