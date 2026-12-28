using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

sealed class RailingKind : ElementKind
{
    public override string Name => "railing";
    public override string Group => "stairs";
    public override string Title => "railing along a line: on a level, floor, roof, ramp or stair. Along the edges of a stair the stair's own fields are simpler: left_railing and right_railing";
    public override string Synonyms => "guardrail, handrail, balustrade, parapet railing, fence, guard railing, balcony railing, terrace railing, stair railing, "
        + "roof railing, railing along a run, landing railing, safety guard, glass railing, balusters, safety rail";
    public override bool Is(Element e) => e is Railing;
    public override Field[] Fields =>
    [
        Field.Ref<RailingType>("type", "Railing type: height, posts and handrails come from it"),
        Field.Ref<Level>("level", "Level, if the railing does not stand on anything") with { Optional = true, None = true, Moves = true },
        Field.Ref<Element>("on", "What it stands on instead of a level: a floor, roof, ramp or stair. On a stair it rises along with the steps") with { Optional = true, None = true, Moves = true },
        new("path_mm", Kind.Contour, "Railing line: points [x, y] in order, mm. Closed if the last point repeats the first") { Open = true, Ordered = true, Moves = true },
        new("side", Kind.Choice, "On which side of the line it stands, going along it: shift_mm offsets that way and an asymmetric type faces that way (left by default)") { Optional = true, Options = ["left", "right"], Moves = true },
        Field.Mm("shift_mm", "Offset from the line to this side (0 by default)", -1e4, 1e4) with { Optional = true, Moves = true },
        Field.Mm("bottom_mm", "Bottom above the level or above what it stands on (0 by default); on a stair always 0") with { Optional = true, Moves = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var rail = (Railing)e;
        var (path, on) = (rail.GetPath(), On(rail));
        return new()
        {
            ["type"] = work.Doc.GetElement(rail.GetTypeId()).UniqueId, ["on"] = on?.UniqueId,
            ["level"] = on is null ? work.Doc.GetElement(rail.get_Parameter(BuiltInParameter.STAIRS_RAILING_BASE_LEVEL_PARAM).AsElementId())?.UniqueId : null,
            ["path_mm"] = path.All(c => c is Line) ? Plan.Contour(path.Select(c => c.GetEndPoint(1)).Prepend(path[0].GetEndPoint(0))) : "line with arcs",
            ["side"] = rail.Flipped ? "right" : "left", ["shift_mm"] = rail.get_Parameter(BuiltInParameter.STAIRS_RAILING_PLACEMENT_OFFSET).AsDouble().Mm(),
            ["bottom_mm"] = rail.get_Parameter(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET).AsDouble().Mm(),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var rail = (Railing)e;
        var over = Heights(rail).ToList();
        values["length_mm"] = rail.GetPath().Sum(c => c.Length).Mm();
        values["rail_over_base_mm"] = over.Max() is { } most ? new JsonArray(over.Min()!.Value.Mm(), most.Mm()) : null;
        values["follows_stair"] = StairOf(rail) is null ? null : Follows(rail);
        values["climbs_steps"] = StairOf(rail) is null || over.Count == 0 ? null : Climbs(rail, over);
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.STAIRS_RAILING_BASE_LEVEL_PARAM, BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET, BuiltInParameter.STAIRS_RAILING_PLACEMENT_OFFSET];

    static Element? On(Railing rail) => rail.HasHost ? rail.Document.GetElement(rail.HostId) : null;

    /// <summary>A person may have put it on one run or landing of the stair.</summary>
    public static Stairs? StairOf(Railing rail) => On(rail) switch { Stairs s => s, StairsRun r => r.GetStairs(), StairsLanding l => l.GetStairs(), _ => null };

    /// <summary>True when it goes along an edge of its stair by itself, and has no line of its own.</summary>
    public static bool Follows(Railing rail) => StairOf(rail)?.GetAssociatedRailings().Contains(rail.Id) == true;

    /// <summary>The line of one that follows its stair is told by the stair.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        if (!Follows((Railing)e)) return values;
        var told = values.DeepClone().AsObject();
        told["path_mm"] = TryRead(work, e)?["path_mm"]?.DeepClone();
        return told;
    }

    public override Element Create(Work work, Args a)
    {
        var on = a.Has("on") ? work.Get<Element>(a, "on") : null;
        if (on is null != a.Has("level")) throw new Refusal("bad_args", "Name one thing: level, if the railing simply stands on a level, or on, if it is on a floor, roof, ramp or stair", a.Where("level"));
        // On a host the level tells nothing, but Revit wants one to begin with.
        var level = on is null ? work.Get<Level>(a, "level") : new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).First();
        var rail = work.Stage.Put(Railing.Create(work.Doc, Path(a), work.Get<RailingType>(a, "type").Id, level.Id), on);
        Place(work, rail, a);
        // Of many types one part of a new railing stays at the origin of the model until its line is drawn once more, and its box reaches there.
        work.Doc.Regenerate();
        rail.SetPath(Path(a));
        return rail;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var rail = (Railing)e;
        // Standing on something and standing on a level give way to each other.
        if (a.Has("on") && a.Has("level"))
            if (a.Named("on") != a.Named("level")) a.Yield(a.Named("on") ? "level" : "on", null);
            else throw new Refusal("bad_args", "A railing stands either on a level or on something: name one", a.Where("level"));
        if (!a.Has("on") && !a.Has("level")) throw new Refusal("bad_args", "It is not said on which level the railing now stands", a.Where("level"));
        if (a.New("type")) rail.ChangeTypeId(work.Get<RailingType>(a, "type").Id);
        // Revit takes a line for such a railing in silence and leaves it where it was.
        if (a.New("path_mm") && Follows(rail))
            if (a.AnyNew("on", "level")) rail.RemoveHost();
            else throw new Refusal("not_supported", "This railing follows the edge of a stair by itself, it has no line of its own. Remove it with the stair field left_railing or right_railing and create a railing with the needed line", a.Where("path_mm"));
        if (a.New("path_mm")) rail.SetPath(Path(a));
        Place(work, rail, a);
        return true;
    }

    static void Place(Work work, Railing rail, Args a)
    {
        if (!a.Has("on"))
        {
            if (rail.HasHost) rail.RemoveHost();
            rail.Set(BuiltInParameter.STAIRS_RAILING_BASE_LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        }
        else if (work.Get<Element>(a, "on") is var on && on.Id != rail.HostId)
        {
            if (!rail.RailingCanBeHostedByElement(on.Id)) throw new Refusal("bad_args", $"Revit does not place a railing on '{work.Words(on)}' ({on.Category?.Name})", a.Where("on"));
            rail.HostId = on.Id;
        }
        if (a.New("side") && rail.Flipped != (a.Text("side") == "right")) rail.Flip();
        if (a.New("shift_mm")) rail.Set(BuiltInParameter.STAIRS_RAILING_PLACEMENT_OFFSET, a.Number("shift_mm").Ft(), a.Where("shift_mm"));
        if (a.New("bottom_mm")) rail.Set(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
    }

    public static CurveLoop Path(Args a)
    {
        var p = a.Corners("path_mm");
        var parts = new List<Curve>();
        for (int i = 1; i < p.Length; i++)
        {
            if (Plan.Near(p[i - 1], p[i])) throw new Refusal("bad_args", $"Line points {i} and {i + 1} coincide", a.Where("path_mm"));
            parts.Add(Line.CreateBound(p[i - 1], p[i]));
            // A closed line meets its own beginning at the end.
            int from = i == p.Length - 1 && Plan.Near(p[0], p[i]) ? 1 : 0;
            if (parts.Take(i - 2).Skip(from).Any(earlier => earlier.Intersect(parts[^1]) == SetComparisonResult.Overlap)) throw new Refusal("bad_args", "The railing line intersects itself", a.Where("path_mm"));
        }
        return CurveLoop.Create(parts);
    }

    /// <summary>That it stands on what it was put on: the top rail is as high over it as the type says.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var rail = (Railing)e;
        var (over, asked) = (Heights(rail).ToList(), Asked(rail));
        if (over.Count == 0) work.Say("The height above the base cannot be checked: this type has no top rail, or the whole line consists of segments shorter than 200 mm");
        else if (StairOf(rail) is not null) s.Add("climbs_steps", true, Climbs(rail, over), Climbs(rail, over));
        else
        {
            if (over.Contains(null)) work.Say($"The line passes beside '{work.Words(On(rail)!)}' in places: there is nothing under the railing there");
            if (over.OfType<double>().ToList() is not { Count: > 0 } there) return;
            double got = there.MaxBy(h => Math.Abs(h.Mm() - asked)).Mm();
            // Where a line turns on a slope, Revit joins its parts at one height.
            bool even = Math.Abs(got - asked) <= Sheet.LengthTolerance, joined = !even && Slopes(rail) && Math.Abs(got - asked) <= Little;
            s.Add("rail_over_base_mm", joined ? null : asked, got, even || joined);
            if (joined) work.Say($"Above '{work.Words(On(rail)!)}' the top of the railing is at {got} mm in places, not at {asked}: on a slope Revit brings adjacent line segments to one height");
        }
    }

    static double Asked(Railing rail) => (((RailingType)rail.Document.GetElement(rail.GetTypeId())).TopRailHeight + rail.get_Parameter(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET).AsDouble()).Mm();

    /// <summary>About a step, mm. Types raise or lower the rail by so much on landings, and before the first step and after the last it goes level.</summary>
    const double Little = 200;
    static bool Climbs(Railing rail, List<double?> over) => over.OfType<double>().ToList() is { Count: > 0 } there && there.All(h => Math.Abs(h.Mm() - Asked(rail)) <= Little);

    static bool Slopes(Railing rail) => ((TopRail)rail.Document.GetElement(rail.TopRail)).GetPath().Any(part => Math.Abs(part.GetEndPoint(0).Z - part.GetEndPoint(1).Z).Mm() > Sheet.LengthTolerance);

    /// <summary>
    /// How high the top rail goes over the level, the slab or the steps under the middle of each of its straight parts, in
    /// feet. Null where there is nothing under it.
    /// </summary>
    public static IEnumerable<double?> Heights(Railing rail)
    {
        if (rail.Document.GetElement(rail.TopRail) is not TopRail top) yield break;
        var (on, stair, asked) = (On(rail), StairOf(rail) is { } s ? new StairShape(s) : null, Asked(rail).Ft());
        var level = rail.Document.GetElement(rail.get_Parameter(BuiltInParameter.STAIRS_RAILING_BASE_LEVEL_PARAM).AsElementId()) as Level;
        foreach (var part in top.GetPath())
        {
            XYZ from = part.GetEndPoint(0), to = part.GetEndPoint(1), along = new(to.X - from.X, to.Y - from.Y, 0);
            // Turns of the rail are short, and what they lead over is not told by their middle.
            if (along.GetLength().Mm() < 200) continue;
            var (at, aside) = (part.Evaluate(0.5, true), XYZ.BasisZ.CrossProduct(along.Normalize()) * 10.0.Ft());
            var under = stair is not null ? stair.Over(at) : on is null ? [level!.ProjectElevation]
                // A line right on the edge of a slab is over it only a little aside.
                : new[] { at, at + aside, at - aside }.SelectMany(p => Plan.Heights(on, p));
            // Where one run goes over another, the rail belongs to the nearer of them.
            yield return under.Select(z => (double?)(at.Z - z)).MinBy(h => Math.Abs(h!.Value - asked));
        }
    }
}
