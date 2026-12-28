using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What stands along a straight line on a view and is drawn by a tool of Revit, because programs can only copy and move it.</summary>
abstract class DrawnLineKind : AnnotationKind
{
    protected static Field[] Ends => [new("start_mm", Kind.Point, $"Start [x, y], mm. {Flat.Told}") { Moves = true }, new("end_mm", Kind.Point, "End [x, y], mm") { Moves = true }];

    protected static View Place(Element e) => (View)e.Document.GetElement(e.OwnerViewId);

    protected static Line Along(View view, Args a)
    {
        XYZ start = Flat.At(view, a.Point("start_mm")), end = Flat.At(view, a.Point("end_mm"));
        return start.DistanceTo(end).Mm() >= 1 ? Line.CreateBound(start, end) : throw new Refusal("bad_args", "The start and end coincide", a.Where("end_mm"));
    }

    public override JsonObject Read(Work work, Element e)
    {
        var curve = ((LocationCurve)e.Location).Curve;
        return new() { ["view"] = Place(e).UniqueId, ["start_mm"] = Place(Place(e), curve.GetEndPoint(0)), ["end_mm"] = Place(Place(e), curve.GetEndPoint(1)) };
    }

    /// <summary>A copy of one that stands on another view, put on its own line.</summary>
    protected static Element Copy(Element like, View view, Args a)
    {
        var doc = view.Document;
        var made = doc.GetElement(ElementTransformUtils.CopyElements(Place(like), [like.Id], view, null, new CopyPasteOptions()).First());
        view.SetElementOverrides(made.Id, new OverrideGraphicSettings());
        Lay(made, view, a);
        return made;
    }

    static void Lay(Element e, View view, Args a) => ((CurveElement)e).SetGeometryCurve(Along(view, a), true);

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("view")) return false;
        if (a.AnyNew("start_mm", "end_mm")) Lay(e, Place(e), a);
        return true;
    }
}

/// <summary>Soft insulation drawn as a wave. The first one of a file is drawn by Revit's tool, the others are its copies.</summary>
sealed class BattingKind : DrawnLineKind
{
    public override string Name => "batting";
    public override string Title => "soft insulation as a wave along a segment";
    public override string Synonyms => "insulation on a detail, mineral wool on a section, insulation, insulation hatch, thermal insulation on a detail, batt insulation";
    public override bool Is(Element e) => e is CurveElement && e.Category?.BuiltInCategory == BuiltInCategory.OST_InsulationLines;
    public override bool OnScreen(Document doc) => !Waves(doc).Any();
    public override Field[] Fields =>
    [
        ViewField, .. Ends, Field.Mm("width_mm", "Insulation width", 0.5),
        new("ratio", Kind.Number, "How many times narrower the wave loop is than the insulation, usually 2") { Min = 0.1, Max = 100, Optional = true },
    ];

    static IEnumerable<Element> Waves(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_InsulationLines).WhereElementIsNotElementType().Where(Tools.Bare);

    public override JsonObject Read(Work work, Element e)
    {
        var o = base.Read(work, e);
        o["width_mm"] = e.get_Parameter(BuiltInParameter.INSULATION_WIDTH).AsDouble().Mm();
        o["ratio"] = Wire.Tidy(e.get_Parameter(BuiltInParameter.INSULATION_SCALE).AsDouble());
        return o;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var line = Along(ViewOf(work, a), a);
        if (e is not null || Waves(work.Doc).Any()) return null;
        var bench = transact.Do("Archi: working view", a.At, () => Tools.Bench(work.Doc));
        // It is drawn on a plan, whatever view it goes to: there it gets its own line.
        XYZ start = new(0, 0, bench.GenLevel.ProjectElevation), end = start + XYZ.BasisX * line.Length;
        Tools.In(bench, work.Doc, ui => Tools.Click(ui, "ID_OBJECTS_INSULATION", a.At, start, end));
        var drawn = Waves(work.Doc).FirstOrDefault() ?? throw new Refusal("revit_refused", "Revit did not draw the insulation", a.At);
        return transact.Do("Archi: insulation on view", a.At, () => { var made = Copy(drawn, ViewOf(work, a), a); work.Doc.Delete(bench.Id); return made; });
    }

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun ?? Copy(Waves(work.Doc).First(), ViewOf(work, a), a);
        Tune(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (!base.Change(work, e, a)) return false;
        Tune(e, a);
        return true;
    }

    static void Tune(Element e, Args a)
    {
        if (a.New("width_mm")) e.Set(BuiltInParameter.INSULATION_WIDTH, a.Number("width_mm").Ft(), a.Where("width_mm"));
        if (a.New("ratio")) e.Set(BuiltInParameter.INSULATION_SCALE, a.Number("ratio"), a.Where("ratio"));
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.INSULATION_WIDTH, BuiltInParameter.INSULATION_SCALE];
}

/// <summary>Heights written on the contours of the land that a line crosses. The first one of a file is drawn by Revit's tool, the others are its copies.</summary>
sealed class ContourLabelKind : DrawnLineKind
{
    public override string Name => "contour_label";
    public override string Title => "contour labels where a segment crosses the contours";
    public override string Synonyms => "label contours, contour elevations, contour labels, label contour lines, topography labels";
    public override bool Is(Element e) => e is CurveElement && e.Category?.BuiltInCategory == BuiltInCategory.OST_ContourLabels;
    public override bool OnScreen(Document doc) => !Labels(doc).Any();
    public override Field[] Fields =>
    [
        ViewField, .. Ends, Field.Ref<ElementType>("type", "Label type", IsType) with { Optional = true },
        new("shows", Kind.Texts, "What they say: the contour elevations. Revit computes this") { Optional = true, Computed = true },
    ];

    static bool IsType(Element e) => e is ElementType && e.get_Parameter(BuiltInParameter.CONTOUR_LABELS_PRIMARY_ONLY) is not null;
    static IEnumerable<Element> Labels(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_ContourLabels).WhereElementIsNotElementType().Where(Tools.Bare);

    public override JsonObject Read(Work work, Element e)
    {
        var o = base.Read(work, e);
        o["type"] = work.Doc.GetElement(e.GetTypeId())?.UniqueId;
        o["shows"] = new JsonArray(Strokes.Words(Place(e), e.Id).Select(t => (JsonNode)t.Trim()).ToArray());
        return o;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        Along(ViewOf(work, a), a);
        var doc = work.Doc;
        if (e is not null || Labels(doc).Any()) return null;
        // The tool wants contours under the line, and there may be none yet. So it gets a slope of its own.
        var (z, side) = (0.0, 6000.0.Ft());
        var (bench, land) = transact.Do("Archi: working view and terrain", a.At, () =>
        {
            var view = Tools.Bench(doc);
            z = view.GenLevel.ProjectElevation;
            view.AreModelCategoriesHidden = false;
            var type = new FilteredElementCollector(doc).OfClass(typeof(ToposolidType)).FirstElementId();
            XYZ At(double x, double y, double up) => new(x, y, z + up);
            var made = Toposolid.Create(doc, [At(0, 0, 0), At(side, 0, 0), At(side, side, side / 2), At(0, side, side / 2)], type, view.GenLevel.Id);
            // Below the plane that cuts the plan, or its contours would not be seen there.
            made.Set(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM, -side / 2, a.At);
            view.IsolateElementTemporary(made.Id);
            return (view, made);
        });
        Tools.In(bench, doc, ui => Tools.Click(ui, "ID_SITE_LABEL_CONTOURS", a.At, new XYZ(side / 2, -side / 10, z), new XYZ(side / 2, side * 1.1, z)));
        var drawn = Labels(doc).FirstOrDefault() ?? throw new Refusal("revit_refused", "Revit did not place the contour labels", a.At);
        var made = transact.Do("Archi: labels on view", a.At, () => Copy(drawn, ViewOf(work, a), a));
        transact.Do("Archi: remove the working view and terrain", a.At, () => doc.Delete([bench.Id, land.Id]));
        // Revit takes away labels that cross no contour. Until now they may have crossed only those of the slope.
        return made.IsValidObject ? made : throw new Refusal("revit_refused", "The segment does not cross any contour on this view: check where the terrain is and whether it is visible", a.At);
    }

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun ?? Copy(Labels(work.Doc).First(), ViewOf(work, a), a);
        if (a.New("type")) made.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (!base.Change(work, e, a)) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        return true;
    }
}
