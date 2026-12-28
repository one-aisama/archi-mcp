using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// The schedule of bars by positions and how much steel every element takes. Revit has no mass of a bar and lets no program add a
/// calculated column, so the mass is counted here and written into a parameter of the bars; asked again, the job brings it up to date.
/// </summary>
sealed class RebarScheduleJob : Job
{
    public override string Name => "job.rebar_schedule";
    public override string Title => "Rebar schedule: positions with length, count and mass, steel consumption by elements; the tables are ready for a sheet (sheet_table.create)";
    public override string Synonyms => "rebar schedule, steel consumption schedule, bar bending schedule, steel takeoff, rebar mass, how much rebar, "
        + "rebar schedule";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Schedule title"), new("mark", Kind.Text, "Only reinforcement of concrete elements with this mark. If not named, all") { Optional = true },
        new("steel", Kind.Text, "Title of the second table: how much steel of which type is in the elements of each mark. If not named, there is none") { Optional = true },
        new("own_numbers", Kind.Bool, "Position numbers in each mark start from one: the mark becomes a numbering partition. If not named, partitions stay as they are") { Optional = true },
        new("one_kg", Kind.Text, "Rebar parameter for the mass of one bar; created if there is none") { Optional = true, Otherwise = OneKg },
        new("all_kg", Kind.Text, "Rebar parameter for the mass of all bars of a set") { Optional = true, Otherwise = AllKg },
        OverHand,
    ];
    public const string OneKg = "Mass of one bar", AllKg = "Mass of all bars";
    /// <summary>Whoever reads the sheet does not see what the command has told, so the table itself says which masses are mean ones.</summary>
    const string Remark = "Mass note", Mean = "average mass";

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, mark, command) = (work.Doc, a.TextOr("mark"), Name);
        var tables = new[] { "name", "steel" }.Where(a.Has).ToDictionary(f => f, f => RebarLedger.Called(doc, a.Text(f)));
        // A table that is there already is brought up to date with all that it shows, be it more than this mark.
        List<Element> Collect() => new FilteredElementCollector(doc).WherePasses(new LogicalOrFilter(new ElementClassFilter(typeof(Rebar)), new ElementClassFilter(typeof(RebarInSystem))))
            .Where(e => work.Stage.Has(e) && (mark is null || SteelRow.MarkOf(e) == mark)).Concat(tables.Values.OfType<ViewSchedule>().SelectMany(RebarLedger.In)).DistinctBy(e => e.Id).ToList();
        foreach (var (field, table) in tables)
            if (table is not null && table.Definition.CategoryId != new ElementId(BuiltInCategory.OST_Rebar)) throw new Refusal("exists_different",
                $"'{table.Name}' is already another schedule, not of rebar. Name the schedule differently", a.Where(field));
        var bars = Collect();
        if (bars.Count == 0 || mark is not null && bars.All(b => SteelRow.MarkOf(b) != mark))
            throw new Refusal("not_found", mark is null ? "There is not a single bar in the file" : $"Elements with mark '{mark}' have no reinforcement", a.Where(mark is null ? "name" : "mark"));
        var light = bars.Select(b => doc.GetElement(b.GetTypeId())).DistinctBy(t => t.Id).Where(t => Weight.PerMetre((RebarBarType)t) is null).Select(t =>
            t.Name).Order(StringComparer.CurrentCulture).ToList();
        if (light.Count > 0) throw new Refusal("bad_args", $"Mass cannot be calculated: types {string.Join(", ", light.Select(t => $"'{t}'"))} have no material with density. Set it: rebar_type.change, field material", a.At);
        if (bars.Count(b => SteelRow.MarkOf(b).Length == 0) is > 0 and var nameless) also.Add($"For {nameless} sets the concrete element has no mark: in the steel consumption they are in one row without a name");
        if (new FilteredElementCollector(doc).OfClass(typeof(FabricSheet)).GetElementCount() is > 0 and var sheets) also.Add($"Fabric sheets are not in the bar schedule, there are {sheets} of them in the file: they have their own schedule and mass");
        ElementId? Holder(string field) => Measure.Find(bars[0], a.Text(field)).FirstOrDefault()?.Id;
        foreach (var (field, table) in tables)
        {
            if (table is null) continue;
            if (Holder("all_kg") is not { } mass || Columns.Of(table.Definition).All(f => f.ParameterId != mass)) throw new Refusal("exists_different",
                $"'{table.Name}' already exists, and it has no column '{a.Text("all_kg")}': this schedule was not made by this command. Name the new one differently", a.Where(field));
            var shown = RebarLedger.In(table).Select(SteelRow.MarkOf).ToHashSet();
            if (mark is not null && !shown.Contains(mark)) throw new Refusal("exists_different",
                $"Schedule '{table.Name}' already exists, and it does not show reinforcement of mark '{mark}'. Name the schedule of this mark differently", a.Where(field));
            also.Add($"Schedule '{table.Name}' already exists: its view was not touched, the masses were updated for all bars that are in it"
                + (mark is null || shown.Count == 1 ? "" : $". It is not only about mark '{mark}', it also has {string.Join(", ", shown.Where(m => m != mark).Order(StringComparer.CurrentCulture).Take(10).Select(m => m.Length == 0 ? "no mark" : $"'{m}'"))}"));
        }

        foreach (var field in new[] { "one_kg", "all_kg" })
            if (Holder(field) is null)
                yield return new("parameter.create", new() { ["name"] = a.Text(field), ["data"] = Terms.Data(SpecTypeId.Mass), ["categories"] = new JsonArray("OST_Rebar") });
        ElementId? Said() => Measure.Find(bars[0], Remark).FirstOrDefault()?.Id;
        if (Said() is null && bars.Any(b => SteelRow.Read(b).Varies))
            yield return new("parameter.create", new() { ["name"] = Remark, ["data"] = "text", ["categories"] = new JsonArray("OST_Rebar") });
        var said = Said();
        if (a.Flag("own_numbers"))
            foreach (var group in bars.GroupBy(SteelRow.MarkOf).Where(g => g.Key.Length > 0 && (g.Any(b => SteelRow.Read(b).Partition != g.Key) || !FromOne(doc, g.Key))).ToList())
            {
                var named = group.Select(b => b is RebarInSystem s ? doc.GetElement(s.SystemId) : b).DistinctBy(e => e.Id);
                var args = new JsonObject { ["elements"] = new JsonArray(named.Select(e => (JsonNode)new JsonObject { ["element"] = e.UniqueId }).ToArray()), ["partition"] = group.Key,
                    ["first"] = 1, ["no_gaps"] = true };
                if (a.Flag("over_hand_changes")) args["over_hand_changes"] = true;
                yield return new("rebar.number", args);
            }
        var written = new Values(a);
        var rows = Collect().Select(SteelRow.Read).ToList();
        foreach (var row in rows)
        {
            written.Put(row.Of, a.Text("one_kg"), a.Where("one_kg"), $"{row.Kept.One}", row.Kept.One, "kg");
            written.Put(row.Of, a.Text("all_kg"), a.Where("all_kg"), $"{row.Kept.All}", row.Kept.All, "kg");
            if (said is not null && (row.Varies || Measure.Find(row.Of, Remark).FirstOrDefault()?.AsString() is { Length: > 0 })) written.Put(row.Of, Remark, a.At, row.Varies ? Mean : "—");
        }
        foreach (var step in written.Steps()) yield return step;
        if (rows.Where(r => r.Varies).ToList() is { Count: > 0 } varied)
            also.Add($"Bars of different lengths in one set ({string.Join(", ", varied.Take(5).Select(r => $"'{work.Words(r.Of)}'"))}{(varied.Count > 5 ? $" and {varied.Count - 5} more" : "")}): Revit keeps one mass for the whole set, "
                + $"so the rows of their positions show the average bar mass of this set, and it is marked so in the column 'Mass note'. The table totals are right, and the exact mass of each position is in the reply, in positions"
                + (tables["name"] is { } old && Columns.Of(old.Definition).All(f => f.ParameterId != said) ? $". '{old.Name}' has no such column: add the field '{Remark}' to it (schedule.change)" : ""));

        JsonObject Column(string field, string heading, double width, bool sum = false, int? digits = null, bool hidden = false, string align = "center")
        {
            var column = new JsonObject { ["field"] = field, ["heading"] = heading, ["width_mm"] = width, ["align"] = align };
            if (sum) column["total"] = "sum";
            if (hidden) column["hidden"] = true;
            if (digits is { } d) column["format"] = new JsonObject { ["unit"] = "kg", ["accuracy"] = Math.Pow(10, -d), ["symbol"] = null };
            return column;
        }
        string Label(BuiltInParameter p) => LabelUtils.GetLabelFor(p);
        JsonArray Only() => mark is null ? [] : [new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_ELEM_HOST_MARK), ["rule"] = "equals", ["value"] = mark }];
        if (tables["name"] is null) yield return new("schedule.create", new()
        {
            ["name"] = a.Text("name"), ["category"] = "OST_Rebar",
            ["fields"] = new JsonArray([Column("REBAR_ELEM_HOST_MARK", "Element mark", 25, hidden: mark is not null), Column("REBAR_NUMBER", "Pos.", 15),
                Column("ELEM_TYPE_PARAM", "Bar", 45, align: "left"), Column("REBAR_ELEM_LENGTH", "Length, mm", 20),
                Column("REBAR_ELEM_QUANTITY_OF_BARS", "Qty.", 15, true), Column(a.Text("one_kg"), "Unit mass, kg", 20, digits: 2), Column(a.Text("all_kg"), "Total mass, kg", 25, true, 2),
                .. rows.Any(r => r.Varies) ? new JsonNode[] { Column(Remark, "Note", 30, align: "left") } : []]),
            ["filters"] = Only(), ["sorting"] = new JsonArray(new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_ELEM_HOST_MARK), ["footer"] = mark is null,
                ["blank_line"] = mark is null }, new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_NUMBER) }),
            ["itemized"] = false, ["grand_total"] = true, ["grand_total_title"] = "Total",
        });
        if (tables.TryGetValue("steel", out var steel) && steel is null) yield return new("schedule.create", new()
        {
            ["name"] = a.Text("steel"), ["category"] = "OST_Rebar",
            ["fields"] = new JsonArray(Column("REBAR_ELEM_HOST_MARK", "Element mark", 35), Column("ELEM_TYPE_PARAM", "Reinforcement", 45, align: "left"),
                Column(a.Text("all_kg"), "Mass, kg", 25, true, 1)),
            ["filters"] = Only(), ["sorting"] = new JsonArray(new JsonObject { ["field"] = Label(BuiltInParameter.REBAR_ELEM_HOST_MARK), ["footer"] = true },
                new JsonObject { ["field"] = Label(BuiltInParameter.ELEM_TYPE_PARAM) }),
            ["itemized"] = false, ["grand_total"] = true, ["grand_total_title"] = "Total",
        });

        // The last word is what the tables themselves say.
        var now = new Dictionary<string, List<SteelRow>>();
        foreach (var (field, was) in tables)
        {
            var table = RebarLedger.Called(doc, a.Text(field)) ?? throw new Refusal("mismatch", $"Schedule '{a.Text(field)}' did not appear. Everything was undone, the model is as before", a.Where(field));
            now[field] = RebarLedger.In(table).Select(SteelRow.Read).ToList();
            if (was is null && rows.Count(r => now[field].All(n => n.Of.Id != r.Of.Id)) is > 0 and var lost) also.Add($"Schedule '{table.Name}' does not show everything: bar sets in it: {rows.Count - lost} of {rows.Count}. Check the phase and the filters of its view: schedule.change");
            var real = now[field].Sum(r => r.All);
            if (Holder("all_kg") is { } mass && RebarLedger.Bottom(table, mass) is { } bottom && Math.Abs(bottom.Kg - real) > 0.6 * bottom.Fine + 0.001 * (now[field].Count + 1))
            {
                var off = $"Schedule '{table.Name}' totals {bottom.Kg:0.##} kg, and the bars in it weigh {real:0.##}";
                if (was is null) throw new Refusal("mismatch", $"{off}. Everything was undone, the model is as before", a.Where(field));
                also.Add($"{off}: its view was edited, and it sums differently. Delete it and repeat the command: a new one will be made");
            }
            if (was is null || !RebarLedger.IsKept(table))
            {
                var request = a.Json.DeepClone().AsObject();
                if (was is not null) request.Remove("mark");
                RebarLedger.Keep(work, table, command, field, request, a.At);
            }
        }
        yield return new(Told(now["name"]));
    }

    /// <summary>The numbers of a partition go one after another, from the first.</summary>
    static bool FromOne(Document doc, string partition)
    {
        var schema = NumberingSchema.GetNumberingSchema(doc, NumberingSchemaTypes.StructuralNumberingSchemas.Rebar);
        return !schema.GetNumberingSequences().Contains(partition) || schema.GetNumbers(partition) is { Count: <= 1 } ranges && ranges.All(r => r.Low == 1);
    }

    static JsonObject Told(List<SteelRow> rows)
    {
        var positions = rows.SelectMany(r => r.Positions().Select(p => (Row: r, Bars: p))).GroupBy(p => (p.Row.Partition, p.Bars.Number, Type: p.Row.Type.Name)).OrderBy(g => g.Key.Partition,
            StringComparer.CurrentCulture).ThenBy(g => int.TryParse(g.Key.Number, out var n) ? n : int.MaxValue).ToList();
        return new()
        {
            ["positions"] = new JsonArray(positions.Take(200).Select(g => (JsonNode)new JsonObject
            {
                ["partition"] = g.Key.Partition, ["number"] = g.Key.Number, ["type"] = g.Key.Type, ["length_mm"] = g.Max(p => p.Bars.Length), ["count"] = g.Sum(p => p.Bars.Count),
                    ["one_kg"] = g.Max(p => p.Bars.One), ["all_kg"] = Math.Round(g.Sum(p => p.Bars.All), 2),
            }).ToArray()),
            ["positions_total"] = positions.Count,
            ["steel"] = new JsonArray(rows.GroupBy(r => r.Mark).OrderBy(g => g.Key, StringComparer.CurrentCulture).Take(200).Select(g => (JsonNode)new JsonObject
            {
                ["mark"] = g.Key, ["kg"] = Math.Round(g.Sum(r => r.All), 2),
                    ["by_type"] = new JsonArray(g.GroupBy(r => r.Type.Name).OrderBy(t => t.Key,
                    StringComparer.CurrentCulture).Select(t => (JsonNode)new JsonObject { ["type"] = t.Key, ["kg"] = Math.Round(t.Sum(r => r.All), 2) }).ToArray()),
            }).ToArray()),
            ["kg"] = Math.Round(rows.Sum(r => r.All), 2),
        };
    }
}
