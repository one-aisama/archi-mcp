using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace Archi.Revit.Engine;

/// <summary>
/// What Archi did in each open file and whether a person has worked there since. Kept while this program is in
/// memory: after its update or a restart of Revit nothing is known, and nothing is taken back.
/// </summary>
static class Journal
{
    /// <summary>A list and not a dictionary: a closed file throws as soon as it is compared with anything.</summary>
    sealed class OpenFile(Document doc)
    {
        public Document Doc => doc;
        public readonly List<string> Done = [];
        public bool Spoiled;
    }

    static readonly List<OpenFile> files = [];
    static Autodesk.Revit.ApplicationServices.Application? heard;
    /// <summary>What changes now is Archi's own work.</summary>
    public static bool Inside { get; set; }

    static OpenFile Of(Document doc)
    {
        files.RemoveAll(f => !f.Doc.IsValidObject);
        var found = files.FirstOrDefault(f => f.Doc.Equals(doc));
        if (found is null) files.Add(found = new(doc));
        return found;
    }

    public static void Watch(Autodesk.Revit.ApplicationServices.Application app)
    {
        if (heard is not null) return;
        (heard = app).DocumentChanged += Note;
    }

    static void Note(object? sender, DocumentChangedEventArgs e)
    {
        if (!Inside && e.Operation != UndoOperation.TransactionRolledBack) Of(e.GetDocument()).Spoiled = true;
    }

    public static void Did(Document doc, string title)
    {
        var file = Of(doc);
        // What was made before a person's work lies under it and is not reached any more.
        if (file.Spoiled) file.Done.Clear();
        file.Spoiled = false;
        file.Done.Add(title);
    }

    /// <summary>After saving as another file, synchronizing and the like Revit can take nothing back.</summary>
    public static void Forget(Document doc) => Of(doc).Done.Clear();

    public static string Last(Document doc, string at)
    {
        var file = Of(doc);
        if (file.Spoiled) throw new Refusal("changed_by_hand", "A person worked in this file after Archi's last work: undo would remove their work too. Let the user undo it themselves, or fix it with commands", at);
        return file.Done.Count > 0 ? file.Done[^1]
            : throw new Refusal("not_found", "Nothing to undo: Archi has changed nothing in this file since Archi (or its update) was started, or it can no longer be undone after that", at);
    }

    public static void Undone(Document doc)
    {
        var file = Of(doc);
        if (file.Done.Count > 0) file.Done.RemoveAt(file.Done.Count - 1);
    }
}

/// <summary>Takes back the last work of Archi the way the button of Revit does.</summary>
sealed class UndoWork : FileCommand
{
    public override string Name => "edit.undo";
    public override string Group => "editing";
    public override string Title => "Undo the last work of Archi in this file (like the 'Undo' button in Revit). Only as the single command in a batch; if a person worked after it, it does not undo";
    public override string Synonyms => "put back as it was, roll back, back, undo last, bring it back, undo last change, undo last action, restore, done by mistake, revert";
    public override Field[] Fields => [];

    /// <summary>Which work was taken back.</summary>
    public string? Taken { get; private set; }

    public override string[] CheckFirst(Work work, Args a)
    {
        Journal.Last(work.Doc, a.At);
        return [];
    }

    public override string[] Produce(Work work, Args a)
    {
        var doc = work.Doc;
        var title = Journal.Last(doc, a.At);
        Screen.Show(doc);
        var undone = new List<string>();
        void Hear(object? sender, DocumentChangedEventArgs e)
        {
            if (e.Operation == UndoOperation.TransactionUndone && e.GetDocument().Equals(doc)) undone.AddRange(e.GetTransactionNames());
        }
        doc.Application.DocumentChanged += Hear;
        try
        {
            Window.Command(doc, "ID_EDIT_UNDO", a.At);
            if (undone.Count == 0) throw new Refusal("revit_refused", "Revit undid nothing", a.At);
            if (!undone.Contains(title))
            {
                Window.Command(doc, "ID_EDIT_REDO", a.At);
                throw new Refusal("revit_refused", $"The top of the undo list is not '{title}' but '{string.Join(", ", undone)}': restored as it was", a.At);
            }
        }
        finally { doc.Application.DocumentChanged -= Hear; }
        Journal.Undone(doc);
        Taken = title;
        return [];
    }
}
