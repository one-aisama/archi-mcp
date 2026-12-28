using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The columns of a schedule: which parameter each one shows and how.</summary>
static class Columns
{
    /// <summary>Where the value of a column comes from, as Revit sorts it.</summary>
    static readonly (string Key, ScheduleFieldType Value)[] Sources =
    [
        ("instance", ScheduleFieldType.Instance), ("type", ScheduleFieldType.ElementType), ("room", ScheduleFieldType.Room), ("from_room", ScheduleFieldType.FromRoom),
        ("to_room", ScheduleFieldType.ToRoom), ("space", ScheduleFieldType.Space), ("material", ScheduleFieldType.Material), ("material_quantity", ScheduleFieldType.MaterialQuantity),
        ("structural_material", ScheduleFieldType.StructuralMaterial), ("project", ScheduleFieldType.ProjectInfo), ("view", ScheduleFieldType.ViewBased), ("count", ScheduleFieldType.Count),
        ("host_count", ScheduleFieldType.HostCount), ("physical", ScheduleFieldType.PhysicalInstance), ("physical_type", ScheduleFieldType.PhysicalType), ("analytical", ScheduleFieldType.Analytical),
        ("link", ScheduleFieldType.RevitLinkInstance), ("link_type", ScheduleFieldType.RevitLinkType), ("sheet", ScheduleFieldType.Sheets), ("views", ScheduleFieldType.Views),
        ("revision", ScheduleFieldType.Revision), ("custom", ScheduleFieldType.CustomField), ("combined", ScheduleFieldType.CombinedParameter), ("percentage", ScheduleFieldType.Percentage),
        ("formula", ScheduleFieldType.Formula),
    ];

    static readonly (string, ScheduleFieldDisplayType)[] Totals =
    [
        ("none", ScheduleFieldDisplayType.Standard), ("sum", ScheduleFieldDisplayType.Totals), ("min", ScheduleFieldDisplayType.Min), ("max", ScheduleFieldDisplayType.Max), ("min_max", ScheduleFieldDisplayType.MinMax),
    ];

    static readonly (string, ScheduleHorizontalAlignment)[] Across = [("left", ScheduleHorizontalAlignment.Left), ("center", ScheduleHorizontalAlignment.Center), ("right", ScheduleHorizontalAlignment.Right)];
    static readonly (string, ScheduleVerticalAlignment)[] Along = [("top", ScheduleVerticalAlignment.Top), ("middle", ScheduleVerticalAlignment.Middle), ("bottom", ScheduleVerticalAlignment.Bottom)];

    public static Field Spec => new("fields", Kind.List, "Columns in order")
    {
        Item =
        [
            new("field", Kind.Text, "Parameter name, as in Revit; if several are the same, the built-in name (ALL_MODEL_MARK) or the parameter uid. For a combined column, its title") { AnyCase = true, Alike = SameParameter },
            new("from", Kind.Choice, "Whose value: instance: of the element itself, type: of the type, from_room/to_room/room: of a room, material: of a material… If not named, of the element itself. formula: calculated, programs do not create it") { Options = Sources.Keys(), Optional = true },
            new("heading", Kind.Text, "Column heading; null: empty") { Optional = true, None = true },
            new("hidden", Kind.Bool, "Do not show: the column is needed only for filtering or sorting") { Optional = true },
            new("total", Kind.Choice, "Column total") { Options = Totals.Keys(), Optional = true },
            Field.Mm("width_mm", "Column width on the sheet", 0.001) with { Optional = true },
            new("align", Kind.Choice, "Horizontal alignment") { Options = Across.Keys(), Optional = true },
            new("vertical_align", Kind.Choice, "Vertical") { Options = Along.Keys(), Optional = true },
            new("vertical_heading", Kind.Bool, "Heading rotated vertically") { Optional = true },
            new("format", Kind.Group, "Number format in the column; null: as in the project") { Item = Formats.Fields, Optional = true, None = true },
            new("style", Kind.Group, "Formatting of the whole column; null: none. Revit does not give programs conditional color or a picture in a cell; pictures are shown by a column with an image parameter") { Item = Styles, Optional = true, None = true },
            new("combine", Kind.List, "Combined column: which parameters and what goes between them")
            {
                Optional = true,
                Item =
                [
                    new("field", Kind.Text, "Parameter") { AnyCase = true, Alike = SameParameter }, new("prefix", Kind.Text, "Before the value") { Optional = true, None = true },
                    new("suffix", Kind.Text, "After the value") { Optional = true, None = true }, new("separator", Kind.Text, "Between it and the next") { Optional = true, None = true },
                ],
            },
        ],
    };

    static Field[] Styles =>
    [
        new("bold", Kind.Bool, "Bold") { Optional = true }, new("italic", Kind.Bool, "Italic") { Optional = true }, new("underline", Kind.Bool, "Underlined") { Optional = true },
        new("color", Kind.Text, "Text color #RRGGBB") { Optional = true, None = true, AnyCase = true }, new("background", Kind.Text, "Background color #RRGGBB") { Optional = true, None = true, AnyCase = true },
    ];

    /// <summary>A parameter called by its built-in name. Several of these names stand for one parameter, so the name is not asked back; a bare number is none.</summary>
    public static bool SameParameter(Work work, string asked, JsonNode got) =>
        Enum.TryParse<BuiltInParameter>(asked, out var b) && !long.TryParse(asked, out _) && Work.Same(LabelUtils.GetLabelFor(b), got.ToString());

    public static List<ScheduleField> Of(ScheduleDefinition d) => d.GetFieldOrder().Select(d.GetField).ToList();
    /// <summary>A column that Revit computes itself is not made from a parameter and has only its own name.</summary>
    public static string NameOf(Work work, ScheduleField f) => f.HasSchedulableField ? f.GetSchedulableField().GetName(work.Doc) : f.GetName();
    static string From(ScheduleField f) => Sources.Key(f.FieldType) ?? f.FieldType.ToString();

    /// <summary>A column in words the other parts of a schedule call it by: its name, or its number among the columns when several share the name.</summary>
    public static string Reference(Work work, List<ScheduleField> all, ScheduleFieldId id)
    {
        var at = all.FindIndex(f => f.FieldId == id);
        var name = NameOf(work, all[at]);
        return all.Count(f => Work.Same(NameOf(work, f), name)) == 1 ? name : $"#{at + 1}";
    }

    public static ScheduleField Find(Work work, List<ScheduleField> all, Args item, string field = "field")
    {
        var name = item.Text(field);
        if (name.StartsWith('#') && int.TryParse(name.AsSpan(1), out var n) && n >= 1 && n <= all.Count) return all[n - 1];
        var found = all.Where(f => Work.Same(NameOf(work, f), name) || f.HasSchedulableField && Called(work, f.GetSchedulableField(), name)).ToList();
        return found.Count == 1 ? found[0]
            : found.Count == 0 ? throw new Refusal("bad_args", $"There is no column '{name}' among the schedule columns", item.Where(field))
            : throw new Refusal("ambiguous", $"There are several '{name}' columns, give the number: {string.Join(", ", found.Select(f => $"#{all.IndexOf(f) + 1}"))}", item.Where(field));
    }

    /// <summary>By the built-in name of the parameter, its uid or the number of a shared one.</summary>
    static bool Called(Work work, SchedulableField f, string name)
    {
        var id = f.ParameterId;
        if (id.Value < 0) return Enum.TryParse<BuiltInParameter>(name, out var b) && (long)b == id.Value;
        return work.Doc.GetElement(id) is { } e && (e.UniqueId == name || e is SharedParameterElement s && Guid.TryParse(name, out var g) && s.GuidValue == g);
    }

    /// <summary>The name under which the same column is asked for again: the shortest that leads to it.</summary>
    static string Told(Work work, IList<SchedulableField> available, SchedulableField f)
    {
        var name = f.GetName(work.Doc);
        if (available.Count(a => a.FieldType == f.FieldType && a.GetName(work.Doc) == name) <= 1) return name;
        if (f.ParameterId.Value < 0) return ((BuiltInParameter)f.ParameterId.Value).ToString();
        return work.Doc.GetElement(f.ParameterId) is { } e ? e.UniqueId : name;
    }

    static SchedulableField Choose(Work work, IList<SchedulableField> available, Args column)
    {
        var (name, from) = (column.Text("field"), column.TextOr("from"));
        var found = available.Where(f => from is null || Sources.Key(f.FieldType) == from).Where(f => Work.Same(f.GetName(work.Doc), name) || Called(work, f, name)).ToList();
        if (from is null && found.Count > 1 && found.Where(f => f.FieldType == ScheduleFieldType.Instance).ToList() is { Count: > 0 } own) found = own;
        if (found.Count == 1) return found[0];
        if (found.Count == 0)
            throw new Refusal("not_found", $"There is no column '{name}'{(from is null ? "" : $" ({from})")}{Work.Like(available.Select(f => f.GetName(work.Doc)), name)}", column.Where("field"));
        throw new Refusal("ambiguous", $"Several columns are called '{name}', give from or the parameter name: {string.Join("; ", found.Select(f => $"{Sources.Key(f.FieldType)} {Told(work, available, f)}").Distinct())}", column.Where("field"));
    }

    public static JsonArray Read(Work work, ViewSchedule schedule)
    {
        var d = schedule.Definition;
        var available = d.GetSchedulableFields();
        var all = Of(d);
        return new JsonArray(all.Select(f =>
        {
            var o = new JsonObject
            {
                ["field"] = f.HasSchedulableField ? Told(work, available, f.GetSchedulableField()) : f.GetName(), ["from"] = From(f),
                ["heading"] = f.ColumnHeading.Length > 0 ? f.ColumnHeading : null, ["hidden"] = f.IsHidden, ["total"] = Totals.Key(f.DisplayType) ?? f.DisplayType.ToString(),
                ["width_mm"] = f.SheetColumnWidth.Mm(), ["align"] = Across.Key(f.HorizontalAlignment), ["vertical_align"] = Along.Key(f.VerticalAlignment),
                ["vertical_heading"] = f.HeadingOrientation == ScheduleHeadingOrientation.Vertical,
                ["format"] = Formats.Read(f.GetFormatOptions()), ["style"] = ReadStyle(f),
            };
            if (f.IsCombinedParameterField)
                o["combine"] = new JsonArray(f.GetCombinedParameters().Select(c => (JsonNode)new JsonObject
                {
                    ["field"] = ParameterName(work, available, c.ParamId), ["prefix"] = None(c.Prefix), ["suffix"] = None(c.Suffix), ["separator"] = None(c.Separator),
                }).ToArray());
            return (JsonNode)o;
        }).ToArray());
    }

    static string? None(string? text) => string.IsNullOrEmpty(text) ? null : text;
    static string ParameterName(Work work, IList<SchedulableField> available, ElementId id) =>
        available.FirstOrDefault(f => f.ParameterId == id) is { } f ? Told(work, available, f) : work.Doc.GetElement(id)?.UniqueId ?? ((BuiltInParameter)id.Value).ToString();

    /// <summary>A column that stays is not made again: it keeps what a person has given it and the command does not name.</summary>
    public static void Write(Work work, ViewSchedule schedule, Args a)
    {
        var d = schedule.Definition;
        var available = d.GetSchedulableFields();
        var before = Of(d);
        var order = new List<ScheduleFieldId>();
        foreach (var column in a.List("fields"))
        {
            var from = column.TextOr("from");
            var name = column.Text("field");
            ScheduleField? field;
            if (column.Has("combine")) field = before.FirstOrDefault(f => f.IsCombinedParameterField && Work.Same(f.GetName(), name) && !order.Contains(f.FieldId));
            else if (from is "formula" or "percentage" or "combined" || before.Any(f => !f.HasSchedulableField && Work.Same(f.GetName(), name)))
            {
                field = before.FirstOrDefault(f => !f.HasSchedulableField && Work.Same(f.GetName(), name) && !order.Contains(f.FieldId))
                    ?? throw new Refusal("not_supported", from == "combined" ? $"Combined column '{name}' needs its parts (combine)"
                        : $"Revit does not let programs create the calculated column '{name}' ({from}): a person adds it in the schedule properties, after that it is kept on changes", column.Where("from"));
            }
            else
            {
                var wanted = Choose(work, available, column);
                field = before.FirstOrDefault(f => f.HasSchedulableField && f.GetSchedulableField().Equals(wanted) && !order.Contains(f.FieldId));
                if (field is null)
                {
                    if (order.Any(i => d.GetField(i) is { HasSchedulableField: true } x && x.GetSchedulableField().Equals(wanted))) throw new Refusal("bad_args", $"Column '{name}' is named twice", column.Where("field"));
                    field = d.AddField(wanted);
                }
            }
            if (column.Has("combine"))
            {
                var parts = column.List("combine").Select(p => Part(work, d, available, p)).ToList();
                if (field is null)
                {
                    if (!d.IsValidCombinedParameters(parts)) throw new Refusal("bad_args", $"Revit does not combine these parameters", column.Where("combine"));
                    field = d.InsertCombinedParameterField(parts, name, d.GetFieldCount());
                }
                else if (!SameParts(field.GetCombinedParameters(), parts)) field.SetCombinedParameters(parts);
            }
            order.Add(field!.FieldId);
            Apply(work, field, column);
        }
        foreach (var extra in Of(d).Where(f => !order.Contains(f.FieldId)).ToList())
        {
            // Revit drops the condition or the grouping together with its column and says nothing.
            // A new schedule brings columns of its own, sorted by; nobody has asked for those.
            var (used, by) = a.ForNew ? ("", "") : !a.New("filters") && d.GetFilters().Any(x => x.FieldId == extra.FieldId) ? ("filtering", "filters")
                : !a.New("sorting") && d.GetSortGroupFields().Any(x => x.FieldId == extra.FieldId) ? ("sorting", "sorting") : ("", "");
            if (used.Length > 0) throw new Refusal("bad_args", $"Column '{NameOf(work, extra)}' is used for {used}. Keep it in fields with hidden: true, or give {by} without it in the same command", a.Where("fields"));
            d.RemoveField(extra.FieldId);
        }
        d.SetFieldOrder(order);
    }

    static TableCellCombinedParameterData Part(Work work, ScheduleDefinition d, IList<SchedulableField> available, Args p)
    {
        var data = TableCellCombinedParameterData.Create();
        data.ParamId = Choose(work, available, p).ParameterId;
        data.CategoryId = d.CategoryId;
        if (p.TextOr("prefix") is { } before) data.Prefix = before;
        if (p.TextOr("suffix") is { } after) data.Suffix = after;
        data.Separator = p.TextOr("separator") ?? "";
        return data;
    }

    static bool SameParts(IList<TableCellCombinedParameterData> a, IList<TableCellCombinedParameterData> b) =>
        a.Count == b.Count && a.Zip(b).All(x => x.First.ParamId == x.Second.ParamId && (x.First.Prefix ?? "") == (x.Second.Prefix ?? "") && (x.First.Suffix ?? "") == (x.Second.Suffix ?? "") && (x.First.Separator ?? "") == (x.Second.Separator ?? ""));

    static void Apply(Work work, ScheduleField field, Args column)
    {
        var name = NameOf(work, field);
        // As written, with the space a person may have put in front.
        var heading = column.Has("heading") ? column.Json["heading"]!.GetValue<string>() : "";
        if (column.Names("heading") && field.ColumnHeading != heading) field.ColumnHeading = heading;
        if (column.Has("hidden") && column.Flag("hidden") != field.IsHidden) field.IsHidden = column.Flag("hidden");
        if (column.Has("total") && Totals.Of(column.Text("total")) is var total && total != field.DisplayType)
        {
            if (total != ScheduleFieldDisplayType.Standard && !(total == ScheduleFieldDisplayType.Totals ? field.CanTotal() : field.CanDisplayMinMax()))
                throw new Refusal("bad_args", $"Such a total is not calculated for column '{name}'", column.Where("total"));
            field.DisplayType = total;
        }
        if (column.Has("width_mm") && Math.Abs(field.SheetColumnWidth.Mm() - column.Number("width_mm")) > 0.01) field.SheetColumnWidth = column.Number("width_mm").Ft();
        if (column.Has("align") && Across.Of(column.Text("align")) is var across && across != field.HorizontalAlignment) field.HorizontalAlignment = across;
        if (column.Has("vertical_align") && Along.Of(column.Text("vertical_align")) is var along && along != field.VerticalAlignment) field.VerticalAlignment = along;
        if (column.Has("vertical_heading")) field.HeadingOrientation = column.Flag("vertical_heading") ? ScheduleHeadingOrientation.Vertical : ScheduleHeadingOrientation.Horizontal;
        if (column.Names("format")) WriteFormat(field, column.Group("format"), name);
        if (column.Names("style")) WriteStyle(field, column.Group("style"));
    }

    static void WriteFormat(ScheduleField field, Args? a, string column)
    {
        var (now, spec) = (field.GetFormatOptions(), field.GetSpecTypeId());
        if (a is null)
        {
            if (!now.UseDefault) field.SetFormatOptions(new FormatOptions());
            return;
        }
        if (!UnitUtils.IsMeasurableSpec(spec)) throw new Refusal("bad_args", $"The values of column '{column}' have no units: a format cannot be set for them", a.At);
        field.SetFormatOptions(Formats.Of(field.Schedule.Document, now, spec, a));
    }

    static JsonNode? ReadStyle(ScheduleField f)
    {
        var style = f.GetStyle();
        var set = style.GetCellStyleOverrideOptions();
        var o = new JsonObject();
        if (set.Bold) o["bold"] = style.IsFontBold;
        if (set.Italics) o["italic"] = style.IsFontItalic;
        if (set.Underline) o["underline"] = style.IsFontUnderline;
        if (set.FontColor) o["color"] = Hex(style.TextColor);
        if (set.BackgroundColor) o["background"] = Hex(style.BackgroundColor);
        return o.Count > 0 ? o : null;
    }

    static string? Hex(Color c) => c.IsValid ? $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}" : null;

    static Color? Colour(Args a, string field)
    {
        if (a.TextOr(field) is not { } text) return null;
        try
        {
            var bytes = Convert.FromHexString(text.TrimStart('#'));
            if (bytes.Length == 3) return new Color(bytes[0], bytes[1], bytes[2]);
        }
        catch (FormatException) { }
        throw new Refusal("bad_args", $"A color is written as #RRGGBB, not '{text}'", a.Where(field));
    }

    static void WriteStyle(ScheduleField field, Args? a)
    {
        var style = field.GetStyle();
        var set = style.GetCellStyleOverrideOptions();
        var (color, background) = a is null ? (null, null) : (Colour(a, "color"), Colour(a, "background"));
        set.Bold = a?.Has("bold") == true;
        set.Italics = a?.Has("italic") == true;
        set.Underline = a?.Has("underline") == true;
        set.FontColor = color is not null;
        set.BackgroundColor = background is not null;
        if (set.Bold) style.IsFontBold = a!.Flag("bold");
        if (set.Italics) style.IsFontItalic = a!.Flag("italic");
        if (set.Underline) style.IsFontUnderline = a!.Flag("underline");
        if (color is not null) style.TextColor = color;
        if (background is not null) style.BackgroundColor = background;
        style.SetCellStyleOverrideOptions(set);
        field.SetStyle(style);
    }
}
