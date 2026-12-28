using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The whole building in one look, as norms speak of it: rooms, doors, stairs, railings, edges that nothing guards, layers of what keeps the
/// warmth. It only measures: no norm is known here.
/// </summary>
sealed class BuildingCheck : CheckCommand
{
    public override string Name => "check.building";
    public override string Title => "Measure the whole building for codes: rooms and windows, doors, stairs, railings, open edges, ramps, layers of walls, roofs and floors. It only measures: comparing with the code is up to you";
    public override string Synonyms => "check model against codes, code compliance, standards control, measure the building, survey of the model, "
        + "building survey, code check, where there is no railing, open floor edges, room heights, stair widths, window sill heights";
    public override Field[] Fields => [];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (reply, took) = (new JsonObject(), new JsonObject());
        var site = new Site(work, reply);
        void Part(string name, Func<JsonArray> read)
        {
            var from = site.Clock.ElapsedMilliseconds;
            reply[name] = read();
            took[name] = site.Clock.ElapsedMilliseconds - from;
        }
        took["site"] = site.Clock.ElapsedMilliseconds;
        reply["phase"] = site.Phase.Name;
        reply["height_mm"] = site.Height();
        reply["soil_mm"] = Math.Round(site.Soil.Mm());
        reply["storeys"] = site.Storeys();
        reply["parking"] = site.All(BuiltInCategory.OST_Parking).OfType<FamilyInstance>().Count(p => p.SuperComponent is null);
        Part("doors", site.DoorsTold);
        var rooms = new Rooms(site);
        Part("rooms", rooms.Told);
        Part("stairs", site.StairsTold);
        Part("ramps", site.RampsTold);
        var falls = new Falls(site);
        Part("railings", falls.Railings);
        rooms.Guarded(falls);
        Part("edges", falls.Edges);
        Part("shells", new Shells(site).Told);
        reply["unread"] = site.Unread;
        reply["ms"] = took;
        return reply;
    }
}

/// <summary>A wall on the plan: the line of its middle, half of its thickness, and the heights between which it stands. Feet.</summary>
sealed record WallLine(Wall Wall, List<XYZ> Line, double Half, double Low, double High)
{
    // Asked thousands of times, and each of these is a call to Revit.
    public readonly bool Glazed = Wall.WallType.Kind == WallKind.Curtain;
    /// <summary>One that leans is elsewhere higher up: its line tells only where its foot is.</summary>
    public readonly bool Plumb = Wall.CrossSection == WallCrossSection.Vertical;
    readonly double left = Line.Min(p => p.X), right = Line.Max(p => p.X), front = Line.Min(p => p.Y), back = Line.Max(p => p.Y);

    /// <summary>False when the place is surely farther than this from the line.</summary>
    public bool Beside(XYZ p, double far) => p.X >= left - far && p.X <= right + far && p.Y >= front - far && p.Y <= back + far;
}

/// <summary>A door and the rooms on its two sides: on that where its family faces, and on the other.</summary>
sealed record Gate(Doorway Door, Chamber? Ahead, Chamber? Behind);

/// <summary>A building of one phase, read once and looked at from many sides. Heights and lengths are in feet.</summary>
sealed class Site
{
    /// <summary>One request must not hold Revit for long. What there was no time for is told.</summary>
    const int Seconds = 60;
    /// <summary>Levels, thresholds and finishes differ by so much and it is still the same floor.</summary>
    public static readonly double Little = 100.0.Ft();

    public readonly Work Work;
    public readonly Document Doc;
    public readonly Phase Phase;
    public readonly Stopwatch Clock = Stopwatch.StartNew();
    public readonly Around Around;
    public readonly List<Chamber> Chambers = [];
    public readonly List<Gate> Doors = [];
    public readonly List<WallLine> Walls = [];
    public readonly JsonArray Unread = [];
    /// <summary>How high the ground is about the building.</summary>
    public readonly double Soil;

    /// <summary>Floors, roofs and ceilings; stairs and ramps; the ground.</summary>
    readonly List<(Element Of, XYZ Min, XYZ Max)> slabs, steps, lands;
    readonly Dictionary<ElementId, Surface?> surfaces = [];

    public bool Late => Clock.Elapsed.TotalSeconds > Seconds;

    public Site(Work work, JsonObject reply)
    {
        (Work, Doc, Phase) = (work, work.Doc, work.Stage.Phase);
        var links = new FilteredElementCollector(Doc).OfClass(typeof(RevitLinkInstance)).ToList();
        // What stands in a linked file closes an edge as well as a thing of this one.
        Around = new(work, null, links.Count > 0 ? "" : null, reply);
        slabs = Boxes([BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_StructuralFoundation]);
        steps = Boxes([BuiltInCategory.OST_Stairs, BuiltInCategory.OST_Ramps]);
        lands = Boxes([BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Topography]);
        foreach (var wall in All(BuiltInCategory.OST_Walls).OfType<Wall>())
            // A stacked wall is met as the walls it is made of.
            if (!wall.IsStackedWall && wall.Location is LocationCurve { Curve: { IsBound: true } line } && wall.get_BoundingBox(null) is { } box)
                Walls.Add(new(wall, line.Tessellate().Select(Plan.Down).ToList(), wall.WallType.Kind == WallKind.Basic ? wall.Width / 2 : 50.0.Ft(), box.Min.Z, box.Max.Z));
        foreach (var link in links)
            Lost(link, "", "linked file: its rooms, walls and floors are not read here, check it separately");
        ReadRooms();
        Soil = Ground();
        foreach (var c in Chambers) c.Deep = c.Floor < Soil - ((c.Height ?? 2700.0.Ft()) / 2);
        ReadDoors();
    }

    /// <summary>What stands in the phase and in the primary options.</summary>
    public IEnumerable<Element> All(BuiltInCategory category) =>
        new FilteredElementCollector(Doc).OfCategory(category).WhereElementIsNotElementType().Where(e => Stage.Stands(e, Phase) && e.DesignOption is null or { IsPrimary: true });

    List<(Element, XYZ, XYZ)> Boxes(BuiltInCategory[] categories) =>
        categories.SelectMany(All).Select(e => (e, Box: e.get_BoundingBox(null))).Where(x => x.Box is not null).Select(x => (x.e, x.Box.Min, x.Box.Max)).ToList();

    public Surface? Of(Element e) => surfaces.TryGetValue(e.Id, out var known) ? known : surfaces[e.Id] = Surface.Of(e);

    /// <param name="what">What of it is not known, by the last word of the quantity; empty for all of it.</param>
    /// <param name="why">After ' | ' comes what is about this element alone: without it equal reasons are told in one line.</param>
    public void Lost(Element e, string what, string why) => Unread.Add((JsonNode)new JsonObject { ["id"] = e.Id.Value, ["name"] = Work.Words(e), ["what"] = what, ["why"] = why });

    /// <summary>One odd element does not stop the look at the others: it is told, with the reason.</summary>
    public void Try(Element e, string what, Action read)
    {
        try { read(); }
        catch (Refusal r) { Lost(e, what, r.Message); }
        catch (Autodesk.Revit.Exceptions.ApplicationException x) { Lost(e, what, "Revit did not allow reading: " + x.Message); }
    }

    // ---- what is over a place and under it ----

    IEnumerable<(double Z, Element Of)> Through(List<(Element Of, XYZ Min, XYZ Max)> all, XYZ p, double low, double high)
    {
        foreach (var (e, min, max) in all)
        {
            if (p.X < min.X || p.X > max.X || p.Y < min.Y || p.Y > max.Y || min.Z > high || max.Z < low || Of(e) is not { } surface) continue;
            foreach (var z in surface.Heights(p.X, p.Y))
                if (z >= low && z <= high) yield return (z, e);
        }
    }

    /// <summary>Where a plumb line goes through floors, roofs and ceilings, between two heights.</summary>
    public IEnumerable<(double Z, Element Of)> Through(XYZ p, double low, double high) => Through(slabs, p, low, high);

    /// <summary>The highest thing under a place on which one can stand, or fall: a floor, a roof, a step, the ground.</summary>
    public (double Z, Element? Of) Under(XYZ p, double z)
    {
        // Often nobody has cut the ground out where the house stands.
        var within = Chambers.Any(c => c.Holds(p));
        var all = Through(slabs, p, -1e4, z).Where(x => x.Of is not Ceiling).Concat(Through(steps, p, -1e4, z)).Concat(within ? [] : Through(lands, p, -1e4, z)).ToList();
        var (at, of) = all.Count > 0 ? all.MaxBy(x => x.Z) : (double.MinValue, null!);
        return !within && at < Math.Min(Soil, z) ? (Math.Min(Soil, z), null) : at == double.MinValue ? (z, null) : (at, of);
    }

    /// <summary>The room at this place; of those that reach there the one with the highest floor.</summary>
    public Chamber? At(XYZ p, double z) => Chambers.Where(c => c.Floor <= z + Little && z <= c.Top && c.Holds(p)).MaxBy(c => c.Floor);

    /// <summary>The place is in the body of a wall.</summary>
    public bool Inside(XYZ p, double z) => Walls.Any(w => z > w.Low && z < w.High && w.Beside(p, w.Half)
        && Enumerable.Range(0, w.Line.Count - 1).Any(i => Plan.Nearest(w.Line[i], w.Line[i + 1], Plan.Down(p)).DistanceTo(Plan.Down(p)) <= w.Half));

    /// <summary>The walls that a straight way goes through at this height, the nearest first: where it comes in and where it leaves.</summary>
    public List<(double From, double To, WallLine Wall)> Along(XYZ p, XYZ way, double z, double far)
    {
        var found = new List<(double From, double To, WallLine Wall)>();
        foreach (var w in Walls)
        {
            if (z < w.Low || z > w.High) continue;
            for (int i = 0; i + 1 < w.Line.Count; i++)
            {
                double ax = w.Line[i].X - p.X, ay = w.Line[i].Y - p.Y, bx = w.Line[i + 1].X - p.X, by = w.Line[i + 1].Y - p.Y;
                double one = way.X * ay - way.Y * ax, other = way.X * by - way.Y * bx, length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                // Almost along the wall it is told by the walls across.
                if (one > 0 == other > 0 || Math.Abs(one - other) < 0.2 * length) continue;
                var share = one / (one - other);
                double at = (ax + (bx - ax) * share) * way.X + (ay + (by - ay) * share) * way.Y, half = w.Half * length / Math.Abs(one - other);
                if (at + half >= 0 && at - half <= far) { found.Add((at - half, at + half, w)); break; }
            }
        }
        return [.. found.OrderBy(f => f.From)];
    }

    /// <summary>The open air: nothing covers the place, or there are no walls all around it.</summary>
    public bool Outside(XYZ p, double z)
    {
        if (!Through(p, z, 1e4).Any()) return true;
        const int Ways = 16;
        var shut = Enumerable.Range(0, Ways).Select(i => (i + 0.5) * 2 * Math.PI / Ways).Count(a => Along(p, new(Math.Cos(a), Math.Sin(a), 0), z, 30_000.0.Ft()).Count > 0);
        return shut < Ways - 1;
    }

    // ---- the building as a whole ----

    void ReadRooms()
    {
        var all = new FilteredElementCollector(Doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => Stage.Of(r)?.Id == Phase.Id && r.Location is not null).ToList();
        foreach (var room in all.OrderBy(r => r.Level?.ProjectElevation ?? 0))
            if (room.Area <= 0) Lost(room, "", "the room is not enclosed or is a second one in the same place: it has no sizes");
            else if (Late) { Lost(room, "", "there was not enough time to read all the rooms"); }
            else Try(room, "", () =>
            {
                try { Chambers.Add(new(this, room)); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("revit_refused", "the room boundary does not form a figure: it touches or intersects itself"); }
            });
    }

    /// <summary>
    /// By the terrain around the building. Without one the first storey stands at the zero of the project, as everybody draws it; when no
    /// storey is near the zero, it is the lowest one.
    /// </summary>
    double Ground()
    {
        if (Chambers.Count == 0) return 0;
        XYZ low = new(Chambers.Min(c => c.Ground.Min.X), Chambers.Min(c => c.Ground.Min.Y), 0), high = new(Chambers.Max(c => c.Ground.Max.X), Chambers.Max(c => c.Ground.Max.Y), 0);
        const int Sides = 24;
        var (middle, far) = ((low + high) / 2, (high - low).GetLength() / 2 + 2000.0.Ft());
        var around = Enumerable.Range(0, Sides).Select(i => i * 2 * Math.PI / Sides).Select(a => middle + new XYZ(Math.Cos(a), Math.Sin(a), 0) * far);
        var there = around.SelectMany(p => Through(lands, p, -1e4, 1e4).Select(x => x.Z).DefaultIfEmpty(double.MinValue).Max() is var z && z > double.MinValue ? new[] { z } : []).Order().ToList();
        if (there.Count > Sides / 3) return there[there.Count / 2];
        var floors = Chambers.Select(c => c.Room.Level.ProjectElevation).Distinct().ToList();
        return floors.Any(z => Math.Abs(z).Mm() <= 1500) ? 0 : floors.Min();
    }

    /// <summary>From the ground to the eaves, or to the top of the walls of the last storey when the roof is flat, mm.</summary>
    public double? Height()
    {
        if (Chambers.Where(c => !c.Deep).MaxBy(c => c.Floor) is not { } last) return null;
        var walls = Walls.Where(w => w.Low <= last.Floor + 1000.0.Ft() && w.High >= last.Floor + 1000.0.Ft()).Select(w => w.High).Order().ToList();
        var eaves = slabs.Where(s => s.Of is RoofBase && s.Max.Z > last.Floor + 1000.0.Ft() && s.Max.Z - s.Min.Z > 1000.0.Ft()).Select(s => s.Min.Z).DefaultIfEmpty(double.MaxValue).Min();
        var top = Math.Min(eaves, walls.Count > 0 ? walls[walls.Count / 2] : double.MaxValue);
        return top == double.MaxValue ? null : Math.Round((top - Soil).Mm());
    }

    public JsonArray Storeys() => new(Chambers.GroupBy(c => c.Room.LevelId).OrderBy(g => g.First().Room.Level.ProjectElevation).Select(g => (JsonNode)new JsonObject
    {
        ["name"] = g.First().Room.Level.Name, ["elevation_mm"] = g.First().Room.Level.ProjectElevation.Mm(), ["below_ground"] = g.Count(c => c.Deep) * 2 > g.Count(), ["rooms"] = g.Count(),
    }).ToArray());

    // ---- doors ----

    void ReadDoors()
    {
        var all = All(BuiltInCategory.OST_Doors).OfType<FamilyInstance>().Where(d => d.SuperComponent is null).ToList();
        var read = new Doorways(Work);
        read.Look(all);
        foreach (var d in all)
            Try(d, "", () =>
            {
                var door = read.Of(d);
                var half = d.Host is Wall { WallType.Kind: WallKind.Basic } wall ? wall.Width / 2 : 100.0.Ft();
                // Revit itself tells the rooms by a point of the family, and for many families it is not set.
                Chamber? Side(int sign) =>
                    Enumerable.Range(1, 4).Select(i => At(door.Middle + door.Across * (sign * (half + i * Little)), door.Middle.Z + 300.0.Ft())).FirstOrDefault(c => c is not null);
                Doors.Add(new(door, Side(1), Side(-1)));
            });
    }

    public JsonArray DoorsTold() => new(Doors.Select(way =>
    {
        var (door, ahead, behind) = way;
        var o = new JsonObject
        {
            ["id"] = door.Door.Id.Value, ["name"] = door.Door.Symbol.FamilyName + ": " + door.Door.Name,
            ["level"] = (Doc.GetElement(door.Door.LevelId) as Level)?.Name ?? ahead?.Room.Level.Name ?? behind?.Room.Level.Name ?? "",
            ["rooms"] = new JsonArray(ahead?.Room.Id.Value, behind?.Room.Id.Value),
            ["width_mm"] = Math.Round(door.Width.Mm(), 1), ["height_mm"] = Math.Round(door.Height.Mm(), 1), ["leaves"] = door.Leaves.Count,
        };
        if (door.Leaves.Count > 0) o["leaf_mm"] = Math.Round(door.Leaves.Sum(l => l.Width).Mm(), 1);
        if (door.OpensTo(door.Across) != door.OpensTo(-door.Across)) o["into"] = door.OpensTo(door.Across) ? 0 : 1;
        return (JsonNode)o;
    }).ToArray());

    // ---- stairs and ramps ----

    public JsonArray StairsTold()
    {
        var told = new JsonArray();
        foreach (var e in All(BuiltInCategory.OST_Stairs))
        {
            if (e is not Stairs stairs) { Lost(e, "", "an old-style stair drawn by sketch: it has no separate runs and steps"); continue; }
            Try(e, "", () =>
            {
                var shape = new StairShape(stairs);
                double top = shape.Low + shape.Runs[^1].Run.TopElevation;
                // The rooms are looked for under the first steps and over the last ones: in between the stair is often over one room and under another.
                Chamber? Near(Flight run, double share, double level) => At(run.On(run.Length * share).At, shape.Low + level + 300.0.Ft());
                var rooms = shape.Runs.SelectMany(r => new[] { Near(r, 0.25, r.Run.BaseElevation), Near(r, 0.75, r.Run.TopElevation) }).OfType<Chamber>().DistinctBy(c => c.Room.Id).ToList();
                var middle = shape.Runs[shape.Runs.Count / 2];
                var o = new JsonObject
                {
                    ["id"] = e.Id.Value, ["name"] = e.Name, ["rise_mm"] = Math.Round((top - shape.Low - shape.Runs[0].Run.BaseElevation).Mm(), 1),
                    ["rooms"] = new JsonArray(rooms.Select(c => (JsonNode)c.Room.Id.Value).ToArray()),
                    ["outside"] = rooms.Count == 0 && Outside(middle.On(middle.Length / 2).At, top + 1000.0.Ft()), ["below_ground"] = shape.Low < Soil - 1200.0.Ft(),
                    ["flights"] = new JsonArray(shape.Runs.Select(r => (JsonNode)new JsonObject
                    {
                        ["id"] = r.Run.Id.Value, ["risers"] = r.Risers, ["riser_mm"] = r.Riser, ["tread_mm"] = r.Tread, ["width_mm"] = Math.Round(r.Width, 1),
                    }).ToArray()),
                };
                // From one run straight into the next.
                var straight = shape.Runs.Zip(shape.Runs.Skip(1)).Where(p => p.First.End.Along.DotProduct(p.Second.Start.Along) > 0.95)
                    .Select(p => p.First.End.To(p.Second.Start.At).Ahead).Where(l => l > 1).ToList();
                if (straight.Count > 0) o["landing_mm"] = Math.Round(straight.Min(), 1);
                var over = Late ? null : Headroom.Of(shape);
                if (over is null) Lost(e, "headroom", "there was not enough time for the headroom");
                // Three metres over the steps there is nothing: that is as far as it looks.
                else if (over.Count == 0) o["headroom_mm"] = 3000;
                else if (over[0] is { Across: { } part } bar) Lost(e, "headroom", $"'{Work.Words(bar.Under)}' [{bar.Under.Id.Value}] stands across the way ({part})");
                else if (over[0].Mm is { } least) o["headroom_mm"] = Math.Round(least, 1);
                else Lost(e, "headroom", $"Revit did not compute the headroom under one of the elements | '{Work.Words(over[0].Under)}' [{over[0].Under.Id.Value}]");
                told.Add((JsonNode)o);
            });
        }
        return told;
    }

    public JsonArray RampsTold()
    {
        var told = new JsonArray();
        foreach (var e in All(BuiltInCategory.OST_Ramps)) Lost(e, "", "a ramp made with the Revit 'Ramp' tool: it does not show slope and width");
        foreach (var floor in All(BuiltInCategory.OST_Floors).OfType<Floor>().Where(RampKind.Marked))
            Try(floor, "", () =>
            {
                var shape = RampShape.Of(floor);
                told.Add((JsonNode)new JsonObject
                {
                    ["id"] = floor.Id.Value, ["name"] = Work.Words(floor), ["rise_mm"] = Math.Round(shape.Height, 1),
                    ["slope_percent"] = Math.Round(100 * shape.Runs.Max(r => r.Rise / r.Length), 2), ["width_mm"] = Math.Round(shape.Width, 1),
                });
            });
        return told;
    }
}
