using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;

namespace Archi.Revit.Engine;

/// <summary>What a kind of room or of building brings to the loads: people, heat, outdoor air, temperatures, schedules.</summary>
abstract class LoadTypeKind : ElementKind
{
    public override string Group => "loads";

    /// <summary>A number of the type: its unit for the agent and the property that keeps it in Revit's units.</summary>
    sealed record Number(string Field, string Title, double Max, Func<HVACLoadType, double> Get, Action<HVACLoadType, double> Set, ForgeTypeId? Unit);

    static readonly Number[] Numbers =
    [
        new("area_per_person_m2", "Area per person, m²", 1e5, t => t.AreaPerPerson, (t, x) => t.AreaPerPerson = x, UnitTypeId.SquareMeters),
        new("sensible_w_person", "Sensible heat per person, W", 1e4, t => t.SensibleHeatGainPerPerson, (t, x) => t.SensibleHeatGainPerPerson = x, UnitTypeId.Watts),
        new("latent_w_person", "Latent heat per person, W", 1e4, t => t.LatentHeatGainPerPerson, (t, x) => t.LatentHeatGainPerPerson = x, UnitTypeId.Watts),
        new("lighting_w_m2", "Lighting, W/m²", 1e4, t => t.LightingLoadDensity, (t, x) => t.LightingLoadDensity = x, UnitTypeId.WattsPerSquareMeter),
        new("power_w_m2", "Equipment, W/m²", 1e4, t => t.PowerLoadDensity, (t, x) => t.PowerLoadDensity = x, UnitTypeId.WattsPerSquareMeter),
        new("outdoor_person_m3_h", "Outdoor air per person, m³/h", 1e4, t => t.OutdoorAirPerPerson, (t, x) => t.OutdoorAirPerPerson = x, UnitTypeId.CubicMetersPerHour),
        new("outdoor_area_m3_h_m2", "Outdoor air per m² of floor, m³/(h·m²)", 1e4, t => t.OutdoorAirPerArea, (t, x) => t.OutdoorAirPerArea = x, UnitTypeId.CubicMetersPerHourSquareMeter),
        new("air_changes_h", "Air change rate, 1/h", 1e3, t => t.AirChangesPerHour, (t, x) => t.AirChangesPerHour = x, null),
        new("heating_c", "Design temperature for heating, °C", 100, t => t.HeatingSetPoint, (t, x) => t.HeatingSetPoint = x, UnitTypeId.Celsius),
        new("cooling_c", "Design temperature for cooling, °C", 100, t => t.CoolingSetPoint, (t, x) => t.CoolingSetPoint = x, UnitTypeId.Celsius),
        new("humidification_percent", "Humidity below which the air is humidified, %", 100, t => t.HumidificationSetPoint * 100, (t, x) => t.HumidificationSetPoint = x / 100, null),
        new("dehumidification_percent", "Humidity above which the air is dehumidified, %", 100, t => t.DehumidificationSetPoint * 100, (t, x) => t.DehumidificationSetPoint = x / 100, null),
    ];

    static readonly (string Key, OutdoorAirFlowStandard Value)[] Methods =
    [
        ("people_and_area", OutdoorAirFlowStandard.ByPeopleAndByArea), ("max_people_area", OutdoorAirFlowStandard.MaxByPeople_ByArea), ("air_changes", OutdoorAirFlowStandard.ByACH),
        ("max_changes_area_people", OutdoorAirFlowStandard.MaxByACH_ByArea_ByPeople), ("max_changes_sum", OutdoorAirFlowStandard.MaxByACH_ByPeopleByArea),
    ];

    static readonly (string Field, string Title, ForgeTypeId Parameter)[] Times =
    [
        ("occupancy_schedule", "Annual occupancy schedule", ParameterTypeId.SpaceOccupancyScheduleParam), ("lighting_schedule", "Annual lighting schedule", ParameterTypeId.SpaceLightingScheduleParam),
        ("power_schedule", "Annual equipment schedule", ParameterTypeId.SpacePowerScheduleParam),
    ];

    /// <summary>Fields that only this sort of type has.</summary>
    protected virtual Field[] Own => [];
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        .. Numbers.Select(n => new Field(n.Field, Kind.Number, n.Title) { Optional = true, Min = n.Unit == UnitTypeId.Celsius ? -100 : 0, Max = n.Max }),
        new("outdoor_method", Kind.Choice, "How to calculate outdoor air: people_and_area is the sum for people and for area, max_people_area the larger of the two, air_changes by air change rate, max_changes_area_people the larger of air changes, area and people, max_changes_sum the larger of air changes and the sum") { Optional = true, Options = Methods.Keys() },
        .. Times.Select(t => Field.Ref<BuildingOperatingYearSchedule>(t.Field, t.Title + " (hvac_schedule.create)") with { Optional = true }),
        .. Own,
    ];

    static double Told(HVACLoadType t, Number n) => Math.Round(n.Unit is null ? n.Get(t) : UnitUtils.ConvertFromInternalUnits(n.Get(t), n.Unit), 4);

    public static void AddSchedules(HVACLoadType type, JsonObject row)
    {
        foreach (var (field, _, parameter) in Times)
            row[field] = type.GetParameter(parameter) is { } p && type.Document.GetElement(p.AsElementId()) is BuildingOperatingYearSchedule year ? year.ScheduleName : null;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var type = (HVACLoadType)e;
        var values = new JsonObject { ["name"] = Work.FullName(e) };
        foreach (var n in Numbers) values[n.Field] = Told(type, n);
        values["outdoor_method"] = Methods.FirstOrDefault(m => m.Value == type.OutdoorAirFlowStandard).Key;
        foreach (var (field, _, parameter) in Times) values[field] = type.GetParameter(parameter) is { } p && work.Doc.GetElement(p.AsElementId()) is BuildingOperatingYearSchedule year ? year.UniqueId : null;
        ReadOwn(type, values);
        return values;
    }

    protected virtual void ReadOwn(HVACLoadType type, JsonObject values) { }
    protected virtual void WriteOwn(HVACLoadType type, Args a) { }
    protected abstract HVACLoadType New(Document doc, string name, string at);
    protected abstract void Renamed(HVACLoadType type, string name);

    public override Element Create(Work work, Args a)
    {
        var type = New(work.Doc, Schedules.Named(a), a.Where("name"));
        Write(work, type, a);
        return type;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var type = (HVACLoadType)e;
        if (a.New("name")) Renamed(type, Schedules.Named(a));
        Write(work, type, a);
        return true;
    }

    void Write(Work work, HVACLoadType type, Args a)
    {
        foreach (var n in Numbers)
        {
            if (!a.New(n.Field)) continue;
            var value = n.Unit is null ? a.Number(n.Field) : UnitUtils.ConvertToInternalUnits(a.Number(n.Field), n.Unit);
            try { n.Set(type, value); }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("bad_args", $"Revit does not accept the value: {n.Title} = {a.Number(n.Field)}", a.Where(n.Field)); }
        }
        if (a.New("outdoor_method")) type.OutdoorAirFlowStandard = Methods.Of(a.Text("outdoor_method"));
        foreach (var (field, title, parameter) in Times)
        {
            if (!a.New(field)) continue;
            var schedule = work.Get<BuildingOperatingYearSchedule>(a, field);
            if (type.GetParameter(parameter) is not { } p || !p.Take(schedule.Id)) throw new Refusal("revit_refused", $"Revit does not allow setting: {title}", a.Where(field));
        }
        WriteOwn(type, a);
    }
}

sealed class SpaceTypeKind : LoadTypeKind
{
    public override string Name => "space_type";
    public override string Title => "space type: what in it gives off heat, how much air is needed, what temperatures and schedules";
    public override string Synonyms => "space type, air exchange by space type";
    public override Type? UniqueByName => typeof(HVACLoadSpaceType);
    public override bool Is(Element e) => e is HVACLoadSpaceType;
    protected override HVACLoadType New(Document doc, string name, string at) => HVACLoadSpaceType.IsNameUnique(doc, name) ? HVACLoadSpaceType.Create(doc, name)
        : throw new Refusal("exists_different", $"Space type '{name}' already exists", at);
    protected override void Renamed(HVACLoadType type, string name) => ((HVACLoadSpaceType)type).SpaceTypeName = name;
}

sealed class BuildingTypeKind : LoadTypeKind
{
    public override string Name => "building_type";
    public override string Title => "building type for load calculation: working hours and default values";
    public override string Synonyms => "building type, building working hours";
    public override Type? UniqueByName => typeof(HVACLoadBuildingType);
    public override bool Is(Element e) => e is HVACLoadBuildingType;
    protected override HVACLoadType New(Document doc, string name, string at) => HVACLoadBuildingType.IsNameUnique(doc, name) ? HVACLoadBuildingType.Create(doc, name)
        : throw new Refusal("exists_different", $"Building type '{name}' already exists", at);
    protected override void Renamed(HVACLoadType type, string name) => ((HVACLoadBuildingType)type).BuildingTypeName = name;

    protected override Field[] Own =>
    [
        new("opening_time", Kind.Text, "Start of work, HH:MM") { Optional = true }, new("closing_time", Kind.Text, "End of work, HH:MM") { Optional = true },
        new("unoccupied_cooling_c", Kind.Number, "Cooling temperature outside working hours, °C") { Optional = true, Min = -100, Max = 100 },
    ];

    protected override void ReadOwn(HVACLoadType type, JsonObject values)
    {
        var building = (HVACLoadBuildingType)type;
        values["opening_time"] = building.OpeningTime;
        values["closing_time"] = building.ClosingTime;
        values["unoccupied_cooling_c"] = Math.Round(UnitUtils.ConvertFromInternalUnits(building.UnoccupiedCoolingSetPoint, UnitTypeId.Celsius), 4);
    }

    protected override void WriteOwn(HVACLoadType type, Args a)
    {
        var building = (HVACLoadBuildingType)type;
        foreach (var field in new[] { "opening_time", "closing_time" })
        {
            if (!a.New(field)) continue;
            var time = a.Text(field);
            if (!HVACLoadBuildingType.IsValidTime(time)) throw new Refusal("bad_args", $"'{time}' is not a time in the form HH:MM", a.Where(field));
            if (field == "opening_time") building.OpeningTime = time;
            else building.ClosingTime = time;
        }
        if (a.New("unoccupied_cooling_c")) building.UnoccupiedCoolingSetPoint = UnitUtils.ConvertToInternalUnits(a.Number("unoccupied_cooling_c"), UnitTypeId.Celsius);
    }
}
