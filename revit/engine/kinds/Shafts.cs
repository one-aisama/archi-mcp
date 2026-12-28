using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class ShaftKind : ElementKind
{
    static readonly Ends Ends = new(BuiltInParameter.WALL_BASE_CONSTRAINT, BuiltInParameter.WALL_BASE_OFFSET, BuiltInParameter.WALL_HEIGHT_TYPE, BuiltInParameter.WALL_TOP_OFFSET);

    public override string Name => "shaft";
    public override string Group => "stairs";
    public override string Title => "shaft: an opening through all floors, ceilings and roofs between two heights. A slab whose top is at the bottom level stays intact";
    public override string Synonyms => "elevator shaft, lift, vent shaft, riser shaft, opening through all floors, shaft opening, through opening, "
        + "pipe chase, smoke exhaust shaft, garbage chute, shaft";
    public override bool Is(Element e) => e is Opening { Host: null } && e.Category?.BuiltInCategory == BuiltInCategory.OST_ShaftOpening;
    public override Field[] Fields => [.. Ends.Fields("shaft"), new("contour_mm", Kind.Contour, "Shaft corners [x, y] in order, mm. " + Figure.Arcs) { Moves = true, Arcs = true }];

    public override JsonObject Read(Work work, Element e)
    {
        var shape = Cut.Shape((Opening)e) is { } figure ? figure.Json(0) : (JsonNode)"the shaft is not made of straight sides and arcs";
        return Ends.Read(e, e.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble(), new() { ["contour_mm"] = shape });
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        JsonArray Names(IEnumerable<Element> slabs) => new(slabs.Select(s => (JsonNode)work.NameOf(s)).ToArray());
        var (cut, whole) = Passes((Opening)e);
        (values["cuts"], values["leaves_whole"]) = (Names(cut), Names(whole));
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, Ends.Level, Ends.Bottom, Ends.TopLevel, Ends.Top, BuiltInParameter.WALL_USER_HEIGHT_PARAM];

    public override Element Create(Work work, Args a)
    {
        var (low, high) = Ends.Any(work, a);
        var shaft = work.Stage.Put(work.Doc.Create.NewOpening(low, high, Plan.Array(Figure.Asked(a, 0).Sides)));
        Stretch(work, shaft, a);
        return shaft;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("contour_mm")) Cut.Redraw(work, ((Opening)e).SketchId, [Figure.Asked(a, 0)]);
        Stretch(work, e, a);
        return true;
    }

    static void Stretch(Work work, Element shaft, Args a)
    {
        var height = shaft.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
        Ends.Put(work, shaft, a, height.AsDouble(), h => height.Set(h));
    }

    /// <summary>What it really cuts, looked at from the slabs.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (cut, whole) = Passes((Opening)e);
        foreach (var slab in cut) s.Add($"cuts[{work.NameOf(slab)}]", null, slab.Category.Name, true);
        if (cut.Count == 0) work.Say("The shaft cut nothing: between its bottom and top there are no floors, ceilings or roofs inside the contour");
        foreach (var slab in whole) work.Say($"The shaft passes through '{work.Words(slab)}' but did not cut it");
    }

    /// <summary>The slabs it has cut, and those that stand in its way whole.</summary>
    static (List<Element> Cut, List<Element> Whole) Passes(Opening shaft)
    {
        var box = shaft.get_BoundingBox(null);
        var there = new FilteredElementCollector(shaft.Document).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Roofs]))
            .WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(new Outline(box.Min, box.Max))).ToList();
        var cut = there.Where(slab => Cut.Makers(slab).Contains(shaft.Id)).ToList();
        var inside = Cut.Inside(shaft);
        // A slab that only touches one of its ends is not in its way.
        return (cut, there.Except(cut).Where(slab => inside.Any(p => Plan.Heights(slab, p, box.Min.Z + 1.0.Ft(), box.Max.Z - 1.0.Ft()).Any())).ToList());
    }
}

class RoofOpeningKind : ElementKind
{
    public override string Name => "roof_opening";
    public override string Group => "roofs";
    public override string Title => "opening in a roof by contour, with vertical sides";
    public override string Synonyms => "hole in a roof, roof opening, roof hatch, penetration through roofing, window in a roof, skylight, dormer window";
    public override bool Is(Element e) => e is Opening { Host: RoofBase } && !DormerKind.Marked(e);
    public override Field[] Fields => [Field.Ref<RoofBase>("roof", "Roof") with { Moves = true }, new("contour_mm", Kind.Contour, "Opening corners in plan [x, y] in order, mm. " + Figure.Arcs) { Moves = true, Arcs = true }];

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["roof"] = ((Opening)e).Host.UniqueId,
        ["contour_mm"] = Cut.Shape((Opening)e) is { } figure ? figure.Json(0) : "the opening is not made of straight sides and arcs",
    };

    public override Element Create(Work work, Args a)
    {
        var outline = Figure.Asked(a, 0);
        return Pierce(work, work.Get<RoofBase>(a, "roof"), outline, a, "contour_mm");
    }

    /// <param name="named">What the outline comes from.</param>
    protected static Opening Pierce(Work work, RoofBase roof, Figure outline, Args a, string named)
    {
        if (roof is ExtrusionRoof) throw new Refusal("not_supported", "Revit does not let programs cut an opening in a roof by extrusion. A shaft cuts it: shaft.create", a.Where("roof"));
        if (outline.Beside(0).Concat(outline.Corners).Any(p => !Plan.Heights(roof, p).Any()))
            throw new Refusal("bad_args", "The opening must lie entirely on the roof and not run into other openings", a.Where(named));
        return work.Doc.Create.NewOpening(roof, Plan.Array(outline.Sides), false);
    }

    /// <summary>Revit does not let the sketch of such an opening be edited, unlike that of a shaft. So it is made again.</summary>
    public override bool Change(Work work, Element e, Args a) => false;

    protected override bool Cuts(Work work, Element e)
    {
        var opening = (Opening)e;
        return Cut.Makers(opening.Host).Contains(e.Id) && !Cut.Inside(opening).Any(p => Plan.Heights(opening.Host, p).Any());
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) { var through = Works(work, e); s.Add("cut_through", true, through, through); }
}

/// <summary>An opening drawn by its outline, and what it leaves of the slab around it.</summary>
static class Cut
{
    /// <summary>Draws other outlines in the sketch of an element itself, so that it stays the same element.</summary>
    public static void Redraw(Work work, ElementId of, IEnumerable<Figure> outlines)
    {
        var sketch = (Sketch)work.Doc.GetElement(of);
        // Its plane goes to another level only when the step so far is kept, so the height is asked for while the lines are drawn.
        work.Transact.Redraw(sketch, outlines.SelectMany(o => o.On(Transform.CreateTranslation(XYZ.BasisZ * sketch.SketchPlane.GetPlane().Origin.Z))));
    }

    /// <summary>What is drawn, seen from above. Null when some sides are neither straight nor arcs.</summary>
    /// <param name="way">Where every point of it goes first.</param>
    public static Figure? Shape(Opening opening, Func<XYZ, XYZ>? way = null)
    {
        try { return Figure.Drawn(opening.BoundaryCurves.Cast<Curve>().Select(c => Plan.Flat(c, way)), Transform.Identity) is [var only] ? only : null; }
        catch (Refusal) { return null; }
    }

    /// <summary>The corners in order, or null when some sides are not straight.</summary>
    public static List<XYZ>? Corners(Opening opening) => Shape(opening) is { HasArcs: false } shape ? shape.Corners : null;

    /// <summary>
    /// The outline of a slab and then its holes as they are drawn in it. Null when no shaft and no opening goes through, nothing goes
    /// along its edges and nothing joined to it cuts it: then all of them are its own. An extruded roof has no outline drawn.
    /// </summary>
    public static List<Figure>? Drawn(Element slab) => slab is ExtrusionRoof || !Joints.Under(slab) && !Makers(slab).Any(i => slab.Document.GetElement(i) is Opening or HostedSweep) ? null
        : slab.GetDependentElements(new ElementClassFilter(typeof(Sketch))).Select(slab.Document.GetElement).Cast<Sketch>().First(s => s.OwnerId == slab.Id)
            .Profile.Cast<CurveArray>().SelectMany(l => Figure.Drawn(l.Cast<Curve>().Select(c => Plan.Flat(c)), Transform.Identity)).OrderByDescending(f => f.Area).ToList();

    /// <summary>The outline of a slab and then all holes in it, those of openings and shafts too, whatever beams and columns that are joined to it have cut out.</summary>
    public static List<Figure> Whole(HostObject host, Slab slab, IReadOnlyList<PlanarFace> side) => !Joints.Under(host) ? Plan.Shapes(side)
        : [.. Drawn(host) ?? Plan.Shapes(side), .. Makers(host).Select(host.Document.GetElement).OfType<Opening>().Select(o => slab.Through(o, side))];

    /// <summary>The elements whose edges or holes this one follows: Revit knows what has made every face, and of an opening it names the sketch.</summary>
    public static HashSet<ElementId> Makers(Element slab) => Plan.Bodies(slab).SelectMany(b => b.Faces.Cast<Face>()).SelectMany(f => slab.GetGeneratingElementIds(f)).Distinct()
        .Select(i => slab.Document.GetElement(i) is Sketch drawn ? drawn.OwnerId : i).Where(i => i != slab.Id).ToHashSet();

    /// <summary>Places in the opening, 1 mm from the middle of every side.</summary>
    public static List<XYZ> Inside(Opening opening) => Shape(opening)?.Beside(1).ToList() ?? [];
}
