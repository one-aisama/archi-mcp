using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Headings over several columns, parts of a long table, rows of keys and the finished table.</summary>
sealed partial class ScheduleKind
{
    static Field PartsField => new("parts", Kind.List, "Split into parts in order: each one except the last has a height; []: not split. Without heights it is divided equally. Parts are placed on sheets with sheet_table.create")
    {
        Optional = true,
        Item = [Field.Mm("height_mm", "Part height on the sheet", 1) with { Optional = true }],
    };

    static Field KeyParameter => new("key_parameter", Kind.Text, "For keys: name of the parameter by which elements choose a key") { Optional = true, AnyCase = true };

    static Field Keys => new("keys", Kind.List, "For keys: the keys and what each of them fills in")
    {
        Optional = true,
        Key = "key",
        Item =
        [
            new("key", Kind.Text, "Key name"),
            new("values", Kind.List, "Values by column")
            {
                Optional = true,
                Key = "field",
                Item = [new("field", Kind.Text, "Column") { AnyCase = true }, new("value", Kind.Text, "Value, as Revit writes it; null: empty") { None = true, OrNumber = true, Alike = SameShown }],
            },
            new("remove", Kind.Bool, "Delete this key") { Optional = true },
        ],
    };

    static bool SameShown(Work work, string asked, JsonNode got) => Number(asked) is { } a && Number(got.ToString().Split(' ')[0]) is { } g && Math.Abs(a - g) < 1e-9;

    static List<ScheduleField> Visible(ScheduleDefinition d) => Columns.Of(d).Where(f => !f.IsHidden).ToList();

    sealed record Heading(int Top, int Left, int Bottom, int Right, string Title);

    /// <summary>
    /// Revit keeps column headings in the first rows of the table itself. A heading over several columns is a merged
    /// cell above them; rows and columns here are counted from the first ones of the table.
    /// </summary>
    static List<Heading> Headings(ViewSchedule schedule)
    {
        var d = schedule.Definition;
        if (!d.ShowHeaders) return [];
        schedule.RefreshData();
        var body = schedule.GetTableData().GetSectionData(SectionType.Body);
        var (row0, column0) = (body.FirstRowNumber, body.FirstColumnNumber);
        var columns = Visible(d);
        if (columns.Count != body.NumberOfColumns) return [];
        TableMergedCell Cell(int r, int c) => body.GetMergedCell(row0 + r, column0 + c);
        string Text(int r, int c) => schedule.GetCellText(SectionType.Body, row0 + r, column0 + c);
        var bottom = 0;
        for (var c = 0; c < columns.Count; c++)
            for (var r = 0; r < Math.Min(body.NumberOfRows, 8); r++)
                if (Cell(r, c) is var m && m.Left == column0 + c && m.Right == m.Left && Sheet.Plain(Text(r, c)) == Sheet.Plain(columns[c].ColumnHeading))
                {
                    bottom = Math.Max(bottom, m.Bottom - row0);
                    break;
                }
        var found = new List<Heading>();
        for (var r = 0; r < bottom; r++)
            for (var c = 0; c < columns.Count; c++)
                if (Cell(r, c) is var m && m.Top == row0 + r && m.Left == column0 + c && m.Right > m.Left && m.Bottom - row0 < bottom)
                    found.Add(new(r, c, m.Bottom - row0, m.Right - column0, Text(r, c)));
        return found;
    }

    static JsonArray Groups(Work work, ViewSchedule schedule)
    {
        var all = Columns.Of(schedule.Definition);
        var at = all.Select((f, i) => (f, i)).Where(x => !x.f.IsHidden).Select(x => x.i + 1).ToList();
        return new JsonArray(Headings(schedule).OrderBy(h => h.Right - h.Left).ThenByDescending(h => h.Bottom).ThenBy(h => h.Left)
            .Select(h => (JsonNode)new JsonObject { ["title"] = h.Title, ["first"] = (double)at[h.Left], ["last"] = (double)at[h.Right] }).ToArray());
    }

    /// <summary>Takes all headings off. What stays of them is told by the columns under them, which may move.</summary>
    static List<(string Title, List<ScheduleFieldId> Under)> Ungroup(ViewSchedule schedule, string at)
    {
        var stay = Headings(schedule).OrderBy(h => h.Right - h.Left).ThenByDescending(h => h.Bottom)
            .Select(h => (h.Title, Under: Visible(schedule.Definition).Skip(h.Left).Take(h.Right - h.Left + 1).Select(f => f.FieldId).ToList())).ToList();
        for (var left = Headings(schedule); left.Count > 0; left = Headings(schedule))
        {
            var top = left.OrderBy(h => h.Top).ThenByDescending(h => h.Right - h.Left).First();
            var body = schedule.GetTableData().GetSectionData(SectionType.Body);
            var (r, c) = (body.FirstRowNumber, body.FirstColumnNumber);
            schedule.UngroupHeaders(r + top.Top, c + top.Left, r + top.Bottom, c + top.Right);
            schedule.RefreshData();
            if (Headings(schedule).Count >= left.Count) throw new Refusal("revit_refused", $"Revit does not remove the header '{top.Title}'", at);
        }
        return stay;
    }

    static void Head(Work work, ViewSchedule schedule, Args a)
    {
        var (d, stay) = (schedule.Definition, Ungroup(schedule, a.Where("header_groups")));
        if (a.New("fields")) Columns.Write(work, schedule, a);
        if (a.New("show_headers")) d.ShowHeaders = a.Flag("show_headers");
        schedule.RefreshData();
        var all = Columns.Of(d);
        var visible = Visible(d);
        if (a.New("header_groups"))
        {
            var asked = a.List("header_groups").Select(g =>
            {
                var (first, last) = ((int)g.Number("first"), (int)g.Number("last"));
                var under = first <= last && last <= all.Count ? all.GetRange(first - 1, last - first + 1).Where(f => !f.IsHidden).Select(f => f.FieldId).ToList()
                    : throw new Refusal("bad_args", $"Columns: {all.Count}, the first is not later than the last", g.Where("last"));
                return (Title: g.Text("title"), Under: under, At: g.At);
            }).ToList();
            if (asked.Count > 0 && !d.ShowHeaders) throw new Refusal("bad_args", "Column headings are hidden (show_headers), header groups above them would not be visible", a.Where("header_groups"));
            GroupAll(schedule, asked, visible);
        }
        else
        {
            var still = stay.ToLookup(g => d.ShowHeaders && g.Under.All(id => visible.Any(f => f.FieldId == id)));
            foreach (var g in still[false]) work.Say($"Header group '{g.Title}' is removed: columns under it were removed or hidden");
            GroupAll(schedule, still[true].Select(g => (g.Title, g.Under, a.At)).ToList(), visible);
            if (a.Names("header_groups")) a.Yield("header_groups", Groups(work, schedule));
        }
    }

    /// <summary>
    /// The narrower first: a wider one goes over those already there. Of two over the same columns the later in the list is the upper one,
    /// and Revit takes the lower only after it, one row down.
    /// </summary>
    static void GroupAll(ViewSchedule schedule, List<(string Title, List<ScheduleFieldId> Under, string At)> groups, List<ScheduleField> visible)
    {
        var made = new List<List<ScheduleFieldId>>();
        foreach (var (g, _) in groups.Select((g, i) => (g, i)).OrderBy(x => x.g.Under.Count).ThenByDescending(x => x.i))
        {
            GroupOver(schedule, g.Title, g.Under, visible, made.Count(m => m.SequenceEqual(g.Under)), g.At);
            made.Add(g.Under);
        }
    }

    static void GroupOver(ViewSchedule schedule, string title, List<ScheduleFieldId> under, List<ScheduleField> visible, int down, string at)
    {
        var places = under.Select(id => visible.FindIndex(f => f.FieldId == id)).Order().ToList();
        if (places.Count < 2 || places[^1] - places[0] != places.Count - 1) throw new Refusal("bad_args", $"A header group '{title}' is placed over two or more adjacent visible columns", at);
        var body = schedule.GetTableData().GetSectionData(SectionType.Body);
        var (row, left, right) = (body.FirstRowNumber + down, body.FirstColumnNumber + places[0], body.FirstColumnNumber + places[^1]);
        if (!schedule.CanGroupHeaders(row, left, row, right)) throw new Refusal("bad_args", $"Revit does not place header '{title}' over these columns: it cannot cross another one", at);
        schedule.GroupHeaders(row, left, row, right, title);
        schedule.RefreshData();
    }

    static JsonArray ReadParts(ViewSchedule s)
    {
        var count = s.IsSplit() ? s.GetSegmentCount() : 0;
        return new JsonArray(Enumerable.Range(0, count).Select(i => (JsonNode)(i < count - 1 ? new JsonObject { ["height_mm"] = s.GetSegmentHeight(i).Mm() } : new JsonObject())).ToArray());
    }

    static void Split(Work work, ViewSchedule s, Args a)
    {
        var parts = a.List("parts");
        for (var i = s.IsSplit() ? s.GetSegmentCount() - 1 : 0; i > 0; i--) s.MergeSegments(i - 1, i);
        if (parts.Length == 0) return;
        var heights = parts.SkipLast(1).Where(p => p.Has("height_mm")).Select(p => p.Number("height_mm").Ft()).ToList();
        if (parts.Length < 2 || parts[^1].Has("height_mm") || heights.Count > 0 && heights.Count < parts.Length - 1)
            throw new Refusal("bad_args", "At least two parts; a height for all except the last, or for none", a.Where("parts"));
        // Seen on a sample: Split refuses a table filtered by the sheet, and a split one refuses the filter.
        if (s.Definition.IsFilteredBySheet) throw new Refusal("not_supported", "Revit does not let a program split a table filtered by sheet: either without parts or without filter_by_sheet", a.Where("parts"));
        try
        {
            if (heights.Count == 0) s.Split(parts.Length); else s.Split(heights);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { throw new Refusal("revit_refused", "Revit did not split the table this way: it is shorter or cannot be split", a.Where("parts")); }
    }

    static List<Element> KeyElements(ViewSchedule s) => new FilteredElementCollector(s.Document, s.Id).ToElements().OrderBy(e => e.Id.Value).ToList();
    static string KeyName(Element key) => key.get_Parameter(BuiltInParameter.REF_TABLE_ELEM_NAME)?.AsString() ?? "";

    /// <summary>The columns a key fills, by the parameter of each.</summary>
    static List<ScheduleField> Filled(ScheduleDefinition d) => Columns.Of(d).Where(f => f.FieldType == ScheduleFieldType.Instance && f.ParameterId != new ElementId(BuiltInParameter.REF_TABLE_ELEM_NAME)).ToList();
    static Parameter? Of(Element key, ScheduleField column) => key.Parameters.Cast<Parameter>().FirstOrDefault(p => p.Id == column.ParameterId);

    static string? Shown(Element key, Parameter p) => p.StorageType switch
    {
        StorageType.String => p.AsString() is { Length: > 0 } text ? text : null,
        StorageType.ElementId => key.Document.GetElement(p.AsElementId())?.Name,
        _ => p.HasValue ? p.AsValueString() : null,
    };

    static JsonArray ReadKeys(Work work, ViewSchedule s)
    {
        var columns = Filled(s.Definition);
        var all = Columns.Of(s.Definition);
        return new JsonArray(KeyElements(s).Select(key => (JsonNode)new JsonObject
        {
            ["key"] = KeyName(key),
            ["values"] = new JsonArray(columns.Select(c => (Name: Columns.Reference(work, all, c.FieldId), Value: Of(key, c))).Where(x => x.Value is not null)
                .Select(x => (JsonNode)new JsonObject { ["field"] = x.Name, ["value"] = Shown(key, x.Value!) }).ToArray()),
        }).ToArray());
    }

    static void WriteKeys(Work work, ViewSchedule s, Args a)
    {
        if (!s.Definition.IsKeySchedule) throw new Refusal("bad_args", "Only a key schedule has keys (lists: keys)", a.Where("keys"));
        var columns = Columns.Of(s.Definition);
        var removed = new HashSet<string>();
        foreach (var item in a.List("keys"))
        {
            var name = item.Text("key");
            var key = KeyElements(s).FirstOrDefault(k => Work.Same(KeyName(k), name));
            if (item.Flag("remove"))
            {
                if (key is not null) work.Doc.Delete(key.Id);
                removed.Add(name);
                continue;
            }
            if (key is null)
            {
                var before = KeyElements(s).Select(k => k.Id).ToHashSet();
                var body = s.GetTableData().GetSectionData(SectionType.Body);
                body.InsertRow(body.LastRowNumber + 1);
                work.Doc.Regenerate();
                key = KeyElements(s).FirstOrDefault(k => !before.Contains(k.Id)) ?? throw new Refusal("revit_refused", "Revit did not add the key row", item.At);
                work.Stage.Put(key);
                key.Set(BuiltInParameter.REF_TABLE_ELEM_NAME, name, item.Where("key"));
            }
            foreach (var v in item.List("values"))
            {
                var column = Columns.Find(work, columns, v);
                var p = Of(key, column) ?? throw new Refusal("bad_args", $"A key does not fill column '{v.Text("field")}'", v.Where("field"));
                Write(work, key, p, v);
            }
        }
        if (removed.Count > 0) a.Yield("keys", new JsonArray(a.Json["keys"]!.AsArray().Where(k => !removed.Contains(Args.KeyOf(k!, "key"))).Select(k => k!.DeepClone()).ToArray()));
        work.Doc.Regenerate();
    }

    static void Write(Work work, Element key, Parameter p, Args v)
    {
        var text = v.Json["value"]?.ToString() ?? "";
        if ((Shown(key, p) ?? "") == text) return;
        var taken = !p.IsReadOnly && p.StorageType switch
        {
            StorageType.String => p.Set(text),
            StorageType.ElementId => p.Set(text.Length == 0 ? ElementId.InvalidElementId
                : (work.ByUid(text) ?? work.Find(text, typeof(Material)) ?? work.Find(text, typeof(ElementType)) ?? work.Find(text, typeof(Level)))?.Id ?? throw new Refusal("not_found", $"There is no '{text}' in the model", v.Where("value"))),
            _ => text.Length > 0 && (p.SetValueString(text) || p.StorageType == StorageType.Integer && int.TryParse(text, out var whole) && p.Set(whole)),
        };
        if (!taken) throw new Refusal("bad_args", $"'{p.Definition.Name}' does not accept the value '{text}'", v.Where("value"));
    }

    /// <summary>A finished table row by row, exactly as Revit shows it: its headings are the first rows.</summary>
    public static JsonObject Table(Document doc, Args request)
    {
        var name = request.Text("schedule");
        var work = new Work(doc);
        if (work.Find(name, typeof(ViewSchedule)) is not ViewSchedule schedule)
            return work.Find(name, typeof(Autodesk.Revit.DB.Electrical.PanelScheduleView)) is Autodesk.Revit.DB.Electrical.PanelScheduleView panel ? PanelScheduleKind.Table(panel, request)
                : throw new Refusal("not_found", $"There is no schedule or panel schedule '{name}' in the model", request.Where("schedule"));
        var body = schedule.GetTableData().GetSectionData(SectionType.Body);
        int offset = request.Whole("offset", 0), limit = request.Whole("limit", 200);
        var rows = Enumerable.Range(body.FirstRowNumber, body.NumberOfRows).Skip(offset).Take(limit)
            .Select(r => (JsonNode)new JsonArray(Enumerable.Range(body.FirstColumnNumber, body.NumberOfColumns).Select(c => (JsonNode)schedule.GetCellText(SectionType.Body, r, c)).ToArray()));
        return new JsonObject { ["schedule"] = schedule.Name, ["title"] = TitleText(schedule), ["total"] = body.NumberOfRows, ["offset"] = offset, ["rows"] = new JsonArray(rows.ToArray()) };
    }
}
