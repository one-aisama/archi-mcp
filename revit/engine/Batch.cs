using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Runs commands as one action: check everything, build, read back from the model, compare.
/// Any difference or Revit error undoes the whole batch. A trial run is always undone.
/// </summary>
static class Batch
{
    const int AlsoShown = 50, MostRuns = 12, MostAtOnce = 200, MostRefused = 20;
    /// <summary>After the first refusal the rest is only looked through for more of them, and for no longer than this.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    public static readonly Field[] Fields =
    [
        new("title", Kind.Text, "What is being done. Everything together is undone in Revit under this name"),
        new("mode", Kind.Choice, "Trial run (trial) or with writing (apply)") { Options = ["trial", "apply"] },
        new("phase", Kind.Text, "Phase of everything new. Not named: the one in which the view on screen is open, or the last one if another file is on screen") { Optional = true },
        new("commands", Kind.Any, "Commands in order"),
    ];
    static readonly Field[] Item = [new("name", Kind.Text, "Command name"), new("args", Kind.Any, "Command fields")];

    public static JsonObject Run(Document doc, Args request)
    {
        var (title, apply) = ("Archi: " + request.Text("title"), request.Text("mode") == "apply");
        if (doc.IsReadOnly) throw new Refusal("read_only", "The file is open read-only");
        if (doc.IsModifiable) throw new Refusal("busy", "Another change is in progress in the model");
        if (doc.IsFamilyDocument) throw new Refusal("bad_document", "A family is open, not a project");
        var items = Read(request);
        var building = items.Where(i => i.Command is not FileCommand).ToList();
        if (items.Count > 1 && items.FirstOrDefault(i => i.Command is UndoWork) is { Command: not null } undo) throw new Refusal("bad_args", "edit.undo goes alone in a batch: otherwise it is unclear what it will undo", undo.Args.At);
        foreach (var (command, args) in building) command.Ahead(doc, args);
        if (building.Any(i => i.Command.OnScreen(doc))) Screen.Show(doc);

        var (work, transact) = (new Work(doc, new Stage(doc, request.TextOr("phase"), request.Where("phase"))), new Transactor(doc));
        List<Outcome> done = [];
        var (refused, fallen, since) = (new List<Refusal>(), new HashSet<string>(StringComparer.CurrentCultureIgnoreCase), new Stopwatch());
        var parts = new List<(Command Command, int From, int To, List<string> Also, JsonObject? Told)>();
        var (reply, warned) = (new JsonObject { ["applied"] = apply, ["undo"] = null, ["file"] = doc.PathName }, new List<string>());
        var at = request.Where("commands");
        work.Transact = transact;
        // Joints and plates of steel are worked out within the batch: only so are they read, compared and taken back with it.
        using var steel = Steel.AtOnce(doc);
        // Everything new goes into the design option that the person edits now, unless a command chooses another place.
        var option = DesignOptionKind.Active(doc);
        using (var group = new TransactionGroup(doc, title))
        {
            group.Start();
            try
            {
                for (int i = 0; i < building.Count; i++)
                {
                    var command = building[i].Command;
                    var alike = building.Skip(i).TakeWhile((b, n) => n == 0 || command is not Job && command.Packs && b.Command == command).Select(b => b.Args).ToList();
                    i += alike.Count - 1;
                    Each(command, alike);
                    if (refused.Count > 0 && (refused.Count == MostRefused || since.Elapsed > Patience)) break;
                }
                if (refused.Count > 0) throw Refusal.Together(refused);

                // Those that are of no use together are done one by one, and each that is refused is told.
                void Each(Command command, List<Args> all)
                {
                    if (refused.Count > 0 && all.Count == 1 && Leans(all[0])) { Fall(all[0]); return; }
                    if (refused.Count == 0 || all.Count == 1)
                    {
                        if (Attempt(() => One(command, all)) is not { } why) return;
                        if (all.Count == 1)
                        {
                            refused.Add(why.Within(at));
                            Fall(all[0]);
                            since.Start();
                            return;
                        }
                    }
                    foreach (var one in all)
                    {
                        if (refused.Count > 0 && (refused.Count == MostRefused || since.Elapsed > Patience)) return;
                        Each(command, [one]);
                    }
                }

                // What names something that was refused can only be refused too, and that tells nothing.
                bool Leans(Args args) => fallen.Count > 0 && Texts(args.Json).Any(fallen.Contains);
                void Fall(Args args) { foreach (var name in new[] { "id", "name" }) if (args.Json[name] is JsonValue v && v.TryGetValue(out string? called)) fallen.Add(called); }
                static IEnumerable<string> Texts(JsonNode? node) => node switch
                {
                    JsonObject o => o.SelectMany(p => Texts(p.Value)), JsonArray list => list.SelectMany(Texts), JsonValue v when v.TryGetValue(out string? text) => [text], _ => [],
                };

                void One(Command command, List<Args> all)
                {
                    var args = all[0];
                    at = args.At;
                    var (first, also, told) = (done.Count, new List<string>(), (JsonObject?)null);
                    if (command is not Job job)
                    {
                        DoAll(command, all);
                        parts.AddRange(Enumerable.Range(first, done.Count - first).Select(n => (command, n, n + 1, also, told)));
                        return;
                    }
                    var waiting = new List<(JobStep Step, Args Asked)>();
                    void Flush()
                    {
                        if (waiting.Count == 0) return;
                        var from = done.Count;
                        DoAll(waiting[0].Step.Command, waiting.Select(w => w.Asked).ToList());
                        for (int n = 0; n < waiting.Count; n++) waiting[n].Step.Element = done[from + n].Element;
                        waiting.Clear();
                        at = args.At;
                    }
                    foreach (var step in job.Steps(work, args, also))
                    {
                        told ??= step.Told;
                        if (step.Told is not null) continue;
                        if (waiting.Count > 0 && waiting[0].Step.Command != step.Command) Flush();
                        var asked = Args.Check(step.Args, step.Fields, $"{args.At}, step {done.Count + waiting.Count - first + 1} ({step.Command.Name})");
                        if (step.MayFail) Try(step, asked);
                        else
                        {
                            waiting.Add((step, asked));
                            if (!step.Loose || !step.Command.Packs) Flush();
                        }
                        at = args.At;
                    }
                    Flush();
                    parts.Add((command, first, done.Count, also, told));
                }
                Finish(work, done);
                CheckFiles(work, items);
                work.Sign(transact);
                DesignOptionKind.Enter(doc, option, at);
                if (apply && transact.Wrote) reply["undo"] = title;
                if (work.Stage.Used) reply["phase"] = work.Stage.Phase.Name;
                reply["elements"] = new JsonArray(parts.Select(p => (JsonNode)(p.Command is Job ? ReportJob(p.Command, done[p.From..p.To], p.Also, p.Told, apply) : Report(done[p.From], apply))).ToArray());
                warned = Warned(work, transact.Warnings);
                if (apply) group.Assimilate(); else group.RollBack();
            }
            catch (Exception e)
            {
                if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                if (e is Refusal r) throw r.Within(at);
                throw new Refusal("engine_error", $"Failure inside the Archi program itself: {e.GetType().Name}, {e.Message}. Everything is undone, the model is as before", at, Place(e));
            }
        }
        // From here on the model is changed already, and nothing that goes wrong may hide that.
        if (apply && transact.Wrote) Journal.Did(doc, title);
        Produce(work, apply ? items : [], building.Count == 0, reply);
        var here = option is null ? [] : new[] { $"The user is now editing the option '{DesignOptionKind.Words(option)}': everything new without design_option.enter goes into it" };
        reply["warnings"] = new JsonArray(here.Concat(warned).Select(w => (JsonNode)w).ToArray());
        return reply;

        void Do(Command command, List<Args> all)
        {
            at = all[0].At;
            var (outcome, each) = Step(work, command, all, transact);
            foreach (var o in each) o.By = command;
            Settle(work, done, outcome, all[0]);
            if (each.Count > 1)
            {
                // What came along with all of them is told with the last one, and is followed from there.
                each[^1].Also.AddRange(outcome.Also);
                each[^1].Gone.UnionWith(outcome.Gone);
                foreach (var (was, now) in outcome.Replaced) each[^1].Replaced[was] = now;
            }
            done.AddRange(each);
        }

        // Two of one number in a row: the second finds the first, so they are not made together.
        void DoAll(Command command, List<Args> all)
        {
            for (int from = 0; from < all.Count;)
            {
                var (names, count) = (new HashSet<string>(), 0);
                while (from + count < all.Count && count < MostAtOnce && (all[from + count].TextOr("id") is not { } id || names.Add(id))) count++;
                var some = all.GetRange(from, count);
                from += count;
                if (count == 1) { Do(command, some); continue; }
                var why = Attempt(() => Do(command, some));
                if (why is null) continue;
                // Something wrong in the request itself is told as it is. What Revit did not do with all of them it may do with each, and then it is seen which one is in the way.
                if (why.Code is not ("mismatch" or "revit_refused")) throw why;
                foreach (var one in some) Do(command, [one]);
            }
        }

        void Try(JobStep step, Args args)
        {
            step.Refused = Attempt(() => Do(step.Command, [args]));
            if (step.Refused is null) step.Element = done[^1].Element;
        }

        // Nothing is left of what was refused.
        Refusal? Attempt(Action body)
        {
            var (known, written, before) = (work.Keep(), transact.Keep(), done.Count);
            using var alone = new TransactionGroup(doc, title);
            alone.Start();
            try
            {
                body();
                alone.Assimilate();
                return null;
            }
            catch (Refusal r)
            {
                alone.RollBack();
                done.RemoveRange(before, done.Count - before);
                known();
                written();
                return r;
            }
        }
    }

    /// <summary>Where in the program it broke, the innermost place first, for whoever mends it. Before it, the call of Revit that broke there.</summary>
    static JsonArray Place(Exception e)
    {
        var frames = new StackTrace(e).GetFrames().Select(f => f.GetMethod()).OfType<MethodBase>().ToList();
        static bool Ours(MethodBase m) => m.DeclaringType?.Namespace == typeof(Batch).Namespace;
        var called = frames.TakeWhile(m => !Ours(m)).LastOrDefault(m => m.DeclaringType?.Namespace?.StartsWith("Autodesk.") == true);
        return new(frames.Where(Ours).Take(6).Prepend(called).OfType<MethodBase>().Select(m => (JsonNode)$"{m.DeclaringType!.Name}.{m.Name}").ToArray());
    }

    static List<(Command Command, Args Args)> Read(Args request)
    {
        if (request.Json["commands"] is not JsonArray { Count: > 0 } list) throw new Refusal("bad_args", "There are no commands", request.Where("commands"));
        var (read, refused) = (new List<(Command, Args)>(), new List<Refusal>());
        for (int i = 0; i < list.Count && refused.Count < MostRefused; i++)
            try
            {
                var item = Args.Check(list[i], Item, $"{request.Where("commands")}[{i}]");
                var command = Command.Named(item.Text("name")) ?? throw new Refusal("not_found", $"There is no command '{item.Text("name")}'", item.Where("name"));
                read.Add((command, Args.Check(item.Json["args"], command.Fields, item.Where("args"))));
            }
            catch (Refusal r) { refused.Add(r); }
        return refused.Count > 0 ? throw Refusal.Together(refused) : read;
    }

    /// <summary>Everything that can be told about the files before the model is written, two commands for one file too.</summary>
    static void CheckFiles(Work work, List<(Command Command, Args Args)> items)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (command, args) in items)
            if (command is FileCommand maker && maker.CheckFirst(work, args).Any(path => !taken.Add(Path.GetFullPath(path))))
                throw new Refusal("exists_different", "Two commands of the batch write to the same file. Name different ones", args.At);
    }

    static void Produce(Work work, List<(Command Command, Args Args)> items, bool filesOnly, JsonObject reply)
    {
        var (files, lost, notes) = (new JsonArray(), new JsonArray(), new JsonArray());
        foreach (var (command, args) in items)
        {
            if (command is not FileCommand maker) continue;
            work.Told();
            try
            {
                foreach (var path in maker.Produce(work, args)) files.Add((JsonNode)path);
                foreach (var note in work.Told()) notes.Add((JsonNode)note);
                if (maker.ClearsUndo)
                {
                    reply["undo"] = null;
                    Journal.Forget(work.Doc);
                }
                if (maker is UndoWork { Taken: { } taken }) reply["undone"] = taken;
            }
            catch (Exception e)
            {
                var why = e as Refusal ?? new Refusal("revit_refused", $"The file was not made: {e.Message}", args.At);
                if (filesOnly && files.Count == 0) throw why;
                lost.Add(why.ToJson());
            }
        }
        reply["files"] = files;
        if (lost.Count > 0) reply["files_failed"] = lost;
        if (notes.Count > 0) reply["notes"] = notes;
    }

    /// <summary>
    /// Runs one command. How an element stood before, and whether a person had changed it, can be seen only before
    /// the command. So when the command touches elements not read yet, or Revit deletes such ones by itself, it is taken
    /// back, they are read, and it runs again. Every run reads more of them, so this ends.
    /// </summary>
    static (Outcome Together, List<Outcome> Each) Step(Work work, Command command, List<Args> all, Transactor transact)
    {
        var args = all[0];
        work.Foretold.Clear();
        for (var (runs, passing) = (1, false); ; runs++)
        {
            work.Things = new Things(work);
            work.Told();
            work.Swapped.Clear();
            using var attempt = new TransactionGroup(work.Doc, command.Title);
            using var watch = new Watch(work.Doc, transact);
            var (warned, back) = (transact.Warnings.Count, work.Keep());
            attempt.Start();
            try
            {
                work.Watch = watch;
                var each = all.Count > 1 ? command.RunAll(work, all, transact) : [command.Run(work, args, transact)];
                var outcome = Outcome.Of(each);
                // One that Revit has not kept till the end of the command stands for nothing, and the old one is told as gone.
                foreach (var (was, now) in work.Swapped.Where(s => work.Doc.GetElement(s.Value) is not null))
                {
                    outcome.Gone.Add(was);
                    outcome.Own.Add(now);
                    outcome.Replaced[was] = now;
                }
                work.Stage.Claim(watch.Added, transact, args.At);
                foreach (var e in Touched(work))
                    // The lines of a drawing that has just been put right are gone.
                    if (e.IsValidObject && !outcome.Own.Contains(e.Id) && work.Seen(e.Id) is { Kind: { } kind, State: { } before } known)
                        try { kind.Mend(work, e, before, transact, args.At); }
                        catch (Refusal r) { throw r.About(known.Words, args.At); }
                var missed = (outcome.Drawing ? [] : Touched(work)).Where(e => work.IsMissed(e) && (!outcome.Whole || work.IsOurs(e))).Select(e => e.Id)
                    .Concat(watch.Taken.Where(i => !outcome.Gone.Contains(i) && work.Seen(i) is null)).Distinct().ToList();
                if (missed.Count == 0 || passing)
                {
                    attempt.Commit();
                    outcome.Also.InsertRange(0, work.Told().Select(t => (JsonNode)t));
                    return (outcome, each);
                }
                attempt.RollBack();
                back();
                transact.Warnings.RemoveRange(warned, transact.Warnings.Count - warned);
                var there = missed.Select(work.Doc.GetElement).Where(e => e is not null).ToList();
                if (runs == MostRuns) throw new Refusal("not_supported", $"Revit changes ever new elements along with this every time, the last ones: {string.Join("; ", there.Take(5).Select(work.Words))}. Do this in parts", args.At);
                foreach (var e in there) work.Look(e);
                // What came and went within the command was not in the model before it: there is nothing to read.
                passing = there.Count == 0;
            }
            catch
            {
                if (attempt.HasStarted() && !attempt.HasEnded()) attempt.RollBack();
                throw;
            }
        }
    }

    /// <summary>
    /// What stood in the model before the command and may stand differently now. Revit does not always call a door or a cornice
    /// changed when only its wall is, so what is set into changed elements counts too, and so does what Archi has worked out from them.
    /// </summary>
    static List<Element> Touched(Work work) => Touched(work.Doc, work.Watch.Changed).Concat(Note.WorkedOut(work)).DistinctBy(e => e.Id).Where(e => !work.Watch.Added.Contains(e.Id)).ToList();

    public static IEnumerable<Element> Touched(Document doc, IEnumerable<ElementId> ids)
    {
        var changed = ids.Distinct().Select(doc.GetElement).Where(e => e is not null).ToList();
        var hosts = changed.OfType<HostObject>().ToDictionary(h => h.Id);
        IEnumerable<T> All<T>() where T : Element => hosts.Count == 0 ? [] : new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>();
        // Cornices and split faces are looked for from their side: there are few of them, and to ask each host what hangs on it takes long.
        var inside = hosts.Values.SelectMany(h => h.FindInserts(true, false, true, true)).Select(doc.GetElement)
            .Concat(All<WallSweep>().Where(s => s.GetHostIds().Any(hosts.ContainsKey))).Concat(All<FaceSplitter>().Where(s => hosts.ContainsKey(s.SplitElementId)));
        return changed.Concat(inside.Where(e => e is not null)).DistinctBy(e => e.Id);
    }

    /// <summary>Checks what the command did, takes note of it and names everything else that changed along the way.</summary>
    static void Settle(Work work, List<Outcome> done, Outcome outcome, Args args)
    {
        var (doc, watch, things) = (work.Doc, work.Watch, new Things(work));
        if (watch.Added.Count + watch.Modified.Count + watch.Deleted.Count > 0) work.Stale();
        work.Changed.UnionWith(watch.Added.Concat(watch.Changed));
        work.Recount(watch.Added.Concat(watch.Changed));
        foreach (var o in outcome.All)
        {
            o.Sheet = Check(work, o);
            if (o.Kind is not { } made) continue;
            o.Goal = o.Goal!.With(work.Fixed(made.Fields, o.Goal.Json));
            o.Asked = o.Asked!.With(work.Fixed(made.Fields, o.Asked.Json));
        }
        foreach (var (key, check) in outcome.Proofs) { check(doc.GetElement(key.Element)); work.Proofs[key] = check; }
        GiveWay(work, outcome);
        foreach (var o in outcome.All)
            o.Unseen.AddRange((o.Kind is { } sort ? sort.ToBeSeen && !o.Removed ? [o.Element] : [] : o.Own.Where(watch.Added.Contains)).Where(i => doc.GetElement(i) is { } e && !OnView.Shows(e)));

        if (outcome.Kind is null)
            foreach (var e in outcome.Own.Select(doc.GetElement).Where(e => e is not null))
            {
                var was = work.Look(e);
                var now = work.Reread(e);
                if (was.Kind is null || was.State is null) continue;
                var earlierOnes = Earlier(e);
                if (!was.Kind.Is(e))
                {
                    outcome.Also.Add($"'{work.Words(e)}' is no longer {was.Kind.Brief}: the {was.Kind.Name}.* commands do not describe it");
                    foreach (var earlier in earlierOnes) earlier.Turned = true;
                    continue;
                }
                StillWorks(work, was, e, outcome.At);
                var changed = Sheet.Compare(work, was.Kind.Fields, was.State, now.State ?? []);
                if (changed.Ok) continue;
                outcome.Also.Add(Changed(work, e, was.Kind, changed));
                MoveGoals(e, changed, now.State);
            }

        var others = new List<string>();
        // Lines and planes of a sketch or a railing go with it.
        foreach (var e in (outcome.Whole ? work.Everything() : outcome.Drawing ? [] : Touched(work)).Where(e => !outcome.Own.Contains(e.Id) && !(e is CurveElement or ReferencePlane or Dimension && things.InSketch(e))))
        {
            var known = work.Look(e);
            if (known is { Kind: { } kind, State: { } before })
            {
                StillWorks(work, known, e, outcome.At);
                // The mark of an element that a person had changed is left alone, or their change would be forgotten.
                known.Renew |= known.Ours && known.ByHand is null;
                var now = kind.TryRead(work, e);
                var changed = Sheet.Compare(work, kind.Fields, before, now ?? []);
                if (changed.Ok) continue;
                if (outcome.Whole) MoveGoals(e, changed, now);
                else outcome.Also.Add(Changed(work, e, kind, changed));
                known.State = now;
            }
            // Views that no command knows are called changed by Revit after almost anything.
            else if (!outcome.Whole && e is not View && things.Has(e)) others.Add($"Changed along with this — {work.Words(e)}");
        }
        if (outcome is { Kind: null, Drawing: false }) others.AddRange(watch.Added.Where(i => !outcome.Own.Contains(i)).Select(doc.GetElement).Where(e => e is not null && things.Has(e)).Select(e => $"Appeared along with this — {work.Words(e)}"));
        // What a deletion takes along is named by the command itself.
        var taken = outcome.Removed ? [] : watch.Taken.Where(i => !outcome.Gone.Contains(i)).Select(work.Seen).OfType<Known>().ToList();
        var missed = taken.Where(k => k.Matters).ToList();
        Command.Forgo(missed, args, "Along with this Revit will delete");
        outcome.Also.AddRange(missed.Select(k => (JsonNode)$"Revit deleted along with this — {k.Words}"));
        outcome.Also.AddRange(others.Take(AlsoShown).Select(w => (JsonNode)w));
        if (others.Count > AlsoShown) outcome.Also.Add($"More changed elements: {others.Count - AlsoShown}");
        if (taken.Count - missed.Count is var inner and > 0) outcome.Also.Add($"Along with this Revit deleted internal elements: {inner}");

        IEnumerable<Outcome> Earlier(Element e) => done.SelectMany(o => o.All).Where(o => o.Kind is not null && o.Element == e.Id);
        // An edit moves the goal: these values of what this batch made before are now expected the way the edit left them.
        void MoveGoals(Element e, Sheet changed, JsonObject? now)
        {
            foreach (var earlier in Earlier(e))
            {
                var goal = earlier.Goal!.Json.DeepClone().AsObject();
                foreach (var field in changed.Different) goal[field] = now?[field]?.DeepClone();
                earlier.Goal = earlier.Goal.With(goal);
            }
        }
    }

    /// <summary>
    /// What Revit warned about, the same words once with how many times, and the elements by their names while they are still there: of a trial nothing is left.
    /// Those without a number in the project may all go under one name: they are told by the number of Revit.
    /// </summary>
    static List<string> Warned(Work work, List<(string Text, List<ElementId> About)> warnings) => warnings.GroupBy(w => w.Text).Select(g =>
    {
        var times = g.Select(w => string.Join(" ", w.About.Select(id => id.Value).Order())).Distinct().Count();
        var about = g.SelectMany(w => w.About).Distinct().Select(work.Doc.GetElement).Where(e => e is not null).ToList();
        var names = about.Take(5).Select(e => $"'{work.Words(e)}'{(work.IdOf(e) is null ? $" ({e.Id.Value})" : "")}");
        return $"{g.Key}{(times > 1 ? $" Warnings like this: {times}." : "")}{(about.Count == 0 ? "" : $" Elements: {string.Join(", ", names)}{(about.Count > 5 ? $" and {about.Count - 5} more" : "")}")}";
    }).ToList();

    static JsonNode Changed(Work work, Element e, ElementKind kind, Sheet changed) => new JsonObject { ["id"] = work.NameOf(e), ["title"] = kind.Brief, ["changes"] = changed.ToJson(true, "was", "now") };

    static void StillWorks(Work work, Known was, Element e, string at)
    {
        if (was.Works && was.Kind!.Is(e) && !was.Kind.Works(work, e)) throw new Refusal("mismatch", $"After this '{work.Words(e)}' ({was.Kind.Brief}) cuts nothing or is left without a solid. Everything is undone, the model is as before", at);
    }

    /// <summary>Edits of the same element made earlier in the batch may give way to this command, but not in silence.</summary>
    static void GiveWay(Work work, Outcome outcome)
    {
        foreach (var (key, check) in work.Proofs.Where(p => !outcome.Proofs.ContainsKey(p.Key) && (outcome.Whole || outcome.Own.Contains(p.Key.Element) || outcome.Gone.Contains(p.Key.Element))).ToList())
        {
            var element = outcome.Replaced.GetValueOrDefault(key.Element) ?? key.Element;
            work.Proofs.Remove(key);
            try { check(work.Doc.GetElement(element)); work.Proofs[key with { Element = element }] = check; }
            catch (Refusal) { outcome.Also.Add($"No longer as specified earlier in this same batch: {work.Seen(key.Element)?.Words}, {key.What}"); }
        }
    }

    /// <summary>The model against what is expected of the element. Any difference takes everything back.</summary>
    static Sheet Check(Work work, Outcome o, bool later = false)
    {
        try { return Measured(work, o, later); }
        catch (Refusal r) when (o.Words is not null) { throw r.About(o.Words, o.At); }
    }

    /// <param name="later">At the end of the batch, when other commands may have moved what follows the model by itself.</param>
    static Sheet Measured(Work work, Outcome o, bool later)
    {
        var element = work.Doc.GetElement(o.Element);
        if (o.Removed) return element is null ? new Sheet() : throw new Refusal("mismatch", "The element was not deleted. Everything is undone, the model is as before", o.At);
        if (o.Kind is not { } kind) return new Sheet();
        if (element is null) throw new Refusal("mismatch", "The built element disappeared from the model. Everything is undone, the model is as before", o.At);
        var state = kind.ReadBack(work, element);
        var goal = later ? kind.Recall(work, element, o.Goal!.Json) : o.Goal!.Json;
        o.Also.AddRange(kind.Settle(element, goal, state).Select(t => (JsonNode)t));
        var sheet = Sheet.Compare(work, kind.Fields, goal, state);
        kind.Prove(work, element, o.Goal, sheet);
        if (!sheet.Ok) throw new Refusal("mismatch", "What was built is not what was asked for. Everything is undone, the model is as before", o.At, sheet.ToJson(onlyDifferent: true));
        if (!o.Already && !o.ByPerson) work.Saw(element, o.ProjectId, kind, state, kind.Works(work, element));
        else
        {
            work.Look(element).State = state;
            if (o.ProjectId is not null && work.IdOf(element) is null) work.Number(element, o.ProjectId);
        }
        return sheet;
    }

    /// <summary>The last word is the model itself: everything asked for is read once more when all is done.</summary>
    static void Finish(Work work, List<Outcome> done)
    {
        work.Stale();
        // Where each element stands now: the later commands are followed one by one, because Revit may bring an old number back.
        ElementId? Now(ElementId id, int after)
        {
            foreach (var later in done.Skip(after + 1))
                if (later.Replaced.TryGetValue(id, out var next)) id = next;
                else if (later.Gone.Contains(id)) return null;
            return id;
        }
        var made = done.SelectMany((command, i) => command.All.Where(o => o.Kind is not null).Select(o => (Outcome: o, Now: Now(o.Element, i), Command: command))).ToList();
        foreach (var last in made.Where(m => m.Now == m.Outcome.Element && !m.Outcome.Turned).GroupBy(m => m.Now).Select(g => g.Last()))
        {
            work.Told();
            Check(work, last.Outcome, later: true);
            // What a proof has to say is told only now: a slab may have come over a stair since it was laid.
            last.Command.Also.AddRange(work.Told().Select(t => (JsonNode)t));
        }
        foreach (var (key, check) in work.Proofs) check(work.Doc.GetElement(key.Element));
        foreach (var command in done) foreach (var o in command.All) Seen(work, command, o);
        if (done.Count > 0) done[^1].Also.AddRange(FitWall.Reminders(work).Concat(RebarLedger.Reminders(work)).Select(t => (JsonNode)t));
        foreach (var (o, now, _) in made)
        {
            if (now is null || work.Doc.GetElement(now) is not { } e) continue;
            o.Uid = e.UniqueId;
            o.Later = Sheet.Compare(work, o.Kind!.Fields, o.Asked!.Json, work.Look(e).State ?? []).Different;
        }
    }

    /// <summary>
    /// What is drawn on a view is meant to be seen there, and Revit does not say when it is not. Asked at the end, because a later command
    /// may have shown it. What was hidden before the command, or came along with other things, is only told.
    /// </summary>
    static void Seen(Work work, Outcome command, Outcome o)
    {
        var unseen = o.Unseen.Select(work.Doc.GetElement).Where(e => e is not null && !OnView.Shows(e)).ToList();
        if (unseen.Count == 0) return;
        var reason = OnView.Why(work, unseen[0]);
        if (o.Kind is null || o.Already || o.Dim || reason.Unsure)
        {
            command.Also.Add($"{reason.Why}.{(unseen.Count > 1 ? $" More like this: {unseen.Count - 1}." : "")} {reason.Do}");
            return;
        }
        var refused = new Refusal("not_visible", $"{reason.Why}. Everything is undone, the model is as before. {reason.Do}", o.At);
        throw o.Words is null ? refused : refused.About(o.Words, o.At);
    }

    /// <summary>A job is told by its steps. That every value of them matched goes without saying: otherwise nothing would be left of it.</summary>
    static JsonObject ReportJob(Command job, List<Outcome> steps, List<string> notes, JsonObject? told, bool applied)
    {
        var (rows, also) = (new JsonArray(), new JsonArray(notes.Select(n => (JsonNode)n).ToArray()));
        foreach (var o in steps)
        {
            var row = Report(o, applied);
            row.Remove("measured");
            if (row["also"] is JsonArray more) foreach (var line in more) also.Add(line?.DeepClone());
            row.Remove("also");
            // What a job does to hundreds of elements at once is told by a few of them and a number.
            if (row["changes"] is JsonArray { Count: > 30 } many)
            {
                (row["changes"], row["changes_left_out"]) = (new JsonArray(many.Take(10).Select(c => c?.DeepClone()).ToArray()), many.Count - 10);
            }
            rows.Add((JsonNode)row);
        }
        // An edit of elements of any category tells by its rows whether there was anything to do.
        static bool Idle(Outcome o) => o.Already || o is { Kind: null, Removed: false, Changes: { Count: > 0 } all } && all.All(c => c?["already"] is JsonValue v && v.TryGetValue(out bool so) && so);
        var r = new JsonObject { ["command"] = job.Name, ["already"] = steps.Count == 0 || steps.Where(o => o.By is not CheckCommand).ToList() is { Count: > 0 } done && done.All(Idle), ["steps"] = rows };
        if (told is not null) r["result"] = told;
        if (also.Count > 0) r["also"] = also;
        return r;
    }

    static JsonObject Report(Outcome o, bool applied)
    {
        var r = new JsonObject { ["command"] = o.By.Name };
        if (o.ProjectId is not null) r["id"] = o.ProjectId;
        if (o.Removed) r["removed"] = true;
        else if (o.Kind is not null)
        {
            r["already"] = o.Already;
            // After a rollback a new element is gone together with its Revit id.
            if (o.Uid is null) r["removed_later"] = true;
            else if (applied || o.Already) r["uid"] = o.Uid;
            r["measured"] = o.Sheet.Without(o.Later).ToJson();
            if (o.Later.Count > 0) r["changed_later"] = new JsonArray(o.Later.Order().Select(f => (JsonNode)f).ToArray());
        }
        if (o.Changes is not null) r["changes"] = o.Changes;
        if (o.Result is not null) r["result"] = o.Result;
        if (o.Also.Count > 0) r["also"] = new JsonArray(o.Also.Select(a => a.DeepClone()).ToArray());
        return r;
    }
}

/// <summary>One Revit transaction per step. Revit's messages go into the reply instead of dialogs on the screen.</summary>
sealed class Transactor(Document doc)
{
    /// <summary>What Revit warned about and which elements it named.</summary>
    public readonly List<(string Text, List<ElementId> About)> Warnings = [];
    /// <summary>A change is being made only to see what it does.</summary>
    public bool Trying { get; private set; }
    /// <summary>Something was written, so there is an action to take back in Revit.</summary>
    public bool Wrote { get; private set; }
    /// <summary>Remembers what has been written and warned about so far. The result goes back to it when a step is taken back.</summary>
    public Action Keep()
    {
        var (wrote, warned) = (Wrote, Warnings.Count);
        return () =>
        {
            Wrote = wrote;
            Warnings.RemoveRange(warned, Warnings.Count - warned);
        };
    }
    /// <summary>The step that is being done now.</summary>
    (Transaction Transaction, Failures Failures, string At)? step;
    readonly List<(FailureDefinitionId Warning, ElementId[] About, string Why, string At)> refused = [];

    /// <summary>A warning of Revit that in the current step means the request was not done: the step is then refused.</summary>
    public void Refuses(FailureDefinitionId warning, string why, string field, params ElementId[] about) => refused.Add((warning, about, why, $"{step?.At}.{field}"));

    public T Do<T>(string name, string at, Func<T> body)
    {
        refused.Clear();
        var (result, failures, kept) = Once(name, at, body);
        if (!kept) throw Refused(name, failures, at);
        foreach (var r in refused)
            if (failures.Found.Any(w => w.Definition == r.Warning && r.About.Any(w.About.Contains))) throw new Refusal("revit_refused", r.Why, r.At);
        // What Revit warned about may be gone by now, for example the railings it puts on a new stair.
        Warnings.AddRange(failures.Found.Where(w => w.About.Count == 0 || w.About.Any(i => doc.GetElement(i) is not null)).Select(w => (w.Text, w.About.ToList())));
        Wrote = true;
        return result;
    }

    /// <summary>The first answer of Revit to a change, before it works through the model. Nothing is left of the change.</summary>
    public T Glance<T>(string name, Func<T> body)
    {
        using var t = new Transaction(doc, name);
        t.Start();
        try { return body(); }
        finally { t.RollBack(); }
    }

    /// <summary>
    /// Works with views that stand in the file only for a while. They are deleted, and only then is all of it taken back: the part of Revit that
    /// finds the ways of people keeps every view it has drawn, forgets it only when it is told that the view is deleted, and hears nothing of what
    /// is rolled back. With one dead view in there it finds no way in any file until Revit is started again.
    /// </summary>
    public T Lend<T>(string name, string at, Func<ICollection<ElementId>> make, Func<T> use)
    {
        using var group = new TransactionGroup(doc, name);
        group.Start();
        Trying = true;
        ICollection<ElementId> made = [];
        try
        {
            (made, var failures, var kept) = Once(name, at, make);
            if (kept) return use();
            made = [];
            throw Refused(name, failures, at);
        }
        finally
        {
            if (made.Count > 0) Once(name, at, () => doc.Delete(made));
            group.RollBack();
            Trying = false;
        }
    }

    /// <summary>Learns what a change would do: makes it and takes it back. Broken are the elements Revit's errors were about.</summary>
    public (T Result, HashSet<ElementId> Broken) Learn<T>(string name, string at, Func<T> body)
    {
        using var group = new TransactionGroup(doc, name);
        group.Start();
        Trying = true;
        try
        {
            var (result, failures, _) = Once(name, at, body);
            return (result, failures.Broken);
        }
        finally
        {
            group.RollBack();
            Trying = false;
        }
    }

    /// <summary>The same for what is seen only when the change is kept, such as a picture of it.</summary>
    public T Look<T>(string name, string at, Action body, Func<T> look)
    {
        using var group = new TransactionGroup(doc, name);
        group.Start();
        Trying = true;
        try
        {
            var (_, failures, kept) = Once<object?>(name, at, () => { body(); return null; });
            return kept ? look() : throw Refused(name, failures, at);
        }
        finally
        {
            group.RollBack();
            Trying = false;
        }
    }

    /// <summary>
    /// Does a part of the current step in an edit mode of Revit, that of a stair or of a sketch. Such a mode does not start
    /// inside a transaction and wants one of its own. So what the step has done so far is kept, and after the mode its
    /// transaction goes on. When anything fails later, the group around takes all of it back.
    /// Faces go there with their lines, and with them dimensions that a person has put: see <see cref="Failures.Forgoes"/>.
    /// </summary>
    /// <param name="start">Starts the mode and tells what is edited in it.</param>
    public ElementId Aside(EditScope mode, Func<ElementId> start, Action<ElementId> body)
    {
        var (t, failures, at) = step ?? throw new InvalidOperationException("no step to stand aside from");
        failures.Forgoes = true;
        void Keep(Transaction done) { if (done.Commit() != TransactionStatus.Committed) throw Refused(t.GetName(), failures, at); }
        using (mode)
        {
            Keep(t);
            try
            {
                var edited = start();
                using var inner = new Transaction(doc, t.GetName());
                Begin(inner, failures);
                body(edited);
                Keep(inner);
                mode.Commit(failures);
                if (failures.Errors.Count > 0) throw Refused(t.GetName(), failures, at);
                Begin(t, failures);
                return edited;
            }
            finally { if (mode.IsActive) mode.Cancel(); }
        }
    }

    /// <summary>Draws a sketch anew, so that what is made by it stays the same element.</summary>
    public void Redraw(Sketch sketch, IEnumerable<Curve> lines)
    {
        var mode = new SketchEditScope(doc, "Archi: sketch");
        Aside(mode, () => { mode.Start(sketch.Id); return sketch.Id; }, _ =>
        {
            // The arrow that tilts a slab lies in its sketch as well.
            doc.Delete(sketch.GetAllElements().Where(i => doc.GetElement(i) is ModelCurve curve && curve.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) is null).ToList());
            foreach (var line in lines) doc.Create.NewModelCurve(line, sketch.SketchPlane);
        });
    }

    /// <summary>Revit only shows what an error is about. Here the elements with numbers of the project are named, or whoever asked would not know which of them is in the way.</summary>
    Refusal Refused(string name, Failures failures, string at)
    {
        var about = failures.Broken.Select(doc.GetElement).Select(e => e is Sketch sketch ? doc.GetElement(sketch.OwnerId) : e).OfType<Element>().Select(Mark.IdOf).OfType<string>().Distinct().Take(5).Select(id => $"'{id}'").ToList();
        return new("revit_refused", $"Revit did not run '{name}': {string.Join("; ", failures.Errors.Distinct())}{(about.Count == 0 ? "" : $" ({string.Join(", ", about)})")}", at);
    }

    static void Begin(Transaction t, Failures failures)
    {
        var options = t.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(failures);
        options.SetClearAfterRollback(true);
        options.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(options);
        t.Start();
    }

    (T Result, Failures Failures, bool Kept) Once<T>(string name, string at, Func<T> body)
    {
        using var t = new Transaction(doc, name);
        var failures = new Failures();
        Begin(t, failures);
        step = (t, failures, at);
        try
        {
            var result = body();
            return (result, failures, t.Commit() == TransactionStatus.Committed);
        }
        catch (Exception e)
        {
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            if (e is Autodesk.Revit.Exceptions.ApplicationException) throw new Refusal("revit_refused", $"Revit did not run '{name}': {e.Message}", at);
            throw;
        }
        finally { step = null; }
    }

    sealed class Failures : IFailuresPreprocessor
    {
        public readonly List<string> Errors = [];
        public readonly List<(string Text, ICollection<ElementId> About, FailureDefinitionId Definition)> Found = [];
        public readonly HashSet<ElementId> Broken = [];
        /// <summary>A dimension or a spot height that has lost its face is no error but goes away, as Revit itself offers. The batch then asks about it like about all that a command takes along.</summary>
        public bool Forgoes;

        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            var forgone = false;
            foreach (var f in a.GetFailureMessages())
            {
                var about = f.GetFailingElementIds();
                if (f.GetSeverity() == FailureSeverity.Warning) { Found.Add((f.GetDescriptionText(), about, f.GetFailureDefinitionId())); a.DeleteWarning(f); }
                else if (Forgoes && about.Count > 0 && about.All(i => a.GetDocument().GetElement(i) is Dimension) && f.HasResolutionOfType(FailureResolutionType.DeleteElements))
                {
                    f.SetCurrentResolutionType(FailureResolutionType.DeleteElements);
                    a.ResolveFailure(f);
                    forgone = true;
                }
                else { Errors.Add(f.GetDescriptionText()); Broken.UnionWith(about); }
            }
            return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : forgone ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }
}
