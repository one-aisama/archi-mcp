using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// A model in place: a thing of any category shaped where it stands. Programs can neither begin nor end one, so Revit's own
/// commands do that. In between the file counts as a family, and there programs make the bodies and set the category.
/// </summary>
sealed class InPlaceKind : ElementKind
{
    const string Start = "ID_INPLACE_COMPONENT", Enter = "ID_EDIT_INPLACE_FAMILY", Finish = "ID_END_INPLACE_FAMILY", GiveUp = "ID_QUIT_INPLACE_FAMILY";
    const int NameBox = 2041, Ok = 1, Discard = 1001;

    public override string Name => "in_place";
    public override string Group => "families";
    public override string Title => "in-place model: a custom shape of any category, built right in the project";
    public override string Synonyms => "complex shape, custom shape, non-standard element, in-place model, pit, free form, custom furniture, "
        + "built-in wardrobe, bar counter, fireplace, complex cornice, sculpted element";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is FamilyInstance { Symbol.Family.IsInPlace: true };
    public override bool KnownByItself => true;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name: only one such in the file"),
        new("category", Kind.Text, "Category, as in Revit or OST_…: walls, columns, furniture, generic models") { AnyCase = true, Alike = SameCategory },
        new("bodies", Kind.List, "Bodies. Each has one section from start to end: a body either stands, from bottom_mm to top_mm, or lies, from start_mm to end_mm") { AnyOrder = true, Item = Prism.Fields },
    ];

    static bool SameCategory(Work work, string asked, JsonNode got) => Terms.Categories(work.Doc, asked, "category").Intersect(Terms.Categories(work.Doc, got.ToString(), "category")).Any();

    public override Element? Twin(Work work, Args a) => Made(work.Doc, a.Text("name"));

    static FamilyInstance? Made(Document doc, string name) => new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().Where(f => f.IsInPlace && Work.Same(f.Name, name))
        .SelectMany(f => f.GetFamilySymbolIds()).SelectMany(s => new FilteredElementCollector(doc).WherePasses(new FamilyInstanceFilter(doc, s))).Cast<FamilyInstance>().FirstOrDefault();

    public override JsonObject Read(Work work, Element e)
    {
        var i = (FamilyInstance)e;
        return new() { ["name"] = i.Symbol.Family.Name, ["category"] = i.Category.Name, ["bodies"] = Prism.Told(work.Doc, Bodies.Of(i), Prism.Noted(i)) };
    }

    /// <summary>Revit gives a model that stands no other category, and one that was mirrored it shows for editing in another place.</summary>
    static bool OnlyAnew(FamilyInstance e, Args a) => a.New("category") || a.New("bodies") && e.Mirrored;

    /// <summary>A person's model may have more in it than its bodies, and from outside that is not seen.</summary>
    public override string? Loses(Element e) => Note.Read(e) is null ? "everything in it other than the bodies: lines, dimensions, parameters" : null;

    /// <summary>Its type goes away with it, so what is written there is written into the new one.</summary>
    public override Action<Element>? Keeps(Element e)
    {
        static FamilySymbol Type(Element e) => ((FamilyInstance)e).Symbol;
        var written = Type(e).Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && (p.Id.Value > 0 || p.IsIn(GroupTypeId.IdentityData)) && p.Value() is not null)
            .Select(p => (p.Definition, Value: p.Value()!)).ToList();
        return made => { foreach (var (what, value) in written) Type(made).get_Parameter(what)?.Take(value); };
    }

    public override Element? Begin(Work work, Element? element, Args a, Transactor transact)
    {
        var (doc, name, old) = (work.Doc, a.Text("name"), element as FamilyInstance);
        if (a.New("name"))
        {
            if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
            if (new FilteredElementCollector(doc).OfClass(typeof(Family)).Any(f => Work.Same(f.Name, name) && f.Id != old?.Symbol.Family.Id))
                throw new Refusal("exists_different", $"Family '{name}' already exists in the file. Name the model differently", a.Where("name"));
        }
        var categories = a.New("category") ? Terms.Categories(doc, a.Text("category"), a.Where("category")) : [];
        if (a.Json["bodies"] is JsonValue && a.New("category"))
            throw new Refusal("not_supported", "Revit gives another category only to a new model, and the bodies of this one cannot be described by the fields. Name them too", a.Where("category"));
        var bodies = a.New("bodies") ? a.List("bodies").Select(b => (Asked: b, Body: Prism.Asked(work, b))).ToList() : null;
        if (old is not null && (bodies is null || OnlyAnew(old, a))) return null;

        var noted = old is null ? new([], [], null) : Prism.Noted(old);
        var bench = transact.Do("Archi: working view", a.At, () => Tools.Bench(doc));
        Tools.In(bench, doc, ui =>
        {
            try
            {
                if (old is null) Window.Open(doc, Start, a.At, w => { w.Further(Ok); w.Text(NameBox, name); w.Accept(); });
                else { Tools.Choose(ui, a.At, old.Id); Window.Command(doc, Enter, a.At); }
                if (!doc.IsFamilyDocument) throw new Refusal("revit_refused", "Revit did not open the in-place model. Everything is rolled back, the model is as before", a.At);
                transact.Do<object?>("Archi: in-place model", a.At, () =>
                {
                    if (old is null) Set(doc.OwnerFamily, categories, a);
                    Shape(work, bodies!, noted);
                    return null;
                });
                Window.Command(doc, Finish, a.At);
                if (doc.IsFamilyDocument) throw new Refusal("revit_refused", "Revit did not finish the in-place model. Everything is rolled back, the model is as before", a.At);
            }
            finally { if (doc.IsFamilyDocument) Window.Command(doc, GiveUp, a.At, Discard); }
        });
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(bench.Id));
        return old ?? Made(doc, name) ?? throw new Refusal("revit_refused", "Revit did not place the in-place model. Everything is rolled back, the model is as before", a.At);
    }

    static void Set(Family family, List<ElementId> categories, Args a)
    {
        var doc = family.Document;
        if (categories.FirstOrDefault(family.IsAppropriateCategoryId) is { } id) { family.FamilyCategory = Category.GetCategory(doc, id); return; }
        var fit = doc.Settings.Categories.Cast<Category>().Where(c => family.IsAppropriateCategoryId(c.Id)).Select(c => c.Name).Order();
        throw new Refusal("bad_args", $"An in-place model cannot be of category '{a.Text("category")}'. Possible: {string.Join("; ", fit)}", a.Where("category"));
    }

    /// <summary>What stands already as it is asked stays, because dimensions and tags hold on to its faces.</summary>
    static void Shape(Work work, List<(Args Asked, Prism Body)> bodies, Prism.Unseen noted)
    {
        var doc = work.Doc;
        foreach (var form in new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Cast<GenericForm>().ToList())
        {
            var told = Prism.Told(doc, Bodies.Of(form), noted) is JsonArray { Count: 1 } one ? one[0]!.AsObject() : null;
            var same = told is null ? -1 : bodies.FindIndex(b => Sheet.Compare(work, Prism.Fields, b.Asked.Json, told).Ok);
            if (same < 0) doc.Delete(form.Id); else bodies.RemoveAt(same);
        }
        foreach (var (_, body) in bodies) body.Build(doc);
    }

    public override Element Create(Work work, Args a)
    {
        var made = (FamilyInstance)work.Begun!;
        Prism.Note(work, made, a);
        Mine(work, made.Symbol);
        return made;
    }

    /// <summary>Its type is of nobody else, and goes away with it.</summary>
    static void Mine(Work work, FamilySymbol type) => work.Saw(type, null, Of("family_type"), Of("family_type").TryRead(work, type));
    public override bool Owns(Element e, Element part) => part.Id == ((FamilyInstance)e).Symbol.Id;

    public override bool Change(Work work, Element e, Args a)
    {
        var i = (FamilyInstance)e;
        if (OnlyAnew(i, a)) return false;
        var mine = work.IsOurs(i.Symbol);
        if (a.New("name")) i.Symbol.Name = i.Symbol.Family.Name = a.Text("name");
        if (a.New("bodies")) Prism.Note(work, i, a);
        if (mine) Mine(work, i.Symbol);
        return true;
    }
}

/// <summary>A body with one section from end to end. It stands upright, or it lies level along a line on the plan.</summary>
sealed class Prism
{
    public static readonly Field[] Fields =
    [
        new("contour_mm", Kind.Contour, "Corners of the section. Standing body: in plan, [x, y]. Lying body: across its line, looking from start to end: [how far right of the line, elevation]. "
            + "A third number of a corner: the side to the next corner is an arc, its middle departs from the straight line by that many mm outward, negative means inward") { Arcs = true },
        new("holes", Kind.List, "Through holes in the section") { Optional = true, AnyOrder = true, Item = [new("contour_mm", Kind.Contour, "Corners, as for the section") { Arcs = true }] },
        Field.Mm("bottom_mm", "Standing body: elevation of the bottom from the project zero") with { Optional = true },
        Field.Mm("top_mm", "Standing body: elevation of the top") with { Optional = true },
        new("start_mm", Kind.Point, "Lying body: a point in plan [x, y] from which it extends") { Optional = true },
        new("end_mm", Kind.Point, "Lying body: the point to which it extends") { Optional = true },
        Field.Ref<Material>("material", "Material, null: by category") with { Optional = true, None = true },
    ];

    /// <summary>The line along which a body lies, and the middle of that body, to know it again.</summary>
    public sealed record Line(XYZ From, XYZ To, XYZ Middle);
    /// <summary>What is not seen on bodies: along which lines they lie, the middles of those whose material was named, and the material the others have because their category has it.</summary>
    public sealed record Unseen(List<Line> Lines, List<XYZ> Named, ElementId? Usual);

    /// <summary>A side that goes along a line may turn from it by so much: over a hundred metres that is less than a tenth of a millimetre.</summary>
    const double Exact = 1e-6;

    /// <summary>The section and the holes in it.</summary>
    readonly List<Figure> figures;
    /// <summary>The plane of the section: X goes to the right in it, Y to the north or up.</summary>
    readonly Transform plane;
    readonly XYZ way;
    readonly ElementId material;

    Prism(List<Figure> figures, Transform plane, XYZ way, ElementId material) => (this.figures, this.plane, this.way, this.material) = (figures, plane, way, material);

    static Transform Standing(double z) => Transform.CreateTranslation(new(0, 0, z));
    static Transform Lying(XYZ from, XYZ way)
    {
        var t = Transform.CreateTranslation(from);
        (t.BasisX, t.BasisY, t.BasisZ) = (way.CrossProduct(XYZ.BasisZ), XYZ.BasisZ, -way);
        return t;
    }

    public static Prism Asked(Work work, Args a)
    {
        var ends = string.Join(" ", new[] { "bottom_mm", "top_mm", "start_mm", "end_mm" }.Where(a.Has));
        if (ends is not ("bottom_mm top_mm" or "start_mm end_mm")) throw new Refusal("bad_args", "Name for the body either bottom_mm and top_mm (then it stands), or start_mm and end_mm (then it lies)", a.At);
        var figures = new List<Figure> { Figure.Asked(a, 0) };
        figures.AddRange(figures[0].Holes(a, 0));
        var stands = a.Has("top_mm");
        var from = stands ? new XYZ(0, 0, a.Number("bottom_mm").Ft()) : Plan.At(a.Point("start_mm"));
        var way = (stands ? new XYZ(0, 0, a.Number("top_mm").Ft()) : Plan.At(a.Point("end_mm"))) - from;
        if (stands && way.Z.Mm() < 1) throw new Refusal("bad_args", "The top of the body must be above the bottom", a.Where("top_mm"));
        if (way.GetLength().Mm() < 1) throw new Refusal("bad_args", "The start and end of the body coincide", a.Where("end_mm"));
        return new(figures, stands ? Standing(from.Z) : Lying(from, way.Normalize()), way, Look.Ref<Material>(work, a, "material", ElementId.InvalidElementId) ?? ElementId.InvalidElementId);
    }

    /// <summary>Only while the file counts as a family.</summary>
    public void Build(Document doc)
    {
        var profile = new CurveArrArray();
        foreach (var figure in figures)
        {
            var loop = new CurveArray();
            foreach (var side in figure.On(plane)) loop.Append(side);
            profile.Append(loop);
        }
        var made = doc.FamilyCreate.NewExtrusion(true, profile, SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(way.Normalize(), plane.Origin)), way.GetLength());
        if (material != ElementId.InvalidElementId) made.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM).Set(material);
    }

    XYZ Middle => GeometryCreationUtilities.CreateExtrusionGeometry(figures.Select(f => CurveLoop.Create(f.On(plane).ToList())).ToList(), way.Normalize(), way.GetLength()).ComputeCentroid();

    /// <summary>
    /// Along which line a body lies is not seen on it: any line beside does as well. It is kept as the family has it, so it
    /// goes along when the model is moved.
    /// </summary>
    public static void Note(Work work, FamilyInstance e, Args a)
    {
        var (back, asked) = (e.GetTransform().Inverse, a.List("bodies").Select(b => (Args: b, Body: Asked(work, b))).ToList());
        JsonArray Kept(IEnumerable<XYZ> points) => new(points.Select(p => (JsonNode)Facts.Mm(back.OfPoint(p))).ToArray());
        Engine.Note.Write(e, new()
        {
            ["lines"] = new JsonArray(asked.Where(b => b.Args.Has("start_mm")).Select(b => b.Body).Select(b => (JsonNode)Kept([b.plane.Origin, b.plane.Origin + b.way, b.Middle])).ToArray()),
            ["named"] = Kept(asked.Where(b => b.Args.Has("material")).Select(b => b.Body.Middle)),
        });
    }

    public static Unseen Noted(FamilyInstance e)
    {
        var note = Engine.Note.Read(e);
        XYZ At(JsonNode? p) => e.GetTransform().OfPoint(new(p![0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft()));
        IEnumerable<JsonNode?> All(string what) => note?[what]?.AsArray() ?? [];
        return new(All("lines").Select(l => new Line(At(l![0]), At(l[1]), At(l[2]))).ToList(), All("named").Select(At).ToList(), e.Category.Material?.Id);
    }

    /// <summary>The bodies as the fields tell them, or in words when the fields cannot.</summary>
    public static JsonNode Told(Document doc, IEnumerable<Solid> solids, Unseen noted)
    {
        var told = solids.SelectMany(SolidUtils.SplitVolumes).Select(b => Told(doc, b, noted)).ToList();
        return told.All(t => t is not null) ? new JsonArray(told.ToArray<JsonNode?>())
            : JsonValue.Create($"Bodies: {told.Count}, of them {told.Count(t => t is null)} are a revolve, sweep, bevel or slant: the fields cannot describe them");
    }

    static JsonObject? Told(Document doc, Solid body, Unseen noted)
    {
        var middle = body.ComputeCentroid();
        var usual = noted.Named.Any(p => p.DistanceTo(middle).Mm() < 1) ? null : noted.Usual;
        // The way is taken from the body itself: that of the noted line is a little rounded.
        var level = body.Faces.OfType<PlanarFace>().Select(f => f.FaceNormal).Where(n => Math.Abs(n.Z) < Exact).ToList();
        if (noted.Lines.FirstOrDefault(l => l.Middle.DistanceTo(middle).Mm() < 1) is { } line && level.MinBy(n => n.DistanceTo((line.To - line.From).Normalize())) is { } its
            && Told(doc, body, its, line, usual) is { } known) return known;
        return level.Where(n => n.X > Exact || Math.Abs(n.X) <= Exact && n.Y > 0).Prepend(XYZ.BasisZ).Select(way => Told(doc, body, way, null, usual)).FirstOrDefault(t => t is not null);
    }

    /// <summary>The body as one that goes this way, or null when it does not.</summary>
    static JsonObject? Told(Document doc, Solid body, XYZ way, Line? line, ElementId? usual)
    {
        bool Along(Face f) => f switch { PlanarFace p => Math.Abs(p.FaceNormal.DotProduct(way)) < Exact, CylindricalFace c => c.Axis.CrossProduct(way).GetLength() < Exact, _ => false };
        var ends = body.Faces.Cast<Face>().Where(f => !Along(f)).ToList();
        if (ends.Count != 2 || ends.Any(f => f is not PlanarFace p || p.FaceNormal.CrossProduct(way).GetLength() > Exact)) return null;
        var (first, last) = ((PlanarFace)ends[0], (PlanarFace)ends[1]) is var (a, b) && a.FaceNormal.DotProduct(way) < 0 ? (a, b) : (b, a);
        double from = first.Origin.DotProduct(way), to = last.Origin.DotProduct(way);
        if (line is not null && (Math.Abs(line.From.DotProduct(way) - from).Mm() > Sheet.LengthTolerance || Math.Abs(line.To.DotProduct(way) - to).Mm() > Sheet.LengthTolerance)) return null;
        List<Figure> Figures(Transform plane) =>
            Figure.Drawn(first.GetEdgesAsCurveLoops().SelectMany(l => l), plane.Inverse).OrderByDescending(f => (f.Right - f.Left) * (f.High - f.Low)).ToList();
        try
        {
            // The section is told from the zero of the project up, however the model has been lifted since.
            var (stands, start) = (way.Z > 0.5, line is null ? way * from : new XYZ(line.From.X, line.From.Y, 0));
            // Without a line of its own a body lies along the one under its left edge.
            if (!stands && line is null) start += way.CrossProduct(XYZ.BasisZ) * Figures(Lying(start, way))[0].Left;
            var figures = Figures(stands ? Standing(from) : Lying(start, way));
            var holes = figures.Skip(1).Select(f => (JsonNode)new JsonObject { ["contour_mm"] = f.Json(0) }).ToArray();
            var told = new JsonObject { ["contour_mm"] = figures[0].Json(0), ["holes"] = new JsonArray(holes) };
            if (stands) (told["bottom_mm"], told["top_mm"]) = (from.Mm(), to.Mm());
            else (told["start_mm"], told["end_mm"]) = (Plan.Point(start), Plan.Point(start + way * (to - from)));
            var material = body.Faces.Cast<Face>().GroupBy(f => f.MaterialElementId).MaxBy(g => g.Sum(f => f.Area))!.Key;
            told["material"] = material == usual ? null : doc.GetElement(material)?.UniqueId;
            return told;
        }
        catch (Refusal) { return null; }
    }
}
