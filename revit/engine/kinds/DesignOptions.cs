using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A variant of a part of the project, one of a set. Programs can only read variants, so they are made in Revit's own
/// window, and entered by the command that stands behind the list at the bottom of Revit's window.
/// </summary>
sealed class DesignOptionKind : ElementKind
{
    const string Command = "ID_EDIT_DESIGNOPTIONS";
    const int Tree = 2032, NewSet = 2654, New = 2685, MakePrimary = 2653, Edit = 2648, Leave = 2649, AcceptPrimary = 2684, Discard = 1001;

    public override string Name => "design_option";
    public override string Group => "phases and options";
    public override string Title => "design option, one of a set";
    public override string Synonyms => "layout option, second option, alternative, structural options, two options, facade option, compare options, "
        + "alternative layout, option set";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is DesignOption;
    public override Field[] Fields =>
    [
        new("set", Kind.Text, "Name of the set: what the options are for. If there is none, it is created, and the first option of a set is always primary") { AnyCase = true },
        new("name", Kind.Text, "Option name"),
        new("primary", Kind.Bool, "Primary option of the set: views show it and schedules count it. The former primary stops being one") { Optional = true },
    ];

    public static List<DesignOption> Every(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(DesignOption)).Cast<DesignOption>().ToList();
    public static Element SetOf(DesignOption o) => o.Document.GetElement(o.get_Parameter(BuiltInParameter.OPTION_SET_ID).AsElementId());
    /// <summary>Revit adds a word to the name of the primary one, in its own language.</summary>
    public static string NameOf(DesignOption o) => o.get_Parameter(BuiltInParameter.OPTION_NAME).AsString();
    public static string Words(DesignOption o) => $"{SetOf(o).Name}: {NameOf(o)}";

    /// <summary>The option in which everything new is made now, or null for the main model.</summary>
    public static DesignOption? Active(Document doc) => doc.GetElement(DesignOption.GetActiveDesignOptionId(doc)) as DesignOption;

    /// <summary>By its project id, permanent id or name, and when the name stands in several sets, by 'set: name'.</summary>
    public static DesignOption Find(Work work, string asked, string at)
    {
        var all = Every(work.Doc);
        if (all.FirstOrDefault(o => o.UniqueId == asked || work.IdOf(o) == asked) is { } known) return known;
        var found = all.Where(o => Work.Same(NameOf(o), asked) || Work.Same(Words(o), asked)).ToList();
        var there = all.Count == 0 ? "There are no options in the model at all" : $"Existing: {string.Join("; ", all.Select(Words))}";
        return found.Count == 1 ? found[0]
            : throw (found.Count == 0 ? new Refusal("not_found", $"There is no option '{asked}' in the model. {there}", at) : new Refusal("ambiguous", $"There are several options '{asked}'. {there}", at));
    }

    /// <summary>From now on everything new is made in this option, or in the main model when it is null.</summary>
    public static void Enter(Document doc, DesignOption? option, string at)
    {
        if (option is null) { Exit(doc, at); return; }
        if (Active(doc)?.Id == option.Id) return;
        Ribbon.Enter(option, at);
        if (Active(doc)?.Id != option.Id) throw new Refusal("revit_refused", $"Revit did not open option '{Words(option)}'. Everything is undone, the model is as it was", at);
    }

    /// <summary>Such an element may stand in an option. Drawings, types and levels belong to none.</summary>
    public static bool Holds(Element e) => e is Grid or { ViewSpecific: false, Category.CategoryType: CategoryType.Model } and not (ElementType or View);

    /// <summary>What would be made instead of this element now would get into another option, or out of one.</summary>
    public static bool IsElsewhere(Element e) => e.DesignOption is { } own ? own.Id != DesignOption.GetActiveDesignOptionId(e.Document) : Holds(e) && Active(e.Document) is not null;

    public static string Place(DesignOption? option) => option is null ? "in the main model" : $"in option '{Words(option)}'";

    static void Exit(Document doc, string at)
    {
        if (Active(doc) is null) return;
        Window.Panel(doc, Command, at, side => side.Press(Leave));
        if (Active(doc) is { } still) throw new Refusal("revit_refused", $"Revit did not close option '{Words(still)}'. Everything is undone, the model is as it was", at);
    }

    public override JsonObject Read(Work work, Element e) => new() { ["set"] = SetOf((DesignOption)e).Name, ["name"] = NameOf((DesignOption)e), ["primary"] = ((DesignOption)e).IsPrimary };

    /// <summary>A set has one primary option: when another one takes its place, nobody has touched this one.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        if (!((DesignOption)e).IsPrimary) values.Remove("primary");
        return values;
    }

    /// <summary>In a set there is only one of a name.</summary>
    public override Element? Twin(Work work, Args a) => Every(work.Doc).FirstOrDefault(o => Work.Same(SetOf(o).Name, a.Text("set")) && Work.Same(NameOf(o), a.Text("name")));

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var (doc, option, before) = (work.Doc, e as DesignOption, Every(work.Doc));
        var set = before.Where(o => Work.Same(SetOf(o).Name, a.Text("set"))).ToList();
        foreach (var f in new[] { "set", "name" })
            if (a.New(f) && !NamingUtils.IsValidName(a.Text(f))) throw new Refusal("bad_args", $"Name '{a.Text(f)}' has characters that Revit does not accept", a.Where(f));
        if (option is not null && a.New("set")) throw new Refusal("not_supported", "Revit does not move an option to another set, and the set itself is renamed by element.rename", a.Where("set"));
        if (option is not null && a.New("name") && Twin(work, a) is { } other && other.Id != option.Id)
            throw new Refusal("exists_different", $"Option '{a.Text("name")}' already exists in this set", a.Where("name"));
        var primary = a.New("primary") && a.Flag("primary");
        if (a.New("primary") && !primary && (option is not null || set.Count == 0))
            throw new Refusal("bad_args", "A set always has a primary option, and the first option is always primary. Make another one primary", a.Where("primary"));
        if (option is not null && !primary) return null;
        var stood = primary ? set.SelectMany(In).Where(e => work.Things.Has(e) || work.IsOurs(e)).Select(e => (work.Look(e), e.UniqueId, Spot.Of(e))).ToList() : [];
        // While one is being edited, Revit lets nobody change the sets.
        var active = Active(doc);
        Enter(doc, null, a.At);
        Tools.In(null, doc, _ => Window.Panel(doc, Command, a.At, side =>
        {
            if (option is null)
            {
                if (set.Count > 0) Choose(side, set[0], a.At);
                side.Press(set.Count > 0 ? New : NewSet);
                option = Every(doc).FirstOrDefault(o => before.All(b => b.Id != o.Id)) ?? throw new Refusal("revit_refused", "Revit did not create the option. Everything is undone, the model is as it was", a.At);
            }
            if (!primary || option.IsPrimary) return;
            Choose(side, option, a.At);
            side.Press(MakePrimary);
        }));
        Enter(doc, active, a.At);
        Follow(work, set, stood);
        return option;
    }

    public static List<Element> In(DesignOption o) => new FilteredElementCollector(o.Document).WherePasses(new ElementDesignOptionFilter(o.Id)).ToList();

    /// <summary>By what an element is known again when Revit has put another one in its place.</summary>
    public sealed record Spot(ElementId Type, ElementId? Category, XYZ[] Points)
    {
        public static Spot Of(Element e) => new(e.GetTypeId(), e.Category?.Id, Engine.Place.Points(e));
        public bool Is(Element e) => Of(e) is var other && Type == other.Type && Category == other.Category && Engine.Place.Same(Points, other.Points);
    }

    /// <summary>What stood in the option that was the primary one, Revit makes anew when another one takes its place: the same, but under other numbers.</summary>
    static void Follow(Work work, List<DesignOption> set, List<(Known Known, string Uid, Spot Spot)> stood)
    {
        var gone = stood.Where(s => work.Doc.GetElement(s.Known.Element) is null).ToList();
        if (gone.Count == 0) return;
        var there = stood.Select(s => s.Known.Element).ToHashSet();
        var fresh = set.SelectMany(In).Where(e => !there.Contains(e.Id)).ToList();
        foreach (var was in gone)
        {
            if (fresh.FirstOrDefault(was.Spot.Is) is not { } now) continue;
            fresh.Remove(now);
            work.Swap(was.Known, was.Uid, now);
        }
    }

    /// <summary>
    /// Goes down the lines, a set and its options, until this option is chosen. The window does not tell which line it is
    /// on. But an option can be entered there, and then Revit tells which one it is.
    /// </summary>
    /// <returns>The line of its set.</returns>
    static int Choose(Window.Side side, DesignOption option, string at)
    {
        var all = Every(option.Document);
        for (int i = 0, set = 0; i < all.Count + all.Select(o => SetOf(o).Id).Distinct().Count(); i++)
        {
            side.Line(Tree, i);
            if (side.Enabled(AcceptPrimary)) set = i;
            if (!side.Enabled(Edit)) continue;
            side.Press(Edit);
            var now = DesignOption.GetActiveDesignOptionId(option.Document);
            side.Press(Leave);
            if (now == option.Id) return set;
        }
        throw new Refusal("revit_refused", $"Option '{Words(option)}' was not found in the Revit window. Everything is undone, the model is as it was", at);
    }

    /// <summary>The primary option of its set goes into the main model, and the set goes away. That is done with the line of the set chosen.</summary>
    public static void Accept(Document doc, DesignOption option, string at) => Tools.In(null, doc, _ => Window.Panel(doc, Command, at, side =>
    {
        side.Line(Tree, Choose(side, option, at));
        side.Press(AcceptPrimary, Discard);
    }));

    public override Element Create(Work work, Args a)
    {
        var made = (DesignOption)(work.Begun ?? throw new Refusal("revit_refused", "Revit did not create the option", a.At));
        if (SetOf(made) is var set && !Work.Same(set.Name, a.Text("set"))) set.Name = a.Text("set");
        made.Name = a.Text("name");
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) e.Name = a.Text("name");
        return true;
    }
}

/// <summary>Where the following commands build: a design option or the main model.</summary>
sealed class EnterDesignOption : EditCommand
{
    public override string Name => "design_option.enter";
    public override string Group => "phases and options";
    public override string Title => "Keep building in a design option: everything new from the next commands of this batch goes into it. After the batch Revit returns to where it was";
    public override string Synonyms => "switch to an option, set active option";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields => [new("option", Kind.Text, "Option: id in the project, name or 'set: name'; null: the main model") { None = true }];

    protected override void Apply(Edit edit)
    {
        var (a, was) = (edit.Args, DesignOptionKind.Active(edit.Doc));
        var option = a.Has("option") ? DesignOptionKind.Find(edit.Work, a.Text("option"), a.Where("option")) : null;
        DesignOptionKind.Enter(edit.Doc, option, a.Where("option"));
        edit.Row(new JsonObject { ["was"] = DesignOptionKind.Place(was), ["now"] = DesignOptionKind.Place(option) });
    }
}

/// <summary>
/// What stands in the main model already goes into a design option. Revit's own window puts the elements into the primary
/// option of the set and their copies into the others, so what nobody asked for is taken away afterwards.
/// </summary>
sealed class AddToDesignOption : EditCommand
{
    const string Add = "ID_EDIT_ADDTODESIGNOPTIONSET";
    const int Sets = 2664;

    public override string Name => "design_option.add";
    public override string Group => "phases and options";
    public override string Title => "Move existing elements from the main model into a design option. Doors and windows go together with their wall";
    public override string Synonyms => "add to option, put into option, move into option";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields => [new("option", Kind.Text, "Option: id in the project, name or 'set: name'"), Many, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var option = DesignOptionKind.Find(work, a.Text("option"), a.Where("option"));
        var (set, all) = (DesignOptionKind.SetOf(option), Editables(edit));
        foreach (var e in all)
            if (e.DesignOption is { } other && other.Id != option.Id)
                throw new Refusal("not_supported", $"'{work.Words(e)}' is {DesignOptionKind.Place(other)}, and Revit moves into an option only from the main model", a.Where("elements"));
        var move = all.Where(e => e.DesignOption is null).ToList();
        if (move.FirstOrDefault(e => !DesignOptionKind.Holds(e)) is { } odd)
            throw new Refusal("not_supported", $"'{work.Words(odd)}' cannot be in an option: it is not part of the model", a.Where("elements"));
        var (stands, came) = (all.ToDictionary(e => e.Id, e => e.Id), move.Select(e => e.Id).ToHashSet());
        if (move.Count > 0) Move(edit, option, set, move, stands);
        foreach (var (was, now) in stands)
        {
            edit.Prove(now, "option", e =>
            {
                if (e?.DesignOption?.Id != option.Id) throw Mismatch("Element option", a.At, DesignOptionKind.Words(option), e is null ? null : DesignOptionKind.Place(e.DesignOption));
            });
            edit.Row(new JsonObject { ["element"] = work.NameOf(doc.GetElement(now)), ["now"] = DesignOptionKind.Place(option), ["already"] = !came.Contains(was) });
        }
    }

    static void Move(Edit edit, DesignOption option, Element set, List<Element> move, Dictionary<ElementId, ElementId> stands)
    {
        var (work, doc, at) = (edit.Work, edit.Doc, edit.Args.At);
        var others = DesignOptionKind.Every(doc).Where(o => DesignOptionKind.SetOf(o).Id == set.Id).ToList();
        var before = others.SelectMany(DesignOptionKind.In).Select(e => e.Id).ToHashSet();
        // While an option is being edited, Revit adds nothing to the sets.
        var active = DesignOptionKind.Active(doc);
        DesignOptionKind.Enter(doc, null, at);
        Tools.In(null, doc, ui =>
        {
            Tools.Choose(ui, at, move.Select(e => e.Id).ToArray());
            Window.Open(doc, Add, at, w => { w.Choose(Sets, t => t == set.Name); w.Accept(); });
        });
        DesignOptionKind.Enter(doc, active, at);
        var landed = others.ToDictionary(o => o.Id, o => DesignOptionKind.In(o).Where(e => !before.Contains(e.Id)).ToList());
        if (option.IsPrimary)
        {
            edit.Do("Archi: into one option only", () => doc.Delete(landed.Where(l => l.Key != option.Id).SelectMany(l => l.Value).Select(e => e.Id).ToList()));
            return;
        }
        // Here the copy stays and the original goes, so everything that was known about the original is told about the copy.
        var originals = landed[others.First(o => o.IsPrimary).Id].Where(e => work.Things.Has(e) || work.IsOurs(e)).ToList();
        var copies = landed[option.Id].ToList();
        Element? Copy(Element e) { var copy = copies.FirstOrDefault(DesignOptionKind.Spot.Of(e).Is); if (copy is not null) copies.Remove(copy); return copy; }
        var pairs = originals.Select(e => (From: e.Id, e.UniqueId, Known: work.Look(e), To: Copy(e))).ToList();
        if (pairs.FirstOrDefault(p => p.To is null) is { Known: { } lost }) throw new Refusal("revit_refused", $"Revit did not move '{lost.Words}' into the option. Everything is undone, the model is as it was", at);
        edit.Do("Archi: into one option only", () => doc.Delete(landed.Where(l => l.Key != option.Id).SelectMany(l => l.Value).Select(e => e.Id).ToList()));
        foreach (var (from, uid, known, to) in pairs)
        {
            work.Swap(known, uid, to!, settled: true);
            if (stands.ContainsKey(from)) stands[from] = to!.Id;
        }
    }
}

/// <summary>The choice is made: the primary option of a set goes into the main model, the others go away together with the set.</summary>
sealed class AcceptDesignOption : Command
{
    public override string Name => "design_option.accept";
    public override string Group => "phases and options";
    public override string Title => "The choice is made: the primary option of the set becomes part of the main model, the other options and the set itself are deleted. Views remain";
    public override string Synonyms => "accept primary option, keep the chosen option, approve option, make option permanent, finalize design option";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields => [new("set", Kind.Text, "Name of the set. design_option.change assigns the primary option in it") { AnyCase = true }, OverHand];

    public override Outcome Run(Work work, Args a, Transactor transact)
    {
        var (doc, all, outcome) = (work.Doc, DesignOptionKind.Every(work.Doc), new Outcome(a.At) { Changes = [] });
        var options = all.Where(o => Work.Same(DesignOptionKind.SetOf(o).Name, a.Text("set"))).ToList();
        if (options.Count == 0)
        {
            var there = all.Select(o => DesignOptionKind.SetOf(o).Name).Distinct().DefaultIfEmpty("none");
            throw new Refusal("not_found", $"There is no option set '{a.Text("set")}' in the model. Existing: {string.Join("; ", there)}", a.Where("set"));
        }
        foreach (var o in options) Guard(work, o, a, a.Where("set"));
        var (primary, set, active) = (options.First(o => o.IsPrimary), DesignOptionKind.SetOf(options[0]), DesignOption.GetActiveDesignOptionId(doc));
        var (name, gone) = (DesignOptionKind.NameOf(primary), new[] { primary.Id, set.Id });
        var stay = new FilteredElementCollector(doc).WherePasses(new ElementDesignOptionFilter(primary.Id)).Where(e => work.Things.Has(e) || work.IsOurs(e)).Select(e => e.Id).ToList();
        DesignOptionKind.Enter(doc, null, a.At);
        Release(doc, options, outcome, transact);
        foreach (var o in options.Where(o => o.Id != primary.Id).ToList())
        {
            var words = DesignOptionKind.NameOf(o);
            var (whole, with) = Together(work, o, a, transact);
            outcome.Also.AddRange(with.Select(k => (JsonNode)$"Deleted together with option '{words}': {k.Words}"));
            outcome.Gone.UnionWith(transact.Do(Title, a.At, () => doc.Delete(whole)));
        }
        DesignOptionKind.Accept(doc, primary, a.At);
        if (gone.Any(i => doc.GetElement(i) is not null)) throw new Refusal("revit_refused", "Revit did not accept the option. Everything is undone, the model is as it was", a.At);
        outcome.Gone.UnionWith(gone);
        DesignOptionKind.Enter(doc, doc.GetElement(active) as DesignOption, a.At);
        foreach (var id in stay)
            outcome.Proofs[(id, "option")] = e =>
            {
                if (e is null || e.DesignOption is not null) throw new Refusal("mismatch", "Not everything from the primary option remained in the main model. Everything is undone, the model is as it was", a.At);
            };
        outcome.Changes.Add((JsonNode)new JsonObject { ["set"] = a.Text("set"), ["accepted"] = name, ["elements"] = stay.Count });
        return outcome;
    }

    /// <summary>A view that shows one of these options would go away with it, or Revit would ask about it in one more window.</summary>
    static void Release(Document doc, List<DesignOption> options, Outcome outcome, Transactor transact)
    {
        var bound = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => (View: v, Shows: v.get_Parameter(BuiltInParameter.VIEWER_OPTION_VISIBILITY)))
            .Where(v => v.Shows is { IsReadOnly: false } p && options.Any(o => o.Id == p.AsElementId())).ToList();
        if (bound.Count > 0) transact.Do("Archi: views show the main model", outcome.At, () => bound.Count(v => v.Shows.Set(ElementId.InvalidElementId)));
        outcome.Also.AddRange(bound.Select(v => (JsonNode)$"View '{v.View.Name}' showed one of these options, now it shows the same as all views"));
    }
}
