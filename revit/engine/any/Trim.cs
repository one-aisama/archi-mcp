using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>Editing of what is defined by a straight line: walls, beams, braces, ducts, pipes, model and detail lines.</summary>
abstract class LineCommand : EditCommand
{
    protected static Line Straight(Edit edit, Element e, string at) =>
        e is not Grid && e.Location is LocationCurve { Curve: Line { IsBound: true } line } ? line
        : throw new Refusal("not_supported", $"'{edit.Work.Words(e)}' is not defined by a straight segment. Grid lines are changed with grid.change, arcs with their own commands", at);

    protected static void Set(Element e, XYZ a, XYZ b, bool rejoin = true)
    {
        var line = Line.CreateBound(a, b);
        if (e is CurveElement drawn) { drawn.SetGeometryCurve(line, true); return; }
        var at = (LocationCurve)e.Location;
        // Revit draws a joined end back to its neighbour, so an end that moves is let go for the moment of the move.
        var held = new[] { 0, 1 }.Where(end => !Place.Near(at.Curve.GetEndPoint(end), line.GetEndPoint(end))
            && (e is Wall w ? WallUtils.IsWallJoinAllowedAtEnd(w, end) : e is FamilyInstance { Location: LocationCurve } f && Framing(f) && StructuralFramingUtils.IsJoinAllowedAtEnd(f, end))).ToList();
        foreach (var end in held) Join(e, end, false);
        at.Curve = line;
        if (rejoin) foreach (var end in held) Join(e, end, true);
    }

    static bool Framing(Element e) => e.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFraming;

    static void Join(Element e, int end, bool allow)
    {
        if (e is Wall w) { if (allow) WallUtils.AllowWallJoinAtEnd(w, end); else WallUtils.DisallowWallJoinAtEnd(w, end); }
        else if (allow) StructuralFramingUtils.AllowJoinAtEnd((FamilyInstance)e, end);
        else StructuralFramingUtils.DisallowJoinAtEnd((FamilyInstance)e, end);
    }

    /// <summary>After the batch the element must still run between these points; Revit may draw an end to a neighbour.</summary>
    protected static void Runs(Edit edit, Element e, XYZ a, XYZ b)
    {
        var (words, at) = (edit.Work.Words(e), edit.Args.At);
        edit.Prove(e.Id, "line", now =>
        {
            var got = now is null ? [] : Place.Points(now);
            if (!Place.Same([a, b], got) && !Place.Same([b, a], got))
                throw Mismatch($"Ends of '{words}' (Revit may have pulled an end to a neighbor: disallow join at that end)", at, Place.Json([a, b]), Place.Json(got));
        });
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(e), ["start_mm"] = Facts.Mm(a), ["end_mm"] = Facts.Mm(b) });
    }

    /// <summary>A copy made here is our own work under its own number.</summary>
    protected static void Cloned(Edit edit, Element e, string? id)
    {
        edit.Work.Stage.Put(e);
        var kind = ElementKind.For(e);
        edit.Work.Saw(e, id, kind, kind?.TryRead(edit.Work, e));
        edit.Outcome.Own.Add(e.Id);
    }

    /// <summary>Where two lines of the plan cross, at the height of the first one.</summary>
    protected static XYZ Cross(Edit edit, Line first, Line second, string at)
    {
        XYZ p = first.GetEndPoint(0), r = first.GetEndPoint(1) - p, q = second.GetEndPoint(0), s = second.GetEndPoint(1) - q;
        var det = r.X * s.Y - r.Y * s.X;
        if (Math.Abs(det) < 1e-9 * Math.Max(1, r.GetLength() * s.GetLength())) throw new Refusal("bad_args", "The lines are parallel and do not intersect", at);
        var t = ((q.X - p.X) * s.Y - (q.Y - p.Y) * s.X) / det;
        return p + r * t;
    }

    /// <summary>Moves the end nearer to the point there, keeping the slope of the line.</summary>
    protected void Reach(Edit edit, Element e, Line line, XYZ point)
    {
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1), along = b - a;
        var flat = along.X * along.X + along.Y * along.Y;
        if (flat < 1e-9) throw new Refusal("not_supported", $"'{edit.Work.Words(e)}' is vertical", edit.Args.At);
        var t = ((point.X - a.X) * along.X + (point.Y - a.Y) * along.Y) / flat;
        var target = a + along * t;
        var start = t < 0.5;
        if (Place.Near(target, start ? a : b)) return;
        if (target.DistanceTo(start ? b : a) < 1.0.Ft()) throw new Refusal("bad_args", $"Nothing will be left of '{edit.Work.Words(e)}'", edit.Args.At);
        var (from, to) = start ? (target, b) : (a, target);
        Unpinned(edit.Work, e, edit.Args.At);
        edit.Do(Title, () => Set(e, from, to));
        Runs(edit, e, from, to);
    }
}

sealed class CornerElements : LineCommand
{
    public override string Name => "element.corner";
    public override string Title => "Trim or extend two segments to a common corner: each moves the end nearest to the intersection";
    public override string Synonyms => "bring into a corner, trim to corner, join walls at a corner, close corner, walls do not meet at corner, extend to corner";
    public override Field[] Fields => [One, new("with", Kind.Text, "Second segment: id in the project, uid or Revit id"), OverHand];

    protected override void Apply(Edit edit)
    {
        var first = Editable(edit, edit.Args);
        var second = Editable(edit, Args.Of(Fields, new JsonObject { ["element"] = edit.Args.Text("with") }, edit.Args.At));
        Line a = Straight(edit, first, edit.Args.Where("element")), b = Straight(edit, second, edit.Args.Where("with"));
        var corner = Cross(edit, a, b, edit.Args.Where("with"));
        Reach(edit, first, a, corner);
        Reach(edit, second, b, corner);
    }
}

sealed class ExtendElements : LineCommand
{
    public override string Name => "element.extend";
    public override string Title => "Extend or trim segments to the line of another element (wall, beam, line, grid)";
    public override string Synonyms => "cut back the rafters, "
        + "extend to, trim, trim by, shorten, lengthen to, trim wall to neighbor, extend wall, wall does not reach, "
        + "extend beam, trim wall, lengthen";
    public override Field[] Fields => [Many, new("to", Kind.Text, "To which element: id in the project, uid, Revit id or grid name"), OverHand];

    protected override void Apply(Edit edit)
    {
        var name = edit.Args.Text("to");
        var target = edit.Work.Find(name, typeof(Element), at: edit.Args.Where("to")) ?? edit.Work.Find(name, typeof(Grid), at: edit.Args.Where("to"))
            ?? (long.TryParse(name, out var number) ? edit.Doc.GetElement(new ElementId(number)) : null) ?? throw new Refusal("not_found", $"There is no element '{name}' in the model", edit.Args.Where("to"));
        var edge = (target is Grid grid ? grid.Curve : (target.Location as LocationCurve)?.Curve) as Line
            ?? throw new Refusal("not_supported", $"'{edit.Work.Words(target)}' has no straight line", edit.Args.Where("to"));
        foreach (var e in Editables(edit))
        {
            var line = Straight(edit, e, edit.Args.Where("elements"));
            Reach(edit, e, line, Cross(edit, line, edge, edit.Args.Where("to")));
        }
    }
}

sealed class OffsetElement : LineCommand
{
    public override string Name => "element.offset";
    public override string Title => "Move a segment parallel by a distance or make a copy there";
    public override string Synonyms => "offset, parallel copy, shift";
    public override Field[] Fields =>
    [
        One, Field.Mm("distance_mm", "Distance in plan: plus is to the left looking from start to end"),
        new("new_id", Kind.Text, "Id of the copy: with it the original stays in place and a copy is put parallel to it") { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var id = edit.Args.TextOr("new_id");
        var e = id is null ? Editable(edit, edit.Args) : Any(edit, edit.Args);
        var line = Straight(edit, e, edit.Args.Where("element"));
        var along = line.Direction;
        var left = new XYZ(-along.Y, along.X, 0);
        if (left.GetLength() < 1e-9) throw new Refusal("not_supported", "A vertical segment is not offset in plan: element.move", edit.Args.Where("element"));
        var vector = left.Normalize() * edit.Args.Number("distance_mm").Ft();
        if (vector.GetLength().Mm() < 1) throw new Refusal("bad_args", "The distance is less than a millimeter", edit.Args.Where("distance_mm"));
        XYZ a = line.GetEndPoint(0) + vector, b = line.GetEndPoint(1) + vector;
        if (id is null)
        {
            // Not repeatable by itself: a second run would move it once more, as moving by a vector does.
            Unpinned(edit.Work, e, edit.Args.Where("element"));
            edit.Do(Title, () => ElementTransformUtils.MoveElement(edit.Doc, e.Id, vector));
            Runs(edit, e, a, b);
            return;
        }
        var made = edit.Work.ById(id);
        if (made is not null && !Place.Same([a, b], Place.Points(made))) throw new Refusal("exists_different", $"Id '{id}' is already taken by another element", edit.Args.Where("new_id"));
        if (made is null)
        {
            edit.Do(Title, () =>
            {
                made = edit.Doc.GetElement(ElementTransformUtils.CopyElement(edit.Doc, e.Id, vector).First());
                Cloned(edit, made, id);
            });
        }
        Runs(edit, made!, a, b);
    }
}

sealed class SplitElement : LineCommand
{
    public override string Name => "element.split";
    public override string Title => "Split a wall, beam, brace, duct, pipe or line at a point, optionally with a gap; a column by height, for example by floors";
    public override string Synonyms => "cut apart, break, split in two, divide, split wall, cut pipe, split duct, cut beam, cut wall at point, cut in two";
    public override Field[] Fields =>
    [
        One, Field.Numbers("at_mm", 2, "Where to cut: a point [x, y] in plan, mm. Everything except a vertical column") with { Optional = true },
        new("at_level", Kind.Text, "A vertical column is cut by height: at which level") { Optional = true },
        Field.Mm("height_mm", "Or at what height from the column bottom", 1) with { Optional = true },
        Field.Mm("gap_mm", "Gap between the parts, default 0", 0) with { Optional = true },
        new("new_id", Kind.Text, "Id of the second part (the one closer to the end). Needed when the original has an id") { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (args, doc) = (edit.Args, edit.Doc);
        var e = Any(edit, args);
        var (id, words) = (args.TextOr("new_id"), edit.Work.Words(e));
        if (id is null && edit.Work.IdOf(e) is not null) throw new Refusal("bad_args", $"'{words}' has an id in the project, the second part needs its own new_id", args.Where("new_id"));
        if (e is FamilyInstance { Location: LocationPoint, Category.BuiltInCategory: BuiltInCategory.OST_Columns or BuiltInCategory.OST_StructuralColumns } column)
        {
            SplitUpright(edit, column, id, words);
            return;
        }
        if (args.Has("at_level") || args.Has("height_mm"))
            throw new Refusal("bad_args", $"Only a vertical column is cut by height; '{words}' is cut at a point in plan (at_mm)", args.Where(args.Has("at_level") ? "at_level" : "height_mm"));
        if (!args.Has("at_mm")) throw new Refusal("bad_args", "It is not said where to cut: at_mm", args.Where("at_mm"));
        var line = Straight(edit, e, args.Where("element"));
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1), along = b - a;
        var (x, y) = args.Point("at_mm");
        var flat = along.X * along.X + along.Y * along.Y;
        var t = flat < 1e-9 ? throw new Refusal("not_supported", $"'{words}' is vertical: it cannot be cut by a point in plan", args.Where("element"))
            : ((x.Ft() - a.X) * along.X + (y.Ft() - a.Y) * along.Y) / flat;
        var cut = a + along * t;
        if (Math.Abs((cut.X - x.Ft()) * along.Y - (cut.Y - y.Ft()) * along.X) / Math.Sqrt(flat) > 1.0.Ft()) throw new Refusal("bad_args", $"The point is not on the line of '{words}'", args.Where("at_mm"));
        var half = (args.Has("gap_mm") ? args.Number("gap_mm").Ft() : 0) / 2 / along.GetLength();
        XYZ end = a + along * (t - half), start = a + along * (t + half);
        // Done earlier: the second part is there and the first one ends at the cut.
        if (id is not null && edit.Work.ById(id) is { } old)
        {
            if (Place.Same([start], Place.Points(old).Take(1).ToArray())) return;
            throw new Refusal("exists_different", $"Id '{id}' is already taken by another element", args.Where("new_id"));
        }
        if (t - half <= 0 || t + half >= 1 || end.DistanceTo(a) < 1.0.Ft() || b.DistanceTo(start) < 1.0.Ft()) throw new Refusal("bad_args", "The cut goes beyond the ends, or a part is shorter than a millimeter", args.Where("at_mm"));
        Guard(edit.Work, e, args, args.Where("element"));
        edit.Outcome.Own.Add(e.Id);
        Unpinned(edit.Work, e, args.Where("element"));
        var second = e switch
        {
            Wall wall => SplitWall(edit, wall, a, b, t, half),
            FamilyInstance i when i.CanSplit => Parted(edit, () => i.Split(t)),
            Duct => Parted(edit, () => MechanicalUtils.BreakCurve(doc, e.Id, cut)),
            Pipe => Parted(edit, () => PlumbingUtils.BreakCurve(doc, e.Id, cut)),
            CurveElement => Parted(edit, () => ElementTransformUtils.CopyElement(doc, e.Id, XYZ.Zero).First()),
            _ => throw new Refusal("not_supported", $"Revit does not let '{words}' be split", args.Where("element")),
        };
        // Which of the two Revit keeps under the old number differs: the first part is the one that keeps the start.
        edit.Do(Title, () =>
        {
            // Parts left with a gap stay apart: allowed to join, the cut ends would be drawn together again.
            Set(e, a, end, half == 0);
            Set(second, start, b, half == 0);
            Cloned(edit, second, id);
        });
        Runs(edit, e, a, end);
        Runs(edit, second, start, b);
    }

    void SplitUpright(Edit edit, FamilyInstance column, string? id, string words)
    {
        var (args, doc) = (edit.Args, edit.Doc);
        if (args.Has("at_mm") || args.Has("gap_mm")) throw new Refusal("bad_args", $"'{words}' is vertical: it is cut by height (at_level or height_mm), without at_mm and gap_mm", args.Where(args.Has("at_mm") ? "at_mm" : "gap_mm"));
        if (args.Has("at_level") == args.Has("height_mm")) throw new Refusal("bad_args", "Give exactly one: at_level (level of the cut) or height_mm (height from the column bottom)", args.Where("at_level"));
        var level = args.Has("at_level") ? edit.Work.Find(args.Text("at_level"), typeof(Level), at: args.Where("at_level")) as Level
            ?? throw new Refusal("not_found", $"There is no level '{args.Text("at_level")}' in the model", args.Where("at_level")) : null;
        static double End(FamilyInstance c, BuiltInParameter which, BuiltInParameter offset) => ((Level)c.Document.GetElement(c.get_Parameter(which).AsElementId())).ProjectElevation + c.get_Parameter(offset).AsDouble();
        static double Bottom(FamilyInstance c) => End(c, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
        static double Top(FamilyInstance c) => End(c, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
        var (low, high) = (Bottom(column), Top(column));
        var cut = level?.ProjectElevation ?? low + args.Number("height_mm").Ft();
        var where = args.Where(level is null ? "height_mm" : "at_level");
        // Done earlier: the second part is there and begins at the cut.
        if (id is not null && edit.Work.ById(id) is { } old)
        {
            if (old is FamilyInstance upper && upper.Symbol.Id == column.Symbol.Id && Math.Abs((Bottom(upper) - cut).Mm()) <= Sheet.LengthTolerance && Math.Abs((high - cut).Mm()) <= Sheet.LengthTolerance) return;
            throw new Refusal("exists_different", $"Id '{id}' is already taken by another element", args.Where("new_id"));
        }
        if (cut - low < 1.0.Ft() || high - cut < 1.0.Ft())
            throw new Refusal("bad_args", $"The cut goes beyond the column: it runs from {low.Mm():0.#} to {high.Mm():0.#} mm from the project origin, the cut is at {cut.Mm():0.#}", where);
        if (!column.CanSplit) throw new Refusal("not_supported", $"Revit does not let '{words}' be split", args.Where("element"));
        Guard(edit.Work, column, args, args.Where("element"));
        edit.Outcome.Own.Add(column.Id);
        Unpinned(edit.Work, column, args.Where("element"));
        var second = (FamilyInstance)Parted(edit, () => column.Split((cut - low) / (high - low)));
        edit.Do(Title, () =>
        {
            // Cut at a level, the parts are held by it, so that they go with the storey.
            if (level is not null)
            {
                column.Set(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, level.Id, where);
                column.Set(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, 0.0, where);
                second.Set(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, level.Id, where);
                second.Set(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, 0.0, where);
            }
            Cloned(edit, second, id);
        });
        var at = args.At;
        foreach (var (part, from, to) in new[] { (column, low, cut), (second, cut, high) })
        {
            edit.Prove(part.Id, "heights", now =>
            {
                if (now is not FamilyInstance c || Math.Abs((Bottom(c) - from).Mm()) > Sheet.LengthTolerance || Math.Abs((Top(c) - to).Mm()) > Sheet.LengthTolerance)
                    throw Mismatch($"Bottom and top of the part of '{words}', mm from the project origin", at, $"{from.Mm():0.#} … {to.Mm():0.#}", now is FamilyInstance f ? $"{Bottom(f).Mm():0.#} … {Top(f).Mm():0.#}" : "absent");
            });
            edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(part), ["bottom_mm"] = Math.Round(from.Mm(), 1), ["top_mm"] = Math.Round(to.Mm(), 1) });
        }
    }

    Element Parted(Edit edit, Func<ElementId> split)
    {
        ElementId made = null!;
        edit.Do(Title, () => made = split());
        return edit.Doc.GetElement(made);
    }

    /// <summary>Revit has no call that splits a wall: it is copied in place and each of the two keeps its own doors and windows.</summary>
    Element SplitWall(Edit edit, Wall wall, XYZ a, XYZ b, double t, double half)
    {
        var (doc, along) = (edit.Doc, b - a);
        double Where(Element insert)
        {
            var at = insert.Location is LocationPoint p ? p.Point : insert.get_BoundingBox(null) is { } box ? (box.Min + box.Max) / 2 : a;
            return (at - a).DotProduct(along) / along.DotProduct(along);
        }
        bool Across(Element insert) => insert.get_BoundingBox(null) is { } box
            && new[] { box.Min, box.Max }.Select(p => (p - a).DotProduct(along) / along.DotProduct(along)).ToList() is var ends && ends.Min() < t + half && ends.Max() > t - half;
        // A shop window or a glazed door set into the wall is a wall itself and goes by the same rules as any insert.
        var inserts = wall.FindInserts(true, false, true, false).Select(doc.GetElement).ToList();
        // A box of a slanted wall is wider than the insert, so the test may refuse a little more than it has to.
        if (inserts.FirstOrDefault(Across) is { } crossed) throw new Refusal("revit_refused", $"'{edit.Work.Words(crossed)}' stands at the place of the cut: move it or cut elsewhere", edit.Args.Where("at_mm"));
        var moving = inserts.Where(i => Where(i) > t).Select(i => (i.Id, Words: edit.Work.Words(i))).ToList();
        // Walls set into the wall are copied along with it, and their copies are not taken for inserts of the copy until the ends move.
        var twins = new List<Wall>();
        static XYZ Start(Wall w) => ((LocationCurve)w.Location).Curve.GetEndPoint(0);
        var second = (Wall)Parted(edit, () =>
        {
            var copies = ElementTransformUtils.CopyElement(doc, wall.Id, XYZ.Zero).Select(doc.GetElement).OfType<Wall>().ToList();
            var own = copies.First(w => Start(w).IsAlmostEqualTo(a) && ((LocationCurve)w.Location).Curve.GetEndPoint(1).IsAlmostEqualTo(b));
            twins.AddRange(copies.Where(w => w.Id != own.Id));
            return own.Id;
        });
        edit.Do(Title, () =>
        {
            var lost = wall.FindInserts(true, false, true, false).Select(doc.GetElement).Where(i => Where(i) > t)
                .Concat(second.FindInserts(true, false, true, false).Select(doc.GetElement).Where(i => Where(i) < t))
                .Concat(twins.Where(i => Where(i) < t)).Select(i => i.Id).Distinct().ToList();
            foreach (var (id, _) in moving) edit.Outcome.Gone.Add(id);
            if (lost.Count > 0) doc.Delete(lost);
        });
        // In the second part they are new elements: their numbers in the project do not move with them.
        foreach (var (_, words) in moving) edit.Row(new JsonObject { ["now_in_second_part"] = words });
        return second;
    }
}
