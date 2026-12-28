using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Brings types, families, materials, templates, views, schedules and elements from another open project.</summary>
sealed class TakeFromProject : EditCommand
{
    static readonly (string Key, string Title, Type Class, Func<Element, bool> Fits)[] Sorts =
    [
        ("type", "type", typeof(ElementType), _ => true), ("family", "family", typeof(Family), _ => true), ("material", "material", typeof(Material), _ => true),
        ("view_template", "view template", typeof(View), e => ((View)e).IsTemplate), ("drafting_view", "drafting view", typeof(ViewDrafting), e => !((View)e).IsTemplate),
        ("schedule", "schedule", typeof(ViewSchedule), e => !((View)e).IsTemplate),
    ];

    /// <summary>Types of the same name stay as they are here: Revit cannot write theirs over ours.</summary>
    sealed class KeepOurs : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args) => DuplicateTypeAction.UseDestinationTypes;
    }

    public override string Name => "project.take";
    public override string Group => "links";
    public override string Title => "Take types, families, materials, view templates, drafting views, schedules, elements from another open project";
    public override string Synonyms => "transfer project standards, take from another project, copy types from another file, templates from another project, "
        + "families from another project, copy view templates, import materials from another project";
    public override Field[] Fields =>
    [
        new("from", Kind.Text, "Another open file: full path or title (to open: revit_file, action=open)"),
        new("items", Kind.List, "What to take")
        {
            Item =
            [
                new("sort", Kind.Choice, "What it is: " + string.Join(", ", Sorts.Select(s => $"{s.Key} — {s.Title}")) + ", element: a model element") { Options = [.. Sorts.Select(s => s.Key), "element"] },
                new("name", Kind.Text, "Name; for a type of a loadable family: 'Family: Type'; for an element, its uid or Revit number in that file"),
            ],
        },
        new("same_name", Kind.Choice, "If such a name is already here: keep_ours: keep yours (how it differs is said in the reply), refuse: refuse") { Options = ["keep_ours", "refuse"], Optional = true, Otherwise = "keep_ours" },
    ];

    /// <summary>Which of the new elements is this one: Revit does not tell. A slab of our type may be thicker than theirs, so the nearest will do.</summary>
    static Element? Arrived(List<Element> added, Element theirs)
    {
        XYZ? Middle(Element e) => Place.Points(e) is { Length: > 0 } p ? p.Aggregate(XYZ.Zero, (sum, x) => sum + x) / p.Length : null;
        return added.Where(e => e.GetType() == theirs.GetType() && e.Category?.Id == theirs.Category.Id)
            .MinBy(e => Middle(e) is { } here && Middle(theirs) is { } there ? here.DistanceTo(there) : 0);
    }

    /// <summary>What of ours stands in the place of theirs because of its name, and how it differs.</summary>
    static string? Instead(Work work, List<Element> added, string sort, Element theirs, Element? ours, Element? here)
    {
        var twins = new Twins("here", "there");
        if (sort == "element")
        {
            var type = here is null ? null : work.Doc.GetElement(here.GetTypeId());
            return type is null || added.Any(e => e.Id == type.Id) || theirs.Document.GetElement(theirs.GetTypeId()) is not { } their || twins.Differ(type, their) is not { } of ? null
                : $"Type '{Work.FullName(type)}' was already here, and it is different: {of}. The element was placed with your type";
        }
        if (ours is null) return null;
        if (sort is "view_template" or "drafting_view" or "schedule") return "Yours with this name was taken; Archi did not compare whether it is the same as there";
        var differ = twins.Differ(ours, theirs);
        var shape = sort == "family" ? " Only the type properties were compared, Archi does not compare the family geometry" : "";
        return differ is not null ? $"What is here under this name is different: {differ}. Yours was taken.{shape}" : shape.Length > 0 ? $"Your family with this name was taken.{shape}" : null;
    }

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var asked = a.Text("from");
        var from = doc.Application.Documents.Cast<Document>().Where(d => !d.IsLinked && !d.Equals(doc) && (Work.Same(d.PathName, asked) || Work.Same(d.Title, asked))).ToList() is [var one] ? one
            : throw new Refusal("not_found", $"The other open file '{asked}' was not found or there are several of them: name the full path (to open: revit_file, action=open)", a.Where("from"));
        var rows = new List<(string Sort, string Name, Element? Theirs, Element? Ours)>();
        foreach (var item in a.List("items"))
        {
            var (sort, name) = (item.Text("sort"), item.Text("name"));
            if (sort == "element")
            {
                var element = (long.TryParse(name, out var number) ? from.GetElement(new ElementId(number)) : name.Length == 45 ? from.GetElement(name) : null)
                    ?? throw new Refusal("not_found", $"There is no element '{name}' in that file", item.Where("name"));
                if (element.Category is null || element is ElementType or View) throw new Refusal("not_supported", $"'{name}' is not a model element: types and views have their own sort", item.Where("sort"));
                // What stands at the same place with a type of the same name has been taken already.
                var place = Place.Points(element);
                var here = place.Length == 0 ? null : new FilteredElementCollector(doc).WhereElementIsNotElementType().OfCategoryId(element.Category.Id)
                    .FirstOrDefault(e => Work.Same(e.Name, element.Name) && Place.Same(place, Place.Points(e)));
                rows.Add((sort, name, element, here));
                continue;
            }
            var rule = Sorts.First(s => s.Key == sort);
            List<Element> Found(Document d) => new FilteredElementCollector(d).OfClass(rule.Class).Where(e => rule.Fits(e) && Work.IsCalled(e, name)).ToList();
            var theirs = Found(from);
            if (theirs.Count == 0) throw new Refusal("not_found", $"No {rule.Title} '{name}' in that file{Work.Like(new FilteredElementCollector(from).OfClass(rule.Class).Where(rule.Fits).Select(Work.FullName), name)}", item.Where("name"));
            if (theirs.Count > 1) throw new Refusal("ambiguous", $"There are several named '{name}' in that file: {string.Join("; ", theirs.Take(5).Select(e => $"{e.Category?.Name} {Work.FullName(e)}"))}", item.Where("name"));
            var ours = Found(doc).FirstOrDefault(e => e.Category?.Id.Value == theirs[0].Category?.Id.Value);
            if (ours is not null && a.Text("same_name") == "refuse") throw new Refusal("exists_different", $"'{name}' is already here", item.Where("name"));
            rows.Add((sort, name, theirs[0], ours));
        }

        var wanted = rows.Where(r => r.Ours is null).ToList();
        var (along, added) = (new JsonArray(), new List<Element>());
        if (wanted.Count > 0)
        {
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                var options = new CopyPasteOptions();
                options.SetDuplicateTypeNamesHandler(new KeepOurs());
                ICollection<ElementId> Copy(IEnumerable<ElementId> ids) => ElementTransformUtils.CopyElements(from, ids.ToList(), doc, Transform.Identity, options);
                try
                {
                    // A family goes by its types, the rest as it is.
                    var plain = wanted.Where(r => r.Sort != "drafting_view").SelectMany(r => r.Theirs is Family f ? f.GetFamilySymbolIds().AsEnumerable() : [r.Theirs!.Id]).ToList();
                    if (plain.Count > 0) Copy(plain);
                    foreach (var row in wanted.Where(r => r.Sort == "drafting_view"))
                    {
                        // A drafting view comes empty by itself: what is drawn on it is copied from view to view.
                        var view = (View)row.Theirs!;
                        var made = Copy([view.Id]).Select(doc.GetElement).OfType<View>().First();
                        doc.Regenerate();
                        var drawn = new FilteredElementCollector(from, view.Id).WhereElementIsNotElementType().Where(e => e.OwnerViewId == view.Id && e.Category is not null).Select(e => e.Id).ToList();
                        if (drawn.Count > 0) ElementTransformUtils.CopyElements(view, drawn, made, Transform.Identity, options);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("revit_refused", $"Revit did not transfer it: {x.Message}", a.Where("items")); }
                doc.Regenerate();
                foreach (var e in work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null and not ElementType).ToList()) work.Stage.Put(e);
            });
            added = work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null).ToList();
            var things = new Things(work);
            foreach (var e in added.Where(e => e is ElementType or Family or Material || things.Has(e))) edit.Adopt(e);
            var named = wanted.Select(r => r.Theirs!.Name).ToHashSet();
            foreach (var e in added.Where(e => e is ElementType or Family or Material && !named.Contains(e.Name))) along.Add((JsonNode)$"{e.Category?.Name ?? e.GetType().Name}: {Work.FullName(e)}");
        }
        foreach (var (sort, name, theirs, ours) in rows)
        {
            Element? here = ours ?? (sort == "element" ? Arrived(added, theirs!)
                : new FilteredElementCollector(doc).OfClass(theirs!.GetType()).FirstOrDefault(e => Work.Same(Work.FullName(e), Work.FullName(theirs))));
            if (ours is null)
            {
                var key = here?.Id ?? throw new Refusal("mismatch", $"'{name}' did not appear in the model after the transfer", a.Where("items"));
                edit.Prove(key, "transferred", now =>
                {
                    if (now is null) throw Mismatch($"'{name}'", a.Where("items"), "present", "absent");
                });
            }
            var row = new JsonObject { ["sort"] = sort, ["name"] = name, ["already"] = ours is not null };
            if (here is not null) row["uid"] = here.UniqueId;
            if (Instead(work, added, sort, theirs!, ours, here) is { } instead) row["instead"] = instead;
            edit.Row(row);
        }
        if (along.Count > 0) edit.Row(new JsonObject { ["came_along"] = along });
    }
}
