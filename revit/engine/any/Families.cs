using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What a family file tells without being opened: its category and the names of its types.</summary>
static class FamilyFile
{
    public static (string? Category, string[] Types) Read(Autodesk.Revit.ApplicationServices.Application app, string path)
    {
        var xml = Path.Combine(Path.GetTempPath(), $"archi-{Guid.NewGuid():N}.xml");
        try
        {
            app.ExtractPartAtomFromFamilyFile(path, xml);
            var all = XDocument.Load(xml).Root!.Descendants().ToList();
            string? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name)?.Value;
            // Besides the category as Revit calls it there is the number of another classification.
            var category = all.Where(e => e.Name.LocalName == "category" && Child(e, "scheme") == "adsk:revit:grouping").Select(e => Child(e, "term")).FirstOrDefault();
            var types = all.Where(e => e.Name.LocalName == "part").Select(e => Child(e, "title")).OfType<string>().ToArray();
            return (category, types.Length > 0 ? types : Catalog(path));
        }
        finally { File.Delete(xml); }
    }

    /// <summary>A family with many types keeps them in a text file beside it: the first column, after a line of headings.</summary>
    static string[] Catalog(string path)
    {
        var list = Path.ChangeExtension(path, ".txt");
        // A name in quotes may hold commas, and quotes doubled.
        return !File.Exists(list) ? [] : File.ReadLines(list).Skip(1)
            .Select(l => Regex.Match(l, @"^\s*(?:""((?:[^""]|"""")*)""|([^,;\t]*))")).Select(m => m.Groups[1].Success ? m.Groups[1].Value.Replace("\"\"", "\"") : m.Groups[2].Value.Trim())
            .Where(n => n.Length > 0).ToArray();
    }
}

sealed class FindFamilies : EditCommand
{
    /// <summary>With a category asked, how many files are looked into at most.</summary>
    const int MostRead = 600;

    public override string Name => "family.library";
    public override string Group => "families";
    public override string Title => "Library: .rfa family files with category and types, without opening them. Changes nothing";
    public override string Synonyms => "what families are there, find a family, search the library, pick a family, families in a folder, what furniture is there, "
        + "search families in a folder";
    public override Field[] Fields =>
    [
        new("folder", Kind.Text, "Folder with families. Without it: the libraries configured in Revit") { Optional = true },
        new("find", Kind.Text, "Words present in the file path or name, all at once") { Optional = true },
        new("category", Kind.Text, "Only this category, as Revit calls it") { Optional = true },
        new("limit", Kind.Number, "How many to return, usually 30") { Optional = true, Whole = true, Min = 1, Max = 200 },
        new("offset", Kind.Number, "How many to skip") { Optional = true, Whole = true, Min = 0 },
    ];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var app = edit.Doc.Application;
        var folders = a.Has("folder") ? [a.Text("folder")] : app.GetLibraryPaths().Values.Where(Directory.Exists).Distinct().ToArray();
        if (a.Has("folder") && !(Path.IsPathFullyQualified(folders[0]) && Directory.Exists(folders[0]))) throw new Refusal("not_found", $"Folder {folders[0]} does not exist", a.Where("folder"));
        var words = a.TextOr("find")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        // Revit keeps earlier saves beside a family as name.0001.rfa.
        var files = folders.SelectMany(f => Directory.EnumerateFiles(f, "*.rfa", options).Select(p => (Path: p, Seen: System.IO.Path.GetRelativePath(f, p))))
            .Where(f => !Regex.IsMatch(f.Path, @"\.\d{4}\.rfa$") && words.All(w => f.Seen.Contains(w, StringComparison.CurrentCultureIgnoreCase)))
            .Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        var (limit, offset, category) = (a.Whole("limit", 30), a.Whole("offset", 0), a.TextOr("category"));
        var (taken, skipped, read, looked) = (0, 0, 0, 0);
        foreach (var path in category is null ? files.Skip(offset) : files)
        {
            if (taken == limit || read == MostRead) break;
            looked++;
            var row = new JsonObject { ["path"] = path };
            try
            {
                var (own, types) = FamilyFile.Read(app, path);
                read++;
                if (category is not null && !(own is not null && Work.Same(own, category))) continue;
                if (category is not null && skipped++ < offset) continue;
                row["category"] = own;
                row["types"] = new JsonArray(types.Select(t => (JsonNode)t).ToArray());
            }
            catch (Exception e) when (e is Autodesk.Revit.Exceptions.ApplicationException or IOException or System.Xml.XmlException)
            {
                if (category is not null) continue;
                row["unreadable"] = e.Message;
            }
            edit.Row(row);
            taken++;
        }
        var total = new JsonObject { ["files"] = files.Count, ["folders"] = new JsonArray(folders.Select(f => (JsonNode)f).ToArray()) };
        // Without a word of this an empty answer would read as "there are none".
        if (category is not null && read == MostRead && looked < files.Count)
        {
            total["not_looked_at"] = files.Count - looked;
            total["note"] = $"Only {looked} files were examined, {files.Count - looked} more were not: there may be such families there. Narrow the search with words or a folder";
        }
        edit.Row(total);
    }
}

sealed class LoadFamilyFile : EditCommand
{
    public override string Name => "family.load";
    public override string Group => "families";
    public override string Title => "Load a family from an .rfa file (whole or only the needed types) or update one already loaded";
    public override string Synonyms => "load a toilet family, "
        + "load family, add a family from file, load a sink, family from a folder, rfa, load a furniture model, downloaded family, "
        + "add family to project, load a family from a file";
    public override Field[] Fields =>
    [
        new("path", Kind.Text, "Full path to the .rfa file"),
        new("types", Kind.Texts, "Only these types. Without it: all") { Optional = true },
        new("existing", Kind.Choice, "The family is already loaded and differs in the file: keep_values: keep the project's type values, overwrite_values: take them from the file")
        {
            Options = ["keep_values", "overwrite_values"], Optional = true,
        },
    ];

    const string Where = "family.library shows which files there are";

    /// <summary>Answers Revit when the family is in the project already.</summary>
    sealed class Options(string? existing) : IFamilyLoadOptions
    {
        public bool Asked;

        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) => Answer(out overwriteParameterValues);

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            return Answer(out overwriteParameterValues);
        }

        bool Answer(out bool overwrite)
        {
            Asked = true;
            overwrite = existing == "overwrite_values";
            return existing is not null;
        }
    }

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !Work.IsFamilyFile(path)) throw new Refusal("bad_args", $"The full path to an .rfa family file is needed. {Where}", a.Where("path"));
        if (!File.Exists(path)) throw new Refusal("not_found", $"File {path} does not exist. {Where}", a.Where("path"));
        var asked = a.Texts("types");
        if (a.Has("types") && asked.Length == 0) throw new Refusal("bad_args", "The list of types is empty: remove types to load all", a.Where("types"));
        var was = work.Find(path, typeof(Family)) as Family;
        var before = was is null ? [] : Types(was);
        if (asked.Length > 0)
        {
            var (_, known) = FamilyFile.Read(doc.Application, path);
            if (known.Length > 0 && asked.FirstOrDefault(n => !known.Any(k => Work.Same(k, n))) is { } no)
                throw new Refusal("not_found", $"Type '{no}' is not in the file. There are: {string.Join("; ", known.Take(30))}", a.Where("types"));
        }
        // How they stood before: an update must not pass what a person did for Archi's own work.
        var mine = was is null ? [] : was.GetFamilySymbolIds().Select(doc.GetElement).Append(was).Select(work.Look).Where(k => k.Ours && k.ByHand is null).Select(k => k.Element).ToHashSet();
        var options = new Options(a.TextOr("existing"));
        var changed = false;
        edit.Do(Title, () =>
        {
            if (asked.Length == 0) changed = doc.LoadFamily(path, options, out _);
            // For a single type Revit answers yes even when nothing was to be done: a change is a new type or a question about an old one.
            else foreach (var name in asked) changed |= doc.LoadFamilySymbol(path, name, options, out _) && (options.Asked || !before.Any(t => Work.Same(t, name)));
        });
        if (!changed && options.Asked && !a.Has("existing"))
            throw new Refusal("exists_different", $"'{was!.Name}' is already loaded, and the file differs. Name existing: keep_values or overwrite_values", a.Where("existing"));
        var family = work.Find(path, typeof(Family)) as Family ?? throw new Refusal("revit_refused", $"Revit did not load family {path}", a.Where("path"));
        var after = Types(family);
        var missing = asked.FirstOrDefault(n => !after.Any(t => Work.Same(t, n)));
        if (missing is not null) throw new Refusal("revit_refused", $"Revit did not load type '{missing}'", a.Where("types"));
        edit.Prove(family.Id, "loading", now =>
        {
            var got = now is Family f ? Types(f) : [];
            if (!after.All(got.Contains)) throw Mismatch($"Family '{Path.GetFileNameWithoutExtension(path)}'", a.At, new JsonArray(after.Select(t => (JsonNode)t).ToArray()), new JsonArray(got.Select(t => (JsonNode)t).ToArray()));
        });
        // What came with the file is Archi's work, so that it may be changed afterwards without asking.
        foreach (var e in family.GetFamilySymbolIds().Select(doc.GetElement).Append(family).Where(e => mine.Contains(e.Id) || was is null || e is FamilySymbol && !before.Contains(e.Name)))
            edit.Adopt(e);
        edit.Row(new JsonObject
        {
            ["family"] = family.Name, ["category"] = family.FamilyCategory?.Name, ["types"] = new JsonArray(after.Select(t => (JsonNode)t).ToArray()),
            ["added"] = new JsonArray(after.Except(before).Select(t => (JsonNode)t).ToArray()), ["already"] = !changed,
        });
    }

    static string[] Types(Family family) => family.GetFamilySymbolIds().Select(family.Document.GetElement).Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
}
