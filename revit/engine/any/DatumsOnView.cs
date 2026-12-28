using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Lays the lines of axes and levels on views the way a drawing wants them: by distances on paper, not by coordinates.</summary>
sealed class DatumsOnView : EditCommand
{
    public override string Name => "view.datums";
    public override string Group => "views";
    public override string Title => "Grids and levels in views: where the lines end (by a paper offset from the building or the dimensions), which sides have a bubble, an elbow for tight ones. Without rules it only reads";
    public override string Synonyms => "grid ends, grid length in view, grid bubbles, hide bubble, show bubbles at both ends, "
        + "trim grids, extend grids in plan, move level heads, grid elbow, overlapping bubbles, "
        + "propagate extents, 2d extents";

    /// <summary>What a head of an axis stands on when it is led aside, millimetres of paper before the head.</summary>
    const double Neck = 3;
    /// <summary>A line that goes aside by less than this looks like a slip of the hand, millimetres of paper.</summary>
    const double Slip = 1;
    /// <summary>A line so short that beside it only the words of its head count, millimetres of paper.</summary>
    const double Stub = 5;

    static Field[] Rule(bool whole)
    {
        Field Usual(Field f, JsonNode usual) => whole ? f with { Otherwise = usual, Optional = true } : f with { Optional = true };
        return
        [
            new("heads", Kind.Texts, $"Which sides of the view have a bubble or head: {string.Join(", ", ViewSide.All)}; [] means none. Not named: as it is now") { Optional = true },
            Usual(new("from", Kind.Choice, "What the offset is measured from: dimensions: from the outermost row of dimensions or elevation marks on that side, and where there are none, from what is built; building: from what is built") { Options = ["dimensions", "building"] }, "dimensions"),
            Usual(Field.Mm("offset_mm", "Offset on paper to the bubble, for a level to the text at its head", 0, 1000), 10),
            Usual(Field.Mm("tail_mm", "How far on paper the line goes past what is built where there is no bubble; null: leave it. In a plan a grid that ends inside the building stays as it is unless this is named for it in each", 0, 1000) with { None = true }, 5),
            Usual(new("through", Kind.Bool, "Run the line through the whole building; false: only from its edge to the bubble, like grids on an elevation"), true),
            Usual(Field.Mm("gap_mm", $"Clear space on paper between neighboring bubbles: where it is tight, the extra ones are moved aside with an elbow, but by no less than {Slip:0} mm; null: leave elbows alone", 0, 1000) with { None = true }, 1),
        ];
    }

    static readonly Field[] Common = Rule(true);

    public override Field[] Fields =>
    [
        new("views", Kind.Texts, "Plans, sections and elevations: names, ids in the project or uid"),
        new("grids", Kind.Group, "Rule for all grids in the view") { Item = Common, Optional = true },
        new("levels", Kind.Group, "Rule for all levels in the view") { Item = Common, Optional = true },
        new("each", Kind.List, "Own settings for particular grids and levels: what is not named follows the rule for all")
        {
            Optional = true,
            Item =
            [
                new("datum", Kind.Text, "Grid or level: name, id in the project or uid"), .. Rule(false),
                Field.Mm("aside_mm", "Move the bubble aside with an elbow by this much on paper: plus: right or up, minus: left or down, 0: straighten", -1000, 1000) with { Optional = true },
            ],
        },
        new("repeat_on", Kind.Texts, "Repeat the same ends, bubbles and elbows exactly in these views, parallel to the first one, so that grids look the same in all plans") { Optional = true },
        OverHand,
    ];

    /// <summary>What is asked for one axis or level: its own words first, then those for all of its sort.</summary>
    sealed class Wish(Args all, Args? own)
    {
        Args Of(string field) => own?.Names(field) == true ? own : all;
        public string At => own?.At ?? all.At;
        public bool ByName => own is not null;
        public string[]? Heads => Of("heads") is var a && a.Names("heads") ? a.Texts("heads") : null;
        public bool FromRows => Of("from").Text("from") == "dimensions";
        public double Offset => Of("offset_mm").Number("offset_mm").Ft();
        public double? Tail => Of("tail_mm") is var a && a.Has("tail_mm") ? a.Number("tail_mm").Ft() : null;
        public bool TailIsOwn => own?.Names("tail_mm") == true;
        public bool Through => Of("through").Flag("through");
        public double? Gap => Of("gap_mm") is var a && a.Has("gap_mm") ? a.Number("gap_mm").Ft() : null;
        public double? Aside => own?.Has("aside_mm") == true ? own.Number("aside_mm").Ft() : null;
    }

    /// <summary>What the head of a line takes, feet of the model: before the end of the line, beyond it and to each side.</summary>
    readonly record struct Room(double Before, double After, double Half);

    /// <summary>How an end has to stand: what is added to the line there, whether it carries a head, how far that is led aside and how much of the line goes along with it.</summary>
    sealed class End(Tip tip, Room room, View view)
    {
        public Tip Tip => tip;
        /// <summary>The words of a level stay over a straight piece of its line.</summary>
        public double Neck = Math.Max(room.Before, DatumsOnView.Neck.Ft() * view.Scale);
        /// <summary>How long the slanting piece may be, or how long it has to be.</summary>
        public double Slope = double.PositiveInfinity;
        public double? Sloped;
        /// <summary>How far before its end the line starts to go aside: at 45 degrees, while there is room for that before the drawing.</summary>
        public double Bend => Neck + (Sloped ?? (Aside == 0 ? Neck : Math.Min(Math.Abs(Aside), Slope)));
        public double Grow, Aside = tip.Aside;
        public bool Head = tip.Head;
        public Wish? Wish;
    }

    sealed record Goal(DatumLine Line, End[] Ends)
    {
        public Curve? New => Line.Longer(t => Ends.First(e => e.Tip == t).Grow);
    }

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var views = Views(work, a, "views");
        if (views.Count == 0) throw new Refusal("bad_args", "No view is named", a.Where("views"));
        var each = a.List("each");
        foreach (var rule in each.Append(a.Group("grids")).Append(a.Group("levels")).OfType<Args>())
            if (rule.Texts("heads").Except(ViewSide.All).FirstOrDefault() is { } odd) throw new Refusal("bad_args", $"The view has no side '{odd}'. Available: {string.Join(", ", ViewSide.All)}", rule.Where("heads"));

        edit.Outcome.Already = true;
        bool rules = a.Has("grids") || a.Has("levels") || each.Length > 0;
        var met = new HashSet<string>();
        foreach (var view in views)
        {
            var lines = DatumLine.On(view);
            var (rooms, filled) = (Rooms(work, view, lines, a.At), new Filled(work, view));
            var asked = Asked(work, a, each, lines, met);
            if (asked.Count == 0) { edit.Row(Told(work, view, lines, filled, rooms, null)); continue; }
            var goals = Lay(work, view, asked, filled, rooms);
            Guard(work, view, a, a.Where("views"));
            edit.Row(Told(work, view, Put(edit, view, goals, out var changed), filled, rooms, !changed));
        }
        foreach (var own in each)
            if (!met.Contains(own.At)) throw Absent(work, own, views);
        if (rules && met.Count == 0 && each.Length == 0) throw new Refusal("not_visible", $"None of these views shows any {(a.Has("grids") ? a.Has("levels") ? "grids or levels" : "grids" : "levels")} of this file{Linked(work)}", a.Where("views"));
        if (a.Texts("repeat_on").Length > 0) Repeat(edit, views);
    }

    static List<View> Views(Work work, Args a, string field) => a.Texts(field).Select((text, i) => work.Find(text, typeof(View), v => v is View { IsTemplate: false } and not (ViewSheet or ViewSchedule), $"{a.Where(field)}[{i}]") switch
    {
        View v when v is ViewPlan or ViewSection => v,
        View => throw new Refusal("not_supported", $"View '{text}' does not draw grids and levels as lines: a plan, section or elevation is needed", $"{a.Where(field)}[{i}]"),
        _ => throw new Refusal("not_found", $"View '{text}' is not in the model{Work.Like(new FilteredElementCollector(work.Doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).Select(v => v.Name), text)}", $"{a.Where(field)}[{i}]"),
    }).DistinctBy(v => v.Id).ToList();

    /// <summary>Which of the lines of a view the request is about, each with what is asked for it.</summary>
    static List<(DatumLine Line, Wish Wish)> Asked(Work work, Args a, Args[] each, List<DatumLine> lines, HashSet<string> met)
    {
        var asked = new List<(DatumLine, Wish)>();
        foreach (var line in lines)
        {
            var own = each.FirstOrDefault(e => Work.Same(line.Datum.Name, e.Text("datum"))) ?? each.FirstOrDefault(e => work.Find(e.Text("datum"), typeof(Element), x => x.Id == line.Datum.Id) is not null);
            var all = a.Group(line.Datum is Grid ? "grids" : "levels");
            if (own is null && all is null) continue;
            met.Add(own?.At ?? all!.At);
            asked.Add((line, new(all ?? Args.Check(new JsonObject(), Common, a.At), own)));
        }
        return asked;
    }

    static Refusal Absent(Work work, Args own, List<View> views)
    {
        var name = own.Text("datum");
        var all = new FilteredElementCollector(work.Doc).WherePasses(new ElementMulticlassFilter([typeof(Grid), typeof(Level)])).ToList();
        if (all.Any(d => Work.Same(d.Name, name) || work.IdOf(d) == name || d.UniqueId == name))
            return new("not_visible", $"'{name}' {(views.Count == 1 ? $"is not visible in view '{views[0].Name}'" : "is not visible in any of these views")}", own.Where("datum"));
        return new("not_found", $"Grid or level '{name}' is not in the model{Linked(work, name)}{Work.Like(all.Select(d => d.Name), name)}", own.Where("datum"));
    }

    /// <summary>Lines of a linked file are drawn on the view too, and nobody but that file can move their ends.</summary>
    static string Linked(Work work, string? name = null)
    {
        var files = new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Select(l => l.GetLinkDocument()).OfType<Document>().DistinctBy(d => d.PathName)
            .Where(d => new FilteredElementCollector(d).OfClass(typeof(Grid)).Any(g => name is null || Work.Same(g.Name, name))).Select(d => $"'{d.Title}'").ToList();
        return files.Count == 0 ? "" : $". {(name is null ? "There are grids" : "There is one")} in linked file {string.Join(", ", files)}, but Revit does not let ends and bubbles of another file's grids be changed: repeat the grids in this file (grid.create)";
    }

    /// <summary>The circle of an axis is measured by its family. The words of a level are not told by Revit, so its line is cut short for a moment: what is drawn then is the head.</summary>
    static Dictionary<ElementId, Room> Rooms(Work work, View view, List<DatumLine> lines, string at)
    {
        var rooms = lines.Where(l => l.Datum is Grid).ToDictionary(l => l.Datum.Id, l => Heads.Size(view, l.Datum) is var (wide, high) ? new Room(0, wide, high / 2) : default);
        var levels = lines.Where(l => l.Datum is Level && l.Tips.Any(t => t.CanHead)).ToList();
        if (levels.Count == 0) return rooms;
        foreach (var (id, room) in work.Transact.Learn("Archi: level text", at, () =>
        {
            foreach (var level in levels)
            {
                var tip = level.Tips.First(t => t.CanHead);
                foreach (var other in level.Tips.Where(t => t.Head && t != tip)) level.Datum.HideBubbleInView(other.End, view);
                level.Datum.ShowBubbleInView(tip.End, view);
                Lead(level, tip.End, 0, 1.0.Ft() * view.Scale, 2.0.Ft() * view.Scale);
                if (level.Longer(t => t == tip ? 0 : Stub.Ft() * view.Scale - level.Curve.Length) is { } stub) level.Datum.SetCurveInView(DatumExtentType.ViewSpecific, view, stub);
            }
            work.Doc.Regenerate();
            return levels.Select(l => (l.Datum.Id, Measure(l, l.Tips.First(t => t.CanHead)))).ToList();
        }).Result) rooms[id] = room;
        return rooms;
    }

    static Room Measure(DatumLine line, Tip tip)
    {
        if (line.Datum.get_BoundingBox(line.View) is not { } box) return default;
        var corners = (from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select new XYZ(x, y, z) - tip.At).ToList();
        var along = ViewSide.Along(line.View, tip.Side);
        return new(-corners.Min(c => c.DotProduct(tip.Away)), corners.Max(c => c.DotProduct(tip.Away)), corners.Max(c => Math.Abs(c.DotProduct(along))));
    }

    /// <summary>Where every end comes.</summary>
    static List<Goal> Lay(Work work, View view, List<(DatumLine Line, Wish Wish)> asked, Filled filled, Dictionary<ElementId, Room> rooms)
    {
        var goals = new List<Goal>();
        double Built(string side, Wish wish) => filled.Built(side)?.To ?? throw new Refusal("bad_args", $"Nothing built is in view '{view.Name}': there is nothing to measure the offset from", wish.At);
        foreach (var (line, wish) in asked)
        {
            var ends = line.Tips.Select(t => new End(t, rooms[line.Datum.Id], view) { Wish = wish, Head = wish.Heads?.Contains(t.Side) ?? t.Head }).ToArray();
            if (ends.Any(e => e.Head && !e.Tip.CanHead)) throw new Refusal("not_supported", $"Type '{Work.FullName(view.Document.GetElement(line.Datum.GetTypeId()))}' has no bubble: it cannot be shown on '{line.Datum.Name}'", wish.At);
            if (line.Curve is Arc && wish.Aside is not (null or 0)) throw new Refusal("not_supported", $"'{line.Datum.Name}' is an arc grid: Archi moves bubbles aside with an elbow only on straight ones", wish.At);
            if (!wish.Through && ends.Count(e => e.Head) > 1) throw new Refusal("bad_args", $"Line '{line.Datum.Name}' can stay out of the building (through: false) only when it has a bubble on one side", wish.At);
            foreach (var end in ends.Where(e => e.Head || !wish.Through || wish.Tail is not null))
            {
                var (tip, way) = (end.Tip, ViewSide.Way(view, end.Tip.Side));
                end.Slope = Math.Max(wish.Offset * view.Scale + rooms[line.Datum.Id].Before - end.Neck, Slip.Ft() * view.Scale);
                double to = end.Head ? Math.Max(Built(tip.Side, wish), wish.FromRows ? filled.Rows(tip.Side) ?? double.NegativeInfinity : double.NegativeInfinity) + wish.Offset * view.Scale + rooms[line.Datum.Id].Before
                    : !wish.Through && ends.FirstOrDefault(e => e.Head) is { } led ? -Built(led.Tip.Side, wish)
                    : Built(tip.Side, wish) + (wish.Tail ?? 0) * view.Scale;
                // An axis of one part of a house ends inside of it on purpose.
                if (!end.Head && wish.Through && view is ViewPlan && !wish.TailIsOwn && tip.At.DotProduct(way) < Built(tip.Side, wish) - Sheet.LengthTolerance.Ft()) continue;
                if (line.To(tip, way, to) is { } grow) end.Grow = grow;
                else if (wish.ByName) throw new Refusal("not_supported", $"The arc of grid '{line.Datum.Name}' does not reach that place: name another offset for it", wish.At);
                else work.Say($"The arc of grid '{line.Datum.Name}' in view '{view.Name}' does not reach the row of the others: its end ({tip.Side}) stayed where it was. You can give it its own offset in each");
            }
            var goal = new Goal(line, ends);
            if (goal.New is null) throw new Refusal("bad_args", $"Nothing remains of line '{line.Datum.Name}': name a larger offset_mm", wish.At);
            foreach (var end in ends.Where(e => e.Head))
                if (filled.Notes(end.Tip.Side) is { } edge && Centre(goal, end, rooms).DotProduct(ViewSide.Way(view, end.Tip.Side)) + rooms[line.Datum.Id].After / 2 - edge is var over && over.Mm() > Sheet.LengthTolerance)
                    throw new Refusal("not_visible", $"The bubble of '{line.Datum.Name}' would go {over.Mm() / view.Scale:0.#} mm past the annotation crop of view '{view.Name}', and Revit will not draw it: increase annotation_crop_mm of the view", wish.At);
            goals.Add(goal);
        }
        MakeRoom(view, goals, rooms);
        return goals;
    }

    /// <summary>
    /// Heads that would touch are led aside along their side of the view. The middle one of a row stays, the others give way from it only as far
    /// as they have to. Where some of the row cannot move, the head of an arc for one, the others give way from those.
    /// </summary>
    static void MakeRoom(View view, List<Goal> goals, Dictionary<ElementId, Room> rooms)
    {
        var heads = goals.SelectMany(g => g.Ends.Where(e => e.Head).Select(e => (Goal: g, End: e, At: Centre(g, e, rooms), Room: rooms[g.Line.Datum.Id]))).ToList();
        foreach (var (_, end, _, _) in heads)
            if (end.Wish!.Aside is { } own) end.Aside = own * view.Scale;
        foreach (var side in heads.GroupBy(h => h.End.Tip.Side))
        {
            var (way, along) = (ViewSide.Way(view, side.Key), ViewSide.Along(view, side.Key));
            var rows = Together(side.Select(h => (Head: h, Middle: h.At.DotProduct(way))), h => h.Middle - h.Head.Room.After / 2 - h.Head.Room.Before, h => h.Middle + h.Head.Room.After / 2);
            foreach (var there in rows.Select(r => r.Select(h => h.Head).OrderBy(h => h.At.DotProduct(along)).ToArray()))
            {
                bool Stays(int i) => there[i].End.Wish is { Aside: not null } or { Gap: null } || there[i].Goal.Line.Curve is Arc;
                double Need(int i) => there[i].Room.Half + there[i + 1].Room.Half + Math.Max(there[i].End.Wish!.Gap ?? 0, there[i + 1].End.Wish!.Gap ?? 0) * view.Scale;
                var places = there.Select((h, i) => h.At.DotProduct(along) + (Stays(i) ? h.End.Aside * DatumLine.Across(view, h.End.Tip).DotProduct(along) : 0)).ToArray();
                foreach (var from in Enumerable.Range(0, there.Length).Where(Stays).DefaultIfEmpty((there.Length - 1) / 2))
                {
                    for (int i = from + 1; i < there.Length && !Stays(i); i++) places[i] = Math.Max(places[i], places[i - 1] + Need(i - 1));
                    for (int i = from - 1; i >= 0 && !Stays(i); i--) places[i] = Math.Min(places[i], places[i + 1] - Need(i));
                }
                for (int i = 0; i < there.Length; i++)
                    if (!Stays(i) && places[i] - there[i].At.DotProduct(along) is var off)
                        there[i].End.Aside = Math.Abs(off) < Math.Min(Slip.Ft(), there[i].End.Wish!.Gap!.Value) * view.Scale ? 0 : there[i].Goal.Line.Off(there[i].End.Tip, off);
            }
        }
    }

    /// <summary>Things with an extent, in groups that overlap by it.</summary>
    static List<List<T>> Together<T>(IEnumerable<T> all, Func<T, double> from, Func<T, double> to)
    {
        var groups = new List<List<T>>();
        foreach (var x in all.OrderBy(from))
            if (groups.LastOrDefault() is { } last && from(x) < last.Max(to)) last.Add(x);
            else groups.Add([x]);
        return groups;
    }

    /// <summary>The middle of a head that stands at the new end of its line.</summary>
    static XYZ Centre(Goal goal, End end, Dictionary<ElementId, Room> rooms) =>
        goal.New!.GetEndPoint(end.Tip.End == DatumEnds.End0 ? 0 : 1) + goal.New.ComputeDerivatives(end.Tip.End == DatumEnds.End0 ? 0 : 1, true).BasisX.Normalize() * ((end.Tip.End == DatumEnds.End0 ? -1 : 1) * rooms[goal.Line.Datum.Id].After / 2);

    /// <summary>Writes what is not so yet, and returns the lines as they stand afterwards.</summary>
    List<DatumLine> Put(Edit edit, View view, List<Goal> goals, out bool changed)
    {
        var wrong = goals.Where(g => !Stands(g, g.Line, view)).ToList();
        changed = wrong.Count > 0;
        if (changed)
        {
            edit.Outcome.Already = false;
            edit.Outcome.Own.Add(view.Id);
            edit.Do("Grids and levels in views", () => Write(wrong, view));
        }
        foreach (var goal in goals)
            edit.Prove(goal.Line.Datum.Id, $"ends in '{view.Name}'", now =>
            {
                if (now is DatumPlane datum && (DatumLine.Read(datum, view) is not { } got || !Stands(goal, got, view)))
                    throw Mismatch($"'{edit.Work.Words(datum)}' in view '{view.Name}'", edit.Args.At, null, DatumLine.Read(datum, view) is { } there ? new JsonArray(there.Tips.Select(t => (JsonNode)Told(view, t)).ToArray()) : null);
            });
        return DatumLine.On(view);
    }

    static JsonObject Told(View view, Tip tip) => new() { ["side"] = tip.Side, ["end_mm"] = Flat.Point(view, tip.At), ["head"] = tip.Head, ["aside_mm"] = Wire.Tidy(tip.Aside.Mm() / view.Scale) };

    /// <summary>Every end is where the goal wants it, with a head or without one.</summary>
    static bool Stands(Goal goal, DatumLine line, View view)
    {
        var wanted = goal.New!;
        return goal.Ends.All(e => line.Tips.FirstOrDefault(t => t.End == e.Tip.End) is { } now && Flat.Near(view, now.At, wanted.GetEndPoint(e.Tip.End == DatumEnds.End0 ? 0 : 1))
            && now.Head == e.Head && (!e.Head || Math.Abs(now.Aside - e.Aside).Mm() <= Sheet.LengthTolerance));
    }

    static void Write(List<Goal> goals, View view)
    {
        foreach (var goal in goals)
        {
            var datum = goal.Line.Datum;
            // Without a need the ends stay those of the model and go on following it.
            if (goal.Ends.Any(e => Math.Abs(e.Grow.Mm()) > Sheet.LengthTolerance)) datum.SetCurveInView(DatumExtentType.ViewSpecific, view, goal.New!);
            foreach (var end in goal.Ends.Where(e => e.Head != e.Tip.Head))
                if (end.Head) datum.ShowBubbleInView(end.Tip.End, view);
                else datum.HideBubbleInView(end.Tip.End, view);
        }
        view.Document.Regenerate();
        // A head that was hidden may come back led aside, as it stood before.
        var led = goals.SelectMany(g => g.Ends.Where(e => e.Head).Select(e => (g.Line.Datum, End: e))).Where(x => Math.Abs((Now(x.Datum, x.End)?.Aside ?? 0) - x.End.Aside).Mm() > Sheet.LengthTolerance).ToList();
        var bare = led.Where(x => x.Datum.GetLeader(x.End.Tip.End, view) is null).ToList();
        foreach (var (datum, end) in bare) datum.AddLeader(end.Tip.End, view);
        // A new leader is laid out only now, and until then Revit adds what is asked for to the place it has thought of itself.
        if (bare.Count > 0) view.Document.Regenerate();
        foreach (var (datum, end) in led) Lead(DatumLine.Read(datum, view)!, end.Tip.End, end.Aside, end.Neck, end.Bend);

        Tip? Now(DatumPlane datum, End end) => DatumLine.Read(datum, view)?.Tips.FirstOrDefault(t => t.End == end.Tip.End);
    }

    /// <summary>Puts a head so far off its line; at nought the line gets straight again.</summary>
    static void Lead(DatumLine line, DatumEnds end, double aside, double neck, double bend)
    {
        if (line.Datum.GetLeader(end, line.View) is not { } leader) return;
        var (tip, from) = (line.Tips.First(t => t.End == end), Math.Min(bend, line.Curve.Length * 0.95));
        leader.Elbow = tip.At - tip.Away * Math.Min(neck, from * 0.8) + DatumLine.Across(line.View, tip) * aside;
        leader.End = tip.At - tip.Away * from;
        line.Datum.SetLeader(end, line.View, leader);
    }

    /// <summary>
    /// The same ends, heads and elbows on views that look the same way. Revit has a command of its own for that, but it takes only some of
    /// the parallel views and does not say what is wrong with the others.
    /// </summary>
    void Repeat(Edit edit, List<View> views)
    {
        var (work, a, from) = (edit.Work, edit.Args, views[0]);
        if (views.Count > 1) throw new Refusal("bad_args", "Only the ends of one view can be repeated: leave only that one in views", a.Where("repeat_on"));
        var pattern = DatumLine.On(from).ToDictionary(l => l.Datum.Id);
        foreach (var view in Views(work, a, "repeat_on").Where(v => v.Id != from.Id))
        {
            if (!view.ViewDirection.IsAlmostEqualTo(from.ViewDirection) || !view.RightDirection.IsAlmostEqualTo(from.RightDirection))
                throw new Refusal("bad_args", $"'{view.Name}' does not look the same way as '{from.Name}': grid ends are not carried over to it", a.Where("repeat_on"));
            var there = DatumLine.On(view);
            var rooms = Rooms(work, view, there, a.At);
            End Same(DatumLine line, Tip tip)
            {
                var (same, by) = (pattern[line.Datum.Id].Tips.First(t => t.End == tip.End), (double)view.Scale / from.Scale);
                var end = new End(tip, rooms[line.Datum.Id], view) { Grow = line.To(tip, same.At), Head = same.Head, Aside = same.Aside * by };
                if (same.Aside != 0) (end.Neck, end.Sloped) = (same.Neck * by, (same.Bend - same.Neck) * by);
                return end;
            }
            var goals = there.Where(l => pattern.ContainsKey(l.Datum.Id)).Select(l => new Goal(l, l.Tips.Select(t => Same(l, t)).ToArray())).ToList();
            if (goals.Count == 0) throw new Refusal("not_visible", $"View '{view.Name}' has no grids or levels that are visible in '{from.Name}'", a.Where("repeat_on"));
            Guard(work, view, a, a.Where("repeat_on"));
            edit.Row(Told(work, view, Put(edit, view, goals, out var changed), new Filled(work, view), rooms, !changed));
        }
    }

    /// <summary>The ends by the sides of the view, in millimetres of paper.</summary>
    static JsonObject Told(Work work, View view, List<DatumLine> lines, Filled filled, Dictionary<ElementId, Room> rooms, bool? already)
    {
        double Paper(double feet) => Math.Round(feet.Mm() / view.Scale, 1) + 0.0;
        var ends = lines.SelectMany(l => l.Tips.Select(t => (l.Datum, Tip: t, Room: t.Head ? rooms.GetValueOrDefault(l.Datum.Id) : default))).Select(e => (e.Datum, e.Tip, e.Room, From: e.Tip.At.DotProduct(ViewSide.Way(view, e.Tip.Side)) - e.Room.Before)).ToList();
        var row = new JsonObject { ["view"] = work.NameOf(view) };
        if (already is { } was) row["already"] = was;
        row["ends"] = new JsonArray(ends.GroupBy(e => (e.Tip.Side, Grid: e.Datum is Grid, e.Tip.Head, From: Paper(e.From))).OrderBy(g => Array.IndexOf(ViewSide.All, g.Key.Side)).ThenBy(g => g.Key.From).Select(g =>
        {
            var side = new JsonObject { ["side"] = g.Key.Side, [g.Key.Grid ? "grids" : "levels"] = Counted.Some(g.Select(e => e.Datum.Name).ToList(), 40), ["head"] = g.Key.Head };
            if (filled.Rows(g.Key.Side) is { } rows) side["beyond_dimensions_mm"] = Paper(g.First().From - rows);
            if (filled.Built(g.Key.Side) is { } built) side["beyond_building_mm"] = Paper(g.First().From - built.To);
            return (JsonNode)side;
        }).ToArray());
        row["building_ends_with"] = new JsonObject(ends.Select(e => e.Tip.Side).Distinct().Where(s => filled.Built(s) is not null).Select(s => KeyValuePair.Create(s, (JsonNode?)filled.Built(s)!.Value.What)));
        if (ends.Where(e => Paper(e.Tip.Aside) != 0).Select(e => (JsonNode)new JsonObject { ["datum"] = e.Datum.Name, ["side"] = e.Tip.Side, ["aside_mm"] = Paper(e.Tip.Aside) }).ToArray() is { Length: > 0 } led) row["led_aside"] = new JsonArray(led);
        var over = new JsonArray();
        var heads = ends.Where(e => e.Tip.Head).Select(e => (e.Datum.Name, e.Tip.Side, e.From, Till: e.From + e.Room.Before + e.Room.After, At: (e.Tip.At + DatumLine.Across(view, e.Tip) * e.Tip.Aside).DotProduct(ViewSide.Along(view, e.Tip.Side)), e.Room.Half)).ToList();
        for (int i = 0; i < heads.Count; i++)
            for (int j = i + 1; j < heads.Count; j++)
                if (heads[i].Side == heads[j].Side && Math.Min(heads[i].Till, heads[j].Till) - Math.Max(heads[i].From, heads[j].From) > 0 && heads[i].Half + heads[j].Half - Math.Abs(heads[i].At - heads[j].At) is var both && Paper(both) > 0)
                    over.Add((JsonNode)$"{heads[i].Name} and {heads[j].Name}: by {Paper(both)} mm");
        if (over.Count > 0) row["heads_overlap"] = over;
        return row;
    }
}
