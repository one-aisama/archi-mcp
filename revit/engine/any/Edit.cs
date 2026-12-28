using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A change of elements of any category: find them, guard the work of people, do it and leave a check of the
/// result. Nothing is done when it is already so. What else Revit changed along the way is told by <see cref="Batch"/>.
/// </summary>
abstract class EditCommand : Command
{
    public override string Group => "editing";
    protected static readonly Field One = new("element", Kind.Text, "Id in the project, uid or Revit element id");
    protected static readonly Field Many = new("elements", Kind.List, "Elements") { Item = [One] };

    /// <summary>What one command collects while it works.</summary>
    protected sealed class Edit(Work work, Args args, Transactor transact)
    {
        public Work Work => work;
        public Args Args => args;
        public Document Doc => work.Doc;
        public readonly Outcome Outcome = new(args.At) { Changes = [] };

        public void Do(string title, Action body) => transact.Do<object?>(title, args.At, () => { body(); return null; });
        /// <summary>Tries the change, takes it back and tells which elements Revit's errors were about.</summary>
        public HashSet<ElementId> Learn(Action body) => transact.Learn<object?>("Archi: probe", args.At, () => { body(); return null; }).Broken;
        /// <summary>The check gets the element as it stands then, or null when it is gone.</summary>
        public void Prove(ElementId element, string what, Action<Element?> check) => Outcome.Proofs[(element, what)] = check;
        public void Row(JsonObject row) => Outcome.Changes!.Add((JsonNode)row);
        /// <summary>Takes an element that the command made as Archi's own work, under a project id when it gets one.</summary>
        public void Adopt(Element e, string? id = null)
        {
            var kind = ElementKind.For(e);
            work.Saw(e, id ?? work.IdOf(e), kind, kind?.TryRead(work, e));
            Outcome.Own.Add(e.Id);
        }
    }

    protected abstract void Apply(Edit edit);

    public sealed override Outcome Run(Work work, Args args, Transactor transact)
    {
        var edit = new Edit(work, args, transact);
        Apply(edit);
        return edit.Outcome;
    }

    /// <summary>Finds an element by project id, Revit's permanent id or its number.</summary>
    protected static Element Any(Edit edit, Args from)
    {
        var reference = from.Text("element");
        var found = edit.Work.Find(reference, typeof(Element), at: from.Where("element")) ?? (long.TryParse(reference, out var number) ? edit.Doc.GetElement(new ElementId(number)) : null);
        // Settings that Revit keeps as bare elements: reading their parameters may bring the whole of Revit down.
        if (found is { Category: null } && found.GetType() == typeof(Element))
            throw new Refusal("not_supported", $"'{found.Name}' is an internal Revit setting, not a model element: Archi does not touch those", from.Where("element"));
        return found
            ?? throw new Refusal("not_found", $"Element '{reference}' is not in the model", from.Where("element"));
    }

    /// <summary>The same for an element about to be changed: the work of people is touched only with permission.</summary>
    protected static Element Editable(Edit edit, Args from)
    {
        var e = Any(edit, from);
        Guard(edit.Work, e, edit.Args, from.Where("element"));
        edit.Outcome.Own.Add(e.Id);
        return e;
    }

    protected static List<Element> Editables(Edit edit)
    {
        var all = new List<Element>();
        foreach (var a in edit.Args.List("elements"))
            if (Any(edit, a) is var e && !edit.Outcome.Own.Contains(e.Id)) all.Add(Editable(edit, a));
        return all;
    }

    /// <summary>Takes a new element as our own work. It has to cut its wall when the original does.</summary>
    protected static void Adopt(Edit edit, Element e, string? id, Element? original)
    {
        var kind = ElementKind.For(e);
        edit.Work.Saw(e, id, kind, kind?.TryRead(edit.Work, e), original is null || edit.Work.Look(original).Works);
        edit.Outcome.Own.Add(e.Id);
    }

    /// <summary>A shared part nested in a family: Revit leaves its copy on top of it and does not mirror it, without a word.</summary>
    protected static void NotNested(Work work, Element e, string at)
    {
        if (e is FamilyInstance { SuperComponent: { } whole })
            throw new Refusal("nested_part", $"'{work.Words(e)}' is part of family '{whole.Name}': Revit does not do this to a single part. Take the whole family: {work.NameOf(whole)}", at);
    }

    protected static Refusal Mismatch(string what, string at, JsonNode? asked, JsonNode? got) =>
        new("mismatch", $"{what}: what was built is not what was asked for. Everything is undone, the model is as before", at, new JsonObject { ["asked"] = asked?.DeepClone(), ["got"] = got?.DeepClone() });
}
