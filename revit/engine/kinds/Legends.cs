using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A legend. Programs can only copy one, with all that a person has set in it, so a clean one is made by Revit's own command.</summary>
sealed class LegendKind : ViewKind<View>
{
    public override string Name => "legend";
    public override string Title => "legend";
    public override string Synonyms => "conventional symbols, symbols legend, symbol key, explanation of symbols, legend table, symbol schedule, key";
    protected override bool Fits(View view) => Has(view);
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields => [NameField, ScaleField, DetailField, TemplateField];

    public static bool Has(Element e) => e is View { IsTemplate: false, ViewType: ViewType.Legend };
    static IEnumerable<View> Legends(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(Has);

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, before, made) = (work.Doc, Legends(work.Doc).Select(v => v.Id).ToHashSet(), (View?)null);
        Tools.In(null, doc, ui =>
        {
            Window.Open(doc, "ID_VIEW_NEW_LEGEND", a.At, w => w.Accept());
            made = Legends(doc).FirstOrDefault(v => !before.Contains(v.Id));
            // Revit is going to show the new one, but a little later. Only after that the view of the person can come back.
            if (made is not null) Tools.Until(() => ui.ActiveView.Id == made.Id, 1000);
        });
        return made;
    }

    protected override View Make(Work work, Args a) => work.Begun as View ?? throw new Refusal("revit_refused", "Revit did not create a legend", a.At);
    protected override void ReadOwn(Work work, View view, JsonObject into) { }
    protected override void Apply(Work work, View view, Args a) { }
}

/// <summary>What a type looks like, shown on a legend. The first one of a file is placed by Revit's own tool, the others are its copies.</summary>
sealed class LegendComponentKind : ElementKind
{
    static readonly (string, int)[] Directions = [("plan", -8), ("ceiling_plan", -4), ("front", -7), ("back", -6), ("left", -10), ("right", -9), ("section", -5), ("3d", -3)];
    static readonly (string, int)[] Details = [("by_view", 0), ("coarse", 1), ("medium", 2), ("fine", 3)];

    public override string Name => "legend_component";
    public override string Group => "annotation";
    public override string Title => "type representation on a legend";
    public override string Synonyms => "door on a legend, window on a legend";
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_LegendComponents;
    public override bool OnScreen(Document doc) => !Components(doc).Any();
    public override Field[] Fields =>
    [
        Field.Ref<View>("legend", "Legend", LegendKind.Has), Field.Ref<ElementType>("type", "What to show: a door, wall, floor or furniture type"),
        new("center_mm", Kind.Point, "Center of the representation [x, y] on the legend, mm at full size") { Moves = true },
        new("looks", Kind.Choice, "How to show: plan, ceiling plan, front, back, left, right, section, 3D. What is available depends on the type") { Options = Directions.Keys() },
        new("detail", Kind.Choice, "Detail level; if not named, as on the legend") { Options = Details.Keys(), Optional = true },
        Field.Mm("host_length_mm", "Length of the piece of wall, floor or pipe. Others have none", 1) with { Optional = true, None = true },
    ];

    static IEnumerable<Element> Components(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_LegendComponents).WhereElementIsNotElementType().Where(Tools.Bare);
    static int Whole(Element e, BuiltInParameter which) => e.get_Parameter(which).AsInteger();
    static View Legend(Element e) => (View)e.Document.GetElement(e.OwnerViewId);

    static XYZ Centre(Element e)
    {
        var box = e.get_BoundingBox(Legend(e)) ?? throw new Refusal("not_supported", "The representation is empty: this type is not visible from this side");
        return (box.Min + box.Max) / 2;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var length = e.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_LENGTH);
        return new()
        {
            ["legend"] = Legend(e).UniqueId, ["type"] = work.Doc.GetElement(e.get_Parameter(BuiltInParameter.LEGEND_COMPONENT).AsElementId())?.UniqueId, ["center_mm"] = Plan.Point(Centre(e)),
            ["looks"] = Directions.Key(Whole(e, BuiltInParameter.LEGEND_COMPONENT_VIEW)) ?? $"other: {e.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_VIEW).AsValueString()}",
            ["detail"] = Details.Key(Whole(e, BuiltInParameter.LEGEND_COMPONENT_DETAIL_LEVEL)), ["host_length_mm"] = length is { IsReadOnly: false } ? length.AsDouble().Mm() : null,
        };
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null || Components(work.Doc).Any()) return null;
        Tools.In(work.Get<View>(a, "legend"), work.Doc, ui => Tools.Click(ui, "ID_OBJECTS_LEGEND_COMPONENT", a.At, XYZ.Zero));
        return Components(work.Doc).FirstOrDefault() ?? throw new Refusal("revit_refused", "Revit did not place the representation on the legend", a.At);
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, legend) = (work.Doc, work.Get<View>(a, "legend"));
        var e = work.Begun;
        if (e is null)
        {
            var like = Components(doc).OrderByDescending(c => c.OwnerViewId == legend.Id).First();
            e = doc.GetElement(ElementTransformUtils.CopyElements(Legend(like), [like.Id], legend, null, new CopyPasteOptions()).First());
            e.Pinned = false;
            legend.SetElementOverrides(e.Id, new OverrideGraphicSettings());
        }
        Tune(work, e, a);
        return e;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("legend")) return false;
        Tune(work, e, a);
        return true;
    }

    void Tune(Work work, Element e, Args a)
    {
        if (a.New("type"))
        {
            var type = work.Get<ElementType>(a, "type");
            if (!Set(e, BuiltInParameter.LEGEND_COMPONENT, type.Id)) throw new Refusal("bad_args", $"Revit does not show '{type.Name}' ({type.Category?.Name}) on a legend", a.Where("type"));
        }
        if ((a.New("looks") || a.New("type")) && !Set(e, BuiltInParameter.LEGEND_COMPONENT_VIEW, Directions.Of(a.Text("looks"))))
            throw new Refusal("bad_args", $"This type cannot be shown this way: {a.Text("looks")}", a.Where("looks"));
        if (a.New("detail")) Set(e, BuiltInParameter.LEGEND_COMPONENT_DETAIL_LEVEL, Details.Of(a.Text("detail")));
        if (a.New("host_length_mm") && !Set(e, BuiltInParameter.LEGEND_COMPONENT_LENGTH, a.Number("host_length_mm").Ft()))
            throw new Refusal("bad_args", "This type has no host length from this side", a.Where("host_length_mm"));
        Reseat(work, e, a);
    }

    /// <summary>False when Revit does not take the value. What does not fit the type makes it fail inside.</summary>
    static bool Set(Element e, BuiltInParameter which, object value)
    {
        try { return e.get_Parameter(which).Take(value); }
        catch (Exception x) when (x is SEHException or Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }

    public override void Reseat(Work work, Element e, Args a)
    {
        work.Doc.Regenerate();
        var by = Plan.At(a.Point("center_mm")) - Centre(e);
        if (!Plan.Near(XYZ.Zero, by)) ElementTransformUtils.MoveElement(work.Doc, e.Id, new XYZ(by.X, by.Y, 0));
    }

    public override BuiltInParameter[] Covers =>
        [BuiltInParameter.LEGEND_COMPONENT, BuiltInParameter.LEGEND_COMPONENT_VIEW, BuiltInParameter.LEGEND_COMPONENT_DETAIL_LEVEL, BuiltInParameter.LEGEND_COMPONENT_LENGTH];
}
