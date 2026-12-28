using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class CreateAssembly : EditCommand
{
    static readonly Dictionary<string, string> Labels = new()
    {
        ["3d"] = "3D", ["plan"] = "Plan", ["front"] = "Front", ["side"] = "Left", ["section_a"] = "Section A", ["section_b"] = "Section B",
        ["part_list"] = "Part List", ["material_takeoff"] = "Materials", ["sheet"] = "Sheet",
    };

    public override string Name => "assembly.create";
    public override string Group => "assemblies";
    public override string Title => "Assembly from elements and its views, schedules and sheet. A repeated request adds only the missing views";
    public override string Synonyms => "assembly, shipping mark, shop drawing, assembly drawing, product mark, prefabricated unit, detail working drawings";
    public override Field[] Fields =>
    [
        Many,
        new("name", Kind.Text, "Assembly name"),
        new("views", Kind.Texts, $"What to make for the assembly: {string.Join(", ", Labels.Keys)}") { Optional = true },
        Field.Ref<FamilySymbol>("titleblock", "Title block for the sheet. None: the first one in the project") with { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.Text("name");
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var asked = a.Texts("views");
        if (asked.FirstOrDefault(v => !Labels.ContainsKey(v)) is { } unknown) throw new Refusal("bad_args", $"There is no view '{unknown}'. Available: {string.Join(", ", Labels.Keys)}", a.Where("views"));
        var listed = a.List("elements").Select(x => Any(edit, x)).DistinctBy(e => e.Id).ToList();
        if (listed.Count == 0) throw new Refusal("bad_args", "No element is named", a.Where("elements"));
        var ids = listed.Select(e => e.Id).ToList();
        var same = Named(doc, name);
        var assembly = same.FirstOrDefault(x => ids.All(x.GetMemberIds().Contains));
        if (assembly is not null && GroupCommand.Besides(work, ids, assembly.GetMemberIds()) is { Count: > 0 } more)
            throw new Refusal("exists_different", $"The assembly '{name}' with these elements already exists, but it also contains: {string.Join("; ", more.Take(10))}. Name its whole composition or disassemble it (assembly.disassemble)", a.Where("elements"));
        var already = assembly is not null;
        if (assembly is null)
        {
            var members = Editables(edit);
            if (members.FirstOrDefault(e => e.AssemblyInstanceId != ElementId.InvalidElementId) is { } held)
                throw new Refusal("not_supported", $"'{work.Words(held)}' is already in the assembly '{((AssemblyInstance)doc.GetElement(held.AssemblyInstanceId)).AssemblyTypeName}'", a.Where("elements"));
            var category = members.Where(e => e.Category is not null).Select(e => e.Category.Id).FirstOrDefault(c => AssemblyInstance.IsValidNamingCategory(doc, c, ids))
                ?? throw new Refusal("not_supported", "Revit does not make an assembly from these elements", a.Where("elements"));
            edit.Do(Title, () =>
            {
                try { assembly = AssemblyInstance.Create(doc, ids, category); }
                catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("not_supported", $"Revit does not make an assembly from these elements. {x.Message}", a.Where("elements")); }
            });
            // Revit names the type only once the transaction that made the assembly is over. Assemblies that are alike have one type, so one name.
            var alike = Every(doc).Where(x => x.Id != assembly!.Id && x.GetTypeId() == assembly.GetTypeId()).ToList();
            var called = assembly!.AssemblyTypeName;
            if (alike.Count > 0 && !Work.Same(called, name))
                throw new Refusal("exists_different", $"Exactly the same assembly already exists: '{called}' ({Inside(work, alike[0])}). Revit keeps identical assemblies under one name: name this one '{called}' too, then there will be {alike.Count + 1} of them, or first rename that one (element.rename)", a.Where("name"));
            if (alike.Count == 0 && same.Count > 0) throw new Refusal("exists_different", $"The assembly '{name}' already exists, and it is different ({Inside(work, same[0])}): give this one another name", a.Where("name"));
            if (alike.Count == 0 && called != name) edit.Do(Title, () => assembly.AssemblyTypeName = name);
            if (alike.Count > 0) work.Say($"Such an assembly already existed: '{name = called}', now {alike.Count + 1} in the model");
            edit.Adopt(assembly);
        }
        var views = new JsonArray();
        var made = new List<ElementId>();
        foreach (var kind in asked.Distinct())
        {
            var title = $"{name} — {Labels[kind]}";
            // One set of drawings serves all assemblies that are alike.
            var view = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => v.Name == title && doc.GetElement(v.AssociatedAssemblyInstanceId)?.GetTypeId() == assembly!.GetTypeId());
            if (view is null)
            {
                var before = work.Watch.Added.ToHashSet();
                edit.Do(Title, () =>
                {
                    view = Make(edit, assembly!.Id, kind);
                    view.Name = title;
                    work.Stage.Put(view);
                });
                edit.Adopt(view!);
                made.Add(view!.Id);
                // A sheet comes with views already placed on it: they are Archi's work too.
                var things = new Things(work);
                foreach (var e in work.Watch.Added.Except(before).Where(i => i != view.Id).Select(doc.GetElement).Where(e => e is not null && things.Has(e)).ToList())
                    edit.Adopt(e);
            }
            views.Add((JsonNode)new JsonObject { ["view"] = view!.UniqueId, ["name"] = title, ["already"] = !made.Contains(view.Id) });
        }
        edit.Prove(assembly!.Id, "assembly", now =>
        {
            var inside = now is AssemblyInstance x ? x.GetMemberIds().ToHashSet() : [];
            if ((now as AssemblyInstance)?.AssemblyTypeName != name || !ids.All(inside.Contains)) throw Mismatch($"Assembly '{name}'", a.At, ids.Count, inside.Count);
        });
        foreach (var id in made)
            edit.Prove(id, "assembly view", now =>
            {
                if (now is not View) throw Mismatch($"View of assembly '{name}'", a.Where("views"), "present", "absent");
            });
        edit.Row(new JsonObject { ["assembly"] = assembly.UniqueId, ["name"] = name, ["members"] = assembly.GetMemberIds().Count, ["already"] = already, ["views"] = views });
        if (GroupCommand.LeftOut(work, assembly.GetMemberIds()) is { } left) work.Say($"These stand in the walls of assembly '{name}' but are not part of it: {left}. They are not in its views and schedules; if needed, assemble it anew, naming them too");
    }

    static IEnumerable<AssemblyInstance> Every(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(AssemblyInstance)).Cast<AssemblyInstance>();
    public static List<AssemblyInstance> Named(Document doc, string name) => Every(doc).Where(x => Work.Same(x.AssemblyTypeName, name)).ToList();
    /// <summary>By what is in it one of several alike is told from the others.</summary>
    public static string Inside(Work work, AssemblyInstance assembly) => string.Join(", ", assembly.GetMemberIds().Select(work.Doc.GetElement).Take(5).Select(work.Words));

    static View Make(Edit edit, ElementId assembly, string kind)
    {
        var doc = edit.Doc;
        View Section(AssemblyDetailViewOrientation way) => AssemblyViewUtils.CreateDetailSection(doc, assembly, way);
        return kind switch
        {
            "3d" => AssemblyViewUtils.Create3DOrthographic(doc, assembly),
            "plan" => Section(AssemblyDetailViewOrientation.HorizontalDetail),
            "front" => Section(AssemblyDetailViewOrientation.ElevationFront),
            "side" => Section(AssemblyDetailViewOrientation.ElevationLeft),
            "section_a" => Section(AssemblyDetailViewOrientation.DetailSectionA),
            "section_b" => Section(AssemblyDetailViewOrientation.DetailSectionB),
            "part_list" => AssemblyViewUtils.CreatePartList(doc, assembly),
            "material_takeoff" => AssemblyViewUtils.CreateMaterialTakeoff(doc, assembly),
            _ => AssemblyViewUtils.CreateSheet(doc, assembly, edit.Args.Has("titleblock") ? edit.Work.Get<FamilySymbol>(edit.Args, "titleblock").Id
                : new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElementId()),
        };
    }
}

sealed class Disassemble : EditCommand
{
    public override string Name => "assembly.disassemble";
    public override string Group => "assemblies";
    public override string Title => "Disassemble an assembly: the elements remain, Revit deletes its views";
    public override string Synonyms => "break up an assembly, remove an assembly, disassemble, delete assembly, dissolve assembly";
    public override Field[] Fields => [new("assembly", Kind.Text, "Assembly name, uid or Revit id; if several identical ones are under one name, uid"), OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var asked = a.Text("assembly");
        var assembly = work.Find(asked, typeof(Element)) as AssemblyInstance
            ?? (long.TryParse(asked, out var number) ? doc.GetElement(new ElementId(number)) as AssemblyInstance : null)
            ?? CreateAssembly.Named(doc, asked) switch
            {
                [var one] => one,
                [] => throw new Refusal("not_found", $"There is no assembly '{asked}' in the model", a.Where("assembly")),
                var several => throw new Refusal("ambiguous", $"There are {several.Count} assemblies '{asked}' in the model, name the uid: {string.Join("; ", several.Take(8).Select(x => $"{CreateAssembly.Inside(work, x)} — {x.UniqueId}"))}", a.Where("assembly")),
            };
        Guard(work, assembly, a, a.Where("assembly"));
        var (gone, name) = (assembly.Id, assembly.AssemblyTypeName);
        edit.Outcome.Own.Add(gone);
        foreach (var i in assembly.GetMemberIds()) edit.Outcome.Own.Add(i);
        ICollection<ElementId> members = [];
        // Revit does not take the views away by itself without asking: they go first, each only if it may.
        var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.AssociatedAssemblyInstanceId == gone).ToList();
        foreach (var view in views) Guard(work, view, a, a.Where("assembly"));
        foreach (var view in views) edit.Outcome.Gone.Add(view.Id);
        if (views.Count > 0) edit.Do(Title, () => doc.Delete(views.Select(v => v.Id).ToList()));
        edit.Do(Title, () => members = assembly.Disassemble());
        edit.Outcome.Gone.Add(gone);
        edit.Prove(gone, "disassembling the assembly", now =>
        {
            if (now is not null) throw Mismatch($"Assembly '{name}'", a.At, "disassembled", "still in place");
        });
        edit.Row(new JsonObject { ["disassembled"] = name, ["elements"] = new JsonArray(members.Select(i => (JsonNode)work.NameOf(doc.GetElement(i))).ToArray()), ["views_removed"] = views.Count });
    }
}
