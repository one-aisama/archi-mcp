using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Takes elements, types, views, view templates and standards from another project. What is here by name stays as it is.</summary>
sealed class CopyBetween : EditCommand
{
    /// <summary>Sets of settings that are taken whole.</summary>
    static readonly Dictionary<string, (string Title, Func<Element, bool> Is, Type Class)> Standards = new()
    {
        ["view_templates"] = ("view templates", e => e is View { IsTemplate: true }, typeof(View)),
        ["filters"] = ("view filters", e => e is ParameterFilterElement, typeof(ParameterFilterElement)),
        ["materials"] = ("materials", e => e is Material, typeof(Material)),
        ["wall_types"] = ("wall types", e => e is WallType, typeof(WallType)),
        ["floor_types"] = ("floor types", e => e is FloorType, typeof(FloorType)),
        ["roof_types"] = ("roof types", e => e is RoofType, typeof(RoofType)),
        ["ceiling_types"] = ("ceiling types", e => e is CeilingType, typeof(CeilingType)),
        ["text_types"] = ("text types", e => e is TextNoteType, typeof(TextNoteType)),
        ["dimension_types"] = ("dimension types", e => e is DimensionType { Name.Length: > 0 }, typeof(DimensionType)),
        ["line_patterns"] = ("line patterns", e => e is LinePatternElement, typeof(LinePatternElement)),
        ["fill_patterns"] = ("fill patterns", e => e is FillPatternElement, typeof(FillPatternElement)),
    };

    public override string Name => "copy_between";
    public override string Group => "links";
    public override string Title => "Take elements, types, views, templates and standards from another project. What already exists under the same name stays as it is here";
    public override string Synonyms => "bring wall types over from another project, "
        + "take from another file, bring types from another project, copy grids from another model, transfer project standards, "
        + "paste from file, copy from another project, copy levels and grids from a linked model, take grids from the architect's model, "
        + "bring views from another file, copy levels and grids, import standards";
    public override Field[] Fields =>
    [
        new("from", Kind.Text, "From where: the full path to an .rvt or .rte, or the name of an open file"),
        new("elements", Kind.Texts, "Model elements by uid in that project: they are placed at the same coordinates. What of the same type already stands in the same place is not taken a second time") { Optional = true },
        new("ids", Kind.Texts, "Ids in this project for elements, in order, for example [\"K1\", \"K2\"]") { Optional = true },
        new("types", Kind.Texts, "Types by name ('Name' or 'Family: Name') or uid") { Optional = true },
        new("views", Kind.Texts, "Drafting views, legends and schedules by name or uid: with their content") { Optional = true },
        new("templates", Kind.Texts, "View templates by name") { Optional = true },
        new("standards", Kind.Texts, "Whole sets: " + string.Join(", ", Standards.Keys)) { Optional = true },
    ];

    sealed class Ours : IDuplicateTypeNamesHandler
    {
        public readonly List<string> Met = [];
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
        {
            Met.AddRange(args.GetTypeIds().Select(i => args.Document.GetElement(i)).OfType<ElementType>().Select(t => $"{t.FamilyName}: {t.Name}"));
            return DuplicateTypeAction.UseDestinationTypes;
        }
    }

    static string Key(Element e) => e switch
    {
        ElementType t => $"{t.GetType().Name}|{t.FamilyName}|{t.Name}",
        View v => $"View|{v.ViewType}|{v.IsTemplate}|{v.Name}",
        _ => $"{e.GetType().Name}|{e.Name}",
    };

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        using var other = OtherFile.Open(work, a, "from");
        var source = other.Doc;
        var mine = new FilteredElementCollector(doc).WhereElementIsElementType().ToElements()
            .Concat(new[] { typeof(View), typeof(Material), typeof(ParameterFilterElement), typeof(LinePatternElement), typeof(FillPatternElement) }.SelectMany(c => new FilteredElementCollector(doc).OfClass(c).ToElements()))
            .GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        var take = new List<Element>();
        var already = new List<string>();
        var drawn = new List<View>();

        void Named(Element e)
        {
            if (mine.ContainsKey(Key(e))) already.Add(Work.FullName(e));
            else if (take.All(t => t.Id != e.Id)) take.Add(e);
        }
        Element One(string field, int i, string asked, IEnumerable<Element> among, string what)
        {
            var list = among.ToList();
            var found = list.Where(e => e.UniqueId == asked).ToList();
            if (found.Count == 0) found = list.Where(e => Work.Same(Work.FullName(e), asked)).ToList();
            if (found.Count == 0) found = list.Where(e => Work.Same(e.Name, asked)).ToList();
            return found.Count == 1 ? found[0]
                : throw new Refusal(found.Count == 0 ? "not_found" : "ambiguous", found.Count == 0 ? $"That project has no {what} '{asked}'. Similar: {Work.Like(list.Select(Work.FullName), asked)}"
                    : $"There are several '{asked}': {string.Join("; ", found.Take(5).Select(f => $"{f.Category?.Name} '{Work.FullName(f)}' ({f.UniqueId})"))}", $"{a.Where(field)}[{i}]");
        }

        var types = a.Texts("types").ToList();
        var allTypes = types.Count > 0 ? new FilteredElementCollector(source).WhereElementIsElementType().ToElements().Where(t => t.Category is not null).ToList() : [];
        for (int i = 0; i < types.Count; i++) Named(One("types", i, types[i], allTypes, "type"));
        var views = a.Texts("views").ToList();
        for (int i = 0; i < views.Count; i++)
        {
            var view = (View)One("views", i, views[i], new FilteredElementCollector(source).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v is ViewDrafting or ViewSchedule || v.ViewType == ViewType.Legend), "view");
            if (mine.ContainsKey(Key(view))) { already.Add(view.Name); continue; }
            take.Add(view);
            if (view is not ViewSchedule) drawn.Add(view);
        }
        var templates = a.Texts("templates").ToList();
        for (int i = 0; i < templates.Count; i++) Named(One("templates", i, templates[i], new FilteredElementCollector(source).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate), "template"));
        foreach (var set in a.Texts("standards"))
        {
            if (!Standards.TryGetValue(set, out var standard)) throw new Refusal("bad_args", $"There is no set '{set}'. Available: {string.Join(", ", Standards.Keys)}", a.Where("standards"));
            foreach (var e in new FilteredElementCollector(source).OfClass(standard.Class).ToElements().Where(standard.Is)) Named(e);
        }
        var things = a.Texts("elements").Select((id, i) => source.GetElement(id) is { Category: not null } e and not ElementType and not View ? e
            : throw new Refusal("not_found", $"The other project has no model element with uid '{id}'", $"{a.Where("elements")}[{i}]")).ToList();
        if (things.FirstOrDefault(e => e.ViewSpecific) is { } flat) throw new Refusal("not_supported", $"'{flat.Name}' is drafted in a view: such elements are taken together with the view (views)", a.Where("elements"));
        var ids = a.Texts("ids").ToList();
        if (ids.Count > 0 && (ids.Count != things.Count || ids.Distinct().Count() != ids.Count)) throw new Refusal("bad_args", $"Ids: {ids.Count}, elements: {things.Count}: each needs its own id", a.Where("ids"));
        if (take.Count + things.Count == 0 && already.Count == 0) throw new Refusal("bad_args", "Nothing to take is named: elements, types, views, templates or standards", a.At);
        // By its number, or by its type and place: such an element has been taken already.
        static string TypeOf(Element e) => e.Document.GetElement(e.GetTypeId()) is ElementType t ? $"{t.FamilyName}: {t.Name}" : "";
        var standing = new Dictionary<(ElementId, string), List<Element>>();
        Element? Here(Element theirs)
        {
            var (place, sort) = (Place.Points(theirs), (theirs.Category.Id, Type: TypeOf(theirs)));
            if (place.Length == 0) return null;
            if (!standing.TryGetValue(sort, out var all)) standing[sort] = all = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfCategoryId(sort.Id).Where(e => Work.Same(TypeOf(e), sort.Type)).ToList();
            return all.FirstOrDefault(e => Place.Points(e) is var there && (Place.Same(place, there) || Place.Same(place, [.. there.Reverse()])));
        }
        var found = things.Select((e, i) => ids.Count > 0 && work.ById(ids[i]) is { } own ? own.Category?.Id == e.Category.Id ? own
            : throw new Refusal("exists_different", $"'{ids[i]}' is already a different element: {work.Words(own)}", $"{a.Where("ids")}[{i}]") : Here(e)).ToList();
        var fresh = things.Where((_, i) => found[i] is null).ToList();

        var names = new Ours();
        var made = new List<ElementId>();
        var before = work.Watch.Added.ToHashSet();
        if (take.Count + fresh.Count > 0)
            edit.Do(Title, () =>
            {
                using var options = new CopyPasteOptions();
                options.SetDuplicateTypeNamesHandler(names);
                ICollection<ElementId> Copy(IEnumerable<Element> what)
                {
                    try { return ElementTransformUtils.CopyElements(source, what.Select(e => e.Id).ToList(), doc, Transform.Identity, options); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not take it from the other project: {e.Message}", a.At); }
                }
                if (take.Count > 0) made.AddRange(Copy(take));
                if (fresh.Count > 0) made.AddRange(Copy(fresh));
                doc.Regenerate();
                foreach (var e in made.Select(doc.GetElement).Where(e => e is not null and not ElementType and not View)) work.Stage.Put(e);
                // A view comes empty: what is drawn on it is brought after it.
                foreach (var view in drawn)
                {
                    var copy = made.Select(doc.GetElement).OfType<View>().FirstOrDefault(v => v.ViewType == view.ViewType && !v.IsTemplate && Work.Same(v.Name, view.Name))
                        ?? throw new Refusal("mismatch", $"View '{view.Name}' did not appear in the project", a.Where("views"));
                    var content = new FilteredElementCollector(source, view.Id).ToElements().Where(e => e.OwnerViewId == view.Id && e.Category is not null && e is not Autodesk.Revit.DB.Group).Select(e => e.Id).ToList();
                    if (content.Count == 0) continue;
                    var there = new FilteredElementCollector(doc, copy.Id).ToElementIds().ToHashSet();
                    if (there.Count >= content.Count) continue;
                    try { made.AddRange(ElementTransformUtils.CopyElements(view, content, copy, Transform.Identity, options)); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not transfer the contents of view '{view.Name}': {e.Message}", a.Where("views")); }
                }
            });
        standing.Clear();
        for (int i = 0; i < things.Count; i++)
        {
            var here = found[i] is { } was ? was : Here(things[i]);
            // What has no place of its own is told apart only by being new.
            if (here is null && things[i].Location is LocationPoint or LocationCurve { Curve.IsBound: true })
                throw new Refusal("mismatch", $"Revit did not place '{things[i].Name}' ({things[i].UniqueId}) at the coordinates it has in the other project: levels with the same name may have a different elevation. Everything is undone, the model is as before", $"{a.Where("elements")}[{i}]", Place.Json(Place.Points(things[i])));
            if (here is not null && ids.Count > 0)
                if (found[i] is null) work.Saw(here, ids[i], ElementKind.For(here), ElementKind.For(here)?.TryRead(work, here));
                else if (work.IdOf(here) is null) work.Number(here, ids[i]);
            found[i] = here;
        }
        // Whoever brought it answers for it: the later commands change it without asking a person.
        var added = work.Watch.Added.Except(before).Concat(made).Distinct().Select(doc.GetElement).Where(e => e is ElementType or Material or View || e is not null && work.Things.Has(e)).ToList();
        foreach (var e in added) edit.Adopt(e);

        var expected = take.Select(e => (Key: Key(e), Name: Work.FullName(e))).ToList();
        edit.Prove(doc.ProjectInformation.Id, "what was taken from another project", _ =>
        {
            var now = new FilteredElementCollector(doc).WhereElementIsElementType().ToElements()
                .Concat(new[] { typeof(View), typeof(Material), typeof(ParameterFilterElement), typeof(LinePatternElement), typeof(FillPatternElement) }.SelectMany(c => new FilteredElementCollector(doc).OfClass(c).ToElements()))
                .Select(Key).ToHashSet();
            if (expected.FirstOrDefault(x => !now.Contains(x.Key)) is { Name: { } lost }) throw Mismatch($"'{lost}' did not arrive under its own name", a.At, lost, null);
            if (made.Count(i => doc.GetElement(i) is not null) < fresh.Count) throw Mismatch("Model elements", a.At, fresh.Count, made.Count);
        });
        JsonArray Some(IEnumerable<string> list) => new(list.Distinct().Order(StringComparer.CurrentCulture).Take(60).Select(n => (JsonNode)n).ToArray());
        edit.Row(new JsonObject { ["taken"] = take.Count + fresh.Count, ["taken_names"] = Some(take.Select(Work.FullName)), ["already_here_by_name"] = already.Distinct().Count(), ["already_names"] = Some(already) });
        for (int i = 0; i < things.Count; i++)
        {
            var row = new JsonObject { ["element"] = things[i].UniqueId, ["already"] = !fresh.Contains(things[i]) };
            if (ids.Count > 0) row["id"] = ids[i];
            if (found[i] is { } here) row["now"] = $"{work.Words(here)} ({here.UniqueId})";
            edit.Row(row);
        }
        if (things.Count > 0 && added.Where(e => e is not ElementType and not Material and not View && found.All(f => f?.Id != e.Id) && Place.Points(e).Length > 0).ToList() is { Count: > 0 } along)
            edit.Row(new JsonObject { ["came_along"] = Some(along.Select(e => $"{work.Words(e)} ({e.UniqueId})")) });
        if (names.Met.Count > 0) edit.Row(new JsonObject { ["types_already_here"] = Some(names.Met), ["note"] = "Your own types with these names were used, not the ones from the other project" });
    }
}
