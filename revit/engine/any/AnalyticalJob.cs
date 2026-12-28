using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// The analytical model of a storey made from its structures. Bodies do not meet: a beam ends at the face of a column and a
/// slab lies on top of both. So axes and middle planes are moved a little until they come together in common nodes, and
/// whatever still does not meet is told.
/// </summary>
sealed class AnalyticalJob : Job
{
    public override string Name => "job.analytical_model";
    public override string Title => "Analytical model from the structure of a level: axes of columns, beams and braces, mid-planes of slabs and walls, brought to shared nodes. Tells what was moved and where nodes did not meet";
    public override string Synonyms => "frame analytical model, building analysis scheme, make an analytical scheme, frame calculation model, prepare the model for analysis, "
        + "model for the structural engineer, scheme for Lira, scheme for SCAD, build analytical model, structural analysis model";
    public override Field[] Fields =>
    [
        Field.Ref<Level>("level", "Level: columns, bearing walls and braces standing on it, and what rests on them: beams and bearing slabs") with { Optional = true },
        new("elements", Kind.Texts, "Or the elements themselves: project ids or uid") { Optional = true },
        Field.Mm("snap_mm", "How far the end of an axis, an edge or a plane may be moved so that they meet", 0, 3000) with { Optional = true, Otherwise = 500 },
        new("openings", Kind.Bool, "Carry over slab holes and wall openings") { Optional = true, Otherwise = true },
        Field.Mm("smallest_opening_mm", "Do not carry over an opening whose both sides are smaller", 0, 100000) with { Optional = true, Otherwise = 300 },
    ];

    /// <summary>The axis of a column, a beam or a brace.</summary>
    sealed class Bar(Element real, XYZ a, XYZ b, XYZ? middle)
    {
        public readonly Element Real = real;
        public readonly XYZ WasA = a, WasB = b;
        public XYZ A = a, B = b;
        public readonly XYZ? Middle = middle;
        public bool IsColumn => Real.Category.BuiltInCategory == BuiltInCategory.OST_StructuralColumns;
        public bool Upright => Plan.Near(A, B);
        public bool Flat => Math.Abs(A.Z - B.Z).Mm() < 1;
        public double Moved => Math.Max(A.DistanceTo(WasA), B.DistanceTo(WasB)).Mm();
    }

    /// <summary>The middle plane of a wall: its line on the plan and its heights.</summary>
    sealed class Upright(Wall real, WallShape shape, XYZ a, XYZ b, XYZ? middle)
    {
        public readonly Wall Real = real;
        public readonly WallShape Shape = shape;
        public readonly XYZ WasA = a, WasB = b;
        public XYZ A = a, B = b;
        public readonly XYZ? Middle = middle;
        public double Low = shape.BottomMm.Ft(), High = shape.TopMm.Ft();
        public double Moved => new[] { A.DistanceTo(WasA).Mm(), B.DistanceTo(WasB).Mm(), Math.Abs(Low.Mm() - Shape.BottomMm), Math.Abs(High.Mm() - Shape.TopMm) }.Max();
    }

    /// <summary>The middle plane of a flat slab.</summary>
    sealed class Deck(Floor real, double z, Figure outline, List<Figure> holes)
    {
        public readonly Floor Real = real;
        public readonly double WasZ = z;
        public double Z = z;
        public readonly Figure Was = outline;
        public Figure Outline = outline;
        public List<Figure> Holes = holes;
        public double Moved => Math.Max(Math.Abs(Z - WasZ).Mm(), Outline.Sides.Count == Was.Sides.Count ? Outline.Corners.Zip(Was.Corners).Max(p => p.First.DistanceTo(p.Second)).Mm() : 0);
    }

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, snap) = (work.Doc, a.Number("snap_mm").Ft());
        var (bars, walls, decks, skipped) = (new List<Bar>(), new List<Upright>(), new List<Deck>(), new List<(Element E, string Why)>());
        foreach (var e in Chosen(work, a))
        {
            if (AnalyticalKind.Standing(e).Count > 0) { skipped.Add((e, "an analytical element already exists")); continue; }
            try
            {
                if (e is Wall w) walls.Add(Of(w));
                else if (e is Floor f) decks.Add(Of(work, f));
                else bars.Add(Of((FamilyInstance)e));
            }
            catch (Refusal r) { skipped.Add((e, r.Message)); }
        }
        if (bars.Count + walls.Count + decks.Count == 0)
        {
            if (skipped.Count == 0) throw new Refusal("not_found", "There are no bearing structures here: no columns, no beams, no bearing walls or slabs", a.At);
            yield return new(Told(work, [], skipped, 0, 0, snap, also));
            yield break;
        }
        foreach (var d in decks) d.Holes.RemoveAll(h => bars.Any(b => b.IsColumn && h.Holds(b.A.X, b.A.Y)));

        Heights(doc, bars, walls, decks, snap);
        Meet(bars, walls, snap);
        foreach (var d in decks)
        {
            var lines = walls.Where(w => w.Middle is null).Select(w => (w.A, w.B)).Concat(bars.Where(b => b.Flat && b.Middle is null
                && Math.Abs(b.A.Z - d.Z).Mm() < 1).Select(b => (Plan.Down(b.A), Plan.Down(b.B)))).ToList();
            d.Outline = Drawn(d.Outline, lines, snap);
            // The hole of a stair ends at beams and walls too. That of a pipe only passes near them.
            d.Holes = d.Holes.Select(h => Math.Min(h.Right - h.Left, h.High - h.Low) > 2 * snap ? Drawn(h, lines, snap) : h).ToList();
        }

        var made = new List<(Element Real, JobStep Step, double Moved)>();
        foreach (var b in bars.Where(b => b.A.DistanceTo(b.B).Mm() >= 10))
        {
            var args = new JsonObject { ["start_mm"] = Facts.Mm(b.A), ["end_mm"] = Facts.Mm(b.B), ["physical"] = b.Real.UniqueId };
            if (b.Middle is { } middle) args["middle_mm"] = Facts.Mm(middle + (b.A - b.WasA + b.B - b.WasB) / 2);
            var step = new JobStep("analytical_member.create", args);
            made.Add((b.Real, step, b.Moved));
            yield return step;
        }
        var (tiny, holes) = (0, 0);
        bool Big(Figure h) => a.Flag("openings") && (h.Right - h.Left >= a.Number("smallest_opening_mm").Ft() || h.High - h.Low >= a.Number("smallest_opening_mm").Ft()) || ++tiny < 0;
        foreach (var d in decks)
        {
            var plane = Transform.CreateTranslation(XYZ.BasisZ * d.Z);
            var step = new JobStep("analytical_panel.create", new() { ["corners_mm"] = Corners(d.Outline, plane), ["physical"] = d.Real.UniqueId });
            made.Add((d.Real, step, d.Moved));
            yield return step;
            foreach (var h in d.Holes.Where(Big)) { holes++; yield return Hole(doc, step, Corners(h, plane)); }
        }
        foreach (var w in walls)
        {
            JobStep step;
            if (w.Middle is { } middle)
            {
                step = new("analytical_panel.create", new()
                {
                    ["curved"] = new JsonObject { ["start_mm"] = Facts.Mm(Up(w.A, w.Low)), ["end_mm"] = Facts.Mm(Up(w.B, w.Low)), ["middle_mm"] = Facts.Mm(Up(middle, w.Low)),
                        ["height_mm"] = (w.High - w.Low).Mm() }, ["physical"] = w.Real.UniqueId,
                });
                made.Add((w.Real, step, w.Moved));
                yield return step;
                if (Holes.In(w.Real) is { } its && its.Shape.Outer.Count > 0 && Doors(doc, w).Count > 0) also.Add($"'{work.Words(w.Real)}': openings of the arc wall were not carried over");
                continue;
            }
            var way = (w.B - w.A).Normalize();
            var side = Transform.CreateTranslation(w.A);
            (side.BasisX, side.BasisY, side.BasisZ) = (way, XYZ.BasisZ, way.CrossProduct(XYZ.BasisZ));
            step = new("analytical_panel.create", new() { ["corners_mm"] = Corners(Face(w, snap), side), ["physical"] = w.Real.UniqueId });
            made.Add((w.Real, step, w.Moved));
            yield return step;
            foreach (var h in Doors(doc, w).Where(Big)) { holes++; yield return Hole(doc, step, Corners(h, side)); }
        }

        yield return new(Told(work, made, skipped, holes, tiny, snap, also));
    }

    static XYZ Up(XYZ p, double z) => new(p.X, p.Y, z);
    static JsonArray Corners(Figure f, Transform plane) => new(Figure.Json(f.Sides, 0).Select((c, i) =>
    {
        var corner = Facts.Mm(plane.OfPoint(f.Sides[i].GetEndPoint(0)));
        foreach (var bulge in c!.AsArray().Skip(2).ToList()) corner.Add(bulge!.DeepClone());
        return (JsonNode)corner;
    }).ToArray());
    static JobStep Hole(Document doc, JobStep panel, JsonArray corners) => new("analytical_opening.create", new() { ["panel"] = doc.GetElement(panel.Element).UniqueId, ["corners_mm"] = corners });

    // ---- What there is

    /// <summary>What carries the building and so belongs to its calculation.</summary>
    public static bool Bears(Element e) => e switch
    {
        Wall w => w.WallType.Kind != WallKind.Curtain && w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT)?.AsInteger() == 1,
        Floor f => f.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)?.AsInteger() == 1,
        FamilyInstance i => i.SuperComponent is null && Steel.IsMember(i) && (i.Location is LocationPoint || i.Location is LocationCurve),
        _ => false,
    };

    static List<Element> Chosen(Work work, Args a)
    {
        var doc = work.Doc;
        if (a.Has("elements"))
            return a.Texts("elements").Select((t, n) => work.Find(t, typeof(Element), at: $"{a.Where("elements")}[{n}]") is { } e
                ? Bears(e) ? e : throw new Refusal("bad_args", $"'{work.Words(e)}' is not a structural column, beam, brace, wall or slab that bears load", $"{a.Where("elements")}[{n}]")
                    : throw new Refusal("not_found", $"There is no element '{t}' in the model", $"{a.Where("elements")}[{n}]")).DistinctBy(e => e.Id).ToList();
        if (!a.Has("level")) throw new Refusal("bad_args", "Name a level (level) or the elements themselves (elements)", a.Where("level"));
        var level = work.Get<Level>(a, "level");
        List<Element> All(BuiltInCategory c) => new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType().Where(e => Bears(e) && work.Stage.Has(e)).ToList();
        static ElementId? Id(Element e, BuiltInParameter p) => e.get_Parameter(p)?.AsElementId();
        var framing = All(BuiltInCategory.OST_StructuralFraming).Cast<FamilyInstance>().ToList();
        var standing = All(BuiltInCategory.OST_StructuralColumns).Where(e => Id(e, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM) == level.Id)
            .Concat(All(BuiltInCategory.OST_Walls).Where(e => Id(e, BuiltInParameter.WALL_BASE_CONSTRAINT) == level.Id)).ToList();
        var tops = standing.Select(e => Id(e, e is Wall ? BuiltInParameter.WALL_HEIGHT_TYPE : BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)).Where(i => i is not null
            && doc.GetElement(i) is Level).ToHashSet();
        if (new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.ProjectElevation > level.ProjectElevation + 1).MinBy(l => l.ProjectElevation) is { } next
            && tops.Count == 0) tops.Add(next.Id);
        return [.. standing, .. framing.Where(f => f.StructuralType == StructuralType.Brace ? Facts.LevelOf(f)?.Id == level.Id : tops.Contains(Facts.LevelOf(f)?.Id)),
            .. All(BuiltInCategory.OST_Floors).Where(f => tops.Contains(f.LevelId))];
    }

    static Bar Of(FamilyInstance e)
    {
        if (e.Location is LocationPoint at)
        {
            double Height(BuiltInParameter level, BuiltInParameter offset) => ((Level)e.Document.GetElement(e.get_Parameter(level).AsElementId())).ProjectElevation + e.get_Parameter(offset).AsDouble();
            return new(e, Up(at.Point, Height(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)),
                Up(at.Point, Height(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)), null);
        }
        var curve = ((LocationCurve)e.Location).Curve;
        if (curve is not (Line or Arc)) throw new Refusal("not_supported", "runs neither along a segment nor along an arc");
        XYZ a = curve.GetEndPoint(0), b = curve.GetEndPoint(1);
        if (e.Category.BuiltInCategory == BuiltInCategory.OST_StructuralColumns) return a.Z <= b.Z ? new(e, a, b, null) : new(e, b, a, null);
        // The line a beam is drawn by mostly runs along its top. Its axis is the middle of its body.
        // Its body before the slab over it took a part away.
        var whole = e.GetOriginalGeometry(new Options { DetailLevel = ViewDetailLevel.Fine })?.GetTransformed(e.GetTransform())?.OfType<Solid>().Where(s => s.Faces.Size > 0).ToList();
        var points = (whole is { Count: > 0 } ? whole : Plan.Bodies(e)).SelectMany(s => s.Edges.Cast<Edge>()).SelectMany(x => x.Tessellate()).ToList();
        if (points.Count == 0) return new(e, a, b, curve is Arc ? curve.Evaluate(0.5, true) : null);
        double Middle(XYZ way) => (points.Min(p => p.DotProduct(way)) + points.Max(p => p.DotProduct(way))) / 2 - a.DotProduct(way);
        var place = e.GetTransform();
        var aside = curve is Arc ? XYZ.BasisZ * Middle(XYZ.BasisZ) : place.BasisZ * Middle(place.BasisZ) + place.BasisY * Middle(place.BasisY);
        return new(e, a + aside, b + aside, curve is Arc ? curve.Evaluate(0.5, true) + aside : null);
    }

    static Upright Of(Wall wall)
    {
        var s = new WallShape(wall);
        if (s.Odd is { } odd) throw new Refusal("not_supported", odd);
        if (s.LeanDeg != 0) throw new Refusal("not_supported", "the wall is slanted");
        XYZ At(double along) => Plan.Down(s.Aside(along, s.ThicknessMm / 2));
        return new(wall, s, At(0), At(s.LengthMm), s.RadiusMm > 0 ? At(s.LengthMm / 2) : null);
    }

    static Deck Of(Work work, Floor floor)
    {
        var slab = new Slab(floor);
        if (slab.Bent || slab.Tilted) throw new Refusal("not_supported", "a sloped slab: set its panel yourself (analytical_panel)");
        var read = ElementKind.For(floor)?.TryRead(work, floor);
        List<Figure> Loops(PlanarFace face) => face.GetEdgesAsCurveLoops().SelectMany(l => Figure.Drawn(l, Transform.CreateTranslation(-XYZ.BasisZ * face.Origin.Z))).ToList();
        var faces = slab.Upper.SelectMany(Loops).ToList();
        var outline = read?["contour_mm"] is JsonArray drawn ? Drawn(drawn) : faces.MaxBy(f => f.Area) ?? throw new Refusal("not_supported", "the slab contour cannot be read");
        // Shafts and separate openings are seen only on the slab itself, and a slab cut into pieces has only what is drawn. Where beams and columns go through, their places are no holes.
        var holes = Joints.Under(floor) ? Cut.Whole(floor, slab, slab.Upper).Skip(1).ToList() : slab.Upper.Count == 1 ? faces.OrderByDescending(f => f.Area).Skip(1).ToList() : (read?["holes"] as JsonArray)?.Select(h => Drawn(h!["contour_mm"]!.AsArray())).ToList() ?? [];
        return new(floor, (slab.Upper[0].Origin.Z + slab.Lower[0].Origin.Z) / 2, outline, holes);
    }
    static Figure Drawn(JsonArray corners) => Figure.Asked(corners.Select(c => c!.AsArray().Select(n => n!.GetValue<double>()).ToArray()).ToList(), 0, "");

    /// <summary>What cuts a wall, on its middle plane: along it from the start, and the absolute height. A door goes down to the edge of the panel.</summary>
    static List<Figure> Doors(Document doc, Upright w)
    {
        if (Holes.In(w.Real) is not { } its) return [];
        var (found, shift) = (new List<Figure>(), (w.WasA - w.A).DotProduct((w.B - w.A).Normalize()));
        foreach (var e in w.Real.FindInserts(true, false, false, false).Select(doc.GetElement))
            if (its.Of(e) is { Width: > 1, Height: > 1 } h)
            {
                double low = h.Bottom - w.Shape.BottomMm < 1 ? w.Low : h.Bottom.Ft(), high = w.Shape.TopMm - h.Top < 1 ? w.High : h.Top.Ft();
                found.Add(Figure.Box(Math.Max(0, h.Left.Ft() + shift), Math.Max(low, w.Low), Math.Min(w.A.DistanceTo(w.B), h.Right.Ft() + shift), Math.Min(high, w.High)));
            }
        return found;
    }

    /// <summary>The outline of a wall on its middle plane: a plain rectangle, or what is drawn, with the corners at its ends and on slabs moved along.</summary>
    static Figure Face(Upright w, double snap)
    {
        double length = w.A.DistanceTo(w.B), shift = (w.WasA - w.A).DotProduct((w.B - w.A).Normalize());
        if (w.Shape.Outline is not { } drawn) return Figure.Box(0, w.Low, length, w.High);
        double X(double x) => Math.Abs(x - drawn.Left).Mm() < 1 ? 0 : Math.Abs(x - drawn.Right).Mm() < 1 ? length : x + shift;
        double Y(double y) => Math.Abs(y - drawn.Low).Mm() < 1 ? w.Low : Math.Abs(y - drawn.High).Mm() < 1 ? w.High : y;
        return Figure.Of(drawn.Straight.Select(p => new XYZ(X(p.X), Y(p.Y), 0)).ToList());
    }

    // ---- Bringing together

    /// <summary>
    /// Everything that lies at nearly one height comes to one height: that of the largest slab, and without slabs that of the
    /// beams that are longest together. Columns and walls end there too. What is in the analytical model already does not move.
    /// </summary>
    static void Heights(Document doc, List<Bar> bars, List<Upright> walls, List<Deck> decks, double snap)
    {
        var lying = decks.Select(d => (d.Z, Weight: 1e6 + d.Outline.Area)).Concat(bars.Where(b => !b.IsColumn && b.Flat).Select(b => (b.A.Z, Weight: b.A.DistanceTo(b.B)))).ToList();
        var all = bars.SelectMany(b => new[] { b.A, b.B }).Concat(walls.SelectMany(w => new[] { w.A, w.B })).Concat(decks.SelectMany(d => d.Outline.Corners)).ToList();
        var (west, east, south, north) = (all.Min(p => p.X) - snap, all.Max(p => p.X) + snap, all.Min(p => p.Y) - snap, all.Max(p => p.Y) + snap);
        foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticlassFilter([typeof(AnalyticalMember), typeof(AnalyticalPanel)])))
        {
            var ends = e is AnalyticalMember m ? [m.GetCurve().GetEndPoint(0), m.GetCurve().GetEndPoint(1)] : ((AnalyticalPanel)e).GetOuterContour().Select(c => c.GetEndPoint(0)).ToList();
            if (ends.All(p => Math.Abs(p.Z - ends[0].Z).Mm() < 0.1) && ends.Any(p => p.X >= west && p.X <= east && p.Y >= south && p.Y <= north)) lying.Add((ends[0].Z,
                e is AnalyticalPanel ? 1e12 : 1e11));
        }
        var common = new List<double>();
        foreach (var group in Near(lying.OrderBy(l => l.Z).ToList(), snap)) common.Add(group.GroupBy(l => Math.Round(l.Z.Mm(), 1)).MaxBy(g => g.Sum(l => l.Weight))!.First().Z);
        double Come(double z) => common.Where(c => Math.Abs(c - z) <= snap).OrderBy(c => Math.Abs(c - z)).Cast<double?>().FirstOrDefault() ?? z;

        foreach (var d in decks) d.Z = Come(d.Z);
        foreach (var b in bars.Where(b => b.IsColumn || b.Flat))
        {
            double low = Come(b.A.Z), high = Come(b.B.Z);
            // A low pedestal must not lose its height.
            if (b.IsColumn && high - low < (b.B.Z - b.A.Z) / 2) continue;
            // A slanted column goes on along its own way.
            var way = (b.B - b.A) / Math.Max(1e-9, Math.Abs(b.B.Z - b.A.Z));
            (b.A, b.B) = b.Flat ? (Up(b.A, low), Up(b.B, high)) : (b.A + way * (low - b.A.Z), b.B + way * (high - b.B.Z));
        }
        foreach (var w in walls)
        {
            double low = Come(w.Low), high = Come(w.High);
            if (high - low >= (w.High - w.Low) / 2) (w.Low, w.High) = (low, high);
        }
    }

    static IEnumerable<List<(double Z, double Weight)>> Near(List<(double Z, double Weight)> sorted, double snap)
    {
        for (int i = 0; i < sorted.Count;)
        {
            var group = sorted.Skip(i).TakeWhile(l => l.Z - sorted[i].Z <= snap).ToList();
            yield return group;
            i += group.Count;
        }
    }

    /// <summary>Ends of walls to each other, ends of beams to columns, walls and other beams, ends of braces to whatever node is near.</summary>
    static void Meet(List<Bar> bars, List<Upright> walls, double snap)
    {
        var posts = bars.Where(b => b.IsColumn && b.Upright).ToList();
        var straight = walls.Where(w => w.Middle is null).Select(w => (w.Real.Id, A: w.WasA, B: w.WasB)).ToList();
        foreach (var w in walls.Where(w => w.Middle is null))
        {
            XYZ End(XYZ p) => straight.Where(o => o.Id != w.Real.Id).Select(o => Cross(w.WasA, w.WasB, o.A, o.B, snap) ?? InLine(w.Real.Id.Value, w.WasA, w.WasB, p, o.Id.Value, o.A, o.B))
                .Concat(posts.Select(c => Foot(Plan.Down(c.A), w.WasA, w.WasB)).Where(q => posts.Any(c => Plan.Down(c.A).DistanceTo(q).Mm() < 1))).OfType<XYZ>().Where(q =>
                    q.DistanceTo(p) <= snap).MinBy(q => q.DistanceTo(p)) ?? p;
            (w.A, w.B) = (End(w.WasA), End(w.WasB));
        }

        var beams = bars.Where(b => !b.IsColumn && b.Flat).Select(b => (Bar: b, b.A, b.B)).ToList();
        foreach (var (b, a0, b0) in beams)
        {
            XYZ End(XYZ p)
            {
                var (at, way) = (Plan.Down(p), (Plan.Down(a0), Plan.Down(b0)));
                XYZ? Nearest(IEnumerable<XYZ?> all) => all.OfType<XYZ>().Where(q => q.DistanceTo(at) <= snap).MinBy(q => q.DistanceTo(at));
                var found = Nearest(posts.Where(c => c.A.Z - snap <= p.Z && p.Z <= c.B.Z + snap).Select(c => Plan.Down(c.A)))
                    ?? Nearest(walls.Where(w => w.Middle is null && w.Low - snap <= p.Z && p.Z <= w.High + snap).Select(w => Cross(way.Item1, way.Item2, w.A, w.B, snap)))
                    ?? Nearest(beams.Where(o => o.Bar != b && o.Bar.Middle is null
                        && Math.Abs(o.A.Z - p.Z).Mm() < 1).Select(o => Cross(way.Item1, way.Item2, Plan.Down(o.A), Plan.Down(o.B), snap)
                        ?? InLine(b.Real.Id.Value, way.Item1, way.Item2, at, o.Bar.Real.Id.Value, Plan.Down(o.A), Plan.Down(o.B))));
                return found is null ? p : Up(found, p.Z);
            }
            (b.A, b.B) = (End(a0), End(b0));
        }

        // What goes up aslant comes to a column in its own height, and the column reaches up to it.
        var nodes = bars.Where(b => b.IsColumn || b.Flat).SelectMany(b => new[] { b.A, b.B }).ToList();
        foreach (var b in bars.Where(b => !b.IsColumn && !b.Flat))
        {
            XYZ End(XYZ p)
            {
                if (nodes.Where(q => q.DistanceTo(p) <= snap).MinBy(q => q.DistanceTo(p)) is { } node) return node;
                if (posts.Where(c => Plan.Down(c.A).DistanceTo(Plan.Down(p)) <= snap && c.A.Z - snap <= p.Z
                    && p.Z <= c.B.Z + snap).MinBy(c => Plan.Down(c.A).DistanceTo(Plan.Down(p))) is not { } post) return p;
                if (Math.Abs(p.Z - post.B.Z) <= snap) post.B = Up(post.B, p.Z);
                return Up(post.A, p.Z);
            }
            (b.A, b.B) = (End(b.A), End(b.B));
        }
    }

    static XYZ Foot(XYZ p, XYZ a, XYZ b) => (b - a).Normalize() is var way ? a + way * (p - a).DotProduct(way) : p;

    /// <summary>Where the lines of the two cross, when that is not further than the snap from the second one. Null when they go side by side.</summary>
    static XYZ? Cross(XYZ a, XYZ b, XYZ c, XYZ d, double snap)
    {
        if (a.DistanceTo(b).Mm() < 1 || c.DistanceTo(d).Mm() < 1) return null;
        XYZ u = (b - a).Normalize(), v = (d - c).Normalize();
        var turn = u.X * v.Y - u.Y * v.X;
        if (Math.Abs(turn) < 0.05) return null;
        var at = c + v * (((c.X - a.X) * u.Y - (c.Y - a.Y) * u.X) / turn);
        return (at - c).DotProduct(v) is var t && t >= -snap && t <= c.DistanceTo(d) + snap ? at : null;
    }

    /// <summary>Two that follow each other on one line: the later one comes to the end of the earlier.</summary>
    static XYZ? InLine(long own, XYZ a, XYZ b, XYZ end, long other, XYZ c, XYZ d)
    {
        if (own < other || Foot(c, a, b).DistanceTo(c).Mm() > 1 || Foot(d, a, b).DistanceTo(d).Mm() > 1) return null;
        return c.DistanceTo(end) < d.DistanceTo(end) ? c : d;
    }

    /// <summary>Sides that run beside a wall or a beam come to its axis, and the corners go where the sides then meet.</summary>
    static Figure Drawn(Figure figure, List<(XYZ A, XYZ B)> lines, double snap)
    {
        var sides = figure.Sides;
        (XYZ A, XYZ B)? Axis(Curve side)
        {
            if (side is not Line) return null;
            XYZ a = side.GetEndPoint(0), b = side.GetEndPoint(1), way = (b - a).Normalize(), middle = (a + b) / 2;
            double Shared((XYZ A, XYZ B) l) => Math.Min(a.DistanceTo(b), Math.Max((l.A - a).DotProduct(way), (l.B - a).DotProduct(way))) - Math.Max(0,
                Math.Min((l.A - a).DotProduct(way), (l.B - a).DotProduct(way)));
            return lines.Where(l => l.A.DistanceTo(l.B).Mm() > 1 && Math.Abs((l.B - l.A).Normalize().DotProduct(way)) > 0.9998 && Foot(middle, l.A, l.B).DistanceTo(middle) <= snap
                && Shared(l) >= 0.3 * Math.Min(a.DistanceTo(b), l.A.DistanceTo(l.B)))
                .Cast<(XYZ A, XYZ B)?>().MinBy(l => Foot(middle, l!.Value.A, l.Value.B).DistanceTo(middle));
        }
        var axes = sides.Select(Axis).ToList();
        if (axes.All(x => x is null)) return figure;
        int n = sides.Count;
        var corners = Enumerable.Range(0, n).Select(i =>
        {
            var (was, before, after) = (sides[i].GetEndPoint(0), (i + n - 1) % n, i);
            (XYZ A, XYZ B)? Line(int k) => axes[k] ?? (sides[k] is Line ? (sides[k].GetEndPoint(0), sides[k].GetEndPoint(1)) : null);
            var at = Line(before) is { } p && Line(after) is { } q && Cross(p.A, p.B, q.A, q.B, double.MaxValue / 4) is { } met ? met : (axes[after] ?? axes[before]) is { } one
                ? Foot(was, one.A, one.B) : was;
            return at.DistanceTo(was) <= snap * 2 ? at : was;
        }).ToList();
        if (Enumerable.Range(0, n).Any(i => corners[i].DistanceTo(corners[(i + 1) % n]).Mm() < 1)) return figure;
        try { return Figure.Asked(Enumerable.Range(0, n).Select(i => sides[i] is Arc ? new[] { corners[i].X.Mm(), corners[i].Y.Mm(), Figure.Json(sides, 0)[i]!.AsArray()[2]!.GetValue<double>() }
            : [corners[i].X.Mm(), corners[i].Y.Mm()]).ToList(), 0, ""); }
        // Drawn so, the sides would cross: the slab stays as it is, and what does not meet is told.
        catch (Refusal) { return figure; }
    }

    // ---- What has come of it

    static JsonObject Told(Work work, List<(Element Real, JobStep Step, double Moved)> made, List<(Element E, string Why)> skipped, int holes, int tiny, double snap, List<string> also)
    {
        var (doc, missed, free, seen) = (work.Doc, new JsonArray(), new JsonArray(), new HashSet<(ElementId, ElementId, double)>());
        var rows = made.Select(m => (m.Real, Of: doc.GetElement(m.Step.Element), m.Moved)).ToList();
        foreach (var (real, of, _) in rows)
        {
            var points = of is AnalyticalMember bar ? [bar.GetCurve().GetEndPoint(0), bar.GetCurve().GetEndPoint(1)]
                : of is AnalyticalPanel panel && real is Wall ? panel.GetOuterContour().Select(c => c.Evaluate(0.5, true)).ToList() : new List<XYZ>();
            foreach (var p in points)
            {
                var (met, near) = AnalyticalNodes.At(doc, p, of.Id, Math.Max(AnalyticalNodes.Beside, 2 * snap.Mm()));
                if (met.Count > 0) continue;
                var row = new JsonObject { ["element"] = work.NameOf(real), ["at_mm"] = Facts.Mm(p) };
                if (near is not { } by || real is Wall) { if (real is not Wall) free.Add((JsonNode)row); continue; }
                // Two ends that miss each other are one gap.
                seen.Add((of.Id, by.E.Id, Math.Round(by.Mm, 1)));
                if (seen.Contains((by.E.Id, of.Id, Math.Round(by.Mm, 1)))) continue;
                (row["misses"], row["by_mm"]) = (work.NameOf(AnalyticalKind.Real(by.E).FirstOrDefault() ?? by.E), Math.Round(by.Mm, 1));
                missed.Add((JsonNode)row);
            }
        }
        if (missed.Count > 0) also.Add($"Nodes did not meet in {missed.Count} places: see not_joined. Raise snap_mm or fix these members");
        if (tiny > 0) also.Add($"Small openings not carried over: {tiny}");
        also.Add("There are no supports, releases or loads in the model yet: support, analytical_member.change (start_free, end_free), load_…");
        var moved = rows.Where(r => r.Moved > 1).OrderByDescending(r => r.Moved).ToList();
        return new()
        {
            ["bars"] = rows.Count(r => r.Of is AnalyticalMember), ["panels"] = rows.Count(r => r.Of is AnalyticalPanel), ["openings"] = holes,
            ["moved"] = new JsonArray(moved.Take(50).Select(r => (JsonNode)new JsonObject { ["element"] = work.NameOf(r.Real), ["by_mm"] = Math.Round(r.Moved, 1) }).ToArray()),
                ["moved_count"] = moved.Count,
            ["not_joined"] = missed, ["free_ends"] = free,
            ["skipped"] = new JsonArray(skipped.Take(50).Select(s => (JsonNode)new JsonObject { ["element"] = work.NameOf(s.E), ["why"] = s.Why }).ToArray()), ["skipped_count"] = skipped.Count,
        };
    }
}
