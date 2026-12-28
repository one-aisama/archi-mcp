using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// One PDF of all the sheets, issued again and again under one name. What each sheet draws is held against its page in the last issue, and only
/// the pages that differ are put in anew, so the answer tells what has really changed for whoever holds the album.
/// </summary>
sealed class ExportAlbum : FileCommand
{
    public override string Name => "export.album";
    public override string Group => "files";
    public override string Title => "Drawing set as one PDF in sheet number order: repeating with the same name changes only the changed sheets in it and names them";
    public override string Synonyms => "reissue the set, update PDF, issue changed sheets, what changed in the set, drawing set issue, new issue, "
        + "set pdf, reissue changed sheets, update pdf set, album pdf, issue to client";
    public override Field[] Fields =>
    [
        new("path", Kind.Text, "Full .pdf path. If it exists, it is updated when Archi assembled it; a file of someone else is not touched"),
        new("sheets", Kind.Texts, "Sheet numbers of the set; not named: all sheets") { Optional = true },
        Field.Ref<SheetCollection>("collection", "Or one volume: a sheet collection") with { Optional = true },
        new("only", Kind.Texts, "Look only at these sheets, take the rest from the previous issue as they are: faster when it is known exactly what changed") { Optional = true },
        Field.Ref<ExportPDFSettings>("setup", "Settings from the project (pdf_export_setup)") with { Optional = true },
    ];

    public override string[] CheckFirst(Work work, Args a)
    {
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "The full path of a .pdf file is needed", a.Where("path"));
        if (a.Has("setup")) work.Get<ExportPDFSettings>(a, "setup");
        Named(work, a, "only", Sheets(work, a));
        Before(a);
        return [path];
    }

    static List<ViewSheet> Sheets(Work work, Args a)
    {
        if (a.Has("sheets") && a.Has("collection")) throw new Refusal("bad_args", "Name only one: sheets or collection", a.Where("collection"));
        var home = a.Has("collection") ? work.Get<SheetCollection>(a, "collection").Id : null;
        var all = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder && (home is null || s.SheetCollectionId == home)).ToList();
        if (a.Has("sheets")) all = Named(work, a, "sheets", all)!;
        return all.Count > 0 ? [.. all.OrderBy(s => Pattern.Ordered(s.SheetNumber), StringComparer.Ordinal)] : throw new Refusal("not_found", "There are no sheets, nothing to issue", a.At);
    }

    static List<ViewSheet>? Named(Work work, Args a, string field, List<ViewSheet> among) => a.Texts(field).Length == 0 ? null : a.Texts(field).Select((n, i) => work.Find(n, typeof(ViewSheet), s => among.Any(o => o.Id == s.Id), $"{a.Where(field)}[{i}]") as ViewSheet
        ?? throw new Refusal("not_found", $"There is no sheet '{n}'{(field == "only" ? " in this set" : "")}{Work.Like(among.Select(Work.FullName), n)}", $"{a.Where(field)}[{i}]")).DistinctBy(s => s.Id).ToList();

    /// <summary>The last issue, or null when there is none.</summary>
    static PdfPages? Before(Args a)
    {
        var path = a.Text("path");
        if (!File.Exists(path)) return null;
        byte[] file;
        try { file = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new Refusal("revit_refused", $"Cannot read the previous issue: {e.Message}", a.Where("path")); }
        return PdfPages.Of(file) is { Ours: true } old ? old : throw new Refusal("exists_different", $"File {path} already exists, and export.album did not assemble it: I do not write over it. Name another", a.Where("path"));
    }

    public override string[] Produce(Work work, Args a)
    {
        var (sheets, old, path) = (Sheets(work, a), Before(a), a.Text("path"));
        var was = old is null ? [] : Enumerable.Range(0, old.Count).Where(p => old.SheetOf(p) is not null).GroupBy(p => old.SheetOf(p)!.Split('\n')[0]).ToDictionary(g => g.Key, g => g.First());
        var only = Named(work, a, "only", sheets);
        var asked = sheets.Where(s => only is null || !was.ContainsKey(s.UniqueId) || only.Any(o => o.Id == s.Id)).ToList();
        var fresh = Printed(work, a, asked);
        var pages = new List<(PdfPages Of, int Page, string Sheet, string Name)>();
        var (anew, first, same) = (new List<string>(), new List<string>(), 0);
        foreach (var s in sheets)
        {
            var (at, before) = (asked.IndexOf(s), was.TryGetValue(s.UniqueId, out var p) ? p : -1);
            var stays = at < 0 || before >= 0 && fresh.Look(at) == old!.Look(before);
            if (stays) same++; else (before < 0 ? first : anew).Add(s.SheetNumber);
            pages.Add((stays ? old! : fresh, stays ? before : at, $"{s.UniqueId}\n{s.SheetNumber}", Work.FullName(s)));
        }
        var gone = was.Where(w => sheets.All(s => s.UniqueId != w.Key)).Select(w => old!.SheetOf(w.Value)!.Split('\n')[^1]).ToList();
        var moved = old is not null && !pages.Where(p => p.Of == old).Select(p => p.Page).SequenceEqual(Enumerable.Range(0, old.Count).Where(p => pages.Any(x => x.Of == old && x.Page == p)));
        static string List(List<string> some) => string.Join(", ", some.Take(60)) + (some.Count > 60 ? $" and {some.Count - 60} more" : "");
        if (old is null) work.Say($"First issue: sheets: {sheets.Count}, {List(first)}");
        else if (anew.Count + first.Count + gone.Count == 0 && !moved)
        {
            work.Say($"No sheet has changed since the previous issue, the file is as before. Sheets compared: {asked.Count} of {sheets.Count}");
            return [];
        }
        else
        {
            if (anew.Count > 0) work.Say($"Reissued {anew.Count} of {sheets.Count}: {List(anew)}");
            if (first.Count > 0) work.Say($"Added: {List(first)}");
            if (gone.Count > 0) work.Say($"Removed from the set: {List(gone)}");
            work.Say($"Kept from the previous issue: {same}{(asked.Count < sheets.Count ? $"; not compared, they are not in only: {sheets.Count - asked.Count}" : "")}");
        }

        var whole = PdfPages.Join(work.Doc.Title, pages);
        // The file replaces the last issue, so it is read once more before that.
        if (PdfPages.Of(whole) is not { Ours: true } made || made.Count != pages.Count || pages.Where((p, i) => made.Look(i) != p.Of.Look(p.Page)).Any())
            throw new Refusal("mismatch", "The assembled set did not match the sheets, the previous file is not touched. Issue it whole: export.pdf", a.At);
        var beside = path + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(beside, whole);
            File.Move(beside, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(beside);
            throw new Refusal("revit_refused", $"The set is not written: {e.Message} If it is open in another program, close it there", a.Where("path"));
        }
        return [path];
    }

    static PdfPages Printed(Work work, Args a, List<ViewSheet> sheets)
    {
        var folder = Directory.CreateTempSubdirectory("archi-");
        try
        {
            using var options = ExportPdf.Options(work, a);
            (options.Combine, options.FileName) = (true, "album");
            if (!work.Doc.Export(folder.FullName, sheets.Select(s => s.Id).ToList(), options) || folder.GetFiles("*.pdf") is not [var file]) throw new Refusal("revit_refused", "Revit did not export the PDF", a.At);
            if (PdfPages.Of(File.ReadAllBytes(file.FullName)) is not { } made) throw new Refusal("not_supported", "Revit wrote the PDF not in its usual form, and a set could not be assembled from it. Issue the sheets with command export.pdf", a.At);
            for (int i = 0; i < Math.Max(made.Count, sheets.Count); i++)
                if (i >= made.Count || i >= sheets.Count || made.NumberOf(i) is { } its && its != sheets[i].SheetNumber) throw new Refusal("mismatch", $"Sheets: {sheets.Count}, pages in the PDF: {made.Count}, and they are not in order", a.At);
            return made;
        }
        finally { folder.Delete(true); }
    }
}
