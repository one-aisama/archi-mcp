using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using static Autodesk.Revit.DB.BuiltInCategory;

namespace Archi.Revit.Engine;

/// <summary>How far a view is filled towards each of its sides: by the building itself, and by the rows of dimensions and marks around it.</summary>
sealed class Filled(Work work, View view)
{
    static readonly BuiltInCategory[] House =
    [
        OST_Walls, OST_StackedWalls, OST_Floors, OST_Roofs, OST_Ceilings, OST_Columns, OST_StructuralColumns, OST_StructuralFraming, OST_StructuralFoundation, OST_StructuralTruss, OST_Stairs, OST_StairsRailing,
        OST_Ramps, OST_Doors, OST_Windows, OST_CurtaSystem, OST_CurtainWallPanels, OST_CurtainWallMullions, OST_EdgeSlab, OST_RoofSoffit, OST_Fascia, OST_Gutter, OST_Cornices, OST_Parts, OST_GenericModel,
    ];
    /// <summary>The ground goes far to the sides, but under a facade and a section it is drawn below the house.</summary>
    static readonly BuiltInCategory[] Ground = [OST_Toposolid, OST_Topography, OST_BuildingPad];

    readonly FacadeSight sight = new(view);
    readonly Dictionary<string, (double To, string What)?> built = [];
    readonly Dictionary<string, double?> rows = [];

    /// <summary>How far to this side something is built, up to the crop of the view, and what ends there. Null when the view shows nothing that is built.</summary>
    public (double To, string What)? Built(string side)
    {
        if (built.TryGetValue(side, out var known)) return known;
        var way = ViewSide.Way(view, side);
        // One's own first: of a linked file only the box around all of it is known.
        var found = Farthest(Seen(side == "bottom" && view is ViewSection ? House.Concat(Ground) : House), way, e => sight.Reach(e, way).To)
            ?? Farthest(new FilteredElementCollector(view.Document, view.Id).OfClass(typeof(RevitLinkInstance)), way, e => Most(e.get_BoundingBox(null), way));
        return built[side] = found is { } last ? (Math.Min(last.To, Crop(way)), work.Words(last.What)) : null;
    }

    IEnumerable<Element> Seen(IEnumerable<BuiltInCategory> sorts) => new FilteredElementCollector(view.Document, view.Id).WherePasses(new ElementMulticategoryFilter(sorts.ToList())).WhereElementIsNotElementType();

    /// <summary>The exact measure takes long, so it is asked only of those whose box goes farther than what is found already.</summary>
    static (double To, Element What)? Farthest(IEnumerable<Element> among, XYZ way, Func<Element, double> exact)
    {
        (double To, Element What)? best = null;
        foreach (var (e, most) in among.Where(e => e.get_BoundingBox(null) is not null).Select(e => (e, Most(e.get_BoundingBox(null), way))).OrderByDescending(x => x.Item2).ToList())
        {
            if (best is { } enough && most <= enough.To) break;
            if (exact(e) is var to && !(to <= best?.To)) best = (to, e);
        }
        return best;
    }

    static double Most(BoundingBoxXYZ box, XYZ way) => (from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select new XYZ(x, y, z).DotProduct(way)).Max();

    double Crop(XYZ way)
    {
        if (!view.CropBoxActive) return double.PositiveInfinity;
        using var shape = view.GetCropRegionShapeManager();
        return shape.GetCropShape().SelectMany(l => l).SelectMany(c => c.Tessellate()).Max(p => p.DotProduct(way));
    }

    /// <summary>How far to this side notes are drawn, or null when nothing cuts them.</summary>
    public double? Notes(string side)
    {
        if (!view.CropBoxActive || view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() != 1) return null;
        using var shape = view.GetCropRegionShapeManager();
        var beyond = side switch { "bottom" => shape.BottomAnnotationCropOffset, "top" => shape.TopAnnotationCropOffset, "left" => shape.LeftAnnotationCropOffset, _ => shape.RightAnnotationCropOffset };
        return Crop(ViewSide.Way(view, side)) + beyond * view.Scale;
    }

    /// <summary>Where the outermost row of dimensions or marks beyond the building ends, or null when there is none on this side.</summary>
    public double? Rows(string side)
    {
        if (rows.TryGetValue(side, out var known)) return known;
        var (way, from, room) = (ViewSide.Way(view, side), Built(side)?.To ?? double.NegativeInfinity, new TextRoom(view));
        double? last = null;
        foreach (var d in new FilteredElementCollector(view.Document, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>().ToList())
            try
            {
                foreach (var to in Ends(d, way, room))
                    if (to > from && !(to <= last)) last = to;
            }
            // One of a sort that does not tell its place is no row.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return rows[side] = last;
    }

    IEnumerable<double> Ends(Dimension d, XYZ way, TextRoom room)
    {
        if (d is SpotDimension) return d.get_BoundingBox(view) is { } box ? [Most(box, way)] : [];
        return d.Curve is Line line && Math.Abs(line.Direction.DotProduct(way)) < 0.01
            ? room.Drawn(d).Select(p => p.Centre.DotProduct(way) + p.Reach(way, view.ViewDirection)).Append(line.Origin.DotProduct(way)) : [];
    }
}
