using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>The order in which things on a plan are counted.</summary>
static class Order
{
    public static Field[] Fields(string usual) =>
    [
        new("order", Kind.Choice, "Order on a level: rows: by rows from top to bottom, left to right within a row; columns: by columns from left to right, top to bottom within a column; clockwise: clockwise from the top left corner; along: along the along_mm line")
        {
            Options = ["rows", "columns", "clockwise", "along"], Optional = true, Otherwise = usual,
        },
        new("along_mm", Kind.Contour, "Line to count along: vertices in order [[x, y], …], mm") { Open = true, Optional = true },
        Field.Mm("row_mm", "How far places of one row may differ", 1, 1e5) with { Optional = true, Otherwise = 1500 },
    ];

    public static List<T> Of<T>(Args a, IEnumerable<T> items, Func<T, XYZ> place)
    {
        var all = items.Select(item => (Item: item, At: Plan.Down(place(item)))).ToList();
        var way = a.Text("order");
        if (way == "along" != a.Has("along_mm")) throw new Refusal("bad_args", "Order along and line along_mm are named together", a.Where(a.Has("along_mm") ? "order" : "along_mm"));
        return (way switch
        {
            "rows" => Rows(all, p => -p.Y, p => p.X, a.Number("row_mm").Ft()),
            "columns" => Rows(all, p => p.X, p => -p.Y, a.Number("row_mm").Ft()),
            "along" => all.OrderBy(x => Along(a.Corners("along_mm"), x.At)),
            _ => Round(all),
        }).Select(x => x.Item).ToList();
    }

    static IEnumerable<(T Item, XYZ At)> Rows<T>(List<(T Item, XYZ At)> all, Func<XYZ, double> across, Func<XYZ, double> along, double width)
    {
        var rows = new List<List<(T Item, XYZ At)>>();
        foreach (var x in all.OrderBy(x => across(x.At)))
            if (rows.Count > 0 && across(x.At) - across(rows[^1][0].At) <= width) rows[^1].Add(x);
            else rows.Add([x]);
        return rows.SelectMany(r => r.OrderBy(x => along(x.At)));
    }

    static IEnumerable<(T Item, XYZ At)> Round<T>(List<(T Item, XYZ At)> all)
    {
        if (all.Count == 0) return all;
        // As if all of it were a square: the corner of a long house would lie lower than its diagonal. A single row is the upper side.
        double From(Func<XYZ, double> of, double p) => (all.Min(x => of(x.At)), all.Max(x => of(x.At))) is var (low, high) && high - low > 1.0.Ft() ? (2 * p - low - high) / (high - low) : 1;
        XYZ Square(XYZ p) => new(From(q => q.X, p.X), From(q => q.Y, p.Y), 0);
        double Turn(XYZ p) => (Math.PI * 0.75 + 1e-3 - Math.Atan2(p.Y, p.X) + 2 * Math.PI) % (2 * Math.PI);
        return all.OrderBy(x => Turn(Square(x.At))).ThenByDescending(x => Square(x.At).GetLength());
    }

    /// <summary>How far along the line its point nearest to this one lies.</summary>
    static double Along(XYZ[] line, XYZ p)
    {
        var (gone, best) = (0.0, (Off: double.MaxValue, At: 0.0));
        for (int i = 1; i < line.Length; i++)
        {
            var near = Plan.Nearest(line[i - 1], line[i], p);
            if (p.DistanceTo(near) is var off && off < best.Off - 1e-9) best = (off, gone + line[i - 1].DistanceTo(near));
            gone += line[i - 1].DistanceTo(line[i]);
        }
        return best.At;
    }

    /// <summary>The middle of an element on the plan.</summary>
    public static XYZ Middle(Element e) => e.Location switch
    {
        LocationPoint p => p.Point,
        LocationCurve { Curve.IsBound: true } c => c.Curve.Evaluate(0.5, true),
        _ => e is Grid { Curve.IsBound: true } g ? g.Curve.Evaluate(0.5, true) : e.get_BoundingBox(null) is { } box ? (box.Min + box.Max) / 2 : XYZ.Zero,
    };
}

/// <summary>Where a room is best pointed at: its middle, or, when that lies outside or near a wall, the point furthest from the walls.</summary>
static class Heart
{
    const int Cells = 20;

    /// <summary>The sides of a room seen from above, those of the columns inside it too.</summary>
    public static List<(XYZ From, XYZ To)> Edges(SpatialElement room)
    {
        using var options = new SpatialElementBoundaryOptions();
        // Each corner is one point for both of its sides: Revit ends one side and begins the next a hair apart, and level with such a corner a place far outside would count as inside.
        return room.GetBoundarySegments(options).Select(loop => loop.SelectMany(s => s.GetCurve().Tessellate().SkipLast(1)).Select(Plan.Down).ToList())
            .SelectMany(p => p.Select((a, i) => (From: a, To: p[(i + 1) % p.Count]))).ToList();
    }

    public static bool Holds(List<(XYZ From, XYZ To)> edges, XYZ p) =>
        edges.Count(e => e.From.Y > p.Y != e.To.Y > p.Y && p.X < e.From.X + (e.To.X - e.From.X) * (p.Y - e.From.Y) / (e.To.Y - e.From.Y)) % 2 == 1;

    public static XYZ? Of(SpatialElement room)
    {
        var edges = Edges(room);
        if (edges.Count == 0) return null;
        double Free(XYZ p) => Holds(edges, p) ? edges.Min(e => p.DistanceTo(Plan.Nearest(e.From, e.To, p))) : -1;
        // Holes go the other way round, so they are taken off by themselves.
        var twice = edges.Select(e => (e.From, e.To, Cross: e.From.X * e.To.Y - e.To.X * e.From.Y)).ToList();
        var middle = twice.Aggregate(XYZ.Zero, (sum, e) => sum + (e.From + e.To) * e.Cross) / (3 * twice.Sum(e => e.Cross));
        double x = edges.Min(e => e.From.X), y = edges.Min(e => e.From.Y), step = Math.Max(edges.Max(e => e.From.X) - x, edges.Max(e => e.From.Y) - y) / Cells;
        var best = (from i in Enumerable.Range(0, Cells + 1) from j in Enumerable.Range(0, Cells + 1) select new XYZ(x + i * step, y + j * step, 0)).Append(middle).MaxBy(Free)!;
        for (; step > 50.0.Ft(); step /= 2)
            best = (from i in Enumerable.Range(-1, 3) from j in Enumerable.Range(-1, 3) select best + new XYZ(i * step, j * step, 0) / 2).Append(best).MaxBy(Free)!;
        return Free(middle) >= Free(best) * 0.8 ? middle : best;
    }
}

/// <summary>Numbers one after another, without those that somebody else has.</summary>
sealed class Counted
{
    readonly Args a;
    readonly HashSet<string> taken;
    readonly string pattern, letters, at;
    /// <summary>Each level, or whatever else the pattern names, has a count of its own.</summary>
    readonly Dictionary<string, int> next = [];
    readonly List<string> skipped = [];

    public Counted(Args a, HashSet<string> taken)
    {
        (this.a, this.taken, pattern, letters, at) = (a, taken, a.Text("pattern"), a.Text("letters"), a.Where("pattern"));
        if (!Regex.IsMatch(pattern, @"\{(n(:0+)?|letter)\}")) throw new Refusal("bad_args", $"'{pattern}' has no place for the number {{n}}: all would get the same number", at);
        if (pattern.Contains("{letter}") != letters.Length > 0) throw new Refusal("bad_args", "The place {letter} and the letters themselves, letters, are named together", at);
    }

    public static Field[] Fields(string pattern) =>
    [
        new("pattern", Kind.Text, $"{pattern}. If a level or a type is named, each has its own count"),
        new("first", Kind.Number, "Which number to start from") { Optional = true, Otherwise = 1, Whole = true, Min = 0, Max = 1e6 },
        new("letters", Kind.Text, "Letters in order for {letter}, for example ABCDEFGHJKLMNPRSTUVWXYZ; when they run out, then AA, BB") { Optional = true, Otherwise = "" },
    ];

    public string Next(params (string Place, object Value)[] words)
    {
        string Letter(int n) => letters.Length == 0 ? "" : new(letters[(n - 1) % letters.Length], (n - 1) / letters.Length + 1);
        string Of(int n) => Pattern.Fill(pattern, at, [("n", n), .. letters.Length == 0 ? [] : new[] { ("letter", (object)Letter(Math.Max(n, 1))) }, .. words]);
        var key = string.Join('\n', words.Where(w => pattern.Contains($"{{{w.Place}}}")).Select(w => w.Value));
        var n = next.GetValueOrDefault(key, a.Whole("first", 1));
        for (; taken.Contains(Of(n)); n++) skipped.Add(Of(n));
        next[key] = n + 1;
        taken.Add(Of(n));
        return Of(n);
    }

    /// <summary>A number of this pattern, whoever has given it.</summary>
    public bool Fits(string number, params (string Place, object Value)[] words)
    {
        var (sign, from) = (new System.Text.StringBuilder("^"), 0);
        foreach (Match place in Regex.Matches(pattern, @"\{([^{}:]*)(?::(0+))?\}"))
        {
            sign.Append(Regex.Escape(pattern[from..place.Index]));
            from = place.Index + place.Length;
            sign.Append(place.Groups[1].Value switch
            {
                "n" => $@"\d{{{Math.Max(1, place.Groups[2].Length)},}}",
                // After the last letter each of them is doubled.
                "letter" => $"(?:{string.Join('|', letters.Distinct().Select(c => $"{Regex.Escape(c.ToString())}+"))})",
                var word => Regex.Escape(Convert.ToString(words.FirstOrDefault(w => w.Place == word).Value, CultureInfo.InvariantCulture) ?? ""),
            });
        }
        return Regex.IsMatch(number, $"{sign}{Regex.Escape(pattern[from..])}$");
    }

    public void Tell(List<string> also)
    {
        if (skipped.Count > 0) also.Add($"Numbers taken by others were skipped: {Some(skipped, 20)}");
    }

    public static string Some(IReadOnlyCollection<string> all, int most) => string.Join(", ", all.Take(most)) + (all.Count > most ? $" and {all.Count - most} more" : "");
}

/// <summary>What element.set is asked for when code decides the values, each element with its own.</summary>
sealed class Values(Args a)
{
    readonly Dictionary<ElementId, (Element Element, JsonArray Values)> all = [];

    /// <summary>In the form this parameter holds. What it holds already is not asked for.</summary>
    public void Put(Element e, string param, string at, string text, double? number = null, string? unit = null)
    {
        var p = Measure.Find(e, param).FirstOrDefault() ?? throw new Refusal("not_found", $"'{e.Name}' ({e.Category?.Name}) has no parameter '{param}'. To create it: parameter.create", at);
        var (was, holds) = (Measure.Read(p), Measure.Unit(p));
        var value = new JsonObject { ["param"] = param };
        switch (p.StorageType)
        {
            case StorageType.String when (was.Is as string ?? "") != text: value["text"] = text; break;
            case StorageType.Integer when number % 1 == 0: value["number"] = number; break;
            case StorageType.Double when number is not null && (holds == "" || holds == unit):
                if (holds != "") value["unit"] = unit;
                value["number"] = number;
                break;
            case StorageType.String: return;
            default: throw new Refusal("bad_args", $"'{param}' does not store such a value: '{text}'{(holds != "" ? $", its unit is {holds}" : "")}", at);
        }
        if (number is { } n && was.Is is not null and not string && Math.Abs(Convert.ToDouble(was.Is, CultureInfo.InvariantCulture) - n) < 1e-6) return;
        if (!all.ContainsKey(e.Id)) all[e.Id] = (e, []);
        all[e.Id].Values.Add((JsonNode)value);
    }

    public IEnumerable<JobStep> Steps()
    {
        if (all.Count == 0) yield break;
        var args = new JsonObject { ["elements"] = new JsonArray(all.Values.Select(x => (JsonNode)new JsonObject { ["element"] = x.Element.UniqueId, ["values"] = x.Values }).ToArray()) };
        if (a.Has("over_hand_changes")) args["over_hand_changes"] = a.Flag("over_hand_changes");
        yield return new("element.set", args);
    }
}

sealed class NumberingJob : Job
{
    public override string Name => "job.numbering";
    public override string Title => "Number in order: rooms, doors, windows, columns and everything else that stands on a plan, grid lines, sheets; identical ones get one number";
    public override string Synonyms => "room numbers, door numbering, renumber, number rooms, grid numbering, sheet numbering, label grids, "
        + "element positions, renumber grids, renumber sheets, sequence numbers, apartment numbers, column numbers, assign numbers, clockwise numbers, rooms without numbers, "
        + "number everything again, number doors, number columns";
    public override Field[] Fields =>
    [
        new("category", Kind.Text, "What to number: a category, for example 'Rooms', 'Doors' or OST_Windows") { Optional = true },
        Field.Ref<Level>("level", "Only on this level; if not named, on all, from bottom to top") with { Optional = true },
        new("elements", Kind.Texts, "Or the elements themselves, already in the needed order: numbers in the project or uid") { Optional = true },
        new("param", Kind.Text, "Where to write. If not named, the number for rooms, spaces, areas and sheets, the name for grid lines, the mark for the rest. A type parameter means the types are numbered") { Optional = true },
        .. Counted.Fields("What a number looks like: {n}: the number, {n:00}: with leading zeros, {level}: level name, {type}: type name. For example 2{n:00} or D-{n}"),
        .. Order.Fields("rows"),
        new("same_by", Kind.Texts, "Identical by these parameters get one number, for example [\"Type\"] or [\"Width\", \"Height\"]. Types with the same name from different families are different") { Optional = true },
        new("empty_only", Kind.Bool, "Do not touch what is already numbered. Numbers not by the pattern, for example the marks Revit itself gives new doors, will be named in the reply") { Optional = true },
        OverHand,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, things) = (work.Doc, Things(work, a, also));
        var param = a.TextOr("param") ?? things[0] switch
        {
            SpatialElement => nameof(BuiltInParameter.ROOM_NUMBER), ViewSheet => nameof(BuiltInParameter.SHEET_NUMBER), DatumPlane => nameof(BuiltInParameter.DATUM_TEXT), _ => nameof(BuiltInParameter.ALL_MODEL_MARK),
        };
        // Whichever holds the parameter gets the number: the element or its type.
        Element Bearer(Element e) => Measure.Find(e, param).Count > 0 ? e : doc.GetElement(e.GetTypeId()) is { } type && Measure.Find(type, param).Count > 0 ? type
            : throw new Refusal("not_found", $"'{work.Words(e)}' has no parameter '{param}'", a.Where("param"));
        string Now(Element e) => Measure.Find(e, param)[0].AsString()?.Trim() ?? "";
        string Alike(Element e) => a.Names("same_by") ? string.Join('\n', a.Texts("same_by").Select((name, i) => Alike1(e, name, $"{a.Where("same_by")}[{i}]"))) : Bearer(e).UniqueId;
        string Alike1(Element e, string name, string at)
        {
            var p = Measure.Find(e, name).FirstOrDefault() ?? (doc.GetElement(e.GetTypeId()) is { } type ? Measure.Find(type, name).FirstOrDefault() : null) ?? throw new Refusal("not_found", $"'{work.Words(e)}' has no parameter '{name}'", at);
            // Two families may have types of one name.
            return Measure.Read(p) is var value && value.To is { } to ? to.ToString() : value.Json?.ToJsonString() ?? "";
        }
        (string, object)[] Words(Element e) => [("level", Facts.LevelOf(e)?.Name ?? ""), ("type", doc.GetElement(e.GetTypeId())?.Name ?? "")];

        // The number is given to these, unless what is alike has one already.
        var groups = things.GroupBy(Alike).Select(g => (First: g.First(), All: g.Select(e => (Thing: e, Of: Bearer(e))).DistinctBy(x => x.Of.Id).ToList(), Given: (string?)null)).ToList();
        if (a.Flag("empty_only"))
        {
            var (pattern, odd, torn) = (new Counted(a, []), new List<string>(), new List<string>());
            groups = groups.Select(g =>
            {
                var there = g.All.Where(x => Now(x.Of).Length > 0).ToList();
                var own = there.Where(x => pattern.Fits(Now(x.Of), Words(x.Thing))).ToList();
                odd.AddRange(there.Except(own).Select(x => $"'{Now(x.Of)}' on {work.NameOf(x.Of)}"));
                var (empty, numbers) = (g.All.Except(there).ToList(), own.Select(x => Now(x.Of)).Distinct().ToList());
                if (empty.Count > 0 && numbers.Count > 1)
                {
                    torn.Add($"{string.Join(", ", empty.Select(x => work.NameOf(x.Of)))}: identical ones have {string.Join(" and ", numbers.Take(5))}");
                    empty = [];
                }
                return (g.First, empty, numbers.FirstOrDefault());
            }).Where(g => g.empty.Count > 0).ToList();
            if (odd.Count > 0) also.Add($"There is a number, but not by pattern '{a.Text("pattern")}', not touched: {odd.Count}: {Counted.Some(odd, 20)}. To give them new ones: name them in elements, without empty_only");
            if (torn.Count > 0) also.Add($"Left without a number: identical ones have different numbers. {Counted.Some(torn, 10)}");
            if (groups.Count == 0) also.Add(odd.Count + torn.Count == 0 ? "Everything is already numbered" : "There is nothing more to give a number to");
        }
        if (groups.Count == 0) yield break;
        var renamed = groups.SelectMany(g => g.All).Select(x => x.Of.Id).ToHashSet();
        // All others of the same sort keep theirs, on whatever level they stand.
        var sort = Bearer(things[0]) is ElementType ? new FilteredElementCollector(doc).WhereElementIsElementType() : new FilteredElementCollector(doc).WhereElementIsNotElementType();
        var taken = sort.OfCategoryId(things[0].Category.Id).Where(e => !renamed.Contains(e.Id) && Measure.Find(e, param) is [{ StorageType: StorageType.String }, ..]).Select(Now).ToHashSet();
        var (counted, values) = (new Counted(a, taken), new Values(a));
        foreach (var (first, all, given) in groups)
        {
            var number = given ?? counted.Next(Words(first));
            foreach (var x in all) values.Put(x.Of, param, a.Where("param"), number, double.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null);
        }
        counted.Tell(also);
        foreach (var step in values.Steps()) yield return step;
    }

    static List<Element> Things(Work work, Args a, List<string> also)
    {
        if (a.Names("elements") == a.Names("category")) throw new Refusal("bad_args", "Name one thing: category or elements", a.Where("category"));
        if (a.Names("elements"))
            return a.Texts("elements").Select((text, i) => work.Find(text, typeof(Element), at: $"{a.Where("elements")}[{i}]") ?? throw new Refusal("not_found", $"There is no element '{text}' in the model", $"{a.Where("elements")}[{i}]"))
                .DistinctBy(e => e.Id).ToList() is { Count: > 0 } named ? named : throw new Refusal("bad_args", "Not a single element is named", a.Where("elements"));
        var (sort, level) = (work.Sorts.Of(a, "category"), a.Has("level") ? work.Get<Level>(a, "level") : null);
        var all = new FilteredElementCollector(work.Doc).OfCategoryId(sort.Id).WhereElementIsNotElementType()
            .Where(e => e is not FamilyInstance { SuperComponent: not null } && work.Stage.Has(e))
            .Select(e => (Element: e, Level: Facts.LevelOf(e))).Where(x => level is null || x.Level?.Id == level.Id).ToList();
        // A room without walls around it is counted neither on a drawing nor in a schedule.
        var open = all.Where(x => x.Element is SpatialElement { Area: 0 }).ToList();
        if (open.Count > 0) also.Add($"Not numbered because not enclosed or not placed: {open.Count} — {Counted.Some(open.Select(x => $"'{x.Element.Name}'").ToList(), 20)}");
        all = all.Except(open).ToList();
        if (all.Count == 0) throw new Refusal("not_found", $"'{sort.Name}'{(level is null ? "" : $" on level '{level.Name}'")}: there are no such elements in phase '{work.Stage.Phase.Name}'{(open.Count > 0 ? $", except not enclosed and not placed ones: {open.Count}" : "")}", a.Where("category"));
        // A sheet stands nowhere: sheets go as their numbers do now.
        if (all[0].Element is ViewSheet) return all.Select(x => x.Element).OrderBy(e => Pattern.Ordered(((ViewSheet)e).SheetNumber), StringComparer.Ordinal).ToList();
        return all.GroupBy(x => x.Level?.Id).OrderBy(g => g.First().Level?.ProjectElevation ?? double.MinValue).SelectMany(g => Order.Of(a, g.Select(x => x.Element), Order.Middle)).ToList();
    }
}

/// <summary>Puts one thing into every free enclosed place of a level, in the order asked for.</summary>
abstract class FillJob : Job
{
    protected abstract string Command { get; }
    protected abstract BuiltInCategory Category { get; }
    protected abstract Field Called { get; }
    protected virtual Field Pattern => Counted.Fields("Numbers: {n}: the number, {n:00}: with leading zeros, {level}: level name. For example 1{n:00}")[0];

    /// <summary>A middle of every free place not smaller than asked, and how many were smaller. What it makes is taken back.</summary>
    protected abstract (List<XYZ> Places, int Small) Free(Work work, Level level, ViewPlan plan, double least);

    public override Field[] Fields =>
    [
        Field.Ref<Level>("level", "Level"), Called,
        Pattern, .. Counted.Fields("").Skip(1),
        .. Order.Fields("rows"),
        new("least_m2", Kind.Number, "Skip places smaller than this: shafts, niches, m²") { Optional = true, Otherwise = 1, Min = 0, Max = 1e6 },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, level, least) = (work.Doc, work.Get<Level>(a, "level"), UnitUtils.ConvertToInternalUnits(a.Number("least_m2"), UnitTypeId.SquareMeters));
        var counted = a.Has("pattern") ? new Counted(a, new FilteredElementCollector(doc).OfCategory(Category).OfType<SpatialElement>().Select(r => r.Number).ToHashSet()) : null;
        // Where each of them has its middle is known only once something is there.
        var ((places, small), _) = work.Transact.Learn("Archi: enclosed places", a.At, () =>
        {
            var plan = doc.GetElement(level.FindAssociatedPlanViewId()) as ViewPlan ?? ViewPlan.Create(doc, Draw.FamilyType(doc, ViewFamily.FloorPlan), level.Id);
            return Free(work, level, plan, least);
        });
        if (small > 0) also.Add($"Places smaller than {a.Number("least_m2")} m² skipped: {small}");
        if (places.Count == 0) { also.Add($"There are no free enclosed places on level '{level.Name}'"); yield break; }
        foreach (var at in Order.Of(a, places, p => p))
        {
            var asked = new JsonObject { ["level"] = level.UniqueId, ["point_mm"] = Plan.Point(at) };
            if (a.Has("name")) asked["name"] = a.Text("name");
            if (counted is not null) asked["number"] = counted.Next(("level", level.Name));
            yield return new(Command, asked);
        }
        counted?.Tell(also);
    }
}

sealed class RoomsJob : FillJob
{
    public override string Name => "job.rooms";
    public override string Title => "Rooms in all enclosed places of a level that do not have them yet, with numbers in order";
    public override string Synonyms => "place rooms, rooms on the whole floor, place all rooms, auto place rooms, place rooms automatically, "
        + "fill the floor with rooms";
    protected override string Command => "room.create";
    protected override BuiltInCategory Category => BuiltInCategory.OST_Rooms;
    protected override Field Called => new("name", Kind.Text, "Name; it is refined later by room.change") { Optional = true, Otherwise = "Room" };

    protected override (List<XYZ> Places, int Small) Free(Work work, Level level, ViewPlan plan, double least)
    {
        var doc = work.Doc;
        var free = doc.get_PlanTopology(level, work.Stage.Phase).Circuits.Cast<PlanCircuit>().Where(c => !c.IsRoomLocated).ToList();
        var tried = free.Where(c => c.Area >= least).Select(c => doc.Create.NewRoom(doc.Create.NewRoom(work.Stage.Phase), c)).ToList();
        doc.Regenerate();
        return (tried.Select(Heart.Of).OfType<XYZ>().ToList(), free.Count - tried.Count);
    }
}

/// <summary>
/// Which rooms make a flat, how many of them are living ones and how large it is. The words that tell a living room and
/// the shares of open ones come with the request: they stand in the norms of a country, and the norms change.
/// </summary>
sealed class ApartmentsJob : Job
{
    public override string Name => "job.apartments";
    public override string Title => "Apartment breakdown: which rooms make up an apartment (by doors), its number, room count, living, usable and total area with coefficients; write into room parameters";
    public override string Synonyms => "apartment area, living area, total apartment area, apartment layout, calculate apartment areas, balcony coefficient, apartment schedule, "
        + "usable area, apartment mix, rooms per apartment, net area of apartments, split into apartments, group rooms into apartments, "
        + "split floor into apartments";
    public override Field[] Fields =>
    [
        Field.Ref<Level>("level", "Only this level; if not named, all, from bottom to top") with { Optional = true },
        new("common", Kind.Texts, "Common places that separate apartments from one another: words from their names, for example [\"stair\", \"common corridor\", \"elevator\"], room numbers or uid") { Optional = true },
        new("grouped_by", Kind.Text, "Room parameter where the apartment number already stands: then apartments are taken by it, not by doors. One number on two floors is one apartment only if a stair inside it connects them") { Optional = true },
        new("kinds", Kind.List, "Rooms by words from names; the first matching row. What is not named is non-living and goes into the usable area in full")
        {
            Item =
            [
                new("names", Kind.Texts, "Words from names"), new("living", Kind.Bool, "Habitable room") { Optional = true },
                new("coefficient", Kind.Number, "For loggias, balconies, terraces: with which coefficient their area goes into the total one. They do not go into the usable one") { Optional = true, Min = 0, Max = 1 },
            ],
        },
        new("digits", Kind.Number, "To how many decimal places to round the area of each room, m², and once more after the coefficient; the rounded ones are summed") { Optional = true, Otherwise = 2, Whole = true, Min = 0, Max = 4 },
        .. Counted.Fields("Apartment numbers: {n}: the number, {level}: level name").Select(f => f.Name == "pattern" ? f with { Optional = true, Otherwise = "{n}" } : f),
        .. Order.Fields("clockwise"),
        new("write", Kind.Group, "Into which room parameters to write. Without this field, only calculate")
        {
            Optional = true, Item = Written.Select(w => new Field(w.Name, Kind.Text, w.Title) { Optional = true }).ToArray(),
        },
        OverHand,
    ];

    static readonly (string Name, string Title)[] Written =
    [
        ("number", "Apartment number"), ("rooms", "Number of habitable rooms"), ("living_m2", "Living area of the apartment"), ("useful_m2", "Usable area: living and non-living, without open ones"),
        ("total_m2", "Total area: usable and open ones with coefficients"), ("coefficient", "Coefficient of this room"), ("room_m2", "Area of this room with the coefficient"),
    ];

    /// <summary>A room as the flat counts it.</summary>
    sealed record Part(Room Room, string Called, double Area, bool Living, double? Share, double Counts);

    sealed record Flat(string Number, List<Part> Parts, XYZ Entrance)
    {
        public int Living => Parts.Count(p => p.Living);
        public double LivingArea => Parts.Where(p => p.Living).Sum(p => p.Area);
        public double Useful => Parts.Where(p => p.Share is null).Sum(p => p.Area);
        public double Total => Parts.Sum(p => p.Counts);
        public List<Level> Levels => Parts.Select(p => p.Room.Level).DistinctBy(l => l.Id).OrderBy(l => l.ProjectElevation).ToList();
    }

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, phase, digits) = (work.Doc, work.Stage.Phase, a.Whole("digits", 2));
        if (a.Has("grouped_by") == a.Names("common")) throw new Refusal("bad_args", "Apartments are separated either by doors, then name the common places (common), or by existing numbers (grouped_by)", a.Where("common"));
        var level = a.Has("level") ? work.Get<Level>(a, "level") : null;
        var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Area > 0 && Stage.Of(r)?.Id == phase.Id && (level is null || r.LevelId == level.Id)).ToList();
        if (rooms.Count == 0) throw new Refusal("not_found", $"There are no rooms {(level is null ? "" : $"on level '{level.Name}' ")}in phase '{phase.Name}'", a.Where("level"));
        if (AreaVolumeSettings.GetAreaVolumeSettings(doc).GetSpatialElementBoundaryLocation(SpatialElementType.Room) != SpatialElementBoundaryLocation.Finish)
            also.Add("Room areas in this project are not computed to the finish face of the walls, while the standards compute to it. To fix: area_settings.set");

        var parts = rooms.Select(r => Told(r, a.List("kinds"), digits)).ToDictionary(p => p.Room.Id);
        var (flats, common, other, loose) = (new List<Flat>(), new List<Room>(), new List<List<Part>>(), new List<Room>());
        if (a.Has("grouped_by"))
        {
            (var numbered, loose) = Flats.Numbered(doc, phase, rooms, a.Text("grouped_by"), a.Where("grouped_by"), also);
            flats = numbered.Select(f => new Flat(f.Number, f.Rooms.Select(r => parts[r.Id]).ToList(), XYZ.Zero)).ToList();
        }
        else
        {
            common = rooms.Where(r => a.Texts("common").Any(word => word == r.UniqueId || Work.Same(word, r.Number) || Titled(r).Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var (word, i) in a.Texts("common").Select((word, i) => (word, i)))
                if (!common.Any(r => word == r.UniqueId || Work.Same(word, r.Number) || Titled(r).Contains(word, StringComparison.OrdinalIgnoreCase))) also.Add($"common[{i}]: there are no rooms '{word}'");
            var shared = common.Select(r => r.Id).ToHashSet();
            var doors = Ways.Between(doc, phase, rooms, parts.Values.Where(p => p.Share is not null).Select(p => p.Room.Id).ToHashSet());
            var counted = new Counted(a, []);
            foreach (var floor in rooms.Where(r => !shared.Contains(r.Id)).GroupBy(r => r.LevelId).OrderBy(g => g.First().Level.ProjectElevation))
            {
                var found = Together(floor.ToList(), doors).Select(g => (Parts: g.Select(r => parts[r.Id]).ToList(), In: doors.Where(d => shared.Contains(d.One) != shared.Contains(d.Other) && g.Any(r => r.Id == d.One || r.Id == d.Other)).ToList())).ToList();
                other.AddRange(found.Where(f => f.Parts.All(p => !p.Living)).Select(f => f.Parts));
                foreach (var f in Order.Of(a, found.Where(f => f.Parts.Any(p => p.Living)), f => f.In.Count > 0 ? f.In[0].At : Order.Middle(f.Parts[0].Room)))
                {
                    var number = counted.Next(("level", floor.First().Level.Name));
                    if (f.In.Count == 0) also.Add($"Apartment {number}: there is no door to a common room, but there is {string.Join(", ", f.Parts.Take(5).Select(p => p.Called))}");
                    flats.Add(new(number, f.Parts, XYZ.Zero));
                }
            }
        }

        static JsonArray Names(IEnumerable<Room> some) => new(some.Select(r => (JsonNode)Called(r)).ToArray());
        var told = new JsonObject
        {
            ["apartments"] = new JsonArray(flats.Select(f => (JsonNode)new JsonObject
            {
                ["number"] = f.Number, ["level"] = string.Join(", ", f.Levels.Select(l => l.Name)), ["rooms"] = f.Living, ["living_m2"] = Math.Round(f.LivingArea, digits), ["useful_m2"] = Math.Round(f.Useful, digits), ["total_m2"] = Math.Round(f.Total, digits),
                ["parts"] = new JsonArray(f.Parts.OrderBy(p => Pattern.Ordered(p.Room.Number), StringComparer.Ordinal).Select(p => (JsonNode)$"{p.Called} {p.Area.ToString(CultureInfo.InvariantCulture)}{(p.Share is { } s ? $" × {s.ToString(CultureInfo.InvariantCulture)}" : "")}").ToArray()),
            }).ToArray()),
        };
        // Rooms that nobody has given a flat yet are not common ones.
        if (a.Has("grouped_by")) told["without_number"] = Names(loose);
        else (told["common"], told["not_apartments"]) = (Names(common), new JsonArray(other.Select(g => (JsonNode)Names(g.Select(p => p.Room))).ToArray()));
        yield return new(told);

        if (a.Group("write") is not { } write) yield break;
        var values = new Values(a);
        foreach (var f in flats)
            foreach (var p in f.Parts)
            {
                void Put(string name, double number, string? unit = null)
                {
                    if (write.Has(name)) values.Put(p.Room, write.Text(name), write.Where(name), Math.Round(number, 4).ToString("0.####", CultureInfo.InvariantCulture), Math.Round(number, 4), unit);
                }
                if (write.Has("number")) values.Put(p.Room, write.Text("number"), write.Where("number"), f.Number, double.TryParse(f.Number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null);
                Put("rooms", f.Living);
                Put("living_m2", f.LivingArea, "m2");
                Put("useful_m2", f.Useful, "m2");
                Put("total_m2", f.Total, "m2");
                Put("coefficient", p.Share ?? 1);
                Put("room_m2", p.Counts, "m2");
            }
        foreach (var step in values.Steps()) yield return step;
    }

    static string Titled(Room r) => r.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() ?? "";
    static string Called(Room r) => $"{r.Number} {Titled(r)}";

    static Part Told(Room room, Args[] kinds, int digits)
    {
        var kind = kinds.FirstOrDefault(k => k.Texts("names").Any(word => Titled(room).Contains(word, StringComparison.OrdinalIgnoreCase)));
        if (kind is not null && kind.Flag("living") && kind.Has("coefficient")) throw new Refusal("bad_args", "A living room counts toward the area in full; a coefficient is only for open rooms", kind.Where("coefficient"));
        var area = Math.Round(UnitUtils.ConvertFromInternalUnits(room.Area, UnitTypeId.SquareMeters), digits, MidpointRounding.AwayFromZero);
        double? share = kind?.Has("coefficient") == true ? kind.Number("coefficient") : null;
        return new(room, Called(room), area, kind?.Flag("living") == true, share, Math.Round(area * (share ?? 1), digits, MidpointRounding.AwayFromZero));
    }

    /// <summary>Rooms that one can walk between without leaving through a common place.</summary>
    static List<List<Room>> Together(List<Room> rooms, List<Ways.Way> ways)
    {
        var group = rooms.ToDictionary(r => r.Id, r => r.Id);
        ElementId Root(ElementId id) { while (group[id] != id) id = group[id]; return id; }
        foreach (var way in ways)
            if (group.ContainsKey(way.One) && group.ContainsKey(way.Other)) group[Root(way.One)] = Root(way.Other);
        return rooms.GroupBy(r => Root(r.Id)).Select(g => g.ToList()).ToList();
    }
}

/// <summary>Flats whose number already stands in a parameter of their rooms.</summary>
static class Flats
{
    /// <returns>The flats by their numbers from below up, and the rooms without a number.</returns>
    public static (List<(string Number, List<Room> Rooms)> Found, List<Room> Loose) Numbered(Document doc, Phase phase, List<Room> rooms, string parameter, string at, List<string> also)
    {
        string Number(Room r) => (Measure.Find(r, parameter).FirstOrDefault() ?? throw new Refusal("not_found", $"Rooms have no parameter '{parameter}'", at)) is var p
            ? p.AsString() ?? p.AsValueString() ?? "" : "";
        var (numbered, found, apart, stairs) = (rooms.ToLookup(r => Number(r).Trim()), new List<(string Number, List<Room> Rooms)>(), new List<string>(), (List<(ElementId From, ElementId To)>?)null);
        foreach (var g in numbered.Where(g => g.Key.Length > 0))
        {
            // The flats of a storey are often counted from 1 on each: only a stair inside makes one flat of two storeys.
            var storeys = g.GroupBy(r => r.LevelId).Select(s => s.ToList()).OrderBy(s => s[0].Level.ProjectElevation).ToList();
            if (storeys.Count > 1)
                foreach (var (from, to) in stairs ??= Ways.Up(doc, phase, rooms))
                    if (storeys.Find(s => s.Any(r => r.Id == from)) is { } low && storeys.Find(s => s.Any(r => r.Id == to)) is { } up && low != up)
                    {
                        low.AddRange(up);
                        storeys.Remove(up);
                    }
            if (storeys.Count > 1) apart.Add($"'{g.Key}' — {string.Join(", ", storeys.Select(s => s[0].Level.Name))}");
            found.AddRange(storeys.Select(s => (g.Key, s)));
        }
        if (apart.Count > 0) also.Add($"One number on different floors with no stair between them inside the apartment, counted as different apartments: {Counted.Some(apart, 20)}");
        return ([.. found.OrderBy(f => Pattern.Ordered(f.Number), StringComparer.Ordinal).ThenBy(f => f.Rooms.Min(r => r.Level.ProjectElevation))], numbered[""].ToList());
    }
}

/// <summary>Where one can pass from room to room.</summary>
static class Ways
{
    public sealed record Way(ElementId One, ElementId Other, XYZ At, Element By);

    /// <summary>The rooms that stairs lead from and to.</summary>
    public static List<(ElementId From, ElementId To)> Up(Document doc, Phase phase, List<Room> rooms)
    {
        ElementId? At(XYZ p, double z) => rooms.Where(r => r.IsPointInRoom(new(p.X, p.Y, z + 300.0.Ft()))).MaxBy(r => r.Level.ProjectElevation)?.Id;
        return new FilteredElementCollector(doc).OfClass(typeof(Stairs)).Cast<Stairs>().Where(s => Stage.Stands(s, phase)).Where(s => s.GetStairsRuns().Count > 0).Select(s => new StairShape(s))
            .Select(s => (From: At(s.Runs[0].Start.Off(-300, 0), s.Low), To: At(s.Runs[^1].End.Off(300, 0), s.Low + s.Runs[^1].Run.TopElevation))).Where(x => x is { From: not null, To: not null }).Select(x => (x.From!, x.To!)).ToList();
    }

    /// <summary>
    /// Through doors, through openings that begin at the floor, and across lines that part one space into rooms. A way to
    /// a balcony may be drawn as a window with a door in it.
    /// </summary>
    public static List<Way> Between(Document doc, Phase phase, List<Room> rooms, HashSet<ElementId> balconies)
    {
        var known = rooms.Select(r => r.Id).ToHashSet();
        var ways = new List<Way>();
        // A room is often given more height than its storey has, and then it reaches into the one above.
        Room? Within(XYZ p) => rooms.Where(r => r.IsPointInRoom(p)).MaxBy(r => r.Level.ProjectElevation);
        void Add(Room? one, Room? other, XYZ at, Element by)
        {
            if (one is not null && other is not null && one.Id != other.Id && known.Contains(one.Id) && known.Contains(other.Id)) ways.Add(new(one.Id, other.Id, at, by));
        }
        foreach (var sort in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
            foreach (var way in new FilteredElementCollector(doc).OfCategory(sort).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(d => Stage.Stands(d, phase)))
            {
                var (one, other) = (way.get_FromRoom(phase), way.get_ToRoom(phase));
                if (way.Host is Wall wall && doc.GetElement(way.LevelId) is Level level && new[] { one, other }.Any(r => r is null || r.LevelId != level.Id))
                {
                    var (at, off) = (Order.Middle(way), way.FacingOrientation * (wall.Width / 2 + 200.0.Ft()));
                    at = new(at.X, at.Y, level.ProjectElevation + 300.0.Ft());
                    if (Within(at + off) is { } ahead && Within(at - off) is { } behind) (one, other) = (ahead, behind);
                }
                if (sort == BuiltInCategory.OST_Doors || one is not null && balconies.Contains(one.Id) || other is not null && balconies.Contains(other.Id)) Add(one, other, Order.Middle(way), way);
            }
        foreach (var opening in new FilteredElementCollector(doc).OfClass(typeof(Opening)).Cast<Opening>())
        {
            if (opening.Host is not Wall wall || !Stage.Stands(wall, phase) || opening.get_BoundingBox(null) is not { } box) continue;
            var (middle, off) = (new XYZ((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, box.Min.Z + 300.0.Ft()), wall.Orientation * (wall.Width / 2 + 200.0.Ft()));
            var (one, other) = (Within(middle + off), Within(middle - off));
            // A hatch in the wall is no way.
            if (one is not null && box.Min.Z - one.Level.ProjectElevation < 300.0.Ft()) Add(one, other, middle, opening);
        }
        using var options = new SpatialElementBoundaryOptions();
        var parted = rooms.SelectMany(r => r.GetBoundarySegments(options).SelectMany(loop => loop).Select(s => (Room: r, Segment: s))).Where(x => doc.GetElement(x.Segment.ElementId) is CurveElement).GroupBy(x => x.Segment.ElementId);
        foreach (var line in parted)
        {
            var sides = line.DistinctBy(x => x.Room.Id).ToList();
            for (int i = 1; i < sides.Count; i++) Add(sides[0].Room, sides[i].Room, sides[0].Segment.GetCurve().Evaluate(0.5, true), doc.GetElement(line.Key));
        }
        return ways;
    }
}
