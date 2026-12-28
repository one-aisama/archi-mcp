using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>
/// Pressure loss of duct and pipe systems, section by section. Revit counts it itself and keeps its report for people
/// only, so the numbers are read from the sections of each system. What Revit has not counted is null.
/// </summary>
sealed class PressureCheck : CheckCommand
{
    public override string Name => "check.pressure";
    public override string Title => "Pressure loss in duct and pipe systems by sections: flow, velocity, size, length, local resistances, the most loaded branch";
    public override string Synonyms => "pressure loss, pressure drop, head calculation, aerodynamic calculation, hydraulic calculation, longest branch";
    public override Field[] Fields =>
    [
        new("system", Kind.Text, "One system: name, number in the project or uid. If not named, a summary of all, without sections") { Optional = true },
        new("sections", Kind.Choice, "Which sections of the system to list: critical: those of the most loaded branch, all: all") { Optional = true, Otherwise = "critical", Options = ["critical", "all"] },
        new("limit", Kind.Number, "How many systems in the summary or sections of the system to name") { Optional = true, Otherwise = 200, Whole = true, Min = 1, Max = 5000 },
    ];

    static double? Told(Func<double> read, ForgeTypeId unit, int digits = 3)
    {
        try { return read() is var x && double.IsFinite(x) ? Math.Round(UnitUtils.ConvertFromInternalUnits(x, unit), digits) : null; }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    static bool Connected(MEPSystem s) => s is MechanicalSystem { IsWellConnected: true } or PipingSystem { IsWellConnected: true };
    static int Count(MEPSystem s)
    {
        try { return s.SectionsCount; }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return 0; }
    }

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, limit) = (work.Doc, (int)a.Number("limit"));
        var all = new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>().Where(s => s is MechanicalSystem or PipingSystem).OrderBy(s => Pattern.Ordered(s.Name), StringComparer.Ordinal).ToList();
        if (!a.Has("system"))
        {
            var rows = all.Select(s => Summary(work, s)).ToList();
            var answer = new JsonObject { ["systems"] = rows.Count, ["list"] = new JsonArray(rows.OrderByDescending(r => r["critical_loss_pa"]?.GetValue<double>() ?? -1).Take(limit).Cast<JsonNode>().ToArray()) };
            if (rows.Count == 0) work.Say("There are no duct or pipe systems in the model");
            return answer;
        }
        var asked = a.Text("system");
        var found = work.Find(asked, typeof(MEPSystem), e => e is MechanicalSystem or PipingSystem, a.Where("system")) as MEPSystem
            ?? throw new Refusal("not_found", $"There is no system '{asked}'. There are: {string.Join("; ", all.Select(s => s.Name).Take(30))}", a.Where("system"));
        var told = Summary(work, found);
        if (!Connected(found) || Count(found) == 0) return told;
        var critical = Critical(found);
        var numbers = a.Text("sections") == "critical" ? critical : Enumerable.Range(0, Count(found)).Select(i => found.GetSectionByIndex(i).Number).Order().ToList();
        told["sections_listed"] = a.Text("sections");
        told["list"] = new JsonArray(numbers.Take(limit).Select(n => (JsonNode)Section(work, found, n, critical.Contains(n))).ToArray());
        if (numbers.Count > limit) told["more"] = numbers.Count - limit;
        return told;
    }

    static List<int> Critical(MEPSystem s)
    {
        try { return s.GetCriticalPathSectionNumbers().ToList(); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return []; }
    }

    static JsonObject Summary(Work work, MEPSystem s)
    {
        var duct = s is MechanicalSystem;
        var row = new JsonObject
        {
            ["system"] = s.UniqueId, ["name"] = s.Name, ["sort"] = duct ? "duct" : "pipe",
            ["classification"] = s.get_Parameter(BuiltInParameter.RBS_SYSTEM_CLASSIFICATION_PARAM)?.AsString(),
            ["type"] = work.Doc.GetElement(s.GetTypeId())?.Name, ["equipment"] = s.BaseEquipment is { } unit ? work.Words(unit) : null,
        };
        var connected = Connected(s);
        var sections = connected ? Count(s) : 0;
        Func<double> flow = s is MechanicalSystem m ? m.GetFlow : ((PipingSystem)s).GetFlow;
        if (duct) row["flow_m3_h"] = Told(flow, UnitTypeId.CubicMetersPerHour, 1);
        else row["flow_l_s"] = Told(flow, UnitTypeId.LitersPerSecond, 4);
        row["sections"] = sections;
        // Without sections Revit has counted nothing, and its zero would read as "no loss".
        row["critical_loss_pa"] = sections > 0 && Critical(s).Count > 0 ? Told(() => s.PressureLossOfCriticalPath, UnitTypeId.Pascals, 2) : null;
        if (!connected) row["why"] = "The system is not fully connected: Revit does not calculate it. Connect the sections or split the network";
        else if (sections == 0) row["why"] = "Revit computed no sections: there is no equipment or no flows at the ends";
        else if (s is MechanicalSystem { } d && d.IsPressureDropServerMissing() || s is PipingSystem p && p.IsPressureDropServerMissing())
            row["why"] = "The loss calculation method set in the model is not installed here";
        return row;
    }

    static JsonObject Section(Work work, MEPSystem s, int number, bool critical)
    {
        var (doc, duct, section) = (work.Doc, s is MechanicalSystem, s.GetSectionByNumber(number));
        var elements = section.GetElementIds().Select(doc.GetElement).ToList();
        var segments = elements.Where(e => e is MEPCurve).ToList();
        var fittings = elements.Where(e => e is FamilyInstance { MEPModel: MechanicalFitting }).ToList();
        double? Sum(IEnumerable<Element> of, Func<Element, double> read, ForgeTypeId unit, int digits)
        {
            var each = of.Select(e => Told(() => read(e), unit, 6)).ToList();
            return each.Any(x => x is null) ? null : Math.Round(each.Sum(x => x!.Value), digits);
        }
        var row = new JsonObject { ["number"] = number, ["critical"] = critical };
        if (duct) row["flow_m3_h"] = Told(() => section.Flow, UnitTypeId.CubicMetersPerHour, 1);
        else row["flow_l_s"] = Told(() => section.Flow, UnitTypeId.LitersPerSecond, 4);
        row["sizes"] = new JsonArray(segments.Select(e => e.get_Parameter(BuiltInParameter.RBS_CALCULATED_SIZE)?.AsString()).OfType<string>().Distinct().Select(x => (JsonNode)x).ToArray());
        row["length_m"] = Sum(segments, e => section.GetSegmentLength(e.Id), UnitTypeId.Meters, 3);
        row["velocity_m_s"] = segments.Count > 0 ? Told(() => section.Velocity, UnitTypeId.MetersPerSecond) : null;
        row["friction_pa_m"] = segments.Count > 0 ? Told(() => section.Friction, UnitTypeId.PascalsPerMeter) : null;
        row["friction_pa"] = Sum(segments, e => section.GetPressureDrop(e.Id), UnitTypeId.Pascals, 3);
        row["fittings_pa"] = Sum(fittings, e => section.GetPressureDrop(e.Id), UnitTypeId.Pascals, 3);
        row["total_pa"] = Told(() => section.TotalPressureLoss, UnitTypeId.Pascals);
        row["fittings"] = new JsonArray(fittings.Select(e => (JsonNode)new JsonObject
        {
            ["element"] = work.NameOf(e), ["name"] = ((FamilyInstance)e).Symbol.FamilyName,
            ["coefficient"] = duct ? Told(() => section.GetCoefficient(e.Id), UnitTypeId.General, 4) : null,
            ["pa"] = Told(() => section.GetPressureDrop(e.Id), UnitTypeId.Pascals),
        }).ToArray());
        row["others"] = new JsonArray(elements.Except(segments).Except(fittings).Select(e => (JsonNode)work.Words(e)).ToArray());
        return row;
    }
}
