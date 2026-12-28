using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// A grid that helps to lay out sheets alike. Programs can only copy one, so the first one of a file is made by Revit's own
/// command, and its sides are pulled the way a person does it.
/// </summary>
sealed class GuideGridKind : ElementKind
{
    const int NameField = 2792;

    public override string Name => "guide_grid";
    public override string Group => "sheets";
    public override string Title => "guide grid. element.set puts it on a sheet: parameter SHEET_GUIDE_GRID, a reference to the grid";
    public override string Synonyms => "views in the same place on sheets, align views on sheets, same position on sheets, align views by grid, views in one place on all sheets, "
        + "align views on sheets";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_GuideGrid;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Grid name"), Field.Mm("spacing_mm", "Grid spacing", 1),
        new("corner_mm", Kind.Point, "Lower left corner of the grid on the sheet [x, y], mm") { Optional = true, Moves = true },
        Field.Numbers("size_mm", 2, "Width and height of the grid, mm. If not named, sized for an A1 sheet") with { Optional = true, Otherwise = new JsonArray(841, 594) },
    ];

    static IEnumerable<Element> Grids(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GuideGrid).WhereElementIsNotElementType();
    static BoundingBoxXYZ Box(Element e) => e.get_BoundingBox(null);

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name, ["spacing_mm"] = e.get_Parameter(BuiltInParameter.GUIDE_GRID_SPACING_PARAM).AsDouble().Mm(),
        ["corner_mm"] = Plan.Point(Box(e).Min), ["size_mm"] = Plan.Point(Box(e).Max - Box(e).Min),
    };

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null && !a.New("size_mm")) return null;
        // Revit makes a grid and shows its grips only on a sheet, so it is given one that goes away.
        var (doc, grid) = (work.Doc, e);
        var bench = transact.Do("Archi: work sheet", a.At, () => ViewSheet.Create(doc, ElementId.InvalidElementId));
        if (grid is null && !Grids(doc).Any())
        {
            Tools.In(bench, doc, _ => Window.Open(doc, "ID_CREATE_GUIDE_GRID", a.At, w => { w.Text(NameField, a.Text("name")); w.Accept(); }));
            grid = Grids(doc).FirstOrDefault() ?? throw new Refusal("revit_refused", "Revit did not create a guide grid", a.At);
        }
        else grid = transact.Do("Archi: grid on the work sheet", a.At, () =>
        {
            grid ??= doc.GetElement(ElementTransformUtils.CopyElement(doc, Grids(doc).First().Id, XYZ.Zero).First());
            bench.Set(BuiltInParameter.SHEET_GUIDE_GRID, grid.Id, a.At);
            return grid;
        });
        Tools.In(bench, doc, ui => Size(ui, grid, a));
        transact.Do("Archi: remove the work sheet", a.At, () => doc.Delete(bench.Id));
        return e is null ? grid : null;
    }

    /// <summary>Its grips are in the middle of its sides.</summary>
    static void Size(UIDocument ui, Element grid, Args a)
    {
        var want = a.Numbers("size_mm");
        if (want.Min() < 1) throw new Refusal("bad_args", "Width and height of the grid must be greater than zero", a.Where("size_mm"));
        foreach (var (side, way) in new[] { (want[0].Ft(), XYZ.BasisX), (want[1].Ft(), XYZ.BasisY) })
            for (int i = 0; i < 4; i++)
            {
                var (low, all) = (Box(grid).Min, Box(grid).Max - Box(grid).Min);
                var (now, left) = (all.DotProduct(way), side - all.DotProduct(way));
                if (Math.Abs(left) < Sheet.LengthTolerance.Ft() / 2) break;
                var grip = low + (all + way * now) / 2;
                Tools.Pull(ui, grid, grip, grip + way * left, a.Where("size_mm"));
            }
    }

    public override Element Create(Work work, Args a)
    {
        Change(work, work.Begun!, a);
        return work.Begun!;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name") && a.Text("name") != e.Name)
        {
            if (Grids(work.Doc).Any(g => g.Id != e.Id && g.Name.Equals(a.Text("name"), StringComparison.CurrentCultureIgnoreCase)))
                throw new Refusal("exists_different", $"Grid '{a.Text("name")}' already exists", a.Where("name"));
            Rename(e, a);
        }
        if (a.New("spacing_mm")) e.Set(BuiltInParameter.GUIDE_GRID_SPACING_PARAM, a.Number("spacing_mm").Ft(), a.Where("spacing_mm"));
        if (a.New("corner_mm"))
        {
            work.Doc.Regenerate();
            var by = Plan.At(a.Point("corner_mm")) - Box(e).Min;
            if (by.GetLength() > 1e-9) ElementTransformUtils.MoveElement(work.Doc, e.Id, new XYZ(by.X, by.Y, 0));
        }
        return true;
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.GUIDE_GRID_NAME_PARAM, BuiltInParameter.GUIDE_GRID_SPACING_PARAM];
}
