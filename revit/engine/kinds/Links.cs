using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.IFC;
using Autodesk.Revit.DB.PointClouds;

namespace Archi.Revit.Engine;

/// <summary>Other files shown inside the model: Revit and IFC links, drawings, pictures, point clouds.</summary>
static class Links
{
    public static Field PathField(string title) => new("path", Kind.Text, title) { Alike = (_, asked, got) => SameFile(asked, got.GetValue<string>()) };

    /// <summary>Where the origin of the file stands: the same three values for everything that is placed by its origin.</summary>
    public static Field[] Placing =>
    [
        new("at_mm", Kind.Point, "Where the origin of the file goes [x, y], mm") { Optional = true, Moves = true },
        Field.Mm("elevation_mm", "Elevation of the file origin") with { Optional = true, Moves = true },
        new("angle_deg", Kind.Number, "Counterclockwise rotation, degrees") { Optional = true, Moves = true, Min = -360, Max = 360 },
    ];

    public static bool SameFile(string asked, string got) =>
        Path.IsPathFullyQualified(got) && Path.IsPathFullyQualified(asked)
            ? string.Equals(Path.GetFullPath(asked), Path.GetFullPath(got), StringComparison.OrdinalIgnoreCase)
            // An imported drawing keeps only the name of its file, without extension and numbered when taken.
            : string.Equals(Path.GetFileNameWithoutExtension(asked), Regex.Replace(got, @" \(\d+\)$", ""), StringComparison.OrdinalIgnoreCase);

    public static string Existing(Args a, params string[] extensions)
    {
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path)) throw new Refusal("bad_args", "A full path to the file is needed", a.Where("path"));
        if (!extensions.Contains(Path.GetExtension(path).ToLowerInvariant())) throw new Refusal("bad_args", $"A file {string.Join(", ", extensions)} is needed", a.Where("path"));
        return File.Exists(path) ? Path.GetFullPath(path) : throw new Refusal("not_found", $"There is no file {path}", a.Where("path"));
    }

    /// <summary>Whether the shared coordinates of the link's origin are those of the place where it stands. Unknown while unloaded.</summary>
    public static bool? OnShared(Document doc, RevitLinkInstance instance)
    {
        if (instance.GetLinkDocument() is not { } linked) return null;
        var t = instance.GetTotalTransform();
        ProjectPosition own = linked.ActiveProjectLocation.GetProjectPosition(XYZ.Zero), here = doc.ActiveProjectLocation.GetProjectPosition(t.Origin);
        var turned = here.Angle + Math.Atan2(t.BasisX.Y, t.BasisX.X) - own.Angle;
        return Math.Abs(here.EastWest - own.EastWest) < 1e-4 && Math.Abs(here.NorthSouth - own.NorthSouth) < 1e-4
            && Math.Abs(here.Elevation - own.Elevation) < 1e-4 && Math.Abs(Math.IEEERemainder(turned, 2 * Math.PI)) < 1e-6;
    }

    public static void ReadPlacing(Element e, JsonObject values)
    {
        var t = ((Instance)e).GetTotalTransform();
        var angle = (Math.Atan2(t.BasisX.Y, t.BasisX.X) * 180 / Math.PI + 360) % 360;
        values["at_mm"] = Plan.Point(t.Origin);
        values["elevation_mm"] = t.Origin.Z.Mm();
        values["angle_deg"] = Wire.Tidy(angle > 359.9995 ? 0 : angle);
    }

    /// <summary>Turns about the origin of the file first, then carries the origin to its place.</summary>
    public static void Place(Element e, Args a)
    {
        if (!a.AnyNew("at_mm", "elevation_mm", "angle_deg")) return;
        var (doc, pinned) = (e.Document, e.Pinned);
        e.Pinned = false;
        var t = ((Instance)e).GetTotalTransform();
        if (a.New("angle_deg"))
        {
            var turn = a.Number("angle_deg") * Math.PI / 180 - Math.Atan2(t.BasisX.Y, t.BasisX.X);
            if (Math.Abs(Math.IEEERemainder(turn, 2 * Math.PI)) > 1e-9) ElementTransformUtils.RotateElement(doc, e.Id, Line.CreateUnbound(t.Origin, XYZ.BasisZ), turn);
            doc.Regenerate();
            t = ((Instance)e).GetTotalTransform();
        }
        var at = a.New("at_mm") ? Plan.At(a.Point("at_mm")) : new XYZ(t.Origin.X, t.Origin.Y, 0);
        var target = new XYZ(at.X, at.Y, a.New("elevation_mm") ? a.Number("elevation_mm").Ft() : t.Origin.Z);
        if (!target.IsAlmostEqualTo(t.Origin, 1e-9)) ElementTransformUtils.MoveElement(doc, e.Id, target - t.Origin);
        e.Pinned = pinned;
    }

    /// <summary>The path of the file an element type was loaded from, or null when the file was copied into the model.</summary>
    public static string? FileOf(Element type) =>
        type.IsExternalFileReference() ? ModelPathUtils.ConvertModelPathToUserVisiblePath(type.GetExternalFileReference().GetAbsolutePath()) : null;

    /// <summary>A link by its name, its file name or its id.</summary>
    public static RevitLinkInstance? Instance(Work work, string asked)
    {
        if (work.Find(asked, typeof(Element)) is RevitLinkInstance known) return known;
        var links = new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().ToList();
        var same = links.Where(l => Work.Same(l.Name, asked)).ToList();
        if (same.Count == 0)
            same = links.Where(l => l.Name.Split(" : ")[0] is var file && (Work.Same(file, asked) || Work.Same(Path.GetFileNameWithoutExtension(file), asked))).ToList();
        if (same.Count == 0 && long.TryParse(asked, out var number)) return work.Doc.GetElement(new ElementId(number)) as RevitLinkInstance;
        return same.Count <= 1 ? same.FirstOrDefault() : throw new Refusal("ambiguous", $"There are several links '{asked}': {string.Join("; ", same.Select(l => $"{l.Name} ({l.UniqueId})"))}");
    }

    public static string Names(Document doc) =>
        string.Join("; ", new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Select(l => l.Name).Take(10)) is { Length: > 0 } names ? names : "there are no links";
}

/// <summary>
/// The model that stands between an IFC file and its link: Revit keeps it beside the file. When the link is loaded again, Revit
/// brings it up to date by itself, but only a model that it has read for reference. In one with walls of its own the new
/// ones are laid over the old.
/// </summary>
static class IfcModel
{
    const string Tail = ".RVT";
    public static string Beside(string ifc) => ifc + Tail;

    /// <summary>The IFC file behind a link, or null when the link is to a model of Revit.</summary>
    public static string? FileOf(RevitLinkType type) => Links.FileOf(type) is { } file && file.EndsWith(".ifc" + Tail, StringComparison.OrdinalIgnoreCase) ? file[..^Tail.Length] : null;

    public static Document? Loaded(RevitLinkType type) => new FilteredElementCollector(type.Document).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().FirstOrDefault(i => i.GetTypeId() == type.Id)?.GetLinkDocument();

    /// <summary>What a model read for reference tells about its file.</summary>
    static string Told(Document model, string name) => model.ProjectInformation?.LookupParameter(name)?.AsString() ?? "";
    static bool ForReference(Document model) => Told(model, "Original IFC File Size").Length > 0;
    /// <summary>It was read from the file as the file is now. The moment is kept to a second.</summary>
    public static bool IsCurrent(Document model, string ifc) => ForReference(model) && new FileInfo(ifc) is { Exists: true } file && Told(model, "Original IFC File Size") == file.Length.ToString()
        && long.TryParse(Told(model, "Revit File Last Updated"), out var moment) && file.LastWriteTimeUtc.Ticks - moment is >= 0 and < TimeSpan.TicksPerSecond;

    /// <summary>What came out of the file. The rest of the model belongs to the template.</summary>
    public static int Count(Document model) => new FilteredElementCollector(model).OfClass(typeof(DirectShape)).GetElementCount();

    /// <summary>Before a link is made: the model beside the file has to be the file as it is now.</summary>
    public static void Prepare(Work work, string ifc, string at)
    {
        var (app, model) = (work.Doc.Application, Beside(ifc));
        if (File.Exists(model))
        {
            if (See(app, model, old => IsCurrent(old, ifc), out var held)) return;
            if (held) throw new Refusal("busy", $"This IFC is already linked to another open project, and there it is in its previous version. Update the link in that project (link.reload) or close it, then link it here", at);
            work.Say($"A model {Path.GetFileName(model)} from a previous version or read in another way lay next to the file: it was read from the IFC anew");
        }
        Make(app, ifc, at);
    }

    /// <summary>Looks into a model on the disk. One that is open or linked already is only looked at, never closed.</summary>
    static T See<T>(Autodesk.Revit.ApplicationServices.Application app, string model, Func<Document, T> look, out bool held)
    {
        var open = app.Documents.Cast<Document>().FirstOrDefault(d => string.Equals(d.PathName, model, StringComparison.OrdinalIgnoreCase));
        var seen = open ?? app.OpenDocumentFile(model);
        held = open is not null || seen.IsLinked;
        try { return look(seen); }
        finally { if (!held) seen.Close(false); }
    }

    static void Make(Autodesk.Revit.ApplicationServices.Application app, string ifc, string at)
    {
        using var options = new IFCImportOptions { Action = IFCImportAction.Open, Intent = IFCImportIntent.Reference };
        Document made;
        try { made = app.OpenIFCDocument(ifc, options); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not read the IFC: {e.Message}", at); }
        try
        {
            using var over = new SaveAsOptions { OverwriteExistingFile = true };
            made.SaveAs(Beside(ifc), over);
        }
        catch (Exception e) when (e is Autodesk.Revit.Exceptions.ApplicationException or IOException or UnauthorizedAccessException)
        {
            throw new Refusal("revit_refused", $"Revit keeps the IFC model next to the file itself, and writing {Beside(ifc)} failed: {e.Message}. Put the IFC into a folder that can be written to", at);
        }
        finally { made.Close(false); }
    }

    /// <summary>Reads the file once more, or another one into the same link. Runs outside of any change.</summary>
    public static LinkLoadResult Reload(Work work, RevitLinkType type, string? other, string at)
    {
        var (doc, ifc) = (work.Doc, FileOf(type)!);
        if (other is not null && !string.Equals(other, ifc, StringComparison.OrdinalIgnoreCase))
        {
            Prepare(work, other, at);
            using var transaction = new Transaction(doc, "Archi: another IFC for the link");
            transaction.Start();
            if (!type.UpdateFromIFC(doc, other, Beside(other), false)) throw new Refusal("revit_refused", $"Revit did not give this link the file {other}", at);
            transaction.Commit();
            return type.Reload();
        }
        if (Loaded(type) is { } now ? !ForReference(now) : File.Exists(Beside(ifc)) && !See(doc.Application, Beside(ifc), ForReference, out _))
        {
            // Revit must not see the file changed under a loaded link.
            if (RevitLinkType.IsLoaded(doc, type.Id)) type.Unload(null);
            Make(doc.Application, ifc, at);
            work.Say("The previous model of this link was read in another way, and the new elements would lie over the old ones: it was built anew. Dimensions and tags that stood on elements of the link may have become detached");
        }
        return type.Reload();
    }
}

sealed class RevitLinkKind : ElementKind
{
    public override string Name => "link_revit";
    public override string Group => "links";
    public override string Title => "link to a Revit or IFC file";
    public override string Synonyms => "attach a model, structural engineer's model, architect's model, consultant model, load a link, link model, Revit link, structural model from consultants, "
        + "architectural model, load structure, attach architecture, link files, insert linked model";
    public override bool Is(Element e) => e is RevitLinkInstance && TypeOfLink(e) is { IsNestedLink: false };
    public override Field[] Fields =>
    [
        Links.PathField("Full path of the .rvt or .ifc file. A second instance of the same link: the same path and another place"),
        .. Links.Placing,
        new("by_shared", Kind.Bool, "Place by shared coordinates; reads as 'placed by them'") { Optional = true, Computed = true },
        new("overlay", Kind.Bool, "true: overlay (does not carry further when this file is itself linked), false: attachment") { Optional = true },
        new("relative_path", Kind.Bool, "Store the path relative to this file") { Optional = true },
    ];

    static RevitLinkType? TypeOfLink(Element e) => e.Document.GetElement(e.GetTypeId()) as RevitLinkType;

    static string? PathOf(RevitLinkType type) => IfcModel.FileOf(type) ?? Links.FileOf(type);

    public override JsonObject Read(Work work, Element e)
    {
        var (instance, type) = ((RevitLinkInstance)e, TypeOfLink(e)!);
        var values = new JsonObject { ["path"] = PathOf(type) ?? type.Name };
        Links.ReadPlacing(e, values);
        values["by_shared"] = Links.OnShared(work.Doc, instance);
        values["overlay"] = type.AttachmentType == AttachmentType.Overlay;
        values["relative_path"] = type.PathType == PathType.Relative;
        return values;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        values["loaded"] = RevitLinkType.IsLoaded(work.Doc, e.GetTypeId());
        if (((RevitLinkInstance)e).GetLinkDocument() is not { } linked) return;
        var ifc = IfcModel.FileOf(TypeOfLink(e)!);
        values["elements"] = ifc is not null ? IfcModel.Count(linked) : new FilteredElementCollector(linked).WhereElementIsNotElementType().Count(x => x.Category is not null);
        if (ifc is not null) values["file_changed_since"] = !IfcModel.IsCurrent(linked, ifc);
    }

    public override string KnownBy => "path";
    /// <summary>The instance of this file that already stands where it is asked for.</summary>
    public override Element? Twin(Work work, Args a) =>
        new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Where(Is).FirstOrDefault(e =>
        {
            var now = ReadBack(work, e);
            if (!Links.PathField("").Alike!(work, a.Text("path"), now["path"]!)) return false;
            if (a.Flag("by_shared")) return !a.AnyNew("at_mm", "elevation_mm", "angle_deg") && now["by_shared"]?.GetValue<bool>() == true;
            var t = ((Instance)e).GetTotalTransform();
            var at = a.Has("at_mm") ? Plan.At(a.Point("at_mm")) : XYZ.Zero;
            var z = a.Has("elevation_mm") ? a.Number("elevation_mm").Ft() : 0;
            var angle = a.Has("angle_deg") ? a.Number("angle_deg") : 0;
            return t.Origin.DistanceTo(new XYZ(at.X, at.Y, z)).Mm() <= Sheet.LengthTolerance && Math.Abs(Math.IEEERemainder(now["angle_deg"]!.GetValue<double>() - angle, 360)) < 0.001;
        });

    /// <summary>A model is made of the IFC file first: Revit links that model and remembers the file behind it.</summary>
    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null || !a.Text("path").EndsWith(".ifc", StringComparison.OrdinalIgnoreCase)) return null;
        var path = Links.Existing(a, ".ifc");
        if (Loaded(work.Doc, path) is not { } type) IfcModel.Prepare(work, path, a.Where("path"));
        else if (IfcModel.Loaded(type) is { } linked && !IfcModel.IsCurrent(linked, path)) work.Say("This IFC is already linked, and the link holds the previous version of the file: link.reload updates it");
        return null;
    }

    static RevitLinkType? Loaded(Document doc, string path) => new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
        .FirstOrDefault(t => !t.IsNestedLink && PathOf(t) is { } own && string.Equals(own, path, StringComparison.OrdinalIgnoreCase));

    public override Element Create(Work work, Args a)
    {
        var (doc, path) = (work.Doc, Links.Existing(a, ".rvt", ".ifc"));
        if (string.Equals(path, doc.PathName, StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "A file cannot be linked to itself", a.Where("path"));
        var relative = a.Has("relative_path") && a.Flag("relative_path");
        if (relative && doc.PathName.Length == 0) throw new Refusal("not_supported", "Only a saved file has a relative path: first revit_file, action=save", a.Where("relative_path"));
        if (a.Flag("by_shared") && a.AnyNew("at_mm", "elevation_mm", "angle_deg")) throw new Refusal("bad_args", "With by_shared the place is taken from the coordinates: at_mm, elevation_mm and angle_deg are not named", a.Where("by_shared"));
        var type = Loaded(doc, path);
        if (type is null)
        {
            using var options = new RevitLinkOptions(relative);
            var result = path.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase)
                ? RevitLinkType.CreateFromIFC(doc, path, IfcModel.Beside(path), false, options)
                : RevitLinkType.Create(doc, ModelPathUtils.ConvertUserVisiblePathToModelPath(path), options);
            if (!LinkLoadResult.IsCodeSuccess(result.LoadResult)) throw new Refusal("revit_refused", $"Revit did not link the file: {result.LoadResult}", a.Where("path"));
            type = (RevitLinkType)doc.GetElement(result.ElementId);
        }
        else if (!RevitLinkType.IsLoaded(doc, type.Id)) throw new Refusal("not_supported", $"Link '{type.Name}' is unloaded, first link.reload", a.Where("path"));
        RevitLinkInstance instance;
        try { instance = RevitLinkInstance.Create(doc, type.Id, a.Flag("by_shared") ? ImportPlacement.Shared : ImportPlacement.Origin); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new Refusal("not_supported", "It cannot be placed by shared coordinates: this file and the link have no common coordinate system", a.Where("by_shared"));
        }
        SetType(work, instance, a);
        doc.Regenerate();
        Links.Place(instance, a);
        return instance;
    }

    /// <summary>How a file is attached and how its path is kept belongs to the file, so all the instances of it take it.</summary>
    static void SetType(Work work, Element e, Args a)
    {
        var type = TypeOfLink(e)!;
        var was = (type.AttachmentType, type.PathType);
        if (a.New("overlay")) type.AttachmentType = a.Flag("overlay") ? AttachmentType.Overlay : AttachmentType.Attachment;
        if (a.New("relative_path")) type.PathType = a.Flag("relative_path") ? PathType.Relative : PathType.Absolute;
        if (was == (type.AttachmentType, type.PathType)) return;
        var others = new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Where(i => i.Id != e.Id && i.GetTypeId() == type.Id).Select(work.Words).ToList();
        if (others.Count > 0) work.Say($"overlay and relative_path are common to all instances of this file. Together with this one changed: {string.Join(", ", others.Take(10))}{(others.Count > 10 ? $" and {others.Count - 10} more" : "")}");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("path")) throw new Refusal("not_supported", "Another file is set for a link by link.reload with path", a.Where("path"));
        if (a.New("by_shared")) throw new Refusal("not_supported", "A link is placed by shared coordinates when it is linked: delete the instance and link anew with by_shared", a.Where("by_shared"));
        SetType(work, e, a);
        Links.Place(e, a);
        return true;
    }
}

sealed class CadLinkKind : ElementKind
{
    /// <summary>With the number under which Revit shows the unit of a drawing it has taken.</summary>
    static readonly (string Key, ImportUnit Unit, int Shown)[] Units =
        [("mm", ImportUnit.Millimeter, 2), ("cm", ImportUnit.Centimeter, 1), ("m", ImportUnit.Meter, 0), ("inch", ImportUnit.Inch, 6), ("foot", ImportUnit.Foot, 3)];

    public override string Name => "link_cad";
    public override string Group => "links";
    public override string Title => "DWG, DXF, DGN underlay";
    public override string Synonyms => "AutoCAD underlay, put a drawing underneath, AutoCAD, plan from AutoCAD, autocad underlay, CAD link, link dwg, import cad, old drawing underneath, "
        + "underlay a survey plan, site plan from AutoCAD, underlay drawing";
    public override bool Is(Element e) => e is ImportInstance && e.Document.GetElement(e.GetTypeId()) is CADLinkType;
    public override Field[] Fields =>
    [
        Links.PathField("Full path of the .dwg, .dxf or .dgn file"),
        Field.Ref<View>("view", "Only on this view; null: on all views", v => v is View { IsTemplate: false }) with { Optional = true, None = true },
        new("linked", Kind.Bool, "true: as a link (by default), false: insert a copy into the file") { Optional = true },
        new("unit", Kind.Choice, "Drawing unit; if not named, from the file itself") { Optional = true, Options = Units.Select(u => u.Key).ToArray(), Computed = true },
        .. Links.Placing,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var type = (CADLinkType)work.Doc.GetElement(e.GetTypeId());
        var values = new JsonObject
        {
            ["path"] = Links.FileOf(type) ?? type.Name,
            ["view"] = e.ViewSpecific ? work.Doc.GetElement(e.OwnerViewId).UniqueId : null,
            ["linked"] = ((ImportInstance)e).IsLinked,
            ["unit"] = type.get_Parameter(BuiltInParameter.IMPORT_DISPLAY_UNITS) is { } shown ? Units.FirstOrDefault(u => u.Shown == shown.AsInteger()).Key : null,
        };
        Links.ReadPlacing(e, values);
        return values;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var view = e.ViewSpecific ? (View)work.Doc.GetElement(e.OwnerViewId) : null;
        if (e.get_BoundingBox(view) is { } box) values["size_mm"] = new JsonArray((box.Max.X - box.Min.X).Mm(), (box.Max.Y - box.Min.Y).Mm());
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, path) = (work.Doc, Links.Existing(a, ".dwg", ".dxf", ".dgn"));
        var (only, linked) = (a.Has("view") ? work.Get<View>(a, "view") : null, !a.Has("linked") || a.Flag("linked"));
        // Revit wants a view to aim at even when the drawing is for all of them.
        var view = only ?? new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
            .OrderBy(v => v.GenLevel?.ProjectElevation ?? double.MaxValue).FirstOrDefault()
            ?? throw new Refusal("not_found", "The file has no plan at all, and an underlay needs a view", a.At);
        var unit = a.Has("unit") ? Units.First(u => u.Key == a.Text("unit")).Unit : ImportUnit.Default;
        ElementId id;
        bool done;
        try
        {
            if (path.EndsWith(".dgn", StringComparison.OrdinalIgnoreCase))
            {
                using var options = new DGNImportOptions { ThisViewOnly = only is not null, Placement = ImportPlacement.Origin, Unit = unit };
                done = linked ? doc.Link(path, options, view, out id) : doc.Import(path, options, view, out id);
            }
            else
            {
                using var options = new DWGImportOptions { ThisViewOnly = only is not null, Placement = ImportPlacement.Origin, Unit = unit };
                done = linked ? doc.Link(path, options, view, out id) : doc.Import(path, options, view, out id);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException refused)
        {
            throw new Refusal("revit_refused", $"Revit did not take the drawing: {refused.Message}", a.Where("path"));
        }
        if (!done || doc.GetElement(id) is not ImportInstance made) throw new Refusal("revit_refused", "Revit did not take the drawing: there is nothing in it to show, or the unit must be named in unit", a.Where("path"));
        doc.Regenerate();
        Links.Place(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("path", "view", "linked", "unit")) return false;
        Links.Place(e, a);
        return true;
    }
}

sealed class ImageLinkKind : ElementKind
{
    public override string Name => "link_image";
    public override string Group => "links";
    public override string Title => "image or PDF page on a view";
    public override string Synonyms => "scan, photo on a view, PDF underlay, underlay, image on a drawing, insert PDF, import image, survey plan as an image, plan scan, insert an image on a sheet, "
        + "logo on a sheet";
    public override bool Is(Element e) => e is ImageInstance;
    public override Field[] Fields =>
    [
        Links.PathField("Full path of the image (.png, .jpg, .bmp, .tif) or .pdf"),
        Field.Ref<View>("view", "View or sheet on which it lies", e => e is View v && ImageInstance.IsValidView(v)),
        new("at_mm", Kind.Point, $"Center of the image [x, y], mm. {Flat.Told}") { Moves = true },
        Field.Mm("width_mm", "Width in the model (on a sheet: on paper). If not named, as in the file", 0.1) with { Optional = true },
        new("page", Kind.Number, "PDF page") { Optional = true, Whole = true, Min = 1, Max = 100000 },
        new("foreground", Kind.Bool, "Above the elements, not under them") { Optional = true },
        new("linked", Kind.Bool, "true: as a link (by default), false: save inside the file") { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (image, view) = ((ImageInstance)e, (View)work.Doc.GetElement(e.OwnerViewId));
        var type = (ImageType)work.Doc.GetElement(e.GetTypeId());
        return new()
        {
            ["path"] = type.Path, ["view"] = view.UniqueId, ["at_mm"] = Flat.Point(view, image.GetLocation(BoxPlacement.Center)),
            ["width_mm"] = image.Width.Mm(), ["page"] = type.PageNumber, ["foreground"] = image.DrawLayer == DrawLayer.Foreground,
            ["linked"] = type.Source == ImageTypeSource.Link,
        };
    }

    public override void Tell(Work work, Element e, JsonObject values) => values["height_mm"] = ((ImageInstance)e).Height.Mm();

    public override Element Create(Work work, Args a)
    {
        var (doc, path) = (work.Doc, Links.Existing(a, ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".pdf"));
        var view = work.Get<View>(a, "view");
        var page = a.Has("page") ? a.Whole("page", 1) : 1;
        var source = !a.Has("linked") || a.Flag("linked") ? ImageTypeSource.Link : ImageTypeSource.Import;
        using var options = new ImageTypeOptions(path, false, source) { PageNumber = page, Resolution = 150 };
        // One type serves all the places of the same page.
        var type = new FilteredElementCollector(doc).OfClass(typeof(ImageType)).Cast<ImageType>()
            .FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase) && t.PageNumber == page && t.Source == source);
        if (type is null)
        {
            if (!options.IsValid(doc)) throw new Refusal("revit_refused", "Revit does not read this file: it is damaged, password protected or has no such page", a.Where(a.Has("page") ? "page" : "path"));
            type = ImageType.Create(doc, options);
        }
        using var place = new ImagePlacementOptions(Flat.At(view, a.Point("at_mm")), BoxPlacement.Center);
        var image = ImageInstance.Create(doc, view, type.Id, place);
        Set(image, a);
        return image;
    }

    static void Set(ImageInstance image, Args a)
    {
        // A width given to a picture that Revit has not worked through yet comes out different afterwards.
        image.Document.Regenerate();
        if (a.New("width_mm")) image.Width = a.Number("width_mm").Ft();
        if (a.New("foreground")) image.DrawLayer = a.Flag("foreground") ? DrawLayer.Foreground : DrawLayer.Background;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("path", "view", "page", "linked")) return false;
        var image = (ImageInstance)e;
        var centre = image.GetLocation(BoxPlacement.Center);
        Set(image, a);
        work.Doc.Regenerate();
        // A new width keeps a corner, not the middle, so the middle is put back.
        var view = (View)work.Doc.GetElement(e.OwnerViewId);
        var step = (a.New("at_mm") ? Flat.At(view, a.Point("at_mm")) : centre) - image.GetLocation(BoxPlacement.Center);
        step -= view.ViewDirection * step.DotProduct(view.ViewDirection);
        if (!step.IsZeroLength()) ElementTransformUtils.MoveElement(work.Doc, e.Id, step);
        return true;
    }
}

sealed class PointCloudKind : ElementKind
{
    public override string Name => "link_points";
    public override string Group => "links";
    public override string Title => "point cloud";
    public override string Synonyms => "laser scanning, as-built survey, point cloud";
    public override bool Is(Element e) => e is PointCloudInstance;
    public override Field[] Fields => [Links.PathField("Full path of the ReCap .rcp or .rcs file"), .. Links.Placing];

    public override JsonObject Read(Work work, Element e)
    {
        var type = (PointCloudType)work.Doc.GetElement(e.GetTypeId());
        var values = new JsonObject { ["path"] = ModelPathUtils.ConvertModelPathToUserVisiblePath(type.GetPath()) };
        Links.ReadPlacing(e, values);
        return values;
    }

    public override Element Create(Work work, Args a)
    {
        var path = Links.Existing(a, ".rcp", ".rcs");
        var type = PointCloudType.Create(work.Doc, Path.GetExtension(path)[1..].ToLowerInvariant(), path);
        var made = PointCloudInstance.Create(work.Doc, type.Id, Transform.Identity);
        work.Doc.Regenerate();
        Links.Place(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("path")) return false;
        Links.Place(e, a);
        return true;
    }
}

/// <summary>
/// Loading and unloading. Revit does it only outside any change and forgets its undo history, so it runs after
/// the rest of the batch is kept, and a trial only checks the request.
/// </summary>
abstract class LinkState : FileCommand
{
    public override string Group => "links";
    public override bool ClearsUndo => true;
    protected static Field LinkField => new("link", Kind.Text, "Link: file name, id or uid");

    protected static ElementType TypeOf(Work work, Args a)
    {
        var asked = a.Text("link");
        var found = work.Find(asked, typeof(Element)) is { } e ? e as RevitLinkType ?? e as CADLinkType ?? work.Doc.GetElement(e.GetTypeId()) as ElementType : null;
        if (found is RevitLinkType or CADLinkType) return found;
        var same = new FilteredElementCollector(work.Doc).WherePasses(new ElementMulticlassFilter([typeof(RevitLinkType), typeof(CADLinkType)])).Cast<ElementType>()
            .Where(t => Work.Same(t.Name, asked) || Work.Same(Path.GetFileNameWithoutExtension(t.Name), asked)).ToList();
        return same.Count == 1 ? same[0] : same.Count == 0
            ? throw new Refusal("not_found", $"There is no link '{asked}'. There are: {Links.Names(work.Doc)}", a.Where("link"))
            : throw new Refusal("ambiguous", $"There are several links '{asked}', name a uid", a.Where("link"));
    }
}

sealed class LinkReload : LinkState
{
    public override string Name => "link.reload";
    public override string Title => "Reload a Revit, IFC or drawing link from its file, with path: from another file. Undo in Revit is not available after this";
    public override string Synonyms => "update links, reload link, reload structural link, update consultant model, the structural engineer sent a new version, link is outdated, update linked model";
    public override Field[] Fields => [LinkField, new("path", Kind.Text, "Another file for this link") { Optional = true }];

    public override string[] CheckFirst(Work work, Args a)
    {
        var type = TypeOf(work, a);
        var ifc = type is RevitLinkType model ? IfcModel.FileOf(model) : null;
        if (a.Has("path")) Links.Existing(a, ifc is not null ? [".ifc"] : (type is RevitLinkType) ? [".rvt"] : [".dwg", ".dxf"]);
        else if ((ifc ?? Links.FileOf(type)) is { } now && !File.Exists(now)) throw new Refusal("not_found", $"The link file {now} no longer exists: name a new one in path", a.Where("link"));
        if (type is CADLinkType && !type.IsExternalFileReference()) throw new Refusal("not_supported", "The drawing is inserted as a copy, there is nothing to update it from", a.Where("link"));
        return [];
    }

    public override string[] Produce(Work work, Args a)
    {
        var (type, path) = (TypeOf(work, a), a.Has("path") ? Path.GetFullPath(a.Text("path")) : null);
        LinkLoadResult result;
        var ifc = type is RevitLinkType linked && IfcModel.FileOf(linked) is { } behind ? path ?? behind : null;
        int? before = ifc is not null && IfcModel.Loaded((RevitLinkType)type) is { } old ? IfcModel.Count(old) : null;
        if (type is RevitLinkType revit)
        {
            try
            {
                result = ifc is not null ? IfcModel.Reload(work, revit, path, a.At)
                    : path is null ? revit.Reload() : revit.LoadFrom(ModelPathUtils.ConvertUserVisiblePathToModelPath(path), new WorksetConfiguration());
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException e)
            {
                throw new Refusal("revit_refused", $"Revit did not update the link: {e.Message}. If this file is also linked to another open project, unload the link there (link.unload) or close that project", a.At);
            }
        }
        else
        {
            var cad = (CADLinkType)type;
            using var transaction = new Transaction(work.Doc, "Archi: update drawing");
            transaction.Start();
            result = path is null ? cad.Reload() : cad.LoadFrom(path);
            transaction.Commit();
        }
        if (!LinkLoadResult.IsCodeSuccess(result.LoadResult)) throw new Refusal("revit_refused", $"Revit did not update the link: {result.LoadResult}", a.At);
        var reads = ifc is null ? Links.FileOf(type) : IfcModel.FileOf((RevitLinkType)type);
        if (path is not null && !string.Equals(reads, path, StringComparison.OrdinalIgnoreCase)) throw new Refusal("mismatch", $"The link reads the wrong file: {reads}", a.At);
        if (ifc is null || IfcModel.Loaded((RevitLinkType)type) is not { } model) return [];
        if (!IfcModel.IsCurrent(model, ifc)) throw new Refusal("mismatch", $"Revit loaded the link but did not read {ifc} anew: it holds the previous version of the file", a.At);
        work.Say($"Elements read from the IFC: {IfcModel.Count(model)}{(before is null ? "" : $", was {before}")}");
        return [];
    }
}

sealed class LinkUnload : LinkState
{
    public override string Name => "link.unload";
    public override string Title => "Unload a Revit link: it stays in the project but is not shown. Undo in Revit is not available after this";
    public override string Synonyms => "detach a link, remove a link, turn off a consultant model for a while";
    public override Field[] Fields => [LinkField];

    public override string[] CheckFirst(Work work, Args a) => (TypeOf(work, a) is RevitLinkType) ? [] : throw new Refusal("not_supported", "Only Revit links are unloaded; a drawing is removed by element.delete", a.Where("link"));

    public override string[] Produce(Work work, Args a)
    {
        var type = (RevitLinkType)TypeOf(work, a);
        if (RevitLinkType.IsLoaded(work.Doc, type.Id)) type.Unload(null);
        if (RevitLinkType.IsLoaded(work.Doc, type.Id)) throw new Refusal("mismatch", "The link stayed loaded", a.At);
        return [];
    }
}
