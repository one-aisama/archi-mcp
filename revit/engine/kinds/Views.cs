using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What views and their templates have in common, by one field each.</summary>
static class Common
{
    static readonly (string, ViewDetailLevel)[] Details = [("coarse", ViewDetailLevel.Coarse), ("medium", ViewDetailLevel.Medium), ("fine", ViewDetailLevel.Fine)];
    static readonly (string, ViewDiscipline)[] Disciplines =
    [
        ("architectural", ViewDiscipline.Architectural), ("structural", ViewDiscipline.Structural), ("mechanical", ViewDiscipline.Mechanical),
        ("electrical", ViewDiscipline.Electrical), ("plumbing", ViewDiscipline.Plumbing), ("coordination", ViewDiscipline.Coordination),
    ];

    public static Field Scale => new("scale", Kind.Number, "Scale: denominator, 100 means 1:100") { Min = 1, Max = 24000, Whole = true, Of = "template", Unless = "template" };
    public static Field Detail => new("detail", Kind.Choice, "Detail level") { Options = Details.Keys(), Of = "template", Unless = "template" };
    public static Field Style => Views3D.StyleField with { Optional = true };
    public static Field Discipline => new("discipline", Kind.Choice, "Discipline: Revit uses it to dim other disciplines by itself") { Options = Disciplines.Keys(), Optional = true, Of = "template" };
    public static Field Filter => Field.Ref<PhaseFilter>("phase_filter", "Phase filter: how to show existing, new and demolished; null: none") with { Optional = true, None = true, Of = "template" };

    /// <summary>The scale that a view asked for this way will have.</summary>
    public static int ScaleOf(Work work, Args a) => a.Has("scale") ? (int)a.Number("scale") : work.Get<View>(a, "template").Scale;

    public static void Read(Work work, View view, JsonObject into)
    {
        into["scale"] = (double)view.Scale;
        into["detail"] = Details.Key(view.DetailLevel) ?? "not set";
        if (view.HasDisplayStyle()) into["style"] = Views3D.StyleOf(view);
        if (view.HasViewDiscipline()) into["discipline"] = Disciplines.Key(view.Discipline);
        if (view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER) is { } filter) into["phase_filter"] = Look.Uid(work, filter.AsElementId());
        Sun.Read(view, into);
    }

    public static void Apply(Work work, View view, Args a)
    {
        if (a.New("scale")) view.Scale = (int)a.Number("scale");
        if (a.New("detail")) view.DetailLevel = Details.Of(a.Text("detail"));
        if (a.New("style")) view.DisplayStyle = Views3D.Styles.Of(a.Text("style"));
        if (a.New("discipline")) view.Discipline = Disciplines.Of(a.Text("discipline"));
        if (a.New("phase_filter")) view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)!.Set(Look.Ref<PhaseFilter>(work, a, "phase_filter", ElementId.InvalidElementId)!);
        Sun.Apply(view, a);
    }
}

/// <summary>What every view has: a name, a scale, a level of detail and maybe a template.</summary>
abstract class ViewKind<T> : ElementKind where T : View
{
    public override string Group => "views";
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T { IsTemplate: false } view && Fits(view);
    /// <summary>Revit keeps different sorts of views in one class.</summary>
    protected abstract bool Fits(T view);
    /// <summary>The sorts of types such a view may have. The first one is taken when none is named.</summary>
    protected virtual ViewFamily[] Families => [];

    protected static Field NameField => new("name", Kind.Text, "View name");
    protected static Field ScaleField => Common.Scale;
    protected static Field DetailField => Common.Detail;
    protected static Field TemplateField => Field.Ref<View>("template", "View template, it sets some of the properties itself; null: no template", v => v is View { IsTemplate: true }) with { Optional = true, None = true };
    protected virtual Field TypeField => Field.Ref<ViewFamilyType>("type", "View type, the kind of the mark depends on it too", t => Families.Contains(((ViewFamilyType)t).ViewFamily)) with { Optional = true };
    /// <summary>What a view of the model may have besides, the type first.</summary>
    protected Field[] ModelFields(bool upright = false) =>
    [
        TypeField, Common.Style, Common.Discipline, Field.Ref<Phase>("phase", "Phase the view shows") with { Optional = true }, Common.Filter, .. Sun.Fields, .. Graphics.Fields(upright), .. Crops.Shown,
    ];

    protected ElementId TypeId(Work work, Args a) => a.Has("type") ? work.Get<ViewFamilyType>(a, "type").Id : Draw.FamilyType(work.Doc, Families[0]);

    public override JsonObject Read(Work work, Element e)
    {
        var view = (T)e;
        var o = new JsonObject { ["name"] = view.Name, ["template"] = work.Doc.GetElement(view.ViewTemplateId)?.UniqueId, ["type"] = Look.Uid(work, view.GetTypeId()) };
        Common.Read(work, view, o);
        if (view.get_Parameter(BuiltInParameter.VIEW_PHASE) is { } phase) o["phase"] = Look.Uid(work, phase.AsElementId());
        if (Fields.Any(f => f.Name == "categories")) Graphics.Read(work, view, o, Math.Abs(view.ViewDirection.Z) < 0.5 && view is not View3D);
        if (Fields.Any(f => f.Name == Crops.Shown[0].Name)) Crops.Read(view, o);
        ReadOwn(work, view, o);
        // Views of other sorts have more of it than their fields tell.
        foreach (var other in o.Select(p => p.Key).Where(k => Fields.All(f => f.Name != k)).ToList()) o.Remove(other);
        return o;
    }

    public override void Tell(Work work, Element element, JsonObject values)
    {
        if (work.Doc.GetElement(((View)element).GetPrimaryViewId()) is View primary) values["depends_on"] = $"Part of view '{primary.Name}': scale, detail level and everything drawn are shared with it";
    }

    protected abstract void ReadOwn(Work work, T view, JsonObject into);
    protected abstract T Make(Work work, Args a);
    protected abstract void Apply(Work work, T view, Args a);

    public override Element Create(Work work, Args a)
    {
        foreach (var f in Fields) if (!f.Optional && !a.Names(f.Name)) Template.Gives(work.Get<View>(a, "template"), a, f);
        var view = Make(work, a);
        // A view type may carry a default template, which would silently replace the asked values.
        view.ViewTemplateId = ElementId.InvalidElementId;
        work.Stage.Put(view);
        Change(work, view, a);
        if (view.ViewType is ViewType.Section or ViewType.Elevation) Upright.Levels(work, view);
        return view;
    }

    public override JsonObject Recall(Work work, Element e, JsonObject values) => Template.Own((View)e, values);

    public override bool Change(Work work, Element e, Args a)
    {
        var view = (T)e;
        if (!a.New("template")) Template.Allows(view, a);
        // Revit moves a view on its sheet when the scale or the crop changes; its centre has to stay where it was put.
        var placed = new FilteredElementCollector(work.Doc).OfClass(typeof(Viewport)).Cast<Viewport>().Where(p => p.ViewId == view.Id).Select(p => (Viewport: p, Known: work.Look(p), Centre: SheetViewKind.Centre(p))).ToList();
        Rename(view, a);
        // The old template would hold on to the values it sets.
        if (a.New("template")) view.ViewTemplateId = ElementId.InvalidElementId;
        if (a.New("type") && work.Get<ViewFamilyType>(a, "type") is var type && type.Id != view.GetTypeId())
        {
            if (!view.GetValidTypes().Contains(type.Id)) throw new Refusal("not_supported", $"Revit does not switch this view to type '{type.Name}': delete the view and create a new one", a.Where("type"));
            view.ChangeTypeId(type.Id);
        }
        Common.Apply(work, view, a);
        if (a.New("phase")) view.get_Parameter(BuiltInParameter.VIEW_PHASE)!.Set(work.Get<Phase>(a, "phase").Id);
        Graphics.Apply(work, view, a);
        Apply(work, view, a);
        Crops.Apply(view, a);
        if (a.New("template") && a.Has("template"))
        {
            var template = work.Get<View>(a, "template");
            if (!view.IsValidViewTemplate(template.Id)) throw new Refusal("bad_args", $"Template '{template.Name}' is not for this kind of view", a.Where("template"));
            view.ViewTemplateId = template.Id;
            work.Doc.Regenerate();
            Template.Agrees(work, view, a, ReadBack(work, view));
        }
        if (placed.Count > 0) work.Doc.Regenerate();
        foreach (var (viewport, known, centre) in placed)
        {
            if (centre - SheetViewKind.Centre(viewport) is var back && back.GetLength() > 1e-9) viewport.SetBoxCenter(viewport.GetBoxCenter() + back);
            // What the view shows has moved under its centre: the mark must tell where it is now.
            known.Renew |= known.Ours && known.ByHand is null;
        }
        return true;
    }
}

/// <summary>
/// What the template of a view sets by itself. Revit takes another value from a program without a word, and brings
/// its own back when the template is applied again, so such a value is refused beforehand.
/// </summary>
static class Template
{
    public static readonly (string Field, BuiltInParameter[] By)[] Sets =
    [
        ("show_title", [BuiltInParameter.SCHEDULE_SHEET_APPEARANCE_PARAM]), ("show_headers", [BuiltInParameter.SCHEDULE_SHEET_APPEARANCE_PARAM]), ("grid_lines", [BuiltInParameter.SCHEDULE_SHEET_APPEARANCE_PARAM]),
        ("stripes", [BuiltInParameter.SCHEDULE_SHEET_APPEARANCE_PARAM]),
        ("scale", [BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC, BuiltInParameter.VIEW_SCALE_PULLDOWN_IMPERIAL, BuiltInParameter.VIEW_SCALE]), ("detail", [BuiltInParameter.VIEW_DETAIL_LEVEL]),
        ("style", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_MODEL, BuiltInParameter.MODEL_GRAPHICS_STYLE_ANON_DRAFT]),
        ("discipline", [BuiltInParameter.VIEW_DISCIPLINE]), ("phase_filter", [BuiltInParameter.VIEW_PHASE_FILTER]),
        ("cut_mm", [BuiltInParameter.PLAN_VIEW_RANGE]), ("bottom_mm", [BuiltInParameter.PLAN_VIEW_RANGE]), ("depth_mm", [BuiltInParameter.PLAN_VIEW_RANGE]), ("top_mm", [BuiltInParameter.PLAN_VIEW_RANGE]), ("heights_from", [BuiltInParameter.PLAN_VIEW_RANGE]),
        ("north", [BuiltInParameter.PLAN_VIEW_NORTH]), ("underlay_looks", [BuiltInParameter.VIEW_UNDERLAY_ORIENTATION]),
        (Categories, [BuiltInParameter.VIS_GRAPHICS_MODEL, BuiltInParameter.VIS_GRAPHICS_ANNOTATION, BuiltInParameter.VIS_GRAPHICS_ANALYTICAL_MODEL, BuiltInParameter.VIS_GRAPHICS_IMPORT]),
        ("hide_all", [BuiltInParameter.VIS_GRAPHICS_MODEL, BuiltInParameter.VIS_GRAPHICS_ANNOTATION, BuiltInParameter.VIS_GRAPHICS_ANALYTICAL_MODEL, BuiltInParameter.VIS_GRAPHICS_IMPORT]),
        ("sun_time", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_LIGHTING]), ("sun_angles", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_LIGHTING]), ("shadow_intensity", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_LIGHTING]),
        ("sunlight_intensity", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_LIGHTING]), ("sun_path", [BuiltInParameter.VIEW_GRAPH_SUN_PATH]),
        ("fields", [BuiltInParameter.SCHEDULE_FIELDS_PARAM]), ("filters", [BuiltInParameter.SCHEDULE_FILTER_PARAM, BuiltInParameter.VIS_GRAPHICS_FILTERS]),
        ("sorting", [BuiltInParameter.SCHEDULE_GROUP_PARAM]), ("grand_total", [BuiltInParameter.SCHEDULE_GROUP_PARAM]), ("itemized", [BuiltInParameter.SCHEDULE_GROUP_PARAM]),
    ];
    const string Categories = "categories";

    static View? Of(View view) => view.Document.GetElement(view.ViewTemplateId) as View;

    public static bool Holds(View view, params BuiltInParameter[] any) => Of(view) is { } t && HoldsItself(t, any);
    static bool HoldsItself(View template, BuiltInParameter[] any) => template.GetTemplateParameterIds().Except(template.GetNonControlledTemplateParameterIds()).Any(i => any.Contains((BuiltInParameter)i.Value));

    /// <summary>A view may be asked for without what its template sets, but not without what nobody sets.</summary>
    public static void Gives(View template, Args a, Field f)
    {
        if (Sets.FirstOrDefault(s => s.Field == f.Name).By is not { } by || !HoldsItself(template, by)) throw new Refusal("bad_args", $"Not given: {f.Title}. Template '{template.Name}' does not set it", a.Where(f.Name));
    }

    /// <summary>The values without those that the template holds: who edits a template does not edit each of its views.</summary>
    public static JsonObject Own(View view, JsonObject values)
    {
        var own = values.DeepClone().AsObject();
        foreach (var (field, by) in Sets) if (Holds(view, by)) own.Remove(field);
        return own;
    }

    /// <summary>Refuses to write what the template of the view holds. A template may hold only some sorts of categories, so those are looked at one by one when they are written.</summary>
    public static void Allows(View view, Args a)
    {
        if (Sets.FirstOrDefault(s => s.Field != Categories && a.New(s.Field) && Holds(view, s.By)).Field is { } field) throw Refuse(view, a, field);
    }

    public static Refusal Refuse(View view, Args a, string field) => new("read_only_parameter",
        $"{a.Spec(field).Title}: this is set by view template '{Of(view)!.Name}', Revit will restore its value over another one. Change the template itself or remove it: {(view is ViewSchedule ? "element.set, parameter VIEW_TEMPLATE, clear: true" : "template: null")}", a.Where(field));

    /// <summary>After a template is given to a view: what the request names must be what the template sets.</summary>
    public static void Agrees(Work work, View view, Args a, JsonObject now)
    {
        foreach (var (field, by) in Sets)
            if (a.Named(field) && Holds(view, by) && !Sheet.Compare(work, [a.Spec(field)], a.Json, now).Ok)
                throw new Refusal("read_only_parameter", $"{a.Spec(field).Title}: template '{Of(view)!.Name}' itself sets {now[field]?.Text()}, but the command has {a.Json[field]?.Text()}. Give the same or take another template", a.Where(field));
    }
}
