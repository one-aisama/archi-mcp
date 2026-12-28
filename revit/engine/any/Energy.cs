using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>
/// The energy analytical model: Revit's own simplification of the building into spaces, surfaces and openings. It is
/// counted from the model at one moment and does not follow it, so it is made again after changes.
/// </summary>
sealed class EnergyModelCreate : EditCommand
{
    static readonly (string Key, EnergyAnalysisDetailModelTier Value)[] Tiers =
        [("rough", EnergyAnalysisDetailModelTier.FirstLevelBoundaries), ("full", EnergyAnalysisDetailModelTier.SecondLevelBoundaries), ("final", EnergyAnalysisDetailModelTier.Final)];

    public override string Name => "energy_model.create";
    public override string Group => "energy";
    public override string Title => "Create the building energy model (the previous one is deleted)";
    public override string Synonyms => "energy efficiency calculation, energy model, energy passport, energy analysis";
    public override Field[] Fields =>
    [
        new("from", Kind.Choice, "What to calculate from: spaces: from rooms or spaces (whichever is chosen in energy_settings.set), elements: from walls, floors and roofs") { Optional = true, Otherwise = "elements", Options = ["spaces", "elements"] },
        new("detail", Kind.Choice, "Level of detail: rough: volumes only, full: with the adjacent spaces behind each surface, final: also with thermal properties") { Optional = true, Otherwise = "full", Options = Tiers.Keys() },
        new("shading", Kind.Bool, "Include shading surfaces") { Optional = true, Otherwise = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        var old = EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(doc);
        EnergyAnalysisDetailModel? made = null;
        edit.Do(Title, () =>
        {
            if (old is not null) doc.Delete(old.Id);
            using var options = new EnergyAnalysisDetailModelOptions
            {
                Tier = Tiers.Of(a.Text("detail")), IncludeShadingSurfaces = a.Flag("shading"),
                EnergyModelType = a.Text("from") == "spaces" ? EnergyModelType.SpatialElement : EnergyModelType.BuildingElement,
            };
            try { made = EnergyAnalysisDetailModel.Create(doc, options); }
            catch (Autodesk.Revit.Exceptions.ApplicationException e)
            {
                throw new Refusal("revit_refused", $"Revit did not build the energy model: {e.Message} Closed volumes (walls, floor, roof) or placed rooms and spaces are needed", a.At);
            }
        });
        if (made is null || made.GetAnalyticalSpaces().Count == 0)
            throw new Refusal("revit_refused", "Revit found no closed volume in the model: check walls, floors, roof and rooms or spaces", a.At);
        edit.Adopt(made);
        edit.Prove(made.Id, "energy model", now => { if (now is null) throw Mismatch("Energy model", a.At, "created", "absent"); });
        edit.Row(new JsonObject { ["model"] = made.UniqueId, ["spaces"] = made.GetAnalyticalSpaces().Count, ["surfaces"] = made.GetAnalyticalSurfaces().Count, ["openings"] = made.GetAnalyticalOpenings().Count, ["replaced"] = old is not null });
    }
}

sealed class EnergyModelDelete : EditCommand
{
    public override string Name => "energy_model.delete";
    public override string Group => "energy";
    public override string Title => "Delete the building energy model";
    public override string Synonyms => "remove energy model";
    public override Field[] Fields => [];

    protected override void Apply(Edit edit)
    {
        var made = EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(edit.Doc) ?? throw new Refusal("not_found", "The file has no energy model", edit.Args.At);
        var id = made.Id;
        edit.Outcome.Own.Add(id);
        edit.Do(Title, () => edit.Outcome.Gone.UnionWith(edit.Doc.Delete(id)));
        edit.Row(new JsonObject { ["deleted"] = true });
    }
}

/// <summary>What the energy model consists of, and what of the building did not get into it.</summary>
sealed class EnergyModelCheck : CheckCommand
{
    public override string Name => "check.energy_model";
    public override string Title => "Contents of the energy model: spaces, surfaces by kind, openings and where the gaps are";
    public override string Synonyms => "gaps in energy model, check energy model";
    public override Field[] Fields =>
    [
        new("limit", Kind.Number, "How many spaces and examples to name") { Optional = true, Otherwise = 100, Whole = true, Min = 1, Max = 2000 },
    ];

    static double M2(double area) => Math.Round(UnitUtils.ConvertFromInternalUnits(area, UnitTypeId.SquareMeters), 2);

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, limit) = (work.Doc, (int)a.Number("limit"));
        var model = EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(doc) ?? throw new Refusal("not_found", "The file has no energy model: energy_model.create", a.At);
        var spaces = model.GetAnalyticalSpaces();
        var surfaces = model.GetAnalyticalSurfaces();
        var openings = model.GetAnalyticalOpenings();
        var kinds = new JsonObject();
        foreach (var g in surfaces.GroupBy(s => s.SurfaceType.ToString()).OrderBy(g => g.Key, StringComparer.Ordinal))
            kinds[g.Key] = new JsonObject { ["count"] = g.Count(), ["area_m2"] = M2(g.Sum(Area)) };
        var list = new JsonArray();
        var holes = new JsonArray();
        foreach (var space in spaces.Take(limit))
        {
            var own = space.GetAnalyticalSurfaces();
            var called = space.ComposedName is { Length: > 0 } name ? name : space.SpaceName;
            list.Add((JsonNode)new JsonObject { ["space"] = called, ["area_m2"] = M2(space.Area), ["volume_m3"] = Math.Round(UnitUtils.ConvertFromInternalUnits(space.Volume, UnitTypeId.CubicMeters), 2), ["surfaces"] = own.Count });
            // An air surface stands where no element of the model bounds the space.
            var air = own.Where(s => s.SurfaceType == EnergyAnalysisSurfaceType.Air).ToList();
            var without = new List<string>();
            if (!own.Any(s => s.SurfaceType is EnergyAnalysisSurfaceType.Roof or EnergyAnalysisSurfaceType.Ceiling)) without.Add("a top");
            if (!own.Any(s => s.SurfaceType is EnergyAnalysisSurfaceType.ExteriorFloor or EnergyAnalysisSurfaceType.InteriorFloor or EnergyAnalysisSurfaceType.Underground)) without.Add("a floor");
            if (air.Count > 0 || without.Count > 0)
            {
                var row = new JsonObject { ["space"] = called };
                if (air.Count > 0) row["open_m2"] = M2(air.Sum(Area));
                if (without.Count > 0) row["missing"] = string.Join(" and ", without);
                holes.Add((JsonNode)row);
            }
        }
        var answer = new JsonObject
        {
            ["spaces"] = spaces.Count, ["surfaces"] = surfaces.Count, ["openings"] = openings.Count, ["shading"] = model.GetAnalyticalShadingSurfaces().Count,
            ["by_type"] = kinds,
            ["openings_by_type"] = new JsonObject(openings.GroupBy(o => o.OpeningType.ToString()).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
            ["list"] = list, ["holes"] = holes,
        };
        // Rooms or spaces of the building that have no volume in the model.
        var placed = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfClass(typeof(SpatialElement)).Cast<SpatialElement>()
            .Where(s => s is Space or Autodesk.Revit.DB.Architecture.Room && s.Area > 0 && Stage.Of(s)?.Id == work.Stage.Phase.Id).ToList();
        var taken = spaces.Select(s => s.CADObjectUniqueId).ToHashSet();
        var lost = placed.Where(s => !taken.Contains(s.UniqueId)).ToList();
        if (taken.Count > 0 && placed.Any(s => taken.Contains(s.UniqueId)) && lost.Count > 0) answer["not_in_model"] = new JsonArray(lost.Take(limit).Select(s => (JsonNode)work.Words(s)).ToArray());
        return answer;
    }

    static double Area(EnergyAnalysisSurface s)
    {
        var loop = s.GetPolyloop().GetPoints();
        // A flat polygon: half the length of the summed cross products.
        var sum = XYZ.Zero;
        for (var i = 0; i < loop.Count; i++) sum += loop[i].CrossProduct(loop[(i + 1) % loop.Count]);
        return sum.GetLength() / 2;
    }
}

/// <summary>What the energy model is counted from and with.</summary>
sealed class EnergySettings : EditCommand
{
    public override string Name => "energy_settings.set";
    public override string Group => "energy";
    public override string Title => "Energy model and load settings: building type, ground level, what is taken as volumes, tolerances";
    public override string Synonyms => "building type for energy analysis, energy consumption parameters";
    public override Field[] Fields =>
    [
        new("building_type", Kind.Choice, "Building type from the gbXML list") { Optional = true, Options = Enum.GetNames<gbXMLBuildingType>() },
        Field.Ref<Level>("ground_level", "Ground level") with { Optional = true },
        new("volumes_of", Kind.Choice, "What is taken as volumes on gbXML export: architectural rooms or HVAC spaces") { Optional = true, Options = ["rooms", "spaces"] },
        new("use_spaces_or_rooms", Kind.Bool, "Analysis mode: true: by rooms and spaces, false: by building elements") { Optional = true },
        Field.Mm("core_offset_mm", "Perimeter zone depth", 0, 1e5) with { Optional = true },
        new("divide_perimeter", Kind.Bool, "Divide the floor into perimeter and core") { Optional = true },
        Field.Mm("sliver_tolerance_mm", "Gaps narrower than this are not counted as spaces", 0, 1e4) with { Optional = true },
        new("thermal_from_materials", Kind.Bool, "Take thermal properties from the model materials, not the typical ones by construction") { Optional = true },
    ];

    static JsonObject Read(Document doc)
    {
        var s = EnergyDataSettings.GetFromDocument(doc);
        return new()
        {
            ["building_type"] = s.BuildingType.ToString(), ["ground_level"] = (doc.GetElement(s.GroundPlane) as Level)?.Name,
            ["volumes_of"] = s.ExportCategory == new ElementId(BuiltInCategory.OST_MEPSpaces) ? "spaces" : "rooms",
            ["use_spaces_or_rooms"] = s.AnalysisType == AnalysisMode.RoomsOrSpaces,
            ["core_offset_mm"] = s.CoreOffset.Mm(), ["divide_perimeter"] = s.DividePerimeter, ["sliver_tolerance_mm"] = s.SliverSpaceTolerance.Mm(),
            ["thermal_from_materials"] = s.IncludeThermalProperties,
        };
    }

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        var settings = EnergyDataSettings.GetFromDocument(doc);
        var names = Fields.Select(f => f.Name).Where(a.Has).ToList();
        if (names.Count == 0) { edit.Row(Read(doc)); return; }
        var level = a.Has("ground_level") ? edit.Work.Get<Level>(a, "ground_level") : null;
        edit.Do(Title, () =>
        {
            try
            {
                if (a.Has("building_type")) settings.BuildingType = Enum.Parse<gbXMLBuildingType>(a.Text("building_type"));
                if (level is not null) settings.GroundPlane = level.Id;
                if (a.Has("volumes_of")) settings.ExportCategory = new ElementId(a.Text("volumes_of") == "spaces" ? BuiltInCategory.OST_MEPSpaces : BuiltInCategory.OST_Rooms);
                if (a.Has("use_spaces_or_rooms")) settings.AnalysisType = a.Flag("use_spaces_or_rooms") ? AnalysisMode.RoomsOrSpaces : AnalysisMode.BuildingElements;
                if (a.Has("core_offset_mm")) settings.CoreOffset = a.Number("core_offset_mm").Ft();
                if (a.Has("divide_perimeter")) settings.DividePerimeter = a.Flag("divide_perimeter");
                if (a.Has("sliver_tolerance_mm")) settings.SliverSpaceTolerance = a.Number("sliver_tolerance_mm").Ft();
                if (a.Has("thermal_from_materials")) settings.IncludeThermalProperties = a.Flag("thermal_from_materials");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException e) { throw new Refusal("revit_refused", $"Revit does not accept the value: {e.Message}", a.At); }
        });
        var got = Read(doc);
        var wrong = names.Where(n => n == "ground_level" ? settings.GroundPlane != level!.Id
            : n.EndsWith("_mm") ? Math.Abs(got[n]!.GetValue<double>() - a.Number(n)) > Sheet.LengthTolerance : got[n]?.ToString() != a.Json[n]?.ToString()).ToList();
        if (wrong.Count > 0) throw Mismatch($"Energy settings ({string.Join(", ", wrong)})", a.At, a.Json.DeepClone(), got.DeepClone());
        edit.Prove(settings.Id, "energy settings", now => { if (now is null) throw Mismatch("Energy settings", a.At, "present", "absent"); });
        edit.Row(got);
    }
}
