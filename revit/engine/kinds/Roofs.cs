using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class RoofKind : ElementKind
{
    public override string Name => "roof";
    public override string Group => "roofs";
    public override string Title => "roof by footprint with slopes on the sides or toward drains";
    public override string Synonyms => "roofing, gable roof, pitched roof, flat roof, hip roof, shed roof, "
        + "mansard roof, ridge, valley, drain, roof overhang, roof slope, "
        + "roof by contour, parapet roof, valley and ridge";
    public override bool Is(Element e) => e is FootPrintRoof;
    public override Field[] Fields =>
    [
        Field.Ref<RoofType>("type", "Roof type. With a glazing type the roof is glass: each slope has its own grid, the type places the lines, mullions and panels"), Field.Ref<Level>("level", "Level") with { Moves = true }, Field.Mm("bottom_mm", "Bottom of the roof at the contour edge above the level; with points: the bottom where the top is neither raised nor lowered") with { Moves = true },
        new("contour_mm", Kind.Contour, "Roof contour: corners [x, y] in order, mm. " + Figure.Arcs) { Ordered = true, Moves = true, Arcs = true },
        new("slopes", Kind.List, "Slope of each side in order: the first goes from the first corner to the second; an arc always has 0. With a new contour they are given again")
        {
            Of = "contour_mm",
            Item = [new("slope_deg", Kind.Number, "Slope, degrees; 0: a side without slope") { Min = 0, Max = 85 }],
        },
        .. Slab.Bends,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var roof = (FootPrintRoof)e;
        if (GlazedRoof.Is(roof.RoofType))
        {
            var glass = new GlazedRoof(roof);
            var told = Values(roof, glass.Outline.Select(Figure.Of).ToList(), glass.Slopes.Min(s => s.Low), glass.Slopes);
            var sides = Sides(Plan.Points(told["contour_mm"])).ToList();
            told["grids"] = new JsonArray(glass.Slopes.Select(g => (Side: sides.FindIndex(s => Slope([g], s) > 0) + 1, Grid: glass.Grid(g))).OrderBy(g => g.Side)
                .Select(g => (JsonNode)new JsonObject { ["side"] = g.Side > 0 ? g.Side : null, ["columns_mm"] = g.Grid.Columns, ["rows_mm"] = g.Grid.Rows }).ToArray());
            return told;
        }
        var slab = new Slab(roof);
        var low = slab.Bent ? Level(roof).ProjectElevation + roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM).AsDouble() : slab.Lower.Min(f => Pitch.Of(f).Low);
        // Revit bends only a roof without slopes of its own.
        var values = Values(roof, Cut.Drawn(roof) ?? Plan.Shapes(slab.Lower), low, slab.Bent ? null : slab.Upper.Select(Pitch.Of).ToList());
        slab.Tell(values, Flat(roof), Note.Read(roof));
        return values;
    }

    /// <summary>What is the same for a roof of layers and for one of glass. The pieces of its upper side tell the slopes, none are given when there are no slopes.</summary>
    static JsonObject Values(FootPrintRoof roof, List<Figure> outline, double low, IReadOnlyList<Pitch>? over)
    {
        if (outline.Count > 1) throw new Refusal("not_supported", "The roof contour is not a single closed line");
        var sides = outline[0].As(Note.Read(roof)?["contour_mm"] is { } asked ? Plan.Points(asked) : []);
        return new()
        {
            ["type"] = roof.RoofType.UniqueId, ["level"] = Level(roof).UniqueId, ["bottom_mm"] = (low - Level(roof).ProjectElevation).Mm(), ["contour_mm"] = Figure.Json(sides, 0),
            // A slope along an arc would make a cone, and there all that is told is flat.
            ["slopes"] = new JsonArray(sides.Select(s => (JsonNode)new JsonObject { ["slope_deg"] = over is null || s is Arc ? 0 : Slope(over, (s.GetEndPoint(0), s.GetEndPoint(1))) }).ToArray()),
        };
    }

    static Level Level(FootPrintRoof roof) => (Level)roof.Document.GetElement(roof.LevelId);
    static IEnumerable<(XYZ From, XYZ To)> Sides(IReadOnlyList<XYZ> contour) => contour.Select((p, i) => (p, contour[(i + 1) % contour.Count]));

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.ROOF_BASE_LEVEL_PARAM, BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM];

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var (outline, type) = (Asked(a), work.Get<RoofType>(a, "type"));
        var slopes = SlopesOf(a, outline);
        Together(a, type);
        // Revit fills the array it is given and fails on an empty reference, although the parameter is declared as "out".
        ModelCurveArray sides = new();
        // A roof that is of glass before it has slopes gets no glass on them.
        var first = !GlazedRoof.Is(type) ? type : new FilteredElementCollector(work.Doc).OfClass(typeof(RoofType)).Cast<RoofType>().FirstOrDefault(t => !GlazedRoof.Is(t))
            ?? throw new Refusal("not_found", "Revit makes a glass roof from an ordinary one, and the file has no layered roof type. Create one: roof_type.create", a.Where("type"));
        var roof = work.Stage.Put(work.Doc.Create.NewFootPrintRoof(Plan.Array(outline.Select(c => c.CreateTransformed(Transform.CreateTranslation(XYZ.BasisZ * level.ProjectElevation)))), level, first, out sides));
        for (int i = 0; i < slopes.Length; i++) SetSlope(roof, sides.get_Item(i), slopes[i]);
        roof.Set(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        if (first.Id != type.Id) Retype(work, roof, type);
        Bend(work, roof, a);
        return roof;
    }

    static void Retype(Work work, FootPrintRoof roof, RoofType type)
    {
        GridRules.Retype(work.Doc, roof, type, GlazedRoof.Grids);
        if (GlazedRoof.Is(type) && new GlazedRoof(roof).HasSpare) work.Say("Besides the panels on the slopes, Revit keeps one more on such a roof, with no place and no size: in the panel schedule it appears as a row with area 0, it cannot be removed");
    }

    /// <summary>The sides from the first asked corner to the second, and on.</summary>
    static IReadOnlyList<Curve> Asked(Args a) => Figure.Asked(a, 0).As(a.Corners("contour_mm"));

    static void Together(Args a, RoofType type)
    {
        if (GlazedRoof.Is(type) && a.Rows("contour_mm").Any(c => c.Length > 2 && c[2] != 0)) throw new Refusal("not_supported", "Archi builds a glass roof only with straight sides", a.Where("contour_mm"));
        if (new[] { "points", "folds" }.FirstOrDefault(f => a.List(f).Length > 0) is not { } bent) return;
        if (GlazedRoof.Is(type)) throw new Refusal("bad_args", $"Points and break lines exist only on a layered roof, and '{type.Name}' is glazing", a.Where(bent));
        if (a.List("slopes").FirstOrDefault(x => x.Number("slope_deg") > 0) is { } sloped) throw new Refusal("bad_args", "Points and break lines exist only on a roof without side slopes", sloped.Where("slope_deg"));
    }

    static void Bend(Work work, FootPrintRoof roof, Args a)
    {
        if (a.AnyNew("points", "folds")) Slab.Bend(work, roof, a);
        Note.Write(roof, new JsonObject { ["contour_mm"] = a.Json["contour_mm"]!.DeepClone(), ["points"] = a.Json["points"]?.DeepClone(), ["folds"] = a.Json["folds"]?.DeepClone() });
    }

    /// <summary>The upper side of a roof without slopes where nothing moves it, feet.</summary>
    static double Flat(FootPrintRoof roof) => Level(roof).ProjectElevation + roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM).AsDouble() + roof.RoofType.GetCompoundStructure().GetWidth();

    /// <summary>The slopes of the same outline change in place, another outline is drawn anew.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var roof = (FootPrintRoof)e;
        var (type, glass) = (work.Get<RoofType>(a, "type"), GlazedRoof.Is(roof.RoofType));
        Together(a, type);
        // The order in which a bent roof gets slopes, or the other way round, is that of a new one. So it is for glass.
        if (a.New("level") || a.New("slopes") && a.AnyNew("points", "folds") || a.New("type") && glass != GlazedRoof.Is(type) && a.AnyNew("slopes", "points", "folds")) return false;
        if (a.AnyNew("contour_mm", "slopes"))
        {
            var outline = Asked(a);
            var slopes = SlopesOf(a, outline);
            var drawn = roof.GetProfiles().Cast<ModelCurveArray>().SelectMany(l => l.Cast<ModelCurve>()).ToList();
            var sides = outline.Select(s => drawn.FirstOrDefault(c => Plan.Same(c.GeometryCurve, s))).ToList();
            if (drawn.Count != outline.Count || sides.Any(c => c is null)) return false;
            // The grid of a slope that goes would take the mullions of the others with it.
            if (glass && sides.Zip(slopes).Any(s => roof.get_DefinesSlope(s.First!) != s.Second > 0)) return false;
            for (int i = 0; i < slopes.Length; i++) SetSlope(roof, sides[i]!, slopes[i]);
        }
        if (a.New("bottom_mm")) roof.Set(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        if (a.New("type")) Retype(work, roof, type);
        if (a.AnyNew("contour_mm", "slopes", "points", "folds")) Bend(work, roof, a);
        return true;
    }

    /// <summary>The thickness across the slope, between each upper face and the face lying under it.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        if (work.Get<RoofType>(a, "type").GetCompoundStructure() is not { } layers) return;
        var slab = new Slab((FootPrintRoof)e);
        double asked = layers.GetWidth().Mm();
        if (slab.Bent)
        {
            double all = slab.ThicknessMm(layers, Flat((FootPrintRoof)e));
            s.Add("thickness_mm", asked, all, Math.Abs(asked - all) <= Sheet.LengthTolerance);
            return;
        }
        foreach (var (over, i) in slab.Upper.Select((f, i) => (f, i)))
        {
            var apart = slab.Lower.Where(f => f.FaceNormal.DotProduct(over.FaceNormal) < -1 + 1e-9).Select(f => (over.Origin - f.Origin).DotProduct(over.FaceNormal).Mm()).ToList();
            double got = apart.Count > 0 ? Wire.Tidy(apart.MinBy(d => Math.Abs(d - asked))) : 0;
            s.Add($"thickness_mm[{i}]", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
        }
    }

    static double[] SlopesOf(Args a, IReadOnlyList<Curve> sides)
    {
        if (!a.Has("slopes")) throw new Refusal("bad_args", "Give the slopes of the sides: the previous ones belonged to the sides of the previous contour", a.Where("slopes"));
        var slopes = a.List("slopes");
        if (slopes.Length != sides.Count) throw new Refusal("bad_args", $"Slopes: {slopes.Length}, but sides of the contour: {sides.Count}", a.Where("slopes"));
        if (slopes.Where((s, i) => sides[i] is Arc && s.Number("slope_deg") > 0).FirstOrDefault() is { } round)
            throw new Refusal("not_supported", "A slope from an arc side is a cone, Archi does not build such a roof. Replace the arc with short straight sides or give it slope 0", round.Where("slope_deg"));
        return slopes.Select(x => x.Number("slope_deg")).ToArray();
    }

    /// <summary>Revit keeps a slope as rise over run, not as an angle.</summary>
    static void SetSlope(FootPrintRoof roof, ModelCurve side, double degrees)
    {
        var rise = Math.Tan(degrees * Math.PI / 180);
        if (roof.get_DefinesSlope(side) != degrees > 0) roof.set_DefinesSlope(side, degrees > 0);
        if (degrees > 0 && Math.Abs(roof.get_SlopeAngle(side) - rise) > 1e-9) roof.set_SlopeAngle(side, rise);
    }

    /// <summary>The sides of a roof down to which it slopes; all of them when it is flat.</summary>
    public static List<(XYZ From, XYZ To)> Eaves(Slab roof, IReadOnlyList<XYZ> outline)
    {
        var (all, over) = (Sides(outline).ToList(), roof.Upper.Select(Pitch.Of).ToList());
        return all.Where(s => Slope(over, s) > 0).ToList() is { Count: > 0 } eaves ? eaves : all;
    }

    /// <summary>A side has a slope when a piece of the upper side rises from a level edge along it; a gable only has sloping edges there.</summary>
    public static double? Slope(IReadOnlyList<Pitch> over, (XYZ From, XYZ To) side)
    {
        var along = over.SelectMany(p => p.Edges.Select(e => (Pitch: p, e.A, e.B))).Where(x => Plan.On(x.A, side.From, side.To) && Plan.On(x.B, side.From, side.To)).ToList();
        if (along.Count == 0) return null;
        var level = along.Where(x => Math.Abs((x.A.Z - x.B.Z).Mm()) <= Sheet.LengthTolerance).ToList();
        if (level.Count < along.Count) return 0;
        // The high side of a single slope is level too, but the face does not rise from it.
        var eave = level.Where(x => x.Pitch.Low.Mm() >= x.A.Z.Mm() - Sheet.LengthTolerance).ToList();
        return eave.Count == 0 ? 0 : Wire.Tidy(Math.Acos(Math.Min(1, eave[0].Pitch.Normal.Z)) * 180 / Math.PI);
    }
}
