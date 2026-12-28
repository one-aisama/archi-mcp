using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A type of views: the heading they stand under in the project, the marks that show them on other drawings, and the template every new one gets.</summary>
sealed class ViewTypeKind : ElementKind
{
    static readonly (string, ViewFamily)[] Families =
    [
        ("plan", ViewFamily.FloorPlan), ("structural_plan", ViewFamily.StructuralPlan), ("ceiling_plan", ViewFamily.CeilingPlan), ("area_plan", ViewFamily.AreaPlan), ("section", ViewFamily.Section), ("detail", ViewFamily.Detail),
        ("elevation", ViewFamily.Elevation), ("model", ViewFamily.ThreeDimensional), ("drafting", ViewFamily.Drafting), ("legend", ViewFamily.Legend), ("schedule", ViewFamily.Schedule), ("sheet", ViewFamily.Sheet),
    ];
    static readonly (string, PlanViewDirection)[] Directions = [("down", PlanViewDirection.Down), ("up", PlanViewDirection.Up)];
    static readonly (string Field, BuiltInParameter Of)[] Marks = [("callout_mark", BuiltInParameter.CALLOUT_TAG), ("section_mark", BuiltInParameter.SECTION_TAG), ("elevation_mark", BuiltInParameter.ELEVATN_TAG)];

    public override string Name => "view_type";
    public override string Group => "views";
    public override string Title => "view type: section of the view list, marks on other drawings and the template for new views";
    public override string Synonyms => "section mark type, project browser folders";
    public override Type GoesByName => typeof(ViewFamilyType);
    public override bool Is(Element e) => e is ViewFamilyType t && Families.Key(t.ViewFamily) is not null;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"), new("for", Kind.Choice, "For which views: floor plans, structural plans, ceiling plans, area plans, sections, details, elevations, 3D, drafting, legends, schedules, sheets") { Options = Families.Keys() },
        Field.Ref<View>("template", "Template that every new view created in Revit itself receives; null: no template", v => v is View { IsTemplate: true }) with { Optional = true, None = true },
        Field.Ref<ElementType>("callout_mark", "Callout mark type") with { Optional = true }, Field.Ref<ElementType>("section_mark", "Section mark type") with { Optional = true }, Field.Ref<ElementType>("elevation_mark", "Elevation mark type") with { Optional = true },
        new("reference_label", Kind.Text, "What is written by a mark that refers to another view of the same kind, for example 'Sim.'") { Optional = true },
        new("looks", Kind.Choice, "Structural plan: look down or up") { Options = Directions.Keys(), Optional = true },
    ];

    /// <summary>Names are kept apart within one sort of views only.</summary>
    public override bool KnownByItself => true;
    public override Element? Twin(Work work, Args asked) => new FilteredElementCollector(work.Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
        .FirstOrDefault(t => t.ViewFamily == Families.Of(asked.Text("for")) && Work.Same(t.Name, asked.Text("name")));

    static ElementType? Mark(ViewFamilyType type, BuiltInParameter by) => type.get_Parameter(by) is { } p ? type.Document.GetElement(p.AsElementId()) as ElementType : null;

    public override JsonObject Read(Work work, Element e)
    {
        var type = (ViewFamilyType)e;
        var o = new JsonObject { ["name"] = type.Name, ["for"] = Families.Key(type.ViewFamily), ["template"] = Look.Uid(work, type.DefaultTemplateId), ["reference_label"] = type.get_Parameter(BuiltInParameter.VIEWER_REFERENCE_LABEL_TEXT)?.AsString() };
        foreach (var (field, by) in Marks) o[field] = Mark(type, by)?.UniqueId;
        if (type.ViewFamily == ViewFamily.StructuralPlan) o["looks"] = Directions.Key(type.PlanViewDirection);
        return o;
    }

    public override Element Create(Work work, Args a)
    {
        var like = (ViewFamilyType)work.Doc.GetElement(Draw.FamilyType(work.Doc, Families.Of(a.Text("for"))));
        if (!like.CanBeCopied) throw new Refusal("not_supported", "Revit does not make new types for such views", a.Where("for"));
        var made = like.Duplicate(a.Text("name"));
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var type = (ViewFamilyType)e;
        if (!a.ForNew && a.New("for")) throw new Refusal("not_supported", "A type does not move to another kind of views: create a new one", a.Where("for"));
        Rename(type, a);
        if (a.New("template") || a.ForNew && a.Names("template"))
        {
            var id = a.Has("template") ? work.Get<View>(a, "template").Id : ElementId.InvalidElementId;
            if (!type.IsValidDefaultTemplate(id)) throw new Refusal("bad_args", $"Template '{a.Text("template")}' is not for such views", a.Where("template"));
            type.DefaultTemplateId = id;
        }
        foreach (var (field, by) in Marks)
        {
            if (!a.New(field)) continue;
            // All marks of one sort go under one family name; Revit has no other way to tell them.
            var now = Mark(type, by) ?? throw new Refusal("not_supported", $"{a.Spec(field).Title}: such views do not have it", a.Where(field));
            var mark = work.Get<ElementType>(a, field);
            if (mark.FamilyName != now.FamilyName) throw new Refusal("bad_args", $"'{mark.Name}' is not a {now.FamilyName.ToLowerInvariant()}. Allowed: {string.Join("; ", new FilteredElementCollector(work.Doc).OfClass(typeof(ElementType)).Cast<ElementType>().Where(t => t.FamilyName == now.FamilyName).Select(t => t.Name))}", a.Where(field));
            type.Set(by, mark.Id, a.Where(field));
        }
        if (a.New("reference_label")) type.Set(BuiltInParameter.VIEWER_REFERENCE_LABEL_TEXT, a.Text("reference_label"), a.Where("reference_label"));
        if (!a.New("looks")) return true;
        if (type.ViewFamily != ViewFamily.StructuralPlan) throw new Refusal("bad_args", "Only structural plans have a view direction", a.Where("looks"));
        type.PlanViewDirection = Directions.Of(a.Text("looks"));
        return true;
    }
}
