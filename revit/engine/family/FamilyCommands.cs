using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A family of one's own. All work goes on in a document of its own; into the project comes a file, and that a person takes
/// back in one step together with the rest of the request.
/// </summary>
sealed class CreateFamily : EditCommand
{
    public override string Name => "family.create";
    public override string Group => "families";
    public override string Title => "Make your own parametric family and load it into the project. Every type and every parameter is checked by measuring, then a trial instance is placed";
    public override string Synonyms => "custom family, own family, window of custom size, new family, parametric family";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Family name"),
        new("category", Kind.Text, "Category, as in Revit: 'Windows', 'Furniture'. If not named: 'Generic Models'") { Optional = true },
        new("placing", Kind.Choice, "How it is placed: by_itself — on its own; in_wall — in a wall, y = 0 in the middle of its thickness, and 'Exterior' and 'Interior' in expressions are its faces; on_face — on any face; on_line — along a line; on_floor, on_ceiling, on_roof; adaptive — by points. Usually windows and doors in a wall, the rest on its own")
        { Options = FamilyTemplates.Placings, Optional = true },
        new("template", Kind.Text, ".rft template file instead of the usual one for this method") { Optional = true },
        .. FamilyDesign.Fields,
    ];

    /// <summary>A command may be done several times in one request, and a family is made once.</summary>
    static readonly ConditionalWeakTable<JsonObject, FamilyBuilt> Made = [];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.Text("name");
        if (name.Trim() != name || name.Length == 0 || name.IndexOfAny(FamilyPlaces.Odd) >= 0) throw new Refusal("bad_args", $"The name '{name}' is not suitable for a family: no characters \\ / : * ? \" < > | {{ }} [ ] ; ` ~ and no spaces at the ends", a.Where("name"));
        var asked = a.Json.Text();
        if (new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Work.Same(f.Name, name)) is { } there)
        {
            if (Note.Read(there)?["family"]?.GetValue<string>() != asked) throw new Refusal("exists_different", $"Family '{there.Name}' already exists in the project, and it is different. Take another name", a.Where("name"));
            edit.Row(new() { ["family"] = there.Name, ["already"] = true });
            return;
        }
        if (!Made.TryGetValue(a.Json, out var built)) Made.Add(a.Json, built = FamilyBuild.Make(doc, a));
        FamilyPlaces.TellNew(work, built);
        Family family = null!;
        edit.Do(Title, () =>
        {
            family = FamilyPlaces.Load(doc, name, built.File);
            Note.Write(family, new() { ["family"] = asked });
        });
        if (FamilyPlaces.Tells(family)) edit.Learn(() => FamilyPlaces.Stand(doc, family, built, a.At)); else work.Say("No trial instance was placed: the family does not tell what length it would come out between levels or on a line");
        foreach (var e in family.GetFamilySymbolIds().Select(doc.GetElement).Append(family)) edit.Adopt(e);
        edit.Prove(family.Id, "types", now => { if (FamilyPlaces.TypesOf(now) is var got && !got.SetEquals(built.Types)) throw Mismatch($"Types of family '{name}'", a.At, FamilyPlaces.Told(built.Types), FamilyPlaces.Told(got)); });
        edit.Row(new() { ["family"] = family.Name, ["category"] = family.FamilyCategory?.Name, ["placing"] = built.Placing, ["types"] = new JsonArray(built.Types.Select(t => (JsonNode)t).ToArray()), ["tried"] = built.Told.DeepClone(), ["already"] = false });
    }
}

/// <summary>
/// A family of the project changed in its own document and loaded over itself. What stands in the project stays there with
/// its number and values, and so do the types made in the project.
/// </summary>
sealed class ChangeFamily : EditCommand
{
    public override string Name => "family.change";
    public override string Group => "families";
    public override string Title => "Change a project family: parameters, bodies, types. family.read gives the current description. What is not named stays as it was; placed instances stay in place, changed ones are reported";
    public override string Synonyms => "change family, add parameter to family, add type, edit family, modify family";
    public override Field[] Fields =>
    [
        Field.Ref<Family>("family", "Family", f => ((Family)f).IsEditable),
        .. FamilyDesign.Fields.Select(f => f with { Title = f.Name switch
        {
            "params" => "New parameters and the ones that change. The value of an existing parameter is set in all types, except those where their own is named",
            "bodies" => "New bodies and the ones that change: for an existing body the name and what became different are enough. " + f.Title,
            "openings" or "lines" or "connectors" => f.Title.Split(". Not named")[0] + ". Named ones replace all previous ones",
            "types" => "New types and those whose values change. What is not named for a new one is as in params of family.read",
            _ => f.Title,
        } }),
        new("remove", Kind.Texts, "What to remove: names of bodies, parameters, types, planes, nested families, as family.read calls them") { Optional = true },
    ];

    /// <summary>A command may be done several times in one request, and a family is changed once.</summary>
    static readonly ConditionalWeakTable<JsonObject, FamilyBuilt> Made = [];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var family = work.Get<Family>(a, "family");
        var (name, asked) = (family.Name, a.Json.Text());
        if (Note.Read(family)?["change"]?.GetValue<string>() == asked)
        {
            edit.Row(new() { ["family"] = name, ["already"] = true });
            return;
        }
        if (a.Json.Count == 1) throw new Refusal("bad_args", "What to change is not named", a.At);
        var gone = family.GetFamilySymbolIds().Select(doc.GetElement).Where(s => a.Texts("remove").Contains(s.Name)).ToList();
        var stood = FamilyPlaces.Standing(doc, family);
        if (gone.FirstOrDefault(s => stood.Any(i => i.Value.Type == s.Id)) is { } busy) throw new Refusal("bad_args", $"Type '{busy.Name}' cannot be removed: instances of it placed: {stood.Count(i => i.Value.Type == busy.Id)}", a.Where("remove"));
        if (!Made.TryGetValue(a.Json, out var built)) Made.Add(a.Json, built = FamilyBuild.Change(doc.EditFamily(family), a, name, doc.GetElement(family.GetFamilySymbolIds().First()).Name));
        FamilyPlaces.TellNew(work, built);
        var types = family.GetFamilySymbolIds().Except(gone.Select(s => s.Id)).Select(i => doc.GetElement(i).Name).Union(built.Types).ToHashSet();
        edit.Do(Title, () =>
        {
            family = FamilyPlaces.Load(doc, name, built.File);
            doc.Delete(gone.Select(s => s.Id).ToList());
            Note.Write(family, new() { ["change"] = asked });
        });
        bool tried = built.Known && FamilyPlaces.Tells(family);
        if (tried) edit.Learn(() => FamilyPlaces.Stand(doc, family, built, a.At));
        foreach (var e in family.GetFamilySymbolIds().Select(doc.GetElement).Append(family)) edit.Adopt(e);
        edit.Prove(family.Id, "types", now => { if (FamilyPlaces.TypesOf(now) is var got && !got.SetEquals(types)) throw Mismatch($"Types of family '{name}'", a.At, FamilyPlaces.Told(types), FamilyPlaces.Told(got)); });
        edit.Row(new()
        {
            ["family"] = name, ["types"] = FamilyPlaces.Told(types), ["tried"] = built.Told.DeepClone(), ["trial_instance"] = tried,
            ["instances"] = FamilyPlaces.Compare(work, stood), ["already"] = false,
        });
    }
}

/// <summary>A family in the project: loaded, tried there and compared with what stood before.</summary>
static class FamilyPlaces
{
    /// <summary>Signs that a family cannot have in its name.</summary>
    public static readonly char[] Odd = [.. Path.GetInvalidFileNameChars(), .. "{}[];`~"];
    /// <summary>More instances than this are not measured one by one.</summary>
    const int Most = 500, Examples = 10;

    /// <summary>The family of the file goes over the one of the project, with the values of its types.</summary>
    sealed class Over : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool used, out bool values) => values = true;
        public bool OnSharedFamilyFound(Family shared, bool used, out FamilySource source, out bool values)
        {
            (source, values) = (FamilySource.Project, false);
            return true;
        }
    }

    /// <summary>A material that the project did not have comes with the family as a name alone.</summary>
    public static void TellNew(Work work, FamilyBuilt built)
    {
        var there = new FilteredElementCollector(work.Doc).OfClass(typeof(Material)).Select(m => m.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var asked = built.Design.Bodies.Select(b => b.Looks.Material).OfType<string>().Where(m => built.Design.Params.All(p => p.Name != m))
            .Concat(built.Design.Params.Where(p => p.IsMaterial && p.At != "").SelectMany(p => built.Design.Types.Select(t => t.Values.GetValueOrDefault(p.Name)).Append(p.Value)).OfType<JsonNode>().Select(v => v.GetValue<string>()));
        if (asked.Where(m => !there.Contains(m)).Distinct().ToList() is { Count: > 0 } fresh) work.Say($"These materials were not in the project, they appeared without color or hatch: {string.Join(", ", fresh.Select(m => $"'{m}'"))}");
    }

    public static HashSet<string> TypesOf(Element? family) => family is Family f ? f.GetFamilySymbolIds().Select(f.Document.GetElement).Select(t => t.Name).ToHashSet() : [];
    public static JsonArray Told(IEnumerable<string> names) => new(names.Order(StringComparer.CurrentCulture).Select(t => (JsonNode)t).ToArray());

    public sealed record Stood(ElementId Type, XYZ Size, Weighed Body);

    /// <summary>How the instances of a family stand: how big they are and how much there is of them.</summary>
    public static Dictionary<ElementId, Stood> Standing(Document doc, Family family) => family.GetFamilySymbolIds()
        .SelectMany(s => new FilteredElementCollector(doc).WherePasses(new FamilyInstanceFilter(doc, s))).Take(Most).ToDictionary(i => i.Id, Seen);
    static Stood Seen(Element i) => new(i.GetTypeId(), i.get_BoundingBox(null) is { } box ? box.Max - box.Min : XYZ.Zero, Weighed.Of(Bodies.Of(i)));

    /// <summary>What has become of them.</summary>
    public static JsonObject Compare(Work work, Dictionary<ElementId, Stood> stood)
    {
        static JsonArray Told(XYZ size) => new(Wire.Tidy(size.X.Mm()), Wire.Tidy(size.Y.Mm()), Wire.Tidy(size.Z.Mm()));
        var (lost, other) = (0, new List<JsonNode>());
        foreach (var (id, was) in stood)
        {
            if (work.Doc.GetElement(id) is not { } e) { lost++; continue; }
            var now = Seen(e);
            if (now.Size.DistanceTo(was.Size).Mm() < 0.1 && Math.Abs(now.Body.Volume - was.Body.Volume) < 1e-6) continue;
            other.Add(new JsonObject { ["id"] = work.NameOf(e), ["size_mm"] = Told(was.Size), ["now_mm"] = Told(now.Size), ["volume_m3"] = Weighed.Cubes(was.Body.Volume), ["now_m3"] = Weighed.Cubes(now.Body.Volume) });
        }
        var told = new JsonObject { ["count"] = stood.Count, ["changed"] = other.Count, ["examples"] = new JsonArray(other.Take(Examples).ToArray()) };
        if (lost > 0) told["gone"] = lost;
        if (stood.Count == Most) told["note"] = $"Only the first {Most} were measured";
        return told;
    }

    public static Family Load(Document doc, string name, byte[] file)
    {
        var folder = Directory.CreateTempSubdirectory("archi-");
        try
        {
            var path = Path.Combine(folder.FullName, name + ".rfa");
            File.WriteAllBytes(path, file);
            return doc.LoadFamily(path, new Over(), out var family) ? family : throw new Refusal("revit_refused", $"Revit did not load family '{name}'");
        }
        finally { folder.Delete(true); }
    }

    /// <summary>An instance comes out as the family says. A column goes from one level to another, and a beam along its line as far as its joints let it.</summary>
    public static bool Tells(Family family) => family.FamilyPlacementType is FamilyPlacementType.OneLevelBased or FamilyPlacementType.OneLevelBasedHosted or FamilyPlacementType.WorkPlaneBased or FamilyPlacementType.CurveBased or FamilyPlacementType.Adaptive;

    /// <summary>Sets an instance of every type far away from everything and measures it there.</summary>
    public static void Stand(Document doc, Family family, FamilyBuilt built, string at)
    {
        var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.Elevation)).FirstOrDefault() ?? throw new Refusal("not_found", "The project has no levels: there is nothing to check the family on", at);
        var from = new XYZ(-1_000_000.0.Ft(), -1_000_000.0.Ft(), level.Elevation);
        var symbols = family.GetFamilySymbolIds().Select(doc.GetElement).Cast<FamilySymbol>().ToDictionary(s => s.Name);
        foreach (var s in symbols.Values) if (!s.IsActive) s.Activate();
        var (first, line) = (symbols[built.Types[0]], Line.CreateBound(from, from + XYZ.BasisX * 3000.0.Ft()));
        var ground = Ground(doc, built, level, from);
        doc.Regenerate();
        // Points are put aslant: what stands well only the way it was drawn is no good.
        var spots = built.Design.Points.Select(p => from + new XYZ(1.2 * p.X - 0.3 * p.Y, 0.2 * p.X + 1.1 * p.Y, p.Z + 0.4 * p.X + 0.1 * p.Y)).ToList();
        var one = spots.Count > 0 ? ByPoints(doc, first, spots) : ground is not null ? doc.Create.NewFamilyInstance(from, first, ground, level, StructuralType.NonStructural)
            : family.FamilyPlacementType switch
            {
                FamilyPlacementType.WorkPlaneBased => doc.Create.NewFamilyInstance(level.GetPlaneReference(), from, XYZ.BasisX, first),
                FamilyPlacementType.CurveBased => doc.Create.NewFamilyInstance(line, first, level, StructuralType.NonStructural),
                _ => doc.Create.NewFamilyInstance(from, first, level, StructuralType.NonStructural),
            };
        var faces = ground is Wall wall ? FamilyFrame.FacesAt(wall.Width.Mm()) : [];
        // Revit counts places in it from the zero of its document, and here they go from the point it is set by.
        Transform Seat()
        {
            if (spots.Count > 0) return Transform.Identity;
            var t = one.GetTransform();
            if (one.Location is LocationPoint at) t.Origin = at.Point;
            return t;
        }
        Dictionary<string, JsonNode> Values(string type) => built.Design.Types.FirstOrDefault(t => t.Name == type).Values ?? [];
        foreach (var name in built.Types)
        {
            one.Symbol = symbols[name];
            doc.Regenerate();
            var own = new Dictionary<string, JsonNode>(Values(name));
            // An instance keeps the values of its own that it was set with.
            foreach (var p in built.Design.Params.Where(p => p.PerInstance)) if (Values(built.Types[0]).GetValueOrDefault(p.Name) is { } set) own[p.Name] = set; else own.Remove(p.Name);
            // The length of a family on a line is that of its line, whatever its type says.
            if (one.Location is LocationCurve) own[one.get_Parameter(BuiltInParameter.FAMILY_LINE_LENGTH_PARAM)?.Definition.Name ?? one.get_Parameter(BuiltInParameter.INSTANCE_LENGTH_PARAM).Definition.Name] = line.Length.Mm();
            var values = built.Design.Values(own, faces);
            var shapes = new FamilyShapes(values, XYZ.Zero, spots);
            var want = built.Design.Bodies.Where(b => !b.Cut && b.Looks.Shows(values)).SelectMany(b => built.Design.Left(shapes, b)).Select(s => SolidUtils.CreateTransformed(s, Seat()));
            if (Weighed.Of(want).Unlike(Weighed.Of(Bodies.Of(one))) is { } how) throw new Refusal("mismatch", $"The placed instance of type '{name}' comes out wrong: it {how}", at);
            var back = Seat().Inverse;
            foreach (var p in built.Design.Ports)
            {
                var body = built.Design.Bodies.First(b => b.Name == p.Body);
                var port = one.MEPModel?.ConnectorManager?.Connectors.Cast<Connector>().Where(c => c.ConnectorType != ConnectorType.Logical).MinBy(c => back.OfPoint(c.Origin).DistanceTo(shapes.Port(p, body)));
                if ((port is null ? "is gone" : shapes.Unlike(p, body, back.OfPoint(port.Origin), back.OfVector(port.CoordinateSystem.BasisZ), p.Diameter is null ? null : port.Radius)) is { } odd)
                    throw new Refusal("mismatch", $"On the placed instance of type '{name}' the connector on body '{p.Body}' {odd}", p.At);
            }
        }
    }

    /// <summary>An instance of a family that is set by points.</summary>
    public static FamilyInstance ByPoints(Document doc, FamilySymbol type, IReadOnlyList<XYZ> at)
    {
        var one = AdaptiveComponentInstanceUtils.CreateAdaptiveComponentInstance(doc, type);
        var points = ComponentKind.Placement(one);
        for (int i = 0; i < points.Count; i++) points[i].Position = at[i];
        return one;
    }

    /// <summary>What the trial instance is set in or on, when it needs that.</summary>
    static Element? Ground(Document doc, FamilyBuilt built, Level level, XYZ at)
    {
        CurveLoop Around() => CurveLoop.Create(Enumerable.Range(0, 4).Select(i => (Curve)Line.CreateBound(Corner(i), Corner((i + 1) % 4))).ToList());
        XYZ Corner(int i) => at + new XYZ(i is 1 or 2 ? 1 : -1, i > 1 ? 1 : -1, 0) * 20_000.0.Ft();
        T Usual<T>(Func<T, bool>? fits = null) where T : ElementType => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().First(t => fits is null || fits(t));
        switch (built.Placing)
        {
            case "in_wall":
                // As thick as the one it was drawn in: in a thin wall of the project it may have no room.
                var type = (WallType)Usual<WallType>(t => t.Kind == WallKind.Basic).Duplicate("Archi family trial");
                type.SetCompoundStructure(CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, built.Wall.Ft(), ElementId.InvalidElementId));
                return Wall.Create(doc, Line.CreateBound(at - XYZ.BasisX * 20_000.0.Ft(), at + XYZ.BasisX * 20_000.0.Ft()), type.Id, level.Id, 20_000.0.Ft(), 0, false, false);
            case "on_floor": return Floor.Create(doc, [Around()], Floor.GetDefaultFloorType(doc, false), level.Id);
            case "on_ceiling": return Ceiling.Create(doc, [Around()], Usual<CeilingType>().Id, level.Id);
            case "on_roof":
                var lines = new CurveArray();
                foreach (var c in Around()) lines.Append(c);
                // Revit fills the array it is given and fails on an empty reference, although the parameter is declared as "out".
                var sides = new ModelCurveArray();
                return doc.Create.NewFootPrintRoof(lines, level, Usual<RoofType>(t => !GlazedRoof.Is(t)), out sides);
            default: return null;
        }
    }
}

sealed class ReadFamily : EditCommand
{
    public override string Name => "family.read";
    public override string Group => "families";
    public override string Title => "What a project family is made of: parameters, planes, bodies, lines, types in the same fields as family.create. Changes nothing";
    public override string Synonyms => "family contents, family parameters, read family, inspect family, family definition";
    public override Field[] Fields => [Field.Ref<Family>("family", "Family", f => ((Family)f).IsEditable)];

    protected override void Apply(Edit edit)
    {
        var family = edit.Work.Get<Family>(edit.Args, "family");
        var doc = edit.Doc.EditFamily(family);
        try
        {
            var reader = new FamilyReader(doc);
            var row = new JsonObject { ["name"] = family.Name, ["category"] = family.FamilyCategory?.Name };
            foreach (var (k, v) in reader.Told.ToList()) { reader.Told.Remove(k); row[k] = v; }
            row["beyond"] = new JsonArray(reader.Beyond.Select(b => (JsonNode)b).ToArray());
            edit.Row(row);
        }
        finally { doc.Close(false); }
    }
}

/// <summary>The file of a family that is in the project, for other projects.</summary>
sealed class SaveFamily : ExportCommand
{
    public override string Name => "family.save";
    public override string Group => "families";
    public override string Title => "Save a project family as a separate .rfa file";
    public override string Synonyms => "save family, export rfa, save as rfa, export family, family to file";
    public override Field[] Fields => [Field.Ref<Family>("family", "Family", f => ((Family)f).IsEditable), PathField];

    protected override (string, ElementId[])[] Targets(Work work, Args a) => [(Free(a, ".rfa")[0], [work.Get<Family>(a, "family").Id])];

    protected override void Write(Work work, Args a, ElementId[] family, string folder, string name)
    {
        var doc = work.Doc.EditFamily((Family)work.Doc.GetElement(family[0]));
        try { doc.SaveAs(Path.Combine(folder, name + ".rfa")); }
        finally { doc.Close(false); }
    }

    // Revit keeps its files in the format of compound documents.
    protected override string? Wrong(Work work, Args a, ElementId[] family, byte[] file) => file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]) ? null : "this is not a Revit file";
}
