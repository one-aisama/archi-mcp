using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>Settings of the electrical part: each goes by its name, and Revit keeps the rest of it as it was made.</summary>
abstract class ElectricalSettingKind<T> : ElementKind where T : Element
{
    protected static readonly Field NameField = new("name", Kind.Text, "Name");
    public override string Group => "electrical";
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T;

    public override Element Create(Work work, Args a)
    {
        var made = Make(work, a);
        Rename(made, a);
        return work.Stage.Put(made);
    }

    protected abstract T Make(Work work, Args a);

    public override bool Change(Work work, Element e, Args a)
    {
        if (Fields.FirstOrDefault(f => f.Name != "name" && a.New(f.Name)) is { } fixedOne && !Set(work, (T)e, a))
            throw new Refusal("not_supported", $"{fixedOne.Title}: Revit does not change this on an existing setting. Create a new one with another name", a.Where(fixedOne.Name));
        if (a.New("name")) Rename(e, a);
        return true;
    }

    /// <summary>Writes what Revit lets change; false when it lets nothing.</summary>
    protected virtual bool Set(Work work, T e, Args a) => false;

    protected static ElectricalSetting Settings(Document doc) => ElectricalSetting.GetElectricalSettings(doc);
}

sealed class VoltageKind : ElectricalSettingKind<VoltageType>
{
    public override string Name => "voltage_type";
    public override string Title => "project voltage with tolerance";
    public override string Synonyms => "220 volts, 380 volts, voltage, voltage type, voltage tolerance";
    public override Field[] Fields =>
    [
        NameField, new("volts", Kind.Number, "Voltage, V") { Min = 1, Max = 1_000_000 },
        new("min_volts", Kind.Number, "Lowest allowed, V") { Min = 1, Max = 1_000_000 },
        new("max_volts", Kind.Number, "Highest allowed, V") { Min = 1, Max = 1_000_000 },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var v = (VoltageType)e;
        return new() { ["name"] = v.Name, ["volts"] = Wire.Tidy(v.ActualValue), ["min_volts"] = Wire.Tidy(v.MinValue), ["max_volts"] = Wire.Tidy(v.MaxValue) };
    }

    protected override VoltageType Make(Work work, Args a)
    {
        if (a.Number("min_volts") > a.Number("volts") || a.Number("volts") > a.Number("max_volts")) throw new Refusal("bad_args", "Must be min_volts ≤ volts ≤ max_volts", a.Where("volts"));
        // Unlike elements, a voltage definition is kept and asked in plain volts.
        return Settings(work.Doc).AddVoltageType(a.Text("name"), a.Number("volts"), a.Number("min_volts"), a.Number("max_volts"));
    }
}

sealed class DistributionSystemKind : ElectricalSettingKind<DistributionSysType>
{
    public override string Name => "distribution_system";
    public override string Title => "distribution system: phases, wires, voltages";
    public override string Synonyms => "three-phase supply, distribution system, three-phase panel, phase system, wiring scheme";
    static Field Voltage(string name, string title) => Field.Ref<VoltageType>(name, title) with { Optional = true, None = true };
    public override Field[] Fields =>
    [
        NameField, new("phases", Kind.Number, "Number of phases: 1 or 3") { Whole = true, Min = 1, Max = 3 },
        new("configuration", Kind.Choice, "Connection of the three phases: wye, delta, none for single phase") { Options = ["wye", "delta", "none"] },
        new("wires", Kind.Number, "Number of wires") { Whole = true, Min = 2, Max = 4 },
        Voltage("line_to_line", "Line-to-line voltage (voltage_type)"), Voltage("line_to_ground", "Line-to-ground voltage (voltage_type)"),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var d = (DistributionSysType)e;
        return new()
        {
            ["name"] = d.Name, ["phases"] = d.ElectricalPhase == ElectricalPhase.ThreePhase ? 3 : 1,
            ["configuration"] = d.ElectricalPhaseConfiguration switch { ElectricalPhaseConfiguration.Wye => "wye", ElectricalPhaseConfiguration.Delta => "delta", _ => "none" },
            ["wires"] = d.NumWires, ["line_to_line"] = d.VoltageLineToLine?.UniqueId, ["line_to_ground"] = d.VoltageLineToGround?.UniqueId,
        };
    }

    protected override DistributionSysType Make(Work work, Args a)
    {
        var phases = a.Whole("phases", 1);
        if (phases == 2) throw new Refusal("bad_args", "The number of phases is 1 or 3", a.Where("phases"));
        var configuration = a.Text("configuration");
        if ((phases == 3) != (configuration != "none")) throw new Refusal("bad_args", "Three phases take configuration wye or delta, one phase takes none", a.Where("configuration"));
        VoltageType? Named(string field) => a.Has(field) ? work.Get<VoltageType>(a, field) : null;
        return Settings(work.Doc).AddDistributionSysType(a.Text("name"), phases == 3 ? ElectricalPhase.ThreePhase : ElectricalPhase.SinglePhase,
            configuration switch { "wye" => ElectricalPhaseConfiguration.Wye, "delta" => ElectricalPhaseConfiguration.Delta, _ => ElectricalPhaseConfiguration.Undefined },
            a.Whole("wires", 0), Named("line_to_line"), Named("line_to_ground"));
    }
}

sealed class DemandFactorKind : ElectricalSettingKind<ElectricalDemandFactorDefinition>
{
    static readonly (string Name, ElectricalDemandFactorRule Rule)[] Rules =
    [
        ("constant", ElectricalDemandFactorRule.Constant), ("by_quantity", ElectricalDemandFactorRule.QuantityTable), ("by_load", ElectricalDemandFactorRule.LoadTable),
        ("by_quantity_portions", ElectricalDemandFactorRule.QuantityTablePerPortion), ("by_load_portions", ElectricalDemandFactorRule.LoadTablePerPortion),
    ];

    public override string Name => "demand_factor";
    public override string Title => "demand factor";
    public override string Synonyms => "coincidence factor, diversity factor, simultaneity factor, demand coefficient, utilization factor";
    public override Field[] Fields =>
    [
        NameField,
        new("rule", Kind.Choice, "constant: one for all; by_quantity: by the number of fixtures; by_load: by the load in VA; *_portions: its own share for each step") { Options = Rules.Select(r => r.Name).ToArray() },
        new("steps", Kind.List, "Steps in order; constant has one")
        {
            Item =
            [
                new("from", Kind.Number, "From: number of fixtures or VA") { Min = 0, Optional = true, Otherwise = 0 },
                new("to", Kind.Number, "To; null: no limit") { Min = 0, Optional = true, None = true },
                new("percent", Kind.Number, "Factor, %") { Min = 0, Max = 1000 },
            ],
        },
    ];

    /// <summary>Loads are kept in Revit's units of apparent power, quantities as they are.</summary>
    static bool Loads(ElectricalDemandFactorRule rule) => rule is ElectricalDemandFactorRule.LoadTable or ElectricalDemandFactorRule.LoadTablePerPortion;

    public override JsonObject Read(Work work, Element e)
    {
        var d = (ElectricalDemandFactorDefinition)e;
        var loads = Loads(d.RuleType);
        JsonNode? Bound(double x) => x >= 1e30 || x == double.MaxValue ? null : Wire.Tidy(loads ? UnitUtils.ConvertFromInternalUnits(x, UnitTypeId.VoltAmperes) : x);
        var steps = d.GetValues().OrderBy(v => v.MinRange).Select(v => (JsonNode)(d.RuleType == ElectricalDemandFactorRule.Constant
            ? new JsonObject { ["from"] = 0, ["to"] = null, ["percent"] = Wire.Tidy(v.Factor * 100) }
            : new JsonObject { ["from"] = Bound(v.MinRange), ["to"] = Bound(v.MaxRange), ["percent"] = Wire.Tidy(v.Factor * 100) }));
        return new() { ["name"] = d.Name, ["rule"] = Rules.First(r => r.Rule == d.RuleType).Name, ["steps"] = new JsonArray(steps.ToArray()) };
    }

    protected override ElectricalDemandFactorDefinition Make(Work work, Args a)
    {
        var made = ElectricalDemandFactorDefinition.Create(work.Doc, a.Text("name"));
        Set(work, made, a);
        return made;
    }

    protected override bool Set(Work work, ElectricalDemandFactorDefinition e, Args a)
    {
        var rule = Rules.First(r => r.Name == a.Text("rule")).Rule;
        var steps = a.List("steps").ToList();
        if (rule == ElectricalDemandFactorRule.Constant && steps.Count != 1) throw new Refusal("bad_args", "A constant factor has one step", a.Where("steps"));
        double Bound(double x) => Loads(rule) ? UnitUtils.ConvertToInternalUnits(x, UnitTypeId.VoltAmperes) : x;
        var values = steps.Select(s =>
        {
            var value = new ElectricalDemandFactorValue { Factor = s.Number("percent") / 100 };
            if (rule == ElectricalDemandFactorRule.Constant) return value;
            value.MinRange = Bound(s.Number("from"));
            if (s.Has("to")) value.MaxRange = Bound(s.Number("to"));
            else value.SetMaxRangeToUnlimited();
            return value;
        }).ToList();
        e.RuleType = rule;
        e.SetValues(values);
        return true;
    }
}

sealed class LoadClassKind : ElectricalSettingKind<ElectricalLoadClassification>
{
    public override string Name => "load_class";
    public override string Title => "load classification with its demand factor";
    public override string Synonyms => "load type, load class, load category, kind of load, demand classification";
    public override Field[] Fields => [NameField, Field.Ref<ElectricalDemandFactorDefinition>("demand_factor", "Demand factor (demand_factor)")];

    public override JsonObject Read(Work work, Element e)
    {
        var c = (ElectricalLoadClassification)e;
        return new() { ["name"] = c.Name, ["demand_factor"] = work.Doc.GetElement(c.DemandFactorId)?.UniqueId };
    }

    protected override ElectricalLoadClassification Make(Work work, Args a)
    {
        var made = ElectricalLoadClassification.Create(work.Doc, a.Text("name"));
        Set(work, made, a);
        return made;
    }

    protected override bool Set(Work work, ElectricalLoadClassification e, Args a)
    {
        e.DemandFactorId = work.Get<ElectricalDemandFactorDefinition>(a, "demand_factor").Id;
        return true;
    }
}

sealed class WireTypeKind : ElectricalSettingKind<WireType>
{
    public override string Name => "wire_type";
    public override string Title => "wire type: material, temperature rating, insulation, maximum size, neutral conductor";
    public override string Synonyms => "wire grade, cable grade, wire type, cable type, conductor type";
    public override Field[] Fields =>
    [
        NameField, new("material", Kind.Text, "Material, as named in the wiring settings"), new("temperature", Kind.Text, "Temperature rating from the settings of this material"),
        new("insulation", Kind.Text, "Insulation from this temperature rating"), new("max_size", Kind.Text, "Maximum size from this temperature rating"),
        new("neutral_multiplier", Kind.Number, "Neutral conductor size relative to the phase conductor, times") { Min = 0, Max = 10, Optional = true, Otherwise = 1 },
        new("neutral_required", Kind.Bool, "Whether a neutral conductor is needed") { Optional = true, Otherwise = true },
        new("neutral_mode", Kind.Choice, "How to size the neutral: by unbalanced current or as a phase conductor") { Options = ["unbalanced", "as_hot"], Optional = true, Otherwise = "unbalanced" },
        new("conduit", Kind.Text, "Conduit type from the wiring settings; not named: the first") { Optional = true, Computed = true },
    ];

    static T Named<T>(System.Collections.IEnumerable all, Func<T, string> name, Args a, string field)
    {
        var list = all.Cast<T>().ToList();
        return list.FirstOrDefault(x => Work.Same(name(x), a.Text(field))) ?? throw new Refusal("not_found", $"There is no '{a.Text(field)}'. Existing: {string.Join(", ", list.Select(name))}", a.Where(field));
    }

    public override JsonObject Read(Work work, Element e)
    {
        var t = (WireType)e;
        return new()
        {
            ["name"] = t.Name, ["material"] = t.WireMaterial?.Name, ["temperature"] = t.TemperatureRating?.Name, ["insulation"] = t.Insulation?.Name, ["max_size"] = t.MaxSize?.Size,
            ["neutral_multiplier"] = t.NeutralMultiplier, ["neutral_required"] = t.NeutralRequired, ["neutral_mode"] = t.NeutralSize == NeutralMode.UnbalancedCurrent ? "unbalanced" : "as_hot",
            ["conduit"] = t.Conduit?.Name,
        };
    }

    static (WireMaterialType Material, TemperatureRatingType Temperature, InsulationType Insulation, WireSize Size, WireConduitType Conduit) Parts(Work work, Args a)
    {
        var settings = Settings(work.Doc);
        var material = Named<WireMaterialType>(settings.WireMaterialTypes, x => x.Name, a, "material");
        var temperature = Named<TemperatureRatingType>(material.TemperatureRatings, x => x.Name, a, "temperature");
        var conduit = a.Has("conduit") ? Named<WireConduitType>(settings.WireConduitTypes, x => x.Name, a, "conduit")
            : settings.WireConduitTypes.Cast<WireConduitType>().FirstOrDefault() ?? throw new Refusal("not_found", "The wiring settings have no conduit type", a.Where("conduit"));
        return (material, temperature, Named<InsulationType>(temperature.InsulationTypes, x => x.Name, a, "insulation"), Named<WireSize>(temperature.WireSizes, x => x.Size, a, "max_size"), conduit);
    }

    static NeutralMode Mode(Args a) => a.Text("neutral_mode") == "as_hot" ? NeutralMode.HotConductorSize : NeutralMode.UnbalancedCurrent;

    protected override WireType Make(Work work, Args a)
    {
        var p = Parts(work, a);
        return Settings(work.Doc).AddWireType(a.Text("name"), p.Material, p.Temperature, p.Insulation, p.Size, a.Number("neutral_multiplier"), a.Flag("neutral_required"), Mode(a), p.Conduit);
    }

    protected override bool Set(Work work, WireType t, Args a)
    {
        if (a.AnyNew("material", "temperature", "insulation", "max_size", "conduit"))
        {
            var p = Parts(work, a);
            (t.WireMaterial, t.TemperatureRating, t.Insulation, t.MaxSize, t.Conduit) = (p.Material, p.Temperature, p.Insulation, p.Size, p.Conduit);
        }
        if (a.New("neutral_multiplier")) t.NeutralMultiplier = a.Number("neutral_multiplier");
        if (a.New("neutral_required")) t.NeutralRequired = a.Flag("neutral_required");
        if (a.New("neutral_mode")) t.NeutralSize = Mode(a);
        return true;
    }
}
