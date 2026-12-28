using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The rules of a filter of views as a request tells them: {param, op, value, unit}, {all: […]}, {any: […]}. They are kept
/// by Revit as they are written, so the same tree is read back.
/// </summary>
sealed class Rules
{
    static readonly (string Op, Type By)[] Texts =
    [
        ("eq", typeof(FilterStringEquals)), ("contains", typeof(FilterStringContains)), ("begins", typeof(FilterStringBeginsWith)), ("ends", typeof(FilterStringEndsWith)),
        ("gt", typeof(FilterStringGreater)), ("ge", typeof(FilterStringGreaterOrEqual)), ("lt", typeof(FilterStringLess)), ("le", typeof(FilterStringLessOrEqual)),
    ];
    static readonly (string Op, Type By)[] Numbers =
    [
        ("eq", typeof(FilterNumericEquals)), ("gt", typeof(FilterNumericGreater)), ("ge", typeof(FilterNumericGreaterOrEqual)), ("lt", typeof(FilterNumericLess)), ("le", typeof(FilterNumericLessOrEqual)),
    ];
    /// <summary>Revit has no rule for these and turns the opposite one over.</summary>
    static readonly (string Op, string Not)[] Opposites = [("eq", "ne"), ("contains", "not_contains"), ("begins", "not_begins"), ("ends", "not_ends")];
    static readonly string[] Ways = ["all", "any"];
    /// <summary>What Revit itself keeps, where nothing in the model tells how the parameter is measured.</summary>
    const string Internal = "internal";

    static readonly Field[] One =
    [
        new("param", Kind.Text, "Parameter") { Optional = true }, new("op", Kind.Choice, "Comparison") { Optional = true, Options = [.. Compare.Ops, "applies"] },
        new("value", Kind.Any, "Value") { Optional = true, None = true }, new("unit", Kind.Text, "Unit of the number") { Optional = true }, new("category", Kind.Text, "Only for this category") { Optional = true },
    ];

    public const string Title = "Rules, all at once; null: all elements of these categories. A rule is {param, op, value, unit}: a parameter as in Revit, or a built-in name; op: eq, ne, gt, ge, lt, le, contains, not_contains, begins, not_begins, ends, not_ends, "
        + "empty, not_empty, applies (whether the element has the shared parameter); value is a number with unit, yes/no, text, element name or null. Instead of a rule there may be a group: {any: […]} at least one, {all: […]} all; inside any a rule may name one category";

    readonly Work work;
    readonly ICollection<ElementId> categories;
    readonly Dictionary<string, List<(ElementId Id, string Name)>> open = [];

    public Rules(Work work, ICollection<ElementId> categories) { this.work = work; this.categories = categories; }

    // ---- parameters

    static string Label(Document doc, ElementId id)
    {
        if (id.Value > 0) return doc.GetElement(id)?.Name ?? "";
        try { return LabelUtils.GetLabelFor((BuiltInParameter)id.Value); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return ""; }
    }

    static BuiltInParameter? BuiltIn(string name) => name.Length > 0 && char.IsAsciiLetterUpper(name[0]) && Enum.TryParse<BuiltInParameter>(name, out var found) ? found : null;

    /// <summary>What Revit lets filter these categories by.</summary>
    List<(ElementId Id, string Name)> Open(ICollection<ElementId> of)
    {
        var key = string.Join(",", of.Select(i => i.Value).Order());
        return open.TryGetValue(key, out var known) ? known : open[key] = ParameterFilterUtilities.GetFilterableParametersInCommon(work.Doc, of).Select(id => (id, Label(work.Doc, id))).ToList();
    }

    ElementId Param(string name, ICollection<ElementId> of, string at)
    {
        var all = Open(of);
        var found = BuiltIn(name) is { } b ? all.Where(p => p.Id.Value == (long)b).ToList() : all.Where(p => Work.Same(p.Name, name)).ToList();
        return found.Count switch
        {
            1 => found[0].Id,
            0 => throw new Refusal("not_found", $"These categories cannot be filtered together by parameter '{name}'{Work.Like(all.Select(p => p.Name), name)}", at),
            _ => throw new Refusal("ambiguous", $"Several parameters have the name '{name}', give the built-in name: {string.Join(", ", found.Select(p => Called(p.Id, of, always: true)))}", at),
        };
    }

    /// <summary>The name shown in Revit, or the inner one where several are called alike.</summary>
    string Called(ElementId id, ICollection<ElementId> of, bool always = false)
    {
        var name = Label(work.Doc, id);
        return id.Value < 0 && (always || name.Length == 0 || Open(of).Count(p => Work.Same(p.Name, name)) > 1) ? ((BuiltInParameter)id.Value).ToString() : name;
    }

    IEnumerable<Element> Elements(ICollection<ElementId> of) => of.SelectMany(c => new FilteredElementCollector(work.Doc).OfCategoryId(c));

    Parameter? On(Element e, ElementId id) => id.Value < 0 ? e.get_Parameter((BuiltInParameter)id.Value) : work.Doc.GetElement(id) is SharedParameterElement s ? e.get_Parameter(s.GuidValue) : e.GetParameters(Label(work.Doc, id)).FirstOrDefault(p => p.Id == id);

    /// <summary>What the parameter keeps and measures. A built-in one tells the latter only on an element.</summary>
    (StorageType Keeps, ForgeTypeId? Data) Sort(ElementId id, ICollection<ElementId> of)
    {
        if (work.Doc.GetElement(id) is ParameterElement own)
        {
            var data = own.GetDefinition().GetDataType();
            return (data.TypeId.StartsWith("autodesk.spec.string", StringComparison.Ordinal) || data.TypeId.StartsWith("autodesk.spec:spec.string", StringComparison.Ordinal) ? StorageType.String
                : data == SpecTypeId.Boolean.YesNo || data == SpecTypeId.Int.Integer || data == SpecTypeId.Int.NumberOfPoles ? StorageType.Integer : UnitUtils.IsMeasurableSpec(data) || data == SpecTypeId.Number ? StorageType.Double : StorageType.ElementId, data);
        }
        var sample = Elements(of).Take(300).Select(e => On(e, id)).FirstOrDefault(p => p is not null);
        return (sample?.StorageType ?? work.Doc.GetTypeOfStorage(ParameterUtils.GetParameterTypeId((BuiltInParameter)id.Value)), sample?.Definition.GetDataType());
    }

    // ---- what is asked for

    public ElementFilter? Make(JsonNode? asked, string at)
    {
        if (asked is null) return null;
        return Tree(asked is JsonArray list ? new JsonObject { ["all"] = list.DeepClone() } : asked, at, "", asked is JsonArray);
    }

    ElementFilter Tree(JsonNode? node, string at, string within, bool bare = false)
    {
        if (node is not JsonObject o) throw new Refusal("bad_args", $"A rule or a group was expected. {Title}", at);
        foreach (var way in Ways)
        {
            if (!o.ContainsKey(way)) continue;
            if (o.Count > 1) throw new Refusal("bad_args", $"Nothing else is named in a {way} group", at);
            if (o[way] is not JsonArray { Count: > 0 } parts) throw new Refusal("bad_args", $"The {way} group has no rules", $"{at}.{way}");
            var made = parts.Select((p, i) => Tree(p, bare ? $"{at}[{i}]" : $"{at}.{way}[{i}]", way)).ToList();
            return made.Count == 1 ? made[0] : way == "all" ? new LogicalAndFilter(made) : new LogicalOrFilter(made);
        }
        var a = Args.Check(o, One, at);
        var rules = new List<FilterRule>();
        var of = categories;
        if (a.Has("category"))
        {
            of = Terms.Categories(work.Doc, a.Text("category"), a.Where("category"));
            if (of.Any(c => !categories.Contains(c))) throw new Refusal("bad_args", $"Category '{a.Text("category")}' is not among the filter categories", a.Where("category"));
            if (within != "any") throw new Refusal("not_supported", "Revit accepts a rule for one category only inside any", a.Where("category"));
            rules.Add(new FilterCategoryRule(of));
        }
        if (a.Has("param")) rules.Add(Rule(a, of));
        else if (rules.Count == 0 || a.Has("op")) throw new Refusal("bad_args", "No parameter given", a.Where("param"));
        return new ElementParameterFilter(rules);
    }

    FilterRule Rule(Args a, ICollection<ElementId> of)
    {
        if (!a.Has("op")) throw new Refusal("bad_args", $"No comparison given: {string.Join(", ", One[1].Options)}", a.Where("op"));
        var (op, value) = (a.Text("op"), a.Json["value"]);
        if (op is "empty" or "not_empty" or "applies" && a.Names("value")) throw new Refusal("bad_args", $"{op} takes no value", a.Where("value"));
        if (op == "applies") return new SharedParameterApplicableRule(a.Text("param"));
        var id = Param(a.Text("param"), of, a.Where("param"));
        if (op == "empty") return ParameterFilterRuleFactory.CreateHasNoValueParameterRule(id);
        if (op == "not_empty") return ParameterFilterRuleFactory.CreateHasValueParameterRule(id);
        if (!a.Names("value")) throw new Refusal("bad_args", "No value is given", a.Where("value"));
        var plain = Opposites.FirstOrDefault(o => o.Not == op).Op ?? op;
        var made = Straight(a, id, of, plain, value);
        return plain == op ? made : new FilterInverseRule(made);
    }

    FilterRule Straight(Args a, ElementId id, ICollection<ElementId> of, string op, JsonNode? value)
    {
        var ((keeps, data), from, at, kind) = (Sort(id, of), new ParameterValueProvider(id), a.Where("value"), value?.GetValueKind() ?? JsonValueKind.Null);
        T By<T>((string Op, Type By)[] all) => all.FirstOrDefault(x => x.Op == op).By is { } type ? (T)Activator.CreateInstance(type)!
            : throw new Refusal("bad_args", $"'{a.Text("param")}' is not text, it cannot be compared this way. Allowed: {string.Join(", ", all.Select(x => x.Op))}, ne", a.Where("op"));
        Refusal Wrong(string needs) => new("bad_args", $"'{a.Text("param")}': expected {needs}, got {value?.Text() ?? "null"}", at);
        switch (keeps)
        {
            case StorageType.String:
                return new FilterStringRule(from, By<FilterStringRuleEvaluator>(Texts), kind == JsonValueKind.String ? value!.GetValue<string>() : throw Wrong("a word in quotes"));
            case StorageType.Integer:
                return new FilterIntegerRule(from, By<FilterNumericRuleEvaluator>(Numbers), kind switch
                {
                    JsonValueKind.True => 1, JsonValueKind.False => 0, JsonValueKind.Number when value!.GetValue<double>() % 1 == 0 => (int)value.GetValue<double>(),
                    JsonValueKind.String => Whole(value!.GetValue<string>(), id, of, at), _ => throw Wrong("a whole number, true, false or the name of a value"),
                });
            case StorageType.Double:
                if (kind != JsonValueKind.Number) throw Wrong("a number");
                var number = value!.GetValue<double>();
                if (a.TextOr("unit") != Internal) number = data is not null ? Measure.Number(data, a.Text("param"), number, a.TextOr("unit"), a.Where("unit")).Internal : Measure.In(a.TextOr("unit"), number)
                    ?? throw new Refusal("bad_unit", $"The model has no element with '{a.Text("param")}' yet to show what it is measured in: give unit", a.Where("unit"));
                return new FilterDoubleRule(from, By<FilterNumericRuleEvaluator>(Numbers), number, Math.Max(1e-6, Math.Abs(number) * 1e-6));
            default:
                return new FilterElementIdRule(from, By<FilterNumericRuleEvaluator>(Numbers), kind switch { JsonValueKind.Null => ElementId.InvalidElementId, JsonValueKind.String => Refer(value!.GetValue<string>(), id, of, at), _ => throw Wrong("the name or id of an element, or null") });
        }
    }

    /// <summary>A number that Revit shows by a name, such as the function of a wall. The names are known only from elements.</summary>
    int Whole(string name, ElementId id, ICollection<ElementId> of, string at)
    {
        var shown = Elements(of).Select(e => On(e, id)).OfType<Parameter>().Where(p => p.HasValue).Select(p => (Name: p.AsValueString() ?? "", Number: p.AsInteger())).Distinct().ToList();
        return shown.Where(s => Work.Same(s.Name, name)).ToList() is [var one, ..] ? one.Number
            : throw new Refusal("not_found", $"No element has the value '{name}'{(shown.Count is > 0 and < 12 ? $". There are: {string.Join(", ", shown.Select(s => s.Name))}" : "")}. It can be given as a number", at);
    }

    ElementId Refer(string name, ElementId id, ICollection<ElementId> of, string at)
    {
        if ((work.ById(name) ?? work.ByUid(name)) is { } known) return known.Id;
        // What stands there in the model tells what is meant better than all that goes by the name.
        var there = Elements(of).Select(e => On(e, id)?.AsElementId()).OfType<ElementId>().Distinct().Select(work.Doc.GetElement).Where(e => e is not null && Work.IsCalled(e, name)).ToList();
        if (there.Count == 1) return there[0].Id;
        return work.ByName(name, at)?.Id ?? work.Sorts.Find(name)?.Id ?? throw new Refusal("not_found", $"'{name}' is not in the model", at);
    }

    // ---- what stands in the model

    sealed class Untold(string what) : Exception(what);

    public JsonNode? Read(ElementFilter? filter)
    {
        if (filter is null) return null;
        try { return Told(filter) is var tree && tree["all"] is JsonArray all ? all.DeepClone() : new JsonArray(tree.DeepClone()); }
        catch (Untold e) { return $"a rule that cannot be told here: {e.Message}"; }
    }

    JsonObject Told(ElementFilter f)
    {
        if (f.Inverted) throw new Untold("an inverted group");
        JsonObject Group(string way, IEnumerable<JsonObject> parts) => new() { [way] = new JsonArray(parts.Select(p => (JsonNode)p).ToArray()) };
        return Plain(f switch
        {
            LogicalAndFilter and => Group("all", and.GetFilters().Select(Told)), LogicalOrFilter or => Group("any", or.GetFilters().Select(Told)),
            ElementParameterFilter p => p.GetRules() is var rules && rules.FirstOrDefault() is FilterCategoryRule c ? Only(c, rules.Skip(1).ToList()) : Group("all", rules.Select(r => Told(r, categories))),
            _ => throw new Untold(f.GetType().Name),
        });
    }

    JsonObject Only(FilterCategoryRule category, List<FilterRule> rest)
    {
        if (category.GetCategories().ToList() is not [var one] || rest.Count > 1) throw new Untold("several categories in one rule");
        var o = rest.Count == 0 ? [] : Told(rest[0], [one]);
        o["category"] = work.Sorts.All.FirstOrDefault(s => s.Id == one)?.Name ?? ((BuiltInCategory)one.Value).ToString();
        return o;
    }

    JsonObject Told(FilterRule rule, ICollection<ElementId> of)
    {
        if (rule is FilterInverseRule not)
        {
            var o = Told(not.GetInnerRule(), of);
            o["op"] = Opposites.FirstOrDefault(x => x.Op == o["op"]!.ToString()).Not ?? throw new Untold("an inverted comparison");
            return o;
        }
        if (rule is SharedParameterApplicableRule applies) return new() { ["param"] = applies.ParameterName, ["op"] = "applies" };
        var id = rule.GetRuleParameter();
        var told = new JsonObject { ["param"] = Called(id, of) };
        if (rule is HasValueFilterRule or HasNoValueFilterRule) { told["op"] = rule is HasValueFilterRule ? "not_empty" : "empty"; return told; }
        string Op(object evaluator, (string Op, Type By)[] all) => all.FirstOrDefault(x => x.By == evaluator.GetType()).Op ?? throw new Untold(evaluator.GetType().Name);
        switch (rule)
        {
            case FilterStringRule text: (told["op"], told["value"]) = (Op(text.GetEvaluator(), Texts), text.RuleString); break;
            case FilterIntegerRule whole: (told["op"], told["value"]) = (Op(whole.GetEvaluator(), Numbers), Shown(whole.RuleValue, id, of)); break;
            case FilterElementIdRule to: (told["op"], told["value"]) = (Op(to.GetEvaluator(), Numbers), Shown(to.RuleValue)); break;
            case FilterDoubleRule number:
                told["op"] = Op(number.GetEvaluator(), Numbers);
                var label = Sort(id, of).Data is { } data ? Measure.LabelOf(data) : null;
                told["value"] = label is null ? number.RuleValue : Measure.Out(Sort(id, of).Data!, number.RuleValue);
                if (label != "") told["unit"] = label ?? Internal;
                break;
            default: throw new Untold(rule.GetType().Name);
        }
        return told;
    }

    JsonNode Shown(int value, ElementId id, ICollection<ElementId> of)
    {
        if (Sort(id, of).Data == SpecTypeId.Boolean.YesNo) return value == 1;
        var name = Elements(of).Select(e => On(e, id)).FirstOrDefault(p => p is { HasValue: true } && p.AsInteger() == value)?.AsValueString();
        return string.IsNullOrEmpty(name) || double.TryParse(name, out _) ? value : name;
    }

    JsonNode? Shown(ElementId to) => to == ElementId.InvalidElementId ? null : work.Doc.GetElement(to)?.UniqueId ?? work.Sorts.All.FirstOrDefault(s => s.Id == to)?.Name ?? throw new Untold("a reference to something that does not exist");

    // ---- the same or not

    /// <summary>A group in a group of the same sort and a group of one rule say no more than the rules themselves.</summary>
    static JsonObject Plain(JsonNode node)
    {
        var o = node is JsonArray list ? new JsonObject { ["all"] = list.DeepClone() } : node.AsObject();
        foreach (var way in Ways)
        {
            if (o[way] is not JsonArray parts) continue;
            var flat = parts.Select(p => Plain(p!)).SelectMany(p => p[way] is JsonArray inner ? inner.Select(i => i!.AsObject()).ToArray() : [p]).ToList();
            return flat.Count == 1 ? flat[0].DeepClone().AsObject() : new JsonObject { [way] = new JsonArray(flat.Select(p => p.DeepClone()).ToArray()) };
        }
        return o;
    }

    public static bool Same(Work work, string asked, JsonNode got) => asked.Length > 0 && asked[0] is '[' or '{' && got is JsonArray or JsonObject && Alike(work, Plain(JsonNode.Parse(asked)!), Plain(got));

    static bool Alike(Work work, JsonObject a, JsonObject b)
    {
        foreach (var way in Ways)
        {
            if (a[way] is not JsonArray x) { if (b.ContainsKey(way)) return false; continue; }
            if (b[way] is not JsonArray y || x.Count != y.Count) return false;
            var left = y.Select(n => n!.AsObject()).ToList();
            foreach (var one in x)
            {
                if (left.FindIndex(o => Alike(work, one!.AsObject(), o)) is var i && i < 0) return false;
                left.RemoveAt(i);
            }
            return true;
        }
        string Word(JsonObject o, string name) => o[name]?.ToString().Trim() ?? "";
        return Word(a, "op") == Word(b, "op") && Named(work, Word(a, "param"), Word(b, "param")) && (Word(a, "category") == Word(b, "category") || Word(a, "category") is { Length: > 0 } c && work.Sorts.Find(c)?.Id == work.Sorts.Find(Word(b, "category"))?.Id)
            && Equal(work, a["value"], Word(a, "unit"), b["value"], Word(b, "unit"));
    }

    static bool Named(Work work, string a, string b)
    {
        string Shown(string name) => BuiltIn(name) is { } known ? Label(work.Doc, new ElementId(known)) : name;
        return a == b || (BuiltIn(a) is null || BuiltIn(b) is null) && Work.Same(Shown(a), Shown(b));
    }

    static bool Equal(Work work, JsonNode? a, string unit, JsonNode? b, string other)
    {
        if (a is null || b is null) return a is null && b is null;
        var (x, y) = (a.GetValueKind(), b.GetValueKind());
        if (x == JsonValueKind.Number && y == JsonValueKind.Number) return Measure.Same(a.GetValue<double>(), unit, b.GetValue<double>(), other);
        // In the model yes and no are 1 and 0, and Revit does not tell of every parameter that it is of this sort.
        static double? Digit(JsonNode v) => v.GetValueKind() switch { JsonValueKind.True => 1, JsonValueKind.False => 0, JsonValueKind.Number => v.GetValue<double>(), _ => null };
        if (x != JsonValueKind.String || y != JsonValueKind.String) return Digit(a) is { } digit && digit == Digit(b);
        return a.ToString() == b.ToString() || work.ByUid(b.ToString()) is { } e && ((work.ById(a.ToString()) ?? work.ByUid(a.ToString()))?.Id == e.Id || Work.IsCalled(e, a.ToString()));
    }
}

/// <summary>By what rule elements are hidden, coloured or hatched on views. What is done with them is told by the views.</summary>
sealed class ViewFilterKind : ElementKind
{
    public override string Name => "view_filter";
    public override string Group => "views";
    public override string Title => "view filter: which elements it applies to. What to do with them is set by the filters field of a view or template";
    public override string Synonyms => "fill load-bearing walls black, fire-rated doors in red, "
        + "highlight by parameter, show in red, color by condition, hide by condition, fill structural walls, color rule, "
        + "override by filter, filter by parameter, rule based filter, "
        + "highlight elements, color code by parameter, show structural only";
    public override Type UniqueByName => typeof(FilterElement);
    public override bool Is(Element e) => e is ParameterFilterElement;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Filter name"),
        new("categories", Kind.Texts, "Categories, as in Revit, or OST_…")
        {
            Alike = (w, asked, got) => Ids(w.Doc, JsonNode.Parse(asked)!, "").SetEquals(Ids(w.Doc, got, "")),
        },
        new("rules", Kind.Any, Rules.Title) { Optional = true, None = true, Alike = Rules.Same },
    ];

    static HashSet<ElementId> Ids(Document doc, JsonNode names, string at) => names.AsArray().SelectMany((n, i) => Terms.Categories(doc, n!.ToString(), $"{at}[{i}]")).ToHashSet();

    public override JsonObject Read(Work work, Element e)
    {
        var filter = (ParameterFilterElement)e;
        var categories = filter.GetCategories();
        return new()
        {
            ["name"] = e.Name, ["categories"] = new JsonArray(categories.Select(c => work.Sorts.All.FirstOrDefault(s => s.Id == c)?.Name ?? ((BuiltInCategory)c.Value).ToString()).Order(StringComparer.CurrentCulture).Select(n => (JsonNode)n).ToArray()),
            ["rules"] = new Rules(work, categories).Read(filter.GetElementFilter()),
        };
    }

    static HashSet<ElementId> Categories(Work work, Args a)
    {
        var ids = Ids(work.Doc, a.Json["categories"]!, a.Where("categories"));
        if (ids.Count == 0) throw new Refusal("bad_args", "Name at least one category", a.Where("categories"));
        var odd = ids.Except(ParameterFilterUtilities.GetAllFilterableCategories()).ToList();
        return odd.Count == 0 ? ids : throw new Refusal("not_supported", $"Revit does not filter by these categories: {string.Join(", ", odd.Select(id => work.Sorts.All.FirstOrDefault(s => s.Id == id)?.Name))}", a.Where("categories"));
    }

    public override Element Create(Work work, Args a)
    {
        var categories = Categories(work, a);
        var made = new Rules(work, categories).Make(a.Json["rules"], a.Where("rules"));
        return made is null ? ParameterFilterElement.Create(work.Doc, a.Text("name"), categories) : ParameterFilterElement.Create(work.Doc, a.Text("name"), categories, made);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var filter = (ParameterFilterElement)e;
        Rename(filter, a);
        if (!a.AnyNew("categories", "rules")) return true;
        var categories = Categories(work, a);
        var made = new Rules(work, categories).Make(a.Json["rules"], a.Where("rules"));
        if (a.New("categories")) filter.SetCategories(categories);
        if (made is null) filter.ClearRules();
        else filter.SetElementFilter(made);
        return true;
    }
}

/// <summary>Elements kept under a name: for a filter of views or to come back to them.</summary>
sealed class ElementSetKind : ElementKind
{
    public override string Name => "element_set";
    public override string Group => "views";
    public override string Title => "saved set of elements: it can be named as a view filter";
    public override string Synonyms => "remember selection, selection set, saved set, saved selection";
    public override Type UniqueByName => typeof(FilterElement);
    public override bool Is(Element e) => e is SelectionFilterElement;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Workset name"),
        new("elements", Kind.Texts, "Elements: ids or uids")
        {
            Alike = (w, asked, got) => JsonNode.Parse(asked)!.AsArray().Select(n => (w.ById(n!.ToString()) ?? w.ByUid(n.ToString()))?.UniqueId).ToHashSet().SetEquals(got.AsArray().Select(n => n!.ToString())),
        },
    ];

    static List<ElementId> Members(Work work, Args a) => a.Texts("elements").Select((n, i) => (work.ById(n) ?? work.ByUid(n))?.Id ?? throw new Refusal("not_found", $"There is no element '{n}' in the model", $"{a.Where("elements")}[{i}]")).Distinct().ToList();

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name, ["elements"] = new JsonArray(((SelectionFilterElement)e).GetElementIds().Select(work.Doc.GetElement).Where(x => x is not null).Select(x => (JsonNode)x.UniqueId).ToArray()),
    };

    public override Element Create(Work work, Args a)
    {
        var members = Members(work, a);
        var set = SelectionFilterElement.Create(work.Doc, a.Text("name"));
        set.SetElementIds(members);
        return set;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (a.New("elements")) ((SelectionFilterElement)e).SetElementIds(Members(work, a));
        return true;
    }
}
