using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// A stair the way a designer tells it: where the first step is, where it leads, and how every next run goes on from the
/// one below. Lengths of runs, places of landings and the number of steps follow from that.
/// </summary>
sealed class StairKind : ElementKind
{
    public override string Name => "stair";
    public override string Group => "stairs";
    public override string Title => "stair of runs and landings";
    public override string Synonyms => "make the stair wider, "
        + "flight of stairs, stair from floor to floor, stair between levels, winders, stair landing, porch steps, staircase, stairs between levels, "
        + "steps, run, stringer, stair width, number of steps, stairwell, winder, stair to second floor, spiral staircase, attic stair, run width, "
        + "step height, tread, riser, spiral stair, landing, riser and tread";
    public override bool Is(Element e) => e is Stairs;
    public override Field[] Fields =>
    [
        Field.Ref<StairsType>("type", "Stair type: material, stringers, rise and tread limits come from it"), .. Ends.Fields("stairs"),
        new("start_mm", Kind.Point, "Start: middle of the front edge of the first step [x, y], mm") { Moves = true },
        new("direction_deg", Kind.Number, "Where the first run rises, degrees: 0 along X, 90 along Y") { Min = -360, Max = 360, Moves = true },
        Field.Mm("width_mm", "Run width (by default the smallest for the type)", 100, 1e5) with { Optional = true },
        Field.Mm("tread_mm", "Tread width (by default the smallest for the type)", 50, 5000) with { Optional = true },
        new("risers", Kind.Number, "Total number of risers (by default as many as keep the rise within the maximum for the type)") { Optional = true, Whole = true, Computed = true, Min = 2, Max = 1000 },
        Field.Mm("riser_mm", "Riser height, if exactly this one is needed", 10, 1000) with { Optional = true, Computed = true },
        Field.Mm("below_mm", "How far the first run goes below the bottom of the stair, through the finish floor to the slab, usually the floor thickness (default 0). Deeper than where the underside of the run meets the front of the step there is no concrete", 0, 5000) with { Optional = true },
        new("runs", Kind.List, "Runs from bottom to top. If not given, one straight run")
        {
            Optional = true, Filled = true,
            Item =
            [
                new("risers", Kind.Number, "Risers in the run. Where not given, the rest is divided equally") { Optional = true, Whole = true, Min = 1, Max = 1000 },
                new("turn", Kind.Choice, "Which way this run turns from the previous one: straight, left, right, back on its left or right. Not needed for the first run") { Optional = true, Options = Turns },
                Field.Mm("landing_mm", "Depth of the landing before the run, from the nearest step to the far edge (by default the run width)", 1, 1e5) with { Optional = true },
                Field.Mm("gap_mm", "Gap between runs at a turn (default 0)", 0, 1e5) with { Optional = true },
                Field.Mm("shift_mm", "On a turn back: how much earlier the run starts than the previous one ended (default 0)", -1e5, 1e5) with { Optional = true },
                Field.Mm("notch_mm", "On a turn back: how far the gap goes into the landing (default 0)", 0, 1e5) with { Optional = true },
                new("winders", Kind.Number, "Winders instead of a landing: how many in a 90-degree corner, all meeting at the inner corner. Only in assembled types; null: none, a landing") { Optional = true, None = true, Whole = true, Min = 2, Max = 20 },
                Field.Mm("radius_mm", "Run along an arc: radius at the middle of the run; null: a straight run", 100, 1e6) with { Optional = true, None = true },
                new("bend", Kind.Choice, "Run along an arc: which way it curves") { Optional = true, None = true, Options = ["left", "right"] },
            ],
        },
        new("top_tread", Kind.Bool, "Top step flush with the top of the stair (usually no: the last riser leads straight onto the floor)") { Optional = true },
        new("top_landing_mm", Kind.Contour, "Landing at the very top, if it is part of the stair: corners [x, y], mm; null: none") { Optional = true, None = true, Moves = true },
        Field.Ref<RailingType>(Edges[0], "Railing on the left edge going up: type; null: none. It follows the stair by itself") with { Optional = true, None = true },
        Field.Ref<RailingType>(Edges[1], "Railing on the right edge: type; null: none") with { Optional = true, None = true },
    ];

    public static readonly Ends Ends = new(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM, BuiltInParameter.STAIRS_BASE_OFFSET, BuiltInParameter.STAIRS_TOP_LEVEL_PARAM, BuiltInParameter.STAIRS_TOP_OFFSET);
    static readonly string[] Edges = ["left_railing", "right_railing"];
    static readonly string[] Turns = ["straight", "left", "right", "back_left", "back_right"];

    /// <summary>How far the first flight goes down past its foot. Its slab comes to an edge where the underside meets the front of the first step: below that there is no concrete, however deep it is told to go.</summary>
    static double Below(StairShape shape)
    {
        if (shape.Runs[0].Run is not { BeginsWithRiser: true, ExtensionBelowRiserBase: < 0 } run) return 0;
        var (told, real) = ((-run.ExtensionBelowRiserBase).Mm(), run.GetStairs().get_BoundingBox(null) is { } box ? (shape.Low + run.BaseElevation - box.Min.Z).Mm() : double.MaxValue);
        return real < told - 1 ? Math.Round(real, 1) : told;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var stairs = (Stairs)e;
        var shape = new StairShape(stairs);
        var (first, last, rails) = (shape.Runs[0], shape.Runs[^1], Rails(stairs, shape));
        string? Rail(string edge) => rails.TryGetValue(edge, out var rail) ? work.Doc.GetElement(rail.GetTypeId()).UniqueId : null;
        return Ends.Read(stairs, stairs.Height, new()
        {
            ["type"] = work.Doc.GetElement(stairs.GetTypeId()).UniqueId, ["start_mm"] = Plan.Point(first.Start.At), ["direction_deg"] = first.Start.Degrees,
            ["width_mm"] = One(shape.Runs.Select(r => r.Width)), ["tread_mm"] = One(shape.Runs.Select(r => r.Tread)),
            ["risers"] = Counted(stairs, shape), ["riser_mm"] = One(shape.Runs.Select(r => r.Riser)),
            ["below_mm"] = Below(shape),
            ["runs"] = shape.Told, ["top_tread"] = !last.Run.EndsWithRiser,
            ["top_landing_mm"] = shape.Top is not { } above ? null : StairShape.Outline(above) is { } corners ? Plan.Contour(corners) : "the landing is not made of straight sides",
            [Edges[0]] = Rail(Edges[0]), [Edges[1]] = Rail(Edges[1]),
        });
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var stairs = (Stairs)e;
        var shape = new StairShape(stairs);
        var (last, free) = (shape.Runs[^1], Headroom.Of(shape).FirstOrDefault());
        values["end_mm"] = Plan.Point(last.End.At);
        values["landings"] = new JsonArray(shape.Landings.Select(l => (JsonNode)new JsonObject { ["height_mm"] = l.BaseElevation.Mm(), ["contour_mm"] = StairShape.Outline(l) is { } p ? Plan.Contour(p) : null }).ToArray());
        values["headroom_mm"] = free is null ? null : free.Mm is { } mm ? mm : "cannot be measured under what is above it";
        values["headroom_under"] = free is null ? null : work.Words(free.Under);
        values["repeated_on"] = AllOf(stairs) is { } all ? new JsonArray(all.GetStairsPlacementLevels(stairs).Select(i => (JsonNode)work.NameOf(work.Doc.GetElement(i))).ToArray()) : null;
    }

    /// <summary>How many risers there are; in words when they do not end at the top. Revit leaves the runs as they are when the storey gets another height, and a person may leave them so.</summary>
    static JsonNode Counted(Stairs stairs, StairShape shape)
    {
        int there = shape.Runs.Sum(r => r.Risers);
        double gap = Wire.Tidy((stairs.Height - shape.Runs[^1].Run.TopElevation).Mm());
        return Math.Abs(gap) <= Sheet.LengthTolerance ? there : $"{there}, but the last run {(gap > 0 ? "does not reach the top of the stair" : "goes above the top of the stair")} by {Math.Abs(gap)} mm. Give risers, and the runs will be laid anew";
    }

    /// <summary>The value all of them have, or the different ones in words.</summary>
    static JsonNode One(IEnumerable<double> values) =>
        values.All(v => Math.Abs(v - values.First()) <= Sheet.LengthTolerance) ? values.First() : $"for the runs from bottom to top: {string.Join(", ", values)}";

    public override Element Create(Work work, Args a)
    {
        const ElementTypeGroup Railings = ElementTypeGroup.StairsRailingType;
        var (doc, usual) = (work.Doc, work.Doc.GetDefaultElementTypeId(Railings));
        var (low, high) = Ends.Any(work, a);
        // Revit fences every new stair on both sides with its default type, which on an arc takes ten times longer than the stair
        // itself. So for this while the default is a type with nothing in it but a top rail.
        var bare = usual == ElementId.InvalidElementId ? null : Bare(doc);
        if (bare is not null) doc.SetDefaultElementTypeId(Railings, bare.Id);
        var mode = new StairsEditScope(doc, "Archi: stair");
        var stairs = work.Stage.Put((Stairs)doc.GetElement(work.Transact.Aside(mode, () => mode.Start(low.Id, high.Id), id => Lay(work, id, a, null))));
        if (bare is not null) doc.SetDefaultElementTypeId(Railings, usual);
        Fence(work, stairs, a);
        if (bare is not null) doc.Delete(bare.Id);
        return stairs;
    }

    static RailingType? Bare(Document doc)
    {
        // Without a top rail nothing would be left of a type, and Revit does not make such a railing.
        if (new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().FirstOrDefault(t => t.TopRailType != ElementId.InvalidElementId) is not { } usual) return null;
        var (bare, none) = ((RailingType)usual.Duplicate("Archi temporary type"), ElementId.InvalidElementId);
        var (balusters, posts) = (bare.BalusterPlacement.BalusterPattern, bare.BalusterPlacement.PostPattern);
        while (balusters.GetBalusterCount() > 0) balusters.RemoveBaluster(0);
        bare.BalusterPlacement.UseBalusterPerTreadOnStairs = false;
        posts.StartPost.BalusterFamilyId = posts.CornerPost.BalusterFamilyId = posts.EndPost.BalusterFamilyId = none;
        bare.PrimaryHandrailType = bare.SecondaryHandrailType = none;
        while (bare.RailStructure.GetNonContinuousRailCount() > 0) bare.RailStructure.RemoveNonContinuousRail(0);
        return bare;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.STAIRS_BASE_LEVEL_PARAM, BuiltInParameter.STAIRS_BASE_OFFSET, BuiltInParameter.STAIRS_TOP_LEVEL_PARAM, BuiltInParameter.STAIRS_TOP_OFFSET,
        BuiltInParameter.STAIRS_STAIRS_HEIGHT, BuiltInParameter.STAIRS_DESIRED_NUMBER_OF_RISERS, BuiltInParameter.STAIRS_ACTUAL_TREAD_DEPTH];

    static MultistoryStairs? AllOf(Stairs stairs) => stairs.Document.GetElement(stairs.MultistoryStairsId) as MultistoryStairs;
    /// <summary>Of a stair that goes through many storeys, one storey is neither deleted nor moved apart from the others.</summary>
    protected override IEnumerable<ElementId> Body(Element e) => AllOf((Stairs)e) is { } all ? [all.Id] : base.Body(e);
    /// <summary>The railings that follow it, and those storeys that Revit has made after it.</summary>
    public override bool Owns(Element e, Element part) => part switch
    {
        Railing rail => RailingKind.Follows(rail) && RailingKind.StairOf(rail) is { } on && (on.Id == e.Id || Owns(e, on)),
        Stairs other => other.MultistoryStairsId != ElementId.InvalidElementId && other.MultistoryStairsId == ((Stairs)e).MultistoryStairsId,
        _ => false,
    };

    /// <summary>True when the runs are laid by this request, and the stair is not only moved or fenced.</summary>
    static bool Laid(Args a) => a.ForNew || new StairKind().Fields.Any(f => f.Name is not ("start_mm" or "direction_deg") && !Edges.Contains(f.Name) && a.New(f.Name));

    /// <summary>The railings that follow the stair, by the edge they stand on.</summary>
    static Dictionary<string, Railing> Rails(Stairs stairs, StairShape shape) =>
        stairs.GetAssociatedRailings().Select(stairs.Document.GetElement).Cast<Railing>().GroupBy(r => Edges[shape.IsLeft(r.GetPath()) ? 0 : 1]).ToDictionary(g => g.Key, g => g.First());

    /// <summary>
    /// Railings of the asked types on the asked edges. Revit gives a new stair a pair of its own, and later makes such ones only
    /// in pairs and only where there are none. So for a missing one the other edge is fenced anew too, and the new railing there
    /// takes over all that the old one was told.
    /// </summary>
    static void Fence(Work work, Stairs stairs, Args a)
    {
        if (!a.ForNew && !a.AnyNew(Edges)) return;
        var (doc, shape, kind) = (work.Doc, new StairShape(stairs), Of("railing"));
        var there = Rails(stairs, shape);
        var types = Edges.ToDictionary(edge => edge, edge => a.ForNew || a.New(edge) ? a.Has(edge) ? work.Get<RailingType>(a, edge).Id : null : there.GetValueOrDefault(edge)?.GetTypeId());
        List<(string Edge, Heir Heir, bool Flipped, double Shift)> again = [];
        var made = a.ForNew;
        if (Edges.Any(edge => types[edge] is not null && !there.ContainsKey(edge)))
        {
            again = there.Where(r => types[r.Key] is not null).Select(r => (r.Key, new Heir(work, r.Value, kind, a, "Revit places a second railing only as a pair, the first one is rebuilt in the process"), r.Value.Flipped, r.Value.get_Parameter(Shift).AsDouble())).ToList();
            if (there.Count > 0) doc.Delete(stairs.GetAssociatedRailings());
            Railing.Create(doc, stairs.Id, types.Values.First(t => t is not null), RailingPlacementPosition.Treads);
            // Until then they have no line, and which side they stand on cannot be told.
            doc.Regenerate();
            (there, made) = (Rails(stairs, shape), true);
        }
        foreach (var (edge, rail) in there)
            if (types[edge] is not { } type) doc.Delete(rail.Id);
            else if (rail.GetTypeId() != type) rail.ChangeTypeId(type);
        if (!made) return;
        foreach (var (edge, heir, flipped, shift) in again)
        {
            var rail = there[edge];
            if (rail.Flipped != flipped) rail.Flip();
            rail.Set(Shift, shift, a.Where(edge));
            work.Say($"Railing '{doc.GetElement(rail.GetTypeId()).Name}' {(edge == Edges[0] ? "on the left" : "on the right")} was placed again the same: Revit adds a second one only together with the first{heir.Take(rail)}");
        }
        // They are Archi's work like the stair, with marks of their own: that is how a person's change of them is noticed.
        doc.Regenerate();
        foreach (var rail in Rails(stairs, shape).Values.Where(r => !work.Swapped.ContainsValue(r.Id))) work.Saw(rail, null, kind, kind.ReadBack(work, rail));
    }

    /// <summary>How far a railing is set off from the edge it follows.</summary>
    const BuiltInParameter Shift = BuiltInParameter.STAIRS_RAILING_PLACEMENT_OFFSET;

    public override Action<Element>? Keeps(Element e)
    {
        var shape = new StairShape((Stairs)e);
        var (parts, rails) = (new OldStair(shape), Rails((Stairs)e, shape).ToDictionary(r => r.Key, r => (Shift: r.Value.get_Parameter(Shift).AsDouble(), Extras: new Extras(r.Value, null))));
        return made =>
        {
            var now = new StairShape((Stairs)made);
            parts.Give(now);
            foreach (var (edge, rail) in Rails((Stairs)made, now))
                if (rails.TryGetValue(edge, out var was))
                {
                    rail.Set(Shift, was.Shift, "");
                    was.Extras.Put(rail, null, new Dictionary<ElementId, ElementId>());
                }
        };
    }

    /// <summary>A change of a railing is told by its own mark, it is not one of the stair.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var (told, now) = (values.DeepClone().AsObject(), TryRead(work, e));
        foreach (var edge in Edges) told[edge] = now?[edge]?.DeepClone();
        return told;
    }

    /// <summary>
    /// A stair moves as it is. Anything else lays its runs anew within the same stair, so that its number, comments and
    /// railings stay: Revit does not bring runs and landings into line with a changed height or width by itself. The runs
    /// stay the same elements too wherever Revit lets them, see <see cref="OldStair"/>.
    /// </summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var stairs = (Stairs)e;
        // The runs of such a stair cannot be laid anew, and what else is changed on it does not reach storeys of other heights.
        if (AllOf(stairs) is { } all)
        {
            if (stairs.Id != all.StandardStairsId)
                throw new Refusal("not_supported", stairs.Pinned
                    ? $"Revit itself drives this stair by stair '{work.Words(work.Doc.GetElement(all.StandardStairsId))}': change that one, this one will follow it"
                    : "This floor is unpinned from the multistory stair to be changed separately. Archi does not change such ones: this is done in Revit itself", a.At);
            // So it is made anew with all of them, and what the request leaves open is told by the stair as it stands.
            var (_, _, _, low, high) = Ends.Asked(work, a, stairs.Height);
            a.Yield("risers", (double)Steps(work, a, high - low, Stood(stairs)).Total);
            return false;
        }
        // What goes with the old runs is read before that, or the engine would take the change back to read it and do it all again.
        if (Laid(a)) foreach (var part in stairs.GetDependentElements(null)) work.Look(work.Doc.GetElement(part)!);
        if (a.AnyNew("start_mm", "direction_deg")) Carry(stairs, a);
        if (Laid(a))
        {
            if (work.Doc.GetElement(stairs.GroupId) is { } group) throw new Refusal("not_supported", $"The stair is in group '{group.Name}': its runs can be changed only in Revit itself, in group edit mode", a.At);
            work.Doc.Regenerate();
            var old = new OldStair(new StairShape(stairs), a);
            old.Free(work, stairs, a);
            var mode = new StairsEditScope(work.Doc, "Archi: stair");
            work.Transact.Aside(mode, () => mode.Start(stairs.Id), id => Lay(work, id, a, old));
            var now = new StairShape(stairs);
            old.Give(now, work, a);
            if (old.Numbered && now.Runs.Where((r, i) => old.Runs[i] is null && r.IsPlain).Any()) work.Say("The new runs have no tread numbers: stair.marks will add them");
        }
        Fence(work, stairs, a);
        return true;
    }

    static void Carry(Stairs stairs, Args a)
    {
        var (now, to) = (new StairShape(stairs).Runs[0].Start, Way.Of(a));
        var turn = Transform.CreateRotationAtPoint(XYZ.BasisZ, to.Radians - now.Radians, now.At);
        ElementTransformUtils.RotateElement(stairs.Document, stairs.Id, Line.CreateUnbound(now.At, XYZ.BasisZ), to.Radians - now.Radians);
        ElementTransformUtils.MoveElement(stairs.Document, stairs.Id, to.At - now.At);
        if (!a.Named("top_landing_mm") && a.Json["top_landing_mm"] is JsonArray)
            a.Yield("top_landing_mm", Plan.Contour(a.Corners("top_landing_mm").Select(p => turn.OfPoint(p) + to.At - now.At)));
    }

    /// <summary>The asked runs from the bottom up, each with the parts that winders join into it. A stair told without runs is one straight run without parts.</summary>
    public static List<Range> Flights(Args[] runs)
    {
        var flights = new List<Range>();
        for (int i = 0, next; i < Math.Max(1, runs.Length); i = next)
        {
            for (next = i + 1; next < runs.Length && runs[next].Has("winders"); next++) { }
            flights.Add(i..next);
        }
        return flights;
    }

    /// <param name="old">What of the stair as it stands is laid anew and not made anew; null for a new one.</param>
    static void Lay(Work work, ElementId id, Args a, OldStair? old)
    {
        var (doc, stairs) = (work.Doc, (Stairs)work.Doc.GetElement(id));
        var type = work.Get<StairsType>(a, "type");
        var before = a.ForNew ? null : Stood(stairs);
        double stood = stairs.Height;
        old?.Delete(doc);
        if (stairs.GetTypeId() != type.Id) stairs.ChangeTypeId(type.Id);
        var height = Ends.Put(work, stairs, a, stood, h => stairs.Height = h);

        double width = Width(a, type), tread = a.Has("tread_mm") ? a.Number("tread_mm") : type.MinTreadDepth.Mm();
        var (counts, total) = Steps(work, a, height, before);
        var runs = a.List("runs");
        // Revit has chosen a number for the new height itself. When it is this very one, the steps keep the height they had before.
        if (stairs.DesiredRisersNumber == total) stairs.DesiredRisersNumber = total + 1;
        stairs.DesiredRisersNumber = total;
        stairs.ActualTreadDepth = tread.Ft();
        // With another height of a riser Revit brings back the number of steps the runs had, and it has to do that before they are laid.
        if (old is not null) doc.Regenerate();

        double low = Ends.Low(stairs), up = 0, step = height / total;
        var (way, flights, landings) = (Way.Of(a), Flights(runs), new List<(Landing Landing, double Up)>());
        for (int n = 0; n < flights.Count; n++)
        {
            var (i, next) = (flights[n].Start.Value, flights[n].End.Value);
            if (n > 0)
            {
                landings.Add((Landing.Asked(runs[i], way, width), up));
                way = landings[^1].Landing.Next;
            }
            StairsRun run;
            if (next > i + 1) run = Winding.Of(way, width, tread, Parts(type, runs[i..next], counts[i..next], next == counts.Length ? a : null)).Make(doc, id, up);
            else
            {
                run = Run(doc, id, old?.Runs[n], runs.ElementAtOrDefault(i), way, counts[i] - 1, tread, low + up);
                run.ActualRunWidth = width.Ft();
                if (next == counts.Length && a.Flag("top_tread")) (run.EndsWithRiser, run.TopElevation) = (false, height);
            }
            if (n == 0 && run.BeginsWithRiser)
                if (a.New("below_mm")) run.ExtensionBelowRiserBase = -a.Number("below_mm").Ft();
                else if (old is { Below: not 0 }) run.ExtensionBelowRiserBase = old.Below;
            way = new Flight(run).End;
            up += run.ActualRisersNumber * step;
        }
        // Only now, when all the runs lie where they have to: Revit joins a landing with the runs right as it is drawn.
        foreach (var (landing, over) in landings) landing.Make(doc, id, low, over);
        if (a.Has("top_landing_mm")) StairsLanding.CreateSketchedLanding(doc, id, Plan.Loop(Plan.Outline(a, low, "top_landing_mm")), height);
    }

    static double Width(Args a, StairsType type) => a.Has("width_mm") ? a.Number("width_mm") : type.MinRunWidth.Mm();

    /// <summary>What a stair tells its changed self, read while its runs are still there: how high a riser is, feet, and how wide the runs are, mm.</summary>
    static (double Riser, double Width)? Stood(Stairs stairs) => (stairs.ActualRiserHeight, new StairShape(stairs).Runs[0].Width);

    /// <summary>The steps of every run, by the request and by the stair as it stood.</summary>
    static (int[] Runs, int Total) Steps(Work work, Args a, double height, (double Riser, double Width)? before)
    {
        var type = work.Get<StairsType>(a, "type");
        var counts = Counts(a, height.Mm(), type.MaxRiserHeight.Mm(), before is { } b ? (int)Math.Round(height / b.Riser) : null);
        if (before is { } was && !a.Named("runs")) Follow(a, counts.Runs, was.Width, Width(a, type));
        return counts;
    }

    /// <summary>What winders join, after all that does not go together with them is refused.</summary>
    /// <param name="last">The request itself when nothing follows this run.</param>
    static List<Part> Parts(StairsType type, Args[] runs, int[] counts, Args? last)
    {
        if (type.ConstructionMethod != StairsConstructionMethod.Assembled)
            throw new Refusal("not_supported", $"Revit lets programs build winders only in assembled stairs, and '{type.Name}' is cast-in-place or precast. Take an assembled type or a landing instead of winders", runs[1].Where("winders"));
        if (last?.Flag("top_tread") == true) throw new Refusal("not_supported", "Archi does not make a top step flush with the top on a run with winders", last.Where("top_tread"));
        foreach (var (run, i) in runs.Select((r, i) => (r, i)))
        {
            if (i > 0 && (!run.Has("turn") || run.Text("turn") is not ("left" or "right"))) throw new Refusal("bad_args", "Winders go around one corner: give turn left or right. A turn back is two corners in a row", run.Where("turn"));
            var odd = (i == 0 ? ["radius_mm", "bend"] : new[] { "landing_mm", "gap_mm", "shift_mm", "notch_mm", "radius_mm", "bend" }).FirstOrDefault(run.Has);
            if (odd is not null) throw new Refusal("bad_args", $"This field does not exist with winders: {run.Spec(odd).Title}", run.Where(odd));
        }
        return runs.Select((r, i) => i == 0 ? new Part(counts[0], "", 0) : new Part(counts[i], r.Text("turn"), (int)r.Number("winders"))).ToList();
    }

    /// <param name="there">A run of the same sort that stays, for this one to be laid in it.</param>
    static StairsRun Run(Document doc, ElementId id, StairsRun? there, Args? asked, Way way, int treads, double tread, double z)
    {
        const StairsRunJustification Middle = StairsRunJustification.Center;
        XYZ On(XYZ p) => new(p.X, p.Y, z);
        // A run that gets higher or lower is cut or goes on from below by so many steps, so its start is not the asked one. Once it has its height, it takes the line as it is.
        StairsRun Relaid(Func<bool> lay)
        {
            lay();
            doc.Regenerate();
            return lay() ? there! : throw new Refusal("revit_refused", "Revit does not lay the run along the given line", asked?.At);
        }
        if (there is not null)
        {
            // A person may have drawn it along its edge, and it may begin or end with a tread.
            if (there.LocationLineJustification != Middle) there.LocationLineJustification = Middle;
            if (!there.BeginsWithRiser) there.BeginsWithRiser = true;
            if (!there.EndsWithRiser) there.EndsWithRiser = true;
        }
        if (asked?.Has("radius_mm") != true && asked?.Has("bend") != true)
        {
            var line = Line.CreateBound(On(way.At), On(way.Off(treads * tread, 0)));
            return there is null ? StairsRun.CreateStraightRun(doc, id, line, Middle) : Relaid(() => StairsRun.SetLocationPathForStraightRun(there, line));
        }
        if (!asked.Has("radius_mm") || !asked.Has("bend")) throw new Refusal("bad_args", "A run along an arc is set by radius_mm and bend together", asked.At);
        var (radius, left) = (asked.Number("radius_mm"), asked.Text("bend") == "left");
        if (radius <= tread / 2) throw new Refusal("bad_args", $"Radius {radius} mm is too small for a tread of {tread} mm", asked.Where("radius_mm"));
        var centre = way.Off(0, left ? radius : -radius);
        // The depth of a tread on an arc is measured straight across, from edge to edge in the middle of the run.
        double from = Math.Atan2(way.At.Y - centre.Y, way.At.X - centre.X), turn = treads * 2 * Math.Asin(tread / 2 / radius);
        return there is null ? StairsRun.CreateSpiralRun(doc, id, On(centre), radius.Ft(), from, turn, !left, Middle)
            : Relaid(() => StairsRun.SetLocationPathForSpiralRun(there, On(centre), radius.Ft(), from, turn, !left, Middle));
    }

    /// <summary>
    /// Risers of every run. What the request does not tell is as few of them as the type allows, shared evenly. A stair that
    /// changes keeps their number while its height stays, and their height as near as possible when the height changes.
    /// </summary>
    static (int[] Runs, int Total) Counts(Args a, double height, double most, int? kept)
    {
        int least = Math.Max(2, (int)Math.Ceiling(height / most - 1e-6));
        var runs = a.List("runs");
        // Counts carried over from the model only tell in what proportion to share.
        var carried = !a.ForNew && !a.Named("runs");
        var named = runs.Select(r => !carried && r.Has("risers") ? (int)r.Number("risers") : 0).ToArray();
        // Those between winders belong to no run.
        int Between(int i) => i < runs.Length && runs[i].Has("winders") ? (int)runs[i].Number("winders") - 1 : 0;
        int wound = Enumerable.Range(0, runs.Length).Sum(Between);
        int total = a.Has("risers") ? (int)a.Number("risers") : a.Has("riser_mm") ? Even(height, a.Number("riser_mm"), a.Where("riser_mm"))
            : runs.Length > 0 && named.All(n => n > 0) ? named.Sum() + wound
            : kept is not { } now ? least : a.AnyNew("type", "level", "bottom_mm", "top_level", "top_mm", "height_mm") ? Math.Max(now, least) : now;
        if (runs.Length == 0) return ([total], total);

        var share = runs.Select((r, i) => carried ? r.Number("risers") : named[i] > 0 ? 0 : 1).ToArray();
        int rest = total - wound - named.Sum();
        if (rest != 0 && share.All(w => w == 0)) throw new Refusal("bad_args", $"Risers over the runs: {named.Sum() + wound}, but {total} of {Wire.Tidy(height / total)} mm are needed in all", a.Where("runs"));
        int Upto(int i) => (int)Math.Round(rest * share.Take(i).Sum() / Math.Max(1, share.Sum()), MidpointRounding.AwayFromZero);
        var counts = runs.Select((r, i) => named[i] + Upto(i + 1) - Upto(i)).ToArray();
        for (int i = 0; i < counts.Length; i++)
            // One is enough where a stair begins or ends right at its winders.
            if (Between(i) > 0 == Between(i + 1) > 0 && counts[i] < 2 || counts[i] < 1) throw new Refusal("bad_args", $"Total risers: {total}, and there are not enough of them for run {i + 1}: at least two are needed", runs[i].At);
        return (counts, total);
    }

    /// <summary>Runs that the request does not name follow what it does: their steps, and landings as deep as the runs are wide.</summary>
    static void Follow(Args a, int[] counts, double was, double width) => a.Yield("runs", new JsonArray(a.Json["runs"]!.AsArray().Select((run, i) =>
    {
        var one = run!.DeepClone();
        one["risers"] = (double)counts[i];
        if (one["landing_mm"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number && Math.Abs(one["landing_mm"]!.GetValue<double>() - was) <= Sheet.LengthTolerance) one["landing_mm"] = width;
        return one;
    }).ToArray()));

    static int Even(double height, double riser, string at)
    {
        int n = Math.Max(2, (int)Math.Round(height / riser)), fewer = Math.Max(2, (int)Math.Floor(height / riser));
        return Math.Abs(height / n - riser) <= Sheet.LengthTolerance ? n
            : throw new Refusal("bad_args", $"Height {Wire.Tidy(height)} mm does not divide into risers of {riser} mm: it would be {fewer} of {Math.Round(height / fewer, 1)} or {fewer + 1} of {Math.Round(height / (fewer + 1), 1)}", at);
    }

    /// <summary>That there is a step on every place where one must be, looked at from the faces, and that the last of them reaches the top.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var stairs = (Stairs)e;
        var shape = new StairShape(stairs);
        void Tell(string name, double value) { if (!a.Has(name)) s.Add(name, null, value, true); }
        Tell("risers", shape.Runs.Sum(r => r.Risers));
        Tell("riser_mm", shape.Runs[0].Riser);
        Tell("tread_mm", shape.Runs[0].Tread);
        Tell("width_mm", shape.Runs[0].Width);
        Tell("height_mm", stairs.Height.Mm());
        if (shape.Told is JsonArray runs) foreach (var (run, i) in runs.Select((r, i) => (r, i))) s.Add($"runs[{i}].length_mm", null, run!["length_mm"]!.DeepClone(), true);
        foreach (var (landing, i) in shape.Landings.Select((l, i) => (l, i))) s.Add($"landings[{i}].height_mm", null, landing.BaseElevation.Mm(), true);
        var over = Headroom.Of(shape);
        if (over.FirstOrDefault()?.Mm is { } free) Tell("headroom_mm", free);
        string Thing(Headroom h) => $"'{work.Words(h.Under)}' ({h.Under.Category?.Name})";
        foreach (var bar in over.Where(h => h.Across is not null).GroupBy(h => h.Under.Id)) work.Say($"{Thing(bar.First())} crosses {string.Join(" and ", bar.Select(h => h.Across).Distinct())}: one cannot walk the stair there");
        if (over.FirstOrDefault(h => h.Mm is null) is { } unknown) work.Say($"Revit did not calculate the headroom under {Thing(unknown)}: check this yourself");
        if (over.FirstOrDefault(h => h is { Mm: < 1, Across: null }) is { } low) work.Say($"The stair runs into '{work.Words(low.Under)}': there is no opening above it or it is too small");
        if (!Laid(a)) return;
        if (!a.ForNew)
            foreach (var rail in new FilteredElementCollector(work.Doc).OfClass(typeof(Railing)).Cast<Railing>().Where(r => r.HasHost && r.HostId == e.Id && !stairs.GetAssociatedRailings().Contains(r.Id)))
                work.Say($"Railing '{work.Words(rail)}' stands on its own line and did not follow the stair: check its path_mm");
        double asked = stairs.Height.Mm(), got = shape.Runs[^1].Run.TopElevation.Mm();
        s.Add("climbs_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
        var (steps, there) = shape.Steps();
        s.Add("steps_in_place", steps, there, steps == there);
    }
}

/// <summary>A place on the plan and the way a stair leads there. Offsets are millimetres.</summary>
readonly record struct Way(XYZ At, XYZ Along)
{
    public static Way Of(Args a)
    {
        var angle = a.Number("direction_deg") * Math.PI / 180;
        return new(Plan.At(a.Point("start_mm")), new(Math.Cos(angle), Math.Sin(angle), 0));
    }

    /// <summary>On a line or an arc, from its start (0) to its end (1).</summary>
    public static Way On(Curve curve, double share)
    {
        var (at, along) = (curve.Evaluate(share, true), curve.ComputeDerivatives(share, true).BasisX);
        return new(new(at.X, at.Y, 0), new XYZ(along.X, along.Y, 0).Normalize());
    }

    public XYZ Left => new(-Along.Y, Along.X, 0);
    public double Radians => Math.Atan2(Along.Y, Along.X);
    public double Degrees => Wire.Tidy(Facts.Turn(Radians * 180 / Math.PI));
    public XYZ Off(double ahead, double left) => At + Along * ahead.Ft() + Left * left.Ft();
    /// <summary>Where another point is, seen from here.</summary>
    public (double Ahead, double Left) To(XYZ p) => ((p - At).DotProduct(Along).Mm(), (p - At).DotProduct(Left).Mm());
}

/// <summary>A landing between two runs: its sides seen by whoever climbs, the line people walk over it, and where the next run starts.</summary>
sealed record Landing(Way Next, XYZ[] Left, XYZ[] Right, XYZ[] Path)
{
    public List<XYZ> Outline => Plan.Turns([.. Right, .. Left.Reverse()]);

    public static Landing Asked(Args run, Way end, double width)
    {
        if (!run.Has("turn")) throw new Refusal("bad_args", "It is not said which way this run turns: give turn", run.Where("turn"));
        var turn = run.Text("turn");
        double Or(string name, double otherwise) => run.Has(name) ? run.Number(name) : otherwise;
        var (depth, gap, shift, notch) = (Or("landing_mm", width), Or("gap_mm", 0), Or("shift_mm", 0), Or("notch_mm", 0));
        foreach (var name in turn == "straight" ? new[] { "gap_mm", "shift_mm", "notch_mm" } : turn.StartsWith("back") ? [] : ["shift_mm", "notch_mm"])
            if (Or(name, 0) != 0) throw new Refusal("bad_args", $"This dimension does not exist with such a turn: {run.Spec(name).Title}", run.Where(name));
        if (turn != "straight" && depth < width - Sheet.LengthTolerance) throw new Refusal("bad_args", $"Landing {depth} mm is shallower than the run {width} mm wide: the next run will not fit on it", run.Where("landing_mm"));
        if (notch > 0 && (gap <= 0 || notch >= depth)) throw new Refusal("bad_args", "Only a gap between runs goes into the landing, and not right through", run.Where("notch_mm"));
        return Of(turn, end, width, depth, gap, shift, notch);
    }

    public static Landing Of(string turn, Way end, double width, double depth, double gap, double shift, double notch)
    {
        int side = turn.EndsWith("right") ? -1 : 1;
        XYZ P(double ahead, double aside) => end.Off(ahead, aside * side);
        Landing Of(Way next, XYZ[] inner, XYZ[] outer, params XYZ[] path) => side > 0 ? new(next, inner, outer, path) : new(next, outer, inner, path);
        double half = width / 2;
        if (turn == "straight") return Of(end with { At = P(depth, 0) }, [P(0, half), P(depth, half)], [P(0, -half), P(depth, -half)], end.At, P(depth, 0));
        if (turn is "left" or "right")
            return Of(new(P(depth - half, half + gap), end.Left * side), [P(0, half), P(depth - width, half), P(depth - width, half + gap)], [P(0, -half), P(depth, -half), P(depth, half + gap)],
                end.At, P(depth - half, 0), P(depth - half, half + gap));
        // The depth is counted from the run that comes nearer to the far edge.
        double near = Math.Max(0, -shift), far = near + depth, across = width + gap;
        return Of(new(P(-shift, across), -end.Along), [P(0, half), P(near + notch, half), P(near + notch, across - half), P(-shift, across - half)], [P(0, -half), P(far, -half), P(far, across + half), P(-shift, across + half)],
            end.At, P(near + depth / 2, 0), P(near + depth / 2, across), P(-shift, across));
    }

    /// <param name="low">The bottom of the stair in the model, in feet.</param>
    /// <param name="up">The height of the landing over it.</param>
    public void Make(Document doc, ElementId stairs, double low, double up)
    {
        XYZ[] On(IEnumerable<XYZ> points) => points.Select(p => new XYZ(p.X, p.Y, low)).ToArray();
        var outline = Plan.Loop(On(Outline));
        var landing = StairsLanding.CreateSketchedLanding(doc, stairs, outline, up);
        var path = On(Path);
        landing.SetSketchedLandingBoundaryAndPath(doc, outline, CurveLoop.Create(path.Zip(path.Skip(1), (p, q) => (Curve)Line.CreateBound(p, q)).ToList()));
    }

    /// <summary>
    /// The same values told by the model: how the next run stands to the end of the one below and what lies between them.
    /// A text when these values cannot tell it.
    /// </summary>
    /// <param name="corners">Of what lies between them; null when it has other sides than straight ones.</param>
    public static (JsonObject? Values, string? Odd) Read(Way end, Way next, double width, List<XYZ>? corners)
    {
        var (ahead, aside) = end.To(next.At);
        var (along, across) = (end.Along.DotProduct(next.Along), end.Along.CrossProduct(next.Along).Z);
        var turn = along > 1 - 1e-9 ? "straight" : across > 1 - 1e-9 ? "left" : across < -1 + 1e-9 ? "right" : along < -1 + 1e-9 ? aside > 0 ? "back_left" : "back_right" : null;
        if (turn is null) return (null, "the turn is not a right angle");
        var odd = $"a landing of a different shape{(corners is null ? "" : ", its corners are in landings")}";
        double depth, gap = 0, shift = 0, notch = 0, half = width / 2;
        if (turn == "straight") depth = ahead;
        else if (turn is "left" or "right") (depth, gap) = (ahead + half, Math.Abs(aside) - half);
        else
        {
            (gap, shift) = (Math.Abs(aside) - width, -ahead);
            double near = Math.Max(0, ahead);
            var seen = corners?.Select(end.To).ToList() ?? [];
            depth = seen.Select(p => p.Ahead).DefaultIfEmpty(0).Max() - near;
            // The gap ends at the corners that stand in it and not on the far edge.
            notch = seen.Where(p => Math.Abs(p.Left) >= half - Sheet.LengthTolerance && Math.Abs(p.Left) <= half + gap + Sheet.LengthTolerance && p.Left * aside > 0 && p.Ahead < near + depth - Sheet.LengthTolerance)
                .Select(p => p.Ahead).DefaultIfEmpty(near).Max() - near;
        }
        var values = new JsonObject { ["turn"] = turn, ["landing_mm"] = Wire.Tidy(depth) };
        if (turn != "straight") values["gap_mm"] = Wire.Tidy(gap);
        if (turn.StartsWith("back")) (values["shift_mm"], values["notch_mm"]) = (Wire.Tidy(shift), Wire.Tidy(Math.Max(0, notch)));
        var same = corners is not null && gap > -Sheet.LengthTolerance && Of(turn, end, width, depth, Math.Max(0, gap), shift, Math.Max(0, notch)) is var told && Plan.Near(told.Next.At, next.At) && Plan.Same(told.Outline, corners);
        if (!same) values["landing_mm"] = odd;
        return (values, null);
    }
}

/// <summary>A run as it stands: lengths are millimetres.</summary>
sealed class Flight
{
    /// <summary>The middle of the run from the bottom up: a line, or an arc. A spiral of more than a full turn is several arcs of one circle.</summary>
    readonly List<Curve> path;
    public StairsRun Run { get; }
    public Way Start => On(0);
    public Way End => On(Length);
    public int Risers => Run.ActualRisersNumber;
    public int Treads => Run.ActualTreadsNumber;
    public double Width => Wound?.Width ?? Run.ActualRunWidth.Mm();
    public double Length { get; }
    /// <summary>From edge to edge of a step in the middle of the run.</summary>
    public double Tread => Wound?.Tread ?? Wire.Tidy(Bend is { } arc ? 2 * arc.Radius.Mm() * Math.Sin(Step / 2 / arc.Radius.Mm()) : Step);
    /// <summary>The same along the path, which on an arc is a little longer.</summary>
    public double Step => Length / Treads;
    public double Riser => Wire.Tidy((Run.TopElevation - Run.BaseElevation).Mm() / Risers);
    /// <summary>The circle it goes along; null for a straight one.</summary>
    public Arc? Bend => path[0] as Arc;
    /// <summary>Its lines, when it turns by winders.</summary>
    public Winding? Wound { get; }
    /// <summary>It goes round more than once, over its own beginning.</summary>
    public bool Overlaps => Bend is { } arc ? Length > 2 * Math.PI * arc.Radius.Mm() : Wound?.Parts.Count > 4;
    /// <summary>One straight run or one along a circle, not a drawn one.</summary>
    public bool IsPlain => Run.StairsRunStyle is StairsRunStyle.Straight or StairsRunStyle.Spiral && (path.Count == 1 || path.All(c => c is Arc a && a.Center.IsAlmostEqualTo(Bend!.Center) && Math.Abs(a.Radius - Bend.Radius) < 1e-6));

    public Flight(StairsRun run)
    {
        path = [.. run.GetStairsPath()];
        (Run, Length, Wound) = (run, Wire.Tidy(path.Sum(c => c.Length).Mm()), run.StairsRunStyle == StairsRunStyle.Sketched ? Winding.Read(run, path) : null);
    }

    /// <summary>The front edges of its steps from the bottom up, from the left end of each to the right one, and then the line where the run ends.</summary>
    /// <param name="inside">How far inside of the run they end, mm.</param>
    public List<(XYZ Left, XYZ Right)> Edges(double inside = 0) =>
        Wound?.Risers ?? Enumerable.Range(0, Treads + 1).Select(k => On(k * Step)).Select(at => (at.Off(0, Width / 2 - inside), at.Off(0, inside - Width / 2))).ToList();

    /// <summary>How many treads lie behind a place on the plan, with a fraction: so the line over their edges rises.</summary>
    /// <param name="outside">How far beside the steps it may be, mm.</param>
    public IEnumerable<double> Behind(XYZ p, double outside) => Wound?.Behind(p, outside) ?? At(p).Where(on => Math.Abs(on.Left) <= Width / 2 + outside).Select(on => on.Ahead / Step);

    /// <summary>The place so far along the middle of the run, and where it leads there.</summary>
    public Way On(double ahead)
    {
        double left = ahead.Ft();
        int i = 0;
        for (; i < path.Count - 1 && left > path[i].Length; i++) left -= path[i].Length;
        return Way.On(path[i], Math.Min(1, left / path[i].Length));
    }

    /// <summary>Where a place on the plan is along the middle of the run and to the left of it. A spiral may pass there more than once.</summary>
    public IEnumerable<(double Ahead, double Left)> At(XYZ p)
    {
        double before = 0;
        foreach (var part in path)
        {
            if (part.Project(new(p.X, p.Y, part.GetEndPoint(0).Z)) is { } on && part.ComputeNormalizedParameter(on.Parameter) is var share and > 1e-6 and < 1 - 1e-6)
                yield return ((before + share * part.Length).Mm(), Way.On(part, share).To(new(p.X, p.Y, 0)).Left);
            before += part.Length;
        }
    }
}

/// <summary>The runs and landings of a stair in the order people climb them.</summary>
sealed class StairShape
{
    readonly double low;
    /// <summary>The height of its bottom in the model, in feet.</summary>
    public double Low => low;
    public List<Flight> Runs { get; }
    /// <summary>All of them from the bottom.</summary>
    public List<StairsLanding> Landings { get; }
    /// <summary>The one the last run leads to.</summary>
    public StairsLanding? Top { get; }
    /// <summary>The runs in the words of the request, or why they cannot be told so.</summary>
    public JsonNode Told { get; }

    public StairShape(Stairs stairs)
    {
        var doc = stairs.Document;
        low = StairKind.Ends.Low(stairs);
        Runs = stairs.GetStairsRuns().Select(doc.GetElement).Cast<StairsRun>().OrderBy(r => r.BaseElevation).Select(r => new Flight(r)).ToList();
        if (Runs.Count == 0) throw new Refusal("not_supported", "The stair has no runs");
        Landings = stairs.GetStairsLandings().Select(doc.GetElement).Cast<StairsLanding>().OrderBy(l => l.BaseElevation).ToList();
        static bool Level(double a, double b) => Math.Abs(a - b).Mm() <= 1;
        Top = Landings.Count(l => Level(l.BaseElevation, Runs[^1].Run.TopElevation)) == 1 ? Landings[^1] : null;
        Told = Tell();

        JsonNode Tell()
        {
            var told = new JsonArray();
            for (int i = 0; i < Runs.Count; i++)
            {
                var item = new JsonObject { ["risers"] = Runs[i].Risers };
                if (!Runs[i].IsPlain && Runs[i].Wound is null) return $"run {i + 1} is sketched in a way the commands cannot";
                if (!Runs[i].Run.BeginsWithRiser || !Runs[i].Run.EndsWithRiser && i < Runs.Count - 1) return $"run {i + 1} starts or ends with a tread, not with a riser";
                if (i > 0)
                {
                    if (!Level(Runs[i].Run.BaseElevation, Runs[i - 1].Run.TopElevation)) return $"run {i + 1} does not start where the previous one ends";
                    var between = Landings.Where(l => Level(l.BaseElevation, Runs[i].Run.BaseElevation)).ToList();
                    if (between is not [var landing]) return $"run {i + 1}: {(between.Count > 1 ? "a landing of several parts" : "there is no landing between the runs")}";
                    var (values, odd) = Landing.Read(Runs[i - 1].End, Runs[i].Start, Runs[i].Width, Outline(landing));
                    if (values is null) return $"run {i + 1}: {odd}";
                    foreach (var (name, value) in values) item[name] = value?.DeepClone();
                }
                if (Runs[i].Bend is { } arc) (item["radius_mm"], item["bend"]) = (arc.Radius.Mm(), arc.Normal.Z > 0 ? "left" : "right");
                var parts = Runs[i].Wound?.Parts ?? [new(Runs[i].Risers, "", 0)];
                foreach (var (part, k) in parts.Select((p, k) => (p, k)))
                {
                    if (k > 0) item = new() { ["turn"] = part.Turn, ["winders"] = part.Winders };
                    item["risers"] = part.Risers;
                    item["length_mm"] = parts.Count == 1 ? Runs[i].Length : (part.Risers - 1) * Runs[i].Tread;
                    told.Add((JsonNode)item);
                }
            }
            return Landings.Count == Runs.Count - 1 + (Top is null ? 0 : 1) ? told : "there is a landing away from the runs";
        }
    }

    /// <summary>A railing on a stringer or a little beside the steps still belongs to them, mm.</summary>
    const double Outside = 300;

    /// <summary>
    /// The heights of the stair at a place on the plan, in feet: the line over the edges of the steps of every run that goes
    /// there, and the landings. What stands on a stringer, a little outside of the steps, is still on the stair.
    /// </summary>
    public IEnumerable<double> Over(XYZ p)
    {
        foreach (var run in Runs)
            foreach (var behind in run.Behind(p, Outside)) yield return low + run.Run.BaseElevation + ((1 + behind) * run.Riser).Ft();
        // Right before the first step and after the last one people stand on the floors it joins.
        bool Beside((double Ahead, double Left) on, Flight run) => Math.Abs(on.Ahead) <= 1000 && Math.Abs(on.Left) <= run.Width / 2 + Outside;
        if (Runs[0].Start.To(p) is { Ahead: <= 0 } before && Beside(before, Runs[0])) yield return low;
        if (Runs[^1].End.To(p) is { Ahead: >= 0 } after && Beside(after, Runs[^1])) yield return low + Runs[^1].Run.TopElevation;
        foreach (var landing in Landings)
            if (landing.get_BoundingBox(null) is var box && p.X >= box.Min.X - Outside.Ft() && p.X <= box.Max.X + Outside.Ft() && p.Y >= box.Min.Y - Outside.Ft() && p.Y <= box.Max.Y + Outside.Ft())
                yield return low + landing.BaseElevation;
    }

    /// <summary>True for a line that goes along the left edge, seen by whoever climbs.</summary>
    public bool IsLeft(IEnumerable<Curve> line) =>
        line.Sum(part => Runs.SelectMany(run => run.At(part.Evaluate(0.5, true)).Where(on => Math.Abs(on.Left) <= run.Width / 2 + Outside)).Sum(on => Math.Sign(on.Left) * part.Length)) > 0;

    /// <summary>The corners of a landing, or null when its sides are not all straight.</summary>
    public static List<XYZ>? Outline(StairsLanding landing)
    {
        var sides = landing.GetFootprintBoundary();
        return sides.All(c => c is Line) ? Plan.Corners(sides) : null;
    }

    /// <summary>How many steps and landings there must be, and for how many of them there is a face right there.</summary>
    public (int Must, int There) Steps()
    {
        List<PlanarFace> Up(Element e) => Plan.Bodies(e).SelectMany(s => s.Faces.OfType<PlanarFace>()).Where(f => f.FaceNormal.Z > 1 - 1e-6).ToList();
        bool Lies(List<PlanarFace> faces, XYZ p) => faces.Any(f => f.Project(p) is { } on && on.Distance.Mm() <= Sheet.LengthTolerance);
        var (must, there) = (0, 0);
        foreach (var flight in Runs)
        {
            var (faces, edges) = (Up(flight.Run), flight.Edges());
            for (int k = 0; k < flight.Treads; k++, must++)
            {
                var middle = (edges[k].Left + edges[k].Right + edges[k + 1].Left + edges[k + 1].Right) / 4;
                if (Lies(faces, middle + XYZ.BasisZ * (low + flight.Run.BaseElevation + ((k + 1) * flight.Riser).Ft()))) there++;
            }
        }
        foreach (var landing in Landings)
        {
            must++;
            var under = Runs.LastOrDefault(r => r.Run.TopElevation <= landing.BaseElevation + 1.0.Ft());
            if (under is not null && Lies(Up(landing), under.End.Off(10, 0) + XYZ.BasisZ * (low + landing.BaseElevation))) there++;
        }
        return (must, there);
    }
}
