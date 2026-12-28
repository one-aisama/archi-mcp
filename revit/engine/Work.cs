using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Events;

namespace Archi.Revit.Engine;

/// <summary>An element as the batch last saw it.</summary>
sealed record Known(ElementId Element, ElementKind? Kind)
{
    /// <summary>Its number in the project, when it has one.</summary>
    public string? Id { get; set; }
    /// <summary>Made by Archi, not by a person.</summary>
    public bool Ours { get; init; }
    /// <summary>Its values when it was last read; null when they cannot be told, for example of a slanted wall.</summary>
    public JsonObject? State { get; set; }
    /// <summary>What a person changed in it after Archi.</summary>
    public Sheet? ByHand { get; init; }
    /// <summary>The batch has changed it, so its mark is written again at the end.</summary>
    public bool Renew { get; set; }
    /// <summary>It did its work then, see <see cref="ElementKind.Works"/>.</summary>
    public bool Works { get; init; } = true;
    /// <summary>A person would miss it: it is seen in the model or on a drawing, or it is Archi's work.</summary>
    public bool Matters { get; init; } = true;
    /// <summary>How it is called, for when it is gone.</summary>
    public required string Words { get; init; }
}

/// <summary>What the commands of one batch share: the document and what the batch has done so far.</summary>
sealed class Work(Document doc, Stage? stage = null)
{
    readonly Dictionary<string, ElementId> named = [];
    readonly Dictionary<ElementId, Known> seen = [];
    bool loaded;

    public Document Doc => doc;
    /// <summary>The phase of everything new.</summary>
    public Stage Stage => stage ??= new Stage(doc);
    /// <summary>What Revit's own command has made for the current one, see <see cref="ElementKind.Begin"/>.</summary>
    public Element? Begun;
    /// <summary>What Revit has changed during the current command.</summary>
    public Watch Watch = null!;
    /// <summary>The transactions of the batch, for what Revit does only in an edit mode, see <see cref="Transactor.Aside"/>.</summary>
    public Transactor Transact = null!;
    Things? things;
    /// <summary>Made anew for every run of a command: sketches may come and go.</summary>
    public Things Things { get => things ??= new(this); set => things = value; }
    public readonly Sorts Sorts = new(doc);
    /// <summary>What the deletion of an element showed on trial. Good while one command is repeated: the model stands the same then.</summary>
    public readonly Dictionary<ElementId, (HashSet<ElementId> All, ICollection<ElementId> Gone, List<ElementId> Touched, List<ElementId> Quiet)> Foretold = [];
    /// <summary>Bars and concrete as they lie now, read once for all the rows that are proved one after another.</summary>
    public readonly Dictionary<ElementId, Cage.Row> Rows = [];
    public readonly Dictionary<ElementId, Concrete> Concretes = [];
    /// <summary>The model has changed.</summary>
    public void Stale() { Rows.Clear(); Concretes.Clear(); }
    /// <summary>What edits of any elements achieved. All of it is checked once more at the end of the batch.</summary>
    public readonly Dictionary<(ElementId Element, string What), Action<Element?>> Proofs = [];

    readonly List<string> said = [];
    /// <summary>All that the batch has made or changed so far.</summary>
    public readonly HashSet<ElementId> Changed = [];
    /// <summary>Walls that the batch was asked to bring under something, though they may have stood there already.</summary>
    public readonly HashSet<ElementId> Fitted = [];
    /// <summary>Something about the current command that is worth telling besides the values of the element.</summary>
    public void Say(string text) { if (!said.Contains(text)) said.Add(text); }
    /// <summary>What was said since the last time.</summary>
    public string[] Told() { string[] all = [.. said]; said.Clear(); return all; }

    /// <summary>From now on the name means this element: its project id, a file it came from, the permanent id of what it replaces.</summary>
    public void Remember(string name, Element e) => named[name] = e.Id;

    /// <summary>Once for the whole batch: the search for marks goes through the whole model.</summary>
    void Load()
    {
        if (loaded) return;
        loaded = true;
        foreach (var e in Mark.All(doc)) if (Mark.IdOf(e) is { } own) named.TryAdd(own, e.Id);
    }

    public Element? ById(string id)
    {
        Load();
        return named.TryGetValue(id, out var found) ? doc.GetElement(found) : null;
    }

    /// <summary>A permanent id of Revit is a GUID and eight digits more.</summary>
    public static bool IsUid(string text) => text.Length == 45 && Guid.TryParse(text.AsSpan(0, 36), out _);

    /// <summary>An element that the values of another one call by its permanent id.</summary>
    public Element? ByUid(string text) => IsUid(text) ? ById(text) ?? doc.GetElement(text) : null;

    /// <summary>An element by its number in Revit, which people see in warnings and in Select by ID. Whoever takes it, tries it last: a name may be a number too.</summary>
    public Element? ByNumber(string text) => long.TryParse(text, out var number) ? doc.GetElement(new ElementId(number)) : null;

    /// <summary>Finds an element by its project id, Revit's permanent id or its name.</summary>
    public Element? Find(string reference, Type type, Func<Element, bool>? fits = null, string? at = null)
    {
        bool Suits(Element? e) => type.IsInstanceOfType(e) && fits?.Invoke(e!) != false;
        if (ById(reference) is { } known && Suits(known)) return known;
        if (IsUid(reference)) return doc.GetElement(reference) is var unique && Suits(unique) ? unique : null;
        // What has no class of its own, such as a scope box, is told by its sort.
        if (type == typeof(Element) && fits is null) return null;
        if (type == typeof(Family) && IsFamilyFile(reference)) reference = Path.GetFileNameWithoutExtension(reference);
        var same = (type == typeof(Element) ? new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(fits!) : OfType(type)).Where(e => IsCalled(e, reference) && Suits(e)).ToList();
        // Letter for letter is better than alike.
        if (same.Count > 1 && same.Where(e => Called(e).Contains(reference)).ToList() is [var exact]) return exact;
        // In a new file every level has a plan of the floor and one of the ceiling under the same name: the name alone means the floor.
        if (same.Count > 1 && same.Where(e => e is View { ViewType: ViewType.FloorPlan or ViewType.EngineeringPlan }).ToList() is [var floor] && same.All(e => e == floor || e is View { ViewType: ViewType.CeilingPlan }))
        {
            Say($"'{reference}' here is the floor plan. There is also a ceiling plan with the same name, it is called this way: '{Apart(same.First(e => e != floor))}'");
            return floor;
        }
        return same.Count <= 1 ? same.FirstOrDefault()
            // Types of different sorts may go under one name: a wall and a slab 'Concrete 200'.
            : throw new Refusal("ambiguous", $"There are several under the name '{reference}': {string.Join("; ", same.Take(5).Select(e => $"{Apart(e)} ({e.UniqueId})"))}. Specify more precisely", at);
    }

    /// <summary>What tells those of one name apart: types by their family, views by their sort, for every level of a new file has a plan of the floor and one of the ceiling.</summary>
    static string Apart(Element e) => e switch
    {
        ElementType t and not FamilySymbol => $"{t.FamilyName}: {t.Name}",
        View v and not ViewSheet when v.Document.GetElement(v.GetTypeId()) is ElementType sort => $"{sort.FamilyName}: {v.Name}",
        _ => FullName(e),
    };

    /// <summary>Revit cannot look for spaces by their own class, only for all spatial elements.</summary>
    IEnumerable<Element> OfType(Type type) => type == typeof(Autodesk.Revit.DB.Mechanical.Space)
        ? new FilteredElementCollector(doc).OfClass(typeof(SpatialElement)).Where(type.IsInstanceOfType)
        : type == typeof(Autodesk.Revit.DB.Mechanical.MEPBuildingConstruction)
        ? new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_EAConstructions).Where(type.IsInstanceOfType)
        : new FilteredElementCollector(doc).OfClass(type);

    /// <summary>All that an element may be called by: a type with its family too, a sheet by its number too, alone or before the name, as Revit lists it.</summary>
    static string[] Called(Element e) => e switch
    {
        ViewSheet s => [s.SheetNumber, s.Name, FullName(s), $"{s.SheetNumber} {s.Name}"],
        Autodesk.Revit.DB.Structure.RebarBendingDetailType t => [BendingDetailTypeKind.Own(t), e.Name, FullName(e)],
        ElementType => [e.Name, FullName(e)],
        Autodesk.Revit.DB.Mechanical.Space s => [s.Number, s.Name],
        ViewPlan => [FullName(e), Apart(e)],
        // Revit cuts the element name of a schedule at a colon.
        _ => [FullName(e)],
    };
    public static bool IsCalled(Element e, string name) => Called(e).Any(n => Same(n, name));

    /// <summary>The only element of that name among those that go by names: types, levels, views, materials.</summary>
    public Element? ByName(string name, string at)
    {
        var same = ElementKind.All.Where(k => k.GoesByName is not null).Select(k => Find(name, k.GoesByName!, k.Is, at)).OfType<Element>().DistinctBy(e => e.Id).ToList();
        return same.Count <= 1 ? same.FirstOrDefault()
            : throw new Refusal("ambiguous", $"Different things are named '{name}': {string.Join("; ", same.Select(e => $"{(e.Category?.Name ?? KindOf(e)?.Name)} ({e.UniqueId})").Take(8))}. Name the uid", at);
    }

    /// <summary>A family may be asked for by its file; in the model it goes under the name of the file.</summary>
    public static bool IsFamilyFile(string asked) => asked.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase);

    public T Get<T>(Args args, string field) where T : Element
    {
        var (name, spec) = (args.Text(field), args.Spec(field));
        if (Find(name, typeof(T), spec.Fits, args.Where(field)) is T found) return found;
        var type = typeof(ElementType).IsAssignableFrom(typeof(T));
        var names = Names(typeof(T), spec.Fits).Distinct().Order().ToList();
        // What does fit is told at once, or that nothing in the file does.
        var fit = Like(names, name) is { Length: > 0 } like ? like : !type ? "" : names.Count > 0 ? $". Available: {string.Join("; ", names.Take(8))}{(names.Count > 8 ? " and more: " + (names.Count - 8) : "")}"
            : typeof(T) == typeof(FamilySymbol) ? ". There is no suitable one in the file: family.load loads a family" : ". There is no suitable one in the file";
        throw ((spec.Fits is null ? null : Find(name, typeof(T), at: args.Where(field))) ?? ById(name) ?? ByUid(name) ?? (type ? OfType(typeof(ElementType)).FirstOrDefault(e => IsCalled(e, name)) : null)) is { } other
            ? new Refusal("bad_args", $"'{name}' ({other.Category?.Name ?? other.GetType().Name}) does not fit here. Needed: {spec.Title}{fit}", args.Where(field))
            : new Refusal("not_found", $"There is no '{name}' in the model{fit}", args.Where(field));
    }

    IEnumerable<string> Names(Type type, Func<Element, bool>? fits) => type == typeof(Element) ? [] : OfType(type).Where(e => fits?.Invoke(e) != false).Select(FullName);

    /// <summary>For a refusal: names with the same beginnings of words, those with more of them first, so that the next try hits.</summary>
    public static string Like(IEnumerable<string> names, string asked)
    {
        var starts = asked.Split(" ,-_.:()".ToCharArray(), StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).Select(w => w[..Math.Min(4, w.Length)]).ToList();
        var near = names.Distinct().Select(n => (Name: n, Hits: starts.Count(s => n.Contains(s, StringComparison.CurrentCultureIgnoreCase)))).Where(n => n.Hits > 0).OrderByDescending(n => n.Hits).Take(8).ToList();
        return near.Count == 0 ? "" : $". Similar: {string.Join("; ", near.Select(n => n.Name))}";
    }

    /// <summary>The element as it stood before this batch touched it, or as the batch left it.</summary>
    public Known Look(Element e)
    {
        if (seen.TryGetValue(e.Id, out var known)) return known;
        var (kind, ours) = (KindOf(e), Mark.KindOf(e) is not null);
        var state = kind?.TryRead(this, e);
        // What Revit computes from other elements may change without anybody touching this one.
        var edits = ours && kind is not null ? Since(kind, e, state ?? []) : null;
        return seen[e.Id] = new Known(e.Id, kind) { Id = Mark.IdOf(e), Ours = ours, State = state, ByHand = edits is { Ok: false } ? edits : null, Works = kind?.Works(this, e) != false, Matters = ours || Things.Has(e), Words = Words(e) };
    }

    public void Expendable(Element part) => seen[part.Id] = Look(part) with { Matters = false };

    /// <summary>
    /// What differs from how Archi left it. A value in a form the field does not have tells nothing, and neither does
    /// a single value that could not be read then. For a list no value means that it was empty.
    /// </summary>
    Sheet Since(ElementKind kind, Element e, JsonObject state)
    {
        var left = kind.Recall(this, e, Mark.Left(e));
        bool Tells(Field f) => left[f.Name] is { } value ? f.Holds(value) : f.None || f.Kind is Kind.List or Kind.Texts;
        return Sheet.Compare(this, kind.Fields.Where(f => !f.Computed && Tells(f)).ToArray(), left, state, true);
    }

    /// <summary>The kind the element was made by, or the one it looks like.</summary>
    static ElementKind? KindOf(Element e) => ElementKind.Named(Mark.KindOf(e)) ?? ElementKind.For(e);

    /// <summary>Of a known kind, but not read before it was changed.</summary>
    public bool IsMissed(Element e) => !seen.ContainsKey(e.Id) && KindOf(e) is not null;
    public Known? Seen(ElementId id) => seen.GetValueOrDefault(id);
    /// <summary>All that has been read so far and is still there.</summary>
    public List<Element> Everything() => seen.Keys.Select(doc.GetElement).Where(e => e is not null).ToList();

    /// <summary>Keeps what is known now. The result brings it back when the command is taken back.</summary>
    public Action Keep()
    {
        Load();
        var (names, elements) = (named.ToList(), seen.Values.Select(k => k with { }).ToList());
        return () =>
        {
            named.Clear();
            seen.Clear();
            bearers.Clear();
            Stale();
            foreach (var n in names) named.Add(n.Key, n.Value);
            foreach (var k in elements) seen.Add(k.Element, k);
        };
    }

    /// <summary>Takes an element that the batch made or brought to the asked values: that is how its mark will describe it.</summary>
    public void Saw(Element e, string? id, ElementKind? kind, JsonObject? state, bool works = true)
    {
        if (id is not null) Remember(id, e);
        seen[e.Id] = new Known(e.Id, kind) { Id = id, Ours = true, State = state, Renew = true, Works = works, Words = id ?? Words(e) };
    }

    /// <summary>What Revit itself has made anew during this command: the element that is gone, and the one that stands in its place.</summary>
    public readonly Dictionary<ElementId, ElementId> Swapped = [];

    /// <summary>
    /// Such an element takes over all that was known about the old one. One that a person had changed is a person's from
    /// now on, unless that is settled: how Archi had left it is not kept with it.
    /// </summary>
    public void Swap(Known was, string uid, Element now, bool settled = false)
    {
        Swapped[was.Element] = now.Id;
        Remember(uid, now);
        if (was.Ours && (settled || was.ByHand is null)) Saw(now, was.Id, was.Kind, was.Kind?.TryRead(this, now), was.Works);
        else if (was.Id is { } id) Number(now, id);
    }

    /// <summary>Reads an element again after an edit that was asked for: what a person had changed in it is settled by that.</summary>
    public Known Reread(Element e)
    {
        var was = Look(e);
        var kind = was.Kind is { } same && same.Is(e) ? same : ElementKind.For(e);
        return seen[e.Id] = new Known(e.Id, kind) { Id = was.Id, Ours = was.Ours, State = kind?.TryRead(this, e), Renew = was.Renew || was.Ours, Works = kind?.Works(this, e) != false, Matters = was.Matters, Words = was.Words };
    }

    /// <summary>Takes the project id off an element that another one now stands for.</summary>
    public void Release(Element e)
    {
        var known = Look(e);
        (known.Id, known.Renew) = (null, true);
    }

    /// <summary>Gives a project id to an element that had none.</summary>
    public void Number(Element e, string id)
    {
        var known = Look(e);
        (known.Id, known.Renew) = (id, true);
        Remember(id, e);
    }

    /// <summary>Our curtain wall whose values are known: they tell about everything in its grid too.</summary>
    public bool TellsOfParts(Wall w) => seen.TryGetValue(w.Id, out var known) ? known is { Ours: true, State: not null } : Mark.KindOf(w) is not null && Mark.Left(w).Count > 0;

    public bool IsOurs(Element e) => seen.TryGetValue(e.Id, out var known) ? known.Ours : Mark.KindOf(e) is not null;
    public string? IdOf(Element e) => seen.TryGetValue(e.Id, out var known) ? known.Id : Mark.IdOf(e);

    /// <summary>Writes into the elements how the batch has left them, to tell later edits by a person from our own.</summary>
    public void Sign(Transactor transact)
    {
        var marks = seen.Values.Where(k => k.Renew).Select(k => (Known: k, Element: doc.GetElement(k.Element))).Where(x => x.Element is not null).Select(x =>
        {
            var (k, e) = x;
            // What a person has changed since stays told by the old mark.
            var state = !k.Ours ? null : k.ByHand is not null ? Mark.Left(e) : k.State is null ? null : k.Kind!.Stored(this, e, k.State);
            return (Element: e, k.Id, Kind: k.Ours ? k.Kind?.Name ?? Mark.Plain : "", Left: state ?? []);
        }).Where(m => !Mark.Says(m.Element, m.Id, m.Kind, m.Left)).ToList();
        if (marks.Count == 0) return;
        transact.Do<object?>("Archi: notes", "", () =>
        {
            foreach (var m in marks) Mark.Write(m.Element, m.Id, m.Kind, m.Left);
            return null;
        });
    }

    /// <summary>How an element is called in replies: its project id, its name where names are unique, or Revit's permanent id.</summary>
    public string NameOf(Element e) => IdOf(e) ?? e switch
    {
        Level or Material or FamilySymbol or Grid or Family or Phase or LinePatternElement or AppearanceAssetElement or Autodesk.Revit.DB.Mechanical.Zone
            or Autodesk.Revit.DB.Analysis.BuildingOperatingDaySchedule or Autodesk.Revit.DB.Analysis.BuildingOperatingYearSchedule or Autodesk.Revit.DB.Analysis.HVACLoadType
            or Autodesk.Revit.DB.Mechanical.MEPBuildingConstruction or Autodesk.Revit.DB.Electrical.ElectricalAnalyticalNode or Autodesk.Revit.DB.Electrical.AreaBasedLoadType => FullName(e),
        // Two families of one sort, conduits with fittings and without them, may have types of the same name.
        ElementType t => Alone(t, x => $"{x.GetType().Name}: {x.Name}") ? t.Name : FullName(t),
        // The number of a sheet is what everybody calls it by. Two volumes may have the same one.
        ViewSheet s => Alone(s, x => x.SheetNumber) ? s.SheetNumber : e.UniqueId,
        // Names of these repeat: Revit keeps them unique only within one sort of views, hatches or parameters.
        View v => Alone(v, x => x.Name) ? e.Name : e.UniqueId,
        FillPatternElement p => Alone(p, x => x.Name) ? e.Name : e.UniqueId,
        ParameterElement p => Alone(p, x => x.Name) ? e.Name : e.UniqueId,
        _ => e.UniqueId,
    };

    /// <summary>How many elements of a class go by a name. The whole class is counted at once: a big project has thousands of views and types, and each row of a reply names some.</summary>
    readonly Dictionary<Type, Dictionary<string, int>> bearers = [];

    bool Alone<T>(T e, Func<T, string> called) where T : Element
    {
        if (!bearers.TryGetValue(typeof(T), out var all))
            bearers[typeof(T)] = all = new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().GroupBy(x => Spaced(called(x)), StringComparer.CurrentCultureIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.CurrentCultureIgnoreCase);
        return all.GetValueOrDefault(Spaced(called(e))) <= 1;
    }

    /// <summary>What has changed may have got another name.</summary>
    public void Recount(IEnumerable<ElementId> changed)
    {
        if (bearers.Count == 0) return;
        foreach (var e in changed.Select(doc.GetElement))
            foreach (var type in bearers.Keys.Where(t => t.IsInstanceOfType(e)).ToList()) bearers.Remove(type);
    }

    /// <summary>The same in words, for messages. Of dimensions and marks, which are many and alike, it is told where they are.</summary>
    public string Words(Element e) => NameOf(e) is var name && name != e.UniqueId ? name
        : string.Join(": ", new[] { e.Category?.Name ?? e.GetType().Name, FullName(e) }.Where(s => s.Length > 0)) + (e is not Viewport && e.Document.GetElement(e.OwnerViewId) is View on ? $" in view '{FullName(on)}'" : "");

    /// <summary>Values the way they are given in commands: elements by their names instead of permanent ids.</summary>
    public JsonObject Show(Field[] fields, JsonObject values) => Each(fields, values, Named);
    public JsonNode? Show(Field f, JsonNode? value) => Each(f, value, Named);
    JsonNode Named(Field f, JsonNode value) => f.Kind is Kind.Any ? Inside(value) : f.Kind is Kind.Ref or Kind.Text && ByUid(value.ToString()) is { } e ? NameOf(e) : value.DeepClone();
    JsonNode Inside(JsonNode value) => value switch
    {
        JsonArray list => new JsonArray(list.Select(o => o is null ? null : Inside(o)).ToArray()),
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : Inside(p.Value)))),
        _ => value.GetValueKind() == System.Text.Json.JsonValueKind.String && ByUid(value.ToString()) is { } e ? NameOf(e) : value.DeepClone(),
    };

    /// <summary>The other way round: elements by their permanent ids, because a later command may give them other names.</summary>
    public JsonObject Fixed(Field[] fields, JsonObject values) => Each(fields, values, (f, value) => f.Kind == Kind.Ref && Find(value.ToString(), f.Target, f.Fits) is { } e ? e.UniqueId : value.DeepClone());

    static JsonObject Each(Field[] fields, JsonObject values, Func<Field, JsonNode, JsonNode> one) =>
        new(values.Select(v => KeyValuePair.Create(v.Key, fields.FirstOrDefault(f => f.Name == v.Key) is { } f ? Each(f, v.Value, one) : v.Value?.DeepClone())));

    static JsonNode? Each(Field f, JsonNode? value, Func<Field, JsonNode, JsonNode> one) => value switch
    {
        null => null,
        JsonArray list when f.Kind == Kind.List => new JsonArray(list.Select(o => (JsonNode)Each(f.Item, o!.AsObject(), one)).ToArray()),
        JsonObject o when f.Kind == Kind.Group => Each(f.Item, o, one),
        _ => one(f, value),
    };

    /// <summary>Names of types repeat, so they are called together with their family. A view on a sheet bears only the name of its type.</summary>
    public static string FullName(Element e) => e switch
    {
        ElementType t => Facts.TypeName(t),
        ViewSheet s => $"{s.SheetNumber} - {s.Name}",
        Viewport v => $"{e.Document.GetElement(v.ViewId)?.Name} on sheet {(e.Document.GetElement(v.SheetId) as ViewSheet)?.SheetNumber}",
        Autodesk.Revit.DB.Analysis.BuildingOperatingDaySchedule day => day.ScheduleName,
        Autodesk.Revit.DB.Analysis.BuildingOperatingYearSchedule year => year.ScheduleName,
        Autodesk.Revit.DB.Analysis.HVACLoadSpaceType space => space.SpaceTypeName,
        Autodesk.Revit.DB.Analysis.HVACLoadBuildingType building => building.BuildingTypeName,
        _ => e.Name,
    };

    /// <summary>Names as people compare them: the case of letters, kinds of spaces and their number mean nothing.</summary>
    public static bool Same(string a, string b) => string.Equals(Spaced(a), Spaced(b), StringComparison.CurrentCultureIgnoreCase);
    public static string Spaced(string name) => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Collects what Revit really changes while a command runs.</summary>
sealed class Watch : IDisposable
{
    readonly Document doc;
    readonly Transactor transact;
    readonly Autodesk.Revit.ApplicationServices.Application app;
    public readonly HashSet<ElementId> Added = [], Modified = [], Deleted = [];
    /// <summary>What was changed or deleted only to learn what a change does, and stands as before.</summary>
    public readonly HashSet<ElementId> Tried = [], TriedGone = [];

    public Watch(Document doc, Transactor transact)
    {
        (this.doc, this.transact, app) = (doc, transact, doc.Application);
        app.DocumentChanged += Note;
    }

    public void Dispose() => app.DocumentChanged -= Note;

    void Note(object? sender, DocumentChangedEventArgs e)
    {
        if (e.Operation != UndoOperation.TransactionCommitted || !e.GetDocument().Equals(doc)) return;
        if (transact.Trying)
        {
            Tried.UnionWith(e.GetModifiedElementIds());
            TriedGone.UnionWith(e.GetDeletedElementIds());
            return;
        }
        Added.UnionWith(e.GetAddedElementIds());
        Modified.UnionWith(e.GetModifiedElementIds());
        Deleted.UnionWith(e.GetDeletedElementIds());
    }

    /// <summary>
    /// What was there before the command and is gone now. Revit does not name all that came and went within the command, but
    /// numbers only grow: it is above the first new one.
    /// </summary>
    public IEnumerable<ElementId> Taken
    {
        get
        {
            long first = Added.Count == 0 ? long.MaxValue : Added.Min(i => i.Value);
            return Deleted.Where(i => i.Value < first);
        }
    }

    /// <summary>What was there and was changed.</summary>
    public IEnumerable<ElementId> Changed => Modified.Except(Added).Except(Deleted);
}

/// <summary>What a person sees in the model or on a drawing, as against types and inner parts of other elements.</summary>
sealed class Things(Work work)
{
    static readonly ElementMulticlassFilter Drawn = new([typeof(CurveElement), typeof(ReferencePlane)]);
    readonly Document doc = work.Doc;
    HashSet<ElementId>? inner, told;
    /// <summary>Lines, planes and dimensions that belong to sketches of floors, roofs and the like. Railings have some past their sketches.</summary>
    HashSet<ElementId> Inner => inner ??= [.. All<Sketch>().SelectMany(s => s.GetAllElements()), .. All<Railing>().SelectMany(r => r.GetDependentElements(Drawn))];
    IEnumerable<T> All<T>() => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>();

    /// <summary>What stands in the grids of our curtain walls. What a person does there is seen by the values of the wall.</summary>
    HashSet<ElementId> Told => told ??= All<Wall>().Where(w => w.WallType.Kind == WallKind.Curtain && work.TellsOfParts(w)).SelectMany(CurtainShape.PartsOf).ToHashSet();

    public bool InSketch(Element e) => Inner.Contains(e.Id);

    public bool Has(Element e) => e switch
    {
        ElementType or Sketch or SketchPlane or ElevationMarker or SunAndShadowSettings or FamilyInstance { SuperComponent: not null } => false,
        CurveElement or ReferencePlane or Dimension when Inner.Contains(e.Id) => false,
        // A model in place has sketches too, but Revit does not list them. Nobody draws lines of this category otherwise.
        CurveElement { Category.BuiltInCategory: BuiltInCategory.OST_SketchLines } => false,
        // A view that stands on no sheet keeps a hidden viewport of its own.
        Viewport v => v.SheetId != ElementId.InvalidElementId,
        View => true,
        // What a wall type makes by itself: pieces of a stacked wall, fixed profiles, the grid of a curtain wall.
        Wall { IsStackedWallMember: true } => false,
        WallSweep s when s.GetWallSweepInfo().IsFixed => false,
        // What a stair and a railing are put together of, and the arrow Revit puts on plans with every stair.
        StairsRun or StairsLanding or ContinuousRail or StairsPath => false,
        FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_StairsRailingBaluster or BuiltInCategory.OST_RailingSupport or BuiltInCategory.OST_RailingTermination } => false,
        CurtainGridLine or FamilyInstance or Wall when Told.Contains(e.Id) => false,
        // Bars of an area or of a path and the sheets of a fabric area are told by the values of the whole.
        Autodesk.Revit.DB.Structure.RebarInSystem => false,
        Autodesk.Revit.DB.Structure.FabricSheet f when f.FabricAreaOwnerId != ElementId.InvalidElementId => false,
        // Revit starts a system for every new length and unites them when the lengths are joined.
        MEPSystem => false,
        CurtainGridLine or Mullion => !e.Pinned,
        Panel p => !e.Pinned && p.FindHostPanel() == ElementId.InvalidElementId && !IsUsual(p),
        // Service elements, such as the line that shows a section on plans or the plane of a handrail, have no class of their own.
        // So do scope boxes and the like, but those have a kind here.
        _ => (e.GetType() != typeof(Element) && e.GetType() != typeof(DatumPlane) || ElementKind.For(e) is not null) && e.Category?.CategoryType is CategoryType.Model or CategoryType.Annotation,
    };

    /// <summary>A panel of the type that the type of its wall or roof puts into every cell.</summary>
    bool IsUsual(Panel panel)
    {
        var usual = panel.Host switch { Wall w => GridRules.Put(w.WallType, GridRules.Wall.Panel), RoofBase r => GridRules.Put(r.RoofType, GridRules.Roof.Panel), _ => null };
        return panel.GetTypeId() == (usual?.Id ?? doc.GetDefaultFamilyTypeId(new ElementId(BuiltInCategory.OST_CurtainWallPanels)));
    }
}

static class Units
{
    const double MmInFoot = 304.8;
    public static double Ft(this double mm) => mm / MmInFoot;
    public static double Mm(this double ft) => Wire.Tidy(ft * MmInFoot);
}
