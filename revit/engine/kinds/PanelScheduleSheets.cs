using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>A panel schedule placed on a sheet.</summary>
sealed class PanelScheduleSheetKind : ElementKind
{
    public override string Name => "panel_schedule_on_sheet";
    public override string Group => "electrical";
    public override string Title => "panel schedule on a sheet";
    public override string Synonyms => "put a panel schedule on a sheet, single-line panel table on a drawing, place a panel schedule on a sheet, panel schedule on sheet";
    public override bool Is(Element e) => e is PanelScheduleSheetInstance;
    public override Field[] Fields =>
    [
        Field.Ref<ViewSheet>("sheet", "Sheet"), Field.Ref<PanelScheduleView>("schedule", "Panel schedule (panel_schedule)"),
        new("position_mm", Kind.Point, "Upper left corner on the sheet [x, y], mm") { Moves = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var placed = (PanelScheduleSheetInstance)e;
        return new()
        {
            ["sheet"] = work.Doc.GetElement(placed.OwnerViewId)?.UniqueId, ["schedule"] = work.Doc.GetElement(placed.ScheduleId)?.UniqueId, ["position_mm"] = Plan.Point(placed.Origin),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var placed = PanelScheduleSheetInstance.Create(work.Doc, work.Get<PanelScheduleView>(a, "schedule").Id, work.Get<ViewSheet>(a, "sheet"));
        placed.Origin = Flat.At(work.Get<ViewSheet>(a, "sheet"), a.Point("position_mm"));
        return work.Stage.Put(placed);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("sheet", "schedule")) return false;
        ((PanelScheduleSheetInstance)e).Origin = Flat.At((View)work.Doc.GetElement(e.OwnerViewId), a.Point("position_mm"));
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) => SheetTableKind.Inside(work, e, "Move it or take a larger sheet");
}
