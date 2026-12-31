using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>Files: which are open, making a new one, opening and saving.</summary>
static class Project
{
    public static JsonObject Status(UIApplication app) => new()
    {
        ["revit"] = app.Application.VersionNumber, ["build"] = app.Application.VersionBuild, ["language"] = app.Application.Language.ToString(),
        ["active"] = app.ActiveUIDocument?.Document is { } a ? Describe(a) : null,
        ["open"] = new JsonArray(app.Application.Documents.Cast<Document>().Where(d => !d.IsLinked).Select(d => (JsonNode)Describe(d)).ToArray()),
    };

    static JsonObject Describe(Document d) => new()
    {
        ["title"] = d.Title, ["path"] = d.PathName, ["family"] = d.IsFamilyDocument, ["read_only"] = d.IsReadOnly,
        ["unsaved_changes"] = d.IsModified, ["shared"] = d.IsWorkshared, ["view"] = d.ActiveView?.Name,
    };

    /// <summary>The file must be named, so that a change never lands in another open file.</summary>
    public static Document Named(UIApplication app, Args request)
    {
        var name = request.TextOr("document");
        var open = app.Application.Documents.Cast<Document>().Where(d => !d.IsLinked).ToList();
        if (open.Count == 0) throw new Refusal("no_document", "No file is open in Revit");
        var titles = string.Join(", ", open.Select(d => $"'{d.Title}'"));
        if (name is null) throw new Refusal("bad_args", $"No file specified. Open: {titles}", "document");
        var found = open.Where(d => Same(d.PathName, name.Replace('/', '\\')) || Same(d.Title, name)).ToList();
        return found.Count == 1 ? found[0] : throw new Refusal("no_document", found.Count == 0 ? $"The file '{name}' is not open. Open: {titles}" : $"Several files named '{name}' are open, specify the full path", "document");
    }

    public static JsonObject New(UIApplication app, Args request)
    {
        string path = request.Text("path"), template = request.TextOr("template") ?? app.Application.DefaultProjectTemplate;
        if (!path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path)) throw new Refusal("bad_args", "A full path to an .rvt file is needed", "path");
        if (File.Exists(path)) throw new Refusal("exists_different", "Such a file already exists, I do not write over it", "path");
        if (!File.Exists(template)) throw new Refusal("not_found", template.Length == 0 ? "No project template is set in Revit, name an .rte file" : $"There is no template {template}", "template");
        var draft = app.Application.NewProjectDocument(template);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Note.Begin(draft);
            draft.SaveAs(path);
        }
        catch (Exception e)
        {
            // Without a place on the disk nobody would ever find this file among the open ones.
            draft.Close(false);
            throw e is IOException or UnauthorizedAccessException ? new Refusal("revit_refused", $"The file was not written: {e.Message}", "path") : e;
        }
        if (!request.Flag("show", true)) return Describe(draft);
        draft.Close(false);
        return Describe(Screen.Front(app, path).Document);
    }

    public static JsonObject Open(UIApplication app, Args request)
    {
        var path = request.Text("path");
        if (!File.Exists(path)) throw new Refusal("not_found", $"There is no file {path}", "path");
        return Describe(Screen.Front(app, path).Document);
    }

    public static JsonObject Save(UIApplication app, Args request)
    {
        var doc = Named(app, request);
        if (doc.PathName.Length == 0) throw new Refusal("bad_args", "The file has never been saved yet, the user chooses the location", "document");
        doc.Save();
        return Describe(doc);
    }

    /// <summary>Closes a file that is not in front of the person. Unsaved changes are dropped only when that is said.</summary>
    public static JsonObject Close(UIApplication app, Args request)
    {
        var doc = Named(app, request);
        if (doc.Equals(app.ActiveUIDocument?.Document)) throw new Refusal("busy", "This file is open on screen now, the user closes it themselves", "document");
        if (doc.IsModified && !request.Flag("discard")) throw new Refusal("unsaved", "The file has unsaved changes", "document");
        var closed = new JsonObject { ["closed"] = doc.PathName };
        if (!doc.Close(false)) throw new Refusal("revit_refused", "Revit did not close the file", "document");
        return closed;
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
