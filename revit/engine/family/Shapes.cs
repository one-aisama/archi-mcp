using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The bodies in the document of a family.</summary>
static class FamilyForms
{
    /// <summary>All of them by name: the one that a request has given, or what it is and its number. The ground that a family on a face stands on is none of them.</summary>
    public static Dictionary<string, GenericForm> Of(Document doc)
    {
        var (all, counts) = (new Dictionary<string, GenericForm>(), new Dictionary<string, int>());
        // The template of a family on a face has drawn the ground before anything else.
        bool ground = doc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR)?.AsInteger() == 5;
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Cast<GenericForm>().OrderBy(f => f.Id.Value).Skip(ground ? 1 : 0))
        {
            var word = f switch { Extrusion => "Extrusion", Blend => "Blend", Revolution => "Revolution", Sweep => "Sweep", SweptBlend => "Swept blend", _ => "Shape" };
            var name = Note.Read(f)?["body"]?.GetValue<string>();
            while (name is null || all.ContainsKey(name)) name = $"{word} {counts[word] = counts.GetValueOrDefault(word) + 1}";
            all[name] = f;
        }
        return all;
    }

    /// <summary>Lines that are drawn by themselves and are no part of a body.</summary>
    public static List<CurveElement> Lines(Document doc)
    {
        // Lines drawn by themselves have a sketch as well, but it is of nothing. And some lines of a body are in no sketch that Revit tells of: only their look gives them away.
        var sketched = new FilteredElementCollector(doc).OfClass(typeof(Sketch)).Cast<Sketch>().Where(s => s.OwnerId != ElementId.InvalidElementId).SelectMany(s => s.GetAllElements()).ToHashSet();
        static bool Of(CurveElement c, BuiltInCategory look) => c.Category?.BuiltInCategory == look || (c.LineStyle as GraphicsStyle)?.GraphicsStyleCategory?.BuiltInCategory == look;
        return new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c is SymbolicCurve or ModelCurve && !sketched.Contains(c.Id) && !Of(c, BuiltInCategory.OST_ReferenceLines) && !Of(c, BuiltInCategory.OST_SketchLines)).OrderBy(c => c.Id.Value).ToList();
    }

    /// <summary>A body as it is now. One that is cut lives in what it makes together with its cuts.</summary>
    public static IEnumerable<Solid> Solids(Element form) => form is CombinableElement { Combinations.Size: > 0 } cut ? cut.Combinations.Cast<GeomCombination>().SelectMany(Bodies.Of)
        : form is Family row ? row.GetFamilySymbolIds().SelectMany(s => new FilteredElementCollector(row.Document).WherePasses(new FamilyInstanceFilter(row.Document, s))).SelectMany(Bodies.Of) : Bodies.Of(form);

    /// <summary>Bodies made with families inside this one: those that stand in rows, and those carried along a path. Their notes tell how they were asked for.</summary>
    public static Dictionary<string, (Element Element, JsonObject Asked)> Composed(Document doc) => new FilteredElementCollector(doc).WherePasses(new LogicalOrFilter(new ElementClassFilter(typeof(Family)), new ElementClassFilter(typeof(GenericForm))))
        .Select(e => (e, Asked: Note.Read(e)?["asked"] as JsonObject)).Where(p => p.Asked is not null).ToDictionary(p => p.Asked!["name"]!.GetValue<string>(), p => (p.e, p.Asked!));

    /// <summary>What answers call a family inside this one.</summary>
    public static string Called(FamilyInstance inside) => $"{inside.Symbol.Family.Name}: {inside.Symbol.Name}";

    /// <summary>The middle of the furthest flat face that looks this way along an axis.</summary>
    public static XYZ? Middle(IEnumerable<Solid> solids, int axis, int way)
    {
        if (Furthest(solids, axis, way) is not { } face) return null;
        var box = face.GetBoundingBox();
        return face.Evaluate((box.Min + box.Max) / 2);
    }
    public static PlanarFace? Furthest(IEnumerable<Solid> solids, int axis, int way) => solids.SelectMany(s => s.Faces.OfType<PlanarFace>())
        .Where(f => f.FaceNormal.DotProduct(Facing.Axes[axis]) * way > 1 - 1e-9).MaxBy(f => f.Origin.DotProduct(Facing.Axes[axis]) * way);
}

/// <summary>
/// What the bodies of a family have to be for some values of its parameters, worked out from their expressions alone. Each is
/// made from this at first, and what Revit makes of it for other sizes is compared with the same.
/// </summary>
/// <param name="zero">Where the point is that all places are counted from.</param>
/// <param name="points">Where the points of a family are that is set by them.</param>
sealed class FamilyShapes(IReadOnlyDictionary<string, double> values, XYZ zero, IReadOnlyList<XYZ>? points = null)
{
    static readonly Field[] Flat = [new("contour_mm", Kind.Contour, "Outline") { Arcs = true }];

    public double Of(Expression e) => e.At(values);

    Transform On(Facing f, double n)
    {
        var t = Transform.Identity;
        (t.BasisX, t.BasisY, t.Origin) = (Facing.Axes[f.U], Facing.Axes[f.V], zero + Facing.Axes[f.N] * n.Ft());
        t.BasisZ = t.BasisX.CrossProduct(t.BasisY);
        return t;
    }

    /// <summary>The sides of an outline one after another, or two halves of a circle, in the plane it is drawn in.</summary>
    List<Curve> Flatten(Drawing d)
    {
        if (d.Diameter is null)
        {
            var corners = d.Corners.Select(c => (JsonNode)new JsonArray(c.Bulge is null ? [Of(c.U), Of(c.V)] : [Of(c.U), Of(c.V), Of(c.Bulge)])).ToArray();
            return Figure.Asked(Args.Of(Flat, new JsonObject { ["contour_mm"] = new JsonArray(corners) }, d.At), 0).Sides.ToList();
        }
        var (at, radius) = (Plan.At((Of(d.Corners[0].U), Of(d.Corners[0].V))), Of(d.Diameter) / 2);
        if (radius <= 0) throw new Refusal("bad_args", $"The diameter comes out {radius * 2:0.##} mm", d.At);
        return [Arc.Create(at, radius.Ft(), 0, Math.PI, XYZ.BasisX, XYZ.BasisY), Arc.Create(at, radius.Ft(), Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)];
    }

    static CurveLoop Loop(IEnumerable<Curve> sides, Transform to) => CurveLoop.Create(sides.Select(c => c.CreateTransformed(to)).ToList());

    /// <summary>The outline and the holes of the section where it is drawn, for a sweep where its path begins.</summary>
    /// <param name="at">Another place for its plane.</param>
    public List<CurveLoop> Section(Body b, double? at = null) => b.Holes.Prepend(b.Section).Select(d => Loop(Flatten(d), at is { } n ? On(b.On, n) : Seat(b))).ToList();
    /// <summary>What a blend comes to in the end.</summary>
    public CurveLoop End(Body b, double? at = null) => Loop(Flatten(b.End!), b.Shape == "blend" ? On(b.On, at ?? Of(b.To)) : Seat(b, true));
    /// <summary>An opening in a wall.</summary>
    public CurveLoop Hole(Drawing d) => Loop(Flatten(d), On(Facing.Front, 0));
    /// <summary>A line of a drawing or a circle there.</summary>
    public List<Curve> Lines(FamilyLine l) => l.Circle is { } round ? Loop(Flatten(round), On(l.On, 0)).ToList() : Path(l.On, l.Corners, l.Closed, 0, l.At);
    /// <summary>Outlines on the plane of X and Y. Revit takes the section of a sweep from there to its path.</summary>
    public List<CurveLoop> Profile(IEnumerable<Drawing> drawn) => drawn.Select(d => Loop(Flatten(d), Transform.Identity)).ToList();
    /// <summary>A piece of the axis of a body of revolution.</summary>
    public Line Axis(Body b)
    {
        var (at, upright) = (Of(b.Axis!.Value.At), b.Axis.Value.Upright);
        var from = On(b.On, Of(b.From)).Origin + Facing.Axes[upright ? b.On.U : b.On.V] * at.Ft();
        return Line.CreateBound(from, from + Facing.Axes[upright ? b.On.V : b.On.U]);
    }

    Transform Seat(Body b, bool end = false)
    {
        if (b.Path.Length == 0) return On(b.On, Of(b.From));
        var way = Path(b)[0].ComputeDerivatives(end ? 1 : 0, true);
        var (up, along) = (Facing.Axes[b.On.N], way.BasisX.Normalize());
        // To the right as the path is seen on its drawing, where the second axis goes up.
        double u = along.DotProduct(Facing.Axes[b.On.U]), v = along.DotProduct(Facing.Axes[b.On.V]);
        var t = Transform.Identity;
        (t.BasisX, t.BasisY, t.Origin) = (Facing.Axes[b.On.U] * v - Facing.Axes[b.On.V] * u, up, way.Origin);
        t.BasisZ = t.BasisX.CrossProduct(t.BasisY);
        return t;
    }

    /// <summary>The path of a sweep.</summary>
    public List<Curve> Path(Body b) => Path(b.On, b.Path, b.Closed, Of(b.From), b.At);
    List<Curve> Path(Facing on, Corner[] corners, bool closed, double n, string at)
    {
        var p = corners.Select(c => (At: zero + on.At(Of(c.U), Of(c.V), n), Bulge: c.Bulge is null ? 0 : Of(c.Bulge).Ft())).ToList();
        if (closed) p.Add(p[0]);
        return p.Zip(p.Skip(1), (a, b) =>
        {
            if (a.At.DistanceTo(b.At).Mm() < 1) throw new Refusal("bad_args", "Two points of the path coincide", at);
            var way = (b.At - a.At).Normalize();
            var left = Facing.Axes[on.V] * way.DotProduct(Facing.Axes[on.U]) - Facing.Axes[on.U] * way.DotProduct(Facing.Axes[on.V]);
            return a.Bulge == 0 ? (Curve)Line.CreateBound(a.At, b.At) : Arc.Create(a.At, b.At, (a.At + b.At) / 2 + left * a.Bulge);
        }).ToList();
    }

    /// <summary>How many times a body stands in a row.</summary>
    public int Count(Rank r)
    {
        double n = Of(r.Count);
        if (Math.Abs(n - Math.Round(n)) > 1e-6) throw new Refusal("bad_args", $"The count comes out {n:0.###}: round a fractional one, for example rounddown(...)", r.At + ".count");
        return n is >= 0 and <= 200 ? (int)Math.Round(n) : throw new Refusal("bad_args", $"The count comes out {n:0}, but it can be from 0 to 200", r.At + ".count");
    }
    /// <summary>How far each of the copies stands from where the body is drawn.</summary>
    public List<XYZ> Copies(Body b) => b.Repeat.Aggregate(new List<XYZ> { XYZ.Zero }, (all, r) => Enumerable.Range(0, Count(r)).SelectMany(i => all.Select(p => p + Facing.Axes[r.Axis] * (i * Of(r.Step)).Ft())).ToList());

    /// <summary>Where a pipe or a duct comes out of a body: the middle of its furthest flat face that looks this way.</summary>
    public XYZ Port(FamilyPort p, Body body) => FamilyForms.Middle([Make(body)], p.Axis, p.Way) ?? throw p.NoFace();

    /// <summary>How a place for a pipe differs from what it has to be, in words, or null.</summary>
    public string? Unlike(FamilyPort p, Body body, XYZ at, XYZ looks, double? radius)
    {
        if (Port(p, body) is var must && must.DistanceTo(at).Mm() > 0.1) return $"is out of place: at [{at.X.Mm():0.##}, {at.Y.Mm():0.##}, {at.Z.Mm():0.##}] but must be at [{must.X.Mm():0.##}, {must.Y.Mm():0.##}, {must.Z.Mm():0.##}]";
        if (looks.DotProduct(Facing.Axes[p.Axis]) * p.Way < 1 - 1e-6) return "faces a different way";
        return p.Diameter is not null && radius is { } r && Math.Abs(2 * r.Mm() - Of(p.Diameter)) > 0.1 ? $"has a diameter of {2 * r.Mm():0.##} but must have {Of(p.Diameter):0.##}" : null;
    }

    /// <summary>The section of a bar at this place on it: to the right as one looks along it, and up.</summary>
    public CurveLoop Across(Body b, XYZ at)
    {
        var along = (points![b.Between[1] - 1] - points[b.Between[0] - 1]).Normalize();
        var up = Math.Abs(along.Z) > 1 - 1e-6 ? XYZ.BasisY : (XYZ.BasisZ - along * along.Z).Normalize();
        var t = Transform.Identity;
        (t.BasisX, t.BasisY, t.BasisZ, t.Origin) = (along.CrossProduct(up), up, -along, at);
        return Loop(Flatten(b.Section), t);
    }

    /// <summary>The way a plate looks: towards whoever sees its points one after another against the clock.</summary>
    public XYZ Normal(Body b)
    {
        var p = b.Between.Select(i => points![i - 1]).ToList();
        return p.Select((q, i) => (q - p[0]).CrossProduct(p[(i + 1) % p.Count] - p[0])).Aggregate((a, c) => a + c).Normalize();
    }

    /// <summary>The body by itself, before anything is cut out of it.</summary>
    public Solid Make(Body b)
    {
        double Long(double from, double to) => Math.Abs(to - from) < 1 ? throw new Refusal("bad_args", $"nothing is left from {from:0.##} to {to:0.##} mm", b.At) : Math.Abs(to - from).Ft();
        try
        {
            switch (b.Shape)
            {
                case "box" or "extrusion":
                    var (from, to) = (Of(b.From), Of(b.To));
                    return GeometryCreationUtilities.CreateExtrusionGeometry(Section(b), Facing.Axes[b.On.N] * Math.Sign(to - from), Long(from, to));
                case "blend":
                    Long(Of(b.From), Of(b.To));
                    return GeometryCreationUtilities.CreateBlendGeometry(Section(b)[0], End(b), null);
                case "revolution":
                    var (axis, x) = (Axis(b), Facing.Axes[b.Axis!.Value.Upright ? b.On.U : b.On.V]);
                    var frame = new Frame(axis.GetEndPoint(0), x, axis.Direction.CrossProduct(x), axis.Direction);
                    return GeometryCreationUtilities.CreateRevolvedGeometry(frame, Section(b), b.Turn.From * Math.PI / 180, b.Turn.To * Math.PI / 180);
                case "bar":
                    var (one, other) = (points![b.Between[0] - 1], points[b.Between[1] - 1]);
                    return GeometryCreationUtilities.CreateExtrusionGeometry([Across(b, one)], (other - one).Normalize(), one.DistanceTo(other));
                case "plate":
                    var (low, high, n) = (Of(b.From), Of(b.To), Normal(b));
                    var around = b.Between.Select(i => points![i - 1] + n * low.Ft()).ToList();
                    return GeometryCreationUtilities.CreateExtrusionGeometry([CurveLoop.Create(around.Select((p, i) => (Curve)Line.CreateBound(p, around[(i + 1) % around.Count])).ToList())], n, high > low ? Long(low, high) : throw new Refusal("bad_args", $"to must be greater than from, but it comes out from {low:0.##} to {high:0.##}", b.At));
                case "sweep":
                    var path = Path(b);
                    return GeometryCreationUtilities.CreateSweptGeometry(CurveLoop.Create(path), 0, path[0].GetEndParameter(0), Section(b));
                default:
                    var way = Path(b)[0];
                    return GeometryCreationUtilities.CreateSweptBlendGeometry(way, [way.GetEndParameter(0), way.GetEndParameter(1)], [Section(b)[0], End(b)], null);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("bad_args", $"cannot be built with these sizes: {e.Message.Split('\n')[0]}", b.At); }
    }
}
