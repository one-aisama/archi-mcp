using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// A ramp. Revit gives programs none of its own, so this is one floor whose upper side is bent: it is counted, dimensioned
/// and moved like any slab. Only a note tells it from other bent floors, all the rest is read from its faces.
/// </summary>
sealed class RampKind : ElementKind
{
    public override string Name => "ramp";
    public override string Group => "stairs";
    public override string Title => "ramp: straight sloped runs and flat landings in one slab. In schedules it is among floors, under its own type";
    public override string Synonyms => "accessible ramp, driveway ramp, exit ramp, vehicle ramp, wheelchair ramp, stroller ramp, sloped platform, entrance ramp, "
        + "sloped floor, loading ramp";
    public override bool Is(Element e) => e is Floor floor && Marked(floor);
    public override Field[] Fields =>
    [
        Poured("type", "Floor type: the thickness and layers of the slab come from it"), Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Mm("bottom_mm", "Top of the slab at the start of the ramp, from the level (0 by default)") with { Optional = true, Moves = true },
        new("start_mm", Kind.Point, "Start: middle of the lower edge [x, y], mm") { Moves = true },
        new("direction_deg", Kind.Number, "Where the first run rises, degrees: 0 along X, 90 along Y") { Min = -360, Max = 360, Moves = true },
        Field.Mm("width_mm", "Slab width", 100, 1e5),
        Field.Mm("height_mm", "How much the ramp rises from start to end. If not named: the sum of the rises of the runs", 1, 1e5) with { Optional = true, Computed = true },
        new("slope_percent", Kind.Number, "Slope of the runs, %: 5 is 1:20, 8 is 1:12.5. If not named, it follows from the rise and the lengths of the runs") { Optional = true, Computed = true, Min = 0.1, Max = 100 },
        new("runs", Kind.List, "Runs from bottom to top. If not named: one run")
        {
            Optional = true, Filled = true,
            Item =
            [
                Field.Mm("length_mm", "Run length in plan. If not named, it follows from the rise and the slope", 1, 1e6) with { Optional = true },
                Field.Mm("rise_mm", "Rise of the run. Where not named, the remaining height is divided: by the lengths if they are named, otherwise equally", 1, 1e5) with { Optional = true },
                new("turn", Kind.Choice, "Where this run turns from the previous one. Not needed for the first run") { Optional = true, Options = ["straight", "left", "right", "back_left", "back_right"] },
                Field.Mm("landing_mm", "Depth of the landing before the run, from the end of the previous run to the far edge (the slab width by default)", 1, 1e5) with { Optional = true },
                Field.Mm("gap_mm", "Gap between runs at a turn (0 by default). Required for a turn back", 0, 1e5) with { Optional = true },
            ],
        },
        Field.Ref<RailingType>("left_railing", "Railing on the left going up: type; null: none") with { Optional = true, None = true },
        Field.Ref<RailingType>("right_railing", "Railing on the right: type; null: none") with { Optional = true, None = true },
        Field.Mm("railing_inset_mm", $"How far the railing line is set inward from the edges of the slab (by default {UsualInset})", 0, 1e4) with { Optional = true, Of = "left_railing right_railing" },
        Poured("left_curb", "Curb on the left on top of the slab: a floor type, its thickness is the curb height; null: none") with { Optional = true, None = true },
        Poured("right_curb", "Curb on the right: floor type; null: none") with { Optional = true, None = true },
        Field.Mm("curb_width_mm", $"Width of the curbs (by default {UsualCurb})", 10, 1e4) with { Optional = true, Of = "left_curb right_curb" },
    ];

    const double UsualInset = 50, UsualCurb = 100;
    static Field Poured(string name, string title) => Field.Ref<FloorType>(name, title, t => !((FloorType)t).IsFoundationSlab);
    static ElementKind Slab => Of("floor");
    static ElementKind Rail => Of("railing");

    public static bool Marked(Floor floor) => Note.Read(floor)?.ContainsKey("ramp") == true;

    public override JsonObject Read(Work work, Element e)
    {
        var floor = (Floor)e;
        var (shape, level) = (RampShape.Of(floor), (Level)work.Doc.GetElement(floor.LevelId));
        var sides = Sides(floor, shape);
        string? Type(string name) => sides.TryGetValue(name, out var side) ? work.Doc.GetElement(side.Part.GetTypeId()).UniqueId : null;
        JsonNode? Size(string of) => sides.Where(s => s.Key.EndsWith(of)).Select(s => s.Value.Size).ToList() is { Count: > 0 } sizes ? One(sizes) : null;
        return new()
        {
            ["type"] = floor.FloorType.UniqueId, ["level"] = level.UniqueId, ["bottom_mm"] = (shape.Low - level.ProjectElevation).Mm(), ["start_mm"] = Plan.Point(shape.Start.At), ["direction_deg"] = shape.Start.Degrees,
            ["width_mm"] = shape.Width, ["height_mm"] = shape.Height, ["slope_percent"] = Slope(shape), ["runs"] = shape.Told(),
            ["left_railing"] = Type("left_railing"), ["right_railing"] = Type("right_railing"), ["railing_inset_mm"] = Size("_railing"),
            ["left_curb"] = Type("left_curb"), ["right_curb"] = Type("right_curb"), ["curb_width_mm"] = Size("_curb"),
        };
    }

    static JsonNode Slope(RampShape shape) => One(shape.Runs.Select(r => r.Rise / r.Length * 100).ToList());
    /// <summary>The value all of them have, or the different ones in words.</summary>
    static JsonNode One(List<double> values) => values.All(v => Math.Abs(v - values[0]) <= 1e-4) ? values[0] : $"varies: {string.Join("; ", values.Select(Wire.Tidy))}";

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var shape = RampShape.Of((Floor)e);
        (values["end_mm"], values["contour_mm"]) = (Plan.Point(shape.End.At), Plan.Contour(shape.Outline()));
    }

    /// <summary>What stands along its sides has marks of its own: they tell when a person changes it.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var (told, now) = (values.DeepClone().AsObject(), TryRead(work, e));
        foreach (var name in new[] { "left_railing", "right_railing", "railing_inset_mm", "left_curb", "right_curb", "curb_width_mm" }) told[name] = now?[name]?.DeepClone();
        return told;
    }

    public override BuiltInParameter[] Covers => Slab.Covers;
    public override IEnumerable<ElementId> Parts(Element e) => Sides((Floor)e, RampShape.Of((Floor)e)).Values.Select(s => s.Part.Id);

    public override Element Create(Work work, Args a)
    {
        var shape = RampShape.Asked(a, null);
        var ramp = Pour(work, Drawn(a, a.Text("type"), 0, shape.Slab()), "ramp");
        Fence(work, ramp, shape, a, []);
        return ramp;
    }

    static Floor Pour(Work work, Args drawn, string mark)
    {
        var floor = (Floor)Slab.Create(work, drawn);
        Note.Write(floor, new() { [mark] = true });
        // The slopes it speaks of are told as the slope of the ramp.
        work.Told();
        return floor;
    }

    /// <summary>A slab in the words of a floor.</summary>
    /// <param name="up">How high its top is over the beginning of the ramp, mm.</param>
    static Args Drawn(Args a, string type, double up, JsonObject shape)
    {
        (shape["type"], shape["level"], shape["top_mm"]) = (type, a.Text("level"), (a.Has("bottom_mm") ? a.Number("bottom_mm") : 0) + up);
        var drawn = Args.Of(Slab.Fields, shape, a.At);
        try { Plan.Outline(drawn); }
        catch (Refusal) { throw new Refusal("bad_args", "The ramp runs touch or overlap each other, and one slab has one height in one place. Move them apart (gap_mm) or turn differently", a.Where("runs")); }
        return drawn;
    }

    /// <summary>All within the same floor, so that its number and dimensions stay.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var floor = (Floor)e;
        var was = RampShape.Of(floor);
        var sides = Sides(floor, was);
        // They go with the ramp. Read before that, or the engine would take the change back to read them and do it all again.
        foreach (var side in sides.Values) work.Look(side.Part);
        var now = RampShape.Asked(a, was);
        var drawn = Drawn(a, a.Text("type"), 0, now.Slab());
        if (a.New("type")) floor.ChangeTypeId(work.Get<FloorType>(a, "type").Id);
        if (a.New("level")) floor.Set(BuiltInParameter.LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (a.New("bottom_mm")) floor.Set(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        if (now != was)
        {
            // A bent slab does not take another outline.
            Engine.Slab.Bend(work, floor, drawn.With(new() { ["contour_mm"] = drawn.Json["contour_mm"]!.DeepClone() }));
            if (!Plan.Same(was.Outline(), now.Outline())) Cut.Redraw(work, floor.SketchId, [Figure.Asked(drawn, 0)]);
            Engine.Slab.Bend(work, floor, drawn);
            work.Told();
        }
        Fence(work, floor, now, a, sides, now != was || a.AnyNew("level", "bottom_mm"));
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (floor, shape) = ((Floor)e, RampShape.Of((Floor)e));
        if (!a.Has("height_mm")) s.Add("height_mm", null, Wire.Tidy(shape.Height), true);
        if (!a.Has("slope_percent")) s.Add("slope_percent", null, Slope(shape) is JsonValue v && v.TryGetValue(out double one) ? Wire.Tidy(one) : Slope(shape), true);
        if (!a.Has("runs")) s.Add("runs[0].length_mm", null, Wire.Tidy(shape.Runs[0].Length), true);
        s.Add("end_mm", null, Plan.Point(shape.End.At), true);
        Slab.Prove(work, e, a, s);
        foreach (var rail in Sides(floor, shape).Values.Select(side => side.Part).OfType<Railing>()) Rail.Prove(work, rail, a, s);
    }

    /// <summary>
    /// The railings and the curbs that go all along its sides, under the names of their fields, and how far from the edge
    /// a railing goes or how wide a curb is, mm. What a person has led another way is no longer a part of the ramp.
    /// </summary>
    static Dictionary<string, (Element Part, double Size)> Sides(Floor floor, RampShape shape)
    {
        var found = new Dictionary<string, (Element, double)>();
        double half = shape.Width / 2;
        foreach (var rail in new FilteredElementCollector(floor.Document).OfClass(typeof(Railing)).Cast<Railing>().Where(r => r.HasHost && r.HostId == floor.Id))
        {
            var path = rail.GetPath();
            var line = path.Select(c => c.GetEndPoint(0)).Append(path[^1].GetEndPoint(1)).ToList();
            var (_, aside) = shape.Start.To(line[0]);
            // One in the middle parts the ramp in two and is no side of it.
            if (Math.Abs(aside) > Sheet.LengthTolerance && Math.Abs(aside) < half + Sheet.LengthTolerance && Plan.Same(line, shape.Side(aside > 0, half - Math.Abs(aside)).Select(p => p.At).ToList())) found.TryAdd(aside > 0 ? "left_railing" : "right_railing", (rail, Wire.Tidy(half - Math.Abs(aside))));
        }
        foreach (var strip in new FilteredElementCollector(floor.Document).OfClass(typeof(Floor)).Cast<Floor>().Where(f => Note.Read(f)?.ContainsKey("curb") == true))
        {
            var foot = Engine.Slab.Corners(new Slab(strip).Lower).ToList();
            // A ramp that turns back may end where it begins, only higher.
            var first = foot.Where(p => Math.Abs(p.Z - shape.Low).Mm() <= Sheet.LengthTolerance).Select(shape.Start.To).Where(p => Math.Abs(p.Ahead) <= Sheet.LengthTolerance).Select(p => p.Left).Order().ToList();
            if (first.Count != 2) continue;
            var (left, width) = (first[0] > 0, first[1] - first[0]);
            // Every place where the ramp turns or bends, on both edges of the curb, is on the ramp.
            bool lies = shape.Side(left).Concat(shape.Side(left, width)).All(p => foot.Any(q => Plan.Near(p.At, q) && Math.Abs((q.Z - shape.Low).Mm() - p.Up) <= Sheet.LengthTolerance));
            if (lies) found.TryAdd(left ? "left_curb" : "right_curb", (strip, Wire.Tidy(width)));
        }
        return found;
    }

    /// <summary>Gives the ramp the railings and the curbs that are asked for.</summary>
    /// <param name="there">Those it has.</param>
    /// <param name="moved">The ramp does not go any more where they do.</param>
    static void Fence(Work work, Floor ramp, RampShape shape, Args a, Dictionary<string, (Element Part, double Size)> there, bool moved = false)
    {
        double Size(string field, string of, double usual)
        {
            double size = a.Has(field) ? a.Number(field) : there.Where(s => s.Key.EndsWith(of)).Select(s => s.Value.Size).DefaultIfEmpty(usual).First();
            return size < shape.Width / 2 ? size : throw new Refusal("bad_args", $"{size} mm is more than half the width of the ramp", a.Where(field));
        }
        foreach (var (field, of) in new[] { ("railing_inset_mm", "_railing"), ("curb_width_mm", "_curb") })
            if (a.Has(field) && !a.Has("left" + of) && !a.Has("right" + of)) throw new Refusal("bad_args", $"There is nothing to give this size to: neither left{of} nor right{of} is named", a.Where(field));
        // Archi's work like the ramp, with marks of their own: that is how a person's change of one of them is noticed.
        void Take(Element part, ElementKind kind) { work.Doc.Regenerate(); work.Saw(part, null, kind, kind.ReadBack(work, part)); }

        foreach (bool left in new[] { true, false })
        {
            var (rail, curb) = left ? ("left_railing", "left_curb") : ("right_railing", "right_curb");
            var old = there.TryGetValue(rail, out var known) ? (Railing)known.Part : null;
            if (!a.Has(rail)) { if (old is not null) work.Doc.Delete(old.Id); }
            else
            {
                var line = Args.Of(Rail.Fields, new()
                {
                    ["type"] = a.Text(rail), ["on"] = ramp.UniqueId, ["path_mm"] = Plan.Contour(shape.Side(left, Size("railing_inset_mm", "_railing", UsualInset)).Select(p => p.At)),
                    // A type that is not the same from both sides faces whoever goes up the ramp.
                    ["side"] = left ? "right" : "left",
                }, a.Where(rail));
                if (old is null) Take(Rail.Create(work, line), Rail);
                else if (a.New(rail)) old.ChangeTypeId(work.Get<RailingType>(a, rail).Id);
                if (old is not null && (moved || a.New("railing_inset_mm"))) old.SetPath(RailingKind.Path(line));
            }

            var strip = there.TryGetValue(curb, out known) ? known.Part : null;
            if (strip is not null && !moved && !a.AnyNew(curb, "curb_width_mm")) continue;
            var heir = strip is null || !a.Has(curb) ? null : new Heir(work, strip, Slab, a, "The ramp curb is built anew");
            if (strip is not null) work.Doc.Delete(strip.Id);
            if (!a.Has(curb)) continue;
            double high = work.Get<FloorType>(a, curb).GetCompoundStructure().GetWidth().Mm();
            var made = Pour(work, Drawn(a, a.Text(curb), high, shape.Curb(left, Size("curb_width_mm", "_curb", UsualCurb))), "curb");
            if (heir is null) Take(made, Slab);
            else if (heir.Take(made) is { Length: > 0 } lost) work.Say($"The curb on the {(left ? "left" : "right")} was built anew{lost}");
        }
    }
}

/// <summary>A run, and before it the turn and the landing. Lengths are millimetres.</summary>
readonly record struct RampRun(double Length, double Rise, string Turn, double Landing, double Gap);

/// <summary>What a ramp is made of: runs of one width with level landings between them.</summary>
/// <param name="Low">The height of its beginning in the model, feet.</param>
sealed record RampShape(Way Start, double Low, double Width, RampRun[] Runs)
{
    public double Height => Runs.Sum(r => r.Rise);
    /// <summary>Rise over run, all runs together.</summary>
    public double Slope => Height / Runs.Sum(r => r.Length);
    public Way End => Walk(0).Last().At;

    public bool Equals(RampShape? other) => other is not null && Runs.Length == other.Runs.Length && Math.Abs(Width - other.Width) <= Sheet.LengthTolerance && Plan.Same(Outline(), other.Outline())
        && Runs.Zip(other.Runs).All(r => Math.Abs(r.First.Rise - r.Second.Rise) <= Sheet.LengthTolerance);
    public override int GetHashCode() => Runs.Length;

    /// <summary>The way up: the beginning and the end of every run, and how high they are over the beginning of the ramp, mm.</summary>
    /// <param name="inset">Everything is told for a ramp that is so much narrower on each side.</param>
    IEnumerable<(Way At, double Up, Landing? Before)> Walk(double inset)
    {
        var (way, up) = (Start, 0.0);
        foreach (var run in Runs)
        {
            // Within the landing the sides go nearer to its middle as well.
            var landing = run.Turn == "" ? null : Landing.Of(run.Turn, way, Width - 2 * inset, run.Landing - (run.Turn == "straight" ? 0 : inset), run.Turn.StartsWith("back") ? run.Gap + 2 * inset : run.Gap + inset, 0, run.Turn.StartsWith("back") ? inset : 0);
            way = landing?.Next ?? way;
            yield return (way, up, landing);
            way = way with { At = way.Off(run.Length, 0) };
            up += run.Rise;
            yield return (way, up, null);
        }
    }

    /// <summary>One side from the bottom up: every place where it turns or its slope changes, and how high it is there, mm.</summary>
    public List<(XYZ At, double Up)> Side(bool left, double inset = 0)
    {
        var (side, half) = (new List<(XYZ At, double Up)>(), Width / 2 - inset);
        foreach (var (at, up, landing) in Walk(inset))
            foreach (var p in ((left ? landing?.Left : landing?.Right) ?? []).Append(at.Off(0, left ? half : -half)))
                if (side.Count == 0 || !Plan.Near(side[^1].At, p)) side.Add((p, up));
        return side;
    }

    public List<XYZ> Outline() => Between(Side(true), Side(false));
    static List<XYZ> Between(List<(XYZ At, double Up)> left, List<(XYZ At, double Up)> right) => Plan.Turns(right.Concat(Enumerable.Reverse(left)).Select(p => p.At));

    public JsonObject Slab() => Band(Side(true), Side(false), Width / 2, -Width / 2);
    public JsonObject Curb(bool left, double width) => left ? Band(Side(true), Side(true, width), Width / 2, Width / 2 - width) : Band(Side(false, width), Side(false), width - Width / 2, -Width / 2);

    /// <summary>What lies between two lines along the ramp: its outline, what lifts it and where it is bent, under the names of a floor.</summary>
    /// <param name="from">How far the first line goes to the left of the middle, mm; the second one goes so at <paramref name="to"/>.</param>
    JsonObject Band(List<(XYZ At, double Up)> left, List<(XYZ At, double Up)> right, double from, double to)
    {
        var points = left.Concat(right).Where(p => p.Up > 0).Select(p => (JsonNode)new JsonObject { ["at_mm"] = Plan.Point(p.At), ["height_mm"] = p.Up }).ToArray();
        var folds = Walk(0).Skip(1).SkipLast(1).Select(w => (JsonNode)new JsonObject { ["from_mm"] = Plan.Point(w.At.Off(0, from)), ["to_mm"] = Plan.Point(w.At.Off(0, to)) }).ToArray();
        return new() { ["contour_mm"] = Plan.Contour(Between(left, right)), ["points"] = new JsonArray(points), ["folds"] = new JsonArray(folds) };
    }

    public JsonArray Told() => new(Runs.Select(r =>
    {
        var run = new JsonObject { ["length_mm"] = Wire.Tidy(r.Length), ["rise_mm"] = Wire.Tidy(r.Rise) };
        if (r.Turn != "") (run["turn"], run["landing_mm"]) = (r.Turn, r.Landing);
        if (r.Turn is not ("" or "straight")) run["gap_mm"] = r.Gap;
        return (JsonNode)run;
    }).ToArray());

    /// <summary>Read from the faces: every tilted plane is a run, every level one between them a landing.</summary>
    public static RampShape Of(Floor floor)
    {
        static Refusal Odd() => new("not_supported", "The ramp slab has been changed so that runs and landings no longer describe it");
        var planes = new List<List<PlanarFace>>();
        foreach (var face in new Slab(floor).Upper)
            if (planes.FirstOrDefault(p => p[0].FaceNormal.IsAlmostEqualTo(face.FaceNormal) && Math.Abs(Engine.Slab.Height(p[0], face.Origin) - face.Origin.Z).Mm() <= Sheet.LengthTolerance) is { } same) same.Add(face);
            else planes.Add([face]);
        var parts = planes.Select(p => (Level: p[0].FaceNormal.Z > 1 - 1e-9, Corners: Plan.Rims(p)[0])).ToList();
        var runs = parts.Where(p => !p.Level).Select(p => Climb(p.Corners) ?? throw Odd()).OrderBy(r => r.Low).ToList();
        if (runs.Count == 0 || parts.Count != 2 * runs.Count - 1) throw Odd();
        double width = Wire.Tidy(runs[0].Width);
        var told = new List<RampRun>();
        for (int i = 0; i < runs.Count; i++)
        {
            var (at, _, length, low, high) = runs[i];
            var run = new RampRun(Wire.Tidy(length), (high - low).Mm(), "", 0, 0);
            if (Math.Abs(runs[i].Width - width) > Sheet.LengthTolerance) throw Odd();
            if (i > 0)
            {
                var (before, there) = (runs[i - 1], parts.Where(p => p.Level && Math.Abs(p.Corners[0].Z - low).Mm() <= Sheet.LengthTolerance).ToList());
                if (there.Count != 1 || Math.Abs(before.High - low).Mm() > Sheet.LengthTolerance) throw Odd();
                var (values, _) = Landing.Read(before.At with { At = before.At.Off(before.Length, 0) }, at, width, there[0].Corners);
                double? Size(string name) => values?[name] is JsonValue v && v.TryGetValue(out double size) ? size : null;
                if (Size("landing_mm") is not { } depth || new[] { "shift_mm", "notch_mm" }.Any(n => Math.Abs(Size(n) ?? 0) > Sheet.LengthTolerance)) throw Odd();
                run = run with { Turn = (string)values!["turn"]!, Landing = depth, Gap = Size("gap_mm") ?? 0 };
            }
            told.Add(run);
        }
        return new(runs[0].At, runs[0].Low, width, [.. told]);

        static (Way At, double Width, double Length, double Low, double High)? Climb(List<XYZ> corners)
        {
            if (corners.Count != 4) return null;
            var p = corners.OrderBy(c => c.Z).ToList();
            static XYZ Flat(XYZ v) => new(v.X, v.Y, 0);
            XYZ low = Flat(p[0] + p[1]) / 2, high = Flat(p[2] + p[3]) / 2, up = high - low, across = Flat(p[1] - p[0]), other = Flat(p[3] - p[2]);
            bool even = Math.Abs(p[0].Z - p[1].Z).Mm() <= Sheet.LengthTolerance && Math.Abs(p[2].Z - p[3].Z).Mm() <= Sheet.LengthTolerance;
            bool square = Math.Abs(up.Normalize().DotProduct(across)).Mm() <= Sheet.LengthTolerance && Math.Abs(across.GetLength() - other.GetLength()).Mm() <= Sheet.LengthTolerance && Math.Abs(up.Normalize().DotProduct(other)).Mm() <= Sheet.LengthTolerance;
            return even && square ? (new(low, up.Normalize()), across.GetLength().Mm(), up.GetLength().Mm(), p[0].Z, p[3].Z) : null;
        }
    }

    /// <summary>
    /// What the request asks for. Of the height, the slope, and the rise and the length of every run it tells some, the others follow.
    /// </summary>
    /// <param name="was">The ramp as it stands: it tells what the request leaves open.</param>
    public static RampShape Asked(Args a, RampShape? was)
    {
        double width = a.Number("width_mm");
        double? height = a.Has("height_mm") ? a.Number("height_mm") : null, slope = a.Has("slope_percent") ? a.Number("slope_percent") / 100 : null;
        RampRun[] runs;
        if (was is not null && !a.Named("runs"))
        {
            // The runs stay with their shares of the height; those landings that were as deep as the ramp is wide follow its width.
            double grows = (height ?? was.Height) / was.Height;
            runs = was.Runs.Select(r => r with { Rise = r.Rise * grows, Length = r.Rise * grows / (slope ?? r.Rise / r.Length), Landing = Math.Abs(r.Landing - was.Width) <= Sheet.LengthTolerance ? width : r.Landing }).ToArray();
        }
        else runs = Solve(a, height, slope, was);
        var shape = new RampShape(Way.Of(a), 0, width, runs);
        if (was is not null && !a.Named("runs")) a.Yield("runs", shape.Told());
        return shape;
    }

    static RampRun[] Solve(Args a, double? height, double? slope, RampShape? was)
    {
        var asked = a.List("runs");
        int n = Math.Max(1, asked.Length);
        double?[] Named(string field) => Enumerable.Range(0, n).Select(i => i < asked.Length && asked[i].Has(field) ? (double?)asked[i].Number(field) : null).ToArray();
        var (length, rise) = (Named("length_mm"), Named("rise_mm"));
        for (int i = 0; i < n; i++) rise[i] ??= length[i] * slope;
        double known = rise.Sum(r => r ?? 0);
        var open = Enumerable.Range(0, n).Where(i => rise[i] is null).ToList();
        if (open.Count > 0)
        {
            double rest = (height ?? was?.Height ?? throw new Refusal("bad_args", "It is not said how much the ramp rises: name height_mm or the rise of each run", a.At)) - known;
            if (rest <= 0) throw new Refusal("bad_args", $"The named runs already rise by {Wire.Tidy(known)} mm, nothing is left for the others", a.Where("runs"));
            bool byLength = open.All(i => length[i] is not null);
            double all = byLength ? open.Sum(i => length[i]!.Value) : open.Count;
            foreach (int i in open) rise[i] = rest * (byLength ? length[i]!.Value : 1) / all;
        }
        else if (height is { } h && Math.Abs(known - h) > Sheet.LengthTolerance) throw new Refusal("bad_args", $"The runs rise by {Wire.Tidy(known)} mm, but height_mm is {h}", a.Where("height_mm"));

        var runs = new RampRun[n];
        var way = Way.Of(a);
        for (int i = 0; i < n; i++)
        {
            double ahead = length[i] ?? rise[i]!.Value / (slope ?? was?.Slope ?? throw new Refusal("bad_args", "It is not said how gentle the ramp is: name slope_percent or the length of each run", a.At));
            if (slope is { } s && Math.Abs(rise[i]!.Value / ahead - s) > 1e-8)
                throw new Refusal("bad_args", $"Run {i + 1} rises {Wire.Tidy(rise[i]!.Value)} mm over a length of {Wire.Tidy(ahead)}: that is {Wire.Tidy(rise[i]!.Value / ahead * 100)} %, not {Wire.Tidy(s * 100)}. Remove the extra one: of rise, length and slope the third follows by itself", asked.ElementAtOrDefault(i)?.At ?? a.At);
            runs[i] = new(ahead, rise[i]!.Value, "", 0, 0);
            if (i > 0)
            {
                double width = a.Number("width_mm"), gap = asked[i].Has("gap_mm") ? asked[i].Number("gap_mm") : 0;
                way = Landing.Asked(asked[i], way, width).Next;
                var turn = asked[i].Text("turn");
                if (turn.StartsWith("back") && gap < 1) throw new Refusal("bad_args", "A turn back needs a gap between the runs: a ramp is one slab, and in one place it has one height", asked[i].Where("gap_mm"));
                runs[i] = runs[i] with { Turn = turn, Landing = asked[i].Has("landing_mm") ? asked[i].Number("landing_mm") : width, Gap = gap };
            }
            way = way with { At = way.Off(ahead, 0) };
        }
        return runs;
    }
}
