using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Gives elements another level while they stay where they are.</summary>
sealed class RelevelElements : EditCommand
{
    public override string Name => "element.relevel";
    public override string Title => "Move to another level without shifting: the level and the offset from it change";
    public override string Synonyms => "change level, rehost to level, reference level, move to the floor above, base level, change floor assignment, "
        + "element listed on the wrong floor, host level";
    public override Field[] Fields => [Many, Field.Ref<Level>("level", "New level"), OverHand];

    static readonly (BuiltInParameter Level, BuiltInParameter Offset)[] Pairs =
    [
        (BuiltInParameter.WALL_BASE_CONSTRAINT, BuiltInParameter.WALL_BASE_OFFSET),
        (BuiltInParameter.LEVEL_PARAM, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM),
        (BuiltInParameter.LEVEL_PARAM, BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM),
        (BuiltInParameter.ROOF_BASE_LEVEL_PARAM, BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM),
        (BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM),
        (BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_ELEVATION_PARAM),
        (BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM),
    ];

    protected override void Apply(Edit edit)
    {
        var level = edit.Work.Get<Level>(edit.Args, "level");
        foreach (var e in Editables(edit)) Move(edit, e, level);
    }

    void Move(Edit edit, Element e, Level level)
    {
        var (doc, words, at) = (edit.Doc, edit.Work.Words(e), edit.Args.Where("elements"));
        if (e is FamilyInstance { Host: Wall or Floor or RoofBase or Ceiling }) throw new Refusal("not_supported", $"'{words}' is hosted and follows its host. door.change / window.change move doors and windows to another wall", at);
        var framing = e is FamilyInstance && e.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFraming;
        var box = e.get_BoundingBox(null) ?? throw new Refusal("not_supported", $"'{words}' has no position that can be checked", at);
        var (low, high) = (box.Min, box.Max);
        var was = Facts.LevelOf(e);
        if (was?.Id == level.Id) return;
        Unpinned(edit.Work, e, at);
        if (framing)
        {
            var reference = e.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
            var curve = (e.Location as LocationCurve)?.Curve;
            if (reference is not { IsReadOnly: false } || curve is null) throw new Refusal("not_supported", $"Revit does not allow changing the level of '{words}': the beam holds on to the plane it was drawn from. beam.change with the level field builds it again on another level", at);
            edit.Do(Title, () =>
            {
                reference.Set(level.Id);
                doc.Regenerate();
                ((LocationCurve)e.Location).Curve = curve;
            });
        }
        else
        {
            var pair = Pairs.Select(p => (Level: e.get_Parameter(p.Level), Offset: e.get_Parameter(p.Offset))).FirstOrDefault(p => p.Level is { IsReadOnly: false } && p.Offset is { IsReadOnly: false });
            if (pair.Level is null || doc.GetElement(pair.Level.AsElementId()) is not Level old) throw new Refusal("not_supported", $"Revit does not allow changing the level of '{words}' without moving it", at);
            var offset = pair.Offset!.AsDouble() + old.ProjectElevation - level.ProjectElevation;
            edit.Do(Title, () =>
            {
                pair.Level.Set(level.Id);
                pair.Offset.Set(offset);
            });
        }
        edit.Prove(e.Id, "level", now =>
        {
            if (now is null) return;
            var got = now.get_BoundingBox(null);
            if (Facts.LevelOf(now)?.Id != level.Id || got is null || !Place.Near(got.Min, low) || !Place.Near(got.Max, high))
                throw Mismatch($"'{words}' on level '{level.Name}'", at, Place.Json([low, high]), got is null ? null : Place.Json([got.Min, got.Max]));
        });
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(e), ["was"] = was?.Name, ["level"] = level.Name });
    }
}
