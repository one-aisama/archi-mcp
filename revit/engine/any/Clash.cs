using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What fills the same space, or stands closer than asked. Joined, cutting and hosted pairs are meant to meet and are not told.</summary>
sealed class ClashCheck : CheckCommand
{
    public override string Name => "check.clash";
    public override string Title => "Clashes: what occupies the same place as what or stands closer than given, by how much and where; in the file and with linked ones. Pipes with their insulation. "
        + "Joined, cut and nested do not count";
    public override string Synonyms => "pipes run into beams, duct runs into a beam, "
        + "clashes, collision, interference, pipes through beams, what intersects what, find collisions, "
        + "interference check, duct through a beam, overlaps, clash between ducts and beams";

    static readonly Field[] Side =
    [
        new("categories", Kind.Texts, "Categories") { Optional = true }, new("type", Kind.Text, "Type") { Optional = true }, new("level", Kind.Text, "Level") { Optional = true },
        Field.Box("box_mm", "What touches the box") with { Optional = true },
    ];

    public override Field[] Fields =>
    [
        new("a", Kind.Group, "What to check") { Item = Side }, new("b", Kind.Group, "Against what (without the field: the elements of a against each other)") { Optional = true, Item = Side },
        new("sleeves", Kind.Group, "Sleeves. What runs inside a sleeve through a wall, slab, roof or foundation is not counted as a clash with them; with a beam or column it is counted") { Optional = true, Item = Side },
        new("in_links", Kind.Bool, "Check against loaded linked files: b (without it, the same filter as a) is taken in them") { Optional = true },
        Field.Mm("tolerance_mm", "Do not count penetrations thinner than this (1 by default)", 0) with { Optional = true },
        Field.Mm("clearance_mm", "Also name what does not touch but is closer than this", 0, 10_000) with { Optional = true },
        new("from", Kind.Number, "From which element of a, by count, to continue") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many pairs to return (100 by default)") { Optional = true, Whole = true, Min = 0, Max = 1000 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;

    protected override JsonObject Tell(Work work, Args request)
    {
        var (doc, clock) = (work.Doc, Stopwatch.StartNew());
        var (tolerance, clearance) = ((request.Has("tolerance_mm") ? request.Number("tolerance_mm") : 1).Ft(), request.Has("clearance_mm") ? request.Number("clearance_mm").Ft() : 0);
        var (from, limit) = (request.Whole("from", 0), request.Whole("limit", 100));
        var linked = request.Flag("in_links");
        if (linked && request.Group("b")?.Has("box_mm") == true) throw new Refusal("bad_args", "In links, filtering is without box_mm: limit a with a box", request.Group("b")!.Where("box_mm"));
        // A glazed wall, roof or system has no body of its own: its panels and mullions stand for it.
        var owners = new Dictionary<(Document, ElementId), Element>();
        List<Element> Pick(Document of, string side)
        {
            var all = Query.Filter(of, request.Group(side)!).SelectMany(e => Parts(e, owners)).DistinctBy(e => e.Id).OrderBy(e => e.Id.Value).ToList();
            var ids = all.Select(e => e.Id).ToHashSet();
            // Insulation goes with what it is on.
            return all.Where(e => e is not InsulationLiningBase cover || !ids.Contains(cover.HostElementId)).ToList();
        }
        var first = Pick(doc, "a");
        var same = !linked && !request.Has("b");
        var reply = new JsonObject();
        var others = linked ? Others.Linked(doc, (of, _) => Pick(of, request.Has("b") ? "b" : "a"), reply, request.Where("in_links")) : [new Others(doc, Transform.Identity, (same ? first : Pick(doc, "b")).Select(e => e.Id).ToList(), null)];
        var bodies = new Dictionary<(string?, ElementId), List<Solid>>();
        List<Solid> Body(Element e, Others? of = null) => bodies.TryGetValue((of?.Link, e.Id), out var found) ? found
            : bodies[(of?.Link, e.Id)] = Bodies.Cover(e).Prepend(e).SelectMany(x => of?.Body(x) ?? Bodies.Of(x)).ToList();
        var sleeves = Sleeves(doc, request, linked);
        var filled = new Dictionary<(string?, ElementId), List<(Solid Whole, bool Solid)>>();
        List<(Solid Whole, bool Solid)> Fill(Element e, Others of) => filled.TryGetValue((of.Link, e.Id), out var found) ? found : filled[(of.Link, e.Id)] = of.Body(e).Select(Bodies.Filled).ToList();
        // A sleeve is meant to be in what it goes through, and one without a hollow tells nothing about what is in it.
        bool Sleeved(Element e, string? link, Element with) => sleeves.FirstOrDefault(s => s.Link == link && s.Ids.Contains(e.Id)) is { } own && (Cast(with) || Fill(e, own).All(f => f.Solid));
        // Insulation comes out of the box of what it is on.
        double Thick(Document of) => new FilteredElementCollector(of).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_PipeInsulations, BuiltInCategory.OST_DuctInsulations]))
            .WhereElementIsNotElementType().OfType<InsulationLiningBase>().Select(i => i.Thickness).DefaultIfEmpty(0).Max();
        var clad = 2 * others.Select(o => o.Doc).Append(doc).Max(Thick);
        var (pairs, total, at, unchecked_, failures) = (new JsonArray(), 0, from, new JsonArray(), 0);
        var met = new HashSet<(long, long)>();
        var order = first.Select((e, i) => (e.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var bodiless = new Dictionary<(string?, ElementId), Element>();
        var secondIds = others.SelectMany(o => o.Ids).ToHashSet();
        for (; at < first.Count && clock.Elapsed.TotalSeconds < Seconds; at++)
        {
            var a = first[at];
            if (a.get_BoundingBox(null) is not { } box) continue;
            if (Body(a).Count == 0) { bodiless[(null, a.Id)] = a; continue; }
            var reach = new XYZ(1, 1, 1) * (clearance + clad);
            foreach (var other in others)
                foreach (var b in other.Near(box.Min - reach, box.Max + reach))
                {
                    var here = other.Link is null;
                    if (here && (b.Id == a.Id || Meant(doc, a, b, owners))) continue;
                    if (Body(b, other).Count == 0) { bodiless[(other.Link, b.Id)] = b; continue; }
                    // A pair met from its other side already: within one set, or when an element is in both.
                    if (here && order.TryGetValue(b.Id, out var earlier) && (same || secondIds.Contains(a.Id)))
                    {
                        // An element before "from" was looked at by the request that went before this one.
                        if (earlier < from || !met.Add((Math.Min(a.Id.Value, b.Id.Value), Math.Max(a.Id.Value, b.Id.Value)))) continue;
                    }
                    if (Sleeved(a, null, b) || Sleeved(b, other.Link, a)) continue;
                    var inside = sleeves.Count > 0 && (Cast(a) || Cast(b))
                        ? sleeves.SelectMany(s => s.Near(box.Min, box.Max).SelectMany(e => Fill(e, s))).Select(f => f.Whole).ToList() : [];
                    var (row, failed) = Meet(Body(a), Body(b, other), tolerance, clearance, inside);
                    if (failed && ++failures <= 20) unchecked_.Add((JsonNode)new JsonArray(a.Id.Value, b.Id.Value));
                    if (row is null) continue;
                    total++;
                    if (pairs.Count >= limit) continue;
                    var told = new JsonObject { ["a"] = Told(a, owners), ["b"] = Told(b, owners) };
                    if (other.Link is not null) told["b"]!["link"] = other.Link;
                    foreach (var (name, value) in row) told[name] = value?.DeepClone();
                    pairs.Add((JsonNode)told);
                }
        }
        reply["total"] = total;
        reply["pairs"] = pairs;
        reply["elements_a"] = first.Count;
        reply["elements_b"] = others.Sum(o => o.Ids.Count);
        reply["checked_a"] = Math.Min(at, first.Count);
        if (at < first.Count) reply["next_from"] = at;
        // What Revit has no solid body of (a mesh, an empty panel) is not compared: said, so that "no clashes" is not read about it.
        if (bodiless.Count > 0)
            (reply["without_body_total"], reply["without_body"]) = (bodiless.Count, new JsonArray(bodiless.Take(20).Select(p =>
            {
                var row = Told(p.Value, owners);
                if (p.Key.Item1 is { } link) row["link"] = link;
                return (JsonNode)row;
            }).ToArray()));
        // Pairs that Revit could not intersect: all are counted, the first ones are named.
        if (failures > 0) (reply["not_computed_total"], reply["not_computed"]) = (failures, unchecked_);
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }

    /// <summary>A wall, a slab or a roof; for Revit a pipe is a host too.</summary>
    static bool Cast(Element e) => e is HostObject and not MEPCurve;

    static List<Others> Sleeves(Document doc, Args request, bool linked)
    {
        if (request.Group("sleeves") is not { } asked) return [];
        List<Others> found = linked ? Others.Linked(doc, (of, place) => Query.Filter(of, asked, place), [], request.Where("in_links")) : [];
        try { found.Add(new(doc, Transform.Identity, Query.Filter(doc, asked).Select(e => e.Id).ToList(), null)); }
        catch (Refusal r) when (linked && r.Code == "not_found") { }
        return found.Any(s => s.Ids.Count > 0) ? found : throw new Refusal("not_found", "There are no sleeves by this filter. Without sleeves, clashes are counted where the sleeves are too", request.Where("sleeves"));
    }

    static JsonObject Told(Element e, Dictionary<(Document, ElementId), Element> owners)
    {
        var row = new JsonObject { ["uid"] = e.UniqueId, ["element_id"] = e.Id.Value, ["id"] = Mark.IdOf(e), ["category"] = e.Category?.Name, ["name"] = e.Name };
        if (owners.TryGetValue((e.Document, e.Id), out var owner)) row["of"] = new JsonObject { ["uid"] = owner.UniqueId, ["id"] = Mark.IdOf(owner) };
        return row;
    }

    /// <summary>The element itself, or the panels and mullions of a glazed one, which are noted as its own.</summary>
    static IEnumerable<Element> Parts(Element e, Dictionary<(Document, ElementId), Element> owners)
    {
        if (e is Wall { IsStackedWall: true } stack) return stack.GetStackedWallMemberIds().Select(e.Document.GetElement).SelectMany(m => Parts(m, owners)).ToList();
        var parts = new List<ElementId>();
        void Take(CurtainGrid? grid)
        {
            using (grid)
                if (grid is not null)
                    // A panel replaced by a wall is shown by that wall.
                    parts.AddRange(grid.GetPanelIds().Select(i => e.Document.GetElement(i) is Panel p && p.FindHostPanel() is var w && w != ElementId.InvalidElementId ? w : i)
                        .Concat(grid.GetMullionIds()));
        }
        var glazed = false;
        foreach (var grid in e switch { Wall w => w.CurtainGrid is { } own ? [own] : [], CurtainSystem s => s.CurtainGrids.Cast<CurtainGrid>().ToList(), RoofBase => GlazedRoof.Grids(e).ToList(), _ => Enumerable.Empty<CurtainGrid>() })
        {
            glazed = true;
            Take(grid);
        }
        if (!glazed) return [e];
        foreach (var part in parts) owners[(e.Document, part)] = e;
        // A wall that stands for a panel may be glazed itself.
        return parts.Select(e.Document.GetElement).Where(p => p is not null).SelectMany(p => Parts(p, owners)).ToList();
    }

    /// <summary>Pairs that are made to meet.</summary>
    static bool Meant(Document doc, Element a, Element b, Dictionary<(Document, ElementId), Element> owners)
    {
        // Panels and mullions of one grid are made to meet, and so is a glazed wall with the wall it is set into.
        var (first, second) = (owners.GetValueOrDefault((doc, a.Id)), owners.GetValueOrDefault((doc, b.Id)));
        if (first is not null && first.Id == second?.Id) return true;
        static bool SetInto(Element? glazed, Element other) => glazed is not null && other is HostObject h && h.FindInserts(false, false, true, false).Contains(glazed.Id);
        if (SetInto(first, b) || SetInto(second, a)) return true;
        static ElementId? Host(Element e) => e switch { FamilyInstance i => i.Host?.Id, Opening o => o.Host?.Id, InsulationLiningBase i => i.HostElementId, _ => null };
        static Element Whole(Element e) { while (e is FamilyInstance { SuperComponent: { } over }) e = over; return e; }
        if (Host(a) == b.Id || Host(b) == a.Id || Whole(a).Id == Whole(b).Id) return true;
        if (JoinGeometryUtils.AreElementsJoined(doc, a, b)) return true;
        if (SolidSolidCutUtils.CutExistsBetweenElements(a, b, out _)) return true;
        bool Voids(Element target, Element cutter) => InstanceVoidCutUtils.IsVoidInstanceCuttingElement(cutter) && InstanceVoidCutUtils.InstanceVoidCutExists(target, (FamilyInstance)cutter);
        return Voids(a, b) || Voids(b, a);
    }

    /// <summary>The row of a pair, or null when it is fine. Failed: Revit could not intersect some of the solids.</summary>
    /// <param name="inside">The filled sleeves near them: what the two share there is no clash.</param>
    static (JsonObject? Row, bool Failed) Meet(List<Solid> first, List<Solid> second, double tolerance, double clearance, List<Solid> inside)
    {
        var (volume, depth, failed, allowed) = (0.0, 0.0, false, false);
        XYZ? min = null, max = null;
        foreach (var a in first)
            foreach (var b in second)
            {
                Solid? shared = null;
                try
                {
                    shared = Bodies.Common(a, b);
                    if (shared is not null && inside.Count > 0)
                    {
                        foreach (var sleeve in inside) shared = shared is null ? null : Bodies.Outside(shared, sleeve);
                        allowed |= shared is null;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { failed = true; }
                if (shared is null) continue;
                var points = shared.Faces.Cast<Face>().SelectMany(f => f.Triangulate().Vertices).ToList();
                // How deep one goes into the other: the least width of the shared part across any of its faces, of a round one across its middle, or along the project.
                var width = shared.Faces.Cast<Face>().Select(f => f.GetBoundingBox() is var span ? f.ComputeNormal((span.Min + span.Max) / 2) : XYZ.BasisZ)
                    .Concat([XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ]).Min(way => points.Max(p => p.DotProduct(way)) - points.Min(p => p.DotProduct(way)));
                if (width <= tolerance + 1e-6) continue;
                volume += shared.Volume;
                depth = Math.Max(depth, width);
                foreach (var p in points)
                {
                    min = min is null ? p : new XYZ(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
                    max = max is null ? p : new XYZ(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
                }
            }
        if (volume > 0)
            return (new JsonObject
            {
                ["overlap_m3"] = Math.Round(UnitUtils.ConvertFromInternalUnits(volume, UnitTypeId.CubicMeters), 6), ["depth_mm"] = Math.Round(depth.Mm(), 1),
                ["box_mm"] = new JsonObject { ["min"] = Facts.Mm(min!), ["max"] = Facts.Mm(max!) },
            }, failed);
        if (clearance <= 0 || allowed) return (null, failed);
        var (gap, at) = Distance(first, second, clearance);
        // Bodies that lie against each other are not closer than allowed, they touch.
        return (gap > 1e-4 && gap < clearance - 1e-6 ? new JsonObject { ["distance_mm"] = Math.Round(gap.Mm(), 1), ["at_mm"] = Facts.Mm(at!) } : null, failed);
    }

    /// <summary>The least distance between the surfaces, exact for flat faces and as close as the triangles for round ones.</summary>
    static (double, XYZ?) Distance(List<Solid> first, List<Solid> second, double enough)
    {
        static List<XYZ[]> Triangles(List<Solid> solids) => solids.SelectMany(s => s.Faces.Cast<Face>()).Select(f => f.Triangulate())
            .SelectMany(m => Enumerable.Range(0, m.NumTriangles).Select(i => { var t = m.get_Triangle(i); return new[] { t.get_Vertex(0), t.get_Vertex(1), t.get_Vertex(2) }; })).ToList();
        static (XYZ, XYZ) Box(XYZ[] t) => (new XYZ(t.Min(p => p.X), t.Min(p => p.Y), t.Min(p => p.Z)), new XYZ(t.Max(p => p.X), t.Max(p => p.Y), t.Max(p => p.Z)));
        var others = Triangles(second).Select(t => (t, Box(t))).ToList();
        var (best, at) = (enough, (XYZ?)null);
        foreach (var t in Triangles(first))
        {
            var (low, high) = Box(t);
            foreach (var (u, (from, to)) in others)
            {
                if (from.X - high.X > best || low.X - to.X > best || from.Y - high.Y > best || low.Y - to.Y > best || from.Z - high.Z > best || low.Z - to.Z > best) continue;
                for (int i = 0; i < 3; i++)
                {
                    Keep(t[i], Nearest(t[i], u));
                    Keep(Nearest(u[i], t), u[i]);
                    for (int j = 0; j < 3; j++) Between(t[i], t[(i + 1) % 3], u[j], u[(j + 1) % 3]);
                }
            }
        }
        return (best, at);

        void Keep(XYZ a, XYZ b)
        {
            if (a.DistanceTo(b) is var d && d < best) (best, at) = (d, (a + b) / 2);
        }

        // Closest points of two segments.
        void Between(XYZ p, XYZ q, XYZ r, XYZ s)
        {
            XYZ u = q - p, v = s - r, w = p - r;
            double a = u.DotProduct(u), b = u.DotProduct(v), c = v.DotProduct(v), d = u.DotProduct(w), e = v.DotProduct(w), det = a * c - b * b;
            var x = det > 1e-12 ? Math.Clamp((b * e - c * d) / det, 0, 1) : 0;
            var y = Math.Clamp((b * x + e) / c, 0, 1);
            x = Math.Clamp((b * y - d) / a, 0, 1);
            Keep(p + u * x, r + v * y);
        }
    }

    /// <summary>The point of a triangle closest to the given one.</summary>
    static XYZ Nearest(XYZ p, XYZ[] t)
    {
        XYZ a = t[0], b = t[1], c = t[2], ab = b - a, ac = c - a, ap = p - a;
        double d1 = ab.DotProduct(ap), d2 = ac.DotProduct(ap);
        if (d1 <= 0 && d2 <= 0) return a;
        var bp = p - b;
        double d3 = ab.DotProduct(bp), d4 = ac.DotProduct(bp);
        if (d3 >= 0 && d4 <= d3) return b;
        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        var cp = p - c;
        double d5 = ab.DotProduct(cp), d6 = ac.DotProduct(cp);
        if (d6 >= 0 && d5 <= d6) return c;
        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
        var sum = va + vb + vc;
        return a + ab * (vb / sum) + ac * (vc / sum);
    }
}
