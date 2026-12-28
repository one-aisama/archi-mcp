using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class CopyView : EditCommand
{
    static readonly (string, ViewDuplicateOption)[] Ways = [("clean", ViewDuplicateOption.Duplicate), ("detailed", ViewDuplicateOption.WithDetailing), ("dependent", ViewDuplicateOption.AsDependent)];

    public override string Name => "view.copy";
    public override string Group => "views";
    public override string Title => "Copy a view: the view alone, with everything drawn on it, or as a part of this view";
    public override string Synonyms => "copy of plan, copy of view, duplicate view, copy with detailing, dependent view, duplicate with detailing, dependent view, "
        + "another such plan, plan for dimensions, copy plan, copy with annotations, create dependent views";
    public override Field[] Fields =>
    [
        One, new("name", Kind.Text, "Name of the copy"),
        new("how", Kind.Choice, "clean: without annotations and dimensions, detailed: with them, dependent: a part of the same view: scale, view and everything drawn are shared, only the crop is its own") { Options = Ways.Keys() },
        new("new_id", Kind.Text, "Id of the copy in the project. Needed when the view itself has an id") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (work, doc, a) = (edit.Work, edit.Doc, edit.Args);
        var source = Any(edit, a) as View ?? throw new Refusal("bad_args", "This is not a view", a.Where("element"));
        if (source is ViewSheet) throw new Refusal("bad_args", "Sheets are copied by sheet.copy", a.Where("element"));
        var (name, id, how) = (a.Text("name"), a.TextOr("new_id"), Ways.Of(a.Text("how")));
        if (id is null && work.IdOf(source) is not null) throw new Refusal("bad_args", $"'{source.Name}' has an id in the project, the copy needs its own new_id", a.Where("new_id"));

        string? Differs(View copy) => copy.ViewType != source.ViewType || copy.IsTemplate != source.IsTemplate ? "a view of another kind"
            : how == ViewDuplicateOption.AsDependent && copy.GetPrimaryViewId() != Primary(source) ? $"not a part of view '{doc.GetElement(Primary(source)).Name}'" : copy.Name != name ? $"name '{copy.Name}'" : null;

        var old = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => v.Name == name && v.ViewType == source.ViewType && v.IsTemplate == source.IsTemplate);
        if (old is not null && Differs(old) is { } why) throw new Refusal("exists_different", $"View '{name}' already exists: {why}", a.Where("name"));
        if (old?.Id == source.Id) throw new Refusal("bad_args", "The copy needs another name", a.Where("name"));
        var made = old?.Id;
        if (made is null)
        {
            if (!source.CanViewBeDuplicated(how)) throw new Refusal("not_supported", $"Revit does not copy view '{source.Name}' this way", a.Where("how"));
            if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                made = source.Duplicate(how);
                doc.GetElement(made).Name = name;
            });
            Adopt(edit, doc.GetElement(made), id, source);
            // What is drawn on the view came along; its marks tell about the originals, and nobody asked for each of these.
            foreach (var e in work.Watch.Added.Except(before).Where(i => i != made).Select(doc.GetElement).Where(e => e is not null && work.Things.Has(e)).ToList()) Adopt(edit, e, null, null);
        }
        edit.Prove(made!, "view copy", now =>
        {
            if ((now is View copy ? Differs(copy) : "it is missing") is { } wrong) throw Mismatch($"Copy '{name}': {wrong}", a.At, name, (now as View)?.Name);
        });
        edit.Row(new JsonObject { ["element"] = work.NameOf(source), ["copy"] = work.NameOf(doc.GetElement(made)), ["already"] = old is not null });
    }

    /// <summary>A part of a part is a part of the whole.</summary>
    static ElementId Primary(View view) => view.GetPrimaryViewId() is var whole && whole != ElementId.InvalidElementId ? whole : view.Id;
}

/// <summary>Single elements hidden or drawn otherwise on one view, whatever their categories and the filters say.</summary>
sealed class LookOnView : EditCommand
{
    public override string Name => "view.look";
    public override string Group => "views";
    public override string Title => "In one view hide, show or recolor individual elements";
    public override string Synonyms => "hide element, remove from view, highlight, color red, make transparent, unhide, override graphics, "
        + "override graphics in view, hide link in view, halftone, isolate, show hidden elements, override color of an element, "
        + "hide link on elevation, hide furniture, make faded, grey out, highlight wall, hide in view";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View", v => v is View { IsTemplate: false }), Many,
        new("reset", Kind.Bool, "First return these elements to their usual look") { Optional = true }, .. Overrides.Fields, OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var view = work.Get<View>(a, "view");
        if (!view.AreGraphicsOverridesAllowed()) throw new Refusal("not_supported", $"Revit does not allow changing the look of elements in view '{view.Name}'", a.Where("view"));
        Guard(work, view, a, a.Where("view"));
        edit.Outcome.Own.Add(view.Id);
        var named = new JsonObject(Overrides.Fields.Where(f => a.Has(f.Name)).Select(f => KeyValuePair.Create(f.Name, a.Json[f.Name]?.DeepClone())));
        if (named.Count == 0 && !a.Flag("reset")) throw new Refusal("bad_args", "It is not said what to do: visible, lines, surface or reset", a.At);

        foreach (var item in a.List("elements"))
        {
            var (e, at) = (Any(edit, item), item.Where("element"));
            var asked = a.Flag("reset") ? Whole(named) : named;
            var all = Thing.Single(e).SelectMany(Thing.Nested).DistinctBy(x => x.Id).ToList();
            // Revit would take it for done, and nothing would change on the view.
            if (all is [] or [ElementType or View or MEPSystem])
                throw new Refusal("bad_args", $"'{work.Words(e)}' is not drawn in a view by itself. Name {e switch { ElementType => "the elements of this type", MEPSystem => "the pipes, ducts or fixtures of this system", _ => "what is to be hidden or recolored" }}", at);
            if (asked["visible"]?.GetValue<bool>() == true && Thing.HiddenWith(e, view) is { } over)
                throw new Refusal("bad_args", $"'{work.Words(e)}' is hidden in the view together with its whole and is not shown alone. Show the whole: {work.NameOf(over)}", at);
            var left = all.Where(x => !Now(work, view, x, asked).Ok).ToList();
            var stuck = asked.ContainsKey("visible") ? left.Where(x => !x.CanBeHidden(view)).ToList() : [];
            if (stuck.Count > 0 && stuck.Count == all.Count) throw new Refusal("not_supported", $"Revit does not hide '{work.Words(e)}' separately{(Thing.Over(e) is { } whole ? $", only together with the whole: {work.NameOf(whole)}" : "")}", at);
            left = left.Except(stuck).ToList();
            if (left.Count > 0) edit.Do(Title, () => { foreach (var x in left) Write(work, view, x, a); });
            foreach (var x in all.Except(stuck))
                edit.Prove(x.Id, $"look in view '{view.Name}'", now =>
                {
                    if (now is not null && Now(work, view, now, asked) is { Ok: false } wrong) throw Mismatch($"'{work.Words(now)}' in view '{view.Name}'", at, null, wrong.ToJson(true));
                });
            var row = new JsonObject { ["element"] = work.NameOf(e), ["already"] = left.Count == 0 };
            if (e is not View && (all.Count > 1 || all[0].Id != e.Id)) row["members"] = all.Count;
            edit.Row(row);
        }
    }

    static JsonObject Whole(JsonObject named) => Sheet.Over(Overrides.Usual(), named);

    static Sheet Now(Work work, View view, Element e, JsonObject asked)
    {
        var told = new JsonObject { ["visible"] = !e.IsHidden(view) };
        using var looks = view.GetElementOverrides(e.Id);
        Overrides.Read(work, looks, told);
        return Sheet.Compare(work, Overrides.Fields, asked, JsonNode.Parse(Sheet.Over(Overrides.Usual(), told).Text())!.AsObject());
    }

    static void Write(Work work, View view, Element e, Args a)
    {
        if (a.Flag("reset") || Overrides.AnyLook(a))
        {
            using var looks = a.Flag("reset") ? new OverrideGraphicSettings() : view.GetElementOverrides(e.Id);
            Overrides.Write(work, looks, a);
            view.SetElementOverrides(e.Id, looks);
        }
        if (!a.Flag("reset") && !a.Has("visible") || e.IsHidden(view) != a.Flag("visible", true)) return;
        if (a.Flag("visible", true)) view.UnhideElements([e.Id]);
        else view.HideElements([e.Id]);
    }
}
