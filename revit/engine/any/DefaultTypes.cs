using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The type that is taken when nobody names one: the next axis, dimension or tag is made by it.</summary>
sealed class DefaultTypes : EditCommand
{
    public override string Name => "type.default";
    public override string Group => "families";
    public override string Title => "Which type to use when none is named: for new grids, levels, dimensions, text notes, tags, windows";
    public override string Synonyms => "default type, current type, main type, which type is used automatically, set type as default";
    public override Field[] Fields => [new("types", Kind.Texts, "Types: uid, name or 'Family: Type'. What each applies to is seen from the type itself")];

    protected override void Apply(Edit edit)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        foreach (var (name, i) in a.Texts("types").Select((t, i) => (t, i)))
        {
            var at = $"{a.Where("types")}[{i}]";
            var type = edit.Work.Find(name, typeof(ElementType), at: at) as ElementType ?? throw new Refusal("not_found", $"Type '{name}' is not in the project", at);
            var group = Of(type);
            var category = group is null ? type.Category?.Id : null;
            if (group is null && (category is null || !doc.IsDefaultFamilyTypeIdValid(category, type.Id))) throw new Refusal("not_supported", $"'{Work.FullName(type)}': Revit does not keep a default type for this kind", at);
            ElementId Now() => group is { } g ? doc.GetDefaultElementTypeId(g) : doc.GetDefaultFamilyTypeId(category);
            var was = Now();
            if (was != type.Id)
                edit.Do(Title, () =>
                {
                    if (group is { } g) doc.SetDefaultElementTypeId(g, type.Id);
                    else doc.SetDefaultFamilyTypeId(category, type.Id);
                });
            edit.Prove(type.Id, "default type", _ => { if (Now() is var got && got != type.Id) throw Mismatch("Default type", at, Work.FullName(type), doc.GetElement(got) is { } other ? Work.FullName(other) : null); });
            edit.Row(new() { ["type"] = Work.FullName(type), ["was"] = doc.GetElement(was) is { } old ? Work.FullName(old) : null, ["already"] = was == type.Id });
        }
    }

    /// <summary>What Revit takes such a type for when nobody names one; for some, such as the arrows of stairs, it keeps no usual type.</summary>
    public static ElementTypeGroup? Of(ElementType type) => Enum.GetValues<ElementTypeGroup>().Where(g => Valid(type.Document, g, type.Id)).Cast<ElementTypeGroup?>().FirstOrDefault();

    static bool Valid(Document doc, ElementTypeGroup group, ElementId type)
    {
        try { return doc.IsDefaultElementTypeIdValid(group, type); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }
}
