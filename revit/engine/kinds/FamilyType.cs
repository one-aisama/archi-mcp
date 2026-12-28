using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class FamilyTypeKind : ElementKind
{
    public override string Name => "family_type";
    public override string Group => "families";
    public override string Title => "type of a loadable family";
    public override string Synonyms => "clear width of the doorway, "
        + "new door size, window size, new family size, type properties, door width, opening width, "
        + "another family type, wider window, wider door, resize family, new size";
    public override Type UniqueByName => typeof(FamilySymbol);
    public override bool Is(Element e) => e is FamilySymbol;
    public override Field[] Fields =>
    [
        Field.Ref<Family>("family", "Family (a full path to an .rfa is allowed, then it is loaded)"),
        new("name", Kind.Text, "Type name"),
        new("values", Kind.List, "Dimensions and texts of the type. Those not named on creation come from the first type of the family, the rest is set by element.set")
        {
            Optional = true, Key = "name",
            Item =
            [
                new("name", Kind.Text, "Property name, as in Revit"),
                Field.Mm("value_mm", "Value for a length") with { Optional = true },
                new("text", Kind.Text, "Value for a text") { Optional = true },
            ],
        },
    ];

    public override Element? Twin(Work work, Args a) => Loaded(work, a) is { } family ? Type(work, family, a.Text("name")) : null;

    public override JsonObject Read(Work work, Element e)
    {
        var type = (FamilySymbol)e;
        return new() { ["family"] = type.Family.UniqueId, ["name"] = type.Name, ["values"] = new JsonArray(Settable(type).Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Definition.Name, [IsLength(p) ? "value_mm" : "text"] = IsLength(p) ? p.AsDouble().Mm() : p.AsString(),
        }).ToArray()) };
    }

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        var family = Loaded(work, a) ?? Load(work, a);
        // A family just loaded may already bring a type of this name.
        if (Type(work, family, name) is not { } type)
        {
            if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
            var pattern = family.GetFamilySymbolIds().Select(work.Doc.GetElement).Cast<FamilySymbol>().FirstOrDefault() ?? throw new Refusal("not_supported", $"Family '{family.Name}' has no family type", a.Where("family"));
            type = (FamilySymbol)pattern.Duplicate(name);
        }
        Set(type, a);
        return type;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var type = (FamilySymbol)e;
        if (a.New("family") && (Loaded(work, a) ?? Load(work, a)).Id != type.Family.Id) throw new Refusal("not_supported", "The family of a type cannot be changed, create another type", a.Where("family"));
        Rename(type, a);
        Set(type, a);
        return true;
    }

    static FamilySymbol? Type(Work work, Family family, string name) =>
        family.GetFamilySymbolIds().Select(work.Doc.GetElement).Cast<FamilySymbol>().FirstOrDefault(t => Work.Same(t.Name, name));

    /// <summary>The family when it is in the model.</summary>
    static Family? Loaded(Work work, Args a)
    {
        var asked = a.Text("family");
        if (!Work.IsFamilyFile(asked)) return work.Get<Family>(a, "family");
        if (!Path.IsPathFullyQualified(asked)) throw new Refusal("bad_args", "The full path of the family file is needed", a.Where("family"));
        if (!File.Exists(asked)) throw new Refusal("not_found", $"There is no family file {asked}. A family already in the model can be named by name", a.Where("family"));
        return work.Find(asked, typeof(Family)) as Family;
    }

    static Family Load(Work work, Args a)
    {
        var file = a.Text("family");
        if (!work.Doc.LoadFamily(file, out var family)) throw new Refusal("revit_refused", $"Revit did not load family {file}", a.Where("family"));
        work.Remember(file, family);
        return family;
    }

    static bool IsLength(Parameter p) => p.StorageType == StorageType.Double && p.Definition.GetDataType() == SpecTypeId.Length;

    /// <summary>Lengths and texts that can be set, one under each name.</summary>
    static IEnumerable<Parameter> Settable(FamilySymbol type) => type.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && (p.StorageType == StorageType.String || IsLength(p)))
        .GroupBy(p => p.Definition.Name).Where(g => type.GetParameters(g.Key).Count == 1).Select(g => g.First()).OrderBy(p => p.Definition.Name, StringComparer.Ordinal);

    static void Set(FamilySymbol type, Args a)
    {
        if (!a.New("values")) return;
        var known = Settable(type).ToDictionary(p => p.Definition.Name);
        foreach (var v in a.List("values"))
        {
            var name = v.Text("name");
            if (!known.TryGetValue(name, out var p)) throw new Refusal("not_found", $"The type has no property '{name}' or it cannot be set here. Can be set: {string.Join(", ", known.Keys)}", v.Where("name"));
            // Properties that were only read back along with the named ones may be empty.
            if (!v.Has("value_mm") && !v.Has("text") && !p.HasValue) continue;
            if (v.Has("value_mm") == v.Has("text")) throw new Refusal("bad_args", "One of the two is needed: value_mm or text", v.At);
            if (v.Has("value_mm") != IsLength(p)) throw new Refusal("bad_args", $"Property '{name}' is {(IsLength(p) ? "a length, value_mm is needed" : "a text, text is needed")}", v.At);
            var same = IsLength(p) ? Math.Abs(p.AsDouble().Mm() - v.Number("value_mm")) < 1e-4 : p.AsString() == v.Text("text");
            if (!same && !(IsLength(p) ? p.Set(v.Number("value_mm").Ft()) : p.Set(v.Text("text")))) throw new Refusal("revit_refused", $"Revit does not allow changing '{name}'", v.At);
        }
    }
}
