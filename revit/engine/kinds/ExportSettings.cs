using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Named settings of export that are kept in the project and chosen by name when a file is made.</summary>
abstract class ExportSetupKind<T> : ElementKind where T : Element
{
    public override string Group => "files";
    public override Type UniqueByName => typeof(T);
    public override bool Is(Element e) => e is T;
    public override BuiltInParameter[] Covers => [];
    protected static Field NameField => new("name", Kind.Text, "Settings name");
}

/// <summary>Layers of DWG: only those that differ from what Revit gives by itself are told.</summary>
sealed class DwgSetupKind : ExportSetupKind<ExportDWGSettings>
{
    static readonly Dictionary<string, ACADVersion> Versions = new() { ["2013"] = ACADVersion.R2013, ["2018"] = ACADVersion.R2018 };
    static readonly Dictionary<string, ExportUnit> Units = new() { ["mm"] = ExportUnit.Millimeter, ["cm"] = ExportUnit.Centimeter, ["m"] = ExportUnit.Meter, ["inch"] = ExportUnit.Inch, ["foot"] = ExportUnit.Foot };

    public override string Name => "dwg_export_setup";
    public override string Title => "DWG export settings: category layers, units, version";
    public override string Synonyms => "layers for autocad, dwg layers, dwg export setup, export layer mapping, cad layers";
    public override Field[] Fields =>
    [
        NameField,
        new("unit", Kind.Choice, "Drawing unit") { Options = [.. Units.Keys], Optional = true },
        new("version", Kind.Choice, "DWG version") { Options = [.. Versions.Keys], Optional = true },
        new("shared_coordinates", Kind.Bool, "In shared coordinates") { Optional = true },
        new("merged_views", Kind.Bool, "Views on a sheet into one file, without external references") { Optional = true },
        new("layers", Kind.List, "Own category layers; the others keep Revit layers. If not all are named, those set earlier remain")
        {
            Optional = true, Key = "category", Sparse = true,
            Item =
            [
                new("category", Kind.Text, "Category as in Revit, subcategory after a slash: 'Walls/Common Edges'"),
                new("layer", Kind.Text, "Layer name for projection") { Optional = true },
                new("color", Kind.Number, "AutoCAD color number 1–255") { Optional = true, Whole = true, Min = 1, Max = 255 },
                new("cut_layer", Kind.Text, "Layer name for cut; for a category without its own layers, same as layer") { Optional = true },
                new("cut_color", Kind.Number, "Cut color number 1–255") { Optional = true, Whole = true, Min = 1, Max = 255 },
            ],
        },
    ];

    static string Said(ExportLayerKey key) => key.SubCategoryName.Length == 0 ? key.CategoryName : $"{key.CategoryName}/{key.SubCategoryName}";

    static JsonObject Row(string category, ExportLayerInfo info)
    {
        var row = new JsonObject { ["category"] = category, ["layer"] = info.LayerName, ["cut_layer"] = info.CutLayerName };
        if (info.ColorNumber > 0) row["color"] = info.ColorNumber;
        if (info.CutColorNumber > 0) row["cut_color"] = info.CutColorNumber;
        return row;
    }

    public override JsonObject Read(Work work, Element e)
    {
        using var options = ((ExportDWGSettings)e).GetDWGExportOptions();
        // The table holds only what was set: for all the rest Revit takes its usual layers.
        var table = options.GetExportLayerTable();
        var layers = table.GetKeys().Where(k => k.SpecialType == SpecialType.Default).Select(k => (Name: Said(k), Row: Row(Said(k), table[k])))
            .OrderBy(x => x.Name, StringComparer.CurrentCulture).Select(x => (JsonNode)x.Row).ToArray();
        var values = new JsonObject { ["name"] = e.Name, ["shared_coordinates"] = options.SharedCoords, ["merged_views"] = options.MergedViews, ["layers"] = new JsonArray(layers) };
        if (Units.FirstOrDefault(u => u.Value == options.TargetUnit).Key is { } unit) values["unit"] = unit;
        if (Versions.FirstOrDefault(v => v.Value == options.FileVersion).Key is { } version) values["version"] = version;
        return values;
    }

    static ExportLayerKey Key(Document doc, Args row)
    {
        var asked = row.Text("category").Split('/', 2);
        var all = doc.Settings.Categories.Cast<Category>().ToList();
        var category = all.FirstOrDefault(c => Work.Same(c.Name, asked[0]))
            ?? throw new Refusal("not_found", $"There is no category '{asked[0]}'. Similar: {Work.Like(all.Select(c => c.Name), asked[0])}", row.Where("category"));
        if (asked.Length == 1) return new(category.Name, "", SpecialType.Default);
        var subs = category.SubCategories.Cast<Category>().ToList();
        var sub = subs.FirstOrDefault(c => Work.Same(c.Name, asked[1]))
            ?? throw new Refusal("not_found", $"There is no subcategory '{asked[1]}' in '{category.Name}'. Similar: {Work.Like(subs.Select(c => c.Name), asked[1])}", row.Where("category"));
        return new(category.Name, sub.Name, SpecialType.Default);
    }

    static void Put(Document doc, DWGExportOptions options, Args a)
    {
        if (a.New("unit")) options.TargetUnit = Units[a.Text("unit")];
        if (a.New("version")) options.FileVersion = Versions[a.Text("version")];
        if (a.New("shared_coordinates")) options.SharedCoords = a.Flag("shared_coordinates");
        if (a.New("merged_views")) options.MergedViews = a.Flag("merged_views");
        if (!a.New("layers")) return;
        var table = options.GetExportLayerTable();
        foreach (var row in a.List("layers"))
        {
            var key = Key(doc, row);
            var info = table.ContainsKey(key) ? table[key] : new ExportLayerInfo();
            if (row.Has("layer")) info.LayerName = row.Text("layer");
            // A layer for cuts that is there already is not touched without a word.
            if (row.Has("cut_layer")) info.CutLayerName = row.Text("cut_layer");
            else if (row.Has("layer") && string.IsNullOrEmpty(info.CutLayerName)) info.CutLayerName = info.LayerName;
            if (row.Has("color")) info.ColorNumber = (int)row.Number("color");
            if (row.Has("cut_color")) info.CutColorNumber = (int)row.Number("cut_color");
            if (table.ContainsKey(key)) table.Remove(key);
            table.Add(key, info);
        }
        options.SetExportLayerTable(table);
    }

    public override Element Create(Work work, Args a)
    {
        using var options = new DWGExportOptions();
        Put(work.Doc, options, a);
        return ExportDWGSettings.Create(work.Doc, a.Text("name"), options);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var setup = (ExportDWGSettings)e;
        if (a.New("name")) Rename(e, a);
        using var options = setup.GetDWGExportOptions();
        Put(work.Doc, options, a);
        setup.SetDWGExportOptions(options);
        return true;
    }
}

sealed class PdfSetupKind : ExportSetupKind<ExportPDFSettings>
{
    static readonly Dictionary<string, ColorDepthType> Colors = new() { ["color"] = ColorDepthType.Color, ["gray"] = ColorDepthType.GrayScale, ["black"] = ColorDepthType.BlackLine };
    static readonly Dictionary<string, PageOrientationType> Ways = new() { ["auto"] = PageOrientationType.Auto, ["portrait"] = PageOrientationType.Portrait, ["landscape"] = PageOrientationType.Landscape };
    static readonly Dictionary<string, ExportPaperFormat> Papers = new()
    {
        ["sheet"] = ExportPaperFormat.Default, ["A0"] = ExportPaperFormat.ISO_A0, ["A1"] = ExportPaperFormat.ISO_A1, ["A2"] = ExportPaperFormat.ISO_A2, ["A3"] = ExportPaperFormat.ISO_A3, ["A4"] = ExportPaperFormat.ISO_A4,
    };
    static readonly (string Name, Func<PDFExportOptions, bool> Get, Action<PDFExportOptions, bool> Set, string Title)[] Flags =
    [
        ("hide_crop", o => o.HideCropBoundaries, (o, v) => o.HideCropBoundaries = v, "Hide crop boundaries"),
        ("hide_reference_planes", o => o.HideReferencePlane, (o, v) => o.HideReferencePlane = v, "Hide reference planes"),
        ("hide_scope_boxes", o => o.HideScopeBoxes, (o, v) => o.HideScopeBoxes = v, "Hide scope boxes"),
        ("hide_unreferenced_tags", o => o.HideUnreferencedViewTags, (o, v) => o.HideUnreferencedViewTags = v, "Hide unreferenced view tags"),
        ("mask_coincident", o => o.MaskCoincidentLines, (o, v) => o.MaskCoincidentLines = v, "Mask coincident lines"),
        ("thin_halftone", o => o.ReplaceHalftoneWithThinLines, (o, v) => o.ReplaceHalftoneWithThinLines = v, "Replace halftone with thin lines"),
        ("raster", o => o.AlwaysUseRaster, (o, v) => o.AlwaysUseRaster = v, "Always raster"),
    ];

    public override string Name => "pdf_export_setup";
    public override string Title => "PDF export settings: color, sheet, scale, what not to print";
    public override string Synonyms => "PDF print settings, color or black and white PDF, PDF options, pdf settings, pdf export setup";
    public override Field[] Fields =>
    [
        NameField,
        new("colors", Kind.Choice, "color: in color, gray: grayscale, black: black lines") { Options = [.. Colors.Keys], Optional = true },
        new("paper", Kind.Choice, "Paper: sheet, the size of the sheet itself, or A0–A4") { Options = [.. Papers.Keys], Optional = true },
        new("orientation", Kind.Choice, "Orientation of A0–A4 paper; with paper: sheet the sheet itself sets it") { Options = [.. Ways.Keys], Optional = true },
        new("zoom_percent", Kind.Number, "Print scale in percent; 0: fit to page") { Optional = true, Whole = true, Min = 0, Max = 500 },
        .. Flags.Select(f => new Field(f.Name, Kind.Bool, f.Title) { Optional = true }),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        using var options = ((ExportPDFSettings)e).GetOptions();
        var values = new JsonObject { ["name"] = e.Name, ["zoom_percent"] = options.ZoomType == ZoomType.FitToPage ? 0 : options.ZoomPercentage };
        if (Colors.FirstOrDefault(c => c.Value == options.ColorDepth).Key is { } color) values["colors"] = color;
        var way = Ways.First(w => w.Value == options.PaperOrientation).Key;
        values["paper"] = Papers.FirstOrDefault(p => p.Value == options.PaperFormat).Key ?? options.PaperFormat.ToString();
        // Revit keeps it and passes it over.
        values["orientation"] = options.PaperFormat == ExportPaperFormat.Default && way != "auto" ? $"{way}, but has no effect: paper follows the sheet" : way;
        foreach (var f in Flags) values[f.Name] = f.Get(options);
        return values;
    }

    static void Put(PDFExportOptions options, Args a)
    {
        if (a.New("colors")) options.ColorDepth = Colors[a.Text("colors")];
        if (a.New("paper"))
        {
            options.PaperFormat = Papers[a.Text("paper")];
            if (options.PaperFormat == ExportPaperFormat.Default) options.PaperOrientation = PageOrientationType.Auto;
        }
        if (a.Named("orientation") && a.Text("orientation") != "auto" && options.PaperFormat == ExportPaperFormat.Default)
            throw new Refusal("bad_args", "The paper now follows the sheet, the sheet itself sets the orientation, and this one would have no effect. Name paper together with it: A0, A1, A2, A3 or A4", a.Where("orientation"));
        if (a.New("orientation")) options.PaperOrientation = Ways[a.Text("orientation")];
        if (a.New("zoom_percent"))
        {
            var zoom = (int)a.Number("zoom_percent");
            options.ZoomType = zoom == 0 ? ZoomType.FitToPage : ZoomType.Zoom;
            if (zoom > 0) options.ZoomPercentage = zoom;
        }
        foreach (var f in Flags) if (a.New(f.Name)) f.Set(options, a.Flag(f.Name));
    }

    public override Element Create(Work work, Args a)
    {
        using var options = new PDFExportOptions();
        Put(options, a);
        return ExportPDFSettings.Create(work.Doc, a.Text("name"), options);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var setup = (ExportPDFSettings)e;
        if (a.New("name")) Rename(e, a);
        using var options = setup.GetOptions();
        Put(options, a);
        setup.SetOptions(options);
        // Another paper brings the orientation into force or takes it away.
        if (a.New("paper") && !a.Named("orientation")) a.Yield("orientation", Read(work, e)["orientation"]?.DeepClone());
        return true;
    }
}

/// <summary>Which IFC entity each category becomes.</summary>
sealed class IfcSetupKind : ExportSetupKind<IFCCategoryTemplate>
{
    public override string Name => "ifc_export_setup";
    public override string Title => "IFC export settings: which category gets which IFC class and what is not exported; they apply in export.ifc when named in setup";
    public override string Synonyms => "category to IFC class mapping, what not to export to IFC, IFC classes, IFC settings, ifc mapping, ifc export setup";
    public override Field[] Fields =>
    [
        NameField,
        new("categories", Kind.List, "Mappings that differ from the usual ones. If not all are named, the others remain")
        {
            Optional = true, Key = "category", Sparse = true,
            Item =
            [
                new("category", Kind.Text, "Category as in Revit, subcategory after a slash"),
                new("entity", Kind.Text, "IFC class, e.g. IfcWall") { Optional = true },
                new("type", Kind.Text, "Subtype (PredefinedType)") { Optional = true },
                new("export", Kind.Bool, "false: do not export the category") { Optional = true },
            ],
        },
    ];

    static string Said(ExportIFCCategoryKey key) => key.SubCategoryName.Length == 0 ? key.CategoryName : $"{key.CategoryName}/{key.SubCategoryName}";

    static JsonObject Row(string category, ExportIFCCategoryInfo info) => new()
    {
        ["category"] = category, ["entity"] = info.IFCEntityName, ["type"] = info.IFCPredefinedType, ["export"] = info.IFCExportFlag,
    };

    public override JsonObject Read(Work work, Element e)
    {
        var table = ((IFCCategoryTemplate)e).GetCategoryMappingTable(work.Doc);
        var rows = table.Where(x => !x.Value.IsDefault()).Select(x => (Name: Said(x.Key), Row: Row(Said(x.Key), x.Value))).OrderBy(x => x.Name, StringComparer.CurrentCulture).Select(x => (JsonNode)x.Row).ToArray();
        return new() { ["name"] = e.Name, ["categories"] = new JsonArray(rows) };
    }

    static void Put(Work work, IFCCategoryTemplate template, Args a)
    {
        if (!a.New("categories")) return;
        var table = template.GetCategoryMappingTable(work.Doc);
        foreach (var row in a.List("categories"))
        {
            var (key, info) = table.FirstOrDefault(x => Work.Same(Said(x.Key), row.Text("category")));
            if (key is null) throw new Refusal("not_found", $"There is no category '{row.Text("category")}' in the IFC table. Similar: {Work.Like(table.Keys.Select(Said), row.Text("category"))}", row.Where("category"));
            if (row.Has("entity")) info.IFCEntityName = row.Text("entity");
            if (row.Has("type")) info.IFCPredefinedType = row.Text("type");
            if (row.Has("export")) info.IFCExportFlag = row.Flag("export");
            template.SetMappingInfo(key, info);
        }
    }

    public override Element Create(Work work, Args a)
    {
        var made = IFCCategoryTemplate.Create(work.Doc, a.Text("name"));
        made.UpdateCategoryList(work.Doc);
        Put(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) Rename(e, a);
        Put(work, (IFCCategoryTemplate)e, a);
        return true;
    }
}
