using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A schedule, or one part of a split one, placed on a sheet.</summary>
sealed class SheetTableKind : ElementKind
{
    static readonly (string, ViewportRotation)[] Turns = [("none", ViewportRotation.None), ("left", ViewportRotation.Counterclockwise), ("right", ViewportRotation.Clockwise)];

    public override string Name => "sheet_table";
    public override string Group => "sheets";
    public override string Title => "schedule on a sheet";
    public override string Synonyms => "table on a sheet, split a table into parts, long table, schedule on sheet, place a schedule on a sheet, place schedule on sheet, "
        + "schedule does not fit on the sheet, put schedule on sheet";
    public override bool Is(Element e) => e is ScheduleSheetInstance { IsTitleblockRevisionSchedule: false };
    public override Field[] Fields =>
    [
        Field.Ref<ViewSheet>("sheet", "Sheet") with { Moves = true }, Field.Ref<ViewSchedule>("schedule", "Schedule", v => v is ViewSchedule { IsTemplate: false }),
        new("at_mm", Kind.Point, "Top left corner of the table on the sheet [x, y] from the sheet origin, mm") { Moves = true },
        new("rotation", Kind.Choice, "Rotation by 90°") { Options = Turns.Keys(), Optional = true },
        new("part", Kind.Number, "Number of the part of a split schedule, from 1; null: the whole") { Optional = true, None = true, Whole = true, Min = 1 },
        new("size_mm", Kind.Point, "Width and height the table took on the sheet, mm") { Optional = true, Computed = true },
    ];

    public override BuiltInParameter[] Covers => [];

    static int Segment(Work work, ViewSchedule schedule, Args a)
    {
        if (!a.Has("part")) return -1;
        var (part, count) = ((int)a.Number("part"), schedule.IsSplit() ? schedule.GetSegmentCount() : 0);
        return part <= count ? part - 1
            : throw new Refusal("bad_args", count == 0 ? $"Schedule '{schedule.Name}' is not split into parts: first schedule.change with parts" : $"Parts in '{schedule.Name}': {count}", a.Where("part"));
    }

    static XYZ At(Args a) => Plan.At(a.Point("at_mm"), 0);

    public override Element Create(Work work, Args a)
    {
        var (sheet, schedule) = (work.Get<ViewSheet>(a, "sheet"), work.Get<ViewSchedule>(a, "schedule"));
        ScheduleSheetInstance made;
        try { made = ScheduleSheetInstance.Create(work.Doc, sheet.Id, schedule.Id, At(a), Segment(work, schedule, a)); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("not_supported", $"Revit does not place schedule '{schedule.Name}' on sheets", a.Where("schedule")); }
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var table = (ScheduleSheetInstance)e;
        // Revit keeps what is placed where: another schedule, sheet or part is another placing.
        if (!a.ForNew && a.AnyNew("sheet", "schedule", "part")) return false;
        if (a.New("rotation")) table.Rotation = Turns.Of(a.Text("rotation"));
        if (a.New("at_mm")) table.Point = At(a);
        return true;
    }

    static BoundingBoxXYZ? Box(Element e) => e.get_BoundingBox((View)e.Document.GetElement(e.OwnerViewId));

    public override JsonObject Read(Work work, Element e)
    {
        var table = (ScheduleSheetInstance)e;
        var o = new JsonObject
        {
            ["sheet"] = work.Doc.GetElement(table.OwnerViewId).UniqueId, ["schedule"] = work.Doc.GetElement(table.ScheduleId).UniqueId,
            ["at_mm"] = Draw.Array(table.Point.X.Mm(), table.Point.Y.Mm()), ["rotation"] = Turns.Key(table.Rotation), ["part"] = table.SegmentIndex < 0 ? null : table.SegmentIndex + 1,
        };
        if (Box(e) is { } box) o["size_mm"] = Draw.Array((box.Max.X - box.Min.X).Mm(), (box.Max.Y - box.Min.Y).Mm());
        return o;
    }

    /// <summary>A table grows with the model, so past the edge of the sheet it is not refused, but it is said.</summary>
    public static void Inside(Work work, Element table, string advice)
    {
        if (table.Document.GetElement(table.OwnerViewId) is not ViewSheet sheet || Box(table) is not { } box || SheetKind.Block(sheet)?.get_BoundingBox(sheet) is not { } paper) return;
        var past = new[] { ("on the left", paper.Min.X - box.Min.X), ("bottom", paper.Min.Y - box.Min.Y), ("on the right", box.Max.X - paper.Max.X), ("top", box.Max.Y - paper.Max.Y) }
            .Where(p => p.Item2.Mm() > 1).Select(p => $"{p.Item1} by {p.Item2.Mm():0} mm").ToList();
        if (past.Count > 0) work.Say($"The table goes past the edge of sheet '{sheet.SheetNumber}' {string.Join(", ", past)}. {advice}");
    }

    /// <summary>The frame Revit draws around a table starts a couple of millimetres left of its corner and exactly at its top.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet sheet)
    {
        var table = (ScheduleSheetInstance)e;
        Inside(work, e, "A long table is split into parts by schedule.change (parts)");
        if (table.Rotation != ViewportRotation.None) return;
        var box = Box(e) ?? throw new Refusal("revit_refused", "The table is not visible on the sheet", a.At);
        var (top, at) = (box.Max.Y.Mm(), table.Point.Y.Mm());
        sheet.Add("top_on_sheet_mm", at, top, Math.Abs(top - at) < 0.5);
    }
}
