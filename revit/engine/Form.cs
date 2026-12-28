using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The faces of a form, by which walls, glass, floors and roofs are made. What is made so does not follow the form, so
/// each time it is read it is looked whether it still lies there.
/// </summary>
static class Form
{
    public static readonly Field Field = Field.Ref<Element>("form", "Form: an in-place model or a family of the 'Mass' or 'Generic Models' category", Is) with { Moves = true };
    public static readonly Field At = Field.Numbers("at_mm", 3, "Any point on the wanted face of the form [x, y, z], mm. Points on all faces are shown by a search with return geometry") with { Moves = true };
    /// <summary>Revit puts walls on the faces of masses only.</summary>
    public static readonly Field Mass =
        Field.Ref<Element>("form", "Form: an in-place model or a family of the 'Mass' category. Revit does not place walls by a generic model", e => Is(e) && IsMass(e)) with { Moves = true };
    public static bool Is(Element e) => e is FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_Mass or BuiltInCategory.OST_GenericModel };
    /// <summary>Only to such a form Revit ties what stands on its faces.</summary>
    public static bool IsMass(Element form) => form.Category.BuiltInCategory == BuiltInCategory.OST_Mass;

    /// <summary>Its faces with the names by which Revit ties other things to them.</summary>
    public static List<Face> Faces(Element form) => Plan.Bodies(form, true).SelectMany(b => b.Faces.Cast<Face>()).Where(f => f.Reference is not null).ToList();

    /// <summary>For whoever has to choose: a point on each face, how great it is and where it looks.</summary>
    public static JsonNode? Told(Element e)
    {
        if (!Is(e) || e is FamilyInstance { Symbol.Family.IsInPlace: false, Category.BuiltInCategory: BuiltInCategory.OST_GenericModel }) return null;
        var faces = Faces(e);
        if (faces.Count > 60) return $"{faces.Count} faces, too many to show them all";
        return new JsonArray(faces.Select(f => (Face: f, At: Surfaces.Middle(f))).Select(f =>
        {
            var (row, looks) = (new JsonObject { ["at_mm"] = Facts.Mm(f.At), ["area_m2"] = Surfaces.Square(f.Face.Area) }, Normal(f.Face, f.At));
            row["looks"] = new JsonArray(Wire.Tidy(looks.X), Wire.Tidy(looks.Y), Wire.Tidy(looks.Z));
            if (f.Face is not PlanarFace) row["round"] = true;
            return (JsonNode)row;
        }).ToArray());
    }

    public static XYZ Normal(Face face, XYZ at) => face is PlanarFace flat ? flat.FaceNormal : face.Project(at) is { } there ? face.ComputeNormal(there.UVPoint) : XYZ.Zero;

    /// <summary>The faces that the points of a request lie on, one for each.</summary>
    public static List<Face> Asked(Work work, Element form, IReadOnlyList<Args> points)
    {
        var faces = Faces(form);
        var under = points.Select(p => Surfaces.Under(faces, p.Point3("at_mm"), work.Words(form), p.Where("at_mm"))).ToList();
        for (int i = 0; i < under.Count; i++) if (under.IndexOf(under[i]) < i) throw new Refusal("bad_args", "This point is on the same face as one of the earlier ones", points[i].Where("at_mm"));
        return under.Select(i => faces[i]).ToList();
    }

    /// <summary>What was asked for, to be told in the same way while everything stands as it did.</summary>
    public static void Keep(Work work, Element made, Element form, IEnumerable<Args> points, IEnumerable<Face> faces) => Note.Write(made, new()
    {
        ["form"] = Note.Call(work, form),
        ["faces"] = new JsonArray(points.Zip(faces, (p, f) => (JsonNode)new JsonObject { ["at_mm"] = p.Json["at_mm"]!.DeepClone(), ["print"] = new JsonArray(Print(f).Select(n => (JsonNode)n).ToArray()) }).ToArray()),
    });

    /// <summary>How a face stands: the box around it, mm, and its area, m2. When that differs, the form has been changed.</summary>
    static double[] Print(Face face)
    {
        var points = face.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => e.Tessellate()).ToList();
        return [points.Min(p => p.X).Mm(), points.Min(p => p.Y).Mm(), points.Min(p => p.Z).Mm(), points.Max(p => p.X).Mm(), points.Max(p => p.Y).Mm(), points.Max(p => p.Z).Mm(), Surfaces.Square(face.Area)];
    }
    static bool Same(double[] was, double[] now) => was.Zip(now).Take(6).All(p => Math.Abs(p.First - p.Second) <= Sheet.LengthTolerance) && Math.Abs(was[6] - now[6]) <= 1e-4 * now[6];

    /// <summary>
    /// A thin body with the same flat face on it. There its axes go level and up from its lower corner: the lines of glass that is made by a face alone go by
    /// these, and the faces of a model have them as it was drawn, so on a standing box what is to stand would lie.
    /// </summary>
    public static Solid Upright(PlanarFace face)
    {
        var place = Transform.Identity;
        (place.Origin, place.BasisZ) = (face.Origin, face.FaceNormal);
        place.BasisX = XYZ.BasisZ.CrossProduct(face.FaceNormal) is var level && level.GetLength() > 1e-6 ? level.Normalize() : XYZ.BasisX;
        place.BasisY = place.BasisZ.CrossProduct(place.BasisX);
        var corners = face.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => e.Tessellate()).Select(place.Inverse.OfPoint).ToList();
        place.Origin = place.OfPoint(new(corners.Min(p => p.X), corners.Min(p => p.Y), 0));
        var outline = face.GetEdgesAsCurveLoops().Select(l => CurveLoop.CreateViaTransform(l, place.Inverse)).ToList();
        return SolidUtils.CreateTransformed(GeometryCreationUtilities.CreateExtrusionGeometry(outline, -XYZ.BasisZ, 1), place);
    }

    /// <summary>The corners of a face and where it looks at each of them.</summary>
    public static IEnumerable<(XYZ At, XYZ Looks)> Corners(Face face) => face.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => new[] { 0.0, 1.0 }, (e, end) => (e.Evaluate(end), face.ComputeNormal(e.EvaluateOnFace(end, face))));

    /// <summary>
    /// The form under an element and a point of each of its faces that the element lies on, in the order they were asked for.
    /// No points when a part of the element lies on no face, or not on the whole of it.
    /// </summary>
    /// <param name="parts">What lies on one face each.</param>
    public static (Element? Form, List<XYZ>? At) Under<T>(Work work, Element e, IReadOnlyList<T> parts, Func<T, Face, bool> lies, Func<T, Face, bool> covers)
    {
        var note = Note.Read(e);
        var noted = note?["form"] is { } call ? work.Find(call.GetValue<string>(), typeof(Element), Is) : null;
        var kept = (note?["faces"]?.AsArray() ?? []).Select(f => (At: new XYZ(((double)f!["at_mm"]![0]!).Ft(), ((double)f["at_mm"]![1]!).Ft(), ((double)f["at_mm"]![2]!).Ft()), Print: f["print"]!.AsArray().Select(n => (double)n!).ToArray())).ToList();
        foreach (var form in noted is null ? Near(e) : Near(e).Prepend(noted))
        {
            var (faces, found) = (Faces(form), new List<(int Place, XYZ At)>());
            foreach (var part in parts)
            {
                if (faces.FirstOrDefault(f => lies(part, f)) is not { } face) break;
                int place = kept.FindIndex(k => Same(k.Print, Print(face)) && face.Project(k.At) is { } hit && hit.Distance.Mm() <= 1);
                if (place < 0 && !covers(part, face)) break;
                found.Add(place < 0 ? (int.MaxValue, Surfaces.Middle(face)) : (place, kept[place].At));
            }
            if (found.Count == parts.Count && parts.Count > 0) return (form, found.OrderBy(f => f.Place).Select(f => f.At).ToList());
        }
        return (noted, null);
    }

    /// <summary>The forms that an element touches.</summary>
    static IEnumerable<Element> Near(Element e) => e.get_BoundingBox(null) is not { } box ? [] : new FilteredElementCollector(e.Document)
        .WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_Mass, BuiltInCategory.OST_GenericModel])).OfClass(typeof(FamilyInstance)).WherePasses(new BoundingBoxIntersectsFilter(new(box.Min, box.Max), 1.0.Ft())).ToList();
}
