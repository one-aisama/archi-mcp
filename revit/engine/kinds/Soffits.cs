using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The underside of the eaves. Revit gives programs no way to make its own soffit, so this is a level ceiling whose outline
/// is worked out from the edge of the roof and the walls under it. Only a note tells it from other ceilings.
/// </summary>
sealed class SoffitKind : ElementKind
{
    public override string Name => "roof_soffit";
    public override string Group => "roofs";
    public override string Title => "roof soffit: a flat slab between the roof edge and the walls of the house. In schedules it is among the ceilings, under its own type";
    public override string Synonyms => "box in the eaves, underside of the eaves, "
        + "close the eaves, soffit, cornice soffit, soffit board, eave lining, close the overhang from below, overhang cladding";
    public override bool Is(Element e) => e is Ceiling ceiling && Marked(ceiling);
    public override Field[] Fields =>
    [
        Field.Ref<RoofBase>("roof", "Roof") with { Moves = true }, Field.Ref<CeilingType>("type", "Ceiling or soffit board type: the thickness and material come from it"),
        new("walls", Kind.List, "Exterior walls of the house: all the way around, and when sides are given, at least those along those sides. The soffit reaches their exterior faces") { Item = [Field.Ref<Wall>("wall", "Wall")] },
        new("sides", Kind.List, "Sides of the roof along which the soffit runs, on plan. null or not given: the eaves, where the roof slopes down; for a flat roof, all sides")
        {
            Optional = true, None = true, Filled = true, Of = "roof", Item = [new("from_mm", Kind.Point, "One end of the side [x, y], mm"), new("to_mm", Kind.Point, "The other end [x, y], mm")],
        },
        Field.Mm("gap_mm", "Gap between the lower edge of the roof and the top of the soffit; minus: the soffit goes above the edge (default 0)") with { Optional = true },
    ];

    public static bool Marked(Ceiling ceiling) => Note.Read(ceiling)?.ContainsKey("soffit") == true;

    static List<List<XYZ>> Drawn(Ceiling ceiling) => ((Sketch)ceiling.Document.GetElement(ceiling.SketchId)).Profile.Cast<CurveArray>().Select(l => Plan.Corners(l.Cast<Curve>())).ToList();
    static bool Fits(Ceiling ceiling, Eaves eaves) => Drawn(ceiling) is var there && there.Count == eaves.Outlines.Count && there.All(l => eaves.Outlines.Any(o => Plan.Same(l, o)));
    static double Upper(Ceiling ceiling) => new Slab(ceiling).Upper.Max(f => f.Origin.Z);

    public override JsonObject Read(Work work, Element e)
    {
        var (ceiling, note) = ((Ceiling)e, Note.Read(e)!["soffit"]!.AsObject());
        var values = new JsonObject
        {
            ["roof"] = Note.Called<RoofBase>(work, note["roof"]), ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["walls"] = Note.CalledWalls(work, note["walls"]),
            ["sides"] = note["sides"]?.DeepClone(), ["gap_mm"] = note["gap_mm"]!.DeepClone(),
        };
        string? off = null;
        try
        {
            var eaves = Eaves.Of(work, Args.Of(Fields, values, ""));
            if (!Fits(ceiling, eaves)) off = "the soffit no longer reaches from the roof edge to these walls: something of them has changed. Give the walls, and it will be laid anew";
            else values["gap_mm"] = Wire.Tidy((eaves.Edge - Upper(ceiling)).Mm());
        }
        catch (Refusal r) { off = "the soffit can no longer be derived from the roof and the walls: " + r.Message; }
        if (off is not null) values["walls"] = off;
        return values;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var ceiling = (Ceiling)e;
        values["bottom_mm"] = Wire.Tidy((new Slab(ceiling).Lower.Min(f => f.Origin.Z) - ((Level)work.Doc.GetElement(e.LevelId)).ProjectElevation).Mm());
        values["contours_mm"] = new JsonArray(Drawn(ceiling).Select(l => (JsonNode)Plan.Contour(l)).ToArray());
    }

    static string Shape(Ceiling ceiling) => $"{ceiling.GetTypeId()} {Upper(ceiling).Mm()} {string.Join(" ", Drawn(ceiling).Select(l => Plan.Contour(l).ToJsonString()))}";
    public override JsonObject Stored(Work work, Element e, JsonObject values) => Note.With(values, Shape((Ceiling)e));
    public override JsonObject Recall(Work work, Element e, JsonObject values) => Note.Stands(values, Shape((Ceiling)e)) ? TryRead(work, e) ?? values : values;

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.LEVEL_PARAM, BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM];

    static Level LevelOf(Work work, Args a) => Facts.LevelOf(work.Get<RoofBase>(a, "roof")) ?? throw new Refusal("not_supported", "This roof has no level", a.Where("roof"));

    public override Element Create(Work work, Args a)
    {
        var eaves = Eaves.Of(work, a);
        var ceiling = work.Stage.Put(Ceiling.Create(work.Doc, eaves.Outlines.Select(o => Plan.Loop(o.ToArray())).ToList(), work.Get<CeilingType>(a, "type").Id, LevelOf(work, a).Id));
        Hang(work, ceiling, a, eaves);
        return ceiling;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (ceiling, eaves) = ((Ceiling)e, Eaves.Of(work, a));
        if (a.New("type")) e.ChangeTypeId(work.Get<CeilingType>(a, "type").Id);
        if (a.New("roof")) e.Set(BuiltInParameter.LEVEL_PARAM, LevelOf(work, a).Id, a.Where("roof"));
        if (!Fits(ceiling, eaves)) Cut.Redraw(work, ceiling.SketchId, eaves.Outlines.Select(Figure.Of));
        Hang(work, ceiling, a, eaves);
        return true;
    }

    static void Hang(Work work, Ceiling ceiling, Args a, Eaves eaves)
    {
        double gap = a.Has("gap_mm") ? a.Number("gap_mm") : 0, thick = work.Get<CeilingType>(a, "type").GetCompoundStructure()?.GetWidth() ?? 0;
        ceiling.Set(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM, eaves.Edge - gap.Ft() - thick - LevelOf(work, a).ProjectElevation, a.At);
        Note.Write(ceiling, new()
        {
            ["soffit"] = new JsonObject { ["roof"] = Note.Call(work, work.Get<RoofBase>(a, "roof")), ["walls"] = Note.CallWalls(work, a), ["sides"] = a.Json["sides"]?.DeepClone(), ["gap_mm"] = gap },
        });
    }

    /// <summary>That it really hangs under the edge of the roof: looked at beside the middle of every side.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (eaves, gap) = (Eaves.Of(work, a), a.Has("gap_mm") ? a.Number("gap_mm") : 0);
        if (work.Get<CeilingType>(a, "type").GetCompoundStructure() is null) return;
        foreach (var (at, i) in eaves.Under.Select((p, i) => (p, i)))
        {
            double? got = Plan.Heights(e, at).Select(z => (double?)(eaves.Edge - z).Mm()).Min();
            s.Add($"gap_mm[side {i}]", gap, got, got is { } g && Math.Abs(g - gap) <= Sheet.LengthTolerance);
        }
    }

    /// <summary>What lies between the edge of a roof and the walls under it.</summary>
    /// <param name="Outlines">Of all its pieces, holes too.</param>
    /// <param name="Edge">How high the lower edge of the roof is there, feet.</param>
    /// <param name="Under">A place under the eaves beside the middle of every side.</param>
    sealed record Eaves(List<List<XYZ>> Outlines, double Edge, List<XYZ> Under)
    {
        public static Eaves Of(Work work, Args a)
        {
            var (slab, rim) = a.Seen("roof", () => { var s = new Slab(work.Get<RoofBase>(a, "roof")); return (s, Plan.Rims(s.Lower)[0].Select(p => new XYZ(p.X, p.Y, 0)).ToList()); });
            var walls = a.List("walls").Select(w => (Sides: w.Seen("wall", () => new WallShape(work.Get<Wall>(w, "wall")).Sides()), At: w.Where("wall"))).ToList();
            var all = rim.Select((p, i) => (From: p, To: rim[(i + 1) % rim.Count])).ToList();
            var sides = a.Has("sides") ? a.List("sides").Select(s => Side(all, s)).ToList() : RoofKind.Eaves(slab, rim).Select(s => (Side: s, At: a.Where("sides"))).ToList();

            double[] Heights((XYZ From, XYZ To) side) => Slab.Edges(slab.Lower).Where(x => Plan.On(x.A, side.From, side.To) && Plan.On(x.B, side.From, side.To)).SelectMany(x => new[] { x.A.Z, x.B.Z }).ToArray();
            double edge = Heights(sides[0].Side).Min();
            foreach (var (side, at) in sides)
            {
                var high = Heights(side);
                if ((high.Max() - high.Min()).Mm() > Sheet.LengthTolerance) throw new Refusal("not_supported", "This side of the roof rises, and a soffit is flat. A ceiling with a slope replaces it here: ceiling.create, slope", at);
                if (Math.Abs(high[0] - edge).Mm() > Sheet.LengthTolerance) throw new Refusal("not_supported", "The roof sides are at different heights. Do their soffits separately, giving sides", at);
            }

            try
            {
                var rest = walls.Aggregate(Piece(rim), (left, w) => Join(left, Piece(Foot(w.Sides)), BooleanOperationsType.Difference));
                if (sides.Count < all.Count)
                    rest = Join(rest, sides.Select(s => Piece(Strip(s.Side, rim, walls.SelectMany(w => w.Sides), s.At))).Aggregate((one, other) => Join(one, other, BooleanOperationsType.Union)), BooleanOperationsType.Intersect);
                // What the walls stand round is the house. At a corner they only touch, so to be put together they go a little further.
                var rooms = Parts(walls.Select(w => Piece(Foot(w.Sides, 10))).Aggregate((one, other) => Join(one, other, BooleanOperationsType.Union))).SelectMany(p => p.Skip(1)).ToList();
                var pieces = Parts(rest).Where(p => !rooms.Any(room => Plan.Holds(room, Figure.Of(p[0]).Beside(1).First()))).ToList();
                foreach (var (faces, at) in walls)
                {
                    var middles = faces.Select(f => (f.From + f.To) / 2).ToArray();
                    var out_ = (middles[0] - middles[1]).Normalize() * 1.0.Ft();
                    if (new[] { middles[0] + out_, middles[1] - out_ }.All(p => pieces.Any(l => Plan.Covers(l[0], l.Skip(1), p))))
                        throw new Refusal("bad_args", "The soffit goes past this wall into the house: the given walls do not close it. All exterior walls around are needed and only them", at);
                }
                return pieces.Count == 0 ? throw new Refusal("bad_args", "The roof does not project past these walls, there is nothing to close", a.Where("walls"))
                    : new(pieces.SelectMany(p => p).Select(Plan.Turns).ToList(), edge, sides.Select(s => (s.Side.From + s.Side.To) / 2 + Inwards(s.Side, rim) * 1.0.Ft()).ToList());
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new Refusal("not_supported", "Revit could not separate the eaves from the house on plan", a.Where("walls")); }
        }

        static ((XYZ From, XYZ To) Side, string At) Side(List<(XYZ From, XYZ To)> all, Args asked)
        {
            var (from, to) = (Plan.At(asked.Point("from_mm")), Plan.At(asked.Point("to_mm")));
            var found = all.FindIndex(s => Plan.Same([s.From, s.To], [from, to]));
            return found >= 0 ? (all[found], asked.At) : throw new Refusal("bad_args", $"There is no such whole side on the lower edge of the roof. There are: {string.Join("; ", all.Take(12).Select(s => $"{Plan.Point(s.From).Text()} – {Plan.Point(s.To).Text()}"))}", asked.At);
        }

        static XYZ Inwards((XYZ From, XYZ To) side, List<XYZ> rim)
        {
            var aside = XYZ.BasisZ.CrossProduct(side.To - side.From).Normalize();
            return Plan.Covers(rim, [], (side.From + side.To) / 2 + aside * 1.0.Ft()) ? aside : -aside;
        }

        /// <summary>From a side of the roof to the nearest wall that goes along it.</summary>
        static XYZ[] Strip((XYZ From, XYZ To) side, List<XYZ> rim, IEnumerable<(XYZ From, XYZ To)> faces, string at)
        {
            var (along, inwards, length) = ((side.To - side.From).Normalize(), Inwards(side, rim), side.From.DistanceTo(side.To));
            double Along(XYZ p) => (p - side.From).DotProduct(along);
            var deep = faces.Where(f => Math.Abs((f.To - f.From).Normalize().DotProduct(inwards)) < 1e-6 && Math.Min(length, Math.Max(Along(f.From), Along(f.To))) - Math.Max(0, Math.Min(Along(f.From), Along(f.To))) > 1.0.Ft())
                .Select(f => (f.From - side.From).DotProduct(inwards)).Where(d => d > 1.0.Ft()).Order().ToList();
            return deep.Count == 0 ? throw new Refusal("bad_args", "Opposite this side of the roof there is none of the given walls", at)
                : [side.From, side.To, side.To + inwards * deep[0], side.From + inwards * deep[0]];
        }

        /// <summary>The place of a wall on the plan, so many millimetres longer at both ends.</summary>
        static XYZ[] Foot((XYZ From, XYZ To)[] sides, double more = 0)
        {
            var on = (sides[0].To - sides[0].From).Normalize() * more.Ft();
            return [sides[0].From - on, sides[0].To + on, sides[1].To + on, sides[1].From - on];
        }

        /// <summary>An area on the plan as a slab one foot thick: solids are what Revit can cut out of one another.</summary>
        static Solid Piece(IEnumerable<XYZ> outline) => GeometryCreationUtilities.CreateExtrusionGeometry([Plan.Loop(outline.ToArray())], XYZ.BasisZ, 1);
        static Solid Join(Solid a, Solid b, BooleanOperationsType how) => BooleanOperationsUtils.ExecuteBooleanOperation(a, b, how);
        /// <summary>Of every separate part of it, the outer one first and its holes after that.</summary>
        static List<List<List<XYZ>>> Parts(Solid area) => area.Volume < 1e-9 ? [] : SolidUtils.SplitVolumes(area).Select(v => Plan.Rims(v.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z > 0.5).ToList())).ToList();
    }
}
