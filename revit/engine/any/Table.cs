using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Tables in CSV and XLSX files: rows of cells, numbers kept as numbers.</summary>
static class TableFile
{
    static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly XNamespace Links = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace Package = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static bool IsXlsx(string path) => path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);

    /// <summary>A cell is a string or a double. CSV takes the separator and the decimal sign Excel of this computer expects.</summary>
    public static void Write(string path, IEnumerable<IReadOnlyList<object>> rows)
    {
        if (!IsXlsx(path))
        {
            var separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
            string Quoted(object cell)
            {
                var text = Convert.ToString(cell, CultureInfo.CurrentCulture) ?? "";
                return text.Contains(separator) || text.IndexOfAny(['"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
            }
            File.WriteAllLines(path, rows.Select(r => string.Join(separator, r.Select(Quoted))), new UTF8Encoding(true));
            return;
        }
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Part(string name, XElement root)
        {
            using var to = zip.CreateEntry(name).Open();
            new XDocument(root).Save(to);
        }
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        XElement Kind(string part, string type) => new(types + "Override", new XAttribute("PartName", part), new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.spreadsheetml.{type}+xml"));
        XElement Link(string type, string target) => new(Package + "Relationships", new XElement(Package + "Relationship", new XAttribute("Id", "rId1"), new XAttribute("Type", $"{Links.NamespaceName}/{type}"), new XAttribute("Target", target)));
        Part("[Content_Types].xml", new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Kind("/xl/workbook.xml", "sheet.main"), Kind("/xl/worksheets/sheet1.xml", "worksheet")));
        Part("_rels/.rels", Link("officeDocument", "xl/workbook.xml"));
        Part("xl/workbook.xml", new XElement(Main + "workbook", new XElement(Main + "sheets", new XElement(Main + "sheet", new XAttribute("name", "Sheet1"), new XAttribute("sheetId", 1), new XAttribute(Links + "id", "rId1")))));
        Part("xl/_rels/workbook.xml.rels", Link("worksheet", "worksheets/sheet1.xml"));
        Part("xl/worksheets/sheet1.xml", new XElement(Main + "worksheet", new XElement(Main + "sheetData", rows.Select((row, r) => new XElement(Main + "row", new XAttribute("r", r + 1), row.Select((cell, c) =>
        {
            var at = new XAttribute("r", Column(c) + (r + 1));
            return cell is double number ? new XElement(Main + "c", at, new XElement(Main + "v", number.ToString("R", CultureInfo.InvariantCulture)))
                : new XElement(Main + "c", at, new XAttribute("t", "inlineStr"), new XElement(Main + "is", new XElement(Main + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), cell)));
        }))))));
    }

    static string Column(int index) => (index < 26 ? "" : Column(index / 26 - 1)) + (char)('A' + index % 26);

    /// <summary>All cells as text; of a workbook, the first sheet.</summary>
    public static List<List<string>> Read(string path) => IsXlsx(path) ? Sheet1(path) : Separated(File.ReadAllText(path));

    static List<List<string>> Sheet1(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        XElement? Part(string name)
        {
            if (zip.GetEntry(name) is not { } entry) return null;
            using var from = entry.Open();
            return XDocument.Load(from, LoadOptions.PreserveWhitespace).Root;
        }
        var first = Part("xl/workbook.xml")?.Descendants(Main + "sheet").FirstOrDefault()?.Attribute(Links + "id")?.Value;
        var target = Part("xl/_rels/workbook.xml.rels")?.Elements(Package + "Relationship").FirstOrDefault(x => x.Attribute("Id")?.Value == first)?.Attribute("Target")?.Value;
        var sheet = target is null ? null : Part(target.StartsWith('/') ? target[1..] : "xl/" + target);
        if (sheet is null) throw new InvalidDataException("no sheet");
        // Phonetic guides are not part of the text.
        static string Text(XElement x) => string.Concat(x.Descendants(Main + "t").Where(t => t.Parent!.Name != Main + "rPh").Select(t => t.Value));
        var shared = Part("xl/sharedStrings.xml")?.Elements(Main + "si").Select(Text).ToList() ?? [];
        var rows = new List<List<string>>();
        foreach (var row in sheet.Descendants(Main + "row"))
        {
            var cells = new List<string>();
            foreach (var cell in row.Elements(Main + "c"))
            {
                var column = (cell.Attribute("r")?.Value ?? "").TakeWhile(char.IsAsciiLetterUpper).Aggregate(0, (n, c) => n * 26 + c - 'A' + 1) - 1;
                while (cells.Count < column) cells.Add("");
                var value = cell.Element(Main + "v")?.Value ?? "";
                cells.Add(cell.Attribute("t")?.Value switch { "s" => shared[int.Parse(value)], "inlineStr" => Text(cell), _ => value });
            }
            rows.Add(cells);
        }
        return rows;
    }

    static List<List<string>> Separated(string text)
    {
        // The header begins with ID: what follows it is the separator, whatever computer wrote the file.
        var first = text.TrimStart('﻿', '"');
        var separator = first.Length > 2 && first.StartsWith("ID", StringComparison.Ordinal) ? first[2..].TrimStart('"').FirstOrDefault(';') : ';';
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        void Cell() { row.Add(cell.ToString()); cell.Clear(); }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == separator) Cell();
            else if (c == '\n') { Cell(); rows.Add(row); row = []; }
            else if (c != '\r' && c != '﻿') cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { Cell(); rows.Add(row); }
        return rows;
    }

    /// <summary>One value of a parameter as it stands in a table of elements.</summary>
    public static object Cell(Parameter p) => Measure.Read(p) switch
    {
        { Is: double number } => Wire.Tidy(number),
        { Is: int number } => (double)number,
        { Is: bool yes } => yes ? "yes" : "no",
        { Is: string words } => words,
        var other => other.Shown ?? "",
    };

    public static bool SameCell(object now, string asked) => now is double number
        ? Number(asked) is { } other && Math.Abs(number - other) <= 1e-6 * Math.Max(1, Math.Abs(number))
        : Sheet.Plain((string)now) == Sheet.Plain(asked);

    public static double? Number(string text) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
}

sealed class ExportTable : ExportCommand
{
    public override string Name => "export.table";
    public override string Group => "schedules";
    public override string Title => "Schedule as a CSV or XLSX file";
    public override string Synonyms => "table to excel, export to Excel, excel, spreadsheet, export schedule, export list, table for estimator, export to excel";
    public override Field[] Fields =>
    [
        Field.Ref<ViewSchedule>("schedule", "Schedule", v => v is ViewSchedule { IsTemplate: false }), PathField,
        new("by_element", Kind.Bool, "Not the table as on screen but a row per element with its ID and instance parameters from the columns: such a file is edited and returned with import.table") { Optional = true },
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a) =>
        [(Free(a, TableFile.IsXlsx(a.Text("path")) ? ".xlsx" : ".csv")[0], [work.Get<ViewSchedule>(a, "schedule").Id])];

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name)
    {
        var schedule = (ViewSchedule)work.Doc.GetElement(views[0]);
        var path = Path.Combine(folder, name + Path.GetExtension(a.Text("path")));
        TableFile.Write(path, a.Flag("by_element") ? ByElement(work, schedule, a) : Shown(schedule));
    }

    static IEnumerable<IReadOnlyList<object>> Shown(ViewSchedule schedule)
    {
        var body = schedule.GetTableData().GetSectionData(SectionType.Body);
        var rows = Enumerable.Range(body.FirstRowNumber, body.NumberOfRows)
            .Select(r => (IReadOnlyList<object>)Enumerable.Range(body.FirstColumnNumber, body.NumberOfColumns).Select(c => (object)schedule.GetCellText(SectionType.Body, r, c)).ToList());
        return ScheduleKind.TitleText(schedule) is { } title ? rows.Prepend([title]) : rows;
    }

    static List<IReadOnlyList<object>> ByElement(Work work, ViewSchedule schedule, Args a)
    {
        var doc = work.Doc;
        var elements = new FilteredElementCollector(doc, schedule.Id).ToElements().OrderBy(e => e.Id.Value).ToList();
        var columns = new List<(string Header, Func<Element, Parameter?> Of)>();
        foreach (var field in Columns.Of(schedule.Definition).Where(f => !f.IsHidden && f.FieldType == ScheduleFieldType.Instance && f.HasSchedulableField))
        {
            var id = field.ParameterId;
            Parameter? Of(Element e) => id.Value < 0 ? e.get_Parameter((BuiltInParameter)id.Value) : doc.GetElement(id) is ParameterElement own ? e.get_Parameter(own.GetDefinition()) : null;
            var sample = elements.Select(e => (Element: e, Parameter: Of(e))).FirstOrDefault(x => x.Parameter is not null);
            if (sample.Parameter is not { } p) continue;
            // By its name the column has to lead back to this very parameter; otherwise the built-in name does.
            var name = id.Value >= 0 || Measure.Find(sample.Element, p.Definition.Name) is [var only] && only.Id == id ? p.Definition.Name : ((BuiltInParameter)id.Value).ToString();
            var unit = Measure.Read(p).Unit;
            columns.Add((string.IsNullOrEmpty(unit) ? name : $"{name} [{unit}]", Of));
        }
        if (columns.Count == 0) throw new Refusal("not_supported", $"'{schedule.Name}' has no visible columns with parameters of the elements themselves", a.Where("by_element"));
        var rows = new List<IReadOnlyList<object>> { columns.Select(c => (object)c.Header).Prepend("ID").ToList() };
        rows.AddRange(elements.Select(e => (IReadOnlyList<object>)columns.Select(c => c.Of(e) is { } p ? TableFile.Cell(p) : "").Prepend(e.UniqueId).ToList()));
        return rows;
    }

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file) =>
        !TableFile.IsXlsx(a.Text("path")) || Starts(file, "PK") ? null : "this is not an XLSX";
}

/// <summary>Values edited in a file of export.table come back into the parameters. Only the cells that differ from the model are written.</summary>
sealed class ImportTable : SetParameters
{
    public override string Name => "import.table";
    public override string Group => "schedules";
    public override string Title => "Values from a CSV or XLSX file back into parameters";
    public override string Synonyms => "load from excel, take values from table, from excel, return data from excel, update parameters from table";
    public override Field[] Fields =>
    [
        new("path", Kind.Text, "A file from export.table with by_element: the first row is ID and parameter names, then one row per element"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var at = edit.Args.Where("path");
        var path = edit.Args.Text("path");
        List<List<string>> rows;
        try { rows = TableFile.Read(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or FormatException or ArgumentException)
        {
            throw new Refusal("not_found", $"The file cannot be read: {e.Message}", at);
        }
        if (rows.Count < 2 || rows[0].Count < 2 || rows[0][0].Trim() != "ID")
            throw new Refusal("bad_args", "The first row needs ID and parameter names, the rows below are elements: export.table with by_element makes such a file", at);
        var columns = rows[0].Skip(1).Select(header =>
        {
            var open = header.LastIndexOf(" [", StringComparison.Ordinal);
            return open > 0 && header.EndsWith(']') ? (Name: header[..open], Unit: header[(open + 2)..^1]) : (Name: header, Unit: null);
        }).ToList();
        var item = Values.Item;
        var changes = new List<Change>();
        for (var r = 1; r < rows.Count; r++)
        {
            if (rows[r].All(string.IsNullOrWhiteSpace)) continue;
            var row = $"{at}, row {r + 1}";
            var element = edit.Work.Find(rows[r][0].Trim(), typeof(Element), at: row) ?? throw new Refusal("not_found", $"Element '{rows[r][0]}' is not in the model", row);
            var mine = new List<Change>();
            for (var c = 0; c < columns.Count && c + 1 < rows[r].Count; c++)
            {
                var (name, unit, text) = (columns[c].Name, columns[c].Unit, rows[r][c + 1]);
                var found = Measure.Find(element, name);
                if (found.Count == 0 ? text.Length == 0 : found.Count == 1 && TableFile.SameCell(TableFile.Cell(found[0]), text)) continue;
                var value = new JsonObject { ["param"] = name };
                if (found.Count != 1) value["text"] = text; // refused below with the reason
                else if (found[0].StorageType == StorageType.String) value["text"] = text;
                else if (text.Trim().Length == 0) value["clear"] = true;
                else if (found[0].StorageType == StorageType.ElementId) value["ref"] = text;
                else if (Measure.IsYesNo(found[0]) && text.Trim().ToLowerInvariant() is var word && word is "yes" or "no" or "1" or "0") value["yes"] = word is "yes" or "1";
                else if (TableFile.Number(text) is { } number) { value["number"] = number; if (unit is not null) value["unit"] = unit; }
                else throw new Refusal("bad_args", $"'{name}': '{text}' is not a value the parameter accepts", row);
                mine.Add(Read(edit.Work, element, Args.Check(value, item, row)));
            }
            if (mine.Count == 0) continue;
            if (!edit.Outcome.Own.Contains(element.Id)) Guard(edit.Work, element, edit.Args, row);
            edit.Outcome.Own.Add(element.Id);
            changes.AddRange(mine);
        }
        Set(edit, changes);
    }
}
