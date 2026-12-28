using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A part of a plan, a section or an elevation drawn apart and larger. Its frame lies in the plane of the view it is taken from.</summary>
sealed class CalloutKind : ViewKind<View>
{
    public override string Name => "callout";
    public override string Title => "callout of a plan, section or elevation, detail: a part of a view separately and larger";
    public override string Synonyms => "cornice detail, junction detail, "
        + "detail, detail view, enlarged plan, callout, connection detail, "
        + "roof detail, window detail, blow up detail";
    protected override bool Fits(View view) => view is ViewPlan or ViewSection && view.IsCallout;
    protected override Field TypeField => Field.Ref<ViewFamilyType>("type", "View type: the same kind as the parent view's, or detail. If not named: as the parent's", t => ((ViewFamilyType)t).ViewFamily is ViewFamily.FloorPlan or ViewFamily.CeilingPlan or ViewFamily.StructuralPlan or ViewFamily.AreaPlan or ViewFamily.Section or ViewFamily.Elevation or ViewFamily.Detail) with { Optional = true };
    public override Field[] Fields =>
    [
        NameField, Field.Ref<View>("of", "The view whose part to show: a plan, section, elevation or detail", v => v is ViewPlan or ViewSection && !((View)v).IsTemplate),
        Field.Numbers("center_mm", 3, "Middle of the callout: model point [x, y, z], mm. The coordinate across the view changes nothing"),
        Field.Mm("width_mm", "Callout width", 1), Field.Mm("height_mm", "Callout height: on a plan, along the top of the sheet", 1),
        ScaleField, DetailField, TemplateField,
        .. PlanKind.RangeFields.Select(f => f with { Optional = true, Title = f.Title + ". Only for a plan callout of its own kind; if not named: as in the parent view" }),
        .. ModelFields(upright: true).Where(f => f.Name != Crops.Contour.Name),
    ];

    static (XYZ Centre, double Width, double Height) Frame(View view)
    {
        var box = view.CropBox;
        return (box.Transform.OfPoint(new((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, 0)), box.Max.X - box.Min.X, box.Max.Y - box.Min.Y);
    }

    /// <summary>The same place of the drawing: how far along the look of the view a point is says nothing.</summary>
    static bool Meets(View view, XYZ a, XYZ b) => (a - b) is var d && Math.Abs(d.DotProduct(view.RightDirection)).Mm() <= Sheet.LengthTolerance && Math.Abs(d.DotProduct(view.UpDirection)).Mm() <= Sheet.LengthTolerance;

    protected override void ReadOwn(Work work, View view, JsonObject into)
    {
        into["of"] = Look.Uid(work, view.GetCalloutParentId());
        if (view is ViewPlan plan) PlanKind.ReadRange(plan, into);
        if (!view.CropBoxActive) { into["center_mm"] = into["width_mm"] = into["height_mm"] = "crop is off"; return; }
        var (centre, width, height) = Frame(view);
        // The point it was asked by is told back while it still names this place.
        var asked = Note.Read(view)?["center_mm"] is JsonArray p ? new XYZ(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft()) : null;
        into["center_mm"] = Facts.Mm(asked is not null && Meets(view, asked, centre) ? asked : centre);
        (into["width_mm"], into["height_mm"]) = (width.Mm(), height.Mm());
    }

    protected override View Make(Work work, Args a)
    {
        var parent = work.Get<View>(a, "of");
        if (!ViewSection.IsParentViewValidForCallout(work.Doc, parent.Id)) throw new Refusal("not_supported", $"Revit makes no callouts of view '{parent.Name}': a plan, section, elevation or detail is needed", a.Where("of"));
        var type = a.Has("type") ? work.Get<ViewFamilyType>(a, "type").Id : parent.GetTypeId();
        if (!ViewSection.IsViewFamilyTypeValidForCallout(work.Doc, type, parent.Id)) throw new Refusal("bad_args", $"View '{parent.Name}' cannot have such a callout: a type of the same kind as its own, or detail, is needed", a.Where("type"));
        var (centre, half) = (a.Point3("center_mm"), parent.RightDirection * (a.Number("width_mm").Ft() / 2) + parent.UpDirection * (a.Number("height_mm").Ft() / 2));
        return ViewSection.CreateCallout(work.Doc, parent.Id, type, centre - half, centre + half);
    }

    protected override void Apply(Work work, View view, Args a)
    {
        if (!a.ForNew && a.New("of")) throw new Refusal("not_supported", "A callout does not move to another view: delete it and create a new one", a.Where("of"));
        if (view is ViewPlan plan) PlanKind.SetRange(plan, a);
        else if (PlanKind.RangeFields.FirstOrDefault(f => a.New(f.Name)) is { } range)
            throw new Refusal("bad_args", "Such a callout has no cut plane of its own: only a plan callout has one", a.Where(range.Name));
        if (!a.AnyNew("center_mm", "width_mm", "height_mm")) return;
        work.Doc.Regenerate();
        view.CropBoxActive = true;
        var (box, centre) = (view.CropBox, a.Point3("center_mm"));
        var (middle, x, y) = (box.Transform.Inverse.OfPoint(centre), a.Number("width_mm").Ft() / 2, a.Number("height_mm").Ft() / 2);
        view.CropBox = new BoundingBoxXYZ { Transform = box.Transform, Min = new(middle.X - x, middle.Y - y, box.Min.Z), Max = new(middle.X + x, middle.Y + y, box.Max.Z) };
        Note.Write(view, new JsonObject { ["center_mm"] = Facts.Mm(centre) });
        work.Doc.Regenerate();
    }
}

/// <summary>A sheet of drawing paper inside the project: what stands on it is drawn and has nothing behind it in the model.</summary>
sealed class DraftingViewKind : ViewKind<ViewDrafting>
{
    public override string Name => "drafting_view";
    public override string Title => "drafting view: a detail or a diagram with lines, without the model";
    public override string Synonyms => "blank sheet for a detail, detail not tied to the model, "
        + "drafting view, detail without model, diagram, drawn detail, typical line detail, clean view";
    protected override ViewFamily[] Families => [ViewFamily.Drafting];
    protected override bool Fits(ViewDrafting view) => view.ViewType == ViewType.DraftingView;
    public override Field[] Fields => [NameField, ScaleField, DetailField, TemplateField, TypeField, Common.Style, Common.Discipline, .. Graphics.Fields()];

    protected override ViewDrafting Make(Work work, Args a) => ViewDrafting.Create(work.Doc, TypeId(work, a));
    protected override void ReadOwn(Work work, ViewDrafting view, JsonObject into) { }
    protected override void Apply(Work work, ViewDrafting view, Args a) { }
}
