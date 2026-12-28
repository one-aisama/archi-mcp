using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What the structural kinds share: families placed by a type, on a level.</summary>
static class Placed
{
    public static FamilySymbol Symbol(Work work, Args a)
    {
        var type = work.Get<FamilySymbol>(a, "type");
        if (!type.IsActive) { type.Activate(); work.Doc.Regenerate(); }
        return type;
    }

    public static XYZ Plan3(Args a, string field, double z) => a.Point(field) is var (x, y) ? new(x.Ft(), y.Ft(), z) : XYZ.Zero;
    public static double Elevation(Element level) => ((Level)level).ProjectElevation;
    /// <summary>A height in the model, in mm from a level.</summary>
    public static double From(double z, Level level) => Wire.Tidy((z - level.ProjectElevation).Mm());
    public static double Degrees(double radians) => Wire.Tidy(Facts.Turn(radians * 180 / Math.PI));

    /// <summary>Turns a point element about its vertical axis to the asked angle.</summary>
    public static void Turn(Work work, FamilyInstance e, double degrees)
    {
        work.Doc.Regenerate();
        var at = (LocationPoint)e.Location;
        var turn = Facts.Turn(degrees - at.Rotation * 180 / Math.PI + 180) - 180;
        if (Math.Abs(turn) > 1e-6) ElementTransformUtils.RotateElement(work.Doc, e.Id, Line.CreateBound(at.Point, at.Point + XYZ.BasisZ), turn * Math.PI / 180);
    }
}

/// <summary>
/// Structural and architectural columns that stand from a level to a level; other such families are components.
/// A slanted column is a line between its two ends, a vertical one is a point.
/// </summary>
sealed class ColumnKind : ElementKind
{
    public override string Name => "column";
    public override string Group => "structures";
    public override string Title => "column from level to level: structural, architectural, slanted";
    public override string Synonyms => "columns on the grid, "
        + "post, pillar, pier, columns at grid intersections, structural column, steel column, "
        + "concrete column, round column, support, pilaster, wide flange column";
    static bool Column(FamilySymbol s) => s.Family.FamilyPlacementType == FamilyPlacementType.TwoLevelsBased
        && s.Category?.BuiltInCategory is BuiltInCategory.OST_Columns or BuiltInCategory.OST_StructuralColumns;
    public override bool Is(Element e) => e is FamilyInstance { SuperComponent: null } i && Column(i.Symbol);

    static Field Attach(string name, string end) => new(name, Kind.Group, $"{end} attached to a floor, roof, ceiling, beam or level; null — detach")
    {
        Optional = true, None = true, Moves = true,
        Item =
        [
            Field.Ref<Element>("to", "What to attach to (id in the project or uid)"),
            new("cut", Kind.Choice, "Who cuts whom: column (cuts the column, default), target (what it attaches to), none") { Options = ["column", "target", "none"], Optional = true },
            new("meet", Kind.Choice, "To which point to extend: min (default), middle, max, tangent (slanted only)") { Options = ["min", "middle", "max", "tangent"], Optional = true },
            Field.Mm("gap_mm", "Gap: how far the column stops short of what it is attached to; minus — goes into it") with { Optional = true },
        ],
    };

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Column type (from level to level)", t => t is FamilySymbol s && Column(s)),
        Field.Ref<Level>("level", "Bottom level") with { Moves = true },
        new("point_mm", Kind.Point, "Where the bottom stands, in plan [x, y], mm") { Moves = true },
        new("top_point_mm", Kind.Point, "Slanted only: where the top is in plan [x, y], mm. null — vertical") { Optional = true, None = true, Moves = true },
        Field.Mm("bottom_mm", "Bottom from the bottom level") with { Moves = true },
        Field.Ref<Level>("top_level", "Top level. Need not be named if height_mm is given") with { Optional = true, Moves = true },
        Field.Mm("top_mm", "Top from the top level (default 0)") with { Optional = true, Moves = true, Of = "height_mm" },
        Field.Mm("height_mm", "Height from bottom to top instead of top_mm", 1) with { Optional = true, Moves = true, Computed = true },
        new("angle_deg", Kind.Number, "Rotation in plan (for a slanted one, of the section), degrees counterclockwise") { Optional = true, Min = -360, Max = 360 },
        Attach("top_attach", "Top"), Attach("bottom_attach", "Bottom"),
    ];

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM,
        BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE, BuiltInParameter.SLANTED_COLUMN_TYPE_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM,
    ];

    static Level LevelAt(FamilyInstance e, BuiltInParameter which) => (Level)e.Document.GetElement(e.get_Parameter(which).AsElementId());
    static double Offset(FamilyInstance e, BuiltInParameter which) => e.get_Parameter(which).AsDouble();
    static (XYZ Bottom, XYZ Top)? Slope(FamilyInstance e)
    {
        if (e.Location is not LocationCurve { Curve: Line line }) return null;
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1);
        return a.Z <= b.Z ? (a, b) : (b, a);
    }
    /// <summary>A column driven by its two ends may still stand upright.</summary>
    static bool Leans((XYZ Bottom, XYZ Top)? axis) => axis is { } s && !Plan.Near(s.Bottom, s.Top);

    public override JsonObject Read(Work work, Element e)
    {
        var column = (FamilyInstance)e;
        var (level, top) = (LevelAt(column, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM), LevelAt(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM));
        double low = Offset(column, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM), high = Offset(column, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
        var slope = Slope(column);
        var at = slope?.Bottom ?? ((LocationPoint)column.Location).Point;
        return new()
        {
            ["type"] = column.Symbol.UniqueId, ["level"] = level.UniqueId, ["point_mm"] = Plan.Point(at), ["top_point_mm"] = Leans(slope) ? Plan.Point(slope!.Value.Top) : null,
            ["bottom_mm"] = low.Mm(), ["top_level"] = top.UniqueId, ["top_mm"] = high.Mm(), ["height_mm"] = Wire.Tidy((top.ProjectElevation + high - level.ProjectElevation - low).Mm()),
            ["angle_deg"] = Placed.Degrees(slope is null ? ((LocationPoint)column.Location).Rotation : column.get_Parameter(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE).AsDouble()),
            ["top_attach"] = Attached(column, 1), ["bottom_attach"] = Attached(column, 0),
        };
    }

    static readonly (string Word, ColumnAttachmentCutStyle Value)[] CutStyles = [("column", ColumnAttachmentCutStyle.CutColumn), ("target", ColumnAttachmentCutStyle.CutTarget), ("none", ColumnAttachmentCutStyle.None)];
    static readonly (string Word, ColumnAttachmentJustification Value)[] Meets =
    [
        ("min", ColumnAttachmentJustification.Minimum), ("middle", ColumnAttachmentJustification.Midpoint), ("max", ColumnAttachmentJustification.Maximum), ("tangent", ColumnAttachmentJustification.Tangent),
    ];

    /// <summary>Revit counts the offset of an attachment upwards, a gap goes from the target towards the column: down at the top. Both ways.</summary>
    static double Gap(double feet, int end) => end == 1 && feet != 0 ? -feet : feet;

    static JsonObject? Attached(FamilyInstance column, int end) => ColumnAttachment.GetColumnAttachment(column, end) is not { } a ? null : new()
    {
        ["to"] = column.Document.GetElement(a.TargetId).UniqueId, ["cut"] = CutStyles.First(c => c.Value == a.CutStyle).Word,
        ["meet"] = Meets.First(m => m.Value == a.Justification).Word, ["gap_mm"] = Wire.Tidy(Gap(a.AttachOffset, end).Mm()),
    };

    public override Element Create(Work work, Args a)
    {
        var type = Placed.Symbol(work, a);
        var level = work.Get<Level>(a, "level");
        if (!a.Has("top_level") && !a.Has("height_mm")) throw new Refusal("bad_args", "Where the top is was not said: name top_level (and top_mm) or height_mm", a.Where("top_level"));
        var (bottom, top) = Ends(work, a, level, a.Has("top_level") ? work.Get<Level>(a, "top_level") : level);
        var structural = type.Category.BuiltInCategory == BuiltInCategory.OST_StructuralColumns ? StructuralType.Column : StructuralType.NonStructural;
        FamilyInstance column;
        if (a.Has("top_point_mm"))
        {
            if (Placed.Plan3(a, "point_mm", bottom).DistanceTo(Placed.Plan3(a, "top_point_mm", bottom)).Mm() < 1)
                throw new Refusal("bad_args", "The top is directly above the bottom: this is a vertical column, do not name top_point_mm", a.Where("top_point_mm"));
            column = work.Doc.Create.NewFamilyInstance(Line.CreateBound(Placed.Plan3(a, "point_mm", bottom), Placed.Plan3(a, "top_point_mm", top)), type, level, structural);
            work.Doc.Regenerate();
            // For a family that cannot lean Revit gives nothing back at all.
            if (column?.Location is not LocationCurve)
                throw new Refusal("not_supported", $"'{type.Family.Name}' cannot be slanted: structural columns slant. Take a structural one or do not name top_point_mm", a.Where("top_point_mm"));
        }
        else column = work.Doc.Create.NewFamilyInstance(Placed.Plan3(a, "point_mm", level.ProjectElevation), type, level, structural);
        work.Stage.Put(column);
        Apply(work, column, a);
        return column;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var column = (FamilyInstance)e;
        // A vertical column does not become a slanted one in place, nor the other way round.
        if (a.New("top_point_mm") && a.Has("top_point_mm") != Leans(Slope(column))) return false;
        Apply(work, column, a);
        return true;
    }

    /// <summary>Internal heights of the two ends as asked: the top goes by the height when its offset is not named.</summary>
    static (double Bottom, double Top) Ends(Work work, Args a, Level level, Level top)
    {
        var bottom = level.ProjectElevation + a.Number("bottom_mm").Ft();
        var byHeight = a.Has("height_mm") && !a.Has("top_mm");
        var high = byHeight ? bottom + a.Number("height_mm").Ft() : top.ProjectElevation + (a.Has("top_mm") ? a.Number("top_mm").Ft() : 0);
        return high - bottom > 1.0.Ft() ? (bottom, high) : throw new Refusal("bad_args", "The top of the column must be higher than the bottom", a.Where(byHeight ? "height_mm" : "top_mm"));
    }

    void Apply(Work work, FamilyInstance column, Args a)
    {
        var doc = work.Doc;
        if (a.New("type")) column.Symbol = Placed.Symbol(work, a);
        foreach (var (field, end) in new[] { ("top_attach", 1), ("bottom_attach", 0) })
            if (a.New(field) && ColumnAttachment.GetColumnAttachment(column, end) is not null) ColumnAttachment.RemoveColumnAttachment(column, end);
        doc.Regenerate();

        var newTop = a.ForNew || a.AnyNew("top_level", "top_mm", "height_mm");
        var newBottom = a.ForNew || a.AnyNew("level", "bottom_mm");
        if (newTop || newBottom)
        {
            var level = a.Has("level") ? work.Get<Level>(a, "level") : LevelAt(column, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM);
            var top = a.Has("top_level") ? work.Get<Level>(a, "top_level") : a.ForNew ? level : LevelAt(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);
            var (bottom, high) = Ends(work, a, level, top);
            if (newTop) Free(work, column, 1, a, "top_mm", "Top");
            if (newBottom) Free(work, column, 0, a, "bottom_mm", "Bottom");
            if (newTop)
            {
                column.Set(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, top.Id, a.Where("top_level"));
                column.Set(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, high - top.ProjectElevation, a.Where("top_mm"));
            }
            if (newBottom)
            {
                column.Set(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, level.Id, a.Where("level"));
                column.Set(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, bottom - level.ProjectElevation, a.Where("bottom_mm"));
            }
        }

        doc.Regenerate();
        if (Slope(column) is { } slope && (a.ForNew || a.AnyNew("point_mm", "top_point_mm", "level", "bottom_mm", "top_level", "top_mm", "height_mm")))
            ((LocationCurve)column.Location).Curve = Line.CreateBound(Placed.Plan3(a, "point_mm", slope.Bottom.Z), Placed.Plan3(a, a.Has("top_point_mm") ? "top_point_mm" : "point_mm", slope.Top.Z));
        else if (a.New("point_mm") && column.Location is LocationPoint at && !Plan.Near(at.Point, Placed.Plan3(a, "point_mm", at.Point.Z)))
            ElementTransformUtils.MoveElement(doc, column.Id, Placed.Plan3(a, "point_mm", at.Point.Z) - at.Point);

        if (a.New("angle_deg"))
        {
            if (Slope(column) is null) Placed.Turn(work, column, a.Number("angle_deg"));
            else column.Set(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE, a.Number("angle_deg") * Math.PI / 180, a.Where("angle_deg"));
        }

        foreach (var (field, end) in new[] { ("top_attach", 1), ("bottom_attach", 0) })
        {
            if (!a.New(field) || a.Group(field) is not { } attach) continue;
            var target = work.Get<Element>(attach, "to");
            if (!ColumnAttachment.IsValidTarget(column, target))
                throw new Refusal("bad_args", $"The column cannot be attached to '{work.Words(target)}': a floor, roof, ceiling, {(Slope(column) is null ? "beam or level is needed" : "or level is needed — a slanted column does not attach to a beam")}", attach.Where("to"));
            doc.Regenerate();
            ColumnAttachment.AddColumnAttachment(doc, column, target, end,
                CutStyles.First(c => c.Word == (attach.TextOr("cut") ?? "column")).Value, Meets.First(m => m.Word == (attach.TextOr("meet") ?? "min")).Value, attach.Has("gap_mm") ? Gap(attach.Number("gap_mm").Ft(), end) : 0);
            doc.Regenerate();
            // An attached end goes where its target is: what was not asked by name is expected the way it came out.
            var now = Read(work, column);
            foreach (var name in end == 1 ? new[] { "top_mm" } : ["bottom_mm"])
                if (!a.Named(name)) a.Yield(name, now[name]!.DeepClone());
        }
        Reaches(work, column);
    }

    /// <summary>Revit keeps an attachment that reaches nothing and only warns: that is not what was asked.</summary>
    static void Reaches(Work work, FamilyInstance column)
    {
        foreach (var (field, end) in new[] { ("top_attach", 1), ("bottom_attach", 0) })
            if (ColumnAttachment.GetColumnAttachment(column, end) is { } held)
                work.Transact.Refuses(BuiltInFailures.ColumnFailures.ColumnJoinNonhitFailure,
                    $"The column does not reach '{work.Words(work.Doc.GetElement(held.TargetId))}': they do not intersect in plan, there is nothing to attach. Put the column under it, choose another or detach ({field}: null)", field, column.Id);
    }

    static void Free(Work work, FamilyInstance column, int end, Args a, string field, string side)
    {
        if (ColumnAttachment.GetColumnAttachment(column, end) is { } held)
            throw new Refusal("revit_refused", $"{side} is attached to '{work.Words(work.Doc.GetElement(held.TargetId))}', its height is set by what it is attached to. Detach first ({(end == 1 ? "top_attach" : "bottom_attach")}: null)", a.Where(field));
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var column = (FamilyInstance)e;
        // The body itself, as the family draws it: it may end elsewhere than the levels say, for example under a slab that cuts it.
        if (column.get_BoundingBox(null) is { } box) s.Add("body_height_mm", null, (box.Max.Z - box.Min.Z).Mm(), true);
        if (column.get_Parameter(BuiltInParameter.COLUMN_LOCATION_MARK)?.AsString() is { Length: > 0 } grid) s.Add("at_grids", null, grid, true);
        if (column.Mirrored) work.Say("The column is mirrored: the create command cannot build the same one, only element.copy and element.mirror");
    }
}
