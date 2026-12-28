using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Tells a family in the words it would be asked for: first as it stands, in numbers, and then every number that goes with
/// the parameters as an expression. What these words do not reach is told apart, in prose.
/// </summary>
sealed class FamilyReader
{
    static readonly string[] Letters = ["x", "y", "z"];

    readonly Document doc;
    readonly FamilyParameters parameters;
    readonly Dictionary<string, GenericForm> forms;
    /// <summary>How everything here follows the parameters.</summary>
    public readonly FamilyRules Rules;
    /// <summary>Bodies made with families inside this one, and those of them that are told.</summary>
    readonly Dictionary<string, (Element Element, JsonObject Asked)> composed;
    readonly HashSet<ElementId> own = [];
    /// <summary>What a family is set by that has no point of its own.</summary>
    readonly List<XYZ> points;
    /// <summary>What the parameters say that were made for one place only.</summary>
    readonly Dictionary<string, string> helpers;
    /// <summary>Bodies that are not told at all, and those that are told only as they stand now.</summary>
    public readonly HashSet<string> Untold = [], Unsure = [];
    public readonly List<string> Beyond = [];
    public readonly JsonObject Told = [];

    public FamilyReader(Document doc)
    {
        (this.doc, parameters, forms, composed, points) = (doc, new FamilyParameters(doc), FamilyForms.Of(doc), FamilyForms.Composed(doc), BetweenPoints.PointsOf(doc).Select(p => p.Position).ToList());
        helpers = parameters.There().Where(p => p.IsHelper).ToDictionary(p => p.Name, p => p.Formula!.ToString());
        var now = Drawn(Beyond.Add, Untold);
        var rules = Rules = new FamilyRules(doc, parameters, parameters.Acting(), () =>
        {
            var all = FamilyFrame.Look(doc);
            foreach (var (at, value) in Numbers(Drawn(_ => { }, []), "")) all[at] = value.GetValue<double>();
            return all;
        });
        var used = new HashSet<string>();
        foreach (var (at, value) in Numbers(now, "").ToList())
            if (rules[at] is { } rule) { if (!rule.Fixed) { value.ReplaceWith((JsonNode)rule.ToString()); used.UnionWith(rule.Names()); } }
            else
            {
                Beyond.Add($"{NameAt(now, at)}: {rules.Odd.GetValueOrDefault(at, "changes in an unknown way")}, written as it is ({at})");
                if (at.StartsWith("bodies[") && now["bodies"]![int.Parse(at[7..at.IndexOf(']')])]!["name"]!.GetValue<string>() is var body) Unsure.Add(body);
            }
        Composed(now["bodies"]!.AsArray(), used);
        foreach (var (name, why) in rules.Stuck) Beyond.Add($"parameter '{name}' does not accept another value: {why}");

        var all = parameters.There();
        foreach (var body in now["bodies"]!.AsArray().Concat(now["lines"]!.AsArray())) foreach (var field in new[] { "material", "visible" }) if (body![field] is { } name) used.Add(name.GetValue<string>());
        foreach (var p in all) if (p.Formula is { } formula) used.UnionWith(formula.Names());
        var kept = all.Where(p => used.Contains(p.Name) || !parameters.IsOwn(p.Name) && !p.IsHelper && (p.Value is not null || !p.IsFree)).ToList();
        foreach (var p in kept.Where(p => p.IsChoice)) Beyond.Add($"parameter '{p.Name}' selects a nested family{(p.Value is { } chosen ? $", now '{chosen.Text()}'" : "")}");
        kept.RemoveAll(p => p.IsChoice);
        foreach (var p in kept) if (p.Raw is { } raw) Beyond.Add($"parameter '{p.Name}' is calculated by a formula that cannot be written here: {raw}");
        Told["params"] = new JsonArray(kept.Select(p => (JsonNode)Param(p)).ToArray());
        if (points.Count > 0) Told["points"] = Spots;
        if (FamilyFrame.WallOf(doc) is { } wall) Told["wall_mm"] = wall.Width.Mm();
        foreach (var (name, part) in now.ToList()) { now.Remove(name); if (part!.AsArray().Count > 0) Told[name] = part; }
        Told["types"] = Types(kept.Where(p => p.IsFree).ToList());
        Rest();
    }

    JsonObject Param(FamilyParam p)
    {
        var told = new JsonObject { ["name"] = p.Name };
        if (p.Data != SpecTypeId.Length) told["data"] = Terms.Data(p.Data);
        if (!p.IsFree) told["formula"] = p.Raw ?? p.Formula!.ToString(); else if (p.Value is { } value) told["value"] = value.DeepClone();
        if (p.PerInstance) told["per_instance"] = true;
        if (p.Shared is { } guid) told["shared"] = guid;
        return told;
    }

    JsonArray Types(List<FamilyParam> free)
    {
        var told = new JsonArray();
        var manager = doc.FamilyManager;
        foreach (var type in manager.Types.Cast<FamilyType>().Where(t => t.Name.Trim().Length > 0).OrderBy(t => t.Name, StringComparer.CurrentCulture))
        {
            var values = new JsonObject();
            foreach (var p in free) if (parameters.Value(parameters[p.Name], type) is { } value && value.Text() != p.Value?.Text()) values[p.Name] = value;
            told.Add((JsonNode)new JsonObject { ["name"] = type.Name, ["values"] = values });
        }
        return told;
    }

    // ------------------------------------------------------------ numbers

    /// <summary>Every number that may be an expression, by its place in the request.</summary>
    static IEnumerable<(string At, JsonNode Value)> Numbers(JsonNode? node, string at) => node switch
    {
        JsonObject o => o.Where(p => p.Key != "turn_deg").SelectMany(p => Numbers(p.Value, at.Length == 0 ? p.Key : $"{at}.{p.Key}")),
        JsonArray a => a.SelectMany((n, i) => Numbers(n, $"{at}[{i}]")),
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => [(at, v)],
        _ => [],
    };

    static string NameAt(JsonObject drawn, string at) => at.Split('[', ']') is [var list, var i, ..] && drawn[list]?[int.Parse(i)]?["name"]?.GetValue<string>() is { } name ? $"'{name}'" : at;

    JsonObject Drawn(Action<string> beyond, HashSet<string> untold)
    {
        var zero = FamilyFrame.ZeroOf(doc);
        var (bodies, lines, openings, ports) = (new JsonArray(), new JsonArray(), new JsonArray(), new JsonArray());
        foreach (var (name, f) in forms.Where(f => !composed.ContainsKey(f.Key)))
        {
            try
            {
                var parts = Shape(f, zero).ToList();
                foreach (var (part, i) in parts.Select((p, i) => (p, i)))
                {
                    var told = new JsonObject { ["name"] = parts.Count == 1 ? name : $"{name}, part {i + 1}" };
                    foreach (var (k, v) in part.ToList()) { part.Remove(k); told[k] = v; }
                    if (!f.IsSolid) told["cut"] = true; else Look(f, f.GetVisibility(), f.Subcategory?.Name, told);
                    bodies.Add((JsonNode)told);
                }
            }
            catch (Refusal r) { beyond($"body '{name}': {r.Message}"); untold.Add(name); }
        }
        foreach (var o in new FilteredElementCollector(doc).OfClass(typeof(Opening)).Cast<Opening>().OrderBy(o => o.Id.Value))
            try { foreach (var loop in ((Sketch)doc.GetElement(o.SketchId)).Profile.Cast<CurveArray>()) openings.Add((JsonNode)Loop(loop.Cast<Curve>(), On(Facing.Front, zero))); }
            catch (Refusal r) { beyond($"opening: {r.Message}"); }
        Lines(zero, lines, beyond);
        Ports(ports, beyond);
        // A plane is told for its name: one without it, or called as a parameter is, says nothing in an expression.
        var planes = new JsonArray(new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().Where(p => p.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() != 1)
            .Select(p => (Plane: p, Name: FamilyFrame.NameOf(p), On: FacingOf(p.GetPlane()))).Where(p => p.Name is not null && p.On is not null && !parameters.Has(p.Name)).GroupBy(p => p.Name).Where(g => g.Count() == 1).Select(g => g.First()).OrderBy(p => p.Plane.Id.Value)
            .Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, [Letters[p.On!.N]] = Along(p.Plane.GetPlane().Origin, p.On, zero) }).ToArray());
        return new() { ["planes"] = planes, ["bodies"] = bodies, ["openings"] = openings, ["lines"] = lines, ["connectors"] = ports };
    }

    // ------------------------------------------------------------ bodies

    JsonArray Spots => new(points.Select(p => (JsonNode)new JsonObject { ["at"] = Facts.Mm(p) }).ToArray());

    /// <summary>Bodies made with families inside this one are told as they were asked for, as long as they are still like that.</summary>
    void Composed(JsonArray told, HashSet<string> used)
    {
        var frame = new Lazy<FamilyFrame>(() => new(doc, parameters, Rules));
        foreach (var (name, (element, asked)) in composed)
        {
            string? how;
            try
            {
                var part = new JsonArray(told.Where(b => b!["cut"] is not null).Select(b => b!.DeepClone()).Prepend(asked.DeepClone()).ToArray());
                var design = new FamilyDesign(Args.Of(FamilyDesign.Fields, points.Count > 0 ? new() { ["points"] = Spots, ["bodies"] = part } : new() { ["bodies"] = part }, ""), parameters.There(), frame.Value);
                var (body, shapes) = (design.Bodies[0], new FamilyShapes(design.Values(), frame.Value.Zero(), design.Points));
                // A cut has no body to measure, and where a row is to have one or none this document shows two.
                how = body.Cut || body.Repeat.Any(r => shapes.Count(r) < 2) ? null : Weighed.Of(design.Left(shapes, body)).Unlike(Weighed.Of(FamilyForms.Solids(element)));
                used.UnionWith(body.Names);
            }
            catch (Refusal r) { how = r.Message; }
            if (how is null) { told.Add(asked.DeepClone()); own.Add(element.Id); continue; }
            Beyond.Add($"body '{name}': it was changed after Archi, {how}");
            Untold.Add(name);
        }
    }

    static Facing? FacingOf(Plane p) => Facing.All.FirstOrDefault(f => Math.Abs(p.Normal.DotProduct(Facing.Axes[f.N])) > 1 - 1e-9);
    static Facing Seen(Sketch sketch) => FacingOf(sketch.SketchPlane.GetPlane()) ?? throw new Refusal("not_supported", "drawn in an inclined plane");
    static double Along(XYZ p, Facing on, XYZ zero) => (p - zero).DotProduct(Facing.Axes[on.N]).Mm();

    /// <summary>From the model to a drawing: its axes, and out of it.</summary>
    static Transform On(Facing on, XYZ zero) => Frame(Facing.Axes[on.U], Facing.Axes[on.V], zero).Inverse;
    static Transform Frame(XYZ x, XYZ y, XYZ origin)
    {
        var t = Transform.Identity;
        (t.BasisX, t.BasisY, t.BasisZ, t.Origin) = (x, y, x.CrossProduct(y), origin);
        return t;
    }

    IEnumerable<JsonObject> Shape(GenericForm f, XYZ zero)
    {
        switch (f)
        {
            case Extrusion x:
                var on = Seen(x.Sketch);
                var plane = x.Sketch.SketchPlane.GetPlane();
                int way = Math.Sign(plane.Normal.DotProduct(Facing.Axes[on.N]));
                double[] ends = [Along(plane.Origin, on, zero) + way * x.StartOffset.Mm(), Along(plane.Origin, on, zero) + way * x.EndOffset.Mm()];
                Array.Sort(ends);
                return Nested(x.Sketch.Profile, On(on, zero)).Select(d =>
                {
                    if (d.Holes.Count == 0 && d.Box is { } box)
                    {
                        var told = new JsonObject();
                        foreach (var (axis, pair) in new[] { (on.U, new[] { box.Left.Mm(), box.Right.Mm() }), (on.V, [box.Low.Mm(), box.High.Mm()]), (on.N, ends) }.OrderBy(p => p.Item1)) told[Letters[axis]] = new JsonArray(pair[0], pair[1]);
                        return told;
                    }
                    var drawn = Start(on, d.Loop, "extrusion");
                    if (d.Holes.Count > 0) drawn["holes"] = new JsonArray(d.Holes.ToArray<JsonNode>());
                    (drawn["from"], drawn["to"]) = (ends[0], ends[1]);
                    return drawn;
                });
            case Blend x:
                on = Seen(x.BottomSketch);
                plane = x.BottomSketch.SketchPlane.GetPlane();
                way = Math.Sign(plane.Normal.DotProduct(Facing.Axes[on.N]));
                var blend = Start(on, Loop(One(x.BottomProfile), On(on, zero)), "blend");
                End(blend, Loop(One(x.TopProfile), On(on, zero)));
                (blend["from"], blend["to"]) = (Along(plane.Origin, on, zero) + way * x.BottomOffset.Mm(), Along(plane.Origin, on, zero) + way * x.TopOffset.Mm());
                return [blend];
            case Revolution x: return Turned(x, zero);
            case Sweep x: return [Swept(x, zero)];
            default: throw new Refusal("not_supported", $"{f.Name} is not written by this description");
        }
    }

    static JsonObject Start(Facing on, JsonObject loop, string shape)
    {
        var told = new JsonObject { ["shape"] = shape };
        if (on != Facing.Plan) told["on"] = on.Name;
        foreach (var (k, v) in loop.ToList()) { loop.Remove(k); told[k] = v; }
        return told;
    }

    static void End(JsonObject told, JsonObject loop) { foreach (var (k, v) in loop.ToList()) { loop.Remove(k); told["end_" + k] = v; } }

    IEnumerable<JsonObject> Turned(Revolution x, XYZ zero)
    {
        var axis = (Line)x.Axis.GeometryCurve;
        int along = Array.FindIndex(Facing.Axes, a => Math.Abs(axis.Direction.DotProduct(a)) > 1 - 1e-9);
        if (along < 0) throw new Refusal("not_supported", "the axis of revolution is inclined");
        var on = Seen(x.Sketch);
        int across = on.U == along ? on.V : on.U;
        // Distances go from the axis, and heights from the point the family is set by.
        var centre = axis.Origin - Facing.Axes[along] * (axis.Origin - zero).DotProduct(Facing.Axes[along]);
        var flat = Frame(Facing.Axes[across], Facing.Axes[along], centre).Inverse;
        double from = x.StartAngle * 180 / Math.PI, to = x.EndAngle * 180 / Math.PI;
        bool full = to - from > 360 - 1e-6;
        if (!full && on != (along == 2 ? Facing.Front : Facing.Plan)) throw new Refusal("not_supported", "a partial turn from a plane from which it is not counted here");
        // Angles go by the right hand around the axis; Revit counts them towards the side its plane looks to.
        if (x.Sketch.SketchPlane.GetPlane().Normal.DotProduct(Facing.Axes[along].CrossProduct(Facing.Axes[across])) < 0) (from, to) = (-to, -from);
        return Nested(x.Sketch.Profile, flat).Select(d =>
        {
            var told = Start(Facing.Plan, d.Loop, "revolution");
            if (d.Holes.Count > 0) told["holes"] = new JsonArray(d.Holes.ToArray<JsonNode>());
            if (along != 2) told["axis"] = Letters[along];
            var at = Facing.Axes.Select(a => (centre - zero).DotProduct(a).Mm()).ToArray();
            told["centre"] = new JsonArray(at[0], at[1], at[2]);
            if (!full) told["turn_deg"] = new JsonArray(Math.Round(from, 6), Math.Round(to, 6));
            return told;
        });
    }

    JsonObject Swept(Sweep x, XYZ zero)
    {
        if (x.PathSketch is not { } sketch) throw new Refusal("not_supported", "the path is taken from edges of other bodies");
        var on = Seen(sketch);
        var path = Chain(sketch.Profile.Cast<CurveArray>().SelectMany(a => a.Cast<Curve>()));
        var told = new JsonObject { ["shape"] = "sweep" };
        if (on != Facing.Plan) told["on"] = on.Name;
        bool closed = path[0].GetEndPoint(0).DistanceTo(path[^1].GetEndPoint(1)).Mm() < 0.1;
        var section = x.ProfileSketch?.Profile ?? Cap(x, path[0].ComputeDerivatives(0, true));
        var plane = x.ProfileSketch?.SketchPlane.GetPlane() ?? Plane.CreateByNormalAndOrigin(path[0].ComputeDerivatives(0, true).BasisX.Normalize(), path[0].GetEndPoint(0));
        var seat = path.SelectMany(c => new[] { 0, 0.5, 1 }.Select(t => c.ComputeDerivatives(t, true))).Where(d => Math.Abs(d.BasisX.Normalize().DotProduct(plane.Normal)) > 1 - 1e-6 && Math.Abs((d.Origin - plane.Origin).DotProduct(plane.Normal)).Mm() < 0.1)
            .Select(d => (d.Origin, Way: d.BasisX.Normalize())).DefaultIfEmpty().First();
        if (seat.Way is null) throw new Refusal("not_supported", "the profile is not drawn across the path");
        double u = seat.Way.DotProduct(Facing.Axes[on.U]), v = seat.Way.DotProduct(Facing.Axes[on.V]);
        var loops = Nested(section, Frame(Facing.Axes[on.U] * v - Facing.Axes[on.V] * u, Facing.Axes[on.N], seat.Origin).Inverse).ToList();
        if (loops.Count > 1) throw new Refusal("not_supported", "the profile consists of several separate outlines");
        foreach (var (k, part) in loops[0].Loop.ToList()) { loops[0].Loop.Remove(k); told[k] = part; }
        if (loops[0].Holes.Count > 0) told["holes"] = new JsonArray(loops[0].Holes.ToArray<JsonNode>());
        told["path"] = Points(path, closed, on, zero);
        if (closed) told["closed"] = true;
        told["at"] = Along(sketch.SketchPlane.GetPlane().Origin, on, zero);
        return told;
    }

    /// <summary>The outlines of a section that is a family of its own: they are seen on the face the body begins with.</summary>
    static CurveArrArray Cap(Sweep x, Transform start)
    {
        var way = start.BasisX.Normalize();
        var face = FamilyForms.Solids(x).SelectMany(s => s.Faces.OfType<PlanarFace>()).FirstOrDefault(f => f.FaceNormal.DotProduct(way) < -1 + 1e-6 && Math.Abs((f.Origin - start.Origin).DotProduct(way)).Mm() < 0.1)
            ?? throw new Refusal("not_supported", $"the profile is a separate family '{x.ProfileSymbol?.Profile?.Family.Name}', and it cannot be seen from the body");
        var loops = new CurveArrArray();
        foreach (var loop in face.GetEdgesAsCurveLoops())
        {
            var one = new CurveArray();
            foreach (var c in loop) one.Append(c);
            loops.Append(one);
        }
        return loops;
    }

    // ------------------------------------------------------------ outlines

    static IEnumerable<Curve> One(CurveArrArray loops) => loops.Size == 1 ? loops.get_Item(0).Cast<Curve>() : throw new Refusal("not_supported", "a profile of several outlines");

    /// <summary>A closed line: corners with arcs between them, or a circle.</summary>
    static JsonObject Loop(IEnumerable<Curve> lines, Transform flat) => Loop(lines, flat, out _);
    static JsonObject Loop(IEnumerable<Curve> lines, Transform flat, out Figure figure)
    {
        var all = lines.Select(c => c.CreateTransformed(flat)).ToList();
        // Wherever the body begins, its outlines are compared on one plane.
        double off = (all[0].IsBound ? all[0].GetEndPoint(0) : all[0].Evaluate(0, false)).Z;
        all = all.Select(c => c.CreateTransformed(Transform.CreateTranslation(-off * XYZ.BasisZ))).ToList();
        figure = Figure.Drawn(all, Transform.Identity) is [var one] ? one : throw new Refusal("not_supported", "the outline falls apart into several");
        if (all.All(c => c is Arc) && all.Cast<Arc>().All(c => c.Center.DistanceTo(((Arc)all[0]).Center).Mm() < 1e-3 && Math.Abs(c.Radius - ((Arc)all[0]).Radius).Mm() < 1e-3))
        {
            var round = (Arc)all[0];
            return new() { ["circle"] = new JsonObject { ["at"] = new JsonArray(round.Center.X.Mm(), round.Center.Y.Mm()), ["diameter"] = 2 * round.Radius.Mm() } };
        }
        return new() { ["outline"] = new JsonArray(figure.Sides.Select(c => (JsonNode)Corner(c, -1)).ToArray()) };
    }

    /// <summary>The beginning of a side, and how far its middle stands out to the left of the way, or with a minus to the right.</summary>
    static JsonArray Corner(Curve c, int side)
    {
        var (from, to) = (c.GetEndPoint(0), c.GetEndPoint(1));
        var corner = new JsonArray(from.X.Mm(), from.Y.Mm());
        var way = (to - from).Normalize();
        if (c is Arc) corner.Add((JsonNode)(side * new XYZ(-way.Y, way.X, 0).DotProduct(c.Evaluate(0.5, true) - (from + to) / 2)).Mm());
        return corner;
    }

    static JsonArray Points(List<Curve> path, bool closed, Facing on, XYZ zero)
    {
        var flat = On(on, zero);
        var points = path.Select(c => (JsonNode)Corner(c.CreateTransformed(flat), 1)).ToList();
        if (!closed) { var end = flat.OfPoint(path[^1].GetEndPoint(1)); points.Add(new JsonArray(end.X.Mm(), end.Y.Mm())); }
        return new(points.ToArray());
    }

    /// <summary>Separate outlines, each with the holes inside it.</summary>
    static IEnumerable<(JsonObject Loop, Figure? Box, List<JsonObject> Holes)> Nested(CurveArrArray loops, Transform flat)
    {
        var all = loops.Cast<CurveArray>().Select(l => (Told: Loop(l.Cast<Curve>(), flat, out var figure), Figure: figure)).ToList();
        foreach (var (told, figure) in all.Where(l => all.All(o => o.Figure == l.Figure || !o.Figure.Holds(l.Figure))))
            yield return (told, figure.IsBox && told.ContainsKey("outline") ? figure : null, all.Where(o => figure.Holds(o.Figure)).Select(o => o.Told).ToList());
    }

    /// <summary>Lines one after another, each turned the way of the whole.</summary>
    static List<Curve> Chain(IEnumerable<Curve> lines)
    {
        var left = lines.ToList();
        if (left.FirstOrDefault(c => c is not (Line or Arc) || !c.IsBound) is { } odd) throw new Refusal("not_supported", $"the path is not made of lines and arcs ({odd.GetType().Name})");
        bool Meet(XYZ a, XYZ b) => a.DistanceTo(b).Mm() < 0.1;
        var chain = new List<Curve> { left[0] };
        left.RemoveAt(0);
        while (left.Count > 0)
        {
            var (start, end) = (chain[0].GetEndPoint(0), chain[^1].GetEndPoint(1));
            int i = left.FindIndex(c => Meet(c.GetEndPoint(0), end) || Meet(c.GetEndPoint(1), end));
            if (i >= 0) chain.Add(Meet(left[i].GetEndPoint(0), end) ? left[i] : left[i].CreateReversed());
            else if ((i = left.FindIndex(c => Meet(c.GetEndPoint(0), start) || Meet(c.GetEndPoint(1), start))) >= 0) chain.Insert(0, Meet(left[i].GetEndPoint(1), start) ? left[i] : left[i].CreateReversed());
            else break;
            left.RemoveAt(i);
        }
        return left.Count == 0 ? chain : throw new Refusal("not_supported", "the path is broken");
    }

    // ------------------------------------------------------------ lines and looks

    void Lines(XYZ zero, JsonArray told, Action<string> beyond)
    {
        JsonObject? before = null;
        XYZ? end = null;
        foreach (var line in FamilyForms.Lines(doc))
        {
            var (curve, plane) = (line.GeometryCurve, line.SketchPlane?.GetPlane());
            if (plane is null || FacingOf(plane) is not { } on || curve is not (Line or Arc)) { beyond($"line '{line.LineStyle?.Name}': {(curve is not (Line or Arc) ? curve?.GetType().Name ?? "no kind" : plane is null ? "on its own, in no plane" : "in an inclined plane")}"); continue; }
            var looks = new JsonObject();
            if (on != Facing.Plan) looks["on"] = on.Name;
            if (line is ModelCurve) looks["model"] = true;
            Look(line, line is ModelCurve m ? m.GetVisibility() : ((SymbolicCurve)line).GetVisibility(), (line.LineStyle as GraphicsStyle)?.GraphicsStyleCategory?.Name, looks);
            var flat = On(on, zero);
            if (!curve.IsBound) { looks["circle"] = Loop([curve], flat)["circle"]!.DeepClone(); told.Add((JsonNode)looks); before = null; continue; }
            // Lines drawn one after another with the same looks are one line.
            if (before is not null && end!.DistanceTo(curve.GetEndPoint(0)).Mm() < 0.1 && looks.All(p => before[p.Key]?.Text() == p.Value?.Text()) && before.Count == looks.Count + 1)
            {
                var points = before["points"]!.AsArray();
                points.RemoveAt(points.Count - 1);
                foreach (var p in Points([curve], false, on, zero).ToList()) points.Add(p!.DeepClone());
            }
            else { looks["points"] = Points([curve], false, on, zero); told.Add((JsonNode)looks); before = looks; }
            end = curve.GetEndPoint(1);
        }
    }

    void Ports(JsonArray told, Action<string> beyond)
    {
        foreach (var c in new FilteredElementCollector(doc).OfClass(typeof(ConnectorElement)).Cast<ConnectorElement>().OrderBy(c => c.Id.Value))
        {
            var looks = c.CoordinateSystem.BasisZ;
            var name = c.get_Parameter(BuiltInParameter.RBS_CONNECTOR_DESCRIPTION)?.AsString() is { Length: > 0 } text ? text : null;
            int axis = Array.FindIndex(Facing.Axes, a => Math.Abs(looks.DotProduct(a)) > 1 - 1e-9), way = axis < 0 ? 0 : Math.Sign(looks.DotProduct(Facing.Axes[axis]));
            void Odd(string why) => beyond($"connector{(name is null ? "" : $" '{name}'")}: {why}");
            if (axis < 0) { Odd("looks at a slant"); continue; }
            if (forms.FirstOrDefault(f => f.Value.IsSolid && FamilyForms.Middle(FamilyForms.Solids(f.Value), axis, way) is { } middle && middle.DistanceTo(c.Origin).Mm() < 0.1).Key is not { } body) { Odd("not in the middle of an end face of a body"); continue; }
            var kind = c.Domain switch { Domain.DomainPiping => "pipe", Domain.DomainHvac => "duct", Domain.DomainElectrical => "electric", _ => c.Shape == ConnectorProfileType.Round ? "conduit" : "cable_tray" };
            var one = new JsonObject { ["for"] = kind, ["body"] = body, ["looks"] = (way > 0 ? "+" : "-") + Letters[axis] };
            if (kind is not ("conduit" or "cable_tray"))
            {
                var system = c.SystemClassification == MEPSystemClassification.DataCircuit ? "Data" : c.SystemClassification.ToString();
                if (!FamilyDesign.Systems(kind).Contains(system)) { Odd($"system type {system}"); continue; }
                one["system"] = system;
            }
            if (kind != "electric") { if (c.Shape == ConnectorProfileType.Round) one["diameter"] = 2 * c.Radius.Mm(); else (one["width"], one["height"]) = (c.Width.Mm(), c.Height.Mm()); }
            var flow = (FlowDirectionType?)(c.get_Parameter(BuiltInParameter.RBS_PIPE_FLOW_DIRECTION_PARAM) ?? c.get_Parameter(BuiltInParameter.RBS_DUCT_FLOW_DIRECTION_PARAM))?.AsInteger();
            if (flow is FlowDirectionType.In or FlowDirectionType.Out) one["flow"] = flow == FlowDirectionType.In ? "in" : "out";
            if (name is not null) one["description"] = name;
            told.Add((JsonNode)one);
        }
    }

    void Look(Element e, FamilyElementVisibility shown, string? subcategory, JsonObject told)
    {
        string? By(BuiltInParameter p) => e.get_Parameter(p) is { } own ? doc.FamilyManager.GetAssociatedFamilyParameter(own)?.Definition.Name : null;
        if ((By(BuiltInParameter.MATERIAL_ID_PARAM) ?? (e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM) is { } m ? (doc.GetElement(m.AsElementId()) as Material)?.Name : null)) is { } material) told["material"] = material;
        if (subcategory is not null && subcategory != doc.OwnerFamily.FamilyCategory?.Name) told["subcategory"] = subcategory;
        if (By(BuiltInParameter.IS_VISIBLE_PARAM) is { } when) told["visible"] = helpers.GetValueOrDefault(when, when);
        void Some(string field, params (string Name, bool On)[] all) { if (all.Any(x => !x.On)) told[field] = new JsonArray(all.Where(x => x.On).Select(x => (JsonNode)x.Name).ToArray()); }
        Some("detail", ("coarse", shown.IsShownInCoarse), ("medium", shown.IsShownInMedium), ("fine", shown.IsShownInFine));
        if (e is not SymbolicCurve) Some("views", ("plan", shown.IsShownInTopBottom), ("cut", shown.IsShownInPlanRCPCut), ("front", shown.IsShownInFrontBack), ("side", shown.IsShownInLeftRight));
    }

    /// <summary>Every body of the family is told, and how it follows the parameters.</summary>
    public bool Whole => Untold.Count == 0 && Unsure.Count == 0 && Rules.Stuck.Count == 0 && !Alien.Any() && !Arrays.Any() && !Merged.Any();

    /// <summary>Solids that are one body.</summary>
    IEnumerable<List<string>> Merged => new FilteredElementCollector(doc).OfClass(typeof(GeomCombination)).Cast<GeomCombination>()
        .Select(c => c.AllMembers.Cast<Element>().Select(e => forms.FirstOrDefault(f => f.Value.Id == e.Id && f.Value.IsSolid).Key).OfType<string>().ToList()).Where(c => c.Count > 1);

    /// <summary>Families inside this one, and rows, but for those of bodies told as repeated.</summary>
    IEnumerable<FamilyInstance> Alien => new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(i => !own.Contains(i.Symbol.Family.Id));
    IEnumerable<BaseArray> Arrays => new FilteredElementCollector(doc).OfClass(typeof(BaseArray)).Cast<BaseArray>()
        .Where(a => !a.GetOriginalMemberIds().Select(doc.GetElement).OfType<Group>().SelectMany(g => g.GetMemberIds()).Select(doc.GetElement).Any(e => e is FamilyInstance i && own.Contains(i.Symbol.Family.Id)));

    /// <summary>What else is in the family.</summary>
    void Rest()
    {
        foreach (var g in Alien.GroupBy(FamilyForms.Called)) Beyond.Add($"nested family '{g.Key}'{(g.Count() > 1 ? $", {g.Count()} pcs" : "")}");
        foreach (var one in Merged) Beyond.Add($"bodies {string.Join(", ", one.Select(n => $"'{n}'"))} are merged into one");
        foreach (var a in Arrays) Beyond.Add($"array of {a.NumMembers} pcs{(a.Label is { } n ? $", count — '{n.Definition.Name}'" : "")}");
        foreach (var g in new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => e is ModelText or TextNote or FilledRegion or ImportInstance or FreeFormElement or ImageInstance).GroupBy(e => e.Category?.Name ?? e.Name)) Beyond.Add($"{g.Key}: {g.Count()} pcs");
    }
}
