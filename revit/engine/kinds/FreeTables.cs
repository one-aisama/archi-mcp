using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A table of plain texts. Revit has none, but the heading of a schedule holds any cells, and the schedule under it lists sheets whose number is
/// two different texts at once: it never gets a row. So the table goes onto sheets and is printed as every schedule is.
/// </summary>
sealed class FreeTableKind : ElementKind
{
    static readonly string[] Never = ["1", "2"];
    static readonly (string, HorizontalAlignmentStyle)[] Sides = [("l", HorizontalAlignmentStyle.Left), ("c", HorizontalAlignmentStyle.Center), ("r", HorizontalAlignmentStyle.Right)];
    const string Mixed = "not the same in all cells";
    const char Covered = '_';
    /// <summary>This turns a text to be read from below.</summary>
    const int Turned = 90;

    public override string Name => "free_table";
    public override string Group => "schedules";
    public override string Title => "free table: any texts in cells, merged cells; it is placed on a sheet like a schedule (sheet_table.create)";
    public override string Synonyms => "text table, manual table, custom table, table on a sheet, merge cells, project summary data, "
        + "load table, list of referenced documents, merged cells";
    public override Type UniqueByName => typeof(ViewSchedule);
    public override bool Is(Element e) => e is ViewSchedule { IsTemplate: false } s && s.Definition is { ShowTitle: true, ShowHeaders: false } d && d.GetFilterCount() == 2
        && d.GetFilters().Where(f => f.FilterType == ScheduleFilterType.Equal && f.IsStringValue).ToList() is { Count: 2 } f
        && f[0].FieldId == f[1].FieldId && f[0].GetStringValue() != f[1].GetStringValue();

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name in the project. It is visible on a sheet only if it is also in a cell"),
        new("columns", Kind.List, "Columns from left to right") { Item = [Field.Mm("width_mm", "Width on the sheet", 1, 2000)] },
        new("rows", Kind.List, "Rows from top to bottom")
        {
            Item =
            [
                new("cells", Kind.Texts, "Cell texts of the row, one for each column; an empty cell is \"\""),
                Field.Mm("height_mm", "Height on the sheet", 1, 1000) with { Optional = true, Otherwise = 8 },
                new("align", Kind.Text, "Where the text is aligned: l for left, c for center, r for right; one letter per column, the last one applies to the end of the row. _ means the cell is covered by a merged one")
                    { Optional = true, Otherwise = "c", Alike = (_, asked, got) => asked.Length > 0 && got.ToString() is var its && its.Zip(asked.PadRight(its.Length, asked[^1])).All(p => p.First == Covered || p.First == p.Second) },
                new("bold", Kind.Bool, "Bold") { Optional = true, Otherwise = false }, new("turned", Kind.Bool, "Text bottom to top") { Optional = true, Otherwise = false },
            ],
        },
        new("merged", Kind.List, "Merged cells. The text is in the top left one, the others have it empty")
        {
            Optional = true, AnyOrder = true,
            Item = [Field.Numbers("from", 2, "Top left: [row, column], from 1"), Field.Numbers("to", 2, "Bottom right: [row, column]")],
        },
        Field.Ref<TextNoteType>("text_type", "Text type: font and letter height") with { Optional = true },
    ];

    /// <summary>Cells from the first row and column to the last ones, counted from zero.</summary>
    readonly record struct Area(int Top, int Left, int Bottom, int Right)
    {
        public bool Has(int row, int column) => row >= Top && row <= Bottom && column >= Left && column <= Right;
        /// <summary>The cell is there, but another one covers it.</summary>
        public bool Covers(int row, int column) => Has(row, column) && (row, column) != (Top, Left);
        public bool Meets(Area other) => Top <= other.Bottom && other.Top <= Bottom && Left <= other.Right && other.Left <= Right;
    }

    static TableSectionData Head(ViewSchedule s) => s.GetTableData().GetSectionData(SectionType.Header);

    static List<Area> Merged(TableSectionData head)
    {
        var all = new HashSet<Area>();
        for (int r = head.FirstRowNumber; r <= head.LastRowNumber; r++)
            for (int c = head.FirstColumnNumber; c <= head.LastColumnNumber; c++)
                if (head.GetMergedCell(r, c) is { } m && (m.Top != m.Bottom || m.Left != m.Right))
                    all.Add(new(m.Top - head.FirstRowNumber, m.Left - head.FirstColumnNumber, m.Bottom - head.FirstRowNumber, m.Right - head.FirstColumnNumber));
        return [.. all.OrderBy(m => m.Top).ThenBy(m => m.Left)];
    }

    public override Element Create(Work work, Args a)
    {
        var schedule = ViewSchedule.CreateSheetList(work.Doc);
        // A default template would bring its own columns and headings.
        schedule.ViewTemplateId = ElementId.InvalidElementId;
        work.Stage.Put(schedule);
        var d = schedule.Definition;
        var number = d.GetSchedulableFields().FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.SHEET_NUMBER))
            ?? throw new Refusal("revit_refused", "Revit gave no base for the table: the sheet list has no sheet number column", a.At);
        var field = d.AddField(number);
        foreach (var text in Never) d.AddFilter(new(field.FieldId, ScheduleFilterType.Equal, text));
        (d.ShowTitle, d.ShowHeaders, d.ShowGridLines) = (true, false, true);
        // What is a heading for Revit is the whole table here.
        schedule.TitleTextTypeId = schedule.BodyTextTypeId;
        Change(work, schedule, a);
        return schedule;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var schedule = (ViewSchedule)e;
        Rename(schedule, a);
        if (a.New("text_type"))
        {
            var type = work.Get<TextNoteType>(a, "text_type");
            schedule.TitleTextTypeId = schedule.IsValidTextTypeId(type.Id) ? type.Id : throw new Refusal("bad_args", $"Text type '{type.Name}' does not suit a table", a.Where("text_type"));
        }
        if (a.AnyNew("columns", "rows", "merged")) Fill(schedule, a);
        return true;
    }

    static List<Area> Areas(Args a, int rows, int columns)
    {
        var all = new List<Area>();
        foreach (var m in a.List("merged"))
        {
            var (from, to) = (m.Numbers("from"), m.Numbers("to"));
            if (from.Concat(to).Any(n => n % 1 != 0) || from[0] < 1 || from[1] < 1 || to[0] > rows || to[1] > columns || to[0] < from[0] || to[1] < from[1])
                throw new Refusal("bad_args", $"There are no such cells: rows in the table: {rows}, columns: {columns}, counted from 1; from is the top left, to is the bottom right", m.At);
            var area = new Area((int)from[0] - 1, (int)from[1] - 1, (int)to[0] - 1, (int)to[1] - 1);
            if ((area.Top, area.Left) == (area.Bottom, area.Right)) throw new Refusal("bad_args", "A single cell has nothing to merge with", m.At);
            if (all.Any(area.Meets)) throw new Refusal("bad_args", "These cells are already merged with others", m.At);
            all.Add(area);
        }
        return all;
    }

    static void Fill(ViewSchedule schedule, Args a)
    {
        var (columns, rows) = (a.List("columns"), a.List("rows"));
        var merged = Areas(a, rows.Length, columns.Length);
        foreach (var (row, r) in rows.Select((x, i) => (x, i)))
        {
            var texts = row.Texts("cells");
            if (texts.Length != columns.Length) throw new Refusal("bad_args", $"Columns: {columns.Length}, but texts in the row: {texts.Length}. An empty cell is \"\"", row.Where("cells"));
            if (Enumerable.Range(0, texts.Length).FirstOrDefault(c => texts[c].Length > 0 && merged.Any(m => m.Covers(r, c)), -1) is var hidden and >= 0)
                throw new Refusal("bad_args", $"Text '{texts[hidden]}' is covered by a merged cell: it must be in the top left cell of the merge", row.Where("cells"));
            if (row.TextOr("align") is { } align && (align.Length > columns.Length || align.Where((c, i) => Sides.Keys().All(k => k != c.ToString()) && !(c == Covered && merged.Any(m => m.Covers(r, i)))).Any()))
                throw new Refusal("bad_args", $"Only the letters l, c, r, no more than {columns.Length}: one per column", row.Where("align"));
            if (Enumerable.Range(0, columns.Length).All(c => merged.Any(m => m.Covers(r, c))))
                throw new Refusal("bad_args", "The whole row is covered by merged cells: remove it and make the row above taller", row.At);
        }

        var head = Head(schedule);
        if (head.NumberOfRows != rows.Length || head.NumberOfColumns != columns.Length || !Merged(head).ToHashSet().SetEquals(merged))
        {
            // Taken down to one cell and built up again, it keeps nothing of what was merged before.
            while (head.NumberOfRows > 1) head.RemoveRow(head.LastRowNumber);
            while (head.NumberOfColumns > 1) head.RemoveColumn(head.LastColumnNumber);
            while (head.NumberOfColumns < columns.Length) head.InsertColumn(head.LastColumnNumber + 1);
            while (head.NumberOfRows < rows.Length) head.InsertRow(head.LastRowNumber + 1);
            var (top, left) = (head.FirstRowNumber, head.FirstColumnNumber);
            foreach (var m in merged) head.MergeCells(new TableMergedCell(top + m.Top, left + m.Left, top + m.Bottom, left + m.Right));
        }
        foreach (var (row, r) in rows.Select((x, i) => (x, head.FirstRowNumber + i)))
        {
            var (texts, align) = (row.Texts("cells"), (row.TextOr("align") ?? "c").PadRight(columns.Length, (row.TextOr("align") ?? "c")[^1]));
            for (int i = 0; i < columns.Length; i++)
            {
                var c = head.FirstColumnNumber + i;
                if (merged.Any(m => m.Covers(r - head.FirstRowNumber, i))) continue;
                if (head.GetCellText(r, c) != texts[i]) head.SetCellText(r, c, texts[i]);
                var wanted = (Sides.Of(align[i].ToString()), row.Flag("bold"), row.Flag("turned") ? Turned : 0);
                using var style = head.GetTableCellStyle(r, c);
                if ((style.FontHorizontalAlignment, style.IsFontBold, style.TextOrientation) == wanted && style.FontVerticalAlignment == VerticalAlignmentStyle.Middle) continue;
                using var own = style.GetCellStyleOverrideOptions();
                own.HorizontalAlignment = own.VerticalAlignment = own.Bold = own.TextOrientation = true;
                style.SetCellStyleOverrideOptions(own);
                (style.FontHorizontalAlignment, style.IsFontBold, style.TextOrientation) = wanted;
                style.FontVerticalAlignment = VerticalAlignmentStyle.Middle;
                head.SetCellStyle(r, c, style);
            }
        }
        foreach (var (column, i) in columns.Select((x, i) => (x, i))) Size(head.GetColumnWidth, head.SetColumnWidth, head.FirstColumnNumber + i, column.Number("width_mm"));
        foreach (var (row, i) in rows.Select((x, i) => (x, i))) Size(head.GetRowHeight, head.SetRowHeight, head.FirstRowNumber + i, row.Number("height_mm"));
    }

    static void Size(Func<int, double> now, Action<int, double> set, int at, double wanted)
    {
        if (Math.Abs(now(at).Mm() - wanted) > 0.01) set(at, wanted.Ft());
    }

    public override JsonObject Read(Work work, Element e)
    {
        var schedule = (ViewSchedule)e;
        var head = Head(schedule);
        var merged = Merged(head);
        var columns = Enumerable.Range(0, head.NumberOfColumns).ToArray();
        JsonObject Row(int r)
        {
            // A cell under another one has nothing of its own to show: Revit does not keep how its text would look.
            bool Hidden(int c) => merged.Any(m => m.Covers(r, c));
            var styles = columns.Select(c =>
            {
                using var s = head.GetTableCellStyle(head.FirstRowNumber + r, head.FirstColumnNumber + c);
                return (Side: s.FontHorizontalAlignment, Bold: s.IsFontBold, Up: s.TextOrientation != 0, Hidden: Hidden(c));
            }).ToList();
            JsonNode Of(Func<(HorizontalAlignmentStyle, bool Bold, bool Up, bool), bool> has) =>
                styles.Where(s => !s.Hidden).Select(has).Distinct().ToList() is var all && all.Count > 1 ? Mixed : all.FirstOrDefault();
            return new()
            {
                ["cells"] = new JsonArray(columns.Select(c => (JsonNode)(Hidden(c) ? "" : head.GetCellText(head.FirstRowNumber + r, head.FirstColumnNumber + c))).ToArray()),
                ["height_mm"] = Math.Round(head.GetRowHeight(head.FirstRowNumber + r).Mm(), 3),
                ["align"] = string.Concat(styles.Select(s => s.Hidden ? Covered.ToString() : Sides.Key(s.Side) ?? "?")), ["bold"] = Of(s => s.Bold), ["turned"] = Of(s => s.Up),
            };
        }
        return new()
        {
            ["name"] = e.Name,
            ["columns"] = new JsonArray(columns.Select(c => (JsonNode)new JsonObject { ["width_mm"] = Math.Round(head.GetColumnWidth(head.FirstColumnNumber + c).Mm(), 3) }).ToArray()),
            ["rows"] = new JsonArray(Enumerable.Range(0, head.NumberOfRows).Select(r => (JsonNode)Row(r)).ToArray()),
            ["merged"] = new JsonArray(merged.Select(m => (JsonNode)new JsonObject { ["from"] = new JsonArray(m.Top + 1, m.Left + 1), ["to"] = new JsonArray(m.Bottom + 1, m.Right + 1) }).ToArray()),
            ["text_type"] = work.Doc.GetElement(schedule.TitleTextTypeId)?.UniqueId,
        };
    }

    public override void Prove(Work work, Element e, Args a, Sheet sheet)
    {
        var schedule = (ViewSchedule)e;
        if (schedule.GetTableData().GetSectionData(SectionType.Body) is { } body
            && Enumerable.Range(body.FirstRowNumber, body.NumberOfRows).Any(r => body.GetCellText(r, body.FirstColumnNumber).Length > 0))
            throw new Refusal("revit_refused", "Rows of the sheet list appeared under the table. Everything is rolled back, the model is as before", a.At);
        var tight = Tight(schedule);
        if (tight.Count > 0) work.Say($"The text seems not to fit in the cells: {string.Join(", ", tight.Take(5))}{(tight.Count > 5 ? $" and {tight.Count - 5} more" : "")}. Look at the table on the sheet");
    }

    /// <summary>What Revit leaves free around a text in its cell, both sides together.</summary>
    public const double Edges = 0.8;

    /// <summary>The texts that do not go into their cells: Revit cuts them off without a word.</summary>
    static List<string> Tight(ViewSchedule schedule)
    {
        var (head, merged, letters) = (Head(schedule), Merged(Head(schedule)), new Letters(schedule.Document.GetElement(schedule.TitleTextTypeId)));
        var tight = new List<string>();
        for (int r = 0; r < head.NumberOfRows; r++)
            for (int c = 0; c < head.NumberOfColumns; c++)
            {
                var text = head.GetCellText(head.FirstRowNumber + r, head.FirstColumnNumber + c);
                if (text.Length == 0 || merged.Any(m => m.Covers(r, c))) continue;
                var area = merged.FirstOrDefault(m => m.Has(r, c), new(r, c, r, c));
                var width = Enumerable.Range(area.Left, area.Right - area.Left + 1).Sum(i => head.GetColumnWidth(head.FirstColumnNumber + i).Mm());
                var height = Enumerable.Range(area.Top, area.Bottom - area.Top + 1).Sum(i => head.GetRowHeight(head.FirstRowNumber + i).Mm());
                using var style = head.GetTableCellStyle(head.FirstRowNumber + r, head.FirstColumnNumber + c);
                if (style.TextOrientation != 0) (width, height) = (height, width);
                bool Fits(string part) => letters.Takes(part, style.IsFontBold).Wide + Edges <= width;
                var (lines, line) = (1, "");
                foreach (var word in text.Split(' '))
                    if (line.Length > 0 && !Fits(line + " " + word)) (lines, line) = (lines + 1, word);
                    else line = line.Length > 0 ? line + " " + word : word;
                // A single line is shown in any row, however low.
                if (lines > 1 && lines * letters.Takes(text).High + Edges > height || !text.Split(' ').All(Fits)) tight.Add($"'{text}'");
            }
        return tight;
    }
}
