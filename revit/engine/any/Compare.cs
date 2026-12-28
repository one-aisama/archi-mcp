using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What differs between this project and another file of the same model, element by element.</summary>
sealed class CompareFiles : EditCommand
{
    public override string Name => "compare";
    public override string Group => "checks";
    public override string Title => "What changed compared with another file of the same project (an old or new copy). Changes nothing";
    public override string Synonyms => "compare versions, compare with the previous version, compare models, what was changed, "
        + "what changed since last week, change history, difference between files";
    public override Field[] Fields =>
    [
        new("with", Kind.Text, "What to compare with: the full path to an .rvt or the name of an open file. Changes are counted from it to this project"),
        new("categories", Kind.Texts, "Only these categories: as in Revit or OST_…") { Optional = true },
        new("limit", Kind.Number, "How many elements to name in each line, 30 without it") { Optional = true, Whole = true, Min = 1, Max = 1000 },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var categories = a.Texts("categories").SelectMany((n, i) => Terms.Categories(doc, n, $"{a.Where("categories")}[{i}]")).ToHashSet();
        int limit = a.Has("limit") ? (int)a.Number("limit") : 30;
        using var other = OtherFile.Open(work, a, "with");
        var (now, was) = (Read(doc, categories), Read(other.Doc, categories));
        if (now.Count > 0 && was.Count > 0 && !now.Keys.Any(was.ContainsKey))
            throw new Refusal("not_supported", "These files have no element in common: they are different projects, not versions of one. There is nothing to compare them by element with", a.Where("with"));
        void Rows(string change, IEnumerable<(string Category, string Words)> found)
        {
            foreach (var g in found.GroupBy(f => f.Category).OrderByDescending(g => g.Count()))
            {
                var row = new JsonObject { ["change"] = change, ["category"] = g.Key, ["count"] = g.Count(), ["elements"] = new JsonArray(g.Take(limit).Select(f => (JsonNode)f.Words).ToArray()) };
                if (g.Count() > limit) row["more"] = g.Count() - limit;
                edit.Row(row);
            }
        }
        Rows("added", now.Where(x => !was.ContainsKey(x.Key)).Select(x => (x.Value.Category, $"{x.Value.Words} ({x.Key})")));
        Rows("removed", was.Where(x => !now.ContainsKey(x.Key)).Select(x => (x.Value.Category, $"{x.Value.Words} ({x.Key})")));
        var changed = new List<(string, string)>();
        foreach (var (id, new_) in now)
        {
            if (!was.TryGetValue(id, out var old)) continue;
            var differs = new_.Values.Keys.Union(old.Values.Keys).Where(k => old.Values.GetValueOrDefault(k) != new_.Values.GetValueOrDefault(k))
                .Select(k => $"{k}: {old.Values.GetValueOrDefault(k) ?? "—"} → {new_.Values.GetValueOrDefault(k) ?? "—"}").ToList();
            if (differs.Count > 0) changed.Add((new_.Category, $"{new_.Words} ({id}): {string.Join("; ", differs.Take(8))}{(differs.Count > 8 ? $"; and {differs.Count - 8} more" : "")}"));
        }
        Rows("changed", changed);
        edit.Row(new JsonObject
        {
            ["compared_now"] = now.Count, ["compared_before"] = was.Count, ["same"] = now.Count(x => was.ContainsKey(x.Key)) - changed.Count,
            ["not_compared"] = "crop and visibility in views, content of families, project settings, contour shape with the same area, volume and extents",
        });
    }

    sealed record Told(string Category, string Words, Dictionary<string, string> Values);

    static readonly (string Name, BuiltInParameter Which, ForgeTypeId Unit)[] Sizes =
        [("area, m²", BuiltInParameter.HOST_AREA_COMPUTED, UnitTypeId.SquareMeters), ("volume, m³", BuiltInParameter.HOST_VOLUME_COMPUTED, UnitTypeId.CubicMeters), ("room area, m²", BuiltInParameter.ROOM_AREA, UnitTypeId.SquareMeters)];

    static string Role(MaterialFunctionAssignment of) => of switch
    {
        MaterialFunctionAssignment.Structure => "structural", MaterialFunctionAssignment.Substrate => "substrate", MaterialFunctionAssignment.Insulation => "insulation",
        MaterialFunctionAssignment.Finish1 or MaterialFunctionAssignment.Finish2 => "finish", MaterialFunctionAssignment.Membrane => "membrane", MaterialFunctionAssignment.StructuralDeck => "deck", _ => "layer",
    };

    /// <summary>Elements that a person sees or names, by their permanent ids, with what can be told of each in words.</summary>
    static Dictionary<string, Told> Read(Document doc, HashSet<ElementId> categories)
    {
        var all = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements().Concat(new FilteredElementCollector(doc).WhereElementIsElementType().ToElements());
        var found = new Dictionary<string, Told>();
        foreach (var e in all)
        {
            // To Revit views are inner things, but people make and rename them.
            var seen = e is View { ViewType: not (ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Undefined) };
            if (e.Category is not { } category || category.CategoryType is not (CategoryType.Model or CategoryType.Annotation or CategoryType.AnalyticalModel) && !seen) continue;
            if (e is Sketch or SketchPlane || category.BuiltInCategory is BuiltInCategory.OST_SketchLines or BuiltInCategory.OST_WeakDims or BuiltInCategory.OST_Constraints) continue;
            if (categories.Count > 0 && !categories.Contains(category.Id)) continue;
            var values = new Dictionary<string, string>();
            string At(XYZ p) => $"[{Math.Round(p.X.Mm())}, {Math.Round(p.Y.Mm())}, {Math.Round(p.Z.Mm())}]";
            if (e.Name is { Length: > 0 } name) values["name"] = name;
            if (doc.GetElement(e.GetTypeId()) is ElementType type) values["type"] = type.FamilyName + ": " + type.Name;
            if (e.Location is LocationPoint p) values["point"] = At(p.Point);
            if (e.Location is LocationCurve { Curve.IsBound: true } c) values["ends"] = At(c.Curve.GetEndPoint(0)) + " – " + At(c.Curve.GetEndPoint(1));
            // What annotations take on a view depends on the view being regenerated, not on an edit.
            if (category.CategoryType == CategoryType.Model && e.get_BoundingBox(null) is { } box) values["extents"] = At(box.Min) + " – " + At(box.Max);
            // The rest is seen neither by the box nor by the parameters that can be written: the way it faces, its layers, a piece cut out of it.
            string Way(XYZ v) => $"[{Math.Round(v.X, 3) + 0.0}, {Math.Round(v.Y, 3) + 0.0}, {Math.Round(v.Z, 3) + 0.0}]";
            if (e is Wall { WallType.Kind: not WallKind.Stacked } wall) values["exterior side faces"] = Way(wall.Orientation);
            if (e is FamilyInstance placed) (values["facing"], values["right side"]) = (Way(placed.FacingOrientation), Way(placed.HandOrientation));
            if (e is HostObjAttributes made && made.GetCompoundStructure() is { } structure)
                values["layers"] = string.Join(" / ", structure.GetLayers().Select(l => $"{Role(l.Function)} '{doc.GetElement(l.MaterialId)?.Name ?? "no material"}' {Math.Round(l.Width.Mm(), 1)}"));
            if (e is Material { Color: { IsValid: true } tint } material) values["color"] = $"#{tint.Red:X2}{tint.Green:X2}{tint.Blue:X2}, transparency {material.Transparency}";
            foreach (var (title, which, unit) in Sizes)
                if (e.get_Parameter(which) is { HasValue: true } size && size.AsDouble() > 0) values[title] = Math.Round(UnitUtils.ConvertFromInternalUnits(size.AsDouble(), unit), 2).ToString();
            foreach (Parameter parameter in e.Parameters)
            {
                if (parameter.IsReadOnly || !parameter.HasValue) continue;
                var text = parameter.StorageType switch
                {
                    StorageType.String => parameter.AsString(),
                    StorageType.ElementId => doc.GetElement(parameter.AsElementId())?.Name,
                    _ => parameter.AsValueString(),
                };
                if (!string.IsNullOrEmpty(text)) values.TryAdd(parameter.Definition.Name, text);
            }
            found[e.UniqueId] = new(category.Name, values.TryGetValue("type", out var t) ? t : e.Name, values);
        }
        return found;
    }
}
