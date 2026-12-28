using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A family set by points, laid piece after piece along a line or over the cells of a surface.</summary>
sealed class AdaptiveArray : EditCommand
{
    /// <summary>Setting more of them takes longer than a request may.</summary>
    const int Most = 400;

    public override string Name => "array.adaptive";
    public override string Group => "families";
    public override string Title => "Lay out an adaptive family along a line or over the cells of a surface: the family points go to the division points. A repeated request adds only what is missing";
    public override string Synonyms => "panels over a surface, ribs along a line, panels on a curve, adaptive array, divide path, divide surface";
    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Type of the adaptive family", t => AdaptiveComponentInstanceUtils.IsAdaptiveFamilySymbol((FamilySymbol)t)),
        new("path_mm", Kind.List, "Line: points in order, straight segments between them") { Optional = true, Item = [Field.Numbers("at", 3, "[x, y, z] from project zero, mm")] },
        Field.Ref<Element>("along", "Instead of path_mm: an element along whose line the row runs: a model line, beam, pipe, wall") with { Optional = true },
        Field.Ref<Element>("on", "Instead of a line: an element over whose face the cells run: a wall, roof, floor") with { Optional = true },
        new("side", Kind.Choice, "Which face of on: outside or inside for a wall, top or bottom for slabs. Usually outside and top") { Options = ["outside", "inside", "top", "bottom"], Optional = true },
        new("step_mm", Kind.Number, "Largest length of a part. All parts of a row come out equal") { Optional = true, Min = 10 },
        new("parts", Kind.Number, "Instead of step_mm: how many parts") { Optional = true, Whole = true, Min = 1, Max = Most },
        new("step_across_mm", Kind.Number, "On a surface: the largest cell size across, bottom to top on walls and roof slopes. Usually the same as step_mm") { Optional = true, Min = 10 },
        new("parts_across", Kind.Number, "Instead of step_across_mm: how many cells across") { Optional = true, Whole = true, Min = 1, Max = Most },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var type = work.Get<FamilySymbol>(a, "type");
        if (new[] { "path_mm", "along", "on" }.Count(a.Has) != 1) throw new Refusal("bad_args", "Exactly one is needed: path_mm, along or on", a.At);
        if (a.Has("step_mm") == a.Has("parts")) throw new Refusal("bad_args", "Exactly one is needed: step_mm or parts", a.At);
        if (a.Has("step_across_mm") && a.Has("parts_across")) throw new Refusal("bad_args", "One of the two is needed: step_across_mm or parts_across", a.Where("parts_across"));
        if (!a.Has("on") && new[] { "side", "step_across_mm", "parts_across" }.FirstOrDefault(a.Has) is { } odd) throw new Refusal("bad_args", $"{odd}: only together with on", a.Where(odd));
        int each = 0;
        edit.Learn(() => { if (!type.IsActive) type.Activate(); each = ComponentKind.Placement(AdaptiveComponentInstanceUtils.CreateAdaptiveComponentInstance(doc, type)).Count; });
        int left = 0;
        var asked = a.Has("on") ? Over(edit, each, out left) : Along(edit, each);
        if (asked.Count == 0) throw new Refusal("bad_args", "Not a single cell fits entirely on the face: reduce the step", a.Where(a.Has("parts") ? "parts" : "step_mm"));
        if (asked.Count > Most) throw new Refusal("bad_args", $"The result would be {asked.Count} pcs, and one request places up to {Most}: increase the step or split", a.Where(a.Has("parts") ? "parts" : "step_mm"));

        var there = new FilteredElementCollector(doc).WherePasses(new FamilyInstanceFilter(doc, type.Id)).Cast<FamilyInstance>().Select(i => (i.Id, At: ComponentKind.Placement(i).Select(p => p.Position).ToArray())).ToList();
        var stand = asked.Select(at => (At: at, Id: there.FirstOrDefault(t => Place.Same(t.At, at)).Id)).ToList();
        int missing = stand.Count(s => s.Id is null);
        if (missing > 0)
            edit.Do(Title, () =>
            {
                if (!type.IsActive) type.Activate();
                for (int i = 0; i < stand.Count; i++)
                    if (stand[i].Id is null)
                    {
                        var made = FamilyPlaces.ByPoints(doc, type, stand[i].At);
                        work.Stage.Put(made);
                        stand[i] = (stand[i].At, made.Id);
                    }
            });
        foreach (var (at, id) in stand)
        {
            if (there.All(t => t.Id != id)) edit.Adopt(doc.GetElement(id));
            edit.Prove(id!, "points", now =>
            {
                var got = now is FamilyInstance i ? ComponentKind.Placement(i).Select(p => p.Position).ToArray() : [];
                if (!Place.Same(at, got)) throw Mismatch($"Points of '{type.Name}'", a.At, Place.Json(at), Place.Json(got));
                if (Bodies.Of(now!).Sum(b => b.Volume) < 1e-9 && Bodies.Of(type).Any()) throw new Refusal("revit_refused", $"The family '{type.Family.Name}' cannot be built at these points: {Place.Json(at).ToJsonString()}", a.At);
            });
        }
        var row = new JsonObject { ["type"] = $"{type.Family.Name}: {type.Name}", ["count"] = stand.Count, ["placed"] = missing, ["elements"] = new JsonArray(stand.Select(s => (JsonNode)work.NameOf(doc.GetElement(s.Id))).ToArray()), ["already"] = missing == 0 };
        if (left > 0) row["left_out"] = left;
        edit.Row(row);
    }

    static int Parts(Args a, string parts, string step, double length) => a.Has(parts) ? a.Whole(parts, 1) : (int)Math.Ceiling(length / a.Number(step).Ft() - 1e-6);

    /// <summary>Points at equal distances along a line, and for every piece those that belong to it.</summary>
    static List<XYZ[]> Along(Edit edit, int each)
    {
        var a = edit.Args;
        List<Curve> path;
        if (a.Has("path_mm"))
        {
            var points = a.List("path_mm").Select(p => p.Point3("at")).ToList();
            if (points.Count < 2 || points.Zip(points.Skip(1)).Any(p => p.First.DistanceTo(p.Second).Mm() < 1)) throw new Refusal("bad_args", "At least two different points in a row are needed", a.Where("path_mm"));
            path = points.Zip(points.Skip(1), (p, q) => (Curve)Line.CreateBound(p, q)).ToList();
        }
        else
        {
            var element = edit.Work.Get<Element>(a, "along");
            path = [(element.Location as LocationCurve)?.Curve is { } curve and (Line or Arc) ? curve : throw new Refusal("not_supported", $"'{edit.Work.Words(element)}' has no straight line or arc to lay out along", a.Where("along"))];
        }
        double length = path.Sum(c => c.Length);
        int parts = Parts(a, "parts", "step_mm", length), stride = Math.Max(1, each - 1);
        // A piece of a family with three points goes over two parts.
        if (parts % stride != 0) parts = a.Has("parts") ? throw new Refusal("bad_args", $"The family has {each} points, one needs {stride} parts: parts must be divisible by it", a.Where("parts")) : (parts / stride + 1) * stride;
        XYZ At(double far)
        {
            foreach (var c in path) { if (far <= c.Length + 1e-9) return c.Evaluate(Math.Clamp(far / c.Length, 0, 1), true); far -= c.Length; }
            return path[^1].GetEndPoint(1);
        }
        bool round = !path[0].IsBound || path[0].GetEndPoint(0).DistanceTo(path[^1].GetEndPoint(1)).Mm() < 0.1;
        var nodes = Enumerable.Range(0, parts + 1).Select(i => At(length * i / parts)).ToList();
        return each == 1 ? nodes.Take(round ? parts : parts + 1).Select(p => new[] { p }).ToList() : Enumerable.Range(0, parts / stride).Select(i => nodes.Skip(i * stride).Take(each).ToArray()).ToList();
    }

    /// <summary>
    /// The points of a grid on a face, and for every cell those that belong to it, against the clock for whoever looks at the face. A family
    /// with one point stands on every knot, one with two goes along every side, one with three takes half a cell.
    /// </summary>
    /// <param name="left">Cells that the edge of the face or a hole in it cuts, and that stay empty.</param>
    static List<XYZ[]> Over(Edit edit, int each, out int left)
    {
        var (a, work) = (edit.Args, edit.Work);
        if (each > 4) throw new Refusal("not_supported", $"The family has {each} points: over cells only families with up to four of them are laid out", a.Where("type"));
        var host = work.Get<Element>(a, "on");
        var side = a.TextOr("side") ?? (host is Wall ? "outside" : "top");
        if (host is not HostObject solid || host is Wall != side is "outside" or "inside") throw new Refusal("bad_args", $"'{work.Words(host)}' has no side {side}: cells go onto a wall (outside, inside), a roof or a floor (top, bottom)", a.Where(a.Has("side") ? "side" : "on"));
        var faces = (side switch { "outside" => HostObjectUtils.GetSideFaces(solid, ShellLayerType.Exterior), "inside" => HostObjectUtils.GetSideFaces(solid, ShellLayerType.Interior), "top" => HostObjectUtils.GetTopFaces(solid), _ => HostObjectUtils.GetBottomFaces(solid) })
            .Select(r => host.GetGeometryObjectFromReference(r)).OfType<Face>().ToList();
        if (faces.Count == 0) throw new Refusal("not_supported", $"'{work.Words(host)}' has no face on this side", a.Where("on"));

        var (all, out1) = (new List<XYZ[]>(), 0);
        foreach (var face in faces)
        {
            var box = face.GetBoundingBox();
            var (at, middle) = (face as PlanarFace, (box.Min + box.Max) / 2);
            // A flat face is divided along its level line, and one that is level itself along its longest side; a round one the way it is bent.
            Func<double, double, XYZ> point;
            double u0, u1, v0, v1, wide, high;
            if (at is not null)
            {
                var normal = at.FaceNormal;
                var along = Math.Abs(normal.Z) > 1 - 1e-6 ? at.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).Select(e => e.AsCurve()).OfType<Line>().MaxBy(l => Math.Round(l.Length, 4))?.Direction ?? XYZ.BasisX : XYZ.BasisZ.CrossProduct(normal).Normalize();
                var across = normal.CrossProduct(along);
                var rim = at.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => e.Tessellate()).Select(p => (U: (p - at.Origin).DotProduct(along), V: (p - at.Origin).DotProduct(across))).ToList();
                (u0, u1, v0, v1) = (rim.Min(p => p.U), rim.Max(p => p.U), rim.Min(p => p.V), rim.Max(p => p.V));
                (wide, high) = (u1 - u0, v1 - v0);
                point = (u, v) => at.Origin + along * u + across * v;
            }
            else
            {
                (u0, u1, v0, v1) = (box.Min.U, box.Max.U, box.Min.V, box.Max.V);
                double Long(Func<double, UV> way) => Enumerable.Range(0, 32).Sum(i => face.Evaluate(way(i / 32.0)).DistanceTo(face.Evaluate(way((i + 1) / 32.0))));
                (wide, high) = (Long(t => new(u0 + (u1 - u0) * t, middle.V)), Long(t => new(middle.U, v0 + (v1 - v0) * t)));
                point = (u, v) => face.Evaluate(new(u, v));
            }
            int n = Parts(a, "parts", "step_mm", wide), m = a.Has("parts_across") || a.Has("step_across_mm") ? Parts(a, "parts_across", "step_across_mm", high) : a.Has("step_mm") ? Parts(a, "parts", "step_mm", high) : throw new Refusal("bad_args", "How to divide across is not named: parts_across or step_across_mm", a.At);
            if ((long)n * m > 100 * Most) throw new Refusal("bad_args", $"The result would be {(long)n * m} cells: increase the step", a.Where(a.Has("parts") ? "parts" : "step_mm"));
            XYZ Knot(int i, int k) => point(u0 + (u1 - u0) * i / n, v0 + (v1 - v0) * k / m);
            // A knot on the very edge belongs to the face, so it is looked for a little nearer to the middle of its cell.
            bool On(XYZ p, XYZ to) => face.Project(p.DistanceTo(to).Mm() < 1 ? p : p + (to - p).Normalize() * 1.0.Ft()) is { } near && near.Distance.Mm() < 1;
            bool turned = at is null && face.ComputeNormal(middle).DotProduct((Knot(1, 0) - Knot(0, 0)).CrossProduct(Knot(0, 1) - Knot(0, 0))) < 0;
            var whole = new bool[n, m];
            for (int i = 0; i < n; i++)
                for (int k = 0; k < m; k++)
                {
                    var corners = new[] { Knot(i, k), Knot(i + 1, k), Knot(i + 1, k + 1), Knot(i, k + 1) };
                    var centre = point(u0 + (u1 - u0) * (i + 0.5) / n, v0 + (v1 - v0) * (k + 0.5) / m);
                    whole[i, k] = On(centre, centre) && corners.All(c => On(c, centre));
                    if (!whole[i, k]) { out1++; continue; }
                    if (turned) Array.Reverse(corners);
                    if (each == 4) all.Add(corners);
                    if (each == 3) all.AddRange([[corners[0], corners[1], corners[2]], [corners[0], corners[2], corners[3]]]);
                }
            bool Near(int i, int k) => i >= 0 && k >= 0 && i < n && k < m && whole[i, k];
            for (int i = 0; i <= n && each < 3; i++)
                for (int k = 0; k <= m; k++)
                    if (each == 1) { if (Near(i, k) || Near(i - 1, k) || Near(i, k - 1) || Near(i - 1, k - 1)) all.Add([Knot(i, k)]); }
                    else
                    {
                        if (Near(i, k) || Near(i, k - 1)) all.Add([Knot(i, k), Knot(i + 1, k)]);
                        if (Near(i, k) || Near(i - 1, k)) all.Add([Knot(i, k), Knot(i, k + 1)]);
                    }
        }
        left = out1;
        return all;
    }
}
