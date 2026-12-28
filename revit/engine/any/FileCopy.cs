using System;
using System.IO;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A copy on the disk; the open file stays where it is and what it was.</summary>
sealed class CopyFile : FileCommand
{
    public override string Name => "file.copy";
    public override string Group => "files";
    public override string Title => "A copy of the project under another name, the open file stays as it was";
    public override string Synonyms => "save as, backup, copy of file, archive copy, save under another name, spare copy";
    public override Field[] Fields =>
    [
        new("path", Kind.Text, "Full path of the new .rvt copy"),
        new("unsaved", Kind.Choice, "If there are unsaved changes: save: save the project first, leave_out: copy as last saved")
        {
            Options = ["save", "leave_out"], Optional = true,
        },
    ];

    public override string[] CheckFirst(Work work, Args args)
    {
        var (doc, path) = (work.Doc, args.Text("path"));
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "A full path to an .rvt file is needed", args.Where("path"));
        if (File.Exists(path)) throw new Refusal("exists_different", "Such a file already exists, I do not write over it", args.Where("path"));
        if (doc.PathName.Length == 0) throw new Refusal("not_supported", "The project has never been saved: there is nothing to copy", args.At);
        if (doc.IsWorkshared) throw new Refusal("not_supported", "This is a worksharing file: its copy is made in Revit itself, detached from the central model", args.At);
        if (doc.IsModified && !args.Has("unsaved")) throw new Refusal("unsaved", "There are unsaved changes: name unsaved: save or leave_out", args.Where("unsaved"));
        return [path];
    }

    public override string[] Produce(Work work, Args args)
    {
        var path = args.Text("path");
        if (work.Doc.IsModified && args.TextOr("unsaved") == "save") work.Doc.Save();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Revit holds the file open for writing: it is read the way that allows that.
        using var from = new FileStream(work.Doc.PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var to = new FileStream(path, FileMode.CreateNew);
        from.CopyTo(to);
        return [path];
    }
}
