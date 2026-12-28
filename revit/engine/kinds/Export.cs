using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Files made from the model. Revit writes into an empty folder of its own, the result is checked there
/// and only then moved to the asked place, so nothing is ever overwritten.
/// </summary>
abstract class ExportCommand : FileCommand
{
    public override string Group => "files";

    protected static Field PathField => new("path", Kind.Text, "Full path of the new file");

    /// <summary>The files to be made: full path of each and the elements that go into it.</summary>
    protected abstract (string Path, ElementId[] Views)[] Targets(Work work, Args a);
    /// <summary>The named settings, or null. Looked up before anything is done, or a trial would not notice that there are none.</summary>
    protected static T? Setup<T>(Work work, Args a) where T : Element => a.Has("setup") ? work.Get<T>(a, "setup") : null;
    /// <summary>Makes one file with the given name in the folder.</summary>
    protected abstract void Write(Work work, Args a, ElementId[] views, string folder, string name);
    /// <summary>Why the file is not what was asked, or null.</summary>
    protected abstract string? Wrong(Work work, Args a, ElementId[] views, byte[] file);

    public override string[] CheckFirst(Work work, Args a) => Targets(work, a).Select(t => t.Path).ToArray();

    public override string[] Produce(Work work, Args a)
    {
        var plan = Targets(work, a);
        var folder = Directory.CreateTempSubdirectory("archi-");
        try
        {
            var ready = plan.Select((p, i) =>
            {
                var own = folder.CreateSubdirectory(i.ToString());
                Write(work, a, p.Views, own.FullName, Path.GetFileNameWithoutExtension(p.Path));
                var file = own.GetFiles("*" + Path.GetExtension(p.Path)).SingleOrDefault() ?? throw new Refusal("revit_refused", $"Revit did not make file {p.Path}", a.At);
                var bytes = File.ReadAllBytes(file.FullName);
                if ((bytes.Length == 0 ? "the file is empty" : Wrong(work, a, p.Views, bytes)) is { } why) throw new Refusal("mismatch", $"File {p.Path} came out wrong: {why}. Nothing is written", a.At);
                return (From: file.FullName, To: p.Path);
            }).ToList();
            Place(ready, a);
            return ready.Select(r => r.To).ToArray();
        }
        finally { folder.Delete(true); }
    }

    /// <summary>All the files or none: a repeated command would stumble over a part of them.</summary>
    static void Place(List<(string From, string To)> ready, Args a)
    {
        var placed = new List<string>();
        try
        {
            foreach (var (from, to) in ready)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                placed.Add(to);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            foreach (var path in placed) File.Delete(path);
            throw new Refusal("revit_refused", $"The file was not written: {e.Message}", a.Where("path"));
        }
    }

    /// <summary>The asked path, or one path per part made from it, none of them taken.</summary>
    protected static string[] Free(Args a, string extension, IReadOnlyList<string>? parts = null)
    {
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new Refusal("bad_args", $"The full path of a new {extension} file is needed", a.Where("path"));
        var stem = path[..^extension.Length];
        var all = parts is null ? [path] : parts.Select(p => $"{stem}-{string.Concat(p.Split(Path.GetInvalidFileNameChars()))}{extension}").ToArray();
        if (all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Length) throw new Refusal("bad_args", "The file names come out identical", a.Where("path"));
        if (all.FirstOrDefault(File.Exists) is { } taken) throw new Refusal("exists_different", $"File {taken} already exists, I do not write over it. Name another", a.Where("path"));
        return all;
    }

    protected static bool Starts(byte[] file, string signature) => file.Length >= signature.Length && Encoding.ASCII.GetString(file, 0, signature.Length) == signature;
}

sealed class ExportPdf : ExportCommand
{
    public override string Name => "export.pdf";
    public override string Title => "Sheets to PDF: as one file or each separately";
    public override string Synonyms => "floor plans into one PDF, drawings into one PDF, "
        + "pdf, save as PDF, print, print sheets, single PDF, combine into one PDF, "
        + "save drawings, pdf set";
    public override Field[] Fields =>
    [
        new("sheets", Kind.List, "Sheets in order") { Item = [Field.Ref<ViewSheet>("sheet", "Sheet")] },
        PathField,
        new("separate", Kind.Bool, "Each sheet as a separate file: the sheet number is added to the name") { Optional = true },
        Field.Ref<ExportPDFSettings>("setup", "Settings from the project (pdf_export_setup)") with { Optional = true },
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a)
    {
        var sheets = a.List("sheets").Select(s => work.Get<ViewSheet>(s, "sheet")).ToList();
        Setup<ExportPDFSettings>(work, a);
        return a.Flag("separate")
            ? Free(a, ".pdf", sheets.Select(s => s.SheetNumber).ToList()).Zip(sheets, (p, s) => (p, new[] { s.Id })).ToArray()
            : [(Free(a, ".pdf")[0], sheets.Select(s => s.Id).ToArray())];
    }

    /// <summary>The settings asked for, or sheets in their own size.</summary>
    public static PDFExportOptions Options(Work work, Args a) => Setup<ExportPDFSettings>(work, a)?.GetOptions()
        ?? new PDFExportOptions { ZoomType = ZoomType.Zoom, ZoomPercentage = 100, PaperPlacement = PaperPlacementType.Center, PaperFormat = ExportPaperFormat.Default };

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name)
    {
        using var options = Options(work, a);
        (options.Combine, options.FileName) = (true, name);
        if (!work.Doc.Export(folder, views.ToList(), options)) throw new Refusal("revit_refused", "Revit did not export the PDF", a.At);
    }

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file)
    {
        if (!Starts(file, "%PDF-")) return "this is not a PDF";
        int pages = Regex.Matches(Encoding.Latin1.GetString(file), @"/Type\s*/Page(?![A-Za-z])").Count;
        return pages == views.Length ? null : $"pages: {pages}, but sheets: {views.Length}";
    }
}

sealed class ExportDwg : ExportCommand
{
    public override string Name => "export.dwg";
    public override string Title => "Views and sheets to DWG, each as its own file";
    public override string Synonyms => "autocad, export to autocad, send drawings to consultants, save as DWG, drawings to DWG, sheets to DWG, export to cad, "
        + "send drawings to contractor, save for autocad, dwg files, plans to dwg";
    public override Field[] Fields =>
    [
        new("views", Kind.List, "Views or sheets") { Item = [Field.Ref<View>("view", "View or sheet", Picture.CanDraw)] },
        PathField,
        Field.Ref<ExportDWGSettings>("setup", "Settings from the project (dwg_export_setup)") with { Optional = true },
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a)
    {
        var views = a.List("views").Select(v => work.Get<View>(v, "view")).ToList();
        Setup<ExportDWGSettings>(work, a);
        var targets = Free(a, ".dwg", views.Count == 1 ? null : views.Select(v => v is ViewSheet s ? s.SheetNumber : v.Name).ToList());
        return targets.Zip(views, (p, v) => (p, new[] { v.Id })).ToArray();
    }

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name)
    {
        using var options = Setup<ExportDWGSettings>(work, a)?.GetDWGExportOptions() ?? new DWGExportOptions { MergedViews = true };
        if (!work.Doc.Export(folder, name, views.ToList(), options)) throw new Refusal("revit_refused", "Revit did not export the DWG", a.At);
    }

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file) => Starts(file, "AC10") ? null : "this is not a DWG";
}

sealed class ExportIfc : ExportCommand
{
    public override string Name => "export.ifc";
    public override string Title => "The whole model to IFC4";
    public override string Synonyms => "hand over the model, export the model, model exchange, export to IFC, IFC for permit review, BIM model for review, "
        + "open BIM format, send model to consultants";
    public override Field[] Fields =>
    [
        PathField,
        Field.Ref<IFCCategoryTemplate>("setup", "Which category gets which IFC class and what is not exported: settings from the project (ifc_export_setup). Without them, the usual Revit mapping") with { Optional = true },
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a)
    {
        Setup<IFCCategoryTemplate>(work, a);
        return [(Free(a, ".ifc")[0], [])];
    }

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name)
    {
        var setup = Setup<IFCCategoryTemplate>(work, a)?.Name;
        if (setup is null && new FilteredElementCollector(work.Doc).OfClass(typeof(IFCCategoryTemplate)).Select(t => t.Name).ToList() is { Count: > 0 } kept)
            work.Say($"IFC is exported with the usual category mapping. Settings in the project ({string.Join(", ", kept.Take(5))}) apply only when named in setup");
        // Revit needs an open transaction to export; the group takes its traces out of the model again.
        using var group = new TransactionGroup(work.Doc, "Archi: IFC");
        group.Start();
        new Transactor(work.Doc).Do<object?>("Archi: IFC", a.At, () =>
        {
            using var options = new IFCExportOptions { FileVersion = IFCVersion.IFC4 };
            // The exporter of Revit looks the settings up by this name and passes over the ones that are only made active.
            if (setup is not null) options.AddOption("CategoryMapping", setup);
            if (!work.Doc.Export(folder, name, options)) throw new Refusal("revit_refused", "Revit did not export the IFC", a.At);
            return null;
        });
        group.RollBack();
    }

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file)
    {
        if (!Starts(file, "ISO-10303-21")) return "this is not an IFC";
        var head = Encoding.Latin1.GetString(file, 0, Math.Min(file.Length, 4000));
        return Regex.IsMatch(head, @"FILE_SCHEMA\s*\(\(\s*'IFC4'") ? null : "the schema is not IFC4";
    }
}

sealed class ExportImage : ExportCommand
{
    public override string Name => "export.image";
    public override string Title => "Image of a view or sheet to PNG";
    public override string Synonyms => "screenshot, save as image, render, jpg, picture, view to PNG, png, image for the client, "
        + "room picture, render picture";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View or sheet", Picture.CanDraw), PathField, Picture.WidthField,
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a)
    {
        Screen.CanReturn(work.Doc);
        return [(Free(a, ".png")[0], [work.Get<View>(a, "view").Id])];
    }

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name) =>
        Picture.Draw(work.Doc, (View)work.Doc.GetElement(views[0]), Path.Combine(folder, name + ".png"), Picture.Width(a), a.Where("view"));

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file)
    {
        if (file.Length < 24 || file[0] != 0x89 || Encoding.ASCII.GetString(file, 1, 3) != "PNG") return "this is not a PNG";
        int width = file[16] << 24 | file[17] << 16 | file[18] << 8 | file[19];
        return width == Picture.Width(a) ? null : $"width is {width} instead of {Picture.Width(a)}";
    }
}
