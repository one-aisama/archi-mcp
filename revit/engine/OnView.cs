using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>
/// Whether what belongs to one view is seen there. Revit puts a tag of a wall of another storey, or a text where texts are
/// hidden, without a word, and there is nothing on the drawing.
/// </summary>
static class OnView
{
    static View? Of(Element e) => e.ViewSpecific ? e.Document.GetElement(e.OwnerViewId) as View : null;

    /// <summary>True as well for what belongs to no view: there is nothing to ask.</summary>
    public static bool Shows(Element e) => Of(e) is not { } view || Shows(view, e);

    /// <summary>
    /// A tag, a text or a dimension that the view does not show has no box there. Of lines, regions and clouds Revit then tells the box they have
    /// without a view, so those are looked for in the list of the view. And what is cut off by the crop stays in that list.
    /// </summary>
    static bool Shows(View view, Element e) => e is Group group ? group.GetMemberIds().Select(e.Document.GetElement).Any(m => Shows(view, m))
        : e.get_BoundingBox(view) is { } box && (e.get_BoundingBox(null) is null || Lists(view, e)) && Beyond(view, e, box) is null;

    static bool Lists(View view, Element e) => new FilteredElementCollector(view.Document, view.Id).WherePasses(new ElementIdSetFilter([e.Id])).Any();

    static bool IsNote(Element e) => e.Category?.CategoryType == CategoryType.Annotation;

    /// <summary>What a box takes up on the view, along its right and up directions.</summary>
    static (double Left, double Down, double Right, double Up) Flatten(View view, IEnumerable<XYZ> points)
    {
        var flat = points.Select(p => (X: p.DotProduct(view.RightDirection), Y: p.DotProduct(view.UpDirection))).ToList();
        return (flat.Min(p => p.X), flat.Min(p => p.Y), flat.Max(p => p.X), flat.Max(p => p.Y));
    }

    static (double Left, double Down, double Right, double Up) Flatten(View view, BoundingBoxXYZ box) =>
        Flatten(view, from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select new XYZ(x, y, z));

    /// <summary>How far it lies outside of the crop of the view, in words, or nothing. That does not cut texts and tags: they have a crop of their own, and Revit gives no box to what it takes away.</summary>
    static string? Beyond(View view, Element e, BoundingBoxXYZ box)
    {
        if (IsNote(e) || view is not (ViewPlan or ViewSection) || !view.CropBoxActive) return null;
        using var shape = view.GetCropRegionShapeManager();
        var (frame, own) = (Flatten(view, shape.GetCropShape().SelectMany(l => l).SelectMany(c => c.Tessellate())), Flatten(view, box));
        var off = new[] { ("to the right of", own.Left - frame.Right), ("to the left of", frame.Left - own.Right), ("above", own.Down - frame.Up), ("below", frame.Down - own.Up) }.Where(o => o.Item2 > 0).ToList();
        return off.Count == 0 ? null : string.Join(" and ", off.Select(o => $"{o.Item2.Mm():0} mm {o.Item1}"));
    }

    /// <summary>Why it is not seen on its view and what to do about it.</summary>
    /// <param name="Unsure">Told, but no ground for a refusal: a person has hidden things there for a time, or no reason is found at all.</param>
    public readonly record struct Reason(string Why, string Do, bool Unsure = false);

    public static Reason Why(Work work, Element e)
    {
        var view = Of(e)!;
        if (e is Group group) e = group.GetMemberIds().Select(e.Document.GetElement).First();
        var found = Hides(view, e) is { } off ? new Reason(off, Turn(view))
            : view.IsTemporaryHideIsolateActive() ? new("temporary hide/isolate is on in it", "Whether the new thing is visible will be clear when it is turned off (the glasses on the bar at the bottom of the view)", true)
            : e.get_BoundingBox(view) is { } box && Beyond(view, e, box) is { } far ? new($"it is outside the view crop, {far} its edge", $"Move it or change the crop{By(view)}")
            : About(e).Select(x => Absent(work, view, x.Link, x.Element)).FirstOrDefault(w => w is not null)
            ?? (IsNote(e) && view.CropBoxActive && view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() == 1 ? new("it touches the annotation crop, and Revit removes such annotations entirely", $"Put it inside or change the crop{By(view)}")
            : new("Revit does not name the reason", $"Look at the view and check its crop and filters{By(view)}", true));
        return found with { Why = $"It is not visible in the view '{view.Name}': {found.Why}" };
    }

    static string By(View view) => ElementKind.For(view) is { } kind && kind.Fields.Any(f => f.Name == "categories") ? $" ({kind.Name}.change)" : "";

    /// <summary>What shows again what a setting of the view has hidden.</summary>
    public static string Turn(View view) => $"Show it in the view{By(view)} or take another view{(view.Document.GetElement(view.ViewTemplateId) is View template ? $"; some of these settings are held by the view template '{template.Name}'" : "")}";

    /// <summary>The setting of the view that takes a whole category off it, in words.</summary>
    public static string? Hides(View view, Category? category)
    {
        if (category is null || !view.AreGraphicsOverridesAllowed()) return null;
        // What was drawn in another program makes a category of its own in the file.
        if (category.Id.Value > 0 && category.Parent is null && view.AreImportCategoriesHidden) return "all imported drawings are hidden in it";
        if (category.CategoryType == CategoryType.Annotation && view.AreAnnotationCategoriesHidden) return "all annotations are hidden in it";
        if (category.CategoryType == CategoryType.Model && view.AreModelCategoriesHidden) return "all model categories are hidden in it";
        if (category.CategoryType == CategoryType.AnalyticalModel && view.AreAnalyticalModelCategoriesHidden) return "the analytical model is hidden in it";
        return view.GetCategoryHidden(category.Id) ? $"the category '{category.Name}' is hidden in it" : category.Parent is { } parent ? Hides(view, parent) : null;
    }

    /// <summary>The same for one element, with what is set for it alone.</summary>
    static string? Hides(View view, Element e)
    {
        if (Hides(view, e.Category) is { } off) return off;
        if (e is CurveElement { LineStyle: GraphicsStyle { GraphicsStyleCategory: { } style } } && view.AreGraphicsOverridesAllowed() && view.GetCategoryHidden(style.Id)) return $"the line style '{style.Name}' is hidden in it";
        if (e.IsHidden(view)) return "this very element is hidden in it";
        if (!view.AreGraphicsOverridesAllowed()) return null;
        var by = view.GetOrderedFilters().Where(i => view.GetIsFilterEnabled(i) && !view.GetFilterVisibility(i)).Select(e.Document.GetElement).FirstOrDefault(f => f switch
        {
            ParameterFilterElement rule => e.Category is { } c && rule.GetCategories().Contains(c.Id) && rule.GetElementFilter()?.PassesFilter(e) != false,
            SelectionFilterElement chosen => chosen.Contains(e.Id),
            _ => false,
        });
        return by is null ? null : $"it is hidden by the view filter '{by.Name}'";
    }

    /// <summary>What a mark tells about: without it on the view the mark is not drawn either.</summary>
    static IEnumerable<(RevitLinkInstance? Link, Element Element)> About(Element mark)
    {
        var doc = mark.Document;
        IEnumerable<(RevitLinkInstance?, Element)> All(IEnumerable<Reference> references) => references.Select(r => doc.GetElement(r.ElementId) is RevitLinkInstance link && link.GetLinkDocument()?.GetElement(r.LinkedElementId) is { } far ? (link, far) : (null, doc.GetElement(r.ElementId))).Where(x => x.Item2 is not null)!;
        IEnumerable<(RevitLinkInstance?, Element)> One(Element? e) => e is null ? [] : [(null, e)];
        return mark switch
        {
            IndependentTag tag => All(tag.GetTaggedReferences()), Dimension size => All(size.References.Cast<Reference>()),
            RoomTag tag => One(tag.Room), AreaTag tag => One(tag.Area), SpaceTag tag => One(tag.Space),
            NumberSystem numbers => One(doc.GetElement(numbers.NumberedElementId.HostElementId)), StairsPath path => One(doc.GetElement(path.StairsId.HostElementId)), _ => [],
        };
    }

    /// <summary>Why an element of the model is not on the view and what to do, or nothing when it is there.</summary>
    static Reason? Absent(Work work, View view, RevitLinkInstance? link, Element e)
    {
        var name = link is null ? $"'{work.Words(e)}'" : $"'{e.Name}' from the link '{link.GetLinkDocument().Title}'";
        if ((link is null ? Hides(view, e) : Hides(view, link) ?? Hides(view, e.Category)) is { } off) return new($"{name}: {off}", Turn(view));
        if (link is null ? Lists(view, e) : Within(view, link, new ElementIdSetFilter([e.Id])).Any()) return null;
        if (view.HasViewDiscipline() && view.Discipline == ViewDiscipline.Structural && e is Wall && e.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT)?.AsInteger() == 0)
            return new($"{name} is a non-bearing wall, and a view of the structural discipline does not show such walls", $"Change the view discipline{By(view)}: discipline — or make the wall bearing (wall.change, structural)");
        if (link is not null || view is not ViewPlan { GenLevel: { } own } || Facts.LevelOf(e) is not { } level || level.Id == own.Id)
            return new($"{name} is not visible in it: it is outside the crop, depth or view range of the view, or in another phase", $"Take another view or change this one{By(view)}");
        var plans = new FilteredElementCollector(view.Document).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(p => !p.IsTemplate && p.ViewType == view.ViewType && p.GenLevel?.Id == level.Id).Select(p => $"'{p.Name}'").Take(3).ToList();
        return new($"{name} is on level '{level.Name}', but this is a plan of level '{own.Name}'", $"Take a plan of level '{level.Name}'{(plans.Count == 0 ? ", there is none in the file yet" : $": {string.Join(", ", plans)}")}");
    }

    /// <summary>Which of the elements of a facade or a section stand behind something else: Revit lists them all the same.</summary>
    public static HashSet<ElementId> Behind(View view, List<Element> which)
    {
        // The space of a room has no lines of its own.
        var solid = which.Where(e => e is not SpatialElement).ToList();
        if (solid.Count == 0) return [];
        var drawn = Strokes.Drawn(view, solid.Select(e => e.Id));
        // Some families draw nothing themselves, as a window that is only a hole with a plane in it: then what lies before it tells.
        return solid.Where(e => !drawn.Contains(e.Id) && !IsOpen(view, e)).Select(e => e.Id).ToHashSet();
    }

    /// <summary>Nothing lies between the middle of the element and who looks. A door and a window hide what is behind them whatever their family is made of.</summary>
    public static bool IsOpen(View view, Element e)
    {
        if (e.get_BoundingBox(view) is not { } box) return false;
        var (middle, way) = ((box.Min + box.Max) / 2, view.ViewDirection);
        var reach = (view.Origin - middle).DotProduct(way);
        if (reach < 1.0.Ft()) return true;
        var (x, y) = (view.RightDirection * 5.0.Ft(), view.UpDirection * 5.0.Ft());
        using var bar = GeometryCreationUtilities.CreateExtrusionGeometry([Plan.Loop([middle - x - y, middle + x - y, middle + x + y, middle - x + y])], way, reach);
        var own = new[] { e.Id, (e as FamilyInstance)?.Host?.Id }.OfType<ElementId>().ToList();
        FilteredElementCollector Others(ElementFilter which) => new FilteredElementCollector(view.Document, view.Id).WhereElementIsNotElementType().Excluding(own).WherePasses(which);
        bool Covers(BoundingBoxXYZ leaf) => ((leaf.Min + leaf.Max) / 2 - middle).DotProduct(way) > 0 && Flatten(view, leaf) is var r && Flatten(view, [middle]) is var at && r.Left < at.Left && at.Left < r.Right && r.Down < at.Down && at.Down < r.Up;
        return !Others(new ElementMulticategoryFilter([BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows])).Any(leaf => leaf.get_BoundingBox(view) is { } around && Covers(around)) && !Others(new ElementIntersectsSolidFilter(bar)).Any();
    }

    /// <summary>
    /// Elements of a linked file that stand within what the view goes through. By their boxes, because the list that Revit has for it,
    /// a collector with a view and a link, brings the whole of Revit down.
    /// </summary>
    public static List<Element> Within(View view, RevitLinkInstance link, ElementFilter which)
    {
        if (link.GetLinkDocument() is not { } far) return [];
        var (min, max) = Reach(view);
        var (low, high) = Query.Around(link.GetTotalTransform().Inverse, min, max);
        return new FilteredElementCollector(far).WhereElementIsNotElementType().WherePasses(which).WherePasses(new BoundingBoxIntersectsFilter(new Outline(low, high))).ToList();
    }

    /// <summary>A box round all that the view goes through: its crop, the range of a plan, the depth of a section.</summary>
    static (XYZ Min, XYZ Max) Reach(View view)
    {
        const double Far = 3e4;
        var (min, max, turn) = view.CropBox is { } crop ? (crop.Min, crop.Max, crop.Transform) : (new XYZ(-Far, -Far, -Far), new XYZ(Far, Far, Far), Transform.Identity);
        if (!view.CropBoxActive) (min, max) = (new XYZ(-Far, -Far, min.Z), new XYZ(Far, Far, max.Z));
        if (view is not ViewPlan plan) return Query.Around(turn, view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING)?.AsInteger() == 0 ? new XYZ(min.X, min.Y, -Far) : min, max);
        using var range = plan.GetViewRange();
        double? At(PlanViewPlane plane) => (view.Document.GetElement(range.GetLevelId(plane)) as Level ?? (range.GetLevelId(plane) == PlanViewRange.Current ? plan.GenLevel : null))?.ProjectElevation + range.GetOffset(plane);
        var heights = new[] { PlanViewPlane.ViewDepthPlane, PlanViewPlane.BottomClipPlane, PlanViewPlane.CutPlane, PlanViewPlane.TopClipPlane }.Select(At).ToList();
        var (low, high) = Query.Around(turn, new XYZ(min.X, min.Y, 0), new XYZ(max.X, max.Y, 0));
        return (new XYZ(low.X, low.Y, heights.Contains(null) ? -Far : heights.Min()!.Value), new XYZ(high.X, high.Y, heights.Contains(null) ? Far : heights.Max()!.Value));
    }
}
