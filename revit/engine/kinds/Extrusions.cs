using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A roof by its section: the line of its top, led straight aside.</summary>
sealed class RoofExtrusionKind : ElementKind
{
    public override string Name => "roof_extrusion";
    public override string Group => "roofs";
    public override string Title => "roof by extrusion: the top line in section, extruded sideways in a straight line: vault, sawtooth, wave, canopy";
    public override string Synonyms => "arched roof, semicircular roof, canopy, arc roof, barrel roof, vaulted roof, entrance canopy, extruded roof";
    public override bool Is(Element e) => e is ExtrusionRoof;
    public override Field[] Fields =>
    [
        Field.Ref<RoofType>("type", "Roof type"), Field.Ref<Level>("level", "Level from which heights are measured") with { Moves = true },
        new("start_mm", Kind.Point, "Position in plan under the first point of the line: roof corner [x, y], mm") { Moves = true },
        new("direction_deg", Kind.Number, "Direction of the line in plan, degrees: 0 along X, 90 along Y") { Min = -360, Max = 360, Moves = true },
        Field.Mm("length_mm", "How far the roof is extruded sideways, to the left of the line direction", 1, 1e6),
        new("profile", Kind.List, "Top of the roof in section along the line direction, point by point. The type thickness lies below it")
        {
            Item =
            [
                Field.Mm("along_mm", "How far the point is beyond the first; 0 for the first"), Field.Mm("up_mm", "Height of the point above the level"),
                Field.Mm("bulge_mm", "An arc runs to the next point: its middle is this much above the straight line between them, negative is below; 0: no arc") with { Optional = true, Otherwise = 0 },
            ],
        },
    ];

    /// <summary>The roof as it stands: over what corner its line begins and where it leads, the line in order, and how far aside the roof goes, feet.</summary>
    readonly record struct Shape(Way Start, List<(ModelCurve Drawn, Curve Line)> Top, double Front, double Length)
    {
        public static Shape Of(ExtrusionRoof roof)
        {
            var rest = roof.GetProfile().Cast<ModelCurve>().ToList();
            var normal = rest[0].SketchPlane.GetPlane().Normal;
            var ahead = normal.CrossProduct(XYZ.BasisZ);
            double Parameter(BuiltInParameter which) => roof.get_Parameter(which).AsDouble();
            double from = Parameter(BuiltInParameter.EXTRUSION_START_PARAM), to = Parameter(BuiltInParameter.EXTRUSION_END_PARAM), front = Math.Min(from, to);
            static bool Same(XYZ a, XYZ b) => a.DistanceTo(b).Mm() <= Sheet.LengthTolerance;
            var ends = rest.SelectMany(c => new[] { c.GeometryCurve.GetEndPoint(0), c.GeometryCurve.GetEndPoint(1) }).ToList();
            // Its curves lie in any order. The line begins at that of its two free ends which is less far.
            var first = ends.Where(p => ends.Count(q => Same(p, q)) == 1).MinBy(p => p.DotProduct(ahead)) ?? throw new Refusal("not_supported", "The roof top line is closed");
            var top = new List<(ModelCurve, Curve)>();
            for (var at = first; rest.Count > 0; at = top[^1].Item2.GetEndPoint(1))
            {
                var next = rest.FirstOrDefault(c => Same(c.GeometryCurve.GetEndPoint(0), at) || Same(c.GeometryCurve.GetEndPoint(1), at)) ?? throw new Refusal("not_supported", "The roof top line is broken");
                rest.Remove(next);
                top.Add((next, Same(next.GeometryCurve.GetEndPoint(0), at) ? next.GeometryCurve : next.GeometryCurve.CreateReversed()));
            }
            var corner = first + normal * front;
            return new(new(new(corner.X, corner.Y, 0), ahead), top, front, Math.Abs(to - from));
        }
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (shape, level) = (Shape.Of((ExtrusionRoof)e), LevelOf(e));
        double zero = level?.ProjectElevation ?? 0;
        (double Along, double Up) At(XYZ p) => (shape.Start.To(p).Ahead, (p.Z - zero).Mm());
        JsonNode Point(XYZ p, double bulge) => new JsonObject { ["along_mm"] = At(p).Along, ["up_mm"] = At(p).Up, ["bulge_mm"] = bulge };
        double Bulge(Curve c)
        {
            if (c is Line) return 0;
            var ((x, y), (u, v), (m, n)) = (At(c.GetEndPoint(0)), At(c.GetEndPoint(1)), At(c.Evaluate(0.5, true)));
            return Wire.Tidy(((n - (y + v) / 2) * (u - x) - (m - (x + u) / 2) * (v - y)) / Math.Sqrt((u - x) * (u - x) + (v - y) * (v - y)));
        }
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["level"] = level?.UniqueId, ["start_mm"] = Plan.Point(shape.Start.At), ["direction_deg"] = shape.Start.Degrees, ["length_mm"] = shape.Length.Mm(),
            ["profile"] = shape.Top.Any(t => t.Line is not (Line or Arc)) ? "the top line has curves that are neither straight lines nor circular arcs"
                : new JsonArray([.. shape.Top.Select(t => Point(t.Line.GetEndPoint(0), Bulge(t.Line))), Point(shape.Top[^1].Line.GetEndPoint(1), 0)]),
        };
    }

    static Level? LevelOf(Element e) => e.Document.GetElement(e.get_Parameter(BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM).AsElementId()) as Level;

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM, BuiltInParameter.EXTRUSION_START_PARAM, BuiltInParameter.EXTRUSION_END_PARAM, BuiltInParameter.EXTRUSION_LENGTH, BuiltInParameter.EXTRUSION_DEPTH_PARAM];

    /// <summary>The asked line over the front edge of the roof.</summary>
    static List<Curve> Asked(Work work, Args a)
    {
        var (way, zero) = (Way.Of(a), work.Get<Level>(a, "level").ProjectElevation);
        var points = a.List("profile").Select(p => (X: p.Number("along_mm"), Y: p.Number("up_mm"), Bulge: p.Number("bulge_mm"), p.At)).ToList();
        XYZ At(double along, double up) => way.Off(along, 0) + XYZ.BasisZ * (zero + up.Ft());
        if (points.Count < 2) throw new Refusal("bad_args", "The line needs at least two points", a.Where("profile"));
        if (Math.Abs(points[0].X) > Sheet.LengthTolerance) throw new Refusal("bad_args", "The first point of the line is above start_mm: its along_mm is 0", points[0].At);
        if (points[^1].X <= 0) throw new Refusal("bad_args", "The line runs along direction_deg: the last point must be beyond the first", points[^1].At);
        if (points[^1].Bulge != 0) throw new Refusal("bad_args", "There is no line after the last point, and no arc either", points[^1].At);
        var line = points.Zip(points.Skip(1), (p, q) =>
        {
            double x = q.X - p.X, y = q.Y - p.Y, long_ = Math.Sqrt(x * x + y * y);
            if (long_ < 1) throw new Refusal("bad_args", "The point coincides with the previous one", q.At);
            return p.Bulge == 0 ? (Curve)Line.CreateBound(At(p.X, p.Y), At(q.X, q.Y)) : Arc.Create(At(p.X, p.Y), At(q.X, q.Y), At((p.X + q.X) / 2 - y / long_ * p.Bulge, (p.Y + q.Y) / 2 + x / long_ * p.Bulge));
        }).ToList();
        for (int i = 0; i < line.Count; i++)
            for (int j = i + 2; j < line.Count; j++)
                if (line[i].Intersect(line[j]) != SetComparisonResult.Disjoint) throw new Refusal("bad_args", $"The line crosses itself: the piece after point {j} and the piece after point {i}, counting from 0", points[j].At);
        return line;
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, way, top) = (work.Doc, Way.Of(a), new CurveArray());
        foreach (var line in Asked(work, a)) top.Append(line);
        var view = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<View>().FirstOrDefault(v => !v.IsTemplate) ?? throw new Refusal("not_supported", "To draw the roof line, Revit needs at least one plan", a.At);
        // The roof goes where the normal of its plane looks: to the left. It needs the plane only to begin with.
        var plane = doc.Create.NewReferencePlane(way.At, way.Off(1000, 0), XYZ.BasisZ, view);
        try
        {
            var roof = work.Stage.Put(doc.Create.NewExtrusionRoof(top, plane, work.Get<Level>(a, "level"), work.Get<RoofType>(a, "type"), 0, a.Number("length_mm").Ft()));
            doc.Delete(plane.Id);
            return roof;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new Refusal("revit_refused", "Revit does not accept such a top line", a.Where("profile")); }
    }

    /// <summary>Within the same roof, while its line has as many pieces of the same sorts. More of them Revit does not let be drawn into it.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var (doc, roof, shape) = (work.Doc, (ExtrusionRoof)e, Shape.Of((ExtrusionRoof)e));
        List<Curve>? asked = a.AnyNew("profile", "level") ? Asked(work, a) : null;
        if (asked is not null && !asked.Select(c => c.GetType()).SequenceEqual(shape.Top.Select(t => t.Line.GetType()))) return false;
        if (a.New("type")) roof.RoofType = work.Get<RoofType>(a, "type");
        if (a.New("level")) roof.Set(BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (a.New("length_mm")) roof.Set(BuiltInParameter.EXTRUSION_END_PARAM, shape.Front + a.Number("length_mm").Ft(), a.Where("length_mm"));
        if (a.AnyNew("start_mm", "direction_deg"))
        {
            var (was, to) = (shape.Start, Way.Of(a));
            ElementTransformUtils.RotateElement(doc, roof.Id, Line.CreateUnbound(was.At, XYZ.BasisZ), to.Radians - was.Radians);
            ElementTransformUtils.MoveElement(doc, roof.Id, to.At - was.At);
            doc.Regenerate();
        }
        if (asked is null) return true;
        // The line is drawn on its plane, and the roof may begin away from that.
        var back = Transform.CreateTranslation(Way.Of(a).Left * -shape.Front);
        foreach (var ((drawn, _), line) in shape.Top.Zip(asked)) drawn.SetGeometryCurve(line.CreateTransformed(back), false);
        return true;
    }

    /// <summary>That the roof is there: how high it is over the middle of every piece of the line, looked at halfway along the roof, or beside it where a shaft goes through.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        // A glazed roof has no body, only panels.
        if (work.Get<RoofType>(a, "type").GetCompoundStructure() is null) return;
        double zero = work.Get<Level>(a, "level").ProjectElevation;
        foreach (var (line, i) in Asked(work, a).Select((c, i) => (c, i)))
        {
            XYZ from = line.GetEndPoint(0), to = line.GetEndPoint(1), middle = line.Evaluate(0.5, true);
            if (new XYZ(to.X - from.X, to.Y - from.Y, 0).GetLength().Mm() < 1) continue;
            var there = new[] { 0.5, 0.3, 0.7, 0.1, 0.9 }.Select(t => Plan.Heights(e, middle + Way.Of(a).Left * (a.Number("length_mm").Ft() * t)).ToList()).FirstOrDefault(h => h.Count > 0) ?? [zero];
            double asked = (middle.Z - zero).Mm(), got = (there.MinBy(z => Math.Abs(z - middle.Z)) - zero).Mm();
            s.Add($"profile[{i}].middle_up_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
        }
    }
}
