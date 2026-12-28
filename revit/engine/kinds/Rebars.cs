using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// One bar or a row of equal bars. Its axis is told by corners, as a bending schedule draws it: fillets and hooks come from the
/// types. Whether every bar lies in concrete under its cover is measured from the bars as they stand in the model.
/// </summary>
sealed class RebarKind : ElementKind
{
    public static readonly (string, RebarStyle)[] Uses = [("bar", RebarStyle.Standard), ("tie", RebarStyle.StirrupTie)];
    static readonly (string, RebarLayoutRule)[] Rules =
        [("count_length", RebarLayoutRule.FixedNumber), ("count_step", RebarLayoutRule.NumberWithSpacing), ("step_length", RebarLayoutRule.MaximumSpacing),
            ("clear_length", RebarLayoutRule.MinimumClearSpacing)];

    public override string Name => "rebar";
    public override string Group => "reinforcement";
    public override string Title => "a rebar bar or a set of identical bars in concrete";
    public override string Synonyms => "reinforcement, rebar, stirrup, tie, starter bar, single bar, place a bar, reinforcing bar, dowel";
    public override bool Is(Element e) => e is Rebar;

    static Field Hook(string name, string where) => new(name, Kind.Group, $"Hook at the {where} of the bar. null: none")
    {
        Optional = true, None = true,
        Item =
        [
            Field.Ref<RebarHookType>("type", "Hook type"),
            Field.Way("to", "Which way it is bent across the end of the bar; for a bar with bends it may be omitted: then toward the inside of the nearest bend") with { Optional = true },
        ],
    };

    public override Field[] Fields =>
    [
        Field.Ref<Element>("host", "The element whose concrete the bar lies in: column, beam, wall, slab, foundation") with { Moves = true },
        Field.Ref<RebarBarType>("type", "Bar type"),
        new("as", Kind.Choice, "bar: a main or structural bar, tie: a stirrup or tie; they have their own bend diameter and their own hooks") { Options = Uses.Keys(), Optional = true,
            Otherwise = "bar" },
        new("points_mm", Kind.Contour, "Bar axis in the model: ends and corners [x, y, z], mm, in one plane. The bar type itself makes the bends. An end with a hook is named the same way as a corner: where the hook axis would go across. A closed stirrup ends at the same point it starts")
            { Dims = 3, Open = true, Ordered = true, Unless = "form", Of = "form", Moves = true },
        Field.Numbers("arc_mm", 3, "A bar of a single arc: a point on it between the two ends in points_mm") with { Optional = true, None = true, Of = "points_mm form", Moves = true },
        Field.Ref<RebarShape>("shape", "Shape from the project library. If not named, a suitable existing one, and when there is none, Revit creates a new one") with { Optional = true,
            Of = "points_mm arc_mm as start_hook end_hook" },
        new("form", Kind.Group, "Instead of points_mm: a bar by the dimensions of the shape 'shape'")
        {
            Optional = true, Of = "points_mm arc_mm", Moves = true,
            Item =
            [
                new("sizes", Kind.List, "Dimensions, as in the bending schedule. One not named stays as in the shape itself")
                    { Optional = true, Key = "size", Item = [new("size", Kind.Text, "Name of the dimension in the shape: A, B, C"), Field.Mm("length_mm", "Length", 0)] },
                Field.Numbers("from_mm", 3, "Where the axis starts [x, y, z], mm"), Field.Way("along", "Where the first segment goes"),
                    Field.Way("bend_to", "Which way the first bend goes, across the first segment") with { Optional = true },
            ],
        },
        Hook("start_hook", "start"), Hook("end_hook", "end"),
        Field.Ref<EndTreatmentType>("start_end", "End treatment of the start for a coupler. null: none") with { Optional = true, None = true, Of = "start_hook" },
        Field.Ref<EndTreatmentType>("end_end", "End treatment of the end. null: none") with { Optional = true, None = true, Of = "end_hook" },
        new("row", Kind.Group, "A set (row) of identical bars. null: a single bar")
        {
            Optional = true, None = true,
            Item =
            [
                Field.Way("to", "Which way the set goes from the first bar, across the plane of the bar"),
                new("rule", Kind.Choice, "What defines the set: count_length: a count over the set length, count_step: a count and a spacing, step_length: the set length and a spacing no greater than the given one, clear_length: the set length and a clear distance no less than the given one") { Options = Rules.Keys() },
                new("count", Kind.Number, "Number of positions in the set, including the first and the last") { Whole = true, Min = 2, Max = 1002, Optional = true, Of = "rule" },
                Field.Mm("step_mm", "Spacing between axes", 0.1) with { Optional = true, Of = "rule" }, Field.Mm("clear_mm", "Clear distance", 0.1) with { Optional = true, Of = "rule" },
                Field.Mm("length_mm", "From the axis of the first to the axis of the last", 0.1) with { Optional = true, Of = "rule" },
                new("first", Kind.Bool, "Whether the first bar of the set is there") { Optional = true, Otherwise = true }, new("last", Kind.Bool, "Whether the last one is there") { Optional = true, Otherwise = true },
                new("without", Kind.List, "Which other bars of the set are absent") { Optional = true, AnyOrder = true,
                    Item = [new("number", Kind.Number, "Position number, the first is 1") { Whole = true, Min = 1, Max = 1002 }] },
            ],
        },
        new("beyond", Kind.Bool, "The bar is meant to stick out of the concrete: a starter bar, a pass into the adjacent element") { Optional = true, Otherwise = false },
        Field.Mm("less_cover_mm", "How much less concrete over it than set for the face, when this is intended") with { Optional = true, Otherwise = 0 },
    ];

    /// <summary>The axis of a bar as it is drawn, without fillets and hooks.</summary>
    /// <param name="Arc">A point of the arc, when the bar is a single one.</param>
    sealed record Drawn(XYZ[] Points, XYZ? Arc)
    {
        public bool IsStraight => Points.Length == 2 && Arc is null;
        public Drawn Back => this with { Points = Points.Reverse().ToArray() };

        public List<Curve> Curves => Arc is not null ? [Autodesk.Revit.DB.Arc.Create(Points[0], Points[1], Arc)] : Points.Skip(1).Select((p, i) => (Curve)Line.CreateBound(Points[i], p)).ToList();

        /// <summary>Which way the axis goes at one of its ends: 0 is the start.</summary>
        public XYZ Along(int end) => (end == 0 ? Curves[0].ComputeDerivatives(0, true) : Curves[^1].ComputeDerivatives(1, true)).BasisX.Normalize();

        /// <summary>
        /// The same with its ends farther out. For Revit a bar with a hook ends on the outside of the bend of the hook, half of the bar
        /// farther than the axis; only so the last side of a tie lies where the first one begins.
        /// </summary>
        public Drawn Longer(double start, double end)
        {
            if (start == 0 && end == 0) return this;
            var p = Points.ToArray();
            if (Arc is null) (p[0], p[^1]) = (p[0] - Along(0) * start, p[^1] + Along(1) * end);
            else
            {
                var circle = (Arc)Curves[0].Clone();
                var (from, to) = (circle.GetEndParameter(0) - start / circle.Radius, circle.GetEndParameter(1) + end / circle.Radius);
                circle.MakeUnbound();
                (p[0], p[^1]) = (circle.Evaluate(from, false), circle.Evaluate(to, false));
            }
            return this with { Points = p };
        }

        /// <summary>The normal of the plane the bar turns in, so that the first bend goes to the left of the way. Null for a straight bar.</summary>
        public XYZ? Normal
        {
            get
            {
                if (IsStraight) return null;
                var p = Arc is null ? Points : [Points[0], Arc, Points[1]];
                return Enumerable.Range(1, p.Length - 2).Select(i => (p[i] - p[i - 1]).Normalize().CrossProduct((p[i + 1] - p[i]).Normalize())).First(n => n.GetLength() > 1e-9).Normalize();
            }
        }

        /// <summary>Where the bend nearest to an end goes, seen from that end.</summary>
        public XYZ? Inside(int end)
        {
            if (IsStraight) return null;
            if (Arc is not null) return ((XYZ?)Curves[0].ComputeDerivatives(end, true).BasisY)!.Normalize();
            var p = end == 0 ? Points : Points.Reverse().ToArray();
            return Across(p[2] - p[1], p[1] - p[0]);
        }
    }

    /// <summary>The part of a direction that goes across another one.</summary>
    static XYZ Across(XYZ way, XYZ along) => way - along.Normalize() * way.DotProduct(along.Normalize()) is var rest && rest.GetLength() > 1e-9 ? rest.Normalize() : XYZ.Zero;

    static Drawn? DrawnOf(Rebar r)
    {
        var curves = r.GetCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
        if (curves is [Arc { IsBound: true } arc]) return new([arc.GetEndPoint(0), arc.GetEndPoint(1)], arc.Evaluate(0.5, true));
        return curves.Count == 0 || curves.Any(c => c is not Line) ? null : new([curves[0].GetEndPoint(0), .. curves.Select(c => c.GetEndPoint(1))], null);
    }

    /// <summary>
    /// Revit turns a bar round by itself, for one when a coupler is put on its second end: that end is the first one from then on. The
    /// ends go on being called as they were when the bar was asked for, so the note keeps which way it went.
    /// </summary>
    static bool Turned(Rebar r) => Note.Read(r)?["way"] is JsonArray way && r.IsRebarShapeDriven() && DrawnOf(r) is { } drawn
        && (drawn.Points[^1] - drawn.Points[0]).DotProduct(new(way[0]!.GetValue<double>(), way[1]!.GetValue<double>(), way[2]!.GetValue<double>())) < -1e-3;

    /// <summary>The number that Revit has for an end of a bar, 0 or 1, by the number it was asked with, and the other way round.</summary>
    public static int EndOf(Rebar r, int end) => Turned(r) ? 1 - end : end;

    /// <summary>Notes which way a bar goes that nobody has asked for here, before Revit turns it round.</summary>
    public static void Remember(Rebar r)
    {
        var note = Note.Read(r) ?? [];
        if (note["way"] is null && r.IsRebarShapeDriven() && DrawnOf(r) is { } drawn && WayOf(drawn) is { } way) Note.Write(r, new JsonObject(note.Select(p => KeyValuePair.Create(p.Key,
            p.Value?.DeepClone()))) { ["way"] = way });
    }
    static JsonArray? WayOf(Drawn drawn) => drawn.Points[^1] - drawn.Points[0] is var way && way.GetLength().Mm() > 10 ? Way(way.Normalize()) : null;

    static JsonArray Place(XYZ p) => new(Wire.Tidy(p.X.Mm()), Wire.Tidy(p.Y.Mm()), Wire.Tidy(p.Z.Mm()));
    static JsonArray Way(XYZ v) => new(Math.Round(v.X, 6) + 0.0, Math.Round(v.Y, 6) + 0.0, Math.Round(v.Z, 6) + 0.0);

    /// <summary>What a bar is like when these fields cannot tell it.</summary>
    static string? Odd(Rebar r)
    {
        if (!r.IsRebarShapeDriven()) return "free form: such a bar is built from the concrete faces, not from points";
        if (((RebarShape)r.Document.GetElement(r.GetShapeId())).GetMultiplanarDefinition() is not null) return "multiplanar shape: the bar is not bent in one plane";
        return DrawnOf(r) is null ? "a shape with arcs or a spiral" : null;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, r) = (e.Document, (Rebar)e);
        var o = new JsonObject
        {
            ["host"] = doc.GetElement(r.GetHostId())?.UniqueId, ["type"] = doc.GetElement(r.GetTypeId()).UniqueId,
            ["as"] = Uses.Key(((RebarShape)doc.GetElement(r.GetAllRebarShapeIds().First())).RebarStyle), ["shape"] = doc.GetElement(r.GetAllRebarShapeIds().First()).UniqueId,
        };
        var note = Note.Read(r);
        foreach (var name in new[] { "beyond", "less_cover_mm" }) if (note?[name] is { } told) o[name] = told.DeepClone();
        if (Odd(r) is { } words)
        {
            o["points_mm"] = words;
            return o;
        }
        var real = Asks(r)!;
        var drawn = Turned(r) ? real.Back : real;
        o["points_mm"] = new JsonArray(drawn.Points.Select(p => (JsonNode)Place(p)).ToArray());
        o["arc_mm"] = drawn.Arc is { } arc ? Place(arc) : null;
        if (note?["form"] is not null) o["form"] = new JsonObject
        {
            ["sizes"] = Sizes(r), ["from_mm"] = Place(drawn.Points[0]), ["along"] = Way(drawn.Along(0)), ["bend_to"] = drawn.Inside(0) is { } side ? Way(side) : null,
        };
        var full = r.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
        for (int end = 0; end < 2; end++)
        {
            var its = EndOf(r, end);
            o[end == 0 ? "start_end" : "end_end"] = doc.GetElement(r.GetEndTreatmentTypeId(its))?.UniqueId;
            o[end == 0 ? "start_hook" : "end_hook"] = doc.GetElement(r.GetHookTypeId(its)) is { } hook
                ? new JsonObject { ["type"] = hook.UniqueId, ["to"] = HookWay(full, real, its) is { } to ? Way(to) : null } : null;
        }
        o["row"] = RowOf(r);
        return o;
    }

    /// <summary>The axis with its hooked ends where a request names them.</summary>
    static Drawn? Asks(Rebar r)
    {
        double Half(int end) => r.GetHookTypeId(end) == ElementId.InvalidElementId ? 0 : ((RebarBarType)r.Document.GetElement(r.GetTypeId())).BarModelDiameter / 2;
        return DrawnOf(r)?.Longer(-Half(0), -Half(1));
    }

    /// <summary>Where a hook goes, from its own bend.</summary>
    static XYZ? HookWay(IList<Curve> full, Drawn drawn, int end)
    {
        // The bend of the hook is the last arc of the bar, and it begins along the bar.
        var bend = (end == 0 ? full.Take(2) : full.Reverse().Take(2)).OfType<Arc>().FirstOrDefault();
        if (bend is null) return null;
        var from = bend.GetEndPoint(end == 0 ? 1 : 0);
        return Across(bend.Center - from, drawn.Along(end)) is var to && to.GetLength() > 0.5 ? to : null;
    }

    static JsonArray Sizes(Rebar r)
    {
        var doc = r.Document;
        var definition = ((RebarShape)doc.GetElement(r.GetShapeId())).GetRebarShapeDefinition();
        return new(definition.GetParameters().Select(p => (doc.GetElement(p)?.Name, Value: r.Parameters.Cast<Parameter>().FirstOrDefault(x => x.Id == p)?.AsDouble() ?? 0)).Where(p =>
            p.Name is not null && p.Value > 1e-6)
            .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => (JsonNode)new JsonObject { ["size"] = p.Name, ["length_mm"] = p.Value.Mm() }).ToArray());
    }

    static JsonNode? RowOf(Rebar r)
    {
        if (r.LayoutRule == RebarLayoutRule.Single) return null;
        if (r.HasVariableLengthBars) return "the bars of the set have different lengths: each one reaches its own face";
        var (a, places) = (r.GetShapeDrivenAccessor(), r.NumberOfBarPositions);
        if (Enumerable.Range(0, places).Any(i => r.GetMovedBarTransform(i) is { IsIdentity: false })) return "some bars of the set are moved individually";
        var o = new JsonObject { ["to"] = Way(a.Normal * (a.BarsOnNormalSide ? 1 : -1)), ["rule"] = Rules.Key(r.LayoutRule) };
        if (r.LayoutRule is RebarLayoutRule.FixedNumber or RebarLayoutRule.NumberWithSpacing) o["count"] = places;
        if (r.LayoutRule is RebarLayoutRule.NumberWithSpacing or RebarLayoutRule.MaximumSpacing) o["step_mm"] = r.MaxSpacing.Mm();
        if (r.LayoutRule == RebarLayoutRule.MinimumClearSpacing) o["clear_mm"] = r.MaxSpacing.Mm();
        if (r.LayoutRule != RebarLayoutRule.NumberWithSpacing) o["length_mm"] = a.ArrayLength.Mm();
        (o["first"], o["last"]) = (r.DoesBarExistAtPosition(0), r.DoesBarExistAtPosition(places - 1));
        o["without"] = new JsonArray(Enumerable.Range(1, Math.Max(0, places - 2)).Where(i => !r.DoesBarExistAtPosition(i)).Select(i => (JsonNode)new JsonObject { ["number"] = i + 1 }).ToArray());
        return o;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var r = (Rebar)e;
        double Of(BuiltInParameter p) => r.get_Parameter(p)?.AsDouble() ?? 0;
        values["bars"] = r.Quantity;
        if (r.LayoutRule != RebarLayoutRule.Single && r.NumberOfBarPositions > 1 && !r.HasVariableLengthBars
            && r.IsRebarShapeDriven()) values["real_step_mm"] = (r.GetShapeDrivenAccessor().ArrayLength / (r.NumberOfBarPositions - 1)).Mm();
        values[r.HasVariableLengthBars ? "longest_mm" : "length_mm"] = Of(r.HasVariableLengthBars ? BuiltInParameter.REBAR_MAX_LENGTH : BuiltInParameter.REBAR_ELEM_LENGTH).Mm();
        values["total_m"] = Math.Round(r.TotalLength.Mm() / 1000, 3);
        values["total_kg"] = Weight.PerMetre((RebarBarType)r.Document.GetElement(r.GetTypeId())) is { } kg ? Math.Round(kg * r.TotalLength.Mm() / 1000, 3) : null;
        if (r.IsRebarShapeDriven()) values["sizes"] = Sizes(r);
        values["number"] = r.get_Parameter(BuiltInParameter.REBAR_NUMBER)?.AsValueString();
        values["partition"] = r.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM)?.AsString();
        var cage = new Cage(r.Document.GetElement(r.GetHostId()), [r]);
        (values["cover"], values["clear"]) = (Cover(cage), Clear(work, r, cage.Rows[0].Rods));
    }

    static Element Host(Work work, Args a)
    {
        var host = work.Get<Element>(a, "host");
        if (RebarHostData.IsValidHost(host)) return host;
        throw new Refusal("bad_args", $"Reinforcement cannot be placed in '{work.Words(host)}': a concrete element is needed, and a wall or floor must also be structural (structural)", a.Where("host"));
    }

    public override bool Packs => true;
    public override bool Apart => true;
    public override Element Create(Work work, Args a) => CreateAll(work, [a])[0];

    /// <summary>A row on its way: what is asked of it, and the bar that is there so far.</summary>
    sealed record Begun(Rebar Bar, Drawn Axis, Args? Row, Bent[] Hooks);

    /// <summary>Revit works through the model after the bars, after their hooks, their layouts and what holds them: once for all rows each time.</summary>
    public override List<Element> CreateAll(Work work, List<Args> all)
    {
        var rows = all.Select(a => Begin(work, a)).ToList();
        Bend(work.Doc, rows.Select(r => (r.Bar, r.Hooks)).ToList());
        Lay(work.Doc, rows.Where(r => r.Row is not null).Select(r => (r.Bar, r.Row!)).ToList());
        Hold(work.Doc, rows.Select(r => (r.Bar, r.Axis, r.Row)).ToList());
        return rows.Select(r => (Element)r.Bar).ToList();
    }

    static Begun Begin(Work work, Args a)
    {
        var (doc, host, type, style) = (work.Doc, Host(work, a), work.Get<RebarBarType>(a, "type"), Uses.Of(a.Text("as")));
        var shape = a.Has("shape") ? work.Get<RebarShape>(a, "shape") : null;
        if (shape is not null && shape.RebarStyle != style) throw new Refusal("bad_args",
            $"Shape '{shape.Name}' is {(style == RebarStyle.Standard ? "for stirrups" : "not for stirrups")}, and the bar is set as {a.Text("as")}", a.Where("shape"));
        var drawn = a.Has("form") ? ByForm(doc, host, type, shape ?? throw new Refusal("bad_args", "It is not said whose shape this is: give shape", a.Where("form")), a.Group("form")!) : Asked(a);
        Fits(drawn, type, style, a);
        var row = a.Group("row");
        var hooks = new[] { a.Group("start_hook"), a.Group("end_hook") };
        var normal = Normal(drawn, row, hooks);
        var axis = drawn.Longer(hooks[0] is null ? 0 : type.BarModelDiameter / 2, hooks[1] is null ? 0 : type.BarModelDiameter / 2);
        var bent = hooks.Select((h, end) => HookOf(work, h, type, style, drawn, normal, end)).ToArray();
        var made = Make(doc, host, type, style, shape, axis, normal, bent, a);
        work.Stage.Put(made, host);
        for (int end = 0; end < 2; end++)
            if (a.Has(end == 0 ? "start_end" : "end_end")) made.SetEndTreatmentTypeId(end, work.Get<EndTreatmentType>(a, end == 0 ? "start_end" : "end_end").Id);
        Keep(made, a, WayOf(drawn));
        return new(made, axis, row, bent);
    }

    static void Keep(Rebar r, Args a, JsonNode? way)
    {
        // What a person meant by a bar is not known, and a change of something else does not make it so.
        var note = new JsonObject(new[] { "beyond", "less_cover_mm" }.Where(a.Has).Select(name => KeyValuePair.Create(name, a.Json[name]?.DeepClone())));
        if (a.Has("form")) note["form"] = true;
        if (way is not null) note["way"] = way;
        Note.Write(r, note);
    }

    static Drawn Asked(Args a)
    {
        var at = a.Where("points_mm");
        var p = a.Rows("points_mm").Select(c => new XYZ(c[0].Ft(), c[1].Ft(), c[2].Ft())).ToArray();
        for (int i = 1; i < p.Length; i++)
            if (p[i].DistanceTo(p[i - 1]).Mm() < 1) throw new Refusal("bad_args", $"Points {i} and {i + 1} coincide", at);
        if (a.Has("arc_mm"))
        {
            var middle = a.Point3("arc_mm");
            if (p.Length != 2) throw new Refusal("bad_args", "An arc has two points in points_mm: its ends", at);
            if (Across(middle - p[0], p[1] - p[0]).GetLength() < 0.5 || Off(middle, p[0], p[1]) < 1) throw new Refusal("bad_args", "The arc point lies on the straight line between its ends", a.Where("arc_mm"));
            return new(p, middle);
        }
        for (int i = 2; i < p.Length; i++)
        {
            if (Off(p[i - 1], p[i - 2], p[i]) <= Sheet.LengthTolerance && (p[i - 1] - p[i - 2]).DotProduct(p[i] - p[i - 1]) > 0) throw new Refusal("bad_args",
                $"The bar does not bend at point {i}: remove it", at);
            if ((p[i - 1] - p[i - 2]).AngleTo(p[i] - p[i - 1]) > Math.PI - 0.01) throw new Refusal("bad_args",
                $"At point {i} the bar turns straight back: such a reversal is a 180-degree hook", at);
        }
        var drawn = new Drawn(p, null);
        if (drawn.Normal is { } n && p.Select((q, i) => (Off: Math.Abs((q - p[0]).DotProduct(n)).Mm(), Number: i + 1)).MaxBy(q => q.Off) is { Off: > Sheet.LengthTolerance } worst)
            throw new Refusal("not_supported", $"Point {worst.Number} is {worst.Off:0.#} mm out of the plane of the others. Archi does not build bars bent in more than one plane", at);
        return drawn;
    }

    static double Off(XYZ p, XYZ a, XYZ b) => ((p - a) - (b - a).Normalize() * (p - a).DotProduct((b - a).Normalize())).GetLength().Mm();

    /// <summary>Every stretch has to be longer than the bends at its ends take. Revit only says that it cannot solve the shape.</summary>
    static void Fits(Drawn drawn, RebarBarType type, RebarStyle style, Args a)
    {
        double Radius(double mandrel) => (mandrel + type.BarModelDiameter) / 2;
        var (radius, hooked) = style == RebarStyle.StirrupTie ? (Radius(type.StirrupTieBendDiameter), Radius(type.StirrupTieBendDiameter))
            : (Radius(type.StandardBendDiameter), Radius(type.StandardHookBendDiameter));
        var at = a.Where(a.Has("form") ? "form" : "points_mm");
        if (drawn.Arc is not null)
        {
            var arc = (Arc)drawn.Curves[0];
            if (arc.Radius < radius - 1e-6) throw new Refusal("bad_args", $"Arc radius {arc.Radius.Mm():0.#} mm is less than the smallest for this bar: {radius.Mm():0.#} mm", at);
            // The bends of the hooks begin farther out than the axis ends, and no arc goes round more than once.
            var hooks = new[] { "start_hook", "end_hook" }.Count(a.Has) * type.BarModelDiameter / 2;
            if (hooks > 0 && 2 * Math.PI * arc.Radius - arc.Length < hooks + 0.5.Ft()) throw new Refusal("bad_args",
                $"The ring ends meet: there are {(2 * Math.PI * arc.Radius - arc.Length).Mm():0.#} mm between them, and the hook bends need more than {hooks.Mm():0.#} mm", at);
            return;
        }
        var p = drawn.Points;
        double Bend(int i) => i == 0 ? a.Has("start_hook") ? hooked : 0 : i == p.Length - 1 ? a.Has("end_hook") ? hooked : 0 : radius * Math.Tan((p[i] - p[i - 1]).AngleTo(p[i + 1] - p[i]) / 2);
        for (int i = 1; i < p.Length; i++)
            if (Bend(i - 1) + Bend(i) is var needed && p[i].DistanceTo(p[i - 1]) < needed + 0.1.Ft())
                throw new Refusal("bad_args", $"Segment {i} is shorter than the bends at its ends: {p[i].DistanceTo(p[i - 1]).Mm():0.#} mm, and more than {needed.Mm():0.#} mm is needed. The bend axis of this type is a radius of {radius.Mm():0.#} mm", at);
    }

    /// <summary>The way across the plane of the bar. A row goes along it, and the hooks of a straight bar lie across it.</summary>
    static XYZ Normal(Drawn drawn, Args? row, Args?[] hooks)
    {
        XYZ? To(Args? from) => from?.Has("to") == true ? Direction(from, "to") : null;
        var (own, to) = (drawn.Normal, To(row));
        if (to is not null)
        {
            var right = own is null ? Across(to, drawn.Along(1)) : own.DotProduct(to) > 0 ? own : -own;
            if (!Same(to, right)) throw new Refusal("bad_args", own is not null ? $"The set goes only across the plane the bar is bent in: {Way(right).ToJsonString()} or the opposite"
                : "The set goes across the bar" + (right.GetLength() > 0.5 ? $": the nearest direction is {Way(right).ToJsonString()}" : ""), row!.Where("to"));
            return right;
        }
        if (own is not null) return own;
        var along = drawn.Along(1);
        if (hooks.Select(To).OfType<XYZ>().FirstOrDefault() is { } hook && Across(hook, along) is var side && side.GetLength() > 0.5) return along.CrossProduct(side).Normalize();
        return Math.Abs(along.Z) > 0.999 ? Across(XYZ.BasisX, along) : along.CrossProduct(XYZ.BasisZ).Normalize();
    }

    /// <summary>As near as directions are compared when the bar is read back.</summary>
    static bool Same(XYZ told, XYZ right) => right.GetLength() > 0.5 && told.AngleTo(right) < 0.001;

    static XYZ Direction(Args a, string field)
    {
        var p = a.Numbers(field);
        var way = new XYZ(p[0], p[1], p[2]);
        return way.GetLength() > 1e-6 ? way.Normalize() : throw new Refusal("bad_args", "The direction is all zeros", a.Where(field));
    }

    /// <param name="To">Where the hook goes.</param>
    /// <param name="Side">The same for Revit: on which side of the bar, and how far it is turned round the bar from there.</param>
    readonly record struct Bent(RebarHookType? Type, XYZ To, RebarHookOrientation Side, double Turn);

    static Bent HookOf(Work work, Args? hook, RebarBarType type, RebarStyle style, Drawn drawn, XYZ normal, int end)
    {
        if (hook is null) return new(null, XYZ.Zero, RebarHookOrientation.Left, 0);
        var kind = work.Get<RebarHookType>(hook, "type");
        if (kind.Style != style) throw new Refusal("bad_args", $"Hook '{kind.Name}' is {(style == RebarStyle.Standard ? "for stirrups, and the bar is a main bar" : "for main bars, and this is a stirrup")}",
            hook.Where("type"));
        if (!type.GetHookPermission(kind.Id)) throw new Refusal("bad_args", $"Hook '{kind.Name}' is not allowed for '{type.Name}': this is set by rebar_type, field hooks", hook.Where("type"));
        var way = drawn.Along(end);
        XYZ to;
        if (hook.Has("to"))
        {
            to = Across(Direction(hook, "to"), way);
            if (!Same(Direction(hook, "to"), to)) throw new Refusal("bad_args", "A hook is bent across the end of the bar, but a slanted or along-the-bar direction is given"
                + (to.GetLength() > 0.5 ? $". The nearest direction is {Way(to).ToJsonString()}" : ""), hook.Where("to"));
        }
        else to = drawn.Inside(end) ?? throw new Refusal("bad_args", "For a straight bar it cannot be told which way the hook is bent: give to", hook.At);
        // Left is the left of the way along the bar at both of its ends, whatever the help of Revit says about standing at the end.
        var left = normal.CrossProduct(way);
        var turn = Math.Atan2(to.DotProduct(normal), to.DotProduct(left));
        var side = Math.Abs(turn) <= Math.PI / 2 + 1e-9 ? RebarHookOrientation.Left : RebarHookOrientation.Right;
        if (side == RebarHookOrientation.Right) turn -= Math.PI * Math.Sign(turn);
        return new(kind, to, side, Math.Abs(turn) < 1e-4 ? 0 : turn);
    }

    /// <summary>
    /// A shape that is already there brings its own hooks, not the asked ones. It may also be laid the other side up, and then left and
    /// right change places. Revit does not tell that, so it is seen by where the hook has gone.
    /// </summary>
    static void Bend(Document doc, List<(Rebar Bar, Bent[] Hooks)> all)
    {
        var ends = all.SelectMany(r => Enumerable.Range(0, 2).Where(end => r.Hooks[end].Type is not null).Select(end => (r.Bar, End: end, Hook: r.Hooks[end]))).ToList();
        for (int attempt = 0; attempt < 4 && ends.Count > 0; attempt++)
        {
            foreach (var (made, end, hook) in ends)
            {
                var side = attempt % 2 == 0 ? hook.Side : hook.Side == RebarHookOrientation.Left ? RebarHookOrientation.Right : RebarHookOrientation.Left;
                var turn = attempt < 2 ? hook.Turn : -hook.Turn;
                if (made.GetHookOrientation(end) != side) made.SetHookOrientation(end, side);
                if (Math.Abs(made.GetHookRotationAngle(end) - turn) > 1e-6) made.SetHookRotationAngle(turn, end);
            }
            doc.Regenerate();
            ends.RemoveAll(e => DrawnOf(e.Bar) is null
                || HookWay(e.Bar.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0), Asks(e.Bar)!, e.End) is not { } goes || goes.AngleTo(e.Hook.To) < 0.001);
        }
    }

    static Rebar Make(Document doc, Element host, RebarBarType type, RebarStyle style, RebarShape? shape, Drawn drawn, XYZ normal, Bent[] hooks, Args a)
    {
        var (start, end, none) = (hooks[0], hooks[1], ElementId.InvalidElementId);
        try
        {
            return (shape is null
                ? Rebar.CreateFromCurves(doc, style, type, start.Type, end.Type, host, normal, drawn.Curves, start.Side, end.Side, start.Turn, end.Turn, none, none, true, true)
                : Rebar.CreateFromCurvesAndShape(doc, shape, type, start.Type, end.Type, host, normal, drawn.Curves, start.Side, end.Side, start.Turn, end.Turn, none, none))
                ?? throw new Refusal("revit_refused", "Revit could not make such a bar and does not say why", a.At);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) when (shape is not null)
        {
            throw new Refusal("bad_args", $"The bar does not fit shape '{shape.Name}': the shape has other segments, bends or hooks", a.Where("shape"));
        }
    }

    /// <summary>
    /// The corners of a library shape with the asked sizes. Revit alone knows what each size of a shape is measured between, so it
    /// makes such a bar anywhere in the host, the bar is read and taken away.
    /// </summary>
    static Drawn ByForm(Document doc, Element host, RebarBarType type, RebarShape shape, Args form)
    {
        var box = host.get_BoundingBox(null);
        var made = Rebar.CreateFromRebarShape(doc, shape, type, host, (box.Min + box.Max) / 2, XYZ.BasisX, XYZ.BasisY)
            ?? throw new Refusal("revit_refused", $"Revit does not make a bar from shape '{shape.Name}'", form.At);
        doc.Regenerate();
        foreach (var size in form.List("sizes"))
        {
            var name = size.Text("size");
            var parameter = shape.GetRebarShapeDefinition().GetParameters().Where(p => doc.GetElement(p)?.Name == name).Select(p =>
                made.Parameters.Cast<Parameter>().FirstOrDefault(x => x.Id == p)).FirstOrDefault(p => p is not null)
                ?? throw new Refusal("not_found", $"Shape '{shape.Name}' has no dimension '{name}'. There are: {string.Join(", ", Sizes(made).Select(s => s!["size"]))}", size.Where("size"));
            if (!parameter.Take(size.Number("length_mm").Ft())) throw new Refusal("bad_args", $"Dimension '{name}' of shape '{shape.Name}' follows from the others", size.Where("size"));
        }
        doc.Regenerate();
        if (Odd(made) is { } odd) throw new Refusal("not_supported", $"Shape '{shape.Name}': {odd}", form.At);
        var (got, from) = (Asks(made)!, form.Point3("from_mm"));
        doc.Delete(made.Id);
        var (along, there) = (Direction(form, "along"), got.Along(0));
        var side = got.Inside(0);
        XYZ across;
        if (side is null) across = Across(Math.Abs(along.Z) > 0.999 ? XYZ.BasisX : XYZ.BasisZ, along);
        else if (!form.Has("bend_to")) throw new Refusal("bad_args", "A shape with bends: give bend_to, the direction of the first one", form.Where("bend_to"));
        else if ((across = Across(Direction(form, "bend_to"), along)).GetLength() < 0.5) throw new Refusal("bad_args", "The first bend cannot go along the bar", form.Where("bend_to"));
        side ??= Across(Math.Abs(there.Z) > 0.999 ? XYZ.BasisX : XYZ.BasisZ, there);
        XYZ Moved(XYZ p) => from + along * (p - got.Points[0]).DotProduct(there) + across * (p - got.Points[0]).DotProduct(side);
        return new(got.Points.Select(Moved).ToArray(), got.Arc is null ? null : Moved(got.Arc));
    }

    static void Lay(Document doc, List<(Rebar Bar, Args Row)> all)
    {
        foreach (var (bar, row) in all) Lay(bar, row);
        // Until then Revit still counts the bars of the old layout.
        if (all.Count > 0) doc.Regenerate();
        foreach (var (bar, row) in all) Thin(bar, row);
    }

    static void Lay(Rebar r, Args row)
    {
        var (a, rule) = (r.GetShapeDrivenAccessor(), row.Text("rule"));
        foreach (var name in new[] { "count", "step_mm", "clear_mm", "length_mm" })
            if (rule.Split('_').Contains(name.Split('_')[0]) != row.Has(name))
                throw new Refusal("bad_args", row.Has(name) ? $"With rule {rule} the field {name} is not set: it follows from the others" : $"With rule {rule}, {name} is needed too", row.Where(name));
        bool side = a.Normal.DotProduct(Direction(row, "to")) > 0, first = row.Flag("first", true), last = row.Flag("last", true);
        double Feet(string name) => row.Number(name).Ft();
        switch (Rules.Of(rule))
        {
            case RebarLayoutRule.FixedNumber: a.SetLayoutAsFixedNumber(row.Whole("count", 2), Feet("length_mm"), side, first, last); break;
            case RebarLayoutRule.NumberWithSpacing: a.SetLayoutAsNumberWithSpacing(row.Whole("count", 2), Feet("step_mm"), side, first, last); break;
            case RebarLayoutRule.MaximumSpacing: a.SetLayoutAsMaximumSpacing(Feet("step_mm"), Feet("length_mm"), side, first, last); break;
            default: a.SetLayoutAsMinimumClearSpacing(Feet("clear_mm"), Feet("length_mm"), side, first, last); break;
        }
    }

    /// <summary>Takes out of a row the bars that it is asked to be without.</summary>
    static void Thin(Rebar r, Args row)
    {
        bool first = row.Flag("first", true), last = row.Flag("last", true);
        var places = r.NumberOfBarPositions;
        var without = row.List("without").Select(w => (Number: (int)w.Number("number"), w.At)).ToList();
        if (without.FirstOrDefault(w => w.Number <= 1 || w.Number >= places) is { At: not null } odd) throw new Refusal("bad_args",
            $"There is no position {odd.Number} inside the set: positions: {places}, and the end ones are removed with first and last", odd.At);
        // Taking out one bar brings back the first and the last, so all of them are gone through.
        for (int i = 0; i < places; i++)
            if ((i == 0 ? first : i == places - 1 ? last : without.All(w => w.Number != i + 1)) != r.DoesBarExistAtPosition(i)) r.SetBarIncluded(!r.DoesBarExistAtPosition(i), i);
    }

    /// <summary>
    /// Left to itself, Revit pulls an end that is nearer to the cover than half of the bar right onto it, and a bar into the corner of a
    /// tie, also of one that is made later. So every side of the bar is told what to hold on to: the cover it lies at, or its distance
    /// from a face of the host. It stays where it was asked and goes along with the host.
    /// </summary>
    static void Hold(Document doc, List<(Rebar Bar, Drawn Asked, Args? Row)> all)
    {
        doc.Regenerate();
        foreach (var (bar, asked, row) in all) Hold(bar, asked, row);
        doc.Regenerate();
        // Not every face holds: told to keep its distance from the top of a ramp, a bar goes to the other side of the cover. What came out aside is held by the next face.
        for (int other = 1; other < 4 && all.Where(r => Astray(r.Bar, r.Asked)).ToList() is { Count: > 0 } off; other++)
        {
            foreach (var (bar, asked, row) in off) Hold(bar, asked, row, other);
            doc.Regenerate();
        }
    }

    /// <summary>A bar whose ends are not where they were asked.</summary>
    static bool Astray(Rebar r, Drawn asked)
    {
        if (DrawnOf(r) is not { } now || now.Points.Length != asked.Points.Length) return false;
        double Far(Drawn it) => Math.Max(it.Points[0].DistanceTo(now.Points[0]), it.Points[^1].DistanceTo(now.Points[^1]));
        return Math.Min(Far(asked), Far(asked.Back)).Mm() > 0.1;
    }

    /// <param name="other">Which face holds a side that is not in its place, by their distance: the nearest one did not.</param>
    static void Hold(Rebar r, Drawn asked, Args? row, int other = 0)
    {
        if (DrawnOf(r) is not { } now || now.Points.Length != asked.Points.Length) return;
        double Apart(Drawn it) => it.Points[0].DistanceTo(now.Points[0]) + it.Points[^1].DistanceTo(now.Points[^1]);
        if (Apart(asked.Back) < Apart(asked) - 1e-6) asked = asked.Back;
        var manager = r.GetRebarConstraintsManager();
        foreach (var handle in manager.GetAllHandles())
        {
            if (handle.GetHandleSurface() is not Plane plane) continue;
            var last = handle.GetHandleType() == RebarHandleType.OutOfPlaneExtent;
            // Without a length the row ends where its steps do.
            if (last && row?.Has("length_mm") != true) continue;
            XYZ Off(int corner) => asked.Points[corner] - now.Points[corner];
            var off = handle.GetHandleType() switch
            {
                RebarHandleType.EndOfBar => Off(asked.Points.Length - 1),
                RebarHandleType.Edge => Off(handle.GetEdgeNumber()),
                // The last bar keeps its distance from the first one, and that one moves too.
                RebarHandleType.OutOfPlaneExtent => Off(0) + Direction(row!, "to") * (row!.Number("length_mm").Ft() - r.GetShapeDrivenAccessor().ArrayLength),
                _ => Off(0),
            };
            var move = plane.Normal * off.DotProduct(plane.Normal);
            if (other > 0 && move.GetLength() < 1e-5) continue;
            var ways = manager.GetConstraintCandidatesForHandle(handle, r.GetHostId());
            // Revit says that an end is held by the cover also when it is some millimetres off, and then a side of the bar goes there: the distance tells.
            if (move.GetLength() < 1e-5 && ways.FirstOrDefault(c => c.IsToCover() && Math.Abs(c.GetDistanceToTargetCover()) < 1e-5) is { } here)
            {
                manager.SetPreferredConstraint(here);
                continue;
            }
            // A round face cannot hold it at a distance: the wall of a round hole may be the nearest, and an end left to itself there is pulled onto its cover.
            var (by, face, place) = ways.Where(c => c.IsFixedDistanceToHostFace()).OrderBy(c => Math.Abs(c.GetDistanceToTargetHostFace())).Select(c =>
            {
                var at = Transform.Identity;
                return (Way: c, Face: c.GetTargetHostFaceAndTransform(0, at) as PlanarFace, At: at);
            }).Where(c => c.Face is { } flat && (other == 0 || Math.Abs(c.At.OfVector(flat.FaceNormal).DotProduct(plane.Normal)) > 0.2)).Skip(other).FirstOrDefault();
            // Nothing flat in the host goes along with this side of the bar. Whether it is where it was asked is compared afterwards.
            if (by is null || face is null) continue;
            by.SetDistanceToTargetHostFace(by.GetDistanceToTargetHostFace() + move.DotProduct(place.OfVector(face.FaceNormal)));
            manager.SetPreferredConstraint(by);
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var r = (Rebar)e;
        if (a.AnyNew("host", "type", "as", "points_mm", "arc_mm", "shape", "form", "start_hook", "end_hook", "start_end", "end_end")) return false;
        if (a.New("row"))
        {
            var row = a.Group("row");
            // A straight bar may have its plane any way round it, a bent one only one.
            if (row is not null && Math.Abs(r.GetShapeDrivenAccessor().Normal.DotProduct(Direction(row, "to"))) < 0.99999) return false;
            if (row is null) r.GetShapeDrivenAccessor().SetLayoutAsSingle(); else Lay(r.Document, [(r, row)]);
            Hold(r.Document, [(r, DrawnOf(r)!, row)]);
        }
        Keep(r, a, Note.Read(r)?["way"]?.DeepClone());
        return true;
    }

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.REBAR_SHAPE, BuiltInParameter.REBAR_ELEM_HOOK_START_TYPE, BuiltInParameter.REBAR_ELEM_HOOK_END_TYPE, BuiltInParameter.REBAR_ELEM_ENDTREATMENT_START,
            BuiltInParameter.REBAR_ELEM_ENDTREATMENT_END,
        BuiltInParameter.REBAR_HOOK_ROTATION_AT_START_SCHEDULES_TAGS_FILTERS, BuiltInParameter.REBAR_HOOK_ROTATION_AT_END_SCHEDULES_TAGS_FILTERS, BuiltInParameter.REBAR_ELEM_LAYOUT_RULE,
            BuiltInParameter.REBAR_ELEM_BAR_SPACING,
        BuiltInParameter.REBAR_ELEM_QUANTITY_OF_BARS, BuiltInParameter.REBAR_QUANITY_BY_DISTRIB, BuiltInParameter.REBAR_DISTRIBUTION_TYPE, BuiltInParameter.REBAR_MIN_LENGTH,
            BuiltInParameter.REBAR_MAX_LENGTH,
        // Follows from the permanent id. A job makes dozens of rows anew, and to tell of each that it has another one helps nobody.
        BuiltInParameter.IFC_GUID,
    ];
    public override BuiltInParameter[] Carries => [BuiltInParameter.NUMBER_PARTITION_PARAM, BuiltInParameter.REBAR_ELEM_SCHEDULE_MARK];
    public override string? Loses(Element e) => new[] { 0, 1 }.Any(end => ((Rebar)e).GetRebarSplice(end) is not null) ? "lap splice with the neighboring bar" : null;
    public override Action<Element>? Keeps(Element e) => RebarOnView.Kept((Rebar)e);

    /// <summary>Lengths of the sides of the old bar would bend the new one back into it, and its bends are those of its type until somebody sets others.</summary>
    public override bool Owned(Element e, Parameter p)
    {
        if (p.Id.Value != (long)BuiltInParameter.REBAR_INSTANCE_BEND_DIAMETER) return !Shaped((Rebar)e).Contains(p.Id);
        var type = (RebarBarType)e.Document.GetElement(e.GetTypeId());
        return new[] { type.StandardBendDiameter, type.StirrupTieBendDiameter }.All(d => Math.Abs(d - p.AsDouble()) > 1e-6);
    }
    static IEnumerable<ElementId> Shaped(Rebar r) => r.GetAllRebarShapeIds().Select(r.Document.GetElement).OfType<RebarShape>().SelectMany(s => s.GetRebarShapeDefinition().GetParameters());

    static JsonNode? Told(double feet) => feet > 1e6 ? null : Math.Round(feet.Mm(), 1);

    static JsonObject Cover(Cage cage)
    {
        var rods = cage.Rows[0].Rods;
        var covers = rods.Select(r => cage.Concrete.Of(r, Cage.IsBeyond(cage.Rows[0].Of))).ToList();
        return new() { ["side_mm"] = Told(covers.Min(c => c.Over)), ["end_mm"] = Told(covers.Min(c => c.End)),
            ["out_mm"] = rods.Max(cage.Concrete.Out).Mm() is var o && o > Sheet.LengthTolerance ? Math.Round(o, 1) : 0 };
    }

    /// <summary>The clear distance between neighbours in the row, and to the nearest bar of another row in the same place.</summary>
    static JsonObject Clear(Work work, Rebar row, List<Rod> rods)
    {
        const double near = 0.5;
        var inside = rods.Zip(rods.Skip(1)).Select(p => p.First.Clear(p.Second)).DefaultIfEmpty(double.MaxValue).Min();
        (double Clear, Element? Of) nearest = (double.MaxValue, null);
        var box = row.get_BoundingBox(null);
        using var outline = new Outline(box.Min - new XYZ(near, near, near), box.Max + new XYZ(near, near, near));
        foreach (var other in new FilteredElementCollector(row.Document).WherePasses(new LogicalOrFilter([new ElementClassFilter(typeof(Rebar)), new ElementClassFilter(typeof(RebarInSystem)),
            new ElementClassFilter(typeof(FabricSheet))]))
            .WherePasses(new BoundingBoxIntersectsFilter(outline)).Where(o => o.Id != row.Id && work.Stage.Has(o)))
            foreach (var theirs in Cage.Read(other, work.Rows).Rods)
                // Bars of a net touch at every crossing: once one pair is found, only what comes closer than that by a hair is worth measuring.
                foreach (var mine in rods.Where(m => m.Near(theirs, Math.Min(near, nearest.Clear - 1e-4))))
                    if (mine.Clear(theirs) is var clear && clear < nearest.Clear) nearest = (clear, other);
        return new() { ["in_row_mm"] = Told(inside), ["to_others_mm"] = nearest.Of is null ? null : Told(nearest.Clear), ["nearest"] = nearest.Of is null ? null : work.NameOf(nearest.Of) };
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var r = (Rebar)e;
        var cage = new Cage(r.Document.GetElement(r.GetHostId()), [r], work.Rows, work.Concretes);
        if (cage.Bare().Concat(cage.Tight()).FirstOrDefault() is { } fault)
            throw new Refusal("mismatch", Cage.Words(work, fault), a.At, fault.Away is { } away ? Elsewhere.Mend(work, [away]) : null);
        s.Add("cover", null, Cover(cage), true);
        s.Add("clear", null, Clear(work, r, cage.Rows[0].Rods), true);
        s.Add("bars", null, r.Quantity, true);
    }

    /// <summary>
    /// Bars go along with their host: turned or moved by a person, it takes them with it, and nobody has touched them. So the mark
    /// keeps their points in the axes of the host too.
    /// </summary>
    public override JsonObject Stored(Work work, Element e, JsonObject values)
    {
        if (Frame(HostOf(e)) is not { } frame || values["points_mm"] is not JsonArray points) return values;
        var kept = values.DeepClone().AsObject();
        kept["within"] = new JsonArray(points.Select(p => (JsonNode)Place(frame.Inverse.OfPoint(At(p!)))).ToArray());
        return kept;
    }

    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        if (values["within"] is not JsonArray within) return values;
        var today = values.DeepClone().AsObject();
        today.Remove("within");
        if (Frame(HostOf(e)) is not { } frame || Odd((Rebar)e) is not null || Asks((Rebar)e) is not { } now || now.Points.Length != within.Count) return today;
        if (!now.Points.Zip(within).All(p => p.First.DistanceTo(frame.OfPoint(At(p.Second!))).Mm() <= Sheet.LengthTolerance)) return today;
        // They lie in the host as they did, so all that tells of the place is told by where they are now.
        var read = Read(work, e);
        foreach (var name in new[] { "points_mm", "arc_mm", "form" }) today[name] = read[name]?.DeepClone();
        foreach (var name in new[] { "start_hook", "end_hook", "row" })
            if (today[name] is JsonObject group && read[name] is JsonObject got) group["to"] = got["to"]?.DeepClone();
        return today;
    }

    static Element? HostOf(Element bar) => bar.Document.GetElement(((Rebar)bar).GetHostId());
    static XYZ At(JsonNode p) => new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft());

    /// <summary>The axes of the host: its own for a column or a beam, those of its line for a wall. A slab has none but the corner of its box.</summary>
    public static Transform? Frame(Element? host) => host switch
    {
        FamilyInstance f => f.GetTransform(),
        Wall { Location: LocationCurve { Curve: Line line } } => new Transform(Transform.Identity) { Origin = line.GetEndPoint(0), BasisX = line.Direction,
            BasisY = XYZ.BasisZ.CrossProduct(line.Direction), BasisZ = XYZ.BasisZ },
        { } other when other.get_BoundingBox(null) is { } box => Transform.CreateTranslation(box.Min),
        _ => null,
    };
}
