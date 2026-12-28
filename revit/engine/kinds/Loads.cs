using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A force or a moment as three numbers with their unit in the name: fx_kn, fy_kn, fz_kn.</summary>
sealed record Push(string Letter, string Suffix, ForgeTypeId Unit, string What, string Said)
{
    static readonly string[] Axes = ["x", "y", "z"];
    public string Name(int i) => $"{Letter}{Axes[i]}_{Suffix}";
    public string[] Names => [Name(0), Name(1), Name(2)];
    public Field[] Fields => Names.Select((n, i) => new Field(n, Kind.Number, $"{What} {(Letter == "m" ? "about" : "along")} the {Axes[i]} axis, {Said}") { Optional = true }).ToArray();
    /// <summary>What is not named is zero.</summary>
    public XYZ Of(Args a) => new(One(a, 0), One(a, 1), One(a, 2));
    double One(Args a, int i) => a.Has(Name(i)) ? UnitUtils.ConvertToInternalUnits(a.Number(Name(i)), Unit) : 0;
    public void Tell(JsonObject o, XYZ? v) { for (int i = 0; i < 3; i++) o[Name(i)] = v is null ? null : Wire.Tidy(UnitUtils.ConvertFromInternalUnits(v[i], Unit)); }
}

/// <summary>
/// A load on an element of the analytical model. Its numbers come from the designer or the agent: nothing is worked out here.
/// </summary>
abstract class LoadKind : ElementKind
{
    public override string Group => "analytical model";
    protected static Field On(string title, Func<Element, bool> fits) => Field.Ref<AnalyticalElement>("on", title, fits) with { Moves = true };
    protected static Field Case => Field.Ref<LoadCase>("case", "Load case");
    protected static Field Way => new("axes", Kind.Choice, "In whose axes the forces are: project is the project's, z up, weight is negative in z; element is the element's own") { Options = ["project", "element"],
        Optional = true, Otherwise = "project" };
    protected static Field Spread => new("on_projection", Kind.Bool, "The value is given per meter of horizontal projection, as for snow, not of the element itself. Only in project axes") { Optional = true,
        Otherwise = false };

    protected static void Common(Work work, LoadBase l, JsonObject o)
    {
        o["on"] = work.Doc.GetElement(l.HostElementId)?.UniqueId ?? throw new Refusal("not_supported", $"'{work.Words(l)}' does not lie on an analytical element: this is how loads were placed before Revit 2023");
        o["case"] = l.LoadCase?.UniqueId;
        o["axes"] = l.OrientTo == LoadOrientTo.Project ? "project" : "element";
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        if (((LoadBase)e).IsReaction) values["is_reaction"] = true;
    }

    protected static void Dress(Work work, LoadBase l, Args a)
    {
        if (a.New("case")) l.LoadCaseId = work.Get<LoadCase>(a, "case").Id;
        if (!a.New("axes")) return;
        var way = a.Text("axes") == "project" ? LoadOrientTo.Project : LoadOrientTo.HostLocalCoordinateSystem;
        if (!l.IsOrientToPermitted(way)) throw new Refusal("not_supported", $"Revit does not hold this load in {a.Text("axes")} axes", a.Where("axes"));
        l.OrientTo = way;
    }

    protected static void NotNothing(Args a, string first, params XYZ[] all)
    {
        if (all.All(v => v.IsZeroLength())) throw new Refusal("bad_args", "The load is zero: name at least one force", a.Where(first));
    }

    protected static double Kn(double force) => Wire.Tidy(UnitUtils.ConvertFromInternalUnits(force, UnitTypeId.Kilonewtons));
}

sealed class LoadAtPointKind : LoadKind
{
    static readonly Push Force = new("f", "kn", UnitTypeId.Kilonewtons, "Force", "kN. If not named: 0"), Moment = new("m", "knm", UnitTypeId.KilonewtonMeters, "Moment", "kN·m. If not named: 0");

    public override string Name => "load_point";
    public override string Title => "point load at a point of an analytical member or panel";
    public override string Synonyms => "concentrated force, apply a force, force at a point, point force, moment at a node, weight on a beam, point load, concentrated load";
    public override bool Is(Element e) => e is PointLoad;
    public override Field[] Fields =>
    [
        On("Analytical member or panel", e => e is AnalyticalMember or AnalyticalPanel), Case,
        Field.Numbers("at_mm", 3, "Point [x, y, z] on the member or panel, mm") with { Moves = true },
        .. Force.Fields, .. Moment.Fields, Way,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var l = (PointLoad)e;
        var o = new JsonObject { ["at_mm"] = Facts.Mm(l.Point) };
        Common(work, l, o);
        Force.Tell(o, l.ForceVector);
        Moment.Tell(o, l.MomentVector);
        return o;
    }

    /// <summary>The end of the bar at this point: a load made on an end stays with it when the bar is moved.</summary>
    static AnalyticalElementSelector? End(AnalyticalElement on, XYZ p) => on is not AnalyticalMember m ? null
        : Place.Near(m.GetCurve().GetEndPoint(0), p) ? AnalyticalElementSelector.StartOrBase : Place.Near(m.GetCurve().GetEndPoint(1), p) ? AnalyticalElementSelector.EndOrTop : null;

    public override Element Create(Work work, Args a)
    {
        var (on, p, force, moment) = (work.Get<AnalyticalElement>(a, "on"), a.Point3("at_mm"), Force.Of(a), Moment.Of(a));
        NotNothing(a, Force.Name(2), force, moment);
        PointLoad made;
        if (End(on, p) is { } end) made = PointLoad.Create(work.Doc, on.Id, end, force, moment, null);
        else
        {
            Inside(work, on, p, a.Where("at_mm"));
            made = PointLoad.Create(work.Doc, on.Id, p, force, moment, null);
        }
        Dress(work, work.Stage.Put(made), a);
        return made;
    }

    static void Inside(Work work, AnalyticalElement on, XYZ p, string at)
    {
        if (!PointLoad.IsPointInsideHostBoundaries(work.Doc, on.Id, p)) throw new Refusal("bad_args",
            $"The point does not lie on '{work.Words(on)}': {Math.Round(AnalyticalNodes.Distance(on, p), 1)} mm to it", at);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var l = (PointLoad)e;
        if (a.New("on") || a.New("at_mm") && (l.IsConstrainedOnHost || End(work.Get<AnalyticalElement>(a, "on"), a.Point3("at_mm")) is not null)) return false;
        if (a.New("at_mm"))
        {
            Inside(work, work.Get<AnalyticalElement>(a, "on"), a.Point3("at_mm"), a.Where("at_mm"));
            l.Point = a.Point3("at_mm");
        }
        NotNothing(a, Force.Name(2), Force.Of(a), Moment.Of(a));
        if (a.AnyNew(Force.Names)) l.ForceVector = Force.Of(a);
        if (a.AnyNew(Moment.Names)) l.MomentVector = Moment.Of(a);
        Dress(work, l, a);
        return true;
    }
}

sealed class LoadAlongLineKind : LoadKind
{
    static readonly Push Force = new("f", "kn_m", UnitTypeId.KilonewtonsPerMeter, "Force per unit length", "kN/m. If not named: 0"),
        Moment = new("m", "knm_m", UnitTypeId.KilonewtonMetersPerMeter, "Moment per unit length", "kN·m/m. If not named: 0");

    public override string Name => "load_line";
    public override string Title => "line load: on a member, on an edge or across a panel";
    public override string Synonyms => "load per unit length, distributed load on a beam, load from a wall on a beam, uniformly distributed load, line load, distributed load";
    public override bool Is(Element e) => e is LineLoad;
    public override Field[] Fields =>
    [
        On("Analytical member or panel", e => e is AnalyticalMember or AnalyticalPanel), Case,
        Field.Numbers("start_mm", 3, "Start [x, y, z], mm. Start and end not named: the whole length of the member") with { Optional = true, Moves = true },
        Field.Numbers("end_mm", 3, "End [x, y, z], mm") with { Optional = true, Moves = true },
        Field.Numbers("middle_mm", 3, "Point in the middle of the arc, mm, if the line is an arc") with { Optional = true, None = true, Moves = true },
        .. Force.Fields, .. Moment.Fields,
        new("end", Kind.Group, "Values at the end, if the load changes toward the end; the other fields are then at the start. null: one over the whole length") { Optional = true, None = true,
            Item = [.. Force.Fields, .. Moment.Fields] },
        Way, Spread,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var l = (LineLoad)e;
        var curve = l.GetCurve();
        if (curve is not (Line or Arc)) throw new Refusal("not_supported", $"'{work.Words(e)}' does not run along a line or an arc");
        var o = new JsonObject { ["start_mm"] = Facts.Mm(curve.GetEndPoint(0)), ["end_mm"] = Facts.Mm(curve.GetEndPoint(1)),
            ["middle_mm"] = curve is Arc ? Facts.Mm(curve.Evaluate(0.5, true)) : null, ["on_projection"] = l.IsProjected };
        Common(work, l, o);
        Force.Tell(o, l.ForceVector1);
        Moment.Tell(o, l.MomentVector1);
        o["end"] = null;
        // Revit has a word of its own for an even load, and it stays "uneven" once the two ends have differed.
        if (l.ForceVector1.IsAlmostEqualTo(l.ForceVector2) && l.MomentVector1.IsAlmostEqualTo(l.MomentVector2)) return o;
        var last = new JsonObject();
        Force.Tell(last, l.ForceVector2);
        Moment.Tell(last, l.MomentVector2);
        o["end"] = last;
        return o;
    }

    static Curve? Asked(Args a)
    {
        if (a.Has("start_mm") != a.Has("end_mm")) throw new Refusal("bad_args", "Name both the start and the end of the line", a.Where(a.Has("start_mm") ? "end_mm" : "start_mm"));
        if (!a.Has("start_mm")) return null;
        XYZ start = a.Point3("start_mm"), end = a.Point3("end_mm");
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end are closer than 10 mm to each other", a.Where("end_mm"));
        return a.Has("middle_mm") ? Arc.Create(start, end, a.Point3("middle_mm")) : Line.CreateBound(start, end);
    }

    static bool Same(Curve a, Curve b) => new[] { 0, 0.5, 1 }.All(t => Place.Near(a.Evaluate(t, true), b.Evaluate(t, true)));

    public override Element Create(Work work, Args a)
    {
        var (doc, on, force, moment) = (work.Doc, work.Get<AnalyticalElement>(a, "on"), Force.Of(a), Moment.Of(a));
        var (lastForce, lastMoment) = a.Group("end") is { } last ? (Force.Of(last), Moment.Of(last)) : (force, moment);
        NotNothing(a, Force.Name(2), force, moment, lastForce, lastMoment);
        var curve = Asked(a);
        if (curve is null && on is AnalyticalPanel) throw new Refusal("bad_args", "On a panel name the start and end of the line", a.Where("start_mm"));
        // The line of the bar itself and a side of a panel stay with them when they are moved.
        var side = on is AnalyticalPanel p && curve is not null ? p.GetOuterContour().ToList().FindIndex(c => Same(c, curve)) : -1;
        // Revit refuses a load that begins with nothing, so the two ends come one after another.
        var (first, turn) = force.IsZeroLength() && moment.IsZeroLength() ? ((lastForce, lastMoment), true) : ((force, moment), false);
        LineLoad made;
        if (curve is null || on is AnalyticalMember m && Same(m.GetCurve(), curve)) made = LineLoad.Create(doc, on.Id, first.Item1, first.Item2, null);
        else if (side >= 0) made = LineLoad.Create(doc, on.Id, side, first.Item1, first.Item2, null);
        else
        {
            Inside(work, on, curve, a.Where("start_mm"));
            made = LineLoad.Create(doc, on.Id, curve, first.Item1, first.Item2, null);
        }
        work.Stage.Put(made);
        if (a.Has("end")) (made.ForceVector2, made.MomentVector2) = (lastForce, lastMoment);
        if (turn) (made.ForceVector1, made.MomentVector1) = (force, moment);
        Dress(work, made, a);
        Project(made, a);
        return made;
    }

    static void Inside(Work work, AnalyticalElement on, Curve curve, string at)
    {
        if (LineLoad.IsCurveInsideHostBoundaries(work.Doc, on.Id, curve)) return;
        var far = new[] { 0, 0.5, 1 }.Max(t => AnalyticalNodes.Distance(on, curve.Evaluate(t, true)));
        throw new Refusal("bad_args", $"The line does not lie on '{work.Words(on)}': it is off by {Math.Round(far, 1)} mm", at);
    }

    static void Project(LineLoad l, Args a)
    {
        if (!a.New("on_projection")) return;
        if (a.Flag("on_projection") && a.TextOr("axes") == "element") throw new Refusal("bad_args", "A load on the projection is given only in project axes", a.Where("on_projection"));
        l.IsProjected = a.Flag("on_projection");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var l = (LineLoad)e;
        if (a.New("on") || a.AnyNew("start_mm", "end_mm", "middle_mm") && l.IsConstrainedOnHost) return false;
        if (a.AnyNew("start_mm", "end_mm", "middle_mm"))
        {
            var curve = Asked(a)!;
            Inside(work, work.Get<AnalyticalElement>(a, "on"), curve, a.Where("start_mm"));
            l.SetCurve(curve);
        }
        if (a.AnyNew([.. Force.Names, .. Moment.Names, "end"]))
        {
            var last = a.Group("end");
            NotNothing(a, Force.Name(2), Force.Of(a), Moment.Of(a), last is null ? XYZ.Zero : Force.Of(last), last is null ? XYZ.Zero : Moment.Of(last));
            if (last is null) l.Set(BuiltInParameter.LOAD_IS_UNIFORM, 1, a.Where("end"));
            else (l.ForceVector2, l.MomentVector2) = (Force.Of(last), Moment.Of(last));
            (l.ForceVector1, l.MomentVector1) = (Force.Of(a), Moment.Of(a));
        }
        Dress(work, l, a);
        Project(l, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var l = (LineLoad)e;
        var (length, sum) = (l.GetCurve().Length, (l.ForceVector1 + l.ForceVector2) / 2);
        s.Add("length_mm", null, length.Mm(), true);
        if (!l.IsProjected && !sum.IsZeroLength()) s.Add("total_kn", null, new JsonArray(Kn(sum.X * length), Kn(sum.Y * length), Kn(sum.Z * length)), true);
    }
}

sealed class LoadOverAreaKind : LoadKind
{
    static readonly Push Force = new("f", "kn_m2", UnitTypeId.KilonewtonsPerSquareMeter, "Pressure", "kN/m². If not named: 0");

    public override string Name => "load_area";
    public override string Title => "area load: on the whole panel or on part of it";
    public override string Synonyms => "load on a floor, load on a slab, live load on a slab, snow on the roof, load distributed over a slab, area load, live load on slab";
    public override bool Is(Element e) => e is AreaLoad;
    public override Field[] Fields =>
    [
        On("Analytical panel", e => e is AnalyticalPanel), Case,
        PlaneFigure.Field("corners_mm", "Load outline on the panel, straight sides only. If not named: the whole panel") with { Optional = true, Arcs = false },
        .. Force.Fields.Select(f => f with { Of = "points" }),
        new("points", Kind.List, "If the pressure varies (soil, water): two or three corners of the outline, each with its own. The fields fx, fy, fz above are then not named")
            { Optional = true, AnyOrder = true, Of = string.Join(" ", Force.Names), Item = [Field.Numbers("corner_mm", 3, "Outline corner [x, y, z], mm"), .. Force.Fields] },
        Way, Spread,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var l = (AreaLoad)e;
        var o = new JsonObject { ["corners_mm"] = Outline(work, l).Json(), ["on_projection"] = l.IsProjected };
        Common(work, l, o);
        var points = Enumerable.Range(0, l.NumRefPoints).Select(i => (At: l.GetRefPoint(i), F: i switch { 0 => l.ForceVector1, 1 => l.ForceVector2, _ => l.ForceVector3 })).ToList();
        var even = points.Count < 2 || points.All(p => p.F.IsAlmostEqualTo(points[0].F));
        Force.Tell(o, even ? l.ForceVector1 : null);
        o["points"] = even ? null : new JsonArray(points.Select(p => { var row = new JsonObject { ["corner_mm"] = Facts.Mm(p.At) }; Force.Tell(row, p.F); return (JsonNode)row; }).ToArray());
        return o;
    }

    static PlaneFigure Outline(Work work, AreaLoad l) => l.GetLoops().Select(PlaneFigure.Of).OfType<PlaneFigure>().MaxBy(f => f.Area)
        ?? throw new Refusal("not_supported", $"'{work.Words(l)}' lies on a panel that is an arc: corners cannot describe it");

    public override Element Create(Work work, Args a)
    {
        var (doc, on) = (work.Doc, work.Get<AnalyticalPanel>(a, "on"));
        var points = a.List("points");
        if (points.Length > 0 && Force.Names.Any(a.Has)) throw new Refusal("bad_args", "Name either a single pressure or points", a.Where("points"));
        if (points.Length is 1 or > 3) throw new Refusal("bad_args", "There can be two or three corners with their own pressure", a.Where("points"));
        NotNothing(a, points.Length > 0 ? "points" : Force.Name(2), points.Length > 0 ? points.Select(Force.Of).ToArray() : [Force.Of(a)]);
        var asked = a.Has("corners_mm") ? PlaneFigure.Asked(a, "corners_mm") : null;
        if (asked is not null) Inside(work, on, asked, a.Where("corners_mm"));
        AreaLoad made;
        if (points.Length == 0) made = asked is null ? AreaLoad.Create(doc, on.Id, Force.Of(a), null) : AreaLoad.Create(doc, on.Id, [asked.Loop()], Force.Of(a), null);
        else
        {
            var loop = asked?.Loop() ?? on.GetOuterContour();
            var ends = loop.Select(c => c.GetEndPoint(0)).ToList();
            var at = points.Select(p => ends.FindIndex(q => q.DistanceTo(p.Point3("corner_mm")).Mm() <= AnalyticalNodes.Together) is var i and >= 0 ? i
                : throw new Refusal("bad_args", "This is not a corner of the load outline", p.Where("corner_mm"))).ToList();
            made = AreaLoad.Create(doc, on.Id, [loop], points.Select(Force.Of).ToList(), at, at.Select(_ => 0).ToList(), null);
        }
        Dress(work, work.Stage.Put(made), a);
        Project(made, a);
        return made;
    }

    static void Inside(Work work, AnalyticalPanel on, PlaneFigure asked, string at)
    {
        if (AreaLoad.IsCurveLoopsInsideHostBoundaries(work.Doc, on.Id, [asked.Loop()])) return;
        var off = PlaneFigure.Of(on.GetOuterContour()) is { } its ? asked.Corners.Max(p => Math.Abs(its.From(p))).Mm() : 0;
        throw new Refusal("bad_args", off > Sheet.LengthTolerance ? $"The outline is not in the plane of '{work.Words(on)}': it is off the plane by {Math.Round(off, 1)} mm"
            : $"The outline goes beyond the edge of '{work.Words(on)}'", at);
    }

    static void Project(AreaLoad l, Args a)
    {
        if (!a.New("on_projection")) return;
        if (a.Flag("on_projection") && a.TextOr("axes") == "element") throw new Refusal("bad_args", "A load on the projection is given only in project axes", a.Where("on_projection"));
        l.IsProjected = a.Flag("on_projection");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var l = (AreaLoad)e;
        if (a.AnyNew("on", "corners_mm", "points") || a.Has("points")) return !a.AnyNew(["on", "corners_mm", "points", .. Force.Names]) && Rest(work, l, a);
        if (a.AnyNew(Force.Names))
        {
            NotNothing(a, Force.Name(2), Force.Of(a));
            l.ForceVector1 = Force.Of(a);
        }
        return Rest(work, l, a);
    }

    static bool Rest(Work work, AreaLoad l, Args a)
    {
        Dress(work, l, a);
        Project(l, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var l = (AreaLoad)e;
        s.Add("area_m2", null, Wire.Tidy(l.Area * 0.3048 * 0.3048), true);
        if (!l.IsProjected && l.NumRefPoints < 2) s.Add("total_kn", null, new JsonArray(Kn(l.ForceVector1.X * l.Area), Kn(l.ForceVector1.Y * l.Area), Kn(l.ForceVector1.Z * l.Area)), true);
    }
}
