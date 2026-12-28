using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Texts is a list of plain texts, Group is a set of fields of its own, Any is checked by whoever reads it.</summary>
enum Kind { Text, Number, Bool, Point, Contour, Choice, List, Ref, Texts, Group, Any }

/// <summary>One value of an element or of a request. The same description checks requests, compares the result and is shown to the agent.</summary>
sealed record Field(string Name, Kind Kind, string Title)
{
    public bool Optional { get; init; }
    public double Min { get; init; } = double.NegativeInfinity;
    public double Max { get; init; } = double.PositiveInfinity;
    /// <summary>Only whole numbers.</summary>
    public bool Whole { get; init; }
    public string[] Options { get; init; } = [];
    /// <summary>Fields of every item of a list, or of the group.</summary>
    public Field[] Item { get; init; } = [];
    /// <summary>Coordinates of a point, or of a corner of a contour: 2 for a place on the plan, 3 with the height.</summary>
    public int Dims { get; init; } = 2;
    /// <summary>What a reference points to.</summary>
    public Type Target { get; init; } = typeof(Element);
    /// <summary>Which elements of that class are meant, when the class alone does not tell.</summary>
    public Func<Element, bool>? Fits { get; init; }
    /// <summary>A text that Revit itself knows regardless of the case of letters.</summary>
    public bool AnyCase { get; init; }
    /// <summary>Its own way to recognise equal texts that are written differently.</summary>
    public Func<Work, string, JsonNode, bool>? Alike { get; init; }
    /// <summary>A text that may be a number as well, and is read back as one where the model keeps a number. In a contour and a list of texts so may each of them.</summary>
    public bool OrNumber { get; init; }
    /// <summary>Two opposite corners [x1, y1, x2, y2] of a rectangle: the second one is the greater.</summary>
    public bool Rectangle { get; init; }
    /// <summary>For a list whose items have no order of their own: each asked one has to be there, wherever it stands.</summary>
    public bool AnyOrder { get; init; }
    /// <summary>For a list: the field that tells its items apart. A change may then name only some of them, the others stay.</summary>
    public string? Key { get; init; }
    /// <summary>For such a list: it tells only what differs from the usual, so an item that appears or goes is an edit too.</summary>
    public bool Sparse { get; init; }
    /// <summary>For a list whose items tell only what differs from the usual: all that an item under this key usually has.</summary>
    public Func<Work, string, JsonObject>? Usual { get; init; }
    /// <summary>For a contour: other values go by its corners, so their order matters.</summary>
    public bool Ordered { get; init; }
    /// <summary>For a contour: its sides may be arcs, told by one more number of the corner they begin from, see <see cref="Figure"/>.</summary>
    public bool Arcs { get; init; }
    /// <summary>For a contour: a line and not an outline. It may have only two points, and its last one is not joined to the first.</summary>
    public bool Open { get; init; }
    /// <summary>For a point of an arc: the fields that tell the ends of it, with spaces between. Any point between them will do, the model tells the middle one.</summary>
    public string? OnArc { get; init; }
    /// <summary>The field these values belong to, or several of them with spaces between: once one is named, the present values here mean nothing.</summary>
    public string? Of { get; init; }
    /// <summary>Other fields, with spaces between, that tell the same in another way: when a request goes by them, that this one has followed is not one more change to tell.</summary>
    public string? Echoes { get; init; }
    /// <summary>A needed value may be left out when this other field is named: what it points to sets it. Whether it really does is seen only when the element is made.</summary>
    public string? Unless { get; init; }
    /// <summary>Follows from the other values: a change of those does not have to keep it.</summary>
    public bool Computed { get; init; }
    /// <summary>Null is a value here and means "none".</summary>
    public bool None { get; init; }
    /// <summary>A list that may be left out, but not given empty.</summary>
    public bool Filled { get; init; }
    /// <summary>What it means when a new element is asked for without it.</summary>
    public JsonNode? Otherwise { get; init; }

    /// <summary>
    /// Where the model has something these fields cannot tell, a kind answers with words instead of a value, for
    /// example that the crop of a view is not a rectangle. Words can only stay as they are.
    /// </summary>
    public bool IsWords(JsonNode? value) => value?.GetValueKind() == JsonValueKind.String && Kind is not (Kind.Text or Kind.Ref or Kind.Any) && !Options.Contains(value.GetValue<string>());

    /// <summary>With another value the element stands in another place, which a pin forbids.</summary>
    public bool Moves { get; init; }

    /// <summary>False for a value this field cannot have, for example one kept in another form by an earlier engine.</summary>
    public bool Holds(JsonNode? value) => value is null || IsWords(value) || Kind switch
    {
        Kind.Number => value.GetValueKind() == JsonValueKind.Number,
        Kind.Bool => value.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        Kind.Point => value is JsonArray p && p.Count == Dims && (!Rectangle || p[2]!.GetValue<double>() > p[0]!.GetValue<double>() && p[3]!.GetValue<double>() > p[1]!.GetValue<double>()),
        Kind.Contour or Kind.Texts => value is JsonArray,
        Kind.List => value is JsonArray list && list.All(i => i is JsonObject o && Item.All(f => f.Holds(o[f.Name]))),
        Kind.Group => value is JsonObject group && Item.All(f => f.Holds(group[f.Name])),
        Kind.Any => true,
        _ => value.GetValueKind() == JsonValueKind.String || OrNumber && value.GetValueKind() == JsonValueKind.Number,
    };

    /// <summary>Ten kilometres. A limit as far as that is only against slips of the pen, so nothing is said of it.</summary>
    const double Far = 1e7;
    public static Field Mm(string name, string title, double min = -Far, double max = Far) => new(name, Kind.Number, title + ", mm") { Min = min, Max = max };
    public static Field Numbers(string name, int count, string title) => new(name, Kind.Point, title) { Dims = count };
    /// <summary>A direction in the model. It may be asked by a vector of any length, so lengths are not compared.</summary>
    public static Field Way(string name, string title) => Numbers(name, 3, title + ": direction [x, y, z]") with { Alike = (_, asked, got) => Vector(JsonNode.Parse(asked)!).AngleTo(Vector(got)) < 0.001 };
    static XYZ Vector(JsonNode way) => new(way[0]!.GetValue<double>(), way[1]!.GetValue<double>(), way[2]!.GetValue<double>());
    public static Field Ref<T>(string name, string title, Func<Element, bool>? fits = null) where T : Element => new(name, Kind.Ref, title + (typeof(T) == typeof(FamilySymbol) ? ": id, name or 'Family: type'" : ": id or name")) { Target = typeof(T), Fits = fits };
    /// <summary>Two opposite corners in the model.</summary>
    public static Field Box(string name, string title) => new(name, Kind.Group, title) { Item = [Numbers("min", 3, "Minimum [x, y, z], mm"), Numbers("max", 3, "Maximum [x, y, z], mm")] };

    public JsonObject Schema()
    {
        var o = Kind switch
        {
            Kind.Number => new JsonObject { ["type"] = Whole ? "integer" : "number" },
            Kind.Bool => new JsonObject { ["type"] = "boolean" },
            Kind.Point => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = Dims, ["maxItems"] = Dims },
            Kind.Contour => new JsonObject { ["type"] = "array", ["minItems"] = Open ? 2 : 3, ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = OrNumber ? new JsonArray("number", "string") : "number" }, ["minItems"] = Dims, ["maxItems"] = Arcs ? Dims + 1 : Dims } },
            Kind.Choice => new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Options.Select(x => (JsonNode)x).ToArray()) },
            Kind.List => new JsonObject { ["type"] = "array", ["items"] = SchemaOf(Item) },
            Kind.Texts => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = OrNumber ? new JsonArray("number", "string") : "string" } },
            Kind.Group => SchemaOf(Item),
            Kind.Any => [],
            _ => new JsonObject { ["type"] = OrNumber ? new JsonArray("string", "number") : "string" },
        };
        o["description"] = Optional || Unless is null ? Title : $"{Title}. Required if {Unless} is not named";
        // A field that takes anything has no type to add to.
        if (None && o["type"] is { } type) o["type"] = new JsonArray([.. type is JsonArray several ? several.Select(t => t!.DeepClone()) : [type.DeepClone()], "null"]);
        if (None) o["enum"]?.AsArray().Add(null);
        if (Otherwise is not null) o["default"] = Otherwise.DeepClone();
        if (Kind == Kind.List && (Filled || !Optional)) o["minItems"] = 1;
        if (Kind == Kind.Number && Min > -Far) o["minimum"] = Min;
        if (Kind == Kind.Number && Max < Far) o["maximum"] = Max;
        return o;
    }

    public static JsonObject SchemaOf(Field[] fields) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Name, (JsonNode?)f.Schema()))),
        ["required"] = new JsonArray(fields.Where(f => !f.Optional && f.Unless is null).Select(f => (JsonNode)f.Name).ToArray()),
        ["additionalProperties"] = false,
    };
}

/// <summary>Values that already passed the check against their fields.</summary>
sealed class Args
{
    readonly Field[] fields;
    /// <summary>Values the changed element already has. Null when nothing is known about it, for example when it is being made.</summary>
    HashSet<string>? same;
    /// <summary>For keyed lists merged with what the element has: where each item stands in the request, -1 when it is not there.</summary>
    Dictionary<string, List<int>> asked = [];
    /// <summary>The fields a request names itself, when the others were filled in from the model.</summary>
    HashSet<string>? named;
    /// <summary>The person has allowed to change what they made or changed themselves. It is no value of the element, so a kind asks about it here.</summary>
    public bool OverHand { get; private init; }
    public JsonObject Json { get; }
    public string At { get; }

    Args(Field[] fields, JsonObject json, string at) { this.fields = fields; Json = json; At = at; }

    /// <summary>Values read from the model: they need no check.</summary>
    public static Args Of(Field[] fields, JsonObject read, string at) => new(fields, read, at) { named = [] };
    /// <summary>The same place and fields with other values.</summary>
    public Args With(JsonObject json) => new(fields, json, At) { same = same, asked = asked, named = named, OverHand = OverHand };
    /// <summary>The same values for an element that does not exist yet.</summary>
    public Args Fresh() => new(fields, Json, At) { asked = asked, named = named, OverHand = OverHand };
    public bool ForNew => same is null;

    public static Args Check(JsonNode? node, Field[] fields, string at)
    {
        if (node is not JsonObject o) throw new Refusal("bad_args", "A set of fields was expected", at);
        bool Lacks(Field f) => !o.ContainsKey(f.Name) && !f.Optional && !(f.Unless is { } other && o[other] is not null);
        // Everything of a sort at once: whoever asks should not learn of it field by field.
        if (o.Select(p => p.Key).Where(name => fields.All(f => f.Name != name)).ToList() is { Count: > 0 } odd)
            throw new Refusal("bad_args", $"{(odd.Count > 1 ? "Extra fields" : "Extra field")} '{string.Join("', '", odd)}'. Available: {string.Join(", ", fields.Select(f => f.Name))}", In(at, odd[0]));
        foreach (var f in fields)
            if (o.TryGetPropertyValue(f.Name, out var value)) CheckField(value, f, In(at, f.Name));
            else if (Lacks(f))
            {
                var lacking = fields.Where(Lacks).ToList();
                throw new Refusal("bad_args", $"Not specified: {(lacking.Count > 1 ? string.Join("; ", lacking.Select(x => $"{x.Name} — {x.Title}")) : f.Title)}", In(at, f.Name));
            }
            // Written out and read again, as if it were a part of the request: a number that came from code is readable as its own type only.
            else if (f.Otherwise is { } usual) o[f.Name] = JsonNode.Parse(usual.ToJsonString());
        return new Args(fields, o, at);
    }

    static void CheckField(JsonNode? value, Field f, string at)
    {
        if (value is null)
        {
            if (f.None) return;
            throw new Refusal("bad_args", f.Optional ? $"{f.Title}: null is not a value here, just remove the field" : $"Not specified: {f.Title}", at);
        }
        var kind = value.GetValueKind();
        bool ok = f.Kind switch
        {
            Kind.Number => IsNumber(value) && (!f.Whole || value.GetValue<double>() % 1 == 0),
            Kind.Bool => kind is JsonValueKind.True or JsonValueKind.False,
            Kind.Point => value is JsonArray p && p.Count == f.Dims && p.All(IsNumber),
            Kind.Contour => value is JsonArray c && c.Count >= (f.Open ? 2 : 3) && c.All(q => q is JsonArray v && (v.Count == f.Dims || v.Count == f.Dims + 1 && f.Arcs) && v.All(n => IsNumber(n) || f.OrNumber && IsText(n))),
            Kind.Choice => kind == JsonValueKind.String && f.Options.Contains(value.GetValue<string>()),
            Kind.List => value is JsonArray list && (list.Count > 0 || f.Optional && !f.Filled),
            Kind.Texts => value is JsonArray texts && texts.All(t => IsText(t) || f.OrNumber && IsNumber(t)),
            Kind.Group => value is JsonObject,
            Kind.Any => true,
            _ => IsText(value) && value.GetValue<string>().Trim().Length > 0 || f.OrNumber && IsNumber(value),
        };
        if (!ok && f.IsWords(value) && value.GetValue<string>().Contains(' '))
            throw new Refusal("bad_args", $"{f.Title}: the words '{value}' tell what is in the model now, they are not a value. Remove the field and everything stays as it is", at);
        if (!ok) throw new Refusal("bad_args", f.Kind == Kind.Choice ? $"{f.Title}: only {string.Join(", ", f.Options)} allowed" : $"{f.Title}: the value {value.Text()} does not fit", at);
        if (f.Kind == Kind.Number && (value.GetValue<double>() < f.Min || value.GetValue<double>() > f.Max))
            throw new Refusal("bad_args", $"{f.Title}: {value.Text()} is outside the limits from {f.Min} to {f.Max}", at);
        if (f.Kind == Kind.Group) Check(value, f.Item, at);
        if (f.Kind != Kind.List) return;
        var keys = new HashSet<string>();
        for (int i = 0; i < value.AsArray().Count; i++)
        {
            Check(value[i], f.Item, $"{at}[{i}]");
            if (f.Key is { } key && !keys.Add(KeyOf(value[i]!, key))) throw new Refusal("bad_args", $"{f.Title}: '{KeyOf(value[i]!, key)}' is named twice", $"{at}[{i}].{key}");
        }
    }

    /// <summary>What tells an item of a keyed list apart from the others.</summary>
    public static string KeyOf(JsonNode item, string key) => item[key]!.ToString().Trim();
    /// <summary>The item is about the same thing as this one of the model, maybe under another name of it.</summary>
    public static bool Alike(Work work, Field list, JsonNode item, JsonNode of)
    {
        var (called, there, key) = (KeyOf(item, list.Key!), KeyOf(of, list.Key!), list.Item.First(f => f.Name == list.Key));
        return called == there || key.Alike?.Invoke(work, called, of[list.Key!]!) == true || key.Kind == Kind.Ref && work.Find(called, key.Target, key.Fits)?.UniqueId == there;
    }

    static string In(string at, string name) => at.Length == 0 ? name : $"{at}.{name}";
    static bool IsText(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String;
    static bool IsNumber(JsonNode? n) => n?.GetValueKind() == JsonValueKind.Number && double.IsFinite(n.GetValue<double>());

    /// <summary>These values where given, the others from the element as it stands. The result knows which of them are new to it.</summary>
    public Args Over(Work work, JsonObject current, Field[] all)
    {
        var merged = new JsonObject();
        var places = new Dictionary<string, List<int>>();
        foreach (var f in all)
        {
            var stays = !f.Computed && f.Of?.Split(' ').Any(Json.ContainsKey) != true && current.ContainsKey(f.Name);
            var (given, now) = (Json[f.Name], stays ? current[f.Name] : null);
            if (f.Key is { } key && given is JsonArray items && now is JsonArray others)
            {
                var list = others.Select(o => o!.DeepClone()).ToList();
                var from = places[f.Name] = Enumerable.Repeat(-1, list.Count).ToList();
                for (int j = 0; j < items.Count; j++)
                    if (list.FindIndex(o => Alike(work, f, items[j]!, o)) is var i and >= 0) (list[i], from[i]) = (items[j]!.DeepClone(), j);
                    else { list.Add(items[j]!.DeepClone()); from.Add(j); }
                merged[f.Name] = new JsonArray(list.ToArray());
            }
            else if (f.Kind == Kind.Group && given is JsonObject part) merged[f.Name] = Whole(f, part, now as JsonObject, Where(f.Name));
            else if (Json.ContainsKey(f.Name)) merged[f.Name] = given?.DeepClone();
            else if (stays)
            {
                merged[f.Name] = now?.DeepClone();
                if (f.Key is not null && now is JsonArray whole) places[f.Name] = Enumerable.Repeat(-1, whole.Count).ToList();
            }
        }
        return new Args(all, merged, At) { same = all.Where(f => Sheet.Compare(work, [f], merged, current).Ok).Select(f => f.Name).ToHashSet(), asked = places, named = Json.Select(p => p.Key).ToHashSet(), OverHand = Flag("over_hand_changes") };
    }

    /// <summary>A group changes by parts as well: what is not named stays. What nobody has told then is asked for.</summary>
    static JsonObject Whole(Field group, JsonObject given, JsonObject? now, string at)
    {
        var whole = new JsonObject();
        foreach (var f in group.Item)
            if (given.TryGetPropertyValue(f.Name, out var value)) whole[f.Name] = value?.DeepClone();
            else if (now?.TryGetPropertyValue(f.Name, out value) == true && f.Of?.Split(' ').Any(given.ContainsKey) != true) whole[f.Name] = value?.DeepClone();
            else if (!f.Optional) throw new Refusal("bad_args", $"Not specified: {f.Title}", In(at, f.Name));
        return whole;
    }

    /// <summary>
    /// True when the value is asked for and the element does not have it yet. Nothing else is written into an
    /// existing element: a person may have set there what the command knows nothing about.
    /// </summary>
    public bool New(string name) => same is null ? Has(name) : Json.ContainsKey(name) && !same.Contains(name);
    public bool AnyNew(params string[] names) => names.Any(New);

    /// <summary>True when the request itself asks for this value, and it was not just carried over from the model.</summary>
    public bool Named(string name) => named?.Contains(name) ?? Json.ContainsKey(name);
    /// <summary>A value that nobody asked for by name stays the way it came out: this is what is expected from now on.</summary>
    public void Yield(string name, JsonNode? value) => Json[name] = value;
    /// <summary>The same for items of a keyed list that were there before and went with something else. Returns their keys.</summary>
    public string[] Drop(string name, Func<Args, bool> gone)
    {
        if (!Has(name) || !asked.TryGetValue(name, out var from)) return [];
        var (items, keys) = (List(name), new List<string>());
        for (int i = items.Length - 1; i >= 0; i--)
            if (from[i] < 0 && gone(items[i]))
            {
                keys.Insert(0, KeyOf(items[i].Json, Spec(name).Key!));
                Json[name]!.AsArray().RemoveAt(i);
                from.RemoveAt(i);
            }
        return keys.ToArray();
    }

    public Field Spec(string name) => fields.First(f => f.Name == name);
    public string Where(string name) => In(At, name);

    /// <summary>Looks at what the field names. A refusal from deep inside, where the request is not known, points at this field.</summary>
    public T Seen<T>(string name, Func<T> look)
    {
        try { return look(); }
        catch (Refusal r) { throw r.Within(Where(name)); }
    }

    public bool Has(string name) => Json[name] is not null;
    public bool Names(string name) => Json.ContainsKey(name);
    /// <summary>A value the work cannot go on without. In a change it may be missing only because the model does not tell it.</summary>
    JsonNode Need(string name) => Json[name] is { } value && !Spec(name).IsWords(value) ? value
        : throw new Refusal("bad_args", $"This cannot be read from the model, name it in the command: {Spec(name).Title}{(Json[name] is { } words ? $" (now: {words})" : "")}", Where(name));
    public string Text(string name) => Need(name).GetValue<string>().Trim();
    public string? TextOr(string name) => Has(name) ? Text(name) : null;
    public string[] Texts(string name) => Has(name) ? Json[name]!.AsArray().Select(t => t!.GetValue<string>()).ToArray() : [];
    public double Number(string name) => Need(name).GetValue<double>();
    public int Whole(string name, int otherwise) => Has(name) ? (int)Number(name) : otherwise;
    public bool Flag(string name, bool otherwise = false) => Has(name) ? Json[name]!.GetValue<bool>() : otherwise;
    public (double X, double Y) Point(string name) => Numbers(name) is var p ? (p[0], p[1]) : default;
    public XYZ Point3(string name) => Numbers(name) is var p ? new(p[0].Ft(), p[1].Ft(), p[2].Ft()) : XYZ.Zero;
    public double[] Numbers(string name) => Need(name).AsArray().Select(n => n!.GetValue<double>()).ToArray();
    /// <summary>Corners in order, without repeating the first one at the end.</summary>
    public (double X, double Y)[] Contour(string name) => Rows(name).Select(p => (p[0], p[1])).ToArray();
    /// <summary>The same with all that is told of each: the third number of a corner may be there or not.</summary>
    public double[][] Rows(string name) => Need(name).AsArray().Select(p => p!.AsArray().Select(n => n!.GetValue<double>()).ToArray()).ToArray();
    public XYZ[] Corners(string name, double z = 0) => Contour(name).Select(p => Plan.At(p, z)).ToArray();
    public Args[] List(string name) => Has(name) ? Need(name).AsArray().Select((n, i) => new Args(Spec(name).Item, n!.AsObject(), ItemAt(name, i))).ToArray() : [];
    /// <summary>The items of a list that the request names itself, without those carried over from the model.</summary>
    public Args[] Given(string name) => ForNew || !asked.TryGetValue(name, out var from) ? List(name) : List(name).Where((_, i) => from[i] >= 0).ToArray();
    public Args? Group(string name) => Has(name) ? new Args(Spec(name).Item, Need(name).AsObject(), Where(name)) : null;

    string ItemAt(string name, int i) => !asked.TryGetValue(name, out var from) ? $"{Where(name)}[{i}]" : from[i] < 0 ? Where(name) : $"{Where(name)}[{from[i]}]";

    /// <summary>The box named by its two corners, in feet, or null when it is not named.</summary>
    public (XYZ Min, XYZ Max)? Box(string name)
    {
        if (Group(name) is not { } box) return null;
        XYZ min = box.Point3("min"), max = box.Point3("max");
        return min.X < max.X && min.Y < max.Y && min.Z < max.Z ? (min, max) : throw new Refusal("bad_args", "In a box, min must be less than max on all three axes", box.At);
    }
}
