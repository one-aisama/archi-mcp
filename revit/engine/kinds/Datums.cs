using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class ArcGridKind : ElementKind
{
    public override string Name => "arc_grid";
    public override string Group => "grids and levels";
    public override string Title => "arc grid line";
    public override string Synonyms => "round grid, radial grid, arc grid, curved grid line, circular axis";
    public override Type UniqueByName => typeof(Grid);
    public override BuiltInParameter[] Covers => [BuiltInParameter.DATUM_TEXT];
    public override BuiltInParameter[] Carries => [BuiltInParameter.ELEM_TYPE_PARAM];
    public override bool Is(Element e) => e is Grid { Curve: Arc };
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Grid line name"), new("ends_mm", Kind.Contour, "Two ends of the arc [[x, y], [x, y]], mm, in any order") { Open = true, Moves = true },
        new("mid_mm", Kind.Point, "Any point of the arc between the ends [x, y], mm; the middle is read") { OnArc = "ends_mm", Moves = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var arc = ((Grid)e).Curve;
        return new() { ["name"] = e.Name, ["ends_mm"] = Plan.Contour([arc.GetEndPoint(0), arc.GetEndPoint(1)]), ["mid_mm"] = Plan.Point(arc.Evaluate(0.5, true)) };
    }

    public override Element Create(Work work, Args a)
    {
        var ends = a.Corners("ends_mm");
        if (ends.Length != 2) throw new Refusal("bad_args", "An arc has two ends", a.Where("ends_mm"));
        XYZ start = ends[0], mid = Plan.At(a.Point("mid_mm")), end = ends[1];
        if (start.DistanceTo(end).Mm() < 1 || (mid - start).CrossProduct(end - start).GetLength() / start.DistanceTo(end) < 1.0.Ft())
            throw new Refusal("bad_args", "Three points do not make an arc: they are collinear or coincide", a.Where("mid_mm"));
        var grid = Grid.Create(work.Doc, Arc.Create(start, end, mid));
        Rename(grid, a);
        return grid;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("ends_mm", "mid_mm")) return false;
        Rename(e, a);
        return true;
    }
}

sealed class BrokenGridKind : ElementKind
{
    public override string Name => "broken_grid";
    public override string Group => "grids and levels";
    public override string Title => "multi-segment grid line";
    public override string Synonyms => "grid with a jog, broken grid, multi-segment grid, bent grid line, kinked axis";
    public override Type UniqueByName => typeof(MultiSegmentGrid);
    public override bool Is(Element e) => e is MultiSegmentGrid;
    /// <summary>Its straight segments are grids of their own, but a person sees one axis.</summary>
    public override bool Owns(Element element, Element part) => ((MultiSegmentGrid)element).GetGridIds().Contains(part.Id);
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Grid line name"), new("points_mm", Kind.Contour, "Vertices of the polyline in order [[x, y], …], mm") { Open = true, Moves = true },
        Field.Ref<GridType>("type", "Grid type, without it the project default") with { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var sides = ((MultiSegmentGrid)e).GetGridIds().Select(i => ((Grid)work.Doc.GetElement(i)).Curve).ToList();
        // Revit promises neither the order of the segments nor which way each of them goes: they are chained end to end.
        static bool Meets(Curve c, XYZ p) => Plan.Near(c.GetEndPoint(0), p) || Plan.Near(c.GetEndPoint(1), p);
        var ends = sides.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
        var chain = new List<XYZ> { ends.FirstOrDefault(p => sides.Count(c => Meets(c, p)) == 1) ?? ends[0] };
        var (rest, way) = (sides.ToList(), new List<string>());
        string At(XYZ p) => Plan.Point(p).ToJsonString();
        while (rest.FirstOrDefault(c => Meets(c, chain[^1])) is { } next)
        {
            chain.Add(Plan.Near(next.GetEndPoint(0), chain[^1]) ? next.GetEndPoint(1) : next.GetEndPoint(0));
            way.Add(next is Line ? $"straight {At(chain[^2])} – {At(chain[^1])}" : $"arc {At(chain[^2])} – {At(chain[^1])} through {At(next.Evaluate(0.5, true))}");
            rest.Remove(next);
        }
        return new()
        {
            ["name"] = e.Name, ["type"] = work.Doc.GetElement(e.GetTypeId())?.UniqueId,
            ["points_mm"] = rest.Count == 0 && sides.All(c => c is Line) ? Plan.Contour(chain) : $"not only straight segments, vertices cannot describe it: {string.Join("; ", way)}{(rest.Count > 0 ? $"; and separate pieces besides: {rest.Count}" : "")}",
        };
    }

    public override Element Create(Work work, Args a)
    {
        var points = a.Corners("points_mm");
        if (points.Length < 3) throw new Refusal("bad_args", "A multi-segment grid line needs three vertices or more; a straight one is created by grid.create", a.Where("points_mm"));
        var usual = work.Doc.GetDefaultElementTypeId(ElementTypeGroup.GridType);
        var type = a.Has("type") ? work.Get<GridType>(a, "type").Id : usual != ElementId.InvalidElementId ? usual : new FilteredElementCollector(work.Doc).OfClass(typeof(GridType)).FirstElementId();
        var loop = new CurveLoop();
        for (var i = 1; i < points.Length; i++)
        {
            if (points[i - 1].DistanceTo(points[i]).Mm() < 1) throw new Refusal("bad_args", $"Vertices {i} and {i + 1} coincide", a.Where("points_mm"));
            loop.Append(Line.CreateBound(points[i - 1], points[i]));
        }
        var plane = SketchPlane.Create(work.Doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
        var made = work.Doc.GetElement(MultiSegmentGrid.Create(work.Doc, type, loop, plane.Id));
        Rename(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("points_mm")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<GridType>(a, "type").Id);
        Rename(e, a);
        return true;
    }
}

sealed class ReferencePlaneKind : ElementKind
{
    public override string Name => "reference_plane";
    public override string Group => "grids and levels";
    public override string Title => "reference plane";
    public override string Synonyms => "construction plane, work plane, reference plane, ref plane, datum plane";
    public override bool Is(Element e) => e is ReferencePlane;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Plane name") { Optional = true },
        new("start_mm", Kind.Point, "Start of the trace in plan [x, y], mm") { Moves = true }, new("end_mm", Kind.Point, "End of the trace [x, y], mm") { Moves = true },
        Field.Mm("height_mm", "Elevation of a horizontal plane. Without it the plane is vertical and passes through the trace") with { Optional = true, Moves = true },
    ];

    /// <summary>The name a person gave, or null: an unnamed plane answers Name with the name of its category.</summary>
    static string? Given(Element plane) => plane.get_Parameter(BuiltInParameter.DATUM_TEXT)?.AsString() is { Length: > 0 } name ? name : null;

    public override Element? Twin(Work work, Args a) => a.Has("name") ? new FilteredElementCollector(work.Doc).OfClass(typeof(ReferencePlane)).FirstOrDefault(p => Given(p) is { } name && Work.Same(name, a.Text("name"))) : null;

    public override JsonObject Read(Work work, Element e)
    {
        var plane = (ReferencePlane)e;
        var (normal, level) = (plane.Normal, Math.Abs(plane.Normal.Z) > 1 - 1e-9);
        var (start, end) = (plane.BubbleEnd, plane.FreeEnd);
        // A plane drawn upright in an elevation is a point on the plan: a metre of its trace either way tells the same plane.
        if (!level && new XYZ(end.X - start.X, end.Y - start.Y, 0).GetLength().Mm() < 1)
            (start, end) = (start - XYZ.BasisZ.CrossProduct(normal).Normalize() * 1000.0.Ft(), start + XYZ.BasisZ.CrossProduct(normal).Normalize() * 1000.0.Ft());
        return new()
        {
            ["name"] = Given(plane), ["start_mm"] = Plan.Point(start), ["end_mm"] = Plan.Point(end),
            ["height_mm"] = level ? plane.BubbleEnd.Z.Mm() : Math.Abs(normal.Z) < 1e-9 ? null : "sloped",
        };
    }

    public override Element Create(Work work, Args a)
    {
        var z = a.Has("height_mm") ? a.Number("height_mm").Ft() : 0;
        XYZ start = Plan.At(a.Point("start_mm"), z), end = Plan.At(a.Point("end_mm"), z);
        if (start.DistanceTo(end).Mm() < 1) throw new Refusal("bad_args", "The start and end coincide", a.Where("end_mm"));
        var view = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
            ?? throw new Refusal("not_found", "The file has no floor plan, and the plane is drawn on one", a.At);
        var across = a.Has("height_mm") ? XYZ.BasisZ.CrossProduct(end - start).Normalize() : XYZ.BasisZ;
        var plane = work.Doc.Create.NewReferencePlane(start, end, across, view);
        if (a.Has("name")) Rename(plane, a);
        return work.Stage.Put(plane);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("start_mm", "end_mm", "height_mm")) return false;
        if (a.New("name")) Rename(e, a);
        return true;
    }
}

sealed class PhaseFilterKind : ElementKind
{
    static readonly (string Key, PhaseStatusPresentation Value)[] Shown =
        [("hidden", PhaseStatusPresentation.DontShow), ("by_category", PhaseStatusPresentation.ShowByCategory), ("overridden", PhaseStatusPresentation.ShowOverriden)];
    static readonly (string Field, ElementOnPhaseStatus Status, string Title)[] Statuses =
        [("new", ElementOnPhaseStatus.New, "New"), ("existing", ElementOnPhaseStatus.Existing, "Existing"), ("demolished", ElementOnPhaseStatus.Demolished, "Demolished"), ("temporary", ElementOnPhaseStatus.Temporary, "Temporary")];

    public override string Name => "phase_filter";
    public override string Group => "phases and options";
    public override string Title => "phase filter";
    public override string Synonyms => "show new only, demolition plan, demolition and new on plan, show demolition, demolished dashed, "
        + "existing in gray, demolished, show existing and new, show existing only, hide demolished, construction plan, show new construction only";
    public override Type UniqueByName => typeof(PhaseFilter);
    public override bool Is(Element e) => e is PhaseFilter;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Filter name"),
        .. Statuses.Select(s => new Field(s.Field, Kind.Choice, $"{s.Title}: not displayed, by category or overridden") { Optional = true, Options = Shown.Keys() }),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var o = new JsonObject { ["name"] = e.Name };
        foreach (var s in Statuses) o[s.Field] = Shown.Key(((PhaseFilter)e).GetPhaseStatusPresentation(s.Status));
        return o;
    }

    public override Element Create(Work work, Args a)
    {
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", "The name has characters that Revit does not accept", a.Where("name"));
        var filter = PhaseFilter.Create(work.Doc, a.Text("name"));
        Change(work, filter, a);
        return filter;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) Rename(e, a);
        foreach (var s in Statuses)
            if (a.New(s.Field)) ((PhaseFilter)e).SetPhaseStatusPresentation(s.Status, Shown.Of(a.Text(s.Field)));
        return true;
    }
}
