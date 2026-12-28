using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>Reinforcement that Revit lays out itself in a slab or a wall and lays again when the concrete changes.</summary>
abstract class RebarSystemKind : ElementKind
{
    public override string Group => "reinforcement";

    protected static readonly Field Slab = Field.Ref<Element>("host", "Slab, structural floor or structural wall", e => e is Floor or Wall) with { Moves = true };

    protected static Element Host(Work work, Args a)
    {
        var host = work.Get<Element>(a, "host");
        return RebarHostData.IsValidHost(host) ? host : throw new Refusal("bad_args", $"'{work.Words(host)}' is not a structural element: Revit places rebar only in structural ones",
            a.Where("host"));
    }

    /// <summary>The only type of its class that the file has, or the one Revit makes when it has none.</summary>
    protected static ElementId TypeOr<T>(Work work, Args a, Func<Document, ElementId> make) where T : ElementType =>
        a.Has("type") ? work.Get<T>(a, "type").Id : new FilteredElementCollector(work.Doc).OfClass(typeof(T)).FirstElementId() is var first
            && first != ElementId.InvalidElementId ? first : make(work.Doc);

    /// <summary>The bars themselves, layer by layer.</summary>
    protected abstract IEnumerable<ElementId> Layers(Element system);
    public override ICollection<ElementId> Remade(Element element) => Layers(element).ToList();

    protected static JsonObject Told(Cage cage) => new()
    {
        ["bars"] = cage.Rows.Sum(r => r.Rods.Count), ["total_m"] = Math.Round(cage.Rows.Sum(r => r.Metres), 2), ["total_kg"] = cage.Kilogrammes is { } kg ? Math.Round(kg, 2) : null,
    };

    protected Cage Cage(Element e, ElementId host) => new(e.Document.GetElement(host), Layers(e).Select(e.Document.GetElement).ToList());

    /// <summary>Where the bars lie is up to Revit: beside a hole, for one, it counts the cover from their axes. That is told and not refused.</summary>
    protected void Measure(Work work, Element e, ElementId host, Args a, Sheet s)
    {
        var cage = Cage(e, host);
        if (cage.Rows.Sum(r => r.Rods.Count) == 0) throw new Refusal("revit_refused", "Not a single bar came out: the area is smaller than the spacing or lies wholly in openings", a.At);
        foreach (var fault in cage.Bare().Take(3)) work.Say($"This is how Revit laid it out. {Archi.Revit.Engine.Cage.Words(work, fault)}");
        foreach (var (name, value) in Told(cage)) s.Add(name, null, value?.DeepClone(), true);
    }

    protected static string? TypeNamed(Document doc, Parameter? p) => p?.AsElementId() is { } id && doc.GetElement(id) is { } found ? found.UniqueId : null;
}

/// <summary>Bars over a whole slab or wall, or over a part of a slab, in up to four layers.</summary>
sealed class RebarAreaKind : RebarSystemKind
{
    /// <summary>The names of a layer: here, in Revit, and in its parameters for a slab and for a wall.</summary>
    static readonly (string Name, AreaReinforcementLayerType Layer, string Slab, string Wall, string Title)[] Nets =
    [
        ("top", AreaReinforcementLayerType.TopOrFrontMajor, "TOP_DIR_1", "FRONT_DIR_1", "Top of a slab or exterior face of a wall, bars along 'along'"),
        ("top_cross", AreaReinforcementLayerType.TopOrFrontMinor, "TOP_DIR_2", "FRONT_DIR_2", "Same place, bars crosswise"),
        ("bottom", AreaReinforcementLayerType.BottomOrBackMajor, "BOTTOM_DIR_1", "BACK_DIR_1", "Bottom of a slab or interior face of a wall, bars along 'along'"),
        ("bottom_cross", AreaReinforcementLayerType.BottomOrBackMinor, "BOTTOM_DIR_2", "BACK_DIR_2", "Same place, bars crosswise"),
    ];

    public override string Name => "rebar_area";
    public override string Title => "area reinforcement of a slab or wall: meshes of bars that Revit lays out itself";
    public override string Synonyms => "reinforcement by area, mesh of individual bars, distribution rebar, area reinforcement";
    public override bool Is(Element e) => e is AreaReinforcement;

    public override Field[] Fields =>
    [
        Slab, Field.Ref<AreaReinforcementType>("type", "Area reinforcement type. If not named: the first in the file") with { Optional = true },
        Field.Way("along", "Where the main bars run: they are nearer the face, the cross bars are inside") with { Moves = true },
        new("contour_mm", Kind.Contour, "Area of the slab: corners [x, y]. null: the whole element; openings are bypassed by themselves") { Optional = true, None = true, Moves = true },
        .. Nets.Select(n => new Field(n.Name, Kind.Group, n.Title + ". null: no layer")
        {
            Optional = true, None = true,
            Item = [Field.Ref<RebarBarType>("type", "Bar type"), Field.Mm("step_mm", "Spacing no more than", 1),
                Field.Ref<RebarHookType>("hook", "Hooks at the ends. null: none") with { Optional = true, None = true }],
        }),
        Field.Mm("top_deeper_mm", "How much deeper than the cover the top layers are") with { Optional = true, Otherwise = 0 },
            Field.Mm("bottom_deeper_mm", "How much deeper the bottom layers are") with { Optional = true, Otherwise = 0 },
    ];

    protected override IEnumerable<ElementId> Layers(Element system) => ((AreaReinforcement)system).GetRebarInSystemIds();

    static Parameter? Of(AreaReinforcement area, string what, (string Name, AreaReinforcementLayerType Layer, string Slab, string Wall, string Title) net) =>
        area.get_Parameter(Enum.Parse<BuiltInParameter>($"REBAR_SYSTEM_{what}_{(area.Document.GetElement(area.GetHostId()) is Wall ? net.Wall : net.Slab)}"));

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, area) = (e.Document, (AreaReinforcement)e);
        var edges = area.GetBoundaryCurveIds().Select(doc.GetElement).Cast<CurveElement>().Select(c => c.GeometryCurve).ToList();
        var o = new JsonObject
        {
            ["host"] = doc.GetElement(area.GetHostId())?.UniqueId, ["type"] = doc.GetElement(area.GetTypeId()).UniqueId,
                ["along"] = new JsonArray(Wire.Tidy(area.Direction.X), Wire.Tidy(area.Direction.Y), Wire.Tidy(area.Direction.Z)),
            ["contour_mm"] = edges.Count == 0 ? null : doc.GetElement(area.GetHostId()) is Wall ? "part of a wall" : edges.Any(c => c is not Line) ? "part with arcs"
                : Plan.Chains(edges) is [var only] ? Plan.Contour(Plan.Turns(only.Select(c => Plan.Down(c.GetEndPoint(0))))) : "part of several contours",
        };
        var fixedNumber = area.get_Parameter(BuiltInParameter.REBAR_SYSTEM_LAYOUT_RULE)?.AsInteger() == (int)RebarLayoutRule.FixedNumber;
        foreach (var net in Nets)
            o[net.Name] = !area.IsLayerActive(net.Layer) ? null : new JsonObject
            {
                ["type"] = TypeNamed(doc, Of(area, "BAR_TYPE", net)), ["step_mm"] = fixedNumber ? "not the spacing but the number of bars is set" : Of(area, "SPACING", net)?.AsDouble().Mm(),
                    ["hook"] = TypeNamed(doc, Of(area, "HOOK_TYPE", net)),
            };
        (o["top_deeper_mm"], o["bottom_deeper_mm"]) = (area.AdditionalTopCoverOffset.Mm(), area.AdditionalBottomCoverOffset.Mm());
        return o;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        foreach (var (name, value) in Told(Cage(e, ((AreaReinforcement)e).GetHostId()))) values[name] = value?.DeepClone();
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, host) = (work.Doc, Host(work, a));
        if (Nets.All(n => !a.Has(n.Name))) throw new Refusal("bad_args", "Not a single layer is named: top, top_cross, bottom, bottom_cross", a.At);
        if (a.Has("contour_mm") && host is Wall) throw new Refusal("not_supported", "Archi does not place area reinforcement on part of a wall: only on the whole wall. A part is reinforced with rebar sets (rebar)",
            a.Where("contour_mm"));
        var along = a.Numbers("along") is var p ? new XYZ(p[0], p[1], p[2]) : null;
        var across = host is Wall wall ? wall.Orientation : XYZ.BasisZ;
        if (along!.GetLength() < 1e-6 || Math.Abs(along.Normalize().DotProduct(across)) > 1e-4) throw new Refusal("bad_args",
            host is Wall ? "The bars run in the plane of the wall: up [0, 0, 1] or along it" : "The bars of a slab run horizontally: the z of the direction is zero", a.Where("along"));
        var first = work.Get<RebarBarType>(a.Group(Nets.First(n => a.Has(n.Name)).Name)!, "type").Id;
        var type = TypeOr<AreaReinforcementType>(work, a, AreaReinforcementType.CreateDefaultAreaReinforcementType);
        AreaReinforcement made;
        if (a.Has("contour_mm"))
        {
            var corners = Plan.Outline(a, host.get_BoundingBox(null).Max.Z);
            made = AreaReinforcement.Create(doc, host, corners.Select((c, i) => (Curve)Line.CreateBound(c, corners[(i + 1) % corners.Length])).ToList(), along.Normalize(), type, first,
                ElementId.InvalidElementId);
        }
        else made = AreaReinforcement.Create(doc, host, along.Normalize(), type, first, ElementId.InvalidElementId);
        work.Stage.Put(made, host);
        doc.Regenerate();
        Fill(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("host", "along", "contour_mm")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<AreaReinforcementType>(a, "type").Id);
        Fill(work, (AreaReinforcement)e, a);
        return true;
    }

    static void Fill(Work work, AreaReinforcement area, Args a)
    {
        if (Nets.All(n => !a.Has(n.Name))) throw new Refusal("bad_args", "This way no layer is left. To remove reinforcement there is element.delete", a.At);
        // A layer cannot be the last one to go out, so those that stay come first.
        foreach (var net in Nets.OrderByDescending(n => a.Has(n.Name)))
        {
            var layer = a.Group(net.Name);
            if (area.IsLayerActive(net.Layer) != layer is not null) area.SetLayerActive(layer is not null, net.Layer);
            if (layer is null) continue;
            Of(area, "BAR_TYPE", net)!.Set(work.Get<RebarBarType>(layer, "type").Id);
            Of(area, "SPACING", net)!.Set(layer.Number("step_mm").Ft());
            Of(area, "HOOK_TYPE", net)!.Set(layer.Has("hook") ? work.Get<RebarHookType>(layer, "hook").Id : ElementId.InvalidElementId);
        }
        (area.AdditionalTopCoverOffset, area.AdditionalBottomCoverOffset) = (a.Number("top_deeper_mm").Ft(), a.Number("bottom_deeper_mm").Ft());
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) => Measure(work, e, ((AreaReinforcement)e).GetHostId(), a, s);
}

/// <summary>Equal bars that start at a line on a slab and go off to one side of it: over a support, along an edge.</summary>
sealed class RebarPathKind : RebarSystemKind
{
    static readonly (string, int)[] Faces = [("top", 0), ("bottom", 1)];

    public override string Name => "rebar_path";
    public override string Title => "path reinforcement of a slab: identical bars that start on a line and go from it to one side";
    public override string Synonyms => "reinforcement by path, rebar over supports, top reinforcement over a support, rebar along a wall, path reinforcement, top bars at support";
    public override bool Is(Element e) => e is PathReinforcement;

    static Field[] Bar =>
    [
        Field.Ref<RebarBarType>("type", "Bar type"), Field.Mm("length_mm", "Length without hooks", 1),
        Field.Ref<RebarHookType>("start_hook", "Hook at the line. null: none") with { Optional = true, None = true },
            Field.Ref<RebarHookType>("end_hook", "Hook at the far end. null: none") with { Optional = true, None = true },
    ];

    public override Field[] Fields =>
    [
        Slab with { Title = "Slab or structural floor: id or name", Fits = e => e is Floor },
            Field.Ref<PathReinforcementType>("type", "Path reinforcement type. If not named: the first in the file") with { Optional = true },
        new("line_mm", Kind.Contour, "Line from which the bars go to the left, looking along it from above: points [x, y]") { Open = true, Ordered = true, Moves = true },
        new("face", Kind.Choice, "At which face they lie: top, bottom") { Options = Faces.Keys(), Optional = true, Otherwise = "top" },
        Field.Mm("step_mm", "Spacing no more than", 1), new("bar", Kind.Group, "Bar") { Item = Bar },
        new("between", Kind.Group, "Other bars alternating with the first. null: all the same") { Optional = true, None = true,
            Item = [.. Bar, Field.Mm("shift_mm", "How far they are offset from the line") with { Optional = true, Otherwise = 0 }] },
        Field.Mm("deeper_mm", "How much deeper than the cover") with { Optional = true, Otherwise = 0 },
    ];

    protected override IEnumerable<ElementId> Layers(Element system) => ((PathReinforcement)system).GetRebarInSystemIds();

    static Parameter Of(PathReinforcement path, BuiltInParameter what) => path.get_Parameter(what);

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, path) = (e.Document, (PathReinforcement)e);
        JsonObject Told(int n) => new()
        {
            ["type"] = TypeNamed(doc, Of(path, n == 1 ? BuiltInParameter.PATH_REIN_TYPE_1 : BuiltInParameter.PATH_REIN_TYPE_2)),
                ["length_mm"] = Of(path, n == 1 ? BuiltInParameter.PATH_REIN_LENGTH_1 : BuiltInParameter.PATH_REIN_LENGTH_2).AsDouble().Mm(),
            ["start_hook"] = TypeNamed(doc, Of(path, n == 1 ? BuiltInParameter.PATH_REIN_HOOK_TYPE_1 : BuiltInParameter.PATH_REIN_HOOK_TYPE_2)),
                ["end_hook"] = TypeNamed(doc, Of(path, n == 1 ? BuiltInParameter.PATH_REIN_END_HOOK_TYPE_1 : BuiltInParameter.PATH_REIN_END_HOOK_TYPE_2)),
        };
        JsonObject? between = null;
        if (path.IsAlternatingLayerEnabled())
        {
            between = Told(2);
            between["shift_mm"] = Of(path, BuiltInParameter.PATH_REIN_ALT_OFFSET).AsDouble().Mm();
        }
        return new()
        {
            ["host"] = doc.GetElement(path.GetHostId())?.UniqueId, ["type"] = doc.GetElement(path.GetTypeId()).UniqueId,
                ["line_mm"] = doc.GetElement(path.GetHostId()) is Wall ? "on a wall" : Line(path),
            ["face"] = Faces.Key(Of(path, BuiltInParameter.PATH_REIN_FACE_SLAB)?.AsInteger() ?? 0),
            ["step_mm"] = Of(path, BuiltInParameter.REBAR_SYSTEM_LAYOUT_RULE)?.AsInteger() == (int)RebarLayoutRule.FixedNumber ? "not the spacing but the number of bars is set"
                : Of(path, BuiltInParameter.PATH_REIN_SPACING).AsDouble().Mm(),
            ["bar"] = Told(1), ["between"] = between, ["deeper_mm"] = path.AdditionalOffset.Mm(),
        };
    }

    /// <summary>The line in the direction that has the bars on its left.</summary>
    static JsonNode Line(PathReinforcement path)
    {
        var edges = path.GetCurveElementIds().Select(path.Document.GetElement).Cast<CurveElement>().Select(c => c.GeometryCurve).ToList();
        if (edges.Any(c => c is not Autodesk.Revit.DB.Line)) return "line with arcs";
        var points = new List<XYZ> { edges[0].GetEndPoint(0), edges[0].GetEndPoint(1) };
        // They come in any order and direction.
        for (var rest = edges.Skip(1).ToList(); rest.Count > 0;)
        {
            var next = rest.FirstOrDefault(c => new[] { 0, 1 }.Any(i => Plan.Near(c.GetEndPoint(i), points[^1]) || Plan.Near(c.GetEndPoint(i), points[0])));
            if (next is null) return "the line is of separate pieces";
            rest.Remove(next);
            var (a, b) = (next.GetEndPoint(0), next.GetEndPoint(1));
            if (Plan.Near(a, points[^1])) points.Add(b); else if (Plan.Near(b, points[^1])) points.Add(a); else if (Plan.Near(a, points[0])) points.Insert(0, b); else points.Insert(0, a);
        }
        var bar = path.GetRebarInSystemIds().Select(path.Document.GetElement).Cast<RebarInSystem>().SelectMany(Rod.In).FirstOrDefault();
        if (bar is not null)
        {
            Spot from = points[0], to = points[1], middle = (bar.Axis[0] + bar.Axis[^1]) * 0.5;
            // A bar of a line with a turn belongs to one of its stretches, so the nearest one is asked.
            var (a, b) = points.Zip(points.Skip(1)).MinBy(p => Spot.Between(p.First, p.Second, middle, middle));
            if (((Spot)(b - a)).Cross(middle - (Spot)a).Z < 0) points.Reverse();
        }
        return Plan.Contour(points.Select(Plan.Down));
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        foreach (var (name, value) in Told(Cage(e, ((PathReinforcement)e).GetHostId()))) values[name] = value?.DeepClone();
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, host) = (work.Doc, Host(work, a));
        var z = host.get_BoundingBox(null).Max.Z;
        var points = a.Rows("line_mm").Select(p => new XYZ(p[0].Ft(), p[1].Ft(), z)).ToArray();
        for (int i = 1; i < points.Length; i++) if (points[i].DistanceTo(points[i - 1]).Mm() < 1) throw new Refusal("bad_args", $"Points {i} and {i + 1} coincide", a.Where("line_mm"));
        var bar = a.Group("bar")!;
        ElementId Hook(string name) => bar.Has(name) ? work.Get<RebarHookType>(bar, name).Id : ElementId.InvalidElementId;
        var made = PathReinforcement.Create(doc, host, points.Skip(1).Select((p, i) => (Curve)Autodesk.Revit.DB.Line.CreateBound(points[i], p)).ToList(), true,
            TypeOr<PathReinforcementType>(work, a, PathReinforcementType.CreateDefaultPathReinforcementType), work.Get<RebarBarType>(bar, "type").Id, Hook("start_hook"), Hook("end_hook"));
        work.Stage.Put(made, host);
        doc.Regenerate();
        Fill(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("host", "line_mm")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<PathReinforcementType>(a, "type").Id);
        Fill(work, (PathReinforcement)e, a);
        return true;
    }

    static void Fill(Work work, PathReinforcement path, Args a)
    {
        void Put(BuiltInParameter what, object value)
        {
            var p = Of(path, what);
            // Of a kind that is not used now Revit keeps the parameter but lets nobody write it.
            if (p is null || !p.Take(value)) throw new Refusal("revit_refused", $"Revit does not allow setting '{p?.Definition.Name ?? what.ToString()}' on this reinforcement", a.At);
        }
        var between = a.Group("between");
        Put(BuiltInParameter.PATH_REIN_FACE_SLAB, Faces.Of(a.Text("face")));
        Put(BuiltInParameter.PATH_REIN_SPACING, a.Number("step_mm").Ft());
        Put(BuiltInParameter.PATH_REIN_ALTERNATING, between is null ? 0 : 1);
        path.Document.Regenerate();
        foreach (var (n, bar) in new[] { (1, a.Group("bar")), (2, between) })
        {
            if (bar is null) continue;
            Put(n == 1 ? BuiltInParameter.PATH_REIN_TYPE_1 : BuiltInParameter.PATH_REIN_TYPE_2, work.Get<RebarBarType>(bar, "type").Id);
            Put(n == 1 ? BuiltInParameter.PATH_REIN_LENGTH_1 : BuiltInParameter.PATH_REIN_LENGTH_2, bar.Number("length_mm").Ft());
            Put(n == 1 ? BuiltInParameter.PATH_REIN_HOOK_TYPE_1 : BuiltInParameter.PATH_REIN_HOOK_TYPE_2,
                bar.Has("start_hook") ? work.Get<RebarHookType>(bar, "start_hook").Id : ElementId.InvalidElementId);
            Put(n == 1 ? BuiltInParameter.PATH_REIN_END_HOOK_TYPE_1 : BuiltInParameter.PATH_REIN_END_HOOK_TYPE_2,
                bar.Has("end_hook") ? work.Get<RebarHookType>(bar, "end_hook").Id : ElementId.InvalidElementId);
        }
        if (between is not null) Put(BuiltInParameter.PATH_REIN_ALT_OFFSET, between.Number("shift_mm").Ft());
        path.AdditionalOffset = a.Number("deeper_mm").Ft();
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) => Measure(work, e, ((PathReinforcement)e).GetHostId(), a, s);
}
