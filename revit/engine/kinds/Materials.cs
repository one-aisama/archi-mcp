using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class MaterialKind : ElementKind
{
    public override string Name => "material";
    public override string Group => "materials";
    public override string Title => "material: heat, strength, look on drawings and in pictures";
    public override string Synonyms => "concrete, brick, tile, porcelain stoneware, wood, plaster, finish material, replace material hatch, material color, steel, glass, "
        + "material properties, parquet, laminate, linoleum, ceramic tile, aerated concrete, mineral wool, insulation, drywall, metal, aluminum, copper, material is missing, new material, "
        + "material library, material weight, plaster in a layer";
    public override Type UniqueByName => typeof(Material);
    public override bool Is(Element e) => e is Material;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Material name"),
        new("conductivity_w_mk", Kind.Number, "Thermal conductivity, W/(m·°C)") { Min = 0.001, Max = 500, Optional = true },
        new("density_kg_m3", Kind.Number, "Density, kg/m³") { Min = 0.1, Max = 25000, Optional = true },
        new("heat_capacity_j_kgk", Kind.Number, "Specific heat capacity, J/(kg·°C)") { Min = 1, Max = 20000, Optional = true },
        Look.ColourField("color", "Color in 3D views"),
        new("transparency", Kind.Number, "Transparency, %") { Optional = true, Whole = true, Min = 0, Max = 100 },
        Hatch("surface", "Surface pattern", null),
        Hatch("cut", "Cut pattern, drafting only", e => ((FillPatternElement)e).GetFillPattern().Target == FillPatternTarget.Drafting),
        Field.Ref<AppearanceAssetElement>("appearance", "Appearance in realistic pictures: one of those in the project. If not named on creation: a plain one of the color of the material") with { Optional = true, None = true },
        new("strength", Kind.Group, "Strength and elasticity, structures are analyzed with them. null: remove") { Optional = true, None = true, Item = Strength },
    ];

    static readonly (string, StructuralAssetClass)[] Sorts = [("concrete", StructuralAssetClass.Concrete), ("metal", StructuralAssetClass.Metal), ("wood", StructuralAssetClass.Wood), ("other", StructuralAssetClass.Generic)];

    /// <summary>One value of the strength: how it is read, how it is set and which sorts of material have it.</summary>
    sealed record Trait(string Name, string Title, Func<StructuralAsset, double> Get, Action<StructuralAsset, double> Set, ForgeTypeId? Unit, params StructuralAssetClass[] Of);
    static readonly Trait[] Traits =
    [
        new("young_mpa", "Young's modulus, MPa", s => s.YoungModulus.X, (s, v) => s.SetYoungModulus(v), UnitTypeId.Megapascals),
        new("shear_mpa", "Shear modulus, MPa", s => s.ShearModulus.X, (s, v) => s.SetShearModulus(v), UnitTypeId.Megapascals),
        new("poisson", "Poisson's ratio", s => s.PoissonRatio.X, (s, v) => s.SetPoissonRatio(v), null),
        new("expansion_1_c", "Linear expansion, 1/°C, for example 0.000012", s => s.ThermalExpansionCoefficient.X, (s, v) => s.SetThermalExpansionCoefficient(v), null),
        new("weight_kg_m3", "Density for the weight of structures, kg/m³", s => s.Density, (s, v) => s.Density = v, UnitTypeId.KilogramsPerCubicMeter),
        new("compression_mpa", "Concrete: compressive strength, MPa", s => s.ConcreteCompression, (s, v) => s.ConcreteCompression = v, UnitTypeId.Megapascals, StructuralAssetClass.Concrete),
        new("yield_mpa", "Metal and other: yield strength, MPa", s => s.MinimumYieldStress, (s, v) => s.MinimumYieldStress = v, UnitTypeId.Megapascals, StructuralAssetClass.Metal, StructuralAssetClass.Generic),
        new("tensile_mpa", "Metal and other: ultimate tensile strength, MPa", s => s.MinimumTensileStrength, (s, v) => s.MinimumTensileStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Metal, StructuralAssetClass.Generic),
        new("bending_mpa", "Wood: in bending, MPa", s => s.WoodBendingStrength, (s, v) => s.WoodBendingStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Wood),
        new("compression_along_mpa", "Wood: in compression parallel to grain, MPa", s => s.WoodParallelCompressionStrength, (s, v) => s.WoodParallelCompressionStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Wood),
        new("compression_across_mpa", "Wood: in compression perpendicular to grain, MPa", s => s.WoodPerpendicularCompressionStrength, (s, v) => s.WoodPerpendicularCompressionStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Wood),
        new("shear_along_mpa", "Wood: in shear parallel to grain, MPa", s => s.WoodParallelShearStrength, (s, v) => s.WoodParallelShearStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Wood),
        new("shear_across_mpa", "Wood: in shear perpendicular to grain, MPa", s => s.WoodPerpendicularShearStrength, (s, v) => s.WoodPerpendicularShearStrength = v, UnitTypeId.Megapascals, StructuralAssetClass.Wood),
    ];
    static Field[] Strength =>
    [
        new("sort", Kind.Choice, "concrete: concrete, metal: steel, rebar, aluminum, wood: wood, other: masonry and other") { Options = Sorts.Keys() },
        .. Traits.Select(t => new Field(t.Name, Kind.Number, t.Title) { Optional = true, Min = 1e-9, Of = "sort" }), new("lightweight", Kind.Bool, "Concrete: lightweight") { Optional = true, Of = "sort" },
    ];
    static bool Has(Trait t, StructuralAssetClass sort) => t.Of.Length == 0 || t.Of.Contains(sort);

    static Field Hatch(string name, string title, Func<Element, bool>? fits) => new(name, Kind.Group, title)
    {
        Optional = true,
        Item =
        [
            Field.Ref<FillPatternElement>("pattern", "Pattern, null: none", fits) with { Optional = true, None = true }, Look.ColourField("color", "Its color"),
            Field.Ref<FillPatternElement>("under", "Background under it, for example a solid fill, null: none", fits) with { Optional = true, None = true }, Look.ColourField("under_color", "Its color"),
        ],
    };

    public override JsonObject Read(Work work, Element e)
    {
        var m = (Material)e;
        JsonObject Hatched(ElementId pattern, Color color, ElementId under, Color underColor) =>
            new() { ["pattern"] = Look.Uid(work, pattern), ["color"] = Look.Hex(color), ["under"] = Look.Uid(work, under), ["under_color"] = Look.Hex(underColor) };
        var read = new JsonObject
        {
            ["name"] = e.Name, ["color"] = Look.Hex(m.Color), ["transparency"] = m.Transparency,
            ["surface"] = Hatched(m.SurfaceForegroundPatternId, m.SurfaceForegroundPatternColor, m.SurfaceBackgroundPatternId, m.SurfaceBackgroundPatternColor),
            ["cut"] = Hatched(m.CutForegroundPatternId, m.CutForegroundPatternColor, m.CutBackgroundPatternId, m.CutBackgroundPatternColor), ["appearance"] = Look.Uid(work, m.AppearanceAssetId),
        };
        // A material without thermal properties has no such values at all, not empty ones.
        if (Asset(work, m.ThermalAssetId)?.GetThermalAsset() is { } asset)
        {
            read["heat_capacity_j_kgk"] = Known(asset.SpecificHeat, UnitTypeId.JoulesPerKilogramDegreeCelsius);
            read["conductivity_w_mk"] = Known(asset.ThermalConductivity, UnitTypeId.WattsPerMeterKelvin);
            read["density_kg_m3"] = Known(asset.Density, UnitTypeId.KilogramsPerCubicMeter);
        }
        if (Asset(work, m.StructuralAssetId)?.GetStructuralAsset() is { } strength)
        {
            var group = new JsonObject { ["sort"] = Sorts.Key(strength.StructuralAssetClass) };
            foreach (var t in Traits.Where(t => Has(t, strength.StructuralAssetClass))) group[t.Name] = Known(t.Get(strength), t.Unit);
            if (strength.StructuralAssetClass == StructuralAssetClass.Concrete) group["lightweight"] = strength.Lightweight;
            read["strength"] = group;
        }
        return read;
    }

    public override Element Create(Work work, Args a)
    {
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", $"The name '{a.Text("name")}' has characters that Revit does not accept", a.Where("name"));
        var material = (Material)work.Doc.GetElement(Material.Create(work.Doc, a.Text("name")));
        // By code Revit makes a black one, and everything of it is black on pictures; by hand it makes this grey.
        material.Color = new Color(127, 127, 127);
        Change(work, material, a);
        if (a.Has("color") && !a.Names("appearance")) material.AppearanceAssetId = AppearanceKind.Coloured(work.Doc, material.Name, a);
        return material;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var material = (Material)e;
        Rename(material, a);
        if (a.AnyNew("conductivity_w_mk", "density_kg_m3", "heat_capacity_j_kgk"))
        {
            var set = Asset(work, material.ThermalAssetId);
            if (set is null && !a.Has("conductivity_w_mk")) throw new Refusal("bad_args", $"Material '{material.Name}' has no thermal properties: name conductivity_w_mk too", a.Where("conductivity_w_mk"));
            var own = Alone(work, material, set, m => m.ThermalAssetId);
            var name = OwnName(a);
            var asset = set?.GetThermalAsset() ?? new ThermalAsset(name, ThermalMaterialType.Solid);
            // Revit wants a name that no set has, its own included.
            asset.Name = name;
            if (a.New("conductivity_w_mk")) asset.ThermalConductivity = In(a.Number("conductivity_w_mk"), UnitTypeId.WattsPerMeterKelvin);
            if (a.New("density_kg_m3")) asset.Density = In(a.Number("density_kg_m3"), UnitTypeId.KilogramsPerCubicMeter);
            if (a.New("heat_capacity_j_kgk")) asset.SpecificHeat = In(a.Number("heat_capacity_j_kgk"), UnitTypeId.JoulesPerKilogramDegreeCelsius);
            if (own) set!.SetThermalAsset(asset);
            else material.SetMaterialAspectByPropertySet(MaterialAspect.Thermal, PropertySetElement.Create(work.Doc, asset).Id);
        }
        // Revit lets go of the strength of a material with every hatch that is written, so it is given back, and set only after them.
        var strong = material.StructuralAssetId;
        var was = Look.Hex(material.Color);
        // Where the shading follows the appearance, another appearance repaints the drawings too: they keep the color they had.
        if (a.AnyNew("color", "transparency", "appearance") && material.UseRenderAppearanceForShading)
        {
            var (color, clear) = (material.Color, material.Transparency);
            material.UseRenderAppearanceForShading = false;
            if (color.IsValid) material.Color = color;
            material.Transparency = clear;
        }
        if (a.New("color")) material.Color = Look.Colour(a, "color");
        if (a.New("transparency")) material.Transparency = a.Whole("transparency", 0);
        ElementId? Pattern(Args hatch, string field) => Look.Ref<FillPatternElement>(work, hatch, field, ElementId.InvalidElementId);
        if (a.New("surface") && a.Group("surface") is { } surface)
        {
            if (Pattern(surface, "pattern") is { } pattern) material.SurfaceForegroundPatternId = pattern;
            if (surface.Has("color")) material.SurfaceForegroundPatternColor = Look.Colour(surface, "color");
            if (Pattern(surface, "under") is { } under) material.SurfaceBackgroundPatternId = under;
            if (surface.Has("under_color")) material.SurfaceBackgroundPatternColor = Look.Colour(surface, "under_color");
        }
        if (a.New("cut") && a.Group("cut") is { } cut)
        {
            if (Pattern(cut, "pattern") is { } pattern) material.CutForegroundPatternId = pattern;
            if (cut.Has("color")) material.CutForegroundPatternColor = Look.Colour(cut, "color");
            if (Pattern(cut, "under") is { } under) material.CutBackgroundPatternId = under;
            if (cut.Has("under_color")) material.CutBackgroundPatternColor = Look.Colour(cut, "under_color");
        }
        if (a.New("appearance")) material.AppearanceAssetId = Look.Ref<AppearanceAssetElement>(work, a, "appearance", ElementId.InvalidElementId)!;
        else if (!a.ForNew && a.AnyNew("color", "transparency") && a.Has("color")) AppearanceKind.Follow(material, was, a);
        if (material.StructuralAssetId != strong) material.StructuralAssetId = strong;
        if (a.New("strength")) Strengthen(work, material, a);
        return true;
    }

    static void Strengthen(Work work, Material material, Args a)
    {
        if (a.Group("strength") is not { } given) { material.StructuralAssetId = ElementId.InvalidElementId; return; }
        var set = Asset(work, material.StructuralAssetId);
        var sort = Sorts.Of(given.Text("sort"));
        var asset = set?.GetStructuralAsset() is { } was && was.StructuralAssetClass == sort ? was : new StructuralAsset(OwnName(a), sort);
        asset.Name = OwnName(a);
        // The same along every axis, wood excepted: for it Revit has values of its own along and across.
        if (sort != StructuralAssetClass.Wood) asset.Behavior = StructuralBehavior.Isotropic;
        foreach (var t in Traits.Where(t => given.Has(t.Name)))
        {
            if (!Has(t, sort)) throw new Refusal("bad_args", $"A material of this kind does not have this property. {t.Title}", given.Where(t.Name));
            t.Set(asset, t.Unit is null ? given.Number(t.Name) : In(given.Number(t.Name), t.Unit));
        }
        if (given.Has("lightweight"))
        {
            if (sort != StructuralAssetClass.Concrete) throw new Refusal("bad_args", "Only concrete can be lightweight", given.Where("lightweight"));
            asset.Lightweight = given.Flag("lightweight");
        }
        if (Alone(work, material, set, m => m.StructuralAssetId) && set!.GetStructuralAsset().StructuralAssetClass == sort) set.SetStructuralAsset(asset);
        else material.SetMaterialAspectByPropertySet(MaterialAspect.Structural, PropertySetElement.Create(work.Doc, asset).Id);
    }

    /// <summary>Materials of a template may share one set of properties: a shared one is left to the others.</summary>
    static bool Alone(Work work, Material material, PropertySetElement? set, Func<Material, ElementId> which) =>
        set is not null && !new FilteredElementCollector(work.Doc).OfClass(typeof(Material)).Cast<Material>().Any(m => m.Id != material.Id && which(m) == set.Id);

    /// <summary>Revit wants a name for a set of properties that no other set has.</summary>
    static string OwnName(Args a) => $"{a.Text("name")} {Guid.NewGuid():N}";
    static PropertySetElement? Asset(Work work, ElementId id) => work.Doc.GetElement(id) as PropertySetElement;
    static double In(double value, ForgeTypeId unit) => UnitUtils.ConvertToInternalUnits(value, unit);
    /// <summary>What nobody has filled in, Revit keeps as a zero: that is not a value but the absence of one.</summary>
    static JsonNode? Known(double value, ForgeTypeId? unit) => value == 0 ? null : unit is null ? Math.Round(value, 12) : Math.Round(UnitUtils.ConvertFromInternalUnits(value, unit), 9);
}
