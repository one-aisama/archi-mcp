using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A picture kept in the project as a view of its own, so that it can be put on a sheet: from a file, or taken from a view.</summary>
sealed class PictureViewKind : ElementKind
{
    static readonly string[] Endings = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".pdf"];
    /// <summary>The picture taken of a view before the transaction: ExportImage must not run inside one.</summary>
    static readonly ConditionalWeakTable<Args, string> Taken = new();

    public override string Name => "picture_view";
    public override string Group => "views";
    public override string Title => "image as a project view, can be put on a sheet: from a file or a snapshot of an existing view (a rendering is made by view.render)";
    public override string Synonyms => "image on a sheet, rendering on a sheet, image as a view";
    public override Type UniqueByName => typeof(View);
    public override bool Is(Element e) => e is ImageView;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "View name"),
        new("file", Kind.Text, "Full path to the image: png, jpg, bmp, tif or pdf. The file is copied into the project") { Of = "from_view", None = true, Optional = true },
        Field.Ref<View>("from_view", "View or sheet whose snapshot to put into the project (the snapshot does not update by itself)", Picture.CanDraw) with { Of = "file", None = true, Optional = true },
        new("width_px", Kind.Number, "Only with a view snapshot: width of the snapshot in pixels, usually 1600") { Whole = true, Min = 100, Max = 8000, Optional = true, None = true, Of = "file" },
        Field.Mm("width_mm", "Width of the image on the sheet; the height follows in proportion", 5, 5000) with { Optional = true },
    ];

    static ImageInstance Instance(Element e) => (ImageInstance)e.Document.GetElement(((ImageView)e).ImageInstanceId);
    static ImageType Type(Element e) => (ImageType)e.Document.GetElement(Instance(e).GetTypeId());

    public override JsonObject Read(Work work, Element e)
    {
        var (note, type) = (Note.Read(e), Type(e));
        var from = note?["from"] is { } call ? Note.Called<View>(work, call) : null;
        // A rendering has neither a file nor a view that could be taken again as it is.
        bool rendered = note?["rendered"] is not null;
        return new()
        {
            ["name"] = e.Name, ["file"] = from is null && !rendered ? note?["file"]?.GetValue<string>() ?? type.Path : null, ["from_view"] = from,
            ["width_px"] = from is null ? null : type.WidthInPixels, ["width_mm"] = Instance(e).Width.Mm(),
        };
    }

    public override void Tell(Work work, Element element, JsonObject values)
    {
        var type = Type(element);
        values["height_mm"] = Instance(element).Height.Mm();
        values["pixels"] = $"{type.WidthInPixels} x {type.HeightInPixels}";
    }

    /// <summary>Takes the snapshot, when one is asked for.</summary>
    public override Element? Begin(Work work, Element? element, Args a, Transactor transact)
    {
        if (a.Has("file") && a.Has("from_view")) throw new Refusal("bad_args", "Name one thing: a file (file) or a view (from_view)", a.Where("from_view"));
        if (!a.Has("from_view") || element is not null && !a.New("from_view") && !a.New("width_px")) return null;
        var folder = Directory.CreateTempSubdirectory("archi-picture-");
        var path = Path.Combine(folder.FullName, "picture.png");
        Picture.Draw(work.Doc, work.Get<View>(a, "from_view"), path, a.Whole("width_px", 1600), a.Where("from_view"));
        Taken.AddOrUpdate(a, path);
        return null;
    }

    /// <summary>The options of the picture that goes in, after the check of its file.</summary>
    static ImageTypeOptions Source(Args a, out string field)
    {
        field = a.Has("from_view") ? "from_view" : "file";
        var path = Taken.TryGetValue(a, out var taken) ? taken : a.Text("file");
        if (!Path.IsPathFullyQualified(path) || !Endings.Contains(Path.GetExtension(path).ToLowerInvariant())) throw new Refusal("bad_args", $"A full path to an image is needed: {string.Join(", ", Endings)}", a.Where(field));
        if (!File.Exists(path)) throw new Refusal("not_found", $"There is no file {path}", a.Where(field));
        return new ImageTypeOptions(path, false, ImageTypeSource.Import);
    }

    static void Done(Args a)
    {
        if (!Taken.TryGetValue(a, out var path)) return;
        Taken.Remove(a);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    static void Keep(Work work, Element view, Args a) => Note.Write(view, a.Has("from_view") ? new JsonObject { ["from"] = Note.Call(work, work.Get<View>(a, "from_view")) } : new JsonObject { ["file"] = a.Text("file") });

    public override Element Create(Work work, Args a)
    {
        if (!a.Has("file") && !a.Has("from_view")) throw new Refusal("bad_args", "A file (file) or a view (from_view) is needed", a.Where("file"));
        try
        {
            using var options = Source(a, out var field);
            ImageView view;
            try { view = ImageView.Create(work.Doc, options); }
            catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not take this image: {e.Message}", a.Where(field)); }
            Rename(view, a);
            Keep(work, view, a);
            work.Doc.Regenerate();
            if (a.Has("width_mm")) Instance(view).Width = a.Number("width_mm").Ft();
            return view;
        }
        finally { Done(a); }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        try
        {
            var view = (ImageView)e;
            Rename(view, a);
            var width = Instance(view).Width;
            bool another = a.AnyNew("file", "from_view", "width_px");
            if (another)
            {
                using var options = Source(a, out var field);
                try { Type(view).ReloadFrom(options); }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex) { throw new Refusal("revit_refused", $"Revit did not take this image: {ex.Message}", a.Where(field)); }
                Keep(work, view, a);
                work.Doc.Regenerate();
            }
            if (a.New("width_mm")) Instance(view).Width = a.Number("width_mm").Ft();
            // Another picture stays as wide as the one before it.
            else if (another) Instance(view).Width = width;
            return true;
        }
        finally { Done(a); }
    }

    /// <summary>The picture itself goes with its view when nothing else shows it.</summary>
    public override IEnumerable<ElementId> Parts(Element element)
    {
        var instance = Instance(element);
        var type = instance.GetTypeId();
        return new FilteredElementCollector(element.Document).OfClass(typeof(ImageInstance)).Count(i => i.GetTypeId() == type) == 1 ? [instance.Id, type] : [instance.Id];
    }
}
