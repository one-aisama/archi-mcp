using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

class SetParameters : EditCommand
{
    public override string Name => "element.set";
    public override string Title => "Set parameters of one or many elements";
    public override string Synonyms => "to be demolished, demolition phase, set a parameter on all, "
        + "set parameter value, fill in parameter, edit parameter, change property, comments, element mark, "
        + "demolish, phase demolished, project information, title block fields, "
        + "check a box, surname in title block";
    public override Field[] Fields =>
    [
        Many with { Item = [One, Values with { Title = "What to set only on this element, besides the common values" }] }, Values, OverHand,
    ];

    protected static Field Values => new("values", Kind.List, "What to set on all elements. Each parameter has exactly one of number, text, yes, ref, global, clear")
    {
        Optional = true,
        Item =
        [
            new("param", Kind.Text, "Parameter name as in Revit, or a built-in one, for example WALL_BASE_OFFSET"),
            new("number", Kind.Number, "Number") { Optional = true },
            new("unit", Kind.Text, "Unit of the number: mm, cm, m, m2, m3, deg, kg/m3 and so on") { Optional = true },
            new("text", Kind.Text, "Text") { Optional = true },
            new("yes", Kind.Bool, "Yes or no") { Optional = true },
            new("ref", Kind.Text, "Name or uid of the element the parameter refers to") { Optional = true },
            new("global", Kind.Text, "Global parameter to take the value from") { Optional = true },
            new("clear", Kind.Bool, "Clear the value") { Optional = true },
        ],
    };

    /// <summary>One value of one element: what it must become, in the form it is read back.</summary>
    protected sealed record Change(Element Element, Parameter Parameter, Value Asked, object? Write, Value Was, string At);

    protected override void Apply(Edit edit)
    {
        var (common, changes) = (edit.Args.List("values"), new List<Change>());
        foreach (var row in edit.Args.List("elements"))
        {
            var own = row.List("values");
            if (edit.Outcome.Own.Contains(Any(edit, row).Id))
            {
                if (own.Length == 0) continue;
                throw new Refusal("bad_args", $"'{row.Text("element")}' is named twice: write all its values in one place", row.At);
            }
            if (own.Length + common.Length == 0) throw new Refusal("bad_args", $"It is not said what to set on '{row.Text("element")}': neither on it nor in the common values", row.At);
            var e = Editable(edit, row);
            changes.AddRange(own.Concat(common).Select(v => Read(edit.Work, e, v)));
        }
        Set(edit, changes);
    }

    protected void Set(Edit edit, List<Change> changes)
    {
        var twice = changes.GroupBy(c => (c.Element.Id, c.Parameter.Id)).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new Refusal("bad_args", $"Parameter '{twice.First().Parameter.Definition.Name}' is set twice", twice.Last().At + ".param");
        var needed = changes.Where(c => !Matches(c.Asked, c.Was)).ToList();
        // Two sheets that change their numbers for one another: Revit does not let both have the same one even for a moment.
        var held = needed.Where(c => c.Was.Is is string { Length: > 0 } was && needed.Any(o => o != c && o.Parameter.Id == c.Parameter.Id && Equals(o.Write, was))).ToList();
        if (needed.Count > 0)
            edit.Do(Title, () =>
            {
                foreach (var c in held) Write(c.Parameter, Guid.NewGuid().ToString("N"), c.At);
                foreach (var c in needed) Write(c.Parameter, c.Write, c.At);
                foreach (var type in needed.Select(c => c.Element).DistinctBy(e => e.Id)) ZeroMarks.Follow(type, edit.Args.At);
            });
        foreach (var c in changes)
        {
            var (definition, title, name) = (c.Parameter.Definition, c.Parameter.Definition.Name, edit.Work.NameOf(c.Element));
            edit.Prove(c.Element.Id, $"'{title}'", element =>
            {
                var got = element?.get_Parameter(definition) is { } p ? Measure.Read(p) : null;
                if (got is null || !Matches(c.Asked, got)) throw Mismatch($"'{title}' of '{name}'", c.At, c.Asked.Json, got?.Json);
            });
            var now = Measure.Read(c.Element.get_Parameter(definition));
            var row = new JsonObject { ["element"] = name, ["param"] = title, ["was"] = c.Was.Json, ["now"] = now.Json, ["already"] = !needed.Contains(c) };
            if (!string.IsNullOrEmpty(now.Unit)) row["unit"] = now.Unit;
            edit.Row(row);
        }
    }

    /// <summary>A reference is the element it points to, whatever that one is called now.</summary>
    static bool Matches(Value asked, Value got) => asked.Global != got.Global ? false : asked.Global is not null ? true : asked.To is not null || got.To is not null ? asked.To == got.To : (asked.Is, got.Is) switch
    {
        (double a, double g) => Measure.Close(a, g, got.Unit),
        (null or "", null or "") => true,
        (string a, string g) => Sheet.Plain(a) == Sheet.Plain(g),
        var (a, g) => Equals(a, g),
    };

    /// <summary>Why nobody may write here, as far as Revit lets it be known.</summary>
    static string Closed(Element e, Parameter p) => e is View view && p.Id.Value == (long)BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP && Crops.Drawn(view)
        ? "the view crop is drawn as a contour. Remove the contour (crop_contour_mm: null), and the view will accept a scope box" : "Revit calculates it itself, or a formula or view template sets it";

    protected static Change Read(Work work, Element e, Args v)
    {
        var name = v.Text("param");
        var at = v.Where("param");
        var found = Measure.Find(e, name);
        if (found.Count == 0)
        {
            if (work.Doc.GetElement(e.GetTypeId()) is { } type && Measure.Find(type, name).Count > 0)
                throw new Refusal("type_parameter", $"'{name}' is a parameter of type '{type.Name}', it is shared by all elements of this type. If that is really what is needed, name the type itself: {type.UniqueId}", at);
            throw new Refusal("not_found", $"'{work.Words(e)}' has no parameter '{name}'", at);
        }
        // One that follows a global parameter is closed only until it gets something else.
        var writable = found.Where(x => !x.IsReadOnly || x.GetAssociatedGlobalParameter() != ElementId.InvalidElementId).ToList();
        if (writable.Count == 0) throw new Refusal("read_only_parameter", $"'{name}' is read-only: {Closed(e, found[0])}", at);
        if (writable.Count > 1) throw new Refusal("ambiguous", $"There are several parameters named '{name}', give the built-in name", at);
        var p = writable[0];
        var given = new[] { "number", "text", "yes", "ref", "global", "clear" }.Where(v.Has).ToList();
        if (given.Count != 1 || given[0] == "clear" && !v.Flag("clear")) throw new Refusal("bad_args", $"'{name}': exactly one of number, text, yes, ref, global, clear is needed", v.At);
        var how = given[0];
        if (v.Has("unit") && (how != "number" || p.StorageType != StorageType.Double)) throw new Refusal("bad_unit", $"'{name}': unit is not needed here", v.Where("unit"));
        var was = Measure.Read(p);
        Change To(Value asked, object? write) => new(e, p, asked, write, was, v.At);
        if (how == "global")
        {
            var global = work.Find(v.Text("global"), typeof(GlobalParameter), at: v.Where("global")) ?? throw new Refusal("not_found", $"There is no global parameter '{v.Text("global")}'", v.Where("global"));
            if (!p.CanBeAssociatedWithGlobalParameter(global.Id)) throw new Refusal("bad_args", $"'{name}' cannot take its value from '{global.Name}': their data types differ, or Revit does not allow it for this one", v.Where("global"));
            return To(was with { Global = global.Id }, global);
        }
        Refusal Wrong(string need) => new("bad_args", $"'{p.Definition.Name}': needs {need}", $"{v.At}.{how}");
        switch (p.StorageType)
        {
            case StorageType.String:
                if (how == "clear") return To(new(""), "");
                return how == "text" ? To(new(v.Json["text"]!.GetValue<string>()), v.Json["text"]!.GetValue<string>()) : throw Wrong("text (or clear)");
            case StorageType.Double:
                if (how != "number") throw Wrong("number with unit");
                var (read, inside) = Measure.Number(p, v.Number("number"), v.TextOr("unit"), v.Where("unit"));
                return To(new(read), inside);
            case StorageType.Integer when Measure.IsYesNo(p):
                return how == "yes" ? To(new(v.Flag("yes")), v.Flag("yes") ? 1 : 0) : throw Wrong("yes: true or false");
            case StorageType.Integer:
                if (how != "number" || v.Number("number") % 1 != 0 || Math.Abs(v.Number("number")) > int.MaxValue) throw Wrong("a whole number");
                return To(new((int)v.Number("number")), (int)v.Number("number"));
            case StorageType.ElementId:
                if (how == "clear") return To(new(null), ElementId.InvalidElementId);
                if (how != "ref") throw Wrong("ref: name or uid (or clear)");
                var target = Referred(work, p, v.Text("ref"), v.Where("ref"));
                return To(new(target.Name) { To = target.Id }, target.Id);
            default: throw new Refusal("not_supported", $"'{name}' cannot be written", at);
        }
    }

    /// <summary>The element a reference parameter should point to, looked for among those of the same sort as now.</summary>
    static Element Referred(Work work, Parameter p, string reference, string at)
    {
        var doc = work.Doc;
        if (ScopeBoxKind.Uses.Contains((BuiltInParameter)p.Id.Value)) return ScopeBoxKind.Named(work, reference, at);
        var now = doc.GetElement(p.AsElementId());
        var spec = p.Definition.GetDataType().TypeId;
        var sort = now?.GetType() ?? (spec.Contains(":material", StringComparison.Ordinal) ? typeof(Material) : null);
        if (work.Find(reference, sort ?? typeof(Element)) is { } direct) return direct;
        var all = sort is null
            ? new FilteredElementCollector(doc).WhereElementIsElementType().ToElements()
                .Concat(new FilteredElementCollector(doc).WherePasses(new ElementMulticlassFilter([typeof(Level), typeof(Material), typeof(Phase)])))
            : new FilteredElementCollector(doc).WherePasses(new LogicalOrFilter(new ElementIsElementTypeFilter(), new ElementIsElementTypeFilter(true))).Where(e => e.GetType() == sort);
        var named = all.Where(e => Work.IsCalled(e, reference))
            .Where(e => now?.Category is null || e.Category?.Id == now.Category.Id).ToList();
        if (named.Count == 1) return named[0];
        throw new Refusal(named.Count == 0 ? "not_found" : "ambiguous", named.Count == 0 ? $"'{reference}' was not found" : $"There are several named '{reference}', name the uid: {string.Join("; ", named.Take(5).Select(e => e.UniqueId))}", at);
    }

    static void Write(Parameter p, object? value, string at)
    {
        // A value of its own means that it does not follow the global parameter any more.
        if (p.GetAssociatedGlobalParameter() != ElementId.InvalidElementId) p.DissociateFromGlobalParameter();
        if (value is GlobalParameter global) { p.AssociateWithGlobalParameter(global.Id); return; }
        var done = value switch { string s => p.Set(s), double d => p.Set(d), int i => p.Set(i), ElementId id => p.Set(id), _ => false };
        if (!done) throw new Refusal("revit_refused", $"Revit did not accept the value of '{p.Definition.Name}'", at);
    }
}

sealed class RetypeElements : EditCommand
{
    public override string Name => "element.retype";
    public override string Title => "Change the type to another one of the same category";
    public override string Synonyms => "change type, swap type, swap, replace type, change family type, replace family, "
        + "replace all windows, replace doors, change beam section, change wall thickness, "
        + "change size";
    public override Field[] Fields =>
    [
        Many,
        new("type", Kind.Text, "New type: name, 'family: type' or uid"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (doc, work, at) = (edit.Doc, edit.Work, edit.Args.Where("type"));
        var changes = Editables(edit).Select(e => (Element: e.Id, Name: work.NameOf(e), Type: TypeFor(work, e, edit.Args.Text("type"), at), Was: TypeOf(e))).ToList();
        foreach (var c in changes)
        {
            var (id, type, already) = (c.Element, c.Type, c.Was?.Id == c.Type.Id);
            if (!already)
            {
                try { edit.Do(Title, Turn); }
                catch (Refusal) when (Hanging(edit, Turn) is { Count: > 0 } lost)
                {
                    // Dimensions to a face that the other type does not have: Revit changes the type only without them.
                    Forgo(lost, edit.Args, $"Dimensions hold on to what type '{Facts.TypeName(type)}' does not have. Going with it");
                    edit.Do("Archi: dimensions with nothing to hold on to", () => doc.Delete(lost.Select(k => k.Element).ToList()));
                    edit.Outcome.Gone.UnionWith(lost.Select(k => k.Element));
                    foreach (var k in lost) edit.Outcome.Also.Add($"Deleted along with this: {k.Words}");
                    edit.Do(Title, Turn);
                }
            }
            if (id != c.Element) Follow(edit, c.Element, doc.GetElement(id));
            // A later command may delete the type, and the object of a deleted element tells nothing.
            var (asked, called) = (type.Id, Facts.TypeName(type));
            edit.Prove(id, "type", now =>
            {
                var got = now is null ? null : TypeOf(now);
                if (got?.Id != asked) throw Mismatch($"Type '{c.Name}'", at, called, got is null ? null : Facts.TypeName(got));
            });
            var row = new JsonObject { ["element"] = c.Name, ["was"] = c.Was is null ? null : Facts.TypeName(c.Was), ["now"] = Facts.TypeName(type), ["already"] = already };
            if (id != c.Element) row["new_uid"] = doc.GetElement(id).UniqueId;
            edit.Row(row);

            void Turn()
            {
                // A curtain panel becomes another element when its type changes to a wall type or back.
                if (doc.GetElement(c.Element).ChangeTypeId(type.Id) is var other && other != ElementId.InvalidElementId) id = other;
                if (doc.GetElement(id) is SpotDimension mark) ZeroMarks.Settle(mark);
            }
        }
    }

    /// <summary>A mark at nought is told by its usual type.</summary>
    static ElementType? TypeOf(Element e) => e.Document.GetElement(e.GetTypeId()) is var type && ZeroMarks.Usual(type) is { } usual ? usual : type as ElementType;

    /// <summary>Dimensions that Revit's own errors about this change speak of.</summary>
    static List<Known> Hanging(Edit edit, Action change)
    {
        var broken = edit.Learn(change);
        return broken.Select(edit.Doc.GetElement).OfType<Dimension>().Select(edit.Work.Look).ToList();
    }

    /// <summary>The new element goes on under the number of the one it stands for, and belongs to the same author.</summary>
    static void Follow(Edit edit, ElementId was, Element e)
    {
        edit.Outcome.Gone.Add(was);
        edit.Outcome.Own.Add(e.Id);
        edit.Outcome.Replaced[was] = e.Id;
        if (edit.Work.Seen(was) is not { } known) return;
        var number = known.Id;
        // Revit keeps a curtain panel in the model when a wall takes its place.
        if (edit.Doc.GetElement(was) is { } left) edit.Work.Release(left);
        if (known.Ours) edit.Work.Saw(e, number, ElementKind.For(e), null);
        else if (number is not null) edit.Work.Number(e, number);
    }

    static ElementType TypeFor(Work work, Element e, string reference, string at)
    {
        var valid = e.GetValidTypes().Select(work.Doc.GetElement).OfType<ElementType>().ToList();
        if (valid.Count == 0) throw new Refusal("not_supported", $"The type of '{work.Words(e)}' cannot be changed", at);
        // A type made by Archi goes by its project id as well.
        if (work.ById(reference) is ElementType known && valid.Any(x => x.Id == known.Id)) return known;
        bool Fits(ElementType x) => x.UniqueId == reference || Work.IsCalled(x, reference);
        var named = valid.Where(Fits).ToList();
        if (named.Count > 1 && named.Where(x => x.Name == reference || Facts.TypeName(x) == reference).ToList() is [var exact]) return exact;
        if (named.Count == 1) return named[0];
        if (named.Count > 1) throw new Refusal("ambiguous", $"There are several types named '{reference}': {string.Join("; ", named.Take(5).Select(x => $"{Facts.TypeName(x)} ({x.UniqueId})"))}", at);
        var elsewhere = new FilteredElementCollector(work.Doc).WhereElementIsElementType().Cast<ElementType>().FirstOrDefault(Fits);
        if (elsewhere is not null) throw new Refusal("wrong_category", $"Type '{reference}' does not fit '{work.Words(e)}': it is of category '{elsewhere.Category?.Name}'", at);
        throw new Refusal("not_found", $"There is no type '{reference}' in the model", at);
    }
}

sealed class PinElements : EditCommand
{
    public override string Name => "element.pin";
    public override string Title => "Pin or unpin elements";
    public override string Synonyms => "pin, unpin, lock, freeze, protect from moving, prevent movement, "
        + "pin links, pin grids";
    public override Field[] Fields =>
    [
        Many,
        new("pinned", Kind.Bool, "true: pin, false: unpin"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var pinned = edit.Args.Flag("pinned");
        var all = Editables(edit).Select(e => (e.Id, Name: edit.Work.NameOf(e), Was: e.Pinned)).ToList();
        foreach (var x in all.Where(x => x.Was != pinned))
            // Revit shows a part of a group as pinned; that pin nobody can take off.
            if (edit.Doc.GetElement(x.Id) is var e && e.GroupId != ElementId.InvalidElementId) Unpinned(edit.Work, e, edit.Args.Where("elements"));
        if (all.Any(x => x.Was != pinned)) edit.Do(Title, () => { foreach (var x in all.Where(x => x.Was != pinned)) edit.Doc.GetElement(x.Id).Pinned = pinned; });
        foreach (var x in all)
        {
            edit.Prove(x.Id, "pin", now =>
            {
                if (now?.Pinned is var got && got != pinned) throw Mismatch($"Pin of '{x.Name}'", edit.Args.Where("pinned"), pinned, got);
            });
            edit.Row(new JsonObject { ["element"] = x.Name, ["pinned"] = pinned, ["already"] = x.Was == pinned });
        }
    }
}
