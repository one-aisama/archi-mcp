using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>What the commands of terrain have in common: its outline and the points of its upper surface.</summary>
static class Land
{
    public const string Group = "site";
    public const int MostPoints = 20000;

    public static bool Main(Element e) => e is Toposolid t && t.HostTopoId == ElementId.InvalidElementId;
    public static Toposolid Get(Work work, Args a, string field = "terrain")
    {
        var found = work.Get<Toposolid>(a, field);
        return Main(found) ? found : throw new Refusal("not_supported", "This is a subregion on the terrain, but the terrain itself is needed", a.Where(field));
    }

    /// <summary>The terrain a command names by its id, its uid or its number in Revit.</summary>
    public static Toposolid Asked(Work work, Args a, string field = "terrain")
    {
        var asked = a.Text(field);
        return work.Find(asked, typeof(Toposolid), Main, a.Where(field)) as Toposolid ?? (work.ByNumber(asked) is Toposolid numbered && Main(numbered) ? numbered : null)
            ?? throw new Refusal("not_found", $"There is no terrain '{asked}'", a.Where(field));
    }

    /// <summary>The height, in feet, from which the points of this terrain are counted when nothing raises them.</summary>
    public static double Base(Toposolid t) => ((Level)t.Document.GetElement(t.LevelId)).ProjectElevation + (t.get_Parameter(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0);

    static List<List<Curve>> Drawn(Toposolid t)
    {
        var sketch = t.Document.GetElement(t.SketchId) as Sketch ?? throw new Refusal("not_supported", "This terrain has no boundary sketch");
        return sketch.Profile.Cast<CurveArray>().Select(l => Plan.Chains(l.Cast<Curve>())[0]).ToList();
    }

    /// <summary>Outer outline first, then the holes, arcs as short straight pieces: to tell whether a point is inside.</summary>
    public static List<List<XYZ>> Outlines(Toposolid t) => Drawn(t).Select(l => l.SelectMany(c => c.Tessellate().SkipLast(1)).ToList()).OrderByDescending(Plan.Area).ToList();

    /// <summary>The corners of the outlines.</summary>
    static IEnumerable<XYZ> Ends(Toposolid t) => Drawn(t).SelectMany(l => l.Select(c => c.GetEndPoint(0)));

    /// <summary>The outline and the holes in the form of requests, sides that are arcs too.</summary>
    public static (JsonArray Outline, JsonNode? Holes) Told(Toposolid t)
    {
        var figures = Drawn(t).Select(l => Figure.Drawn(l, Transform.CreateTranslation(-XYZ.BasisZ * l[0].GetEndPoint(0).Z)).Single())
            .OrderByDescending(f => (f.Right - f.Left) * (f.High - f.Low)).ToList();
        var holes = figures.Skip(1).Select(f => (JsonNode)new JsonObject { ["contour_mm"] = f.Json(0) }).ToArray();
        return (figures[0].Json(0), holes.Length > 0 ? new JsonArray(holes) : null);
    }

    public static Field Contour(string title) => new("contour_mm", Kind.Contour, title + ". The third number of a corner means the side to the next one is an arc: the rise of its middle in mm, outward is plus") { Arcs = true, Moves = true };
    public static readonly Field Holes = new("holes", Kind.List, "Holes in the contour itself") { Optional = true, Item = [new("contour_mm", Kind.Contour, "Hole corners [x, y], mm; arcs as in the contour") { Arcs = true }] };

    /// <summary>The asked outline, and after it the holes in it.</summary>
    public static List<Figure> Figures(Args a)
    {
        var outline = Figure.Asked(a, 0);
        var holes = a.List("holes").Select(h => Figure.Asked(h, 0) is var inner && outline.Holds(inner) ? inner : throw new Refusal("bad_args", "The hole goes beyond the contour or touches it", h.Where("contour_mm")));
        return [outline, .. holes];
    }
    public static List<CurveLoop> Asked(Args a) => Figures(a).Select(f => f.Loop()).ToList();

    /// <summary>
    /// What digs a pit in the terrain: the elements whose bodies are taken out of it. Null when Revit itself cannot tell: a slab
    /// joined with the terrain and cutting it breaks its count, and then every such question takes it eight to ten seconds.
    /// </summary>
    public static List<ElementId>? Pits(Toposolid t)
    {
        try { return t.GetIntersectingElementData().Where(d => d.IntersectionType == IntersectionType.Excavate && d.IntersectedElementId == t.Id).Select(d => d.IntersectingElementId).Distinct().ToList(); }
        catch (Autodesk.Revit.Exceptions.InternalException) { return null; }
    }
    public static List<ElementId> Diggers(Toposolid t) => Pits(t) ?? [];
    /// <summary>Whether there is any sense in asking the terrain about a pit dug by this element. Revit counts a pit as a joint too.</summary>
    public static bool MayDig(Toposolid t, Element e) => e is CeilingAndFloor or RoofBase || e is HostObject or FamilyInstance && JoinGeometryUtils.AreElementsJoined(t.Document, t, e);
    /// <summary>The terrains where any of these digs a pit: it is filled when they go, and Revit does not say so.</summary>
    public static List<Toposolid> Dug(Document doc, IReadOnlySet<ElementId> by) =>
        new FilteredElementCollector(doc).OfClass(typeof(Toposolid)).Cast<Toposolid>().Where(t => !by.Contains(t.Id) && by.Select(doc.GetElement).Any(e => MayDig(t, e)) && Diggers(t).Any(by.Contains)).ToList();
    /// <summary>Digs the pits that are not there any more.</summary>
    public static void Dig(Toposolid t, IReadOnlyCollection<ElementId> by)
    {
        if (by.Count == 0) return;
        t.Document.Regenerate();
        foreach (var id in by.Except(Diggers(t)).ToList()) t.ExcavateBy(id);
        t.Document.Regenerate();
    }

    /// <summary>A loop as short straight pieces.</summary>
    public static List<XYZ> Pieces(CurveLoop loop) => loop.SelectMany(c => c.Tessellate().SkipLast(1)).ToList();

    /// <summary>Points of the upper surface and whether each is a corner of an outline. None while nobody has touched it.</summary>
    public static List<(XYZ At, bool Corner)> Points(Toposolid t)
    {
        using var editor = t.GetSlabShapeEditor();
        return editor.IsEnabled
            ? editor.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => (v.Position, v.VertexType == SlabShapeVertexType.Corner)).ToList()
            : Ends(t).Select(p => (new XYZ(p.X, p.Y, Base(t)), true)).ToList();
    }

    /// <summary>Makes the surface anew through these points; one at a corner of the outline lifts that corner.</summary>
    public static void Raise(Toposolid land, ICollection<XYZ> points)
    {
        var low = Base(land);
        using var editor = land.GetSlabShapeEditor();
        if (editor.IsEnabled) editor.ResetSlabShape();
        if (points.Count == 0) return;
        editor.Enable();
        land.Document.Regenerate();
        // The corners first, while there are no thousands of points to look through for each of them.
        var inner = new List<XYZ>();
        foreach (var p in points)
            if (editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v => v.VertexType == SlabShapeVertexType.Corner && Plan.Near(v.Position, p)) is { } corner) editor.ModifySubElement(corner, p.Z - low);
            else inner.Add(p);
        if (inner.Count > 0) editor.AddPoints(inner);
        land.Document.Regenerate();
    }

    public static bool Inside(IReadOnlyList<XYZ> outline, XYZ p)
    {
        bool inside = false;
        for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
        {
            XYZ a = outline[i], b = outline[j];
            if (Plan.Near(a, p) || Plan.On(p, a, b)) return true;
            if (a.Y > p.Y != b.Y > p.Y && p.X < a.X + (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) inside = !inside;
        }
        return inside;
    }

    public static ElementId Type(Work work, Args a) => a.Has("type") ? work.Get<ToposolidType>(a, "type").Id
        : new FilteredElementCollector(work.Doc).OfClass(typeof(ToposolidType)).FirstElementId() is var first && first != ElementId.InvalidElementId ? first
        : throw new Refusal("not_found", "The project has no toposolid type: load it from a template (copy_between, types)", a.At);

    /// <summary>A terrain of the given outline, or of the outline of the points, with its surface through them.</summary>
    public static Toposolid Make(Work work, ElementId type, ElementId level, List<CurveLoop>? loops, IList<XYZ> points, string at)
    {
        if (points.Count > MostPoints) throw new Refusal("bad_args", $"Points: {points.Count}, and Archi puts no more than {MostPoints} into terrain: thin them out", at);
        if (loops is null && points.Count < 3) throw new Refusal("bad_args", "Without a contour the terrain needs three points or more", at);
        if (loops is not null && Pieces(loops[0]) is var rim && points.FirstOrDefault(p => !Inside(rim, p)) is { } outside)
            throw new Refusal("bad_args", $"Point [{Math.Round(outside.X.Mm())}, {Math.Round(outside.Y.Mm())}] lies outside the contour: Revit would silently drop it", at);
        try
        {
            if (loops is null) return Toposolid.Create(work.Doc, points, type, level);
            // Given one or two points together with the outline, Revit drops them without a word, so those are put in afterwards.
            if (points.Count is > 0 and < 3)
            {
                var made = Toposolid.Create(work.Doc, loops, type, level);
                work.Doc.Regenerate();
                Raise(made, points);
                return made;
            }
            return points.Count == 0 ? Toposolid.Create(work.Doc, loops, type, level) : Toposolid.Create(work.Doc, loops, points, type, level);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not build the terrain from these points: {e.Message}", at); }
    }

    /// <summary>Heights of the upper surface above a point of the plan, or null beside the terrain.</summary>
    public static double? Top(IReadOnlyList<Solid> bodies, XYZ p) => Plan.Heights(bodies, p).Cast<double?>().Max();
}

sealed class TerrainKind : ElementKind
{
    static readonly Field Points = new("points", Kind.List, "Top points [x, y, z], mm, z is the model elevation. A new list replaces the old one")
    {
        Optional = true, AnyOrder = true, Item = [Field.Numbers("at_mm", 3, "[x, y, z], mm")],
    };

    public override string Name => "terrain";
    public override string Group => Land.Group;
    public override string Title => "terrain (toposolid) from a contour and points";
    public override string Synonyms => "ground, topography, landscape, toposurface, toposolid, ground around house, "
        + "site terrain, hill, ground surface";
    public override bool Is(Element e) => Land.Main(e);
    public override Field[] Fields =>
    [
        Field.Ref<ToposolidType>("type", "Toposolid type, without it the first in the project") with { Optional = true },
        Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Mm("offset_mm", "Offset from the level: corners that have no point lie at this height") with { Optional = true, Moves = true },
        Land.Contour("Site boundary: corners [x, y] in order, mm. Without it, by the outermost points") with { Optional = true },
        Land.Holes,
        Points,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var land = (Toposolid)e;
        var (outline, holes) = Land.Told(land);
        var level = (Level)work.Doc.GetElement(land.LevelId);
        var (low, asked) = (Land.Base(land), Note.Read(land)?["corners"]?.AsArray() is { } kept ? Plan.Points(kept) : []);
        // A corner that nothing raises is a part of the outline and not a point, unless it was asked for as one.
        var points = Land.Points(land).Where(p => !p.Corner || Math.Abs(p.At.Z - low).Mm() > Sheet.LengthTolerance || asked.Any(q => Plan.Near(q, p.At)))
            .OrderBy(p => p.At.X).ThenBy(p => p.At.Y).Select(p => (JsonNode)new JsonObject { ["at_mm"] = new JsonArray(p.At.X.Mm(), p.At.Y.Mm(), p.At.Z.Mm()) }).ToArray();
        return new()
        {
            ["type"] = work.Doc.GetElement(land.GetTypeId()).UniqueId, ["level"] = level.UniqueId, ["offset_mm"] = (low - level.ProjectElevation).Mm(),
            ["contour_mm"] = outline, ["holes"] = holes, ["points"] = new JsonArray(points),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        if (Land.Diggers((Toposolid)e) is { Count: > 0 } by) values["dug_by"] = new JsonArray(by.Select(i => (JsonNode)work.NameOf(work.Doc.GetElement(i))).ToArray());
    }

    static List<XYZ> Asked(Args a) => a.List("points").Select(p => p.Point3("at_mm")).ToList();

    static void Keep(Toposolid land, List<XYZ> points)
    {
        var low = Land.Base(land);
        Note.Write(land, new() { ["corners"] = Plan.Contour(points.Where(p => Math.Abs(p.Z - low).Mm() <= Sheet.LengthTolerance)) });
    }

    public override Element Create(Work work, Args a)
    {
        var points = Asked(a);
        if (a.Has("holes") && !a.Has("contour_mm")) throw new Refusal("bad_args", "Holes are given together with the contour", a.Where("holes"));
        var offset = a.Has("offset_mm") ? a.Number("offset_mm").Ft() : 0;
        // The offset moves the whole surface, so the points go in that much lower than they are to stand.
        var made = Land.Make(work, Land.Type(work, a), work.Get<Level>(a, "level").Id, a.Has("contour_mm") ? Land.Asked(a) : null, points.Select(p => p - XYZ.BasisZ * offset).ToList(), a.At);
        if (offset != 0) made.get_Parameter(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM).Set(offset);
        work.Stage.Put(made);
        work.Doc.Regenerate();
        Keep(made, points);
        return made;
    }

    /// <summary>A corner that nobody has given a height stays on the level. With the ground beside it far above or below, that is a pit or a peak, most likely not meant.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        if (Asked(a) is not { Count: > 0 } points) return;
        double Far(XYZ p, XYZ q) => Plan.Down(p).DistanceTo(Plan.Down(q));
        var alone = Land.Points((Toposolid)e).Where(p => p.Corner && !points.Any(q => Plan.Near(q, p.At))).Select(p => (p.At, Beside: points.MinBy(q => Far(q, p.At))!))
            .Where(p => Math.Abs(p.Beside.Z - p.At.Z).Mm() > 1000).ToList();
        if (alone.Count > 0)
            work.Say($"Boundary corners without a point of their own stayed at the level elevation: {string.Join(", ", alone.Take(6).Select(p => Facts.Mm(p.At).ToJsonString()))}, while the point nearest to the first one is at {Math.Round(alone[0].Beside.Z.Mm())} mm. If no pit or hump is needed here, give these corners in points too");
    }

    /// <summary>All of it in the terrain itself: made anew, it would lose the pits and what stands on it.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var land = (Toposolid)e;
        if (a.New("type")) land.ChangeTypeId(work.Get<ToposolidType>(a, "type").Id);
        if (!a.AnyNew("contour_mm", "holes", "level", "offset_mm", "points")) return true;
        var diggers = Land.Diggers(land);
        if (a.New("level")) land.Set(BuiltInParameter.LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (a.New("offset_mm")) land.Set(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM, a.Number("offset_mm").Ft(), a.Where("offset_mm"));
        work.Doc.Regenerate();
        if (a.AnyNew("contour_mm", "holes"))
        {
            var figures = Land.Figures(a);
            var lines = figures.Select(f => Land.Pieces(f.Loop())).ToList();
            // Of an area left without ground Revit says only that something could not be split.
            foreach (var area in land.GetSubDivisionIds().Select(work.Doc.GetElement).OfType<Toposolid>())
                if (Land.Outlines(area)[0] is var its && (its.Any(p => !Land.Inside(lines[0], p)) || lines.Skip(1).Any(hole => hole.Any(p => Land.Inside(its, p)) || its.Any(p => Land.Inside(hole, p)))))
                    throw new Refusal("bad_args", $"Subregion '{work.Words(area)}' would be left with no terrain under it. First change it (terrain_area.change) or delete it", a.Where(a.New("contour_mm") ? "contour_mm" : "holes"));
            Cut.Redraw(work, land.SketchId, figures);
            work.Doc.Regenerate();
        }
        var (points, rim) = (Asked(a), Land.Outlines(land)[0]);
        if (points.FirstOrDefault(p => !Land.Inside(rim, p)) is { } outside)
            throw new Refusal("bad_args", $"Point [{Math.Round(outside.X.Mm())}, {Math.Round(outside.Y.Mm())}] lies outside the site boundary. " + (a.Named("points") ? "To widen it, give a new contour_mm"
                : "It comes from the previous terrain: give points without it together with contour_mm"), a.Where(a.Named("points") ? "points" : "contour_mm"));
        // Drawn anew, the outline has let its raised corners down.
        Land.Raise(land, points);
        Keep(land, points);
        Land.Dig(land, diggers);
        return true;
    }
}

/// <summary>A part of the surface with a finish of its own: a road, a lawn, paving.</summary>
sealed class TerrainAreaKind : ElementKind
{
    public override string Name => "terrain_area";
    public override string Group => Land.Group;
    public override string Title => "subregion on terrain: road, lawn, perimeter paving";
    public override string Synonyms => "path, sidewalk, parking, lawn, landscaping, road, perimeter paving, subregion, asphalt, "
        + "yard paving, playground, pavement, driveway";
    public override bool Is(Element e) => e is Toposolid t && t.HostTopoId != ElementId.InvalidElementId;
    public override Field[] Fields =>
    [
        Field.Ref<Toposolid>("terrain", "Terrain the subregion is on", Land.Main) with { Moves = true },
        Land.Contour("Subregion corners [x, y] in order, mm"),
        Land.Holes,
        Field.Mm("thickness_mm", "Layer thickness above the terrain", 1, 10000) with { Optional = true },
        Field.Ref<Material>("material", "Material: asphalt, grass, paving tile; null: none of its own") with { Optional = true, None = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var area = (Toposolid)e;
        var (outline, holes) = Land.Told(area);
        return new()
        {
            ["terrain"] = work.Doc.GetElement(area.HostTopoId).UniqueId, ["contour_mm"] = outline, ["holes"] = holes,
            ["thickness_mm"] = area.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_HEIGHT)?.AsDouble().Mm(),
            ["material"] = work.Doc.GetElement(area.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_MATERIAL)?.AsElementId() ?? ElementId.InvalidElementId)?.UniqueId,
        };
    }

    static void Finish(Work work, Toposolid area, Args a)
    {
        if (a.New("thickness_mm")) area.Set(BuiltInParameter.TOPOSOLID_SUBDIVIDE_HEIGHT, a.Number("thickness_mm").Ft(), a.Where("thickness_mm"));
        if (a.New("material")) area.Set(BuiltInParameter.TOPOSOLID_SUBDIVIDE_MATERIAL, a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId, a.Where("material"));
    }

    public override Element Create(Work work, Args a)
    {
        var host = Land.Get(work, a);
        var loops = Land.Asked(a);
        var rim = Land.Outlines(host)[0];
        if (Land.Pieces(loops[0]).Any(p => !Land.Inside(rim, p))) throw new Refusal("bad_args", "The subregion goes beyond the terrain boundary", a.Where("contour_mm"));
        Toposolid made;
        try { made = host.CreateSubDivision(work.Doc, loops); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not split off this subregion: {e.Message}", a.Where("contour_mm")); }
        work.Stage.Put(made);
        Finish(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("terrain") || a.New("contour_mm") || a.New("holes")) return false;
        Finish(work, (Toposolid)e, a);
        return true;
    }
}

/// <summary>The pad of a building. Revit hosts it only on a topographic surface of earlier versions, not on a toposolid.</summary>
sealed class SitePadKind : ElementKind
{
    public override string Name => "site_pad";
    public override string Group => Land.Group;
    public override string Title => "building pad on a toposurface (on a toposolid use terrain.pad)";
    public override string Synonyms => "building base, building pad, pad under building";
    public override bool Is(Element e) => e is BuildingPad;
    public override Field[] Fields =>
    [
        Field.Ref<BuildingPadType>("type", "Pad type, without it the first one in the project") with { Optional = true },
        Field.Ref<Level>("level", "Level") with { Moves = true },
        Field.Mm("offset_mm", "Offset from the level") with { Optional = true, Moves = true },
        new("contour_mm", Kind.Contour, "Pad corners [x, y] in order, mm") { Moves = true },
        FloorKind.Holes,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var pad = (BuildingPad)e;
        var loops = pad.GetBoundary().Select(l => Plan.Corners(l)).OrderByDescending(Plan.Area).ToList();
        var holes = loops.Skip(1).Select(h => (JsonNode)new JsonObject { ["contour_mm"] = Plan.Contour(h) }).ToArray();
        return new()
        {
            ["type"] = work.Doc.GetElement(pad.GetTypeId()).UniqueId, ["level"] = work.Doc.GetElement(pad.LevelId).UniqueId,
            ["offset_mm"] = pad.get_Parameter(BuiltInParameter.BUILDINGPAD_HEIGHTABOVELEVEL_PARAM)?.AsDouble().Mm(),
            ["contour_mm"] = Plan.Contour(loops[0]), ["holes"] = holes.Length > 0 ? new JsonArray(holes) : null,
        };
    }

    public override Element Create(Work work, Args a)
    {
        var type = a.Has("type") ? work.Get<BuildingPadType>(a, "type").Id : new FilteredElementCollector(work.Doc).OfClass(typeof(BuildingPadType)).FirstElementId();
        if (type == ElementId.InvalidElementId) type = BuildingPadType.CreateDefault(work.Doc).Id;
        BuildingPad made;
        try { made = BuildingPad.Create(work.Doc, type, work.Get<Level>(a, "level").Id, FloorKind.Outlines(a).Select(Plan.Loop).ToList()); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e)
        {
            var toposolids = new FilteredElementCollector(work.Doc).OfClass(typeof(Toposolid)).Any();
            throw new Refusal("not_supported", toposolids ? "Revit places a building pad only on a toposurface of old versions, and this terrain is a toposolid: a level area on it is made by terrain.pad, an excavation by terrain.excavate"
                : $"Revit did not place the pad (it needs a toposurface under it): {e.Message}", a.At);
        }
        work.Stage.Put(made);
        if (a.Has("offset_mm")) made.get_Parameter(BuiltInParameter.BUILDINGPAD_HEIGHTABOVELEVEL_PARAM).Set(a.Number("offset_mm").Ft());
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("level")) return false;
        var pad = (BuildingPad)e;
        if (a.New("type")) pad.ChangeTypeId(work.Get<BuildingPadType>(a, "type").Id);
        if (a.New("contour_mm") || a.New("holes")) pad.SetBoundary(FloorKind.Outlines(a).Select(Plan.Loop).ToList());
        if (a.New("offset_mm")) pad.get_Parameter(BuiltInParameter.BUILDINGPAD_HEIGHTABOVELEVEL_PARAM).Set(a.Number("offset_mm").Ft());
        return true;
    }
}
