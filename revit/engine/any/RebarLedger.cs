using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A row of bars, or a layer that Revit lays out itself, as a schedule shows it. Its whole length is made of lengths rounded the way the project rounds them,
/// so one bar is counted from it: then the mass of one by their number is the mass of all, as whoever checks the table expects.
/// </summary>
sealed record SteelRow(Element Of, RebarBarType Type, string Mark, int Count, double Metres, double KgM)
{
    /// <summary>
    /// Bars of several lengths in one row. Revit gives each of them a line of its own in a schedule, but keeps one value for the whole row and shows it on every one of these lines.
    /// </summary>
    public bool Varies { get; } = Of is Rebar { HasVariableLengthBars: true };
    double Mean => Count == 0 ? 0 : KgM * Metres / Count;
    public double Length => Count == 0 ? 0 : Math.Round(Metres * 1000 / Count, 1);
    public double One => Math.Round(Mean, 3);
    public double All => Math.Round(KgM * Metres, 3);
    /// <summary>What the parameters of the row are given for the table to add up right: for a row of several lengths the mean of its bars, on every line.</summary>
    public (double One, double All) Kept => Varies ? (Math.Round(Mean, 6), Math.Round(Mean, 6)) : (One, All);
    /// <summary>What a schedule makes of such a value.</summary>
    public double Shown(double all) => Varies ? all * Count : all;
    public string Partition => Of.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM)?.AsString() ?? "";

    /// <summary>Its bars by the numbers of their positions, each with its own length and mass.</summary>
    public IEnumerable<(string Number, double Length, int Count, double One, double All)> Positions()
    {
        if (Of is not Rebar r || !Varies) return [(Of.get_Parameter(BuiltInParameter.REBAR_NUMBER)?.AsValueString() ?? "", Length, Count, One, All)];
        ParameterValue At(BuiltInParameter p, int bar) => r.GetParameterValueAtIndex(new ElementId(p), bar);
        static string Text(ParameterValue v) => v switch { StringParameterValue s => s.Value, IntegerParameterValue i => $"{i.Value}", _ => "" };
        return Enumerable.Range(0, r.NumberOfBarPositions).Where(r.DoesBarExistAtPosition)
            .GroupBy(i => (Number: Text(At(BuiltInParameter.REBAR_NUMBER, i)), Length: At(BuiltInParameter.REBAR_ELEM_LENGTH, i) is DoubleParameterValue d ? Math.Round(d.Value.Mm(), 1) : 0))
            .Select(g => (g.Key.Number, g.Key.Length, g.Count(), Math.Round(KgM * g.Key.Length / 1000, 3), Math.Round(KgM * g.Key.Length / 1000 * g.Count(), 3))).ToList();
    }

    public static string MarkOf(Element bar) => bar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOST_MARK)?.AsString() ?? "";
    public static double MetresOf(Element bar) => (bar is Rebar r ? r.TotalLength : ((RebarInSystem)bar).TotalLength).Mm() / 1000;

    public static SteelRow Read(Element e)
    {
        var type = (RebarBarType)e.Document.GetElement(e.GetTypeId());
        return new(e, type, MarkOf(e), e is Rebar r ? r.Quantity : ((RebarInSystem)e).Quantity, MetresOf(e), Weight.PerMetre(type) ?? 0);
    }
}

/// <summary>
/// Tables of bars that Revit does not bring up to date by itself: in one the masses are written into parameters, the other is texts. Each keeps the command that made it,
/// and while what it says is not what is in the model, every command that changes the model tells so.
/// </summary>
static class RebarLedger
{
    const string Key = "rebar_table";

    /// <summary>The bars that a schedule shows. Revit gives them past its filters, so the one by the mark of the element is looked at here.</summary>
    public static List<Element> In(ViewSchedule table)
    {
        var (told, host) = (table.Definition, new ElementId(BuiltInParameter.REBAR_ELEM_HOST_MARK));
        var marks = told.GetFilters().Where(f => f.FilterType == ScheduleFilterType.Equal && f.IsStringValue && told.GetField(f.FieldId).ParameterId == host).Select(f => f.GetStringValue()).ToList();
        return new FilteredElementCollector(table.Document, table.Id).Where(e => e is Rebar or RebarInSystem && marks.All(m => SteelRow.MarkOf(e) == m)).ToList();
    }

    public static ViewSchedule? Called(Document doc, string name) => new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => !v.IsTemplate && v.Name == name);

    /// <summary>Leaves with a table how it is asked for again.</summary>
    /// <param name="role">The field of the request that names this table: one job may make two.</param>
    /// <param name="counted">For a table of texts: what it was made of, see <see cref="RebarSteelJob.Counted"/>.</param>
    public static void Keep(Work work, ViewSchedule table, string command, string role, JsonObject request, string at, (string Digest, double Kg)? counted = null)
    {
        var asked = request.DeepClone().AsObject();
        asked.Remove("over_hand_changes");
        // Nobody has to repeat what is so anyway.
        foreach (var f in Command.Named(command)!.Fields) if (f.Otherwise is { } usual && asked[f.Name]?.ToJsonString() == usual.ToJsonString()) asked.Remove(f.Name);
        var told = new JsonObject { ["command"] = command, ["role"] = role, ["request"] = asked };
        if (counted is { } c) (told["digest"], told["kg"]) = (c.Digest, c.Kg);
        var note = Note.Read(table) ?? [];
        if (JsonNode.DeepEquals(note[Key], told)) return;
        note[Key] = told;
        work.Transact.Do<object?>("Archi: what to update the schedule with", at, () => { Note.Write(table, note); return null; });
    }
    public static bool IsKept(ViewSchedule table) => Note.Read(table)?[Key] is JsonObject;

    public static string Digest(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..16];

    /// <summary>What a schedule says at its very bottom under this parameter, in kilogrammes, and how finely; null when it has no such total.</summary>
    public static (double Kg, double Fine)? Bottom(ViewSchedule table, ElementId parameter)
    {
        if (!table.Definition.ShowGrandTotal) return null;
        var shown = Columns.Of(table.Definition).Where(f => !f.IsHidden).ToList();
        var at = shown.FindIndex(f => f.ParameterId == parameter && f.DisplayType == ScheduleFieldDisplayType.Totals);
        if (at < 0 || shown[at].GetSpecTypeId() is var spec && !UnitUtils.IsMeasurableSpec(spec)) return null;
        table.RefreshData();
        var body = table.GetTableData().GetSectionData(SectionType.Body);
        if (body.NumberOfRows == 0) return null;
        var units = table.Document.GetUnits();
        using var own = shown[at].GetFormatOptions();
        using var options = new ValueParsingOptions();
        if (!own.UseDefault) options.SetFormatOptions(own);
        using var used = own.UseDefault ? units.GetFormatOptions(spec) : new FormatOptions(own);
        var text = table.GetCellText(SectionType.Body, body.LastRowNumber, body.FirstColumnNumber + at);
        if (text.Trim().Length == 0) return (0, 0);
        return UnitFormatUtils.TryParse(units, spec, text, options, out double value)
            ? (UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.Kilograms), UnitUtils.Convert(used.Accuracy, used.GetUnitTypeId(), UnitTypeId.Kilograms)) : null;
    }

    /// <summary>Tables that say what is no longer so, and the command that brings each up to date.</summary>
    public static List<string> Reminders(Work work)
    {
        var kept = Note.On<ViewSchedule>(work.Doc).Where(t => !t.IsTemplate).Select(t => (Table: t, Told: Note.Read(t)?[Key] as JsonObject)).Where(t => t.Told is not null).ToList();
        var known = new Dictionary<ElementId, SteelRow>();
        var all = new List<string>();
        foreach (var made in kept.GroupBy(t => $"{t.Told!["command"]} {t.Told["request"]!.Text()}"))
        {
            var off = made.Select(t => (t.Table, Why: Off(work, t.Table, t.Told!, known))).Where(t => t.Why is not null).ToList();
            if (off.Count == 0) continue;
            // A person may have given a table another name, or deleted one of the two.
            var (command, request) = (made.First().Told!["command"]!.ToString(), made.First().Told!["request"]!.DeepClone().AsObject());
            foreach (var (table, told) in made) request[told!["role"]!.ToString()] = table.Name;
            if (made.All(t => t.Told!["role"]!.ToString() != "name"))
            {
                request["name"] = made.First().Table.Name;
                request.Remove(made.First().Told!["role"]!.ToString());
            }
            var names = string.Join(", ", off.Select(t => $"'{t.Table.Name}'"));
            var why = string.Join("; ", off.Select(t => t.Why).Distinct());
            all.Add(off.Count == 1 ? $"Schedule {names} is out of date: {why}. To update: {command} {request.Text()}" : $"Schedules {names} are out of date: {why!.Replace("in it", "in them")}. To update: {command} {request.Text()}");
        }
        return all;
    }

    static string? Off(Work work, ViewSchedule table, JsonObject told, Dictionary<ElementId, SteelRow> known)
    {
        var request = told["request"]!.AsObject();
        if (told["digest"] is { } digest)
        {
            var now = RebarSteelJob.Counted(work, request);
            var was = told["kg"]!.GetValue<double>();
            return now.Digest == digest.ToString() ? null : now.Kg == was ? "the consumption by marks or diameters in it is no longer right" : $"there is {was:0.##} kg of steel in it, and {now.Kg:0.##} in the model";
        }
        var bars = In(table);
        if (bars.Count == 0) return null;
        string Name(string field, string otherwise) => request[field]?.ToString() ?? otherwise;
        var (one, all) = (Measure.Find(bars[0], Name("one_kg", RebarScheduleJob.OneKg)).FirstOrDefault()?.Definition, Measure.Find(bars[0], Name("all_kg", RebarScheduleJob.AllKg)).FirstOrDefault()?.Definition);
        if (one is null || all is null) return "the bars no longer have mass parameters";
        var (shown, real, wrong, foreign) = (0.0, 0.0, 0, 0);
        foreach (var bar in bars)
        {
            if (!known.TryGetValue(bar.Id, out var row)) known[bar.Id] = row = SteelRow.Read(bar);
            static double? Kept(Element e, Definition d) => e.get_Parameter(d) is { HasValue: true, StorageType: StorageType.Double } p ? Convert.ToDouble(Measure.Read(p).Is, System.Globalization.CultureInfo.InvariantCulture) : null;
            var (has, whole) = (Kept(bar, one), Kept(bar, all));
            if (has is null && whole is null && bar.get_Parameter(all) is { StorageType: not StorageType.Double }) return null;
            (shown, real) = (shown + row.Shown(whole ?? 0), real + row.All);
            if (Math.Abs((has ?? 0) - row.Kept.One) > 0.0011 || Math.Abs((whole ?? 0) - row.Kept.All) > 0.0011) wrong++;
            if (row.Mark.Length > 0 && row.Partition != row.Mark) foreign++;
        }
        if (wrong > 0) return Math.Abs(shown - real) > 0.005 ? $"there is {shown:0.##} kg in it, and the bars weigh {real:0.##}" : $"the masses in it are wrong for sets: {wrong}";
        return request["own_numbers"]?.GetValue<bool>() == true && foreign > 0 ? $"sets: {foreign}, numbers not from the partition of their mark" : null;
    }
}
