using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Kinds of data, sections of the properties window and categories, which Revit itself calls by long identifiers.</summary>
static class Terms
{
    static readonly (string, ForgeTypeId)[] Common =
    [
        ("text", SpecTypeId.String.Text), ("multiline", SpecTypeId.String.MultilineText), ("url", SpecTypeId.String.Url), ("yes_no", SpecTypeId.Boolean.YesNo), ("integer", SpecTypeId.Int.Integer),
        ("number", SpecTypeId.Number), ("length", SpecTypeId.Length), ("area", SpecTypeId.Area), ("volume", SpecTypeId.Volume), ("angle", SpecTypeId.Angle), ("currency", SpecTypeId.Currency),
        ("material", SpecTypeId.Reference.Material), ("image", SpecTypeId.Reference.Image),
    ];

    public static string CommonData => string.Join(", ", Common.Keys());

    /// <summary>All of them as Revit calls them. Where disciplines have different ones under one name, with the discipline: 'Density (Piping)'.</summary>
    static readonly Lazy<(ForgeTypeId Spec, string Plain, string Name)[]> All = new(() => SpecUtils.GetAllSpecs().GroupBy(LabelUtils.GetLabelForSpec)
        .SelectMany(g => g.Select(s => (s, g.Key, g.Count() == 1 || !UnitUtils.IsMeasurableSpec(s) ? g.Key : $"{g.Key} ({LabelUtils.GetLabelForDiscipline(UnitUtils.GetDiscipline(s))})"))).ToArray());

    static ForgeTypeId[] Called(string name)
    {
        if (Common.FirstOrDefault(c => c.Item1 == name).Item2 is { } common) return [common];
        var found = All.Value.Where(x => Work.Same(x.Name, name)).ToList();
        if (found.Count == 0) found = All.Value.Where(x => Work.Same(x.Plain, name)).ToList();
        var usual = found.Where(x => Common.Key(x.Spec) is not null).ToList();
        return (usual.Count == 1 ? usual : found).Select(x => x.Spec).ToArray();
    }

    public static string Data(ForgeTypeId spec) => Common.Key(spec) ?? All.Value.FirstOrDefault(x => x.Spec == spec).Name ?? spec.TypeId;
    public static ForgeTypeId? DataOf(string name) => Called(name) is [var one] ? one : null;
    /// <summary>The same for a field of a request: refused when Revit has no such kind of data, or several.</summary>
    public static ForgeTypeId DataOf(Args a, string field) => Called(a.Text(field)) switch
    {
        [var one] => one,
        [] => throw new Refusal("bad_args", $"Revit has no data type '{a.Text(field)}'{Work.Like(All.Value.Select(x => x.Name), a.Text(field))}", a.Where(field)),
        var several => throw new Refusal("ambiguous", $"Under the name '{a.Text(field)}' Revit has several data types, name one: {string.Join("; ", several.Select(Data))}", a.Where(field)),
    };

    public static string Section(ForgeTypeId group) => group.Empty() ? "Other" : LabelUtils.GetLabelForGroup(group);
    public static ForgeTypeId? SectionOf(string name) => Work.Same(name, "Other") ? new ForgeTypeId() : Named(ParameterUtils.GetAllBuiltInGroups(), LabelUtils.GetLabelForGroup, name);

    static ForgeTypeId? Named(IList<ForgeTypeId> all, Func<ForgeTypeId, string> label, string name) => all.FirstOrDefault(id => Work.Same(label(id), name));

    /// <summary>What an English Revit calls otherwise than its own code does.</summary>
    static readonly Dictionary<string, BuiltInCategory> Told = new()
    {
        ["railings"] = BuiltInCategory.OST_StairsRailing, ["pipes"] = BuiltInCategory.OST_PipeCurves, ["ducts"] = BuiltInCategory.OST_DuctCurves, ["flexpipes"] = BuiltInCategory.OST_FlexPipeCurves, ["flexducts"] = BuiltInCategory.OST_FlexDuctCurves,
        ["detailitems"] = BuiltInCategory.OST_DetailComponents, ["curtainpanels"] = BuiltInCategory.OST_CurtainWallPanels, ["curtainsystems"] = BuiltInCategory.OST_Curtain_Systems, ["structuralrebar"] = BuiltInCategory.OST_Rebar,
        ["specialtyequipment"] = BuiltInCategory.OST_SpecialityEquipment, ["spaces"] = BuiltInCategory.OST_MEPSpaces, ["spacetags"] = BuiltInCategory.OST_MEPSpaceTags, ["airterminals"] = BuiltInCategory.OST_DuctTerminal,
        ["structuralconnections"] = BuiltInCategory.OST_StructConnections, ["cabletrays"] = BuiltInCategory.OST_CableTray, ["conduits"] = BuiltInCategory.OST_Conduit,
    };
    static readonly Lazy<Dictionary<string, BuiltInCategory>> Inner = new(() => Enum.GetNames<BuiltInCategory>().GroupBy(n => n[4..].ToLowerInvariant()).ToDictionary(g => g.Key, g => Enum.Parse<BuiltInCategory>(g.First())));

    /// <summary>The category that an English Revit shows under this name: 'Windows', 'Generic Models'. In a Revit of another language the same words are understood too.</summary>
    public static BuiltInCategory? English(string name)
    {
        var plain = string.Concat(name.Where(char.IsAsciiLetter)).ToLowerInvariant();
        return plain.Length == 0 ? null : Told.TryGetValue(plain, out var own) ? own : Inner.Value.TryGetValue(plain, out var same) || plain[^1] == 's' && Inner.Value.TryGetValue(plain[..^1], out same) ? same : null;
    }

    /// <summary>By the name shown in Revit (there may be several with one name) or by the built-in name like OST_Walls.</summary>
    public static List<ElementId> Categories(Document doc, string name, string at)
    {
        if (name.StartsWith("OST_", StringComparison.Ordinal) && Enum.TryParse<BuiltInCategory>(name, out var known)) return [new ElementId(known)];
        var found = doc.Settings.Categories.Cast<Category>().Where(c => Work.Same(c.Name, name)).Select(c => c.Id).ToList();
        if (found.Count == 0 && English(name) is { } same && Category.GetCategory(doc, same) is not null) found = [new ElementId(same)];
        return found.Count > 0 ? found : throw new Refusal("not_found", $"There is no category '{name}'{Work.Like(doc.Settings.Categories.Cast<Category>().Select(c => c.Name), name)}", at);
    }
}

/// <summary>
/// A parameter that the project adds to its categories. Programs can only add shared ones, those with a number of their
/// own, which is the better sort anyway: a tag can show them, and they are the same in every file.
/// </summary>
sealed class ParameterKind : ElementKind
{
    public override string Name => "parameter";
    public override string Group => "parameters";
    public override string Title => "parameter that the project adds to elements of the chosen categories";
    public override string Synonyms => "new property, custom field on elements, add a parameter, shared parameter, project parameter, fire rating parameter, "
        + "new parameter, new column, custom column in properties, room parameter, add custom field";
    public override Type UniqueByName => typeof(ParameterElement);
    public override bool Is(Element e) => e is ParameterElement and not GlobalParameter && Bound((ParameterElement)e) is not null;

    static ElementBinding? Bound(ParameterElement p) => p.GetDefinition() is { } d ? p.Document.ParameterBindings.get_Item(d) as ElementBinding : null;

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Parameter name"),
        new("data", Kind.Text, $"What it stores: {Terms.CommonData}, or as Revit calls it, for example 'Air Flow'. From a file it is taken by itself") { Optional = true, Alike = (_, asked, got) => Terms.DataOf(asked) is { } a && a == Terms.DataOf(got.ToString()) },
        new("categories", Kind.Texts, "Categories: as in Revit or OST_…") { Alike = (w, asked, got) => Ids(w.Doc, JsonNode.Parse(asked)!.AsArray()).SetEquals(Ids(w.Doc, got.AsArray())) },
        new("of_type", Kind.Bool, "One for the whole type. By default each element has its own") { Optional = true },
        new("section", Kind.Text, "Section of the Properties palette, as in Revit: 'Identity Data', 'Dimensions', 'Other'") { Optional = true, AnyCase = true },
        new("differs_in_groups", Kind.Bool, "In copies of one group the values may differ") { Optional = true },
        new("shared", Kind.Text, "Shared parameter id (GUID) or the office's shared parameter file: the parameter with this name is taken from it. If not named, a new id")
        {
            Optional = true, AnyCase = true, Alike = (w, asked, got) => IsFile(asked) && InFile(w.Doc, asked, "", d => d.GUID.ToString() == got.ToString(), _ => true),
        },
    ];

    static IEnumerable<Category> Open(Document doc, string name, string at) => Terms.Categories(doc, name, at).Select(id => Category.GetCategory(doc, id)).Where(c => c?.AllowsBoundParameters == true);
    static HashSet<ElementId> Ids(Document doc, JsonArray names) => names.SelectMany(n => Open(doc, n!.ToString(), "")).Select(c => c.Id).ToHashSet();
    static bool IsFile(string shared) => Path.IsPathFullyQualified(shared);

    public override JsonObject Read(Work work, Element e)
    {
        var p = (ParameterElement)e;
        var (d, bound) = (p.GetDefinition(), Bound(p)!);
        return new()
        {
            ["name"] = d.Name, ["data"] = Terms.Data(d.GetDataType()),
            ["categories"] = new JsonArray(bound.Categories.Cast<Category>().Select(c => c.Name).Order(StringComparer.CurrentCulture).Select(n => (JsonNode)n).ToArray()),
            ["of_type"] = bound is TypeBinding, ["section"] = Terms.Section(d.GetGroupTypeId()), ["differs_in_groups"] = d.VariesAcrossGroups, ["shared"] = (e as SharedParameterElement)?.GuidValue.ToString(),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, name, shared) = (work.Doc, a.Text("name"), a.TextOr("shared"));
        Guid id;
        if (shared is not null && IsFile(shared))
        {
            if (!File.Exists(shared)) throw new Refusal("not_found", $"There is no file {shared}", a.Where("shared"));
            id = InFile(doc, shared, a.Where("shared"), d => d.Name == name, d => Bind(work, d, a)) is var found && found != Guid.Empty ? found
                : throw new Refusal("not_found", $"There is no parameter '{name}' in file {shared}", a.Where("shared"));
        }
        else
        {
            if (shared is not null && !Guid.TryParse(shared, out _)) throw new Refusal("bad_args", "A GUID or a full path to a shared parameter file is needed", a.Where("shared"));
            id = shared is null ? Guid.NewGuid() : Guid.Parse(shared);
            if (SharedParameterElement.Lookup(doc, id) is { } there) Bind(work, there.GetDefinition(), a);
            else
            {
                if (!a.Has("data")) throw new Refusal("bad_args", "It is not said what the parameter stores", a.Where("data"));
                var data = Terms.DataOf(a, "data");
                InTemporary(doc, group => Bind(work, group.Definitions.Create(new ExternalDefinitionCreationOptions(name, data) { GUID = id }), a));
            }
        }
        doc.Regenerate();
        var made = SharedParameterElement.Lookup(doc, id);
        Vary(doc, made, a);
        return made;
    }

    /// <summary>Does something with the definition of a shared parameter: the one from this file, or one under this number.</summary>
    public static void Shared(Document doc, string shared, string name, ForgeTypeId data, string at, Action<ExternalDefinition> use)
    {
        if (IsFile(shared))
        {
            if (!File.Exists(shared)) throw new Refusal("not_found", $"There is no file {shared}", at);
            if (!InFile(doc, shared, at, d => d.Name == name, d => { use(d); return true; })) throw new Refusal("not_found", $"There is no parameter '{name}' in file {shared}", at);
        }
        else if (Guid.TryParse(shared, out var id)) InTemporary(doc, group => use((ExternalDefinition)group.Definitions.Create(new ExternalDefinitionCreationOptions(name, data) { GUID = id })));
        else throw new Refusal("bad_args", "A GUID or a full path to a shared parameter file is needed", at);
    }

    static Guid Bind(Work work, Definition d, Args a)
    {
        var (doc, set) = (work.Doc, work.Doc.Application.Create.NewCategorySet());
        foreach (var (name, i) in a.Texts("categories").Select((n, i) => (n, i)))
        {
            var fit = Open(doc, name, $"{a.Where("categories")}[{i}]").ToList();
            if (fit.Count == 0) throw new Refusal("bad_args", $"Revit does not allow adding parameters to category '{name}'", $"{a.Where("categories")}[{i}]");
            foreach (var c in fit) set.Insert(c);
        }
        Binding binding = a.Flag("of_type") ? doc.Application.Create.NewTypeBinding(set) : doc.Application.Create.NewInstanceBinding(set);
        var section = !a.Has("section") ? d.GetGroupTypeId() : Terms.SectionOf(a.Text("section"))
            ?? throw new Refusal("not_found", $"There is no section '{a.Text("section")}'. There are: {string.Join(", ", ParameterUtils.GetAllBuiltInGroups().Select(LabelUtils.GetLabelForGroup).Distinct().Order(StringComparer.CurrentCulture))}", a.Where("section"));
        var map = doc.ParameterBindings;
        if (!(map.Contains(d) ? map.ReInsert(d, binding, section) : map.Insert(d, binding, section)))
            throw new Refusal("revit_refused", $"Revit did not add parameter '{d.Name}' to these categories", a.At);
        // One that was there keeps the section it had.
        if (d is InternalDefinition own && own.GetGroupTypeId() != section) own.SetGroupTypeId(section);
        return (d as ExternalDefinition)?.GUID ?? Guid.Empty;
    }

    static void Vary(Document doc, ParameterElement p, Args a)
    {
        if (!a.Has("differs_in_groups") || p.GetDefinition().VariesAcrossGroups == a.Flag("differs_in_groups")) return;
        try { p.GetDefinition().SetAllowVaryBetweenGroups(doc, a.Flag("differs_in_groups")); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("not_supported", "Revit does not change this for such a parameter: different values in groups exist for instance parameters, not type ones", a.Where("differs_in_groups")); }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (p, was) = ((ParameterElement)e, Bound((ParameterElement)e)!);
        if (new[] { "name", "data", "shared" }.FirstOrDefault(a.New) is { } fixedOne)
            throw new Refusal("not_supported", "Revit does not change the name, data type and id of an existing parameter. Add a new one, move the values (element.set) and delete the old one", a.Where(fixedOne));
        if (a.New("categories") || a.New("of_type") || a.New("section"))
        {
            var (turned, stay) = (a.Flag("of_type") != was is TypeBinding, Ids(work.Doc, a.Json["categories"]!.AsArray()));
            var left = was.Categories.Cast<Category>().Where(c => turned || !stay.Contains(c.Id)).Select(c => c.Id).ToList();
            var filled = left.Count == 0 ? 0 : new FilteredElementCollector(work.Doc).WherePasses(new ElementMulticategoryFilter(left)).Count(x => x.get_Parameter(p.GetDefinition())?.HasValue == true);
            Bind(work, p.GetDefinition(), a);
            if (filled > 0) work.Say($"Values of parameter '{p.Name}' were lost on the elements where it no longer is: {filled}");
        }
        Vary(work.Doc, p, a);
        return true;
    }

    /// <summary>
    /// Revit reads definitions only from the file named in its settings, one for all projects, so the setting is put back.
    /// Returns what was done with the parameter found in the file, or nothing when it is not there.
    /// </summary>
    static T? InFile<T>(Document doc, string path, string at, Func<ExternalDefinition, bool> which, Func<ExternalDefinition, T> use)
    {
        var app = doc.Application;
        var before = app.SharedParametersFilename;
        try
        {
            app.SharedParametersFilename = path;
            // What is taken from the file dies with it, so it is kept to the end.
            using var file = app.OpenSharedParameterFile() ?? throw new Refusal("bad_args", $"This is not a Revit shared parameter file: {path}", at);
            return file.Groups.SelectMany(g => g.Definitions).OfType<ExternalDefinition>().FirstOrDefault(which) is { } d ? use(d) : default;
        }
        finally { app.SharedParametersFilename = before; }
    }

    public static void InTemporary(Document doc, Action<DefinitionGroup> use)
    {
        var app = doc.Application;
        var (before, path) = (app.SharedParametersFilename, Path.Combine(Path.GetTempPath(), $"archi-{Guid.NewGuid():N}.txt"));
        File.WriteAllText(path, "");
        try
        {
            app.SharedParametersFilename = path;
            using var file = app.OpenSharedParameterFile();
            use(file.Groups.Create("Archi"));
        }
        finally
        {
            app.SharedParametersFilename = before;
            File.Delete(path);
        }
    }
}
