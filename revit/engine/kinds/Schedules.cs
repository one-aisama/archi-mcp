using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed partial class ScheduleKind : ElementKind
{
    /// <summary>Revit takes no more conditions and no more levels of sorting in one table.</summary>
    const int MostFilters = 8, MostSorting = 4;

    static readonly (string, BuiltInCategory)[] Short =
    [
        ("walls", BuiltInCategory.OST_Walls), ("doors", BuiltInCategory.OST_Doors), ("windows", BuiltInCategory.OST_Windows), ("rooms", BuiltInCategory.OST_Rooms),
        ("floors", BuiltInCategory.OST_Floors), ("roofs", BuiltInCategory.OST_Roofs), ("ceilings", BuiltInCategory.OST_Ceilings), ("columns", BuiltInCategory.OST_Columns),
        ("structural_columns", BuiltInCategory.OST_StructuralColumns), ("structural_framing", BuiltInCategory.OST_StructuralFraming), ("sheets", BuiltInCategory.OST_Sheets),
    ];
    const string Multi = "multi";

    /// <summary>What a schedule lists. A revision schedule lives only inside a title block family and is not made here.</summary>
    static readonly string[] Sorts = ["elements", "materials", "keys", "sheets", "views", "notes", "keynotes"];
    static readonly (string, BuiltInCategory)[] OwnCategory = [("sheets", BuiltInCategory.OST_Sheets), ("views", BuiltInCategory.OST_Views), ("keynotes", BuiltInCategory.OST_KeynoteTags), ("notes", BuiltInCategory.OST_GenericAnnotation)];

    static readonly (string, ScheduleFilterType)[] Rules =
    [
        ("equals", ScheduleFilterType.Equal), ("not_equals", ScheduleFilterType.NotEqual), ("greater", ScheduleFilterType.GreaterThan),
        ("greater_or_equal", ScheduleFilterType.GreaterThanOrEqual), ("less", ScheduleFilterType.LessThan), ("less_or_equal", ScheduleFilterType.LessThanOrEqual),
        ("contains", ScheduleFilterType.Contains), ("not_contains", ScheduleFilterType.NotContains), ("begins_with", ScheduleFilterType.BeginsWith), ("not_begins_with", ScheduleFilterType.NotBeginsWith),
        ("ends_with", ScheduleFilterType.EndsWith), ("not_ends_with", ScheduleFilterType.NotEndsWith), ("has_value", ScheduleFilterType.HasValue), ("no_value", ScheduleFilterType.HasNoValue),
        ("has_parameter", ScheduleFilterType.HasParameter), ("associated", ScheduleFilterType.IsAssociatedWithGlobalParameter), ("not_associated", ScheduleFilterType.IsNotAssociatedWithGlobalParameter),
    ];
    static bool NoValue(ScheduleFilterType rule) => rule is ScheduleFilterType.HasValue or ScheduleFilterType.HasNoValue or ScheduleFilterType.HasParameter;

    public override string Name => "schedule";
    public override string Group => "schedules";
    public override string Title => "schedule";
    public override string Synonyms => "sheet index, how many doors, how many windows, count of each type, total area by department, "
        + "schedule, room schedule, table of elements, count pieces, number of doors, sheet list, door and window schedule, door schedule, "
        + "quantities, finish schedule, material takeoff, door count, window schedule, count elements, quantities by level, "
        + "schedule by level, lintel schedule, furniture schedule, equipment schedule, pipe schedule, rebar schedule, "
        + "light fixture count, add column, sort table, group by floor, "
        + "equipment list, bill of materials, ventilation equipment schedule, fitting schedule, area ratio, ratio, calculated column";
    public override Type UniqueByName => typeof(ViewSchedule);
    public override bool Is(Element e) => e is ViewSchedule { IsTemplate: false, IsTitleblockRevisionSchedule: false, IsInternalKeynoteSchedule: false };
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Schedule name"),
        new("lists", Kind.Choice, "What it lists: elements: elements (default), materials: materials, keys: keys, sheets: sheets, views: views, notes: notes, keynotes: keynotes")
            { Options = Sorts, Optional = true },
        new("category", Kind.Text, $"Category as in Revit or OST_… (also {string.Join(", ", Short.Keys())}); {Multi}: across several categories at once. Not needed for sheets, views, notes and keynotes")
            { Optional = true, AnyCase = true, Alike = SameCategory },
        Field.Ref<AreaScheme>("area_scheme", "Area scheme, for the area category") with { Optional = true },
        Field.Ref<Family>("family", "Generic annotation family, for notes") with { Optional = true },
        new("title", Kind.Text, "Text in the table header, if not the name") { Optional = true, Of = "name" },
        Columns.Spec,
        new("header_groups", Kind.List, "Header groups over adjacent columns")
        {
            Optional = true, AnyOrder = true,
            Item =
            [
                new("title", Kind.Text, "Text"), new("first", Kind.Number, "Number of the first column in fields, from 1") { Whole = true, Min = 1 },
                new("last", Kind.Number, "Number of the last one") { Whole = true, Min = 1 },
            ],
        },
        new("filters", Kind.List, $"Row filters, all conditions at once, no more than {MostFilters}")
        {
            Optional = true,
            Item =
            [
                new("field", Kind.Text, "Column: name or #number") { AnyCase = true, Alike = Columns.SameParameter }, new("rule", Kind.Choice, "Rule") { Options = Rules.Keys() },
                new("value", Kind.Text, "Value: a number in project units, 1 or 0 for 'yes' and 'no', a level, type or material name, text. Not needed for has_value, no_value, has_parameter")
                    { Optional = true, AnyCase = true, OrNumber = true, Alike = Alike },
            ],
        },
        new("sorting", Kind.List, $"Sorting and grouping in order, no more than {MostSorting} columns")
        {
            Optional = true,
            Item =
            [
                new("field", Kind.Text, "Column: name or #number") { AnyCase = true, Alike = Columns.SameParameter }, new("descending", Kind.Bool, "Descending") { Optional = true },
                new("header", Kind.Bool, "Group header") { Optional = true }, new("footer", Kind.Bool, "Group footer row") { Optional = true },
                new("footer_title", Kind.Bool, "Group title in the footer") { Optional = true }, new("footer_count", Kind.Bool, "Count in the footer") { Optional = true },
                new("blank_line", Kind.Bool, "Blank line after the group") { Optional = true },
            ],
        },
        new("grand_total", Kind.Bool, "Grand total") { Optional = true },
        new("grand_total_title", Kind.Text, "Grand total caption; null: no caption") { Optional = true, None = true },
        new("grand_total_count", Kind.Bool, "Count in the grand total") { Optional = true },
        new("itemized", Kind.Bool, "Each element on its own row") { Optional = true },
        new("include_links", Kind.Bool, "Also count elements from linked files") { Optional = true },
        new("filter_by_sheet", Kind.Bool, "On a sheet, only what is visible in the views of that sheet") { Optional = true },
        Field.Ref<Phase>("phase", "Phase") with { Optional = true },
        Field.Ref<PhaseFilter>("phase_filter", "Phase filter") with { Optional = true },
        Field.Ref<View>("template", "Schedule template, it sets some properties itself; null: no template", v => v is ViewSchedule { IsTemplate: true }) with { Optional = true, None = true },
        new("show_title", Kind.Bool, "Show title") { Optional = true }, new("show_headers", Kind.Bool, "Show column headings") { Optional = true },
        new("grid_lines", Kind.Bool, "Lines between rows") { Optional = true }, new("stripes", Kind.Bool, "Striped rows") { Optional = true },
        new("row_height_mm", Kind.Number, "Height of all rows on the sheet; null: by the text") { Optional = true, None = true, Min = 0.1, Max = 1000 },
        Field.Ref<TextNoteType>("title_style", "Title text type") with { Optional = true },
        Field.Ref<TextNoteType>("header_style", "Heading text type") with { Optional = true },
        Field.Ref<TextNoteType>("body_style", "Row text type") with { Optional = true },
        PartsField, KeyParameter, Keys,
    ];

    static string SortOf(ViewSchedule s)
    {
        var d = s.Definition;
        return d.IsKeySchedule ? "keys" : d.IsMaterialTakeoff ? "materials" : d.FamilyId != ElementId.InvalidElementId ? "notes"
            : OwnCategory.FirstOrDefault(c => c.Item1 != "notes" && d.CategoryId == new ElementId(c.Item2)).Item1 ?? "elements";
    }

    /// <summary>The sort asked for; the categories of sheets, views and keynotes tell it by themselves.</summary>
    static string Asked(Document doc, Args a)
    {
        if (a.TextOr("lists") is { } sort) return sort;
        if (a.Has("family")) return "notes";
        var ids = a.TextOr("category") is { } name ? CategoryIds(doc, name, a.Where("category")) : [];
        return OwnCategory.FirstOrDefault(c => c.Item1 != "notes" && ids.Contains(new ElementId(c.Item2))).Item1 ?? "elements";
    }

    static List<ElementId> CategoryIds(Document doc, string name, string at) =>
        name == Multi ? [ElementId.InvalidElementId] : Short.Any(c => c.Item1 == name) ? [new ElementId(Short.Of(name))] : Terms.Categories(doc, name, at);

    static bool SameCategory(Work work, string asked, JsonNode got) => CategoryIds(work.Doc, asked, "").Intersect(CategoryIds(work.Doc, got.ToString(), "")).Any();

    static string CategoryName(Document doc, ElementId id)
    {
        if (id == ElementId.InvalidElementId) return Multi;
        var builtIn = (BuiltInCategory)id.Value;
        if (Short.Key(builtIn) is { } alias) return alias;
        var name = Category.GetCategory(doc, id)?.Name;
        return name is not null && doc.Settings.Categories.Cast<Category>().Count(c => Work.Same(c.Name, name)) == 1 ? name : id.Value < 0 ? builtIn.ToString() : name!;
    }

    public override Element Create(Work work, Args a)
    {
        var doc = work.Doc;
        var sort = Asked(doc, a);
        ElementId Category(Func<ElementId, bool> fits)
        {
            var name = a.TextOr("category") ?? throw new Refusal("bad_args", $"No category is given ({Multi}: across several)", a.Where("category"));
            return CategoryIds(doc, name, a.Where("category")).FirstOrDefault(fits)
                ?? throw new Refusal("not_supported", $"Revit does not build such a schedule for category '{name}'", a.Where("category"));
        }
        var schedule = sort switch
        {
            "sheets" => ViewSchedule.CreateSheetList(doc),
            "views" => ViewSchedule.CreateViewList(doc),
            "keynotes" => ViewSchedule.CreateKeynoteLegend(doc),
            "notes" => ViewSchedule.CreateNoteBlock(doc, Note(work, a)),
            "keys" => ViewSchedule.CreateKeySchedule(doc, Category(ViewSchedule.IsValidCategoryForKeySchedule)),
            "materials" => ViewSchedule.CreateMaterialTakeoff(doc, Category(c => c == ElementId.InvalidElementId || ViewSchedule.IsValidCategoryForMaterialTakeoff(c))),
            _ => Elements(work, a, Category(c => c == ElementId.InvalidElementId || ViewSchedule.IsValidCategoryForSchedule(c))),
        } ?? throw new Refusal("revit_refused", "Revit did not create the schedule", a.At);
        // A default template would silently replace the asked columns.
        schedule.ViewTemplateId = ElementId.InvalidElementId;
        work.Stage.Put(schedule);
        Change(work, schedule, a);
        return schedule;
    }

    static ElementId Note(Work work, Args a)
    {
        if (!a.Has("family")) throw new Refusal("bad_args", "For notes, give an annotation family", a.Where("family"));
        var family = work.Get<Family>(a, "family");
        return ViewSchedule.IsValidFamilyForNoteBlock(work.Doc, family.Id) ? family.Id
            : throw new Refusal("bad_args", $"A note block is not built for family '{family.Name}'. Suitable: {string.Join(", ", ViewSchedule.GetValidFamiliesForNoteBlock(work.Doc).Select(i => work.Doc.GetElement(i).Name))}", a.Where("family"));
    }

    static ViewSchedule Elements(Work work, Args a, ElementId category)
    {
        if (category == new ElementId(BuiltInCategory.OST_Areas))
            return ViewSchedule.CreateSchedule(work.Doc, category, a.Has("area_scheme") ? work.Get<AreaScheme>(a, "area_scheme").Id
                : throw new Refusal("bad_args", $"For areas, give an area scheme: {string.Join(", ", new FilteredElementCollector(work.Doc).OfClass(typeof(AreaScheme)).Select(s => s.Name))}", a.Where("area_scheme")));
        return ViewSchedule.CreateSchedule(work.Doc, category);
    }

    static void Total(ScheduleDefinition d, Args a, string field)
    {
        if (!d.ShowGrandTotal) throw new Refusal("bad_args", "This applies only with a grand total: grand_total: true", a.Where(field));
    }

    /// <summary>What a schedule is made of cannot be changed later.</summary>
    static void Fixed(Work work, ViewSchedule schedule, Args a)
    {
        var d = schedule.Definition;
        void Refuse(string field, string what) => throw new Refusal("not_supported", $"Revit does not change {what} of a schedule: delete it and create a new one", a.Where(field));
        if (a.New("lists") && a.Text("lists") != SortOf(schedule)) Refuse("lists", "what it lists,");
        if (a.New("category") && !CategoryIds(work.Doc, a.Text("category"), a.Where("category")).Contains(d.CategoryId)) Refuse("category", "the category");
        if (a.New("area_scheme") && work.Get<AreaScheme>(a, "area_scheme").Id != d.AreaSchemeId) Refuse("area_scheme", "the area scheme");
        if (a.New("family") && work.Get<Family>(a, "family").Id != d.FamilyId) Refuse("family", "Family");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var schedule = (ViewSchedule)e;
        var d = schedule.Definition;
        if (a.ForNew is false) Fixed(work, schedule, a);
        if (a.New("filters") && a.List("filters").Length is > MostFilters and var conditions)
            throw new Refusal("bad_args", $"A Revit table can have no more than {MostFilters} filter conditions, but given: {conditions}. Combine them or split the table into two", a.Where("filters"));
        if (a.New("sorting") && a.List("sorting").Length is > MostSorting and var levels)
            throw new Refusal("bad_args", $"A Revit table can be sorted by no more than {MostSorting} columns, but given: {levels}", a.Where("sorting"));
        if (!a.New("template")) Template.Allows(schedule, a);
        else schedule.ViewTemplateId = ElementId.InvalidElementId;
        Rename(schedule, a);
        if (a.New("phase")) e.Set(BuiltInParameter.VIEW_PHASE, work.Get<Phase>(a, "phase").Id, a.Where("phase"));
        if (a.New("phase_filter")) e.Set(BuiltInParameter.VIEW_PHASE_FILTER, work.Get<PhaseFilter>(a, "phase_filter").Id, a.Where("phase_filter"));
        if (a.New("include_links") && a.Flag("include_links") != d.IncludeLinkedFiles)
        {
            if (!d.CanIncludeLinkedFiles()) throw new Refusal("not_supported", "Such a schedule does not count elements of links", a.Where("include_links"));
            d.IncludeLinkedFiles = a.Flag("include_links");
        }
        if (a.New("itemized") && a.Flag("itemized") != d.IsItemized) d.IsItemized = a.Flag("itemized");
        if (a.AnyNew("fields", "header_groups", "show_headers")) Head(work, schedule, a);
        // A key schedule takes no filters, not even the clearing of none.
        if (a.New("filters") && (a.List("filters").Length > 0 || d.GetFilterCount() > 0))
        {
            d.ClearFilters();
            var all = Columns.Of(d);
            foreach (var f in a.List("filters")) AddFilter(work, d, Columns.Find(work, all, f), f);
        }
        if (a.New("sorting")) Sort(work, d, a);
        if (a.New("grand_total")) d.ShowGrandTotal = a.Flag("grand_total");
        // Revit gives the title and the count of the grand total only while there is one.
        if (a.New("grand_total_title") && (d.ShowGrandTotal || a.Has("grand_total_title")))
        {
            Total(d, a, "grand_total_title");
            d.ShowGrandTotalTitle = a.Has("grand_total_title");
            if (a.TextOr("grand_total_title") is { } total) d.GrandTotalTitle = total;
        }
        if (a.New("grand_total_count") && (d.ShowGrandTotal || a.Flag("grand_total_count")))
        {
            Total(d, a, "grand_total_count");
            d.ShowGrandTotalCount = a.Flag("grand_total_count");
        }
        if (a.New("filter_by_sheet") && a.Flag("filter_by_sheet") != d.IsFilteredBySheet)
        {
            try { d.IsFilteredBySheet = a.Flag("filter_by_sheet"); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { throw new Refusal("not_supported", "Filtering by sheet is not available for such a schedule", a.Where("filter_by_sheet")); }
        }
        Look(work, schedule, a);
        if (a.New("key_parameter")) schedule.KeyScheduleParameterName = d.IsKeySchedule ? a.Text("key_parameter") : throw new Refusal("bad_args", "This is only for a key schedule", a.Where("key_parameter"));
        if (a.New("keys")) WriteKeys(work, schedule, a);
        schedule.RefreshData();
        if (a.New("parts")) Split(work, schedule, a);
        if (a.New("title")) Caption(schedule, a.Text("title"));
        if (a.New("template") && a.Has("template"))
        {
            var template = work.Get<View>(a, "template");
            if (!schedule.IsValidViewTemplate(template.Id)) throw new Refusal("bad_args", $"Template '{template.Name}' is not for schedules", a.Where("template"));
            schedule.ViewTemplateId = template.Id;
            work.Doc.Regenerate();
            Template.Agrees(work, schedule, a, ReadBack(work, schedule));
        }
        schedule.RefreshData();
        return true;
    }

    /// <summary>A row of several elements shows the value of one of them where they are alike, and that is easily read as a sum.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var d = ((ViewSchedule)e).Definition;
        if (d.IsItemized) return;
        var single = Columns.Of(d).Where(f => !f.IsHidden && f.FieldType is ScheduleFieldType.Instance or ScheduleFieldType.MaterialQuantity && f.DisplayType == ScheduleFieldDisplayType.Standard && f.CanTotal() && UnitUtils.IsMeasurableSpec(f.GetSpecTypeId()))
            .Select(f => $"'{Columns.NameOf(work, f)}'").ToList();
        if (single.Count > 0) work.Say($"A table row collects several elements, and column {string.Join(", ", single)} shows the value of one of them, not the sum. For a sum, set total: sum on the column");
    }

    static void Look(Work work, ViewSchedule schedule, Args a)
    {
        var d = schedule.Definition;
        if (a.New("show_title")) d.ShowTitle = a.Flag("show_title");
        if (a.New("grid_lines")) d.ShowGridLines = a.Flag("grid_lines");
        if (a.New("stripes")) schedule.HasStripedRows = a.Flag("stripes");
        if (a.New("row_height_mm"))
        {
            schedule.RowHeightOverride = a.Has("row_height_mm") ? RowHeightOverrideOptions.All : RowHeightOverrideOptions.None;
            if (a.Has("row_height_mm")) schedule.RowHeight = a.Number("row_height_mm").Ft();
        }
        if (a.New("title_style")) schedule.TitleTextTypeId = TextType(work, schedule, a, "title_style");
        if (a.New("header_style")) schedule.HeaderTextTypeId = TextType(work, schedule, a, "header_style");
        if (a.New("body_style")) schedule.BodyTextTypeId = TextType(work, schedule, a, "body_style");
    }

    static ElementId TextType(Work work, ViewSchedule schedule, Args a, string field)
    {
        var type = work.Get<TextNoteType>(a, field);
        return schedule.IsValidTextTypeId(type.Id) ? type.Id : throw new Refusal("bad_args", $"Text type '{type.Name}' does not suit a table", a.Where(field));
    }

    public static void Caption(ViewSchedule schedule, string title)
    {
        if (!schedule.Definition.ShowTitle || TitleText(schedule) == title) return;
        var head = schedule.GetTableData().GetSectionData(SectionType.Header);
        head.SetCellText(head.FirstRowNumber, head.FirstColumnNumber, title);
    }

    public static string? TitleText(ViewSchedule schedule) => !schedule.Definition.ShowTitle ? null
        : schedule.GetTableData().GetSectionData(SectionType.Header) is { NumberOfRows: > 0 } head ? schedule.GetCellText(SectionType.Header, head.FirstRowNumber, head.FirstColumnNumber) : null;

    static void Sort(Work work, ScheduleDefinition d, Args a)
    {
        // What a person has set for a column that stays, a blank line or a count in the footer, stays with it unless named.
        var before = d.GetSortGroupFields();
        var all = Columns.Of(d);
        d.ClearSortGroupFields();
        foreach (var s in a.List("sorting"))
        {
            var id = Columns.Find(work, all, s).FieldId;
            var sort = before.FirstOrDefault(x => x.FieldId == id) ?? new ScheduleSortGroupField(id);
            if (s.Has("descending")) sort.SortOrder = s.Flag("descending") ? ScheduleSortOrder.Descending : ScheduleSortOrder.Ascending;
            if (s.Has("header")) sort.ShowHeader = s.Flag("header");
            if (s.Has("blank_line")) sort.ShowBlankLine = s.Flag("blank_line");
            var (title, count) = (s.Flag("footer_title", sort.ShowFooter && sort.ShowFooterTitle), s.Flag("footer_count", sort.ShowFooter && sort.ShowFooterCount));
            var footer = s.Flag("footer", sort.ShowFooter || title || count);
            if (!footer && (title && s.Has("footer_title") || count && s.Has("footer_count"))) throw new Refusal("bad_args", "The title and the count exist only in a footer row: footer: true", s.Where("footer"));
            if (!footer && sort.ShowFooter) sort.ShowFooterTitle = sort.ShowFooterCount = false;
            sort.ShowFooter = footer;
            if (footer) (sort.ShowFooterTitle, sort.ShowFooterCount) = (title, count);
            d.AddSortGroupField(sort);
        }
    }

    /// <summary>A measured value is given in the units the project shows. For the rest Revit itself tells what sort of value the column takes.</summary>
    static void AddFilter(Work work, ScheduleDefinition d, ScheduleField field, Args f)
    {
        var rule = Rules.Of(f.Text("rule"));
        var value = f.Json["value"]?.ToString().Trim();
        var ways = new List<ScheduleFilter>();
        Refusal? several = null;
        if (NoValue(rule)) ways.Add(new(field.FieldId, rule));
        else
        {
            if (value is null) throw new Refusal("bad_args", "No value is given", f.Where("value"));
            if (rule is ScheduleFilterType.IsAssociatedWithGlobalParameter or ScheduleFilterType.IsNotAssociatedWithGlobalParameter)
                ways.Add(new(field.FieldId, rule, (work.Find(value, typeof(GlobalParameter)) ?? throw new Refusal("not_found", $"There is no global parameter '{value}'", f.Where("value"))).Id));
            else if (value.StartsWith("id:", StringComparison.Ordinal) && long.TryParse(value.AsSpan(3), out var raw)) ways.Add(new(field.FieldId, rule, new ElementId(raw)));
            else if (Unit(work, field) is { } unit) { if (Number(value) is { } measured) ways.Add(new(field.FieldId, rule, UnitUtils.ConvertToInternalUnits(measured, unit))); }
            else
            {
                // Types and families of other categories may go under the same name: those of the table's own category are meant.
                bool Own(Element e) => (e as Family)?.FamilyCategoryId == d.CategoryId || e.Category?.Id == d.CategoryId;
                foreach (var type in new[] { typeof(Level), typeof(ElementType), typeof(Family), typeof(Material), typeof(Phase) })
                    // A text of a column may happen to be the name of several elements: it is still a text.
                    try { if ((work.ByUid(value) ?? (type == typeof(ElementType) || type == typeof(Family) ? work.Find(value, type, Own, f.Where("value")) : null) ?? work.Find(value, type, at: f.Where("value"))) is { } named) ways.Add(new(field.FieldId, rule, named.Id)); }
                    catch (Refusal e) { several = e; }
                if (Number(value) is { } x && x % 1 == 0 && Math.Abs(x) < int.MaxValue) ways.Add(new(field.FieldId, rule, (int)x));
                ways.Add(new(field.FieldId, rule, value));
            }
        }
        foreach (var way in ways)
            try { d.AddFilter(way); return; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        throw several ?? new Refusal("bad_args", $"Revit does not accept filter '{f.Text("field")} {f.Text("rule")} {value}'", f.Where("value"));
    }

    static ForgeTypeId? Unit(Work work, ScheduleField field) => field.GetSpecTypeId() is var spec && UnitUtils.IsMeasurableSpec(spec) ? work.Doc.GetUnits().GetFormatOptions(spec).GetUnitTypeId() : null;
    static double? Number(string text) => double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.IsFinite(x) ? x : null;

    /// <summary>The same number written differently, where the column keeps numbers, or an element called by its name.</summary>
    static bool Alike(Work work, string asked, JsonNode got) => got.GetValueKind() == JsonValueKind.Number
        ? Number(asked) is { } a && Number(got.ToString()) is { } g && Math.Abs(a - g) <= 1e-6 * Math.Max(1, Math.Abs(a))
        // By the names of this very element: others may be called the same.
        : work.ByUid(got.ToString()) is { } e && (Work.Same(asked, e.Name) || Work.Same(asked, Work.FullName(e)) || work.ById(asked)?.Id == e.Id);

    static double Shown(double value, ForgeTypeId unit) => Math.Round(UnitUtils.ConvertFromInternalUnits(value, unit), 9);

    /// <summary>A measured value is kept with its unit: the units of the project may be changed later.</summary>
    public override JsonObject Stored(Work work, Element e, JsonObject values)
    {
        var d = ((ViewSchedule)e).Definition;
        var kept = values.DeepClone().AsObject();
        foreach (var (filter, i) in d.GetFilters().Select((f, i) => (f, i)))
            if (!NoValue(filter.FilterType) && Unit(work, d.GetField(filter.FieldId)) is { } unit) kept["filters"]![i]!["unit"] = unit.TypeId;
        return kept;
    }

    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var columns = Columns.Of(((ViewSchedule)e).Definition);
        var told = Template.Own((View)e, values);
        foreach (var item in (told["filters"] as JsonArray ?? []).OfType<JsonObject>())
            if (item.Remove("unit", out var was) && columns.FirstOrDefault(f => Work.Same(Columns.NameOf(work, f), item["field"]!.ToString())) is { } column
                && Unit(work, column) is { } unit && Number(item["value"]!.ToString()) is { } number)
                item["value"] = Shown(UnitUtils.ConvertToInternalUnits(number, new ForgeTypeId(was!.ToString())), unit);
        return told;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (schedule, d) = ((ViewSchedule)e, ((ViewSchedule)e).Definition);
        if (d.HasEmbeddedSchedule) throw new Refusal("not_supported", "The commands do not describe a schedule with an embedded schedule yet");
        var sort = SortOf(schedule);
        var all = Columns.Of(d);
        JsonNode? Value(ScheduleFilter f)
        {
            if (f.IsStringValue) return f.GetStringValue();
            if (f.IsIntegerValue) return f.GetIntegerValue();
            if (f.IsElementIdValue) return work.Doc.GetElement(f.GetElementIdValue())?.UniqueId ?? $"id:{f.GetElementIdValue().Value}";
            return f.IsDoubleValue && Unit(work, d.GetField(f.FieldId)) is { } unit ? Shown(f.GetDoubleValue(), unit) : null;
        }
        string? Uid(ElementId id) => work.Doc.GetElement(id)?.UniqueId;
        var o = new JsonObject
        {
            ["name"] = e.Name, ["lists"] = sort, ["category"] = CategoryName(work.Doc, d.CategoryId), ["title"] = TitleText(schedule),
            ["fields"] = Columns.Read(work, schedule), ["header_groups"] = Groups(work, schedule),
            ["filters"] = new JsonArray(d.GetFilters().Select(f =>
            {
                // A comparison with an empty text asks whether the parameter is filled, and is told so.
                var type = f.IsStringValue && f.GetStringValue().Length == 0
                    ? f.FilterType switch { ScheduleFilterType.Equal => ScheduleFilterType.HasNoValue, ScheduleFilterType.NotEqual => ScheduleFilterType.HasValue, var other => other } : f.FilterType;
                var row = new JsonObject { ["field"] = Columns.Reference(work, all, f.FieldId), ["rule"] = Rules.Key(type) ?? $"other: {type}" };
                if (!NoValue(type)) row["value"] = Value(f);
                return (JsonNode)row;
            }).ToArray()),
            ["sorting"] = new JsonArray(d.GetSortGroupFields().Select(s => (JsonNode)new JsonObject
            {
                ["field"] = Columns.Reference(work, all, s.FieldId), ["descending"] = s.SortOrder == ScheduleSortOrder.Descending, ["header"] = s.ShowHeader, ["footer"] = s.ShowFooter,
                ["footer_title"] = s.ShowFooter && s.ShowFooterTitle, ["footer_count"] = s.ShowFooter && s.ShowFooterCount, ["blank_line"] = s.ShowBlankLine,
            }).ToArray()),
            ["grand_total"] = d.ShowGrandTotal, ["grand_total_title"] = d.ShowGrandTotal && d.ShowGrandTotalTitle ? d.GrandTotalTitle : null, ["grand_total_count"] = d.ShowGrandTotal && d.ShowGrandTotalCount,
            ["itemized"] = d.IsItemized, ["include_links"] = d.IncludeLinkedFiles, ["filter_by_sheet"] = d.IsFilteredBySheet,
            ["template"] = Uid(schedule.ViewTemplateId), ["show_title"] = d.ShowTitle, ["show_headers"] = d.ShowHeaders, ["grid_lines"] = d.ShowGridLines, ["stripes"] = schedule.HasStripedRows,
            ["row_height_mm"] = schedule.RowHeightOverride switch
            {
                RowHeightOverrideOptions.None => null, RowHeightOverrideOptions.All => schedule.RowHeight.Mm(), _ => $"only rows with pictures: {schedule.RowHeight.Mm()} mm",
            },
            ["title_style"] = Uid(schedule.TitleTextTypeId), ["header_style"] = Uid(schedule.HeaderTextTypeId), ["body_style"] = Uid(schedule.BodyTextTypeId),
            ["parts"] = ReadParts(schedule),
        };
        if (e.get_Parameter(BuiltInParameter.VIEW_PHASE) is { } phase) o["phase"] = Uid(phase.AsElementId());
        if (e.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER) is { } filter && Uid(filter.AsElementId()) is { } filtered) o["phase_filter"] = filtered;
        if (d.AreaSchemeId != ElementId.InvalidElementId) o["area_scheme"] = Uid(d.AreaSchemeId);
        if (d.FamilyId != ElementId.InvalidElementId) o["family"] = Uid(d.FamilyId);
        if (d.IsKeySchedule)
        {
            o["key_parameter"] = schedule.KeyScheduleParameterName;
            o["keys"] = ReadKeys(work, schedule);
        }
        return o;
    }
}
