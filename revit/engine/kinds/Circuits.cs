using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>A circuit: the devices it feeds, the panel that feeds it and its place there.</summary>
sealed class CircuitKind : ElementKind
{
    static readonly (string Name, ElectricalSystemType Type)[] Systems =
    [
        ("power", ElectricalSystemType.PowerCircuit), ("data", ElectricalSystemType.Data), ("telephone", ElectricalSystemType.Telephone), ("fire_alarm", ElectricalSystemType.FireAlarm),
        ("nurse_call", ElectricalSystemType.NurseCall), ("security", ElectricalSystemType.Security), ("communication", ElectricalSystemType.Communication), ("controls", ElectricalSystemType.Controls),
    ];
    public static string Word(ElectricalSystemType type) => Systems.FirstOrDefault(s => s.Type == type).Name ?? type.ToString();
    static readonly (string Name, ElectricalCircuitPathMode Mode)[] Paths =
        [("farthest", ElectricalCircuitPathMode.FarthestDevice), ("all", ElectricalCircuitPathMode.AllDevices), ("custom", ElectricalCircuitPathMode.Custom)];

    public override string Name => "circuit";
    public override string Group => "electrical";
    public override string Title => "electrical circuit: fixtures, panel, slot in the panel, breaker, path and wire";
    public override string Synonyms => "wire outlets to the panel, connect to the panel, "
        + "electrical circuit, socket group, connect to panel, connect outlets, breaker, "
        + "lighting group, connect lights, lighting circuit, assign circuit, circuit load";
    public override bool Is(Element e) => e is ElectricalSystem { CircuitType: CircuitType.Circuit };

    public override Field[] Fields =>
    [
        new("elements", Kind.List, "Circuit devices") { Item = [Field.Ref<FamilyInstance>("element", "Device")], Filled = true, AnyOrder = true },
        new("system", Kind.Choice, "Circuit kind") { Options = Systems.Select(s => s.Name).ToArray(), Optional = true, Otherwise = "power" },
        Field.Ref<FamilyInstance>("panel", "Panel; null — a circuit without a panel", IsPanel) with { Optional = true, None = true },
        new("slot", Kind.Number, "First slot of the circuit in the panel; if not named, Revit assigns it") { Whole = true, Min = 1, Max = 200, Optional = true, Computed = true },
        new("rating_a", Kind.Number, "Breaker rating, A") { Min = 0, Max = 100000, Optional = true, Computed = true },
        new("frame_a", Kind.Number, "Breaker frame size, A") { Min = 0, Max = 100000, Optional = true, Computed = true },
        new("load_name", Kind.Text, "Load name in the panel schedule") { Optional = true, Computed = true },
        Field.Ref<WireType>("wire_type", "Wire type") with { Optional = true, Computed = true },
        new("path", Kind.Choice, "How to measure the length (only for a circuit with a panel): farthest — to the farthest device, all — through all, custom — along path_mm")
            { Options = Paths.Select(p => p.Name).ToArray(), Optional = true, Computed = true },
        new("path_mm", Kind.List, "Your own path from the panel: points in order; neighboring points differ either only in height or only in plan")
            { Item = [Field.Numbers("point_mm", 3, "[x, y, z] of the model, mm")], Optional = true, Computed = true, Of = "path" },
    ];

    static bool IsPanel(Element e) => e is FamilyInstance { MEPModel: ElectricalEquipment };

    static ElectricalSystemType TypeFor(Args a) => Systems.First(s => s.Name == a.Text("system")).Type;
    static List<FamilyInstance> Members(ElectricalSystem c) => c.Elements.Cast<Element>().OfType<FamilyInstance>().OrderBy(e => e.Id.Value).ToList();
    static double Volts(double x) => Wire.Tidy(UnitUtils.ConvertFromInternalUnits(x, UnitTypeId.Volts));
    static double Va(double x) => Math.Round(UnitUtils.ConvertFromInternalUnits(x, UnitTypeId.VoltAmperes), 1);
    /// <summary>Revit throws for what a circuit does not have yet, for example the length of one without a panel.</summary>
    static T? Known<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
    }

    public override JsonObject Read(Work work, Element e)
    {
        var c = (ElectricalSystem)e;
        var panel = c.BaseEquipment;
        var mode = Paths.FirstOrDefault(p => p.Mode == c.CircuitPathMode).Name;
        var told = new JsonObject
        {
            ["elements"] = new JsonArray(Members(c).Select(m => (JsonNode)new JsonObject { ["element"] = m.UniqueId }).ToArray()),
            ["system"] = Word(c.SystemType),
            ["panel"] = panel?.UniqueId, ["slot"] = panel is null ? null : Known(() => c.StartSlot),
            ["rating_a"] = c.SystemType == ElectricalSystemType.PowerCircuit ? Known(() => c.Rating) : null,
            ["frame_a"] = c.SystemType == ElectricalSystemType.PowerCircuit ? Known(() => c.Frame) : null,
            ["load_name"] = c.LoadName, ["wire_type"] = c.SystemType == ElectricalSystemType.PowerCircuit ? c.WireType?.UniqueId : null,
            ["path"] = panel is null ? null : mode,
            ["path_mm"] = panel is not null && mode == "custom" ? new JsonArray(c.GetCircuitPath().Select(p => (JsonNode)new JsonObject { ["point_mm"] = Facts.Mm(p) }).ToArray()) : null,
        };
        return told;
    }

    /// <summary>What Revit computes: told about a circuit and after it is made.</summary>
    static IEnumerable<(string Name, JsonNode? Value)> Computed(ElectricalSystem c)
    {
        yield return ("number", c.BaseEquipment is null ? null : c.CircuitNumber);
        if (c.SystemType != ElectricalSystemType.PowerCircuit) yield break;
        yield return ("poles", Known(() => c.PolesNumber));
        yield return ("voltage_v", Known(() => c.Voltage) is { } v ? Volts(v) : null);
        yield return ("load_va", Va(c.ApparentLoad));
        yield return ("current_a", Math.Round(c.ApparentCurrent, 2));
        yield return ("phases_va", new JsonArray(Va(c.ApparentLoadPhaseA), Va(c.ApparentLoadPhaseB), Va(c.ApparentLoadPhaseC)));
        yield return ("length_mm", Known(() => c.Length) is { } l ? Math.Round(l.Mm()) : null);
        yield return ("voltage_drop_v", Known(() => c.VoltageDrop) is { } d ? Math.Round(Volts(d), 2) : null);
        yield return ("wire", c.WireSizeString);
        // Where the length is measured along now: a path of one's own starts at the same point, at the panel connector.
        if (c.BaseEquipment is not null) yield return ("route_mm", new JsonArray(c.GetCircuitPath().Select(p => (JsonNode)Facts.Mm(p)).ToArray()));
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        foreach (var (name, value) in Computed((ElectricalSystem)e)) values[name] = value;
    }

    public override void Prove(Work work, Element e, Args asked, Sheet s)
    {
        foreach (var (name, value) in Computed((ElectricalSystem)e)) s.Add(name, null, value, true);
    }

    static List<FamilyInstance> Asked(Work work, Args a)
    {
        var all = a.List("elements").Select(i => work.Get<FamilyInstance>(i, "element")).ToList();
        return all.GroupBy(e => e.Id).FirstOrDefault(g => g.Count() > 1) is { } twice ? throw new Refusal("bad_args", $"'{work.Words(twice.First())}' is named twice", a.Where("elements")) : all;
    }

    public override string KnownBy => "elements";
    public override Element? Twin(Work work, Args asked)
    {
        var ids = Asked(work, asked).Select(e => e.Id).ToHashSet();
        return new FilteredElementCollector(work.Doc).OfClass(typeof(ElectricalSystem)).Cast<ElectricalSystem>()
            .FirstOrDefault(c => Is(c) && c.SystemType == TypeFor(asked) && c.Elements.Size == ids.Count && Members(c).All(m => ids.Contains(m.Id)));
    }

    /// <summary>Revit says only that nothing fits, so the reason is looked for here, one device at a time.</summary>
    static void Fits(Work work, IReadOnlyList<FamilyInstance> devices, ElectricalSystemType type, ElectricalSystem? own, string at)
    {
        (double Volts, int Poles, string Whose)? first = null;
        foreach (var device in devices)
        {
            var words = work.Words(device);
            var sockets = device.MEPModel?.ConnectorManager?.Connectors.Cast<Connector>().Where(c => c.Domain == Domain.DomainElectrical).ToList() ?? [];
            if (sockets.Count == 0) throw new Refusal("not_supported", $"'{words}' has no electrical connector: it cannot be connected. A connector is added in the family", at);
            bool Takes(Connector c) => type == ElectricalSystemType.PowerCircuit
                ? c.ElectricalSystemType is ElectricalSystemType.PowerCircuit or ElectricalSystemType.PowerBalanced or ElectricalSystemType.PowerUnBalanced
                : c.ElectricalSystemType == type;
            var fit = sockets.Where(Takes).ToList();
            if (fit.Count == 0)
                throw new Refusal("not_supported", $"'{words}' has no connector for such a circuit, it has: {string.Join(", ", sockets.Select(c => c.ElectricalSystemType.ToString()).Distinct())}", at);
            // A panel is also listed with the circuits it feeds itself: those do not take its connector.
            var taken = device.MEPModel!.GetElectricalSystems()?.Where(s => s.Id != own?.Id && s.SystemType == type && s.BaseEquipment?.Id != device.Id).ToList() ?? [];
            if (taken.Count >= fit.Count && taken is [var busy, ..])
                throw new Refusal("exists_different", $"'{words}' is already in circuit '{work.Words(busy)}': remove it from there first (circuit.change elements)", at);
            if (type != ElectricalSystemType.PowerCircuit) continue;
            if (fit[0].GetMEPConnectorInfo() is not MEPFamilyConnectorInfo info) continue;
            if (info.GetConnectorParameterValue(new ElementId(BuiltInParameter.RBS_ELEC_VOLTAGE)) is not DoubleParameterValue volts
                || info.GetConnectorParameterValue(new ElementId(BuiltInParameter.RBS_ELEC_NUMBER_OF_POLES)) is not IntegerParameterValue poles) continue;
            var now = (Volts: Volts(volts.Value), poles.Value, words);
            if (first is null) first = now;
            else if (Math.Abs(first.Value.Volts - now.Volts) > 0.5 || first.Value.Poles != now.Value)
                throw new Refusal("revit_refused", $"Devices in one circuit have the same voltage and number of poles: '{first.Value.Whose}' has {first.Value.Volts} V and {first.Value.Poles}, '{words}' has {now.Volts} V and {now.Value}", at);
        }
    }

    static ElementSet Set(IEnumerable<FamilyInstance> devices)
    {
        var set = new ElementSet();
        foreach (var d in devices) set.Insert(d);
        return set;
    }

    static void Feed(Work work, ElectricalSystem c, Args a)
    {
        var panel = work.Get<FamilyInstance>(a, "panel");
        var words = work.Words(panel);
        var at = a.Where("panel");
        if (panel.MEPModel is not ElectricalEquipment equipment) throw new Refusal("bad_args", $"'{words}' is not a panel", at);
        var system = panel.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM) is { } p ? work.Doc.GetElement(p.AsElementId()) as DistributionSysType : null;
        if (c.SystemType == ElectricalSystemType.PowerCircuit && system is null)
        {
            var possible = new FilteredElementCollector(work.Doc).OfClass(typeof(DistributionSysType)).Cast<DistributionSysType>().Where(equipment.IsValidDistributionSystem).Select(d => d.Name);
            throw new Refusal("revit_refused", $"Panel '{words}' has no distribution system set (element.set, param RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM, ref — the name of the system). Suitable: {string.Join("; ", possible)}", at);
        }
        try { c.SelectPanel(panel); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException e)
        {
            var needs = c.SystemType == ElectricalSystemType.PowerCircuit ? $" Circuit: {Known(() => c.Voltage) switch { { } v => Volts(v) + " V", null => "voltage unknown" }}, poles {Known(() => c.PolesNumber)}; panel: '{system?.Name}'." : "";
            throw new Refusal("revit_refused", $"Panel '{words}' does not take this circuit: voltage, number of poles, circuit kind or no free slots.{needs} Revit: {e.Message}", at);
        }
    }

    public override Element Create(Work work, Args a)
    {
        var devices = Asked(work, a);
        var type = TypeFor(a);
        Fits(work, devices, type, null, a.Where("elements"));
        var c = work.Stage.Put(ElectricalSystem.Create(work.Doc, devices.Select(d => d.Id).ToList(), type)
            ?? throw new Refusal("revit_refused", "Revit did not create a circuit from these devices", a.Where("elements")));
        work.Doc.Regenerate();
        // Before the panel: with the breaker it has at first Revit would warn of an overload that is not there.
        if (a.New("rating_a")) c.Rating = a.Number("rating_a");
        if (a.Has("panel")) Feed(work, c, a);
        Apply(work, c, a);
        return c;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var c = (ElectricalSystem)e;
        if (a.New("system")) throw new Refusal("not_supported", "The circuit kind cannot be changed: delete it and create another", a.Where("system"));
        if (a.New("elements"))
        {
            var (asked, now) = (Asked(work, a), Members(c));
            var add = asked.Where(d => now.All(m => m.Id != d.Id)).ToList();
            var remove = now.Where(m => asked.All(d => d.Id != m.Id)).ToList();
            Fits(work, asked, c.SystemType, c, a.Where("elements"));
            // Added first: a circuit emptied on the way would not take anything back.
            if (add.Count > 0 && !c.AddToCircuit(Set(add))) throw new Refusal("revit_refused", "Revit did not add the devices to the circuit: they have a different voltage or number of poles", a.Where("elements"));
            if (remove.Count > 0) c.RemoveFromCircuit(Set(remove));
        }
        if (a.New("rating_a")) c.Rating = a.Number("rating_a");
        if (a.New("panel"))
        {
            if (a.Has("panel")) Feed(work, c, a);
            else if (c.BaseEquipment is not null) c.DisconnectPanel();
        }
        Apply(work, c, a);
        return true;
    }

    static void Apply(Work work, ElectricalSystem c, Args a)
    {
        work.Doc.Regenerate();
        if (a.New("rating_a")) c.Rating = a.Number("rating_a");
        if (a.New("frame_a")) c.Frame = a.Number("frame_a");
        if (a.New("load_name")) c.LoadName = a.Text("load_name");
        if (a.New("wire_type")) c.WireType = work.Get<WireType>(a, "wire_type");
        if (a.AnyNew("path", "path_mm")) Route(c, a);
        if (a.New("slot")) Place(work, c, a);
    }

    static void Route(ElectricalSystem c, Args a)
    {
        var mode = a.TextOr("path") ?? "custom";
        if (c.BaseEquipment is null) throw new Refusal("bad_args", "Only a circuit with a panel has a path", a.Where("path"));
        if (mode != "custom") { c.CircuitPathMode = Paths.First(p => p.Name == mode).Mode; return; }
        if (!a.Has("path_mm")) throw new Refusal("bad_args", "For your own path name path_mm", a.Where("path_mm"));
        var points = a.List("path_mm").Select(i => i.Numbers("point_mm")).Select(p => new XYZ(p[0].Ft(), p[1].Ft(), p[2].Ft())).ToList();
        try { c.SetCircuitPath(points); }
        catch (Autodesk.Revit.Exceptions.ArgumentException e)
        {
            throw new Refusal("revit_refused", $"Revit did not accept the path: it starts at the panel connector (not at its insertion point), segments go vertically or in plan. {e.Message}", a.Where("path_mm"));
        }
    }

    /// <summary>The place in a panel is moved in its schedule, which is made for the moment when the panel has none.</summary>
    static void Place(Work work, ElectricalSystem c, Args a)
    {
        var (doc, slot, at) = (work.Doc, a.Whole("slot", 0), a.Where("slot"));
        doc.Regenerate();
        if (c.BaseEquipment is not { } panel) throw new Refusal("bad_args", "Only a circuit with a panel has a slot", at);
        if (c.StartSlot == slot) return;
        var view = new FilteredElementCollector(doc).OfClass(typeof(PanelScheduleView)).Cast<PanelScheduleView>().FirstOrDefault(v => !v.IsTemplate && v.GetPanel() == panel.Id);
        var made = view is null;
        view ??= PanelScheduleView.CreateInstanceView(doc, panel.Id);
        Slots.Move(work, view, c, slot, at);
        if (made) doc.Delete(view.Id);
    }
}
