using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>What the model itself shows as unfinished or wrong in the power part. Norms are not applied here.</summary>
sealed class ElectricCheck : CheckCommand
{
    public override string Name => "check.electric";
    public override string Title => "Check electrical: devices without a circuit (power and low-voltage), circuits without a panel or over their breaker, panels over their main breaker, phase imbalance, devices without a mounting height";
    public override string Synonyms => "outlet without a panel, panel overload, check panels, check circuits, devices without a circuit, phase imbalance, check panel load, unconnected fixtures, "
        + "overloaded phase, phase balance";
    public override Field[] Fields =>
    [
        new("imbalance_percent", Kind.Number, "Panel phase imbalance from which to report, %") { Optional = true, Otherwise = 15, Min = 0, Max = 100 },
        new("limit", Kind.Number, "How many examples of each kind to name") { Optional = true, Otherwise = 20, Whole = true, Min = 1, Max = 500 },
    ];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, limit, found) = (work.Doc, (int)a.Number("limit"), new JsonArray());
        void Found(string what, IEnumerable<JsonNode> which)
        {
            var all = which.ToList();
            if (all.Count > 0) found.Add((JsonNode)new JsonObject { ["what"] = what, ["count"] = all.Count, ["which"] = new JsonArray(all.Take(limit).ToArray()) });
        }
        JsonNode Called(Element e, params (string Name, JsonNode? Value)[] also)
        {
            var told = new JsonObject { ["element"] = work.NameOf(e), ["name"] = work.Words(e) };
            foreach (var (name, value) in also) told[name] = value;
            return told;
        }
        static double Amps(double internalValue) => Math.Round(UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Amperes), 2);

        var instances = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().ToList();
        var circuits = new FilteredElementCollector(doc).OfClass(typeof(ElectricalSystem)).Cast<ElectricalSystem>().Where(c => c.CircuitType == CircuitType.Circuit).ToList();
        // A panel that feeds circuits and is fed by none is the input of the building when it is the only one.
        // IsConnected of an electrical connector stays false in a circuit: what a device is in is asked instead. A panel is listed
        // with the circuits it feeds too, and those do not take its connector.
        // Every kind of circuit for itself: a device may have its power and still wait for its data line.
        static ElectricalSystemType Kind(ElectricalSystemType t) => t is ElectricalSystemType.PowerBalanced or ElectricalSystemType.PowerUnBalanced ? ElectricalSystemType.PowerCircuit : t;
        List<ElectricalSystemType> Free(FamilyInstance i) => (i.MEPModel?.ConnectorManager?.Connectors.Cast<Connector>().Where(c => c.Domain == Domain.DomainElectrical)
                .Select(c => Kind(c.ElectricalSystemType)).Where(t => t != ElectricalSystemType.UndefinedSystemType).GroupBy(t => t) ?? [])
            .Where(g => g.Count() > (i.MEPModel!.GetElectricalSystems()?.Count(s => Kind(s.SystemType) == g.Key && s.BaseEquipment?.Id != i.Id) ?? 0)).Select(g => g.Key).ToList();
        var sources = circuits.Where(c => c.BaseEquipment is not null).Select(c => c.BaseEquipment.Id).ToHashSet();
        var free = instances.Select(i => (Device: i, Kinds: Free(i))).Where(x => x.Kinds.Count > 0).ToList();
        var unfed = free.Where(x => sources.Contains(x.Device.Id) && x.Kinds.Contains(ElectricalSystemType.PowerCircuit)).Select(x => x.Device).ToList();
        if (unfed.Count > 1) Found("Panels without a supply (one of them may be the main one)", unfed.Select(i => Called(i)));
        // A panel that feeds others is spoken of above.
        Found("Devices without a circuit", free.Where(x => !sources.Contains(x.Device.Id))
            .Select(x => Called(x.Device, ("systems", new JsonArray(x.Kinds.Select(k => (JsonNode)CircuitKind.Word(k)).ToArray())))));
        // Sockets, switches and the like are mounted at a height: one left at the floor of its level was most likely just dropped there.
        BuiltInCategory[] mounted = [BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_DataDevices, BuiltInCategory.OST_FireAlarmDevices,
            BuiltInCategory.OST_CommunicationDevices, BuiltInCategory.OST_SecurityDevices, BuiltInCategory.OST_TelephoneDevices, BuiltInCategory.OST_NurseCallDevices];
        Found("Devices without a mounting height (they sit at the level elevation)", instances.Where(i => i.Category is { } k && mounted.Contains(k.BuiltInCategory) && i.Location is LocationPoint at
            && doc.GetElement(i.LevelId) is Level level && Math.Abs((at.Point.Z - level.ProjectElevation).Mm()) < 1).Select(i => Called(i)));
        var power = circuits.Where(c => c.SystemType == ElectricalSystemType.PowerCircuit).ToList();
        Found("Circuits without a panel", power.Where(c => c.BaseEquipment is null).Select(c => Called(c)));
        Found("Circuit current over the breaker", power.Where(c => c.BaseEquipment is not null && c.Rating > 0 && Amps(c.ApparentCurrent) > c.Rating)
            .Select(c => Called(c, ("current_a", Amps(c.ApparentCurrent)), ("rating_a", c.Rating))));

        var panels = power.Where(c => c.BaseEquipment is not null).GroupBy(c => c.BaseEquipment.Id).Select(g => (Panel: (FamilyInstance)doc.GetElement(g.Key), Circuits: g.ToList())).ToList();
        var over = new List<JsonNode>();
        var uneven = new List<JsonNode>();
        foreach (var (panel, own) in panels)
        {
            var mains = panel.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_MCB_RATING_PARAM) is { HasValue: true } m && m.AsDouble() > 0 ? m
                : panel.get_Parameter(BuiltInParameter.RBS_ELEC_MAINS) is { HasValue: true } n && n.AsDouble() > 0 ? n : null;
            // The main breaker stands against what is expected to run together, not against all that is installed.
            var installed = panel.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_TOTAL_CONNECTED_CURRENT_PARAM)?.AsDouble() ?? 0;
            var demand = panel.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_TOTAL_DEMAND_CURRENT_PARAM) is { HasValue: true } d ? d.AsDouble() : installed;
            if (mains is not null && demand > mains.AsDouble())
                over.Add(Called(panel, ("demand_current_a", Amps(demand)), ("connected_current_a", Amps(installed)), ("mains_a", Amps(mains.AsDouble()))));
            if (panel.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM) is not { } set || doc.GetElement(set.AsElementId()) is not DistributionSysType { ElectricalPhase: ElectricalPhase.ThreePhase }) continue;
            double[] phases = [own.Sum(c => c.ApparentLoadPhaseA), own.Sum(c => c.ApparentLoadPhaseB), own.Sum(c => c.ApparentLoadPhaseC)];
            var mean = phases.Average();
            if (mean <= 0) continue;
            var percent = Math.Round(phases.Max(p => Math.Abs(p - mean)) / mean * 100, 1);
            if (percent >= a.Number("imbalance_percent"))
                uneven.Add(Called(panel, ("percent", percent), ("phases_va", new JsonArray(phases.Select(p => (JsonNode)Math.Round(UnitUtils.ConvertFromInternalUnits(p, UnitTypeId.VoltAmperes))).ToArray()))));
        }
        Found("Panel load over the main breaker", over);
        Found("Phase imbalance", uneven);
        return new() { ["circuits"] = circuits.Count, ["panels_with_circuits"] = panels.Count, ["found"] = found };
    }
}
