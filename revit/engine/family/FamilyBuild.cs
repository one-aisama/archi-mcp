using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The files Revit begins a family from. What they are called depends on the language of Revit.</summary>
static class FamilyTemplates
{
    /// <summary>What only goes along the path of a body in another family.</summary>
    public const string Section = "section";
    public static readonly string[] Placings = ["by_itself", "in_wall", "on_face", "on_line", "on_floor", "on_ceiling", "on_roof", "adaptive"];

    static readonly (string Placing, BuiltInCategory? Only, string[] Names)[] Known =
    [
        ("in_wall", BuiltInCategory.OST_Windows, [Localized.Window, "Window"]), ("in_wall", BuiltInCategory.OST_Doors, [Localized.Door, "Door"]), ("in_wall", null, [Localized.WallBased, "Generic Model wall based"]),
        ("by_itself", null, [Localized.GenericModel, "Generic Model"]), ("on_face", null, [Localized.FaceBased, "Generic Model face based"]), ("on_line", null, [Localized.LineBased, "Generic Model line based"]),
        ("adaptive", null, [Localized.Adaptive, "Generic Model Adaptive"]), (Section, null, [Localized.Profile, "Profile"]), ("on_floor", null, [Localized.FloorBased, "Generic Model floor based"]), ("on_ceiling", null, [Localized.CeilingBased, "Generic Model ceiling based"]), ("on_roof", null, [Localized.RoofBased, "Generic Model roof based"]),
    ];

    public static string Usual(ElementId? category) => category?.Value is (long)BuiltInCategory.OST_Windows or (long)BuiltInCategory.OST_Doors ? "in_wall" : "by_itself";

    /// <param name="asked">A file to begin from instead of the usual one.</param>
    public static string Find(Autodesk.Revit.ApplicationServices.Application app, string placing, ElementId? category, string? asked = null, string at = "") =>
        Named(app, Known.First(k => k.Placing == placing && (k.Only is null || (long)k.Only == category?.Value)).Names, asked, at);

    /// <param name="usual">What the file is called in different languages, without the words about metres.</param>
    public static string Named(Autodesk.Revit.ApplicationServices.Application app, string[] usual, string? asked, string at)
    {
        if (asked is not null && Path.IsPathFullyQualified(asked)) return File.Exists(asked) ? asked : throw new Refusal("not_found", $"There is no file {asked}", at);
        var folders = new[] { app.FamilyTemplatePath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", $"RVT {app.VersionNumber}", "Family Templates") };
        var files = folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.rft", SearchOption.AllDirectories)).ToList();
        static string Plain(string path) => Path.GetFileNameWithoutExtension(path).Replace(Localized.Metric, "").Replace("Metric ", "");
        string[] names = asked is not null ? [Plain(asked)] : usual;
        return names.Select(n => files.FirstOrDefault(f => Work.Same(Plain(f), n))).FirstOrDefault(f => f is not null)
            ?? throw new Refusal("not_found", $"Template '{names[0]}' is not in any of the folders: {string.Join("; ", folders.Where(f => !string.IsNullOrEmpty(f)))}{Work.Like(files.Select(Plain).Distinct(), names[0])}. Name template: an .rft file", at);
    }
}

/// <summary>What bodies measure together. Two that are the same whichever way their faces are cut have all of it equal.</summary>
/// <param name="Blur">How far aside the middle may come out though the body stands where it must.</param>
/// <param name="Slack">By what share the volume and the surface may differ: a round shaft of 400 mm and 6.85 m came out by 0.00024 other than drawn anew.</param>
readonly record struct Weighed(double Volume, double Area, XYZ Middle, double Blur, double Slack)
{
    public static Weighed Of(IEnumerable<Solid> solids)
    {
        var all = solids.Where(s => s.Volume > 1e-9).Select(One).ToList();
        double volume = all.Sum(s => s.Volume);
        return new(volume, all.Sum(s => s.Area), volume == 0 ? XYZ.Zero : all.Aggregate(XYZ.Zero, (sum, s) => sum + s.Middle * s.Volume) / volume, all.Select(s => s.Blur).DefaultIfEmpty().Max(), all.Select(s => s.Slack).DefaultIfEmpty(1e-4).Max());
    }

    /// <summary>
    /// Revit counts what is round by flats that are never smaller than so much: a knob of 30 mm came out with its middle 0.26 mm aside.
    /// So each is measured as large as a house, and at zero. The middle of a thin pipe still comes out as the difference of two thick rods:
    /// of one 108 x 3 and 6 m long it was 5.7 mm aside, with the volume true to 0.00006.
    /// </summary>
    static Weighed One(Solid s)
    {
        var box = s.GetBoundingBox();
        var near = box.Transform.OfPoint((box.Min + box.Max) / 2);
        double reach = box.Min.DistanceTo(box.Max), by = Math.Max(1, 300 / reach);
        var large = SolidUtils.CreateTransformed(s, Transform.Identity.ScaleBasis(by).Multiply(Transform.CreateTranslation(-near)));
        double round = s.Faces.Cast<Face>().Where(f => f is not PlanarFace).Sum(f => f.Area);
        return new(large.Volume / Math.Pow(by, 3), large.SurfaceArea / Math.Pow(by, 2), near + large.ComputeCentroid() / by, Math.Clamp(4e-6 * round * round / s.Volume, 1e-4 * reach, 2e-3 * reach), 1e-4 + 3e-4 * round / s.SurfaceArea);
    }

    /// <summary>How another one differs, in words, or null.</summary>
    public string? Unlike(Weighed got)
    {
        double slack = Slack;
        bool Near(double a, double b) => Math.Abs(a - b) <= Math.Max(1e-6, slack * Math.Abs(a));
        if (!Near(Volume, got.Volume)) return got.Volume == 0 ? "is gone" : $"has a volume of {Cubes(got.Volume)} m³ but must have {Cubes(Volume)}";
        if (Middle.DistanceTo(got.Middle).Mm() > Math.Max(0.1, Blur.Mm())) return $"is out of place: its middle is at {Say(got.Middle)} but must be at {Say(Middle)}";
        return Near(Area, got.Area) ? null : "has a different shape: the volume is the same but the surface is not";
    }
    public static double Cubes(double volume) => Math.Round(UnitUtils.ConvertFromInternalUnits(volume, UnitTypeId.CubicMeters), 6);
    static string Say(XYZ p) => $"[{p.X.Mm():0.##}, {p.Y.Mm():0.##}, {p.Z.Mm():0.##}]";
}

/// <summary>A family made by its description or changed, tried and closed: the file, and the description to measure instances by.</summary>
/// <param name="Types">The types it was tried at.</param>
/// <param name="Known">Every body of it is described, so an instance can be measured against that.</param>
/// <param name="Wall">How thick the wall is that it was drawn in, mm.</param>
sealed record FamilyBuilt(byte[] File, FamilyDesign Design, string? Placing, List<string> Types, JsonObject Told, bool Known, double Wall);

/// <summary>Makes a family by its description in a document of its own, or changes one that is there, and tries it at every size before giving it out.</summary>
sealed class FamilyBuild
{
    /// <summary>A family with more types than this is tried at so many of them.</summary>
    const int MostTried = 12;

    readonly Document doc;
    readonly Transactor transact;
    readonly FamilyParameters parameters;
    readonly FamilyFrame frame;
    readonly FamilyDesign design;
    readonly List<(string Name, Dictionary<string, JsonNode> Values, string At)> types;
    /// <summary>All bodies there are, and which of them are drawn here.</summary>
    readonly Dictionary<string, ElementId> made = [];
    readonly HashSet<string> fresh = [];
    /// <summary>Bodies from before with other cuts in them now.</summary>
    readonly HashSet<string> recut = [];
    /// <summary>What the bodies drawn anew were joined with: cuts that this description may not reach, and other solids.</summary>
    readonly Dictionary<string, List<ElementId>> with = [];
    /// <summary>Lines and holes in the wall drawn here: what each is, where it has to go, and what it was made of.</summary>
    readonly List<(string What, string At, Facing On, Func<FamilyShapes, IEnumerable<Curve>> Must, List<ElementId> Lines)> lines = [];
    /// <summary>How the bodies stood before anything was drawn, by the type and the name.</summary>
    readonly Dictionary<(string, string), Weighed> before = [];
    readonly FamilyReader? reader;
    FamilyManager Manager => doc.FamilyManager;

    public static FamilyBuilt Make(Document project, Args a)
    {
        var (app, name) = (project.Application, a.Text("name"));
        var category = a.Has("category") ? Terms.Categories(project, a.Text("category"), a.Where("category")) is [var one] ? one : throw new Refusal("ambiguous", $"There are several categories '{a.Text("category")}'", a.Where("category")) : null;
        var placing = a.TextOr("placing") ?? FamilyTemplates.Usual(category);
        return Done(app.NewFamilyDocument(FamilyTemplates.Find(app, placing, category, a.TextOr("template"), a.Where("template"))), name, doc => new(doc, a, name, category), placing);
    }

    /// <param name="own">The document of the family itself.</param>
    /// <param name="only">What its type is called in the project when it has none of its own.</param>
    public static FamilyBuilt Change(Document own, Args a, string name, string only) => Done(own, name, doc => new(doc, a, only), null);

    static FamilyBuilt Done(Document doc, string name, Func<Document, FamilyBuild> begin, string? placing)
    {
        try
        {
            var build = begin(doc);
            var told = build.Try();
            placing ??= build.frame.Wall is not null ? "in_wall" : doc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR)?.AsInteger() switch { 2 => "on_floor", 3 => "on_ceiling", 4 => "on_roof", _ => null };
            var (known, wall) = (build.reader?.Whole ?? true, build.frame.Wall?.Width.Mm() ?? 0);
            return new(Save(doc, name), build.design, placing, build.types.Select(t => t.Name).ToList(), told, known, wall);
        }
        finally { if (doc.IsValidObject) doc.Close(false); }
    }

    public static byte[] Save(Document doc, string name)
    {
        var folder = Directory.CreateTempSubdirectory("archi-");
        try
        {
            var path = Path.Combine(folder.FullName, name + ".rfa");
            doc.SaveAs(path);
            doc.Close(false);
            return File.ReadAllBytes(path);
        }
        finally { folder.Delete(true); }
    }

    FamilyBuild(Document doc, Args a, string name, ElementId? category)
    {
        (this.doc, transact, parameters) = (doc, new Transactor(doc), new FamilyParameters(doc));
        Do("Family: start", a.At, () =>
        {
            if (category is not null && doc.OwnerFamily.FamilyCategoryId != category)
            {
                try { doc.OwnerFamily.FamilyCategoryId = category; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { throw new Refusal("not_supported", $"Revit does not give a family with this placing method the category '{a.Text("category")}'", a.Where("category")); }
            }
            // Without a type no parameter takes a value.
            if (Manager.CurrentType is null) Manager.NewType(name);
            Bare(a);
            Widen(a);
            Turns();
        });
        frame = new FamilyFrame(doc, parameters);
        design = new FamilyDesign(a, parameters.There(), frame);
        if (design.Points.Count > 0 != BetweenPoints.Is(doc)) throw new Refusal("bad_args", design.Points.Count > 0 ? "points is only for placing adaptive" : "placing adaptive needs points: the points by which it is placed", a.Where("points"));
        types = design.Types.Count > 0 ? design.Types : [(name, [], a.At)];
        Do("Family: parameters", a.Where("params"), () =>
        {
            foreach (var p in design.Params.Where(p => p.At != "")) parameters.Add(p);
            for (int i = 0; i < types.Count; i++)
            {
                if (i > 0) Manager.NewType(types[i].Name); else if (Manager.CurrentType.Name != types[i].Name) Manager.RenameCurrentType(types[i].Name);
                foreach (var p in design.Params.Where(p => p.IsFree && (p.At != "" || types[i].Values.ContainsKey(p.Name)))) if ((types[i].Values.GetValueOrDefault(p.Name) ?? p.Value) is { } value) parameters.Set(p, value);
            }
            foreach (var p in design.Formulas.Where(p => p.At != "")) parameters.Formula(p.Name, p.Formula!, p.At + ".formula");
            Use(types[0].Name);
        });
        fresh.UnionWith(design.Bodies.Select(b => b.Name));
        Draw(a.At);
    }

    /// <summary>A part of another family as a family of its own.</summary>
    FamilyBuild(Document doc, FamilyDesign part, string at)
    {
        (this.doc, transact, parameters, design, types) = (doc, new Transactor(doc), new FamilyParameters(doc), part, [("Standard", [], at)]);
        Do("Family inside a family", at, () =>
        {
            if (Manager.CurrentType is null) Manager.NewType(types[0].Name);
            foreach (var p in part.Params) { parameters.Add(p); if (p.Value is { } value) parameters.Set(p, value); }
        });
        frame = new FamilyFrame(doc, parameters);
        fresh.UnionWith(part.Bodies.Select(b => b.Name));
        Draw(at, part.Bodies.Count > 0);
    }

    /// <summary>Copies in a row, and a section carried along a path, go on following the parameters only when each is a family inside this one.</summary>
    byte[] Nest(FamilyDesign part, string at)
    {
        var app = doc.Application;
        var inner = app.NewFamilyDocument(FamilyTemplates.Find(app, part.Bodies.Count > 0 ? "by_itself" : FamilyTemplates.Section, null));
        try
        {
            _ = new FamilyBuild(inner, part, at);
            return Save(inner, "part");
        }
        finally { if (inner.IsValidObject) inner.Close(false); }
    }

    // ------------------------------------------------------------ change

    /// <summary>Changes a family. What the request does not name stays as it is.</summary>
    FamilyBuild(Document doc, Args a, string only)
    {
        (this.doc, transact, parameters) = (doc, new Transactor(doc), new FamilyParameters(doc));
        var asked = new FamilyDesign(Args.Of(FamilyDesign.Fields, Part(a.Json, "params", "types"), a.At), parameters.There(), null);
        Do("Family: parameters", a.Where("params"), () =>
        {
            if (string.IsNullOrWhiteSpace(Manager.CurrentType?.Name)) Manager.NewType(only);
            // Their names must not shift when one of them goes.
            foreach (var (body, form) in FamilyForms.Of(doc)) if (Note.Read(form)?["body"] is null) Note.Write(form, new() { ["body"] = body });
            foreach (var (gone, i) in a.Texts("remove").Select((n, i) => (n, i))) Remove(gone, $"{a.Where("remove")}[{i}]");
            Retell(asked, a.List("params").Where(p => p.Has("value")).Select(p => p.Text("name")).ToHashSet());
            Widen(a);
        });
        reader = new FamilyReader(doc);
        frame = new FamilyFrame(doc, parameters, reader.Rules);
        foreach (var (body, form) in FamilyForms.Of(doc)) made[body] = form.Id;
        foreach (var (body, (element, _)) in FamilyForms.Composed(doc)) made[body] = element.Id;
        design = new FamilyDesign(Whole(a, out var again, out var looks), parameters.There(), frame);
        foreach (var t in design.Types) foreach (var (counted, value) in Facts(t.Values, TypeOf(t.Name))) t.Values[counted] = value;
        types = Tried(asked);
        fresh.UnionWith(again);

        foreach (var t in types)
        {
            Do($"Family: type '{t.Name}'", a.At, () => Use(t.Name));
            foreach (var body in made.Keys.Where(b => !fresh.Contains(b) && IsSolid(b))) before[(t.Name, body)] = Weigh(body);
        }
        Do("Family: previous bodies", a.At, () =>
        {
            Use(types[0].Name);
            foreach (var body in fresh.Where(made.ContainsKey).ToList()) { with[body] = Joined(made[body]); Drop(doc.GetElement(made[body])); made.Remove(body); }
            if (a.Has("connectors")) doc.Delete(new FilteredElementCollector(doc).OfClass(typeof(ConnectorElement)).ToElementIds());
            if (a.Has("lines")) doc.Delete(FamilyForms.Lines(doc).Select(c => c.Id).ToList());
        });
        var maker = Draw(a.At);
        foreach (var b in looks)
            Do($"Family: visibility of body '{b.Text("name")}'", b.At, () =>
            {
                var form = (GenericForm)doc.GetElement(made[b.Text("name")]);
                maker.Look(form, design.LooksOf(b));
                if (Note.Read(form) is { } note && note.ContainsKey("asked")) Note.Write(form, new() { ["body"] = b.Text("name"), ["asked"] = design.Bodies.First(x => x.Name == b.Text("name")).Asked.DeepClone() });
            });
        Do("Family: extra parameters", a.At, parameters.Tidy);
    }

    /// <summary>Makes the wall that the family is drawn in as thick as asked.</summary>
    void Widen(Args a)
    {
        if (!a.Has("wall_mm")) return;
        var wall = FamilyFrame.WallOf(doc) ?? throw new Refusal("bad_args", "wall_mm is only for a family that is placed in a wall", a.Where("wall_mm"));
        FamilyFrame.Thicken(wall, a.Number("wall_mm") - wall.Width.Mm());
    }

    static JsonObject Part(JsonObject whole, params string[] names)
    {
        var part = new JsonObject();
        foreach (var n in names) if (whole[n] is { } value) part[n] = value.DeepClone();
        return part;
    }

    /// <summary>Gives parameters and types what is asked. A value of a parameter goes to all types, but for those that are told another.</summary>
    void Retell(FamilyDesign asked, HashSet<string> valued)
    {
        var current = Manager.CurrentType.Name;
        foreach (var p in asked.Params.Where(p => p.At != "")) parameters.Add(p);
        foreach (var t in asked.Types.Where(t => TypeOf(t.Name) is null)) { Use(current); Manager.NewType(t.Name); }
        foreach (var type in Named.Select(t => t.Name).ToList())
        {
            var own = asked.Types.FirstOrDefault(t => t.Name == type).Values ?? [];
            var values = asked.Params.Where(p => own.ContainsKey(p.Name) || valued.Contains(p.Name)).ToList();
            if (values.Count == 0) continue;
            Use(type);
            foreach (var p in values) parameters.Set(p, own.GetValueOrDefault(p.Name) ?? p.Value!);
        }
        foreach (var p in asked.Formulas.Where(p => p.At != "")) parameters.Formula(p.Name, p.Formula!, p.At + ".formula");
        Use(current);
    }

    void Remove(string name, string at)
    {
        var forms = FamilyForms.Of(doc);
        var plane = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).FirstOrDefault(p => p.Name == name);
        var inside = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().ToLookup(FamilyForms.Called, i => i.Id);
        var what = new List<(string Sort, Action Go)>();
        if (parameters.Has(name)) what.Add(("parameter", () => parameters.Remove(name, at)));
        if (forms.TryGetValue(name, out var form)) what.Add(("body", () => Drop(form)));
        else if (FamilyForms.Composed(doc).TryGetValue(name, out var row)) what.Add(("body", () => Drop(row.Element)));
        if (inside.Contains(name)) what.Add(("nested family", () => doc.Delete(inside[name].ToList())));
        if (plane is not null) what.Add(("plane", () =>
        {
            if (doc.Delete(plane.Id).Select(i => forms.FirstOrDefault(f => f.Value.IsValidObject is false || f.Value.Id == i).Key).FirstOrDefault(n => n is not null) is { } on) throw new Refusal("bad_args", $"Plane '{name}' cannot be removed: body '{on}' stands on it", at);
        }));
        if (TypeOf(name) is not null) what.Add(("type", () =>
        {
            if (Named.Count() == 1) throw new Refusal("bad_args", $"'{name}' is the only type, a family cannot exist without one", at);
            Use(name);
            Manager.DeleteCurrentType();
        }));
        if (what.Count == 1) { what[0].Go(); return; }
        throw what.Count > 1 ? new Refusal("ambiguous", $"'{name}' is both a {string.Join(", and a ", what.Select(w => w.Sort))}. Rename one of them in Revit", at)
            : new Refusal("not_found", $"There is no '{name}' in the family: no body, parameter, type, plane or nested family{Work.Like(forms.Keys.Concat(parameters.There().Select(p => p.Name)).Concat(inside.Select(g => g.Key)), name)}", at);
    }

    /// <summary>Takes a body away. Those it was cut from, or that were cut by it, are other than before.</summary>
    void Drop(Element form)
    {
        if (form is not Family && Joined(form.Id) is { Count: > 0 } others) recut.UnionWith(FamilyForms.Of(doc).Where(f => others.Contains(f.Value.Id)).Select(f => f.Key));
        doc.Delete(form.Id);
    }

    /// <summary>Everything else in what this body makes together with its cuts, and maybe with other solids.</summary>
    List<ElementId> Joined(ElementId form) => doc.GetElement(form) is CombinableElement one ? one.Combinations.Cast<GeomCombination>().SelectMany(c => c.AllMembers.Cast<Element>()).Select(e => e.Id).Where(i => i != form).Distinct().ToList() : [];
    /// <summary>It is one with another solid, so what of the two is whose cannot be told.</summary>
    bool Merged(string body) => Joined(made[body]).Any(i => doc.GetElement(i) is GenericForm { IsSolid: true });

    /// <summary>
    /// The whole family as it is to be. What is asked goes first, so that its places in the request stay, and the rest follows
    /// as it was read.
    /// </summary>
    /// <param name="again">Bodies to be drawn.</param>
    /// <param name="looks">Bodies that only get another look.</param>
    Args Whole(Args a, out HashSet<string> again, out List<Args> looks)
    {
        if (a.Has("points")) throw new Refusal("not_supported", "The points of an existing family cannot be changed: make a new one", a.Where("points"));
        var whole = Part(a.Json, "planes", "openings", "lines", "connectors");
        if (reader!.Told["points"] is { } points) whole["points"] = points.DeepClone();
        var told = (reader.Told["bodies"] as JsonArray ?? []).Cast<JsonObject>().ToDictionary(b => b["name"]!.GetValue<string>());
        (again, looks) = ([], []);
        var bodies = new JsonArray();
        foreach (var b in a.List("bodies"))
        {
            var name = b.Text("name");
            var was = told.GetValueOrDefault(name);
            if (was is null && Untold(name) is { } why && b.Json.Any(p => !FamilyDesign.Seeing.Contains(p.Key)) && !b.Has("shape")) throw new Refusal("not_supported", $"Body '{name}' cannot be read into this description ({why}). It can be removed, given another material and visibility, or described anew in full, with shape", b.At);
            // A body in a row has its looks inside, so it is drawn again for them.
            if ((was is not null || made.ContainsKey(name)) && was?.ContainsKey("repeat") != true && b.Json.All(p => FamilyDesign.Seeing.Contains(p.Key))) looks.Add(b); else again.Add(name);
            if (Over(was, b.Json) is { } now && (was is not null || again.Contains(name))) bodies.Add((JsonNode)now);
            told.Remove(name);
        }
        foreach (var b in told.Values) bodies.Add((JsonNode)b.DeepClone());
        whole["bodies"] = bodies;
        // A place for a pipe goes away with its body.
        var redrawn = again;
        if (!a.Has("connectors") && (reader.Told["connectors"] as JsonArray)?.Where(c => redrawn.Contains(c!["body"]!.GetValue<string>())).Select(c => c!.DeepClone()).ToArray() is { Length: > 0 } ports) whole["connectors"] = new JsonArray(ports);
        var free = parameters.There().Where(p => p.IsFree && (p.Counts || p.IsText || p.IsMaterial)).ToList();
        whole["types"] = new JsonArray(Named.Select(t =>
        {
            var values = new JsonObject();
            foreach (var p in free) if (parameters.Value(parameters[p.Name], t) is { } value) values[p.Name] = value.DeepClone();
            return (JsonNode)new JsonObject { ["name"] = t.Name, ["values"] = values };
        }).ToArray());
        return Args.Of(FamilyDesign.Fields, whole, a.At);

        string? Untold(string name) => made.ContainsKey(name) ? reader.Beyond.FirstOrDefault(b => b.StartsWith($"body '{name}': "))?[$"body '{name}': ".Length..] ?? "made of several parts" : null;
    }

    /// <summary>A body as it was with what is asked put over it. Of another shape only its looks stay.</summary>
    static JsonObject Over(JsonObject? was, JsonObject asked)
    {
        var now = (JsonObject?)was?.DeepClone() ?? [];
        static string Shape(JsonObject b) => b["shape"]?.GetValue<string>() ?? "box";
        if (asked.ContainsKey("shape") && Shape(asked) != Shape(now) || Shape(now) == "box" && (asked.ContainsKey("outline") || asked.ContainsKey("circle")))
            foreach (var field in now.Select(p => p.Key).Where(k => !FamilyDesign.Seeing.Contains(k)).ToList()) now.Remove(field);
        foreach (var (one, other) in new[] { ("outline", "circle"), ("end_outline", "end_circle") }) { if (asked.ContainsKey(one)) now.Remove(other); if (asked.ContainsKey(other)) now.Remove(one); }
        foreach (var (field, value) in asked) now[field] = value?.DeepClone();
        if (now["cut"]?.GetValue<bool>() == true) foreach (var field in FamilyDesign.Seeing.Where(f => f != "name")) now.Remove(field);
        return now;
    }

    /// <summary>The types to try a changed family at: those asked for, then as many of the others as there is time for.</summary>
    List<(string, Dictionary<string, JsonNode>, string)> Tried(FamilyDesign asked)
    {
        var first = asked.Types.Select(t => t.Name).Append(Manager.CurrentType.Name).Distinct().ToList();
        var rest = design.Types.Where(t => !first.Contains(t.Name)).ToList();
        int room = Math.Max(0, MostTried - first.Count);
        return design.Types.Where(t => first.Contains(t.Name)).OrderBy(t => first.IndexOf(t.Name)).Select(t => (t.Name, t.Values, asked.Types.FirstOrDefault(q => q.Name == t.Name).At ?? t.At))
            .Concat(rest.Where((_, i) => rest.Count <= room || i * room / rest.Count != (i - 1) * room / rest.Count || i == 0)).ToList();
    }

    // ------------------------------------------------------------ drawing

    /// <summary>Draws the bodies that are new and all that goes with them, planes first, and fixes them to these.</summary>
    /// <param name="inner">It is to stand inside another family.</param>
    FamilyMaker Draw(string at, bool inner = false)
    {
        // A cut takes from what is there when it is made.
        var bodies = design.Bodies.Where(b => fresh.Contains(b.Name)).OrderBy(b => b.Cut).ToList();
        if (bodies.Count + design.Lines.Count > 0 && doc.OwnerFamily.FamilyPlacementType is FamilyPlacementType.ViewBased or FamilyPlacementType.CurveBasedDetail)
            throw new Refusal("not_supported", "This family is a flat drawing: a profile, a detail item or an annotation symbol. It has no bodies, and lines are not drawn in such a family here: parameters and types are changed", bodies.FirstOrDefault()?.At ?? design.Lines[0].At);
        var sizes = types.Select(t => design.Values(t.Values)).ToList();
        var shapes = sizes.Select(v => new FamilyShapes(v, frame.Zero(), design.Points)).ToList();
        // Whatever cannot be is refused before anything is drawn, with the size it cannot be at.
        for (int i = 0; i < shapes.Count; i++)
            foreach (var b in bodies)
            {
                shapes[i].Copies(b);
                try { shapes[i].Make(b); }
                catch (Refusal r) { throw new Refusal("bad_args", $"Type '{types[i].Name}', body '{b.Name}': {r.Message}{(frame.Wall is { } wall && b.Sizes.Any(FamilyFrame.Walled) ? $". The wall in this family is {wall.Width.Mm()} mm, wall_mm sets another" : "")}", b.At); }
            }
        var skeleton = new Skeleton(doc, parameters, frame, sizes);
        var maker = new FamilyMaker(doc, parameters, frame, skeleton, shapes[0], sizes);
        if (design.Points.Count > 0)
        {
            var between = new BetweenPoints(doc, maker, shapes[0]);
            Do("Family: points", at + ".points", () => between.Points(design.Points));
            foreach (var b in bodies) Do($"Family: body '{b.Name}'", b.At, () => made[b.Name] = between.Draw(b).Id);
            return maker;
        }
        Action restore = () => { };
        Do("Family: planes", at, () =>
        {
            restore = skeleton.SeeAll();
            skeleton.Stand(design.Planes.Select(p => (p.Axis, p.Place, (string?)p.Name)).Concat(maker.Places(design, bodies).Select(p => (p.Axis, p.Place, (string?)null))));
            if (inner) skeleton.Ground();
        });
        if (design.Openings is { } holes)
            Do("Family: openings", at + ".openings", () =>
            {
                doc.Delete(new FilteredElementCollector(doc).OfClass(typeof(Opening)).ToElementIds());
                foreach (var d in holes) lines.Add(("opening", d.At, Facing.Front, s => s.Hole(d), Ids(maker.Open(d))));
            });
        foreach (var b in bodies.Where(b => b.Repeat.Length > 0))
        {
            var file = Nest(design.Row(b), b.At);
            Do($"Family: row '{b.Name}'", b.At, () => made[b.Name] = maker.Row(b, file).Id);
        }
        bodies.RemoveAll(b => b.Repeat.Length > 0);
        foreach (var b in bodies)
            for (int turn = 0; turn < 4; turn++)
            {
                var own = maker.Sections(b, turn).Select(s => s.All(d => d.Sizes.All(e => e.Fixed)) ? null : Nest(design.Section(s, b), b.At)).ToArray();
                ElementId? form = null;
                Do($"Family: body '{b.Name}'", b.At, () => form = maker.Body(b, own, turn)?.Id);
                if (form is null) continue;
                made[b.Name] = form;
                break;
            }
        foreach (var d in design.Sections) Do("Family: profile", at, () => maker.Section(d));
        foreach (var b in bodies) Do($"Family: constraints of body '{b.Name}'", b.At, () => maker.Fix((GenericForm)doc.GetElement(made[b.Name]), b));
        foreach (var p in design.Ports) Do("Family: connector", p.At, () => made[p.At] = maker.Connect(p, doc.GetElement(made[p.Body])).Id);
        if (design.Bodies.Any(b => b.Cut) || with.Values.Any(w => w.Count > 0)) Do("Family: voids", at + ".bodies", () => Cut(shapes));
        foreach (var l in design.Lines) Do("Family: lines", l.At, () => lines.Add(("line", l.At, l.On, s => s.Lines(l), Ids(maker.Line(l)))));
        Do("Family: view", at, restore);
        return maker;
        static List<ElementId> Ids(IEnumerable<Element> all) => all.Select(e => e.Id).ToList();
    }

    /// <summary>The arrows that turn a family standing in a wall. Without a pair of them Revit does not turn it that way at all, and the templates have at most one.</summary>
    void Turns()
    {
        if (FamilyFrame.WallOf(doc) is null || new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate) is not { } plan) return;
        var there = new FilteredElementCollector(doc).OfClass(typeof(Control)).Cast<Control>().Select(c => c.Shape).ToHashSet();
        foreach (var (shape, aside) in new[] { (ControlShape.DoubleHorizontalArrow, -200.0), (ControlShape.DoubleVerticalArrow, 200.0) })
            if (!there.Contains(shape)) doc.FamilyCreate.NewControl(shape, plan, FamilyFrame.ZeroOf(doc) + new XYZ(aside.Ft(), -300.0.Ft(), 0));
    }

    /// <summary>What the template draws goes away when the request draws its own, and with it the parameters that only served it.</summary>
    void Bare(Args a)
    {
        var drawn = new List<Element>();
        // What a template draws for show has a subcategory, and the ground that a family on a face stands on has none.
        // The sample beam and column in their templates have none either, but nothing stands on them.
        bool sample = doc.OwnerFamily.FamilyPlacementType is FamilyPlacementType.CurveDrivenStructural or FamilyPlacementType.TwoLevelsBased;
        if (a.Has("bodies")) drawn.AddRange(new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Where(f => sample || f.Category is not null));
        if (a.Has("lines")) drawn.AddRange(FamilyForms.Lines(doc));
        if (drawn.Count == 0) return;
        List<FamilyParameter> Idle() => Manager.GetParameters().Where(p => p.Definition is InternalDefinition { BuiltInParameter: BuiltInParameter.INVALID } && p.AssociatedParameters.IsEmpty && !FamilyFrame.Labels(doc).Contains(p.Definition.Name)).ToList();
        var were = Idle().Select(p => p.Definition.Name).ToHashSet();
        doc.Delete(drawn.Select(e => e.Id).ToList());
        foreach (var name in Idle().Select(p => p.Definition.Name).Where(n => !were.Contains(n)).ToList()) Manager.RemoveParameter(parameters[name]);
    }

    /// <summary>Takes every cut out of the bodies it runs into at any of the sizes.</summary>
    void Cut(List<FamilyShapes> shapes)
    {
        var idle = design.Bodies.Where(b => b.Cut && fresh.Contains(b.Name)).ToList();
        foreach (var b in design.Bodies.Where(b => b.Repeat.Length > 0))
            if (design.Bodies.FirstOrDefault(c => c.Cut && shapes.Any(s => design.Left(s, b).Any(one => Bodies.Common(one, s.Make(c)) is not null))) is { } through)
                throw new Refusal("not_supported", $"Void '{through.Name}' touches body '{b.Name}', and it is repeated side by side: in such a body write holes (holes) in it itself", through.At);
        foreach (var (name, id) in made.Where(m => doc.GetElement(m.Value) is GenericForm { IsSolid: true }).ToList())
        {
            var b = design.Bodies.FirstOrDefault(b => b.Name == name);
            // A body that this description does not reach is seen only as it stands.
            var stands = b is null ? FamilyForms.Solids(doc.GetElement(id)).ToList() : [];
            bool Meets(FamilyShapes s, Body cut)
            {
                if (b is not null) return Bodies.Common(s.Make(b), s.Make(cut)) is not null;
                try { return stands.Any(one => Bodies.Common(one, s.Make(cut)) is not null); } catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
            }
            var into = design.Bodies.Where(c => c.Cut && (fresh.Contains(name) || fresh.Contains(c.Name)) && shapes.Any(s => Meets(s, c))).ToList();
            idle.RemoveAll(into.Contains);
            var there = Joined(id);
            var more = into.Select(c => made[c.Name]).Concat(with.GetValueOrDefault(name, []).Where(i => doc.GetElement(i) is not null)).Except(there).ToList();
            if (more.Count == 0) continue;
            // Whatever is joined with something new is let go of by what it was joined with, so all of that goes in again.
            var all = new CombinableElementArray();
            foreach (var i in there.Concat(more).Prepend(id)) all.Append((CombinableElement)doc.GetElement(i));
            doc.CombineElements(all);
            if (!fresh.Contains(name)) recut.Add(name);
        }
        if (idle.Count > 0) throw new Refusal("bad_args", $"Void '{idle[0].Name}' does not touch any body in any type", idle[0].At);
    }

    /// <summary>What Revit counts by a formula that is not told here is a plain fact for expressions, as it is now or in another type.</summary>
    Dictionary<string, JsonNode> Facts(Dictionary<string, JsonNode> values, FamilyType? of = null)
    {
        var all = new Dictionary<string, JsonNode>(values);
        foreach (var p in design.Params.Where(p => p.Raw is not null)) if (parameters.Value(parameters[p.Name], of) is { } fact) all[p.Name] = fact;
        return all;
    }

    void Do(string title, string at, Action body) => transact.Do<object?>(title, at, () => { body(); return null; });
    /// <summary>Its types, but for the nameless one that a family has until it is given any.</summary>
    IEnumerable<FamilyType> Named => Manager.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name));
    FamilyType? TypeOf(string name) => Named.FirstOrDefault(t => t.Name == name);
    void Use(string type) => Manager.CurrentType = TypeOf(type);

    // ------------------------------------------------------------ trial

    bool IsSolid(string body) => doc.GetElement(made[body]) is GenericForm { IsSolid: true } or Family;
    Weighed Weigh(string body) => Weighed.Of(FamilyForms.Solids(doc.GetElement(made[body])));

    /// <summary>Goes through all types, and then changes every parameter alone: a family that breaks at another size is no good.</summary>
    JsonObject Try()
    {
        var unsure = new Dictionary<string, string>();
        foreach (var t in types) Under($"type '{t.Name}'", t.At, () => Use(t.Name), t.Values, t.Name, unsure);
        var tried = new List<string>();
        var drawn = design.Bodies.Where(b => fresh.Contains(b.Name)).ToList();
        foreach (var p in design.Params.Where(p => p.Counts && p.IsFree && reader?.Rules.Stuck.ContainsKey(p.Name) != true && design.Matters(drawn, p.Name)))
        {
            double was = FamilyParam.Count(types[0].Values.GetValueOrDefault(p.Name) ?? p.Value ?? 0), now = p.IsYesNo ? 1 - was : p.Data == SpecTypeId.Int.Integer ? was + 1 : Math.Round(was * 1.1, 1);
            if (now == was) continue;
            var values = new Dictionary<string, JsonNode>(types[0].Values) { [p.Name] = p.IsYesNo ? JsonValue.Create(now == 1) : JsonValue.Create(now) };
            // A size that no body can be made at by its own expressions tells nothing about the family.
            var shapes = new FamilyShapes(design.Values(values), XYZ.Zero, design.Points);
            try { foreach (var b in drawn) shapes.Make(b); } catch (Refusal) { continue; }
            Under($"'{p.Name}' = {now:0.##}", p.At == "" ? types[0].At : p.At, () => parameters.Set(p, values[p.Name]), values, null, unsure);
            tried.Add(p.Name);
        }
        if (frame.Wall is { } wall && design.Matters(drawn, [.. frame.Faces.Keys]))
        {
            Under($"wall {wall.Width.Mm() + 110} mm thick", types[0].At, () => FamilyFrame.Thicken(wall, 110), types[0].Values, null, unsure);
            tried.Add("wall thickness");
        }
        var told = new JsonObject { ["types"] = types.Count, ["changed_alone"] = new JsonArray(tried.Select(n => (JsonNode)n).ToArray()) };
        if (unsure.Count > 0) told["not_checked"] = new JsonArray(unsure.OrderBy(u => u.Key).Select(u => (JsonNode)$"body '{u.Key}': {u.Value}").ToArray());
        return told;
    }

    /// <summary>Sets a size, works the family through, measures every body and takes it back.</summary>
    /// <param name="type">The type it is, when only that is set: bodies from before are then as they were.</param>
    void Under(string when, string at, Action set, Dictionary<string, JsonNode> values, string? type, Dictionary<string, string> unsure)
    {
        using var group = new TransactionGroup(doc, "Archi: size trial");
        group.Start();
        try
        {
            Do($"family, {when}", at, () => { set(); doc.Regenerate(); });
            var shapes = new FamilyShapes(design.Values(Facts(values)), frame.Zero(), design.Points);
            Refusal Broken(string what, string how, string where) => new("mismatch", $"The family does not hold its size. {char.ToUpper(when[0])}{when[1..]}: {what} {how}", where);
            foreach (var name in made.Keys.Where(IsSolid))
            {
                var b = design.Bodies.FirstOrDefault(b => b.Name == name);
                // Here Revit leaves two of a row even where there is to be one or none. It is right in the project.
                if (b?.Repeat.Any(r => shapes.Count(r) < 2) == true) continue;
                Weighed must;
                if ((fresh.Contains(name) || recut.Contains(name)) && Merged(name)) { unsure[name] = "it is merged with others, it cannot be measured separately"; continue; }
                if (fresh.Contains(name) || recut.Contains(name) && b is not null && reader?.Unsure.Contains(name) != true) must = Weighed.Of(design.Left(shapes, b!));
                else if (recut.Contains(name)) { unsure[name] = "the void in it is different, and it itself cannot be read into this description"; continue; }
                else if (type is null || !before.TryGetValue((type, name), out must)) continue;
                if (must.Unlike(Weigh(name)) is { } how) throw Broken($"body '{name}'", how, b?.At ?? at);
            }
            foreach (var p in design.Ports)
                if (((ConnectorElement)doc.GetElement(made[p.At])) is var c && shapes.Unlike(p, design.Bodies.First(b => b.Name == p.Body), c.Origin, c.CoordinateSystem.BasisZ, p.Diameter is null ? null : c.Radius) is { } how)
                    throw Broken($"the connector on body '{p.Body}'", how, p.At);
            foreach (var (what, where, on, must, ids) in lines)
            {
                var now = ids.Select(i => ((CurveElement)doc.GetElement(i)).GeometryCurve).ToList();
                if (must(shapes).Any(c => !now.Any(n => Along(c, n, on)))) throw Broken(what, "is out of place", where);
            }
        }
        finally { group.RollBack(); }
    }

    /// <summary>Two lines are the same as they are seen on a plane.</summary>
    static bool Along(Curve a, Curve b, Facing on)
    {
        bool Near(XYZ p, XYZ q) => Math.Abs((p - q).DotProduct(Facing.Axes[on.U]).Mm()) < 0.1 && Math.Abs((p - q).DotProduct(Facing.Axes[on.V]).Mm()) < 0.1;
        return Near(a.Evaluate(0.5, true), b.Evaluate(0.5, true)) && (Near(a.GetEndPoint(0), b.GetEndPoint(0)) && Near(a.GetEndPoint(1), b.GetEndPoint(1)) || Near(a.GetEndPoint(0), b.GetEndPoint(1)) && Near(a.GetEndPoint(1), b.GetEndPoint(0)));
    }
}
