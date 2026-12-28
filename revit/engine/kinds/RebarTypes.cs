using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What reinforcement is made of. Each goes by its name and is made from nothing: a new file has none of them.</summary>
abstract class RebarTypeKindOf<T> : ElementKind where T : Element
{
    protected static readonly Field NameField = new("name", Kind.Text, "Name");
    public override string Group => "reinforcement";
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T;

    public override Element Create(Work work, Args a)
    {
        var made = Make(work.Doc, a);
        Change(work, made, a);
        return made;
    }

    protected abstract T Make(Document doc, Args a);
}

sealed class RebarTypeKind : RebarTypeKindOf<RebarBarType>
{
    static readonly (string, RebarDeformationType)[] Surfaces = [("deformed", RebarDeformationType.Deformed), ("plain", RebarDeformationType.Plain)];
    static readonly string[] Sizes = ["diameter_mm", "outer_mm", "bend_mm", "hook_bend_mm", "tie_bend_mm"];

    public override string Name => "rebar_type";
    public override string Title => "rebar bar type: diameter, steel, bends";
    public override string Synonyms => "rebar diameter, rebar A500C, rebar grade, new bar diameter, bar size, bar type";
    public override Field[] Fields =>
    [
        NameField with { Title = "Name, for example '12 A500C'" },
        Field.Mm("diameter_mm", "Nominal diameter, the mass goes by it", 0.1, 300),
        Field.Mm("outer_mm", "Outer diameter including ribs, the concrete cover and clear spacing go by it. If not named: nominal", 0.1, 300) with { Optional = true, Of = "diameter_mm" },
        new("surface", Kind.Choice, "deformed: ribbed, plain: smooth") { Options = Surfaces.Keys(), Optional = true },
        Field.Mm("bend_mm", "Diameter of the mandrel on which a main bar is bent (inside bend)", 0.1, 30000),
        Field.Mm("hook_bend_mm", "The same for hooks of a main bar. If not named for a new type: as bend_mm", 0.1, 30000) with { Optional = true },
        Field.Mm("tie_bend_mm", "The same for stirrups and ties together with their hooks. If not named for a new type: as bend_mm", 0.1, 30000) with { Optional = true },
        Field.Ref<Material>("material", "Steel: a material with a density for structural weight, the mass comes from it. null: not set") with { Optional = true, None = true },
        new("hooks", Kind.List, "Hooks for which not everything is calculated by itself on this bar")
        {
            Optional = true, Key = "hook", Sparse = true, Usual = (_, _) => new() { ["tail_mm"] = null, ["allowed"] = true },
            Item =
            [
                Field.Ref<RebarHookType>("hook", "Hook type"),
                Field.Mm("tail_mm", "Straight segment after the bend. null: by the number of diameters from the hook type", 0.1, 30000) with { Optional = true, None = true },
                new("allowed", Kind.Bool, "Whether such a hook may be placed on this bar") { Optional = true },
            ],
        },
        new("laps", Kind.List, "Lap splices whose length on this bar is set as a number")
        {
            Optional = true, Key = "lap", Sparse = true, Usual = (_, _) => new() { ["length_mm"] = null, ["stagger_mm"] = null },
            Item =
            [
                Field.Ref<ElementType>("lap", "Lap splice type", RebarLapKind.IsLap),
                    Field.Mm("length_mm", "Lap splice length. null: by the number of diameters from the lap splice type", 0.1, 30000) with { Optional = true, None = true },
                Field.Mm("stagger_mm", "Distance between the splices of adjacent bars. null: by the lap splice type", 0, 30000) with { Optional = true, None = true },
            ],
        },
    ];

    protected override RebarBarType Make(Document doc, Args a) => RebarBarType.Create(doc);

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, t) = (work.Doc, (RebarBarType)e);
        return new()
        {
            ["name"] = t.Name, ["diameter_mm"] = t.BarNominalDiameter.Mm(), ["outer_mm"] = t.BarModelDiameter.Mm(), ["surface"] = Surfaces.Key(t.DeformationType),
            ["bend_mm"] = t.StandardBendDiameter.Mm(), ["hook_bend_mm"] = t.StandardHookBendDiameter.Mm(), ["tie_bend_mm"] = t.StirrupTieBendDiameter.Mm(),
            ["material"] = doc.GetElement(t.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.UniqueId,
            ["hooks"] = new JsonArray(new FilteredElementCollector(doc).OfClass(typeof(RebarHookType)).Where(h => !t.GetAutoCalcHookLengths(h.Id) || !t.GetHookPermission(h.Id)).Select(h =>
                (JsonNode)new JsonObject
            {
                ["hook"] = h.UniqueId, ["tail_mm"] = t.GetAutoCalcHookLengths(h.Id) ? null : t.GetHookTangentLength(h.Id).Mm(), ["allowed"] = t.GetHookPermission(h.Id),
            }).ToArray()),
            ["laps"] = new JsonArray(RebarSpliceTypeUtils.GetAllRebarSpliceTypes(doc).Where(s => !t.GetAutoCalculatedLapLength(s) || !t.GetAutoCalculatedStaggerLength(s)).Select(s =>
                (JsonNode)new JsonObject
            {
                ["lap"] = doc.GetElement(s).UniqueId, ["length_mm"] = t.GetAutoCalculatedLapLength(s) ? null : t.GetLapLength(s).Mm(),
                    ["stagger_mm"] = t.GetAutoCalculatedStaggerLength(s) ? null : t.GetStaggerLength(s).Mm(),
            }).ToArray()),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values) => values["kg_m"] = Weight.PerMetre((RebarBarType)e);

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (RebarBarType)e;
        Rename(t, a);
        if (a.AnyNew(Sizes))
        {
            double Size(string field, string like) => a.Number(a.Has(field) ? field : like);
            var (diameter, outer) = (a.Number("diameter_mm"), Size("outer_mm", "diameter_mm"));
            foreach (var bend in Sizes.Skip(2))
                if (Size(bend, "bend_mm") < Math.Max(diameter, outer)) throw new Refusal("bad_args", $"A mandrel of {Size(bend, "bend_mm")} mm is thinner than the bar itself, {Math.Max(diameter, outer)} mm",
                    a.Where(a.Has(bend) ? bend : "bend_mm"));
            // All at once: one by one, each has to fit the old values of the others.
            t.SetBarTypeDiameters(new BarTypeDiameterOptions
            {
                BarNominalDiameter = diameter.Ft(), BarModelDiameter = outer.Ft(), StandardBendDiameter = Size("bend_mm", "bend_mm").Ft(),
                StandardHookBendDiameter = Size("hook_bend_mm", "bend_mm").Ft(), StirrupTieBendDiameter = Size("tie_bend_mm", "bend_mm").Ft(),
            });
        }
        if (a.New("surface")) t.DeformationType = Surfaces.Of(a.Text("surface"));
        if (a.New("material")) t.Set(BuiltInParameter.MATERIAL_ID_PARAM, a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId, a.Where("material"));
        if (a.New("hooks"))
            foreach (var h in a.Given("hooks"))
            {
                var hook = work.Get<RebarHookType>(h, "hook").Id;
                if (h.Names("tail_mm"))
                {
                    t.SetAutoCalcHookLengths(hook, !h.Has("tail_mm"));
                    if (h.Has("tail_mm")) t.SetHookTangentLength(hook, h.Number("tail_mm").Ft());
                }
                if (h.Has("allowed")) t.SetHookPermission(hook, h.Flag("allowed"));
            }
        if (a.New("laps"))
            foreach (var l in a.Given("laps"))
            {
                var lap = work.Get<ElementType>(l, "lap").Id;
                if (l.Names("length_mm"))
                {
                    t.SetAutoCalculatedLapLength(lap, !l.Has("length_mm"));
                    if (l.Has("length_mm")) t.SetLapLength(lap, l.Number("length_mm").Ft());
                }
                if (!l.Names("stagger_mm")) continue;
                t.SetAutoCalculatedStaggerLength(lap, !l.Has("stagger_mm"));
                if (l.Has("stagger_mm")) t.SetStaggerLength(lap, l.Number("stagger_mm").Ft());
            }
        return true;
    }
}

sealed class RebarHookKind : RebarTypeKindOf<RebarHookType>
{
    public static readonly (string, RebarStyle)[] Styles = [("bar", RebarStyle.Standard), ("tie", RebarStyle.StirrupTie)];

    public override string Name => "rebar_hook";
    public override string Title => "hook at the end of a bar";
    public override string Synonyms => "end bend, rebar hook, bar foot, hook";
    public override Field[] Fields =>
    [
        NameField, new("angle_deg", Kind.Number, "By how much it is bent, degrees: 90, 135, 180") { Min = 1, Max = 180 },
        new("tail_diameters", Kind.Number, "Straight segment after the bend, in bar diameters") { Min = 0, Max = 99 },
        new("of", Kind.Choice, "What it goes on: bar is main bars, tie is stirrups and ties") { Options = Styles.Keys() },
    ];

    protected override RebarHookType Make(Document doc, Args a) => RebarHookType.Create(doc, a.Number("angle_deg") * Math.PI / 180, a.Number("tail_diameters"));

    public override JsonObject Read(Work work, Element e)
    {
        var h = (RebarHookType)e;
        return new() { ["name"] = h.Name, ["angle_deg"] = Math.Round(h.HookAngle * 180 / Math.PI, 6), ["tail_diameters"] = h.StraightLineMultiplier, ["of"] = Styles.Key(h.Style) };
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var h = (RebarHookType)e;
        Rename(h, a);
        if (!a.ForNew && a.New("angle_deg")) h.HookAngle = a.Number("angle_deg") * Math.PI / 180;
        if (!a.ForNew && a.New("tail_diameters")) h.StraightLineMultiplier = a.Number("tail_diameters");
        if (a.New("of")) h.Style = Styles.Of(a.Text("of"));
        return true;
    }
}

sealed class RebarCoverKind : RebarTypeKindOf<RebarCoverType>
{
    public override string Name => "rebar_cover";
    public override string Title => "concrete cover: it is assigned to the faces of an element (rebar.cover)";
    public override string Synonyms => "cover type, new cover thickness, rebar cover type, concrete cover type";
    public override Field[] Fields => [NameField with { Title = "Name, for example 'Beam, 25'" }, Field.Mm("cover_mm", "From the face to the surface of the nearest bar", 0, 9000)];

    protected override RebarCoverType Make(Document doc, Args a) => RebarCoverType.Create(doc, a.Text("name"), a.Number("cover_mm").Ft());
    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["cover_mm"] = ((RebarCoverType)e).CoverDistance.Mm() };

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (!a.ForNew && a.New("cover_mm")) ((RebarCoverType)e).CoverDistance = a.Number("cover_mm").Ft();
        return true;
    }
}

sealed class RebarEndKind : RebarTypeKindOf<EndTreatmentType>
{
    public override string Name => "rebar_end";
    public override string Title => "bar end treatment for a coupler: thread, upset end";
    public override string Synonyms => "thread on bar, upset bar end, end treatment, rebar threading, upset thread";
    public override Field[] Fields => [NameField, new("text", Kind.Text, "What to do with the end, as written in the schedule")];

    protected override EndTreatmentType Make(Document doc, Args a) => EndTreatmentType.Create(doc, a.Text("text"));
    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["text"] = ((EndTreatmentType)e).EndTreatment };

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (a.New("text")) ((EndTreatmentType)e).EndTreatment = a.Text("text");
        return true;
    }
}

/// <summary>Revit has no class of its own for these: they are told by the category.</summary>
sealed class RebarLapKind : RebarTypeKindOf<ElementType>
{
    public override string Name => "rebar_lap";
    public override string Title => "bar lap splice: length, stagger";
    public override string Synonyms => "lap type, lap length, staggered rebar laps, lap splice type, lap splice";
    public override bool Is(Element e) => e is ElementType && IsLap(e);
    public static bool IsLap(Element e) => e.Category?.BuiltInCategory == BuiltInCategory.OST_RebarSpliceType;
    public override Field[] Fields =>
    [
        NameField, new("diameters", Kind.Number, "Lap length, in bar diameters") { Min = 0, Max = 10000 },
        new("stagger", Kind.Number, "Distance between the splices of neighboring bars, in lap lengths; 0: all splices in one place") { Min = 0, Max = 10000 },
        new("beside", Kind.Bool, "The bars of the splice lie side by side. No: Revit draws them one inside the other") { Optional = true },
    ];

    protected override ElementType Make(Document doc, Args a) => RebarSpliceTypeUtils.CreateRebarSpliceType(doc, a.Text("name"));

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name, ["diameters"] = RebarSpliceTypeUtils.GetLapLengthMultiplier(work.Doc, e.Id), ["stagger"] = RebarSpliceTypeUtils.GetStaggerLengthMultiplier(work.Doc, e.Id),
        ["beside"] = RebarSpliceTypeUtils.GetShiftOption(work.Doc, e.Id) == RebarSpliceShiftOption.BarPlane,
    };

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (a.New("diameters")) RebarSpliceTypeUtils.SetLapLengthMultiplier(work.Doc, e.Id, a.Number("diameters"));
        if (a.New("stagger")) RebarSpliceTypeUtils.SetStaggerLengthMultiplier(work.Doc, e.Id, a.Number("stagger"));
        if (a.New("beside")) RebarSpliceTypeUtils.SetShiftOption(work.Doc, e.Id, a.Flag("beside") ? RebarSpliceShiftOption.BarPlane : RebarSpliceShiftOption.None);
        return true;
    }
}
