using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The faces of an element under the names a designer calls them by, and what they are painted with.</summary>
static class Surfaces
{
    public static readonly (string Key, string Title)[] Names =
    [
        ("outside", "wall from the street"), ("inside", "wall from inside"), ("top", "top"), ("bottom", "bottom"), ("sides", "wall ends, slab edges, column sides"),
        ("reveals", "reveals of windows, doors and openings, edges of holes"),
    ];

    /// <summary>The faces of a stacked wall are those of the walls that it is put together of.</summary>
    public static IEnumerable<Element> Bearers(Element e) => e is Wall wall && Stack.Of(wall) is var stack && stack.Whole.Id == wall.Id ? stack.Walls : [e];

    /// <summary>Every face of its bodies. One that is split for two finishes is told by its parts.</summary>
    public static List<(string Name, Face Face)> Of(Element e)
    {
        var doc = e.Document;
        var (faces, sides) = (Plan.Bodies(e, true).SelectMany(b => b.Faces.Cast<Face>()).ToList(), Sides(e));
        string? Side(Face f) => f.Reference is { } r ? sides.GetValueOrDefault(r.ConvertToStableRepresentation(doc)) : null;
        // A face that begins at the line around a hole in one of the sides is the inside of that hole.
        var rims = faces.OfType<PlanarFace>().Where(f => Side(f) is not null).SelectMany(f => f.GetEdgesAsCurveLoops().Where(l => IsHole(l, f.FaceNormal))).SelectMany(l => l).Select(c => c.Evaluate(0.5, true)).ToList();
        bool InHole(Face f) => rims.Count > 0 && f.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).Select(x => x.Evaluate(0.5)).Any(p => rims.Any(r => r.DistanceTo(p) < 1e-6));
        string Rest(Face f)
        {
            var makers = e is HostObject ? e.GetGeneratingElementIds(f).Where(i => i != e.Id).Select(doc.GetElement).ToList() : [];
            // The walls of a groove go with the side it is cut into.
            if (makers.OfType<WallSweep>().Select(WallSweepKind.SideOf).FirstOrDefault(s => s is "outside" or "inside") is { } side) return side;
            if (makers.Any(m => m is Opening or FamilyInstance or Wall { WallType.Kind: WallKind.Curtain }) || InHole(f)) return "reveals";
            // The top of a gable may be steep, and the edge of a tilted slab leans a little.
            double up = Normal(f).Z, steep = e is Wall ? 1e-3 : 0.7;
            return up > steep ? "top" : up < -steep ? "bottom" : "sides";
        }
        return faces.Select(f => (Name: Side(f) ?? Rest(f), Face: f)).SelectMany(f => f.Face.HasRegions ? f.Face.GetRegions().Select(part => (f.Name, part)) : [f]).ToList();
    }

    /// <summary>The big faces of one side. One that is split for two finishes is told as a whole.</summary>
    public static IEnumerable<Face> On(Element e, string side)
    {
        var sides = Sides(e);
        return Plan.Bodies(e, true).SelectMany(b => b.Faces.Cast<Face>()).Where(f => f.Reference is { } r && sides.GetValueOrDefault(r.ConvertToStableRepresentation(e.Document)) == side);
    }

    /// <summary>The big faces that Revit itself knows of: both sides of a wall, the top and the bottom of a slab.</summary>
    static Dictionary<string, string> Sides(Element e)
    {
        var sides = new Dictionary<string, string>();
        void Take(string name, Func<IList<Reference>> faces)
        {
            try { foreach (var r in faces()) sides[r.ConvertToStableRepresentation(e.Document)] = name; }
            // This one has no such sides.
            catch (Autodesk.Revit.Exceptions.ArgumentException) { }
        }
        if (e is Wall or FaceWall)
        {
            Take("outside", () => HostObjectUtils.GetSideFaces((HostObject)e, ShellLayerType.Exterior));
            Take("inside", () => HostObjectUtils.GetSideFaces((HostObject)e, ShellLayerType.Interior));
        }
        else if (e is HostObject slab)
        {
            Take("top", () => HostObjectUtils.GetTopFaces(slab));
            Take("bottom", () => HostObjectUtils.GetBottomFaces(slab));
        }
        return sides;
    }

    /// <summary>The line around a face goes with it to the left, and the line around a hole in it goes the other way.</summary>
    static bool IsHole(CurveLoop loop, XYZ normal)
    {
        var p = loop.SelectMany(c => c.Tessellate().SkipLast(1)).ToList();
        return p.Select((a, i) => (a - p[0]).CrossProduct(p[(i + 1) % p.Count] - p[0]).DotProduct(normal)).Sum() < 0;
    }

    static XYZ Normal(Face f) { using var box = f.GetBoundingBox(); return f.ComputeNormal((box.Min + box.Max) / 2); }

    /// <summary>A point of the face itself, not of a hole in it.</summary>
    public static XYZ Middle(Face f)
    {
        using var box = f.GetBoundingBox();
        var (from, size) = (box.Min, box.Max - box.Min);
        // The middle first, then finer and finer nets over the whole.
        for (int n = 2; n <= 64; n *= 2)
            for (int i = 1; i < n; i++)
                for (int j = 1; j < n; j++)
                    if (new UV(from.U + size.U * i / n, from.V + size.V * j / n) is var at && f.IsInside(at)) return f.Evaluate(at);
        return f.Evaluate((box.Min + box.Max) / 2);
    }

    /// <summary>Which of the faces a point lies on.</summary>
    public static int Under(IReadOnlyList<Face> faces, XYZ point, string words, string at)
    {
        if (faces.Count == 0) throw new Refusal("bad_args", $"'{words}' has no faces", at);
        var near = faces.Select((f, i) => (Place: i, Off: f.Project(point)?.Distance.Mm() ?? double.MaxValue)).Where(f => f.Off <= 1).OrderBy(f => f.Off).ToList();
        if (near.Count == 0)
        {
            var others = faces.Select(Middle).OrderBy(p => p.DistanceTo(point)).Take(3).Select(p => Facts.Mm(p).ToJsonString());
            throw new Refusal("bad_args", $"This point is not on a face of '{words}'. The nearest faces have these points: {string.Join(", ", others)}", at);
        }
        if (near.Count > 1 && near[1].Off - near[0].Off <= Sheet.LengthTolerance) throw new Refusal("ambiguous", "The point is on the edge between two faces: take one farther from the edge", at);
        return near[0].Place;
    }

    /// <summary>What the face is painted with, or no id.</summary>
    public static ElementId Paint(Element e, Face face) => e.Document.IsPainted(e.Id, face) ? e.Document.GetPaintedMaterial(e.Id, face) : ElementId.InvalidElementId;
    public static string? NameOf(Document doc, ElementId paint) => doc.GetElement(paint)?.Name;
    public static double Square(double feet) => Wire.Tidy(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.SquareMeters));

    /// <summary>What is painted, and what of the same faces is not. Null when nothing is.</summary>
    public static JsonNode? Told(Element e)
    {
        var painted = Bearers(e).Where(b => b.GetMaterialIds(true).Count > 0).SelectMany(b => Of(b).Select(f => (f.Name, Paint: Paint(b, f.Face), f.Face.Area))).GroupBy(f => f.Name)
            .Where(g => g.Any(f => f.Paint != ElementId.InvalidElementId)).ToDictionary(g => g.Key);
        return painted.Count == 0 ? null : new JsonArray(Names.Where(n => painted.ContainsKey(n.Key)).SelectMany(n => painted[n.Key].GroupBy(f => f.Paint))
            .Select(g => (JsonNode)new JsonObject { ["faces"] = g.First().Name, ["material"] = NameOf(e.Document, g.Key), ["area_m2"] = Square(g.Sum(f => f.Area)) }).ToArray());
    }
}

/// <summary>The paint of an element that is made anew, face by face.</summary>
sealed class Coat
{
    readonly List<(string Name, XYZ At, ElementId Paint)> faces = [];

    public Coat(Element e)
    {
        if (e.GetMaterialIds(true).Count == 0) return;
        var zones = SplitFaceKind.Covered(e);
        faces = Surfaces.Of(e).Where(f => !zones.Any(z => f.Face.Project(z) is { Distance: < 1e-3 })).Select(f => (f.Name, Surfaces.Middle(f.Face), Surfaces.Paint(e, f.Face))).ToList();
    }

    /// <summary>A face gets the paint that was in its place, or that all the faces of its name had. What has found no face is returned in words.</summary>
    public IEnumerable<string> Put(Element e)
    {
        if (faces.Count == 0) return [];
        var left = faces.Where(f => f.Paint != ElementId.InvalidElementId).Select(f => (f.Name, f.Paint)).ToHashSet();
        foreach (var (name, face) in Surfaces.Of(e))
        {
            var like = faces.Where(f => f.Name == name).ToList();
            var paint = like.Where(f => face.Project(f.At) is { Distance: < 1e-3 }).Select(f => f.Paint).FirstOrDefault() ?? (like.Select(f => f.Paint).Distinct().ToList() is [var one] ? one : ElementId.InvalidElementId);
            if (paint == ElementId.InvalidElementId) continue;
            e.Document.Paint(e.Id, face, paint);
            left.Remove((name, paint));
        }
        return left.Select(f => $"paint '{Surfaces.NameOf(e.Document, f.Paint)}' ({Surfaces.Names.First(n => n.Key == f.Name).Title})");
    }
}
