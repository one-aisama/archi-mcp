using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>An element of this file or of a link, described the same way.</summary>
/// <param name="Values">As its own file has them.</param>
/// <param name="Here">The same as they are in this file: where the link stands, and other elements as this file has them.</param>
/// <param name="Line">Of an axis: its line in this file.</param>
sealed record Half(Element E, ElementKind? Kind, JsonObject Values, JsonObject Here, Curve? Line)
{
    public Field[] Fields => Kind?.Fields ?? Followed.Plain;
    /// <summary>What becomes another when the link is moved or turned.</summary>
    public IEnumerable<string> Moving => Fields.Where(f => f.Moves || f.Name == Followed.Angle && Followed.OnPlan(E)).Select(f => f.Name);
    public JsonObject Said => new() { ["kind"] = Kind?.Name, ["values"] = Values.DeepClone() };

    /// <summary>What has changed since that was said.</summary>
    public Sheet Since(Work work, JsonNode said)
    {
        if (said["kind"]?.ToString() == Kind?.Name) return Sheet.Compare(work, Fields, said["values"]!.AsObject(), Values, states: true);
        var other = new Sheet();
        other.Add("kind", said["kind"]?.DeepClone(), Kind?.Name, false);
        return other;
    }
}

/// <summary>
/// A link next to the file it stands in: which elements of ours repeat which of its own, and how both looked when that was
/// said. The pairs are kept in the instance of the link under the permanent ids of its elements, so they go away with it.
/// Revit has a watch of its own, but all that it tells programs is that there is one.
/// </summary>
sealed class Followed
{
    const string Key = "follows";
    public const string Angle = "angle_deg";
    const int Seconds = 40;
    /// <summary>For what is of no kind.</summary>
    public static readonly Field[] Plain = [new("type", Kind.Text, "Type"), Field.Numbers("from_mm", 3, "Start [x, y, z], mm") with { Moves = true }, Field.Numbers("to_mm", 3, "End [x, y, z], mm") with { Moves = true }];

    readonly Work work, theirs;
    readonly RevitLinkInstance link;
    readonly Transform place;
    readonly JsonObject note, pairs;

    public Followed(Work work, RevitLinkInstance link, string at)
    {
        (this.work, this.link, place) = (work, link, link.GetTotalTransform());
        theirs = new(link.GetLinkDocument() ?? throw new Refusal("not_supported", $"Link '{link.Name}' is unloaded, link.reload first", at));
        note = Note.Read(link) ?? [];
        if (note[Key] is not JsonObject) note[Key] = new JsonObject();
        pairs = note[Key]!.AsObject();
    }

    /// <summary>Where the link stands: x, y, z of its origin and its turn. When that changes, all of it moves though nothing in it does.</summary>
    JsonArray Stands => new(place.Origin.X.Mm(), place.Origin.Y.Mm(), place.Origin.Z.Mm(), Wire.Tidy(Turn));
    double Turn => Facts.Turn(Math.Atan2(place.BasisX.Y, place.BasisX.X) * 180 / Math.PI);

    public void Keep() => Note.Write(link, note);
    public string Text => pairs.Text();
    public static string? TextOf(Element link) => Note.Read(link)?[Key]?.Text();

    static bool IsBase(Element e) => e is Level or MultiSegmentGrid || e is Grid g && MultiSegmentGrid.GetMultiSegementGridId(g) == ElementId.InvalidElementId;
    static IEnumerable<Element> Bases(Document doc) => new FilteredElementCollector(doc).WherePasses(new ElementMulticlassFilter([typeof(Level), typeof(Grid), typeof(MultiSegmentGrid)])).Where(IsBase);

    Half Ours(Element e) => Look(work, e, v => v, Transform.Identity);
    Half Theirs(Element e) => Look(theirs, e, null, place);

    Half Look(Work of, Element e, Func<JsonObject, JsonObject>? here, Transform to)
    {
        var kind = ElementKind.For(e);
        var values = kind?.TryRead(of, e);
        if (values is null)
        {
            var points = Place.Points(e);
            (kind, values) = (null, new() { ["type"] = of.Doc.GetElement(e.GetTypeId()) is ElementType t ? Facts.TypeName(t) : null });
            if (points.Length > 0) (values["from_mm"], values["to_mm"]) = (Facts.Mm(points[0]), Facts.Mm(points[^1]));
        }
        return new(e, kind, values, here is null ? Carried(kind?.Fields ?? Plain, values, OnPlan(e)) : values, (e as Grid)?.Curve.CreateTransformed(to));
    }

    /// <summary>Its angle is counted on the plan, so it goes round with the link. On a wall, along a beam it is counted from there.</summary>
    public static bool OnPlan(Element e) => e.Location is LocationPoint && (e is not FamilyInstance i || Math.Abs(i.GetTransform().BasisZ.Z) > 0.9999);

    JsonObject Carried(Field[] fields, JsonObject values, bool turns)
    {
        JsonArray Moved(JsonArray p, bool high)
        {
            var at = place.OfPoint(new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), high ? p[2]!.GetValue<double>().Ft() : 0));
            var moved = high ? new JsonArray(at.X.Mm(), at.Y.Mm(), at.Z.Mm()) : new JsonArray(at.X.Mm(), at.Y.Mm());
            // A corner may have one number more: how far the side that begins there bulges.
            foreach (var more in p.Skip(moved.Count).ToList()) moved.Add(more!.DeepClone());
            return moved;
        }
        JsonNode? Carry(Field f, JsonNode? value) => value is null || f.IsWords(value) ? value?.DeepClone() : f.Kind switch
        {
            Kind.Ref => Here(f, value.ToString()),
            Kind.Number when f.Name == Angle => turns ? Facts.Turn(value.GetValue<double>() + Turn) : value.DeepClone(),
            _ when place.IsIdentity || !f.Moves => value.DeepClone(),
            Kind.Point when f.Dims is 2 or 3 => Moved(value.AsArray(), f.Dims == 3),
            Kind.Contour => new JsonArray(value.AsArray().Select(p => (JsonNode)Moved(p!.AsArray(), f.Dims == 3)).ToArray()),
            Kind.Number when f.Name == "elevation_mm" => value.GetValue<double>() + place.Origin.Z.Mm(),
            _ => value.DeepClone(),
        };
        return new(values.Select(v => KeyValuePair.Create(v.Key, fields.FirstOrDefault(f => f.Name == v.Key) is { } f ? Carry(f, v.Value) : v.Value?.DeepClone())));
    }

    /// <summary>Our element that repeats that one or goes under its name; the name alone when there is none.</summary>
    string Here(Field f, string uid)
    {
        if (theirs.Doc.GetElement(uid) is not { } its) return uid;
        if (pairs[uid] is { } said && Ours(said) is { } own) return own.UniqueId;
        try { return work.Find(Work.FullName(its), f.Target, f.Fits)?.UniqueId ?? Work.FullName(its); }
        // Several go under it.
        catch (Refusal) { return Work.FullName(its); }
    }

    Element? Ours(JsonNode said) => work.Find(said["ours"]!.ToString(), typeof(Element));

    /// <summary>Says that ours repeats theirs and that both are right as they stand now. False when that has been said already.</summary>
    public bool Follow(Element own, Element its)
    {
        var said = new JsonObject { ["ours"] = Note.Call(work, own), ["name"] = Work.FullName(its), ["stands"] = Stands, ["their"] = Theirs(its).Said, ["our"] = Ours(own).Said };
        if (pairs[its.UniqueId]?.Text() == said.Text()) return false;
        Forget(own);
        pairs[its.UniqueId] = said;
        return true;
    }

    public bool Forget(Element own) => pairs.Where(p => Ours(p.Value!)?.Id == own.Id).Select(p => p.Key).ToList().Count(pairs.Remove) > 0;
    public int ForgetAll() { var count = pairs.Count; pairs.Clear(); return count; }

    static readonly double Near = Sheet.LengthTolerance.Ft();
    static XYZ Flat(XYZ p) => new(p.X, p.Y, 0);

    /// <summary>Levels at one height, axes along one line. How long an axis is drawn, every file decides for itself.</summary>
    bool Together(Half a, Half b)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Line is Line x && b.Line is Line y)
        {
            var (from, way) = (Flat(x.GetEndPoint(0)), Flat(x.Direction).Normalize());
            return new[] { 0, 1 }.All(i => way.CrossProduct(Flat(y.GetEndPoint(i)) - from).GetLength() <= Near);
        }
        if (a.Line is Arc c && b.Line is Arc d) return Flat(c.Center).DistanceTo(Flat(d.Center)) <= Near && Math.Abs(c.Radius - d.Radius) <= Near;
        return Sheet.Compare(work, a.Fields, a.Here, b.Here).Without(["name"]).Ok;
    }

    /// <summary>
    /// Levels and axes of the link with ours that repeat them: first as it was said, then of the same name and place, of the
    /// same place, of the same name. A place goes before a name, because the axes of a plan are renumbered more often than moved.
    /// </summary>
    public (List<(Half Theirs, Half Ours)> Pairs, List<Half> Missing, List<Half> Extra) Bases()
    {
        List<Half> its = Bases(theirs.Doc).Select(Theirs).Where(s => s.Kind is not null).ToList(), own = Bases(work.Doc).Select(Ours).Where(s => s.Kind is not null).ToList();
        var found = new List<(Half, Half)>();
        bool Said(Half t, Half o) => pairs[t.E.UniqueId] is { } said && Ours(said)?.Id == o.E.Id;
        bool Named(Half t, Half o) => t.Kind == o.Kind && Work.Same(t.E.Name, o.E.Name);
        foreach (var alike in new Func<Half, Half, bool>[] { Said, (t, o) => Named(t, o) && Together(t, o), Together, Named })
            foreach (var t in its.ToList())
                if (own.FirstOrDefault(o => alike(t, o)) is { } o) { found.Add((t, o)); its.Remove(t); own.Remove(o); }
        return (found, its, own);
    }

    /// <summary>The element of the link that ours repeats, by its name or number there, or else the one that stands at the same place.</summary>
    public Element Its(Element own, string? called, string at)
    {
        if (called is null) return IsBase(own) ? Bases().Pairs.FirstOrDefault(p => p.Ours.E.Id == own.Id).Theirs?.E ?? throw None(own, at) : Twin(own, at);
        var found = (IsBase(own) ? Bases(theirs.Doc).FirstOrDefault(e => Work.Same(e.Name, called)) : null)
            ?? theirs.ByUid(called) ?? (long.TryParse(called, out var number) ? theirs.Doc.GetElement(new ElementId(number)) : null);
        if (found is null || found.Category is null || found is ElementType or View) throw new Refusal("not_found", $"Element '{called}' is not in link '{link.Name}'", at);
        if ((IsBase(own) || IsBase(found)) && ElementKind.For(own) != ElementKind.For(found))
            throw new Refusal("bad_args", $"'{work.Words(own)}' and '{Work.FullName(found)}' are different things: {ElementKind.For(own)?.Title ?? own.Category?.Name} and {ElementKind.For(found)?.Title ?? found.Category.Name}", at);
        return found;
    }

    Refusal None(Element own, string at) => new("not_found", $"Link '{link.Name}' has nothing of the same kind where '{work.Words(own)}' is. Say in of what it repeats", at);

    Element Twin(Element own, string at)
    {
        if (own.Category is null || own.get_BoundingBox(null) is not { } box) throw None(own, at);
        var (min, max) = Query.Around(place.Inverse, box.Min, box.Max);
        var same = new FilteredElementCollector(theirs.Doc).WhereElementIsNotElementType().OfCategoryId(own.Category.Id)
            .WherePasses(new BoundingBoxIntersectsFilter(new Outline(min, max))).Where(e => Fits(own, e)).ToList();
        if (same.Count > 1 && same.Where(e => Work.Same(e.Name, own.Name)).ToList() is { Count: > 0 } named) same = named;
        return same.Count == 0 ? throw None(own, at) : same.Count == 1 ? same[0]
            : throw new Refusal("ambiguous", $"There are several in the link where '{work.Words(own)}' is: {string.Join("; ", same.Take(5).Select(e => $"{Work.FullName(e)} ({e.UniqueId})"))}. Name one in of", at);
    }

    /// <summary>By the point or the line that places it; what has neither, such as a floor, by its body.</summary>
    bool Fits(Element own, Element its)
    {
        if (own.Location is LocationPoint or LocationCurve { Curve.IsBound: true })
        {
            if (own.Location.GetType() != its.Location?.GetType()) return false;
            var (a, b) = (Place.Points(own), Place.Points(its).Select(place.OfPoint).ToArray());
            return Place.Same(a, b) || Place.Same(a, b.Reverse().ToArray());
        }
        static (double Volume, XYZ Middle) Body(Element e, Transform to) =>
            Bodies.Of(e) is { Count: > 0 } all && all.Sum(s => s.Volume) is var v ? (v, to.OfPoint(all.Aggregate(XYZ.Zero, (sum, s) => sum + s.ComputeCentroid() * (s.Volume / v)))) : (0, XYZ.Zero);
        var (mine, other) = (Body(own, Transform.Identity), Body(its, place));
        return mine.Volume > 0 && Math.Abs(mine.Volume - other.Volume) <= mine.Volume * 1e-3 && Place.Near(mine.Middle, other.Middle);
    }

    public JsonObject Tell(int limit)
    {
        var clock = Stopwatch.StartNew();
        var (based, missing, extra) = Bases();
        List<JsonObject> differs = [], gone = [], lost = [];
        int same = 0, left = 0;
        void Judge(Half its, Half own, JsonNode? said) { if (Row(its, own, said) is { } row) differs.Add(row); else same++; }
        foreach (var (its, own) in based) Judge(its, own, pairs[its.E.UniqueId]);
        foreach (var (uid, said) in pairs)
        {
            var (its, own) = (theirs.Doc.GetElement(uid), Ours(said!));
            if (its is not null && own is not null && IsBase(own)) continue;
            if (own is null) lost.Add(new() { ["of"] = uid, ["name"] = said!["name"]?.DeepClone() });
            else if (its is null) gone.Add(new() { ["element"] = Note.Call(work, own), ["name"] = work.Words(own), ["was"] = said!["name"]?.DeepClone() });
            else if (clock.Elapsed.TotalSeconds > Seconds) left++;
            else Judge(Theirs(its), Ours(own), said);
        }
        var reply = new JsonObject { ["link"] = link.Name, ["uid"] = link.UniqueId, ["same"] = same };
        if (left > 0) reply["not_checked"] = $"Not enough time for {left}: name one link or monitor fewer";
        void Put(string name, IEnumerable<JsonObject> rows)
        {
            var all = rows.ToList();
            reply[name] = new JsonArray(all.Take(limit).ToArray<JsonNode>());
            if (all.Count > limit) reply[name + "_total"] = all.Count;
        }
        Put("differs", differs);
        Put("missing", missing.Select(t => new JsonObject { ["of"] = t.E.UniqueId, ["name"] = t.E.Name, ["do"] = Do(t.Kind!, "create", t.Here, t.Fields, null) }));
        Put("gone", gone);
        Put("lost", lost);
        Put("ours_only", extra.Select(o => new JsonObject { ["element"] = Note.Call(work, o.E), ["name"] = o.E.Name }));
        return reply;
    }

    /// <summary>Null when there is nothing to decide: both agree, or differ just as it was said.</summary>
    JsonObject? Row(Half its, Half own, JsonNode? said)
    {
        var (link, here) = said is null ? (null, null) : (its.Since(theirs, said["their"]!), own.Since(work, said["our"]!));
        if (link is not null && said!["stands"]?.Text() is var was && was != Stands.Text()) link.Add("link_stands", said["stands"]?.DeepClone(), Stands, false);
        if (link is { Ok: true } && here is { Ok: true }) return null;
        var row = new JsonObject { ["element"] = Note.Call(work, own.E), ["name"] = work.Words(own.E), ["of"] = its.E.UniqueId };
        if (its.Kind == own.Kind)
        {
            // Levels and axes have to agree in everything. Another element may be of its own type here, so only what has changed is looked at.
            var changed = IsBase(own.E) ? null : link!.Different.Union(here!.Different).ToHashSet();
            if (changed?.Contains("link_stands") == true) changed.UnionWith(own.Moving);
            var differs = Sheet.Compare(work, own.Fields, changed is null ? its.Here : Only(its.Here, changed), own.Here, states: true);
            if (IsBase(own.E) && Together(its, own)) differs = differs.Without(own.Moving.ToList());
            if (differs.Ok) return null;
            row["fields"] = differs.ToJson(onlyDifferent: true, "link", "ours");
            if (own.Kind is { } kind && Do(kind, "change", Laid(its, own), own.Fields.Where(f => differs.Different.Contains(f.Name)), Note.Call(work, own.E)) is { } todo) row["do"] = todo;
        }
        if (said is not null) row["since"] = new JsonObject { ["link"] = link!.ToJson(true, "was", "now"), ["ours"] = here!.ToJson(true, "was", "now") };
        return row;
    }

    static JsonObject Only(JsonObject values, ICollection<string> names) => new(values.Where(v => names.Contains(v.Key)).Select(v => KeyValuePair.Create(v.Key, v.Value?.DeepClone())));

    /// <summary>A command that makes ours like that. Words instead of a value and what Revit counts itself cannot be asked for, so there may be none.</summary>
    static JsonObject? Do(ElementKind kind, string what, JsonObject values, IEnumerable<Field> fields, string? id)
    {
        var named = fields.Where(f => !f.Computed && !f.IsWords(values[f.Name]) && (f.None || values[f.Name] is not null)).Select(f => f.Name).ToList();
        if (named.Count == 0) return null;
        var args = new JsonObject();
        if (id is not null) args["id"] = id;
        return new() { ["name"] = $"{kind.Name}.{what}", ["args"] = Sheet.Over(args, Only(values, named)) };
    }

    /// <summary>For an axis: on the line of theirs, but from where to where ours is drawn.</summary>
    static JsonObject Laid(Half its, Half own)
    {
        if (its.Line is not Line to || own.Line is not Line now) return its.Here;
        XYZ from = Flat(to.GetEndPoint(0)), way = Flat(to.Direction).Normalize();
        XYZ On(int end) => from + way * (Flat(now.GetEndPoint(end)) - from).DotProduct(way);
        // An axis that has turned across would come to nothing.
        if (On(0).DistanceTo(On(1)) < now.Length / 2) return its.Here;
        var laid = its.Here.DeepClone().AsObject();
        (laid["start_mm"], laid["end_mm"]) = (Plan.Point(On(0)), Plan.Point(On(1)));
        return laid;
    }
}

sealed class LinkCheck : CheckCommand
{
    public override string Name => "check.link";
    public override string Title => "Compare with a Revit link: levels and grids, and of the rest what link.watch monitors: what differs, what is missing, and a ready command that fixes it";
    public override string Synonyms => "compare with architecture, what did the consultant change, check grids against link, check link, check positions, what did the architect change, have grids moved, "
        + "compare with link";
    public override Field[] Fields =>
    [
        new("link", Kind.Text, "Link: file name, id or uid. Not named: all") { Optional = true },
        new("limit", Kind.Number, "How many rows of each kind to return") { Optional = true, Otherwise = 100, Whole = true, Min = 1, Max = 1000 },
    ];

    protected override JsonObject Tell(Work work, Args a)
    {
        var limit = (int)a.Number("limit");
        if (a.Has("link")) return new() { ["links"] = new JsonArray(new Followed(work, Named(work, a), a.Where("link")).Tell(limit)) };
        var links = new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Where(ElementKind.Of("link_revit").Is).Cast<RevitLinkInstance>().ToList();
        if (links.Count == 0) throw new Refusal("not_found", "The file has no Revit links", a.At);
        return new() { ["links"] = new JsonArray(links.Select(l => (JsonNode)(l.GetLinkDocument() is null
            ? new JsonObject { ["link"] = l.Name, ["uid"] = l.UniqueId, ["not_checked"] = "Unloaded, link.reload first" } : new Followed(work, l, a.At).Tell(limit))).ToArray()) };
    }

    public static RevitLinkInstance Named(Work work, Args a) =>
        Links.Instance(work, a.Text("link")) ?? throw new Refusal("not_found", $"Link '{a.Text("link")}' does not exist. There are: {Links.Names(work.Doc)}", a.Where("link"));
}

sealed class WatchLink : EditCommand
{
    public override string Name => "link.watch";
    public override string Group => "links";
    public override string Title => "Monitor a Revit link: remember which of our elements repeat its elements, and accept both sides as they are now. check.link will tell what changes later";
    public override string Synonyms => "monitoring, copy/monitor, copy monitor, copy with monitoring, monitor link";
    public override Field[] Fields =>
    [
        new("link", Kind.Text, "Link: file name, id or uid"),
        new("elements", Kind.List, "Our elements. Not named: all levels and grids that are both there and here")
        {
            Optional = true, Filled = true,
            Item = [One, new("of", Kind.Text, "What it repeats in the link: uid, Revit element id, level or grid name. Not named: whatever is at the same place there") { Optional = true }],
        },
        new("stop", Kind.Bool, "true: stop monitoring the named ones, and if none is named, stop monitoring anything") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        var link = LinkCheck.Named(work, a);
        var followed = new Followed(work, link, a.Where("link"));
        var before = followed.Text;
        var items = a.List("elements").Select(i => (Item: i, Own: Any(edit, i))).ToList();
        if (a.Flag("stop"))
        {
            if (items.FirstOrDefault(i => i.Item.Has("of")) is { Item: { } odd }) throw new Refusal("bad_args", "of is not needed to stop monitoring", odd.Where("of"));
            if (items.Count == 0) edit.Row(new JsonObject { ["link"] = link.Name, ["stopped"] = followed.ForgetAll() });
            foreach (var (_, own) in items) edit.Row(Row(own, null, !followed.Forget(own)));
        }
        else
        {
            var pairs = items.Count > 0 ? items.Select(i => (Own: i.Own, Its: followed.Its(i.Own, i.Item.TextOr("of"), i.Item.Where(i.Item.Has("of") ? "of" : "element")))).ToList()
                : followed.Bases().Pairs.Select(p => (Own: p.Ours.E, Its: p.Theirs.E)).ToList();
            if (pairs.Count == 0) throw new Refusal("not_found", $"Link '{link.Name}' has no level or grid that is also here. check.link will tell what is missing", a.Where("link"));
            foreach (var (own, its) in pairs) edit.Row(Row(own, its, !followed.Follow(own, its)));
        }
        var after = followed.Text;
        if (after != before) edit.Do("Archi: link monitoring", followed.Keep);
        edit.Prove(link.Id, "monitoring", e => { if (e is null || (Followed.TextOf(e) ?? "{}") != after) throw Mismatch("Link monitoring", a.At, "recorded", e is null ? "no link" : "something else is recorded"); });

        JsonObject Row(Element own, Element? its, bool already)
        {
            var row = new JsonObject { ["element"] = Note.Call(work, own), ["name"] = work.Words(own), ["already"] = already };
            if (its is not null) (row["of"], row["theirs"]) = (its.UniqueId, Work.FullName(its));
            return row;
        }
    }
}
