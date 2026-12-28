using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Where an element is, by the points that define it.</summary>
static class Place
{
    /// <summary>The point of a point element, both ends of a line element, corners of an opening, or else the two corners of the box.</summary>
    public static XYZ[] Points(Element e) => e.Location switch
    {
        LocationPoint p => [p.Point],
        LocationCurve { Curve.IsBound: true } c => [c.Curve.GetEndPoint(0), c.Curve.GetEndPoint(1)],
        _ when e is Opening { IsRectBoundary: true } o => [.. o.BoundaryRect],
        _ when e is Opening o => o.BoundaryCurves.Cast<Curve>().Select(c => c.GetEndPoint(0)).ToArray(),
        _ => e.get_BoundingBox(null) is { } box ? [box.Min, box.Max] : [],
    };

    /// <summary>Refuses what has no place of its own and says by what it is changed instead.</summary>
    public static XYZ[] Require(Work work, Element e, string at)
    {
        var instead = e switch
        {
            Level => "level height is changed by level.change",
            Grid => "a grid line is changed by grid.change",
            View => "a view on a sheet is moved by sheet_view.change, a section line by section_view.change",
            CurveElement when work.Things.InSketch(e) => "this is a sketch line, the outline of the element itself is changed",
            _ when e.Category?.BuiltInCategory.ToString().EndsWith("CenterLine", StringComparison.Ordinal) == true => "this is a centerline, the MEP segment itself is moved",
            _ => null,
        };
        if (instead is null && Points(e) is { Length: > 0 } points) return points;
        throw new Refusal("not_supported", $"'{work.Words(e)}' has no position of its own" + (instead is null ? "" : $": {instead}"), at);
    }

    public static bool Near(XYZ a, XYZ b) => a.DistanceTo(b) <= Sheet.LengthTolerance.Ft();
    public static bool Same(XYZ[] a, XYZ[] b) => a.Length == b.Length && a.Zip(b).All(x => Near(x.First, x.Second));
    public static JsonArray Json(XYZ[] points) => new(points.Select(p => (JsonNode)Facts.Mm(p)).ToArray());
}

sealed class MoveElement : EditCommand
{
    public override string Name => "element.move";
    public override string Title => "Move: from point to point or by a vector from the expected place";
    public override string Synonyms => "line up with a grid line, line the wall up, "
        + "move, shift, nudge, relocate, raise, lower, align, align walls, "
        + "move furniture, move wall, against the wall";
    public override Field[] Fields =>
    [
        One,
        Field.Numbers("from_mm", 3, "Where the element is now [x, y, z], mm: its point, the start of its line or the lower corner of its bounding box"),
        Field.Numbers("to_mm", 3, "Where it must be [x, y, z], mm") with { Optional = true },
        Field.Numbers("by_mm", 3, "Or how far to move it [x, y, z], mm") with { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        if (a.Has("to_mm") == a.Has("by_mm")) throw new Refusal("bad_args", "Exactly one of to_mm and by_mm is needed", a.Where("to_mm"));
        // What cannot be moved at all is said before asking a person for permission to move it.
        var before = Place.Require(edit.Work, Any(edit, a), a.Where("element"));
        var e = Editable(edit, a);
        var name = edit.Work.Words(e);
        var from = a.Point3("from_mm");
        var vector = a.Has("to_mm") ? a.Point3("to_mm") - from : a.Point3("by_mm");
        var at = Facts.Position(e)?.At ?? before[0];
        var already = Place.Near(at, from + vector);
        if (!already && !Place.Near(at, from))
            throw new Refusal("moved_already", $"'{name}' is not at the place it was said to move from. Read its place again", a.Where("from_mm"), new JsonObject { ["expected"] = Facts.Mm(from), ["now"] = Facts.Mm(at) });
        var expected = already ? before : before.Select(p => p + vector).ToArray();
        if (!already)
        {
            Unpinned(edit.Work, e, a.Where("element"));
            edit.Do(Title, () => ElementTransformUtils.MoveElements(edit.Doc, ElementKind.Whole(e), vector));
        }
        edit.Prove(e.Id, "place", now =>
        {
            var got = now is null ? [] : Place.Points(now);
            if (!Place.Same(expected, got)) throw Mismatch($"Place of '{name}'", a.At, Place.Json(expected), Place.Json(got));
        });
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(e), ["was_mm"] = Facts.Mm(at), ["now_mm"] = Facts.Mm(Facts.Position(e)?.At ?? Place.Points(e)[0]), ["already"] = already });
    }
}

sealed class RotateElement : EditCommand
{
    public override string Name => "element.rotate";
    public override string Title => "Rotate in plan to a given angle around its own point (a line, around its middle)";
    public override string Synonyms => "rotate, rotation, turn, turn to angle, rotate furniture, turn around 180, rotate building in plan";
    public override Field[] Fields => [One, new("angle_deg", Kind.Number, "What the angle must become, degrees counterclockwise from the X axis") { Min = -360, Max = 360 }, OverHand];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var e = Editable(edit, a);
        var name = edit.Work.Words(e);
        var was = Facts.Angle(e) ?? throw new Refusal("not_supported", $"'{name}' has no angle in plan", a.Where("element"));
        var target = Facts.Turn(a.Number("angle_deg"));
        var pivot = Pivot(e);
        var turn = Difference(target, was);
        var already = Math.Abs(turn) <= 0.001;
        if (!already)
        {
            Unpinned(edit.Work, e, a.Where("element"));
            edit.Do(Title, () => ElementTransformUtils.RotateElements(edit.Doc, ElementKind.Whole(e), Line.CreateBound(pivot, pivot + XYZ.BasisZ), turn * Math.PI / 180));
        }
        edit.Prove(e.Id, "angle", now =>
        {
            var got = now is null ? null : Facts.Angle(now);
            if (got is not { } g || Math.Abs(Difference(target, g)) > 0.001) throw Mismatch($"Angle of '{name}'", a.Where("angle_deg"), target, got);
        });
        if (!Place.Near(pivot, Pivot(e))) throw Mismatch($"Rotation center of '{name}'", a.At, Facts.Mm(pivot), Facts.Mm(Pivot(e)));
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(e), ["was_deg"] = Wire.Tidy(was), ["now_deg"] = Wire.Tidy(Facts.Angle(e)!.Value), ["already"] = already });
    }

    static double Difference(double to, double from) => Facts.Turn(to - from + 180) - 180;

    static XYZ Pivot(Element e) => e.Location is LocationCurve c ? (c.Curve.GetEndPoint(0) + c.Curve.GetEndPoint(1)) / 2 : ((LocationPoint)e.Location).Point;
}

sealed class MirrorElement : EditCommand
{
    public override string Name => "element.mirror";
    public override string Title => "Mirror in place about a vertical plane through two points of the plan";
    public override string Synonyms => "mirror, flip, mirrored copy, mirror apartment, mirror section, symmetrical, mirror layout, "
        + "symmetric about an axis";
    public override Field[] Fields =>
    [
        One,
        Field.Numbers("from_mm", 3, "Where the element is now [x, y, z], mm: its point or either end of its line"),
        new("axis_start_mm", Kind.Point, "First point of the mirror axis [x, y], mm"),
        new("axis_end_mm", Kind.Point, "Second point of the axis [x, y], mm"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var before = Place.Require(edit.Work, Any(edit, a), a.Where("element"));
        var e = Editable(edit, a);
        var name = edit.Work.Words(e);
        NotNested(edit.Work, e, a.Where("element"));
        XYZ start = Plan.At(a.Point("axis_start_mm")), along = Plan.At(a.Point("axis_end_mm")) - start;
        if (along.GetLength().Mm() < 1) throw new Refusal("bad_args", "The two points of the axis coincide", a.Where("axis_end_mm"));
        var normal = XYZ.BasisZ.CrossProduct(along.Normalize());
        XYZ Image(XYZ p) => p - normal * (2 * (p - start).DotProduct(normal));
        var from = a.Point3("from_mm");
        if (Place.Near(from, Image(from))) throw new Refusal("on_axis", "The named point lies on the axis: a repeated request cannot be told from the first. Name the other end or another axis", a.Where("from_mm"));
        var points = e.Location is LocationPoint or LocationCurve ? before : [before[0]];
        var here = points.Any(p => Place.Near(p, from));
        var already = !here && points.Any(p => Place.Near(p, Image(from)));
        if (!here && !already)
            throw new Refusal("moved_already", $"'{name}' is not at the expected place. Read its place again", a.Where("from_mm"), new JsonObject { ["expected"] = Facts.Mm(from), ["now"] = Place.Json(before) });
        var expected = already ? before : Images(e, before, Image);
        if (!already)
        {
            Unpinned(edit.Work, e, a.Where("element"));
            if (!ElementTransformUtils.CanMirrorElement(edit.Doc, e.Id)) throw new Refusal("not_supported", $"Revit does not mirror '{name}'", a.Where("element"));
            try { edit.Do(Title, () => ElementTransformUtils.MirrorElements(edit.Doc, ElementKind.Whole(e), Plane.CreateByNormalAndOrigin(normal, start), false)); }
            // Revit says something about lines on a face, from which nobody would know what to do.
            catch (Refusal r) when (e is HostObject && SplitFaceKind.Splitters(e) is { Count: > 0 } zones)
            {
                var all = string.Join(", ", zones.Select(z => $"'{edit.Work.NameOf(z)}'"));
                throw new Refusal(r.Code, $"Revit does not mirror '{name}' together with the sweep and reveal zones: {all}. Delete them, mirror and draw them again. {r.Message}", a.Where("element"));
            }
        }
        edit.Prove(e.Id, "place", now =>
        {
            var got = now is null ? [] : Place.Points(now);
            // Revit may swap the ends of a mirrored line.
            if (!Place.Same(expected, got) && !Place.Same(expected, got.Reverse().ToArray())) throw Mismatch($"Place of '{name}' after mirroring", a.At, Place.Json(expected), Place.Json(got));
        });
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(e), ["was_mm"] = Place.Json(before), ["now_mm"] = Place.Json(Place.Points(e)), ["already"] = already });
    }

    /// <summary>Points of the mirrored element. The corners of a box stay the lowest and the highest ones.</summary>
    static XYZ[] Images(Element e, XYZ[] points, Func<XYZ, XYZ> image)
    {
        var p = points.Select(image).ToArray();
        if (e.Location is LocationPoint or LocationCurve) return p;
        return [new(Math.Min(p[0].X, p[1].X), Math.Min(p[0].Y, p[1].Y), p[0].Z), new(Math.Max(p[0].X, p[1].X), Math.Max(p[0].Y, p[1].Y), p[1].Z)];
    }
}
