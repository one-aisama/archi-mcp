using System;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A second project that a command only reads: one that is open already, or a file opened for that moment.</summary>
sealed class OtherFile : IDisposable
{
    public Document Doc { get; }
    readonly bool ours;

    OtherFile(Document doc, bool ours) => (Doc, this.ours) = (doc, ours);

    public static OtherFile Open(Work work, Args a, string field)
    {
        var (asked, at) = (a.Text(field), a.Where(field));
        var app = work.Doc.Application;
        var open = app.Documents.Cast<Document>().Where(d => !d.IsLinked && !d.IsFamilyDocument)
            .Where(d => string.Equals(d.PathName, asked, StringComparison.OrdinalIgnoreCase) || string.Equals(d.Title, asked, StringComparison.OrdinalIgnoreCase)).ToList();
        if (open.Count > 1) throw new Refusal("ambiguous", $"Several files named '{asked}' are open, name the full path", at);
        if (open.Count == 1)
            return !open[0].Equals(work.Doc) ? new OtherFile(open[0], false) : throw new Refusal("bad_args", "This is the same project", at);
        // Revit gives a file that is linked somewhere as the very document of the link, which is not ours to close.
        OtherFile Linked(Document of)
        {
            work.Say($"'{of.Title}' is attached as a link, and it was read as loaded in the link. If the file has changed since, link.reload first");
            return new OtherFile(of, false);
        }
        if (app.Documents.Cast<Document>().FirstOrDefault(d => d.IsLinked && string.Equals(d.PathName, asked, StringComparison.OrdinalIgnoreCase)) is { } known) return Linked(known);
        if (!Path.IsPathFullyQualified(asked) || !File.Exists(asked)) throw new Refusal("not_found", $"File '{asked}' does not exist: the full path to the .rvt or the name of an open file is needed", at);
        if (!asked.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) && !asked.EndsWith(".rte", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "An .rvt project or an .rte template is needed", at);
        using var options = new OpenOptions();
        var info = BasicFileInfo.Extract(asked);
        // Somebody's shared file is read as a copy of its own, so that nothing is said to it.
        if (info.IsWorkshared) options.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
        try
        {
            var opened = app.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(asked), options);
            return opened.IsLinked ? Linked(opened) : new OtherFile(opened, true);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not open '{asked}': {e.Message}", at); }
    }

    public void Dispose()
    {
        if (ours) Doc.Close(false);
    }
}
