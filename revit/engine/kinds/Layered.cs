using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A type made of layers. Walls, floors, roofs and ceilings differ only in the order the layers are listed in.</summary>
abstract class LayeredTypeKind<T> : ElementKind where T : HostObjAttributes
{
    protected virtual string Order => "top to bottom";
    protected virtual Field[] Own => [];
    /// <summary>One layer may grow and shrink with the shape of the slab, while the bottom stays flat.</summary>
    protected virtual bool Slopes => false;
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T type && type.GetCompoundStructure() is not null;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"),
        .. Own,
        new("layers", Kind.List, "Layers " + Order)
        {
            Item =
            [
                new("role", Kind.Choice, "Function of the layer. An air gap is insulation with the material 'air'") { Options = ["finish", "insulation", "bearing", "membrane"] },
                Field.Ref<Material>("material", "Material, null: by category") with { None = true },
                Field.Mm("thickness_mm", "Thickness, 0 for a membrane", 0, 5000),
                .. Slopes ? [new Field("variable", Kind.Bool, "The layer forms the slope: its thickness changes with the height of the top, and the bottom of the slab stays flat. There is one such layer, its thickness_mm is where the top is neither raised nor lowered") { Optional = true }] : Array.Empty<Field>(),
            ],
        },
        Field.Numbers("core", 2, "Core: the numbers of its first and last layer, counted from 0. If not named: from the first structural to the last, without structural ones all of them, for an existing type as before") with { Optional = true, Of = "layers" },
        new("resistance_m2k_w", Kind.Number, "Resistance of the layers without surfaces, m²·°C/W. Revit also calculates it itself, the figures must match") { Optional = true, Min = 0, Computed = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var type = (T)e;
        var structure = type.GetCompoundStructure();
        return new()
        {
            ["name"] = type.Name,
            ["layers"] = new JsonArray(structure.GetLayers().Select((l, i) =>
            {
                var layer = new JsonObject { ["role"] = Role(l.Function), ["material"] = work.Doc.GetElement(l.MaterialId)?.UniqueId, ["thickness_mm"] = l.Width.Mm() };
                if (Slopes) layer["variable"] = i == structure.VariableLayerIndex;
                return (JsonNode)layer;
            }).ToArray()),
            ["core"] = Draw.Array(structure.GetFirstCoreLayerIndex(), structure.GetLastCoreLayerIndex()),
            ["resistance_m2k_w"] = Resistance(type) is { } r ? Math.Round(r, 9) : null,
        };
    }

    protected virtual double? Resistance(T type) => type.get_Parameter(BuiltInParameter.ANALYTICAL_THERMAL_RESISTANCE) is { HasValue: true } r
        ? UnitUtils.ConvertFromInternalUnits(r.AsDouble(), UnitTypeId.SquareMeterKelvinsPerWatt) : null;

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var pattern = new FilteredElementCollector(work.Doc).OfClass(typeof(T)).Cast<T>().FirstOrDefault(Is)
            ?? throw new Refusal("not_found", "The file has no type with layers at all, there is nothing to start from");
        var type = (T)pattern.Duplicate(name);
        // Comments, codes and links in the pattern are about the pattern.
        foreach (Parameter p in type.Parameters) if (p.StorageType == StorageType.String && !p.IsReadOnly && p.IsIn(GroupTypeId.IdentityData) && p.AsString() is { Length: > 0 }) p.Set("");
        Change(work, type, a);
        return type;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var type = (T)e;
        Rename(type, a);
        if (!a.AnyNew("layers", "core")) return true;
        var (asked, structure) = (a.List("layers"), type.GetCompoundStructure());
        if (asked.FirstOrDefault(l => l.Text("role") != "membrane" && l.Number("thickness_mm") == 0) is { } none)
            throw new Refusal("bad_args", "In Revit only a membrane (role: membrane) may be 0 thick. Name the thickness or leave the layer out", none.Where("thickness_mm"));
        // Thickness and material change in place: whatever else a person has set up in the type stays.
        if (a.ForNew || a.New("core") || !asked.Select(l => l.Text("role")).SequenceEqual(structure.GetLayers().Select(l => Role(l.Function)))) structure = Build(work, a, asked, a.ForNew ? null : structure);
        else
        {
            for (int i = 0; i < asked.Length; i++)
            {
                if (Math.Abs(structure.GetLayerWidth(i) - asked[i].Number("thickness_mm").Ft()) > 1e-9) structure.SetLayerWidth(i, asked[i].Number("thickness_mm").Ft());
                structure.SetMaterialId(i, MaterialOf(work, asked[i]));
            }
            Vary(structure, asked, structure.VariableLayerIndex);
        }
        if (!structure.IsValid(work.Doc, out IDictionary<int, CompoundStructureError> errors, out _))
            throw new Refusal("revit_refused", "Revit does not accept such layers: " + string.Join("; ", errors.Select(x => $"layers[{x.Key}] — {Why(x.Value)}")), a.Where("layers"));
        type.SetCompoundStructure(structure);
        return true;
    }

    /// <summary>Which layer makes the slope: the named one, or else the one that did, where it stands now (-1: nowhere).</summary>
    void Vary(CompoundStructure structure, Args[] layers, int was)
    {
        if (!Slopes) return;
        var named = layers.Where(l => l.Flag("variable")).ToList();
        if (named.Count > 1) throw new Refusal("bad_args", "There can be only one layer that forms the slope", named[1].Where("variable"));
        int index = named.Count > 0 ? Array.IndexOf(layers, named[0]) : was >= 0 && !layers[was].Has("variable") ? was : -1;
        if (index == structure.VariableLayerIndex) return;
        try { structure.VariableLayerIndex = index; }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("revit_refused", "Revit does not let this layer form the slope. Name another layer", index < 0 ? "" : layers[index].Where("variable")); }
    }

    /// <summary>Another set of layers. What cannot be told by a list of layers is refused rather than lost.</summary>
    CompoundStructure Build(Work work, Args a, Args[] layers, CompoundStructure? old)
    {
        if (old is not null && (!Slopes && old.VariableLayerIndex >= 0 || !old.IsVerticallyHomogeneous() || old.GetWallSweepsInfo(WallSweepType.Sweep).Count + old.GetWallSweepsInfo(WallSweepType.Reveal).Count > 0))
            throw new Refusal("not_supported", "This type has profiles, sweeps or reveals, a layer of variable thickness or different layers along the height; a list of layers cannot describe them. In it only the thickness and material of the existing layers can be changed", a.Where("layers"));
        // A layer that goes on stays the one it was, with its function, wrapping and deck, and on its side of the core.
        var before = old?.GetLayers() ?? [];
        var kept = Matched(work, layers, before);
        var (coreFrom, coreTo, main, varied) = old is null ? (-1, -1, -1, -1) : (old.GetFirstCoreLayerIndex(), old.GetLastCoreLayerIndex(), old.StructuralMaterialIndex, old.VariableLayerIndex);
        var wrapped = before.Select((_, k) => k >= coreFrom && k <= coreTo || old!.ParticipatesInWrapping(k)).ToArray();

        var bearing = Enumerable.Range(0, layers.Length).Where(i => layers[i].Text("role") == "bearing").ToList();
        var (first, last) = a.Has("core") ? Named(a, layers.Length) : Core();
        var was = layers.Select((_, i) => kept[i] < 0 ? (MaterialFunctionAssignment?)null : before[kept[i]].Function).ToArray();
        var functions = Functions(layers, was, first, last);
        // A bearing layer that stood outside the core may no longer stand there: then the core reaches it.
        if (functions is null && !a.Has("core") && bearing.Count > 0) functions = Functions(layers, was, first = Math.Min(first, bearing[0]), last = Math.Max(last, bearing[^1]));
        if (functions is null)
            throw new Refusal("bad_args", $"From the core outward Revit accepts layers only in this order: structural, substrate, insulation, finish. Now the core is layers {first}..{last}, and a finish stands between insulation layers or a structural layer is separated from the core. Reorder the layers or name a wider core (core)", a.Where("layers"));
        foreach (var i in Enumerable.Range(0, layers.Length).Where(i => was[i] is { } f && Role(f) == layers[i].Text("role") && f != functions[i]))
            work.Say($"layers[{i}] was '{Called(was[i]!.Value)}' in Revit, became '{Called(functions[i])}': from the core outward Revit accepts layers only in the order structural, substrate, insulation, finish");

        var list = layers.Select((l, i) =>
        {
            var layer = kept[i] < 0 ? new CompoundStructureLayer() : before[kept[i]];
            (layer.Width, layer.Function, layer.MaterialId) = (l.Number("thickness_mm").Ft(), functions[i], MaterialOf(work, l));
            return layer;
        }).ToList();
        CompoundStructure structure;
        if (old is null)
        {
            structure = CompoundStructure.CreateSimpleCompoundStructure(list);
            if (typeof(T) != typeof(WallType)) structure.EndCap = EndCapCondition.NoEndCap;
        }
        else (structure = old).SetLayers(list);
        structure.SetNumberOfShellLayers(ShellLayerType.Exterior, first);
        structure.SetNumberOfShellLayers(ShellLayerType.Interior, layers.Length - 1 - last);
        foreach (var i in Enumerable.Range(0, layers.Length).Where(i => (i < first || i > last) && kept[i] >= 0))
            if (structure.ParticipatesInWrapping(i) != wrapped[kept[i]]) structure.SetParticipatesInWrapping(i, wrapped[kept[i]]);
        if (old is null || main >= 0)
            structure.StructuralMaterialIndex = main >= 0 && Array.IndexOf(kept, main) is >= 0 and var same ? same
                : Enumerable.Range(first, last - first + 1).OrderByDescending(bearing.Contains).ThenByDescending(i => layers[i].Number("thickness_mm")).First();
        Vary(structure, layers, varied < 0 ? -1 : Array.IndexOf(kept, varied));
        return structure;

        // The core stays between the layers it was between. Where such a layer is gone, a bearing one takes its place, and a new bearing layer is always inside.
        (int First, int Last) Core()
        {
            var own = bearing.Where(i => kept[i] < 0 || kept[i] >= coreFrom && kept[i] <= coreTo).ToList();
            var ends = new[] { Array.IndexOf(kept, coreFrom), Array.IndexOf(kept, coreTo) }.Where(i => old is not null && i >= 0).Concat(own.Count > 0 ? [own[0], own[^1]] : []).ToList();
            if (ends.Count == 0) ends = bearing;
            if (ends.Count > 0) return (ends.Min(), ends.Max());
            work.Say("There is no structural layer among the layers: all of them became the core, as in a wall or a floor that is nothing but finish");
            return (0, layers.Length - 1);
        }
    }

    static (int First, int Last) Named(Args a, int count)
    {
        var core = a.Numbers("core");
        return core.All(n => n % 1 == 0) && core[0] >= 0 && core[0] <= core[1] && core[1] < count ? ((int)core[0], (int)core[1])
            : throw new Refusal("bad_args", $"The core is named by the numbers of its first and last layer from 0 to {count - 1}, for example [1, 2]", a.Where("core"));
    }

    /// <summary>
    /// For every asked layer the old one that it goes on, or -1. The order of layers never changes by itself, so of all
    /// ways to put the two lists side by side in order the one with the most in common is taken.
    /// </summary>
    static int[] Matched(Work work, Args[] layers, IList<CompoundStructureLayer> old)
    {
        int Common(int i, int k)
        {
            var (role, material) = (Role(old[k].Function) == layers[i].Text("role"), old[k].MaterialId == MaterialOf(work, layers[i]));
            return role && material ? Math.Abs(old[k].Width.Mm() - layers[i].Number("thickness_mm")) <= Sheet.LengthTolerance ? 8 : 7 : role ? 4 : material ? 3 : 0;
        }
        var best = new int[layers.Length + 1, old.Count + 1];
        for (int i = layers.Length - 1; i >= 0; i--)
            for (int k = old.Count - 1; k >= 0; k--)
                best[i, k] = Math.Max(Math.Max(best[i + 1, k], best[i, k + 1]), Common(i, k) is > 0 and var c ? c + best[i + 1, k + 1] : 0);
        var kept = Enumerable.Repeat(-1, layers.Length).ToArray();
        for (int i = 0, k = 0; i < layers.Length && k < old.Count;)
            if (Common(i, k) is > 0 and var c && best[i, k] == c + best[i + 1, k + 1]) kept[i++] = k++;
            else if (best[i, k] == best[i + 1, k]) i++;
            else k++;
        return kept;
    }

    /// <summary>
    /// What each layer is in Revit, or null when it takes no such order. In the core anything may stand anywhere; from the
    /// core outward the numbers of the functions must not go down, and membranes do not count. The functions that the old
    /// layers have stay wherever they can.
    /// </summary>
    static MaterialFunctionAssignment[]? Functions(Args[] layers, MaterialFunctionAssignment?[] was, int first, int last)
    {
        var functions = layers.Select((l, i) => Options(i)[0]).ToArray();
        return Side(Enumerable.Range(0, first).Reverse()) && Side(Enumerable.Range(last + 1, layers.Length - 1 - last)) ? functions : null;

        MaterialFunctionAssignment[] Options(int i)
        {
            var role = layers[i].Text("role");
            MaterialFunctionAssignment[] all = role switch
            {
                "bearing" => [MaterialFunctionAssignment.Structure], "insulation" => [MaterialFunctionAssignment.Insulation], "membrane" => [MaterialFunctionAssignment.Membrane],
                _ when i < first => [MaterialFunctionAssignment.Finish1, MaterialFunctionAssignment.Finish2, MaterialFunctionAssignment.Substrate],
                _ when i > last => [MaterialFunctionAssignment.Finish2, MaterialFunctionAssignment.Finish1, MaterialFunctionAssignment.Substrate],
                _ when !layers.Any(l => l.Text("role") == "bearing") => [MaterialFunctionAssignment.Finish2],
                _ => [MaterialFunctionAssignment.Substrate],
            };
            return was[i] is { } own && Role(own) == role ? [own, .. all.Where(f => f != own)] : all;
        }

        bool Side(IEnumerable<int> outward)
        {
            // For every number the last layer can have: the cheapest way to get there.
            var ways = new List<(int Cost, int Number, MaterialFunctionAssignment[] Path)> { (0, 0, []) };
            var side = outward.Where(i => layers[i].Text("role") != "membrane").ToList();
            foreach (var i in side)
                ways = Options(i).SelectMany((f, n) => ways.Where(w => w.Number <= Number(f)).Select(w => (Cost: w.Cost + (n == 0 ? 0 : was[i] is null ? n : 10 + n), Number: Number(f), Path: (MaterialFunctionAssignment[])[.. w.Path, f])))
                    .GroupBy(w => w.Number).Select(g => g.MinBy(w => w.Cost)).ToList();
            if (ways.Count == 0) return false;
            foreach (var (i, f) in side.Zip(ways.MinBy(w => w.Cost).Path)) functions[i] = f;
            return true;
        }
    }

    static int Number(MaterialFunctionAssignment function) => function == MaterialFunctionAssignment.StructuralDeck ? 1 : (int)function;

    static ElementId MaterialOf(Work work, Args layer) => layer.Has("material") ? work.Get<Material>(layer, "material").Id : ElementId.InvalidElementId;

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        // The core of an existing type is as its maker set it: a bearing layer may stand outside it, and other layers inside.
        if (!a.ForNew || a.Has("core")) return;
        var roles = a.List("layers").Select(l => l.Text("role")).ToArray();
        var (first, last) = roles.Contains("bearing") ? (Array.IndexOf(roles, "bearing"), Array.LastIndexOf(roles, "bearing")) : (0, roles.Length - 1);
        var structure = ((T)e).GetCompoundStructure();
        var (from, to) = (structure.GetFirstCoreLayerIndex(), structure.GetLastCoreLayerIndex());
        s.Add("core_layers", $"{first}..{last}", $"{from}..{to}", (from, to) == (first, last));
    }

    static string Role(MaterialFunctionAssignment function) => function switch
    {
        MaterialFunctionAssignment.Structure or MaterialFunctionAssignment.StructuralDeck => "bearing", MaterialFunctionAssignment.Insulation => "insulation", MaterialFunctionAssignment.Membrane => "membrane", _ => "finish",
    };

    static string Called(MaterialFunctionAssignment function) => function switch
    {
        MaterialFunctionAssignment.Substrate => "substrate", MaterialFunctionAssignment.Finish1 => "finish 1", MaterialFunctionAssignment.Finish2 => "finish 2", _ => function.ToString(),
    };

    static string Why(CompoundStructureError error) => error switch
    {
        CompoundStructureError.BadShellOrder => "from the core outward must go: structural, substrate, insulation, finish", CompoundStructureError.CoreTooThin => "the core has no thickness",
        CompoundStructureError.MembraneTooThick => "a membrane must have thickness 0", CompoundStructureError.NonmembraneTooThin or CompoundStructureError.ThinOuterLayer => "the layer is thinner than Revit accepts",
        CompoundStructureError.DeckCantBoundAbove or CompoundStructureError.DeckCantBoundBelow => "a metal deck cannot be the outermost in the core on this side", _ => error.ToString(),
    };
}

sealed class WallTypeKind : LayeredTypeKind<WallType>
{
    public override string Name => "wall_type";
    public override string Group => "walls";
    public override string Title => "wall type of layers";
    public override string Synonyms => "insulation layer in a wall, add a layer to a wall, "
        + "wall composition, wall build-up, wall layers, wall thickness, wall insulation, wall assembly, new wall type, exterior wall composition, "
        + "plaster on a wall, air gap";
    protected override string Order => "from outdoors inward";
    protected override Field[] Own => [new("external", Kind.Bool, "Exterior wall. If not named on creation: interior") { Optional = true }];
    public override bool Is(Element e) => e is WallType { Kind: WallKind.Basic } && base.Is(e);
    protected override double? Resistance(WallType type) => type.ThermalProperties?.ThermalResistance;

    public override JsonObject Read(Work work, Element e)
    {
        var o = base.Read(work, e);
        o["external"] = ((WallType)e).Function switch { WallFunction.Exterior => true, WallFunction.Interior => false, _ => null };
        return o;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        base.Change(work, e, a);
        if (a.ForNew || a.New("external")) e.Set(BuiltInParameter.FUNCTION_PARAM, (int)(a.Flag("external") ? WallFunction.Exterior : WallFunction.Interior), a.At);
        return true;
    }
}

sealed class FloorTypeKind : LayeredTypeKind<FloorType>
{
    public override string Name => "floor_type";
    public override string Group => "floors";
    public override string Title => "floor type of layers";
    public override string Synonyms => "floor composition, floor layers, slab thickness, screed and insulation, new floor type, floor assembly, underfloor heating in screed, "
        + "floor construction, floor build-up";
    protected override bool Slopes => true;
}

sealed class RoofTypeKind : LayeredTypeKind<RoofType>
{
    public override string Name => "roof_type";
    public override string Group => "roofs";
    public override string Title => "roof type of layers";
    public override string Synonyms => "roof composition, roof build-up, roof layers, roof assembly, new roof type";
    protected override bool Slopes => true;
}

sealed class TerrainTypeKind : LayeredTypeKind<ToposolidType>
{
    public override string Name => "terrain_type";
    public override string Group => Land.Group;
    public override string Title => "terrain type of layers: how deep the ground goes under its surface";
    public override string Synonyms => "toposolid type, soil layers, ground thickness, topsoil, terrain depth, lawn type, thicker terrain for a pit";
    protected override bool Slopes => true;
}

sealed class CeilingTypeKind : LayeredTypeKind<CeilingType>
{
    public override string Name => "ceiling_type";
    public override string Group => "floors";
    public override string Title => "ceiling type of layers";
    public override string Synonyms => "ceiling composition, ceiling layers";
}
