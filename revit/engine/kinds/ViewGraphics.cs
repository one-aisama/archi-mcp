using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A category or a part of one, as requests name it: 'Doors', 'Doors: Opening', OST_DoorsOpening.</summary>
sealed record Sort(ElementId Id, string Name, CategoryType Type, bool Import)
{
    /// <summary>The property of a template that sets how it looks.</summary>
    public BuiltInParameter By => Import ? BuiltInParameter.VIS_GRAPHICS_IMPORT : Type switch
    {
        CategoryType.Annotation => BuiltInParameter.VIS_GRAPHICS_ANNOTATION, CategoryType.AnalyticalModel => BuiltInParameter.VIS_GRAPHICS_ANALYTICAL_MODEL, _ => BuiltInParameter.VIS_GRAPHICS_MODEL,
    };
}

/// <summary>All categories of a file with their parts. Going through them takes some milliseconds, so they are kept until a name is not found.</summary>
sealed class Sorts(Document doc)
{
    List<Sort>? all;
    /// <summary>Found at once: a template of views tells of hundreds, and each is looked for many times.</summary>
    readonly Dictionary<string, Sort> named = new(StringComparer.CurrentCultureIgnoreCase);

    public List<Sort> All => all ??= Read();

    List<Sort> Read()
    {
        var read = new List<Sort>();
        foreach (Category c in doc.Settings.Categories)
        {
            bool import = c.Id.Value > 0;
            read.Add(new(c.Id, c.Name, c.CategoryType, import));
            foreach (Category part in c.SubCategories) read.Add(new(part.Id, $"{c.Name}: {part.Name}", c.CategoryType, import));
        }
        // Some built-in ones are called alike: the inner name tells them apart.
        read = read.GroupBy(s => s.Name).SelectMany(g => g.Count() == 1 ? g : g.Select(s => s.Id.Value < 0 ? s with { Name = Inner(s.Id) } : s)).ToList();
        named.Clear();
        foreach (var s in read) named.TryAdd(Work.Spaced(s.Name), s);
        foreach (var s in read.Where(s => s.Id.Value < 0)) named.TryAdd(Inner(s.Id), s);
        return read;
    }

    static string Inner(ElementId id) => ((BuiltInCategory)id.Value).ToString();

    Sort? Named(string name) => All.Count > 0 ? named.GetValueOrDefault(Work.Spaced(name)) : null;

    public Sort? Find(string name)
    {
        if (Named(name) is { } found) return found;
        all = null;
        return Named(name) ?? (Terms.English(name) is { } known && doc.Settings.Categories.Cast<Category>().Any(c => c.Id.Value == (long)known) ? All.First(s => s.Id.Value == (long)known) : null);
    }

    public Sort Of(Args a, string field) => Find(a.Text(field))
        ?? throw new Refusal("not_found", $"There is no category '{a.Text(field)}'. A subcategory is named together with its category: 'Doors: Opening'{Work.Like(All.Select(s => s.Name), a.Text(field))}", a.Where(field));
}

/// <summary>How something is drawn on a view otherwise than usual: a category, what a filter finds, single elements.</summary>
static class Overrides
{
    static readonly (string, ViewDetailLevel)[] Details = [("by_view", ViewDetailLevel.Undefined), ("coarse", ViewDetailLevel.Coarse), ("medium", ViewDetailLevel.Medium), ("fine", ViewDetailLevel.Fine)];
    const string Solid = "solid";

    public static readonly Field[] Fields =
    [
        new("visible", Kind.Bool, "Whether it is visible") { Optional = true }, new("halftone", Kind.Bool, "Halftone") { Optional = true },
        new("transparency", Kind.Number, "Transparency, %") { Optional = true, Whole = true, Min = 0, Max = 100 }, new("detail", Kind.Choice, "Detail level, by_view: same as the view") { Options = Details.Keys(), Optional = true },
        Lines("lines", "Lines in the view"), Lines("cut_lines", "Cut lines"), Hatch("surface", "Surface pattern"), Hatch("cut", "Cut hatch"),
    ];

    /// <summary>The fields about the look alone, without whether it is seen.</summary>
    static readonly string[] Looks = Fields.Select(f => f.Name).Where(n => n != "visible").ToArray();
    public static bool AnyLook(Args a) => Looks.Any(a.Names);

    static Field Lines(string name, string title) => new(name, Kind.Group, title)
    {
        Optional = true,
        Item =
        [
            new("weight", Kind.Number, "Line weight: pen number from 1 to 16, null: as usual") { Optional = true, None = true, Whole = true, Min = 1, Max = 16 },
            Look.ColourField("color", "Color, null: as usual") with { None = true },
            new("pattern", Kind.Text, $"Line pattern: name, {Solid} is solid, null: as usual") { Optional = true, None = true, Alike = (w, asked, got) => Pattern(w, asked) is { } id && (id == LinePatternElement.GetSolidPatternId() ? Solid : Look.Uid(w, id)) == got.ToString() },
        ],
    };

    static Field Hatch(string name, string title) => new(name, Kind.Group, title)
    {
        Optional = true,
        Item =
        [
            Fill("pattern", "Pattern"), Look.ColourField("color", "Its color, null: as usual") with { None = true }, new("shown", Kind.Bool, "Whether to show the pattern") { Optional = true },
            Fill("under", "Background under it, for example a solid fill"), Look.ColourField("under_color", "Its color, null: as usual") with { None = true }, new("under_shown", Kind.Bool, "Whether to show the background") { Optional = true },
        ],
    };

    static Field Fill(string name, string title) =>
        Field.Ref<FillPatternElement>(name, title + ", null: as usual", e => ((FillPatternElement)e).GetFillPattern().Target == FillPatternTarget.Drafting) with { Optional = true, None = true };

    static ElementId? Pattern(Work work, string name) => name == Solid ? LinePatternElement.GetSolidPatternId() : work.Find(name, typeof(LinePatternElement))?.Id;

    /// <summary>All of it when nothing is changed.</summary>
    public static JsonObject Usual(bool visible = true)
    {
        JsonObject Line() => new() { ["weight"] = null, ["color"] = null, ["pattern"] = null };
        JsonObject Hatching() => new() { ["pattern"] = null, ["color"] = null, ["shown"] = true, ["under"] = null, ["under_color"] = null, ["under_shown"] = true };
        return new() { ["visible"] = visible, ["halftone"] = false, ["transparency"] = 0.0, ["detail"] = Details[0].Item1, ["lines"] = Line(), ["cut_lines"] = Line(), ["surface"] = Hatching(), ["cut"] = Hatching() };
    }

    /// <summary>Adds only what differs from the usual.</summary>
    public static void Read(Work work, OverrideGraphicSettings o, JsonObject into)
    {
        if (o.Halftone) into["halftone"] = true;
        if (o.Transparency > 0) into["transparency"] = (double)o.Transparency;
        if (o.DetailLevel != ViewDetailLevel.Undefined) into["detail"] = Details.Key(o.DetailLevel);
        Add("lines", Line(o.ProjectionLineWeight, o.ProjectionLineColor, o.ProjectionLinePatternId));
        Add("cut_lines", Line(o.CutLineWeight, o.CutLineColor, o.CutLinePatternId));
        Add("surface", Hatching(o.SurfaceForegroundPatternId, o.SurfaceForegroundPatternColor, o.IsSurfaceForegroundPatternVisible, o.SurfaceBackgroundPatternId, o.SurfaceBackgroundPatternColor, o.IsSurfaceBackgroundPatternVisible));
        Add("cut", Hatching(o.CutForegroundPatternId, o.CutForegroundPatternColor, o.IsCutForegroundPatternVisible, o.CutBackgroundPatternId, o.CutBackgroundPatternColor, o.IsCutBackgroundPatternVisible));

        void Add(string name, JsonObject part) { if (part.Count > 0) into[name] = part; }

        JsonObject Line(int weight, Color color, ElementId pattern)
        {
            var part = new JsonObject();
            if (weight > 0) part["weight"] = (double)weight;
            if (color.IsValid) part["color"] = Look.Hex(color);
            if (pattern == LinePatternElement.GetSolidPatternId()) part["pattern"] = Solid;
            else if (Look.Uid(work, pattern) is { } uid) part["pattern"] = uid;
            return part;
        }

        JsonObject Hatching(ElementId pattern, Color color, bool shown, ElementId under, Color underColor, bool underShown)
        {
            var part = new JsonObject();
            if (Look.Uid(work, pattern) is { } uid) part["pattern"] = uid;
            if (color.IsValid) part["color"] = Look.Hex(color);
            if (!shown) part["shown"] = false;
            if (Look.Uid(work, under) is { } below) part["under"] = below;
            if (underColor.IsValid) part["under_color"] = Look.Hex(underColor);
            if (!underShown) part["under_shown"] = false;
            return part;
        }
    }

    /// <summary>Writes what the request names over what is there.</summary>
    public static void Write(Work work, OverrideGraphicSettings o, Args a)
    {
        if (a.Has("halftone")) o.SetHalftone(a.Flag("halftone"));
        if (a.Has("transparency")) o.SetSurfaceTransparency(a.Whole("transparency", 0));
        if (a.Has("detail")) o.SetDetailLevel(Details.Of(a.Text("detail")));
        Line("lines", w => o.SetProjectionLineWeight(w), c => o.SetProjectionLineColor(c), p => o.SetProjectionLinePatternId(p));
        Line("cut_lines", w => o.SetCutLineWeight(w), c => o.SetCutLineColor(c), p => o.SetCutLinePatternId(p));
        Hatching("surface", p => o.SetSurfaceForegroundPatternId(p), c => o.SetSurfaceForegroundPatternColor(c), s => o.SetSurfaceForegroundPatternVisible(s),
            p => o.SetSurfaceBackgroundPatternId(p), c => o.SetSurfaceBackgroundPatternColor(c), s => o.SetSurfaceBackgroundPatternVisible(s));
        Hatching("cut", p => o.SetCutForegroundPatternId(p), c => o.SetCutForegroundPatternColor(c), s => o.SetCutForegroundPatternVisible(s),
            p => o.SetCutBackgroundPatternId(p), c => o.SetCutBackgroundPatternColor(c), s => o.SetCutBackgroundPatternVisible(s));

        void Line(string name, Action<int> weight, Action<Color> color, Action<ElementId> pattern)
        {
            if (a.Group(name) is not { } l) return;
            if (l.Names("weight")) weight(l.Whole("weight", OverrideGraphicSettings.InvalidPenNumber));
            Paint(l, "color", color);
            if (l.Names("pattern")) pattern(!l.Has("pattern") ? ElementId.InvalidElementId : Pattern(work, l.Text("pattern"))
                ?? throw new Refusal("not_found", $"The model has no line pattern '{l.Text("pattern")}'{Work.Like(new FilteredElementCollector(work.Doc).OfClass(typeof(LinePatternElement)).Select(e => e.Name), l.Text("pattern"))}", l.Where("pattern")));
        }

        void Hatching(string name, Action<ElementId> pattern, Action<Color> color, Action<bool> shown, Action<ElementId> under, Action<Color> underColor, Action<bool> underShown)
        {
            if (a.Group(name) is not { } h) return;
            if (Look.Ref<FillPatternElement>(work, h, "pattern", ElementId.InvalidElementId) is { } p) pattern(p);
            Paint(h, "color", color);
            if (h.Has("shown")) shown(h.Flag("shown"));
            if (Look.Ref<FillPatternElement>(work, h, "under", ElementId.InvalidElementId) is { } u) under(u);
            Paint(h, "under_color", underColor);
            if (h.Has("under_shown")) underShown(h.Flag("under_shown"));
        }

        static void Paint(Args from, string field, Action<Color> set) { if (from.Names(field)) set(from.Has(field) ? Look.Colour(from, field) : Color.InvalidColorValue); }
    }
}

/// <summary>What a view and a template of views show and hide: categories, filters, whole groups of categories.</summary>
static class Graphics
{
    public static readonly (string Name, Func<View, bool> Hidden, Action<View, bool> Hide)[] Groups =
    [
        ("model", v => v.AreModelCategoriesHidden, (v, h) => v.AreModelCategoriesHidden = h), ("annotation", v => v.AreAnnotationCategoriesHidden, (v, h) => v.AreAnnotationCategoriesHidden = h),
        ("analytical", v => v.AreAnalyticalModelCategoriesHidden, (v, h) => v.AreAnalyticalModelCategoriesHidden = h), ("import", v => v.AreImportCategoriesHidden, (v, h) => v.AreImportCategoriesHidden = h),
        ("point_cloud", v => v.ArePointCloudsHidden, (v, h) => v.ArePointCloudsHidden = h),
    ];

    /// <summary>What a new view of the model hides by itself. It is not told, or every view would start with the same long list.</summary>
    static readonly HashSet<BuiltInCategory> Hidden =
    [
        BuiltInCategory.OST_AreaReferenceVisibility, BuiltInCategory.OST_AreaInteriorFillVisibility, BuiltInCategory.OST_StairsPathsAboveCut, BuiltInCategory.OST_Mass, BuiltInCategory.OST_TopographySurface,
        BuiltInCategory.OST_AnalyticalNodes, BuiltInCategory.OST_Parts, BuiltInCategory.OST_ToposolidFoldingLines, BuiltInCategory.OST_StructuralColumnLocationLine, BuiltInCategory.OST_AnalyticSpaces,
        BuiltInCategory.OST_MEPSpaceInteriorFillVisibility, BuiltInCategory.OST_MEPSpaceReferenceVisibility, BuiltInCategory.OST_DuctAnalyticalSegments, BuiltInCategory.OST_LightingFixtureSource,
        BuiltInCategory.OST_ProjectBasePoint, BuiltInCategory.OST_SharedBasePoint, BuiltInCategory.OST_CoordinateSystem, BuiltInCategory.OST_StructuralFramingLocationLine,
        BuiltInCategory.OST_HVAC_Zones_Reference_Visibility, BuiltInCategory.OST_HVAC_Zones_InteriorFill_Visibility, BuiltInCategory.OST_WeakDims, BuiltInCategory.OST_AnalyticSurfaces,
        BuiltInCategory.OST_PipeAnalyticalSegments, BuiltInCategory.OST_RoomReferenceVisibility, BuiltInCategory.OST_RoomInteriorFillVisibility, BuiltInCategory.OST_ELECTRICAL_AreaBasedLoads_Reference_Visibility,
    ];
    /// <summary>And a section or an elevation these as well.</summary>
    static readonly HashSet<BuiltInCategory> HiddenUpright = [.. Hidden, BuiltInCategory.OST_ToposolidSplitLines, BuiltInCategory.OST_ToposolidContours, BuiltInCategory.OST_ToposolidSecondaryContours];

    static bool Shows(ElementId category, bool upright) => !(upright ? HiddenUpright : Hidden).Contains((BuiltInCategory)category.Value);

    /// <param name="upright">For sections and elevations.</param>
    public static Field[] Fields(bool upright = false) =>
    [
        new("categories", Kind.List, "Categories that are visible in the view or look not as usual. Only those being changed are named; the rest stay as they are")
        {
            Optional = true, Key = "category", Of = "template", Usual = (w, name) => Overrides.Usual(w.Sorts.Find(name) is not { } s || Shows(s.Id, upright)),
            Item = [new("category", Kind.Text, "Category, as in Revit, or OST_…; a subcategory together with its category: 'Doors: Opening'") { Alike = (w, asked, got) => w.Sorts.Find(asked)?.Id is { } id && id == w.Sorts.Find(got.ToString())?.Id }, .. Overrides.Fields],
        },
        new("filters", Kind.List, "View filters in order, the first is the strongest. All are named: one not named is removed")
        {
            Optional = true, Of = "template", Usual = (_, _) => { var usual = Overrides.Usual(); usual["enabled"] = true; return usual; },
            Item = [Field.Ref<FilterElement>("filter", "Filter"), new("enabled", Kind.Bool, "Enabled") { Optional = true }, .. Overrides.Fields],
        },
        new("hide_all", Kind.Texts, $"Hide entirely: {string.Join(", ", Groups.Select(g => g.Name))}: model, annotations, analytical model, imported drawings, point clouds")
        {
            Optional = true, Of = "template", Alike = (_, asked, got) => JsonNode.Parse(asked)!.AsArray().Select(n => n!.ToString()).ToHashSet().SetEquals(got.AsArray().Select(n => n!.ToString())),
        },
    ];

    public static void Read(Work work, View view, JsonObject into, bool upright = false)
    {
        if (!view.AreGraphicsOverridesAllowed()) return;
        var categories = new JsonArray();
        foreach (var s in work.Sorts.All)
        {
            var o = new JsonObject { ["category"] = s.Name };
            var (hidden, shows) = (view.GetCategoryHidden(s.Id), Shows(s.Id, upright));
            if (hidden == shows) o["visible"] = !hidden;
            using var looks = view.GetCategoryOverrides(s.Id);
            Overrides.Read(work, looks, o);
            if (o.Count > 1) categories.Add((JsonNode)o);
        }
        into["categories"] = categories;
        into["filters"] = new JsonArray(view.GetOrderedFilters().Select(id =>
        {
            var o = new JsonObject { ["filter"] = work.Doc.GetElement(id).UniqueId };
            if (!view.GetIsFilterEnabled(id)) o["enabled"] = false;
            if (!view.GetFilterVisibility(id)) o["visible"] = false;
            using var looks = view.GetFilterOverrides(id);
            Overrides.Read(work, looks, o);
            return (JsonNode)o;
        }).ToArray());
        into["hide_all"] = new JsonArray(Groups.Where(g => g.Hidden(view)).Select(g => (JsonNode)g.Name).ToArray());
    }

    public static void Apply(Work work, View view, Args a)
    {
        if (a.New("categories")) foreach (var c in a.Given("categories")) Category(work, view, a, c);
        if (a.New("filters")) Filters(work, view, a);
        if (a.New("hide_all")) HideAll(view, a);
    }

    static void Category(Work work, View view, Args a, Args c)
    {
        var sort = work.Sorts.Of(c, "category");
        if (Template.Holds(view, sort.By)) throw Template.Refuse(view, a, "categories");
        if (c.Has("visible") && view.GetCategoryHidden(sort.Id) == c.Flag("visible"))
        {
            if (!view.CanCategoryBeHidden(sort.Id)) throw new Refusal("not_supported", $"Revit does not allow '{sort.Name}' to be hidden or shown in this view", c.Where("visible"));
            view.SetCategoryHidden(sort.Id, !c.Flag("visible"));
        }
        if (!Overrides.AnyLook(c)) return;
        if (!view.IsCategoryOverridable(sort.Id)) throw new Refusal("not_supported", $"Revit does not allow the look of category '{sort.Name}' to be changed in this view", c.Where("category"));
        using var looks = view.GetCategoryOverrides(sort.Id);
        Overrides.Write(work, looks, c);
        view.SetCategoryOverrides(sort.Id, looks);
    }

    static void Filters(Work work, View view, Args a)
    {
        var asked = a.List("filters").Select(f => (Args: f, work.Get<FilterElement>(f, "filter").Id)).ToList();
        if (asked.GroupBy(f => f.Id).FirstOrDefault(g => g.Count() > 1) is { } twice) throw new Refusal("bad_args", $"Filter '{work.Doc.GetElement(twice.Key).Name}' is named twice", twice.Last().Args.Where("filter"));
        var now = view.GetOrderedFilters();
        if (!now.SequenceEqual(asked.Select(f => f.Id)))
        {
            // Revit adds a filter only after the others, so all are put on again in the asked order.
            var kept = now.Where(id => asked.Any(f => f.Id == id)).ToDictionary(id => id, id => (Looks: view.GetFilterOverrides(id), Visible: view.GetFilterVisibility(id), On: view.GetIsFilterEnabled(id)));
            foreach (var id in now) view.RemoveFilter(id);
            foreach (var (_, id) in asked)
            {
                view.AddFilter(id);
                if (!kept.TryGetValue(id, out var was)) continue;
                view.SetFilterOverrides(id, was.Looks);
                view.SetFilterVisibility(id, was.Visible);
                view.SetIsFilterEnabled(id, was.On);
                was.Looks.Dispose();
            }
        }
        foreach (var (f, id) in asked)
        {
            if (f.Has("visible")) view.SetFilterVisibility(id, f.Flag("visible"));
            if (f.Has("enabled")) view.SetIsFilterEnabled(id, f.Flag("enabled"));
            if (!Overrides.AnyLook(f)) continue;
            using var looks = view.GetFilterOverrides(id);
            Overrides.Write(work, looks, f);
            view.SetFilterOverrides(id, looks);
        }
    }

    static void HideAll(View view, Args a)
    {
        var asked = a.Texts("hide_all");
        if (asked.FirstOrDefault(n => Groups.All(g => g.Name != n)) is { } odd) throw new Refusal("bad_args", $"'{odd}' is not on the list: {string.Join(", ", Groups.Select(g => g.Name))}", a.Where("hide_all"));
        foreach (var g in Groups) if (g.Hidden(view) != asked.Contains(g.Name)) g.Hide(view, asked.Contains(g.Name));
    }
}
