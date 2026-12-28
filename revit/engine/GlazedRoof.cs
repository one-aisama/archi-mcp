using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A flat piece of a roof: the way it looks, upwards, and the edges on it.</summary>
record Pitch(XYZ Normal, List<(XYZ A, XYZ B)> Edges)
{
    public static Pitch Of(PlanarFace face) => new(face.FaceNormal, face.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).Select(e => (e.Evaluate(0), e.Evaluate(1))).ToList());
    /// <summary>The height of its lowest point.</summary>
    public double Low => Edges.Min(e => Math.Min(e.A.Z, e.B.Z));
}

/// <summary>
/// A roof of glass as it stands in the model: a grid on each slope. Revit does not give its body, so its shape is told by
/// the cells. A roof with slopes has one more grid, with one panel and no place at all, that Revit does not let go.
/// </summary>
sealed class GlazedRoof
{
    sealed record Glass(XYZ Normal, List<(XYZ A, XYZ B)> Edges, List<Curve> Verticals, List<Curve> Horizontals) : Pitch(Normal, Edges);
    readonly List<Glass> slopes = [];
    public IReadOnlyList<Pitch> Slopes => slopes;
    public readonly List<List<XYZ>> Outline;
    /// <summary>There is a grid without a place.</summary>
    public readonly bool HasSpare;

    public static bool Is(RoofType type) => type.GetCompoundStructure() is null;

    public GlazedRoof(FootPrintRoof roof)
    {
        double area = 0;
        foreach (var grid in Grids(roof))
            using (grid)
            {
                var cells = new List<List<XYZ>>();
                foreach (var cell in grid.GetCurtainCells()) using (cell) cells.AddRange(CurtainShape.Outlines(cell));
                if (cells.Count == 0) { HasSpare = true; continue; }
                List<Curve> Lines(ICollection<ElementId> ids) => ids.Select(roof.Document.GetElement).Cast<CurtainGridLine>().Select(l => l.FullCurve).ToList();
                var edges = cells.SelectMany(c => c.Select((p, i) => (p, c[(i + 1) % c.Count]))).ToList();
                slopes.Add(new(Up(cells.MaxBy(Plan.Area)!), edges, Lines(grid.GetVGridLineIds()), Lines(grid.GetUGridLineIds())));
                area += cells.Sum(Plan.Area);
            }
        using var sketch = roof.GetProfiles();
        Outline = sketch.Cast<ModelCurveArray>().Select(l => Plan.Corners(Plan.Chains(l.Cast<ModelCurve>().Select(c => c.GeometryCurve))[0])).OrderByDescending(Plan.Area).ToList();
        // The sketch only says what was drawn. The glass has to lie all over it.
        if (Math.Abs(area - Plan.Area(Outline[0])) > 1e-4 * area || Outline[0].Any(p => !slopes.Any(s => s.Edges.Any(e => Plan.Near(e.A, p))))) throw No("its glass does not cover the contour");
    }

    /// <summary>One by one, each has to be let go by whoever asks. None of a roof of layers.</summary>
    public static IEnumerable<CurtainGrid> Grids(Element roof)
    {
        using var grids = roof is FootPrintRoof drawn ? drawn.CurtainGrids : (roof as ExtrusionRoof)?.CurtainGrids;
        if (grids is not null) foreach (CurtainGrid grid in grids) yield return grid;
    }

    static Refusal No(string why) => new("not_supported", $"The glass roof cannot be read: {why}");

    /// <summary>The way a flat polygon looks upwards.</summary>
    static XYZ Up(List<XYZ> p)
    {
        var all = Enumerable.Range(1, p.Count - 2).Select(i => (p[i] - p[0]).CrossProduct(p[i + 1] - p[0])).Aggregate((a, b) => a + b).Normalize();
        return all.Z < 0 ? -all : all;
    }

    /// <summary>
    /// Where the columns and the rows of a slope begin, and where the last ones end: to the right from its lower left
    /// corner, looking up the slope, and up along it. Of a flat roof the same along the axes of the project, as Revit lays
    /// its lines. Null where they go askew.
    /// </summary>
    public (JsonArray? Columns, JsonArray? Rows) Grid(Pitch slope)
    {
        var glass = (Glass)slope;
        var up = glass.Normal.Z > 1 - 1e-9 ? XYZ.BasisY : (XYZ.BasisZ - glass.Normal * glass.Normal.Z).Normalize();
        var right = up.CrossProduct(glass.Normal);
        var all = glass.Edges.Select(e => e.A).ToList();
        JsonArray? Borders(List<Curve> lines, XYZ way, double zero)
        {
            double At(XYZ p) => (p.DotProduct(way) - zero).Mm();
            return lines.Any(l => Math.Abs(At(l.GetEndPoint(0)) - At(l.GetEndPoint(1))) > Sheet.LengthTolerance) ? null
                : new(lines.Select(l => At(l.GetEndPoint(0))).Append(all.Min(At)).Append(all.Max(At)).Order().Select(x => (JsonNode)x).ToArray());
        }
        return (Borders(glass.Verticals, right, all.Where(p => (p.Z - glass.Low).Mm() <= Sheet.LengthTolerance).Min(p => p.DotProduct(right))), Borders(glass.Horizontals, up, all.Min(p => p.DotProduct(up))));
    }
}
