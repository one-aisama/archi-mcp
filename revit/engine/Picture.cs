using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>A picture of the model or of one view. A view made for the picture only is undone afterwards.</summary>
static class Picture
{
    public static readonly Field WidthField = new("width_px", Kind.Number, "Picture width in pixels") { Whole = true, Min = 100, Max = 8000, Optional = true };
    public static readonly Field[] Fields =
    [
        new("path", Kind.Text, "Full path to the .png file"), Field.Ref<View>("view", "An existing view or sheet", CanDraw) with { Optional = true },
        Views3D.FromField with { Optional = true }, Field.Box("box_mm", "Show only what is in the box") with { Optional = true }, WidthField,
    ];

    public static int Width(Args a) => a.Whole("width_px", 1600);
    public static bool CanDraw(Element e) => e is View { IsTemplate: false, CanBePrinted: true } and not ViewSchedule;

    public static JsonObject Take(Document doc, Args a)
    {
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "A full path to a .png file is needed", a.Where("path"));
        if (doc.IsReadOnly || doc.IsModifiable) throw new Refusal("busy", "The file cannot be changed now, not even temporarily");
        Screen.CanReturn(doc);
        if (a.Has("view"))
        {
            var view = new Work(doc).Get<View>(a, "view");
            Draw(doc, view, path, Width(a), a.Where("view"));
            return new JsonObject { ["path"] = path, ["view"] = view.Name };
        }
        var (from, box) = (a.TextOr("from") ?? "southwest", a.Box("box_mm"));
        using var group = new TransactionGroup(doc, "Archi: picture");
        group.Start();
        try { Draw(doc, MakeView(doc, from, box), path, Width(a), a.Where("from")); }
        finally { group.RollBack(); }
        return new JsonObject { ["path"] = path, ["from"] = from };
    }

    /// <summary>Draws one view into the file, over the old one if it is there.</summary>
    public static void Draw(Document doc, View view, string path, int width, string at) => Shoot(doc, view, width, at, ImageFileType.PNG, file =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        file.CopyTo(path, overwrite: true);
    });

    /// <summary>Draws one view and hands the file over. After that it is gone.</summary>
    public static void Shoot(Document doc, View view, int width, string at, ImageFileType type, Action<FileInfo> take)
    {
        var folder = Directory.CreateTempSubdirectory("archi-");
        try
        {
            using var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(folder.FullName, "view"), ZoomType = ZoomFitType.FitToPage, FitDirection = FitDirectionType.Horizontal,
                PixelSize = width, ImageResolution = ImageResolution.DPI_150, HLRandWFViewsFileType = type, ShadowViewsFileType = type,
            };
            options.SetViewsAndSheets([view.Id]);
            var theme = UIThemeManager.CurrentCanvasTheme;
            // The picture takes the colours of the window, and these may be white lines on black.
            if (theme != UITheme.Light) UIThemeManager.CurrentCanvasTheme = UITheme.Light;
            try { doc.ExportImage(options); }
            finally { if (theme != UITheme.Light) UIThemeManager.CurrentCanvasTheme = theme; }
            take(folder.GetFiles().SingleOrDefault() ?? throw new Refusal("revit_refused", "Revit did not make the picture", at));
        }
        finally { folder.Delete(true); }
    }

    static View3D MakeView(Document doc, string from, (XYZ Min, XYZ Max)? box)
    {
        using var t = new Transaction(doc, "Archi: view for the picture");
        t.Start();
        var view = View3D.CreateIsometric(doc, Engine.Draw.FamilyType(doc, ViewFamily.ThreeDimensional));
        view.ViewTemplateId = ElementId.InvalidElementId;
        new Stage(doc).Put(view);
        Views3D.Look(view, Views3D.From.Of(from));
        view.DetailLevel = ViewDetailLevel.Fine;
        view.DisplayStyle = DisplayStyle.ShadingWithEdges;
        var white = new Color(255, 255, 255);
        view.SetBackground(ViewDisplayBackground.CreateGradient(white, white, white));
        if (box is { } part) Cut(doc, view, part);
        foreach (var c in new[] { BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids, BuiltInCategory.OST_VolumeOfInterest })
            if (view.CanCategoryBeHidden(new ElementId(c))) view.SetCategoryHidden(new ElementId(c), true);
        t.Commit();
        return view;
    }

    /// <summary>Leaves only what is inside the box; cut layers are filled with the colour of their material.</summary>
    static void Cut(Document doc, View3D view, (XYZ Min, XYZ Max) box)
    {
        view.SetSectionBox(new BoundingBoxXYZ { Min = box.Min, Max = box.Max });
        var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
        if (solid is null) return;
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().Where(m => m.Color.IsValid))
        {
            m.CutForegroundPatternId = solid.Id;
            m.CutForegroundPatternColor = m.Color;
        }
        if (view.CanCategoryBeHidden(new ElementId(BuiltInCategory.OST_SectionBox))) view.SetCategoryHidden(new ElementId(BuiltInCategory.OST_SectionBox), true);
    }
}
