using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A floor, a roof or a ceiling as it stands in the model: flat, tilted as a whole, or bent to drains by points and folds.
/// Revit falls when its shape editor, or anything that the editor gives, is left to the garbage collector and the file
/// is closed meanwhile. So none of them leaves this class, and each is let go at once.
/// </summary>
sealed class Slab
{
    /// <summary>What bends the upper side: the same for a floor and for a flat roof.</summary>
    public static readonly Field[] Bends =
    [
        new("points", Kind.List, "Floor drains, roof drains, ridges, raised corners: points where the top is higher or lower than level. Between them the top runs in planes. A new list replaces the old one, an empty one removes the slopes")
        {
            Optional = true,
            Item = [new("at_mm", Kind.Point, "Place [x, y], mm: a slab corner, a point on the edge or inside"), Field.Mm("height_mm", "How much higher the top is here than level, minus means lower")],
        },
        new("folds", Kind.List, "Fold lines between slab corners and points from points. Not named: Revit lays out the folds itself")
        {
            Optional = true,
            Item = [new("from_mm", Kind.Point, "Start [x, y], mm"), new("to_mm", Kind.Point, "End [x, y], mm")],
        },
    ];

    public readonly IReadOnlyList<PlanarFace> Upper, Lower;
    readonly List<(XYZ At, bool Corner)> points = [];
    readonly List<XYZ[]> folds = [];
    /// <summary>Its shape is edited, even if every point still lies where it would lie by itself.</summary>
    public bool Bent => points.Count > 0;
    /// <summary>It slopes as a whole.</summary>
    public bool Tilted => !Bent && Math.Abs(Upper[0].FaceNormal.Z) < 1 - 1e-9;

    /// <param name="named">With references to its edges.</param>
    public Slab(HostObject host, bool named = false)
    {
        Learn(host);
        var faces = Plan.Faces(host, named).ToList();
        (Upper, Lower) = (Side(host, faces, 1), Side(host, faces, -1));
    }

    void Learn(HostObject host)
    {
        if (host is Ceiling) return;
        using var editor = Editor(host);
        if (!editor.IsEnabled) return;
        using var vertices = editor.SlabShapeVertices;
        foreach (SlabShapeVertex v in vertices) using (v) points.Add((v.Position, v.VertexType == SlabShapeVertexType.Corner));
        using var creases = editor.SlabShapeCreases;
        foreach (SlabShapeCrease c in creases)
            using (c)
            {
                if (c.CreaseType != SlabShapeCreaseType.UserDrawn) continue;
                using var ends = c.EndPoints;
                var fold = new List<XYZ>();
                foreach (SlabShapeVertex v in ends) using (v) fold.Add(v.Position);
                folds.Add(fold.ToArray());
            }
    }

    static SlabShapeEditor Editor(HostObject host) => host is Floor floor ? floor.GetSlabShapeEditor() : ((RoofBase)host).GetSlabShapeEditor();

    /// <summary>The faces looking up (1) or down (-1): a slab with slopes has many of them.</summary>
    List<PlanarFace> Side(HostObject host, List<Face> faces, int up)
    {
        // A ceiling without layers is one face, and that is both of its sides.
        if (host is not Ceiling || faces.Count > 1) faces = faces.Where(f => f.ComputeNormal((f.GetBoundingBox().Min + f.GetBoundingBox().Max) / 2).Z * up > 1e-6).ToList();
        var flat = faces.OfType<PlanarFace>().ToList();
        if (flat.Count == 0 || flat.Count < faces.Count) throw new Refusal("not_supported", $"'{host.Name}' is not made of flat faces");
        if (Bent || host is RoofBase) return flat;
        // An opening is cut across a tilted floor, so half of its sides look up as well.
        var main = flat.MaxBy(f => f.Area)!;
        flat = flat.Where(f => Math.Abs(f.FaceNormal.DotProduct(main.FaceNormal)) > 1e-6).ToList();
        // A beam under a slab may cut a groove in it, and the bottom of that is no side of the slab.
        return Joints.Under(host) ? flat.Where(f => Math.Abs((f.Origin - main.Origin).DotProduct(main.FaceNormal)).Mm() <= Sheet.LengthTolerance).ToList() : flat;
    }

    public static IEnumerable<XYZ> Corners(IEnumerable<PlanarFace> side) => Edges(side).SelectMany(e => new[] { e.A, e.B }).DistinctBy(p => (Math.Round(p.X, 6), Math.Round(p.Y, 6), Math.Round(p.Z, 6)));

    /// <summary>All the edges of the faces, those between two of them from both sides.</summary>
    public static IEnumerable<(PlanarFace Face, Edge Edge, XYZ A, XYZ B)> Edges(IEnumerable<PlanarFace> side) =>
        side.SelectMany(f => f.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).Select(e => (f, e, e.Evaluate(0), e.Evaluate(1))));

    /// <summary>How high the plane of the face goes over a place, feet.</summary>
    public static double Height(PlanarFace face, XYZ at) => face.FaceNormal is var n ? face.Origin.Z - ((at.X - face.Origin.X) * n.X + (at.Y - face.Origin.Y) * n.Y) / n.Z : 0;

    /// <summary>Where an opening comes out on a side of the slab: it is cut across a tilted slab, not straight down.</summary>
    public Figure Through(Opening opening, IReadOnlyList<PlanarFace> side) =>
        Cut.Shape(opening, p => Bent ? p : p + side[0].FaceNormal * (side[0].Origin - p).DotProduct(side[0].FaceNormal)) ?? throw Plan.Curved();

    /// <summary>The least and the greatest slope of the upper side, percent. Null for a flat one.</summary>
    public JsonArray? Percent()
    {
        var all = Upper.Select(f => Wire.Tidy(100 * Math.Sqrt(f.FaceNormal.X * f.FaceNormal.X + f.FaceNormal.Y * f.FaceNormal.Y) / f.FaceNormal.Z)).ToList();
        return all.Max() == 0 ? null : new JsonArray(all.Min(), all.Max());
    }

    /// <summary>
    /// The points and the folds in the words of the commands: those that were asked for in their order, then the others.
    /// The heights over the flat side are those of the real corners; under an opening there is no corner, only Revit's own number.
    /// </summary>
    public void Tell(JsonObject into, double flat, JsonObject? asked)
    {
        var (corners, places, lines) = (Corners(Upper).ToList(), Places(asked, "points", "at_mm"), Places(asked, "folds", "from_mm", "to_mm"));
        var bends = points.Select(p => (p.At, Place: Place(places, p.At), p.Corner, Height: Wire.Tidy(((corners.FirstOrDefault(c => Plan.Near(c, p.At)) ?? p.At).Z - flat).Mm())))
            .Where(p => !p.Corner || p.Place < places.Count || Math.Abs(p.Height) > Sheet.LengthTolerance).OrderBy(p => p.Place).ThenBy(p => p.At.X).ThenBy(p => p.At.Y)
            .Select(p => (JsonNode)new JsonObject { ["at_mm"] = Plan.Point(p.At), ["height_mm"] = p.Height }).ToArray();
        var drawn = folds.Select(f => (Ends: f, Place: Place(lines, f))).OrderBy(f => f.Place).ThenBy(f => f.Ends[0].X).ThenBy(f => f.Ends[0].Y)
            .Select(f => f.Place < lines.Count && !Plan.Near(lines[f.Place][0], f.Ends[0]) ? f.Ends.Reverse().ToArray() : f.Ends)
            .Select(f => (JsonNode)new JsonObject { ["from_mm"] = Plan.Point(f[0]), ["to_mm"] = Plan.Point(f[1]) }).ToArray();
        into["points"] = bends.Length > 0 ? new JsonArray(bends) : null;
        into["folds"] = drawn.Length > 0 ? new JsonArray(drawn) : null;
        into["slope_percent"] = Percent();
    }

    static List<XYZ[]> Places(JsonObject? asked, string list, params string[] ends) =>
        (asked?[list]?.AsArray() ?? []).Select(o => Plan.Points(new JsonArray(ends.Select(end => o![end]!.DeepClone()).ToArray()))).ToList();
    /// <summary>The number of these ends among the asked ones; what was not asked for comes after them.</summary>
    static int Place(List<XYZ[]> asked, params XYZ[] ends) => asked.FindIndex(q => Plan.Same(q, ends)) is var i && i < 0 ? asked.Count : i;

    /// <summary>
    /// How thick the slab really is, mm, where that differs most from its type. A layer that takes up the slope is as
    /// thick as the type says only where the upper side is not moved, and the lower side stays flat.
    /// </summary>
    public double ThicknessMm(CompoundStructure type, double flat)
    {
        if (!Bent) return (Upper[0].Origin - Lower[0].Origin).DotProduct(Upper[0].FaceNormal).Mm();
        var under = Corners(Lower).ToList();
        var all = type.VariableLayerIndex >= 0 ? under.Select(p => flat - p.Z)
            : Corners(Upper).Select(p => (At: p, Below: under.FirstOrDefault(q => Plan.Near(p, q)))).Where(p => p.Below is not null).Select(p => p.At.Z - p.Below!.Z);
        return all.DefaultIfEmpty(0).MaxBy(t => Math.Abs(t - type.GetWidth())).Mm();
    }

    /// <summary>Gives the upper side the asked points and folds instead of those it has.</summary>
    public static void Bend(Work work, HostObject host, Args a)
    {
        var (points, folds) = (a.List("points"), a.List("folds"));
        if (points.Length + folds.Length > 0 && a.List("holes").Append(a).FirstOrDefault(o => o.Rows("contour_mm").Any(c => c.Length > 2 && c[2] != 0)) is { } round)
            throw new Refusal("not_supported", "Archi does not bend a slab with arcs in its contour by points and folds", round.Where("contour_mm"));
        var outline = a.Corners("contour_mm");
        var holes = a.List("holes").Select(h => h.Corners("contour_mm")).ToList();
        var corners = outline.Concat(holes.SelectMany(h => h)).ToList();
        var places = points.Select(p => Plan.At(p.Point("at_mm"))).ToList();
        for (int i = 0; i < places.Count; i++)
        {
            if (!Plan.Covers(outline, holes, places[i])) throw new Refusal("bad_args", $"Point {Plan.Point(places[i]).ToJsonString()} lies outside the contour or in a hole", points[i].Where("at_mm"));
            if (places.FindIndex(p => Plan.Near(p, places[i])) is var same && same < i) throw new Refusal("bad_args", $"A point at this place is already named: points[{same}]", points[i].Where("at_mm"));
        }
        var lines = folds.Select(f => (From: Plan.At(f.Point("from_mm")), To: Plan.At(f.Point("to_mm")))).ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            var (from, to) = lines[i];
            foreach (var (end, name) in new[] { (from, "from_mm"), (to, "to_mm") })
                if (!corners.Concat(places).Any(p => Plan.Near(p, end))) throw new Refusal("bad_args", $"At {Plan.Point(end).ToJsonString()} there is neither a slab corner nor a point from points, and a fold line runs only between them. Add a point there", folds[i].Where(name));
            if (Plan.Near(from, to)) throw new Refusal("bad_args", "The start and end of the fold line coincide", folds[i].Where("to_mm"));
            var middle = (from + to) / 2;
            var edges = holes.Append(outline).SelectMany(h => h.Select((p, j) => (A: p, B: h[(j + 1) % h.Length]))).ToList();
            if (edges.Any(e => Plan.On(from, e.A, e.B) && Plan.On(middle, e.A, e.B)))
                throw new Refusal("bad_args", "The fold line runs along the slab edge: the top there already breaks only at points. Remove it", folds[i].At);
            if (edges.Any(e => !Plan.On(from, e.A, e.B) && !Plan.On(to, e.A, e.B) && Plan.Cross(from, to, e.A, e.B)) || !Plan.Covers(outline, holes, middle))
                throw new Refusal("bad_args", "The fold line goes beyond the contour or passes over a hole. Run it to the edge or to a corner of the hole", folds[i].At);
            if (corners.Concat(places).Where(p => !Plan.Near(p, from) && !Plan.Near(p, to)).FirstOrDefault(p => Plan.On(p, from, to)) is { } between)
                throw new Refusal("bad_args", $"Another point {Plan.Point(between).ToJsonString()} lies on the fold line: name two segments, up to it and after it", folds[i].At);
            if (lines.Take(i).Any(o => Plan.Cross(from, to, o.From, o.To))) throw new Refusal("bad_args", "The fold lines intersect. Put a point at the intersection and run the segments to it", folds[i].At);
        }

        work.Doc.Regenerate();
        using (var editor = Editor(host))
        {
            if (editor.IsEnabled) editor.ResetSlabShape();
            if (points.Length + folds.Length == 0) return;
            editor.Enable();
        }
        // Only now the editor knows the corners.
        work.Doc.Regenerate();
        using (var editor = Editor(host))
        {
            // Revit takes no point far under a slab with a layer that takes up the slope, so all are given at its flat upper side.
            double flat;
            using (var all = editor.SlabShapeVertices) using (var any = all.get_Item(0)) flat = any.Position.Z;
            for (int i = 0; i < points.Length; i++)
            {
                double height = points[i].Number("height_mm").Ft();
                if (corners.Any(c => Plan.Near(c, places[i]))) With(editor, [places[i]], v => editor.ModifySubElement(v[0], height));
                else
                {
                    // Whether its height counts from zero or from the slab depends on what was done before, so it is set apart.
                    using var made = editor.AddPoint(new(places[i].X, places[i].Y, flat));
                    editor.ModifySubElement(made, height);
                }
            }
            foreach (var (from, to) in lines)
                With(editor, [from, to], v => { foreach (var crease in editor.AddSplitLine(v[0], v[1]) ?? []) crease.Dispose(); });
        }
        work.Doc.Regenerate();
        if (new Slab(host).Percent() is { } percent) work.Say($"Slope of the top faces: from {percent[0]} to {percent[1]} %");
    }

    /// <summary>Does something with the vertices at the places.</summary>
    static void With(SlabShapeEditor editor, XYZ[] places, Action<SlabShapeVertex[]> act)
    {
        using var list = editor.SlabShapeVertices;
        var all = list.Cast<SlabShapeVertex>().ToList();
        try { act(places.Select(p => all.First(v => Plan.Near(v.Position, p))).ToArray()); }
        finally { foreach (var v in all) v.Dispose(); }
    }
}
