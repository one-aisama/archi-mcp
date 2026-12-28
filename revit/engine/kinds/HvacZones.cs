using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>Spaces that one system heats and cools. Every space that is in no such zone stands in Revit's default one.</summary>
sealed class ZoneKind : ElementKind
{
    public override string Name => "hvac_zone";
    public override string Group => "spaces";
    public override string Title => "HVAC zone of spaces, with design temperatures and outdoor air";
    public override string Synonyms => "heating zone, ventilation zone, air conditioning zone, hvac zone, thermal zone";
    public override Type? UniqueByName => typeof(Zone);
    // Zones of electrical area based loads are of the same class.
    public override bool Is(Element e) => e is Zone { IsDefaultZone: false, Category.BuiltInCategory: BuiltInCategory.OST_HVAC_Zones };

    /// <summary>A number of the zone: the parameter that keeps it and the unit the agent gives it in.</summary>
    sealed record Number(string Field, string Title, BuiltInParameter Parameter, ForgeTypeId? Unit, double Scale, double Min, double Max)
    {
        /// <summary>The switch without which Revit does not count with the value.</summary>
        public BuiltInParameter? Use { get; init; }
    }

    static readonly Number[] Numbers =
    [
        new("heating_c", "Design temperature for heating, °C", BuiltInParameter.ZONE_HEATING_SET_POINT_PARAM, UnitTypeId.Celsius, 1, -100, 100),
        new("cooling_c", "Design temperature for cooling, °C", BuiltInParameter.ZONE_COOLING_SET_POINT_PARAM, UnitTypeId.Celsius, 1, -100, 100),
        new("heating_air_c", "Supply air temperature for heating, °C", BuiltInParameter.ZONE_HEATING_AIR_TEMPERATURE_PARAM, UnitTypeId.Celsius, 1, -100, 200),
        new("cooling_air_c", "Supply air temperature for cooling, °C", BuiltInParameter.ZONE_COOLING_AIR_TEMPERATURE_PARAM, UnitTypeId.Celsius, 1, -100, 100),
        new("humidification_percent", "Humidity below which the air is humidified, %", BuiltInParameter.ZONE_HUMIDIFICATION_SET_POINT_PARAM, null, 100, 0, 100) { Use = BuiltInParameter.ZONE_USE_HUMIDIFICATION_SETPOINT_PARAM },
        new("dehumidification_percent", "Humidity above which the air is dehumidified, %", BuiltInParameter.ZONE_DEHUMIDIFICATION_SET_POINT_PARAM, null, 100, 0, 100) { Use = BuiltInParameter.ZONE_USE_DEHUMIDIFICATION_SETPOINT_PARAM },
        new("outdoor_person_m3_h", "Outdoor air per person, m³/h", BuiltInParameter.ZONE_OUTSIDE_AIR_PER_PERSON_PARAM, UnitTypeId.CubicMetersPerHour, 1, 0, 1e4) { Use = BuiltInParameter.ZONE_USE_OUTSIDE_AIR_PER_PERSON_PARAM },
        new("outdoor_area_m3_h_m2", "Outdoor air per m² of floor, m³/(h·m²)", BuiltInParameter.ZONE_OUTSIDE_AIR_PER_AREA_PARAM, UnitTypeId.CubicMetersPerHourSquareMeter, 1, 0, 1e4) { Use = BuiltInParameter.ZONE_USE_OUTSIDE_AIR_PER_AREA_PARAM },
        new("air_changes_h", "Air change rate with outdoor air, 1/h", BuiltInParameter.ZONE_OA_RATE_PER_ACH_PARAM, null, 1, 0, 1e3) { Use = BuiltInParameter.ZONE_USE_AIR_CHANGES_PER_HOUR_PARAM },
    ];

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Zone name"),
        Field.Ref<Level>("level", "Zone level") with { Moves = true },
        new("spaces", Kind.List, "Spaces of the zone: all that must be in it; a space not named leaves the zone") { Optional = true, AnyOrder = true, Item = [Field.Ref<Space>("space", "Space")] },
        .. Numbers.Select(n => new Field(n.Field, Kind.Number, n.Title) { Optional = true, Min = n.Min, Max = n.Max }),
    ];

    static List<Space> Members(Zone zone) => zone.Spaces.Cast<Space>().ToList();

    public override JsonObject Read(Work work, Element e)
    {
        var zone = (Zone)e;
        var values = new JsonObject
        {
            ["name"] = zone.Name, ["level"] = work.Doc.GetElement(zone.LevelId)?.UniqueId,
            ["spaces"] = new JsonArray(Members(zone).OrderBy(s => Pattern.Ordered(s.Number), StringComparer.Ordinal).Select(s => (JsonNode)new JsonObject { ["space"] = s.UniqueId }).ToArray()),
        };
        foreach (var n in Numbers)
            values[n.Field] = zone.get_Parameter(n.Parameter) is { HasValue: true } p && (n.Use is not { } use || zone.get_Parameter(use)?.AsInteger() == 1) ? Math.Round(n.Unit is null ? p.AsDouble() * n.Scale : UnitUtils.ConvertFromInternalUnits(p.AsDouble(), n.Unit), 4) : null;
        return values;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var zone = (Zone)e;
        var members = Members(zone);
        values["area_m2"] = Math.Round(UnitUtils.ConvertFromInternalUnits(members.Sum(s => s.Area), UnitTypeId.SquareMeters), 3);
        values["volume_m3"] = Math.Round(UnitUtils.ConvertFromInternalUnits(members.Sum(s => Math.Max(0, s.Volume)), UnitTypeId.CubicMeters), 3);
        values["people"] = Math.Round(members.Sum(s => s.NumberofPeople), 2);
    }

    public override Element Create(Work work, Args a)
    {
        CheckName(work, a, null);
        var zone = work.Doc.Create.NewZone(work.Get<Level>(a, "level"), work.Stage.Phase);
        zone.Name = a.Text("name");
        Write(work, zone, a);
        return zone;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("level")) return false;
        if (a.New("name"))
        {
            CheckName(work, a, e.Id);
            ((Zone)e).Name = a.Text("name");
        }
        Write(work, (Zone)e, a);
        return true;
    }

    static void CheckName(Work work, Args a, ElementId? own)
    {
        if (new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_HVAC_Zones).OfType<Zone>().Any(z => z.Id != own && Work.Same(z.Name, a.Text("name"))))
            throw new Refusal("exists_different", $"Zone '{a.Text("name")}' already exists, take another name", a.Where("name"));
    }

    static void Write(Work work, Zone zone, Args a)
    {
        foreach (var n in Numbers)
        {
            if (!a.New(n.Field)) continue;
            var value = n.Unit is null ? a.Number(n.Field) / n.Scale : UnitUtils.ConvertToInternalUnits(a.Number(n.Field), n.Unit);
            // Outdoor air of its own is counted only when the zone does not take it from the types of its spaces.
            if (n.Field.StartsWith("outdoor") || n.Field == "air_changes_h") zone.get_Parameter(BuiltInParameter.ZONE_SPACE_OUTDOOR_AIR_OPTION_PARAM)?.Take(1);
            if (n.Use is { } use) zone.get_Parameter(use)?.Take(1);
            if (zone.get_Parameter(n.Parameter) is not { } p || !p.Take(value)) throw new Refusal("revit_refused", $"Revit does not allow setting on the zone: {n.Title}", a.Where(n.Field));
        }
        if (!a.New("spaces")) return;
        var wanted = a.List("spaces").Select(item => work.Get<Space>(item, "space")).ToDictionary(s => s.Id);
        var now = Members(zone).ToDictionary(s => s.Id);
        SpaceSet Set(IEnumerable<Space> spaces)
        {
            var set = new SpaceSet();
            foreach (var s in spaces) set.Insert(s);
            return set;
        }
        try
        {
            if (now.Keys.Except(wanted.Keys).ToList() is { Count: > 0 } gone) zone.RemoveSpaces(Set(gone.Select(id => now[id])));
            if (wanted.Keys.Except(now.Keys).ToList() is { Count: > 0 } come) zone.AddSpaces(Set(come.Select(id => wanted[id])));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not change the members of the zone: {e.Message} The spaces must be of the same phase as the zone", a.Where("spaces")); }
    }
}
