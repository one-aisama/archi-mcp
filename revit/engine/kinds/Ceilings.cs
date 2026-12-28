using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class CeilingKind : ElementKind
{
    public override string Name => "ceiling";
    public override string Group => "floors";
    public override string Title => "ceiling by outline, flat or sloped";
    public override string Synonyms => "suspended ceiling, stretch ceiling, drywall ceiling, ceiling grid, room ceiling, lower ceiling, "
        + "dropped ceiling, slat ceiling, acoustic tile ceiling, ceiling height";
    public override bool Is(Element e) => e is Ceiling ceiling && !SoffitKind.Marked(ceiling);
    public override Field[] Fields =>
    [
        Field.Ref<CeilingType>("type", "Ceiling type"), Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Mm("height_mm", "Ceiling underside from the level; with slope, the underside at the point from_mm") with { Moves = true },
        .. FloorKind.Drawn, FloorKind.Slope,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (ceiling, level) = ((Ceiling)e, (Level)work.Doc.GetElement(e.LevelId));
        var slab = FloorKind.Whole(ceiling);
        var values = new JsonObject { ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["level"] = level.UniqueId };
        double low = FloorKind.Tell(values, ceiling, slab, slab.Lower, Note.Read(e)) ?? slab.Lower[0].Origin.Z;
        values["height_mm"] = Wire.Tidy(low.Mm() - level.ProjectElevation.Mm());
        return values;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.LEVEL_PARAM, BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM, BuiltInParameter.ROOF_SLOPE];

    public override Element Create(Work work, Args a)
    {
        var (loops, type, level) = (FloorKind.Asked(a).Select(f => f.Loop()).ToList(), work.Get<CeilingType>(a, "type").Id, work.Get<Level>(a, "level").Id);
        var ceiling = work.Stage.Put(a.Group("slope") is { } tilt && FloorKind.Arrow(tilt, 0) is var (arrow, slope) ? Ceiling.Create(work.Doc, loops, type, level, arrow, slope) : Ceiling.Create(work.Doc, loops, type, level));
        Apply(work, ceiling, a);
        return ceiling;
    }

    /// <summary>Within the same ceiling, so that the lamps in it stay.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var ceiling = (Ceiling)e;
        var arrow = a.New("slope") ? FloorKind.ArrowOf(ceiling) : null;
        // A slope is given to a ceiling and taken from it only when it is made.
        if (a.New("slope") && (arrow is null || !a.Has("slope"))) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<CeilingType>(a, "type").Id);
        if (a.New("level")) e.Set(BuiltInParameter.LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (a.AnyNew("contour_mm", "holes")) Cut.Redraw(work, ceiling.SketchId, FloorKind.Asked(a));
        if (arrow is not null) FloorKind.Turn(work, arrow, a);
        Apply(work, ceiling, a);
        return true;
    }

    static void Apply(Work work, Ceiling ceiling, Args a)
    {
        // Holes are told in the order they were asked for.
        if (a.New("holes") && a.Has("holes")) Note.Write(ceiling, new() { ["holes"] = a.Json["holes"]?.DeepClone() });
        if (!a.AnyNew("type", "level", "height_mm", "slope")) return;
        double asked = a.Number("height_mm").Ft();
        void Hang(double height) => ceiling.Set(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM, height, a.Where("height_mm"));
        Hang(asked);
        if (a.Group("slope") is not { } slope) return;
        work.Doc.Regenerate();
        // Without layers it hangs by the end of its slope and not by the beginning, so it is looked at.
        double low = Slab.Height(FloorKind.Whole(ceiling).Lower[0], Plan.At(slope.Point("from_mm"))) - ((Level)work.Doc.GetElement(ceiling.LevelId)).ProjectElevation;
        if (Math.Abs(low - asked) > 1e-9) Hang(2 * asked - low);
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        if (work.Get<CeilingType>(a, "type").GetCompoundStructure() is not { } layers) return;
        double asked = layers.GetWidth().Mm(), got = FloorKind.Whole((Ceiling)e).ThicknessMm(layers, 0);
        s.Add("thickness_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
    }
}
