using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A mark that names another view with its sheet and leads there. Programs cannot make one, so Revit's own tool puts it.</summary>
sealed class ViewReferenceKind : AnnotationKind
{
    const string Tool = "PP_ReferenceViewerEditor", Sorts = "REFERENCE_VIEWER_UI_TARGET_FILTER", Targets = "REFERENCE_VIEWER_UI_TARGET_VIEW";
    const long EverySort = 0;

    public override string Name => "view_reference";
    public override string Title => "view reference: view and sheet number, used to go to that view";
    public override string Synonyms => "detail reference, sheet reference";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_ReferenceViewer;
    public override Field[] Fields =>
    [
        ViewField, Field.Ref<View>("target", "View the reference leads to", v => v is View { IsTemplate: false } and not ViewSheet), PositionField,
        Field.Ref<ElementType>("type", "Reference type", t => t.get_Parameter(BuiltInParameter.REFERENCE_VIEWER_ATTR_TAG) is not null) with { Optional = true },
        new("shows", Kind.Text, "What is written on it: view number / sheet number") { Computed = true, Optional = true },
    ];

    static IEnumerable<Element> References(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_ReferenceViewer).WhereElementIsNotElementType();
    static View On(Element e) => (View)e.Document.GetElement(e.OwnerViewId);

    static XYZ Centre(Element e)
    {
        var box = e.get_BoundingBox(On(e));
        return (box.Min + box.Max) / 2;
    }

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["view"] = On(e).UniqueId, ["target"] = work.Doc.GetElement(e.get_Parameter(BuiltInParameter.REFERENCE_VIEWER_TARGET_VIEW).AsElementId())?.UniqueId,
        ["position_mm"] = Place(On(e), Centre(e)), ["type"] = work.Doc.GetElement(e.GetTypeId())?.UniqueId,
        ["shows"] = Shows(e),
    };

    static string Shows(Element e) => $"{e.get_Parameter(BuiltInParameter.VIEWER_DETAIL_NUMBER)?.AsString()} / {e.get_Parameter(BuiltInParameter.VIEWER_SHEET_NUMBER)?.AsString()}";

    /// <summary>Its place is that of its middle, and the middle moves by itself when what is written there gets longer or shorter.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        if (values["shows"]?.GetValue<string>() == Shows(e)) return values;
        var known = values.DeepClone().AsObject();
        known.Remove("position_mm");
        return known;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, view, target, before) = (work.Doc, ViewOf(work, a), work.Get<View>(a, "target"), References(work.Doc).Select(r => r.Id).ToHashSet());
        Tools.In(view, doc, ui => Tools.Click(ui, "ID_NEW_REFERENCE_VIEWER", a.At, [At(view, a)], null, () =>
        {
            Ribbon.Choose(Tool, Sorts, v => v == EverySort);
            if (!Ribbon.Choose(Tool, Targets, v => v == target.Id.Value)) throw new Refusal("not_supported", $"Revit does not place a reference to '{target.Name}' in view '{view.Name}'", a.Where("target"));
        }));
        return References(doc).FirstOrDefault(r => !before.Contains(r.Id));
    }

    public override Element Create(Work work, Args a)
    {
        var e = work.Begun ?? throw new Refusal("revit_refused", "Revit did not place the view reference", a.At);
        Tune(work, e, a);
        return e;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("view", "target")) return false;
        Tune(work, e, a);
        return true;
    }

    static void Tune(Work work, Element e, Args a)
    {
        if (a.New("type")) e.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        if (!a.AnyNew("position_mm", "type")) return;
        work.Doc.Regenerate();
        var way = Flat.Along(On(e), At(On(e), a) - Centre(e));
        if (way.GetLength() > 1e-9) ElementTransformUtils.MoveElement(work.Doc, e.Id, way);
    }
}
