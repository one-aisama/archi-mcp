using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A table made out of the bars of the model, to be put on a sheet beside the drawings.</summary>
abstract class RebarTableJob : Job
{
    protected static readonly Field Called = new("name", Kind.Text, "Table name in the project");

    protected static string MarkOf(Element bar) => bar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOST_MARK)?.AsString() ?? "";
    protected static RebarBarType TypeOf(Element bar) => (RebarBarType)bar.Document.GetElement(bar.GetTypeId());

    protected static List<Element> Bars(Work work) => new FilteredElementCollector(work.Doc)
        .WherePasses(new LogicalOrFilter(new ElementClassFilter(typeof(Rebar)), new ElementClassFilter(typeof(RebarInSystem)))).Where(work.Stage.Has).ToList();

    /// <summary>The table that is already there under this name.</summary>
    protected static ViewSchedule? There(Work work, Args a, Func<ViewSchedule, bool> fits, string what)
    {
        var there = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => !v.IsTemplate && v.Name == a.Text("name"));
        return there is null || fits(there) ? there : throw new Refusal("exists_different", $"'{there.Name}' is already another schedule, not {what}. Name the table differently", a.Where("name"));
    }

    protected static JobStep Step(Args a, string command, JsonObject values)
    {
        if (a.Flag("over_hand_changes") && !command.EndsWith(".create", StringComparison.Ordinal)) values["over_hand_changes"] = true;
        return new(command, values);
    }

    /// <summary>C2 goes before C10.</summary>
    protected static string Natural(string text) => Regex.Replace(text, @"\d+", m => m.Value.PadLeft(9, '0'));
}

/// <summary>Bent bars by their numbers, each with its sketch. Revit draws the sketches out of the bars, so the table follows the model by itself.</summary>
sealed class RebarBendsJob : RebarTableJob
{
    /// <summary>Revit takes no more conditions in one table.</summary>
    const int MostFilters = 8;

    public override string Name => "job.rebar_bends";
    public override string Title => "Bar bending schedule: position number and sketch of a bent bar with segment lengths. Follows the model, ready for a sheet (sheet_table.create)";
    public override string Synonyms => "bar bending schedule, BBS, bending table, bend schedule, bent bar sketches, bar sketches on sheet, stirrup sketch with dimensions";
    public override Field[] Fields =>
    [
        Called, new("title", Kind.Text, "Caption above the table, if not the name") { Optional = true },
        new("mark", Kind.Text, "Only reinforcement of concrete elements with this mark. If not named, all") { Optional = true },
        new("straight", Kind.Bool, "Straight bars too") { Optional = true, Otherwise = false }, Field.Mm("sketch_mm", "Width of the sketch column", 20, 500) with { Optional = true, Otherwise = 70 },
        Field.Mm("row_mm", "Height of the rows with sketches", 5, 200) with { Optional = true, Otherwise = 25 }, new("hook_lengths", Kind.Bool, "Hook lengths on the sketches") { Optional = true, Otherwise = true },
        new("bends", Kind.Bool, "Bend radii on the sketches") { Optional = true, Otherwise = false },
        Field.Ref<DimensionType>("numbers", "Linear dimension type the lengths are written with. If not named, the usual one, without 'mm'", t => t is DimensionType { StyleType: DimensionStyleType.Linear })
            with { Optional = true }, OverHand,
    ];

    static bool IsStraight(Element bar) => Rod.In(bar).FirstOrDefault() is not { } rod || rod.Curves.Count == 1 && rod.Curves[0] is Line;
    static ElementId ShapeOf(Element bar) => bar.get_Parameter(BuiltInParameter.REBAR_SHAPE)?.AsElementId() ?? ElementId.InvalidElementId;
    static string Number(Element bar, BuiltInParameter name) => bar.get_Parameter(name) is { } p ? p.AsValueString() ?? p.AsString() ?? "" : "";

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, mark, all) = (work.Doc, a.TextOr("mark"), a.Flag("straight"));
        var bars = Bars(work).Where(b => mark is null || MarkOf(b) == mark).ToList();
        if (bars.Count == 0) throw new Refusal("not_found", mark is null ? "There is not a single bar in the file" : $"Elements with mark '{mark}' have no reinforcement", a.Where(mark is null ? "name" : "mark"));
        var shapes = bars.GroupBy(ShapeOf).Select(g => (Shape: doc.GetElement(g.Key) as RebarShape, Straight: g.All(IsStraight), Some: g.Any(IsStraight))).Where(s => s.Shape is not null).ToList();
        if (!all && shapes.All(s => s.Straight)) throw new Refusal("not_found", "There are no bent bars, all are straight. If those are needed too: straight: true", a.At);
        var straight = all ? [] : shapes.Where(s => s.Straight).Select(s => s.Shape!).ToList();
        if (!all && shapes.Where(s => s.Some && !s.Straight).Select(s => $"'{s.Shape!.Name}'").ToList() is { Count: > 0 } mixed)
            also.Add($"Under one shape {string.Join(", ", mixed)} the project has both bent and straight bars: the straight ones of this shape got into the table too");
        if (straight.Count > MostFilters - 1)
        {
            also.Add($"Straight shapes in the project: {straight.Count}, and a table has no more than {MostFilters} filters: some straight bars remained in it");
            straight = straight.Take(MostFilters - 1).ToList();
        }

        static string Label(BuiltInParameter p) => LabelUtils.GetLabelFor(p);
        JsonArray Only() => [.. (mark is null ? [] : new[] { new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_ELEM_HOST_MARK), ["rule"] = "equals", ["value"] = mark } })
            .Concat(straight.Select(s => new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_SHAPE), ["rule"] = "not_equals", ["value"] = s.UniqueId }))];
        var parts = bars.Select(b => Number(b, BuiltInParameter.NUMBER_PARTITION_PARAM)).Distinct().Count() > 1;
        var there = There(work, a, v => v.Definition.CategoryId == new ElementId(BuiltInCategory.OST_Rebar), "of rebar");
        if (there is null)
        {
            JsonObject Column(BuiltInParameter field, string heading, double width, bool hidden = false) =>
                new() { ["field"] = field.ToString(), ["heading"] = heading, ["width_mm"] = width, ["align"] = "center", ["hidden"] = hidden };
            var values = new JsonObject
            {
                ["name"] = a.Text("name"), ["category"] = "OST_Rebar",
                ["fields"] = new JsonArray(Column(BuiltInParameter.NUMBER_PARTITION_PARAM, "Partition", 25, !parts), Column(BuiltInParameter.REBAR_NUMBER, "Pos.", 15),
                    Column(BuiltInParameter.REBAR_SHAPE, "Shape", 15, true), Column(BuiltInParameter.REBAR_ELEM_HOST_MARK, "Element mark", 25, true)),
                ["filters"] = Only(), ["itemized"] = false,
                ["sorting"] = new JsonArray(new[] { BuiltInParameter.NUMBER_PARTITION_PARAM, BuiltInParameter.REBAR_NUMBER }.Select(p => (JsonNode)new JsonObject { ["field"] = Label(p) }).ToArray()),
            };
            if (a.TextOr("title") is { } title) values["title"] = title;
            yield return Step(a, "schedule.create", values);
        }
        else
        {
            var kept = there.Definition.GetFilters().Where(f => f.FilterType == ScheduleFilterType.NotEqual && f.IsElementIdValue).Select(f => f.GetElementIdValue()).ToHashSet();
            if (straight.Any(s => !kept.Contains(s.Id))) yield return Step(a, "schedule.change", new() { ["id"] = there.UniqueId, ["filters"] = Only() });
        }
        var sketch = new JsonObject
            { ["schedule"] = a.Text("name"), ["width_mm"] = a.Number("sketch_mm"), ["row_mm"] = a.Number("row_mm"), ["hook_lengths"] = a.Flag("hook_lengths"), ["bends"] = a.Flag("bends") };
        if (a.TextOr("numbers") is { } numbers) sketch["numbers"] = numbers;
        yield return Step(a, "schedule.bar_sketch", sketch);

        var told = bars.Where(b => all || !straight.Any(s => s.Id == ShapeOf(b))).GroupBy(b => (Part: Number(b, BuiltInParameter.NUMBER_PARTITION_PARAM), Of: Number(b, BuiltInParameter.REBAR_NUMBER)))
            .OrderBy(g => g.Key.Part, StringComparer.CurrentCulture).ThenBy(g => Natural(g.Key.Of), StringComparer.Ordinal).ToList();
        if (told.Any(g => g.Key.Of.Length == 0)) also.Add("Revit has not yet assigned a position number to some bars: their rows in the table have no number");
        yield return new(new JsonObject
        {
            ["positions"] = new JsonArray(told.Take(200).Select(g =>
            {
                var o = new JsonObject { ["number"] = g.Key.Of, ["type"] = TypeOf(g.First()).Name, ["shape"] = doc.GetElement(ShapeOf(g.First()))?.Name };
                if (parts) o["partition"] = g.Key.Part;
                return (JsonNode)o;
            }).ToArray()),
            ["positions_total"] = told.Count,
        });
    }
}

/// <summary>
/// How much steel the elements take, in the form of drawings: classes and diameters go in columns, and Revit has no such tables. So the table is
/// written out as texts, and asked again the job brings it up to date.
/// </summary>
sealed class RebarSteelJob : RebarTableJob
{
    const double MarkWide = 35, ColumnWide = 15;

    public override string Name => "job.rebar_steel";
    public override string Title => "Steel consumption schedule as on reinforced concrete drawing sheets: element marks as rows, grades and diameters as columns, totals. Ready for a sheet (sheet_table.create), updated by repeating";
    public override string Synonyms => "steel consumption, steel consumption per element, steel takeoff by grades and diameters, rebar mass per element, steel consumption table, "
        + "reinforcement weight table, steel take-off by diameter";
    public override Field[] Fields =>
    [
        Called, new("title", Kind.Text, "First row of the table; null: without it") { Optional = true, None = true, Otherwise = "Steel consumption schedule, kg" },
        new("marks", Kind.Texts, "Only elements with these marks. If not named, all that have reinforcement") { Optional = true },
        new("classes", Kind.List, "Steel grades in order. If not named, the grade is taken from the name of the bar type or its material, for example '12 A500C'")
        {
            Optional = true,
            Item =
            [
                new("class", Kind.Text, "Grade as it is written in the table"),
                new("types", Kind.Texts, "Bar types of this grade. If not named, those that have it in their name or material") { Optional = true },
                new("standard", Kind.Text, "Standard for this steel, a line under the grade") { Optional = true },
            ],
        },
        new("digits", Kind.Number, "Decimal places") { Optional = true, Whole = true, Min = 0, Max = 3, Otherwise = 1 },
        Field.Mm("mark_mm", $"Width of the column with marks. If not named, {MarkWide}, and wider if the marks do not fit", 5, 500) with { Optional = true },
        Field.Mm("column_mm", $"Width of the columns with masses. If not named, {ColumnWide}, and wider where the texts do not fit", 5, 200) with { Optional = true },
        Field.Mm("row_mm", "Row height", 2, 100) with { Optional = true, Otherwise = 8 },
        Field.Ref<TextNoteType>("text_type", "Text type: font and letter height") with { Optional = true }, OverHand,
    ];

    /// <summary>The same class is written in Latin letters and in Russian ones that look like them: it is compared in the Latin ones.</summary>
    static string Plain(string text) => string.Concat(text.ToUpperInvariant().Select(c => Localized.LookAlikeLetters.IndexOf(c) is >= 0 and var i ? Localized.LatinLetters[i] : c));

    static string? ClassIn(string? text) =>
        text is not null && Regex.Match(text, @"(?<![\p{L}\d])(\p{L}{1,2}-?\d{3,4}\p{L}{0,3}|[A\u0410]-?(III|II|IV|I|V))(?![\p{L}\d])") is { Success: true } m ? m.Value : null;
    static int Strength(string name) => Regex.Match(name, @"\d+") is { Success: true } m ? int.Parse(m.Value, CultureInfo.InvariantCulture) : 0;

    /// <summary>The class of steel of every type used, with its place in the table.</summary>
    static Dictionary<ElementId, int> Classes(Work work, Args a, List<RebarBarType> types, List<string> names)
    {
        string? Material(RebarBarType t) => work.Doc.GetElement(t.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.Name;
        var of = new Dictionary<ElementId, int>();
        var asked = a.List("classes");
        names.AddRange(asked.Select(c => c.Text("class")));
        foreach (var (c, i) in asked.Select((c, i) => (c, i)))
            foreach (var (name, n) in c.Texts("types").Select((t, n) => (t, n)))
            {
                var type = work.Find(name, typeof(RebarBarType), at: $"{c.Where("types")}[{n}]") ?? throw new Refusal("not_found", $"There is no bar type '{name}' in the project", $"{c.Where("types")}[{n}]");
                if (!of.TryAdd(type.Id, i)) throw new Refusal("bad_args", $"Type '{type.Name}' is named twice", $"{c.Where("types")}[{n}]");
            }
        foreach (var t in types.Where(t => !of.ContainsKey(t.Id)))
        {
            var place = Array.FindIndex(asked, c => !c.Has("types") && new[] { t.Name, Material(t) }.Any(text => text is not null && Plain(text).Contains(Plain(c.Text("class")))));
            if (place < 0 && asked.Length == 0 && (ClassIn(t.Name) ?? ClassIn(Material(t))) is { } own)
            {
                place = names.FindIndex(n => Plain(n) == Plain(own));
                if (place < 0) { place = names.Count; names.Add(own); }
            }
            if (place >= 0) of[t.Id] = place;
        }
        if (types.Where(t => !of.ContainsKey(t.Id)).Select(t => $"'{t.Name}'").ToList() is { Count: > 0 } unknown)
            throw new Refusal("bad_args", $"Cannot tell what steel grade these types are: {string.Join(", ", unknown)}. Name it: classes [{{class, types}}]", a.Where("classes"));
        return of;
    }

    /// <summary>What one element takes, or several of them together: kilogrammes by the class and the diameter.</summary>
    sealed class Taken(IEnumerable<((int Class, double Mm) Of, double Kg)> parts, int digits)
    {
        readonly Dictionary<(int, double), double> all = parts.GroupBy(p => p.Of).ToDictionary(g => g.Key, g => Math.Round(g.Sum(p => p.Kg), digits, MidpointRounding.AwayFromZero));
        public double this[(int, double) of] => all.GetValueOrDefault(of);
        public double Sum => all.Values.Sum();
        public bool Same(Taken other) => all.Where(p => p.Value > 0).ToHashSet().SetEquals(other.all.Where(p => p.Value > 0));
        public IEnumerable<((int, double) Of, double Kg)> Times(int count) => all.Select(p => (p.Key, p.Value * count));
    }

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, only, digits) = (work.Doc, a.Texts("marks"), a.Whole("digits", 1));
        var bars = Bars(work).Where(b => only.Length == 0 || only.Contains(MarkOf(b))).ToList();
        foreach (var (mark, i) in only.Select((m, i) => (m, i)))
            if (bars.All(b => MarkOf(b) != mark)) throw new Refusal("not_found", $"Elements with mark '{mark}' have no reinforcement", $"{a.Where("marks")}[{i}]");
        if (bars.Count == 0) throw new Refusal("not_found", "There is not a single bar in the file", a.At);
        var types = bars.Select(TypeOf).DistinctBy(t => t.Id).OrderBy(t => ClassIn(t.Name) is { } c ? Strength(c) : 0).ThenBy(t => t.BarNominalDiameter).ToList();
        if (types.Where(t => Weight.PerMetre(t) is null).Select(t => $"'{t.Name}'").ToList() is { Count: > 0 } light)
            throw new Refusal("bad_args", $"Mass cannot be calculated: types {string.Join(", ", light)} have no material with density. Set it: rebar_type.change", a.At);
        var names = new List<string>();
        var classes = Classes(work, a, types, names);

        // Whoever adds up the numbers of the table has to come to its sums, so they are made of rounded ones.
        var hosts = bars.GroupBy(b => b is Rebar r ? r.GetHostId() : ((RebarInSystem)b).GetHostId()).Select(g => (Mark: MarkOf(g.First()), Takes: new Taken(g.Select(b =>
        {
            var type = TypeOf(b);
            var metres = (b is Rebar r ? r.TotalLength : ((RebarInSystem)b).TotalLength).Mm() / 1000;
            return ((classes[type.Id], Math.Round(type.BarNominalDiameter.Mm(), 1)), metres * Weight.PerMetre(type)!.Value);
        }), digits))).ToList();
        var rows = hosts.GroupBy(h => h.Mark).OrderBy(g => g.Key.Length == 0).ThenBy(g => Natural(g.Key), StringComparer.CurrentCulture).Select(g =>
        {
            var (count, first) = (g.Count(), g.First().Takes);
            var alike = g.Key.Length > 0 && g.All(h => h.Takes.Same(first));
            if (g.Key.Length == 0) also.Add($"Elements without a mark: {count}: in the table they are together in one row");
            else if (!alike) also.Add($"Elements with mark '{g.Key}' are reinforced differently, from {g.Min(h => h.Takes.Sum):0.#} to {g.Max(h => h.Takes.Sum):0.#} kg: the row has all {count} pcs together");
            return (g.Key, Label: g.Key.Length == 0 ? "No mark" : count == 1 ? g.Key : alike ? $"{g.Key} ({count} pcs)" : $"{g.Key} (all {count} pcs)",
                Count: count, Alike: alike, Takes: alike ? first : new Taken(g.SelectMany(h => h.Takes.Times(1)), digits));
        }).ToList();
        var whole = new Taken(rows.SelectMany(r => r.Takes.Times(r.Alike ? r.Count : 1)), digits);
        if (new FilteredElementCollector(doc).OfClass(typeof(FabricSheet)).GetElementCount() is > 0 and var sheets) also.Add($"Welded fabric sheets are not in the table, and there are {sheets} of them in the file");
        also.Add("The table is texts: if the reinforcement has changed, repeat the command and it will be updated");

        ViewSchedule? There() => RebarTableJob.There(work, a, v => ElementKind.For(v)?.Name == "free_table", "a free table");
        JsonObject Whole(Letters? letters) => Table(work, a, There(), names, rows.Select(r => (r.Label, r.Takes)).ToList(), hosts.Count > 1 ? whole : null, whole, digits, letters);
        Letters? Text() => a.TextOr("text_type") is not null ? new(work.Get<TextNoteType>(a, "text_type")) : There() is { } its ? new(doc.GetElement(its.TitleTextTypeId)) : null;
        if (There() is null)
        {
            // Which letters a new table gets is known only when it is there: till then it is too wide.
            var (first, known) = (Whole(Text()), Text() is not null);
            yield return Step(a, "free_table.create", first);
            if (!known) yield return Step(a, "free_table.change", Whole(Text()));
        }
        else yield return Step(a, "free_table.change", Whole(Text()));
        if (There() is { } ready) RebarLedger.Keep(work, ready, Name, "name", a.Json, a.At, Counted(work, a.Json));
        yield return new(new JsonObject
        {
            ["elements"] = new JsonArray(rows.Take(200).Select(r => (JsonNode)new JsonObject
                { ["mark"] = r.Key, ["count"] = r.Count, [r.Alike ? "kg_each" : "kg"] = Math.Round(r.Takes.Sum, digits) }).ToArray()),
            ["classes"] = new JsonArray(names.Select((n, i) => (JsonNode)new JsonObject
            {
                ["class"] = n, ["by_diameter"] = new JsonArray(Diameters(whole, i).Select(d => (JsonNode)new JsonObject { ["mm"] = d, ["kg"] = whole[(i, d)] }).ToArray()),
                ["kg"] = Math.Round(Diameters(whole, i).Sum(d => whole[(i, d)]), digits),
            }).ToArray()),
            ["kg"] = Math.Round(whole.Sum, digits),
        });
    }

    /// <summary>In short, what such a table is made of now: when it is something else, the table is out of date.</summary>
    /// <param name="request">What the job was asked by.</param>
    public static (string Digest, double Kg) Counted(Work work, JsonObject request)
    {
        var marks = request["marks"]?.AsArray().Select(m => m!.ToString()).ToHashSet() ?? [];
        var digits = request["digits"] is { } told ? int.Parse(told.ToString(), CultureInfo.InvariantCulture) : 1;
        var hosts = Bars(work).Where(b => marks.Count == 0 || marks.Contains(MarkOf(b))).GroupBy(Cage.HostOf).Select(g => (Mark: MarkOf(g.First()), By: g.GroupBy(b => b.GetTypeId()).OrderBy(t => t.Key.Value)
            .Select(t => (Type: t.Key, Kg: Math.Round(t.Sum(SteelRow.MetresOf) * (Weight.PerMetre(TypeOf(t.First())) ?? 0), digits, MidpointRounding.AwayFromZero))).ToList())).ToList();
        return (RebarLedger.Digest(hosts.Select(h => $"{h.Mark}: {string.Join(", ", h.By.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Type.Value} {t.Kg}")))}").Order(StringComparer.Ordinal)),
            Math.Round(hosts.Sum(h => h.By.Sum(t => t.Kg)), digits));
    }

    static List<double> Diameters(Taken whole, int of) => whole.Times(1).Where(p => p.Of.Item1 == of).Select(p => p.Of.Item2).Order().ToList();

    /// <summary>The heading by levels, the elements, and all of them together.</summary>
    static JsonObject Table(Work work, Args a, ViewSchedule? there, List<string> names, List<(string Label, Taken Takes)> elements, Taken? sum, Taken whole, int digits, Letters? letters)
    {
        var columns = names.Select((_, i) => i).Where(i => Diameters(whole, i).Count > 0).Select(i => (Class: i, Of: Diameters(whole, i))).ToList();
        var width = 2 + columns.Sum(c => c.Of.Count + 1);
        var (rows, merged) = (new List<(string[] Cells, string Align)>(), new List<(int Top, int Left, int Bottom, int Right)>());
        int Heading(params (int At, string Text)[] texts)
        {
            var cells = Enumerable.Repeat("", width).ToArray();
            foreach (var (at, text) in texts) cells[at] = text;
            rows.Add((cells, "c"));
            return rows.Count - 1;
        }
        void Merge(int top, int left, int bottom, int right) { if ((top, left) != (bottom, right)) merged.Add((top, left, bottom, right)); }

        if (a.TextOr("title") is { } title) Merge(Heading((0, title)), 0, 0, width - 1);
        var first = Heading((0, "Element mark"), (1, "Reinforcement products"));
        Merge(first, 1, first, width - 1);
        var second = Heading((1, "Reinforcement of grade"), (width - 1, "Total"));
        Merge(second, 1, second, width - 2);
        var starts = columns.Select((c, i) => 1 + columns.Take(i).Sum(b => b.Of.Count + 1)).ToList();
        var standards = a.List("classes").Select(c => c.TextOr("standard") ?? "").ToList();
        foreach (var texts in new[] { names, standards }.Where(t => t.Any(x => x.Length > 0)))
        {
            var row = Heading(columns.Select((c, i) => (starts[i], texts[c.Class])).ToArray());
            foreach (var (c, i) in columns.Select((c, i) => (c, i))) Merge(row, starts[i], row, starts[i] + c.Of.Count);
        }
        var last = Heading(columns.SelectMany((c, i) => c.Of.Select((d, k) => (starts[i] + k, $"Ø{d:0.#}")).Append((starts[i] + c.Of.Count, "Total"))).ToArray());
        Merge(first, 0, last, 0);
        Merge(second, width - 1, last, width - 1);

        var comma = work.Doc.GetUnits().DecimalSymbol == DecimalSymbol.Comma;
        string Kg(double value) => value == 0 ? "–" : value.ToString($"F{digits}", CultureInfo.InvariantCulture) is var text && comma ? text.Replace('.', ',') : text;
        foreach (var (label, takes) in sum is null ? elements : elements.Append(("Total", sum)))
            rows.Add(([label, .. columns.SelectMany(c => c.Of.Select(d => takes[(c.Class, d)]).ToList() is var its ? its.Append(its.Sum()) : []).Select(Kg), Kg(takes.Sum)], "lc"));

        double? Named(int column) => a.Has(column == 0 ? "mark_mm" : "column_mm") ? a.Number(column == 0 ? "mark_mm" : "column_mm") : null;
        var widths = Enumerable.Range(0, width).Select(c => Named(c) ?? (c == 0 ? MarkWide : ColumnWide)).ToArray();
        var written = new List<(string Text, List<int> Over)>();
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < width; c++)
                if (rows[r].Cells[c].Length > 0)
                    written.Add((rows[r].Cells[c], Enumerable.Range(c, merged.Where(m => m.Top == r && m.Left == c).Select(m => m.Right - c + 1).DefaultIfEmpty(1).Max()).ToList()));
        // What is written over several columns widens all of them alike, so the texts of single ones come first.
        foreach (var (said, over) in written.OrderBy(t => t.Over.Count))
        {
            var (free, lack) = (over.Where(c => Named(c) is null).ToList(), (letters?.Takes(said).Wide ?? 10 * said.Length) + FreeTableKind.Edges - over.Sum(c => widths[c]));
            if (lack > 0) foreach (var c in free) widths[c] += Math.Ceiling(lack / free.Count);
        }
        var values = new JsonObject
        {
            ["columns"] = new JsonArray(widths.Select(w => (JsonNode)new JsonObject { ["width_mm"] = w }).ToArray()),
            ["rows"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject
                { ["cells"] = new JsonArray(r.Cells.Select(c => (JsonNode)c).ToArray()), ["height_mm"] = a.Number("row_mm"), ["align"] = r.Align }).ToArray()),
            ["merged"] = new JsonArray(merged.Select(m => (JsonNode)new JsonObject
                { ["from"] = new JsonArray(m.Top + 1, m.Left + 1), ["to"] = new JsonArray(m.Bottom + 1, m.Right + 1) }).ToArray()),
        };
        if (there is null) values["name"] = a.Text("name"); else values["id"] = there.UniqueId;
        if (a.TextOr("text_type") is { } text) values["text_type"] = text;
        return values;
    }
}
