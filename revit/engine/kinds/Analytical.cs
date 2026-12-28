using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>The six ways a node may go, told as a list of names in any order: what an end lets go, what a support holds.</summary>
static class Freedom
{
    public static readonly string[] Names = ["x", "y", "z", "rx", "ry", "rz"];

    public static Field Field(string name, string title) => new(name, Kind.Texts, title)
    {
        Optional = true,
        Alike = (_, asked, got) => JsonNode.Parse(asked)!.AsArray().Select(x => x!.ToString()).ToHashSet().SetEquals(got.AsArray().Select(x => x!.ToString())),
    };

    /// <param name="names">Those that make sense here.</param>
    public static bool[] Asked(Args a, string name, string[]? names = null)
    {
        var asked = a.Texts(name);
        if (asked.FirstOrDefault(x => !(names ?? Names).Contains(x)) is { } odd) throw new Refusal("bad_args", $"There is no direction '{odd}'. Allowed: {string.Join(", ", names ?? Names)}", a.Where(name));
        return Names.Select(asked.Contains).ToArray();
    }

    public static JsonArray Json(IEnumerable<bool> which) => new(which.Select((yes, i) => (yes, i)).Where(w => w.yes).Select(w => (JsonNode)Names[w.i]).ToArray());
}

/// <summary>
/// What bars and panels of the analytical model have in common. It stands beside the model of the building: Revit does not
/// keep the two together, it only remembers which element stands for which.
/// </summary>
abstract class AnalyticalKind : ElementKind
{
    public override string Group => "analytical model";

    static readonly (string Word, AnalyticalStructuralRole Role)[] Roles =
    [
        ("beam", AnalyticalStructuralRole.StructuralRoleBeam), ("girder", AnalyticalStructuralRole.StructuralRoleGirder), ("column", AnalyticalStructuralRole.StructuralRoleColumn),
        ("member", AnalyticalStructuralRole.StructuralRoleMember), ("floor", AnalyticalStructuralRole.StructuralRoleFloor), ("wall", AnalyticalStructuralRole.StructuralRoleWall),
            ("panel", AnalyticalStructuralRole.StructuralRolePanel),
    ];
    static readonly (string Word, AnalyzeAs Way)[] Ways =
    [
        ("gravity", AnalyzeAs.Gravity), ("lateral", AnalyzeAs.Lateral), ("gravity_lateral", AnalyzeAs.GravityLateral), ("hanger", AnalyzeAs.Hanger), ("one_way", AnalyzeAs.SlabOneWay),
            ("two_way", AnalyzeAs.SlabTwoWay),
        ("mat", AnalyzeAs.Mat), ("on_grade", AnalyzeAs.SlabOnGrade),
    ];

    protected static Field Role(string title, params string[] options) => new("role", Kind.Choice, title) { Options = options, Optional = true };
    protected static Field Way(string title, params string[] options) => new("analyze_as", Kind.Choice, title) { Options = options, Optional = true };
    protected static Field Material => Field.Ref<Material>("material", "Material. If not named: as of physical") with { Optional = true, None = true };
    protected static Field Physical => Field.Ref<Element>("physical", "The real building element that is analyzed here; null — not associated with any",
        e => AnalyticalToPhysicalAssociationManager.IsPhysicalElement(e.Document, e.Id)) with { Optional = true, None = true };

    static AnalyticalToPhysicalAssociationManager? Pairs(Document doc) => AnalyticalToPhysicalAssociationManager.GetAnalyticalToPhysicalAssociationManager(doc);
    /// <summary>The elements of the building this one stands for.</summary>
    public static List<Element> Real(Element e) => Others(e);
    /// <summary>The analytical elements that stand for this one.</summary>
    public static List<Element> Standing(Element real) => Others(real);
    static List<Element> Others(Element e) => Pairs(e.Document) is { } all && all.HasAssociation(e.Id)
        ? all.GetAssociatedElementIds(e.Id).Select(e.Document.GetElement).Where(x => x is not null).ToList() : [];

    protected static void Common(Work work, AnalyticalElement e, JsonObject o)
    {
        o["role"] = Roles.FirstOrDefault(r => r.Role == e.StructuralRole).Word;
        o["analyze_as"] = Ways.FirstOrDefault(w => w.Way == e.AnalyzeAs).Word;
        o["material"] = work.Doc.GetElement(e.MaterialId)?.UniqueId;
        o["physical"] = Real(e).FirstOrDefault()?.UniqueId;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        if (Real(e) is { Count: > 1 } several) values["physical_all"] = string.Join("; ", several.Select(work.Words));
    }

    protected static void Dress(Work work, AnalyticalElement e, Args a)
    {
        if (a.New("physical")) Pair(work, e, a);
        var real = a.ForNew && a.Has("physical") ? work.Get<Element>(a, "physical") : null;
        if (a.New("role"))
        {
            var role = Roles.First(r => r.Word == a.Text("role")).Role;
            if (!e.IsValidStructuralRole(role)) throw new Refusal("bad_args", $"This element cannot act as {a.Text("role")} in Revit", a.Where("role"));
            e.StructuralRole = role;
        }
        if (a.New("analyze_as"))
        {
            var way = Ways.First(w => w.Word == a.Text("analyze_as")).Way;
            if (!e.IsValidAnalyzeAs(way)) throw new Refusal("bad_args", $"Revit does not accept the value {a.Text("analyze_as")} for this element", a.Where("analyze_as"));
            e.AnalyzeAs = way;
        }
        if (a.New("material")) e.MaterialId = a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId;
        else if (!a.Names("material") && real is not null && MaterialOf(real) is { } own) e.MaterialId = own;
    }

    static ElementId? MaterialOf(Element real)
    {
        var id = real is FamilyInstance { StructuralMaterialId: var its } && its != ElementId.InvalidElementId ? its
            : real.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)?.AsElementId()
                ?? real.Document.GetElement(real.GetTypeId())?.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)?.AsElementId();
        return id is not null && real.Document.GetElement(id) is Material ? id : null;
    }

    /// <summary>Several bars may stand for one beam. Revit keeps such ones as one group, and whoever leaves it dissolves it for all.</summary>
    static void Pair(Work work, AnalyticalElement e, Args a)
    {
        var all = Pairs(work.Doc) ?? throw new Refusal("not_supported", "Revit does not keep associations of analytical elements with physical ones in this file", a.Where("physical"));
        (HashSet<ElementId> Standing, HashSet<ElementId> Real) Dissolve(ElementId analytical)
        {
            var real = all.GetAssociatedElementIds(analytical).ToHashSet();
            var standing = all.GetAssociatedElementIds(real.First()).ToHashSet();
            all.RemoveAssociation(analytical);
            return (standing, real);
        }
        if (all.HasAssociation(e.Id) && Dissolve(e.Id) is var left && left.Standing.Remove(e.Id) && left.Standing.Count > 0) all.AddAssociation(left.Standing, left.Real);
        if (!a.Has("physical")) return;
        var its = work.Get<Element>(a, "physical");
        if (!all.HasAssociation(its.Id)) { all.AddAssociation(e.Id, its.Id); return; }
        var group = Dissolve(all.GetAssociatedElementId(its.Id));
        group.Standing.Add(e.Id);
        all.AddAssociation(group.Standing, group.Real);
    }

    /// <summary>What a point of the analytical model comes to, and what it misses by a little.</summary>
    protected static void Meet(Work work, Element e, XYZ p, string field, string where, Sheet s)
    {
        var (met, missed) = AnalyticalNodes.At(work.Doc, p, e.Id);
        s.Add(field, null, met.Count > 0 ? string.Join("; ", met.Take(6).Select(work.Words)) : "nothing", true);
        if (met.Count == 0 && missed is { } near) work.Say($"{where} [{string.Join(", ", new[] { p.X, p.Y, p.Z }.Select(v => v.Mm()))}] did not reach '{work.Words(near.E)}' by {Math.Round(near.Mm, 1)} mm: there is no common node");
    }
}

/// <summary>
/// Where bars and panels of the analytical model come together. For one place Revit itself finds what is near; a whole model
/// is laid out in cubes first, because it has thousands of nodes.
/// </summary>
sealed class AnalyticalNodes
{
    /// <summary>Closer than this, millimetres, two things have one node.</summary>
    public const double Together = 1;
    /// <summary>What passes at this distance was most likely meant to be joined.</summary>
    public const double Beside = 500;
    const double Cube = 10; // feet

    /// <summary>The elements at the point, and when there are none, the closest one that passes by.</summary>
    public static (List<Element> Met, (Element E, double Mm)? Missed) At(Document doc, XYZ p, ElementId self, double beside = Beside) => Of(p, self, beside, mm =>
    {
        var reach = new XYZ(mm.Ft(), mm.Ft(), mm.Ft());
        return new FilteredElementCollector(doc).WherePasses(All).WherePasses(new BoundingBoxIntersectsFilter(new Outline(p - reach, p + reach))).Select(e => (e, Distance(e, p)));
    });

    static ElementMulticlassFilter All => new([typeof(AnalyticalMember), typeof(AnalyticalPanel)]);

    static (List<Element>, (Element, double)?) Of(XYZ p, ElementId self, double beside, Func<double, IEnumerable<(Element E, double Mm)>> around)
    {
        List<(Element E, double Mm)> Near(double mm) => around(mm).Where(x => x.E.Id != self && x.Mm <= mm).OrderBy(x => x.Mm).ToList();
        var met = Near(Together).Select(x => x.E).ToList();
        return (met, met.Count > 0 || Near(beside) is not { Count: > 0 } near ? null : near[0]);
    }

    public IReadOnlyList<Element> Elements { get; }
    readonly Dictionary<(int, int, int), List<Element>> cubes = [];
    readonly Dictionary<ElementId, (List<Curve> Lines, PlaneFigure? Face)> shapes = [];

    public AnalyticalNodes(Document doc)
    {
        Elements = new FilteredElementCollector(doc).WherePasses(All).ToList();
        foreach (var e in Elements)
        {
            var lines = e is AnalyticalMember m ? [m.GetCurve()] : ((AnalyticalPanel)e).GetOuterContour().ToList();
            shapes[e.Id] = (lines, e is AnalyticalPanel ? PlaneFigure.Of(lines) : null);
            var points = lines.SelectMany(c => c is Arc ? c.Tessellate() : [c.GetEndPoint(0), c.GetEndPoint(1)]).ToList();
            var (low, high) = (In(new(points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z)), -1), In(new(points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z)), 1));
            for (int x = low.X; x <= high.X; x++)
                for (int y = low.Y; y <= high.Y; y++)
                    for (int z = low.Z; z <= high.Z; z++)
                        if (cubes.TryGetValue((x, y, z), out var here)) here.Add(e); else cubes[(x, y, z)] = [e];
        }
    }

    /// <summary>The cube a point is in, with what may still pass beside it.</summary>
    static (int X, int Y, int Z) In(XYZ p, int side) => ((int)Math.Floor((p.X + side * Beside.Ft()) / Cube), (int)Math.Floor((p.Y + side * Beside.Ft()) / Cube),
        (int)Math.Floor((p.Z + side * Beside.Ft()) / Cube));

    public (List<Element> Met, (Element E, double Mm)? Missed) At(XYZ p, ElementId self) =>
        Of(p, self, Beside, _ => (cubes.GetValueOrDefault(In(p, 0)) ?? []).Select(e => (e, Distance(shapes[e.Id].Lines, shapes[e.Id].Face, p).Mm())));

    /// <summary>The places where a bar or a panel should meet something: ends of a bar, corners and middles of sides of a panel.</summary>
    public IEnumerable<XYZ> Places(Element e) => e is AnalyticalPanel ? shapes[e.Id].Lines.SelectMany(c => new[] { c.GetEndPoint(0), c.Evaluate(0.5, true) })
        : [shapes[e.Id].Lines[0].GetEndPoint(0), shapes[e.Id].Lines[0].GetEndPoint(1)];

    public static double Distance(Element e, XYZ p) => (e switch
    {
        AnalyticalMember m => m.GetCurve().Distance(p),
        AnalyticalPanel q => q.GetOuterContour().ToList() is var loop ? Distance(loop, PlaneFigure.Of(loop), p) : 0,
        _ => double.MaxValue,
    }).Mm();

    static double Distance(List<Curve> lines, PlaneFigure? flat, XYZ p)
    {
        var edge = lines.Min(c => c.Distance(p));
        if (flat is null) return edge;
        var down = flat.Plane.Inverse.OfPoint(p);
        return flat.Figure.Holds(down.X, down.Y) ? Math.Min(edge, Math.Abs(down.Z)) : edge;
    }
}

sealed class AnalyticalMemberKind : AnalyticalKind
{
    public override string Name => "analytical_member";
    public override string Title => "analytical member: the axis of a beam, column or brace";
    public override string Synonyms => "analytical member, analytical beam, analytical column, frame element, analysis model bar";
    public override bool Is(Element e) => e is AnalyticalMember;

    static readonly Push Force = new("f", "kn", UnitTypeId.Kilonewtons, "Force", "kN"), Moment = new("m", "knm", UnitTypeId.KilonewtonMeters, "Moment", "kN·m");
    static Field Forces(string name, string title) => new(name, Kind.Group, title) { Optional = true, None = true, Item = [.. Force.Fields, .. Moment.Fields] };

    static bool IsSection(Element e) => e is FamilySymbol { Category.BuiltInCategory: BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns };

    public override Field[] Fields =>
    [
        Field.Numbers("start_mm", 3, "Start [x, y, z], mm") with { Moves = true },
        Field.Numbers("end_mm", 3, "End [x, y, z], mm. Members connect where their points meet") with { Moves = true },
        Field.Numbers("middle_mm", 3, "Arc: the point in the middle of the arc [x, y, z], mm. null — straight") with { Optional = true, None = true, Moves = true },
        Role("How it works: beam, girder, column, member — other, for example a brace. If not named: as of physical", "beam", "girder", "column", "member"),
        Field.Ref<FamilySymbol>("section", "Section: a structural framing or structural column type. If not named: as of physical", IsSection) with { Optional = true, None = true },
        new("angle_deg", Kind.Number, "Rotation of the section about the axis, degrees") { Optional = true, Min = -360, Max = 360 },
        Material,
        Freedom.Field("start_free", "What is released at the start, in the member's axes (x — along it): x, y, z — translations, rx, ry, rz — rotations. [] — fixed, [\"ry\", \"rz\"] — a pin, [\"rx\", \"ry\", \"rz\"] — does not hold torsion either"),
        Freedom.Field("end_free", "The same at the end"),
        Way("What it carries: gravity — weight, lateral — horizontal forces, hanger — a hanger, mat — a beam on soil", "gravity", "lateral", "hanger", "mat"),
        Physical,
        Forces("start_forces", "Forces at the start, ready from an analysis, in the member's axes: Revit only stores them. null — not recorded"), Forces("end_forces", "The same at the end"),
    ];

    static JsonObject? Stored(AnalyticalMember m, bool start)
    {
        if (m.GetMemberForces().FirstOrDefault(f => f.Start == start) is not { } f || f.Force.IsZeroLength() && f.Moment.IsZeroLength()) return null;
        var o = new JsonObject();
        Force.Tell(o, f.Force);
        Moment.Tell(o, f.Moment);
        return o;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var m = (AnalyticalMember)e;
        var curve = m.GetCurve();
        if (curve is not (Line or Arc)) throw new Refusal("not_supported", $"'{work.Words(e)}' does not run along a line or an arc");
        var o = new JsonObject
        {
            ["start_mm"] = Facts.Mm(curve.GetEndPoint(0)), ["end_mm"] = Facts.Mm(curve.GetEndPoint(1)), ["middle_mm"] = curve is Arc arc ? Facts.Mm(Middle(e, arc)) : null,
            ["section"] = work.Doc.GetElement(m.SectionTypeId)?.UniqueId, ["angle_deg"] = Placed.Degrees(m.CrossSectionRotation),
            ["start_free"] = Freedom.Json(Free(m, true)), ["end_free"] = Freedom.Json(Free(m, false)), ["start_forces"] = Stored(m, true), ["end_forces"] = Stored(m, false),
        };
        Common(work, m, o);
        return o;
    }

    /// <summary>The asked point while it still lies on the arc, otherwise its middle: any point of an arc defines the same arc.</summary>
    static XYZ Middle(Element e, Arc arc) => Note.Read(e)?["middle_mm"] is JsonArray told
        && new XYZ(told[0]!.GetValue<double>().Ft(), told[1]!.GetValue<double>().Ft(), told[2]!.GetValue<double>().Ft()) is var asked
        && arc.Distance(asked).Mm() <= Sheet.LengthTolerance ? asked : arc.Evaluate(0.5, true);

    static bool[] Free(AnalyticalMember m, bool start) => m.GetReleaseConditions().FirstOrDefault(c => c.Start == start) is { } c ? [c.Fx, c.Fy, c.Fz, c.Mx, c.My, c.Mz] : new bool[6];

    static void Release(AnalyticalMember m, bool start, bool[] free)
    {
        // Revit's own hinge lets the bar twist at its end and holds it from that at its start, so its word fits only one of the two.
        var usual = !free.Any(f => f) ? ReleaseType.Fixed : free.SequenceEqual([false, false, false, !start, true, true]) ? ReleaseType.Pinned : ReleaseType.UserDefined;
        if (usual == ReleaseType.UserDefined) m.SetReleaseConditions(new(start, free[0], free[1], free[2], free[3], free[4], free[5]));
        else m.SetReleaseType(start, usual);
    }

    static Curve Axis(Args a)
    {
        XYZ start = a.Point3("start_mm"), end = a.Point3("end_mm");
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end are closer than 10 mm to each other", a.Where("end_mm"));
        if (!a.Has("middle_mm")) return Line.CreateBound(start, end);
        var middle = a.Point3("middle_mm");
        if ((end - start).CrossProduct(middle - start).GetLength() / start.DistanceTo(end) < 1.0.Ft()) throw new Refusal("bad_args", "The arc point lies on the straight line between the ends", a.Where("middle_mm"));
        return Arc.Create(start, end, middle);
    }

    public override Element Create(Work work, Args a)
    {
        var axis = Axis(a);
        var m = AnalyticalMember.Create(work.Doc, axis);
        Apply(work, m, a);
        return m;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var m = (AnalyticalMember)e;
        if (a.AnyNew("start_mm", "end_mm", "middle_mm")) m.SetCurve(Axis(a));
        Apply(work, m, a);
        return true;
    }

    static void Apply(Work work, AnalyticalMember m, Args a)
    {
        var real = a.ForNew && a.Has("physical") ? work.Get<Element>(a, "physical") as FamilyInstance : null;
        if (a.New("section")) m.SectionTypeId = a.Has("section") ? work.Get<FamilySymbol>(a, "section").Id : ElementId.InvalidElementId;
        else if (!a.Names("section") && real is not null && IsSection(real.Symbol)) m.SectionTypeId = real.Symbol.Id;
        if (real is not null && !a.Has("role"))
            m.StructuralRole = real.StructuralType switch { StructuralType.Beam => AnalyticalStructuralRole.StructuralRoleBeam,
                StructuralType.Column => AnalyticalStructuralRole.StructuralRoleColumn, _ => AnalyticalStructuralRole.StructuralRoleMember };
        if (a.New("angle_deg")) m.CrossSectionRotation = a.Number("angle_deg") * Math.PI / 180;
        foreach (var (field, start) in new[] { ("start_free", true), ("end_free", false) })
            if (a.New(field)) Release(m, start, Freedom.Asked(a, field));
        foreach (var (field, start) in new[] { ("start_forces", true), ("end_forces", false) })
        {
            if (!a.New(field)) continue;
            var (force, moment) = a.Group(field) is { } given ? (Force.Of(given), Moment.Of(given)) : (XYZ.Zero, XYZ.Zero);
            var free = Free(m, start);
            // Revit drops such a value without a word.
            for (int i = 0; i < 6; i++)
                if (free[i] && Math.Abs(i < 3 ? force[i] : moment[i - 3]) > 1e-9) throw new Refusal("bad_args",
                    $"The end is released in direction {Freedom.Names[i]}: there is no {(i < 3 ? Force.Name(i) : Moment.Name(i - 3))} force there", a.Where(field));
            m.SetMemberForces(start, force, moment);
        }
        Dress(work, m, a);
        if (a.Has("middle_mm") && a.New("middle_mm")) Note.Write(m, new JsonObject { ["middle_mm"] = a.Json["middle_mm"]!.DeepClone() });
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var curve = ((AnalyticalMember)e).GetCurve();
        s.Add("length_mm", null, curve.Length.Mm(), true);
        if (AnalyticalNodes.At(work.Doc, curve.Evaluate(0.5, true), e.Id, 0).Met.OfType<AnalyticalMember>().FirstOrDefault(o => o.GetCurve() is var c
            && new[] { 0, 0.5, 1 }.All(t => c.Distance(curve.Evaluate(t, true)).Mm() < 1)) is { } twin)
            work.Say($"A member '{work.Words(twin)}' already lies at this same place: the analysis will count it twice");
        Meet(work, e, curve.GetEndPoint(0), "start_joined_to", "Start", s);
        Meet(work, e, curve.GetEndPoint(1), "end_joined_to", "End", s);
    }
}

sealed class AnalyticalPanelKind : AnalyticalKind
{
    public override string Name => "analytical_panel";
    public override string Title => "analytical panel: the mid-plane of a slab or wall";
    public override string Synonyms => "analytical panel, analytical slab, analytical wall, shell element, plate element";
    public override bool Is(Element e) => e is AnalyticalPanel;
    public override Field[] Fields =>
    [
        PlaneFigure.Field("corners_mm", "Panel outline, planar: a slab, a sloped slab, a straight wall") with { Unless = "curved", Of = "curved" },
        new("curved", Kind.Group, "Instead of corners, a wall along an arc: the arc of its bottom and the height")
        {
            Optional = true, Moves = true, Of = "corners_mm",
            Item = [Field.Numbers("start_mm", 3, "Arc start [x, y, z], mm"), Field.Numbers("end_mm", 3, "Arc end, mm"), Field.Numbers("middle_mm", 3, "Arc middle, mm"),
                Field.Mm("height_mm", "Wall height", 1)],
        },
        Field.Mm("thickness_mm", "Thickness. If not named: as of physical", 0.1) with { Optional = true },
        Role("How it works: floor — slab, wall, panel — other. If not named: as of physical", "floor", "wall", "panel"),
        Material,
        Way("How to analyze: two_way — a two-way slab, one_way — one-way, mat — mat foundation, on_grade — on grade; a wall carries gravity — weight, lateral — horizontal forces, gravity_lateral — both", "two_way", "one_way", "mat", "on_grade", "gravity", "lateral", "gravity_lateral"),
        Physical,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var p = (AnalyticalPanel)e;
        var loop = p.GetOuterContour();
        var flat = PlaneFigure.Of(loop);
        var o = new JsonObject { ["corners_mm"] = flat?.Json(), ["curved"] = flat is null ? Curved(work, e, loop) : null, ["thickness_mm"] = p.Thickness > 0 ? p.Thickness.Mm() : null };
        Common(work, p, o);
        return o;
    }

    static JsonObject Curved(Work work, Element e, CurveLoop loop)
    {
        var arcs = loop.OfType<Arc>().OrderBy(c => c.GetEndPoint(0).Z).ToList();
        if (loop.Count() != 4 || arcs.Count != 2 || Math.Abs(Math.Abs(arcs[0].Normal.Z) - 1) > 1e-9 || Math.Abs(arcs[0].Radius - arcs[1].Radius) > 1e-6)
            throw new Refusal("not_supported", $"'{work.Words(e)}' is not a planar panel and not a wall along an arc");
        // From the start a person sees on the left when looking from the centre, whichever way the loop goes.
        var (low, middle) = (arcs[0], arcs[0].Evaluate(0.5, true));
        XYZ a = low.GetEndPoint(0), b = low.GetEndPoint(1);
        if (Note.Read(e)?["start_mm"] is JsonArray told && b.DistanceTo(new(told[0]!.GetValue<double>().Ft(), told[1]!.GetValue<double>().Ft(),
            told[2]!.GetValue<double>().Ft())) < a.DistanceTo(b) / 2) (a, b) = (b, a);
        return new() { ["start_mm"] = Facts.Mm(a), ["end_mm"] = Facts.Mm(b), ["middle_mm"] = Facts.Mm(middle), ["height_mm"] = (arcs[1].GetEndPoint(0).Z - low.GetEndPoint(0).Z).Mm() };
    }

    static (Arc Low, double Up) Bent(Args a)
    {
        var c = a.Group("curved")!;
        XYZ start = c.Point3("start_mm"), end = c.Point3("end_mm"), middle = c.Point3("middle_mm");
        if (new[] { end, middle }.Any(p => Math.Abs(p.Z - start.Z).Mm() > Sheet.LengthTolerance)) throw new Refusal("not_supported",
            "Revit accepts a wall arc only if it is horizontal: the three points must have the same height", c.At);
        if (start.DistanceTo(end).Mm() < 10 || (end - start).CrossProduct(middle - start).GetLength() / start.DistanceTo(end) < 1.0.Ft()) throw new Refusal("bad_args",
            "The three points do not define an arc. A straight wall is described by corners_mm", c.At);
        return (Arc.Create(start, end, middle), c.Number("height_mm").Ft());
    }

    public override Element Create(Work work, Args a)
    {
        AnalyticalPanel Make()
        {
            if (!a.Has("curved")) return AnalyticalPanel.Create(work.Doc, PlaneFigure.Asked(a, "corners_mm").Loop());
            var (low, up) = Bent(a);
            return AnalyticalPanel.Create(work.Doc, low, XYZ.BasisZ * up);
        }
        var p = Make();
        Apply(work, p, a);
        return p;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var p = (AnalyticalPanel)e;
        // A flat panel stays flat, and an arc takes only another height of its own.
        if (a.Has("curved") && a.New("curved") || a.Has("curved") != (PlaneFigure.Of(p.GetOuterContour()) is null)) return false;
        if (a.New("corners_mm")) p.SetOuterContour(PlaneFigure.Asked(a, "corners_mm").Loop());
        Apply(work, p, a);
        return true;
    }

    static void Apply(Work work, AnalyticalPanel p, Args a)
    {
        var real = a.ForNew && a.Has("physical") ? work.Get<Element>(a, "physical") : null;
        if (a.New("thickness_mm")) p.Thickness = a.Number("thickness_mm").Ft();
        else if (real is HostObject && ThicknessOf(real) is { } own) p.Thickness = own;
        if (!a.Has("role") && real is Wall or Floor) p.StructuralRole = real is Wall ? AnalyticalStructuralRole.StructuralRoleWall : AnalyticalStructuralRole.StructuralRoleFloor;
        Dress(work, p, a);
        if (a.Has("curved") && a.New("curved")) Note.Write(p, new JsonObject { ["start_mm"] = a.Group("curved")!.Json["start_mm"]!.DeepClone() });
    }

    public static double? ThicknessOf(Element real) => real switch
    {
        Wall w => w.Width,
        Floor f => f.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)?.AsDouble() is > 0 and var t ? t : null,
        _ => null,
    };

    public override string? Loses(Element e) => ((AnalyticalPanel)e).GetAnalyticalOpeningsIds().Count > 0 ? "analytical panel openings" : null;

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var p = (AnalyticalPanel)e;
        if (PlaneFigure.Of(p.GetOuterContour()) is { } flat) s.Add("area_m2", null, Wire.Tidy(flat.Area * 0.3048 * 0.3048), true);
        var apart = p.GetOuterContour().Select(c => c.GetEndPoint(0)).Where(q => AnalyticalNodes.At(work.Doc, q, e.Id, 0) is { Met.Count: 0 }).ToList();
        if (apart.Count > 0) s.Add("free_corners", null, string.Join("; ", apart.Take(8).Select(q => Facts.Mm(q).Text())), true);
    }
}

/// <summary>A hole in an analytical panel.</summary>
sealed class AnalyticalOpeningKind : ElementKind
{
    public override string Name => "analytical_opening";
    public override string Group => "analytical model";
    public override string Title => "analytical opening, an opening of an analytical panel: a shaft, a stair, a door in a wall";
    public override string Synonyms => "analytical opening, analysis model opening, shaft opening, panel hole, analytical hole";
    public override bool Is(Element e) => e is AnalyticalOpening;
    public override Field[] Fields => [Field.Ref<AnalyticalPanel>("panel", "Analytical panel"), PlaneFigure.Field("corners_mm", "Opening outline in the panel plane")];

    public override JsonObject Read(Work work, Element e)
    {
        var o = (AnalyticalOpening)e;
        return new() { ["panel"] = work.Doc.GetElement(o.PanelId)?.UniqueId, ["corners_mm"] = (PlaneFigure.Of(o.GetOuterContour())
            ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not a planar opening")).Json() };
    }

    static CurveLoop Asked(Work work, AnalyticalPanel panel, Args a)
    {
        var flat = PlaneFigure.Asked(a, "corners_mm");
        var loop = flat.Loop();
        if (PlaneFigure.Of(panel.GetOuterContour()) is { } its)
        {
            var off = flat.Corners.Max(p => Math.Abs(its.From(p)));
            if (off.Mm() > Sheet.LengthTolerance) throw new Refusal("bad_args", $"The opening is not in the panel plane: it is off by {Math.Round(off.Mm(), 1)} mm", a.Where("corners_mm"));
        }
        return AnalyticalOpening.IsCurveLoopValidForAnalyticalOpening(loop, work.Doc, panel.Id) ? loop
            : throw new Refusal("bad_args", "The opening is entirely beyond the panel edge or cuts out the whole panel", a.Where("corners_mm"));
    }

    public override Element Create(Work work, Args a)
    {
        var panel = work.Get<AnalyticalPanel>(a, "panel");
        return AnalyticalOpening.Create(work.Doc, Asked(work, panel, a), panel.Id);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("panel")) return false;
        var o = (AnalyticalOpening)e;
        if (a.New("corners_mm")) o.SetOuterContour(Asked(work, (AnalyticalPanel)work.Doc.GetElement(o.PanelId), a));
        return true;
    }

    protected override bool Cuts(Work work, Element e) => work.Doc.GetElement(((AnalyticalOpening)e).PanelId) is AnalyticalPanel p && p.GetAnalyticalOpeningsIds().Contains(e.Id);
    public override void Prove(Work work, Element e, Args a, Sheet s) => s.Add("in_panel", true, Cuts(work, e), Cuts(work, e));
}

/// <summary>What an analytical link lets go. Revit cannot make a type from nothing, but copies any.</summary>
sealed class AnalyticalLinkTypeKind : ElementKind
{
    public override string Name => "analytical_link_type";
    public override string Group => "analytical model";
    public override string Title => "analytical link type between two nodes: what it transfers";
    public override string Synonyms => "rigid insert type, link degrees of freedom, forces a link transfers, analytical link type, link releases";
    public override Type UniqueByName => typeof(AnalyticalLinkType);
    public override bool Is(Element e) => e is AnalyticalLinkType;
    public override Field[] Fields => [new("name", Kind.Text, "Type name"), Freedom.Field("free", "What the link does not transfer: x, y, z — translations, rx, ry, rz — rotations. [] — rigid, transfers everything")];

    public override JsonObject Read(Work work, Element e)
    {
        var t = (AnalyticalLinkType)e;
        return new() { ["name"] = t.Name, ["free"] = Freedom.Json(new[] { t.TranslationX, t.TranslationY, t.TranslationZ, t.RotationX, t.RotationY,
            t.RotationZ }.Select(f => f != AnalyticalFixityState.Fixed)) };
    }

    public override Element Create(Work work, Args a)
    {
        var like = new FilteredElementCollector(work.Doc).OfClass(typeof(AnalyticalLinkType)).Cast<AnalyticalLinkType>().FirstOrDefault()
            ?? throw new Refusal("not_supported", "The file has no analytical link type at all, and Revit does not create a new one", a.At);
        var made = (AnalyticalLinkType)like.Duplicate(Proper(a));
        Free(made, Freedom.Asked(a, "free"));
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) Rename(e, a);
        if (a.New("free")) Free((AnalyticalLinkType)e, Freedom.Asked(a, "free"));
        return true;
    }

    static void Free(AnalyticalLinkType t, bool[] free)
    {
        AnalyticalFixityState Of(int i) => free[i] ? AnalyticalFixityState.Released : AnalyticalFixityState.Fixed;
        (t.TranslationX, t.TranslationY, t.TranslationZ, t.RotationX, t.RotationY, t.RotationZ) = (Of(0), Of(1), Of(2), Of(3), Of(4), Of(5));
    }
}

/// <summary>A stiff bar between two nodes that do not stand in one place: a beam beside the axis of its column.</summary>
sealed class AnalyticalLinkKind : ElementKind
{
    public override string Name => "analytical_link";
    public override string Group => "analytical model";
    public override string Title => "rigid link between two nodes of the analytical model that are not at the same point";
    public override string Synonyms => "rigid link, rigid insert, connect nodes, join analytical nodes, rigid body";
    public override bool Is(Element e) => e is AnalyticalLink;
    public override Field[] Fields =>
    [
        Field.Numbers("start_mm", 3, "First node [x, y, z], mm: a member end or a panel corner") with { Moves = true },
        Field.Numbers("end_mm", 3, "Second node [x, y, z], mm") with { Moves = true },
        Field.Ref<AnalyticalLinkType>("type", "Link type. If not named: the first one in the file") with { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var l = (AnalyticalLink)e;
        return new() { ["start_mm"] = Facts.Mm(l.Start), ["end_mm"] = Facts.Mm(l.End), ["type"] = work.Doc.GetElement(l.GetTypeId())?.UniqueId };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        if (((AnalyticalLink)e).IsAutoGenerated()) values["made_by"] = "Revit made it itself";
    }

    static ElementId Node(Work work, Args a, string field)
    {
        var p = a.Point3(field);
        var all = new FilteredElementCollector(work.Doc).OfClass(typeof(Hub)).Cast<Hub>().Where(h => h.HasOrigin()
            && AnalyticalLink.IsValidHub(work.Doc, h.Id)).Select(h => (h.Id, Mm: h.GetOrigin().DistanceTo(p).Mm(), At: h.GetOrigin())).OrderBy(h => h.Mm).ToList();
        if (all.Count > 0 && all[0].Mm <= AnalyticalNodes.Together) return all[0].Id;
        throw new Refusal("not_found", "There is no node at this point" + (all.Count == 0 ? ": there is not a single one in the analytical model"
            : $". The nearest is {Facts.Mm(all[0].At).Text()}, {Math.Round(all[0].Mm, 1)} mm away"), a.Where(field));
    }

    public override Element Create(Work work, Args a)
    {
        var type = a.Has("type") ? work.Get<AnalyticalLinkType>(a, "type").Id : new FilteredElementCollector(work.Doc).OfClass(typeof(AnalyticalLinkType)).FirstElementId();
        if (type == ElementId.InvalidElementId) throw new Refusal("not_supported", "The file has no analytical link type at all", a.Where("type"));
        ElementId start = Node(work, a, "start_mm"), end = Node(work, a, "end_mm");
        if (start == end) throw new Refusal("bad_args", "Both ends of the link are the same node", a.Where("end_mm"));
        // Revit would put a second one on top of the first.
        if (new FilteredElementCollector(work.Doc).OfClass(typeof(AnalyticalLink)).Cast<AnalyticalLink>().FirstOrDefault(l => l.StartHubId == start && l.EndHubId == end || l.StartHubId == end
            && l.EndHubId == start) is { } there)
            throw new Refusal("exists_different", $"These nodes are already linked by '{work.Words(there)}'", a.At);
        return AnalyticalLink.Create(work.Doc, type, start, end);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("start_mm", "end_mm")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<AnalyticalLinkType>(a, "type").Id);
        return true;
    }
}
