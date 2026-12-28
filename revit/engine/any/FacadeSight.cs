using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// What a facade or a section really shows. Revit lists everything in front of the viewer, also what stands behind a wall, so a
/// point counts as seen only when nothing solid is between it and the plane of the view. A door and a window hide all that is behind them,
/// whatever their family is drawn of: nobody dimensions a facade through the glass of another.
/// </summary>
sealed class FacadeSight(View view)
{
    readonly Document doc = view.Document;
    readonly List<ElementId> bodies = new FilteredElementCollector(view.Document, view.Id).WhereElementIsNotElementType()
        // The space of a room is a solid too.
        .Where(e => e is not (RevitLinkInstance or SpatialElement) && e.Category?.CategoryType == CategoryType.Model).Select(e => e.Id).ToList();
    readonly Dictionary<ElementId, List<Solid>> shapes = [];
    readonly Dictionary<ElementId, List<XYZ>> corners = [];

    /// <summary>The solids of an element as fine as the view draws them.</summary>
    public List<Solid> Of(Element e)
    {
        if (shapes.TryGetValue(e.Id, out var known)) return known;
        static IEnumerable<Solid> Walk(GeometryElement? g) => g is null ? [] : g.SelectMany(x => x switch { Solid s => [s], GeometryInstance i => Walk(i.GetInstanceGeometry()), _ => Enumerable.Empty<Solid>() });
        var level = view.DetailLevel == ViewDetailLevel.Undefined ? ViewDetailLevel.Medium : view.DetailLevel;
        return shapes[e.Id] = Walk(e.get_Geometry(new Options { DetailLevel = level })).Where(s => s.Faces.Size > 0 && s.Volume > 1e-9).ToList();
    }

    /// <summary>From where to where an element goes along a direction, feet.</summary>
    public (double From, double To) Reach(Element e, XYZ way)
    {
        if (!corners.TryGetValue(e.Id, out var points))
        {
            points = e is Opening o ? o.BoundaryRect.ToList() : Of(e).SelectMany(s => s.Edges.Cast<Edge>()).SelectMany(x => x.Tessellate()).ToList();
            // A curtain wall and a family drawn of lines have no body of their own.
            if (points.Count == 0 && e.get_BoundingBox(null) is { } b) points = (from x in new[] { b.Min.X, b.Max.X } from y in new[] { b.Min.Y, b.Max.Y } from z in new[] { b.Min.Z, b.Max.Z } select new XYZ(x, y, z)).ToList();
            corners[e.Id] = points;
        }
        return points.Count == 0 ? (0, 0) : (points.Min(p => p.DotProduct(way)), points.Max(p => p.DotProduct(way)));
    }

    /// <param name="own">What does not hide the point: the thing itself and what it is set into.</param>
    public bool Sees(XYZ point, params ElementId[] own)
    {
        var way = view.ViewDirection;
        var reach = (view.Origin - point).DotProduct(way);
        // Behind the viewer nothing is shown.
        if (reach < 0) return false;
        if (reach < 1.0.Ft() || bodies.Count == 0) return true;
        var to = point + way * reach;
        using var ray = Line.CreateBound(point, to);
        using var around = new BoundingBoxIntersectsFilter(new Outline(
            new XYZ(Math.Min(point.X, to.X) - 0.01, Math.Min(point.Y, to.Y) - 0.01, Math.Min(point.Z, to.Z) - 0.01),
            new XYZ(Math.Max(point.X, to.X) + 0.01, Math.Max(point.Y, to.Y) + 0.01, Math.Max(point.Z, to.Z) + 0.01)));
        // Walls and slabs first: they hide the most and are the quickest to ask.
        return !new FilteredElementCollector(doc, bodies).WherePasses(around).Where(e => !own.Contains(e.Id)).OrderByDescending(e => e is HostObject).Any(e => IsLeaf(e) ? Covers(e) : Of(e).Any(Hides));

        static bool IsLeaf(Element e) => e is FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows };

        // Its whole rectangle as the viewer sees it, when it stands between him and the point.
        bool Covers(Element leaf)
        {
            bool Within(XYZ axis, double from, double to) => Reach(leaf, axis) is var r && r.From <= to && from <= r.To;
            double x = point.DotProduct(view.RightDirection), y = point.DotProduct(view.UpDirection), z = point.DotProduct(way);
            return Within(view.RightDirection, x, x) && Within(view.UpDirection, y, y) && Within(way, z, z + reach);
        }

        bool Hides(Solid solid)
        {
            using var options = new SolidCurveIntersectionOptions();
            try { return solid.IntersectWithCurve(ray, options).SegmentCount > 0; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
        }
    }
}
