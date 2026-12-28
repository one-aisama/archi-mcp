using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class CopyElement : EditCommand
{
    public override string Name => "element.copy";
    public override string Title => "Copy to levels or by a vector";
    public override string Synonyms => "copy to levels, copy to floors, repeat a floor, copy elements, typical floor, "
        + "paste aligned, copy to other levels, copy furniture, repeat on all floors, duplicate elements, "
        + "repeat on every floor";
    public override Field[] Fields =>
    [
        One,
        new("copies", Kind.List, "Copies: each has level or by_mm")
        {
            Item =
            [
                Field.Ref<Level>("level", "Level of the copy: in the same place in plan") with { Optional = true },
                Field.Numbers("by_mm", 3, "Or how far to shift the copy [x, y, z], mm") with { Optional = true },
                new("new_id", Kind.Text, "Id of the copy in the project. Needed when the original has an id") { Optional = true },
            ],
        },
    ];

    protected override void Apply(Edit edit)
    {
        var at = edit.Args.Where("element");
        var source = Any(edit, edit.Args);
        if (source.Category is null || source is ElementType) throw new Refusal("not_supported", $"'{edit.Work.Words(source)}' cannot be copied", at);
        NotNested(edit.Work, source, at);
        if (source is SpatialElement and not Area) throw new Refusal("not_supported", "Rooms are not copied: Revit does not allow setting the phase of a copy. Create the same one with the room.create command", at);
        var points = Place.Require(edit.Work, source, at);
        foreach (var copy in edit.Args.List("copies")) Copy(edit, source, points, copy);
    }

    void Copy(Edit edit, Element source, XYZ[] points, Args copy)
    {
        var (doc, work, name) = (edit.Doc, edit.Work, edit.Work.Words(source));
        if (copy.Has("level") == copy.Has("by_mm")) throw new Refusal("bad_args", "Exactly one of level and by_mm is needed", copy.At);
        var id = copy.TextOr("new_id");
        if (id is null && work.IdOf(source) is not null) throw new Refusal("bad_args", $"'{name}' has an id in the project, the copy needs its own new_id", copy.Where("new_id"));
        Level? level = null, home = null;
        XYZ vector;
        if (copy.Has("level"))
        {
            level = work.Get<Level>(copy, "level");
            home = Facts.LevelOf(source) ?? throw new Refusal("not_supported", $"'{name}' is not bound to a level, copy it by a vector (by_mm)", copy.Where("level"));
            vector = XYZ.BasisZ * (level.ProjectElevation - home.ProjectElevation);
            if (level.Id == home.Id) throw new Refusal("bad_args", "The element is already on this level", copy.Where("level"));
        }
        else vector = copy.Point3("by_mm");
        if (vector.GetLength().Mm() < 1) throw new Refusal("bad_args", "The copy would lie on the original", copy.At);
        // The original may get another type later in the same batch, the copy stays what it was made.
        var (expected, type, category, levelId) = (points.Select(p => p + vector).ToArray(), source.GetTypeId(), source.Category.Id, level?.Id);
        var stands = Ends.Of(source);

        string? Differs(Element e)
        {
            if (e.GetTypeId() != type || e.Category?.Id != category) return "another type";
            if (levelId is not null && Facts.LevelOf(e)?.Id != levelId) return "another level";
            if (stands is { } s && Ends.Of(e) is { } now && (Math.Abs((now.Bottom - s.Bottom - vector.Z).Mm()) > Sheet.LengthTolerance || Math.Abs((now.Top - s.Top - vector.Z).Mm()) > Sheet.LengthTolerance)) return "another bottom or top height";
            var there = Place.Points(e);
            // The point of an upright column does not follow its height: that is told by its ends above, the point only by the plan.
            var upright = stands is not null && e.Location is LocationPoint && there.Length == 1 && expected.Length == 1;
            return (upright ? Plan.Near(expected[0], there[0]) : Place.Same(expected, there)) ? null : "another place";
        }

        var old = id is null
            ? new FilteredElementCollector(doc).WhereElementIsNotElementType().OfCategoryId(category).FirstOrDefault(e => e.Id != source.Id && Differs(e) is null)
            : work.ById(id);
        if (old is not null && Differs(old) is { } why) throw new Refusal("exists_different", $"The id '{id}' is already taken by another element: {why}", copy.Where("new_id"));
        var made = old?.Id;
        if (made is null)
        {
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                // Pasted to a level, what stands between two levels loses its offsets: it is copied as it is and then moved to the levels itself.
                var all = level is null || stands is not null ? ElementTransformUtils.CopyElements(doc, ElementKind.Whole(source), vector) : ToLevel(work, source, home!, level);
                // Of a stair that goes through many storeys only what holds them all is named, and the stair is a part of that.
                if (!ElementKind.Whole(source).Contains(source.Id)) all = all.SelectMany(i => doc.GetElement(i).GetDependentElements(null)).ToList();
                foreach (var e in all.Select(doc.GetElement).Where(e => e is not null)) work.Stage.Put(e);
                doc.Regenerate();
                if (level is not null)
                    foreach (var e in all.Select(doc.GetElement).OfType<FamilyInstance>().Where(e => e.GetTypeId() == type))
                    {
                        if (stands is { } from) from.Put(e, level, vector.Z, copy.Where("level"));
                        // What stands on a face keeps the old level for the schedules although it is pasted where asked.
                        else if (e.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM) is { IsReadOnly: false } listed && Facts.LevelOf(e)?.Id != level.Id) listed.Set(level.Id);
                    }
                made = all.Select(doc.GetElement).Where(e => e is not null && e.GetTypeId() == type && e.Category?.Id == category).MinBy(e => Differs(e) is null ? 0 : 1)?.Id
                    ?? throw new Refusal("revit_refused", "Revit did not make the copy", copy.At);
            });
            Adopt(edit, doc.GetElement(made), id, source);
            var things = new Things(work);
            foreach (var e in work.Watch.Added.Except(before).Where(i => i != made).OrderBy(i => i.Value).Select(doc.GetElement).Where(e => e is not null && things.Has(e)).ToList())
            {
                var original = Original(source, e, vector);
                Adopt(edit, e, id is not null && original is not null && work.IdOf(original) is { } own ? $"{id}.{own}" : null, original);
                edit.Row(new JsonObject { ["copied_with_it"] = work.Words(e) });
            }
        }
        edit.Prove(made!, "copy", now =>
        {
            if ((now is null ? "there is no copy" : Differs(now)) is { } wrong) throw Mismatch($"Copy '{name}': {wrong}", copy.At, Place.Json(expected), now is null ? null : Place.Json(Place.Points(now)));
        });
        var result = doc.GetElement(made);
        edit.Row(new JsonObject
        {
            ["element"] = work.NameOf(source), ["copy"] = work.NameOf(result), ["level"] = Facts.LevelOf(result)?.Name, ["position_mm"] = Facts.Mm(Facts.Position(result)!.Value.At), ["already"] = old is not null,
        });
    }

    /// <summary>The two ends of an instance that stands from a level to a level: where they are, and by which levels.</summary>
    readonly record struct Ends(Level Base, Level Upper, double Bottom, double Top)
    {
        public static Ends? Of(Element e)
        {
            if (e is not FamilyInstance { Symbol.Family.FamilyPlacementType: FamilyPlacementType.TwoLevelsBased }) return null;
            if (At(e, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM) is not { } low
                || At(e, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM) is not { } high) return null;
            return new(low.Level, high.Level, low.Height, high.Height);
        }

        static (Level Level, double Height)? At(Element e, BuiltInParameter level, BuiltInParameter offset) =>
            e.get_Parameter(level) is { } l && e.Document.GetElement(l.AsElementId()) is Level found ? (found, found.ProjectElevation + e.get_Parameter(offset).AsDouble()) : null;

        /// <summary>The same shape higher by the given amount: from the given level, to the level that lies as much higher than the old top.</summary>
        public void Put(FamilyInstance copy, Level level, double up, string at)
        {
            // The copy is not held by what the original is attached to.
            foreach (var end in new[] { 0, 1 })
                if (ColumnAttachment.IsValidColumn(copy) && ColumnAttachment.GetColumnAttachment(copy, end) is not null) ColumnAttachment.RemoveColumnAttachment(copy, end);
            copy.Document.Regenerate();
            var top = Upper.ProjectElevation + up;
            var upper = new FilteredElementCollector(copy.Document).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => Math.Abs((l.ProjectElevation - top).Mm()) <= Sheet.LengthTolerance) ?? level;
            copy.Set(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, upper.Id, at);
            copy.Set(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, Top + up - upper.ProjectElevation, at);
            copy.Set(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, level.Id, at);
            copy.Set(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, Bottom + up - level.ProjectElevation, at);
        }
    }

    /// <summary>What came along with a copy, as it stands on the original.</summary>
    static Element? Original(Element source, Element copied, XYZ vector)
    {
        if (copied.Category is null) return null;
        var place = Place.Points(copied).Select(p => p - vector).ToArray();
        return place.Length == 0 ? null : new FilteredElementCollector(source.Document).WhereElementIsNotElementType().OfCategoryId(copied.Category.Id)
            .FirstOrDefault(e => e.Id != copied.Id && e.GetTypeId() == copied.GetTypeId() && Place.Same(place, Place.Points(e)));
    }

    /// <summary>The same as "paste aligned to selected levels": through plan views that live only for this moment.</summary>
    static ICollection<ElementId> ToLevel(Work work, Element source, Level from, Level to)
    {
        var (doc, family) = (work.Doc, Draw.FamilyType(work.Doc, ViewFamily.FloorPlan));
        var a = work.Stage.Put(ViewPlan.Create(doc, family, from.Id));
        var b = work.Stage.Put(ViewPlan.Create(doc, family, to.Id));
        var made = ElementTransformUtils.CopyElements(a, ElementKind.Whole(source), b, Transform.Identity, new CopyPasteOptions());
        doc.Delete(new List<ElementId> { a.Id, b.Id });
        return made;
    }
}
