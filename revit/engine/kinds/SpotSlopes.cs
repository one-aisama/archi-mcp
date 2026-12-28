using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How steep a surface is at a point. Programs cannot make this mark, so Revit's own tool puts it.</summary>
sealed class SpotSlopeKind : AnnotationKind
{
    static readonly (string Field, BuiltInParameter By)[] Texts = [("prefix", BuiltInParameter.SPOT_SLOPE_PREFIX), ("suffix", BuiltInParameter.SPOT_SLOPE_SUFFIX)];

    public override string Name => "spot_slope";
    public override string Title => "slope of a surface at a point";
    public override string Synonyms => "label a slope, slope indicator, slope arrow, spot slope, slope at point, show roof slope, ramp slope arrow";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is SpotDimension && e.Category?.BuiltInCategory == BuiltInCategory.OST_SpotSlopes;
    public override Field[] Fields =>
    [
        Field.Ref<Element>("element", "Floor, roof or terrain whose slope to show"), ViewField, PositionField,
        Field.Ref<SpotDimensionType>("type", "Spot slope type", t => t is SpotDimensionType { StyleType: DimensionStyleType.SpotSlope }),
        new("prefix", Kind.Text, "Text before the value") { Optional = true, None = true }, new("suffix", Kind.Text, "Text after the value") { Optional = true, None = true },
        Field.Mm("offset_mm", "Offset of the symbol from the point on paper") with { Optional = true },
    ];

    static IEnumerable<Element> Slopes(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_SpotSlopes).WhereElementIsNotElementType();
    static View On(Element e) => (View)e.Document.GetElement(e.OwnerViewId);

    static Element? Host(SpotDimension spot)
    {
        var all = spot.References;
        return all is { Size: > 0 } ? spot.Document.GetElement(all.get_Item(0).ElementId) : null;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var spot = (SpotDimension)e;
        var o = new JsonObject { ["element"] = Host(spot)?.UniqueId, ["view"] = On(e).UniqueId, ["position_mm"] = Place(On(e), spot.Origin), ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId };
        foreach (var (field, by) in Texts) o[field] = e.get_Parameter(by).AsString() is { Length: > 0 } text ? text : null;
        o["offset_mm"] = e.get_Parameter(BuiltInParameter.SPOT_SLOPE_OFFSET_FROM_REFERENCE).AsDouble().Mm();
        return o;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, view, host, before) = (work.Doc, ViewOf(work, a), work.Get<Element>(a, "element"), Slopes(work.Doc).Select(s => s.Id).ToHashSet());
        var at = At(view, a);
        // The tool takes the uppermost surface at the point. In a section that one is a line, and another click tells on which side of it to stand.
        Tools.Alone(view, host, a.At, transact, ui => Tools.Click(ui, "ID_SPOT_SLOPE", a.At, [.. Enumerable.Repeat(at, view is ViewSection ? 2 : 1)]));
        return Slopes(doc).FirstOrDefault(s => !before.Contains(s.Id));
    }

    public override Element Create(Work work, Args a)
    {
        var e = work.Begun ?? throw new Refusal("revit_refused", "Revit did not place the spot slope: at this point of the view there is no sloped surface of this element, or it is not visible here", a.Where("position_mm"));
        Tune(work, (SpotDimension)e, a);
        return e;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("element", "view")) return false;
        Tune(work, (SpotDimension)e, a);
        return true;
    }

    static void Tune(Work work, SpotDimension e, Args a)
    {
        if (a.New("type")) e.ChangeTypeId(work.Get<SpotDimensionType>(a, "type").Id);
        foreach (var (field, by) in Texts) if (a.New(field)) e.Set(by, a.TextOr(field) ?? "", a.Where(field));
        if (a.New("offset_mm")) e.Set(BuiltInParameter.SPOT_SLOPE_OFFSET_FROM_REFERENCE, a.Number("offset_mm").Ft(), a.Where("offset_mm"));
        if (!a.New("position_mm")) return;
        // Along a surface that is seen as a line Revit goes a little less than it is told, so the rest is gone once more.
        for (int i = 0; i < 3; i++)
        {
            work.Doc.Regenerate();
            var way = Flat.Along(On(e), At(On(e), a) - e.Origin);
            if (way.GetLength().Mm() < 0.001) return;
            ElementTransformUtils.MoveElement(work.Doc, e.Id, way);
        }
    }

    public override BuiltInParameter[] Covers => [.. Texts.Select(t => t.By), BuiltInParameter.SPOT_SLOPE_OFFSET_FROM_REFERENCE];
}
