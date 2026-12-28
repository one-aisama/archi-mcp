using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>The space of the heating and ventilation discipline: a volume with its loads and airflows.</summary>
sealed class SpaceKind : ElementKind
{
    public override string Name => "space";
    public override string Group => "spaces";
    public override string Title => "HVAC space inside closed walls or separators, with loads and airflows";
    public override string Synonyms => "space, ventilated room, HVAC space, MEP space, mechanical space";
    public override bool Is(Element e) => e is Space { Location: not null };

    public static IEnumerable<Space> Placed(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPSpaces).WhereElementIsNotElementType().OfType<Space>().Where(s => s.Location is not null);

    static readonly (string Key, ConditionType Value)[] Conditions =
    [
        ("heated", ConditionType.Heated), ("cooled", ConditionType.Cooled), ("heated_and_cooled", ConditionType.HeatedAndCooled),
        ("unconditioned", ConditionType.Unconditioned), ("vented", ConditionType.Vented), ("naturally_vented", ConditionType.NaturallyVentedOnly),
    ];

    /// <summary>A number of the space kept in Revit's units: how it is called, where it is and what measures it.</summary>
    sealed record Number(string Field, string Title, BuiltInParameter Parameter, ForgeTypeId Unit, double Max);

    static readonly Number[] Numbers =
    [
        new("lighting_w", "Lighting: power for the whole space, W", BuiltInParameter.ROOM_DESIGN_LIGHTING_LOAD_PARAM, UnitTypeId.Watts, 1e8),
        new("power_w", "Equipment: power for the whole space, W", BuiltInParameter.ROOM_DESIGN_POWER_LOAD_PARAM, UnitTypeId.Watts, 1e8),
        new("sensible_w_person", "Sensible heat per person, W", BuiltInParameter.ROOM_PEOPLE_SENSIBLE_HEAT_GAIN_PER_PERSON_PARAM, UnitTypeId.Watts, 1e4),
        new("latent_w_person", "Latent heat per person, W", BuiltInParameter.ROOM_PEOPLE_LATENT_HEAT_GAIN_PER_PERSON_PARAM, UnitTypeId.Watts, 1e4),
        new("supply_m3_h", "Required supply air, m³/h", BuiltInParameter.ROOM_DESIGN_SUPPLY_AIRFLOW_PARAM, UnitTypeId.CubicMetersPerHour, 1e7),
        new("return_m3_h", "Required return airflow, m³/h", BuiltInParameter.ROOM_DESIGN_RETURN_AIRFLOW_PARAM, UnitTypeId.CubicMetersPerHour, 1e7),
        new("exhaust_m3_h", "Required exhaust, m³/h", BuiltInParameter.ROOM_DESIGN_EXHAUST_AIRFLOW_PARAM, UnitTypeId.CubicMetersPerHour, 1e7),
        new("heating_w", "Design heating load, W: the calculated value is written here", BuiltInParameter.ROOM_DESIGN_HEATING_LOAD_PARAM, UnitTypeId.Watts, 1e9),
        new("cooling_w", "Design heat gain (cooling load), W", BuiltInParameter.ROOM_DESIGN_COOLING_LOAD_PARAM, UnitTypeId.Watts, 1e9),
    ];

    public override Field[] Fields =>
    [
        Field.Ref<Level>("level", "Level") with { Moves = true }, new("point_mm", Kind.Point, "Point inside the space [x, y], mm") { Moves = true },
        new("name", Kind.Text, "Name; if not given, taken from the architectural room the space stands in") { Optional = true },
        new("number", Kind.Text, "Number; if not given, taken from the room if it is free") { Optional = true },
        Field.Ref<Level>("upper_level", "Upper level. If not given at creation, the next level above, so that the volumes of the floors do not overlap") with { Optional = true },
        Field.Mm("top_mm", "Top of the space: offset from the upper level (upper_level)") with { Optional = true },
        Field.Mm("bottom_mm", "Bottom of the space: offset from its level") with { Optional = true },
        Field.Ref<HVACLoadSpaceType>("space_type", "Space type (space_type.create)") with { Optional = true },
        Field.Ref<MEPBuildingConstruction>("construction", "Envelope constructions for the calculation (space_construction.create). null: as for the building") with { Optional = true, None = true },
        new("condition", Kind.Choice, "How it is served: heated: heating, cooled: cooling, heated_and_cooled, unconditioned: not heated, vented: ventilation, naturally_vented: natural ventilation") { Optional = true, Options = Conditions.Keys() },
        new("people", Kind.Number, "People: as a number. null: by the space type") { Optional = true, None = true, Min = 0, Max = 1e6, Of = "area_per_person_m2" },
        new("area_per_person_m2", Kind.Number, "People: m² per person. null: by the space type or as a number (people)") { Optional = true, None = true, Min = 0.01, Max = 1e6, Of = "people" },
        .. Numbers.Select(n => new Field(n.Field, Kind.Number, n.Title) { Optional = true, Min = 0, Max = n.Max }),
    ];

    static double Out(Element e, BuiltInParameter which, ForgeTypeId unit) => Math.Round(UnitUtils.ConvertFromInternalUnits(e.get_Parameter(which).AsDouble(), unit), 4);
    static double M2(double area) => Math.Round(UnitUtils.ConvertFromInternalUnits(area, UnitTypeId.SquareMeters), 4);
    static double M3(double volume) => Math.Round(UnitUtils.ConvertFromInternalUnits(volume, UnitTypeId.CubicMeters), 4);
    static string Called(Space s) => s.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() ?? "";

    public override JsonObject Read(Work work, Element e)
    {
        var space = (Space)e;
        var unit = space.OccupancyUnit;
        var values = new JsonObject
        {
            ["level"] = space.Level?.UniqueId, ["point_mm"] = space.Location is LocationPoint p ? Plan.Point(p.Point) : null,
            ["name"] = Called(space), ["number"] = space.Number, ["upper_level"] = work.Doc.GetElement(space.get_Parameter(BuiltInParameter.ROOM_UPPER_LEVEL).AsElementId())?.UniqueId,
            ["top_mm"] = space.LimitOffset.Mm(), ["bottom_mm"] = space.BaseOffset.Mm(),
            ["space_type"] = work.Doc.GetElement(space.SpaceTypeId) is HVACLoadSpaceType t ? t.UniqueId : null,
            ["construction"] = work.Doc.GetElement(space.get_Parameter(BuiltInParameter.ROOM_CONSTRUCTION_SET_PARAM).AsElementId()) is MEPBuildingConstruction set ? set.UniqueId : null,
            ["condition"] = Conditions.FirstOrDefault(c => c.Value == space.ConditionType).Key,
            ["people"] = unit == OccupancyUnit.NumberOfPeople ? Math.Round(space.NumberofPeople, 4) : null,
            ["area_per_person_m2"] = unit == OccupancyUnit.AreaPerPerson ? M2(space.AreaperPerson) : null,
        };
        foreach (var n in Numbers) values[n.Field] = Out(space, n.Parameter, n.Unit);
        return values;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var space = (Space)e;
        var enclosed = space.Area > 0;
        values["area_m2"] = enclosed ? M2(space.Area) : null;
        values["volume_m3"] = enclosed && space.Volume > 0 ? M3(space.Volume) : null;
        values["perimeter_mm"] = enclosed ? space.Perimeter.Mm() : null;
        values["room"] = space.Room is { } room ? $"{room.Number} {room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString()}" : null;
        values["zone"] = space.Zone is { IsDefaultZone: false } zone ? zone.Name : null;
        values["people_total"] = enclosed ? Math.Round(space.NumberofPeople, 2) : null;
        values["calculated_heating_w"] = Calculated(space, BuiltInParameter.ROOM_CALCULATED_HEATING_LOAD_PARAM, UnitTypeId.Watts);
        values["calculated_cooling_w"] = Calculated(space, BuiltInParameter.ROOM_CALCULATED_COOLING_LOAD_PARAM, UnitTypeId.Watts);
        values["actual_supply_m3_h"] = Calculated(space, BuiltInParameter.ROOM_ACTUAL_SUPPLY_AIRFLOW_PARAM, UnitTypeId.CubicMetersPerHour);
    }

    // Revit shows zero for what it has not calculated.
    static double? Calculated(Space s, BuiltInParameter which, ForgeTypeId unit) => s.get_Parameter(which) is { HasValue: true } p && p.AsDouble() > 0 ? Math.Round(UnitUtils.ConvertFromInternalUnits(p.AsDouble(), unit), 2) : null;

    /// <summary>What a calculation of loads takes from the space itself.</summary>
    public static JsonObject Loads(Work work, Space space)
    {
        var type = work.Doc.GetElement(space.SpaceTypeId) as HVACLoadSpaceType;
        var row = new JsonObject
        {
            ["space"] = space.UniqueId, ["number"] = space.Number, ["name"] = Called(space), ["level"] = space.Level.Name,
            ["area_m2"] = M2(space.Area), ["volume_m3"] = space.Volume > 0 ? M3(space.Volume) : null, ["height_mm"] = space.UnboundedHeight.Mm(),
            ["type"] = type?.Name, ["condition"] = Conditions.FirstOrDefault(c => c.Value == space.ConditionType).Key, ["people"] = Math.Round(space.NumberofPeople, 2),
        };
        foreach (var n in Numbers) row[n.Field] = Out(space, n.Parameter, n.Unit);
        row.Remove("heating_w");
        row.Remove("cooling_w");
        if (type is not null) LoadTypeKind.AddSchedules(type, row);
        return row;
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.ROOM_NAME, BuiltInParameter.ROOM_NUMBER, BuiltInParameter.ROOM_LEVEL_ID, BuiltInParameter.ROOM_UPPER_LEVEL, BuiltInParameter.ROOM_UPPER_OFFSET, BuiltInParameter.ROOM_LOWER_OFFSET, BuiltInParameter.ROOM_SPACE_TYPE_PARAM, BuiltInParameter.ROOM_CONDITION_TYPE_PARAM, BuiltInParameter.ROOM_CONSTRUCTION_SET_PARAM];
    public override BuiltInParameter[] Watches => [BuiltInParameter.ROOM_PHASE];

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var (x, y) = a.Point("point_mm");
        var phase = work.Stage.Phase;
        var at = new XYZ(x.Ft(), y.Ft(), level.ProjectElevation);
        // Revit would put a second space over the first one and only warn about it.
        if (work.Doc.GetSpaceAtPoint(at + XYZ.BasisZ, phase) is { } taken && taken.LevelId == level.Id)
            throw new Refusal("exists_different", $"There is already a space here, '{work.Words(taken)}'. To change it: space.change", a.Where("point_mm"));
        var space = work.Doc.Create.NewSpace(level, phase, new UV(at.X, at.Y));
        work.Doc.Regenerate();
        if (!(space.Area > 0)) throw NotEnclosed(phase, a);
        // Revit's own default height of 4 m would reach into the floor above.
        if (!a.Has("upper_level") && !a.Has("top_mm") && new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>()
                .Where(l => l.ProjectElevation - level.ProjectElevation >= 1800.0.Ft()).MinBy(l => l.ProjectElevation) is { } above)
        {
            space.Set(BuiltInParameter.ROOM_UPPER_LEVEL, above.Id, a.Where("level"));
            space.Set(BuiltInParameter.ROOM_UPPER_OFFSET, Math.Min(0, space.BaseOffset), a.Where("level"));
            work.Doc.Regenerate();
        }
        // A room of the floor below that is high enough to reach here does not lend its name.
        var room = space.Room is { } r && (r.Document.IsLinked || r.LevelId == level.Id) ? r : null;
        if (!a.Has("name") && room?.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() is { Length: > 0 } called) space.Set(BuiltInParameter.ROOM_NAME, called, a.Where("point_mm"));
        if (a.Has("number")) SetNumber(work, space, a);
        else if (room is { Number.Length: > 0 } && !Placed(work.Doc).Any(s => s.Id != space.Id && s.Number == room.Number)) space.Number = room.Number;
        Write(work, space, a);
        return work.Stage.Put(space);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var space = (Space)e;
        if (a.New("level")) return false;
        if (a.New("number")) SetNumber(work, space, a);
        if (a.New("point_mm"))
        {
            var (at, (x, y)) = (((LocationPoint)space.Location).Point, a.Point("point_mm"));
            ElementTransformUtils.MoveElement(work.Doc, space.Id, new XYZ(x.Ft() - at.X, y.Ft() - at.Y, 0));
            work.Doc.Regenerate();
            if (!(space.Area > 0)) throw NotEnclosed(Stage.Of(space), a);
        }
        Write(work, space, a);
        return true;
    }

    static void SetNumber(Work work, Space space, Args a)
    {
        var number = a.Text("number");
        if (Placed(work.Doc).Any(s => s.Id != space.Id && s.Number == number)) throw new Refusal("exists_different", $"A space with number '{number}' already exists, take another number", a.Where("number"));
        space.Number = number;
    }

    static void Write(Work work, Space space, Args a)
    {
        if (a.New("name")) space.Set(BuiltInParameter.ROOM_NAME, a.Text("name"), a.Where("name"));
        if (a.New("upper_level")) space.Set(BuiltInParameter.ROOM_UPPER_LEVEL, work.Get<Level>(a, "upper_level").Id, a.Where("upper_level"));
        if (a.New("top_mm")) space.Set(BuiltInParameter.ROOM_UPPER_OFFSET, a.Number("top_mm").Ft(), a.Where("top_mm"));
        if (a.New("bottom_mm")) space.Set(BuiltInParameter.ROOM_LOWER_OFFSET, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        // The type first: it brings its own people, heat and airflows, and what is named here goes over them.
        if (a.New("space_type")) space.SpaceTypeId = work.Get<HVACLoadSpaceType>(a, "space_type").Id;
        if (a.New("construction") && a.Has("construction")) space.SpaceConstruction.CurrentConstruction = work.Get<MEPBuildingConstruction>(a, "construction");
        else if (!a.Has("construction") && a.Named("construction")) space.Set(BuiltInParameter.ROOM_CONSTRUCTION_SET_PARAM, ElementId.InvalidElementId, a.Where("construction"));
        if (a.New("condition")) space.ConditionType = Conditions.Of(a.Text("condition"));
        if (a.New("people") && a.Has("people"))
        {
            space.OccupancyUnit = OccupancyUnit.NumberOfPeople;
            space.NumberofPeople = a.Number("people");
        }
        else if (a.New("area_per_person_m2") && a.Has("area_per_person_m2"))
        {
            space.OccupancyUnit = OccupancyUnit.AreaPerPerson;
            work.Doc.Regenerate();
            // The property of the API refuses every value here, the parameter takes it.
            space.Set(BuiltInParameter.ROOM_AREA_PER_PERSON_PARAM, UnitUtils.ConvertToInternalUnits(a.Number("area_per_person_m2"), UnitTypeId.SquareMeters), a.Where("area_per_person_m2"));
        }
        // A null that is asked for by name gives the people back to the type of the space.
        else if (!a.Has("people") && !a.Has("area_per_person_m2") && (a.Named("people") || a.Named("area_per_person_m2"))) space.OccupancyUnit = OccupancyUnit.BySpaceType;
        // Switching the heat of people to own values empties both of them, so what the type gave is put back first.
        if (a.AnyNew("sensible_w_person", "latent_w_person") && space.BaseHeatLoadOn != BaseLoadOn.kUseEnteredLoad)
        {
            BuiltInParameter[] heat = [BuiltInParameter.ROOM_PEOPLE_SENSIBLE_HEAT_GAIN_PER_PERSON_PARAM, BuiltInParameter.ROOM_PEOPLE_LATENT_HEAT_GAIN_PER_PERSON_PARAM];
            var had = heat.Select(p => space.get_Parameter(p).AsDouble()).ToArray();
            space.BaseHeatLoadOn = BaseLoadOn.kUseEnteredLoad;
            work.Doc.Regenerate();
            for (var i = 0; i < heat.Length; i++) space.get_Parameter(heat[i]).Set(had[i]);
        }
        foreach (var n in Numbers)
        {
            if (!a.New(n.Field)) continue;
            // Own values are taken only once the space no longer goes by its type in them; a load is then told as a whole, not per area.
            if (n.Field == "lighting_w") (space.LightingLoadUnit, _) = (BaseLoadOn.kUseEnteredLoad, space.get_Parameter(BuiltInParameter.ROOM_LIGHTING_LOAD_UNITS_PARAM).Set(1));
            if (n.Field == "power_w") (space.PowerLoadUnit, _) = (BaseLoadOn.kUseEnteredLoad, space.get_Parameter(BuiltInParameter.ROOM_POWER_LOAD_UNITS_PARAM).Set(1));
            work.Doc.Regenerate();
            space.Set(n.Parameter, UnitUtils.ConvertToInternalUnits(a.Number(n.Field), n.Unit), a.Where(n.Field));
        }
    }

    static Refusal NotEnclosed(Phase? phase, Args a) => new("not_enclosed", $"A space does not form here: in phase '{phase?.Name}' the walls and separators around the point are not closed or the point is inside a wall. Close them (wall.create, space_separator.create) or give another point", a.Where("point_mm"));
}

/// <summary>A line that bounds spaces where there is no wall.</summary>
sealed class SpaceSeparatorKind : RoomSeparatorKind
{
    public override string Name => "space_separator";
    public override string Group => "spaces";
    public override string Title => "space separator; Revit snaps the ends to the wall axes";
    public override string Synonyms => "space boundary, space separation line, space separator, separator line, HVAC space boundary";
    protected override BuiltInCategory Category => BuiltInCategory.OST_MEPSpaceSeparationLines;
    protected override ModelCurve Draw(Document doc, SketchPlane plane, CurveArray curves, ViewPlan view) => doc.Create.NewSpaceBoundaryLines(plane, curves, view).get_Item(0);
}

sealed class SpacesJob : FillJob
{
    public override string Name => "job.spaces";
    public override string Title => "Spaces in all enclosed areas of a level where there are none yet; names and numbers from the architectural rooms";
    public override string Synonyms => "place spaces, spaces from rooms, place all spaces, spaces on level, auto place spaces";
    protected override string Command => "space.create";
    protected override BuiltInCategory Category => BuiltInCategory.OST_MEPSpaces;
    protected override Field Called => new("name", Kind.Text, "One name for all; if not given, from the rooms, refine later with space.change") { Optional = true };
    protected override Field Pattern => base.Pattern with { Optional = true, Title = "Your own numbers: {n}: the number, {n:00}: with leading zeros, {level}: level name. If not given, from the rooms" };

    /// <summary>
    /// Revit's own "spaces everywhere" needs a tag family in the project, so places are found one by one: a space is put
    /// wherever there may be a free one, and what comes out of it is looked at.
    /// </summary>
    protected override (List<XYZ> Places, int Small) Free(Work work, Level level, ViewPlan plan, double least)
    {
        var (doc, phase) = (work.Doc, work.Stage.Phase);
        var (made, small) = (new List<Space>(), 0);
        foreach (var point in Candidates(work, level))
        {
            if (doc.GetSpaceAtPoint(point + XYZ.BasisZ, phase) is { } taken && taken.LevelId == level.Id) continue;
            var space = doc.Create.NewSpace(level, phase, new UV(point.X, point.Y));
            doc.Regenerate();
            if (space.Area >= least) { made.Add(space); continue; }
            if (space.Area > 0) small++;
            doc.Delete(space.Id);
        }
        return (made.Select(Heart.Of).OfType<XYZ>().ToList(), small);
    }

    /// <summary>Points that may stand in places without a space: in rooms here and in links, in free enclosed areas, beside space separators.</summary>
    static List<XYZ> Candidates(Work work, Level level)
    {
        var (doc, phase, height) = (work.Doc, work.Stage.Phase, level.ProjectElevation);
        var found = new List<XYZ>();
        void Add(XYZ p) => found.Add(new XYZ(p.X, p.Y, height));
        foreach (var room in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.LevelId == level.Id && r.Area > 0 && Stage.Of(r)?.Id == phase.Id))
            if (room.Location is LocationPoint at) Add(at.Point);
        var free = doc.get_PlanTopology(level, phase).Circuits.Cast<PlanCircuit>().Where(c => !c.IsRoomLocated).Select(c => doc.Create.NewRoom(doc.Create.NewRoom(phase), c)).ToList();
        doc.Regenerate();
        foreach (var heart in free.Select(Heart.Of).OfType<XYZ>().ToList()) Add(heart);
        doc.Delete(free.Select(r => r.Id).ToList());
        foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            if (link.GetLinkDocument() is not { } other) continue;
            var shift = link.GetTotalTransform();
            foreach (var room in new FilteredElementCollector(other).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Area > 0))
                if (room.Location is LocationPoint at && shift.OfPoint(at.Point) is var p && Math.Abs(p.Z - height) < 1000.0.Ft()) Add(p);
        }
        foreach (var line in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPSpaceSeparationLines).OfType<ModelCurve>().Where(l => Math.Abs(l.GeometryCurve.GetEndPoint(0).Z - height) < 0.01))
        {
            var (middle, along) = (line.GeometryCurve.Evaluate(0.5, true), line.GeometryCurve.ComputeDerivatives(0.5, true).BasisX.Normalize());
            var across = XYZ.BasisZ.CrossProduct(along) * 300.0.Ft();
            Add(middle + across);
            Add(middle - across);
        }
        return found;
    }
}
