using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class RenameElement : EditCommand
{
    /// <summary>What goes by a name of its own, searched when the element is asked for by it.</summary>
    static readonly Type[] Searched = [typeof(Level), typeof(Grid), typeof(Material), typeof(View), typeof(Family), typeof(ElementType), typeof(ReferencePlane), typeof(GroupType), typeof(AssemblyType), typeof(ParameterFilterElement), typeof(SelectionFilterElement), typeof(Phase)];

    public override string Name => "element.rename";
    public override string Title => "Rename a type, family, view, sheet, level, grid line, material, group, workset: anything that has a name";
    public override string Synonyms => "change name, give a name, names by rule, rename views, rename sheets, rename to a standard, tidy up names, "
        + "naming standard";
    public override Field[] Fields =>
    [
        new("element", Kind.Text, "Number in the project, uid, Revit number or the current name, if there is only one"),
        new("name", Kind.Text, "New name"),
        new("of_family", Kind.Bool, "Rename the family of this type or instance, not itself") { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (asked, name, at) = (a.Text("element"), a.Text("name"), a.Where("element"));
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var e = work.Find(asked, typeof(Element), at: at) ?? (long.TryParse(asked, out var number) ? doc.GetElement(new ElementId(number)) : null) ?? ByName(work, asked, at);
        // A repeated request no longer finds the old name: what has the new one already is what was asked for.
        if (e is null)
        {
            e = ByName(work, name, at) ?? throw new Refusal("not_found", $"'{asked}' is not in the model", at);
            work.Say($"'{asked}' is not in the model, and '{name}' already exists: taking it as renamed earlier");
        }
        if (a.Flag("of_family"))
            e = e as Family ?? (e as FamilySymbol ?? (e as FamilyInstance)?.Symbol)?.Family ?? throw new Refusal("not_supported", $"'{work.Words(e)}' has no loadable family", at);
        if (e.Category is null && e.GetType() == typeof(Element)) throw new Refusal("not_supported", $"'{e.Name}' is an internal Revit setting", at);
        edit.Outcome.Own.Add(e.Id);
        var was = e.Name;
        if (was != name)
        {
            Guard(work, e, a, at);
            edit.Do(Title, () =>
            {
                try { e.Name = name; }
                catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("exists_different", $"Revit did not accept the name '{name}': it may already be taken. {x.Message}", a.Where("name")); }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException x) { throw new Refusal("not_supported", $"Revit does not allow renaming '{was}'. {x.Message}", at); }
            });
        }
        edit.Prove(e.Id, "name", now =>
        {
            if (now?.Name != name) throw Mismatch($"Name of '{was}'", a.Where("name"), name, now?.Name);
        });
        edit.Row(new JsonObject { ["uid"] = e.UniqueId, ["was"] = was, ["now"] = e.Name, ["already"] = was == name });
    }

    static Element? ByName(Work work, string name, string at)
    {
        var found = Searched.Select(t => work.Find(name, t, at: at)).OfType<Element>().DistinctBy(e => e.Id).ToList();
        return found.Count <= 1 ? found.FirstOrDefault()
            : throw new Refusal("ambiguous", $"There are several named '{name}': {string.Join("; ", found.Take(5).Select(e => $"{e.Category?.Name ?? e.GetType().Name} ({e.UniqueId})"))}. Name the uid", at);
    }
}
