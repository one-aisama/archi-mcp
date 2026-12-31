using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>The way out of every room: how long it is, where it is narrowest, which doors are on it and how they open. No norm is known here.</summary>
sealed class PathCheck : CheckCommand
{
    public override string Name => "check.path";
    public override string Title => "Egress path: from each room to an exit — length, narrowest place, doors on the way, their width and which way they open; across floors, by the stairs";
    public override string Synonyms => "egress, evacuation route, escape route, travel distance, distance to exit, distance to stair, narrowest point on the route, escape route width, "
        + "emergency exit";
    public override Field[] Fields =>
    [
        new("rooms", Kind.Texts, "From which rooms: numbers from the plan or uid; if not named, all on level, and without level all in the model") { Optional = true },
        Field.Ref<Level>("level", "Level") with { Optional = true },
        new("exits", Kind.Texts, "Exits: doors, rooms (stairwell, hall) or stairs. If not named, the doors that have a room on one side only, on the lowest floor that has such doors: the reply names them") { Optional = true },
        new("exit_points", Kind.List, "Exits that are not in the model: points") { Optional = true, Item = [Field.Ref<Level>("level", "Level"), new("point_mm", Kind.Point, "[x, y], mm")] },
        new("parts", Kind.Bool, "Show the path by pieces too: from where to where on each floor. If not said, they are shown when there are no more than five rooms") { Optional = true },
        new("from", Kind.Number, "Which room in the count to continue from") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many rooms to name, starting with the longest path") { Optional = true, Otherwise = 100, Whole = true, Min = 1, Max = 1000 },
    ];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (clock, reply) = (Stopwatch.StartNew(), new JsonObject());
        var phase = work.Stage.Phase;
        var every = new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Area > 0 && Stage.Of(r)?.Id == phase.Id).ToList();
        if (every.Count == 0) throw new Refusal("not_found", $"Phase '{phase.Name}' has no room with an area: the path is measured from rooms", a.At);
        var level = a.Has("level") ? work.Get<Level>(a, "level") : null;
        var rooms = a.Has("rooms") ? a.Texts("rooms").Select((n, i) => Named(work, every, n, $"{a.Where("rooms")}[{i}]")).ToList() : every;
        if (level is not null) rooms = rooms.Where(r => r.LevelId == level.Id).ToList();
        if (rooms.Count == 0) throw new Refusal("not_found", $"Level '{level!.Name}' has no rooms in phase '{phase.Name}'", a.Where("level"));
        rooms = rooms.DistinctBy(r => r.Id).OrderBy(r => r.Level.ProjectElevation).ThenBy(r => Pattern.Ordered(r.Number), StringComparer.Ordinal).ToList();

        var escape = new Escape(work, a, reply, every);
        var (from, whole) = (a.Whole("from", 0), a.Has("parts") ? a.Flag("parts") : rooms.Count <= 5);
        var found = escape.From(rooms.Skip(from).ToList(), clock, out var done);
        var ways = found.Where(w => w.Parts.Count > 0).OrderByDescending(w => w.Length).ToList();
        reply["rooms_total"] = rooms.Count;
        reply["with_way"] = ways.Count;
        escape.Tell(ways, a.Whole("limit", 100), whole, reply);
        var lost = found.Where(w => w.Parts.Count == 0).Select(w => { var o = Escape.Told(w.Room); o["why"] = w.Why; return (JsonNode)o; }).ToList();
        if (lost.Count > 0) (reply["no_way_total"], reply["no_way"]) = (lost.Count, new JsonArray(lost.Take(100).ToArray()));
        if (from + done < rooms.Count) reply["next_from"] = from + done;
        reply["note"] = $"The piece on a floor is Revit's shortest path from the farthest corner of the room, {Escape.Aside} mm off its walls, going around everything that stands between {escape.Low} and {escape.High} mm above the level; Revit does not see holes in the floor. On a stair, along the slope, down the middle of the runs";
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }

    static Room Named(Work work, List<Room> all, string text, string at)
    {
        List<Room> found = (work.ById(text) ?? work.ByUid(text)) is Room known ? [known] : all.Where(r => Work.Same(r.Number, text)).ToList();
        return found switch
        {
            [var room] => all.Any(r => r.Id == room.Id) ? room : throw new Refusal("not_enclosed", $"Room '{text}' is not enclosed or is of another phase", at),
            [] => throw new Refusal("not_found", $"There is no room with number '{text}'{Work.Like(all.Select(r => r.Number), text)}", at),
            _ => throw new Refusal("ambiguous", $"There are several rooms with number '{text}': {string.Join("; ", found.Take(5).Select(r => $"{r.Name}, {r.Level.Name} ({r.UniqueId})"))}. Name the uid", at),
        };
    }
}

/// <summary>The ways of a building: its floors, the exits, and the stairs that join them. Revit finds the ways of one floor, on a plan that is made for this and taken back.</summary>
sealed class Escape
{
    /// <summary>A stair that repeats by floors is one for each of them.</summary>
    /// <param name="Low">Where one stands before its first step, and High after the last one.</param>
    public sealed record Climb(Stairs Stairs, XYZ Low, XYZ High, double LengthMm, double WidthMm);

    /// <summary>A place where a way ends, or leaves its floor.</summary>
    public sealed class Stop(Floor floor, XYZ at)
    {
        public readonly Floor Floor = floor;
        public readonly XYZ At = at;
        public int? Exit;
        public Climb? Climb;
        /// <summary>From here to the exit: how far, by what, and the place it leads to.</summary>
        public double Cost = double.MaxValue;
        public Stop? Next;
        public List<XYZ>? Line;
        public Climb? By;
    }

    public sealed class Floor(Level level)
    {
        public readonly Level Level = level;
        public double Z => Level.ProjectElevation;
        public readonly List<Stop> Stops = [];
        public ViewPlan? Plan;
        public List<Doorway>? Doors;
        public Gaps? Gaps;
    }

    public sealed record Part(Floor? Floor, List<XYZ> Line, Climb? Climb, bool Down);
    public sealed record Route(Room Room, IReadOnlyList<Part> Parts, double Length, double Inside, int Exit, string? Why = null);

    /// <summary>A person does not stand in the very corner, mm.</summary>
    public const double Aside = 300;
    /// <summary>Floors, landings and thresholds that differ by less are one floor, mm.</summary>
    const double Step = 600;
    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;

    readonly Work work;
    readonly Document doc;
    readonly Phase phase;
    readonly string at;
    readonly List<Floor> floors;
    readonly List<(Element? What, XYZ At, Level Level)> exits = [];
    readonly List<Climb> climbs = [];
    readonly List<Doorway> doors = [];
    readonly RouteAnalysisSettings settings;
    readonly Around around;
    readonly HashSet<ElementId> ignored;
    public double Low => Math.Round(settings.AnalysisZoneBottomOffset.Mm());
    public double High => Math.Round(settings.AnalysisZoneTopOffset.Mm());

    public Escape(Work work, Args a, JsonObject reply, List<Room> every)
    {
        (this.work, doc, phase, at) = (work, work.Doc, work.Stage.Phase, a.At);
        settings = RouteAnalysisSettings.GetRouteAnalysisSettings(doc);
        ignored = [.. settings.EnableIgnoredCategoryIds ? settings.GetIgnoredCategoryIds() : [], .. settings.GetExcludedCategoryIds()];
        around = new(work, null, null, reply);
        // Levels at one height are one floor: one plan shows all of it.
        floors = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().GroupBy(l => Math.Round(l.ProjectElevation.Mm() / 50)).Select(g => new Floor(g.OrderByDescending(l => every.Count(r => r.LevelId == l.Id)).First())).OrderBy(f => f.Z).ToList();
        Doors(reply);
        if (a.Has("exits") || a.Has("exit_points")) Asked(a, every);
        else Outer(reply);
        Stairs(reply);
    }

    static double Length(List<XYZ> line) => Enumerable.Range(1, line.Count - 1).Sum(i => line[i].DistanceTo(line[i - 1])).Mm();
    IEnumerable<Floor> At(double z) => floors.Where(f => Math.Abs(f.Z - z).Mm() <= Step);
    /// <summary>The floor that this is on; of two near ones the nearest.</summary>
    Floor? On(double z) => At(z).MinBy(f => Math.Abs(f.Z - z));

    void Doors(JsonObject reply)
    {
        var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
            .Where(d => d.SuperComponent is null && Stage.Stands(d, phase) && (d.DesignOption is null || d.DesignOption.IsPrimary)).ToList();
        var (read, odd) = (new Doorways(work), 0);
        read.Look(all);
        foreach (var door in all)
            try { doors.Add(read.Of(door)); }
            catch (Refusal r) when (r.Code == "not_supported") { odd++; }
        if (odd > 0) reply["doors_not_read"] = odd;
    }

    void Exit(Element? what, XYZ place, Level level)
    {
        var index = exits.Count;
        exits.Add((what, place, level));
        foreach (var floor in At(place.Z)) floor.Stops.Add(new(floor, new(place.X, place.Y, floor.Z)) { Exit = index });
    }

    Level LevelOf(Doorway door) => On(door.Middle.Z)?.Level ?? (Level)doc.GetElement(door.Door.LevelId);
    (Room? From, Room? To) Sides(Doorway door) => (door.Door.get_FromRoom(phase), door.Door.get_ToRoom(phase));

    void Asked(Args a, List<Room> every)
    {
        var names = a.Has("exits") ? a.Texts("exits").ToList() : [];
        for (int i = 0; i < names.Count; i++)
        {
            var where = $"{a.Where("exits")}[{i}]";
            var what = work.ById(names[i]) ?? work.ByUid(names[i]) ?? every.Where(r => Work.Same(r.Number, names[i])).ToList() switch { [var one] => one, [] => work.Find(names[i], typeof(Element), at: where), _ => throw new Refusal("ambiguous", $"There are several rooms with number '{names[i]}', name the uid", where) };
            switch (what)
            {
                case FamilyInstance door when doors.FirstOrDefault(d => d.Door.Id == door.Id) is { } known: Exit(door, known.Middle, LevelOf(known)); break;
                case Room room:
                    var into = doors.Where(d => Sides(d) is var (one, other) && one?.Id != other?.Id && (one?.Id == room.Id || other?.Id == room.Id)).ToList();
                    foreach (var door in into) Exit(room, door.Middle, room.Level);
                    if (into.Count == 0 && Heart.Of(room) is { } heart) Exit(room, new(heart.X, heart.Y, room.Level.ProjectElevation), room.Level);
                    break;
                case Stairs stairs:
                    foreach (var climb in Climbs(stairs)) foreach (var end in new[] { climb.Low, climb.High }) if (On(end.Z) is { } floor) Exit(stairs, end, floor.Level);
                    break;
                case null: throw new Refusal("not_found", $"'{names[i]}' is not in the model", where);
                default: throw new Refusal("wrong_category", $"'{work.Words(what)}' cannot be an exit: a door of this phase, a room or a stair is needed", where);
            }
        }
        foreach (var p in a.Has("exit_points") ? a.List("exit_points") : [])
        {
            var level = work.Get<Level>(p, "level");
            var place = p.Point("point_mm");
            Exit(null, new(place.X.Ft(), place.Y.Ft(), level.ProjectElevation), level);
        }
    }

    /// <summary>Doors with a room on one side only. Above the lowest floor that has such ones they lead to balconies and roofs more often than out.</summary>
    void Outer(JsonObject reply)
    {
        var outer = doors.Where(d => Sides(d) is var (one, other) && one is null != other is null && On(d.Middle.Z) is not null).ToList();
        if (outer.Count == 0) throw new Refusal("bad_args", "The model has no doors with a room on one side only, so it cannot be seen where the exit is. Name the exits: exits or exit_points", at);
        var lowest = outer.Min(d => On(d.Middle.Z)!.Z);
        foreach (var door in outer.Where(d => On(d.Middle.Z)!.Z == lowest)) Exit(door.Door, door.Middle, LevelOf(door));
        reply["exits_taken"] = $"Exits were not named: the doors with a room on one side only on level '{exits[0].Level.Name}' were taken"
            + (outer.Count > exits.Count ? $". There are such doors on other floors too, {outer.Count - exits.Count} of them: they are not counted as exits" : "");
    }

    void Stairs(JsonObject reply)
    {
        var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Stairs).WhereElementIsNotElementType().Where(s => Stage.Stands(s, phase) && (s.DesignOption is null || s.DesignOption.IsPrimary)).ToList();
        foreach (var stairs in all.OfType<Stairs>()) climbs.AddRange(Climbs(stairs));
        foreach (var climb in climbs)
            foreach (var end in new[] { climb.Low, climb.High })
                foreach (var floor in At(end.Z)) floor.Stops.Add(new(floor, new(end.X, end.Y, floor.Z)) { Climb = climb });
        // Stairs drawn by a sketch in old files tell nothing about their runs.
        if (all.Count(s => s is not Autodesk.Revit.DB.Architecture.Stairs) is > 0 and var old) reply["stairs_not_read"] = $"Stairs of the old kind that the path does not follow: {old}";
    }

    /// <summary>The stair on each of the floors where it stands, cut at the landings that lie on a floor.</summary>
    IEnumerable<Climb> Climbs(Stairs stairs)
    {
        StairShape shape;
        try { shape = new(stairs); }
        catch (Refusal r) when (r.Code == "not_supported") { yield break; }
        List<double> shifts = [0];
        if (doc.GetElement(stairs.MultistoryStairsId) is MultistoryStairs row)
        {
            var bases = row.GetStairsPlacementLevels(stairs).Select(doc.GetElement).Cast<Level>().Select(l => l.ProjectElevation).ToList();
            var own = bases.MinBy(z => Math.Abs(z - shape.Low));
            shifts = bases.Select(z => z - own).ToList();
        }
        foreach (var shift in shifts)
        {
            XYZ At(Way way, double ahead, double height) => way.Off(ahead, 0) + XYZ.BasisZ * (shape.Low + shift + height);
            var (begin, length, width) = (At(shape.Runs[0].Start, -Aside, shape.Runs[0].Run.BaseElevation), 0.0, double.MaxValue);
            for (int i = 0; i < shape.Runs.Count; i++)
            {
                var run = shape.Runs[i];
                length += Math.Sqrt(run.Length * run.Length + Math.Pow(run.Risers * run.Riser, 2));
                width = Math.Min(width, run.Width);
                var end = At(run.End, Aside, run.Run.TopElevation);
                var next = i + 1 < shape.Runs.Count ? shape.Runs[i + 1] : null;
                if (next is not null && On(end.Z) is null) { length += run.End.At.DistanceTo(next.Start.At).Mm(); continue; }
                yield return new(stairs, begin, end, length, width);
                if (next is not null) (begin, length, width) = (end, end.DistanceTo(At(next.Start, 0, run.Run.TopElevation)).Mm(), double.MaxValue);
            }
        }
    }

    // ---- ways on one floor ----

    List<XYZ>?[] Lines(Floor floor, XYZ to, List<XYZ> from)
    {
        if (from.Count == 0) return [];
        try
        {
            var found = PathOfTravel.FindShortestPaths(floor.Plan, [to], from);
            // Where there is no way, there is an empty row for that start. No rows at all are no answer.
            if (found.Count != from.Count) throw new Refusal("revit_refused", $"Revit did not calculate the paths on floor '{floor.Level.Name}': asked for {from.Count}, got {found.Count}. A restart of Revit helps", at);
            // Between places right beside each other, as where one flight ends and the next begins, Revit finds no way.
            return from.Select((p, i) => found[i].Count > 1 ? found[i].ToList() : p.DistanceTo(to).Mm() < 500 ? new List<XYZ> { p, to } : null).ToArray();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException e) { throw new Refusal("revit_refused", $"Revit does not calculate paths on floor '{floor.Level.Name}': {e.Message}", at); }
    }

    /// <summary>A plan on which all that is in the way of people is seen: cut at the top of the zone in which Revit looks for it.</summary>
    ViewPlan Drawn(Level level)
    {
        var plan = Scratch.Plan(doc, level.Id);
        if (plan.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } shown) shown.Set(phase.Id);
        using var range = plan.GetViewRange();
        range.SetLevelId(PlanViewPlane.TopClipPlane, PlanViewRange.Unlimited);
        range.SetOffset(PlanViewPlane.CutPlane, settings.AnalysisZoneTopOffset);
        plan.SetViewRange(range);
        return plan;
    }

    /// <summary>The corners of a room, a little inside, and its middle. The farthest place of a room is always one of its corners.</summary>
    static List<XYZ> Starts(Room room, double z)
    {
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var (found, up) = (new List<XYZ>(), XYZ.BasisZ * (room.Level.ProjectElevation + room.BaseOffset + 300.0.Ft()));
        foreach (var loop in room.GetBoundarySegments(options))
        {
            var points = loop.SelectMany(s => s.GetCurve().Tessellate().SkipLast(1)).Select(Plan.Down).ToList();
            for (int i = 0; i < points.Count; i++)
            {
                XYZ before = points[i] - points[(i + points.Count - 1) % points.Count], after = points[(i + 1) % points.Count] - points[i];
                if (before.GetLength() < 1e-3 || after.GetLength() < 1e-3) continue;
                (before, after) = (before.Normalize(), after.Normalize());
                if (before.DotProduct(after) > 0.95) continue;
                // As far from both walls. In a sharp corner that is far from the corner itself.
                var into = XYZ.BasisZ.CrossProduct(before) + XYZ.BasisZ.CrossProduct(after);
                if (into.GetLength() < 1e-3) continue;
                var far = Math.Min(2 * Aside.Ft() / into.GetLength(), 1000.0.Ft());
                // The loop may go either way round.
                foreach (var p in new[] { 1, -1 }.Select(sign => points[i] + into.Normalize() * (sign * far)))
                    if (room.IsPointInRoom(p + up)) { found.Add(p + XYZ.BasisZ * z); break; }
            }
        }
        // A round wall has many corners: enough of them stay.
        if (found.Count > 16) found = found.Where((_, i) => i % (found.Count / 16 + 1) == 0).ToList();
        if (Heart.Of(room) is { } heart) found.Add(new(heart.X, heart.Y, z));
        return found;
    }

    // ---- from the rooms out ----

    /// <param name="done">How many of the rooms there was time for.</param>
    public List<Route> From(List<Room> rooms, Stopwatch clock, out int done)
    {
        var (found, count) = (new List<Route>(), 0);
        if (rooms.Count == 0) { done = 0; return found; }
        // Nobody goes farther up or down than the rooms and the exits are.
        var heights = rooms.Select(r => r.Level.ProjectElevation).Concat(exits.Select(e => e.At.Z)).ToList();
        var used = floors.Where(f => f.Z >= heights.Min() - Step.Ft() && f.Z <= heights.Max() + Step.Ft() && (f.Stops.Count > 0 || rooms.Any(r => On(r.Level.ProjectElevation) == f))).ToList();
        work.Transact.Lend("Archi: egress paths", at, () => used.Select(f => (f.Plan = Drawn(f.Level)).Id).ToList(), () => count = Look(rooms, used, clock, found));
        done = count;
        return found;
    }

    int Look(List<Room> rooms, List<Floor> used, Stopwatch clock, List<Route> found)
    {
        Spread(used);
        var done = 0;
        foreach (var here in rooms.GroupBy(r => On(r.Level.ProjectElevation)!))
        {
            if (done > 0 && clock.Elapsed.TotalSeconds > Seconds) break;
            var starts = here.SelectMany(r => Starts(r, here.Key.Z).Select(p => (Room: r, P: p))).ToList();
            var best = new (double Cost, Stop? To, List<XYZ>? Line)[starts.Count];
            Array.Fill(best, (double.MaxValue, null, null));
            var touched = new HashSet<ElementId>();
            foreach (var stop in here.Key.Stops)
            {
                var lines = Lines(here.Key, stop.At, starts.Select(s => s.P).ToList());
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i] is not { } line) continue;
                    touched.Add(starts[i].Room.Id);
                    if (stop.Cost < double.MaxValue && Length(line) + stop.Cost is var cost && cost < best[i].Cost) best[i] = (cost, stop, line);
                }
            }
            foreach (var room in here)
            {
                done++;
                var far = Enumerable.Range(0, starts.Count).Where(i => starts[i].Room.Id == room.Id && best[i].To is not null).Select(i => best[i]).OrderByDescending(b => b.Cost).FirstOrDefault();
                found.Add(far.To is null ? new(room, [], 0, 0, 0, here.Key.Stops.Count == 0 ? "There is neither an exit nor a stair on the floor"
                    : touched.Contains(room.Id) ? "A stair can be reached, but there is no path from it to an exit" : "Revit found no path to an exit or to a stair of this floor: there is no door, or the passage is too narrow for it") : Joined(room, here.Key, far.To, far.Line!));
            }
        }
        return done;
    }

    /// <summary>How far every place is from its nearest exit, from the exits on: along floors, over stairs, and from one stair to the next that begins on the same landing.</summary>
    void Spread(List<Floor> used)
    {
        var (all, queue) = (used.SelectMany(f => f.Stops).ToList(), new PriorityQueue<Stop, double>());
        void Take(Stop s, double cost, Stop? next, List<XYZ>? line, Climb? by)
        {
            if (cost >= s.Cost - 1e-6) return;
            (s.Cost, s.Next, s.Line, s.By) = (cost, next, line, by);
            queue.Enqueue(s, cost);
        }
        foreach (var s in all.Where(s => s.Exit is not null)) Take(s, 0, null, null, null);
        while (queue.TryDequeue(out var here, out var cost))
        {
            if (cost > here.Cost) continue;
            var others = here.Floor.Stops.Where(s => s.Exit is null && s != here).ToList();
            var there = Lines(here.Floor, here.At, others.Select(s => s.At).ToList());
            for (int i = 0; i < there.Length; i++) if (there[i] is { } line) Take(others[i], cost + Length(line), here, line, null);
            if (here.Climb is not { } climb) continue;
            var up = Math.Abs(climb.Low.Z - here.Floor.Z) < Math.Abs(climb.High.Z - here.Floor.Z);
            var end = up ? climb.High : climb.Low;
            foreach (var other in all.Where(s => s.Climb == climb && s.Floor != here.Floor && Math.Abs(s.Floor.Z - end.Z).Mm() <= Step)) Take(other, cost + climb.LengthMm, here, null, climb);
            // A flight that ends on a landing between floors goes on by the next one.
            if (At(end.Z).Any()) continue;
            var (at, gone, seen) = (end, cost + climb.LengthMm, new HashSet<Climb> { climb });
            while (climbs.Where(c => !seen.Contains(c)).SelectMany(c => new[] { (C: c, Near: c.Low, Far: c.High), (C: c, Near: c.High, Far: c.Low) }).Where(c => Math.Abs(c.Near.Z - at.Z).Mm() <= 50 && c.Near.DistanceTo(at).Mm() <= 5000).OrderBy(c => c.Near.DistanceTo(at)).FirstOrDefault() is { C: not null } next)
            {
                seen.Add(next.C);
                gone += next.Near.DistanceTo(at).Mm() + next.C.LengthMm;
                at = next.Far;
                var whole = new Climb(climb.Stairs, climb.Low, at, gone - cost, Math.Min(climb.WidthMm, seen.Min(c => c.WidthMm)));
                foreach (var other in all.Where(s => s.Climb == next.C && Math.Abs(s.Floor.Z - at.Z).Mm() <= Step)) Take(other, gone, here, null, whole);
                if (At(at.Z).Any()) break;
            }
        }
    }

    Route Joined(Room room, Floor floor, Stop to, List<XYZ> line)
    {
        List<Part> parts = [new(floor, line, null, false)];
        var length = Length(line);
        var stop = to;
        while (stop.Next is { } next)
        {
            if (stop.Line is { } on) parts.Add(new(stop.Floor, on, null, false));
            else parts.Add(new(null, [new(stop.At.X, stop.At.Y, stop.Floor.Z), new(next.At.X, next.At.Y, next.Floor.Z)], stop.By, next.Floor.Z < stop.Floor.Z));
            stop = next;
        }
        return new(room, parts, length + to.Cost, Inside(room, line), stop.Exit!.Value);
    }

    /// <summary>How long the way goes in the room where it begins, up to its door.</summary>
    static double Inside(Room room, List<XYZ> line)
    {
        var (step, up, passed) = (100.0.Ft(), XYZ.BasisZ * (room.BaseOffset + 300.0.Ft()), 0.0);
        for (int i = 0; i + 1 < line.Count; i++)
        {
            var length = line[i].DistanceTo(line[i + 1]);
            for (double at = 0; at < length; at += step)
            {
                bool In(double share) => room.IsPointInRoom(line[i] + (line[i + 1] - line[i]) * share + up);
                if (In(Math.Min(1, (at + step) / length))) continue;
                var (inside, outside) = (at / length, Math.Min(1, (at + step) / length));
                for (int k = 0; k < 8; k++) (inside, outside) = (inside + outside) / 2 is var middle && In(middle) ? (middle, outside) : (inside, middle);
                return (passed + outside * length).Mm();
            }
            passed += length;
        }
        return passed.Mm();
    }

    // ---- what is on the way ----

    /// <summary>The doors that the line goes through, in their order, and how far from its beginning.</summary>
    IEnumerable<(Doorway Door, double At, bool? Along)> Through(Floor floor, List<XYZ> line)
    {
        floor.Doors ??= doors.Where(d => Math.Abs(d.Middle.Z - floor.Z).Mm() <= Step).ToList();
        var (passed, met) = (0.0, new List<(Doorway, double, bool?)>());
        for (int i = 0; i + 1 < line.Count; i++)
        {
            XYZ p = Plan.Down(line[i]), q = Plan.Down(line[i + 1]);
            var length = p.DistanceTo(q);
            if (length < 1e-6) continue;
            var way = (q - p) / length;
            // The way out ends right in its door.
            if (i + 2 == line.Count) q += way * 100.0.Ft();
            foreach (var d in floor.Doors)
            {
                double a = (p - d.Middle).DotProduct(d.Across), b = (q - d.Middle).DotProduct(d.Across);
                if (a > 0 == b > 0 || met.Any(m => m.Item1 == d)) continue;
                var place = p + (q - p) * (a / (a - b));
                if (Math.Abs((place - Plan.Down(d.Middle)).DotProduct(d.Along)) > d.Width / 2 + 100.0.Ft()) continue;
                var out_ = d.Across * (a < 0 ? 1 : -1);
                met.Add((d, passed + p.DistanceTo(place), d.Leaves.Count == 0 ? null : d.OpensTo(out_)));
            }
            passed += length;
        }
        return met.OrderBy(m => m.Item2);
    }

    public static JsonObject Told(Room room) => new() { ["number"] = room.Number, ["name"] = room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString(), ["level"] = room.Level.Name, ["uid"] = room.UniqueId };

    static JsonArray Two(XYZ p) => Draw.Array(Math.Round(p.X.Mm(), 1), Math.Round(p.Y.Mm(), 1));

    /// <summary>Doors, stairs and exits are named once each, and the ways point to them by number.</summary>
    public void Tell(List<Route> ways, int limit, bool whole, JsonObject reply)
    {
        var (doorsOn, stairsOn, out_) = (new List<(ElementId, bool?)>(), new List<Climb>(), new int[exits.Count]);
        JsonArray told = [], doorsTold = [], stairsTold = [];
        var users = new Dictionary<JsonNode, int>();
        int Index<T>(List<T> all, T one, JsonArray into, Func<JsonObject> tell)
        {
            var i = all.IndexOf(one);
            if (i < 0) { i = all.Count; all.Add(one); into.Add((JsonNode)tell()); }
            users[into[i]!] = users.GetValueOrDefault(into[i]!) + 1;
            return i;
        }
        foreach (var way in ways)
        {
            out_[way.Exit]++;
            var (row, parts, narrow) = (Told(way.Room), new JsonArray(), new List<(double Width, Func<JsonObject> Tell)>());
            JsonArray doorsHere = [], stairsHere = [];
            foreach (var part in way.Parts)
            {
                if (part.Climb is { } climb)
                {
                    string from = On(part.Line[0].Z)!.Level.Name, to = On(part.Line[1].Z)!.Level.Name;
                    var i = Index(stairsOn, climb, stairsTold, () => new() { ["stair"] = Thing.Told(climb.Stairs), ["between"] = new JsonArray(from, to), ["width_mm"] = Math.Round(climb.WidthMm, 1), ["length_mm"] = Math.Round(climb.LengthMm), ["height_mm"] = Math.Round(Math.Abs(climb.High.Z - climb.Low.Z).Mm(), 1) });
                    stairsHere.Add((JsonNode)i);
                    narrow.Add((climb.WidthMm, () => new() { ["what"] = "stair", ["stair"] = i }));
                    parts.Add((JsonNode)new JsonObject { ["stair"] = i, ["goes"] = part.Down ? "down" : "up", ["from"] = from, ["to"] = to, ["length_mm"] = Math.Round(climb.LengthMm) });
                    continue;
                }
                var (floor, on) = (part.Floor!, Through(part.Floor!, part.Line).ToList());
                foreach (var (door, _, along) in on)
                {
                    var i = Index(doorsOn, (door.Door.Id, along), doorsTold, () => new() { ["door"] = Thing.Told(door.Door), ["level"] = floor.Level.Name, ["width_mm"] = Math.Round(door.Width.Mm(), 1), ["height_mm"] = Math.Round(door.Height.Mm(), 1), ["opens"] = along switch { true => "along", false => "against", null => "unknown" } });
                    doorsHere.Add((JsonNode)i);
                    narrow.Add((door.Width.Mm(), () => new() { ["what"] = "door", ["door"] = i, ["at_mm"] = Two(door.Middle), ["level"] = floor.Level.Name }));
                }
                floor.Gaps ??= new(around, floor.Z + settings.AnalysisZoneBottomOffset, floor.Z + settings.AnalysisZoneTopOffset, e => e.Category is { } c && ignored.Contains(c.Id));
                // Before the corner of a room is left behind, its own walls are near on both sides.
                var start = ReferenceEquals(part, way.Parts[0]) ? 1000.0.Ft() : 0;
                if (told.Count < limit && floor.Gaps.Narrowest(part.Line, s => s < start || on.Any(d => Math.Abs(d.At - s) < 400.0.Ft())) is { } gap)
                    narrow.Add((gap.Width.Mm(), () => new() { ["what"] = "passage", ["at_mm"] = Two(gap.At), ["level"] = floor.Level.Name, ["between"] = new JsonArray(Thing.Told(gap.One.What, gap.One.Link), Thing.Told(gap.Other.What, gap.Other.Link)) }));
                parts.Add((JsonNode)new JsonObject { ["level"] = floor.Level.Name, ["length_mm"] = Math.Round(Length(part.Line)), ["from_mm"] = Two(part.Line[0]), ["to_mm"] = Two(part.Line[^1]) });
            }
            if (told.Count >= limit) continue;
            (row["length_mm"], row["to_door_mm"], row["exit"], row["doors"]) = (Math.Round(way.Length), Math.Round(way.Inside), way.Exit, doorsHere);
            if (stairsHere.Count > 0) row["stairs"] = stairsHere;
            if (narrow.Count > 0 && narrow.MinBy(n => n.Width) is var (width, tell)) { var o = new JsonObject { ["width_mm"] = Math.Round(width, 1) }; foreach (var (name, value) in tell()) o[name] = value?.DeepClone(); row["narrowest"] = o; }
            row["from_mm"] = Two(way.Parts[0].Line[0]);
            if (whole) row["parts"] = parts;
            told.Add((JsonNode)row);
        }
        foreach (var (node, n) in users) node["ways"] = n;
        reply["exits"] = new JsonArray(exits.Select((e, i) => { var o = new JsonObject { ["exit"] = e.What is Room r ? Told(r) : e.What is null ? null : Thing.Told(e.What), ["level"] = e.Level.Name, ["at_mm"] = Two(e.At), ["ways"] = out_[i] }; return (JsonNode)o; }).ToArray());
        (reply["doors"], reply["stairs"], reply["rooms"]) = (doorsTold, stairsTold, told);
    }
}
