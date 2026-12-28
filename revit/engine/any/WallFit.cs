using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Draws a wall up to the underside of a roof or down to a relief. Revit lets only a person attach walls, so the wall does not follow by itself: the command is repeated.</summary>
sealed class FitWall : Command
{
    public override string Name => "wall.fit";
    public override string Group => "walls";
    public override string Title => "Fit a wall under a roof or set it on terrain: the top along the underside of what is named, the bottom along the top side. Windows and doors stay. Repeat it after the roof is edited: Archi reminds you";
    public override string Synonyms => "raise walls up to the roof, extend walls to the roof, "
        + "walls to roof, attach wall top to roof, attach wall top, "
        + "detach top, trim wall under roof, wall sticks through roof, "
        + "extend walls to roof, walls short of roof, wall to underside of slab";
    public override Field[] Fields =>
    [
        Field.Ref<Wall>("wall", "Wall or curtain wall, straight"),
        new("top_under", Kind.Texts, "What the wall top goes under along its whole length: roofs, floors, ceilings, beams (ids or uids). Where there are several, the top goes under the lowest one") { Optional = true, Filled = true },
        new("bottom_over", Kind.Texts, "What the wall bottom rests on along its whole length: terrain, floors, foundations (ids or uids)") { Optional = true, Filled = true },
        OverHand,
    ];

    public override Outcome Run(Work work, Args args, Transactor transact)
    {
        var (doc, wall) = (work.Doc, work.Get<Wall>(args, "wall"));
        var (over, under) = (Named(work, args, "top_under"), Named(work, args, "bottom_over"));
        if (over.Count + under.Count == 0) throw new Refusal("bad_args", "Name what the wall top goes under (top_under) or what the bottom rests on (bottom_over)", args.At);
        if (wall.IsStackedWall) throw new Refusal("not_supported", "Archi does not fit a ready-made stacked wall. Build it in parts: stacked_wall with parts", args.Where("wall"));
        if (Stack.Of(wall) is { Walls.Count: > 1 } stack && stack.Whole.Id == wall.Id)
        {
            if (under.Count > 0) throw new Refusal("not_supported", "Archi does not fit the bottom of a stacked wall to terrain, only the top", args.Where("bottom_over"));
            wall = stack.Walls[^1];
        }
        Guard(work, wall, args);
        Free(work, wall, over, args, transact);
        // The change itself lets the wall go: it does not know what it is made for.
        var had = To(wall);
        var fit = args.Seen("wall", () => new Fitting(wall, over, under));
        double zero = ((Level)doc.GetElement(wall.LevelId)).ProjectElevation;
        var asked = new JsonObject { ["id"] = wall.UniqueId, ["contour_mm"] = fit.Outline.IsBox ? null : fit.Outline.Json(zero), ["over_hand_changes"] = args.Flag("over_hand_changes") };
        if (fit.Outline.IsBox) (asked["bottom_mm"], asked["height_mm"]) = ((fit.Outline.Low - zero).Mm(), (fit.Outline.High - fit.Outline.Low).Mm());
        var changing = new ChangeElement(ElementKind.For(wall) ?? throw new Refusal("not_supported", "Archi does not fit such a wall under a roof", args.Where("wall")));
        var outcome = changing.Run(work, Args.Check(asked, changing.Fields, args.At), transact);
        // One of glass is made anew.
        wall = (Wall)doc.GetElement(outcome.Element);

        // What only one of the two ends was asked about leaves the other as it was.
        JsonNode? Kept(string field, List<Element> now) => now.Count == 0 ? had?[field]?.DeepClone() : new JsonArray(now.Select(e => (JsonNode)work.NameOf(e)).ToArray());
        var follows = new JsonObject { ["top_under"] = Kept("top_under", over), ["bottom_over"] = Kept("bottom_over", under) };
        var apart = fit.Cutters.Where(c => !JoinGeometryUtils.AreElementsJoined(doc, wall, c)).ToList();
        if (apart.Count > 0 || !JsonNode.DeepEquals(To(wall), follows))
            transact.Do(Title, args.At, () =>
            {
                foreach (var cutter in apart)
                {
                    JoinGeometryUtils.JoinGeometry(doc, wall, cutter);
                    if (JoinGeometryUtils.IsCuttingElementInJoin(doc, wall, cutter)) JoinGeometryUtils.SwitchJoinOrder(doc, wall, cutter);
                }
                Bring(wall, follows);
                return 0;
            });
        work.Fitted.Add(wall.Id);
        if (fit.Rough is { } rough) work.Say(rough);
        else if (over.Count > 0 && Fitting.Off(wall, over, under) is { } off) throw new Refusal("mismatch", $"The wall top did not meet the underside of what was named: {off}. Everything was undone, the model is as before", args.At);
        // The corners of all others are measured at the end of the batch: see Reminders.
        bool glass = wall.WallType.Kind == WallKind.Curtain;
        if (over.Count > 0 && (glass || fit.Rough is not null && (WallShape.Meets(wall, 0) || WallShape.Meets(wall, 1)))) work.Say($"Archi did not measure the corners of {(glass ? "the curtain wall" : "this wall")} with the neighboring walls, check them in a section");
        return outcome;
    }

    /// <summary>Takes the top off the level it hangs on, and lets the roof be whole: where the wall cuts it, its underside goes around the wall.</summary>
    static void Free(Work work, Wall wall, List<Element> over, Args args, Transactor transact)
    {
        var level = over.Count > 0 ? WallElementKind.Top(wall) : null;
        var pierced = over.Where(o => JoinGeometryUtils.AreElementsJoined(work.Doc, wall, o) && JoinGeometryUtils.IsCuttingElementInJoin(work.Doc, wall, o)).ToList();
        if (level is null && pierced.Count == 0) return;
        transact.Do("Archi: wall top is free", args.At, () =>
        {
            pierced.ForEach(o => JoinGeometryUtils.SwitchJoinOrder(work.Doc, wall, o));
            if (level is not null) wall.Set(BuiltInParameter.WALL_HEIGHT_TYPE, ElementId.InvalidElementId, args.Where("wall"));
            return 0;
        });
        if (level is not null) work.Say($"The wall top was attached to level '{work.Words(level)}', now it is independent");
    }

    static List<Element> Named(Work work, Args args, string field) => args.Texts(field).Select((name, i) =>
        work.Find(name, typeof(Element), at: $"{args.Where(field)}[{i}]") ?? throw new Refusal("not_found", $"There is no element '{name}' in the model", $"{args.Where(field)}[{i}]")).DistinctBy(e => e.Id).ToList();

    /// <summary>What this command has brought the wall to. A copy carries the note of its original, which was brought there, not the copy.</summary>
    public static JsonObject? To(Wall wall) => Note.Read(wall)?["follows"] is JsonObject follows && follows["wall"]?.ToString() == wall.UniqueId ? follows["to"]!.AsObject() : null;

    /// <summary>Writes down what the wall is brought to, null when it follows nothing any more.</summary>
    public static void Bring(Wall wall, JsonObject? to)
    {
        var note = Note.Read(wall) ?? [];
        if (to is null && !note.ContainsKey("follows")) return;
        note["follows"] = to is null ? null : new JsonObject { ["wall"] = wall.UniqueId, ["to"] = to.DeepClone() };
        Note.Write(wall, note);
    }

    /// <summary>For the values of a wall: what it was brought to, and whether it still fits there.</summary>
    public static void Tell(Work work, Wall wall, JsonObject values)
    {
        if (Follows(work, wall) is not { } follows) return;
        values["follows"] = follows.To.DeepClone();
        values["follows"]!["fits"] = follows.Off is null ? true : follows.Off;
    }

    /// <summary>For a wall that is made instead of this one.</summary>
    public static Action<Element>? Keeps(Wall wall) => To(wall) is { } to ? made => Bring((Wall)made, to) : null;

    /// <summary>The same and in words why the wall does not end there any more, or else how it fits. Null for a wall that was not touched by it.</summary>
    static (JsonObject To, string? Off, Fitting? Fit, List<Element> Over)? Follows(Work work, Wall wall, bool onlyChanged = false)
    {
        if (To(wall) is not { } to) return null;
        var lists = new[] { "top_under", "bottom_over" }.Select(f => (to[f]?.AsArray() ?? []).Select(n => work.Find(n!.ToString(), typeof(Element))).ToList()).ToList();
        if (onlyChanged && !lists.SelectMany(l => l).Append(wall).Any(e => e is not null && work.Changed.Contains(e.Id))) return null;
        if (lists.Any(l => l.Contains(null))) return (to, "some of these are no longer in the model", null, []);
        try { return new Fitting(wall, lists[0]!, lists[1]!) is var fit && fit.Stands(wall) ? (to, null, fit, lists[0].OfType<Element>().ToList()) : (to, "now they do not meet", null, []); }
        catch (Refusal r) { return (to, r.Message, null, []); }
    }

    /// <summary>Of the walls that a batch has left hanging in the air or stuck into a roof, and of their corners.</summary>
    public static IEnumerable<string> Reminders(Work work)
    {
        static string Names(IEnumerable<JsonNode?> names) => string.Join(", ", names.Select(n => $"'{n}'"));
        var all = Note.On<Wall>(work.Doc).Select(w => (Wall: w, Follows: Follows(work, w, !work.Fitted.Contains(w.Id)))).Where(x => x.Follows is not null).Select(x => (x.Wall, Follows: x.Follows!.Value)).ToList();
        foreach (var (wall, follows) in all.Where(x => x.Follows.Off is not null))
            yield return $"Wall '{work.Words(wall)}' was fitted with the command wall.fit ({Names(follows.To.SelectMany(f => f.Value?.AsArray() ?? []))}): {follows.Off}. Repeat wall.fit";
        // Measured only now: the other wall of a corner may be brought there by a later command of the same batch. What touches roughly is told of already.
        foreach (var corner in all.Where(x => x.Follows.Fit is { Rough: null }).SelectMany(x => new[] { 0, 1 }.Select(end => (x.Wall, x.Follows.To, Worst: Fitting.Corner(x.Wall, end, x.Follows.Over))))
            .Where(c => c.Worst is not null).GroupBy(c => (Math.Min(c.Wall.Id.Value, c.Worst!.Value.Other.Id.Value), Math.Max(c.Wall.Id.Value, c.Worst.Value.Other.Id.Value))).Select(g => g.MaxBy(c => Math.Abs(c.Worst!.Value.Mm))))
        {
            var (mm, at, other) = corner.Worst!.Value;
            var (corners, under) = ($"The corner of walls '{work.Words(corner.Wall)}' and '{work.Words(other)}'", Names(corner.To["top_under"]!.AsArray()));
            yield return $"{corners}: {(mm > 0 ? $"short of {under} by {Math.Round(mm)} mm" : $"the top goes into {under} by {Math.Round(-mm)} mm")} at point [{Math.Round(at.X.Mm())}, {Math.Round(at.Y.Mm())}]. "
                + (mm > 0 && To(other)?["top_under"] is null ? $"'{work.Words(other)}' has not been fitted there yet, it needs its own wall.fit command" : "Check this corner in a section");
        }
    }
}
