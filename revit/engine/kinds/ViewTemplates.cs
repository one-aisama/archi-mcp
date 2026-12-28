using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What a template holds, all its views show alike, and none of them can be told otherwise.</summary>
sealed class ViewTemplateKind : ElementKind
{
    static readonly (string For, ViewType[] Of)[] Sorts =
    [
        ("plan", [ViewType.FloorPlan, ViewType.EngineeringPlan, ViewType.AreaPlan]), ("ceiling_plan", [ViewType.CeilingPlan]), ("section", [ViewType.Section, ViewType.Elevation, ViewType.Detail]),
        ("model", [ViewType.ThreeD]), ("drafting", [ViewType.DraftingView]),
    ];

    /// <summary>The words for what a template may hold. What has no word goes under its name in Revit, as the parameters a project adds to its views do.</summary>
    static readonly (string Word, BuiltInParameter[] By)[] Words =
    [
        ("scale", [BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC, BuiltInParameter.VIEW_SCALE_PULLDOWN_IMPERIAL, BuiltInParameter.VIEW_SCALE]), ("detail", [BuiltInParameter.VIEW_DETAIL_LEVEL]),
        ("style", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_MODEL, BuiltInParameter.MODEL_GRAPHICS_STYLE_ANON_DRAFT]), ("discipline", [BuiltInParameter.VIEW_DISCIPLINE]), ("phase_filter", [BuiltInParameter.VIEW_PHASE_FILTER]),
        ("range", [BuiltInParameter.PLAN_VIEW_RANGE]), ("underlay_looks", [BuiltInParameter.VIEW_UNDERLAY_ORIENTATION]), ("north", [BuiltInParameter.PLAN_VIEW_NORTH]),
        ("model", [BuiltInParameter.VIS_GRAPHICS_MODEL]), ("annotation", [BuiltInParameter.VIS_GRAPHICS_ANNOTATION]), ("analytical", [BuiltInParameter.VIS_GRAPHICS_ANALYTICAL_MODEL]),
        ("import", [BuiltInParameter.VIS_GRAPHICS_IMPORT]), ("filters", [BuiltInParameter.VIS_GRAPHICS_FILTERS]),
        ("shadows", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_SHADOWS]), ("lighting", [BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_LIGHTING]), ("far_clipping", [BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING]),
    ];

    static readonly Field[] Looks = new[] { Common.Scale, Common.Detail, Common.Style, Common.Discipline, Common.Filter }.Concat(Sun.Fields).Concat(PlanKind.RangeFields).Concat(PlanKind.SightFields).Concat(Graphics.Fields())
        
        // Of two ways to say one thing naming one still takes the other away.
        .Select(f => f with { Optional = true, Of = f.Of is { } of && of.Replace("template", "").Trim() is { Length: > 0 } other ? other : null, Unless = null }).ToArray();

    public override string Name => "view_template";
    public override string Group => "views";
    public override string Title => "view template: what it holds is the same in all its views";
    public override string Synonyms => "same graphic settings, same look for all plans, "
        + "consistent view appearance, drawing standard, view settings, uniform plan style, standard drawing view, set up a view once";
    public override Type UniqueByName => typeof(View);
    public override bool Is(Element e) => e is View { IsTemplate: true } view && SortOf(view) is not null;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Template name"), new("for", Kind.Choice, "For which views: plans, ceiling plans, sections with elevations and details, 3D, drafting") { Options = Sorts.Select(s => s.For).ToArray() },
        new("holds", Kind.Texts, $"What the template holds; each view decides the rest itself. Not given: holds what is named in the command. Words: {string.Join(", ", Words.Select(w => w.Word))}; anything else is the name of a view parameter, as in Revit")
        {
            Optional = true, Alike = (_, asked, got) => Plain(JsonNode.Parse(asked)!).SetEquals(Plain(got)),
        },
        .. Looks,
    ];

    static HashSet<string> Plain(JsonNode texts) => texts.AsArray().Select(t => t!.ToString().Trim().ToLowerInvariant()).ToHashSet();
    static string? SortOf(View view) => Sorts.FirstOrDefault(s => s.Of.Contains(view.ViewType)).For;

    // ---- what is held

    static HashSet<ElementId> Held(View template) => template.GetTemplateParameterIds().Except(template.GetNonControlledTemplateParameterIds()).ToHashSet();
    static bool Any(IEnumerable<ElementId> held, params BuiltInParameter[] by) => held.Any(i => by.Contains((BuiltInParameter)i.Value));

    static string Word(Document doc, ElementId id) =>
        id.Value > 0 ? doc.GetElement(id)?.Name ?? id.ToString() : Words.FirstOrDefault(w => w.By.Contains((BuiltInParameter)id.Value)).Word ?? ((BuiltInParameter)id.Value).ToString();

    static JsonArray Told(View template) => new(Held(template).Select(id => Word(template.Document, id)).Distinct().OrderBy(w => Array.FindIndex(Words, x => x.Word == w) is var i && i < 0 ? int.MaxValue : i).ThenBy(w => w, StringComparer.Ordinal).Select(w => (JsonNode)w).ToArray());

    /// <summary>All that a view or a template shows, held or not, under the names of the fields.</summary>
    static JsonObject Values(Work work, View view)
    {
        var o = new JsonObject();
        Common.Read(work, view, o);
        if (view is ViewPlan plan)
        {
            PlanKind.ReadRange(plan, o);
            PlanKind.ReadSight(plan, o);
        }
        Graphics.Read(work, view, o);
        return o;
    }

    /// <summary>What the template itself, or a view, shows of all that the template holds.</summary>
    static JsonObject HeldValues(Work work, View template, View? of = null)
    {
        var (held, o) = (Held(template), Values(work, of ?? template));
        foreach (var (field, by) in Template.Sets) if (!Any(held, by)) o.Remove(field);
        if (o["categories"] is JsonArray rows) Keep(rows, r => work.Sorts.Find(r!["category"]!.ToString()) is { } s && Any(held, s.By));
        if (o["hide_all"] is JsonArray groups) Keep(groups, g => Words.FirstOrDefault(w => w.Word == g!.ToString()).By is not { } by || Any(held, by));
        return o;

        static void Keep(JsonArray list, Func<JsonNode?, bool> stays) { for (int i = list.Count - 1; i >= 0; i--) if (!stays(list[i])) list.RemoveAt(i); }
    }

    /// <summary>In what the view shows otherwise than the template tells.</summary>
    public static Sheet Against(Work work, View template, View view)
    {
        var (held, shown) = (HeldValues(work, template), JsonNode.Parse(HeldValues(work, template, view).Text())!.AsObject());
        // Whatever north the template holds, a scope box turns the view its own way.
        if (Crops.Box(view) is not null) held.Remove("north");
        return Sheet.Compare(work, Looks, held, shown);
    }

    public override JsonObject Read(Work work, Element e)
    {
        var template = (View)e;
        var o = HeldValues(work, template);
        (o["name"], o["for"], o["holds"]) = (template.Name, SortOf(template), Told(template));
        return o;
    }

    // ---- making and changing

    public override Element Create(Work work, Args a)
    {
        var sample = Sample(work.Doc, a);
        sample.ViewTemplateId = ElementId.InvalidElementId;
        var made = sample.CreateViewTemplate();
        work.Doc.Delete(sample.Id);
        Change(work, made, a);
        return made;
    }

    /// <summary>Revit makes a template only out of a view, so there is one for this moment.</summary>
    static View Sample(Document doc, Args a)
    {
        ElementId Of(ViewFamily family) => Draw.FamilyType(doc, family);
        switch (a.Text("for"))
        {
            case "section":
                var upright = Transform.Identity;
                (upright.BasisX, upright.BasisY, upright.BasisZ) = (XYZ.BasisX, XYZ.BasisZ, -XYZ.BasisY);
                return ViewSection.CreateSection(doc, Of(ViewFamily.Section), new BoundingBoxXYZ { Transform = upright, Min = new(-10, -10, 0), Max = new(10, 10, 10) });
            case "model": return View3D.CreateIsometric(doc, Of(ViewFamily.ThreeDimensional));
            case "drafting": return ViewDrafting.Create(doc, Of(ViewFamily.Drafting));
            case var plan:
                var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).FirstElementId();
                if (level == ElementId.InvalidElementId) throw new Refusal("not_found", "The file has no level, and there is no plan without a level", a.Where("for"));
                return ViewPlan.Create(doc, Of(plan == "plan" ? ViewFamily.FloorPlan : ViewFamily.CeilingPlan), level);
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var template = (View)e;
        if (!a.ForNew && a.New("for")) throw new Refusal("not_supported", "A template does not move to views of another kind: create a new one", a.Where("for"));
        var able = template.GetTemplateParameterIds();
        if (Looks.FirstOrDefault(f => a.New(f.Name) && !Any(able, Template.Sets.First(s => s.Field == f.Name).By)) is { } odd)
            throw new Refusal("bad_args", $"{odd.Title}: a template for '{a.Text("for")}' does not have this", a.Where(odd.Name));
        Rename(template, a);
        Common.Apply(work, template, a);
        if (template is ViewPlan plan)
        {
            PlanKind.ApplySight(plan, a);
            PlanKind.SetRange(plan, a);
        }
        Graphics.Apply(work, template, a);
        Hold(work, template, able, a);
        return true;
    }

    static void Hold(Work work, View template, ICollection<ElementId> able, Args a)
    {
        var told = Looks.Where(f => a.New(f.Name)).SelectMany(f => By(work, a, f.Name).Select(by => (Field: f.Name, By: by))).ToList();
        var want = a.New("holds") ? a.Texts("holds").SelectMany((word, i) => Ids(template.Document, able, word, $"{a.Where("holds")}[{i}]")).ToHashSet() : a.ForNew ? [] : Held(template);
        if (a.Named("holds") && told.FirstOrDefault(t => !Any(want, t.By)).Field is { } loose)
            throw new Refusal("bad_args", $"{a.Spec(loose).Title}: named, but it is not in holds, so the views would not get it", a.Where(loose));
        want.UnionWith(able.Where(i => told.Any(t => t.By.Contains((BuiltInParameter)i.Value))));
        if (want.Count == 0) throw new Refusal("bad_args", "Such a template holds nothing: give at least one value or holds", a.Where("holds"));
        template.SetNonControlledTemplateParameterIds(able.Where(i => !want.Contains(i)).ToList());

        // What is no longer held is no longer told, and what is told by name is held from now on.
        var now = HeldValues(work, template);
        if (!a.Named("holds")) a.Yield("holds", Told(template));
        foreach (var f in Looks) if (!a.Named(f.Name) && (f.Name == "hide_all" || !now.ContainsKey(f.Name))) a.Yield(f.Name, now[f.Name]?.DeepClone());
        a.Drop("categories", c => work.Sorts.Find(c.Text("category")) is { } s && !Any(want, s.By));
    }

    /// <summary>What a template has to hold for this value to reach its views. Categories and groups of them are held by sorts.</summary>
    static IEnumerable<BuiltInParameter[]> By(Work work, Args a, string field) => field switch
    {
        "categories" => a.Given(field).Select(c => new[] { work.Sorts.Of(c, "category").By }), "hide_all" => a.Texts(field).Select(g => Words.FirstOrDefault(w => w.Word == g).By).Where(by => by is not null),
        _ => [Template.Sets.First(s => s.Field == field).By],
    };

    static IEnumerable<ElementId> Ids(Document doc, ICollection<ElementId> able, string word, string at)
    {
        var found = able.Where(i => Work.Same(Word(doc, i), word)).ToList();
        return found.Count > 0 ? found : throw new Refusal("bad_args", $"Such a template cannot hold '{word}'. Allowed: {string.Join(", ", able.Select(i => Word(doc, i)).Distinct())}", at);
    }
}

/// <summary>The same as "create template from the current view".</summary>
sealed class TemplateOfView : EditCommand
{
    public override string Name => "view.to_template";
    public override string Group => "views";
    public override string Title => "Make a template from a view: it holds everything it can. view_template.change, field holds, releases what is not needed";
    public override string Synonyms => "save view settings, create template from view";
    public override Field[] Fields => [One, new("name", Kind.Text, "Template name"), new("new_id", Kind.Text, "Template id in the project") { Optional = true }];

    protected override void Apply(Edit edit)
    {
        var (work, a, kind) = (edit.Work, edit.Args, ElementKind.Of("view_template"));
        var view = Any(edit, a) is View { IsTemplate: false } v and not ViewSchedule and not ViewSheet ? v : throw new Refusal("bad_args", "A template is made from a model view or a drafting view", a.Where("element"));
        var name = a.Text("name");
        var old = work.Find(name, typeof(View), kind.Is) as View;
        if (old is not null && ViewTemplateKind.Against(work, old, view) is { Ok: false } other) throw new Refusal("exists_different", $"Template '{name}' already exists, and it is different", a.Where("name"), other.ToJson(true));
        var made = old?.Id;
        if (made is null)
        {
            edit.Do(Title, () =>
            {
                var template = view.CreateViewTemplate();
                if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
                template.Name = name;
                made = template.Id;
            });
            Adopt(edit, edit.Doc.GetElement(made), a.TextOr("new_id"), null);
        }
        edit.Prove(made!, "template from a view", now =>
        {
            if (now is not View template) throw Mismatch($"Template '{name}'", a.At, name, null);
            if (ViewTemplateKind.Against(work, template, view) is { Ok: false } differs) throw Mismatch($"Template '{name}' against view '{view.Name}'", a.At, null, differs.ToJson(true));
        });
        edit.Row(new JsonObject { ["element"] = work.NameOf(view), ["template"] = work.NameOf(edit.Doc.GetElement(made)), ["already"] = old is not null });
    }
}

/// <summary>The same as "apply template properties to the current view": the view gets them once and then goes its own way.</summary>
sealed class ApplyTemplate : EditCommand
{
    public override string Name => "view.apply_template";
    public override string Group => "views";
    public override string Title => "Apply a template to views once, without assigning it. The template field of the view itself assigns it";
    public override string Synonyms => "format views the same way, format like another view, apply template to all plans, apply template, apply template to all sections, "
        + "make views look alike";
    public override Field[] Fields => [Many, Field.Ref<View>("template", "Template", v => v is View { IsTemplate: true }), OverHand];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var template = work.Get<View>(a, "template");
        foreach (var e in Editables(edit))
        {
            if (e is not View { IsTemplate: false } view) throw new Refusal("bad_args", $"'{work.Words(e)}' is not a view", a.Where("elements"));
            if (edit.Doc.GetElement(view.ViewTemplateId) is View own)
                throw new Refusal("not_supported", $"View '{view.Name}' is controlled by template '{own.Name}', which will restore its own values. Remove it (template: null) or assign a new one with the template field", a.Where("elements"));
            bool already = ViewTemplateKind.Against(work, template, view).Ok;
            if (!already) edit.Do(Title, () => view.ApplyViewTemplateParameters(template));
            edit.Prove(view.Id, "template applied", now =>
            {
                if (now is View v && ViewTemplateKind.Against(work, template, v) is { Ok: false } differs) throw Mismatch($"View '{v.Name}' after template '{template.Name}'", a.At, null, differs.ToJson(true));
            });
            edit.Row(new JsonObject { ["element"] = work.NameOf(view), ["already"] = already });
        }
    }
}
