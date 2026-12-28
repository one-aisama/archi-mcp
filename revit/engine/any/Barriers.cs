using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A ray of light backwards, from a point towards the sun.</summary>
readonly struct Ray(XYZ from, XYZ way)
{
    public readonly double X = from.X, Y = from.Y, Z = from.Z, Dx = way.X, Dy = way.Y, Dz = way.Z, Ix = One(way.X), Iy = One(way.Y), Iz = One(way.Z);
    /// <summary>A ray along an axis must not divide by zero.</summary>
    static double One(double d) => 1 / (Math.Abs(d) < 1e-12 ? 1e-12 : d);
}

/// <summary>Boxes sorted into a tree, so that a ray or a place asks only the few that it may meet.</summary>
sealed class Tree
{
    const int Few = 4;
    struct Node { public double X1, Y1, Z1, X2, Y2, Z2; public int From, Count, Next; }
    readonly Node[] nodes;
    readonly int[] items;

    /// <param name="boxes">Six numbers of each: the least corner and the greatest one.</param>
    public Tree(double[] boxes)
    {
        items = Enumerable.Range(0, boxes.Length / 6).ToArray();
        var made = new List<Node>();
        if (items.Length > 0) Build(boxes, made, 0, items.Length);
        nodes = [.. made];
    }

    int Build(double[] boxes, List<Node> made, int from, int count)
    {
        double[] low = [1e30, 1e30, 1e30], high = [-1e30, -1e30, -1e30];
        for (int i = from; i < from + count; i++)
            for (int k = 0; k < 3; k++) (low[k], high[k]) = (Math.Min(low[k], boxes[6 * items[i] + k]), Math.Max(high[k], boxes[6 * items[i] + 3 + k]));
        var node = new Node { X1 = low[0], Y1 = low[1], Z1 = low[2], X2 = high[0], Y2 = high[1], Z2 = high[2], From = from, Count = count <= Few ? count : 0 };
        var at = made.Count;
        made.Add(node);
        if (count <= Few) return at;
        var axis = Enumerable.Range(0, 3).MaxBy(k => high[k] - low[k]);
        Array.Sort(items, from, count, Comparer<int>.Create((a, b) => (boxes[6 * a + axis] + boxes[6 * a + 3 + axis]).CompareTo(boxes[6 * b + axis] + boxes[6 * b + 3 + axis])));
        Build(boxes, made, from, count / 2);
        node.Next = Build(boxes, made, from + count / 2, count - count / 2);
        made[at] = node;
        return at;
    }

    static bool Crossed(in Node n, in Ray r, double far)
    {
        double a = (n.X1 - r.X) * r.Ix, b = (n.X2 - r.X) * r.Ix, from = Math.Min(a, b), to = Math.Max(a, b);
        (a, b) = ((n.Y1 - r.Y) * r.Iy, (n.Y2 - r.Y) * r.Iy);
        (from, to) = (Math.Max(from, Math.Min(a, b)), Math.Min(to, Math.Max(a, b)));
        (a, b) = ((n.Z1 - r.Z) * r.Iz, (n.Z2 - r.Z) * r.Iz);
        (from, to) = (Math.Max(from, Math.Min(a, b)), Math.Min(to, Math.Max(a, b)));
        return to >= Math.Max(from, 0) && from < far;
    }

    /// <summary>How far along the ray the nearest of them is, or <paramref name="far"/>.</summary>
    /// <param name="meet">The same for one of them.</param>
    public double Meet(in Ray ray, double far, Func<int, double, double> meet)
    {
        if (nodes.Length == 0) return far;
        Span<int> left = stackalloc int[64];
        int n = 1;
        left[0] = 0;
        while (n > 0)
        {
            var at = left[--n];
            ref readonly var node = ref nodes[at];
            if (!Crossed(node, ray, far)) continue;
            for (int i = 0; i < node.Count; i++) far = Math.Min(far, meet(items[node.From + i], far));
            if (node.Count > 0) continue;
            left[n++] = node.Next;
            left[n++] = at + 1;
        }
        return far;
    }

    /// <summary>Those whose boxes come into this one.</summary>
    public List<int> Near(XYZ min, XYZ max, Func<int, bool> comes)
    {
        var found = new List<int>();
        var left = new Stack<int>(nodes.Length == 0 ? [] : [0]);
        while (left.Count > 0)
        {
            var at = left.Pop();
            var n = nodes[at];
            if (n.X1 > max.X || n.X2 < min.X || n.Y1 > max.Y || n.Y2 < min.Y || n.Z1 > max.Z || n.Z2 < min.Z) continue;
            for (int i = 0; i < n.Count; i++) if (comes(items[n.From + i])) found.Add(items[n.From + i]);
            if (n.Count > 0) continue;
            left.Push(n.Next);
            left.Push(at + 1);
        }
        return found;
    }
}

/// <summary>Which faces of a file let the sun through: those of a material that is clear enough.</summary>
sealed class Panes(Document doc, int from)
{
    readonly Dictionary<ElementId, bool> known = [];

    public bool Clear(ElementId material, ElementId style, Element of)
    {
        // Revit draws masses see-through whatever they stand for.
        if (of.Category?.BuiltInCategory == BuiltInCategory.OST_Mass) return false;
        // A face without a material of its own is drawn with that of its subcategory: this is how glass is usually made in families.
        if (material == ElementId.InvalidElementId) material = ((doc.GetElement(style) as GraphicsStyle)?.GraphicsStyleCategory?.Material ?? of.Category?.Material)?.Id ?? material;
        if (!known.TryGetValue(material, out var clear)) known[material] = clear = doc.GetElement(material) is Material m && m.Transparency >= from;
        return clear;
    }
}

/// <summary>A thing in the way of a ray. Its surface is read only when a ray comes to its box.</summary>
/// <param name="panes">What of it lets the ray through; null – nothing.</param>
sealed class Barrier(Element element, string? link, Transform? place, Panes? panes = null)
{
    /// <summary>With fewer triangles than this a tree does not pay.</summary>
    const int Few = 16;
    double[]? points;
    Surface? body;
    Tree? tree;
    int met;

    public Element Element => element;
    public string? Link => link;
    /// <summary>From the coordinates of its link to those of this file.</summary>
    public Transform? Place => place;
    public ElementId? LinkId { get; init; }
    /// <summary>Null for what has no surface.</summary>
    public Surface? Body
    {
        get
        {
            Points();
            return body;
        }
    }

    double[] Points()
    {
        if (points is not null) return points;
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        body = Surface.Of(element.get_Geometry(options), place, but: panes is null ? null : (material, style) => panes.Clear(material, style, element));
        return points = body?.Points ?? [];
    }

    static Tree Grown(double[] points)
    {
        var boxes = new double[points.Length / 9 * 6];
        for (int i = 0; i < points.Length / 9; i++)
            for (int k = 0; k < 3; k++)
            {
                double a = points[9 * i + k], b = points[9 * i + 3 + k], c = points[9 * i + 6 + k];
                (boxes[6 * i + k], boxes[6 * i + 3 + k]) = (Math.Min(a, Math.Min(b, c)), Math.Max(a, Math.Max(b, c)));
            }
        return new(boxes);
    }

    /// <summary>How far along the ray it is, or <paramref name="far"/>.</summary>
    public double Meet(Ray ray, double far)
    {
        var all = Points();
        double One(int i, double most)
        {
            var at = Cross(all, 9 * i, ray);
            // Nearer than a millimetre is the surface that the point lies on.
            if (at < 0.0033 || at >= most) return most;
            met = i;
            return at;
        }
        if (all.Length > 9 * Few) return (tree ??= Grown(all)).Meet(ray, far, One);
        for (int i = 0; i < all.Length / 9; i++) far = One(i, far);
        return far;
    }

    static double Cross(double[] p, int i, in Ray r)
    {
        double ax = p[i], ay = p[i + 1], az = p[i + 2], bx = p[i + 3] - ax, by = p[i + 4] - ay, bz = p[i + 5] - az, cx = p[i + 6] - ax, cy = p[i + 7] - ay, cz = p[i + 8] - az;
        double hx = r.Dy * cz - r.Dz * cy, hy = r.Dz * cx - r.Dx * cz, hz = r.Dx * cy - r.Dy * cx, all = bx * hx + by * hy + bz * hz;
        if (Math.Abs(all) < 1e-12) return -1;
        double sx = r.X - ax, sy = r.Y - ay, sz = r.Z - az, u = (sx * hx + sy * hy + sz * hz) / all;
        if (u < -1e-9 || u > 1 + 1e-9) return -1;
        double qx = sy * bz - sz * by, qy = sz * bx - sx * bz, qz = sx * by - sy * bx, v = (r.Dx * qx + r.Dy * qy + r.Dz * qz) / all;
        return v < -1e-9 || u + v > 1 + 1e-9 ? -1 : (cx * qx + cy * qy + cz * qz) / all;
    }

    /// <summary>How narrow the triangle is that was met last, feet: a post or a bar is made of narrow ones.</summary>
    public double Narrow()
    {
        XYZ At(int k) => new(points![9 * met + k], points[9 * met + k + 1], points[9 * met + k + 2]);
        XYZ a = At(0), b = At(3), c = At(6);
        return (b - a).CrossProduct(c - a).GetLength() / Math.Max(a.DistanceTo(b), Math.Max(b.DistanceTo(c), c.DistanceTo(a)));
    }

    /// <summary>Something of it, and not of its box only, is in the place.</summary>
    public bool Comes(Cell place)
    {
        var (all, found) = (Points(), new List<XYZ>());
        for (int i = 0; i < all.Length && found.Count == 0; i += 9) place.Cut(all, i, found);
        return found.Count > 0;
    }
}

/// <summary>
/// All that can stand between a window and the sun: of this file what is there in the stage and in the primary options, and of its loaded links.
/// Revit's own ray finder looks only through a 3D view, sees no more than the view shows and stops at glass, so the rays are followed here.
/// </summary>
sealed class Barriers
{
    /// <summary>Not things, not buildings, or hidden inside of others. Houses around are often drawn as masses, so those do count.</summary>
    static readonly BuiltInCategory[] Airy =
    [
        .. Around.Airy.Except([BuiltInCategory.OST_Mass]), BuiltInCategory.OST_Planting, BuiltInCategory.OST_Rebar, BuiltInCategory.OST_FabricReinforcement, BuiltInCategory.OST_FabricAreas,
        BuiltInCategory.OST_AreaRein, BuiltInCategory.OST_PathRein, BuiltInCategory.OST_Coupler,
    ];

    public static Field[] Fields =>
    [
        new("links", Kind.Bool, "Obstructions from loaded linked files too") { Optional = true, Otherwise = true },
        new("without", Kind.Texts, "What not to count as an obstruction: categories, elements by uid (from links too) or id, links by name. Trees, people and cars are not obstructions anyway") { Optional = true },
        new("clear_from", Kind.Number, "From what material transparency, %, it lets the sun through: glass, balcony glazing") { Optional = true, Otherwise = 50, Whole = true, Min = 1, Max = 100 },
    ];

    readonly List<Barrier> all = [];
    readonly Dictionary<ElementId, int> own = [];
    /// <summary>Six numbers for each of them, as the tree takes them.</summary>
    readonly double[] boxes;
    readonly Tree tree;

    /// <summary>Things of this file as they stand in the stage, and those of its loaded links, each with its box here.</summary>
    public static IEnumerable<(Barrier Thing, XYZ Min, XYZ Max)> Things(Work work, ElementFilter fits, bool links, Func<Document, Panes?> panes, JsonObject reply)
    {
        IEnumerable<(Barrier, XYZ, XYZ)> Of(Document of, RevitLinkInstance? link)
        {
            var (place, name, clear) = (link?.GetTotalTransform(), link?.Name, panes(of));
            foreach (var e in new FilteredElementCollector(of).WhereElementIsNotElementType().WherePasses(fits))
            {
                if (e.ViewSpecific || e.DesignOption is { IsPrimary: false } || (link is null ? !work.Stage.Has(e) : e.HasPhases() && e.DemolishedPhaseId != ElementId.InvalidElementId)) continue;
                if (e.get_BoundingBox(null) is not { } box) continue;
                var (min, max) = place is null ? (box.Min, box.Max) : Query.Around(place, box.Min, box.Max);
                yield return (new(e, name, place, clear) { LinkId = link?.Id }, min, max);
            }
        }
        foreach (var thing in Of(work.Doc, null)) yield return thing;
        if (!links) yield break;
        var skipped = new JsonArray();
        foreach (var link in new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Where(work.Stage.Has))
            if (link.GetLinkDocument() is not { } of) skipped.Add((JsonNode)$"{link.Name}: not loaded, what is in it is not taken into account");
            else foreach (var thing in Of(of, link)) yield return thing;
        if (skipped.Count > 0) reply["links_skipped"] = skipped;
    }

    /// <param name="low">What does not come up to this height hides nothing.</param>
    public Barriers(Work work, Args a, double low, JsonObject reply)
    {
        var (doc, clear, sizes) = (work.Doc, a.Whole("clear_from", 50), new List<double>());
        var (sorts, things, linked) = (new List<ElementId>(), new HashSet<ElementId>(), new Dictionary<string, bool>());
        foreach (var (name, i) in a.Texts("without").Select((n, i) => (n, i)))
        {
            var thing = work.Find(name, typeof(Element)) ?? work.Find(name, typeof(RevitLinkInstance)) ?? (long.TryParse(name, out var number) ? doc.GetElement(new ElementId(number)) : null);
            if (thing is not null) things.Add(thing.Id);
            else if (Work.IsUid(name)) linked[name] = false;
            else sorts.AddRange(Terms.Categories(doc, name, $"{a.Where("without")}[{i}]"));
        }

        var fits = new ElementMulticategoryFilter([.. Airy.Select(c => new ElementId(c)), .. sorts], true);
        foreach (var (thing, min, max) in Things(work, fits, a.Flag("links", true), of => new Panes(of, clear), reply))
        {
            var e = thing.Element;
            if (e.Category?.CategoryType != CategoryType.Model && e is not ImportInstance || max.Z <= low || things.Contains(thing.LinkId ?? e.Id)) continue;
            if (thing.Link is not null && linked.ContainsKey(e.UniqueId))
            {
                linked[e.UniqueId] = true;
                continue;
            }
            if (thing.Link is null) own[e.Id] = all.Count;
            all.Add(thing);
            sizes.AddRange([min.X, min.Y, min.Z, max.X, max.Y, max.Z]);
        }
        if (linked.FirstOrDefault(l => !l.Value).Key is { } lost) throw new Refusal("not_found", $"There is no element '{lost}' either here or in the loaded links", a.Where("without"));
        tree = new(boxes = [.. sizes]);
    }

    public Barrier this[int i] => all[i];

    /// <summary>Those that really come into the place, not with their boxes only.</summary>
    public List<int> Near(XYZ min, XYZ max)
    {
        var place = new Cell([new(min.X, min.Y, 0), new(max.X, min.Y, 0), new(max.X, max.Y, 0), new(min.X, max.Y, 0)], XYZ.Zero, min.Z, max.Z);
        return tree.Near(min, max, i => all[i].Comes(place));
    }

    public IEnumerable<int> Of(IEnumerable<ElementId> ids) => ids.Where(own.ContainsKey).Select(i => own[i]);

    /// <summary>The nearest on the way, apart from some.</summary>
    public Barrier? Meet(XYZ from, XYZ way, HashSet<int> but) => Meet(tree, from, way, i => but.Contains(i) ? null : all[i]);

    /// <summary>The nearest on the way of these only.</summary>
    public Func<XYZ, XYZ, Barrier?> Among(List<int> some)
    {
        var small = new Tree([.. some.SelectMany(i => boxes[(6 * i)..(6 * i + 6)])]);
        return (from, way) => Meet(small, from, way, i => all[some[i]]);
    }

    static Barrier? Meet(Tree tree, XYZ from, XYZ way, Func<int, Barrier?> one)
    {
        var ray = new Ray(from, way);
        Barrier? found = null;
        tree.Meet(ray, 1e9, (i, far) =>
        {
            if (one(i) is not { } it) return far;
            var at = it.Meet(ray, far);
            if (at < far) found = it;
            return at;
        });
        return found;
    }
}
