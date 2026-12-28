using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>A type of system: what flows in it and how its lines are drawn. Everything that belongs to the system is drawn by it.</summary>
abstract class SystemTypeKind<T> : ElementKind where T : MEPSystemType
{
    public override string Group => "MEP systems";
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T;
    /// <summary>Those of the template are nobody's work: a project gives them its own colours.</summary>
    public override bool Untouched(Element e) => e.Id.Value <= Note.Template(e.Document);
    protected abstract (string, MEPSystemClassification)[] Sorts { get; }
    protected abstract T Make(Document doc, MEPSystemClassification sort, string name);

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("sort", Kind.Choice, "What flows in it: set once, at creation") { Options = Sorts.Keys() },
        new("abbreviation", Kind.Text, "Abbreviation: CW1, HW1, SA1") { Optional = true },
        Look.ColourField("color", "Color of the lines of everything that belongs to the system"),
        new("weight", Kind.Number, "Line weight: pen number from 1 to 16") { Optional = true, Whole = true, Min = 1, Max = 16 },
        Field.Ref<LinePatternElement>("pattern", "Line pattern") with { Optional = true },
        Field.Ref<Material>("material", "Material: the color in shaded 3D views") with { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var t = (T)e;
        return new()
        {
            ["name"] = t.Name, ["sort"] = Sorts.FirstOrDefault(s => s.Item2 == t.SystemClassification).Item1 ?? t.SystemClassification.ToString(), ["abbreviation"] = t.Abbreviation, ["color"] = Look.Hex(t.LineColor),
            ["weight"] = t.LineWeight is >= 1 and <= 16 and var pen ? pen : null, ["pattern"] = Look.Uid(work, t.LinePatternId), ["material"] = Look.Uid(work, t.MaterialId),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var made = Make(work.Doc, Sorts.Of(a.Text("sort")), Proper(a));
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (T)e;
        if (!a.ForNew && a.New("sort")) throw new Refusal("not_supported", "Revit does not change what flows in the system of an existing type: create a new type", a.Where("sort"));
        if (!a.ForNew) Rename(e, a);
        if (a.New("abbreviation")) t.Abbreviation = a.TextOr("abbreviation") ?? "";
        if (a.New("color")) t.LineColor = Look.Colour(a, "color");
        if (a.New("weight")) t.LineWeight = a.Whole("weight", 1);
        if (a.New("pattern")) t.LinePatternId = work.Get<LinePatternElement>(a, "pattern").Id;
        if (a.New("material")) t.MaterialId = work.Get<Material>(a, "material").Id;
        return true;
    }
}

sealed class PipeSystemTypeKind : SystemTypeKind<PipingSystemType>
{
    public override string Name => "pipe_system_type";
    public override string Title => "piping system type: what flows, abbreviation, color and line weight";
    public override string Synonyms => "pipe color, system color, color pipes by system, cold water in blue, plumbing line color, pipe line weight, "
        + "heating system, pipe system colour, piping system type";
    protected override (string, MEPSystemClassification)[] Sorts =>
    [
        ("cold_water", MEPSystemClassification.DomesticColdWater), ("hot_water", MEPSystemClassification.DomesticHotWater), ("sanitary", MEPSystemClassification.Sanitary), ("vent", MEPSystemClassification.Vent),
        ("supply", MEPSystemClassification.SupplyHydronic), ("return", MEPSystemClassification.ReturnHydronic), ("fire_wet", MEPSystemClassification.FireProtectWet),
        ("fire_dry", MEPSystemClassification.FireProtectDry), ("fire_preaction", MEPSystemClassification.FireProtectPreaction), ("fire_other", MEPSystemClassification.FireProtectOther), ("other", MEPSystemClassification.OtherPipe),
    ];
    protected override PipingSystemType Make(Document doc, MEPSystemClassification sort, string name) => PipingSystemType.Create(doc, sort, name);
}

sealed class DuctSystemTypeKind : SystemTypeKind<MechanicalSystemType>
{
    public override string Name => "duct_system_type";
    public override string Title => "duct system type: supply, exhaust, return, abbreviation, color and line weight";
    public override string Synonyms => "duct color, supply system color, exhaust color, color the ventilation, supply air system, exhaust air system, ventilation system type, duct system colour, duct system type";
    protected override (string, MEPSystemClassification)[] Sorts =>
        [("supply", MEPSystemClassification.SupplyAir), ("return", MEPSystemClassification.ReturnAir), ("exhaust", MEPSystemClassification.ExhaustAir), ("other", MEPSystemClassification.OtherAir)];
    protected override MechanicalSystemType Make(Document doc, MEPSystemClassification sort, string name) => MechanicalSystemType.Create(doc, sort, name);
}

/// <summary>A type of insulation: a name and the material it is of. Its thickness is that of every piece.</summary>
sealed class InsulationTypeKind : ElementKind
{
    static readonly (string, Type)[] Sorts = [("pipe", typeof(PipeInsulationType)), ("duct", typeof(DuctInsulationType)), ("duct_lining", typeof(DuctLiningType))];

    public override string Name => "insulation_type";
    public override string Group => "MEP systems";
    public override string Title => "pipe or duct insulation type: name and material";
    public override string Synonyms => "pipe thermal insulation, insulation material, foam rubber, mineral wool on pipe, duct insulation, insulation type";
    public override Type UniqueByName => typeof(ElementType);
    public override bool Is(Element e) => Sorts.Any(s => s.Item2.IsInstanceOfType(e));
    /// <summary>Those for pipes and for ducts may go under one name.</summary>
    public override Element? Twin(Work work, Args asked) => work.Find(asked.Text("name"), Sorts.Of(asked.Text("of")), at: asked.Where("name"));
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"), new("of", Kind.Choice, "Of what: pipe for pipes, duct for ducts outside, duct_lining for ducts inside") { Options = Sorts.Keys() },
        Field.Ref<Material>("material", "Material") with { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name, ["of"] = Sorts.First(s => s.Item2.IsInstanceOfType(e)).Item1, ["material"] = Look.Uid(work, e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() ?? ElementId.InvalidElementId),
    };

    public override Element Create(Work work, Args a)
    {
        // Revit only copies such types.
        var from = new FilteredElementCollector(work.Doc).OfClass(Sorts.Of(a.Text("of"))).Cast<ElementType>().FirstOrDefault()
            ?? throw new Refusal("not_supported", "The file has no insulation type of this kind, and Revit makes a new one only as a copy of an existing one: bring any over from another file or template (project.copy)", a.Where("of"));
        var made = from.Duplicate(Proper(a));
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (!a.ForNew && a.New("of")) return false;
        if (!a.ForNew) Rename(e, a);
        if (a.New("material")) e.Set(BuiltInParameter.MATERIAL_ID_PARAM, work.Get<Material>(a, "material").Id, a.Where("material"));
        return true;
    }
}
