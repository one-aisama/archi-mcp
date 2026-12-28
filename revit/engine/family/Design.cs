using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>One of the three planes things are drawn in: the axes of the family that go along it, and the one that goes out of it.</summary>
sealed record Facing(string Name, int U, int V, int N)
{
    public static readonly Facing Plan = new("plan", 0, 1, 2), Front = new("front", 0, 2, 1), Side = new("side", 1, 2, 0);
    public static readonly Facing[] All = [Plan, Front, Side];
    public static readonly XYZ[] Axes = [XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ];
    public static Facing Of(string name) => All.First(f => f.Name == name);
    /// <summary>The plane this axis goes out of.</summary>
    public static Facing Across(int axis) => All.First(f => f.N == axis);
    /// <summary>A place told in millimetres along these axes.</summary>
    public XYZ At(double u, double v, double n) => Axes[U] * u.Ft() + Axes[V] * v.Ft() + Axes[N] * n.Ft();
    public Plane PlaneAt(double n) => Plane.CreateByNormalAndOrigin(Axes[N], Axes[N] * n.Ft());
}

/// <summary>A corner of an outline or of a path. The side from it to the next one is an arc when it has a bulge.</summary>
sealed record Corner(Expression U, Expression V, Expression? Bulge = null)
{
    public IEnumerable<Expression> Sizes => new[] { U, V, Bulge }.OfType<Expression>();
}

/// <summary>What holds an arc besides its ends: its centre, when that goes as plainly as the corners do, or its radius.</summary>
sealed record Bend((Expression U, Expression V)? Centre, Expression? Radius)
{
    /// <summary>The centre is held by planes, but not where these would stand all but on those of the ends: there the radius does it.</summary>
    /// <param name="left">1 when the bulge is counted to the left of the way, -1 when to the right.</param>
    /// <param name="sizes">Values it has to stand for.</param>
    public static Bend Of(Corner from, Corner to, int left, List<Dictionary<string, double>> sizes)
    {
        var (du, dv, bulge) = ((to.U - from.U).Tidy(), (to.V - from.V).Tidy(), from.Bulge!);
        double Part(IReadOnlyDictionary<string, double> v) => left * bulge.At(v) / Math.Sqrt(Math.Pow(du.At(v), 2) + Math.Pow(dv.At(v), 2));
        double part = Part(sizes[0]);
        // The same share of the distance between the ends at any size: then the centre is a sum of the same parameters.
        var others = sizes.Concat(new[] { du, dv, bulge }.SelectMany(e => e.Names()).Distinct().Select(n => new Dictionary<string, double>(sizes[0]) { [n] = sizes[0][n] * 1.07 + 1 }));
        if (others.All(v => Math.Abs(Part(v) - part) < 1e-6))
        {
            double aside = (0.25 - part * part) / (2 * part);
            var (u, v) = ((0.5 * (from.U + to.U) + aside * dv).Tidy(), (0.5 * (from.V + to.V) - aside * du).Tidy());
            bool Beside(Expression a, Expression b) => a.Key != b.Key && Math.Abs(a.At(sizes[0]) - b.At(sizes[0])) < 1;
            if (!new[] { from, to }.Any(c => Beside(c.U, u) || Beside(c.V, v))) return new((u, v), null);
        }
        Expression Square(Expression e) => new Expression.Power(e, new Expression.Number(2));
        var chord = dv.Key == "0" ? Square(du) : du.Key == "0" ? Square(dv) : Square(du) + Square(dv);
        return new(null, new Expression.Product(0.25 * chord + Square(bulge), 2 * Math.Sign(bulge.At(sizes[0])) * bulge, true));
    }
}

/// <summary>A closed line: corners, or a circle, which has its centre for the only corner.</summary>
sealed record Drawing(Corner[] Corners, Expression? Diameter, string At)
{
    public IEnumerable<Expression> Sizes => Corners.SelectMany(c => c.Sizes).Concat(new[] { Diameter }.OfType<Expression>());
    public Drawing Moved(Func<Corner, (Expression U, Expression V)> to) => this with { Corners = Corners.Select(c => to(c) is var (u, v) ? c with { U = u, V = v } : c).ToArray() };
}

/// <summary>What a parameter of a family is. A value or a formula may be missing when the family has the parameter already.</summary>
/// <param name="Raw">A formula that requests have no words for: its value is as Revit counts it.</param>
sealed record FamilyParam(string Name, ForgeTypeId Data, bool PerInstance, JsonNode? Value, Expression? Formula, string? Shared, string? Section, string At, string? Raw = null)
{
    /// <summary>It is given values, and not counted.</summary>
    public bool IsFree => Formula is null && Raw is null;
    static readonly ForgeTypeId[] Words = [SpecTypeId.String.Text, SpecTypeId.String.MultilineText, SpecTypeId.String.Url];

    public Quantity Quantity => QuantityOf(Data);
    public static Quantity QuantityOf(ForgeTypeId data) => Measure.LabelOf(data) switch { "mm" => Quantity.Mm, "m2" => new(2), "m3" => new(3), "deg" => Quantity.Degrees, _ => Quantity.None };
    /// <summary>Archi has made it for a place that no other parameter says.</summary>
    public bool IsHelper => Name.StartsWith(Helper, StringComparison.Ordinal) && Formula is not null;
    public const string Helper = "helper ";
    /// <summary>It may stand in an expression.</summary>
    public bool Counts => IsYesNo || Data == SpecTypeId.Int.Integer || UnitUtils.IsMeasurableSpec(Data);
    public bool IsYesNo => Data == SpecTypeId.Boolean.YesNo;
    public bool IsMaterial => Data == SpecTypeId.Reference.Material;
    public bool IsText => Words.Contains(Data);
    /// <summary>It says which of the families inside is shown.</summary>
    public bool IsChoice => Category.IsBuiltInCategory(Data);

    /// <summary>The value as expressions count it.</summary>
    public static double Count(JsonNode value) => value.GetValueKind() switch { JsonValueKind.True => 1, JsonValueKind.False => 0, _ => value.AsValue().TryGetValue<int>(out var whole) ? whole : value.GetValue<double>() };

    /// <summary>Refuses a value of another sort.</summary>
    public JsonNode Fit(JsonNode? value, string at)
    {
        var kind = value?.GetValueKind();
        var (ok, needs) = IsYesNo ? (kind is JsonValueKind.True or JsonValueKind.False, "true or false")
            : IsMaterial ? (kind == JsonValueKind.String, "material name")
            : IsText ? (kind == JsonValueKind.String, "text")
            : Data == SpecTypeId.Int.Integer ? (kind == JsonValueKind.Number && Count(value!) % 1 == 0, "an integer")
            : UnitUtils.IsMeasurableSpec(Data) ? (kind == JsonValueKind.Number, Quantity == Quantity.Mm ? "a number in mm" : Quantity == Quantity.Degrees ? "a number in degrees" : $"a number{(Measure.LabelOf(Data) is { Length: > 0 } unit ? ", " + unit : "")}")
            : (false, "a formula: a value of this data type cannot be set here");
        return ok ? value! : throw new Refusal("bad_args", $"Parameter '{Name}': needs {needs}, not {value?.Text() ?? "null"}", at);
    }
}

/// <summary>A row that a body is repeated in.</summary>
sealed record Rank(int Axis, Expression Count, Expression Step, string At);

/// <summary>A solid or a cut. Whatever its shape, everything about it is told in the plane it is drawn in.</summary>
/// <param name="From">For what is pulled or turned: where the plane of its section stands; for a sweep, the plane of its path.</param>
/// <param name="Axis">For a body of revolution: the place of the axis across it, and whether it goes along the second axis of the plane.</param>
/// <param name="Between">For a family set by points: the numbers of those it goes between.</param>
/// <param name="Asked">As the request has it.</param>
sealed record Body(string Name, string Shape, bool Cut, Facing On, Drawing Section, Drawing[] Holes, Drawing? End, Expression From, Expression To, Corner[] Path, bool Closed,
    (Expression At, bool Upright)? Axis, (double From, double To) Turn, int[] Between, Looks Looks, Rank[] Repeat, JsonObject Asked, string At)
{
    /// <summary>Everything that its shape and place are counted from.</summary>
    public IEnumerable<Expression> Sizes => Holes.Prepend(Section).Append(End).OfType<Drawing>().SelectMany(d => d.Sizes).Concat(Path.SelectMany(c => c.Sizes)).Concat(new[] { From, To, Axis?.At }.OfType<Expression>()).Concat(Repeat.SelectMany(r => new[] { r.Count, r.Step }));
    /// <summary>The parameters it goes by, those of its looks too.</summary>
    public IEnumerable<string> Names => Sizes.Append(Looks.Visible).OfType<Expression>().SelectMany(e => e.Names()).Concat(Looks.Material is { } m ? [m] : []);
}

/// <summary>What it is made of and where it is seen.</summary>
sealed record Looks(string? Material, Expression? Visible, string[] Detail, string[] Views, string? Subcategory)
{
    /// <summary>It is seen in space when everything is drawn in detail.</summary>
    public bool Shows(IReadOnlyDictionary<string, double> values) => (Visible is null || Visible.At(values) != 0) && (Detail.Length == 0 || Detail.Contains("fine"));
}

/// <summary>Lines that only show on a drawing, such as the swing of a door.</summary>
sealed record FamilyLine(Facing On, Corner[] Corners, bool Closed, Drawing? Circle, bool Model, Looks Looks, string At);

/// <summary>Where a pipe, a duct or a wire comes to the family: the middle of the flat face of a body that looks this way.</summary>
sealed record FamilyPort(string For, string Body, int Axis, int Way, Expression? Diameter, (Expression Width, Expression Height)? Size, Enum? System, string? Flow, string? Description, string At)
{
    public Refusal NoFace() => new("bad_args", $"Body '{Body}' has no planar face that looks that way", At + ".looks");
}

/// <summary>A family as a request tells it. Every place and size in it is a number or an expression with its parameters.</summary>
sealed class FamilyDesign
{
    static Field Place(string name, string title) => new(name, Kind.Text, title) { OrNumber = true, Optional = true };
    static Field Pair(string name, string title) => new(name, Kind.Texts, title) { OrNumber = true, Optional = true };
    static Field Outline(string name, string title) => new(name, Kind.Contour, title) { OrNumber = true, Arcs = true, Optional = true };
    static Field Circle(string name, string title) => new(name, Kind.Group, title) { Optional = true, Item = [Pair("at", "Center in the same plane. If not named: [0, 0]"), Place("diameter", "Diameter") with { Optional = false }] };
    static readonly Field[] Seen =
    [
        new("visible", Kind.Text, "When it is visible: a yes/no parameter or a condition, for example 'Shelves > 2'. If not named: always") { Optional = true },
        new("detail", Kind.Texts, "At which detail level it is visible: coarse, medium, fine. If not named: at any") { Optional = true },
        new("views", Kind.Texts, "In which views it is visible besides 3D: plan — from above, cut — in a plan when the cut plane cuts it, front, side. If not named: in all") { Optional = true },
        new("subcategory", Kind.Text, "Subcategory by which it is controlled in views, for example 'Glass'") { Optional = true },
    ];
    static readonly Field On = new("on", Kind.Choice, "In which plane it is drawn: plan — [x, y], front — [x, z], side — [y, z]. Usually plan") { Options = Facing.All.Select(f => f.Name).ToArray(), Optional = true };
    const string Bulge = "the third number of a corner is how far the middle of the side from it to the next one bulges outward as an arc";

    /// <summary>The fields of a body that do not touch its shape.</summary>
    public static readonly string[] Seeing = ["name", "material", .. Seen.Select(f => f.Name)];

    public static readonly Field[] Fields =
    [
        new("params", Kind.List, "Family parameters. The names are used further in expressions")
        {
            Optional = true, Key = "name",
            Item =
            [
                new("name", Kind.Text, "Name. If the template already has one with this name, that one is set"),
                new("data", Kind.Text, $"What it stores: {Terms.CommonData}, or as Revit calls it. Usually length") { Optional = true },
                new("value", Kind.Any, "Value: mm, degrees, number, true/false, text, material name. Only text and material may be without it") { Optional = true },
                new("formula", Kind.Text, "Instead of a value: an expression with other parameters, for example '(Width - 2*Frame) / 3' or 'if(Width > 1200, 2, 1)'") { Optional = true },
                new("per_instance", Kind.Bool, "Each instance has its own value. Usually one per type") { Optional = true },
                new("shared", Kind.Text, "Shared parameter: its GUID or a shared parameter file") { Optional = true },
                new("section", Kind.Text, "Group of the properties palette, as in Revit: 'Dimensions', 'Identity Data'") { Optional = true },
            ],
        },
        Field.Mm("wall_mm", "Thickness of the wall in which the family is drawn and tried. In the template it is 200 or 150: name your own when the sizes from the faces do not fit into such a wall", 10, 5000) with { Optional = true },
        new("points", Kind.List, "For placing adaptive: the points by which the family is placed, in the initial position. Bodies run between them: bar rods and plate slabs")
        {
            Optional = true, Item = [Field.Numbers("at", 3, "[x, y, z], mm")],
        },
        new("planes", Kind.List, "Named reference planes: things are aligned to them in the project, their names can be written in expressions. Archi adds the other planes itself")
        {
            Optional = true, Key = "name",
            Item = [new("name", Kind.Text, "Name"), Place("x", "Across the x axis at this place"), Place("y", "Across the y axis"), Place("z", "At this height")],
        },
        new("bodies", Kind.List, "Bodies and voids. Any place and size is a number in mm or an expression with parameters: 'Width/2 - 50'. Zero is the insertion point, x to the right, y into depth, z up")
        {
            Optional = true, Key = "name",
            Item =
            [
                new("name", Kind.Text, "Body name"),
                new("shape", Kind.Choice, "box — a block by x, y, z; extrusion — extrusion of outline or circle from from to to; blend — transition from outline to end_outline; revolution — rotation of a profile around an axis; sweep — a profile along the path; swept_blend — the same with a different profile at the end. By points (points): bar — a rod with an outline or circle profile, plate — a slab from from to to. If not named: box, and with outline or circle: extrusion")
                { Options = ["box", "extrusion", "blend", "revolution", "sweep", "swept_blend", "bar", "plate"], Optional = true },
                new("cut", Kind.Bool, "This is a void: it is subtracted from the bodies it touches") { Optional = true },
                Pair("x", "Block: [from, to] along x"), Pair("y", "Block: [from, to] along y"), Pair("z", "Block: [from, to] along z"),
                On,
                Outline("outline", $"Outline: corners in order, {Bulge}. For revolution [distance from the axis, along the axis], for sweep [to the right of the path, up from its plane]"),
                Circle("circle", "Circle instead of an outline"),
                new("holes", Kind.List, "Holes inside the outline") { Optional = true, Item = [Outline("outline", "Hole outline"), Circle("circle", "Round hole")] },
                Outline("end_outline", "Outline at the end: for blend at the to position, for swept_blend at the end of the path"), Circle("end_circle", "Circle at the end"),
                Place("from", "Where the extrusion starts, along the normal to the plane. Usually 0"), Place("to", "Where it ends"),
                new("path", Kind.Contour, $"Path: points in order, {Bulge} to the left") { OrNumber = true, Arcs = true, Open = true, Optional = true },
                new("closed", Kind.Bool, "The path is closed") { Optional = true },
                Place("at", "At what distance from zero the path plane lies. Usually 0"),
                new("axis", Kind.Choice, "The axis of revolution runs along x, y or z. Usually z") { Options = ["x", "y", "z"], Optional = true },
                Pair("centre", "Point [x, y, z] through which the axis of revolution passes. Usually [0, 0, 0]"),
                new("between", Kind.Texts, "Point numbers: two for bar, three or more for plate going around, counterclockwise as seen by the one toward whom it grows") { OrNumber = true, Optional = true },
                new("turn_deg", Kind.Point, "Rotation around the axis [from, to] in degrees by the right-hand rule. 0 is toward x, and for the x axis toward y. Usually a full circle") { Optional = true },
                new("repeat", Kind.List, "Repeat the body side by side: shelves, slats, posts. Two rows give a grid")
                {
                    Optional = true,
                    Item =
                    [
                        new("along", Kind.Choice, "Along which axis the row runs") { Options = ["x", "y", "z"] },
                        Place("count", "How many in total: a number or an expression, for example 'Shelves' or 'rounddown((Height - 60) / 300)'") with { Optional = false },
                        Place("step", "Distance from one to the next. With a minus: in the opposite direction") with { Optional = false },
                    ],
                },
                new("material", Kind.Text, "Material: a family parameter or a name") { Optional = true },
                .. Seen,
            ],
        },
        new("openings", Kind.List, "Openings through the wall, outlines in the [x, z] plane. Not named: a window or door gets the opening from the template: Width by Height")
        {
            Optional = true, Item = [Outline("outline", $"Outline: corners in order, {Bulge}"), Circle("circle", "Round opening")],
        },
        new("lines", Kind.List, "Lines for drawings: door swing, a symbol")
        {
            Optional = true,
            Item =
            [
                On,
                new("points", Kind.Contour, $"Points in order, {Bulge} to the left. For a door open at 90°, this is 0.29289 of the leaf width") { OrNumber = true, Arcs = true, Open = true, Optional = true }, Circle("circle", "Circle instead of points"),
                new("closed", Kind.Bool, "The last point is connected to the first") { Optional = true },
                new("model", Kind.Bool, "A real model line in space. Usually a symbolic one, visible only in views along its plane") { Optional = true },
                .. Seen,
            ],
        },
        new("connectors", Kind.List, "Connectors for pipes, ducts, electrical: each in the middle of a planar face of a body")
        {
            Optional = true,
            Item =
            [
                new("for", Kind.Choice, "What is connected") { Options = ["pipe", "duct", "electric", "conduit", "cable_tray"] },
                new("body", Kind.Text, "Body name"),
                new("looks", Kind.Choice, "Where the face the connection comes out of looks") { Options = ["+x", "-x", "+y", "-y", "+z", "-z"] },
                Place("diameter", "Diameter of a round one"), Place("width", "Width of a rectangular one"), Place("height", "Height of a rectangular one"),
                new("system", Kind.Text, $"System type. Pipes: {string.Join(", ", Systems("pipe"))}. Ducts: {string.Join(", ", Systems("duct"))}. Electrical: {string.Join(", ", Systems("electric"))}") { Optional = true },
                new("flow", Kind.Choice, "Flow direction: in — into the fixture, out — out of it, both. Usually both") { Options = ["in", "out", "both"], Optional = true },
                new("description", Kind.Text, "Connector label, for example 'Supply'") { Optional = true },
            ],
        },
        new("types", Kind.List, "Types. If not named: one, with the family name")
        {
            Optional = true, Key = "name", Item = [new("name", Kind.Text, "Type name"), new("values", Kind.Any, "Values: {\"Width\": 900, \"Height\": 1200}. Those not named come from params") { Optional = true }],
        },
    ];

    static Type? SystemsOf(string kind) => kind switch { "pipe" => typeof(PipeSystemType), "duct" => typeof(DuctSystemType), "electric" => typeof(ElectricalSystemType), _ => null };
    public static string[] Systems(string kind) => Enum.GetNames(SystemsOf(kind)!).Where(n => n is not ("UndefinedSystemType" or "PowerCircuit")).ToArray();

    public readonly List<XYZ> Points = [];
    public readonly List<FamilyPort> Ports = [];
    public readonly List<FamilyParam> Params = [];
    public readonly List<(string Name, int Axis, Expression Place, string At)> Planes = [];
    public readonly List<Body> Bodies = [];
    public readonly List<FamilyLine> Lines = [];
    public readonly List<(string Name, Dictionary<string, JsonNode> Values, string At)> Types = [];
    /// <summary>For the family of a section only: its outlines.</summary>
    public readonly List<Drawing> Sections = [];
    /// <summary>Holes through the wall it is set in. Null when the family keeps those of its template.</summary>
    public readonly List<Drawing>? Openings;
    readonly FamilyFrame? frame;
    readonly Dictionary<string, Quantity> known = [];
    readonly Dictionary<string, Expression> places = [];

    /// <param name="there">Parameters that the template or the family has already, with their values.</param>
    /// <param name="frame">None when only parameters and types are told.</param>
    public FamilyDesign(Args a, List<FamilyParam> there, FamilyFrame? frame)
    {
        this.frame = frame;
        var asked = a.List("params").ToList();
        foreach (var p in there) if (asked.All(q => q.Text("name") != p.Name)) Params.Add(p);
        foreach (var q in asked)
        {
            var (name, was) = (q.Text("name"), there.FirstOrDefault(p => p.Name == q.Text("name")));
            if (was is not null && q.Has("data") && Terms.DataOf(q, "data") != was.Data) throw new Refusal("bad_args", $"Parameter '{name}' already exists in the template and stores something else: {Terms.Data(was.Data)}", q.Where("data"));
            if (q.Has("value") && q.Has("formula")) throw new Refusal("bad_args", $"Parameter '{name}': one of the two is needed, value or formula", q.At);
            var data = was?.Data ?? (q.Has("data") ? Terms.DataOf(q, "data") : SpecTypeId.Length);
            var p = new FamilyParam(name, data, q.Has("per_instance") ? q.Flag("per_instance") : was?.PerInstance ?? false, null, null, q.TextOr("shared"), q.TextOr("section"), q.At);
            if (!q.Has("value") && !q.Has("formula") && was is null && p.Counts) throw new Refusal("bad_args", $"Parameter '{name}': neither value nor formula is named", q.At);
            Params.Add(p with { Value = q.Has("value") ? p.Fit(q.Json["value"], q.Where("value")) : q.Has("formula") ? null : was?.Value, Formula = q.Has("value") || q.Has("formula") ? null : was?.Formula, Raw = q.Has("value") || q.Has("formula") ? null : was?.Raw });
        }
        foreach (var p in Params.Where(p => p.Counts)) known[p.Name] = p.Quantity;
        foreach (var q in asked.Where(q => q.Has("formula")))
        {
            var i = Params.FindIndex(p => p.Name == q.Text("name"));
            Params[i] = Params[i] with { Formula = Expression.Parse(q.Text("formula"), known, q.Where("formula")) };
        }

        // Formulas know nothing of planes, so these come after them. A parameter of the same name goes first.
        foreach (var name in (frame?.Faces ?? []).Keys) known.TryAdd(name, Quantity.Mm);
        foreach (var (name, place) in frame?.Places ?? []) if (known.TryAdd(name, Quantity.Mm)) places[name] = place;
        foreach (var q in a.List("planes"))
        {
            var axis = new[] { "x", "y", "z" }.Where(q.Has).ToList();
            if (axis is not [var one]) throw new Refusal("bad_args", $"Plane '{q.Text("name")}': one of the three is needed, x, y or z", q.At);
            if (places.TryGetValue(q.Text("name"), out var stands) && stands.Key == Read(q, one).Key) continue;
            if (known.ContainsKey(q.Text("name"))) throw new Refusal("bad_args", $"'{q.Text("name")}' is already the name of a parameter or plane. Name it differently", q.Where("name"));
            Planes.Add((q.Text("name"), "xyz".IndexOf(one[0]), Read(q, one), q.At));
            (known[q.Text("name")], places[q.Text("name")]) = (Quantity.Mm, Planes[^1].Place);
        }
        Points.AddRange(a.List("points").Select(p => p.Point3("at")));
        foreach (var b in a.List("bodies")) Bodies.Add(BodyOf(b));
        if (Bodies.FirstOrDefault(b => b.Repeat.Length > 0 && b.Sizes.Any(FamilyFrame.Walled)) is { } tied) throw new Refusal("not_supported", $"Body '{tied.Name}' is repeated side by side, such a body cannot be given a place from the wall faces: describe each one separately", tied.At);
        if (a.Has("openings"))
        {
            if (frame?.Wall is null) throw new Refusal("bad_args", "Only a family in a wall can have an opening: placing — in_wall", a.Where("openings"));
            Openings = a.List("openings").Select(o => Drawn(o, "outline", "circle") ?? throw new Refusal("bad_args", "An opening needs one of the two: outline or circle", o.At)).ToList();
        }
        foreach (var l in a.List("lines"))
        {
            if (l.Has("points") == l.Has("circle")) throw new Refusal("bad_args", "A line needs one of the two: points or circle", l.At);
            Lines.Add(new(FacingOf(l), l.Has("points") ? Corners(l, "points") : [], l.Flag("closed"), l.Has("circle") ? Round(l.Group("circle")!) : null, l.Flag("model"), LooksOf(l), l.At));
        }
        foreach (var p in a.List("connectors")) Ports.Add(PortOf(p));
        foreach (var t in a.List("types"))
        {
            var values = new Dictionary<string, JsonNode>();
            foreach (var (name, value) in t.Json["values"] as JsonObject ?? (t.Has("values") ? throw new Refusal("bad_args", "Type values are written like this: {\"Width\": 900}", t.Where("values")) : []))
            {
                var at = $"{t.Where("values")}.{name}";
                var p = Params.FirstOrDefault(p => p.Name == name) ?? throw new Refusal("not_found", $"There is no parameter '{name}' in the family{Work.Like(Params.Select(p => p.Name), name)}", at);
                values[name] = p.IsFree ? p.Fit(value, at) : throw new Refusal("bad_args", $"Parameter '{name}' is calculated by a formula, a value cannot be set for it", at);
            }
            Types.Add((t.Text("name"), values, t.At));
        }
        Order();
    }

    /// <summary>A part of a family by itself, to be a family inside it. What is counted there by formulas is given to this one as it comes out.</summary>
    FamilyDesign(FamilyDesign whole, IEnumerable<string> names, string at)
    {
        var own = whole.Types.Count > 0 ? whole.Types[0].Values : [];
        var (used, values) = (names.ToHashSet(), whole.Values(own));
        foreach (var p in whole.Params.Where(p => used.Contains(p.Name)))
            Params.Add(p with { Value = !p.Counts ? own.GetValueOrDefault(p.Name) ?? p.Value : p.IsYesNo ? values[p.Name] != 0 : values[p.Name], Formula = null, Raw = null, Shared = null, Section = null, At = at });
    }

    /// <summary>A body that stands in rows, for the last of them.</summary>
    public FamilyDesign Row(Body b)
    {
        var part = new FamilyDesign(this, b.Names, b.At);
        part.Bodies.Add(b with { Repeat = b.Repeat[..^1] });
        return part;
    }

    /// <summary>The section of a body that is carried along a path.</summary>
    public FamilyDesign Section(Drawing[] drawn, Body of)
    {
        var part = new FamilyDesign(this, drawn.SelectMany(d => d.Sizes).SelectMany(e => e.Names()), of.At);
        if (part.Params.FirstOrDefault(p => p.PerInstance) is { } own) throw new Refusal("not_supported", $"Body '{of.Name}': Revit changes a profile along a path only together with the type, but '{own.Name}' is an instance parameter", of.At);
        part.Sections.AddRange(drawn);
        return part;
    }

    FamilyPort PortOf(Args p)
    {
        var (kind, body, looks) = (p.Text("for"), p.Text("body"), p.Text("looks"));
        if (Bodies.All(b => b.Name != body || b.Cut)) throw new Refusal("not_found", $"There is no body '{body}' in the family{Work.Like(Bodies.Where(b => !b.Cut).Select(b => b.Name), body)}", p.Where("body"));
        if (Bodies.First(b => b.Name == body).Repeat.Length > 0) throw new Refusal("not_supported", $"Body '{body}' is repeated side by side, a connector cannot be put on such a body", p.Where("body"));
        Enum? system = null;
        if (SystemsOf(kind) is { } known)
        {
            if (!p.Has("system")) throw new Refusal("bad_args", $"The system type (system) is not named. Allowed: {string.Join(", ", Systems(kind))}", p.At);
            system = Systems(kind).FirstOrDefault(n => Work.Same(n, p.Text("system"))) is { } name ? (Enum)Enum.Parse(known, name) : throw new Refusal("bad_args", $"There is no system type '{p.Text("system")}'. Allowed: {string.Join(", ", Systems(kind))}", p.Where("system"));
        }
        bool round = p.Has("diameter"), flat = p.Has("width") && p.Has("height");
        if (kind switch { "pipe" or "conduit" => !round || p.Has("width") || p.Has("height"), "duct" => round == flat, "cable_tray" => round || !flat, _ => round || p.Has("width") || p.Has("height") })
            throw new Refusal("bad_args", kind switch { "pipe" or "conduit" => "diameter is needed", "duct" => "One of the two is needed: diameter, or width and height", "cable_tray" => "width and height are needed", _ => "An electrical connector has no size" }, p.At);
        return new(kind, body, "xyz".IndexOf(looks[1]), looks[0] == '-' ? -1 : 1, round ? Read(p, "diameter") : null, flat ? (Read(p, "width"), Read(p, "height")) : null, system, p.TextOr("flow"), p.TextOr("description"), p.At);
    }

    /// <summary>A number or an expression of the request.</summary>
    Expression Read(Args a, string name, double otherwise = 0) => a.Has(name) ? Read(a.Json[name], a.Where(name)) : new Expression.Number(otherwise);
    Expression Read(JsonNode? node, string at) => node!.GetValueKind() == JsonValueKind.Number ? new Expression.Number(node.GetValue<double>())
        : Expression.Parse(node.GetValue<string>(), known, at).With(places.GetValueOrDefault);
    Expression[] Row(Args a, string name) => a.Json[name]!.AsArray().Select((n, i) => Read(n, $"{a.Where(name)}[{i}]")).ToArray();
    Expression[] Row(Args a, string name, int count) => Row(a, name) is var all && all.Length == count ? all : throw new Refusal("bad_args", $"{a.Spec(name).Title}: numbers or expressions needed: {count}", a.Where(name));

    Corner[] Corners(Args a, string name) => a.Json[name]!.AsArray().Select((c, i) => c!.AsArray().Select((n, k) => Read(n, $"{a.Where(name)}[{i}][{k}]")).ToArray() is var p ? new Corner(p[0], p[1], p.Length > 2 ? p[2] : null) : null!).ToArray();
    Drawing Round(Args c) => new([c.Has("at") ? Row(c, "at", 2) is var p ? new(p[0], p[1]) : null! : new(new Expression.Number(0), new Expression.Number(0))], Read(c, "diameter"), c.At);
    Drawing? Drawn(Args a, string outline, string circle) => a.Has(outline) && a.Has(circle) ? throw new Refusal("bad_args", $"One of the two is needed: {outline} or {circle}", a.At)
        : a.Has(outline) ? new(Corners(a, outline), null, a.Where(outline)) : a.Has(circle) ? Round(a.Group(circle)!) : null;

    static Facing FacingOf(Args a) => a.Has("on") ? Facing.Of(a.Text("on")) : Facing.Plan;

    public Looks LooksOf(Args a)
    {
        string[] Of(string field, params string[] known) => a.Texts(field) is var asked && asked.FirstOrDefault(x => !known.Contains(x)) is { } odd
            ? throw new Refusal("bad_args", $"'{odd}' is not allowed here, allowed: {string.Join(", ", known)}", a.Where(field)) : asked;
        return new(a.TextOr("material"), a.Has("visible") ? Expression.Parse(a.Text("visible"), known, a.Where("visible")) : null,
            Of("detail", "coarse", "medium", "fine"), Of("views", "plan", "cut", "front", "side"), a.TextOr("subcategory"));
    }

    Body BodyOf(Args b)
    {
        var (name, shape) = (b.Text("name"), b.TextOr("shape") ?? (b.Has("outline") || b.Has("circle") ? "extrusion" : "box"));
        void Needs(params string[] fields)
        {
            if (fields.FirstOrDefault(f => !b.Has(f)) is { } lacks) throw new Refusal("bad_args", $"Body '{name}' ({shape}): {lacks} is not named — {b.Spec(lacks).Title}", b.At);
        }
        void Only(params string[] fields)
        {
            // A cut is not seen by itself.
            string[] common = b.Flag("cut") ? ["name", "shape", "cut"] : ["shape", "cut", "repeat", .. Seeing];
            if (b.Json.Select(p => p.Key).FirstOrDefault(k => !common.Contains(k) && !fields.Contains(k)) is { } odd) throw new Refusal("bad_args", $"Body '{name}': field {odd} is not for {shape}. Fields for it: {string.Join(", ", fields)}", b.Where(odd));
        }
        var (zero, on, full) = (new Expression.Number(0), FacingOf(b), (0.0, 360.0));
        var ranks = b.List("repeat").Select(r => new Rank("xyz".IndexOf(r.Text("along")[0]), Read(r, "count"), Read(r, "step"), r.At)).ToArray();
        var body = new Body(name, shape, b.Flag("cut"), on, null!, [], null, Read(b, "from"), zero, [], false, null, full, [], LooksOf(b), ranks, b.Json, b.At);
        if (shape is "bar" or "plate" != Points.Count > 0) throw new Refusal("bad_args", Points.Count > 0 ? $"Body '{name}': in a family by points the bodies are bar and plate, not {shape}" : $"Body '{name}': {shape} exists only in a family by points: placing adaptive and points", b.Where("shape"));
        if (shape == "box")
        {
            Only("x", "y", "z");
            Needs("x", "y", "z");
            var (x, y, z) = (Row(b, "x", 2), Row(b, "y", 2), Row(b, "z", 2));
            return body with { Section = new([new(x[0], y[0]), new(x[1], y[0]), new(x[1], y[1]), new(x[0], y[1])], null, b.At), From = z[0], To = z[1] };
        }
        if (shape == "plate")
        {
            Only("between", "from", "to");
            Needs("between", "to");
            return body with { Section = new([], null, b.At), To = Read(b, "to"), Between = Numbered(3, Points.Count) };
        }
        int[] Numbered(int least, int most) => b.Json["between"]!.AsArray().Select(t => int.TryParse(t!.ToString(), out var n) && n > 0 && n <= Points.Count ? n : throw new Refusal("bad_args", $"There is no point {t}: points has {Points.Count} of them, counting from 1", b.Where("between"))).ToArray() is var all
            && all.Length >= least && all.Length <= most && all.Distinct().Count() == all.Length ? all : throw new Refusal("bad_args", $"Different point numbers are needed: {(least == most ? $"{least}" : $"at least {least}")}", b.Where("between"));
        var section = Drawn(b, "outline", "circle") ?? throw new Refusal("bad_args", $"Body '{name}' ({shape}): what is drawn is not named: outline or circle", b.At);
        var holes = b.List("holes").Select(h => Drawn(h, "outline", "circle") ?? throw new Refusal("bad_args", "A hole needs one of the two: outline or circle", h.At)).ToArray();
        var end = Drawn(b, "end_outline", "end_circle");
        switch (shape)
        {
            case "bar":
                Only("between", "outline", "circle");
                Needs("between");
                return body with { Section = section, Between = Numbered(2, 2) };
            case "extrusion":
                Only("on", "outline", "circle", "holes", "from", "to");
                Needs("to");
                return body with { Section = section, Holes = holes, To = Read(b, "to") };
            case "blend":
                Only("on", "outline", "circle", "end_outline", "end_circle", "from", "to");
                Needs("to");
                return body with { Section = section, End = end ?? throw new Refusal("bad_args", $"Body '{name}' ({shape}): what it ends with is not named: end_outline or end_circle", b.At), To = Read(b, "to") };
            case "revolution":
                Only("outline", "circle", "holes", "axis", "centre", "turn_deg");
                var (axis, c) = ("xyz".IndexOf((b.TextOr("axis") ?? "z")[0]), b.Has("centre") ? Row(b, "centre", 3) : [zero, zero, zero]);
                // The section lies in the plane of the axis: upright for an upright one, and level for the others.
                var flat = axis == 2 ? Facing.Front : Facing.Plan;
                bool upright = axis == flat.V;
                (Expression U, Expression V) Put(Corner q) => upright ? (Plus(c[flat.U], q.U), Plus(c[flat.V], q.V)) : (Plus(c[flat.U], q.V), Plus(c[flat.V], q.U));
                return body with
                {
                    On = flat, Section = section.Moved(Put), Holes = holes.Select(h => h.Moved(Put)).ToArray(), From = c[flat.N], Axis = (c[upright ? flat.U : flat.V], upright),
                    Turn = b.Has("turn_deg") ? b.Point("turn_deg") is var t && t.Y > t.X && t.Y - t.X <= 360 ? t : throw new Refusal("bad_args", "A rotation is written from the smaller angle to the larger, no more than a full circle", b.Where("turn_deg")) : full,
                };
            default:
                Only("on", "outline", "circle", "holes", "end_outline", "end_circle", "path", "closed", "at");
                Needs("path");
                var way = Corners(b, "path");
                if (shape == "swept_blend" && (way.Length != 2 || b.Flag("closed"))) throw new Refusal("bad_args", $"Body '{name}': a swept_blend path is one segment or one arc, that is two points", b.Where("path"));
                if (shape == "swept_blend" == end is null) throw new Refusal("bad_args", $"Body '{name}': {(end is null ? "the profile at the end of the path is not named: end_outline or end_circle" : "only swept_blend has a different profile at the end")}", b.At);
                return body with { Section = section, Holes = holes, End = end, From = Read(b, "at"), Path = way, Closed = b.Flag("closed") };
        }
    }

    /// <summary>A sum without a nought in it.</summary>
    static Expression Plus(Expression a, Expression b) => a is Expression.Number { Value: 0 } ? b : b is Expression.Number { Value: 0 } ? a : a + b;

    /// <summary>Formulas one after another, so that each stands on those before it.</summary>
    readonly List<FamilyParam> formulas = [];
    void Order()
    {
        var left = Params.Where(p => p.Formula is not null).ToList();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(p => p.Formula!.Names().All(n => left.All(q => q.Name != n)))
                ?? throw new Refusal("bad_args", $"Formulas reference each other in a circle: {string.Join(", ", left.Select(p => p.Name))}", left[0].At);
            formulas.Add(next);
            left.Remove(next);
        }
    }

    /// <summary>What every parameter that counts is with these values: millimetres, degrees, numbers.</summary>
    /// <param name="faces">Where the faces of the wall are, when not where they are now.</param>
    public Dictionary<string, double> Values(IReadOnlyDictionary<string, JsonNode>? own = null, Dictionary<string, double>? faces = null)
    {
        var all = Params.Where(p => p.Counts && p.Formula is null).ToDictionary(p => p.Name, p => (own?.GetValueOrDefault(p.Name) ?? p.Value) is { } v ? FamilyParam.Count(v) : 0);
        foreach (var (name, y) in faces ?? frame?.Faces ?? []) all.TryAdd(name, y);
        foreach (var p in formulas) all[p.Name] = p.Formula!.At(all);
        return all;
    }

    /// <summary>What is left of a body after all cuts, or all of it where it is repeated.</summary>
    public List<Solid> Left(FamilyShapes shapes, Body body)
    {
        var left = shapes.Make(body);
        if (body.Repeat.Length > 0) return shapes.Copies(body).Select(by => SolidUtils.CreateTransformed(left, Transform.CreateTranslation(by))).ToList();
        foreach (var cut in Bodies.Where(b => b.Cut)) left = BooleanOperationsUtils.ExecuteBooleanOperation(left, shapes.Make(cut), BooleanOperationsType.Difference);
        return [left];
    }

    /// <summary>Some place or size of these bodies and of what goes with them depends on one of these, itself or by a formula.</summary>
    public bool Matters(IEnumerable<Body> bodies, params string[] names)
    {
        var all = bodies.SelectMany(b => b.Sizes).Concat(Lines.SelectMany(l => l.Circle?.Sizes ?? l.Corners.SelectMany(c => c.Sizes))).Concat((Openings ?? []).SelectMany(o => o.Sizes)).Concat(Planes.Select(p => p.Place))
            .Concat(Ports.SelectMany(p => new[] { p.Diameter, p.Size?.Width, p.Size?.Height }).OfType<Expression>()).SelectMany(e => e.Names()).ToHashSet();
        foreach (var p in formulas.AsEnumerable().Reverse()) if (all.Contains(p.Name)) all.UnionWith(p.Formula!.Names());
        return names.Any(all.Contains);
    }

    /// <summary>The formulas that have others in them come after those.</summary>
    public IEnumerable<FamilyParam> Formulas => formulas;
}
