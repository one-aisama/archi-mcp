using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A family out of a 3D model that somebody has drawn elsewhere: a sofa, a lamp, a tap. Its body is a mesh as it is in the file,
/// without the lines between its triangles, and a plan shows the line around it.
/// </summary>
sealed class FamilyFromModel : EditCommand
{
    const int MostTriangles = 200_000;
    const long MostBytes = 200L << 20;

    public override string Name => "family.from_model";
    public override string Group => "families";
    public override string Title => "Family out of a 3D model file (.obj): furniture, lamps, plumbing fixtures, decor. The size and the materials come from the file; sizes do not change by parameters";
    public override string Synonyms => "obj, 3d model, mesh, furniture from a file, import a 3D model, sofa, chair, downloaded model, mesh family, blender, sketchup, 3ds max";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Family name"),
        new("path", Kind.Text, "Full path to the .obj file. Models in other formats are saved as .obj in the program they were made in"),
        new("unit", Kind.Choice, "What one unit of the file is: the file itself does not say it. A chair is about 0.9 high in m, 900 in mm") { Options = ["mm", "cm", "m", "in", "ft"] },
        new("up", Kind.Choice, "Which axis of the file looks up; without it y, as most programs write it") { Options = ["y", "z"], Optional = true },
        new("category", Kind.Text, "Category, as in Revit: 'Furniture', 'Lighting Fixtures'. If not named: 'Generic Models'") { Optional = true },
        new("materials", Kind.List, "Which materials of the project the materials of the file become. One that is not named keeps the name it has in the file") { Item = [new("in_file", Kind.Text, "Name in the file"), new("material", Kind.Text, "Name in the project")], Optional = true },
    ];

    /// <summary>The model in feet, the middle of its plan at zero and its bottom at the floor.</summary>
    sealed record Model(List<(string Material, List<XYZ[]> Triangles)> Parts, XYZ Size, int Count, List<XYZ> Around, string Digest);

    static readonly ConditionalWeakTable<JsonObject, Tuple<Model, byte[], string>> Made = [];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.Text("name");
        if (name.Trim() != name || name.Length == 0 || name.IndexOfAny(FamilyPlaces.Odd) >= 0) throw new Refusal("bad_args", $"The name '{name}' is not suitable for a family: no characters \\ / : * ? \" < > | {{ }} [ ] ; ` ~ and no spaces at the ends", a.Where("name"));
        if (!Made.TryGetValue(a.Json, out var made))
        {
            var read = Read(a);
            Made.Add(a.Json, made = Tuple.Create(read, Build(doc, a, name, read, out var told), told));
        }
        var (model, file, poor) = made;
        var asked = a.Json.Text() + model.Digest;
        if (new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Work.Same(f.Name, name)) is { } there)
        {
            if (Note.Read(there)?["family"]?.GetValue<string>() != asked) throw new Refusal("exists_different", $"Family '{there.Name}' already exists in the project, and it is different. Take another name", a.Where("name"));
            edit.Row(new() { ["family"] = there.Name, ["already"] = true });
            return;
        }
        Family family = null!;
        edit.Do(Title, () =>
        {
            family = FamilyPlaces.Load(doc, name, file);
            Note.Write(family, new() { ["family"] = asked });
        });
        // What is told of the size is measured on an instance that stands in the project, not taken from the file.
        var size = XYZ.Zero;
        edit.Learn(() =>
        {
            var type = (FamilySymbol)doc.GetElement(family.GetFamilySymbolIds().First());
            if (!type.IsActive) type.Activate();
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.Elevation)).FirstOrDefault() ?? throw new Refusal("not_found", "The project has no levels: there is nothing to try the family on", a.At);
            var one = doc.Create.NewFamilyInstance(new XYZ(-100_000.0.Ft(), -100_000.0.Ft(), level.Elevation), type, level, StructuralType.NonStructural);
            doc.Regenerate();
            if (Surface.Of(one) is { } body) size = body.Max - body.Min;
        });
        if (new[] { size.X - model.Size.X, size.Y - model.Size.Y, size.Z - model.Size.Z }.Any(d => Math.Abs(d).Mm() > 2)) throw Mismatch($"The size of family '{name}'", a.At, Told(model.Size), Told(size));
        foreach (var e in family.GetFamilySymbolIds().Select(doc.GetElement).Append(family)) edit.Adopt(e);
        edit.Prove(family.Id, "loading", now => { if (now is not Family) throw Mismatch($"Family '{name}'", a.At, name, null); });
        if (poor.Length > 0) work.Say(poor);
        edit.Row(new()
        {
            ["family"] = family.Name, ["category"] = family.FamilyCategory?.Name, ["size_mm"] = Told(size), ["triangles"] = model.Count,
            ["materials"] = new JsonArray(model.Parts.Select(p => (JsonNode)p.Material).ToArray()), ["note"] = "The insertion point is the middle of the plan at the bottom", ["already"] = false,
        });
    }

    static JsonArray Told(XYZ size) => new(Math.Round(size.X.Mm(), 1), Math.Round(size.Y.Mm(), 1), Math.Round(size.Z.Mm(), 1));

    static Model Read(Args a)
    {
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "The full path to an .obj file is needed", a.Where("path"));
        if (!File.Exists(path)) throw new Refusal("not_found", $"File {path} does not exist", a.Where("path"));
        if (new FileInfo(path).Length > MostBytes) throw new Refusal("too_large", $"The file is larger than {MostBytes >> 20} MB: make the model simpler in the program it comes from", a.Where("path"));
        var unit = a.Text("unit") switch { "mm" => 1 / 304.8, "cm" => 10 / 304.8, "m" => 1000 / 304.8, "in" => 1 / 12.0, _ => 1.0 };
        var up = a.TextOr("up") ?? "y";
        var called = a.Has("materials") ? a.List("materials").ToDictionary(m => m.Text("in_file"), m => m.Text("material")) : [];
        var (points, parts, now, count, number) = (new List<XYZ>(), new Dictionary<string, List<XYZ[]>>(), "Default", 0, 0);
        double Told(string word) => double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : throw Odd($"'{word}' is not a number");
        Refusal Odd(string what) => new("bad_args", $"Line {number} of the file is not understood: {what}", a.Where("path"));
        XYZ Corner(string word)
        {
            // 'point/texture/normal'; a number below zero counts back from the last point.
            if (!int.TryParse(word.Split('/')[0], out var i) || (i < 0 ? points.Count + i : i - 1) is var at && (at < 0 || at >= points.Count)) throw Odd($"there is no point '{word}'");
            return points[i < 0 ? points.Count + i : i - 1];
        }
        foreach (var line in File.ReadLines(path))
        {
            number++;
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            switch (words[0])
            {
                case "v":
                    if (words.Length < 4) throw Odd("a point has three numbers");
                    var (x, y, z) = (Told(words[1]) * unit, Told(words[2]) * unit, Told(words[3]) * unit);
                    points.Add(up == "z" ? new(x, y, z) : new(x, -z, y));
                    break;
                case "usemtl":
                    now = line.Trim()["usemtl".Length..].Trim() is { Length: > 0 } own ? own : "Default";
                    break;
                case "f":
                    var corners = words[1..].Select(Corner).ToArray();
                    if (!parts.TryGetValue(now, out var set)) parts[now] = set = [];
                    for (int i = 1; i + 1 < corners.Length; i++) { set.Add([corners[0], corners[i], corners[i + 1]]); count++; }
                    if (count > MostTriangles) throw new Refusal("too_large", $"The model has more than {MostTriangles} triangles, with those Revit is slow: make it simpler in the program it comes from", a.Where("path"));
                    break;
            }
        }
        if (count == 0) throw new Refusal("bad_args", "There are no faces in the file", a.Where("path"));
        if (called.Keys.FirstOrDefault(m => !parts.ContainsKey(m)) is { } none) throw new Refusal("not_found", $"The file has no material '{none}'. There are: {string.Join(", ", parts.Keys.Take(30))}", a.Where("materials"));
        var used = parts.Values.SelectMany(p => p).SelectMany(t => t).ToList();
        var (min, max) = (new XYZ(used.Min(p => p.X), used.Min(p => p.Y), used.Min(p => p.Z)), new XYZ(used.Max(p => p.X), used.Max(p => p.Y), used.Max(p => p.Z)));
        var size = max - min;
        if (Math.Max(size.X, Math.Max(size.Y, size.Z)).Mm() is < 5 or > 100_000) throw new Refusal("bad_args", $"With this unit the model is {Math.Round(size.X.Mm(), 1)} x {Math.Round(size.Y.Mm(), 1)} x {Math.Round(size.Z.Mm(), 1)} mm. Name another unit", a.Where("unit"));
        var zero = new XYZ((min.X + max.X) / 2, (min.Y + max.Y) / 2, min.Z);
        using var stream = File.OpenRead(path);
        return new(parts.GroupBy(p => called.GetValueOrDefault(p.Key) ?? Fit(p.Key)).Select(g => (g.Key, g.SelectMany(p => p.Value).Select(t => t.Select(p => p - zero).ToArray()).ToList())).ToList(),
            size, count, Hull(used.Select(p => p - zero)), Convert.ToHexString(SHA256.HashData(stream))[..32]);
    }

    /// <summary>A name that Revit takes for a material.</summary>
    static string Fit(string name) => new string(name.Select(c => "\\:{}[]|;<>?`~".Contains(c) ? '_' : c).ToArray()).Trim() is { Length: > 0 } fits ? fits : "Default";

    /// <summary>The line around all points seen from above.</summary>
    static List<XYZ> Hull(IEnumerable<XYZ> all)
    {
        var points = all.Select(p => (X: Math.Round(p.X, 4), Y: Math.Round(p.Y, 4))).Distinct().Order().ToList();
        if (points.Count < 3) return [];
        List<(double X, double Y)> Half(IEnumerable<(double X, double Y)> way)
        {
            var side = new List<(double X, double Y)>();
            foreach (var p in way)
            {
                while (side.Count > 1 && (side[^1].X - side[^2].X) * (p.Y - side[^2].Y) - (side[^1].Y - side[^2].Y) * (p.X - side[^2].X) <= 1e-9) side.RemoveAt(side.Count - 1);
                side.Add(p);
            }
            side.RemoveAt(side.Count - 1);
            return side;
        }
        return Half(points).Concat(Half(Enumerable.Reverse(points))).Select(p => new XYZ(p.X, p.Y, 0)).ToList();
    }

    static byte[] Build(Document project, Args a, string name, Model model, out string told)
    {
        var app = project.Application;
        var category = a.Has("category") ? Terms.Categories(project, a.Text("category"), a.Where("category")) is [var one] ? one : throw new Refusal("ambiguous", $"There are several categories '{a.Text("category")}'", a.Where("category")) : null;
        var doc = app.NewFamilyDocument(FamilyTemplates.Find(app, "by_itself", null));
        try
        {
            int lost = 0;
            using (var t = new Transaction(doc, "Family from a model"))
            {
                t.Start();
                if (category is not null && doc.OwnerFamily.FamilyCategoryId != category)
                {
                    try { doc.OwnerFamily.FamilyCategoryId = category; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { throw new Refusal("not_supported", $"Revit does not give such a family the category '{a.Text("category")}'", a.Where("category")); }
                }
                if (doc.FamilyManager.CurrentType is null) doc.FamilyManager.NewType(name);
                var hidden = new FilteredElementCollector(doc).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>().First(g => g.GraphicsStyleCategory.Id.Value == (long)BuiltInCategory.OST_InvisibleLines).Id;
                var body = new List<GeometryObject>();
                foreach (var (called, triangles) in model.Parts)
                {
                    var material = new FilteredElementCollector(doc).OfClass(typeof(Material)).FirstOrDefault(m => Work.Same(m.Name, called))?.Id ?? Material.Create(doc, called);
                    var faces = triangles.Select(c => new TessellatedFace(c, material)).ToList();
                    // Where Revit cannot join the faces of a set, as with leaves seen from both sides, every face goes in alone.
                    try { body.AddRange(Mesh([faces], hidden, ref lost)); }
                    catch (Autodesk.Revit.Exceptions.InvalidOperationException) { body.AddRange(Mesh(faces.Select(f => new List<TessellatedFace> { f }), hidden, ref lost)); }
                }
                if (body.Count == 0) throw new Refusal("revit_refused", "Revit made nothing of the model: all its faces are too small. Is the unit right?", a.Where("unit"));
                var shape = DirectShape.CreateElement(doc, doc.OwnerFamily.FamilyCategoryId);
                shape.SetShape(body);
                if (model.Around.Count > 2)
                {
                    var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                    var line = model.Around.Where((p, i) => i == 0 || p.DistanceTo(model.Around[i - 1]) > app.ShortCurveTolerance * 1.01).ToList();
                    for (int i = 0; i < line.Count; i++)
                        if (line[i].DistanceTo(line[(i + 1) % line.Count]) > app.ShortCurveTolerance * 1.01) doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(line[i], line[(i + 1) % line.Count]), plane);
                }
                if (t.Commit() != TransactionStatus.Committed) throw new Refusal("revit_refused", "Revit did not accept the body of the family", a.At);
            }
            told = lost > 0 ? $"{lost} of {model.Count} triangles are too small for Revit and were left out" : "";
            return FamilyBuild.Save(doc, name);
        }
        finally { if (doc.IsValidObject) doc.Close(false); }
    }

    static IList<GeometryObject> Mesh(IEnumerable<List<TessellatedFace>> sets, ElementId hidden, ref int lost)
    {
        using var b = new TessellatedShapeBuilder { Target = TessellatedShapeBuilderTarget.Mesh, Fallback = TessellatedShapeBuilderFallback.Salvage, GraphicsStyleId = hidden };
        var (some, left) = (false, 0);
        foreach (var set in sets)
        {
            b.OpenConnectedFaceSet(false);
            var put = 0;
            // Whether a face is big enough depends on the points already in the builder, so it is asked here.
            foreach (var f in set) if (b.DoesFaceHaveEnoughLoopsAndVertices(f)) { b.AddFace(f); put++; } else left++;
            if (put == 0) { b.CancelConnectedFaceSet(); continue; }
            b.CloseConnectedFaceSet();
            some = true;
        }
        if (!some) { lost += left; return []; }
        b.Build();
        var made = b.GetBuildResult().GetGeometricalObjects();
        lost += left;
        return made;
    }
}
