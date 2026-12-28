using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>A straight part of a run: how many risers it has, and by how many winders it turns from the part below.</summary>
readonly record struct Part(int Risers, string Turn, int Winders);

/// <summary>
/// Straight parts joined by winders: one run in Revit, drawn line by line. Risers go from the bottom up, each from the left
/// edge to the right one. In a corner they meet in its inner point.
/// </summary>
sealed record Winding(double Width, double Tread, List<Part> Parts)
{
    public List<(XYZ Left, XYZ Right)> Risers { get; } = [];
    /// <summary>The corners of every tread.</summary>
    public List<List<XYZ>> Treads { get; } = [];
    readonly List<XYZ> left = [], right = [], path = [];

    public static Winding Of(Way way, double width, double tread, List<Part> parts)
    {
        var (made, half) = (new Winding(width, tread, parts), width / 2);
        void Edges(XYZ l, XYZ r) { made.left.Add(l); made.right.Add(r); }
        void Next(XYZ l, XYZ r, params XYZ[] corner)
        {
            // An outer corner lies between the ends of two risers.
            var (before, onLeft) = (made.Risers[^1], corner.Length > 0 && Plan.Near(r, made.Risers[^1].Right));
            made.Treads.Add(Plan.Turns([before.Left, before.Right, .. onLeft ? [] : corner, r, l, .. onLeft ? corner : []]));
            made.Risers.Add((l, r));
        }
        made.Risers.Add((way.Off(0, half), way.Off(0, -half)));
        Edges(way.Off(0, half), way.Off(0, -half));
        made.path.Add(way.At);
        foreach (var part in parts)
        {
            if (part.Winders > 0)
            {
                int side = part.Turn == "left" ? 1 : -1;
                XYZ inner = way.Off(0, side * half), outer = way.Off(width, -side * half);
                for (int k = 1; k <= part.Winders; k++)
                {
                    var (sin, cos) = Math.SinCos(Math.PI / 2 * k / part.Winders);
                    double far = width / Math.Max(sin, cos), was = Math.PI / 2 * (k - 1) / part.Winders;
                    var to = way.Off(sin * far, side * (half - cos * far));
                    // The one that goes round the corner has it as its own.
                    XYZ[] corner = was < Math.PI / 4 - 1e-9 && Math.PI / 2 * k / part.Winders > Math.PI / 4 + 1e-9 ? [outer] : [];
                    if (side > 0) Next(inner, to, corner); else Next(to, inner, corner);
                }
                if (side > 0) Edges(inner, outer); else Edges(outer, inner);
                made.path.Add(way.Off(half, 0));
                way = new(way.Off(half, side * half), way.Left * side);
            }
            for (int k = 1; k < part.Risers; k++) Next(way.Off(k * tread, half), way.Off(k * tread, -half));
            way = way with { At = way.Off((part.Risers - 1) * tread, 0) };
        }
        Edges(way.Off(0, half), way.Off(0, -half));
        made.path.Add(way.At);
        return made;
    }

    /// <param name="up">The bottom of the run over the bottom of the stair, in feet.</param>
    public StairsRun Make(Document doc, ElementId stairs, double up)
    {
        static IEnumerable<Curve> Along(List<XYZ> p) => p.Zip(p.Skip(1)).Where(s => !Plan.Near(s.First, s.Second)).Select(s => (Curve)Line.CreateBound(s.First, s.Second));
        return StairsRun.CreateSketchedRun(doc, stairs, up, [.. Along(left), .. Along(right)], Risers.Select(r => (Curve)Line.CreateBound(r.Left, r.Right)).ToList(), [.. Along(path)]);
    }

    /// <summary>What a drawn run is in these words, or null when it is drawn otherwise.</summary>
    public static Winding? Read(StairsRun run, List<Curve> path)
    {
        static XYZ Flat(XYZ p) => new(p.X, p.Y, 0);
        var there = run.GetDependentElements(new ElementCategoryFilter(BuiltInCategory.OST_StairsSketchRiserLines)).Select(run.Document.GetElement).OfType<ModelLine>()
            .Select(l => (A: Flat(l.GeometryCurve.GetEndPoint(0)), B: Flat(l.GeometryCurve.GetEndPoint(1)))).ToList();
        if (path.Count < 2 || path.Any(c => c is not Line) || there.Count < 3) return null;
        // The shortest riser is as long as the run is wide. How many of them cross a straight part or meet in a corner is counted.
        double width = there.Min(l => l.A.DistanceTo(l.B)).Mm(), half = width / 2;
        var (parts, treads, way) = (new List<Part>(), new List<double>(), Way.On(path[0], 0));
        for (int i = 0; i < path.Count; i++)
        {
            var (turn, winders) = ("", 0);
            if (i > 0)
            {
                var side = Way.On(path[i], 0).Along.DotProduct(way.Left);
                if (Math.Abs(side) < 1 - 1e-9) return null;
                var inner = way.Off(0, side * half);
                (turn, winders) = (side > 0 ? "left" : "right", there.Count(l => Plan.Near(l.A, inner) || Plan.Near(l.B, inner)) - 1);
                way = new(way.Off(half, side * half), way.Left * side);
            }
            // The path turns in the middle of a corner, half a width past the straight part.
            double length = path[i].Length.Mm() - (i > 0 ? half : 0) - (i < path.Count - 1 ? half : 0);
            var across = there.Where(l => Math.Abs((l.B - l.A).DotProduct(way.Along)).Mm() <= Sheet.LengthTolerance).Select(l => way.To((l.A + l.B) / 2))
                .Where(m => Math.Abs(m.Left) <= half && m.Ahead >= -1 && m.Ahead <= length + 1).Select(m => m.Ahead).Order().ToList();
            treads.AddRange(across.Zip(across.Skip(1), (a, b) => b - a));
            parts.Add(new(across.Count, turn, winders));
            way = way with { At = way.Off(length, 0) };
        }
        if (treads.Count == 0 || parts.Any(p => p.Risers < 1) || parts.Skip(1).Any(p => p.Winders < 1)) return null;
        var told = Of(Way.On(path[0], 0), Wire.Tidy(width), Wire.Tidy(treads[0]), parts);
        return told.Risers.Count == there.Count && told.Risers.All(r => there.Any(l => Plan.Near(l.A, r.Left) && Plan.Near(l.B, r.Right) || Plan.Near(l.A, r.Right) && Plan.Near(l.B, r.Left))) ? told : null;
    }

    /// <summary>How far a place on the plan is past a riser and along it from its left end, in feet.</summary>
    static (double Past, double Along) To((XYZ Left, XYZ Right) riser, XYZ p)
    {
        var (across, there) = ((riser.Right - riser.Left).Normalize(), new XYZ(p.X, p.Y, 0) - riser.Left);
        return (there.DotProduct(XYZ.BasisZ.CrossProduct(across)), there.DotProduct(across));
    }

    /// <summary>What part of a tread between two risers lies behind a place on it. In the inner corner, where all of them meet, the whole one.</summary>
    public static double Share((XYZ Left, XYZ Right) from, (XYZ Left, XYZ Right) to, XYZ p) => To(from, p).Past is var past && past - To(to, p).Past is var whole && whole > 1e-9 ? Math.Clamp(past / whole, 0, 1) : 1;

    /// <summary>How many treads lie behind a place on the plan, with a fraction. Nothing when it is farther beside the run than this, in mm.</summary>
    public IEnumerable<double> Behind(XYZ p, double outside)
    {
        bool Beside((XYZ Left, XYZ Right) riser) => To(riser, p).Along is var along && along >= -outside.Ft() && along <= riser.Left.DistanceTo(riser.Right) + outside.Ft();
        for (int k = 0; k < Treads.Count; k++)
            if (To(Risers[k], p).Past >= 0 && To(Risers[k + 1], p).Past < 0 && Beside(Risers[k]) && Beside(Risers[k + 1])) yield return k + Share(Risers[k], Risers[k + 1], p);
    }
}
