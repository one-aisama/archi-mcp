using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Takes away what nothing in the project uses.</summary>
sealed class DeleteUnused : EditCommand
{
    const int NamesShown = 40, MostRounds = 20;

    public override string Name => "unused.delete";
    public override string Group => "editing";
    public override string Title => "Remove unused items: families, types, materials, fill patterns, styles that nothing in the project uses";
    public override string Synonyms => "unused types, clean up file, clean project, extra families, purge unused, delete unused, purge, file too large, "
        + "reduce file size, extra types, clean up project";
    public override Field[] Fields =>
    [
        new("categories", Kind.Texts, "Only these categories: as in Revit or OST_…. Not named: everything") { Optional = true },
        new("keep", Kind.Texts, "What to keep: names or uid") { Optional = true }, OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var categories = a.Texts("categories").SelectMany((n, i) => Terms.Categories(doc, n, $"{a.Where("categories")}[{i}]")).ToHashSet();
        var keep = a.Texts("keep");
        bool Kept(Element e) => keep.Any(k => k == e.UniqueId || Work.IsCalled(e, k));
        var (gone, held, theirs) = (new List<(ElementId Id, string Category, string Name)>(), new HashSet<ElementId>(), 0);
        edit.Do(Title, () =>
        {
            // What only unused things used becomes unused with them.
            for (var round = 0; round < MostRounds; round++)
            {
                var unused = doc.GetUnusedElements(categories).Where(i => !held.Contains(i)).Select(doc.GetElement).Where(e => e is not null && !Kept(e)).ToList();
                if (unused.Count == 0) break;
                gone.AddRange(unused.Select(e => (e.Id, e.Category?.Name ?? "No category", Work.FullName(e))));
                theirs += unused.Count(e => !work.IsOurs(e) || work.Look(e).ByHand is not null);
                try { edit.Outcome.Gone.UnionWith(doc.Delete(unused.Select(e => e.Id).ToList())); }
                catch (Autodesk.Revit.Exceptions.ArgumentException)
                {
                    // One that Revit keeps after all stops the whole list, so they go one by one.
                    foreach (var id in unused.Select(e => e.Id).Where(i => doc.GetElement(i) is not null))
                        try { edit.Outcome.Gone.UnionWith(doc.Delete(id)); }
                        catch (Autodesk.Revit.Exceptions.ArgumentException) { held.Add(id); }
                }
                doc.Regenerate();
            }
        });
        var list = new JsonArray(gone.Where(g => !held.Contains(g.Id)).GroupBy(g => g.Category).OrderByDescending(g => g.Count()).Select(g =>
        {
            var row = new JsonObject { ["category"] = g.Key, ["count"] = g.Count(), ["names"] = new JsonArray(g.Select(x => x.Name).Order(StringComparer.CurrentCulture).Take(NamesShown).Select(n => (JsonNode)n).ToArray()) };
            if (g.Count() > NamesShown) row["more"] = g.Count() - NamesShown;
            return (JsonNode)row;
        }).ToArray());
        if (theirs > 0 && !a.Flag("over_hand_changes"))
            throw new Refusal("changed_by_hand", $"Unused: {gone.Count - held.Count}, of them not made by Archi: {theirs}; they come from the template or from a person. They can be deleted only with permission (over_hand_changes)", a.At, list);
        foreach (var row in list.ToList()) { list.Remove(row); edit.Row(row!.AsObject()); }
        edit.Row(new JsonObject { ["deleted"] = gone.Count - held.Count, ["already"] = gone.Count == held.Count });
        if (held.Count > 0) work.Say($"Revit did not let these be deleted: {string.Join("; ", held.Take(10).Select(i => work.Words(doc.GetElement(i))))}");
        edit.Prove(doc.ProjectInformation.Id, "deletion of unused items", _ =>
        {
            if (gone.FirstOrDefault(g => !held.Contains(g.Id) && doc.GetElement(g.Id) is not null) is { Name: { } left }) throw Mismatch($"Deletion of '{left}'", a.At, null, left);
        });
    }
}

sealed class SetStartView : EditCommand
{
    public override string Name => "start_view.set";
    public override string Group => "annotation";
    public override string Title => "Starting view: what to show when the project is opened";
    public override string Synonyms => "starting view, splash view";
    public override Field[] Fields => [Field.Ref<View>("view", "View or sheet; null: the one active at the last save") with { None = true }];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var settings = StartingViewSettings.GetStartingViewSettings(edit.Doc);
        var asked = a.Has("view") ? edit.Work.Get<View>(a, "view").Id : ElementId.InvalidElementId;
        if (!settings.IsAcceptableStartingView(asked)) throw new Refusal("bad_args", $"Revit does not start a project with view '{edit.Work.Words(edit.Doc.GetElement(asked))}'", a.Where("view"));
        var was = settings.ViewId;
        if (was != asked) edit.Do(Title, () => settings.ViewId = asked);
        JsonNode? Said(ElementId id) => edit.Doc.GetElement(id) is { } view ? edit.Work.Words(view) : null;
        edit.Prove(settings.Id, "starting view", e => { if (e is not StartingViewSettings now || now.ViewId != asked) throw Mismatch("Starting view", a.At, Said(asked), Said((e as StartingViewSettings)?.ViewId ?? ElementId.InvalidElementId)); });
        edit.Row(new JsonObject { ["was"] = Said(was), ["now"] = Said(asked), ["already"] = was == asked });
    }
}

/// <summary>The two tables of codes that Revit reads from a file: the classifier of types and the keynotes.</summary>
static class CodeTable
{
    public const string Codes = "codes", Keynotes = "keynotes";
    public static readonly Field Which = new("table", Kind.Choice, "codes: classification codes (they are set on types), keynotes: keynotes") { Options = [Codes, Keynotes] };

    public static KeyBasedTreeEntryTable Of(Document doc, string table) => table == Codes ? AssemblyCodeTable.GetAssemblyCodeTable(doc) : KeynoteTable.GetKeynoteTable(doc);
    /// <summary>One line of a table; the parent of an upper section is empty.</summary>
    public sealed record Code(string Key, string Parent, string Text);
    public static List<Code> All(Document doc, string table)
    {
        using var all = Of(doc, table).GetKeyBasedTreeEntries();
        return all.Cast<KeyBasedTreeEntry>().Select(e => new Code(e.Key, e.ParentKey, e is ClassificationEntry c ? c.Description : e is KeynoteEntry k ? k.KeynoteText : "")).ToList();
    }
    /// <summary>The file it was read from, as it is kept in the project.</summary>
    public static string? File(Document doc, string table)
    {
        var used = Of(doc, table).GetExternalResourceReferencesExpanded().Values.SelectMany(r => r).FirstOrDefault();
        return used is null || used.InSessionPath.Length == 0 ? null : used.InSessionPath;
    }
}

sealed class LoadCodes : EditCommand
{
    public override string Name => "codes.load";
    public override string Group => "annotation";
    public override string Title => "Code table: take a classification or keynotes from a file, or write your own to a file";
    public override string Synonyms => "keynotes, classification from file, classification code, assembly code, keynote table";
    public override Field[] Fields =>
    [
        CodeTable.Which, new("path", Kind.Text, "Full path to a .txt file. Revit reads it later too, so the file must lie next to the project"),
        new("rows", Kind.List, "Your own rows: a file with them is created. Not named: an existing file is taken")
        {
            Optional = true, Item = [new("key", Kind.Text, "Code"), new("text", Kind.Text, "What it means"), new("parent", Kind.Text, "Code of the section it belongs to") { Optional = true }],
        },
        new("replace", Kind.Bool, "Write over a file that already exists") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, doc, table, path) = (edit.Args, edit.Doc, edit.Args.Text("table"), edit.Args.Text("path"));
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "A full path to a .txt file is required", a.Where("path"));
        var there = File.Exists(path);
        string? before = null;
        if (a.Has("rows"))
        {
            var text = Written(a, table);
            if (there && File.ReadAllText(path) is var old && old != text)
            {
                if (!a.Flag("replace")) throw new Refusal("exists_different", $"File {path} already exists and holds something else. To write over it: replace", a.Where("path"));
                before = old;
            }
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new Refusal("not_found", $"There is no folder {Path.GetDirectoryName(path)}", a.Where("path"));
            File.WriteAllText(path, text, Encoding.Unicode);
        }
        else if (!there) throw new Refusal("not_found", $"There is no file {path}", a.Where("path"));

        var results = new KeyBasedTreeEntriesLoadResults();
        var status = ExternalResourceLoadStatus.Uninitialized;
        try
        {
            edit.Do(Title, () =>
            {
                var kind = table == CodeTable.Codes ? ExternalResourceTypes.BuiltInExternalResourceTypes.AssemblyCodeTable : ExternalResourceTypes.BuiltInExternalResourceTypes.KeynoteTable;
                var from = ExternalResourceReference.CreateLocalResource(doc, kind, ModelPathUtils.ConvertUserVisiblePathToModelPath(path), PathType.Absolute);
                status = CodeTable.Of(doc, table).LoadFrom(from, results);
            });
            if (status is not (ExternalResourceLoadStatus.Success or ExternalResourceLoadStatus.ResourceAlreadyCurrent))
                throw new Refusal("revit_refused", $"Revit did not read the table from {path}: {Wrong(results)}", a.Where("path"));
        }
        catch when (a.Has("rows") && Restore(path, there, before)) { throw; }
        var count = CodeTable.All(doc, table).Count;
        if (Wrong(results) is { Length: > 0 } wrong) edit.Work.Say($"Not read: {wrong}");
        edit.Prove(CodeTable.Of(doc, table).Id, "code table", _ => { if (CodeTable.All(doc, table).Count is var now && now != count) throw Mismatch("Code table", a.At, count, now); });
        edit.Row(new JsonObject { ["path"] = path, ["codes"] = count, ["already"] = status == ExternalResourceLoadStatus.ResourceAlreadyCurrent });
    }

    /// <summary>The file is not a part of the project, so Revit does not take it back.</summary>
    static bool Restore(string path, bool there, string? before)
    {
        if (!there) File.Delete(path);
        else if (before is not null) File.WriteAllText(path, before, Encoding.Unicode);
        return true;
    }

    /// <summary>One line for a code, with tabs between. The classifier wants the depth of a code, from 1 to 5, the keynotes its parent.</summary>
    static string Written(Args a, string table)
    {
        var rows = a.List("rows");
        var parents = new Dictionary<string, string?>();
        foreach (var r in rows)
        {
            foreach (var field in new[] { "key", "text", "parent" }) if (r.TextOr(field)?.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0) throw new Refusal("bad_args", "A table row cannot contain a tab or a line break", r.Where(field));
            if (!parents.TryAdd(r.Text("key"), r.TextOr("parent"))) throw new Refusal("bad_args", $"Code '{r.Text("key")}' is named twice", r.Where("key"));
        }
        var text = new StringBuilder();
        foreach (var r in rows)
        {
            var depth = 1;
            for (var up = r.TextOr("parent"); up is not null; up = parents[up], depth++)
            {
                if (!parents.ContainsKey(up)) throw new Refusal("not_found", $"Section '{up}' is not among the rows", r.Where("parent"));
                if (depth > parents.Count) throw new Refusal("bad_args", $"Code '{r.Text("key")}' belongs to itself", r.Where("parent"));
            }
            if (table == CodeTable.Codes && depth > 5) throw new Refusal("bad_args", "A classification in Revit can be no more than five levels deep", r.Where("parent"));
            text.Append(r.Text("key")).Append('\t').Append(r.Text("text")).Append('\t').Append(table == CodeTable.Codes ? $"{depth}\t" : r.TextOr("parent") ?? "").Append("\r\n");
        }
        return text.ToString();
    }

    static string Wrong(KeyBasedTreeEntriesLoadResults r) => string.Join("; ", r.GetFileReadErrors().Select(f => $"could not open {f}").Concat(r.GetFileSyntaxErrors().Select(l => $"line '{l}'"))
        .Concat(r.GetKeyBasedTreeEntryErrors().Select(e => $"code '{e.GetEntry().Key}' — {e.ErrorType}")).Take(10));
}

sealed class FindCodes : EditCommand
{
    public override string Name => "codes.find";
    public override string Group => "annotation";
    public override string Title => "Find a code in the project table: classification or keynotes. Changes nothing";
    public override string Synonyms => "keynote, code, keynote tag, assembly code, material code, work code";
    public override Field[] Fields =>
    [
        CodeTable.Which, new("find", Kind.Text, "Words from the name or the start of the code, all at once. None: top sections") { Optional = true }, new("under", Kind.Text, "Only inside this section: its code") { Optional = true },
        new("limit", Kind.Number, "How many to return, usually 50") { Optional = true, Whole = true, Min = 1, Max = 500 },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, table) = (edit.Args, edit.Args.Text("table"));
        var all = CodeTable.All(edit.Doc, table);
        var words = a.TextOr("find")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var parents = all.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.First().Parent);
        var under = a.TextOr("under");
        if (under is not null && !parents.ContainsKey(under)) throw new Refusal("not_found", $"There is no code '{under}' in the table", a.Where("under"));
        bool Inside(CodeTable.Code e)
        {
            var up = e.Parent;
            for (var i = 0; up.Length > 0 && i < parents.Count; i++, up = parents.GetValueOrDefault(up) ?? "") if (up == under) return true;
            return false;
        }
        bool Fits(CodeTable.Code e) => words.All(w => e.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase) || e.Key.StartsWith(w, StringComparison.OrdinalIgnoreCase));
        var found = all.Where(e => (under is null ? words.Length > 0 || e.Parent.Length == 0 : words.Length > 0 ? Inside(e) : e.Parent == under) && Fits(e)).ToList();
        foreach (var e in found.Take(a.Whole("limit", 50))) edit.Row(new JsonObject { ["key"] = e.Key, ["text"] = e.Text, ["parent"] = e.Parent.Length == 0 ? null : e.Parent });
        edit.Row(new JsonObject { ["found"] = found.Count, ["in_table"] = all.Count, ["file"] = CodeTable.File(edit.Doc, table) });
    }
}
