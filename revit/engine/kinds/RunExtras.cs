using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>Flexible duct or pipe through its points.</summary>
abstract class FlexKind<TRun, TType, TSystem> : ElementKind where TRun : MEPCurve where TType : MEPCurveType where TSystem : MEPSystemType
{
    public override string Group => "MEP systems";
    public override bool Is(Element e) => e is TRun;
    public override Field[] Fields =>
    [
        Field.Ref<TType>("type", "Flex segment type"),
        Field.Ref<Level>("level", "Level the heights are measured from") with { Moves = true },
        Field.Ref<TSystem>("system", "System type"),
        new("points", Kind.List, "Points it passes through, in order") { Item = [new("point_mm", Kind.Point, "Plan point [x, y], mm"), Field.Mm("z_mm", "Height from the level")], Moves = true },
        Field.Mm("diameter_mm", "Diameter", 1, 5000),
    ];

    protected abstract TRun Make(Document doc, ElementId system, ElementId type, ElementId level, IList<XYZ> points);
    protected abstract IList<XYZ> Path(TRun run);
    protected abstract void Path(TRun run, IList<XYZ> points);
    protected abstract (BuiltInParameter System, BuiltInParameter Diameter) Parameters { get; }

    static List<XYZ> Asked(Work work, Args a)
    {
        var z = work.Get<Level>(a, "level").ProjectElevation;
        var points = a.List("points").Select(p => Placed.Plan3(p, "point_mm", z + p.Number("z_mm").Ft())).ToList();
        return points.Count >= 2 ? points : throw new Refusal("bad_args", "At least two points are needed", a.Where("points"));
    }

    public override Element Create(Work work, Args a)
    {
        var run = Make(work.Doc, work.Get<TSystem>(a, "system").Id, work.Get<TType>(a, "type").Id, work.Get<Level>(a, "level").Id, Asked(work, a));
        run.Set(Parameters.Diameter, a.Number("diameter_mm").Ft(), a.Where("diameter_mm"));
        return work.Stage.Put(run);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("level", "system")) return false;
        var run = (TRun)e;
        if (a.New("type")) run.ChangeTypeId(work.Get<TType>(a, "type").Id);
        if (a.New("diameter_mm")) run.Set(Parameters.Diameter, a.Number("diameter_mm").Ft(), a.Where("diameter_mm"));
        if (a.New("points")) Path(run, Asked(work, a));
        return true;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (run, level) = ((TRun)e, ((TRun)e).ReferenceLevel);
        var points = Path(run).Select(p => (JsonNode)new JsonObject { ["point_mm"] = Plan.Point(p), ["z_mm"] = Placed.From(p.Z, level) }).ToArray();
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["level"] = level.UniqueId, ["system"] = work.Doc.GetElement(e.get_Parameter(Parameters.System).AsElementId())?.UniqueId,
            ["points"] = new JsonArray(points), ["diameter_mm"] = Wire.Tidy(e.get_Parameter(Parameters.Diameter).AsDouble().Mm()),
        };
    }
}

sealed class FlexDuctKind : FlexKind<FlexDuct, FlexDuctType, MechanicalSystemType>
{
    public override string Name => "flex_duct";
    public override string Title => "flexible round duct by points";
    public override string Synonyms => "corrugated duct, flexible connector, flex duct, flexible duct, flexible air duct";
    protected override FlexDuct Make(Document doc, ElementId system, ElementId type, ElementId level, IList<XYZ> points) => ((FlexDuctType)doc.GetElement(type)).Shape == ConnectorProfileType.Round
        ? FlexDuct.Create(doc, system, type, level, points)
        : throw new Refusal("bad_args", $"Type '{doc.GetElement(type).Name}' is not round: Archi gives programs a round flex duct (diameter_mm)");
    protected override IList<XYZ> Path(FlexDuct run) => run.Points;
    protected override void Path(FlexDuct run, IList<XYZ> points) => run.Points = points;
    protected override (BuiltInParameter, BuiltInParameter) Parameters => (BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM, BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
}

sealed class FlexPipeKind : FlexKind<FlexPipe, FlexPipeType, PipingSystemType>
{
    public override string Name => "flex_pipe";
    public override string Title => "flex pipe by points";
    public override string Synonyms => "flexible connection, flex pipe, flexible hose, flexible pipe, flexible supply line";
    protected override FlexPipe Make(Document doc, ElementId system, ElementId type, ElementId level, IList<XYZ> points) => FlexPipe.Create(doc, system, type, level, points);
    protected override IList<XYZ> Path(FlexPipe run) => run.Points;
    protected override void Path(FlexPipe run, IList<XYZ> points) => run.Points = points;
    protected override (BuiltInParameter, BuiltInParameter) Parameters => (BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM, BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
}

/// <summary>Insulation around a pipe, a duct or a fitting, and the lining inside a duct.</summary>
abstract class CoatKind : ElementKind
{
    public override string Group => "MEP systems";
    protected abstract Type TypeClass { get; }
    protected abstract InsulationLiningBase Make(Document doc, Element host, ElementId type, double thickness, Args a);

    public override Field[] Fields =>
    [
        Field.Ref<Element>("element", "Segment or fitting"),
        new("type", Kind.Ref, "Type: id or name") { Target = TypeClass },
        Field.Mm("thickness_mm", "Thickness", 0.5, 1000),
    ];

    public override bool Packs => true;
    public override Element Create(Work work, Args a) =>
        Make(work.Doc, work.Get<Element>(a, "element"), work.Get<ElementType>(a, "type").Id, a.Number("thickness_mm").Ft(), a);

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("element")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        if (a.New("thickness_mm")) ((InsulationLiningBase)e).Thickness = a.Number("thickness_mm").Ft();
        return true;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var coat = (InsulationLiningBase)e;
        return new() { ["element"] = work.Doc.GetElement(coat.HostElementId).UniqueId, ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["thickness_mm"] = Wire.Tidy(coat.Thickness.Mm()) };
    }

    protected static bool Air(Element host) => host.Category?.BuiltInCategory is BuiltInCategory.OST_DuctCurves or BuiltInCategory.OST_DuctFitting or BuiltInCategory.OST_FlexDuctCurves or BuiltInCategory.OST_DuctAccessory;
}

sealed class DuctInsulationKind : CoatKind
{
    public override string Name => "duct_insulation";
    public override string Title => "insulation of a duct or its fitting";
    public override string Synonyms => "insulate a duct, duct insulation, duct wrap, thermal insulation of duct, duct lagging";
    public override bool Is(Element e) => e is DuctInsulation;
    protected override Type TypeClass => typeof(DuctInsulationType);
    protected override InsulationLiningBase Make(Document doc, Element host, ElementId type, double thickness, Args a) =>
        Air(host) ? DuctInsulation.Create(doc, host.Id, type, thickness) : throw new Refusal("bad_args", "This is not a duct: for a pipe there is pipe_insulation", a.Where("element"));
}

sealed class DuctLiningKind : CoatKind
{
    public override string Name => "duct_lining";
    public override string Title => "internal lining of a duct or its fitting";
    public override string Synonyms => "noise insulation inside a duct, duct lining, acoustic lining, internal duct insulation, duct liner";
    public override bool Is(Element e) => e is DuctLining;
    protected override Type TypeClass => typeof(DuctLiningType);
    protected override InsulationLiningBase Make(Document doc, Element host, ElementId type, double thickness, Args a) =>
        Air(host) ? DuctLining.Create(doc, host.Id, type, thickness) : throw new Refusal("bad_args", "Only a duct has lining", a.Where("element"));
}

sealed class PipeInsulationKind : CoatKind
{
    public override string Name => "pipe_insulation";
    public override string Title => "insulation of a pipe or its fitting";
    public override string Synonyms => "insulate a pipe, pipe insulation, pipe lagging, thermal insulation of pipe, pipe wrap";
    public override bool Is(Element e) => e is PipeInsulation;
    protected override Type TypeClass => typeof(PipeInsulationType);
    protected override InsulationLiningBase Make(Document doc, Element host, ElementId type, double thickness, Args a) =>
        !Air(host) ? PipeInsulation.Create(doc, host.Id, type, thickness) : throw new Refusal("bad_args", "This is not a pipe: for a duct there is duct_insulation", a.Where("element"));
}
