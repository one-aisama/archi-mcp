using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>A border of the areas whose electrical load is estimated by the square metre: besides walls and rooms.</summary>
sealed class LoadBoundaryKind : LineKind
{
    public override string Name => "load_boundary";
    public override string Group => "electrical";
    public override string Title => "area-based electrical load boundary";
    public override string Synonyms => "load boundary, load area boundary, electrical load zone, area load outline, load zone border";
    protected override BuiltInCategory Category => BuiltInCategory.OST_MEPLoadAreaSeparationLines;
    protected override Field[] Where => [Field.Ref<Level>("level", "Level")];

    protected override void ReadWhere(Work work, ModelCurve line, JsonObject values) => values["level"] = work.Doc.GetElement(line.LevelId)?.UniqueId;

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var curve = Geometry(a, level.ProjectElevation);
        try { return Exactly((ModelCurve)CurveElement.CreateAreaBasedLoadBoundaryLine(work.Doc, curve, level.Id), curve); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not build a load boundary here: {e.Message} A project with MEP disciplines is needed", a.Where("level")); }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("level")) return false;
        var line = (ModelCurve)e;
        line.SetGeometryCurve(Geometry(a, line.GeometryCurve.GetEndPoint(0).Z), true);
        return true;
    }
}

/// <summary>What a square metre of some use takes.</summary>
sealed class LoadDensityKind : ElementKind
{
    public override string Name => "electrical_load_type";
    public override string Group => "electrical";
    public override string Title => "area-based load type: VA per m², power factor";
    public override string Synonyms => "watts per square meter, power density, load density, area load type, va per square meter";
    public override Type? UniqueByName => typeof(AreaBasedLoadType);
    public override bool Is(Element e) => e is AreaBasedLoadType;

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("va_per_m2", Kind.Number, "Apparent power per m², VA") { Optional = true, Min = 0, Max = 1e6 },
        new("power_factor", Kind.Number, "Power factor, from 0 to 1") { Optional = true, Min = 0, Max = 1 },
        new("leading", Kind.Bool, "true: current leads voltage (capacitive load)") { Optional = true },
        new("load_class", Kind.Text, "Load classification by name, as in the project") { Optional = true },
    ];

    static ForgeTypeId Density => UnitTypeId.VoltAmperesPerSquareMeter;

    public override JsonObject Read(Work work, Element e)
    {
        var t = (AreaBasedLoadType)e;
        return new()
        {
            ["name"] = t.Name, ["va_per_m2"] = Math.Round(UnitUtils.ConvertFromInternalUnits(t.ApparentPowerDensity, Density), 4),
            ["power_factor"] = Math.Round(t.PowerFactor, 4), ["leading"] = t.PowerFactorState == PowerFactorStateType.Leading,
            ["load_class"] = work.Doc.GetElement(t.LoadClassification)?.Name,
        };
    }

    public override Element Create(Work work, Args a)
    {
        AreaBasedLoadType type;
        try { type = AreaBasedLoadType.Create(work.Doc, a.Text("name")); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not create load type '{a.Text("name")}': {e.Message}", a.Where("name")); }
        Write(work, type, a);
        return type;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name"))
        {
            try { e.Name = a.Text("name"); }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("exists_different", $"Name '{a.Text("name")}' is taken or not valid", a.Where("name")); }
        }
        Write(work, (AreaBasedLoadType)e, a);
        return true;
    }

    static void Write(Work work, AreaBasedLoadType type, Args a)
    {
        // The factor first: Revit keeps the true power and counts the apparent one anew when the factor changes.
        if (a.New("power_factor")) type.PowerFactor = a.Number("power_factor");
        if (a.New("leading")) type.PowerFactorState = a.Flag("leading") ? PowerFactorStateType.Leading : PowerFactorStateType.Lagging;
        if (a.New("va_per_m2")) type.ApparentPowerDensity = UnitUtils.ConvertToInternalUnits(a.Number("va_per_m2"), Density);
        else if ((a.New("power_factor")) && !a.Named("va_per_m2")) a.Yield("va_per_m2", Math.Round(UnitUtils.ConvertFromInternalUnits(type.ApparentPowerDensity, Density), 4));
        if (!a.New("load_class")) return;
        var all = new FilteredElementCollector(work.Doc).OfClass(typeof(ElectricalLoadClassification)).ToList();
        var found = all.FirstOrDefault(c => Work.Same(c.Name, a.Text("load_class")))
            ?? throw new Refusal("not_found", $"There is no classification '{a.Text("load_class")}'. Existing: {string.Join("; ", all.Select(c => c.Name))}", a.Where("load_class"));
        type.LoadClassification = found.Id;
    }
}

/// <summary>An element of the supply scheme that stands for nothing built yet: where power comes from and goes through.</summary>
sealed class PowerNodeKind : ElementKind
{
    static readonly Dictionary<string, ElectricalAnalyticalNodeType> Types = new()
    {
        ["source"] = ElectricalAnalyticalNodeType.PowerSource, ["bus"] = ElectricalAnalyticalNodeType.Bus, ["transformer"] = ElectricalAnalyticalNodeType.Transformer,
        ["transfer_switch"] = ElectricalAnalyticalNodeType.TransferSwitch, ["equipment"] = ElectricalAnalyticalNodeType.EquipmentLoad,
    };

    public override string Name => "power_node";
    public override string Group => "electrical";
    public override string Title => "node of the power distribution diagram: service entrance, bus, transformer, transfer switch, equipment load";
    public override string Synonyms => "service entrance, transformer, main switchboard, power distribution diagram, busway, transfer switch, switchboard";
    public override Type? UniqueByName => typeof(ElectricalAnalyticalNode);
    public override bool Is(Element e) => e is ElectricalAnalyticalNode;

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("type", Kind.Choice, "source: service entrance or generator, bus: panel or bus, transformer: transformer, transfer_switch: transfer switch, equipment: large load") { Options = [.. Types.Keys] },
        Field.Ref<DistributionSysType>("system", "Distribution system type of the node (for a transformer, on the input). Not named and the project has one: it is taken") with { Optional = true },
        Field.Ref<DistributionSysType>("secondary_system", "Transformer: distribution system type on the output") with { Optional = true },
        new("fed_from", Kind.List, "Which nodes it is fed from: one, up to two for a transfer switch; an empty list: none")
            { Optional = true, AnyOrder = true, Item = [Field.Ref<ElectricalAnalyticalNode>("node", "Upstream node")] },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var node = (ElectricalAnalyticalNode)e;
        return new()
        {
            ["name"] = node.Name, ["type"] = Types.FirstOrDefault(t => t.Value == node.NodeType).Key,
            ["system"] = SystemOf(work.Doc, node, BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM)?.UniqueId,
            ["secondary_system"] = SystemOf(work.Doc, node, BuiltInParameter.RBS_FAMILY_CONTENT_SECONDARY_DISTRIBSYS)?.UniqueId,
            ["fed_from"] = new JsonArray(node.GetUpstreamNodeIds().Select(id => (JsonNode)new JsonObject { ["node"] = work.Doc.GetElement(id)?.UniqueId }).ToArray()),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values) =>
        values["total_va"] = Math.Round(UnitUtils.ConvertFromInternalUnits(((ElectricalAnalyticalNode)e).TotalLoad, UnitTypeId.VoltAmperes), 2);

    public override Element Create(Work work, Args a)
    {
        var node = ElectricalAnalyticalNode.Create(work.Doc, Types[a.Text("type")], a.Text("name"));
        Write(work, node, a);
        return node;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("type")) return false;
        if (a.New("name")) e.Name = a.Text("name");
        Write(work, (ElectricalAnalyticalNode)e, a);
        return true;
    }

    static Element? SystemOf(Document doc, Element node, BuiltInParameter which) => node.get_Parameter(which) is { } p ? doc.GetElement(p.AsElementId()) as DistributionSysType : null;

    /// <summary>Revit joins two nodes only when both know their network: the only one of the project is taken for granted.</summary>
    static void Networks(Work work, ElectricalAnalyticalNode node, Args? a)
    {
        var all = new FilteredElementCollector(work.Doc).OfClass(typeof(DistributionSysType)).ToList();
        if (all.Count != 1) return;
        foreach (var (field, which) in new[] { ("system", BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM), ("secondary_system", BuiltInParameter.RBS_FAMILY_CONTENT_SECONDARY_DISTRIBSYS) })
        {
            if (node.get_Parameter(which) is not { IsReadOnly: false } p || p.AsElementId() != ElementId.InvalidElementId) continue;
            p.Set(all[0].Id);
            if (a is not null && !a.Named(field)) a.Yield(field, all[0].UniqueId);
        }
    }

    static void Write(Work work, ElectricalAnalyticalNode node, Args a)
    {
        if (a.New("system")) node.Set(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM, work.Get<DistributionSysType>(a, "system").Id, a.Where("system"));
        if (a.New("secondary_system")) node.Set(BuiltInParameter.RBS_FAMILY_CONTENT_SECONDARY_DISTRIBSYS, work.Get<DistributionSysType>(a, "secondary_system").Id, a.Where("secondary_system"));
        if (!a.New("fed_from")) return;
        var wanted = a.List("fed_from").Select(item => work.Get<ElectricalAnalyticalNode>(item, "node")).ToList();
        if (wanted.Count > 0)
        {
            Networks(work, node, a);
            foreach (var from in wanted) Networks(work, from, null);
        }
        work.Doc.Regenerate();
        foreach (var id in node.GetUpstreamNodeIds().Where(id => wanted.All(w => w.Id != id)).ToList()) node.DisconnectFromUpstreamNode(id);
        foreach (var from in wanted.Where(w => !node.GetUpstreamNodeIds().Contains(w.Id)))
        {
            if (!node.CanConnectToUpstreamNode(from.Id)) throw new Refusal("revit_refused", $"Node '{node.Name}' cannot be fed from '{from.Name}': Revit does not connect such a pair, the node's input is taken or suitable systems are not named for them (system, secondary_system)", a.Where("fed_from"));
            node.ConnectToUpstreamNode(from.Id);
        }
    }
}

/// <summary>Areas taken together as one load of the supply scheme.</summary>
sealed class AreaLoadKind : ElementKind
{
    public override string Name => "electrical_load_zone";
    public override string Group => "electrical";
    public override string Title => "area-based load: load areas, type, phases, which node feeds it";
    public override string Synonyms => "room power density, load area, area load, area-based load, load density";
    public override Type? UniqueByName => typeof(Zone);
    public override bool Is(Element e) => e is Zone zone && zone.GetDomainData() is AreaBasedLoadData;
    internal static bool IsArea(Element e) => e.Category?.BuiltInCategory == BuiltInCategory.OST_MEPLoadAreas && e is not ElementType;

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Ref<AreaBasedLoadType>("load_type", "Load type (electrical_load_type.create)") with { Optional = true },
        new("phases", Kind.Number, "Number of phases: 1 or 3") { Optional = true, Whole = true, Min = 1, Max = 3 },
        new("voltage_v", Kind.Number, "Load voltage, V. Not named: taken from the node on connection") { Optional = true, Min = 1, Max = 1e6 },
        new("areas", Kind.List, "Load areas (electrical_load_area.create makes them): all that are in the load; one not named leaves it")
            { Optional = true, AnyOrder = true, Item = [Field.Ref<Element>("area", "Load zone", IsArea)] },
        Field.Ref<ElectricalAnalyticalNode>("fed_from", "Node that feeds it") with { Optional = true, None = true },
    ];

    static AreaBasedLoadData Data(Element e) => (AreaBasedLoadData)((Zone)e).GetDomainData();

    public override JsonObject Read(Work work, Element e)
    {
        var data = Data(e);
        return new()
        {
            ["name"] = e.Name, ["level"] = work.Doc.GetElement(((Zone)e).LevelId)?.UniqueId,
            ["load_type"] = work.Doc.GetElement(data.AreaBasedLoadType)?.UniqueId, ["phases"] = data.PhasesNumber,
            ["areas"] = new JsonArray(data.GetElectricalLoadAreas().Select(id => (JsonNode)new JsonObject { ["area"] = work.Doc.GetElement(id)?.UniqueId }).ToArray()),
            ["voltage_v"] = Math.Round(UnitUtils.ConvertFromInternalUnits(data.Voltage, UnitTypeId.Volts), 2),
            ["fed_from"] = work.Doc.GetElement(data.GetUpstreamNodeId())?.UniqueId,
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var data = Data(e);
        values["apparent_va"] = Math.Round(UnitUtils.ConvertFromInternalUnits(data.ApparentLoad, UnitTypeId.VoltAmperes), 2);
        values["true_w"] = Math.Round(UnitUtils.ConvertFromInternalUnits(data.TrueLoad, UnitTypeId.Watts), 2);
        values["current_a"] = Math.Round(UnitUtils.ConvertFromInternalUnits(data.Current, UnitTypeId.Amperes), 3);
    }

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        CheckName(work, a, null);
        Zone zone;
        try { zone = Zone.CreateAreaBasedLoad(work.Doc, a.Text("name"), level.Id, work.Stage.Phase.Id); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not create the load: {e.Message} A project with MEP disciplines is needed", a.Where("name")); }
        work.Doc.Regenerate();
        Write(work, zone, a);
        return zone;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("level")) return false;
        if (a.New("name"))
        {
            CheckName(work, a, e.Id);
            e.Name = a.Text("name");
        }
        Write(work, (Zone)e, a);
        return true;
    }

    static void CheckName(Work work, Args a, ElementId? own)
    {
        if (new FilteredElementCollector(work.Doc).OfClass(typeof(Zone)).Cast<Zone>().Any(z => z.Id != own && z.GetDomainData() is AreaBasedLoadData && Work.Same(z.Name, a.Text("name"))))
            throw new Refusal("exists_different", $"Load '{a.Text("name")}' already exists, take another name", a.Where("name"));
    }

    static void Write(Work work, Zone zone, Args a)
    {
        var data = (AreaBasedLoadData)zone.GetDomainData();
        try
        {
            if (a.New("phases"))
            {
                var phases = (int)a.Number("phases");
                if (phases == 2) throw new Refusal("bad_args", "The number of phases is 1 or 3", a.Where("phases"));
                data.PhasesNumber = phases;
            }
            if (a.New("voltage_v")) data.Voltage = UnitUtils.ConvertToInternalUnits(a.Number("voltage_v"), UnitTypeId.Volts);
            if (a.New("load_type")) data.AreaBasedLoadType = work.Get<AreaBasedLoadType>(a, "load_type").Id;
            if (a.New("areas"))
            {
                var wanted = a.List("areas").Select(item => work.Get<Element>(item, "area").Id).ToHashSet();
                var now = data.GetElectricalLoadAreas().ToHashSet();
                foreach (var id in now.Except(wanted)) data.RemoveElectricalLoadArea(id);
                foreach (var id in wanted.Except(now)) data.AddElectricalLoadArea(id);
            }
            if (!a.Named("fed_from")) return;
            if (data.GetUpstreamNodeId() != ElementId.InvalidElementId) data.DisconnectFromUpstreamNode();
            if (!a.Has("fed_from")) return;
            var from = work.Get<ElectricalAnalyticalNode>(a, "fed_from");
            var theirs = from.get_Parameter(BuiltInParameter.MEP_ANALYTICAL_ELEC_VOLTAGE)?.AsDouble() ?? 0;
            double V(double v) => Math.Round(UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Volts));
            work.Doc.Regenerate();
            if (!data.CanConnectToUpstreamNode(from.Id) && theirs > 0 && !a.Named("voltage_v"))
            {
                data.Voltage = theirs;
                a.Yield("voltage_v", Math.Round(UnitUtils.ConvertFromInternalUnits(theirs, UnitTypeId.Volts), 2));
                work.Doc.Regenerate();
            }
            if (!data.CanConnectToUpstreamNode(from.Id))
                throw new Refusal("revit_refused", $"The load cannot be fed from '{from.Name}': the load has {V(data.Voltage)} V, phases: {data.PhasesNumber}, the node has {V(theirs)} V. Name a system for the node, and voltage_v and phases for the load to match it", a.Where("fed_from"));
            data.ConnectToUpstreamNode(from.Id);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not change the load: {e.Message}", a.At); }
    }
}
