using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The layer of a wall or a slab that bars lie in. Revit keeps insulation, screed and plaster in the same element and gives covers
/// to the faces of all of it, but it is the concrete that has to be over a bar. Feet.
/// </summary>
/// <param name="Near">How much of the other layers lies over it on the outer side of a wall or on top of a slab; Far is the same on the other side.</param>
/// <param name="Share">Its part of the whole depth.</param>
sealed record CoreLayer(double Near, double Far, double Share)
{
    /// <summary>Null when all of the element is one piece, or when nobody can tell which of its layers is the one.</summary>
    /// <param name="odd">What is not clear about them.</param>
    public static CoreLayer? Of(Element e, out string? odd)
    {
        odd = null;
        using var structure = (e.Document.GetElement(e.GetTypeId()) as HostObjAttributes)?.GetCompoundStructure();
        if (structure is null || structure.LayerCount < 2) return null;
        if (!structure.IsVerticallyHomogeneous())
        {
            odd = "its layers do not run the full height, and there is no telling where the concrete is in it";
            return null;
        }
        var main = structure.StructuralMaterialIndex;
        var layers = structure.GetLayers().Select((l, i) => (l.Width, Bears: l.Function == MaterialFunctionAssignment.Structure, Main: i == main)).Where(l => l.Width > 0).ToList();
        if (!layers.Any(l => l.Bears)) layers = layers.Select(l => (l.Width, l.Main, l.Main)).ToList();
        var (from, to) = (layers.FindIndex(l => l.Bears), layers.FindLastIndex(l => l.Bears));
        if (from < 0 || layers.Skip(from).Take(to - from).Any(l => !l.Bears))
        {
            odd = from < 0 ? "none of its layers is named structural, and there is no telling which of them is the concrete" : "there are several structural layers with other layers between them";
            return null;
        }
        double Width(int first, int count) => layers.Skip(first).Take(count).Sum(l => l.Width);
        return new(Width(0, from), Width(to + 1, layers.Count), Width(from, to - from + 1) / Width(0, layers.Count));
    }

    public static CoreLayer? Of(Element e) => Of(e, out _);

    /// <summary>What of the other layers lies under a face of the element, by the name of that face.</summary>
    public double Under(Element e, string face) => face == (e is Wall ? "outside" : "top") ? Near : face == (e is Wall ? "inside" : "bottom") ? Far : 0;

    /// <summary>Its own part of the bodies of the element. One with sides that are not flat, or that Revit cannot cut, stays whole.</summary>
    public List<Solid> Of(Element e, IEnumerable<Solid> bodies)
    {
        var host = (HostObject)e;
        var (near, far) = e is Wall ? (HostObjectUtils.GetSideFaces(host, ShellLayerType.Exterior), HostObjectUtils.GetSideFaces(host, ShellLayerType.Interior))
            : (HostObjectUtils.GetTopFaces(host), HostObjectUtils.GetBottomFaces(host));
        (XYZ At, XYZ Way)? Side(IList<Reference> faces)
        {
            var all = faces.Select(e.GetGeometryObjectFromReference).ToList();
            if (all.Count == 0 || all.Any(f => f is not PlanarFace)) return null;
            var (at, way) = (((PlanarFace)all[0]).Origin, ((PlanarFace)all[0]).FaceNormal);
            return all.Cast<PlanarFace>().All(f => f.FaceNormal.IsAlmostEqualTo(way) && Math.Abs((f.Origin - at).DotProduct(way)) < 1e-4) ? (at, way) : null;
        }
        static Solid? Half(Solid? body, XYZ at, XYZ way)
        {
            try { return body is null ? null : BooleanOperationsUtils.CutWithHalfSpace(body, Plane.CreateByNormalAndOrigin(way, at)); }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return body; }
        }
        if (Side(near) is not { } outer || Side(far) is not { } inner) return bodies.ToList();
        return bodies.Select(b => Near > 0 ? Half(b, outer.At - outer.Way * Near, -outer.Way) : b).Select(b => Far > 0 ? Half(b, inner.At - inner.Way * Far, -inner.Way) : b)
            .OfType<Solid>().Where(b => b.Volume > 0).ToList();
    }
}
