using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Find and replace in what is written on the drawings.</summary>
sealed class ReplaceText : EditCommand
{
    static readonly (string Key, string Title)[] Places =
    [
        ("text", "texts in views and sheets"), ("dimensions", "dimension words"), ("title_blocks", "title block and sheet fields"), ("project", "project information: client, name, number; all title blocks show them"),
        ("schedules", "names and headings of schedules"), ("view_names", "names of views and schedules"), ("view_titles", "view titles on sheets"), ("sheet_names", "sheet names"), ("revisions", "revision descriptions"),
    ];

    static readonly string[] Common = ["project", "revisions"];

    /// <summary>One place where the text stands: how to read it and how to write it anew.</summary>
    sealed record Hit(Element Element, string Where, string Was, string Now, Action Write, Func<Element, string> Read);

    public override string Name => "text.replace";
    public override string Group => "annotation";
    public override string Title => "Find and replace text in the whole project or in the named views and sheets. A trial run (without writing) gives the list of what was found with its place; without replace only the list";
    public override string Synonyms => "replace word, text replacement, find text, fix labels, find and replace, rename in texts, fix a typo, "
        + "change a surname in all labels, replace across the project";
    public override Field[] Fields =>
    [
        new("find", Kind.Text, "What to search for"),
        new("replace", Kind.Text, "What to replace with; without it only find") { Optional = true },
        new("in", Kind.Texts, $"Where to search (without this everywhere): {string.Join(", ", Places.Select(p => $"{p.Key} — {p.Title}"))}") { Optional = true },
        new("views", Kind.List, "Only in these views and sheets") { Optional = true, Item = [One] },
        new("match_case", Kind.Bool, "Match uppercase and lowercase letters") { Optional = true },
        new("whole_words", Kind.Bool, "Whole words only: 'art' is not found in 'chart'. false: inside words too") { Optional = true, Otherwise = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var find = a.Text("find");
        var to = a.TextOr("replace");
        var wanted = new Wanted(find, to ?? find, a.Flag("match_case") ? StringComparison.Ordinal : StringComparison.CurrentCultureIgnoreCase, a.Flag("whole_words"));
        var asked = a.Texts("in");
        if (asked.FirstOrDefault(p => Places.All(x => x.Key != p)) is { } unknown) throw new Refusal("bad_args", $"There is no place '{unknown}'. Available: {string.Join(", ", Places.Select(p => p.Key))}", a.Where("in"));
        // These are written on every sheet at once, so whoever names some of them does not mean it.
        if (a.Has("views") && asked.FirstOrDefault(Common.Contains) is { } common) throw new Refusal("bad_args", $"'{common}' is one for the whole file, it cannot be replaced in separate views: remove views", a.Where("in"));
        var places = (a.Has("in") ? asked : Places.Select(p => p.Key).Where(p => !a.Has("views") || !Common.Contains(p))).Distinct().ToArray();
        var views = a.List("views").Select(x => Any(edit, x)).Select(e => e as View ?? throw new Refusal("bad_args", $"'{work.Words(e)}' is not a view and not a sheet", a.Where("views"))).Select(v => v.Id).ToHashSet();
        var hits = places.SelectMany(p => Search(doc, p, places, views, wanted)).ToList();

        var changed = to is null ? [] : hits.Where(h => h.Was != h.Now).ToList();
        if (changed.Count > 0)
        {
            var elements = changed.Select(h => h.Element).DistinctBy(e => e.Id).ToList();
            Forgo(elements.Select(work.Look).ToList(), a, "The replacement will change");
            foreach (var e in elements) edit.Outcome.Own.Add(e.Id);
            edit.Do(Title, () =>
            {
                foreach (var hit in changed)
                    try { hit.Write(); }
                    catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("exists_different", $"Revit did not accept '{hit.Now}' ({hit.Where}): such a name may already exist. {x.Message}", a.Where("replace")); }
            });
            foreach (var group in changed.GroupBy(h => (h.Element.Id, h.Where)))
            {
                var hit = group.Last();
                edit.Prove(group.Key.Id, hit.Where, now =>
                {
                    var got = now is null ? null : hit.Read(now);
                    if (got != hit.Now) throw Mismatch($"Text '{hit.Where}'", a.Where("replace"), hit.Now, got);
                });
            }
        }
        foreach (var hit in hits)
        {
            var row = new JsonObject { ["uid"] = hit.Element.UniqueId, ["where"] = hit.Where, ["was"] = hit.Was };
            if (to is not null) row["now"] = hit.Now;
            edit.Row(row);
        }
        var inside = wanted.Inside.Count == 0 ? "" : $"inside other words: {string.Join(", ", wanted.Inside.Take(10))}{(wanted.Inside.Count > 10 ? " and more" : "")}. If they are needed too: whole_words=false";
        if (hits.Count == 0) work.Say($"'{find}' {(inside.Length > 0 ? $"not found as a whole word, but there is {inside}" : "not found")}. Searched: {string.Join("; ", places.Select(p => Places.First(x => x.Key == p).Title))}. "
            + "Properties of elements and types that tags and table rows show are not searched here: revit_read finds them, field find with condition where");
        else if (inside.Length > 0) work.Say($"'{find}' also occurs {inside}");
    }

    /// <summary>What is looked for and what is put instead.</summary>
    sealed record Wanted(string Find, string To, StringComparison How, bool Whole)
    {
        /// <summary>Longer words that hold it and were passed over.</summary>
        public readonly SortedSet<string> Inside = new(StringComparer.CurrentCultureIgnoreCase);

        static bool Letter(string text, int at) => at >= 0 && at < text.Length && (char.IsLetterOrDigit(text[at]) || text[at] == '_');

        IEnumerable<int> All(string text)
        {
            for (var at = text.IndexOf(Find, How); at >= 0; at = text.IndexOf(Find, at + Find.Length, How))
            {
                var end = at + Find.Length;
                if (!Whole || !(Letter(text, at - 1) && Letter(text, at)) && !(Letter(text, end - 1) && Letter(text, end))) { yield return at; continue; }
                var start = at;
                while (Letter(text, start - 1)) start--;
                while (Letter(text, end)) end++;
                Inside.Add(text[start..end]);
            }
        }

        public bool In(string? text) => text is not null && All(text).Any();

        /// <summary>
        /// Where it is still to be replaced. A repeated request must not replace again inside what it has written, as when A becomes A-1.
        /// </summary>
        public List<int> Left(string text)
        {
            var inside = To.IndexOf(Find, How);
            return All(text).Where(at => at - inside is var start && (inside < 0 || start < 0 || start + To.Length > text.Length || text.Substring(start, To.Length) != To)).ToList();
        }

        public string Swap(string text)
        {
            var result = new StringBuilder(text);
            foreach (var at in Enumerable.Reverse(Left(text))) result.Remove(at, Find.Length).Insert(at, To);
            return result.ToString();
        }
    }

    static IEnumerable<Hit> Search(Document doc, string place, string[] places, HashSet<ElementId> views, Wanted wanted)
    {
        bool In(ElementId view) => views.Count == 0 || views.Contains(view);
        IEnumerable<T> All<T>() where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>();
        string Sheet(ElementId id) => doc.GetElement(id) is ViewSheet s ? $"sheet {s.SheetNumber}" : $"view '{doc.GetElement(id)?.Name}'";
        Hit Of(Element e, string where, string was, Action<Element, string> write, Func<Element, string?> read)
        {
            var now = wanted.Swap(was);
            return new(e, where, was, now, () => write(e, now), x => read(x) ?? "");
        }
        Hit Named(Element e, string where) => Of(e, where, e.Name, (x, text) => x.Name = text, x => x.Name);
        // The name of a sheet has a place of its own, and its number is not a word to be replaced. The title block tells both as well.
        IEnumerable<Hit> Filled(Element holder, string where) => holder.Parameters.Cast<Parameter>()
            .Where(p => p.StorageType == StorageType.String && !p.IsReadOnly && (BuiltInParameter)p.Id.Value is not (BuiltInParameter.SHEET_NAME or BuiltInParameter.SHEET_NUMBER) && wanted.In(p.AsString())).ToList()
            .Select(p => Of(holder, $"field '{p.Definition.Name}', {where}", p.AsString(), (_, text) => p.Set(text), x => x.get_Parameter(p.Definition)?.AsString()));

        switch (place)
        {
            case "text":
                foreach (var note in All<TextNote>().Where(n => In(n.OwnerViewId) && wanted.In(n.Text)))
                    yield return new Hit(note, $"text, {Sheet(note.OwnerViewId)}", note.Text.TrimEnd('\r'), wanted.Swap(note.Text).TrimEnd('\r'), () => Write(note, wanted), x => ((TextNote)x).Text.TrimEnd('\r'));
                break;
            case "dimensions":
                foreach (var d in All<Dimension>().Where(d => d is not SpotDimension && d.ViewSpecific && In(d.OwnerViewId)))
                    foreach (var (piece, i) in DimensionKind.Pieces(d).Select((p, i) => (p, i)))
                        foreach (var word in DimensionKind.Words.Where(w => wanted.In(w.Get(piece))))
                            yield return Of(d, $"dimension, segment {i + 1}, {word.Title.ToLowerInvariant()}, {Sheet(d.OwnerViewId)}", word.Get(piece)!,
                                (e, text) => word.Set(DimensionKind.Pieces((Dimension)e)[i], text), e => word.Get(DimensionKind.Pieces((Dimension)e)[i]));
                break;
            case "title_blocks":
                foreach (var sheet in All<ViewSheet>().Where(s => !s.IsPlaceholder && In(s.Id)))
                    foreach (var hit in Filled(sheet, $"sheet {sheet.SheetNumber}")) yield return hit;
                foreach (var block in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().Where(t => In(t.OwnerViewId)))
                    foreach (var hit in Filled(block, Sheet(block.OwnerViewId))) yield return hit;
                break;
            case "project":
                foreach (var hit in Filled(doc.ProjectInformation, "project information")) yield return hit;
                break;
            case "schedules":
                foreach (var schedule in All<ViewSchedule>().Where(s => !s.IsTemplate && !s.IsTitleblockRevisionSchedule && In(s.Id)))
                {
                    var name = $"of schedule '{schedule.Name}'";
                    // A title that is the name changes with it.
                    if (ScheduleKind.TitleText(schedule) is { } title && wanted.In(title) && !(title == schedule.Name && places.Contains("view_names")))
                        yield return Of(schedule, $"title {name}", title, (e, text) => ScheduleKind.Caption((ViewSchedule)e, text), e => ScheduleKind.TitleText((ViewSchedule)e));
                    foreach (var i in Enumerable.Range(0, schedule.Definition.GetFieldCount()).Where(i => wanted.In(schedule.Definition.GetField(i).ColumnHeading)))
                        yield return Of(schedule, $"column {i + 1} {name}", schedule.Definition.GetField(i).ColumnHeading, (e, text) => ((ViewSchedule)e).Definition.GetField(i).ColumnHeading = text, e => ((ViewSchedule)e).Definition.GetField(i).ColumnHeading);
                    var groups = ScheduleKind.GroupTitles(schedule);
                    if (groups.Any(wanted.In))
                        yield return new Hit(schedule, $"grouped column headings {name}", string.Join("; ", groups), string.Join("; ", groups.Select(wanted.Swap)), () => ScheduleKind.Retitle(schedule, wanted.Swap), e => string.Join("; ", ScheduleKind.GroupTitles((ViewSchedule)e)));
                }
                break;
            case "view_names":
                foreach (var view in All<View>().Where(v => v is not ViewSheet && !v.IsTemplate && In(v.Id) && v.Category is not null && v is not ViewSchedule { IsTitleblockRevisionSchedule: true } && wanted.In(v.Name)))
                    yield return Named(view, "view name");
                break;
            case "view_titles":
                foreach (var view in All<View>().Where(v => v is not ViewSheet && !v.IsTemplate && In(v.Id)))
                    if (view.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION) is { IsReadOnly: false } p && wanted.In(p.AsString()))
                        yield return Of(view, $"title on sheet of view '{view.Name}'", p.AsString(), (e, text) => e.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION).Set(text), e => e.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION).AsString());
                break;
            case "revisions":
                foreach (var revision in All<Revision>().Where(r => wanted.In(r.Description)))
                    yield return Of(revision, $"revision {revision.SequenceNumber}", revision.Description, (e, text) => ((Revision)e).Description = text, e => ((Revision)e).Description);
                break;
            case "sheet_names":
                foreach (var sheet in All<ViewSheet>().Where(s => In(s.Id) && wanted.In(s.Name))) yield return Named(sheet, $"name of sheet {sheet.SheetNumber}");
                break;
        }
    }

    /// <summary>Written through the formatted text from the end, so that the bold and underlined rest stays as it was.</summary>
    static void Write(TextNote note, Wanted wanted)
    {
        var text = note.GetFormattedText();
        foreach (var at in Enumerable.Reverse(wanted.Left(text.GetPlainText()))) text.SetPlainText(new TextRange(at, wanted.Find.Length), wanted.To);
        note.SetFormattedText(text);
    }
}
