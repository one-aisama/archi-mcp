using System;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The other formats Revit writes, one command for all of them.</summary>
sealed class ExportMore : ExportCommand
{
    const string Dxf = "dxf", Dgn = "dgn", Fbx = "fbx", Obj = "obj", Stl = "stl", Sat = "sat", Step = "step", Navisworks = "navisworks", Gbxml = "gbxml";
    static readonly string[] Formats = [Dxf, Dgn, Fbx, Obj, Stl, Sat, Step, Navisworks, Gbxml];
    /// <summary>These are made of one three-dimensional view.</summary>
    static bool Spatial(string format) => format is Fbx or Obj or Stl or Sat or Step;
    static bool Flat(string format) => format is Dxf or Dgn;
    static string Extension(string format) => format switch { Step => ".step", Navisworks => ".nwc", Gbxml => ".xml", _ => "." + format };

    public override string Name => "export.more";
    public override string Title => "Export to DXF, DGN, FBX, OBJ, STL, SAT, STEP, Navisworks or gbXML";
    public override string Synonyms => "navisworks, 3D printing, mesh for rendering, export to FBX, export to NWC, stl, STL for printer, FBX for visualizer, gbXML for energy analysis";
    public override Field[] Fields =>
    [
        new("format", Kind.Choice, "Format. dxf and dgn: from views and sheets; fbx, obj, stl, sat, step: from a 3D view; navisworks: the whole model (the exporter must be installed); gbxml: from the energy model of the project") { Options = Formats },
        PathField,
        new("views", Kind.List, "For dxf and dgn: views and sheets, each as its own file; for fbx, obj, stl, sat, step: one 3D view") { Optional = true, Item = [Field.Ref<View>("view", "View or sheet", Picture.CanDraw)] },
    ];

    protected override (string, ElementId[])[] Targets(Work work, Args a)
    {
        var format = a.Text("format");
        var views = a.List("views").Select(v => work.Get<View>(v, "view")).ToList();
        if (Flat(format) && views.Count == 0) throw new Refusal("bad_args", "Name views or sheets", a.Where("views"));
        if (Spatial(format) && (views.Count != 1 || views[0] is not View3D)) throw new Refusal("bad_args", "Exactly one 3D view is needed (model_view.create makes it)", a.Where("views"));
        if (!Flat(format) && !Spatial(format) && views.Count > 0) throw new Refusal("bad_args", "No views are named for this format", a.Where("views"));
        if (format == Navisworks && !OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
            throw new Refusal("not_supported", "The Navisworks exporter is not installed in this Revit: it is installed separately (Navisworks NWC Export Utility from Autodesk)", a.Where("format"));
        if (format == Gbxml && Autodesk.Revit.DB.Analysis.EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(work.Doc) is null)
            throw new Refusal("not_supported", "There is no energy model in the project: energy_model.create creates it first", a.Where("format"));
        var targets = Free(a, Extension(format), Flat(format) && views.Count > 1 ? views.Select(v => v is ViewSheet s ? s.SheetNumber : v.Name).ToList() : null);
        return Flat(format) ? targets.Zip(views, (p, v) => (p, new[] { v.Id })).ToArray() : [(targets[0], views.Select(v => v.Id).ToArray())];
    }

    protected override void Write(Work work, Args a, ElementId[] views, string folder, string name)
    {
        var (doc, format) = (work.Doc, a.Text("format"));
        using var set = new ViewSet();
        foreach (var id in views) set.Insert((View)doc.GetElement(id));
        // Some of these exports want an open transaction; the group takes any trace of it out of the model again.
        using var group = new TransactionGroup(doc, "Archi: export");
        group.Start();
        new Transactor(doc).Do<object?>("Archi: export", a.At, () =>
        {
            bool done = true;
            switch (format)
            {
                case Dxf: { using var o = new DXFExportOptions(); done = doc.Export(folder, name, views.ToList(), o); break; }
                case Dgn: { using var o = new DGNExportOptions { MergedViews = true, SeedName = Seed((View)doc.GetElement(views[0])) }; done = doc.Export(folder, name, views.ToList(), o); break; }
                case Fbx: { var o = new FBXExportOptions(); done = doc.Export(folder, name, set, o); break; }
                case Obj: { using var o = new OBJExportOptions { ViewId = views[0] }; done = doc.Export(folder, name, o); break; }
                case Stl: { using var o = new STLExportOptions { ViewId = views[0] }; done = doc.Export(folder, name, o); break; }
                case Sat: { using var o = new SATExportOptions(); done = doc.Export(folder, name, views.ToList(), o); break; }
                case Step: { using var o = new STEPExportOptions { ViewId = views[0] }; done = doc.Export(folder, name, o); break; }
                case Navisworks: { using var o = new NavisworksExportOptions { ExportScope = NavisworksExportScope.Model }; doc.Export(folder, name, o); break; }
                default:
                    // The model is let out only as what it was made of, and it does not say which that is.
                    foreach (var kind in new[] { ExportEnergyModelType.BuildingElement, ExportEnergyModelType.SpatialElement, ExportEnergyModelType.AnalysisMode })
                    {
                        using var o = new GBXMLExportOptions { ExportEnergyModelType = kind };
                        try { done = doc.Export(folder, name, o); break; }
                        catch (Autodesk.Revit.Exceptions.ArgumentException) when (kind != ExportEnergyModelType.AnalysisMode) { }
                    }
                    break;
            }
            if (!done) throw new Refusal("revit_refused", $"Revit did not export {format}", a.At);
            return null;
        });
        group.RollBack();
    }

    /// <summary>Revit writes no DGN without a file to begin from, and brings its own.</summary>
    static string Seed(View view) => Path.Combine(Path.GetDirectoryName(typeof(Document).Assembly.Location)!, "ACADInterop", view is View3D ? "V8-Metric-Seed3D.dgn" : "V8-Metric-Seed2D.dgn");

    protected override string? Wrong(Work work, Args a, ElementId[] views, byte[] file)
    {
        string Head(int n) => Encoding.Latin1.GetString(file, 0, Math.Min(file.Length, n));
        return a.Text("format") switch
        {
            Dxf => Head(400).Contains("SECTION") || Starts(file, "AutoCAD Binary DXF") ? null : "this is not a DXF",
            Dgn => file.Length > 8 && file[0] == 0xD0 && file[1] == 0xCF ? null : "this is not a DGN version V8",
            Fbx => Starts(file, "Kaydara FBX Binary") || Head(200).Contains("FBX") ? null : "this is not an FBX",
            Obj => Head(20000).Contains("\nv ") ? null : "the OBJ has no vertex",
            Stl => file.Length > 134 || Head(6) == "solid " ? null : "the STL has no triangle",
            Sat => Head(300).Contains("ACIS") || char.IsAsciiDigit((char)file[0]) ? null : "this is not a SAT",
            Step => Starts(file, "ISO-10303-21") ? null : "this is not a STEP",
            Gbxml => Head(2000).Contains("<gbXML") ? null : "this is not a gbXML",
            _ => null,
        };
    }
}
