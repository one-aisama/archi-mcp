using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// A family that is drawn and not modelled: a tag, the head of an axis, the mark of a section, a title block. Its labels show the
/// parameters of what it stands for.
/// </summary>
sealed class CreateSign : EditCommand
{
    static readonly string[] Aligns = ["left", "center", "right"], Heights = ["top", "middle", "bottom"];

    static readonly Field Only = new("only", Kind.Texts, "In which types this is visible. If not named: in all") { Optional = true };
    static readonly Field Circle = new("circle", Kind.Group, "Circle instead of points") { Optional = true, Item = [new("at_mm", Kind.Point, "Center [x, y], mm"), Field.Mm("diameter_mm", "Diameter", 0.1)] };
    static readonly Field[] Written =
    [
        new("at_mm", Kind.Point, "Place [x, y], mm: the edge or the middle of the text, as said in align and valign"), Field.Mm("height_mm", "Letter height", 0.5, 50),
        new("align", Kind.Choice, "Which part of the text stays at the place across the width. Usually the middle") { Options = Aligns, Optional = true, Otherwise = "center" },
        new("valign", Kind.Choice, "The same for the height") { Options = Heights, Optional = true, Otherwise = "middle" },
        new("angle_deg", Kind.Number, "Rotation around the place, degrees counterclockwise") { Optional = true, Otherwise = 0, Min = -360, Max = 360 },
        new("narrow", Kind.Number, "Letter width relative to the usual: 0.8 is narrower") { Optional = true, Otherwise = 1, Min = 0.1, Max = 10 },
        new("bold", Kind.Bool, "Bold") { Optional = true, Otherwise = false }, new("italic", Kind.Bool, "Italic") { Optional = true, Otherwise = false },
        new("underline", Kind.Bool, "With a line under the text") { Optional = true, Otherwise = false },
    ];

    public override string Name => "family.sign";
    public override string Group => "families";
    public override string Title => "Make your own annotation symbol family and load it into the project: a tag, a grid bubble, a level head, a section mark, a view title, a title block with a frame. Labels in it show parameters";
    public override string Synonyms => "custom tag, custom title block, sheet frame, grid bubble, level head, "
        + "door tag, window tag, room tag, tag family, section head, view title, annotation family";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Family name"),
        new("category", Kind.Text, $"What the symbol is for, a category as in Revit or OST_…: {string.Join(", ", SignTemplates.Told)}; tags of the other categories: OST_StructuralFramingTags and the like"),
        new("types", Kind.Texts, "Types. What differs in them is said in only. If not named: one, with the family name") { Optional = true },
        new("font", Kind.Text, "Font of all texts. If not named: as in the Revit template") { Optional = true },
        new("styles", Kind.List, "Your own line styles: in the project they become subcategories of the symbol. A line without a style is drawn as set for its category")
        {
            Optional = true, Key = "name", Item = [new("name", Kind.Text, "Style name"), new("weight", Kind.Number, "Line weight: pen number from 1 to 16") { Whole = true, Min = 1, Max = 16 }],
        },
        new("lines", Kind.List, "Lines. All sizes are on paper; zero is the insertion point: the level and section line ends there, the tag points there, the middle of the grid bubble is there")
        {
            Optional = true,
            Item =
            [
                new("points_mm", Kind.Contour, "Points in order [[x, y], …], mm") { Open = true, Optional = true }, new("closed", Kind.Bool, "The last point is connected to the first") { Optional = true, Otherwise = false },
                Circle, new("style", Kind.Text, "A style from styles or a built-in one: OST_TitleBlockWideLines, OST_TitleBlockThinLines") { Optional = true }, Only,
            ],
        },
        new("fills", Kind.List, "Solid black fill: arrowheads, filled circles")
        {
            Optional = true, Item = [new("points_mm", Kind.Contour, "Corners in order [[x, y], …], mm") { Optional = true }, Circle, Only],
        },
        new("texts", Kind.List, "Fixed texts") { Optional = true, Item = [new("text", Kind.Text, "Text, lines are separated by a line break"), .. Written, Only] },
        new("labels", Kind.List, "Labels: texts that show parameters of what is tagged")
        {
            Optional = true,
            Item =
            [
                new("shows", Kind.List, "What to show, one after another")
                {
                    Item =
                    [
                        new("param", Kind.Text, "Built-in parameter name (ALL_MODEL_TYPE_MARK — type mark, SHEET_NUMBER — sheet number, ROOM_AREA), its name in Revit or a name from shared"),
                        new("before", Kind.Text, "What to write right before it. If not named: a space between the two") { Optional = true }, new("after", Kind.Text, "What to write right after it") { Optional = true },
                    ],
                },
                .. Written, Field.Mm("width_mm", "Width beyond which the text wraps to a new line", 1, 1000) with { Optional = true, Otherwise = 60 },
                new("number", Kind.Group, "How to write a number. If not named: in the project units")
                {
                    Optional = true,
                    Item =
                    [
                        new("unit", Kind.Text, "Unit: mm, m, m2…"), new("decimals", Kind.Number, "Decimal places") { Whole = true, Min = 0, Max = 3 },
                        new("plus", Kind.Bool, "Write a plus on positive values. Revit then writes a plus on zero too") { Optional = true, Otherwise = false },
                    ],
                },
                Only,
            ],
        },
        new("shared", Kind.List, "Shared parameters that the labels show: project elements must have them with the same GUID (parameter.create)")
        {
            Optional = true, Key = "name", Item = [new("name", Kind.Text, "Name"), new("id", Kind.Text, "Parameter GUID")],
        },
    ];

    public override void Ahead(Document doc, Args args) { if (There(doc, args) is not { Same: true }) SignShop.Prepare(doc, [args]); }

    /// <summary>The family of this name in the project, and whether it is by this very description.</summary>
    public static (Family Family, bool Ours, bool Same)? There(Document doc, Args a) =>
        new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Work.Same(f.Name, a.Text("name"))) is { } found && Note.Read(found)?["sign"]?.GetValue<string>() is var note
            ? (found, note is not null, note == SignShop.Digest(a)) : null;

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (name, there) = (a.Text("name"), There(doc, a));
        if (there is { Ours: false }) throw new Refusal("exists_different", $"Family '{name}' already exists in the project, and Archi did not make it. Take another name", a.Where("name"));
        var types = SignShop.Types(a);
        if (there is { Same: true } done)
        {
            edit.Row(new() { ["family"] = done.Family.Name, ["types"] = FamilyPlaces.Told(FamilyPlaces.TypesOf(done.Family)), ["already"] = true });
            return;
        }
        Family family = null!;
        edit.Do(Title, () =>
        {
            family = FamilyPlaces.Load(doc, name, SignShop.File(doc, a));
            Note.Write(family, new() { ["sign"] = SignShop.Digest(a) });
        });
        foreach (var e in family.GetFamilySymbolIds().Select(doc.GetElement).Append(family)) edit.Adopt(e);
        edit.Prove(family.Id, "types", now => { if (FamilyPlaces.TypesOf(now) is var got && !got.IsSupersetOf(types)) throw Mismatch($"Types of family '{name}'", a.At, FamilyPlaces.Told(types), FamilyPlaces.Told(got)); });
        edit.Row(new() { ["family"] = family.Name, ["category"] = family.FamilyCategory?.Name, ["types"] = FamilyPlaces.Told(types), ["already"] = false });
    }
}

/// <summary>The files signs begin from. What they are called depends on the language of Revit.</summary>
static class SignTemplates
{
    static readonly (BuiltInCategory Category, string What, string[] Names)[] Known =
    [
        (BuiltInCategory.OST_TitleBlocks, "title block with a frame", [Localized.TitleBlock, "New Size metric"]), (BuiltInCategory.OST_GridHeads, "grid head", [Localized.GridHead, "Grid Head"]),
        (BuiltInCategory.OST_LevelHeads, "level head", [Localized.LevelHead, "Level Head"]), (BuiltInCategory.OST_SectionHeads, "section head", [Localized.SectionHead, "Section Head"]),
        (BuiltInCategory.OST_CalloutHeads, "callout head", [Localized.CalloutHead, "Callout Head"]), (BuiltInCategory.OST_ViewportLabel, "view title on a sheet", [Localized.ViewTitle, "View Title"]),
        (BuiltInCategory.OST_SpotElevSymbols, "spot elevation symbol", [Localized.SpotElevation, "Spot Elevation Symbol"]), (BuiltInCategory.OST_GenericAnnotation, "plain symbol", [Localized.Annotation, "Generic Annotation"]),
        (BuiltInCategory.OST_DoorTags, "door tag", [Localized.DoorTag, "Door Tag"]), (BuiltInCategory.OST_WindowTags, "window tag", [Localized.WindowTag, "Window Tag"]), (BuiltInCategory.OST_RoomTags, "room tag", [Localized.RoomTag, "Room Tag"]),
        (BuiltInCategory.OST_MultiCategoryTags, "tag of anything", [Localized.MultiCategoryTag, "Multi-Category Tag"]),
    ];
    static readonly string[] AnyTag = [Localized.GenericTag, "Generic Tag"];

    public static IEnumerable<string> Told => Known.Select(k => $"{k.Category} — {k.What}");

    /// <summary>A tag of a category that has no template of its own begins as a tag of generic models and is given its category before anything is drawn.</summary>
    public static Document New(Autodesk.Revit.ApplicationServices.Application app, ElementId category, string at)
    {
        var own = Known.FirstOrDefault(k => (long)k.Category == category.Value).Names;
        var doc = app.NewFamilyDocument(FamilyTemplates.Named(app, own ?? AnyTag, null, at));
        return doc;
    }

    public static bool HasOwn(ElementId category) => Known.Any(k => (long)k.Category == category.Value);
}

/// <summary>
/// Makes the files of signs. Revit lets a program draw everything in such a family but a label: that is placed only by its own tool
/// in the window of the family, and no other file can come to the front while a change of the project is open. So signs are made before the
/// work on the model begins. They are kept on the disk, so that the next project gets the same ones at once.
/// </summary>
static class SignShop
{
    /// <summary>Goes up when the same description begins to give another family.</summary>
    const int Edition = 2;
    const int KeptDays = 180;

    static readonly Dictionary<string, byte[]> made = [];

    public static string Digest(Args a) => Hash($"{Edition} {a.Json.Text()}");
    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    public static string[] Types(Args a) => a.Texts("types") is { Length: > 0 } named ? named : [a.Text("name")];

    /// <summary>In another language or another build of Revit it is another file.</summary>
    static string Kept(Document project, Args a) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Archi", "signs",
        Hash($"{Digest(a)} {project.Application.VersionBuild} {project.Application.Language}") + ".rfa");

    public static byte[] File(Document project, Args a) => made.TryGetValue(Kept(project, a), out var file) ? file : throw new InvalidOperationException($"'{a.Text("name")}' was not prepared");

    /// <summary>Makes those that are not on the disk yet. Whoever looks at Revit sees their windows for a moment and gets the own file back.</summary>
    public static void Prepare(Document project, IReadOnlyList<Args> asked)
    {
        var missing = asked.Where(a =>
        {
            var kept = Kept(project, a);
            if (made.ContainsKey(kept)) return false;
            if (!System.IO.File.Exists(kept)) return true;
            made[kept] = System.IO.File.ReadAllBytes(kept);
            System.IO.File.SetLastWriteTimeUtc(kept, DateTime.UtcNow);
            return false;
        }).ToList();
        if (missing.Count == 0) return;
        var ui = new UIDocument(project).Application;
        // With no file on the screen the project comes there: the one in front cannot be closed, and that must not be a family nobody asked to see.
        var shown = ui.ActiveUIDocument?.Document ?? project;
        if (missing.Any(a => a.Has("labels")) && shown.PathName.Length == 0)
            throw new Refusal("busy", $"Revit places labels in a family only in its window, and it would not be possible to bring '{shown.Title}' back to the screen afterward: this file has never been saved yet. Save it", "document");
        var (folder, open) = (Directory.CreateTempSubdirectory("archi-"), new List<Document>());
        try
        {
            foreach (var (a, i) in missing.Select((a, i) => (a, i)))
            {
                var sign = new SignMaker(project, a);
                open.Add(sign.Doc);
                var file = sign.Make(Path.Combine(folder.CreateSubdirectory($"{i}").FullName, a.Text("name") + ".rfa"), ui);
                Keep(Kept(project, a), file);
                // The one in front cannot be closed, so each goes when the next one has come.
                foreach (var done in open.Where(d => d.IsValidObject && !d.Equals(ui.ActiveUIDocument?.Document)).ToList()) Close(done);
            }
        }
        finally
        {
            if (open.Any(d => d.IsValidObject && d.Equals(ui.ActiveUIDocument?.Document))) Screen.Front(ui, shown.PathName);
            foreach (var left in open.Where(d => d.IsValidObject && !d.Equals(ui.ActiveUIDocument?.Document)).ToList()) Close(left);
            try { folder.Delete(true); } catch (IOException) { /* The one in front is still held by Revit: Windows clears this folder by itself. */ }
        }

        void Close(Document done) { open.Remove(done); done.Close(false); }
    }

    static void Keep(string path, byte[] file)
    {
        made[path] = file;
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written aside first: another Revit may read it at this moment.
        var aside = Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.tmp");
        System.IO.File.WriteAllBytes(aside, file);
        System.IO.File.Move(aside, path, true);
        foreach (var old in folder.EnumerateFiles().Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-KeptDays))) old.Delete();
    }
}

/// <summary>Draws one sign in the document of its family.</summary>
sealed class SignMaker
{
    /// <summary>Labels are placed far from the drawing and from each other, where the tool has nothing to hold on to, and get their places afterwards.</summary>
    const double Far = 2000, Apart = 60;
    const string Tool = "ID_OBJECTS_TAG_NOTE";
    /// <summary>Controls of the window of a label, of that of a number and of the two where a shared parameter is chosen.</summary>
    const int Offered = 2003, Add = 2037, Number = 2022, Another = 2019, Taken = 2030, ByProject = 2381, Unit = 2067, Rounding = 2382, Symbol = 2384, Plus = 2698, Pick = 2586, Shared = 2461;

    sealed record Shown(string Name, string? Before, string? After, string At);
    sealed record Label(Args Asked, Shown[] Fields, (string Unit, int Decimals, bool Plus)? Number);

    readonly Args a;
    readonly Transactor transact;
    readonly ElementId category;
    readonly View view;
    readonly List<Label> labels;
    readonly Dictionary<string, FamilyParameter> seen = [];
    readonly Dictionary<string, Category> styles = [];
    readonly Dictionary<string, ElementId> letters = [];

    public Document Doc { get; }
    FamilyManager Manager => Doc.FamilyManager;

    public SignMaker(Document project, Args a)
    {
        this.a = a;
        category = Terms.Categories(project, a.Text("category"), a.Where("category")) is [var one] ? one : throw new Refusal("ambiguous", $"There are several categories '{a.Text("category")}', name it as OST_…", a.Where("category"));
        var known = SignShop.Types(a).ToHashSet();
        foreach (var list in new[] { "lines", "fills", "texts", "labels" })
            foreach (var item in a.List(list))
            {
                if (item.Texts("only").FirstOrDefault(t => !known.Contains(t)) is { } odd) throw new Refusal("bad_args", $"Type '{odd}' is not in types", item.Where("only"));
                if (list is "lines" or "fills" && item.Has("circle") == item.Has("points_mm")) throw new Refusal("bad_args", "Name either points_mm or circle", item.At);
            }
        labels = a.List("labels").Select(l => new Label(l, l.List("shows").Select(s => new Shown(Called(s.Text("param")), s.TextOr("before"), s.TextOr("after"), s.Where("param"))).ToArray(), l.Group("number") is { } n ? (LabelUtils.GetLabelForUnit(UnitOf(n)), (int)n.Number("decimals"), n.Flag("plus")) : null)).ToList();
        Doc = SignTemplates.New(project.Application, category, a.Where("category"));
        transact = new(Doc);
        view = new FilteredElementCollector(Doc).OfClass(typeof(View)).Cast<View>().First(v => !v.IsTemplate);
    }

    static string Called(string name) => Enum.TryParse<BuiltInParameter>(name, out var known) ? LabelUtils.GetLabelFor(known) : name;

    static ForgeTypeId UnitOf(Args number) => new[] { SpecTypeId.Length, SpecTypeId.Area, SpecTypeId.Volume, SpecTypeId.Slope, SpecTypeId.Angle, SpecTypeId.Mass }.Select(s => Measure.UnitOf(s, number.Text("unit"))).FirstOrDefault(u => u is not null)
        ?? throw new Refusal("bad_args", $"There is no unit '{number.Text("unit")}'", number.Where("unit"));

    public byte[] Make(string path, UIApplication ui)
    {
        transact.Do("Archi: symbol", a.At, () => { Draw(); return 0; });
        var over = new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 };
        Doc.SaveAs(path, over);
        if (labels.Count > 0)
        {
            // Only a file that lies on the disk can be brought to the front.
            var front = Screen.Front(ui, path);
            Place(front);
        }
        Doc.SaveAs(path, over);
        // Revit holds the file while it is open, but lets it be read.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    void Draw()
    {
        if (!SignTemplates.HasOwn(category)) Doc.OwnerFamily.FamilyCategory = Category.GetCategory(Doc, category);
        // The template explains itself in a note and shows how the line of an axis comes to its head.
        foreach (var e in new FilteredElementCollector(Doc, view.Id).ToElements().Where(e => e is TextNote or CurveElement or Dimension).Select(e => e.Id).ToList())
        {
            if (Doc.GetElement(e) is not { } there) continue;
            // The four lines round the paper of a title block stay for good, but the size of a sheet is measured by what is seen.
            if (DocumentValidation.CanDeleteElement(Doc, e)) Doc.Delete(e);
            else there.Set(BuiltInParameter.IS_VISIBLE_PARAM, 0, a.At);
        }
        // Letters of a section head stay upright at both ends of the section and keep to the point halfway between the end and the free plane of the
        // template, so the plane goes where that point is the place of the letters.
        if (category.Value == (long)BuiltInCategory.OST_SectionHeads && a.List("labels").Concat(a.List("texts")).FirstOrDefault() is { } first && first.Point("at_mm").X is var off && off < -0.5)
            foreach (var p in new FilteredElementCollector(Doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().Where(p => !p.Pinned && Math.Abs(p.BubbleEnd.X - p.FreeEnd.X) < 1e-6).ToList())
                ElementTransformUtils.MoveElement(Doc, p.Id, new XYZ(2 * off.Ft() - p.BubbleEnd.X, 0, 0));
        foreach (var s in a.List("styles"))
        {
            var sub = Doc.Settings.Categories.NewSubcategory(Doc.OwnerFamily.FamilyCategory, s.Text("name"));
            sub.SetLineWeight((int)s.Number("weight"), GraphicsStyleType.Projection);
            styles[s.Text("name")] = sub;
        }
        foreach (var type in SignShop.Types(a)) Manager.NewType(type);
        foreach (var line in a.List("lines"))
            foreach (var curve in Curves(line))
            {
                var made = Doc.FamilyCreate.NewDetailCurve(view, curve);
                if (line.Has("style")) made.LineStyle = Style(line).GetGraphicsStyle(GraphicsStyleType.Projection);
                Show(made, line);
            }
        foreach (var fill in a.List("fills")) Show(FilledRegion.Create(Doc, Black(), view.Id, [CurveLoop.Create(Curves(fill, true).ToList())]), fill);
        foreach (var text in a.List("texts"))
        {
            var options = new TextNoteOptions(Letters(text, Doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)))
            {
                HorizontalAlignment = Across(text), VerticalAlignment = Up(text), Rotation = text.Number("angle_deg") * Math.PI / 180, KeepRotatedTextReadable = false,
            };
            Show(TextNote.Create(Doc, view.Id, Plan.At(text.Point("at_mm")), text.Text("text"), options), text);
        }
    }

    static HorizontalTextAlignment Across(Args t) => t.Text("align") switch { "left" => HorizontalTextAlignment.Left, "right" => HorizontalTextAlignment.Right, _ => HorizontalTextAlignment.Center };
    static VerticalTextAlignment Up(Args t) => t.Text("valign") switch { "top" => VerticalTextAlignment.Top, "bottom" => VerticalTextAlignment.Bottom, _ => VerticalTextAlignment.Middle };

    static IEnumerable<Curve> Curves(Args item, bool closed = false)
    {
        if (item.Group("circle") is { } c)
        {
            var (centre, r) = (Plan.At(c.Point("at_mm")), c.Number("diameter_mm").Ft() / 2);
            return closed ? [Arc.Create(centre, r, 0, Math.PI, XYZ.BasisX, XYZ.BasisY), Arc.Create(centre, r, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)] : [Arc.Create(centre, r, 0, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)];
        }
        var p = item.Corners("points_mm");
        if (closed || item.Flag("closed")) p = [.. p, p[0]];
        if (p.Zip(p.Skip(1)).Any(s => s.First.DistanceTo(s.Second).Mm() < 0.8)) throw new Refusal("bad_args", "Points are closer than 0.8 mm to each other: Revit does not draw such a short line", item.Where("points_mm"));
        return p.Zip(p.Skip(1), (from, to) => (Curve)Line.CreateBound(from, to));
    }

    Category Style(Args line)
    {
        var name = line.Text("style");
        return styles.TryGetValue(name, out var own) ? own : Enum.TryParse<BuiltInCategory>(name, out var known) && Doc.OwnerFamily.FamilyCategory.SubCategories.Cast<Category>().FirstOrDefault(c => c.BuiltInCategory == known) is { } there ? there
            : throw new Refusal("not_found", $"Style '{name}' is neither in styles nor among the built-in ones of this category", line.Where("style"));
    }

    ElementId Black()
    {
        const string Name = "Archi solid";
        var all = new FilteredElementCollector(Doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
        if (all.FirstOrDefault(t => t.Name == Name) is { } there) return there.Id;
        var made = (FilledRegionType)all[0].Duplicate(Name);
        made.ForegroundPatternId = new FilteredElementCollector(Doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().First(p => p.GetFillPattern().IsSolidFill).Id;
        made.ForegroundPatternColor = new Color(0, 0, 0);
        made.LineWeight = 1;
        return made.Id;
    }

    /// <summary>The type of a text or of a label with these letters. Each of the two has types of its own.</summary>
    ElementId Letters(Args t, ElementId like)
    {
        var sample = (ElementType)Doc.GetElement(like);
        var name = string.Join(" ", new[] { $"{t.Number("height_mm")} mm", t.Number("narrow") is var n && n != 1 ? $"× {n}" : "", t.Flag("bold") ? "bold" : "", t.Flag("italic") ? "italic" : "", t.Flag("underline") ? "underlined" : "" }.Where(w => w != ""));
        var key = $"{sample.GetType().Name} {name}";
        if (letters.TryGetValue(key, out var there)) return there;
        var made = sample.Duplicate($"Archi {name}");
        made.Set(BuiltInParameter.TEXT_SIZE, t.Number("height_mm").Ft(), t.At);
        if (a.Has("font")) made.Set(BuiltInParameter.TEXT_FONT, a.Text("font"), a.Where("font"));
        made.Set(BuiltInParameter.TEXT_WIDTH_SCALE, t.Number("narrow"), t.At);
        foreach (var (p, on) in new[] { (BuiltInParameter.TEXT_STYLE_BOLD, t.Flag("bold")), (BuiltInParameter.TEXT_STYLE_ITALIC, t.Flag("italic")), (BuiltInParameter.TEXT_STYLE_UNDERLINE, t.Flag("underline")), (BuiltInParameter.TEXT_BACKGROUND, true), (BuiltInParameter.TEXT_BOX_VISIBILITY, false) })
            made.Set(p, on ? 1 : 0, t.At);
        return letters[key] = made.Id;
    }

    /// <summary>What is seen in some types only gets a switch, one for all that is seen in the same ones.</summary>
    void Show(Element made, Args item)
    {
        var only = item.Texts("only");
        if (only.Length == 0) return;
        var name = string.Join(", ", only.Order(StringComparer.CurrentCulture));
        if (!seen.TryGetValue(name, out var on))
        {
            seen[name] = on = Manager.AddParameter($"Visible in {name}", GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, false);
            foreach (FamilyType type in Manager.Types)
            {
                Manager.CurrentType = type;
                Manager.Set(on, only.Contains(type.Name) ? 1 : 0);
            }
        }
        Manager.AssociateElementParameterToFamilyParameter(made.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM), on);
    }

    List<TextElement> Labels() => new FilteredElementCollector(Doc).OfClass(typeof(TextElement)).Cast<TextElement>().Where(t => t is not TextNote).OrderBy(t => t.Id.Value).ToList();

    void Place(UIDocument front)
    {
        var shared = a.List("shared");
        void Click() => Tools.In(null, Doc, ui => Tools.Click(ui, Tool, a.At, labels.Select((l, i) => (new XYZ((Far + Apart * i).Ft(), Far.Ft(), 0), (Action<Window>)(w => Fill(w, l))))));
        if (shared.Length == 0) Click();
        else ParameterKind.InTemporary(Doc, group =>
        {
            foreach (var s in shared) group.Definitions.Create(new ExternalDefinitionCreationOptions(s.Text("name"), SpecTypeId.String.Text) { GUID = Guid.TryParse(s.Text("id"), out var id) ? id : throw new Refusal("bad_args", "A GUID is needed", s.Where("id")) });
            Click();
        });
        var made = Labels();
        if (made.Count != labels.Count) throw new Refusal("revit_refused", $"Revit placed {made.Count} labels instead of {labels.Count}. Everything was undone, the model is as before", a.At);
        transact.Do("Archi: labels", a.At, () =>
        {
            foreach (var (label, asked) in made.Zip(labels)) Settle(label, asked.Asked);
            Doc.Regenerate();
            foreach (var (label, asked) in made.Zip(labels))
                if (label.Coord.DistanceTo(Plan.At(asked.Asked.Point("at_mm"))).Mm() > 0.01) throw new Refusal("mismatch", $"Label '{string.Join(", ", asked.Fields.Select(f => f.Name))}' landed in the wrong place", asked.Asked.At);
            return 0;
        });
    }

    void Settle(TextElement label, Args t)
    {
        label.ChangeTypeId(Letters(t, label.GetTypeId()));
        (label.HorizontalAlignment, label.VerticalAlignment, label.Width) = (Across(t), Up(t), t.Number("width_mm").Ft());
        var at = Plan.At(t.Point("at_mm"));
        label.Coord = at;
        if (t.Number("angle_deg") is var turn && turn != 0) ElementTransformUtils.RotateElement(Doc, label.Id, Line.CreateUnbound(at, XYZ.BasisZ), turn * Math.PI / 180);
        Show(label, t);
    }

    /// <summary>Done by another thread while Revit waits in the window, so nothing here may ask Revit's API.</summary>
    void Fill(Window w, Label label)
    {
        foreach (var field in label.Fields)
        {
            var name = field.Name;
            if (!w.Lines(Offered).Contains(name) && a.List("shared").Any(s => s.Text("name") == name))
            {
                if (!w.Enabled(Another)) throw new Refusal("not_supported", $"'{name}': such a tag does not show shared parameters, Revit itself forbids it. It shows: {string.Join("; ", w.Lines(Offered).Distinct())}", field.At);
                w.Further(Another);
                w.Further(Pick);
                w.Choose(Shared, l => l == name);
                w.Accept();
                w.Accept();
            }
            var offered = w.Lines(Offered);
            if (!offered.Contains(name)) throw new Refusal("not_found", $"Such a tag does not show '{name}'{Work.Like(offered, name)}. It shows: {string.Join("; ", offered.Distinct())}", field.At);
            w.Choose(Offered, l => l == name);
            w.Press(Add);
            if (label.Number is not var (unit, decimals, plus)) continue;
            w.Further(Number);
            w.Check(ByProject, false);
            w.Choose(Unit, l => l == unit);
            // '3 decimal places': whatever the language, the number comes first.
            w.Choose(Rounding, l => l.StartsWith($"{decimals} ", StringComparison.Ordinal));
            var none = w.Lines(Symbol)[0];
            w.Choose(Symbol, l => l == none);
            w.Check(Plus, plus);
            w.Accept();
        }
        if (label.Fields.Any(f => f.Before is not null || f.After is not null)) Around(w, label.Fields);
        w.Accept();
    }

    /// <summary>
    /// The table of what a label shows has four columns that open: the spaces before a value, the text before it, a sample and the text
    /// after it. The first row has no spaces. Where they are can only be told by clicking, for that goes by the size of letters on the screen.
    /// </summary>
    static void Around(Window w, Shown[] fields)
    {
        const int Step = 4;
        var (wide, high) = w.Size(Taken);
        var rows = new List<Window.Area>();
        for (int y = Step; y < high && rows.Count < fields.Length; y += Step)
            if (w.Cell(Taken, wide * 2 / 3, y) is var (place, _) && (rows.Count == 0 || place.Top > rows[^1].Top)) rows.Add(place);
        if (rows.Count < fields.Length) throw new InvalidOperationException("the label table did not open");
        foreach (var (field, sample) in fields.Zip(rows))
        {
            if (field.Before is { } before)
            {
                // Spaces at the front of a text are dropped by the window: they have a column of their own.
                var (place, text) = (Beside(sample, -1), before.TrimStart());
                if (text.Length > 0) w.Write(Taken, text);
                if (sample != rows[0])
                {
                    Beside(place, -1);
                    w.Write(Taken, $"{before.Length - text.Length}");
                }
            }
            if (field.After is not { } after) continue;
            Beside(sample, 1);
            w.Write(Taken, after);
        }

        Window.Area Beside(Window.Area cell, int way)
        {
            for (int x = way < 0 ? cell.Left - Step : cell.Right + Step; x > 0 && x < wide; x += way * Step)
                if (w.Cell(Taken, x, (cell.Top + cell.Bottom) / 2) is var (place, _) && (way < 0 ? place.Right <= cell.Left + 1 : place.Left >= cell.Right - 1)) return place;
            throw new InvalidOperationException("the label table lacks the needed column");
        }
    }
}
