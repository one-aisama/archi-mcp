using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Work of several people on one project: the central file, worksets, who has taken what.</summary>
static class Sharing
{
    public const string Group = "worksharing";
    public static readonly Field Workset = new("workset", Kind.Text, "Workset name");

    public static void Shared(Document doc, string at)
    {
        if (!doc.IsWorkshared) throw new Refusal("not_supported", "The project is not workshared: worksharing.enable turns worksharing on", at);
    }

    public static List<Workset> Sets(Document doc) => new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).ToList();

    public static Workset Set(Document doc, Args a, string field = "workset")
    {
        var (all, name) = (Sets(doc), a.Text(field));
        return all.FirstOrDefault(w => Work.Same(w.Name, name))
            ?? throw new Refusal("not_found", $"There is no workset '{name}'. There are: {string.Join(", ", all.Select(w => w.Name))}", a.Where(field));
    }

    public static string Central(Document doc)
    {
        using var path = doc.GetWorksharingCentralModelPath();
        return path is null || path.Empty ? "" : ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
    }

    public static bool IsCentral(Document doc) => string.Equals(Central(doc), doc.PathName, StringComparison.OrdinalIgnoreCase);

    public static string NewFile(Args a, string field)
    {
        var path = a.Text(field);
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) throw new Refusal("bad_args", "The full path to a new .rvt file is needed", a.Where(field));
        if (File.Exists(path)) throw new Refusal("exists_different", "Such a file already exists, I do not write over it", a.Where(field));
        if (Path.GetPathRoot(path) is { } root && !Directory.Exists(root)) throw new Refusal("not_found", $"There is no drive or network folder {root}: name a place that is available now", a.Where(field));
        return path;
    }

    /// <summary>That a new file can be written there, tried by writing one: this has to be known before anything that cannot be taken back.</summary>
    public static void Ready(string path, long bytes, string at)
    {
        var folder = Path.GetDirectoryName(path)!;
        string why;
        try
        {
            Directory.CreateDirectory(folder);
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            // A network folder does not tell its free space so.
            if (Path.GetPathRoot(path) is not { Length: 3 } drive || new DriveInfo(drive).AvailableFreeSpace > bytes) return;
            why = $"drive {drive} has less free space than the file needs ({bytes >> 20} MB)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException) { why = e.Message; }
        throw new Refusal("revit_refused", $"Cannot write a file to the folder {folder}: {why}. Nothing was changed in the project", at);
    }
}

sealed class EnableSharing : FileCommand
{
    public override string Name => "worksharing.enable";
    public override string Group => Sharing.Group;
    public override string Title => "Enable worksharing and save the project as a central model file. What stays open is the central model; this cannot be undone";
    public override string Synonyms => "turn on worksets, collaboration, "
        + "worksharing, central file, work together, central model, enable worksets, collaborate on one file, several people in one file";
    public override bool ClearsUndo => true;
    public override Field[] Fields =>
    [
        new("path", Kind.Text, "Full path of the new central .rvt file"),
        new("levels_workset", Kind.Text, "Workset for levels and grids, without it 'Shared Levels and Grids'") { Optional = true },
        new("workset", Kind.Text, "Workset for everything else, without it 'Workset1'") { Optional = true },
    ];

    public override string[] CheckFirst(Work work, Args a)
    {
        if (work.Doc.IsWorkshared) throw new Refusal("exists_different", $"Worksharing is already enabled, central model: {Sharing.Central(work.Doc)}", a.At);
        if (!work.Doc.CanEnableWorksharing()) throw new Refusal("revit_refused", "Revit does not allow enabling worksharing in this file", a.At);
        return [Sharing.NewFile(a, "path")];
    }

    public override string[] Produce(Work work, Args a)
    {
        var (doc, path) = (work.Doc, CheckFirst(work, a)[0]);
        // Worksharing is never switched off again, so all that may go wrong with the file is tried before it.
        Sharing.Ready(path, File.Exists(doc.PathName) ? new FileInfo(doc.PathName).Length * 2 : 100 << 20, a.Where("path"));
        doc.EnableWorksharing(a.TextOr("levels_workset") ?? "Shared Levels and Grids", a.TextOr("workset") ?? "Workset1");
        using var options = new SaveAsOptions();
        using var shared = new WorksharingSaveAsOptions { SaveAsCentral = true };
        options.SetWorksharingOptions(shared);
        try { doc.SaveAs(path, options); }
        catch (Exception e) when (e is Autodesk.Revit.Exceptions.ApplicationException or IOException)
        {
            throw new Refusal("revit_refused", $"Worksharing is enabled, but Revit did not write the central model {path}: {e.Message}. The open project is now not saved, and the file on disk stayed as before, without worksharing: close the project without saving and open this file again, or save the central model to another place in Revit itself", a.Where("path"));
        }
        // Or all that was just made would stay taken by whoever ran this.
        using var relinquish = new RelinquishOptions(true);
        using var transact = new TransactWithCentralOptions();
        WorksharingUtils.RelinquishOwnership(doc, relinquish, transact);
        return [path];
    }
}

/// <summary>A local file of the central one, or a copy that is detached from it.</summary>
sealed class SharedCopy : FileCommand
{
    public override string Name => "worksharing.copy";
    public override string Group => Sharing.Group;
    public override string Title => "A local copy for working with the central model, or a copy detached from it";
    public override string Synonyms => "local file, detach from central, open own copy of central, local copy, detached copy, detach from central";
    public override Field[] Fields =>
    [
        new("kind", Kind.Choice, "local — a local copy, synchronizing is done from it (it can be opened when the central model is closed); detached — a copy of the central model marked as transmitted: Revit detaches it on opening. The copy holds what is already in the central model") { Options = ["local", "detached"] },
        new("path", Kind.Text, "Full path of the new .rvt file"),
    ];

    public override string[] CheckFirst(Work work, Args a)
    {
        Sharing.Shared(work.Doc, a.At);
        var central = Sharing.Central(work.Doc);
        if (central.Length == 0 || !File.Exists(central)) throw new Refusal("not_supported", $"The central model '{central}' is not an ordinary file that can be read: the copy is made in Revit itself", a.At);
        return [Sharing.NewFile(a, "path")];
    }

    public override string[] Produce(Work work, Args a)
    {
        var path = CheckFirst(work, a)[0];
        var target = ModelPathUtils.ConvertUserVisiblePathToModelPath(path);
        Sharing.Ready(path, new FileInfo(Sharing.Central(work.Doc)).Length, a.Where("path"));
        if (a.Text("kind") == "local")
        {
            WorksharingUtils.CreateNewLocal(ModelPathUtils.ConvertUserVisiblePathToModelPath(Sharing.Central(work.Doc)), target);
            return [path];
        }
        // Revit does not open a second file of the same central one. A copy marked as sent away is detached when it is opened.
        using (var from = new FileStream(Sharing.Central(work.Doc), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var to = new FileStream(path, FileMode.CreateNew))
            from.CopyTo(to);
        using var data = TransmissionData.ReadTransmissionData(target);
        data.IsTransmitted = true;
        TransmissionData.WriteTransmissionData(target, data);
        return [path];
    }
}

sealed class SyncShared : FileCommand
{
    public override string Name => "worksharing.sync";
    public override string Group => Sharing.Group;
    public override string Title => "Synchronize with the central model file: send your changes, receive others' and release what is borrowed. This cannot be undone";
    public override string Synonyms => "push changes to the shared file, push my changes, "
        + "sync with central, synchronize, save to central, sync local copy, "
        + "send changes, get others' changes, relinquish, "
        + "relinquish borrowed elements";
    public override bool ClearsUndo => true;
    public override Field[] Fields =>
    [
        new("comment", Kind.Text, "What was done: goes into the central model history") { Optional = true },
        new("keep_taken", Kind.Bool, "Do not release borrowed elements and worksets") { Optional = true },
    ];

    public override string[] CheckFirst(Work work, Args a)
    {
        Sharing.Shared(work.Doc, a.At);
        return [];
    }

    public override string[] Produce(Work work, Args a)
    {
        var doc = work.Doc;
        // The central file itself has nothing to synchronize with: it is only saved, and saving has no line in the journal.
        if (Sharing.IsCentral(doc))
        {
            doc.Save();
            work.Say("The central model itself is open: it was saved, there is nothing to synchronize it with");
            if (a.Has("comment")) work.Say("The words from comment are not written anywhere: Revit keeps the central model history only when local copies are synchronized");
            return [doc.PathName];
        }
        using var transact = new TransactWithCentralOptions();
        using var options = new SynchronizeWithCentralOptions { Comment = a.TextOr("comment") ?? "", SaveLocalBefore = true, SaveLocalAfter = true };
        using var relinquish = new RelinquishOptions(!a.Flag("keep_taken"));
        options.SetRelinquishOptions(relinquish);
        try { doc.SynchronizeWithCentral(transact, options); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not synchronize: {e.Message}", a.At); }
        return [Sharing.Central(doc)];
    }
}

sealed class CreateWorkset : EditCommand
{
    public override string Name => "workset.create";
    public override string Group => Sharing.Group;
    public override string Title => "New workset";
    public override string Synonyms => "workset, new workset, create workset, worksharing section, collaboration partition";
    public override Field[] Fields => [Sharing.Workset, new("visible", Kind.Bool, "Visible in all views (yes without it)") { Optional = true }];

    protected override void Apply(Edit edit)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        Sharing.Shared(doc, a.At);
        var (name, visible) = (a.Text("workset"), a.Flag("visible", true));
        var there = Sharing.Sets(doc).FirstOrDefault(w => Work.Same(w.Name, name));
        if (there is null && !WorksetTable.IsWorksetNameUnique(doc, name)) throw new Refusal("exists_different", $"The name '{name}' is taken", a.Where("workset"));
        if (there is null || a.Has("visible") && there.IsVisibleByDefault != visible)
            edit.Do(Title, () =>
            {
                var id = there?.Id ?? Workset.Create(doc, name).Id;
                WorksetDefaultVisibilitySettings.GetWorksetDefaultVisibilitySettings(doc).SetWorksetVisibility(id, visible);
            });
        edit.Row(new JsonObject { ["workset"] = name, ["already"] = there is not null });
        // By its number: a later command of the same batch may give it another name.
        var made = Sharing.Sets(doc).First(w => Work.Same(w.Name, name)).Id;
        edit.Prove(doc.ProjectInformation.Id, $"workset {name}", _ => { if (!Sharing.Sets(doc).Any(w => w.Id == made)) throw Mismatch("Workset", a.At, name, null); });
    }
}

sealed class ChangeWorkset : EditCommand
{
    public override string Name => "workset.change";
    public override string Group => Sharing.Group;
    public override string Title => "Rename a workset, make it active or remove it, handing its elements to another";
    public override string Synonyms => "make the workset active, "
        + "make workset current, delete workset, active workset, set active workset, rename workset";
    public override Field[] Fields =>
    [
        Sharing.Workset,
        new("name", Kind.Text, "New name") { Optional = true },
        new("active", Kind.Bool, "Make it active: new items go into it") { Optional = true },
        new("delete_into", Kind.Text, "Remove this workset and move its elements to the named one") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        Sharing.Shared(doc, a.At);
        var set = Sharing.Set(doc, a);
        var table = doc.GetWorksetTable();
        if (a.Has("delete_into"))
        {
            var into = Sharing.Set(doc, a, "delete_into");
            if (into.Id == set.Id) throw new Refusal("bad_args", "There is nowhere to move within the same workset", a.Where("delete_into"));
            using var settings = new DeleteWorksetSettings(DeleteWorksetOption.MoveElementsToWorkset, into.Id);
            if (!WorksetTable.CanDeleteWorkset(doc, set.Id, settings)) throw new Refusal("revit_refused", "Revit does not allow removing this workset: another person has it borrowed, or it is the last workset", a.At);
            edit.Do(Title, () => WorksetTable.DeleteWorkset(doc, set.Id, settings));
            edit.Row(new JsonObject { ["deleted"] = set.Name, ["moved_into"] = into.Name });
            edit.Prove(doc.ProjectInformation.Id, $"deletion of workset {set.Name}", _ => { if (Sharing.Sets(doc).Any(w => w.Id == set.Id)) throw Mismatch("The workset was not removed", a.At, null, set.Name); });
            return;
        }
        var name = a.TextOr("name");
        if (name is not null && !Work.Same(name, set.Name))
        {
            if (!WorksetTable.IsWorksetNameUnique(doc, name)) throw new Refusal("exists_different", $"The name '{name}' is taken", a.Where("name"));
            edit.Do(Title, () => WorksetTable.RenameWorkset(doc, set.Id, name));
        }
        if (a.Flag("active") && table.GetActiveWorksetId() != set.Id) edit.Do(Title, () => table.SetActiveWorksetId(set.Id));
        edit.Row(new JsonObject { ["workset"] = name ?? set.Name, ["active"] = table.GetActiveWorksetId() == set.Id });
        edit.Prove(doc.ProjectInformation.Id, $"workset {set.Name}", _ =>
        {
            if (name is not null && table.GetWorkset(set.Id).Name != name) throw Mismatch("Workset name", a.At, name, table.GetWorkset(set.Id).Name);
        });
    }
}

sealed class SetWorkset : EditCommand
{
    public override string Name => "workset.set";
    public override string Group => Sharing.Group;
    public override string Title => "Move elements to a workset";
    public override string Synonyms => "move to workset, assign workset, change workset, split into worksets, organize by worksets";
    public override Field[] Fields => [Many, Sharing.Workset, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        Sharing.Shared(doc, a.At);
        var set = Sharing.Set(doc, a);
        var moved = new List<Element>();
        var already = 0;
        foreach (var e in Editables(edit))
        {
            var parameter = e.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
            if (e.WorksetId == set.Id) { already++; continue; }
            if (parameter is null || parameter.IsReadOnly) throw new Refusal("not_supported", $"'{work.Words(e)}' cannot be moved to another workset: it belongs to its view, family or compound element", a.Where("elements"));
            moved.Add(e);
        }
        if (moved.Count > 0) edit.Do(Title, () => { foreach (var e in moved) e.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM).Set(set.Id.IntegerValue); });
        foreach (var e in moved) edit.Prove(e.Id, "workset", now => { if (now?.WorksetId != set.Id) throw Mismatch("Workset", a.At, set.Name, now is null ? null : doc.GetWorksetTable().GetWorkset(now.WorksetId).Name); });
        edit.Row(new JsonObject { ["workset"] = set.Name, ["moved"] = moved.Count, ["already"] = already });
    }
}

sealed class SharingInfo : EditCommand
{
    public override string Name => "worksharing.info";
    public override string Group => Sharing.Group;
    public override string Title => "Central model, worksets and who has borrowed what; for the named elements: the workset, who borrowed it, who created and last changed it. Changes nothing";
    public override string Synonyms => "who has it, who owns, who created, borrowed, who changed, "
        + "last changed by";
    public override Field[] Fields => [Many with { Optional = true }];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        Sharing.Shared(doc, a.At);
        var table = doc.GetWorksetTable();
        edit.Row(new JsonObject { ["central"] = Sharing.Central(doc), ["this_file_is_central"] = Sharing.IsCentral(doc), ["user"] = doc.Application.Username });
        foreach (var w in Sharing.Sets(doc))
            edit.Row(new JsonObject
            {
                ["workset"] = w.Name, ["elements"] = new FilteredElementCollector(doc).WherePasses(new ElementWorksetFilter(w.Id)).WhereElementIsNotElementType().GetElementCount(),
                ["taken_by"] = w.Owner.Length == 0 ? null : w.Owner, ["open"] = w.IsOpen, ["active"] = table.GetActiveWorksetId() == w.Id, ["visible_by_default"] = w.IsVisibleByDefault,
            });
        foreach (var one in a.List("elements"))
        {
            var e = Any(edit, one);
            var tip = WorksharingUtils.GetWorksharingTooltipInfo(doc, e.Id);
            edit.Row(new JsonObject
            {
                ["element"] = $"{work.Words(e)} ({e.UniqueId})", ["workset"] = table.GetWorkset(e.WorksetId)?.Name,
                ["taken_by"] = tip.Owner.Length == 0 ? null : tip.Owner, ["created_by"] = tip.Creator.Length == 0 ? null : tip.Creator, ["changed_by"] = tip.LastChangedBy.Length == 0 ? null : tip.LastChangedBy,
            });
        }
    }
}
