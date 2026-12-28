using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What the chains of every sort of view are made with.</summary>
abstract class Chains(Work work, View view, double offsetMm, double stepMm, List<string> also)
{
    const int Most = 10;

    /// <summary>A place a chain may hold on to and where it stands along the chain, mm.</summary>
    protected sealed record Spot(double At, JsonObject Ref);

    protected readonly Work work = work;
    protected readonly Document doc = view.Document;
    protected readonly View view = view;
    protected readonly List<string> also = also;
    protected readonly double offsetMm = offsetMm, stepMm = stepMm;
    /// <summary>What Revit lists on the view, though it may be hidden there by something else.</summary>
    protected readonly HashSet<ElementId> shown = new FilteredElementCollector(view.Document, view.Id).ToElementIds().ToHashSet();
    /// <summary>The heads of axes and levels. A line through one of them would strike out its name.</summary>
    protected readonly List<(DatumPlane Datum, XYZ End, Patch Patch)> names = Heads.On(view);
    /// <summary>Permanent ids of what the chains worked out so far hold on to.</summary>
    protected readonly HashSet<string> held = [];
    /// <summary>The places the chains measure, each on the way its chain goes, mm.</summary>
    protected readonly List<(XYZ Along, double At)> places = [];
    /// <summary>What could not be done, by the words before the names and after them: on a real plan one reason holds for dozens.</summary>
    readonly List<(string Before, string After, List<string> Names)> missed = [];
    /// <summary>Millimetres of the model for a millimetre of paper.</summary>
    protected double Scale => view.Scale;

    /// <summary>What all that the job puts on a view is numbered by.</summary>
    public static string Prefix(View view) => $"auto-{view.Id.Value}-";
    /// <summary>Each chain from its first place to its last: what its segments must add up to, and where no number of another one may lie.</summary>
    public Dictionary<string, (XYZ From, XYZ To)> Lines { get; } = [];
    /// <summary>Where lines go from the building or a wall to the chains, through the inner rows too: no number may lie there either.</summary>
    public List<(XYZ From, XYZ To)> Crossings { get; } = [];
    /// <summary>For a dimension of one segment at the end of a row: the way out of the row, where a number without room goes.</summary>
    public Dictionary<string, XYZ> Outwards { get; } = [];

    /// <summary>What view.datums is asked for before anything is drawn, when the names of levels stand on the building or where the marks come, and what is wrong while they stay there.</summary>
    public (JsonObject Args, string Wrong)? Aside { get; protected set; }

    /// <summary>One dimension or mark as it has to be.</summary>
    /// <param name="Or">What to put instead when Revit does not put that.</param>
    public sealed record Wanted(string Command, JsonObject Args, JsonObject? Or = null)
    {
        public string Id => Args["id"]!.ToString();
    }

    public abstract IEnumerable<Wanted> All();

    protected static JsonObject Item(string key, Element e, string? part = null)
    {
        var item = new JsonObject { [key] = e.UniqueId };
        if (part is not null) item["part"] = part;
        return item;
    }

    /// <summary>The place as dimension.create would find it, or nothing when it cannot be held or is not across the chain.</summary>
    protected Spot? Find(JsonObject item, XYZ along, bool quiet = false)
    {
        try
        {
            var side = Sides.Of(work, view, Args.Check(item.DeepClone(), Sides.Item, "auto"), probe: true);
            // A point has no side of its own: it is measured whichever way the chain goes.
            return side.Normal.IsZeroLength() || Math.Abs(side.Normal.DotProduct(along)) > 0.999 ? new(side.Point.DotProduct(along).Mm(), item) : null;
        }
        catch (Refusal r)
        {
            if (!quiet && item.First(p => p.Key != "part").Value!.ToString() is var uid) Miss("Cannot dimension", work.ByUid(uid) is { } e ? Called(work, e) : uid, $": {r.Message}");
            return null;
        }
    }

    protected void Miss(string before, string name, string after = "")
    {
        if (missed.FirstOrDefault(m => m.Before == before && m.After == after) is not { Names: { } names }) missed.Add((before, after, names = []));
        if (!names.Contains(name)) names.Add(name);
    }

    /// <summary>Tells what was missed, each reason once for all it concerns. To be called when all is worked out.</summary>
    public void TellMissed() => also.AddRange(missed.Select(m => $"{m.Before} {Few(m.Names)}{m.After}"));

    /// <summary>The nearest place for a line from here outwards that does not run through the head of an axis or a level. Those it had to pass are named in the end.</summary>
    /// <param name="row">How far out the line would stand, mm.</param>
    protected double Past(double row, List<Spot> spots, XYZ along, XYZ out_, List<(DatumPlane Datum, XYZ End, Patch Patch)> passed)
    {
        var clear = 1.5 * Scale;
        double Middle(Patch p) => p.Centre.DotProduct(out_).Mm();
        double Deep(Patch p) => p.Reach(out_, view.ViewDirection).Mm() + clear;
        while (names.Where(h => h.Patch.Centre.DotProduct(along).Mm() is var at && h.Patch.Reach(along, view.ViewDirection).Mm() is var beside
            && spots[0].At - beside < at && at < spots[^1].At + beside && Math.Abs(Middle(h.Patch) - row) < Deep(h.Patch)).ToList() is { Count: > 0 } met)
        {
            passed.AddRange(met);
            row = met.Max(h => Middle(h.Patch) + Deep(h.Patch)) + 0.01 * Scale;
        }
        return row;
    }

    /// <summary>What was in the way, and how far it has to go for the lines to stand before it.</summary>
    /// <param name="from">Where the building ends on that side, mm.</param>
    /// <param name="need">How far the last line would have stood from it.</param>
    protected void Tell(string side, List<(DatumPlane Datum, XYZ End, Patch Patch)> passed, XYZ out_, double from, double need)
    {
        if (passed.Count == 0) return;
        var names = string.Join(", ", passed.Select(p => p.Datum.Name).Distinct().Order(StringComparer.Ordinal));
        var level = passed[0].Datum is Level;
        also.Add($"{side}: {(level ? "level heads" : "grid bubbles")} {names} stand {passed.Min(p => p.End.DotProduct(out_).Mm()) - from:0} mm from the building, but the chains in front of them need {need + 2 * Scale:0} mm: "
            + $"those that did not fit stand beyond the {(level ? "heads" : "bubbles")}. view.datums will move the {(level ? "heads" : "bubbles")} out past the chains");
    }

    /// <summary>Of rows over the same places only the last one is drawn: without openings the first of them would be the overall size as well. A row may be of several chains in one line.</summary>
    protected static IEnumerable<(string Kind, List<List<Spot>> Chains)> Different(params (string Kind, List<List<Spot>> Chains)[] rows)
    {
        static string Places(List<List<Spot>> chains) => string.Join(" ", Ordered(chains.SelectMany(c => c)).Select(s => Math.Round(s.At)));
        var all = rows.Select(r => (r.Kind, Chains: r.Chains.Where(c => c.Count > 1).ToList())).Where(r => r.Chains.Count > 0).ToList();
        return all.Where((r, i) => !all.Skip(i + 1).Any(later => Places(later.Chains) == Places(r.Chains)));
    }

    protected static List<Spot> Ordered(IEnumerable<Spot?> spots) =>
        spots.OfType<Spot>().OrderBy(s => s.At).Aggregate(new List<Spot>(), (kept, s) => { if (kept.Count == 0 || s.At - kept[^1].At > 1) kept.Add(s); return kept; });

    /// <summary>Openings, doors, windows and curtain walls set into a wall, those that the view shows.</summary>
    protected List<Element> Inserts(Wall wall) => wall.FindInserts(true, false, true, false).Select(doc.GetElement)
        .Where(e => e is Opening { IsRectBoundary: true } or Wall { WallType.Kind: WallKind.Curtain, Location: LocationCurve { Curve: Line } }
            or FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows } && Shows(e)).ToList();

    protected abstract bool Shows(Element opening);

    protected static string OpeningKey(Element e) => e switch { Opening => "opening", Wall => "wall", _ => "element" };

    /// <param name="from">Where the lines from the building or the wall to the chain begin, a point anywhere along it.</param>
    protected JsonObject Command(string id, List<Spot> spots, XYZ along, XYZ at, XYZ? from = null, XYZ? outwards = null)
    {
        var name = Prefix(view) + id;
        static XYZ On(Spot s, XYZ along, XYZ line) => line + along * (s.At.Ft() - line.DotProduct(along));
        Lines[name] = (On(spots[0], along, at), On(spots[^1], along, at));
        if (from is not null) Crossings.AddRange(spots.Select(s => (On(s, along, from), On(s, along, at))));
        if (outwards is not null) Outwards[name] = outwards;
        places.AddRange(spots.Select(s => (along, s.At)));
        held.UnionWith(spots.SelectMany(s => s.Ref).Where(p => p.Key is not ("part" or "line")).Select(p => p.Value!.ToString()));
        return new()
        {
            ["id"] = name, ["view"] = view.UniqueId, ["refs"] = new JsonArray(spots.Select(s => s.Ref.DeepClone()).ToArray()), ["position_mm"] = Flat.Point(view, at),
        };
    }

    /// <summary>An element in words an agent can call it by.</summary>
    protected static string Called(Work work, Element e) => work.IdOf(e) ?? $"{work.Words(e)} ({e.UniqueId})";

    /// <summary>Not more names than anybody reads.</summary>
    static string Few(IReadOnlyCollection<string> names) => string.Join(", ", names.Take(Most)) + (names.Count > Most ? $" and {names.Count - Most} more" : "");

    public static string Named(Work work, IReadOnlyCollection<Element> all) => Few(all.Select(e => Called(work, e)).ToList());
}

/// <summary>Dimensions of a whole view: of a plan outside and across the rooms, of a section or a facade by heights.</summary>
sealed class DimensionsJob : Job
{
    public override string Name => "job.dimensions";
    public override string Title => "Dimension a whole view: in a plan, chains outside and in rooms; in a section or elevation, heights and spot elevations of openings. A repeat rebuilds its own chains and leaves those a person edited";
    public override string Synonyms => "dimension chain, room dimensions, auto dimension, dimension grids, "
        + "dimension plan, dimension exterior walls, dimension the facade, dimension the plan, dimension the grids, "
        + "interior dimensions, dimension all walls, dimension string";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "Plan, section or elevation", v => v is ViewPlan or ViewSection && v is View { IsTemplate: false }),
        Field.Mm("offset_mm", "Offset of the first chain from the building on the sheet", 2, 200) with { Optional = true, Otherwise = 12 },
        // Enough for a number that does not fit into its segment to stand over the others.
        Field.Mm("step_mm", "Distance between chains on the sheet", 3, 100) with { Optional = true, Otherwise = 10 },
        new("rooms", Kind.Texts, "For a plan: which rooms need interior chains: ids or names, [] means none. Not named: all") { Optional = true },
        new("axes_on", Kind.Texts, $"For a plan: on which sides to put the row of grids and the overall dimension: {string.Join(", ", ViewSide.All)}. Not named: all. The row of openings is put on all sides") { Optional = true },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var view = work.Get<View>(a, "view");
        string? Hidden(BuiltInCategory category) => OnView.Hides(view, Category.GetCategory(work.Doc, category));
        if (Hidden(BuiltInCategory.OST_Dimensions) is { } off) throw new Refusal("not_visible", $"Dimensions will not be visible on view '{view.Name}': {off}. {OnView.Turn(view)}", a.Where("view"));
        var (offset, step) = (a.Number("offset_mm"), a.Number("step_mm"));
        string[]? Named(string field) => !a.Names(field) ? null : view is ViewPlan ? a.Texts(field) : throw new Refusal("bad_args", $"'{view.Name}' is not a plan, {field} means nothing here", a.Where(field));
        var (rooms, sides) = (Named("rooms"), Named("axes_on"));
        if (sides?.Except(ViewSide.All).FirstOrDefault() is { } odd) throw new Refusal("bad_args", $"The view has no side '{odd}'. Available: {string.Join(", ", ViewSide.All)}", a.Where("axes_on"));
        Chains chains = view is ViewPlan plan ? new PlanChains(work, plan, offset, step, rooms, sides, also) : new HeightChains(work, (ViewSection)view, offset, step, also);
        // All are worked out before anything is drawn: the numbers of one chain have to keep off the lines of the next ones.
        var wanted = chains.All().ToList();
        chains.TellMissed();
        var stale = Stale(work, view, wanted, also);
        if (Hidden(BuiltInCategory.OST_SpotElevations) is { } without && wanted.RemoveAll(w => w.Command == "spot.create") > 0) also.Add($"Spot elevations are not placed, they would not be visible: {without}. {OnView.Turn(view)}");
        foreach (var id in stale) yield return new JobStep("element.delete", new JsonObject { ["id"] = id });
        if (chains.Aside is var (datums, wrong))
        {
            var aside = new JobStep("view.datums", datums) { MayFail = true };
            yield return aside;
            if (aside.Refused is { } why) also.Add($"{wrong}. Moving the names aside failed: {why.Message}");
        }

        var room = new TextRoom(view);
        foreach (var (from, to) in wanted.Where(w => w.Command == "dimension.create").Select(w => chains.Lines[w.Id])) room.Reserve(from, to);
        foreach (var (from, to) in chains.Crossings) room.Reserve(from, to, across: true);
        // A chain that was there before this run keeps its numbers where they are.
        var before = new FilteredElementCollector(work.Doc).OfClass(typeof(Dimension)).Where(d => d.OwnerViewId == view.Id).Select(d => d.Id).ToHashSet();
        var (uneven, seen, unseen, refused) = (0, false, new List<(string Id, OnView.Reason Reason)>(), new List<(Chains.Wanted What, Refusal Why)>());
        foreach (var w in wanted)
        {
            if (w.Command == "dimension.create" && work.ById(w.Id) is null) room.Look(a.At);
            // One that Revit does not put is no reason to leave the view without the others.
            var made = new JobStep(w.Command, w.Args) { MayFail = true };
            yield return made;
            if (made.Refused is not null && w.Or is { } or)
            {
                made = new JobStep(w.Command, or) { MayFail = true };
                yield return made;
            }
            if (made.Refused is { } why)
            {
                refused.Add((w, why));
                continue;
            }
            var drawn = work.Doc.GetElement(made.Element);
            // What the view does not show, for example past its crop, is not left there without a word. Where the reason is not sure, the batch tells about it.
            if (!OnView.Shows(drawn) && OnView.Why(work, drawn) is { Unsure: false } reason)
            {
                unseen.Add((w.Id, reason));
                yield return new JobStep("element.delete", new JsonObject { ["id"] = w.Id });
                continue;
            }
            seen = true;
            if (w.Command != "dimension.create" || before.Contains(made.Element) || drawn is not Dimension dimension) continue;
            var (sum, line) = (DimensionKind.Pieces(dimension).Sum(p => DimensionKind.Shown(p) ?? 0), chains.Lines[w.Id]);
            if (Math.Abs(sum.Mm() - line.From.DistanceTo(line.To).Mm()) > 1) uneven++;
            if (room.Place(dimension, chains.Outwards.GetValueOrDefault(w.Id)) is { Count: > 0 } moves) yield return new JobStep("dimension.change", new JsonObject { ["id"] = w.Id, ["segments"] = moves });
        }
        if (!seen && unseen.Count > 0) throw new Refusal("not_visible", $"{unseen[0].Reason.Why}. {unseen[0].Reason.Do}", a.Where("view"));
        if (!seen && refused.Count > 0) throw refused[0].Why;
        foreach (var reason in refused.GroupBy(r => r.Why.Message)) also.Add($"Not placed, the rest is in place: {string.Join(", ", reason.Select(r => Said(work, r.What)))}. {reason.Key}");
        foreach (var reason in unseen.GroupBy(u => u.Reason)) also.Add($"Not placed: {string.Join(", ", reason.Select(u => u.Id))}: {reason.Key.Why}. {reason.Key.Do}");
        if (uneven > 0) also.Add($"Chains whose segment sum does not equal the distance between the outermost places: {uneven}");
        if (room.Crossed > 0) also.Add($"Numbers that were cramped in their place: {room.Crossed}; no free space was found for {room.Left}");
        if (room.Left > 0 && new FilteredElementCollector(work.Doc, view.Id).WherePasses(new ElementMulticlassFilter([typeof(IndependentTag), typeof(SpatialElementTag)])).Any())
            also.Add("Tags are also in the way of the numbers. It comes out cleaner in another order: delete the tags and repeat job.dimensions, then tag.all: it will find them a place between the dimensions");
    }

    /// <summary>A mark by its height and by what it was to stand on, a chain by its number.</summary>
    static string Said(Work work, Chains.Wanted w) => w.Command != "spot.create" ? w.Id
        : $"spot elevation {(w.Args["point_mm"]![1]!.GetValue<double>() / 1000).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} at {string.Join(", ", w.Args["on"]!.AsObject().Where(p => p.Key != "part").Select(p => work.ByUid(p.Value!.ToString()) is { } e ? $"'{work.Words(e)}'" : p.Value!.ToString()))}";

    /// <summary>
    /// What the job has put on the view before and what is wanted otherwise now, or not at all: it is taken away and drawn anew.
    /// What a person has changed since is left as it is, and the job does not ask for it any more.
    /// </summary>
    static List<string> Stale(Work work, View view, List<Chains.Wanted> wanted, List<string> also)
    {
        var prefix = Chains.Prefix(view);
        var stale = new List<string>();
        foreach (var old in new FilteredElementCollector(work.Doc).OfClass(typeof(Dimension)).Where(d => d.OwnerViewId == view.Id && work.IdOf(d)?.StartsWith(prefix, StringComparison.Ordinal) == true).ToList())
        {
            var (id, known) = (work.IdOf(old)!, work.Look(old));
            var now = wanted.FirstOrDefault(w => w.Id == id);
            var state = known.Kind?.TryRead(work, old);
            bool Is(JsonObject? asked) => asked is not null && state is not null && Sheet.Compare(work, known.Kind!.Fields, JsonNode.Parse(asked.ToJsonString())!.AsObject(), state).Ok;
            // What had to be put otherwise the last time stands well.
            if (now is { Or: { } or } && !Is(now.Args) && Is(or)) wanted[wanted.IndexOf(now)] = now = new(now.Command, or);
            var same = Is(now?.Args);
            if (known.Ours && known.ByHand is null)
            {
                if (!same) stale.Add(id);
                continue;
            }
            if (now is not null) wanted.Remove(now);
            if (same) continue;
            var lacks = now is null ? [] : Holds(now.Args).Except(Holds(state ?? [])).Select(work.ByUid).OfType<Element>().ToList();
            also.Add($"'{id}' was edited by a person after Archi, left as is{(lacks.Count > 0 ? $". Not attached there: {Chains.Named(work, lacks)}" : "")}");
        }
        return stale;

        static HashSet<string> Holds(JsonObject values) => (values["refs"] as JsonArray ?? []).Append(values["on"]).OfType<JsonObject>().SelectMany(r => r).Where(p => p.Key is not ("part" or "line" or "cannot") && p.Value is not null).Select(p => p.Value!.ToString()).ToHashSet();
    }
}
