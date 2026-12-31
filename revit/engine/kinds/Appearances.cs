using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;

namespace Archi.Revit.Engine;

/// <summary>How a material looks on realistic pictures: a ready look from the library that comes with Revit, or one of its own.</summary>
sealed class AppearanceKind : ElementKind
{
    public override string Name => "appearance";
    public override string Group => "materials";
    public override string Title => "material appearance in realistic images: a ready one from the Autodesk library or your own";
    public override string Synonyms => "texture, render appearance, asset, material picture, wood texture, "
        + "paint color in render, material gloss, bump, realistic material";
    public override Type UniqueByName => typeof(AppearanceAssetElement);
    public override bool Is(Element e) => e is AppearanceAssetElement;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("ready", Kind.Text, "Which ready appearance it is made from: the number in the Autodesk library, appearance.find finds it. If not named: your own, by the fields below") { Optional = true, None = true, AnyCase = true },
        Look.ColourField("color", "Color") with { Of = "ready" },
        Look.ColourField("tint", "Color laid over all of it, also over a ready appearance or a photo: the same brick in another color, null — none") with { None = true, Of = "ready" },
        Picture("picture", "Photo of the surface instead of a color, null — none"),
        new("transparency", Kind.Number, "Transparency, %") { Optional = true, Min = 0, Max = 100, Of = "ready" },
        new("gloss", Kind.Number, "Smoothness, %: 0 — matte, 100 — polished") { Optional = true, Min = 0, Max = 100, Of = "ready" },
        new("reflection", Kind.Number, "How much light it reflects, %") { Optional = true, Min = 0, Max = 100, Of = "ready" },
        new("metal", Kind.Bool, "Highlights in the color of the surface itself, as on metal") { Optional = true, Of = "ready" },
        Picture("relief", "Relief from a black-and-white picture, lighter is higher, null — none", new Field("depth", Kind.Number, "Relief depth, usually 1; below zero — lighter is lower") { Optional = true, Min = -1000, Max = 1000 }),
    ];

    static Field Picture(string name, string title, params Field[] more) => new(name, Kind.Group, title)
    {
        Optional = true, None = true, Of = "ready",
        Item =
        [
            new("path", Kind.Text, "A JPG, PNG, BMP or TIF picture. Revit remembers only the path, the file must stay in place") { AnyCase = true },
            Field.Mm("width_mm", "How wide is what is shot in it", 0.1), Field.Mm("height_mm", "How high", 0.1),
            new("turn_deg", Kind.Number, "Rotate, degrees") { Optional = true, Min = 0, Max = 360 }, .. more,
        ],
    };

    static readonly string[] Own = ["color", "picture", "transparency", "gloss", "reflection", "metal", "relief"];

    public override JsonObject Read(Work work, Element e)
    {
        var asset = ((AppearanceAssetElement)e).GetRenderingAsset();
        // Revit never forgets which look this one was made from, and only one of Archi's own has no description.
        var about = Library.Text(asset, "description");
        var read = new JsonObject { ["name"] = e.Name, ["ready"] = about is { Length: > 0 } && Library.Text(asset, "VersionGUID") is { Length: > 0 } made ? made : null, ["about"] = about };
        if (asset.FindByName(Generic.CommonTintToggle) is AssetPropertyBoolean { Value: true } && asset.FindByName(Generic.CommonTintColor) is AssetPropertyDoubleArray4d tint) read["tint"] = Look.Hex(tint.GetValueAsColor());
        // Every other sort of ready looks keeps its values under names of its own: those are told by the number of the look alone.
        if (asset.FindByName(Generic.GenericDiffuse) is not AssetPropertyDoubleArray4d color) return read;
        double Percent(string name) => Math.Round(((AssetPropertyDouble)asset.FindByName(name)).Value * 100, 6);
        var (direct, aslant) = (Percent(Generic.GenericReflectivityAt0deg), Percent(Generic.GenericReflectivityAt90deg));
        (read["color"], read["picture"], read["transparency"], read["gloss"]) = (Look.Hex(color.GetValueAsColor()), Seen(asset, Generic.GenericDiffuse), Percent(Generic.GenericTransparency), Percent(Generic.GenericGlossiness));
        read["reflection"] = direct == aslant ? direct : $"head-on {direct}, at a grazing angle {aslant}";
        (read["metal"], read["relief"]) = (((AssetPropertyBoolean)asset.FindByName(Generic.GenericIsMetal)).Value, Seen(asset, Generic.GenericBumpMap));
        if (read["relief"] is JsonObject relief) relief["depth"] = ((AssetPropertyDouble)asset.FindByName(Generic.GenericBumpAmount)).Value;
        return read;
    }

    /// <summary>The picture this value is taken from. Revit can also draw a pattern there by itself: tiles, waves, marble.</summary>
    static JsonNode? Seen(Asset asset, string name)
    {
        if (asset.FindByName(name).GetSingleConnectedAsset() is not { } map) return null;
        if (Library.Text(map, UnifiedBitmap.UnifiedbitmapBitmap) is not { } path) return $"a pattern that Revit draws itself: {Library.Text(map, "localname")}";
        double Mm(string side) => map.FindByName(side) is AssetPropertyDistance d ? Wire.Tidy(UnitUtils.Convert(d.Value, d.GetUnitTypeId(), UnitTypeId.Millimeters)) : 0;
        return new JsonObject { ["path"] = path, ["width_mm"] = Mm(UnifiedBitmap.TextureRealWorldScaleX), ["height_mm"] = Mm(UnifiedBitmap.TextureRealWorldScaleY), ["turn_deg"] = ((AssetPropertyDouble)map.FindByName(UnifiedBitmap.TextureWAngle)).Value };
    }

    public override Element Create(Work work, Args a)
    {
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", $"The name '{a.Text("name")}' has characters that Revit does not accept", a.Where("name"));
        var made = AppearanceAssetElement.Create(work.Doc, a.Text("name"), Base(work, a));
        Paint(made, a, a.Has);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var look = (AppearanceAssetElement)e;
        if (a.New("ready")) look.SetRenderingAsset(Base(work, a));
        if (a.New("ready") || a.New("tint") || a.AnyNew(Own)) Paint(look, a, a.New("ready") ? a.Named : a.New);
        Rename(e, a);
        return true;
    }

    /// <summary>Revit makes a look only from another one: from the named one, or from any of the general sort, of which nothing will be left.</summary>
    static Asset Base(Work work, Args a) => a.TextOr("ready") is not { } ready ? Any(work.Doc)
        : Library.All(work.Doc).FirstOrDefault(x => Work.Same(x.Name, ready)) ?? throw new Refusal("not_found", $"There is no ready appearance '{ready}' in the library, appearance.find finds the number", a.Where("ready"));

    /// <summary>One of the general sort: of the project, because going through the library takes a second.</summary>
    static Asset Any(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(AppearanceAssetElement)).Cast<AppearanceAssetElement>().Select(x => x.GetRenderingAsset()).FirstOrDefault(IsPlain) ?? Library.All(doc).First(IsPlain);

    /// <summary>The look of a material that was told nothing but its color. Without one it is grey on realistic pictures, whatever its color is.</summary>
    public static ElementId Coloured(Document doc, string name, Args a)
    {
        AppearanceAssetElement? Named(string n) => AppearanceAssetElement.GetAppearanceAssetElementByName(doc, n);
        var hex = Look.Hex(Look.Colour(a, "color"))!;
        if (Named(name) is not null && Named(name = $"{name} {hex}") is { } same) return same.Id;
        var made = AppearanceAssetElement.Create(doc, name, Any(doc));
        Edit(made, (asset, share) => { Clear(asset, share); Fill(asset, share, a); });
        return made.Id;
    }

    /// <summary>The look made so follows the color of its material until somebody gives it more than a color.</summary>
    public static void Follow(Material material, string? was, Args a)
    {
        if (material.Document.GetElement(material.AppearanceAssetId) is not AppearanceAssetElement look || !look.Name.StartsWith(material.Name, StringComparison.Ordinal)
            || look.GetRenderingAsset() is not { } asset || !IsPlain(asset) || Library.Text(asset, "description") is { Length: > 0 } || Seen(asset, Generic.GenericDiffuse) is not null
            || Look.Hex(((AssetPropertyDoubleArray4d)asset.FindByName(Generic.GenericDiffuse)).GetValueAsColor()) != was
            || new FilteredElementCollector(material.Document).OfClass(typeof(Material)).Cast<Material>().Any(m => m.Id != material.Id && m.AppearanceAssetId == look.Id)) return;
        Edit(look, (own, share) => Fill(own, share, a));
    }

    static void Fill(Asset asset, Action<string, double> share, Args a)
    {
        ((AssetPropertyDoubleArray4d)asset.FindByName(Generic.GenericDiffuse)).SetValueAsColor(Look.Colour(a, "color"));
        if (a.Has("transparency")) share(Generic.GenericTransparency, a.Number("transparency"));
    }

    static void Edit(AppearanceAssetElement look, Action<Asset, Action<string, double>> change)
    {
        using var scope = new AppearanceAssetEditScope(look.Document);
        try
        {
            var asset = scope.Start(look.Id);
            change(asset, (name, percent) => ((AssetPropertyDouble)asset.FindByName(name)).Value = percent / 100);
            scope.Commit(true);
        }
        finally { if (scope.IsActive) scope.Cancel(); }
    }

    static bool IsPlain(Asset asset) => asset.FindByName(Generic.GenericDiffuse) is not null;

    static void Paint(AppearanceAssetElement look, Args a, Func<string, bool> needed)
    {
        var (own, plain) = (!a.Has("ready"), IsPlain(look.GetRenderingAsset()));
        if (!plain && Own.FirstOrDefault(needed) is { } extra) throw new Refusal("not_supported", "The values of such a ready appearance are set by the library and cannot be changed: find another one or make your own without ready", a.Where(extra));
        if (!needed("tint") && (!plain || !own && !Own.Any(needed))) return;
        Edit(look, (asset, Share) =>
        {
            if (own && (a.ForNew || a.New("ready"))) Clear(asset, Share);
            if (needed("tint"))
            {
                if (asset.FindByName(Generic.CommonTintToggle) is not AssetPropertyBoolean on || asset.FindByName(Generic.CommonTintColor) is not AssetPropertyDoubleArray4d tint)
                    throw new Refusal("not_supported", "This ready appearance takes no tint: find another one or make your own without ready", a.Where("tint"));
                on.Value = a.Has("tint");
                if (a.Has("tint")) tint.SetValueAsColor(Look.Colour(a, "tint"));
            }
            if (needed("color")) ((AssetPropertyDoubleArray4d)asset.FindByName(Generic.GenericDiffuse)).SetValueAsColor(Look.Colour(a, "color"));
            if (needed("transparency")) Share(Generic.GenericTransparency, a.Number("transparency"));
            if (needed("gloss")) Share(Generic.GenericGlossiness, a.Number("gloss"));
            if (needed("reflection")) foreach (var side in new[] { Generic.GenericReflectivityAt0deg, Generic.GenericReflectivityAt90deg }) Share(side, a.Number("reflection"));
            if (needed("metal")) ((AssetPropertyBoolean)asset.FindByName(Generic.GenericIsMetal)).Value = a.Flag("metal");
            if (needed("picture")) Hang(asset, Generic.GenericDiffuse, a.Group("picture"));
            if (needed("relief")) Hang(asset, Generic.GenericBumpMap, a.Group("relief"));
            if (needed("relief") && a.Group("relief") is { } relief) ((AssetPropertyDouble)asset.FindByName(Generic.GenericBumpAmount)).Value = relief.Has("depth") ? relief.Number("depth") : 1;
        });
    }

    /// <summary>Takes away everything that came with the look this one is made from: a plain grey surface is left.</summary>
    static void Clear(Asset asset, Action<string, double> share)
    {
        foreach (var name in new[] { "description", "keyword" }) ((AssetPropertyString)asset.FindByName(name)).Value = "";
        for (int i = 0; i < asset.Size; i++) if (asset[i].NumberOfConnectedProperties > 0) asset[i].RemoveConnectedAsset();
        ((AssetPropertyDoubleArray4d)asset.FindByName(Generic.GenericDiffuse)).SetValueAsColor(new Color(128, 128, 128));
        foreach (var name in new[] { Generic.CommonTintToggle, Generic.ColorByObject, Generic.GenericIsMetal }) ((AssetPropertyBoolean)asset.FindByName(name)).Value = false;
        foreach (var (name, percent) in new[] { (Generic.GenericTransparency, 0.0), (Generic.GenericGlossiness, 30), (Generic.GenericReflectivityAt0deg, 5), (Generic.GenericReflectivityAt90deg, 5), (Generic.GenericSelfIllumLuminance, 0),
            (Generic.GenericRefractionTranslucencyWeight, 0), (Generic.GenericRefractionIndex, 152), (Generic.GenericCutoutOpacity, 100), (Generic.GenericDiffuseImageFade, 100), (Generic.GenericTransparencyImageFade, 100) }) share(name, percent);
    }

    /// <summary>Puts a picture of the asked size where a value is, or takes it away.</summary>
    static void Hang(Asset asset, string name, Args? given)
    {
        var value = asset.FindByName(name);
        if (value.NumberOfConnectedProperties > 0) value.RemoveConnectedAsset();
        if (given is null) return;
        // Pictures of the library are told by a path inside of it.
        var path = given.Text("path");
        if (!path.Contains("Mats/") && !File.Exists(path)) throw new Refusal("bad_args", $"There is no picture '{path}', the full path to the file is needed", given.Where("path"));
        value.AddConnectedAsset("UnifiedBitmap");
        var map = value.GetSingleConnectedAsset();
        ((AssetPropertyString)map.FindByName(UnifiedBitmap.UnifiedbitmapBitmap)).Value = path;
        ((AssetPropertyBoolean)map.FindByName(UnifiedBitmap.TextureScaleLock)).Value = false;
        foreach (var (side, field) in new[] { (UnifiedBitmap.TextureRealWorldScaleX, "width_mm"), (UnifiedBitmap.TextureRealWorldScaleY, "height_mm") })
        {
            var size = (AssetPropertyDistance)map.FindByName(side);
            size.Value = UnitUtils.Convert(given.Number(field), UnitTypeId.Millimeters, size.GetUnitTypeId());
        }
        if (given.Has("turn_deg")) ((AssetPropertyDouble)map.FindByName(UnifiedBitmap.TextureWAngle)).Value = given.Number("turn_deg");
    }
}

/// <summary>The looks that come with Revit, about two thousand. Reading them takes a second or so, that is why it is done only when one is needed.</summary>
static class Library
{
    public static IList<Asset> All(Document doc) => doc.Application.GetAssets(AssetType.Appearance);
    public static string? Text(Asset asset, string name) => (asset.FindByName(name) as AssetPropertyString)?.Value;
    /// <summary>Parts of the names of its sections and words, which it keeps like ":Masonry/Brick:Default".</summary>
    public static string Parts(Asset asset, string name) => string.Join(", ", (Text(asset, name) ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Where(s => s is not (Localized.Default or "Default")).Distinct());
}

sealed class FindAppearances : EditCommand
{
    public override string Name => "appearance.find";
    public override string Group => "materials";
    public override string Title => "Find a ready material appearance in the Autodesk library. Changes nothing";
    public override string Synonyms => "find texture, find appearance, texture search, material look, find asset";
    public override Field[] Fields =>
    [
        new("find", Kind.Text, "Words, all at once: 'brick red', 'shingle', 'paint matte'"),
        new("limit", Kind.Number, "How many to return, usually 30") { Optional = true, Whole = true, Min = 1, Max = 300 },
    ];

    protected override void Apply(Edit edit)
    {
        var words = edit.Args.Text("find").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // The library also holds parts of its tile patterns: those have no number of their own.
        var found = Library.All(edit.Doc).Where(x => Library.Text(x, "VersionGUID") == x.Name).Select(x => (x.Name, About: Library.Text(x, "description") ?? "", Section: Library.Parts(x, "category"), Words: Library.Parts(x, "keyword")))
            .Where(x => words.All(w => $"{x.Name} {x.About} {x.Section} {x.Words}".Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        foreach (var x in found.Take(edit.Args.Whole("limit", 30))) edit.Row(new JsonObject { ["ready"] = x.Name, ["about"] = x.About, ["section"] = x.Section, ["words"] = x.Words });
        edit.Row(new JsonObject { ["found"] = found.Count });
    }
}
