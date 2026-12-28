using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

class FloorKind : ElementKind
{
    /// <summary>A foundation slab is a floor too, kept apart as a kind of its own.</summary>
    protected virtual bool Foundation => false;
    public override string Name => "floor";
    public override string Group => "floors";
    public override string Title => "floor by contour, flat or sloped";
    public override string Synonyms => "lowered floor, bathroom floor, "
        + "floor slab, slab, screed, balcony slab, slope to drain, slab on grade, "
        + "concrete slab, deck, terrace, sunken floor, raised floor, floor pit";
    public override bool Is(Element e) => e is Floor floor && floor.FloorType.IsFoundationSlab == Foundation && !RampKind.Marked(floor);
    public override Field[] Fields =>
    [
        Field.Ref<FloorType>("type", Foundation ? "Foundation slab type" : "Floor type", t => ((FloorType)t).IsFoundationSlab == Foundation), Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Mm("top_mm", "Top of the floor from the level; with slope it is the top at point from_mm, with points it is the top where it is neither raised nor lowered") with { Moves = true },
        .. Drawn, Slope with { Title = Slope.Title + ". Cannot be combined with points and folds" },
        .. Slab.Bends,
        new("structural", Kind.Bool, "Structural") { Optional = true },
    ];

    public static readonly Field Holes = new("holes", Kind.List, "Holes in the contour itself") { Optional = true, Item = [new("contour_mm", Kind.Contour, "Hole corners [x, y], mm")] };
    /// <summary>What a floor and a ceiling have in common: the outline with the holes in it, and the slope.</summary>
    public static readonly Field[] Drawn = [new("contour_mm", Kind.Contour, "Outer contour: corners [x, y] in order, mm. " + Figure.Arcs) { Moves = true, Arcs = true }, Holes with { Item = [new("contour_mm", Kind.Contour, "Hole corners, as in the contour") { Arcs = true }] }];
    public static readonly Field Slope = new("slope", Kind.Group, "Slope of the whole in one direction; null: none")
    {
        Optional = true, None = true,
        Item =
        [
            new("from_mm", Kind.Point, "Point [x, y], mm, from which the rise is measured"), new("to_mm", Kind.Point, "Point [x, y], mm, in the direction of the rise"),
            Field.Mm("rise_mm", "How much higher at the second point than at the first; negative is lower"),
        ],
    };

    public override JsonObject Read(Work work, Element e)
    {
        var floor = (Floor)e;
        var level = (Level)work.Doc.GetElement(floor.LevelId);
        var slab = Whole(floor);
        var note = Note.Read(floor);
        var values = new JsonObject
        {
            ["type"] = floor.FloorType.UniqueId, ["level"] = level.UniqueId,
            ["structural"] = floor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL).AsInteger() == 1,
        };
        double flat = Tell(values, floor, slab, slab.Upper, note) ?? Flat(floor, slab);
        values["top_mm"] = (flat - level.ProjectElevation).Mm();
        slab.Tell(values, flat, note);
        return values;
    }

    /// <summary>Adds the outline, the holes and the slope of a floor or a ceiling.</summary>
    /// <param name="side">The side whose height its fields tell.</param>
    /// <returns>How high that side is where its slope begins, feet; null for one without a slope.</returns>
    public static double? Tell(JsonObject values, HostObject host, Slab slab, IReadOnlyList<PlanarFace> side, JsonObject? note)
    {
        var loops = Cut.Drawn(host) ?? Plan.Shapes(side);
        var holes = loops.Skip(1).ToList();
        // Openings made as separate elements are not part of its own outline.
        foreach (var opening in Openings(host)) holes.RemoveAll(slab.Through(opening, side).Is);
        var asked = (note?["holes"]?.AsArray() ?? []).Select(h => Plan.Points(h!["contour_mm"])).ToList();
        var ordered = holes.OrderBy(h => asked.FindIndex(q => Plan.Same(h.Corners, q)) is var i && i < 0 ? int.MaxValue : i).ThenBy(h => h.Left).ThenBy(h => h.Low)
            .Select(h => (JsonNode)new JsonObject { ["contour_mm"] = h.Json(0) }).ToArray();
        (values["contour_mm"], values["holes"], values["slope"]) = (loops[0].Json(0), ordered.Length > 0 ? new JsonArray(ordered) : null, null);
        if (!slab.Tilted) return null;
        var way = Way(host, slab.Upper[0]);
        double low = Slab.Height(side[0], way[0]);
        values["slope"] = new JsonObject { ["from_mm"] = Plan.Point(way[0]), ["to_mm"] = Plan.Point(way[1]), ["rise_mm"] = (Slab.Height(side[0], way[1]) - low).Mm() };
        return low;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.LEVEL_PARAM, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM, BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL, BuiltInParameter.ROOF_SLOPE];

    public override Element Create(Work work, Args a)
    {
        var loops = Asked(a).Select(f => f.Loop()).ToList();
        var (arrow, slope) = a.Group("slope") is { } tilt ? Arrow(tilt, 0) : (null, 0);
        var floor = work.Stage.Put(Floor.Create(work.Doc, loops, work.Get<FloorType>(a, "type").Id, work.Get<Level>(a, "level").Id, a.Flag("structural"), arrow, slope));
        Apply(work, floor, a);
        return floor;
    }

    /// <summary>The asked outline, and after it the holes in it.</summary>
    public static List<Figure> Asked(Args a) => Figure.Asked(a, 0) is var outline ? [outline, .. outline.Holes(a, 0)] : [];
    /// <summary>The same for what is drawn with straight sides only.</summary>
    public static XYZ[][] Outlines(Args a) => Asked(a).Select(f => f.Straight.ToArray()).ToArray();

    public override bool Change(Work work, Element e, Args a)
    {
        var floor = (Floor)e;
        if (a.AnyNew("contour_mm", "holes")) return false;
        var arrow = a.New("slope") ? ArrowOf(floor) : null;
        // A slope is given to a floor and taken from it only when it is made.
        if (a.New("slope") && (arrow is null || !a.Has("slope"))) return false;
        if (a.New("type")) floor.ChangeTypeId(work.Get<FloorType>(a, "type").Id);
        if (a.New("level")) floor.Set(BuiltInParameter.LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (arrow is not null) Turn(work, arrow, a);
        Apply(work, floor, a);
        return true;
    }

    /// <summary>Leads the arrow of a floor or a ceiling the way that is asked.</summary>
    public static void Turn(Work work, ModelLine arrow, Args a)
    {
        var (line, slope) = Arrow(a.Group("slope")!, arrow.GeometryCurve.GetEndPoint(0).Z);
        // It may tell the heights of its ends instead, or begin above the slab.
        arrow.Set(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET, 1, a.Where("slope"));
        arrow.Set(BuiltInParameter.SLOPE_START_HEIGHT, 0.0, a.Where("slope"));
        // Revit forgets a start that moves along its own line, so the arrow goes there by way of a place beside.
        foreach (var beside in new[] { XYZ.BasisZ.CrossProduct(line.Direction), XYZ.Zero })
        {
            arrow.SetGeometryCurve(line.CreateTransformed(Transform.CreateTranslation(beside)), true);
            work.Doc.Regenerate();
        }
        arrow.Set(BuiltInParameter.ROOF_SLOPE, slope, a.Where("slope"));
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (slab, layers) = (Whole((Floor)e), work.Get<FloorType>(a, "type").GetCompoundStructure());
        double asked = layers.GetWidth().Mm(), got = slab.ThicknessMm(layers, Flat((Floor)e, slab));
        s.Add("thickness_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
    }

    static void Apply(Work work, Floor floor, Args a)
    {
        // An arrow drawn by a person may begin above the slab.
        if (a.AnyNew("top_mm", "slope")) floor.Set(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM, a.Number("top_mm").Ft() - (ArrowOf(floor)?.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT).AsDouble() ?? 0), a.Where("top_mm"));
        if (a.New("structural")) floor.Set(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL, a.Flag("structural") ? 1 : 0, a.Where("structural"));
        if (a.AnyNew("points", "folds"))
        {
            if (a.Has("slope") && a.List("points").Length + a.List("folds").Length > 0)
                throw new Refusal("bad_args", "Revit does not bend a slab with slope by points. Keep only one: slope: null and the whole top by points, or empty points and folds", a.At);
            Slab.Bend(work, floor, a);
        }
        if (a.AnyNew("holes", "points", "folds")) Note.Write(floor, new JsonObject { ["holes"] = a.Json["holes"]?.DeepClone(), ["points"] = a.Json["points"]?.DeepClone(), ["folds"] = a.Json["folds"]?.DeepClone() });
    }

    /// <summary>The line that Revit tilts a floor or a ceiling along, and rise over run.</summary>
    public static (Line Line, double Slope) Arrow(Args slope, double z)
    {
        XYZ from = Plan.At(slope.Point("from_mm"), z), to = Plan.At(slope.Point("to_mm"), z);
        double rise = slope.Number("rise_mm").Ft(), run = from.DistanceTo(to);
        if (run.Mm() < 1) throw new Refusal("bad_args", "The slope points coincide", slope.Where("to_mm"));
        if (Math.Abs(rise).Mm() <= Sheet.LengthTolerance) throw new Refusal("bad_args", "Without a rise there is no slope: remove slope", slope.Where("rise_mm"));
        return (Line.CreateBound(from, to), rise / run);
    }

    public static ModelLine? ArrowOf(HostObject host) => host.GetDependentElements(new ElementClassFilter(typeof(CurveElement))).Select(host.Document.GetElement).OfType<ModelLine>()
        .FirstOrDefault(l => l.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) is not null);

    /// <summary>Along what a floor or a ceiling is tilted: its arrow, or, when the sides of its sketch tilt it, from the lowest corner up to the height of the highest one.</summary>
    static XYZ[] Way(HostObject host, PlanarFace top)
    {
        if (ArrowOf(host)?.GeometryCurve is { } arrow) return [arrow.GetEndPoint(0), arrow.GetEndPoint(1)];
        var (up, corners) = (new XYZ(-top.FaceNormal.X, -top.FaceNormal.Y, 0).Normalize(), top.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => e.Tessellate()).ToList());
        XYZ low = corners.MinBy(p => p.DotProduct(up))!, high = corners.MaxBy(p => p.DotProduct(up))!;
        return [low, low + up * (high - low).DotProduct(up)];
    }

    /// <summary>The height of the upper side where nothing moves it, feet.</summary>
    static double Flat(Floor floor, Slab slab) =>
        slab.Bent ? ((Level)floor.Document.GetElement(floor.LevelId)).ProjectElevation + floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).AsDouble() : slab.Upper[0].Origin.Z;

    /// <summary>The floor or the ceiling as it stands: one slab, whatever its slopes and however many panels beams have made of it.</summary>
    public static Slab Whole(HostObject host) => new Slab(host) is var slab && (slab.Bent || slab.Upper.Count == 1 && slab.Lower.Count == 1 || Joints.Under(host)) ? slab
        : throw new Refusal("not_supported", $"'{host.Name}' does not consist of one slab");

    static IEnumerable<Opening> Openings(HostObject host) => new FilteredElementCollector(host.Document).OfClass(typeof(Opening)).Cast<Opening>().Where(o => o.Host?.Id == host.Id);
}

/// <summary>An opening in a floor or in a ceiling, drawn on the side that is seen from the room.</summary>
abstract class SlabOpeningKind : ElementKind
{
    protected abstract Field Host { get; }
    protected abstract IReadOnlyList<PlanarFace> Seen(Slab slab);
    public override string Group => "floors";
    public override Field[] Fields => [Host with { Moves = true }, new("contour_mm", Kind.Contour, "Opening corners [x, y] in order, mm. " + Figure.Arcs) { Moves = true, Arcs = true }];

    public override JsonObject Read(Work work, Element e)
    {
        var opening = (Opening)e;
        var slab = FloorKind.Whole((HostObject)opening.Host);
        return new() { [Host.Name] = opening.Host.UniqueId, ["contour_mm"] = Cut(slab, opening, Seen(slab))?.Json(0) };
    }

    /// <summary>The hole that the opening makes in a side of the slab.</summary>
    static Figure? Cut(Slab slab, Opening opening, IReadOnlyList<PlanarFace> side) => Engine.Cut.Whole((HostObject)opening.Host, slab, side).Skip(1).FirstOrDefault(slab.Through(opening, side).Is);

    public override Element Create(Work work, Args a)
    {
        var host = work.Get<HostObject>(a, Host.Name);
        var slab = a.Seen(Host.Name, () => FloorKind.Whole(host));
        var side = Seen(slab);
        var (inner, loops) = (Figure.Asked(a, 0), Engine.Cut.Whole(host, slab, side));
        if (!loops[0].Holds(inner) || loops.Skip(1).Any(h => !h.Apart(inner)))
            throw new Refusal("bad_args", "The opening must lie entirely inside the contour and not touch the edges or other holes", a.Where("contour_mm"));
        if (slab.Tilted && inner.HasArcs) throw new Refusal("not_supported", "In a sloped slab Archi cuts only an opening with straight sides", a.Where("contour_mm"));
        // Drawn on the very face: a tilted slab is cut across, and from another height the hole would come out aside.
        Transform Up(XYZ p) => Transform.CreateTranslation(XYZ.BasisZ * (slab.Tilted ? Slab.Height(side[0], p) : side[0].Origin.Z));
        return work.Doc.Create.NewOpening(host, Plan.Array(inner.Sides.Select(c => c is Arc ? c.CreateTransformed(Up(c.GetEndPoint(0))) : Line.CreateBound(Up(c.GetEndPoint(0)).OfPoint(c.GetEndPoint(0)), Up(c.GetEndPoint(1)).OfPoint(c.GetEndPoint(1))))), true);
    }

    /// <summary>The sketch of an opening is not redrawn through the API, so it is made again.</summary>
    public override bool Change(Work work, Element e, Args a) => false;

    protected override bool Cuts(Work work, Element e)
    {
        var slab = FloorKind.Whole((HostObject)((Opening)e).Host);
        return new[] { slab.Upper, slab.Lower }.All(side => Cut(slab, (Opening)e, side) is not null);
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) { var through = Works(work, e); s.Add("cut_through", true, through, through); }
}

sealed class FloorOpeningKind : SlabOpeningKind
{
    public override string Name => "floor_opening";
    public override string Title => "opening in a floor by a contour on its top";
    public override string Synonyms => "floor opening, hole in slab, riser opening, floor hatch, stair opening, "
        + "opening in floor, cutout in slab, pipe hole in floor, double height, void in floor, shaft cutout";
    public override bool Is(Element e) => e is Opening { Host: Floor };
    protected override Field Host => Field.Ref<Floor>("floor", "Floor");
    protected override IReadOnlyList<PlanarFace> Seen(Slab slab) => slab.Upper;
}

sealed class CeilingOpeningKind : SlabOpeningKind
{
    public override string Name => "ceiling_opening";
    public override string Title => "opening in a ceiling by a contour on its bottom";
    public override string Synonyms => "ceiling opening, ceiling hatch, hole in ceiling, ceiling void, cutout in ceiling";
    public override bool Is(Element e) => e is Opening { Host: Ceiling };
    protected override Field Host => Field.Ref<Ceiling>("ceiling", "Ceiling");
    protected override IReadOnlyList<PlanarFace> Seen(Slab slab) => slab.Lower;
}
