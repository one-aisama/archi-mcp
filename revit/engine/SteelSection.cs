using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A steel beam, column or brace as it lies in the model: its axis, which way its web goes, how thick its parts are. It is
/// measured on the body, because every family names its sizes in its own way.
/// </summary>
sealed class SteelSection
{
    public FamilyInstance Member { get; }
    /// <summary>The middle of the section at both ends, where planes have left them.</summary>
    public XYZ Start { get; }
    public XYZ End { get; }
    /// <summary>The same as if no plane had cut the ends off or made them longer.</summary>
    public (XYZ Start, XYZ End) Whole { get; }
    public XYZ Along { get; }
    /// <summary>From flange to flange, along the web. Of a beam it looks up.</summary>
    public XYZ Up { get; }
    /// <summary>From the web to the tips of the flanges.</summary>
    public XYZ Side { get; }
    /// <summary>Feet. The web and the flange are zero where the section has none, as a round bar.</summary>
    public double Height { get; }
    public double Width { get; }
    public double Web { get; }
    public double Flange { get; }
    readonly List<Solid> solids;
    /// <summary>Where the body in the file begins and ends along the member. With cuts of steel it may be longer or shorter than that.</summary>
    readonly (double Low, double High) body;
    /// <summary>Planes that end the member, each with the way it looks: at the end when that is along the member.</summary>
    readonly List<(XYZ At, XYZ Way)> planes;
    /// <summary>From the zero of the project to the middle of the section, across the member.</summary>
    readonly XYZ aside;

    /// <param name="steel">Of a member that has nothing of steel yet: where its ends will be as soon as it has.</param>
    public SteelSection(Work work, Element e, string at, bool steel = false)
    {
        Member = e as FamilyInstance is { } i && Steel.IsMember(e) ? i : throw new Refusal("bad_args", $"'{work.Words(e)}' is not a beam, column or brace", at);
        if (Bent(e)) throw new Refusal("not_supported", $"'{work.Words(e)}' is bent: it has no single axis and planes by which a part is measured", at);
        // Copies: the body itself does not outlive a change of the model.
        solids = Plan.Bodies(e).Select(SolidUtils.Clone).ToList();
        if (solids.Count == 0) throw new Refusal("not_supported", $"'{work.Words(e)}' has no solid to measure it by", at);
        var place = Member.GetTransform();
        var column = Member.StructuralType == StructuralType.Column;
        Along = (column ? place.BasisZ : place.BasisX).Normalize();
        var axes = (column ? new[] { place.BasisY, place.BasisX } : [place.BasisZ, place.BasisY]).Select(v => v.Normalize()).ToArray();
        var points = solids.SelectMany(s => s.Edges.Cast<Edge>()).SelectMany(x => x.Tessellate()).ToList();
        (double Low, double High) Reach(XYZ way) => (points.Min(p => p.DotProduct(way)), points.Max(p => p.DotProduct(way)));
        // The flanges are the wide faces on the very outside, on both sides: the tips of flanges are narrow, and a channel has its web only on one.
        double Outside(XYZ way)
        {
            var (low, high) = Reach(way);
            double Area(double where, int side) => solids.SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>().Where(f => f.FaceNormal.DotProduct(way) * side > 0.999
                && Math.Abs(f.Origin.DotProduct(way) - where).Mm() < 0.1).Sum(f => f.Area);
            return Math.Min(Area(low, -1), Area(high, 1));
        }
        Up = Outside(axes[1]) > Outside(axes[0]) * 1.001 ? axes[1] : axes[0];
        if (!column && Up.Z < -1e-6) Up = -Up;
        Side = Along.CrossProduct(Up).Normalize();
        var (up, side, along) = (Reach(Up), Reach(Side), Reach(Along));
        (Height, Width, body) = (up.High - up.Low, side.High - side.Low, along);
        aside = Up * ((up.Low + up.High) / 2) + Side * ((side.Low + side.High) / 2);
        // The body in the file never shows cuts of steel, and it still ends at a gap that is no longer there.
        var line = SteelCuts.Reach(e) ?? (steel ? Ahead(Member) : null);
        var ends = line is null ? new[] { Along * along.Low, Along * along.High } : new[] { line.Value.Start, line.Value.End }.OrderBy(p => p.DotProduct(Along)).ToArray();
        (Whole, planes) = ((Middle(ends[0]), Middle(ends[1])), line?.Planes ?? []);
        (Start, End) = (Tip(false, 0, 0), Tip(true, 0, 0));
        double First(XYZ from, XYZ way, double length) => Through(from, way, length).FirstOrDefault() is var (a, b) && b - a < length * 0.9 ? b - a : 0;
        var middle = Middle(Along * ((body.Low + body.High) / 2));
        Flange = First(middle + Up * (Height / 2 + 0.01) + Side * (Width / 4), -Up, Height / 2);
        Web = First(middle - Side * (Width / 2 + 0.01), Side, Width + 0.02);
    }

    public static bool Bent(Element e) => e.Location is LocationCurve { Curve: not Line };

    /// <summary>
    /// What Revit hands over to the steel model: the line the member was drawn by and the extensions of its free ends. The gap that
    /// it leaves at a joined end is not among that.
    /// </summary>
    static (XYZ Start, XYZ End, List<(XYZ At, XYZ Way)> Planes)? Ahead(FamilyInstance e)
    {
        if (e.Location is not LocationCurve { Curve: Line line }) return null;
        double More(BuiltInParameter which) => e.get_Parameter(which)?.AsDouble() ?? 0;
        return (line.GetEndPoint(0) - line.Direction * More(BuiltInParameter.START_EXTENSION), line.GetEndPoint(1) + line.Direction * More(BuiltInParameter.END_EXTENSION), []);
    }

    /// <summary>
    /// With its first cut, bolt or joint a member is drawn by the steel model. There it runs to the end of its line, while Revit
    /// itself leaves a gap at a joined end. This says which ends stand elsewhere for that and by how much.
    /// </summary>
    /// <param name="then">The same member as it stands in the steel model.</param>
    public void Moves(Work work, SteelSection then, string when)
    {
        foreach (var (end, from, to, whole, way) in new[] { ("Start", Start, then.Start, then.Whole.Start, -Along), ("End", End, then.End, then.Whole.End, Along) })
            // An end that a plane holds is where somebody wants it.
            if (to.DistanceTo(whole).Mm() < 1 && (to - from).DotProduct(way).Mm() is var further && Math.Abs(further) > 1)
                work.Say($"{end} of '{work.Words(Member)}' {when} {Math.Abs(further):0.#} mm {(further > 0 ? "farther out" : "farther in")}: Revit runs a part with cuts, bolts, welds or connections to the end of its line, "
                    + "and no longer keeps the gap to the neighbor at the joint. If a gap is needed, cut the end with a plane (steel.cut, plane)");
    }

    /// <summary>The middle of the section at the same place along the member.</summary>
    public XYZ Middle(XYZ at) => aside + Along * at.DotProduct(Along);

    /// <summary>What a straight line goes through in the body, one piece after another: from where to where along it. Feet.</summary>
    List<(double From, double To)> Through(XYZ from, XYZ way, double length)
    {
        var line = Line.CreateBound(from, from + way * length);
        return solids.Select(s => s.IntersectWithCurve(line, new SolidCurveIntersectionOptions())).SelectMany(r => Enumerable.Range(0, r.SegmentCount).Select(r.GetCurveSegment))
            .Select(c => ((c.GetEndPoint(0) - from).DotProduct(way), (c.GetEndPoint(1) - from).DotProduct(way))).Order().ToList();
    }

    /// <summary>The flange or the web at this point: how far off its face stands along the way, and how thick it is there. Feet. Null where there is neither.</summary>
    public (double Face, double Thick)? Wall(XYZ at, XYZ way)
    {
        var (reach, near, where) = (Height + Width, 1.0.Ft(), at.DotProduct(Along));
        // Beyond the body in the file the section goes on as it is in the middle.
        if (where < body.Low || where > body.High) at += Along * ((body.Low + body.High) / 2 - where);
        foreach (var (from, to) in Through(at - way * reach, way, 2 * reach))
            if (from - reach < near && to - reach > -near) return (to - reach, to - from);
        return null;
    }

    /// <summary>Where a bolt, a hole or a stud at this point looks: across the flange when it stands in one, otherwise across the web.</summary>
    public XYZ Facing(XYZ at) => Math.Abs((at - (Start + End) / 2).DotProduct(Up)) > Height / 2 - Flange - 1.0.Ft() ? Up : Side;

    /// <summary>Where a line along the member, so far up and to the side from the middle of the section, comes to its end or its start. A plane may stand across at a slant. Feet.</summary>
    public XYZ Tip(bool last, double up, double side) => Stop((last ? Whole.End : Whole.Start) + Up * up + Side * side, last ? Along : -Along, planes);

    /// <summary>Where planes that look this way end a line along a member. They stop it before the point or make it longer.</summary>
    public static XYZ Stop(XYZ end, XYZ way, IEnumerable<(XYZ At, XYZ Way)> planes)
    {
        var over = planes.Where(p => p.Way.DotProduct(way) > 1e-6).Select(p => (p.At - end).DotProduct(p.Way) / p.Way.DotProduct(way)).ToList();
        return over.Count == 0 ? end : end + way * over.Min();
    }

    public static JsonArray Json(params XYZ[] corners) => new(corners.Select(p => (JsonNode)Facts.Mm(p)).ToArray());
    public static JsonObject PartOf(Element e) => new() { ["part"] = e.UniqueId };
}

sealed class SteelMemberCheck : CheckCommand
{
    public override string Name => "steel.member";
    public override string Group => "steel";
    public override string Title => "Section of a steel part in the model: sizes and planes of the flanges, web and ends of a beam, column or brace. Plates, bolts and welds are specified by them";
    public override string Synonyms => "beam flange, beam end, web and flange planes, beam section dimensions in the model, flange faces";
    public override Field[] Fields => [Field.Ref<FamilyInstance>("element", "Beam, column or brace", Steel.IsMember)];

    protected override JsonObject Tell(Work work, Args a)
    {
        var e = work.Get<FamilyInstance>(a, "element");
        var s = new SteelSection(work, e, a.Where("element"));
        if (!Steel.Entered(e)) s.Moves(work, new SteelSection(work, e, a.Where("element"), true), "with the first cut, bolt, weld or connection will be");
        var (h, b) = (s.Height / 2, s.Width / 2);
        JsonObject Face(XYZ outward, params XYZ[] corners) => new() { ["corners_mm"] = SteelSection.Json(corners),
            ["outside_mm"] = Facts.Mm(corners.Aggregate((x, y) => x + y) / 4 + outward * 100.0.Ft()) };
        JsonObject Long(XYZ outward, (double Up, double Side) one, (double Up, double Side) other) => Face(outward, s.Tip(false, one.Up, one.Side), s.Tip(true, one.Up, one.Side),
            s.Tip(true, other.Up, other.Side), s.Tip(false, other.Up, other.Side));
        JsonObject Across(bool last) => Face(last ? s.Along : -s.Along, s.Tip(last, -h, -b), s.Tip(last, -h, b), s.Tip(last, h, b), s.Tip(last, h, -b));
        var o = new JsonObject
        {
            ["height_mm"] = s.Height.Mm(), ["width_mm"] = s.Width.Mm(), ["web_mm"] = s.Web > 0 ? s.Web.Mm() : null, ["flange_mm"] = s.Flange > 0 ? s.Flange.Mm() : null, ["length_mm"] = s.End.DistanceTo(s.Start).Mm(),
            ["start_mm"] = Facts.Mm(s.Start), ["end_mm"] = Facts.Mm(s.End),
            ["top_flange"] = Long(s.Up, (h, -b), (h, b)), ["bottom_flange"] = Long(-s.Up, (-h, -b), (-h, b)), ["start_face"] = Across(false), ["end_face"] = Across(true),
        };
        if (s.Web == 0) return o;
        var (t, inner) = (s.Web / 2, h - s.Flange);
        (o["web_side_1"], o["web_side_2"]) = (Long(-s.Side, (-inner, -t), (inner, -t)), Long(s.Side, (-inner, t), (inner, t)));
        return o;
    }
}
