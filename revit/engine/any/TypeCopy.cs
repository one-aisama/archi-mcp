using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A new type as a copy of another one; its values are then set by element.set.</summary>
sealed class CopyType : EditCommand
{
    public override string Name => "type.copy";
    public override string Group => "families";
    public override string Title => "A new type of any category from a sample under another name: wall, text, tag, dimension, leader line, family. element.set sets the values";
    public override string Synonyms => "duplicate type, same type with another name, copy of type, new type from sample, same wall of another thickness, new type based on, "
        + "copy wall type";
    public override Field[] Fields =>
    [
        new("type", Kind.Text, "Sample: uid or type name; for loadable families 'Family: Type'"),
        new("name", Kind.Text, "Name of the new type"),
        new("new_id", Kind.Text, "Id of the new type in the project") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (name, id) = (a.Text("name"), a.TextOr("new_id"));
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var source = work.Find(a.Text("type"), typeof(ElementType), at: a.Where("type")) as ElementType
            ?? throw new Refusal("not_found", $"There is no type '{a.Text("type")}' in the model", a.Where("type"));
        var twin = new FilteredElementCollector(doc).OfClass(source.GetType()).Cast<ElementType>()
            .FirstOrDefault(t => t.FamilyName == source.FamilyName && t.Category?.Id == source.Category?.Id && Work.Same(t.Name, name));
        if (id is not null && work.ById(id) is { } held && held.Id != twin?.Id) throw new Refusal("exists_different", $"Id '{id}' is already taken by another element", a.Where("new_id"));
        var already = twin is not null;
        // A copy that has got values of its own since is still the copy asked for: whose it is, it carries itself.
        if (twin is not null && Note.Read(twin)?["copy_of"]?.ToString() != source.UniqueId && new Twins("it has", "the sample has").Differ(twin, source) is { } differ)
            throw new Refusal("exists_different", $"Type '{Work.FullName(twin)}' already exists, and it is not a copy of '{Work.FullName(source)}': {differ}. Give the new type another name", a.Where("name"));
        if (twin is null)
        {
            edit.Do(Title, () =>
            {
                try
                {
                    twin = source.Duplicate(name);
                    Note.Write(twin, new JsonObject { ["copy_of"] = source.UniqueId });
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException x) { throw new Refusal("not_supported", $"Revit does not let type '{source.Name}' be copied. {x.Message}", a.Where("type")); }
                catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("exists_different", $"Revit did not accept the name '{name}': {x.Message}", a.Where("name")); }
            });
            edit.Adopt(twin!, id);
        }
        edit.Prove(twin!.Id, "new type", now =>
        {
            if (now is not ElementType t || !Work.Same(t.Name, name)) throw Mismatch("New type", a.Where("name"), name, now?.Name);
        });
        edit.Row(new JsonObject { ["uid"] = twin.UniqueId, ["name"] = Work.FullName(twin), ["already"] = already });
    }
}
