using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A view that looks horizontally: its crop is a box in the model.</summary>
static class Upright
{
    /// <summary>A corner of the crop in model coordinates. The view's own X goes right, Y up, Z to the viewer.</summary>
    public static XYZ Corner(BoundingBoxXYZ crop, double x, double y, double z) => crop.Transform.OfPoint(new XYZ(x, y, z));

    public static double? Depth(View view) =>
        view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING)?.AsInteger() is null or 0 ? null : view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR).AsDouble();

    /// <summary>The element that shows the view on plans: moving or turning it moves the view's plane.</summary>
    public static ElementId Sign(View view) =>
        new FilteredElementCollector(view.Document).OfCategory(BuiltInCategory.OST_Viewers)
            // A section and a facade may go under one name; the view hangs on its own sign.
            .FirstOrDefault(e => e.Name == view.Name && e.GetDependentElements(null).Contains(view.Id))?.Id
        ?? throw new Refusal("not_supported", "Revit does not let this view be moved: delete it and create it again");

    /// <summary>Sets the crop so that it shows what is between left and right, bottom and top, down to the given depth; without one the view goes on seeing without end.</summary>
    public static void Crop(View view, XYZ left, XYZ right, double bottom, double top, double? depth, Args a, string field)
    {
        using (var shape = view.GetCropRegionShapeManager())
        {
            if (shape.Split) throw new Refusal("not_supported", "The crop of this view is split into parts. Join them in Revit itself", a.Where(field));
            // Its outline was drawn for the old sides.
            if (shape.ShapeSet) shape.RemoveCropRegionShape();
        }
        view.Document.Regenerate();
        var crop = view.CropBox;
        var back = crop.Transform.Inverse;
        XYZ low = back.OfPoint(new XYZ(left.X, left.Y, bottom)), high = back.OfPoint(new XYZ(right.X, right.Y, top));
        // The near face of the box: setting it in the crop also moves the view's plane there.
        crop.Min = new XYZ(Math.Min(low.X, high.X), low.Y, depth is { } deep ? low.Z - deep : crop.Min.Z);
        crop.Max = new XYZ(Math.Max(low.X, high.X), high.Y, low.Z);
        view.CropBoxActive = true;
        view.CropBox = crop;
        view.Document.Regenerate();
        // Set after the box: it decides how far the view sees.
        if (depth is { } far) See(view, far, a, field);
    }

    /// <summary>How far the view sees. Its sides stay, whatever outline they have.</summary>
    public static void See(View view, double depth, Args a, string field)
    {
        if (view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING) is { } clips && clips.AsInteger() == 0)
        {
            // How deep a view sees is its own, but whether it sees without end may be up to its template.
            if (Template.Holds(view, BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING)) throw Template.Refuse(view, a, field);
            clips.Set(1);
        }
        view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR)?.Set(depth);
    }

    /// <summary>
    /// A level goes only as far as it was drawn, those of a template over its beginning. A new view that shows none of them, though it
    /// goes through their heights, gives nothing to measure to. Where it shows at least one, a person has drawn them so.
    /// </summary>
    public static void Levels(Work work, View view)
    {
        var doc = work.Doc;
        doc.Regenerate();
        if (OnView.Hides(view, Category.GetCategory(doc, BuiltInCategory.OST_Levels)) is not null || new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Any()) return;
        var crop = view.CropBox;
        double low = Corner(crop, crop.Min.X, crop.Min.Y, 0).Z, high = Corner(crop, crop.Max.X, crop.Max.Y, 0).Z;
        var short_ = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => low <= l.ProjectElevation && l.ProjectElevation <= high).OrderBy(l => l.ProjectElevation).ToList();
        foreach (var level in short_) level.Maximize3DExtents();
        if (short_.Count > 0) work.Say($"Levels did not reach view '{view.Name}' and are stretched over the whole model: {string.Join(", ", short_.Select(l => l.Name))}");
    }
}

sealed class SectionViewKind : ViewKind<ViewSection>
{
    public override string Name => "section_view";
    public override string Title => "section; with a detail type, a detail view";
    public override string Synonyms => "section through the stairwell, "
        + "cross section, building section, vertical section, stair section, section through stairs, cut the building, "
        + "longitudinal section, transverse section, wall section";
    protected override ViewFamily[] Families => [ViewFamily.Section, ViewFamily.Detail];
    protected override bool Fits(ViewSection view) => view.ViewType is ViewType.Section or ViewType.Detail && !view.IsCallout && Math.Abs(view.ViewDirection.Z) < 1e-6;
    public override Field[] Fields =>
    [
        NameField,
        new("start_mm", Kind.Point, "Start of the section line on plan [x, y], mm") { Moves = true }, new("end_mm", Kind.Point, "End of the section line [x, y], mm") { Moves = true },
        new("looks", Kind.Choice, "Which way the section looks, going from start to end") { Options = ["left", "right"], Moves = true },
        Field.Mm("depth_mm", "View depth from the section line", 10, 1e6) with { Of = "template" },
        Field.Mm("bottom_mm", "Bottom of the section: elevation from the project zero"), Field.Mm("top_mm", "Top of the section: elevation from the project zero"),
        ScaleField, DetailField, TemplateField, .. ModelFields(upright: true),
    ];

    protected override ViewSection Make(Work work, Args a)
    {
        var (start, end, forward) = Line(a);
        var right = forward.CrossProduct(XYZ.BasisZ);
        var frame = Transform.Identity;
        frame.Origin = (start + end) / 2;
        frame.BasisX = right;
        frame.BasisY = XYZ.BasisZ;
        frame.BasisZ = right.CrossProduct(XYZ.BasisZ);
        double half = start.DistanceTo(end) / 2;
        var box = new BoundingBoxXYZ { Transform = frame, Min = new XYZ(-half, a.Number("bottom_mm").Ft(), 0), Max = new XYZ(half, a.Number("top_mm").Ft(), a.Number("depth_mm").Ft()) };
        var type = TypeId(work, a);
        var view = ((ViewFamilyType)work.Doc.GetElement(type)).ViewFamily == ViewFamily.Detail ? ViewSection.CreateDetail(work.Doc, type, box) : ViewSection.CreateSection(work.Doc, type, box);
        Note.Write(view, new JsonObject { ["looks"] = a.Text("looks") });
        return view;
    }

    protected override void Apply(Work work, ViewSection view, Args a)
    {
        var moved = a.AnyNew("start_mm", "end_mm", "looks");
        if (!moved && !a.AnyNew("bottom_mm", "top_mm"))
        {
            if (a.New("depth_mm")) Upright.See(view, a.Number("depth_mm").Ft(), a, "depth_mm");
            return;
        }
        var (start, end, forward) = Line(a);
        if (moved) Turn(work.Doc, view, start, forward);
        // Without a depth the view goes on seeing as far as it did: it has no limit, or a template is to set one.
        double? depth = a.Has("depth_mm") && !a.Spec("depth_mm").IsWords(a.Json["depth_mm"]) ? a.Number("depth_mm").Ft() : null;
        Upright.Crop(view, start, end, a.Number("bottom_mm").Ft(), a.Number("top_mm").Ft(), depth, a, "depth_mm");
        if (moved) Note.Write(view, new JsonObject { ["looks"] = a.Text("looks") });
    }

    /// <summary>An existing section is turned by the section line element that shows it on plans.</summary>
    static void Turn(Document doc, ViewSection view, XYZ start, XYZ forward)
    {
        doc.Regenerate();
        var seen = -view.ViewDirection;
        if (Draw.Same(seen, forward) && Math.Abs((view.Origin - start).DotProduct(forward)) < 1e-6) return;
        var marker = Upright.Sign(view);
        double angle = seen.AngleOnPlaneTo(forward, XYZ.BasisZ);
        if (angle > 1e-9) ElementTransformUtils.RotateElement(doc, marker, Autodesk.Revit.DB.Line.CreateBound(view.Origin, view.Origin + XYZ.BasisZ), angle);
        // The crop of a section does not move its plane, the line has to be moved.
        doc.Regenerate();
        var shift = forward * (start - view.Origin).DotProduct(forward);
        if (shift.GetLength() > 1e-9) ElementTransformUtils.MoveElement(doc, marker, shift);
    }

    protected override void ReadOwn(Work work, ViewSection view, JsonObject into)
    {
        var crop = view.CropBox;
        XYZ left = Upright.Corner(crop, crop.Min.X, 0, 0), right = Upright.Corner(crop, crop.Max.X, 0, 0);
        var looks = Note.Read(view)?["looks"]?.ToString() ?? "left";
        var (start, end) = looks == "left" ? (left, right) : (right, left);
        into["start_mm"] = Plan.Point(start);
        into["end_mm"] = Plan.Point(end);
        into["looks"] = looks;
        into["depth_mm"] = Upright.Depth(view) is { } depth ? depth.Mm() : "unlimited";
        into["bottom_mm"] = Upright.Corner(crop, crop.Min.X, crop.Min.Y, 0).Z.Mm();
        into["top_mm"] = Upright.Corner(crop, crop.Max.X, crop.Max.Y, 0).Z.Mm();
    }

    static (XYZ Start, XYZ End, XYZ Forward) Line(Args a)
    {
        XYZ start = Plan.At(a.Point("start_mm")), end = Plan.At(a.Point("end_mm"));
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end of the section line coincide", a.Where("end_mm"));
        if (a.Number("top_mm") - a.Number("bottom_mm") < 10) throw new Refusal("bad_args", "The top of the section must be above the bottom", a.Where("top_mm"));
        var forward = XYZ.BasisZ.CrossProduct((end - start).Normalize()) * (a.Text("looks") == "left" ? 1 : -1);
        return (start, end, forward);
    }
}

/// <summary>An elevation: of a side of the building, of a wall of a room, of any line. It hangs on a mark that stands on the plan and may carry four of them.</summary>
sealed class FacadeViewKind : ViewKind<ViewSection>
{
    static readonly (string, XYZ)[] Sides = [("south", -XYZ.BasisY), ("east", XYZ.BasisX), ("north", XYZ.BasisY), ("west", -XYZ.BasisX)];
    /// <summary>The two ways to say where a view stands and what it shows.</summary>
    const string Line = "start_mm end_mm depth_mm bottom_mm top_mm", Box = "side box_mm";

    public override string Name => "facade_view";
    public override string Title => "building elevation or interior wall elevation: a side and a box, or a line to look from";
    public override string Synonyms => "window swings on an elevation, "
        + "facade, main elevation, elevation, front view, south elevation, side view, look straight at a wall, wall view, elevation at grid line, north elevation, "
        + "courtyard elevation, exterior elevation";
    protected override ViewFamily[] Families => [ViewFamily.Elevation];
    protected override bool Fits(ViewSection view) => view.ViewType == ViewType.Elevation && !view.IsCallout;
    public override Field[] Fields =>
    [
        NameField,
        new("side", Kind.Choice, "Whole facade: from which compass side the viewer stands") { Options = Sides.Keys(), Optional = true, Of = "start_mm end_mm", Echoes = Line },
        Field.Box("box_mm", "What to show: the face of the box nearest to the viewer is the elevation plane") with { Optional = true, Of = "template " + Line, Echoes = Line },
        .. new Field[]
        {
            new("start_mm", Kind.Point, "Or a line to look from, for example a room wall: its left end as the viewer sees it [x, y], mm"), new("end_mm", Kind.Point, "Its right end [x, y], mm"),
            Field.Mm("depth_mm", "View depth from this line", 10, 1e6) with { Of = "template " + Box }, Field.Mm("bottom_mm", "Bottom of the view: elevation from the project zero"), Field.Mm("top_mm", "Top of the view: elevation from the project zero"),
        }.Select(f => f with { Optional = true, Of = f.Of ?? Box, Echoes = Box }),
        new("mark_mm", Kind.Point, "Where the marker stands on plan [x, y], mm; the four interior elevations of one room share one if the point is the same. If not given, at the middle of the line") { Optional = true },
        ScaleField, DetailField, TemplateField, .. ModelFields(upright: true),
    ];

    /// <summary>From the left end to the right one as the viewer sees them, and how high and deep the view is.</summary>
    readonly record struct Plane(XYZ Left, XYZ Right, double Bottom, double Top, double? Depth, string Field)
    {
        public XYZ ToViewer => (Right - Left).Normalize().CrossProduct(XYZ.BasisZ);
    }

    static Plane Of(Args a)
    {
        // A side that is asked for goes by the box, even where the model does not tell it: then the box has to be named too.
        if (a.Has("side") && a.Has("box_mm") && (!a.Spec("box_mm").IsWords(a.Json["box_mm"]) || a.Named("side")) && !(a.Named("start_mm") || a.Named("end_mm")))
        {
            var (min, max) = a.Box("box_mm")!.Value;
            var side = Sides.Of(a.Text("side"));
            // The near face of the box, from its left end to its right end as the viewer sees them.
            var right = XYZ.BasisZ.CrossProduct(side);
            double half = Math.Abs(right.DotProduct(max - min)) / 2, depth = Math.Abs(side.DotProduct(max - min));
            var near = Plan.Down((min + max) / 2 + side * (depth / 2));
            return new(near - right * half, near + right * half, min.Z, max.Z, depth, "box_mm");
        }
        if (a.ForNew && Line.Split(' ').FirstOrDefault(f => !a.Has(f)) is { } lacks)
            throw new Refusal("bad_args", $"One of two is needed: side and box_mm: a building elevation, or {Line.Replace(" ", ", ")}: a view from a line. Missing: {lacks}", a.Where(a.Has("side") || a.Has("box_mm") ? (a.Has("side") ? "box_mm" : "side") : lacks));
        XYZ start = Plan.At(a.Point("start_mm")), end = Plan.At(a.Point("end_mm"));
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end of the line coincide", a.Where("end_mm"));
        if (a.Number("top_mm") - a.Number("bottom_mm") < 10) throw new Refusal("bad_args", "The top of the view must be above the bottom", a.Where("top_mm"));
        double? deep = a.Has("depth_mm") && !a.Spec("depth_mm").IsWords(a.Json["depth_mm"]) ? a.Number("depth_mm").Ft() : null;
        return new(start, end, a.Number("bottom_mm").Ft(), a.Number("top_mm").Ft(), deep, "depth_mm");
    }

    static IEnumerable<ElevationMarker> Marks(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ElevationMarker)).Cast<ElevationMarker>();
    static IEnumerable<int> Places(ElevationMarker mark) => Enumerable.Range(0, mark.MaximumViewCount);
    static List<(int Place, ViewSection View)> On(ElevationMarker mark) =>
        Places(mark).Select(i => (i, View: mark.Document.GetElement(mark.GetViewId(i)) as ViewSection)).Where(x => x.View is not null).Select(x => (x.i, x.View!)).ToList();
    static ElevationMarker? MarkOf(View view) => Marks(view.Document).FirstOrDefault(m => Places(m).Any(i => m.GetViewId(i) == view.Id));

    /// <summary>Where the mark stands. Revit does not tell that, so it is written on the mark.</summary>
    static XYZ? Stands(ElevationMarker mark) => Note.Read(mark)?["at"] is JsonArray at ? Plan.At((at[0]!.GetValue<double>(), at[1]!.GetValue<double>())) : null;

    protected override ViewSection Make(Work work, Args a)
    {
        var doc = work.Doc;
        var (plane, type) = (Of(a), TypeId(work, a));
        // The mark is seen on plans of one storey only: of the last one that begins not above the foot of the view.
        var plans = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel is not null).OrderBy(v => v.GenLevel.ProjectElevation).ThenBy(v => v.Id.Value).ToList();
        var storey = plans.LastOrDefault(v => v.GenLevel.ProjectElevation <= plane.Bottom + 1000.0.Ft())?.GenLevel.Id;
        var plan = plans.FirstOrDefault(v => storey is null || v.GenLevel.Id == storey) ?? throw new Refusal("not_found", "An elevation needs at least one floor plan: create it with plan_view.create");
        var at = a.Has("mark_mm") ? Plan.At(a.Point("mark_mm")) : (plane.Left + plane.Right) / 2;
        if (a.Has("mark_mm"))
            foreach (var old in Marks(doc).Where(m => m.GetTypeId() == type && Stands(m) is { } there && Plan.Near(there, at) && Note.Read(m)?["plan"]?.ToString() == plan.UniqueId))
                if (Free(old, plane.ToViewer) is { } place) return old.CreateElevation(doc, plan.Id, place);
        var mark = ElevationMarker.CreateElevationMarker(doc, type, at, Common.ScaleOf(work, a));
        var view = mark.CreateElevation(doc, plan.Id, 0);
        Note.Write(mark, new JsonObject { ["at"] = Plan.Point(at), ["plan"] = plan.UniqueId });
        doc.Regenerate();
        Turn(mark, view, at, plane.ToViewer);
        return view;
    }

    /// <summary>The place on the mark from which a view would look that way. They go round it clockwise, a quarter of a turn each.</summary>
    static int? Free(ElevationMarker mark, XYZ toViewer)
    {
        if (On(mark) is not [var (place, view), ..]) return null;
        foreach (var i in Places(mark))
            if (mark.IsAvailableIndex(i) && Draw.Same(Transform.CreateRotation(XYZ.BasisZ, (place - i) * Math.PI / 2).OfVector(view.ViewDirection), toViewer)) return i;
        return null;
    }

    static void Turn(ElevationMarker mark, ViewSection view, XYZ at, XYZ toViewer)
    {
        double angle = view.ViewDirection.AngleOnPlaneTo(toViewer, XYZ.BasisZ);
        if (angle > 1e-9 && 2 * Math.PI - angle > 1e-9) ElementTransformUtils.RotateElement(mark.Document, mark.Id, Autodesk.Revit.DB.Line.CreateBound(at, at + XYZ.BasisZ), angle);
        mark.Document.Regenerate();
    }

    protected override void Apply(Work work, ViewSection view, Args a)
    {
        bool stands = a.AnyNew([.. Line.Split(' '), .. Box.Split(' ')]), moved = !a.ForNew && a.New("mark_mm");
        if (!stands && !moved) return;
        if (!moved && !a.AnyNew([.. Line.Split(' ').Where(f => f != "depth_mm"), .. Box.Split(' ')])) { Upright.See(view, a.Number("depth_mm").Ft(), a, "depth_mm"); return; }
        var (plane, doc) = (Of(a), work.Doc);
        doc.Regenerate();
        if (!Draw.Same(view.ViewDirection, plane.ToViewer))
        {
            var mark = MarkOf(view);
            if (mark is null || On(mark).Count > 1) throw new Refusal("not_supported", "There are other views on this marker too, they would rotate together with it. Delete the view and create a new one", a.Where(plane.Field == "box_mm" ? "side" : "end_mm"));
            Turn(mark, view, Stands(mark) ?? view.Origin, plane.ToViewer);
        }
        if (moved)
        {
            var mark = MarkOf(view) is { } m && Stands(m) is not null ? m : throw new Refusal("not_supported", "This marker was not placed through Archi, and Revit does not tell where it stands: move it in Revit itself", a.Where("mark_mm"));
            var (from, to) = (Stands(mark)!, Plan.At(a.Point("mark_mm")));
            ElementTransformUtils.MoveElement(doc, mark.Id, to - from);
            var note = Note.Read(mark)!;
            note["at"] = Plan.Point(to);
            Note.Write(mark, note);
            doc.Regenerate();
        }
        Upright.Crop(view, plane.Left, plane.Right, plane.Bottom, plane.Top, plane.Depth, a, plane.Field);
    }

    protected override void ReadOwn(Work work, ViewSection view, JsonObject into)
    {
        var side = Sides.Where(s => Draw.Same(s.Item2, view.ViewDirection)).Select(s => s.Item1).FirstOrDefault();
        var (crop, deep) = (view.CropBox, Upright.Depth(view));
        XYZ low = Upright.Corner(crop, crop.Min.X, crop.Min.Y, 0), high = Upright.Corner(crop, crop.Max.X, crop.Max.Y, 0);
        into["side"] = side ?? "custom direction";
        into["box_mm"] = side is null ? "the elevation is rotated relative to the project axes" : deep is not { } depth ? "unlimited depth" : Draw.Box([low, Upright.Corner(crop, crop.Max.X, crop.Max.Y, -depth)]);
        (into["start_mm"], into["end_mm"]) = (Plan.Point(low), Plan.Point(high));
        into["depth_mm"] = deep is { } d ? d.Mm() : "unlimited";
        (into["bottom_mm"], into["top_mm"]) = (low.Z.Mm(), high.Z.Mm());
        into["mark_mm"] = MarkOf(view) is { } mark && Stands(mark) is { } at ? Here(mark, at) ? Plan.Point(at) : "the marker was moved" : null;
    }

    /// <summary>The mark is still about where it was put: a person may have dragged it away.</summary>
    static bool Here(ElevationMarker mark, XYZ at) =>
        mark.Document.GetElement(Note.Read(mark)?["plan"]?.ToString() ?? "") is not View plan || mark.get_BoundingBox(plan) is not { } box || at.X >= box.Min.X && at.X <= box.Max.X && at.Y >= box.Min.Y && at.Y <= box.Max.Y;
}
