using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A wall whose lower part is thicker or finished otherwise than the upper one. Revit has stacked types for that, but gives
/// programs no way to say what they consist of. So one of our own is ordinary walls over each other, joined: a door or a
/// window in one of them cuts the next one too. Only a note tells that they are one, all the rest is read from them.
/// </summary>
sealed class StackedWallKind : ElementKind
{
    public override string Name => "stacked_wall";
    public override string Group => "walls";
    public override string Title => "stacked wall: parts of different thickness or finish one above another, such as a plinth and a wall on it. Doors, windows and openings go into it as into an ordinary wall";
    public override string Synonyms => "wall with a plinth, plinth, wall bottom and top of different materials, brick below, plaster above, wall of two materials by height, stacked wall";
    public override bool Is(Element e) => e is Wall { Location: LocationCurve { Curve: Line or Arc { IsBound: true } } } wall && (wall.IsStackedWall || Stack.Marked(wall));
    static ElementKind Plain => Of("wall");
    static readonly Field[] Plains = Plain.Fields;
    static Field Like(string name) => Plains.First(f => f.Name == name);

    public override Field[] Fields =>
    [
        Like("level"), Like("start_mm"), Like("end_mm"), Like("bulge_mm"),
        new("line", Kind.Choice, "Which plane is common to all the parts: it passes through start and end. For a ready type only center") { Options = [.. WallShape.Planes.Keys], Moves = true },
        Like("outside"), Field.Mm("bottom_mm", "Bottom of the whole wall from the level") with { Moves = true },
        new("parts", Kind.List, "Parts from bottom to top")
        {
            Optional = true, None = true, Filled = true, Of = "type",
            Item =
            [
                Field.Ref<WallType>("type", "Wall type", t => ((WallType)t).Kind == WallKind.Basic), Field.Mm("height_mm", "Part height", 1, 1e6),
                Field.Mm("out_mm", "How far the part is pushed toward the street from the common plane, minus: away from the street") with { Optional = true, Otherwise = 0 },
            ],
        },
        Field.Ref<WallType>("type", "Instead of parts: a ready stacked wall type from the project", t => ((WallType)t).Kind == WallKind.Stacked) with { Optional = true, None = true, Of = "parts" },
        Field.Mm("height_mm", "Height of the whole wall: needed for a ready type, for a wall of parts it is the sum of their heights", 1, 1e6) with { Optional = true, Of = "parts" },
        Like("structural"),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var stack = Stack.Of((Wall)e);
        var (lead, shapes) = (new WallShape(stack.Lead), stack.Walls.Select(w => new WallShape(w)).ToList());
        var level = (Level)work.Doc.GetElement(stack.Lead.LevelId);
        var (start, end, bulge) = Place(stack, lead);
        double bottom = shapes[0].BottomMm;
        return new()
        {
            ["level"] = level.UniqueId, ["start_mm"] = Plan.Point(start), ["end_mm"] = Plan.Point(end), ["bulge_mm"] = Wire.Tidy(bulge), ["line"] = LineOf(stack, lead), ["outside"] = lead.Outside, ["bottom_mm"] = Wire.Tidy(bottom - level.ProjectElevation.Mm()),
            ["parts"] = Ready(stack) ? null : Astray(stack, lead, shapes) is { } why ? why : Parts(stack, lead, shapes), ["type"] = Ready(stack) ? stack.Whole.WallType.UniqueId : null, ["height_mm"] = Wire.Tidy(shapes[^1].TopMm - bottom),
            ["structural"] = stack.Whole.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT).AsInteger() == 1,
        };
    }

    static bool Ready(Stack stack) => stack.Whole.IsStackedWall;
    static string LineOf(Stack stack, WallShape lead) => Ready(stack) ? "center" : lead.Line;

    /// <summary>The line of the whole on the plan and how far its middle goes to the left, mm.</summary>
    static (XYZ Start, XYZ End, double BulgeMm) Place(Stack stack, WallShape lead)
    {
        if (Ready(stack))
        {
            var line = ((LocationCurve)stack.Whole.Location).Curve;
            var (from, to) = (line.GetEndPoint(0), line.GetEndPoint(1));
            // Its members bow each along a line of its own, so this is asked of the line of the whole.
            return (from, to, line is Arc ? (line.Evaluate(0.5, true) - (from + to) / 2).DotProduct(XYZ.BasisZ.CrossProduct((to - from).Normalize())).Mm() : 0);
        }
        double deep = Deep(stack, lead);
        var (start, end) = (lead.Aside(0, deep), lead.Aside(lead.LengthMm, deep));
        return (start, end, lead.BulgeMm == 0 ? 0 : lead.BulgeMm * start.DistanceTo(end) / Plan.At(lead.Start).DistanceTo(Plan.At(lead.Finish)));
    }

    static double Chord(Curve line) => line.GetEndPoint(0).DistanceTo(line.GetEndPoint(1));

    /// <summary>How deep the line of the whole goes behind the street face of the wall that leads, mm.</summary>
    static double Deep(Stack stack, WallShape lead) => Ready(stack) ? lead.DeepMm(((LocationCurve)stack.Whole.Location).Curve.GetEndPoint(0)) : WallShape.DepthMm(stack.Lead.WallType, lead.Line) + stack.OutMm;

    static JsonArray Parts(Stack stack, WallShape lead, List<WallShape> shapes) => new(stack.Walls.Zip(shapes, (wall, shape) => (JsonNode)new JsonObject
    {
        ["type"] = wall.WallType.UniqueId, ["height_mm"] = Wire.Tidy(shape.TopMm - shape.BottomMm),
        ["out_mm"] = Wire.Tidy(Deep(stack, lead) - lead.DeepMm(shape.OnFace(0, shape.BottomMm)) - WallShape.DepthMm(wall.WallType, LineOf(stack, lead))),
    }).ToArray());

    /// <summary>Why the walls are no longer one over another, in words. The upper one may be drawn as it likes, for example under a gable.</summary>
    static string? Astray(Stack stack, WallShape lead, List<WallShape> shapes)
    {
        bool Off(double a, double b) => Math.Abs(a - b) > Sheet.LengthTolerance;
        for (int i = 0; i < shapes.Count; i++)
        {
            var (wall, shape) = (stack.Walls[i], shapes[i]);
            var (from, to) = (shape.OnFace(0, 0), shape.OnFace(shape.LengthMm, 0));
            // At a corner every part ends where it meets its own neighbour.
            bool EndsApart(int end, double at, double there) => Off(at, there) && !WallShape.Meets(wall, end) && !WallShape.Meets(stack.Lead, end);
            if (Off(lead.DeepMm(from), lead.DeepMm(to)) || shape.Outside != lead.Outside || EndsApart(0, lead.Along(from).Left, 0) || EndsApart(1, lead.Along(to).Left, lead.LengthMm)) return $"part {i + 1} from the bottom is shifted, rotated or of another length: read and edit the walls separately";
            if (shape.LeanDeg != 0 || shape.Odd is not null || i < shapes.Count - 1 && shape.Outline is { IsBox: false }) return $"part {i + 1} from the bottom is slanted or has its own profile: read it as a separate wall";
        }
        return null;
    }

    /// <summary>The walls it consists of: other commands call a single part by these.</summary>
    public override void Tell(Work work, Element e, JsonObject values)
    {
        var stack = Stack.Of((Wall)e);
        values["walls"] = new JsonArray(stack.Walls.Select(w => (JsonNode)w.UniqueId).ToArray());
        if (Ready(stack)) values["made_of"] = Parts(stack, new WallShape(stack.Lead), stack.Walls.Select(w => new WallShape(w)).ToList());
    }

    public override IEnumerable<ElementId> Parts(Element e) => Stack.Of((Wall)e) is var stack && Ready(stack) ? [] : stack.Walls.Skip(1).Select(w => w.Id);
    public override bool Owns(Element e, Element part) => part is Wall && Stack.Of((Wall)e).Walls.Any(w => w.Id == part.Id);

    /// <summary>The walls over the first one have marks of their own, which tell when a person changes one. What is told of them here is what they are now.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var told = values.DeepClone().AsObject();
        if (told["parts"] is not JsonArray was || TryRead(work, e) is not { } now || now["parts"] is not JsonArray parts || parts.Count != was.Count) return told;
        told["parts"] = new JsonArray(parts.Select((p, i) => (i == 0 ? was[0] : p)!.DeepClone()).ToArray());
        told["height_mm"] = now["height_mm"]?.DeepClone();
        return told;
    }

    public override BuiltInParameter[] Covers => Plain.Covers;

    public override Element Create(Work work, Args a)
    {
        if (a.Has("type") == a.Has("parts")) throw new Refusal("bad_args", "Give one of the two: parts, the parts of the wall from bottom to top, or type, a ready stacked wall type", a.At);
        if (a.Has("type"))
        {
            if (!a.Has("height_mm")) throw new Refusal("bad_args", "A ready type needs the wall height", a.Where("height_mm"));
            Centred(a);
            var (type, level) = (work.Get<WallType>(a, "type"), work.Get<Level>(a, "level"));
            return work.Stage.Put(Wall.Create(work.Doc, WallElementKind.Axis(a), type.Id, level.Id, a.Number("height_mm").Ft(), a.Number("bottom_mm").Ft(), a.Text("outside") == "right", a.Flag("structural")));
        }
        var parts = Asked(a);
        var walls = parts.Select(p => (Wall)Plain.Create(work, p)).ToList();
        Bind(work, walls, a);
        return walls[0];
    }

    static void Centred(Args a)
    {
        if (a.Text("line") != "center") throw new Refusal("not_supported", "In a ready type the layers differ at different heights, only the middle is common: give line: center", a.Where("line"));
    }

    /// <summary>Makes them one. They are Archi's work like the whole, with marks of their own.</summary>
    static void Bind(Work work, IReadOnlyList<Wall> walls, Args a)
    {
        var outs = a.List("parts").Select(p => p.Number("out_mm")).ToList();
        int lead = Math.Max(0, outs.IndexOf(0));
        // Walls just made have no bodies yet that could be joined.
        work.Doc.Regenerate();
        Stack.Bind(walls, lead, outs[lead]);
        work.Doc.Regenerate();
        Meet(work, Stack.Of(walls[0]));
        foreach (var wall in walls.Skip(1)) work.Saw(wall, null, Plain, Plain.ReadBack(work, wall));
    }

    /// <summary>
    /// At a corner Revit joins a wall whose line ends within its neighbour. A part that stands back from the common plane ends
    /// outside of it, and there the two would go through each other. So both lines are led to where they cross.
    /// </summary>
    static void Meet(Work work, Stack stack)
    {
        static bool Beside(Wall part, XYZ plane) => new WallShape(part) is var shape && shape.DeepMm(plane) is var deep && (deep < -Sheet.LengthTolerance || deep > shape.ThicknessMm + Sheet.LengthTolerance);
        static XYZ[] Ends(Stack of) => Place(of, new WallShape(of.Lead)) is var p ? [p.Start, p.End] : [];
        var ends = Ends(stack);
        foreach (var part in stack.Walls.Where(w => Beside(w, ends[0])).ToList())
            foreach (var (at, end) in ends.Select((p, i) => (p, i)))
            {
                var body = part.get_BoundingBox(null);
                var (reach, inner) = (new XYZ(1, 1, 0) * 2 * (part.WallType.Width + Math.Abs(new WallShape(part).DeepMm(at)).Ft()), XYZ.BasisZ * 1.0.Ft());
                var near = new FilteredElementCollector(work.Doc).OfClass(typeof(Wall)).WherePasses(new BoundingBoxIntersectsFilter(new Outline(at - reach + XYZ.BasisZ * body.Min.Z + inner, at + reach + XYZ.BasisZ * body.Max.Z - inner))).Cast<Wall>()
                    .Where(w => !stack.Walls.Any(own => own.Id == w.Id)).Select(w => (Wall: w, Of: Stack.Of(w))).Where(n => n.Of.Walls.Count > 1 && !Ready(n.Of)).ToList();
                foreach (var (its, of) in near)
                {
                    if (Array.FindIndex(Ends(of), p => Plan.Near(p, at)) is not (>= 0 and var there) || !Beside(its, at)) continue;
                    if (part.Id == stack.Lead.Id || its.Id == of.Lead.Id || Crossing(part, its) is not { } corner)
                    {
                        work.Say($"At the corner with '{work.NameOf(of.Whole)}' the parts of the stacked walls did not meet: the common plane passes beside them. Draw it along the wall itself, so that at least one part has out_mm 0");
                        continue;
                    }
                    work.Look(its);
                    foreach (var (wall, which) in new[] { (part, end), (its, there) })
                        WallElementKind.Put(wall, which == 0 ? Line.CreateBound(corner, Plan.Down(Axis(wall).GetEndPoint(1))) : Line.CreateBound(Plan.Down(Axis(wall).GetEndPoint(0)), corner));
                    work.Doc.Regenerate();
                }
            }
    }

    static Curve Axis(Wall wall) => ((LocationCurve)wall.Location).Curve;
    /// <summary>Where the lines of two straight walls cross on the plan.</summary>
    static XYZ? Crossing(Wall one, Wall other)
    {
        if (Axis(one) is not Line a || Axis(other) is not Line b || a.Direction.CrossProduct(b.Direction).Z is var turn && Math.Abs(turn) < 0.01) return null;
        return Plan.Down(a.GetEndPoint(0) + a.Direction * ((b.GetEndPoint(0) - a.GetEndPoint(0)).CrossProduct(b.Direction).Z / turn));
    }

    /// <summary>Every part in the words of an ordinary wall.</summary>
    static List<Args> Asked(Args a)
    {
        var (walls, up, line) = (new List<Args>(), a.Number("bottom_mm"), WallElementKind.Axis(a));
        foreach (var part in a.List("parts"))
        {
            var there = WallElementKind.Axis(a, part.Number("out_mm").Ft() * (a.Text("outside") == "left" ? 1 : -1));
            walls.Add(Args.Of(Plains, new()
            {
                ["type"] = part.Text("type"), ["level"] = a.Text("level"), ["start_mm"] = Plan.Point(there.GetEndPoint(0)), ["end_mm"] = Plan.Point(there.GetEndPoint(1)), ["bulge_mm"] = a.Number("bulge_mm") * Chord(there) / Chord(line), ["lean_deg"] = 0.0,
                ["line"] = a.Text("line"), ["outside"] = a.Text("outside"), ["bottom_mm"] = up, ["height_mm"] = part.Number("height_mm"), ["structural"] = a.Flag("structural"),
            }, part.At));
            up += part.Number("height_mm");
        }
        if (a.Has("height_mm") && Math.Abs(up - a.Number("bottom_mm") - a.Number("height_mm")) > Sheet.LengthTolerance)
            throw new Refusal("bad_args", $"The part heights add up to {Wire.Tidy(up - a.Number("bottom_mm"))} mm. The height of such a wall is changed by parts: give parts", a.Where("height_mm"));
        return walls;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var stack = Stack.Of((Wall)e);
        if (Ready(stack))
        {
            if (!a.Has("type")) return false;
            Centred(a);
            if (!WallElementKind.Stays(work, stack.Whole, a)) return false;
            if (a.New("type")) stack.Whole.WallType = work.Get<WallType>(a, "type");
            if (a.New("outside")) stack.Whole.Flip();
            if (a.AnyNew("start_mm", "end_mm", "bulge_mm")) WallElementKind.Put(stack.Whole, WallElementKind.Axis(a));
            if (a.New("level")) e.Set(BuiltInParameter.WALL_BASE_CONSTRAINT, work.Get<Level>(a, "level").Id, a.Where("level"));
            if (a.New("bottom_mm")) e.Set(BuiltInParameter.WALL_BASE_OFFSET, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
            if (a.New("height_mm")) e.Set(BuiltInParameter.WALL_USER_HEIGHT_PARAM, a.Number("height_mm").Ft(), a.Where("height_mm"));
            if (a.New("structural")) e.Set(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT, a.Flag("structural") ? 1 : 0, a.Where("structural"));
            return true;
        }
        if (!a.Has("parts")) return false;
        var asked = Asked(a);
        if (asked.Count != stack.Walls.Count) return false;
        // Read before any of them is touched: they are joined, and one changes the faces of another.
        var jobs = stack.Walls.Zip(asked, (wall, one) => (Wall: wall, Asked: one.Over(work, Plain.ReadBack(work, wall), Plains))).ToList();
        if (jobs.Any(j => !WallElementKind.Stays(work, j.Wall, j.Asked))) return false;
        foreach (var (wall, _) in jobs.Skip(1)) work.Look(wall);
        foreach (var (wall, one) in jobs) Plain.Change(work, wall, one);
        Bind(work, stack.Walls, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var stack = Stack.Of((Wall)e);
        if (!Ready(stack))
            foreach (var (wall, i) in stack.Walls.Select((w, i) => (w, i)))
            {
                double asked = wall.WallType.Width.Mm(), got = new WallShape(wall).ThicknessMm;
                s.Add($"parts[{i}].thickness_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
            }
        var told = new JsonObject();
        Tell(work, e, told);
        foreach (var (name, value) in told) s.Add(name, null, value?.DeepClone(), true);
    }

    /// <summary>What each of the upper walls carries besides its place, for those made instead of them.</summary>
    public override Action<Element>? Keeps(Element element)
    {
        var old = Over(Stack.Of((Wall)element));
        return made => { foreach (var (extras, wall) in old.Zip(Stack.Of((Wall)made).Walls.Skip(1))) { extras.Put(wall, Plain, new Dictionary<ElementId, ElementId>()); extras.Pin(wall); } };
    }

    public override string? Loses(Element element)
    {
        var stack = Stack.Of((Wall)element);
        var lost = Over(stack).SelectMany(x => x.Loses).Distinct().ToList();
        if (stack.Walls.Append(stack.Whole).Any(w => w.SketchId != ElementId.InvalidElementId)) lost.Add("the drawn wall profile");
        return lost.Count > 0 ? string.Join(", ", lost) : null;
    }

    static List<Extras> Over(Stack stack) => Ready(stack) ? [] : stack.Walls.Skip(1).Select(w => new Extras(w, Plain)).ToList();
}
