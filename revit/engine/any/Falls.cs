using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>A piece of a railing from corner to corner: where its foot goes, and how high over it the railing comes. A curved one goes by its chords. Feet.</summary>
sealed class Rail
{
    readonly List<(XYZ From, XYZ Way, double Climb, double Start, double Length)> parts = [];
    public readonly double High, Length;

    public Rail(IReadOnlyList<XYZ> foot, double high)
    {
        High = high;
        for (int i = 0; i + 1 < foot.Count; i++)
        {
            var flat = Plan.Down(foot[i + 1] - foot[i]);
            if (flat.GetLength() is var length && length < 1e-3) continue;
            parts.Add((foot[i], flat / length, (foot[i + 1].Z - foot[i].Z) / length, Length, length));
            Length += length;
        }
    }

    /// <summary>The place of the foot at so much of the length, and the way it goes there.</summary>
    public (XYZ Foot, XYZ Way) At(double along)
    {
        var part = parts.Last(p => p.Start <= along || p.Start == 0);
        return (part.From + (part.Way + XYZ.BasisZ * part.Climb) * (along - part.Start), part.Way);
    }

    /// <summary>The place of the foot that is the nearest on the plan: how far along it is, how far from it the point is, and how high the foot goes there.</summary>
    /// <param name="on">Both ends go straight on for what stands beyond them.</param>
    public (double At, double Off, double Foot) Nearest(XYZ p, bool on = false)
    {
        var best = (At: 0.0, Off: double.MaxValue, Foot: 0.0);
        for (int i = 0; i < parts.Count; i++)
        {
            var (from, way, climb, start, length) = parts[i];
            double x = p.X - from.X, y = p.Y - from.Y, at = x * way.X + y * way.Y;
            at = Math.Clamp(at, on && i == 0 ? Math.Min(at, 0) : 0, on && i == parts.Count - 1 ? Math.Max(at, length) : length);
            var off = Math.Sqrt(Math.Pow(x - way.X * at, 2) + Math.Pow(y - way.Y * at, 2));
            if (off < best.Off) best = (start + at, off, from.Z + climb * at);
        }
        return best;
    }

    public double Climb => parts.Max(p => Math.Abs(p.Climb));

    /// <summary>How high its foot is where a straight way on the plan goes across it; null where it does not.</summary>
    public double? Across(XYZ from, XYZ way, double far)
    {
        foreach (var p in parts)
        {
            double x = p.From.X - from.X, y = p.From.Y - from.Y, turn = way.X * p.Way.Y - way.Y * p.Way.X;
            if (Math.Abs(turn) < 0.2) continue;
            double ahead = (x * p.Way.Y - y * p.Way.X) / turn, along = (x * way.Y - y * way.X) / turn;
            if (ahead >= 0 && ahead <= far && along >= 0 && along <= p.Length) return p.From.Z + p.Climb * along;
        }
        return null;
    }

    /// <summary>The upright space at it from its foot to its top, part by part, with how far along a point in it is.</summary>
    public IEnumerable<(Cell Cell, Func<XYZ, double> Along)> Space(double aside) => parts.Select(p =>
    {
        var (from, to, side) = (Plan.Down(p.From), Plan.Down(p.From + p.Way * p.Length), XYZ.BasisZ.CrossProduct(p.Way) * aside);
        return (new Cell([from - side, to - side, to + side, from + side], p.From, 0, High, XYZ.BasisZ - p.Way * p.Climb), (Func<XYZ, double>)(q => p.Start + Plan.Down(q - p.From).DotProduct(p.Way)));
    });
}

/// <summary>What keeps people from falling, and where nothing does.</summary>
sealed class Falls(Site site)
{
    /// <summary>A railing or a wall so near to an edge is at the edge.</summary>
    static readonly double Near = 350.0.Ft();
    /// <summary>A railing between the people and the edge may stand farther back: nobody walks on such a strip behind it.</summary>
    static readonly double Strip = 600.0.Ft();
    /// <summary>A lower step down is a step and not an edge. Which one has to be guarded is for a norm to say.</summary>
    static readonly double Least = 300.0.Ft();

    /// <summary>What is lower guards nothing, and what is higher is a wall and no railing.</summary>
    static readonly double Low = 300.0.Ft(), High = 1500.0.Ft();
    /// <summary>Higher over the floor of the room one comes only by a stair or through a door: without them it is the top of a cupboard or of a shaft.</summary>
    static readonly double Podium = 1500.0.Ft();
    /// <summary>So near to a wall a rail is there to hold on to.</summary>
    static readonly double Hand = 250.0.Ft();

    /// <summary>What stands farther aside is no infill: over the well of a stair goes the railing of the next run.</summary>
    static readonly double Aside = 150.0.Ft();
    /// <summary>Where a railing is closed is found for every so much of its height.</summary>
    static readonly double Step = 20.0.Ft();
    /// <summary>A wider opening is looked at once more, with all that stands near.</summary>
    static readonly double Narrow = 100.0.Ft();

    /// <summary>Along the railing it is closed from here to there, and what closes it goes from this height to that: a part of the railing, or of what stands near.</summary>
    readonly record struct Shut(double From, double To, double Low, double High, bool Own);

    readonly List<Rail> rails = [];
    readonly JsonArray railings = [];
    /// <summary>The infill of a type repeats; when there are very many railings the later ones are told by an earlier one of their type.</summary>
    readonly Dictionary<(ElementId, double), (double Upright, double Level)> known = [];
    /// <summary>Walls that are told by their line on the plan. Those that lean, and those made on a face, which have no line, are met by their bodies.</summary>
    readonly HashSet<ElementId> plumb = [.. site.Walls.Where(w => w.Plumb).Select(w => w.Wall.Id)];

    // ---- railings ----

    public JsonArray Railings()
    {
        foreach (var rail in site.All(BuiltInCategory.OST_StairsRailing).OfType<Railing>()) site.Try(rail, "", () => { if (Told(rail) is { } told) railings.Add((JsonNode)told); });
        return railings;
    }

    /// <summary>Null for what is made with the same tool and guards nothing: lines on the ground, handrails along a wall.</summary>
    JsonObject? Told(Railing rail)
    {
        var (host, stair) = (rail.HasHost ? site.Doc.GetElement(rail.HostId) : null, RailingKind.StairOf(rail));
        var o = new JsonObject
        {
            ["id"] = rail.Id.Value, ["name"] = rail.Name, ["level"] = (site.Doc.GetElement(rail.LevelId) as Level)?.Name ?? "",
            ["on"] = stair is not null ? "stair" : host is RoofBase ? "roof" : host?.Category?.BuiltInCategory == BuiltInCategory.OST_Ramps || host is Floor f && RampKind.Marked(f) ? "ramp" : "floor",
        };
        if (stair is not null) o["stair"] = stair.Id.Value;
        // The points of its bodies are asked only where there is no top rail to tell the line and the height.
        List<List<XYZ>> solids = site.Doc.GetElement(rail.TopRail) is not TopRail
            ? Plan.Bodies(rail).Select(b => b.Edges.Cast<Edge>().SelectMany(e => e.Tessellate()).ToList()).Where(p => p.Count > 0).ToList() : [];
        var pieces = Pieces(rail, stair, solids);
        rails.AddRange(pieces);
        if (pieces.Count == 0 && solids.Count > 0 && solids.Max(s => s.Max(p => p.Z)) - solids.Min(s => s.Min(p => p.Z)) > Low && !Mounted(solids))
            site.Lost(rail, "", "the railing has no top rail: height and gap cannot be measured");
        pieces.RemoveAll(Mounted);
        if (pieces.Count == 0) return null;
        // Before the first step and after the last one, and where it turns, a rail goes at another height for a little: the usual one is told.
        var over = pieces.Select(p => (p.Length, Stands: stair is null ? Stands(p) : (p.High, Drop: 0))).OrderBy(p => p.Stands.High).ToList();
        var half = over.Sum(p => p.Length) / 2;
        o["height_mm"] = Math.Round(over.First(p => (half -= p.Length) <= 0).Stands.High.Mm(), 1);
        double Rise(StairShape of) => of.Runs[^1].Run.TopElevation - of.Runs[0].Run.BaseElevation;
        // Before the first step a rail goes on over the floor, and there nobody falls through it. In the middle of a wide stair one only holds on to it.
        var guarding = pieces.Where(p => Drops(p) != false).ToList();
        o["drop_mm"] = Math.Round((stair is null ? over.Max(p => p.Stands.Drop) : guarding.Count > 0 ? Rise(new(stair)) : 0).Mm(), 1);

        var longest = pieces.MaxBy(p => p.Length)!;
        if (guarding.Count > 0)
        {
            var key = (rail.GetTypeId(), Math.Round(longest.Climb, 2));
            if (site.Late && known.TryGetValue(key, out var same)) Infill(same.Upright, same.Level);
            else if (Bodies(rail).ToList() is { Count: > 0 } own)
            {
                var near = new Lazy<List<Surface>>(() => Beside(rail, guarding));
                var gaps = guarding.Select(p => Gaps(p, own, near)).ToList();
                Infill(gaps.Max(g => g.Upright), gaps.Max(g => g.Level));
            }
            else site.Lost(rail, "gap", "the railing has no solids");
            void Infill(double upright, double level) => (o["gap_mm"], o["gap_level_mm"], known[key]) = (Math.Round(upright.Mm(), 1), Math.Round(level.Mm(), 1), (upright, level));
        }

        var (middle, way) = longest.At(longest.Length / 2);
        o["rooms"] = new JsonArray(new[] { 1, -1 }.Select(s => (JsonNode?)site.At(middle + XYZ.BasisZ.CrossProduct(way) * (s * Near), middle.Z + Least)?.Room.Id.Value).ToArray());
        return o;
    }

    /// <summary>A handrail: a wall goes right behind it, and nobody falls through that. In an opening of the wall it is a railing again.</summary>
    bool Mounted(Rail piece) => Enumerable.Range(0, 5).Select(i => piece.At(piece.Length * (i + 0.5) / 5)).Count(x => Backed(x.Foot + XYZ.BasisZ * (piece.High - Site.Little), x.Way)) >= 4;

    /// <summary>The same for one without a top rail: all of it is at a wall.</summary>
    bool Mounted(List<List<XYZ>> solids)
    {
        var all = solids.SelectMany(s => s).ToList();
        var some = all.Where((_, i) => i % (all.Count / 60 + 1) == 0).ToList();
        return some.Count(p => Backed(p, null)) * 10 >= some.Count * 9;
    }

    /// <summary>The body of a wall is beside this place, and goes the same way. Glass is no wall here.</summary>
    bool Backed(XYZ p, XYZ? way) => site.Walls.Any(w => !w.Glazed && p.Z > w.Low && p.Z < w.High && w.Beside(p, w.Half + Hand) && Enumerable.Range(0, w.Line.Count - 1).Any(i =>
        Plan.Nearest(w.Line[i], w.Line[i + 1], Plan.Down(p)) is var at && at.DistanceTo(Plan.Down(p)) <= w.Half + Hand
        && (way is null || Math.Abs((w.Line[i + 1] - w.Line[i]).Normalize().DotProduct(way)) > 0.9) && site.Of(w.Wall)?.Holds(at + XYZ.BasisZ * p.Z) == true));

    /// <summary>A railing goes by this place, and it comes up to the hands of the one who stands on this floor.</summary>
    public bool Guards(XYZ at, double floor, double reach) => rails.Any(r => r.Nearest(at) is var (_, off, foot) && off <= reach && Reaches(foot + r.High - floor));
    static bool Reaches(double high) => high >= Low && high <= High + Low;

    bool Guards(Spot s) => Guards(s.At, s.At.Z, Near) || rails.Any(r => r.Across(s.At, -s.Out, Strip) is { } foot && Reaches(foot + r.High - s.At.Z));

    /// <summary>The railing with its rails and with what holds them, which are elements of their own: in some types those are all of its posts.</summary>
    IEnumerable<Surface> Bodies(Railing rail)
    {
        var rails = rail.GetHandRails().Append(rail.TopRail).Select(rail.Document.GetElement).OfType<ContinuousRail>().ToList();
        return rails.SelectMany(r => r.GetSupports()).Select(rail.Document.GetElement).OfType<Element>().Concat(rails).Prepend(rail).Select(site.Around.Of).OfType<Surface>();
    }

    /// <summary>By the top rail, and without one by the line of the railing and the top of its bodies.</summary>
    List<Rail> Pieces(Railing rail, Stairs? stair, List<List<XYZ>> solids)
    {
        // The same parts of the line, in the same order, as those whose heights are told.
        static IEnumerable<Curve> Long(IEnumerable<Curve> line) => line.Where(c => Plan.Down(c.GetEndPoint(1) - c.GetEndPoint(0)).GetLength().Mm() >= 200);
        if (site.Doc.GetElement(rail.TopRail) is TopRail top)
            return Long(top.GetPath()).Zip(RailingKind.Heights(rail))
                .Select(x => (Line: x.First, High: x.Second is { } high && (stair is null || high <= High + Low) ? high : Over(x.First.Evaluate(0.5, true)) ?? x.Second ?? 0)).Where(x => x.High >= Low)
                .Select(x => new Rail(x.Line.Tessellate().Select(p => p - XYZ.BasisZ * x.High).ToList(), x.High)).ToList();
        if (stair is not null || solids.Count == 0) return [];
        var foot = solids.Min(s => s.Min(p => p.Z));
        var tall = solids.Max(s => s.Max(p => p.Z)) - foot;
        return tall < Low ? [] : Long(rail.GetPath()).Select(c => new Rail(c.Tessellate().Select(p => Plan.Down(p) + XYZ.BasisZ * foot).ToList(), tall)).ToList();
    }

    /// <summary>The railing of a stair goes on over the floor behind its last step: there its height is over that floor. Aside of it there may be a step, so right under it comes first.</summary>
    double? Over(XYZ top) => new[] { XYZ.Zero, XYZ.BasisX, -XYZ.BasisX, XYZ.BasisY, -XYZ.BasisY }.Select(way => site.Under(top + way * Site.Little, top.Z - Low))
        .Where(u => u.Of is not null).Select(u => (double?)(top.Z - u.Z)).FirstOrDefault(high => high <= High + Low);

    /// <summary>On one side of it the floor is lower than on the other. The well of a stair may be narrow. Null where on a side there is no floor to be seen.</summary>
    bool? Drops(Rail piece)
    {
        var seen = true;
        foreach (var x in new[] { 0.2, 0.5, 0.8 }.Select(k => piece.At(piece.Length * k)))
            foreach (var far in new[] { Aside, Near })
            {
                var (top, across) = (x.Foot.Z + piece.High, XYZ.BasisZ.CrossProduct(x.Way) * far);
                var (one, other) = (site.Under(x.Foot + across, top).Z, site.Under(x.Foot - across, top).Z);
                if (one == top || other == top) seen = false;
                else if (Math.Abs(one - other) >= Least) return true;
            }
        return seen ? false : null;
    }

    /// <summary>What the railing itself leaves open another one may close, and so may a low wall, a column or a step; a window may be open.</summary>
    List<Surface> Beside(Railing rail, List<Rail> pieces) => site.Around.NearAny(pieces.SelectMany(p => p.Space(Aside)).Select(s => (s.Cell.Min, s.Cell.Max)).ToList())
        .Where(t => (t.Link is not null || t.Element.Id != rail.Id) && t.Element.Category?.BuiltInCategory is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows))
        .SelectMany(t => t is { Link: null, Element: Railing other } ? Bodies(other) : [t.Surface]).ToList();

    /// <summary>
    /// The widest openings of a piece, between its upright members and between its level ones. Everything that is at the railing is laid on one
    /// plane, along its line and up from its foot, and in every band of the height it is told where it is closed: so a turned baluster is as
    /// thin as its neck, a post stands on a wide foot, and a brace leans.
    /// </summary>
    static (double Upright, double Level) Gaps(Rail piece, List<Surface> own, Lazy<List<Surface>> near)
    {
        var bands = Enumerable.Range(0, Math.Max(1, (int)Math.Ceiling(piece.High / Step))).Select(_ => new List<Shut>()).ToArray();
        void Close(List<Surface> things, bool own)
        {
            foreach (var (cell, along) in piece.Space(Aside))
                foreach (var part in things.SelectMany(t => t.Parts(cell)))
                    Lay(part.Select(p => (along(p), cell.Rise(p))).ToList(), own, bands);
        }
        Close(own, true);
        var gap = Widest(bands, piece);
        if (Math.Max(gap.Upright, gap.Level) <= Narrow || near.Value.Count == 0) return gap;
        Close(near.Value, false);
        return Widest(bands, piece);
    }

    /// <summary>
    /// The widest rectangles that nothing goes through, by the smaller side. Higher than wide they are between upright members, and wider than
    /// high between level ones; so is what is left under the lowest one, over the floor or over a step, however near to each other the posts are.
    /// </summary>
    static (double Upright, double Level) Widest(List<Shut>[] bands, Rail piece)
    {
        var free = bands.Select(b => Free(b, piece.Length)).ToArray();
        var (upright, level) = (0.0, 0.0);
        for (int low = 0; low < free.Length; low++)
        {
            var open = free[low];
            for (int high = low; high < free.Length; high++)
            {
                if (high > low) open = Both(open, free[high]);
                // Higher up it is only narrower.
                if (open.All(o => o.To - o.From <= Math.Min(upright, level))) break;
                var tall = Math.Min(piece.High, (high + 1) * Step) - low * Step;
                foreach (var (from, to) in open)
                    if (to - from <= tall && (tall > Low || to - from <= upright || low > 0 && Here(low - 1, from, to).Any(s => s.Own))) upright = Math.Max(upright, to - from);
                    else if (tall + 2 * Step > level && !Goes(low - 1, from, to) && !Goes(high + 1, from, to))
                        level = Math.Max(level, Math.Min(to - from, Over(high, from, to) - Under(low, from, to)));
            }
        }
        return (upright, level);

        // A part of a higher opening is no opening of its own.
        bool Goes(int band, double from, double to) => band >= 0 && band < free.Length && free[band].Any(f => f.From <= from && f.To >= to);
        IEnumerable<Shut> Here(int band, double from, double to) => bands[band].Where(s => s.From < to && s.To > from);
        double Under(int low, double from, double to) => low == 0 ? 0 : Here(low - 1, from, to).Select(s => s.High).DefaultIfEmpty((low - 1) * Step).Max();
        double Over(int high, double from, double to) => high == free.Length - 1 ? piece.High : Here(high + 1, from, to).Select(s => s.Low).DefaultIfEmpty((high + 2) * Step).Min();
    }

    /// <summary>Tells every band that a flat part comes into where it is closed by it.</summary>
    static void Lay(List<(double At, double High)> part, bool own, List<Shut>[] bands)
    {
        for (int b = Math.Max(0, (int)(part.Min(p => p.High) / Step)); b < bands.Length && b * Step <= part.Max(p => p.High); b++)
        {
            var (from, to, low, high) = (double.MaxValue, double.MinValue, double.MaxValue, double.MinValue);
            void Take(double at, double h) => (from, to, low, high) = (Math.Min(from, at), Math.Max(to, at), Math.Min(low, h), Math.Max(high, h));
            for (int i = 0, j = part.Count - 1; i < part.Count; j = i++)
            {
                var (p, q) = part[j].High <= part[i].High ? (part[j], part[i]) : (part[i], part[j]);
                double bottom = Math.Max(p.High, b * Step), top = Math.Min(q.High, (b + 1) * Step), rise = q.High - p.High;
                if (bottom > top) continue;
                Take(rise < 1e-9 ? p.At : p.At + (q.At - p.At) * (bottom - p.High) / rise, bottom);
                Take(rise < 1e-9 ? q.At : p.At + (q.At - p.At) * (top - p.High) / rise, top);
            }
            if (to >= from) bands[b].Add(new(from, to, low, high, own));
        }
    }

    /// <summary>What nothing closes. Slits do not count.</summary>
    static List<(double From, double To)> Free(List<Shut> band, double length)
    {
        var (free, reach) = (new List<(double From, double To)>(), 0.0);
        foreach (var s in band.OrderBy(s => s.From).Append(new(length, length, 0, 0, false)))
        {
            if ((s.From - reach).Mm() > 5) free.Add((reach, s.From));
            reach = Math.Max(reach, s.To);
        }
        return free;
    }

    static List<(double From, double To)> Both(List<(double From, double To)> one, List<(double From, double To)> other)
    {
        var both = new List<(double From, double To)>();
        for (int i = 0, k = 0; i < one.Count && k < other.Count;)
        {
            var (from, to) = (Math.Max(one[i].From, other[k].From), Math.Min(one[i].To, other[k].To));
            if ((to - from).Mm() > 5) both.Add((from, to));
            if (one[i].To < other[k].To) i++; else k++;
        }
        return both;
    }

    /// <summary>
    /// How high it is for the one who stands at it, and how deep it is on the other side. A railing may stand on a parapet, or be fixed to
    /// the side of a slab: what counts begins where the feet are.
    /// </summary>
    (double High, double Drop) Stands(Rail piece)
    {
        var (at, way) = piece.At(piece.Length / 2);
        var (top, aside) = (at.Z + piece.High, XYZ.BasisZ.CrossProduct(way) * Near);
        var sides = new[] { site.Under(at + aside, top), site.Under(at - aside, top) }.Where(u => u.Z < top - Low).Select(u => u.Z).ToList();
        if (sides.Count == 0) return (piece.High, 0);
        // Where people stand is not deeper than this under the rail.
        var feet = sides.Max() > top - 2 * High ? sides.Max() : at.Z;
        return (top - feet, Math.Max(0, feet - sides.Min()));
    }

    // ---- edges ----

    /// <summary>Edges of stairs and of floors where people come, with a drop behind them and nothing that would hold a person.</summary>
    public JsonArray Edges()
    {
        var told = new JsonArray();
        foreach (var stairs in site.All(BuiltInCategory.OST_Stairs).OfType<Stairs>()) if (!site.Late) site.Try(stairs, "edge", () => Tell(told, stairs, "stair", Steps(new(stairs))));
        var reached = Reached();
        foreach (var floor in site.All(BuiltInCategory.OST_Floors).OfType<Floor>().Where(f => !RampKind.Marked(f)))
            if (!site.Late) site.Try(floor, "edge", () => Tell(told, floor, "floor", Rims(floor, reached.Contains(floor.Id))));
        if (site.Late) site.Unread.Add((JsonNode)new JsonObject { ["id"] = 0, ["name"] = "stair and floor edges", ["what"] = "", ["why"] = "there was not enough time for all edges without a railing" });
        return told;
    }

    /// <summary>Places along the edges, each for so much of the length, with the way out from there.</summary>
    readonly record struct Spot(XYZ At, XYZ Out, double Length);

    void Tell(JsonArray told, Element e, string on, IEnumerable<Spot> spots)
    {
        var deep = Open(spots.Select(s => (Spot: s, Drop: Deep(s))).Where(x => x.Drop >= Least && !Guards(x.Spot)).Select(x => (x.Spot, x.Drop, Wall: Walled(x.Spot)))
            .Where(x => x.Wall.High < High).ToList()).ToList();
        Chamber? Beside(Spot s, int sign) => site.At(s.At + s.Out * (sign * Near), s.At.Z + Least);
        foreach (var part in deep.GroupBy(x => (In: Beside(x.Spot, -1), Out: Beside(x.Spot, 1), By: x.Wall.High < Low ? null : x.Wall.By)))
        {
            var length = part.Sum(x => x.Spot.Length);
            // The rest of an edge at a corner or between a wall and a post.
            if (length < Least) continue;
            var (worst, wall) = (part.MaxBy(x => x.Drop), part.Key.By);
            var o = new JsonObject
            {
                ["id"] = (wall ?? e).Id.Value, ["name"] = wall is null ? site.Work.Words(e) : "parapet, " + site.Work.Words(wall),
                ["level"] = part.Key.In?.Room.Level.Name ?? (site.Doc.GetElement(e.LevelId) as Level)?.Name ?? "", ["on"] = on,
                ["rooms"] = new JsonArray(part.Key.In?.Room.Id.Value, part.Key.Out?.Room.Id.Value), ["drop_mm"] = Math.Round(worst.Drop.Mm()),
            };
            // A low wall at an edge is a railing without gaps.
            if (wall is not null) (o["height_mm"], o["gap_mm"]) = (Math.Round(part.Min(x => x.Wall.High).Mm(), 1), 0);
            else (o["length_mm"], o["at_mm"]) = (Math.Round(length.Mm()), new JsonArray(Math.Round(worst.Spot.At.X.Mm()), Math.Round(worst.Spot.At.Y.Mm())));
            (wall is null ? told : railings).Add((JsonNode)o);
        }
    }

    /// <summary>A slit is no edge: what is half a step away counts as well.</summary>
    static readonly double[] Far = [0.6, 1.4];
    double Deep(Spot s) => Far.Min(k => s.At.Z - site.Under(s.At + s.Out * (Near * k), s.At.Z + Least).Z);

    /// <summary>How high walls close the edge. Between the walls of two storeys there may be the slab.</summary>
    (double High, Wall? By) Walled(Spot s)
    {
        var (top, by) = (0.0, (Wall?)null);
        foreach (var w in site.Walls.Where(w => w.Plumb && w.High > s.At.Z + Site.Little && w.Low < s.At.Z + High && Stands(w, s)).OrderBy(w => w.Low))
            if (w.Low - s.At.Z <= top + 5 * Site.Little && w.High - s.At.Z > top) (top, by) = (w.High - s.At.Z, w.Wall);
        return (top, by);
    }

    /// <summary>The wall is in the way out over the edge. One that the edge only comes to closes nothing. At a corner a wall goes on through the other one.</summary>
    static bool Stands(WallLine w, Spot s)
    {
        static double Cross(XYZ a, XYZ b) => a.X * b.Y - a.Y * b.X;
        for (int i = 0; i + 1 < w.Line.Count; i++)
        {
            var (step, to) = (w.Line[i + 1] - w.Line[i], w.Line[i] - Plan.Down(s.At));
            var (length, more) = (step.GetLength(), w.Half + Site.Little);
            var turn = Cross(s.Out, step) / length;
            if (Math.Abs(turn) < 0.2 || Math.Abs(Cross(to, step) / length / turn) > Near + w.Half / Math.Abs(turn)) continue;
            if (Cross(s.Out, to) / -turn is var at && at >= -more && at <= length + more) return true;
        }
        return false;
    }

    /// <summary>What one steps on from an edge: grates, hatches and decks made as families, and all floors of linked files.</summary>
    static readonly BuiltInCategory[] Decks =
    [
        BuiltInCategory.OST_Site, BuiltInCategory.OST_Hardscape, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_SpecialityEquipment, BuiltInCategory.OST_StructuralFraming,
        BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Topography,
    ];

    /// <summary>
    /// Without those where something else is: a roof that comes down to the wall, a column, a balustrade made as a family, a cupboard, whatever
    /// stands in a linked file; and without those from where one steps on something as high as the edge.
    /// </summary>
    IEnumerable<(Spot Spot, double Drop, (double High, Wall? By) Wall)> Open(List<(Spot Spot, double Drop, (double High, Wall? By) Wall)> deep)
    {
        var reach = new XYZ(Near, Near, 0);
        for (int from = 0, to; from < deep.Count; from = to)
        {
            // Revit is asked what stands near for some metres of the edge at once.
            var (min, max) = (deep[from].Spot.At, deep[from].Spot.At);
            for (to = from; to < deep.Count; to++)
            {
                var p = deep[to].Spot.At;
                XYZ low = new(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z)), high = new(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
                if ((high - low).GetLength().Mm() > 4000) break;
                (min, max) = (low, high);
            }
            var things = site.Around.Near(min - 2 * reach - XYZ.BasisZ * Site.Little, max + 2 * reach + XYZ.BasisZ * 900.0.Ft())
                .Where(t => t.Link is not null || !plumb.Contains(t.Element.Id)).ToList();
            var cuts = new Dictionary<(Thing, double), List<(double X1, double Y1, double X2, double Y2)>>();
            foreach (var x in deep.GetRange(from, to - from))
            {
                var (p, z) = (Plan.Down(x.Spot.At), x.Spot.At.Z);
                if (x.Wall.High >= Low && site.Through(p, z + x.Wall.High - Site.Little, z + x.Wall.High + 5 * Site.Little).Any()) continue;
                List<(double X1, double Y1, double X2, double Y2)> Cut(Thing t) =>
                    cuts.TryGetValue((t, z), out var known) ? known : cuts[(t, z)] = t.Surface.Max.Z <= z + 400.0.Ft() ? [] : t.Surface.Outline(z + 400.0.Ft(), z + 900.0.Ft()).ToList();
                bool Holds(Thing t, XYZ on) => t.Element.Category is { } of && Decks.Contains(of.BuiltInCategory)
                    && t.Surface.Min.Z < z + Site.Little && t.Surface.Max.Z > z - Site.Little && t.Surface.Heights(on.X, on.Y).Any(h => Math.Abs(h - z) < Site.Little);
                if (things.Any(t => Cut(t).Any(l => Plan.Nearest(new(l.X1, l.Y1, 0), new(l.X2, l.Y2, 0), p).DistanceTo(p) <= Near))) continue;
                // The sides of a thick one, such as a wall that narrows upwards, are farther than a step from the edge under it.
                if (things.Any(t => t.Surface.Holds(x.Spot.At + XYZ.BasisZ * 650.0.Ft()))) continue;
                if (!Far.Select(k => x.Spot.At + x.Spot.Out * (Near * k)).All(on => things.Any(t => Holds(t, on)))) yield return x;
            }
        }
    }

    static IEnumerable<Spot> Steps(StairShape shape)
    {
        foreach (var run in shape.Runs)
        {
            var edges = run.Edges();
            for (int k = 0; k + 1 < edges.Count && k < run.Treads; k++)
            {
                var up = XYZ.BasisZ * (shape.Low + run.Run.BaseElevation + ((k + 1) * run.Riser).Ft());
                foreach (var (from, to, sign) in new[] { (edges[k].Left, edges[k + 1].Left, 1), (edges[k].Right, edges[k + 1].Right, -1) })
                    if (Plan.Down(to - from) is var step && step.GetLength().Mm() > 20)
                        yield return new(Plan.Down((from + to) / 2) + up, XYZ.BasisZ.CrossProduct(step.Normalize()) * sign, step.GetLength());
            }
        }
        foreach (var landing in shape.Landings)
            if (StairShape.Outline(landing) is { } corners)
                foreach (var spot in Around(corners, shape.Low + landing.BaseElevation)) yield return spot;
    }

    static IEnumerable<Spot> Around(List<XYZ> corners, double z)
    {
        for (int i = 0; i < corners.Count; i++)
            foreach (var (at, across, length) in Along(Plan.Down(corners[i]), Plan.Down(corners[(i + 1) % corners.Count])))
                yield return new(at + XYZ.BasisZ * z, Plan.Holds(corners, at + across * Site.Little) ? -across : across, length);
    }

    static IEnumerable<(XYZ At, XYZ Across, double Length)> Along(XYZ from, XYZ to)
    {
        var length = from.DistanceTo(to);
        if (length.Mm() < 20) yield break;
        var (way, count) = ((to - from) / length, Math.Max(1, (int)Math.Round(length.Mm() / 400)));
        for (int k = 0; k < count; k++) yield return (from + way * ((k + 0.5) * length / count), XYZ.BasisZ.CrossProduct(way), length / count);
    }

    /// <summary>The edges of a floor beside which people are: in a room, or on a floor that a door or a stair leads to.</summary>
    IEnumerable<Spot> Rims(Floor floor, bool reached)
    {
        // Where nobody comes there is nobody to fall.
        bool Walked(XYZ p, double z) => reached || site.At(p, z + Least) is { } room && z <= room.Floor + Podium;
        if (!reached && floor.get_BoundingBox(null) is { } box && !site.Chambers.Any(c => box.Max.Z >= c.Floor - Least && box.Min.Z <= c.Floor + Podium
            && box.Max.X >= c.Ground.Min.X && box.Min.X <= c.Ground.Max.X && box.Max.Y >= c.Ground.Min.Y && box.Min.Y <= c.Ground.Max.Y)) yield break;
        var upper = Plan.Solids(floor).SelectMany(s => s.Faces.Cast<Face>()).Where(f => f is PlanarFace { FaceNormal.Z: > 0.9 }).ToList();
        if (upper.Count == 0 || site.Of(floor) is not { } body) yield break;
        foreach (var edge in upper.SelectMany(f => f.EdgeLoops.Cast<EdgeArray>()).SelectMany(l => l.Cast<Edge>()))
        {
            var line = edge.Tessellate();
            for (int i = 0; i + 1 < line.Count; i++)
                foreach (var (at, across, length) in Along(Plan.Down(line[i]), Plan.Down(line[i + 1])))
                {
                    var z = line[i].Z + (line[i + 1].Z - line[i].Z) * at.DistanceTo(Plan.Down(line[i])) / Plan.Down(line[i + 1] - line[i]).GetLength();
                    bool Here(XYZ p) => body.Heights(p.X, p.Y).Any(h => Math.Abs(h - z) < Site.Little);
                    var (one, other) = (Here(at + across * Site.Little / 2), Here(at - across * Site.Little / 2));
                    // Between two faces of one floor there is no edge.
                    if (one == other) continue;
                    var outward = one ? -across : across;
                    if (!Walked(at - outward * Near, z)) continue;
                    // On a slab that has a floor of its own over it nobody stands.
                    if (site.Under(at - outward * Site.Little, z + Least).Z < z + 5.0.Ft()) yield return new(at + XYZ.BasisZ * z, outward, length);
                }
        }
    }

    /// <summary>Floors that one steps on from a door with no room behind it, or from a stair: balconies, terraces, porches without a room of their own.</summary>
    HashSet<ElementId> Reached()
    {
        var places = new List<XYZ>();
        foreach (var (door, ahead, behind) in site.Doors)
            foreach (var (side, sign) in new[] { (ahead, 1), (behind, -1) })
                if (side is null) places.AddRange(new[] { 400.0, 700.0 }.Select(far => door.Middle + door.Across * (sign * far.Ft())));
        foreach (var stairs in site.All(BuiltInCategory.OST_Stairs).OfType<Stairs>())
            try
            {
                var shape = new StairShape(stairs);
                places.Add(shape.Runs[0].Start.Off(-300, 0) + XYZ.BasisZ * (shape.Low + shape.Runs[0].Run.BaseElevation));
                places.Add(shape.Runs[^1].End.Off(300, 0) + XYZ.BasisZ * (shape.Low + shape.Runs[^1].Run.TopElevation));
            }
            catch (Refusal) { } // told already when the stairs were read
        return places.Select(p => (P: p, Under: site.Under(p, p.Z + Least))).Where(x => x.Under.Of is Floor && x.P.Z - x.Under.Z <= 2 * Least).Select(x => x.Under.Of!.Id).ToHashSet();
    }
}
