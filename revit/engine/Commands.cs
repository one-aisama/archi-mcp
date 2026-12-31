using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What a command did.</summary>
sealed class Outcome(string at)
{
    Args? goal;

    public string At => at;
    /// <summary>Absent when the command edits elements of any category: it proves its result itself.</summary>
    public ElementKind? Kind;
    public ElementId Element = ElementId.InvalidElementId;
    public string? ProjectId;
    /// <summary>Full or partial set of values the element had to get.</summary>
    public Args? Asked;
    /// <summary>The same at the end of the batch: later edits may have changed some of them on purpose.</summary>
    public Args? Goal { get => goal ?? Asked; set => goal = value; }
    /// <summary>Already: nothing had to be done. ByPerson: the element is not ours, so it gets no mark.</summary>
    public bool Already, Removed, ByPerson;
    /// <summary>A later edit made another sort of element of it, so its values are no longer expected.</summary>
    public bool Turned;
    /// <summary>Elements the command was asked to make or change, and those it took away on purpose.</summary>
    public HashSet<ElementId> Own = [], Gone = [];
    /// <summary>Everything in the model was moved on purpose: Archi's own elements get new marks, the rest is neither read nor listed.</summary>
    public bool Whole;
    /// <summary>Hundreds of small things were drawn on one view, and the command has looked after them itself: they are neither read nor listed one by one.</summary>
    public bool Drawing;
    /// <summary>What was made anew: the element that is gone, and the one that stands in its place.</summary>
    public Dictionary<ElementId, ElementId> Replaced = [];
    /// <summary>Elements made again together with this one, because they stood on it.</summary>
    public List<Outcome> Again = [];
    /// <summary>Of commands that were run as one: what each of them did. This one then stands for all of them, see <see cref="Of"/>.</summary>
    List<Outcome>? pack;
    public IEnumerable<Outcome> All => pack?.SelectMany(o => o.All) ?? Again.Prepend(this);

    /// <summary>What several commands of one kind did together, for the checks that look at everything a step has changed.</summary>
    public static Outcome Of(List<Outcome> pack) => pack is [var one] ? one
        : new(pack[0].At) { Kind = pack[0].Kind, pack = pack, Own = [.. pack.SelectMany(o => o.Own)], Gone = [.. pack.SelectMany(o => o.Gone)],
            Replaced = pack.SelectMany(o => o.Replaced).ToDictionary(r => r.Key, r => r.Value) };
    /// <summary>What it has drawn on a view that does not show it. Dim: that was so before the command too, so nobody asked for it to be seen.</summary>
    public List<ElementId> Unseen = [];
    public bool Dim;
    /// <summary>Checks of an edit, by element and by what was edited. The element is null when it is gone.</summary>
    public Dictionary<(ElementId Element, string What), Action<Element?>> Proofs = [];
    public JsonArray? Changes;
    public List<JsonNode> Also = [];
    public Sheet Sheet = new();
    /// <summary>Its permanent id at the end of the batch, and the values that later commands made different.</summary>
    public string? Uid;
    public HashSet<string> Later = [];
    /// <summary>For an element made again along with another one: what it is called in a refusal.</summary>
    public string? Words;
    /// <summary>What a command that only looks at the model has to say.</summary>
    public JsonObject? Result;
    /// <summary>The command that did it.</summary>
    public Command By = null!;
}

abstract class Command
{
    protected static readonly Field Id = new("id", Kind.Text, "Id in the project, for example W1. The element is found by it later and is not created a second time");
    protected static readonly Field Which = new("id", Kind.Text, "Id in the project, permanent Revit id (uid), or name if it is unique in Revit");
    protected static readonly Field OverHand = new("over_hand_changes", Kind.Bool, "The user allowed changing what they created or edited by hand") { Optional = true };

    public abstract string Name { get; }
    public abstract string Group { get; }
    public abstract string Title { get; }
    /// <summary>What people call it besides the title, through commas: 'hole in the wall', 'cut a wall'. The search for commands treats each as one more name.</summary>
    public virtual string Synonyms => "";
    public abstract Field[] Fields { get; }
    public abstract Outcome Run(Work work, Args args, Transactor transact);
    /// <summary>Many of these one after another are run as one: Revit works through the model once for all of them, not for each.</summary>
    public virtual bool Packs => false;
    public virtual List<Outcome> RunAll(Work work, List<Args> all, Transactor transact) => all.Select(a => Run(work, a, transact)).ToList();
    /// <summary>The file must be in front of the person while the command runs.</summary>
    public virtual bool OnScreen(Document doc) => false;
    /// <summary>Makes ready what cannot be made once the work on the model has begun, such as a family that needs a window of its own.</summary>
    public virtual void Ahead(Document doc, Args args) { }

    public JsonObject Describe() => new() { ["name"] = Name, ["group"] = Group, ["title"] = Title, ["words"] = Synonyms, ["args"] = Field.SchemaOf(Fields) };

    public static Command? Named(string name) => All.FirstOrDefault(c => c.Name == name);

    static Command[]? all;
    public static Command[] All => all ??=
    [
        .. ElementKind.All.SelectMany(k => new Command[] { new CreateElement(k), new ChangeElement(k) }),
        .. ElementKind.Classes.Where(t => t.IsSubclassOf(typeof(Command)) && !t.IsAbstract && t.GetConstructor([]) is not null).Select(t => (Command)Activator.CreateInstance(t)!),
    ];

    /// <summary>An element that a person made, or changed after Archi, is touched only with permission. What stands in a curtain wall belongs to whoever made the wall.</summary>
    protected static void Guard(Work work, Element e, Args args, string? at = null)
    {
        // Read before anything else: afterwards it cannot be told how the element stood.
        var known = work.Look(e);
        if (args.Flag("over_hand_changes") || !known.Ours && known.Kind?.Untouched(e) == true) return;
        if (!known.Ours && Whole(e) is { } whole)
        {
            Guard(work, whole, args, at);
            return;
        }
        if (!known.Ours) throw new Refusal("changed_by_hand", $"'{work.Words(e)}' was created by a person. It may be changed only with their permission (over_hand_changes)", at ?? args.At);
        if (known.ByHand is { } edits)
            throw new Refusal("changed_by_hand", $"'{work.Words(e)}' was changed by a person after Archi. Ask the user whose version to keep", at ?? args.At, edits.ToJson(true, "left_by_archi", "now"));
    }

    /// <summary>
    /// What Revit has made this for: the curtain wall or the glass roof of a panel, mullion, door or window, the stair of the arrow that comes with
    /// it on every plan, the area or the path that its bars and sheets are laid out for.
    /// </summary>
    static Element? Whole(Element e) => e switch
    {
        Autodesk.Revit.DB.Architecture.StairsPath arrow => e.Document.GetElement(arrow.StairsId.HostElementId),
        Autodesk.Revit.DB.Structure.RebarInSystem bar => e.Document.GetElement(bar.SystemId),
        Autodesk.Revit.DB.Structure.FabricSheet sheet => e.Document.GetElement(sheet.FabricAreaOwnerId),
        _ => Thing.GlassOf(e),
    };

    /// <summary>Before an element is moved. Revit calls a part of a group pinned as well, but no command takes such a pin off.</summary>
    public static void Unpinned(Work work, Element e, string at)
    {
        if (work.Doc.GetElement(e.GroupId) is { } group) throw new Refusal("not_supported", $"'{work.Words(e)}' is in the group '{group.Name}': it can be moved, pinned and deleted only in Revit itself, in group edit mode", at);
        if (e.Pinned) throw new Refusal("pinned", $"'{work.Words(e)}' is pinned. First remove the pin with the element.pin command", at);
    }

    /// <summary>
    /// What goes away together with an element: doors of a wall, dimensions, tags, views of a level. Only Revit itself
    /// knows it, so the element is deleted and the deletion is taken back. What a person made or changed there is
    /// given up only with permission. All are the elements to delete, With is what a person would miss.
    /// </summary>
    protected static (HashSet<ElementId> All, List<Known> With) Together(Work work, Element e, Args args, Transactor transact)
    {
        var (doc, id, words, kind) = (work.Doc, e.Id, work.Words(e), work.Look(e).Kind);
        if (!work.Foretold.TryGetValue(id, out var foretold)) work.Foretold[id] = foretold = Foretell(work, id, args, transact);
        var (all, gone, touched, quiet) = foretold;
        // Read now, while they stand as before, or the deletion would have to be taken back for it and done again.
        foreach (var other in Batch.Touched(doc, touched.Concat(quiet)).Where(o => work.IsMissed(o) || quiet.Contains(o.Id)).ToList()) work.Look(other);
        var (things, itself) = (new Things(work), doc.GetElement(id));
        var others = gone.Where(i => i != id).OrderBy(i => i.Value).Select(doc.GetElement).Where(d => d is not null).ToList();
        // The tag and the dimension line of a tag of a row bear no mark of Archi: they go with it, and with it they come back.
        var inner = others.SelectMany(d => ElementKind.For(d)?.Remade(d) ?? []).ToHashSet();
        var with = others.Where(d => work.IsOurs(d) || things.Has(d) && !inner.Contains(d.Id)).Where(d => kind?.Owns(itself, d) != true).Select(work.Look).ToList();
        Forgo(with, args, $"Along with '{words}' this will also delete");
        return (all, with);
    }

    static (HashSet<ElementId> All, ICollection<ElementId> Gone, List<ElementId> Touched, List<ElementId> Quiet) Foretell(Work work, ElementId id, Args args, Transactor transact)
    {
        var (doc, watch) = (work.Doc, work.Watch);
        var all = ElementKind.Whole(doc.GetElement(id));
        // A dimension that also holds on to something else does not go away by itself: Revit refuses the deletion.
        bool Grows(ICollection<ElementId> gone, HashSet<ElementId> broken)
        {
            var hanging = new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Where(d => !all.Contains(d.Id) && !gone.Contains(d.Id) && (broken.Contains(d.Id) || DimensionKind.HoldsOn((Dimension)d, gone))).Select(d => d.Id).ToList();
            all.UnionWith(hanging);
            return hanging.Count > 0;
        }
        // What goes away is known at once; what it does to the rest, only after Revit has worked through the whole model.
        try { while (Grows(transact.Glance("Archi: what will be deleted", () => doc.Delete(all)), [])) { } }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw Held(work, id, all, args); }
        while (true)
        {
            watch.Tried.Clear();
            watch.TriedGone.Clear();
            var (gone, broken) = transact.Learn("Archi: what will be deleted along with it", args.At, () => doc.Delete(all));
            if (!Grows(gone, broken)) return (all, gone, watch.Tried.ToList(), watch.TriedGone.Except(gone).ToList());
        }
    }

    /// <summary>Revit does not give some elements away and does not say why. Tells what it can be told by.</summary>
    static Refusal Held(Work work, ElementId id, HashSet<ElementId> all, Args args)
    {
        var doc = work.Doc;
        var stuck = doc.GetElement(all.FirstOrDefault(i => !DocumentValidation.CanDeleteElement(doc, i)) ?? id) ?? doc.GetElement(id);
        // Reference planes and the like drawn while a component was edited in place, or a stair by its sketch, go only with it.
        // Revit works out what hangs on an element by trying, so in a big model the search is cut off after a while.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        IEnumerable<Element> All(Type type) => new FilteredElementCollector(doc).OfClass(type);
        var holder = All(typeof(FamilyInstance)).Where(h => h is FamilyInstance { Symbol.Family.IsInPlace: true })
            .Concat(All(typeof(Autodesk.Revit.DB.Architecture.Stairs))).Concat(All(typeof(Autodesk.Revit.DB.Architecture.Railing)))
            .TakeWhile(_ => clock.Elapsed.TotalSeconds < 15)
            .FirstOrDefault(h => h.Id != stuck.Id && h.GetDependentElements(null).Contains(stuck.Id));
        var why = holder is FamilyInstance { Symbol.Family.IsInPlace: true } part ? $"it is part of the in-place family '{part.Symbol.Family.Name}' and goes only together with it: element.delete with id {part.UniqueId}"
            : holder is not null ? $"it is part of '{work.Words(holder)}' and goes only together with it: element.delete with id {holder.UniqueId}"
            : stuck is ElementType type && !new FilteredElementCollector(doc).OfClass(type.GetType()).Cast<ElementType>().Any(t => t.Id != type.Id && t.FamilyName == type.FamilyName) ? "it is the last type of its family, and a family cannot be in a project without a type"
            : "the project itself or another element needs it, Revit does not name the reason";
        return new Refusal("not_supported", $"Revit does not allow deleting '{work.Words(stuck)}': {why}", args.At + ".id");
    }

    /// <summary>What a person made or changed is given up only with permission.</summary>
    public static void Forgo(IEnumerable<Known> lost, Args args, string what)
    {
        var hand = lost.Where(k => !k.Ours || k.ByHand is not null).ToList();
        if (hand.Count > 0 && !args.Flag("over_hand_changes"))
            throw new Refusal("changed_by_hand", $"{what} things a person made or edited by hand ({hand.Count}): {string.Join("; ", hand.Take(5).Select(k => k.Words))}. Ask the user; with their permission: over_hand_changes", args.At);
    }
}

/// <summary>
/// Makes files out of the finished model: PDF, DWG, IFC. Runs after the changes are kept; a trial only checks the request.
/// </summary>
abstract class FileCommand : Command
{
    /// <summary>After such a command Revit can undo nothing.</summary>
    public virtual bool ClearsUndo => false;
    /// <summary>Refuses what cannot be done, without writing anything. Returns the full paths of the files to be made.</summary>
    public abstract string[] CheckFirst(Work work, Args args);
    /// <summary>Writes the files and returns their full paths.</summary>
    public abstract string[] Produce(Work work, Args args);
    public sealed override Outcome Run(Work work, Args args, Transactor transact) => throw new InvalidOperationException("file commands run after the batch");
}

/// <summary>Looks at the model as the commands before it have left it, and tells. It changes nothing, so it may follow any trial.</summary>
abstract class CheckCommand : Command
{
    public override string Group => "checks";
    protected abstract JsonObject Tell(Work work, Args args);
    public sealed override Outcome Run(Work work, Args args, Transactor transact) => new(args.At) { Result = Tell(work, args) };
}

/// <summary>
/// A piece of work made of other commands. Each of them is run, checked against the model and taken back exactly as if the
/// request had named it, so a job has no rules of its own about what it builds.
/// </summary>
abstract class Job : Command
{
    public override string Group => "ready jobs";
    /// <summary>The commands one after another. The next one is asked for when the one before it is done and can be looked at.</summary>
    /// <param name="also">What the agent has to know besides: what was left out and why.</param>
    public abstract IEnumerable<JobStep> Steps(Work work, Args args, List<string> also);
    public sealed override Outcome Run(Work work, Args args, Transactor transact) => throw new InvalidOperationException("a job goes by its steps");
}

/// <summary>One command of a job.</summary>
sealed class JobStep(string command, JsonObject args)
{
    /// <summary>Not a command but what the job has counted, for the agent to read.</summary>
    public JobStep(JsonObject told) : this("", []) => Told = told;
    public JsonObject? Told { get; }

    public Command Command => Command.Named(command) ?? throw new InvalidOperationException($"no command {command}");
    /// <summary>What a job makes needs no number in the project: the job itself finds it again.</summary>
    public Field[] Fields => (Command is CreateElement) ? [.. Command.Fields.Select(f => f.Name == "id" ? f with { Optional = true } : f)] : Command.Fields;
    /// <summary>As if it were a part of the request: a number that came from code is readable as its own type only.</summary>
    public JsonNode? Args => JsonNode.Parse(args.ToJsonString());
    /// <summary>The element it made or found, once it is done.</summary>
    public ElementId Element = ElementId.InvalidElementId;
    /// <summary>The job is worth doing without this step: when it is refused, it alone is taken back, and the job tells what is left out.</summary>
    public bool MayFail { get; init; }
    /// <summary>The job names its next step without looking at what this one has made, so both may be run as one, see <see cref="Command.Packs"/>.</summary>
    public bool Loose { get; init; }
    /// <summary>Why such a step was refused.</summary>
    public Refusal? Refused;
}

sealed class CreateElement(ElementKind kind) : Command
{
    public override string Name => kind.Name + ".create";
    public override string Group => kind.Group;
    public override string Title => "Create: " + kind.Title;
    public override string Synonyms => "create, add, build, draw, place, make, new, set up, install, arrange, " + kind.Synonyms;
    public override bool OnScreen(Document doc) => kind.OnScreen(doc);
    public override Field[] Fields => [kind.KnownByItself ? Id with { Optional = true } : Id, .. kind.Fields];

    public override Outcome Run(Work work, Args args, Transactor transact)
    {
        if (There(work, args) is { } old) return old;
        work.Begun = kind.Begin(work, null, args, transact);
        return Made(args, transact.Do(Title, args.At, () => kind.Create(work, args)));
    }

    public override bool Packs => kind.Packs;
    public override List<Outcome> RunAll(Work work, List<Args> all, Transactor transact)
    {
        // What the new ones stand in changes with them. Read now, or all of them would have to be taken back for it and made again.
        foreach (var f in kind.Fields.Where(f => f.Kind == Kind.Ref && f.Target == typeof(Element)))
            foreach (var host in all.Where(a => a.Has(f.Name)).Select(a => work.Find(a.Text(f.Name), f.Target, f.Fits)).OfType<Element>().DistinctBy(e => e.Id)) work.Look(host);
        var there = all.Select(a => There(work, a)).ToList();
        var asked = all.Where((_, i) => there[i] is null).ToList();
        if (asked.Count == 0) return there!;
        var made = new Queue<Element>(transact.Do(Title, all[0].At, () => kind.CreateAll(work, asked)));
        return there.Select((o, i) => o ?? Made(all[i], made.Dequeue())).ToList();
    }

    Outcome Made(Args args, Element made) => new(args.At) { Kind = kind, Element = made.Id, ProjectId = args.TextOr("id"), Asked = args, Own = [made.Id] };

    Outcome? There(Work work, Args args)
    {
        var id = args.TextOr("id");
        var named = id is null ? null : work.ById(id);
        return (named ?? kind.Twin(work, args)) is { } old ? Present(work, args, id, old, named is null ? args.Where(kind.KnownBy) : args.At) : null;
    }

    /// <summary>What is already there counts as made only when nothing differs.</summary>
    /// <param name="by">The place in the request by which it was recognised.</param>
    Outcome Present(Work work, Args args, string? id, Element old, string by)
    {
        if (!kind.Is(old)) throw new Refusal("exists_different", $"'{id ?? args.TextOr("name")}' is already a different element: {ElementKind.For(old)?.Title ?? old.Category?.Name}", args.At);
        // Under another number it is not touched, so what a person has done to it does not matter here.
        var other = id is not null && work.IdOf(old) is { } own && own != id ? own : null;
        if (other is null && work.Look(old).ByHand is not null) Guard(work, old, args);
        kind.Meant(work, old, args);
        var now = kind.ReadBack(work, old);
        _ = kind.Settle(old, args.Json, now).ToList();
        var (same, words) = (Sheet.Compare(work, kind.Fields, args.Json, now), other is null ? $"'{work.Words(old)}' already exists" : $"'{Work.FullName(old)}' already exists under the id '{other}'");
        if (!same.Ok) throw new Refusal("exists_different", $"{words}, but it is different. To change it, there is the {kind.Name}.change command", by, same.ToJson(true, "asked", "now"));
        if (other is not null) throw new Refusal("exists_different", $"{words}; refer to that one", args.At + ".id");
        if (id is not null) work.Remember(id, old);
        return new Outcome(args.At) { Kind = kind, Element = old.Id, ProjectId = id, Asked = args, Already = true, Own = [old.Id] };
    }
}

sealed class ChangeElement(ElementKind kind) : Command
{
    public override string Name => kind.Name + ".change";
    public override string Group => kind.Group;
    public override string Title => "Change only what is named: " + kind.Title;
    public override string Synonyms => "change, edit, modify, set, move, shift, enlarge, reduce, raise, lower, adjust, " + kind.Synonyms;
    public override bool OnScreen(Document doc) => kind.OnScreen(doc);
    public override Field[] Fields => [Which, .. kind.Fields.Select(Part), OverHand];
    public override bool Packs => kind.Apart;
    /// <summary>Whatever is not named stays, in groups of values too.</summary>
    static Field Part(Field f) => f with { Optional = true, Filled = f.Filled || !f.Optional, Otherwise = null, Item = f.Kind == Kind.Group ? f.Item.Select(Part).ToArray() : f.Item };

    public override Outcome Run(Work work, Args args, Transactor transact)
    {
        var name = args.Text("id");
        var old = (kind.GoesByName is { } type ? work.Find(name, type, kind.Is, args.Where("id")) : null) ?? work.Find(name, typeof(Element), at: args.Where("id")) ?? throw new Refusal("not_found", $"There is no element '{name}' in the model", args.At + ".id");
        if (!kind.Is(old)) throw new Refusal("bad_args", $"'{name}' is not {kind.Brief} but {ElementKind.For(old)?.Brief ?? old.Category?.Name}", args.At + ".id");
        Guard(work, old, args);
        var before = kind.ReadBack(work, old);
        // Unnamed values must stay as they were, so they are compared too.
        var full = args.Over(work, before, kind.Fields);
        var changed = kind.Fields.Where(f => full.New(f.Name)).ToList();
        if (changed.FirstOrDefault(f => f.Moves) is { } moved) Unpinned(work, old, args.Where(moved.Name));
        var users = old is ElementType && changed.Count > 0 ? new FilteredElementCollector(work.Doc).WhereElementIsNotElementType().Count(e => e.GetTypeId() == old.Id) : 0;
        // Everything is as it is asked to be. What a person has changed is still to be taken into the mark, once that is allowed.
        bool already = changed.Count == 0 && work.Look(old).ByHand is null;
        var outcome = new Outcome(args.At) { Kind = kind, Element = old.Id, ProjectId = work.IdOf(old), Already = already, ByPerson = !work.IsOurs(old) && !kind.Untouched(old), Asked = full };
        if (changed.Count > 0) foreach (var part in kind.Remade(old)) work.Expendable(work.Doc.GetElement(part));
        outcome.Dim = !OnView.Shows(old);
        if (changed.Count > 0) kind.Begin(work, old, full, transact);
        if (changed.Count > 0 && !transact.Do(Title, args.At, () => kind.Change(work, old, full))) Anew(work, old, args, transact, outcome);
        outcome.Own.Add(outcome.Element);
        // A value that the model did not tell may appear with the change.
        foreach (var f in kind.Fields) before.TryAdd(f.Name, null);
        var told = kind.Fields.Where(f => args.Names(f.Name) || f.Echoes?.Split(' ').Any(args.Names) != true).ToArray();
        outcome.Changes = Sheet.Compare(work, told, before, kind.ReadBack(work, work.Doc.GetElement(outcome.Element)), true).ToJson(true, "was", "now");
        if (users > 0) outcome.Also.Add($"Elements using this type: {users}. They changed along with it");
        return outcome;
    }

    /// <summary>
    /// Makes the element again under the same project id, and then everything of Archi that stood on the old one:
    /// dimensions, tags, openings.
    /// </summary>
    void Anew(Work work, Element old, Args args, Transactor transact, Outcome outcome)
    {
        var id = old.Id;
        var (all, with) = Together(work, old, args, transact);
        var again = with.Where(k => k.Ours).ToList();
        if (again.FirstOrDefault(k => k.State is null || k.Kind!.Fields.Any(f => f.IsWords(k.State[f.Name]))) is { } odd)
            throw new Refusal("not_supported", $"Revit can only build this anew, and '{odd.Words}', which stands on it, cannot be described with command fields. Delete it first", args.At);
        var standing = again.Select(k => k.Element).Prepend(id).Select(work.Doc.GetElement).ToList();
        if (standing.FirstOrDefault(e => e.GroupId != ElementId.InvalidElementId || e.AssemblyInstanceId != ElementId.InvalidElementId) is { } part)
            throw new Refusal("not_supported", $"Revit can only build this anew, and '{work.Words(part)}' is in the group or assembly '{work.Doc.GetElement(part.GroupId != ElementId.InvalidElementId ? part.GroupId : part.AssemblyInstanceId).Name}': what is built will not go back into it. First ungroup it in Revit", args.At);
        if (standing.FirstOrDefault(DesignOptionKind.IsElsewhere) is { } apart)
            throw new Refusal("not_supported", $"Revit can only build this anew, and '{work.Words(apart)}' is not where new things go but {DesignOptionKind.Place(apart.DesignOption)}. Put design_option.enter before this command", args.At);
        outcome.Also.AddRange(with.Where(k => !k.Ours).Select(k => (JsonNode)$"Deleted along with it: {k.Words}"));
        var dim = standing.Where(e => !OnView.Shows(e)).Select(e => e.Id).ToHashSet();

        // In the order they were made: what refers to another one was made after it.
        var jobs = again.Select(k => (k.Element, Kind: k.Kind!, k.Id, k.Words, Asked: Args.Of(k.Kind!.Fields, k.Kind.Again(k.State!), args.At), Of: (Outcome?)null))
            .Prepend((Element: id, Kind: kind, Id: outcome.ProjectId, Words: work.Words(work.Doc.GetElement(id)), Asked: outcome.Asked!.Fresh(), Of: outcome)).ToList();
        var carried = jobs.ToDictionary(j => j.Element, j => work.Doc.GetElement(j.Element) is var e ? (e.UniqueId, Extras: new Extras(e, j.Kind), Make: work.Stage.As(e, () => j.Kind.Create(work, j.Asked))) : default);
        if (!args.Flag("over_hand_changes") && jobs.Select(j => (j.Words, carried[j.Element].Extras.Loses)).FirstOrDefault(x => x.Loses.Count > 0) is { Words: { } whose } hand)
            throw new Refusal("changed_by_hand", $"Revit can only build this anew, and then '{whose}' will lose what was made by hand: {string.Join(", ", hand.Loses)}. Ask the user; with their permission: over_hand_changes", args.At);
        outcome.Gone.UnionWith(transact.Do(Title, args.At, () => { DimensionKind.LetGo(work, all.Concat(with.Select(k => k.Element)), told: false); return work.Doc.Delete(all); }));
        foreach (var job in jobs)
        {
            var (uid, extras, make) = carried[job.Element];
            List<string> lost = [];
            Element made;
            try
            {
                work.Begun = job.Kind.Begin(work, null, job.Asked, transact);
                made = transact.Do(job.Of is null ? "Archi: build anew" : Title, args.At, () =>
                {
                    var e = make();
                    lost = extras.Put(e, job.Kind, outcome.Replaced);
                    job.Kind.Reseat(work, e, job.Asked);
                    extras.Pin(e);
                    return e;
                });
            }
            catch (Refusal r) when (job.Of is null) { throw r.About(job.Words, args.At); }
            if (job.Id is not null) work.Remember(job.Id, made);
            // Values read from the model call the old element by its permanent id.
            work.Remember(uid, made);
            outcome.Own.Add(made.Id);
            outcome.Replaced[job.Element] = made.Id;
            if (job.Of is not null) outcome.Element = made.Id;
            else
            {
                outcome.Again.Add(new Outcome(args.At) { Kind = job.Kind, Element = made.Id, ProjectId = job.Id, Asked = job.Asked, Words = job.Words, Dim = dim.Contains(job.Element) });
                outcome.Also.Add($"Built anew along with it: {job.Words}");
            }
            if (lost.Count > 0) outcome.Also.Add($"Built anew: {job.Words}. Not carried over from the old one: {string.Join(", ", lost)}");
        }
    }
}

sealed class DeleteElement : Command
{
    public override string Name => "element.delete";
    public override string Group => "editing";
    public override string Title => "Delete an element. Names everything that will be deleted along with it";
    public override string Synonyms => "take out a partition, merge two rooms, "
        + "remove, erase, delete extra, get rid of, delete wall, delete furniture, extra element, no longer needed, "
        + "remove partition, remove wall, demolish partition, demolish wall now";
    public override Field[] Fields => [Which with { Title = "Id in the project, uid or name: for types, levels, views, materials and everything that goes by a name" }, OverHand];

    public override Outcome Run(Work work, Args args, Transactor transact)
    {
        var name = args.Text("id");
        var old = work.Find(name, typeof(Element), at: args.Where("id")) ?? work.ByName(name, args.Where("id")) ?? throw new Refusal("not_found", $"There is no element '{name}' in the model", args.At + ".id");
        Guard(work, old, args);
        Unpinned(work, old, args.At + ".id");
        var outcome = new Outcome(args.At) { Element = old.Id, ProjectId = name, Removed = true };
        var (all, with) = Together(work, old, args, transact);
        outcome.Also.AddRange(with.Select(k => (JsonNode)$"Deleted along with it: {k.Words}"));
        outcome.Also.AddRange(Land.Dug(work.Doc, all).Select(t => (JsonNode)$"Along with it the excavation that it cut in the terrain '{work.Words(t)}' is gone"));
        outcome.Gone.UnionWith(transact.Do(Title, args.At, () => { DimensionKind.LetGo(work, all.Concat(with.Select(k => k.Element)), told: true); return work.Doc.Delete(all); }));
        return outcome;
    }
}
