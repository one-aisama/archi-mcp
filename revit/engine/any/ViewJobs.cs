using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>Names by a pattern, such as 'Plan {level}' or 'A-{n:00}'.</summary>
static class Pattern
{
    /// <summary>A place that nothing is known about is refused: it would stand in the name as it is.</summary>
    public static string Fill(string pattern, string at, params (string Place, object Value)[] values) =>
        Regex.Replace(pattern, @"\{([^{}:]*)(?::(0+))?\}", m => values.Where(v => v.Place == m.Groups[1].Value && (v.Value is int || !m.Groups[2].Success))
            .Select(v => v.Value is int n ? n.ToString(m.Groups[2].Value, CultureInfo.InvariantCulture) : Convert.ToString(v.Value, CultureInfo.InvariantCulture)).FirstOrDefault()
            ?? throw new Refusal("bad_args", $"There is nothing to put in place of {m.Value}. Available: {string.Join(", ", values.Select(v => $"{{{v.Place}}}"))}", at));

    /// <summary>The height of a level the way drawings tell it: in metres, with a sign and three digits.</summary>
    public static string Height(Level level)
    {
        var mm = Math.Round(level.ProjectElevation.Mm());
        return $"{(mm > 0 ? "+" : mm < 0 ? "-" : "")}{(long)Math.Abs(mm) / 1000}.{(long)Math.Abs(mm) % 1000:000}";
    }

    /// <summary>
    /// A text about one floor as a pattern for the others: the name and the height of its level become places. Null when it
    /// tells neither, or one of them more than once: then nobody knows which of these is the floor.
    /// </summary>
    /// <param name="guess">In the last case, the pattern with the first of them taken for the floor.</param>
    public static string? Of(string text, Level level, out string? guess)
    {
        guess = null;
        if (text.Contains('{') || text.Contains('}')) return null;
        // A level called 1 is not the 1 in 12, and not that in 1,200.
        var (name, height) = ($@"(?<![\p{{L}}\p{{N}}]|\d[.,]){Regex.Escape(level.Name)}(?![\p{{L}}\p{{N}}]|[.,]\d)", $@"(?<![\p{{N}}.,])[+\-−–±]?{Height(level).TrimStart('+', '-').Replace(".", "[.,]")}(?!\p{{N}})");
        var pattern = text;
        foreach (var (sign, place) in new[] { (name, "{level}"), (height, "{elevation}") })
        {
            var found = Regex.Matches(pattern, sign);
            if (found.Count == 0) continue;
            pattern = pattern[..found[0].Index] + place + pattern[(found[0].Index + found[0].Length)..];
            if (found.Count == 1) continue;
            guess = pattern;
            return null;
        }
        return pattern == text ? null : pattern;
    }

    /// <summary>101 goes after 9, and 2a after 2.</summary>
    public static string Ordered(string number) => Regex.Replace(number, @"\d+", m => m.Value.PadLeft(9, '0'));
}

/// <summary>Sheets made one after another, each under the next number that nobody has.</summary>
sealed class NewSheets(Work work, Args a, ViewSheet? like)
{
    int next = a.Whole("first", 1), made;

    /// <param name="like">A sheet may give what is not named.</param>
    public static Field[] Fields(string name, bool like = false) =>
    [
        new("number", Kind.Text, "Sheet numbers: {n} is the sequence number, for example A-{n}. Taken ones are skipped"),
        new("first", Kind.Number, "Which number to start from, usually 1") { Optional = true, Whole = true, Min = 0, Max = 1e6 },
        new("name", Kind.Text, name) { Optional = true },
        .. new[] { "title_block", "values", "collection" }.Select(n => ElementKind.Of("sheet").Fields.First(f => f.Name == n)).Select(f => f with { Optional = f.Optional || like }),
    ];

    ElementId Home => Look.Ref<SheetCollection>(work, a, "collection", ElementId.InvalidElementId) ?? like?.SheetCollectionId ?? ElementId.InvalidElementId;

    public JobStep Next(string otherwise, params (string Place, object Value)[] values)
    {
        var (pattern, at) = (a.Text("number"), a.Where("number"));
        string Number(int n) => Pattern.Fill(pattern, at, ("n", n));
        bool counts = Number(1) != Number(2);
        if (!counts && made > 0) throw new Refusal("bad_args", $"More than one sheet is needed, but the number '{pattern}' is just one. Put {{n}} in it, for example A-{{n}}", at);
        while (counts && SheetKind.Numbered(work.Doc, Number(next), Home) is not null) next++;
        (int n, made) = (next++, made + 1);
        var sheet = new JsonObject { ["number"] = Number(n), ["name"] = Pattern.Fill(a.TextOr("name") ?? otherwise, a.Where("name"), [("n", n), ("k", made), .. values]) };
        foreach (var field in new[] { "title_block", "values", "collection" }) if (a.Names(field)) sheet[field] = a.Json[field]?.DeepClone();
        if (like is null) return new("sheet.create", sheet);
        if (!a.Has("title_block"))
            sheet["title_block"] = SheetKind.Block(like) is { } block ? work.Doc.GetElement(block.GetTypeId()).UniqueId
                : throw new Refusal("bad_args", $"Sheet '{like.SheetNumber}', where the sample stands, has no title block. Name its type", a.Where("title_block"));
        if (!a.Names("values")) sheet["values"] = SheetKind.Written(like);
        if (!a.Names("collection") && Look.Uid(work, like.SheetCollectionId) is { } home) sheet["collection"] = home;
        return new("sheet.create", sheet);
    }
}

/// <summary>
/// Views that a job makes are known by their names. One that is there already and is not as asked belongs to whoever has
/// changed it since: the job leaves it, says so and goes on with the others.
/// </summary>
sealed class Changed(Work work, string kind, List<string> also)
{
    /// <summary>Two views of one request under one name are a mistake in the request and not somebody's work.</summary>
    readonly HashSet<string> asked = [];

    /// <summary>The view under this name when it differs, or null: then the step that makes it finds or makes it as asked.</summary>
    public View? There(JsonObject values)
    {
        var (sort, name) = (ElementKind.Of(kind), values["name"]!.ToString());
        if (!asked.Add(name) || work.Find(name, sort.UniqueByName!, sort.Is) is not View there) return null;
        var differs = Sheet.Compare(work, sort.Fields, JsonNode.Parse(values.ToJsonString())!.AsObject(), sort.ReadBack(work, there));
        if (differs.Ok && work.Look(there).ByHand is null) return null;
        var what = (differs.Ok ? work.Look(there).ByHand! : differs).Different.Select(f => sort.Fields.First(x => x.Name == f).Title.Split([": ", ". ", ", ", " ["], StringSplitOptions.None)[0].ToLowerInvariant());
        also.Add($"'{there.Name}' already exists and was changed: {string.Join(", ", what)}. It is left as is; to make it as requested: {kind}.change");
        return there;
    }
}

/// <summary>Views on sheets in rows, on as many sheets as it takes.</summary>
static class Layout
{
    /// <summary>How far the views keep off the frame and the stamp when nobody names the field, mm.</summary>
    const double Clear = 5;
    /// <summary>The usual frame of a sheet with the stamp along its foot, for a title block that Revit shows no picture of: left, bottom, right, top.</summary>
    public static readonly double[] Margins = [20, 60, 5, 5];

    public static Field[] Fields(string name) =>
    [
        .. NewSheets.Fields(name),
        Field.Numbers("field_mm", 4, $"Free area of the sheet [x1, y1, x2, y2], mm from the sheet origin. Not named: inside the frame, beside the title block or above it, {Clear:0} mm from them") with { Optional = true, Rectangle = true },
        Field.Mm("gap_mm", "Spacing between views", 0, 1000) with { Optional = true, Otherwise = 10 },
    ];

    public static ViewSheet? SheetOf(Document doc, ElementId view) => PortOf(doc, view) is { } port ? doc.GetElement(port.SheetId) as ViewSheet : null;
    public static Viewport? PortOf(Document doc, ElementId view) => new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(p => p.ViewId == view);

    /// <summary>What a view takes on paper, in millimetres: how far it goes from its centre to each side together with its title, and how far down without the title.</summary>
    sealed record Item(View View, double Left, double Right, double Down, double Up, double Foot)
    {
        public double Wide => Left + Right;
        /// <summary>From the lower side of the box, which stands on one line with the others of its row.</summary>
        public double Above => Up + Foot;
        public double Below => Math.Max(0, Down - Foot);
    }

    sealed record Row(string Title, List<Item> Items)
    {
        public double Wide(double gap) => Items.Sum(i => i.Wide) + gap * (Items.Count - 1);
        public double Above => Items.Max(i => i.Above);
        public double High => Above + Items.Max(i => i.Below);
    }

    /// <param name="groups">Views that belong together start a row of their own.</param>
    public static IEnumerable<JobStep> Steps(Work work, Args a, List<(string Title, List<View> Views)> groups, string name, List<string> also)
    {
        var doc = work.Doc;
        foreach (var view in groups.SelectMany(g => g.Views).ToList())
        {
            var why = SheetOf(doc, view.Id) is { } there && view.ViewType != ViewType.Legend ? $"already on sheet {there.SheetNumber}" : null;
            if (why is null) continue;
            also.Add($"'{view.Name}' {why}");
            foreach (var g in groups) g.Views.Remove(view);
        }
        groups = groups.Where(g => g.Views.Count > 0).ToList();
        if (groups.Count == 0) yield break;

        var block = work.Get<FamilySymbol>(a, "title_block");
        var (field, items) = Measure(work, block, groups.SelectMany(g => g.Views).ToList(), a);
        double wide = field.Wide, high = field.High, gap = a.Number("gap_mm");
        if (wide < 10 || high < 10) throw new Refusal("bad_args", "There is no free area on the sheet: the second point must be to the right of and above the first", a.Where("field_mm"));
        if (items.Values.Where(i => i.Wide > wide || i.Above + i.Below > high).ToList() is { Count: > 0 } big)
            throw new Refusal("bad_args", $"Do not fit in the sheet area {wide:0} × {high:0} mm: {string.Join("; ", big.Take(5).Select(i => $"'{i.View.Name}' {i.Wide:0} × {i.Above + i.Below:0}"))}{(big.Count > 5 ? $" and {big.Count - 5} more" : "")}. Take a larger sheet or a smaller scale", a.Where("title_block"));

        var pages = new List<List<Row>>();
        double Tall(List<Row> page) => page.Sum(r => r.High) + gap * (page.Count - 1);
        foreach (var (title, views) in groups)
        {
            Row? row = null;
            foreach (var item in views.Select(v => items[v.Id]))
            {
                if (row is not null && new Row(title, [.. row.Items, item]) is var longer && longer.Wide(gap) <= wide && Tall([.. pages[^1].SkipLast(1), longer]) <= high) { pages[^1][^1] = row = longer; continue; }
                row = new Row(title, [item]);
                if (pages.Count > 0 && Tall([.. pages[^1], row]) <= high) pages[^1].Add(row);
                else pages.Add([row]);
            }
        }

        var sheets = new NewSheets(work, a, null);
        foreach (var page in pages)
        {
            var sheet = sheets.Next(name, ("view", page[0].Items[0].View.Name), ("group", string.Join(", ", page.Select(r => r.Title).Distinct())));
            yield return sheet;
            // A view that has the sheet to itself stands in the middle of it, several of them go down from the top.
            double y = page is [{ Items.Count: 1 }] ? field.Y2 - (high - Tall(page)) / 2 : field.Y2, left = field.X1 + (wide - page.Max(r => r.Wide(gap))) / 2;
            foreach (var row in page)
            {
                double x = left, foot = y - row.Above;
                foreach (var item in row.Items)
                {
                    yield return new("sheet_view.create", new()
                    {
                        ["sheet"] = Look.Uid(work, sheet.Element), ["view"] = item.View.UniqueId, ["center_mm"] = Draw.Array(Math.Round(x + item.Left, 1), Math.Round(foot + item.Foot, 1)),
                    });
                    x += item.Wide + gap;
                }
                y -= row.High + gap;
            }
        }
    }

    /// <summary>
    /// The room for views on the sheet and what each view takes on it. Revit tells this only about views that stand on a
    /// sheet, so they are put on one for this moment.
    /// </summary>
    static (PaperBox Field, Dictionary<ElementId, Item> Items) Measure(Work work, FamilySymbol block, List<View> views, Args a)
    {
        var (doc, at, sheet, items) = (work.Doc, a.At, (ViewSheet)null!, new Dictionary<ElementId, Item>());
        return work.Transact.Look("Archi: view sizes on a sheet", at, () =>
        {
            if (!block.IsActive) block.Activate();
            sheet = ViewSheet.Create(doc, block.Id);
            doc.Regenerate();
            var ports = new List<(View View, Viewport Port)>();
            foreach (var view in views)
                ports.Add((view, Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id) && Viewport.Create(doc, sheet.Id, view.Id, XYZ.Zero) is { } port ? port
                    : throw new Refusal("revit_refused", $"View '{view.Name}' cannot be placed on the sheet: it has nothing to show", at)));
            doc.Regenerate();
            foreach (var (view, port) in ports)
            {
                var (box, centre, label) = (port.GetBoxOutline(), SheetViewKind.Centre(port), port.GetLabelOutline());
                XYZ min = box.MinimumPoint, max = box.MaximumPoint;
                double foot = centre.Y - min.Y;
                if (!label.IsEmpty)
                {
                    min = new(Math.Min(min.X, label.MinimumPoint.X), Math.Min(min.Y, label.MinimumPoint.Y), 0);
                    max = new(Math.Max(max.X, label.MaximumPoint.X), Math.Max(max.Y, label.MaximumPoint.Y), 0);
                }
                items[view.Id] = new(view, (centre.X - min.X).Mm(), (max.X - centre.X).Mm(), (centre.Y - min.Y).Mm(), (max.Y - centre.Y).Mm(), foot.Mm());
            }
        }, () => (a.Has("field_mm") && a.Numbers("field_mm") is var n ? new PaperBox(n[0], n[1], n[2], n[3]) : Free(work, sheet, at), items));
    }

    static PaperBox Free(Work work, ViewSheet sheet, string at)
    {
        var block = SheetKind.Block(sheet);
        if (block?.get_BoundingBox(sheet) is not { } box) throw new Refusal("bad_args", $"Title block '{block?.Symbol.Name}' has no dimensions", at);
        if (SheetFrame.Of(block, sheet, () => StampPicture.Try(work, block, at))?.Free is { } free) return new(free.X1 + Clear, free.Y1 + Clear, free.X2 - Clear, free.Y2 - Clear);
        var paper = new PaperBox((box.Min, box.Max));
        return new(paper.X1 + Margins[0], paper.Y1 + Margins[1], paper.X2 - Margins[2], paper.Y2 - Margins[3]);
    }
}

sealed class SheetsJob : Job
{
    public override string Name => "job.sheets";
    public override string Title => "Lay out ready views on sheets: in rows, in the named order, on as many sheets as needed";
    public override string Synonyms => "assemble drawing set, compose sheets, lay out drawings on sheets, drawing set, sheet set, put plans on sheets, drawing album, "
        + "prepare a set, lay out sheets, typeset drawing set, arrange drawings on sheets, submission sheets, prepare drawing set, sheet set for submission";
    public override Field[] Fields =>
    [
        new("views", Kind.Texts, "Views in order: names, ids in the project or uid. Those already on sheets are skipped"),
        .. Layout.Fields("Sheet names: {view} is the name of the first view on the sheet, {n} the number, {k} the sequence count. Usually the name of the first view"),
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var views = a.Texts("views").Select((text, i) => ViewOf(work, text, $"{a.Where("views")}[{i}]")).DistinctBy(v => v.Id).ToList();
        if (views.Count == 0) throw new Refusal("bad_args", "No view is named", a.Where("views"));
        return Layout.Steps(work, a, [("", views)], "{view}", also);
    }

    static View ViewOf(Work work, string text, string at) => work.Find(text, typeof(View), v => v is View { IsTemplate: false } and not ViewSheet, at) switch
    {
        ViewSchedule => throw new Refusal("not_supported", $"'{text}' is a schedule: this job lays out views, and sheet_table.create puts a table on a sheet", at),
        View view => view,
        _ => throw new Refusal("not_found", $"View '{text}' is not in the model{Work.Like(new FilteredElementCollector(work.Doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).Select(v => v.Name), text)}", at),
    };
}

sealed class PlansJob : Job
{
    public override string Name => "job.plans";
    public override string Title => "Plans of other floors from a ready sample plan, straight onto sheets too";
    public override string Synonyms => "plans of all floors, plan for each floor, floor plans, plans for every level, typical floor to all plans, floor plans for all levels, "
        + "make plans of all floors, same plan for other floors, create plans for each floor";
    public override Field[] Fields =>
    [
        Field.Ref<View>("like", "Sample plan, even one just created: everything set on it is repeated on other levels; what is drawn on it is not", v => v is ViewPlan { IsTemplate: false, GenLevel: not null }),
        new("levels", Kind.Texts, "On which levels: ids or names. Not named: on all the others") { Optional = true },
        new("name", Kind.Text, "Plan names: {level} is the level name, {elevation} its elevation, {n} the order from the bottom. Not named: the sample name with the name and elevation of the other level") { Optional = true },
        new("title", Kind.Text, "Titles on the sheet, with the same placeholders. Not named: as on the sample, with the name and elevation of the other level") { Optional = true },
        new("sheets", Kind.Group, "Put each plan on its own sheet. What is not named is taken from the sheet on which the sample stands")
        {
            Optional = true,
            Item =
            [
                .. NewSheets.Fields("Sheet names: {view} is the plan name, {level} the level name, {elevation} its elevation, {n} the number. Usually the plan name", like: true),
                new("center_mm", Kind.Point, "Center of the view on the sheet [x, y], mm") { Optional = true },
            ],
        },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, like) = (work.Doc, (ViewPlan)work.Get<View>(a, "like"));
        if (ElementKind.For(like) is not PlanKind kind) throw new Refusal("not_supported", $"'{like.Name}' is a callout of a view, only a plan itself can be the sample", a.Where("like"));
        var own = like.GenLevel;
        var storeys = new Storeys(doc);
        var all = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        var asked = a.Texts("levels").Select((text, i) => LevelOf(work, text, $"{a.Where("levels")}[{i}]").Id).ToHashSet();
        var levels = all.Where(l => a.Names("levels") ? asked.Contains(l.Id) : l.Id != own.Id).ToList();
        if (levels.Count == 0) throw new Refusal("bad_args", $"There are no levels other than '{own.Name}'", a.Where("levels"));
        var pattern = a.TextOr("name") ?? Pattern.Of(like.Name, own, out var guess) ?? throw new Refusal("bad_args", guess is null
            ? $"The sample name '{like.Name}' does not contain the name of its level '{own.Name}'. Say how to name the plans, for example 'Plan {{level}}'"
            : $"In the sample name '{like.Name}' level '{own.Name}' is not named exactly once, and which part of it is the floor cannot be guessed. Say how to name the plans, for example '{guess}'", a.Where("name"));
        var (sample, changed) = (Repeated(work, kind, like, also), new Changed(work, kind.Name, also));
        var (rest, title) = (new Rest(work, like), Titled(like, a, also));
        // The crop of a plan with a scope box comes with the box. What is told of that crop, and that it is turned off, can only come after it.
        var upon = new JsonObject();
        if (Crops.Box(like) is not null)
        {
            if (!like.CropBoxActive) upon["crop_mm"] = null;
            foreach (var f in Crops.Shown) if (sample.Remove(f.Name, out var value)) upon[f.Name] = value;
        }

        var (sheets, port) = (a.Group("sheets"), Layout.PortOf(doc, like.Id));
        var made = sheets is null ? null : new NewSheets(work, sheets, port is null ? null : (ViewSheet)doc.GetElement(port.SheetId));
        if (sheets is not null && port is null && new[] { "title_block", "center_mm" }.FirstOrDefault(f => !sheets.Has(f)) is { } lacks)
            throw new Refusal("bad_args", $"The sample is not on a sheet, there is nothing to take from: {sheets.Spec(lacks).Title}", sheets.Where(lacks));
        var centre = sheets is null ? null : sheets.Has("center_mm") ? sheets.Json["center_mm"] : Plan.Point(SheetViewKind.Centre(port!));

        foreach (var level in levels)
        {
            (string, object)[] words = [("level", level.Name), ("elevation", Pattern.Height(level)), ("n", levels.IndexOf(level) + 1)];
            var values = sample.DeepClone().AsObject();
            (values["name"], values["level"]) = (Pattern.Fill(pattern, a.Where("name"), words), level.UniqueId);
            PlanKind.Moved(like, storeys, level, values);
            if (values["underlay"] is JsonObject under && !Shift(work, storeys, under, storeys.Between(own, level)))
            {
                values["underlay"] = null;
                also.Add($"'{values["name"]}' has no underlay: level '{level.Name}' has no such neighboring level");
            }
            var plan = changed.There(values);
            if (plan is null)
            {
                bool there = work.Find(values["name"]!.ToString(), typeof(ViewPlan), kind.Is) is not null;
                var step = new JobStep($"{kind.Name}.create", values);
                yield return step;
                plan = (View)doc.GetElement(step.Element);
                // What a person has written in a plan that was there stays.
                if (!there)
                {
                    foreach (var more in rest.Steps(plan, title is null ? null : Pattern.Fill(title, a.Where("title"), words))) yield return more;
                    if (upon.Count > 0)
                    {
                        var change = upon.DeepClone().AsObject();
                        change["id"] = plan.UniqueId;
                        yield return new($"{kind.Name}.change", change);
                    }
                }
            }
            if (made is null) continue;
            if (Layout.SheetOf(doc, plan.Id) is { } stands) { also.Add($"'{plan.Name}' is already on sheet {stands.SheetNumber}"); continue; }
            var sheet = made.Next("{view}", [("view", plan.Name), .. words.SkipLast(1)]);
            yield return sheet;
            yield return new("sheet_view.create", new() { ["sheet"] = Look.Uid(work, sheet.Element), ["view"] = plan.UniqueId, ["center_mm"] = centre!.DeepClone() });
        }
        rest.Tell(also);
    }

    /// <summary>The title of the sample tells its own floor. One that does not cannot be right on another.</summary>
    static string? Titled(ViewPlan like, Args a, List<string> also)
    {
        if (a.TextOr("title") is { } named) return named;
        if (like.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString() is not { Length: > 0 } title) return null;
        var pattern = Pattern.Of(title, like.GenLevel, out _);
        if (pattern is null) also.Add($"The title on the sheet was not repeated from the sample: in '{title}' it cannot be told what in it is about the floor. Say in title what it must be, for example 'Plan at el. {{elevation}}'");
        return pattern;
    }

    /// <summary>
    /// What a plan has besides the fields of its command: parameters of the project, by which the browser sorts views, some
    /// built-in ones, the colouring. All of it goes over to a plan just made, and what does not is named.
    /// </summary>
    sealed class Rest(Work work, ViewPlan like)
    {
        static readonly BuiltInParameter[] Kept =
        [
            BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP, BuiltInParameter.COLOR_SCHEME_LOCATION, BuiltInParameter.VIEW_SHOW_HIDDEN_LINES, BuiltInParameter.VIEW_PARTS_VISIBILITY,
            BuiltInParameter.VIEW_BACK_CLIPPING, BuiltInParameter.VIEW_SLANTED_COLUMN_SYMBOL_OFFSET, BuiltInParameter.VIEW_ANALYSIS_DISPLAY_STYLE,
        ];
        readonly HashSet<string> told = [], left = [];

        public IEnumerable<JobStep> Steps(View plan, string? title)
        {
            var values = new JsonArray();
            foreach (var p in like.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && (p.Id.Value > 0 || Kept.Contains((BuiltInParameter)p.Id.Value))).DistinctBy(p => p.Id))
            {
                // What the new plan has already is not asked for, and an empty value tells nothing.
                if (p.Value() is not { } value || value is "" || plan.get_Parameter(p.Definition) is not { } there || there.Has(value)) continue;
                var asked = Asked(p);
                (asked is null ? left : told).Add(p.Definition.Name);
                if (asked is not null) values.Add((JsonNode)asked);
            }
            if (title is not null) values.Add((JsonNode)new JsonObject { ["param"] = nameof(BuiltInParameter.VIEW_DESCRIPTION), ["text"] = title });
            if (values.Count > 0) yield return new("element.set", new() { ["elements"] = new JsonArray(new JsonObject { ["element"] = plan.UniqueId }), ["values"] = values });
            foreach (var category in like.SupportedColorFillCategoryIds())
            {
                if (work.Doc.GetElement(like.GetColorFillSchemeId(category)) is not ColorFillScheme scheme || plan.GetColorFillSchemeId(category) == scheme.Id) continue;
                told.Add($"color scheme '{scheme.Name}'");
                yield return new("color_scheme.apply", new() { ["view"] = plan.UniqueId, ["scheme"] = scheme.UniqueId });
            }
        }

        /// <summary>The value in the words of element.set, or null when it cannot be told so.</summary>
        JsonObject? Asked(Parameter p)
        {
            var (name, data) = (p.Id.Value < 0 ? ((BuiltInParameter)p.Id.Value).ToString() : p.Definition.Name, p.Definition.GetDataType());
            if (Measure.Find(like, name).Count != 1) return null;
            var value = new JsonObject { ["param"] = name };
            switch (p.StorageType)
            {
                case StorageType.String: value["text"] = p.AsString(); return value;
                case StorageType.Integer when Measure.IsYesNo(p): value["yes"] = p.AsInteger() == 1; return value;
                case StorageType.Integer: value["number"] = p.AsInteger(); return value;
                case StorageType.Double when Measure.LabelOf(data) is { } unit:
                    value["number"] = Measure.Out(data, p.AsDouble());
                    if (unit.Length > 0) value["unit"] = unit;
                    return value;
                case StorageType.ElementId when Look.Uid(work, p.AsElementId()) is { } to: value["ref"] = to; return value;
                default: return null;
            }
        }

        public void Tell(List<string> also)
        {
            if (told.Count > 0) also.Add($"This was also repeated from the sample: {string.Join(", ", told)}");
            if (left.Count > 0) also.Add($"Not repeated from the sample: {string.Join(", ", left)}. Enter them in the plans yourself");
        }
    }

    static Level LevelOf(Work work, string text, string at) => work.Find(text, typeof(Level), at: at) as Level
        ?? throw new Refusal("not_found", $"There is no level '{text}' in the model{Work.Like(new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Select(l => l.Name), text)}", at);

    /// <summary>What lies one storey below the sample lies one storey below its repetition too.</summary>
    static bool Shift(Work work, Storeys storeys, JsonObject under, int by)
    {
        foreach (var field in new[] { "from", "to" })
        {
            if (under[field] is not { } uid) continue;
            if (storeys.By((Level)work.ByUid(uid.ToString())!, by) is not { } level) return false;
            under[field] = level.UniqueId;
        }
        return true;
    }

    /// <summary>All that is told of the element, as it may be asked for again. What only words can tell is left out and named.</summary>
    static JsonObject Repeated(Work work, ElementKind kind, View e, List<string> also)
    {
        // What its template sets, the same template sets there.
        var (read, values) = (Template.Own(e, kind.ReadBack(work, e)), new JsonObject());
        // The scope box goes over by itself, turns the new plan the same way and crops it. A plan with a crop of its own would not take it.
        if (Crops.Box(e) is not null) foreach (var given in new[] { "north", "crop_mm", Crops.Contour.Name }) read.Remove(given);
        bool Told(string name) => kind.Fields.FirstOrDefault(f => f.Name == name) is { } f && read[name] is { } value && !f.IsWords(value);
        foreach (var f in kind.Fields)
        {
            if (!read.TryGetPropertyValue(f.Name, out var value) || value is null && !f.None) continue;
            if (!f.IsWords(value)) values[f.Name] = value?.DeepClone();
            // Some things are told in two ways, and one of them is enough.
            else if (f.Of?.Split(' ').Any(Told) != true) also.Add($"Not repeated from the sample: {f.Title} — {value}");
        }
        return values;
    }
}

/// <summary>Elevations of the walls of rooms, a view for each wall.</summary>
sealed class RoomViewsJob : Job
{
    static readonly string[] Same = ["type", "scale", "detail", "style", "template"];
    /// <summary>Letters that the axes of a building go by: those that look like a digit or are hard to tell apart are left out.</summary>
    const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";

    public override string Name => "job.room_views";
    public override string Title => "Interior elevations of room walls: a view per wall from corner to corner and tags in the room, straight onto sheets too";
    public override string Synonyms => "room interior elevations, room elevation, bathroom elevations, kitchen elevations, room walls on a drawing, interior elevations, wall elevations, "
        + "room elevations, elevations by room, views of room walls, look at room walls, wall tile layout, wall elevations of a room";
    public override Field[] Fields =>
    [
        new("rooms", Kind.Texts, "Rooms: numbers from the plan or uid") { Optional = true },
        Field.Ref<Level>("level", "Or all rooms of this level") with { Optional = true },
        new("name", Kind.Text, "View names: {room} is the room number, {name} its name, {side} the wall number clockwise from the northern one, {letter} the same as a letter")
        {
            Optional = true, Otherwise = "Elevation {room}, wall {side}",
        },
        .. ElementKind.Of("facade_view").Fields.Where(f => Same.Contains(f.Name)),
        Field.Mm("ahead_mm", "How far in front of the wall the viewer stands: what is closer to them does not get into the view", 50, 1e5) with { Optional = true, Otherwise = 800 },
        Field.Mm("bottom_mm", "Bottom of the view from the room level; not named: the floor") with { Optional = true },
        Field.Mm("top_mm", "Top of the view from the room level; not named: the top of the room, but not above the next level") with { Optional = true },
        Field.Mm("pier_mm", "Projections and niches no deeper than this are included in the elevation of their wall", 0, 1e4) with { Optional = true, Otherwise = 600 },
        Field.Mm("min_side_mm", "Do not elevate walls shorter than this", 10) with { Optional = true, Otherwise = 500 },
        new("sheets", Kind.Group, "Lay out the elevations on sheets, each room starting a new row")
        {
            Optional = true, Item = Layout.Fields("Sheet names: {group} is the rooms on the sheet, {n} the number, {k} the sequence count. Usually 'Wall elevations. {group}'"),
        },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, groups, changed) = (work.Doc, new List<(string Title, List<View> Views)>(), new Changed(work, "facade_view", also));
        foreach (var room in Rooms(work, a))
        {
            var called = room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString();
            var sides = Walls(room, a, out var open);
            if (open > 0) also.Add($"{room.Number} {called}: sides without a wall: {open}, there are no elevations of them");
            if (sides.Count == 0) { also.Add($"{room.Number} {called}: nothing to elevate"); continue; }
            if (room.Level.FindAssociatedPlanViewId() == ElementId.InvalidElementId) also.Add($"Level '{room.Level.Name}' has no plan: the elevation marks will not be seen until it is created");
            double zero = room.Level.ProjectElevation, floor = zero + room.BaseOffset, bottom = a.Has("bottom_mm") ? zero + a.Number("bottom_mm").Ft() : floor;
            double top = a.Has("top_mm") ? zero + a.Number("top_mm").Ft() : new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.ProjectElevation).Where(z => z > floor + 1000.0.Ft())
                .Append(floor + room.UnboundedHeight).Min();
            var (marks, views) = (new Marks(room, floor, Common.ScaleOf(work, a)), new List<View>());
            foreach (var (side, i) in sides.Select((s, i) => (s, i)))
            {
                // From what stands out of the wall furthest, such as a pier.
                var away = side.Inward * (side.Near - side.To.DotProduct(side.Inward) + side.Free);
                var values = new JsonObject
                {
                    ["name"] = Pattern.Fill(a.Text("name"), a.Where("name"), ("room", room.Number), ("name", called), ("side", i + 1), ("letter", i < Letters.Length ? Letters[i].ToString() : $"{Letters[i % Letters.Length]}{i / Letters.Length}")),
                    ["start_mm"] = Plan.Point(side.To + away), ["end_mm"] = Plan.Point(side.From + away), ["depth_mm"] = (side.Free + side.Near - side.Far + side.Thick).Mm(),
                    ["bottom_mm"] = bottom.Mm(), ["top_mm"] = top.Mm(), ["mark_mm"] = Plan.Point(marks.For(side.Inward)),
                };
                foreach (var field in Same) if (a.Names(field)) values[field] = a.Json[field]?.DeepClone();
                if (changed.There(values) is { } there) { views.Add(there); continue; }
                var step = new JobStep("facade_view.create", values);
                yield return step;
                views.Add((View)doc.GetElement(step.Element));
            }
            groups.Add(($"{room.Number} {called}", views));
        }
        if (a.Group("sheets") is { } sheets)
            foreach (var step in Layout.Steps(work, sheets, groups, "Wall elevations. {group}", also)) yield return step;
    }

    /// <summary>The rooms that a request names, or all of the level that it names.</summary>
    public static List<Room> Rooms(Work work, Args a)
    {
        var all = new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Location is LocationPoint).ToList();
        List<Room> rooms;
        if (a.Names("rooms")) rooms = a.Texts("rooms").Select((text, i) => RoomOf(work, all, text, $"{a.Where("rooms")}[{i}]")).DistinctBy(r => r.Id).ToList();
        else
        {
            if (!a.Has("level")) throw new Refusal("bad_args", "It is not said which rooms: name them (rooms) or the level (level)", a.Where("rooms"));
            var level = work.Get<Level>(a, "level");
            rooms = all.Where(r => r.LevelId == level.Id && r.Area > 0 && Stage.Of(r)?.Id == work.Stage.Phase.Id).OrderBy(r => Pattern.Ordered(r.Number), StringComparer.Ordinal).ToList();
            if (rooms.Count == 0) throw new Refusal("not_found", $"There are no rooms on level '{level.Name}' in phase '{work.Stage.Phase.Name}'", a.Where("level"));
        }
        return rooms;
    }

    static Room RoomOf(Work work, List<Room> all, string text, string at)
    {
        List<Room> found = (work.ById(text) ?? work.ByUid(text)) is Room known ? [known] : all.Where(r => Work.Same(r.Number, text)).ToList();
        if (found.Count > 1 && found.Where(r => Stage.Of(r)?.Id == work.Stage.Phase.Id).ToList() is { Count: 1 } now) found = now;
        return found switch
        {
            [var room] => room.Area > 0 ? room : throw new Refusal("not_enclosed", $"Room '{text}' is not enclosed: it has no walls", at),
            [] => throw new Refusal("not_found", $"There is no room with number '{text}'{Work.Like(all.Select(r => $"{r.Number}"), text)}", at),
            _ => throw new Refusal("ambiguous", $"There are several rooms with number '{text}': {string.Join("; ", found.Take(5).Select(r => $"{r.Name}, {r.Level.Name} ({r.UniqueId})"))}. Name the uid", at),
        };
    }

    /// <summary>
    /// A wall of the room from corner to corner. The room lies on the left of its outline, so who looks at the wall has
    /// its end on the left. Near and Far are the offsets of its faces towards the room, Free is how far from the nearest
    /// of them one can stand, Thick is what has to be seen behind.
    /// </summary>
    sealed record Side(XYZ From, XYZ To, double Near, double Far, double Thick, bool Walled)
    {
        public double Free { get; init; }
        public XYZ Along => (To - From).Normalize();
        public XYZ Inward => XYZ.BasisZ.CrossProduct(Along);
        public double Length => From.DistanceTo(To);

        /// <summary>One wall with a step between its parts, seen from corner to corner.</summary>
        public Side With(Side next) => new(From, From + Along * (next.To - From).DotProduct(Along), Math.Max(Near, next.Near), Math.Min(Far, next.Far), Math.Max(Thick, next.Thick), Walled || next.Walled);
    }

    static List<Side> Walls(Room room, Args a, out int open)
    {
        double ahead = a.Number("ahead_mm").Ft(), pier = a.Number("pier_mm").Ft(), least = a.Number("min_side_mm").Ft();
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        // The outer outline is the longest way round; the others are columns inside.
        var outline = room.GetBoundarySegments(options).Select(loop => loop.Select(s => (Curve: s.GetCurve(), By: room.Document.GetElement(s.ElementId))).ToList()).MaxBy(loop => loop.Sum(s => s.Curve.Length))!;
        var points = outline.SelectMany(s => s.Curve.Tessellate().SkipLast(1)).Select(Plan.Down).ToList();
        double Turn(XYZ p, XYZ q) => p.X * q.Y - p.Y * q.X;
        if (points.Select((p, i) => Turn(p, points[(i + 1) % points.Count])).Sum() < 0)
        {
            points.Reverse();
            outline = outline.Select(s => (Curve: s.Curve.CreateReversed(), s.By)).Reverse().ToList();
        }

        var sides = outline.Where(s => s.Curve.Length > 1e-3).Select(s =>
        {
            XYZ from = Plan.Down(s.Curve.GetEndPoint(0)), to = Plan.Down(s.Curve.GetEndPoint(1)), inward = XYZ.BasisZ.CrossProduct((to - from).Normalize());
            var off = s.Curve.Tessellate().Select(p => p.DotProduct(inward)).ToList();
            return new Side(from, to, off.Max(), off.Min(), s.By is Wall wall ? wall.Width : 100.0.Ft(), s.By is not CurveElement);
        }).ToList();
        while (Joined(sides, pier)) { }
        open = sides.Count(s => !s.Walled && s.Length >= least);

        // Clockwise as one turns round in the room, from the wall that is seen when looking north.
        var seen = sides.Where(s => s.Walled && s.Length >= least).Reverse().ToList();
        if (seen.Count == 0) return seen;
        int north = seen.Select((s, i) => (Up: -Math.Round(s.Inward.Y, 3), s.Length, i)).OrderByDescending(x => x.Up).ThenByDescending(x => x.Length).First().i;
        return [.. seen.Skip(north).Concat(seen.Take(north)).Select(s => s with { Free = Math.Min(ahead, 0.9 * Room(s)) })];

        // How far it is from the wall to what stands opposite.
        double Room(Side s)
        {
            var nearest = double.MaxValue;
            foreach (var share in new[] { 0.05, 0.25, 0.5, 0.75, 0.95 })
            {
                var at = s.From + s.Along * (s.Length * share);
                var start = at + s.Inward * (s.Near - at.DotProduct(s.Inward));
                for (int i = 0; i < points.Count; i++)
                {
                    XYZ p = points[i] - start, q = points[(i + 1) % points.Count] - start;
                    double x = p.DotProduct(s.Along), y = q.DotProduct(s.Along);
                    if (x * y > 0 || Math.Abs(x - y) < 1e-9) continue;
                    var far = p.DotProduct(s.Inward) + (q - p).DotProduct(s.Inward) * x / (x - y);
                    if (far > 1e-3) nearest = Math.Min(nearest, far);
                }
            }
            return nearest;
        }
    }

    /// <summary>Puts together two parts of one wall that follow each other, or have only a step between them. False when there are none left.</summary>
    static bool Joined(List<Side> sides, double pier)
    {
        for (int i = 0; i < sides.Count && sides.Count > 2; i++)
        {
            Side a = sides[i], step = sides[(i + 1) % sides.Count], b = sides[(i + 2) % sides.Count];
            bool One(Side other) => Draw.Same(a.Along, other.Along) && Math.Max(a.Near, other.Near) - Math.Min(a.Far, other.Far) <= pier + 1e-6 && a.Walled == other.Walled;
            if (One(step)) { Put(a.With(step), step); return true; }
            if (step.Length <= pier + 1e-6 && Math.Abs(step.Along.DotProduct(a.Along)) < 0.1 && One(b) && b != a) { Put(a.With(b), step, b); return true; }

            void Put(Side whole, params Side[] gone)
            {
                sides[i] = whole;
                foreach (var g in gone) sides.Remove(g);
            }
        }
        return false;
    }

    /// <summary>
    /// The marks of the room. One of them holds four views a quarter of a turn apart, so a wall that needs a taken place or
    /// another turn gets a mark beside the first one.
    /// </summary>
    sealed class Marks(Room room, double floor, double scale)
    {
        readonly List<(XYZ At, double Turn, HashSet<int> Taken)> all = [];

        public XYZ For(XYZ toViewer)
        {
            var angle = (Math.Atan2(toViewer.Y, toViewer.X) * 180 / Math.PI + 360) % 360;
            var (quarter, turn) = ((int)(angle / 90), angle % 90);
            if (90 - turn < 0.01) (quarter, turn) = ((quarter + 1) % 4, 0);
            foreach (var mark in all) if (Math.Abs(mark.Turn - turn) < 0.01 && mark.Taken.Add(quarter)) return mark.At;
            all.Add((Place(), turn, [quarter]));
            return all[^1].At;
        }

        XYZ Place()
        {
            var (centre, step) = (Plan.Down(((LocationPoint)room.Location).Point), (15 * scale).Ft());
            // Round the first one, ring by ring.
            for (int ring = 0; ring < 4; ring++)
                for (int x = -ring; x <= ring; x++)
                    for (int y = -ring; y <= ring; y++)
                        if (Math.Max(Math.Abs(x), Math.Abs(y)) == ring && centre + new XYZ(x * step, y * step, 0) is var at && all.All(m => !Plan.Near(m.At, at)) && room.IsPointInRoom(new(at.X, at.Y, floor + 1))) return at;
            return centre;
        }
    }
}
