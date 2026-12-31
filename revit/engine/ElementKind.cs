using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// One kind of element. It only knows how to read, make and change; checking the request, comparing,
/// undoing, repeating and guarding manual edits are common for all kinds and live in <see cref="Batch"/>.
/// </summary>
abstract class ElementKind
{
    public abstract string Name { get; }
    public abstract string Group { get; }
    public abstract string Title { get; }
    /// <summary>See <see cref="Command.Synonyms"/>.</summary>
    public virtual string Synonyms => "";
    /// <summary>The same without the advice that may follow: replies name many elements.</summary>
    public string Brief => Title.Split([": ", ". "], StringSplitOptions.None)[0];
    /// <summary>Everything that defines the element, except its project id.</summary>
    public abstract Field[] Fields { get; }
    /// <summary>True for an element of this kind, whoever made it.</summary>
    public abstract bool Is(Element element);

    /// <summary>Kinds that Revit keeps unique by name: an element with the same name counts as the same one.</summary>
    public virtual Type? UniqueByName => null;
    /// <summary>The class of elements that a request may call by a name, unique or not: then it is asked to be more exact.</summary>
    public virtual Type? GoesByName => UniqueByName;
    /// <summary>What is asked for can be told apart by its own values, so it needs no number in the project.</summary>
    public virtual bool KnownByItself => UniqueByName is not null;
    /// <summary>The field that tells such an element apart.</summary>
    public virtual string KnownBy => "name";
    /// <summary>The element that already goes under the asked name.</summary>
    public virtual Element? Twin(Work work, Args asked) => UniqueByName is { } type ? work.Find(asked.Text("name"), type, Is, asked.Where("name")) : null;

    /// <summary>
    /// The element as it really stands, under the names of <see cref="Fields"/>; from geometry wherever it is
    /// possible. Other elements are named by their permanent ids, so that renaming them changes nothing here.
    /// </summary>
    public abstract JsonObject Read(Work work, Element element);
    /// <summary>The same in the form requests come in, whatever types of numbers <see cref="Read"/> used.</summary>
    public JsonObject ReadBack(Work work, Element element) => JsonNode.Parse(Read(work, element).Text())!.AsObject();
    /// <summary>The same, or null when the element is of this kind but cannot be described by its fields.</summary>
    /// <param name="told">With all that <see cref="Tell"/> adds.</param>
    public JsonObject? TryRead(Work work, Element element, bool told = false)
    {
        try
        {
            var values = ReadBack(work, element);
            if (!told) return values;
            try { Tell(work, element, values); }
            catch (Exception e) { values["not_told"] = $"the rest could not be computed: {e.Message}"; }
            return values;
        }
        catch (Exception) { return null; }
    }
    /// <summary>
    /// Adds what follows from the values and is no field: how high it is over a stair, what a shaft has cut. This may take
    /// time, so it is worked out only for whoever asks about the element.
    /// </summary>
    public virtual void Tell(Work work, Element element, JsonObject values) { }

    /// <summary>
    /// The part that only Revit's own commands can do, see <see cref="Window"/> and <see cref="Tools"/>: before
    /// <see cref="Create"/>, then there is no element yet, or before <see cref="Change"/>. No transaction is open here,
    /// because they open their own. What is returned comes to Create as <see cref="Work.Begun"/>.
    /// </summary>
    public virtual Element? Begin(Work work, Element? element, Args asked, Transactor transact) => null;
    /// <summary>Such a part is needed, so the file has to be the one on the screen.</summary>
    public virtual bool OnScreen(Document doc) => false;
    public abstract Element Create(Work work, Args asked);
    /// <summary>Elements of this kind come by the hundred and do not stand on one another, so they are made in one go: see <see cref="CreateAll"/>.</summary>
    public virtual bool Packs => false;
    /// <summary>A change of one of them does not move another, so changes may be settled together too.</summary>
    public virtual bool Apart => false;
    /// <summary>The same as <see cref="Create"/> for each. A kind that needs the model worked through while it makes one does that here once for all.</summary>
    public virtual List<Element> CreateAll(Work work, List<Args> all) => all.Select(a => Create(work, a)).ToList();
    /// <summary>
    /// Before a repeated request is compared with what stands there: puts the asked values the way this element tells them
    /// where they mean the same, such as another point of the same arc or a point that was brought onto a wall.
    /// </summary>
    public virtual void Meant(Work work, Element element, Args asked) { }
    /// <summary>
    /// Before what was built is compared with what was asked: where Revit itself has to put a value a hair aside, the asked one
    /// becomes the real one. What is returned is said to whoever asked.
    /// </summary>
    public virtual IEnumerable<string> Settle(Element element, JsonObject asked, JsonObject real) => [];
    /// <summary>
    /// Writes into an element the values that are <see cref="Args.New"/> to it, and nothing else. False, before
    /// touching anything, when Revit can only make it anew.
    /// </summary>
    public abstract bool Change(Work work, Element element, Args full);
    /// <summary>Extra proof from another side, for example that the slab is as thick as its type.</summary>
    public virtual void Prove(Work work, Element element, Args asked, Sheet sheet) { }
    /// <summary>
    /// That an opening, a door or a window really cuts what it stands in. Its values do not tell that, and an edit
    /// of another element must not take it away. False also when it cannot be found out.
    /// </summary>
    public bool Works(Work work, Element element)
    {
        try { return Cuts(work, element); }
        catch (Exception) { return false; }
    }
    protected virtual bool Cuts(Work work, Element element) => true;
    /// <summary>It is as every new file has it: nobody has worked on it yet, so there is nobody to ask before it changes, and whoever changes it makes it.</summary>
    public virtual bool Untouched(Element element) => false;
    /// <summary>What Revit keeps apart though it was made as a part of this element: it is moved, copied and deleted together with it.</summary>
    public virtual IEnumerable<ElementId> Parts(Element element) => [];
    /// <summary>What Revit has to move, copy or delete for all of this element to go: with its parts, or that alone which holds it and does not let it go by itself.</summary>
    protected virtual IEnumerable<ElementId> Body(Element element) => [element.Id, .. Parts(element)];
    /// <summary>What a person sees apart, but what is only a part of this element: the frame of a sheet.</summary>
    public virtual bool Owns(Element element, Element part) => Parts(element).Contains(part.Id) || Remade(element).Contains(part.Id);
    /// <summary>What Revit makes and remakes by itself when the element changes: losing one of these is not losing a person's work.</summary>
    public virtual ICollection<ElementId> Remade(Element element) => [];

    /// <summary>For an element made anew: the parameters its values set, those to copy besides the usual ones, and what is lost in words.</summary>
    public virtual BuiltInParameter[] Covers => TypeOf;
    public virtual BuiltInParameter[] Carries => [];
    public virtual string? Loses(Element element) => null;
    /// <summary>False for what does its work on a view without being seen there, such as a part of a plan with a range of its own.</summary>
    public virtual bool ToBeSeen => true;
    /// <summary>False when the element made anew cannot take a carried parameter, for example a number that is taken where it stands now.</summary>
    public virtual bool Accepts(Element made, Parameter parameter, object value) => true;
    /// <summary>Read-only parameters that an element made anew may get otherwise, so that this has to be told.</summary>
    public virtual BuiltInParameter[] Watches => [];
    /// <summary>False for a parameter that the element only shows, while it belongs to another one.</summary>
    public virtual bool Owned(Element element, Parameter parameter) => true;
    /// <summary>What a person has set that is not a parameter: gives it to the element made instead.</summary>
    public virtual Action<Element>? Keeps(Element element) => null;
    /// <summary>Once more after the carried parameters are written: they may have moved what was placed exactly.</summary>
    public virtual void Reseat(Work work, Element element, Args asked) { }
    /// <summary>After a command for something else, when Revit has changed this element along with it: puts right what Revit spoils and nobody asked for.</summary>
    public virtual void Mend(Work work, Element element, JsonObject before, Transactor transact, string at) { }
    /// <summary>The read values as a mark keeps them.</summary>
    public virtual JsonObject Stored(Work work, Element element, JsonObject values) => values;
    /// <summary>The read values as the element is made again by, after something it stands on was made anew: what follows from that is left out.</summary>
    public virtual JsonObject Again(JsonObject values) => values;
    /// <summary>Values kept or asked earlier, as they can be compared today: what no longer tells anything is left out.</summary>
    public virtual JsonObject Recall(Work work, Element element, JsonObject values) => values;
    protected static readonly BuiltInParameter[] TypeOf = [BuiltInParameter.ELEM_TYPE_PARAM, BuiltInParameter.ELEM_FAMILY_PARAM, BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM, BuiltInParameter.SYMBOL_ID_PARAM];

    protected static void Rename(Element e, Args a)
    {
        if (e.Name != a.Text("name")) e.Name = Proper(a);
    }
    /// <summary>The asked name, refused in words when Revit would not take it.</summary>
    protected static string Proper(Args a) => a.Text("name") is var name && NamingUtils.IsValidName(name) ? name : throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));

    static ElementKind[]? all;
    /// <summary>All classes of the engine but those that need a library this Revit does not have, as the steel ones do where its steel add-in is not installed.</summary>
    public static IEnumerable<Type> Classes
    {
        get
        {
            try { return typeof(ElementKind).Assembly.GetTypes(); }
            catch (System.Reflection.ReflectionTypeLoadException x) { return x.Types.OfType<Type>(); }
        }
    }
    public static ElementKind[] All => all ??= Classes.Where(t => t.IsSubclassOf(typeof(ElementKind)) && !t.IsAbstract)
        .Select(t => (ElementKind)Activator.CreateInstance(t)!).OrderBy(k => k.Name, StringComparer.Ordinal).ToArray();

    public static ElementKind? Named(string? name) => All.FirstOrDefault(k => k.Name == name);
    public static ElementKind Of(string name) => Named(name)!;
    /// <summary>The kind an element looks like, whoever made it.</summary>
    public static ElementKind? For(Element e) => All.FirstOrDefault(k => k.Is(e));
    /// <summary>An element with all that goes only together with it.</summary>
    public static HashSet<ElementId> Whole(Element e) => [.. For(e)?.Body(e) ?? [e.Id]];
}
