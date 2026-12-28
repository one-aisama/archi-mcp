using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace Archi.Revit.Engine;

/// <summary>What the person sees while a request runs: their own file stays in front and no question of Revit is left hanging.</summary>
static class Screen
{
    /// <summary>Revit brings a file it draws to the front. Afterwards the person gets their own file back.</summary>
    public static JsonObject Keep(UIApplication app, Func<JsonObject> work)
    {
        var shown = app.ActiveUIDocument?.Document;
        JsonObject reply;
        try { reply = work(); }
        catch { Back(app, shown); throw; }
        // The work is done by now, so this trouble must not look like its failure.
        if (Back(app, shown) is not { } trouble) return reply;
        if (reply["warnings"] is JsonArray warnings) warnings.Add((JsonNode)trouble);
        else reply["warnings"] = new JsonArray((JsonNode)trouble);
        return reply;
    }

    static string? Back(UIApplication app, Document? shown)
    {
        if (shown is not { IsValidObject: true, PathName.Length: > 0 } || shown.Equals(app.ActiveUIDocument?.Document)) return null;
        try { Front(app, shown.PathName); return null; }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { return $"Another file stayed on screen, bringing back '{shown.Title}' failed: {e.Message}"; }
    }

    /// <summary>
    /// Brings a file to the front, opened before or not. When another one is on the screen, a picture of a file that nobody has seen yet
    /// opens a window for it past Revit's own accounts. The first call for such a file breaks off inside Revit and only sets them right.
    /// </summary>
    public static UIDocument Front(UIApplication app, string path)
    {
        try { return app.OpenAndActivateDocument(path); }
        catch (Autodesk.Revit.Exceptions.InternalException) { return app.OpenAndActivateDocument(path); }
    }

    /// <summary>Puts a file in front of the person: Revit's own commands work only there.</summary>
    public static void Show(Document doc)
    {
        var app = new UIDocument(doc).Application;
        if (doc.Equals(app.ActiveUIDocument?.Document)) return;
        CanReturn(doc);
        if (doc.PathName.Length == 0) throw new Refusal("busy", "This is done only in the file on screen, and this one has never been saved yet. Save it", "document");
        Front(app, doc.PathName);
    }

    /// <summary>Refuses to draw when the file in front could not be brought back: Revit finds it only by its path.</summary>
    public static void CanReturn(Document drawn)
    {
        if (new UIDocument(drawn).Application.ActiveUIDocument?.Document is { PathName.Length: 0 } shown && !shown.Equals(drawn))
            throw new Refusal("busy", $"To make a picture Revit shows the file on screen, and '{shown.Title}' cannot be brought back there: it has never been saved yet. Ask the user to save it");
    }

    static UIApplication? watched;
    static DateTime worked;
    static int reminders;

    /// <summary>
    /// Between the requests Revit reminds that the file has not been saved for long, and that window holds the next request until a person comes.
    /// While an agent works it is put off and told of in the next reply; when nobody has asked for anything for two minutes, it is left to the person.
    /// </summary>
    public static void Unattended(UIApplication app, List<string> asked)
    {
        if (watched is null) (watched = app).DialogBoxShowing += (_, e) =>
        {
            const int Cancel = 2, Close = 8;
            if (e.DialogId.Contains("Not_Saved_Recently") && DateTime.Now - worked < TimeSpan.FromMinutes(2) && (e.OverrideResult(Cancel) || e.OverrideResult(Close))) reminders++;
        };
        if (reminders > 0) asked.Add("Revit reminded that the project has not been saved for a long time. The window is dismissed, the file is not saved: save it (revit_file, action=save) when you can");
        reminders = 0;
    }

    public static void Worked() => worked = DateTime.Now;

    /// <summary>
    /// A window in the middle of a request would stop everything until a person comes. It is answered with
    /// "cancel" and its words go into the reply. Warnings of Revit's own work, for example of a file being opened,
    /// are accepted before a window comes: "cancel" there would undo that work.
    /// </summary>
    public static T Answering<T>(UIApplication app, List<string> asked, Func<T> work)
    {
        void Answer(object? sender, DialogBoxShowingEventArgs e)
        {
            if (Window.Served) return;
            var words = e switch { TaskDialogShowingEventArgs t => t.Message, MessageBoxShowingEventArgs m => m.Message, _ => e.DialogId };
            const int Ok = 1, Cancel = 2, No = 7, Close = 8;
            var answer = new[] { Cancel, Close, No, Ok }.FirstOrDefault(e.OverrideResult);
            asked.Add(answer == 0 ? words : $"{words} — answered '{answer switch { Ok => "OK", No => "No", _ => "Cancel" }}'");
        }
        void Accept(object? sender, FailuresProcessingEventArgs e)
        {
            var a = e.GetFailuresAccessor();
            foreach (var same in a.GetFailureMessages().GroupBy(f => (Text: f.GetDescriptionText(), Fine: f.GetSeverity() == FailureSeverity.Warning)))
                asked.Add($"{(same.Key.Fine ? "" : "Error: ")}{same.Key.Text}{(same.Count() > 1 ? $" (count: {same.Count()})" : "")}");
            a.DeleteAllWarnings();
        }
        app.DialogBoxShowing += Answer;
        app.Application.FailuresProcessing += Accept;
        try { return work(); }
        finally
        {
            app.DialogBoxShowing -= Answer;
            app.Application.FailuresProcessing -= Accept;
        }
    }
}
