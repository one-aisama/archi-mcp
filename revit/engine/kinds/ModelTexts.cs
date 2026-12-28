using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The letters of model texts.</summary>
sealed class ModelTextTypeKind : ElementKind
{
    public override string Name => "model_text_type";
    public override string Group => "families";
    public override string Title => "model text type: font and letter height";
    public override string Synonyms => "model text font, model text height, model text type";
    public override Type UniqueByName => typeof(ModelTextType);
    public override bool Is(Element e) => e is ModelTextType;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"), new("font", Kind.Text, "Font, for example Arial") { AnyCase = true }, Field.Mm("size_mm", "Letter height", 1),
        new("bold", Kind.Bool, "Bold") { Optional = true }, new("italic", Kind.Bool, "Italic") { Optional = true },
    ];
    static readonly (string Field, BuiltInParameter Which)[] Marks = [("bold", BuiltInParameter.TEXT_STYLE_BOLD), ("italic", BuiltInParameter.TEXT_STYLE_ITALIC)];

    public override JsonObject Read(Work work, Element e)
    {
        var o = new JsonObject { ["name"] = e.Name, ["font"] = e.get_Parameter(BuiltInParameter.TEXT_FONT).AsString() };
        o["size_mm"] = e.get_Parameter(BuiltInParameter.MODEL_TEXT_SIZE).AsDouble().Mm();
        foreach (var (field, which) in Marks) o[field] = e.get_Parameter(which).AsInteger() == 1;
        return o;
    }

    public override Element Create(Work work, Args a)
    {
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", $"The name '{a.Text("name")}' has characters that Revit does not accept", a.Where("name"));
        var pattern = new FilteredElementCollector(work.Doc).OfClass(typeof(ModelTextType)).FirstElement()
            ?? throw new Refusal("not_found", "The file has no model text type at all, and Revit does not let the first one be made", a.At);
        var made = ((ModelTextType)pattern).Duplicate(a.Text("name"));
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (a.New("font")) e.Set(BuiltInParameter.TEXT_FONT, a.Text("font"), a.Where("font"));
        if (a.New("size_mm")) e.Set(BuiltInParameter.MODEL_TEXT_SIZE, a.Number("size_mm").Ft(), a.Where("size_mm"));
        // What the type was copied from has nothing to say about the new one.
        foreach (var (field, which) in Marks) if (a.ForNew || a.New(field)) e.Set(which, a.Flag(field) ? 1 : 0, a.Where(field));
        return true;
    }
}

/// <summary>Letters that stand in the model as solids. The first ones of a file are made by Revit's tool, the others are copies put where they belong.</summary>
sealed class ModelTextKind : ElementKind
{
    const string Tool = "ID_OBJECTS_MODELTEXT";
    const int Words = 1187;
    const double UsualDepth = 150;
    static readonly (string, HorizontalAlign)[] Sides = [("left", HorizontalAlign.Left), ("center", HorizontalAlign.Center), ("right", HorizontalAlign.Right)];

    public override string Name => "model_text";
    public override string Group => "families";
    public override string Title => "model text: signboard, house number";
    public override string Synonyms => "3D letters, letters on a signboard, building name, 3D text, model text, name on a facade, letters on a roof, signage letters";
    public override bool OnScreen(Document doc) => !Clean(doc).Any();
    public override bool Is(Element e) => e is ModelText;
    public override Field[] Fields =>
    [
        new("text", Kind.Text, "Text, lines separated by \\n"),
        Field.Ref<ModelTextType>("type", "Type: font and letter height, see model_text_type") with { Optional = true },
        Field.Numbers("point_mm", 3, "Point [x, y, z] on the line on which the first line of text stands: its start, middle or end, as align says. From here the letters protrude by depth_mm")
            with { Moves = true },
        new("angle_deg", Kind.Number, "Which way the text reads: degrees counterclockwise from the X axis. For standing text 0 faces south, 90 faces east") { Min = -360, Max = 360, Moves = true },
        new("standing", Kind.Bool, "true: the letters stand, like a signboard, false: they lie in plan. If not named: they stand") { Optional = true, Moves = true },
        new("align", Kind.Choice, "What ties the text to the point; if not named: its start") { Options = Sides.Keys(), Optional = true },
        Field.Mm("depth_mm", $"Depth of the letters, if not named: {UsualDepth}", 0.1) with { Optional = true },
        Field.Ref<Material>("material", "Material, null: by category") with { Optional = true, None = true },
    ];

    static IEnumerable<ModelText> Texts(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ModelText)).Cast<ModelText>();

    static IEnumerable<ModelText> Clean(Document doc) => Texts(doc).Where(Tools.Bare);

    /// <summary>
    /// Where a text stands: its point, which way it is read and which way it looks. Revit tells only the point. But with
    /// another alignment the point goes along the line, and with another depth the front goes forward, so both are
    /// tried and taken back.
    /// </summary>
    static Transform Stand(ModelText e)
    {
        var (doc, at, depth) = (e.Document, ((LocationPoint)e.Location).Point, Math.Abs(e.Depth) * 1.37 + 0.123);
        var (right, normal) = Tried(doc, () =>
        {
            var ended = e.HorizontalAlignment == HorizontalAlign.Right;
            (e.HorizontalAlignment, e.Depth) = (ended ? HorizontalAlign.Left : HorizontalAlign.Right, depth);
            doc.Regenerate();
            var along = ((LocationPoint)e.Location).Point - at;
            var front = Plan.Faces(e).OfType<PlanarFace>().Where(f => Math.Abs((f.Origin - at).DotProduct(f.FaceNormal) - depth) < 1e-6)
                .GroupBy(f => f.FaceNormal, (n, faces) => (Normal: n, Area: faces.Sum(f => f.Area)), new Alike()).OrderByDescending(f => f.Area).FirstOrDefault().Normal;
            return (along.GetLength() < 1e-6 || front is null ? throw new Refusal("not_supported", "Cannot tell which way this text reads") : along.Normalize() * (ended ? -1 : 1), front);
        });
        var t = Transform.CreateTranslation(at);
        (t.BasisX, t.BasisY, t.BasisZ) = (right, normal.CrossProduct(right), normal);
        return t;
    }

    sealed class Alike : IEqualityComparer<XYZ>
    {
        public bool Equals(XYZ? a, XYZ? b) => a!.IsAlmostEqualTo(b!, 1e-6);
        public int GetHashCode(XYZ v) => 0;
    }

    static T Tried<T>(Document doc, Func<T> look)
    {
        if (doc.IsModifiable)
        {
            using var part = new SubTransaction(doc);
            part.Start();
            try { return look(); }
            finally { part.RollBack(); }
        }
        using var whole = new Transaction(doc, "Archi: probe");
        whole.Start();
        try { return look(); }
        finally { whole.RollBack(); }
    }

    static Transform Asked(Args a)
    {
        var turn = a.Number("angle_deg") * Math.PI / 180;
        var t = Transform.CreateTranslation(a.Point3("point_mm"));
        t.BasisX = new XYZ(Math.Cos(turn), Math.Sin(turn), 0);
        t.BasisZ = a.Flag("standing", true) ? t.BasisX.CrossProduct(XYZ.BasisZ) : XYZ.BasisZ;
        t.BasisY = t.BasisZ.CrossProduct(t.BasisX);
        return t;
    }

    public override JsonObject Read(Work work, Element element)
    {
        var e = (ModelText)element;
        var stand = Stand(e);
        return new()
        {
            ["text"] = Sheet.Plain(e.Text), ["type"] = e.ModelTextType.UniqueId, ["point_mm"] = Facts.Mm(stand.Origin),
            ["angle_deg"] = Math.Abs(stand.BasisX.Z) > 0.999999 ? "reads vertically" : Wire.Tidy(Angle(stand.BasisX)),
            ["standing"] = stand.BasisY.Z > 0.999999 ? true : stand.BasisZ.Z > 0.999999 ? false : "stands at a slant",
            ["align"] = Sides.Key(e.HorizontalAlignment), ["depth_mm"] = e.Depth.Mm(),
            ["material"] = work.Doc.GetElement(e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM).AsElementId())?.UniqueId,
        };
    }

    static double Angle(XYZ right) => Facts.Turn(Math.Atan2(right.Y, right.X) * 180 / Math.PI);

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null || Clean(work.Doc).Any()) return null;
        var (doc, before) = (work.Doc, Texts(work.Doc).Select(t => t.Id).ToHashSet());
        var bench = transact.Do("Archi: working view", a.At, () =>
        {
            var view = Tools.Bench(doc);
            view.AreModelCategoriesHidden = false;
            view.IsolateCategoryTemporary(new ElementId(BuiltInCategory.OST_GenericModel));
            return view;
        });
        Tools.In(bench, doc, ui => Tools.Click(ui, Tool, a.At, [new XYZ(0, 0, bench.GenLevel.ProjectElevation)], w => { w.Text(Words, "A"); w.Accept(); }));
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(bench.Id));
        return Texts(doc).FirstOrDefault(t => !before.Contains(t.Id)) ?? throw new Refusal("revit_refused", "Revit did not place the model text", a.At);
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, pattern) = (work.Doc, (ModelText?)work.Begun ?? Clean(work.Doc).First());
        var made = ElementTransformUtils.CopyElements(doc, [pattern.Id], doc, Asked(a).Multiply(Stand(pattern).Inverse), new CopyPasteOptions()).Select(doc.GetElement).OfType<ModelText>().First();
        if (work.Begun is not null) doc.Delete(pattern.Id);
        made.ChangeTypeId(a.Has("type") ? work.Get<ModelTextType>(a, "type").Id : doc.GetDefaultElementTypeId(ElementTypeGroup.ModelTextType));
        made.HorizontalAlignment = a.Has("align") ? Sides.Of(a.Text("align")) : HorizontalAlign.Left;
        made.Depth = (a.Has("depth_mm") ? a.Number("depth_mm") : UsualDepth).Ft();
        made.Text = a.Text("text");
        made.Set(BuiltInParameter.MATERIAL_ID_PARAM, Look.Ref<Material>(work, a, "material", ElementId.InvalidElementId) ?? ElementId.InvalidElementId, a.Where("material"));
        Put(made, a);
        return made;
    }

    public override bool Change(Work work, Element element, Args a)
    {
        var e = (ModelText)element;
        // Revit turns a text that lies, but not one that stands.
        if (a.New("standing") || a.New("angle_deg") && Stand(e).BasisZ.Z < 0.999999) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<ModelTextType>(a, "type").Id);
        if (a.New("align")) e.HorizontalAlignment = Sides.Of(a.Text("align"));
        if (a.New("depth_mm")) e.Depth = a.Number("depth_mm").Ft();
        if (a.New("text")) e.Text = a.Text("text");
        if (a.New("material")) e.Set(BuiltInParameter.MATERIAL_ID_PARAM, Look.Ref<Material>(work, a, "material", ElementId.InvalidElementId)!, a.Where("material"));
        if (a.New("angle_deg"))
        {
            work.Doc.Regenerate();
            var stand = Stand(e);
            ElementTransformUtils.RotateElement(work.Doc, e.Id, Line.CreateUnbound(stand.Origin, XYZ.BasisZ), (a.Number("angle_deg") - Angle(stand.BasisX)) * Math.PI / 180);
        }
        Put(e, a);
        return true;
    }

    /// <summary>Other words, letters and another alignment move the point, so it is put in its place last.</summary>
    static void Put(ModelText e, Args a)
    {
        e.Document.Regenerate();
        var off = a.Point3("point_mm") - ((LocationPoint)e.Location).Point;
        if (off.GetLength() > 1e-9) ElementTransformUtils.MoveElement(e.Document, e.Id, off);
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.TEXT_TEXT, BuiltInParameter.EXTRUSION_LENGTH, BuiltInParameter.TEXT_ALIGN_HORZ, BuiltInParameter.MATERIAL_ID_PARAM];
}
