using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class ArrayElements : EditCommand
{
    public override string Name => "element.array";
    public override string Title => "Array: repeat elements in a row with a step or around a circle. A repeated request adds nothing";
    public override string Synonyms => "repeat every, repeat with a step, "
        + "array, copies at a spacing, row with a step, place in rows, around a circle, repeat several times, linear array, "
        + "radial array, place around a table, place evenly, repeat every, every two meters";
    public override Field[] Fields =>
    [
        Many,
        new("count", Kind.Number, "How many in all, together with the originals") { Whole = true, Min = 2, Max = 200 },
        Field.Numbers("step_mm", 3, "Row: step from neighbor to neighbor [x, y, z], mm") with { Optional = true },
        new("center_mm", Kind.Point, "Around a circle: center in plan [x, y], mm") { Optional = true },
        new("angle_deg", Kind.Number, "Around a circle: angle between neighbors, degrees counterclockwise") { Optional = true, Min = -360, Max = 360 },
        new("linked", Kind.Bool, "As a Revit array: the copies are gathered into groups, and the user can change their number. Usually separate elements") { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var radial = a.Has("angle_deg");
        if (radial == a.Has("step_mm")) throw new Refusal("bad_args", "Exactly one is needed: step_mm (row) or angle_deg with center_mm (circle)", a.Where("step_mm"));
        if (radial != a.Has("center_mm")) throw new Refusal("bad_args", radial ? "A circle needs center_mm" : "center_mm is only for a circle", a.Where("center_mm"));
        var (count, linked) = (a.Whole("count", 0), a.Flag("linked"));
        // A linked array puts the originals into groups, so it changes them.
        var sources = linked ? Editables(edit) : a.List("elements").Select(x => Any(edit, x)).DistinctBy(e => e.Id).ToList();
        var at = a.Where("elements");
        if (sources.Count == 0) throw new Refusal("bad_args", "No element is named", at);
        var points = sources.Select(e =>
        {
            if (e.Category is null || e is ElementType or SpatialElement) throw new Refusal("not_supported", $"'{work.Words(e)}' cannot be repeated with an array", at);
            NotNested(work, e, at);
            if (radial && e.Location is not (LocationPoint or LocationCurve)) throw new Refusal("not_supported", $"Elements with a point or a line are repeated around a circle, and '{work.Words(e)}' is not one", at);
            return Place.Require(work, e, at);
        }).ToList();
        var center = radial ? Plan.At(a.Point("center_mm")) : XYZ.Zero;
        var step = radial ? XYZ.Zero : a.Point3("step_mm");
        if (!radial && step.GetLength().Mm() < 1) throw new Refusal("bad_args", "The step is zero", a.Where("step_mm"));
        Transform Move(int k) => radial ? Transform.CreateRotationAtPoint(XYZ.BasisZ, k * a.Number("angle_deg") * Math.PI / 180, center) : Transform.CreateTranslation(step * k);
        var expected = Enumerable.Range(0, count).Select(k => points.Select(p => p.Select(Move(k).OfPoint).ToArray()).ToArray()).ToArray();
        for (var i = 0; i < sources.Count; i++)
            for (var k = 1; k < count; k++)
                if (Enumerable.Range(0, k).Any(j => Fits(expected[j][i], expected[k][i])))
                    throw new Refusal("bad_args", $"Copies of '{work.Words(sources[i])}' would lie on top of each other: reduce count or change the step", a.Where("count"));

        var taken = sources.Select(e => e.Id).ToHashSet();
        Element? There(int i, XYZ[] place)
        {
            var source = sources[i];
            return new FilteredElementCollector(doc).WhereElementIsNotElementType().OfCategoryId(source.Category.Id)
                .FirstOrDefault(e => !taken.Contains(e.Id) && e.GetTypeId() == source.GetTypeId() && Fits(place, Place.Points(e)));
        }
        var made = new Element?[count, sources.Count];
        var missing = 0;
        for (var k = 1; k < count; k++)
            for (var i = 0; i < sources.Count; i++)
                if (There(i, expected[k][i]) is { } old) { made[k, i] = old; taken.Add(old.Id); }
                else missing++;
        var already = missing == 0;
        if (linked && missing > 0 && missing < (count - 1) * sources.Count)
            throw new Refusal("exists_different", "Some of the copies already stand at these places: a Revit array can be made only on free ones", at);
        if (!already)
        {
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                if (linked) Linked(edit, sources, count, radial, center, step);
                else
                    for (var k = 1; k < count; k++) Copy(doc, sources.Where((_, i) => made[k, i] is null).ToList(), points.Where((_, i) => made[k, i] is null).ToList(), Move(k), radial, k * (radial ? a.Number("angle_deg") : 0));
                doc.Regenerate();
                var added = work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null).ToList();
                foreach (var e in added) work.Stage.Put(e);
                for (var k = 1; k < count; k++)
                    for (var i = 0; i < sources.Count; i++)
                        if (made[k, i] is null)
                        {
                            made[k, i] = There(i, expected[k][i]) ?? throw new Refusal("mismatch", $"Copy {k + 1} of '{work.Words(sources[i])}' did not land in its place", at);
                            taken.Add(made[k, i]!.Id);
                        }
            });
            var things = new Things(work);
            var own = made.Cast<Element?>().OfType<Element>().Select(e => e.Id).ToHashSet();
            for (var k = 1; k < count; k++)
                for (var i = 0; i < sources.Count; i++)
                    if (!before.Contains(made[k, i]!.Id)) edit.Adopt(made[k, i]!, work.IdOf(sources[i]) is { } id ? Number(work, id) : null);
            foreach (var e in work.Watch.Added.Except(before).Where(x => !own.Contains(x)).Select(doc.GetElement).Where(e => e is not null && (e is Group || things.Has(e))).ToList())
                edit.Adopt(e);
        }
        for (var k = 1; k < count; k++)
            for (var i = 0; i < sources.Count; i++)
            {
                var (place, element, words) = (expected[k][i], made[k, i]!, work.Words(sources[i]));
                edit.Prove(element.Id, "array", now =>
                {
                    var got = now is null ? [] : Place.Points(now);
                    if (!Fits(place, got)) throw Mismatch($"Copy of '{words}' in the array", at, Place.Json(place), Place.Json(got));
                });
            }
        for (var i = 0; i < sources.Count; i++)
            edit.Row(new JsonObject
            {
                ["element"] = work.NameOf(sources[i]), ["copies"] = new JsonArray(Enumerable.Range(1, count - 1).Select(k => (JsonNode)work.NameOf(made[k, i]!)).ToArray()), ["already"] = already,
            });
    }

    /// <summary>The next free number after that of the original: another array of the same element may hold the first ones.</summary>
    static string Number(Work work, string of)
    {
        for (var n = 2; ; n++)
            if (work.ById($"{of}.{n}") is null) return $"{of}.{n}";
    }

    /// <summary>The ends of a line may come in either order.</summary>
    static bool Fits(XYZ[] expected, XYZ[] got) => Place.Same(expected, got) || Place.Same(expected, got.Reverse().ToArray());

    /// <summary>Copies them together, so that what holds between them holds between the copies; on a circle each copy is turned as well.</summary>
    static void Copy(Document doc, List<Element> sources, List<XYZ[]> points, Transform move, bool radial, double degrees)
    {
        if (sources.Count == 0) return;
        var from = points[0][0];
        var by = move.OfPoint(from) - from;
        // Revit does not copy by nothing, as at a centre that is the point itself.
        var aside = by.GetLength().Mm() < 1 ? XYZ.BasisX * 1000.0.Ft() : XYZ.Zero;
        var ids = ElementTransformUtils.CopyElements(doc, sources.Select(e => e.Id).ToList(), by + aside);
        if (!aside.IsZeroLength()) ElementTransformUtils.MoveElements(doc, ids, -aside);
        if (radial) ElementTransformUtils.RotateElements(doc, ids, Line.CreateBound(from + by, from + by + XYZ.BasisZ), degrees * Math.PI / 180);
    }

    static void Linked(Edit edit, List<Element> sources, int count, bool radial, XYZ center, XYZ step)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        var ids = sources.Select(e => e.Id).ToList();
        var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
        // Revit asks for a view; the plan of the level of the elements, or any three-dimensional one.
        var view = views.OfType<ViewPlan>().FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == Facts.LevelOf(sources[0])?.Id)
            ?? views.OfType<View3D>().FirstOrDefault() ?? (View?)views.OfType<ViewPlan>().FirstOrDefault()
            ?? throw new Refusal("not_supported", "The project has no view in which Revit could make an array", a.At);
        if (radial && count < 3) throw new Refusal("bad_args", "A Revit circular array starts from three", a.Where("count"));
        if (radial) RadialArray.Create(doc, view, ids, count, Line.CreateBound(center, center + XYZ.BasisZ), a.Number("angle_deg") * Math.PI / 180, ArrayAnchorMember.Second);
        else LinearArray.Create(doc, view, ids, count, step, ArrayAnchorMember.Second);
    }
}
