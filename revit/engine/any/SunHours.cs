using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// How one opening sees the sun. What is next to it leaves the sun in while a single ray still comes past it to the pane: those are the last rays
/// that the code draws from corner to corner. The houses around are looked at from the design point, where the last rays of both sides cross.
/// </summary>
sealed class Outlook
{
    /// <summary>
    /// So near is what belongs to the window: balconies, side walls, canopies. And so far from the edges of the pane are its outer points, for the
    /// sides of the opening not to hide them.
    /// </summary>
    static readonly double Next = 3000.0.Ft(), Edge = 5.0.Ft();
    /// <summary>The last rays on the plan are led a little up: over the parapet of a balcony and under the slab above it.</summary>
    const double Rise = 15 * Math.PI / 180;

    readonly Light light;
    readonly Barriers around;
    readonly Func<XYZ, XYZ, Barrier?> near;
    readonly HashSet<int> known;
    /// <summary>Few places of the pane are enough for most moments; many are asked where the sun comes or goes.</summary>
    readonly XYZ[] pane, whole;
    readonly XYZ eye;
    /// <summary>The wall that it is in.</summary>
    readonly ElementId? wall;
    readonly double thin;
    int last;

    /// <param name="sill">The design point is at the sill and not in the middle of the height.</param>
    /// <param name="thin">Posts and bars narrower than this, feet, give no shade from afar.</param>
    public Outlook(Light light, Barriers around, bool sill, double thin)
    {
        (this.light, this.around, this.thin) = (light, around, thin);
        var (wide, tall) = (light.Right * Math.Max(light.Width / 2 - Edge, 0), light.Up * Math.Max(light.Height / 2 - Edge, 0));
        XYZ[] Spread(double[] across, double[] up) => (from i in across from j in up select light.Middle + wide * i + tall * j).ToArray();
        static double[] Even(int n) => Enumerable.Range(0, n).Select(i => 2.0 * i / (n - 1) - 1).ToArray();
        (pane, whole, wall) = (Spread([0, -1, 1], [0, -1, 1, -0.5, 0.5]), Spread(Even(5), Even(25)), (light.Of as FamilyInstance)?.Host?.Id);
        known = around.Of(light.Own).ToHashSet();
        XYZ Far(Func<double, double, double> which) => new(pane.Select(p => p.X).Aggregate(which), pane.Select(p => p.Y).Aggregate(which), pane.Select(p => p.Z).Aggregate(which));
        // A house may be drawn as a mass first and with walls after that: from inside of it nothing would ever be seen.
        var inside = light.Middle - light.Out * 200.0.Ft();
        bool Shell(int i) => around[i].Element.Category?.BuiltInCategory == BuiltInCategory.OST_Mass && around[i].Body?.Holds(inside) == true;
        var beside = around.Near(Far(Math.Min) - new XYZ(Next, Next, Next), Far(Math.Max) + new XYZ(Next, Next, Next)).Where(i => !known.Contains(i)).ToList();
        near = around.Among(beside.Where(i => !Shell(i)).ToList());
        known.UnionWith(beside);
        eye = Cross() - (sill ? tall : XYZ.Zero);
    }

    /// <summary>Where the last rays of both sides cross on the plan, in the middle of the height.</summary>
    XYZ Cross()
    {
        if (Math.Abs(light.Out.Z) > 0.1 || light.Width < 1e-3) return light.Middle;
        // From the far corner of the pane the ray is turned from straight ahead to along the wall until something stops it. Told by the tangent of what is left to the wall.
        double Side(int side)
        {
            var from = light.Middle - light.Right * side * Math.Max(light.Width / 2 - Edge, 0);
            bool Free(double turn) => near(from, (light.Out * Math.Cos(turn) + light.Right * (side * Math.Sin(turn))) * Math.Cos(Rise) + XYZ.BasisZ * Math.Sin(Rise)) is null;
            double free = 0, step = Math.PI / 36;
            while (free + step < Math.PI / 2 && Free(free + step)) free += step;
            for (int i = 0; i < 6; i++) if ((step /= 2) is var half && free + half < Math.PI / 2 && Free(free + half)) free += half;
            return Math.Max(light.Depth / light.Width, 1 / Math.Tan(Math.Max(free, 0.1)));
        }
        double left = Side(-1), right = Side(1), both = Math.Max(left + right, 1e-6);
        return light.Middle + light.Right * (light.Width / 2 * (left - right) / both) + light.Out * Math.Min(left * right * light.Width / both, Next);
    }

    /// <summary>How straight the sun looks into the window.</summary>
    public double Ahead(XYZ way) => way.DotProduct(light.Out);

    /// <summary>Whether the sun looks in from there. If not, what hides it, or nothing when it is behind the wall.</summary>
    /// <param name="closely">Between few places a narrow light is missed, past the edge of a balcony beside the window for twenty minutes.</param>
    public (bool In, Barrier? By) Look(XYZ way, bool closely)
    {
        if (Ahead(way) < 1e-3) return (false, null);
        if (around.Meet(eye, way, known) is { } far && !(far.Narrow() < thin && Thin(way))) return (false, far);
        var hidden = new Dictionary<Barrier, int>();
        for (int k = 0; k < pane.Length; k++)
        {
            // The point that saw the sun a minute ago most likely sees it now.
            var i = (last + k) % pane.Length;
            if (near(pane[i], way) is not { } by)
            {
                last = i;
                return (true, null);
            }
            hidden[by] = hidden.GetValueOrDefault(by) + 1;
        }
        if (closely && whole.Any(p => near(p, way) is null)) return (true, null);
        // From a sun that is low at the side the opening hides most of the pane by itself. Its wall is told only when nothing else stands in the way of the rest.
        return (false, hidden.MaxBy(h => (h.Key.Link is null && h.Key.Element.Id == wall ? 0 : h.Value, -h.Key.Element.Id.Value)).Key);
    }

    /// <summary>What stands in the way is seen past on both sides of it, or over and under it. From the edge of a post the other side of it is its whole width away.</summary>
    bool Thin(XYZ way)
    {
        var aside = way.CrossProduct(XYZ.BasisZ).Normalize();
        return new[] { aside, aside.CrossProduct(way) }.Any(a => new[] { a * thin / 4, a * thin / 2, a * thin }
            .Any(off => around.Meet(eye + off, way, known) is null && around.Meet(eye - off, way, known) is null));
    }
}

/// <summary>
/// How long the sun looks into rooms and windows on the days of the request, minute by minute. How long it has to, on which days and with
/// what breaks, a norm says, and the request brings it: no norm is known here.
/// </summary>
sealed class SunStudy
{
    const string Written = "yyyy-MM-dd";

    public static Field[] Fields =>
    [
        new("days", Kind.Texts, "Days, for example [\"2027-03-22\", \"2027-09-22\"]: the norm says which"),
        new("every_days", Kind.Number, "The days are the start and end of a period: check every so many days") { Optional = true, Whole = true, Min = 1, Max = 366 },
        new("elements", Kind.Texts, "Only these rooms or windows: ids, room names, uid. Not named: all rooms with windows, and where there are no rooms, all windows") { Optional = true },
        new("level", Kind.Text, "Only this level") { Optional = true },
        new("named", Kind.Texts, "Only rooms with such words in the name, for example [\"living\", \"bed\", \"lounge\", \"child\"]: the norm is about living rooms") { Optional = true },
        new("grouped_by", Kind.Text, "Room parameter that holds the apartment number (job.apartments writes it): the answer by apartments too") { Optional = true },
        new("through", Kind.Texts, "Words from the names of open rooms: a window that opens into such a room counts as an exterior window")
        {
            Optional = true, Otherwise = new JsonArray("balcon", "loggia", "terrace", "veranda", "porch"),
        },
        new("skip_min", Kind.Number, "How many minutes after sunrise and before sunset not to count") { Optional = true, Otherwise = 60, Min = 0, Max = 360 },
        new("step_min", Kind.Number, "Time step, minutes. The start and end of sun are refined automatically, but a shadow shorter than the step may be missed") { Optional = true, Otherwise = 1, Min = 0.5, Max = 60 },
        Field.Mm("depth_mm", "Opening depth: from the outer face of the wall to the inner plane of the frame. Not named: by the frame and glass in the model", 0, 3000) with { Optional = true },
        new("point", Kind.Choice, "Where to look at the buildings around from: middle: from the mid-height of the window, sill: from the sill, which is stricter")
        {
            Options = ["middle", "sill"], Optional = true, Otherwise = "middle",
        },
        Field.Mm("thin_mm", "Posts and bars thinner than this cast no shadow from a distance", 0, 2000) with { Optional = true, Otherwise = 200 },
        new("need", Kind.Group, "How much the norm requires: then for each room it is said whether it is enough")
        {
            Optional = true,
            Item =
            [
                new("min", Kind.Number, "Continuous minutes, no less than") { Min = 1, Max = 1440 },
                new("breaks", Kind.Number, "How many breaks are allowed") { Optional = true, Otherwise = 0, Whole = true, Min = 0, Max = 10 },
                new("piece_min", Kind.Number, "With a break: at least one piece no shorter than, minutes") { Optional = true, Otherwise = 0, Min = 0, Max = 1440 },
                new("extra_min", Kind.Number, "With a break: how many more minutes are needed in total") { Optional = true, Otherwise = 0, Min = 0, Max = 1440 },
                new("doubt_min", Kind.Number, "Accuracy of the method: closer to the norm than this is marked doubt") { Optional = true, Otherwise = 0, Min = 0, Max = 120 },
                new("of_flat", Kind.List, "How many living rooms of an apartment must get sun, for example [{\"living_to\": 3, \"lit\": 1}, {\"lit\": 2}]. Living rooms are those selected by named")
                {
                    Optional = true,
                    Item =
                    [
                        new("living_to", Kind.Number, "For apartments with up to this many living rooms inclusive. Not named: for all others") { Optional = true, Whole = true, Min = 1, Max = 100 },
                        new("lit", Kind.Number, "How many rooms need sun") { Whole = true, Min = 1, Max = 100 },
                    ],
                },
            ],
        },
        .. Barriers.Fields,
    ];

    /// <summary>A day and the moments it is looked at, minutes by the clock of the place.</summary>
    sealed record Day(DateTime Date, (double Rise, double Noon, double Set)? Sun, double[] At, XYZ[] Ways);
    /// <summary>From when to when the sun looks in, and what hides it the rest of the time; nothing when it is behind the wall.</summary>
    public sealed record Part(double From, double To, bool In, Barrier? By)
    {
        public int Minutes => (int)Math.Floor(To - From + 0.05);
    }

    /// <summary>A room or a window and, once it is followed, what was found.</summary>
    public sealed class Seen(Element of)
    {
        public Element Of => of;
        public Room? Room => of as Room;
        public string Name => of is Room r ? $"{r.Number} {r.get_Parameter(BuiltInParameter.ROOM_NAME).AsString()}" : of.Name;
        public string? Level => (of as Room)?.Level.Name ?? Facts.LevelOf(of)?.Name;
        public List<Light> Lights = [];
        /// <summary>Its openings that lead only to other rooms.</summary>
        public int Inner;
        public List<List<Part>> Days = [];
        /// <summary>The same through each of its windows alone.</summary>
        public List<List<List<Part>>> Each = [];
        public int[] Longest => SunStudy.Longest(Days);
    }

    /// <summary>The longest time without a break on every day, minutes.</summary>
    public static int[] Longest(List<List<Part>> of) => of.Select(d => d.Where(p => p.In).Select(p => p.Minutes).DefaultIfEmpty(0).Max()).ToArray();

    readonly Work work;
    readonly Args a;
    readonly Sky sky;
    readonly List<Day> days;
    readonly Lights lights;
    readonly Barriers around;
    readonly Dictionary<Barrier, (int Number, double Minutes)> shaded = [];
    readonly Args? need;
    /// <summary>What to look at: a flat with its rooms, or a room or a window by itself.</summary>
    public readonly List<(string? Flat, List<Seen> Rooms)> Units = [];

    public SunStudy(Work work, Args a, JsonObject reply, List<string> also)
    {
        (this.work, this.a, need) = (work, a, a.Group("need"));
        if (need?.Has("of_flat") == true && !(a.Has("grouped_by") && a.Has("named")))
            throw new Refusal("bad_args", "The apartment rule is checked by apartment numbers and living rooms: name grouped_by (the parameter with the number, written by "
                + "job.apartments) and named (words from the names of living rooms)", need.Where("of_flat"));
        var location = work.Doc.ActiveProjectLocation;
        sky = new(location);
        days = Dates().Select(Moments).ToList();
        var open = a.Texts("through");
        lights = new(work, a.Has("depth_mm") ? a.Number("depth_mm").Ft() : null, a.Whole("clear_from", 50), r => Named(r, open));
        Choose(open, also);
        around = new(work, a, Units.SelectMany(u => u.Rooms).Select(s => s.Room?.Level.ProjectElevation ?? s.Of.get_BoundingBox(null)?.Min.Z ?? 0).DefaultIfEmpty(0).Min() - 1, reply);
        double up = Bearing(XYZ.BasisY);
        reply["place"] = new JsonObject
        {
            ["location"] = location.Name, ["city"] = location.GetSiteLocation().PlaceName,
            ["latitude_deg"] = Round(sky.Latitude * 180 / Math.PI, 4), ["longitude_deg"] = Round(sky.Longitude * 180 / Math.PI, 4), ["time_zone_h"] = sky.Zone, ["up_azimuth_deg"] = up,
        };
        reply["days"] = new JsonArray(days.Select(d => (JsonNode)new JsonObject
        {
            ["day"] = d.Date.ToString(Written, CultureInfo.InvariantCulture),
            ["sunrise"] = d.Sun is { } s ? Clock(s.Rise) : null, ["noon"] = d.Sun is { } n ? Clock(n.Noon) : null, ["sunset"] = d.Sun is { } e ? Clock(e.Set) : null,
            ["counted"] = d.At.Length == 0 ? "no sun" : $"{Clock(d.At[0])}–{Clock(d.At[^1])}",
        }).ToArray());
        if (days.Select(d => d.Sun?.Noon).FirstOrDefault(n => n is { } noon && Math.Abs(noon - 750) > 100) is { } high)
            also.Add($"The time zone of the place ({sky.Zone} h) does not fit its longitude: the sun is highest at {Clock(high)}. Durations do not change because of this, clock times do. To fix: location.change");
        if (up == 0) also.Add("The top of the plan points exactly north. If true north has not been set in the project, set it: location.change, angle_deg; the whole answer depends on it");
    }

    static double Round(double x, int digits) => Math.Round(x, digits) + 0.0;
    static string Clock(double minute) => (int)Math.Round(((minute % 1440) + 1440) % 1440) is var m ? $"{m / 60 % 24}:{m % 60:00}" : "";
    static bool Named(Room r, string[] words) => (r.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() ?? "") is var name && words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Where a way of the project looks: the angle from the north by the clock, degrees.</summary>
    double Bearing(XYZ way)
    {
        double east = way.X * Math.Cos(sky.Turn) - way.Y * Math.Sin(sky.Turn), north = way.X * Math.Sin(sky.Turn) + way.Y * Math.Cos(sky.Turn);
        return Round((Math.Atan2(east, north) * 180 / Math.PI + 360) % 360, 1) % 360;
    }

    List<DateTime> Dates()
    {
        var told = a.Texts("days").Select((d, i) => DateTime.TryParseExact(d, Written, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day
            : throw new Refusal("bad_args", $"A day is written like this: {new DateTime(2027, 3, 22).ToString(Written, CultureInfo.InvariantCulture)}", $"{a.Where("days")}[{i}]")).ToList();
        if (told.Count == 0) throw new Refusal("bad_args", "Name at least one day", a.Where("days"));
        if (!a.Has("every_days")) return told;
        if (told.Count != 2 || told[1] <= told[0]) throw new Refusal("bad_args", "With every_days there are two days: the first and the last", a.Where("days"));
        var step = a.Whole("every_days", 1);
        var all = Enumerable.Range(0, (told[1] - told[0]).Days / step + 1).Select(i => told[0].AddDays(i * step)).ToList();
        if (all[^1] != told[1]) all.Add(told[1]);
        return all.Count <= 60 ? all : throw new Refusal("bad_args", $"That makes {all.Count} days, and up to 60 are checked at a time: take a larger step", a.Where("every_days"));
    }

    Day Moments(DateTime date)
    {
        var (sun, step) = (sky.Day(date), a.Number("step_min"));
        if (sun is not var (rise, _, set) || set - rise <= 2 * a.Number("skip_min")) return new(date, sun, [], []);
        double from = rise + a.Number("skip_min"), to = set - a.Number("skip_min");
        double[] at = [from, .. Enumerable.Range(1, (int)((to - from) / step)).Select(i => from + i * step).Where(t => t < to - 0.01), to];
        return new(date, sun, at, at.Select(t => sky.Way(sky.At(date, t))).ToArray());
    }

    /// <summary>What the request asks about.</summary>
    void Choose(string[] open, List<string> also)
    {
        var (doc, phase) = (work.Doc, work.Stage.Phase);
        var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Area > 0 && Stage.Of(r)?.Id == phase.Id).ToList();
        var level = a.Has("level") ? work.Get<Level>(a, "level") : null;
        var chosen = new List<Element>();
        foreach (var (name, i) in a.Texts("elements").Select((n, i) => (n, i)))
        {
            var at = $"{a.Where("elements")}[{i}]";
            var same = work.Find(name, typeof(Element), at: at) is { } known ? [known] : rooms.Where(r => Work.Same(name, r.Number) || Work.Same(name, r.Name)).Cast<Element>().ToList();
            var alike = string.Join("; ", same.Take(5).OfType<Room>().Select(r => $"{r.Name}, {r.Level.Name} ({r.UniqueId})"));
            if (same.Count > 1) throw new Refusal("ambiguous", $"There are several rooms '{name}': {alike}. Name by uid", at);
            chosen.Add(same.FirstOrDefault() switch
            {
                Room { Area: > 0 } room => room,
                FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_Windows or BuiltInCategory.OST_Doors } window => window,
                null => throw new Refusal("not_found", $"There is no room or window '{name}' in the model", at),
                _ => throw new Refusal("bad_args", $"'{name}' is neither a room with an area nor a window", at),
            });
        }
        bool Fits(Element e) => level is null || (e is Room r ? r.LevelId : Facts.LevelOf(e)?.Id) == level.Id;
        // Living rooms are asked about by name, and then a dark one is told too; without names those with no window are only listed.
        var picked = (chosen.Count > 0 ? chosen : rooms.Count > 0 ? rooms.Where(r => !Named(r, open) && (!a.Has("named") || Named(r, a.Texts("named")))) : lights.Loose.Cast<Element>()).Where(Fits).ToList();
        if (picked.Count == 0)
            throw new Refusal("not_found", rooms.Count == 0 && lights.Loose.Count == 0 ? $"There are no rooms or windows in phase '{phase.Name}'" : "No room or window matched the selection",
                a.Where(a.Has("named") ? "named" : a.Has("level") ? "level" : "elements"));
        if (rooms.Count == 0) also.Add("There are no rooms in the model: the answer is by windows, the outdoors is on the side the wall considers exterior");
        var ids = picked.Select(e => e.Id).ToHashSet();
        if (a.Has("grouped_by"))
        {
            var (flats, loose) = Flats.Numbered(doc, phase, rooms, a.Text("grouped_by"), a.Where("grouped_by"), also);
            Units.AddRange(flats.Select(f => ((string?)f.Number, f.Rooms.Where(r => ids.Contains(r.Id)).Select(r => new Seen(r)).ToList())).Where(f => f.Item2.Count > 0));
            picked = picked.Where(e => e is not Room || loose.Any(r => r.Id == e.Id)).ToList();
        }
        Units.AddRange(picked.OrderBy(e => (e as Room)?.Level.ProjectElevation ?? 0).ThenBy(e => e is Room r ? Pattern.Ordered(r.Number) : "", StringComparer.Ordinal).ThenBy(e => e.Id.Value)
            .Select(e => ((string?)null, new List<Seen> { new(e) })));
    }

    /// <summary>Follows the sun through the days for one room.</summary>
    /// <param name="each">And for every window of it by itself.</param>
    public void Follow(Seen one, bool each)
    {
        (one.Lights, one.Inner) = one.Room is { } room ? lights.Of(room) : ([.. new[] { lights.Of((FamilyInstance)one.Of) }.OfType<Light>()], 0);
        var sights = one.Lights.Select(l => new Outlook(l, around, a.TextOr("point") == "sill", a.Number("thin_mm").Ft())).ToList();
        one.Days = days.Select(d => Parts(sights, d)).ToList();
        if (each) one.Each = sights.Select(s => days.Select(d => Parts([s], d)).ToList()).ToList();
        foreach (var part in one.Days.SelectMany(d => d).Where(p => p.By is not null))
            shaded[part.By!] = shaded.TryGetValue(part.By!, out var known) ? (known.Number, known.Minutes + part.To - part.From) : (shaded.Count + 1, part.To - part.From);
    }

    List<Part> Parts(List<Outlook> sights, Day day)
    {
        // The sun is in the room when it looks in through any of its windows; otherwise the window that faces it most tells why not.
        (bool In, Barrier? By) Now(XYZ way, bool closely)
        {
            (bool In, Barrier? By) told = default;
            var ahead = 0.0;
            foreach (var s in sights)
            {
                var now = s.Look(way, closely);
                if (now.In) return now;
                if (now.By is not null && s.Ahead(way) > ahead) (told, ahead) = (now, s.Ahead(way));
            }
            return told;
        }
        // Between two moments, the one when it begins or ends.
        double Turn(double before, double after, bool was)
        {
            while (after - before > 0.05)
                if ((before + after) / 2 is var middle && Now(sky.Way(sky.At(day.Date, middle)), true).In == was) before = middle; else after = middle;
            return (before + after) / 2;
        }
        var (seen, parts) = (day.Ways.Select(w => Now(w, false)).ToArray(), new List<Part>());
        // A minute that is dark only for the few places would break a long sun in two.
        void Closer(int k, int beside) { if (!seen[k].In && seen[beside].In && Now(day.Ways[k], true) is { In: true } now) seen[k] = now; }
        for (int k = 1; k < seen.Length; k++) Closer(k, k - 1);
        for (int k = seen.Length - 2; k >= 0; k--) Closer(k, k + 1);
        for (int k = 0; k < day.At.Length; k++)
        {
            var now = seen[k];
            if (k > 0 && parts[^1] is var last && last.In == now.In && last.By == now.By) parts[^1] = last with { To = day.At[k] };
            else
            {
                var from = k == 0 ? day.At[0] : parts[^1].In != now.In ? Turn(day.At[k - 1], day.At[k], parts[^1].In) : (day.At[k - 1] + day.At[k]) / 2;
                if (k > 0) parts[^1] = parts[^1] with { To = from };
                parts.Add(new(from, day.At[k], now.In, now.By));
            }
        }
        return parts;
    }

    /// <summary>The longest time with no more breaks than allowed, when one of its pieces is long enough.</summary>
    int Broken(List<Part> day)
    {
        var (pieces, breaks) = (day.Where(p => p.In).Select(p => p.Minutes).ToList(), need!.Whole("breaks", 0));
        return (from i in Enumerable.Range(0, pieces.Count) from n in Enumerable.Range(1, Math.Min(breaks + 1, pieces.Count - i))
                let some = pieces.GetRange(i, n) where some.Max() >= need.Number("piece_min") select some.Sum()).DefaultIfEmpty(0).Max();
    }

    /// <summary>By how many minutes a day has more than the norm wants; a minus is a lack.</summary>
    double Over(List<Part> day, int longest) => (need!.Whole("breaks", 0) == 0 ? longest : Math.Max(longest, Broken(day) - need.Number("extra_min"))) - need.Number("min");

    /// <summary>Whether it is enough on all the days. Null when nobody has said how much is.</summary>
    public bool? Enough(Seen one) => need is null ? null : one.Days.Zip(one.Longest).All(d => Over(d.First, d.Second) >= 0);

    /// <summary>The same for a flat, by how many of its living rooms have enough. Null when no rule is told, or none is for so many rooms.</summary>
    public bool? Enough(List<Seen> flat) => need?.Has("of_flat") == true && need.List("of_flat").FirstOrDefault(r => !r.Has("living_to") || flat.Count <= r.Whole("living_to", 0)) is { } rule
        ? flat.Count(r => Enough(r) == true) >= rule.Whole("lit", 1) : null;

    /// <summary>A room in one line, for when there are hundreds of them.</summary>
    public string Line(Seen one, string? flat) => $"{one.Name}, {one.Level}{(flat is null ? "" : $", apt. {flat}")}: {string.Join(" / ", one.Longest)}{(Enough(one) == false ? " – not enough" : "")}";

    /// <summary>What is known of a room or a window.</summary>
    public JsonObject Tell(Seen one, bool windows)
    {
        var row = new JsonObject { [one.Room is null ? "window" : "room"] = one.Name, ["uid"] = one.Of.UniqueId, ["level"] = one.Level };
        if (one.Lights.Count == 0)
            row["dark"] = one.Room is null ? "there is no opening through which the sun shines" : one.Inner > 0 ? $"no exterior windows, only into other rooms: {one.Inner}" : "no windows";
        Hours(row, one.Days, one.Longest, true);
        if (Enough(one) is { } enough)
        {
            row["enough"] = enough;
            if (need!.Number("doubt_min") is > 0 and var doubt && Math.Abs(one.Days.Zip(one.Longest).Min(d => Over(d.First, d.Second))) <= doubt) row["doubt"] = true;
        }
        if (one.Lights.Select(l => l.Guess).FirstOrDefault(g => g is not null) is { } guess) row["guess"] = guess;
        if (windows || one.Room is null)
            row["windows"] = new JsonArray(one.Lights.Select((l, i) =>
            {
                var its = new JsonObject
                {
                    ["window"] = l.Of.Name, ["uid"] = l.Of.UniqueId, ["faces_deg"] = Bearing(l.Out),
                    ["size_mm"] = new JsonArray(Round(l.Width.Mm(), 0), Round(l.Height.Mm(), 0)), ["depth_mm"] = Round(l.Depth.Mm(), 0),
                    ["middle_mm"] = new JsonArray(Round(l.Middle.X.Mm(), 0), Round(l.Middle.Y.Mm(), 0), Round(l.Middle.Z.Mm(), 0)),
                };
                if (one.Lights.Count > 1 && one.Each.Count > i) Hours(its, one.Each[i], Longest(one.Each[i]), false);
                return (JsonNode)its;
            }).ToArray());
        return row;
    }

    /// <summary>Minutes and hours, in the order of the days.</summary>
    void Hours(JsonObject row, List<List<Part>> of, int[] longest, bool shade)
    {
        static JsonArray Each(IEnumerable<JsonNode> all) => new([.. all]);
        row["longest_min"] = Each(longest.Select(m => (JsonNode)m));
        row["total_min"] = Each(of.Select(d => (JsonNode)d.Where(p => p.In).Sum(p => p.Minutes)));
        if (need?.Whole("breaks", 0) > 0) row["with_breaks_min"] = Each(of.Select(d => (JsonNode)Broken(d)));
        // Of a whole season only the minutes are told.
        if (of.Count > 3) return;
        row["sun"] = Each(of.Select(d => (JsonNode)(d.Any(p => p.In) ? string.Join(", ", d.Where(p => p.In).Select(p => $"{Clock(p.From)}–{Clock(p.To)}")) : "none")));
        if (shade) row["shade"] = Each(of.Select(d => (JsonNode)Hidden(d)));
    }

    string Hidden(List<Part> day)
    {
        string By(Part p) => p.By is { } by ? $"№{shaded[by].Number}" : "the sun is behind the wall";
        var hidden = day.Where(p => !p.In && p.Minutes > 0).ToList();
        // Where houses take turns in hiding it, how long each does it tells more than when.
        return hidden.Count <= 6 ? string.Join(", ", hidden.Select(p => $"{Clock(p.From)}–{Clock(p.To)} {By(p)}"))
            : string.Join(", ", hidden.GroupBy(By).OrderByDescending(g => g.Sum(p => p.To - p.From)).Take(6).Select(g => $"{g.Key} – {Math.Round(g.Sum(p => p.To - p.From))} min"));
    }

    /// <summary>What hid the sun, by the numbers that the rooms tell.</summary>
    public JsonArray Shaded(int most) => new(shaded.OrderBy(s => s.Value.Number).Take(most).Select(s =>
    {
        var told = Thing.Told(s.Key.Element, s.Key.Link);
        (told["n"], told["minutes"]) = (s.Value.Number, Math.Round(s.Value.Minutes));
        return (JsonNode)told;
    }).ToArray());
}

/// <summary>Insolation of the rooms, the flats and the windows of a model as it stands, with everything around it.</summary>
sealed class SunCheck : CheckCommand
{
    public override string Name => "check.sun";
    public override string Title => "Insolation of rooms, apartments and windows: how many minutes the sun shines, when and what blocks it: the own building, balconies, neighbors, terrain. You give the days and the norm";
    public override string Synonyms => "check insolation, apartment insolation, insolation analysis, how much sun in the room, sun hours, sun in window, direct sunlight, enough sunlight, "
        + "neighbor building shading, balcony blocks sun, "
        + "insolation, solar access, sunlight hours, direct sun in rooms, sun exposure";
    public override Field[] Fields =>
    [
        .. SunStudy.Fields,
        new("detail", Kind.Bool, "Sun hours and what blocks the sun for each room. Not named: so while there are up to 40 rooms, above that one line each: the longest continuous sun, minutes") { Optional = true },
        new("windows", Kind.Bool, "Report on each window too: size, opening depth, where it faces, its hours") { Optional = true },
        new("only_short", Kind.Bool, "Show only the rooms and apartments where there is less sun than in need") { Optional = true },
        new("from", Kind.Number, "Which apartment or room, by count, to continue from: next_from of the previous reply") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many rooms to check at a time") { Optional = true, Otherwise = 200, Whole = true, Min = 1, Max = 1000 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;
    const int Few = 40;

    protected override JsonObject Tell(Work work, Args a)
    {
        var (clock, reply, also) = (Stopwatch.StartNew(), new JsonObject(), new List<string>());
        if (a.Flag("only_short") && !a.Has("need")) throw new Refusal("bad_args", "What is short of sun is seen only against a norm: name need", a.Where("only_short"));
        var study = new SunStudy(work, a, reply, also);
        var (from, limit, looked, at) = (a.Whole("from", 0), a.Whole("limit", 200), new List<(string? Flat, List<SunStudy.Seen> Rooms)>(), a.Whole("from", 0));
        for (var rooms = 0; at < study.Units.Count && rooms < limit && clock.Elapsed.TotalSeconds < Seconds; at++)
        {
            foreach (var one in study.Units[at].Rooms) study.Follow(one, a.Flag("windows"));
            rooms += study.Units[at].Rooms.Count;
            looked.Add(study.Units[at]);
        }
        var all = looked.SelectMany(u => u.Rooms.Select(r => (u.Flat, Seen: r))).ToList();
        // Corridors and stores have no window and nobody asks for the sun there, unless the rooms were named.
        bool Asked(SunStudy.Seen s) => s.Lights.Count > 0 || a.Has("named") || a.Has("elements");
        var shown = all.Where(x => Asked(x.Seen) && !(a.Flag("only_short") && study.Enough(x.Seen) == true)).ToList();
        var detail = a.Flag("detail", shown.Count <= Few);
        reply["total"] = study.Units.Sum(u => u.Rooms.Count);
        if (from > 0 || at < study.Units.Count) reply["looked"] = all.Count;
        if (a.Has("need")) (reply["enough"], reply["short"]) = (all.Count(x => Asked(x.Seen) && study.Enough(x.Seen) == true), all.Count(x => Asked(x.Seen) && study.Enough(x.Seen) == false));
        reply["rooms"] = new JsonArray(shown.Select(x =>
        {
            if (!detail) return (JsonNode)study.Line(x.Seen, x.Flat);
            var row = study.Tell(x.Seen, a.Flag("windows"));
            if (x.Flat is not null) row["flat"] = x.Flat;
            return row;
        }).ToArray());
        if (looked.Where(u => u.Flat is not null).ToList() is { Count: > 0 } flats)
        {
            if (flats.Any(f => study.Enough(f.Rooms) is not null))
                (reply["flats_enough"], reply["flats_short"]) = (flats.Count(f => study.Enough(f.Rooms) == true), flats.Count(f => study.Enough(f.Rooms) == false));
            reply["flats"] = new JsonArray(flats.Where(f => !(a.Flag("only_short") && study.Enough(f.Rooms) == true)).Select(f =>
            {
                var told = new JsonObject
                {
                    ["flat"] = f.Flat, ["level"] = string.Join(", ", f.Rooms.Select(r => r.Level).Distinct()),
                    // Of every room its worst day, the best room first.
                    ["longest_min"] = new JsonArray(f.Rooms.Select(r => r.Longest.DefaultIfEmpty(0).Min()).OrderDescending().Select(m => (JsonNode)m).ToArray()),
                };
                if (a.Has("need")) told["enough_rooms"] = f.Rooms.Count(r => study.Enough(r) == true);
                if (study.Enough(f.Rooms) is { } enough) told["enough"] = enough;
                return (JsonNode)told;
            }).ToArray());
        }
        if (all.Where(x => !Asked(x.Seen)).Select(x => x.Seen.Name).ToList() is { Count: > 0 } dark) reply["no_windows"] = $"{dark.Count}: {Counted.Some(dark, 20)}";
        if (detail) reply["shaded_by"] = study.Shaded(100);
        if (at < study.Units.Count) reply["next_from"] = at;
        if (also.Count > 0) reply["also"] = new JsonArray(also.Select(x => (JsonNode)x).ToArray());
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }
}
