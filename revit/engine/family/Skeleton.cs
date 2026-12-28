using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The reference planes a family stands on. Whatever has to move with a parameter is fixed to a plane, and the plane is held
/// by a dimension with a label, as a careful person does it. A place that no label can say goes by a parameter with a formula.
/// </summary>
sealed class Skeleton
{
    /// <summary>A place that may be on either side of its origin is measured from here, so that the dimension never turns over.</summary>
    const double Far = 10_000;
    sealed record Held(int Axis, Expression Place, Reference Reference);

    readonly Document doc;
    readonly FamilyParameters parameters;
    readonly FamilyFrame frame;
    readonly List<Dictionary<string, double>> sizes;
    readonly List<Held> held;
    readonly List<View> views;
    /// <summary>How far from the middle planes and dimensions are drawn, mm.</summary>
    double reach;
    int rows;

    /// <param name="sizes">All values it has to stand for, those it has now first: a dimension with a label cannot be less than nothing.</param>
    public Skeleton(Document doc, FamilyParameters parameters, FamilyFrame frame, List<Dictionary<string, double>> sizes)
    {
        (this.doc, this.parameters, this.frame, this.sizes) = (doc, parameters, frame, sizes);
        held = frame.Planes.Select(t => new Held(t.Axis, t.Place, t.Reference)).ToList();
        views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.ViewType is ViewType.FloorPlan or ViewType.EngineeringPlan or ViewType.Elevation or ViewType.Section).ToList();
    }

    /// <summary>The plan is to see all heights while things are fixed on it: Revit fixes nothing that a view does not show.</summary>
    /// <returns>What puts it back.</returns>
    public Action SeeAll()
    {
        var plan = (ViewPlan)ViewOf(Facing.Plan);
        var (before, range) = (plan.GetViewRange(), plan.GetViewRange());
        foreach (var (part, at) in new[] { (PlanViewPlane.TopClipPlane, 100_000.0), (PlanViewPlane.CutPlane, 100_000.0), (PlanViewPlane.BottomClipPlane, -100_000.0), (PlanViewPlane.ViewDepthPlane, -100_000.0) })
        {
            range.SetLevelId(part, plan.GenLevel.Id);
            range.SetOffset(part, at.Ft());
        }
        plan.SetViewRange(range);
        return () => plan.SetViewRange(before);
    }

    public View ViewOf(Facing on) => views.First(v => Math.Abs(v.ViewDirection.DotProduct(Facing.Axes[on.N])) > 0.9);
    /// <summary>The view that planes across this axis are measured on.</summary>
    View ViewOf(int axis) => ViewOf(axis == 2 ? Facing.Front : Facing.Plan);
    public Reference? At(int axis, Expression place) => Find(axis, place)?.Reference;
    Held? Find(int axis, Expression place) => held.FirstOrDefault(h => h.Axis == axis && h.Place.Key == place.Key);

    /// <summary>Stands a plane on every one of these places that has none yet. The simplest go first, the others may then lean on them.</summary>
    public void Stand(IEnumerable<(int Axis, Expression Place, string? Name)> places)
    {
        var left = places.GroupBy(p => (p.Axis, p.Place.Key)).Select(g => (g.First().Axis, g.First().Place, Name: g.Select(p => p.Name).FirstOrDefault(n => n is not null))).Where(p => Find(p.Axis, p.Place) is null).ToList();
        reach = 300 + left.SelectMany(p => sizes.Select(v => Math.Abs(p.Place.At(v)))).DefaultIfEmpty(0).Max();
        while (left.Count > 0)
        {
            var next = left.Select(p => (Of: p, How: Ways(p.Axis, p.Place).MinBy(w => w.Cost))).MinBy(p => p.How.Cost);
            next.How.Do(next.Of.Name);
            left.RemoveAll(p => Find(p.Axis, p.Place) is not null);
        }
    }

    IEnumerable<(double Cost, Action<string?> Do)> Ways(int axis, Expression place)
    {
        foreach (var (h, i) in held.Where(h => h.Axis == axis).Select((h, i) => (h, i)).ToList())
        {
            var by = h.Place.Key == "0" ? place : (place - h.Place).Tidy();
            // A formula knows nothing of the wall, so its faces are only good to be measured from.
            if (FamilyFrame.Walled(by)) continue;
            // The planes that stand from the beginning are better to lean on than those put later.
            double far = i * 0.01;
            double[] all = sizes.Select(by.At).ToArray();
            if (by.Fixed) yield return (1 + far, name => Hold(axis, place, h, by, null, 0, name));
            else if (all.All(x => x >= 0) || all.All(x => x <= 0))
            {
                var (label, half) = by.Linear() is ({ Count: 1 } of, 0) && parameters.Has(of.First().Key) ? (of.First().Key, Math.Abs(of.First().Value)) : (null, 0);
                int side = all.Any(x => x > 0) ? 1 : -1;
                if (label is not null && half == 1) yield return (2 + far, name => Hold(axis, place, h, by, label, side, name));
                else if (label is not null && half == 0.5) yield return (2.5 + far, name => Pair(axis, h, label, side > 0 ? name : null, side > 0 ? null : name));
                else yield return (5 + far + by.Names().Distinct().Count(), name => Hold(axis, place, h, by, parameters.Helper(side > 0 ? by : (-1 * by).Tidy()), side, name));
            }
            else yield return (9 + far + by.Names().Distinct().Count(), name =>
            {
                var (back, there) = (new Expression.Number(-Far), (h.Place - new Expression.Number(Far)).Tidy());
                if (Find(axis, there) is null) Hold(axis, there, h, back, null, 0, null);
                var over = (by - back).Tidy();
                Hold(axis, place, Find(axis, there)!, over, parameters.Helper(over), 1, name);
            });
        }
    }

    /// <summary>A plane at this distance from another, which a parameter gives, or which never changes.</summary>
    void Hold(int axis, Expression place, Held from, Expression by, string? label, int side, string? name)
    {
        double now = by.At(sizes[0]), start = label is null ? now : Start(side * now) * side;
        var plane = New(axis, from.Place.At(sizes[0]) + start, name);
        var dimension = Measure(axis, from.Reference, plane.GetReference());
        if (label is null) dimension.IsLocked = true; else parameters.Hold(label, start != now, p => dimension.FamilyLabel = p);
        held.Add(new(axis, place, plane.GetReference()));
    }

    /// <summary>Two planes at equal distances from a third one, with a dimension over all of it: what stands in the middle stays there.</summary>
    void Pair(int axis, Held middle, string label, string? above, string? below)
    {
        var half = 0.5 * parameters.Name(label);
        double at = middle.Place.At(sizes[0]), now = 2 * half.At(sizes[0]), width = Start(now);
        var (low, high) = (New(axis, at - width / 2, below), New(axis, at + width / 2, above));
        Measure(axis, low.GetReference(), middle.Reference, high.GetReference()).AreSegmentsEqual = true;
        var over = Measure(axis, low.GetReference(), high.GetReference());
        parameters.Hold(label, width != now, p => over.FamilyLabel = p);
        foreach (var (plane, place) in new[] { (low, middle.Place - half), (high, middle.Place + half) })
            if (Find(axis, place) is null) held.Add(new(axis, place, plane.GetReference()));
    }

    /// <summary>A plane at the level. A family is held at its height by that when it stands inside another one, where the level is not seen.</summary>
    public void Ground() => New(2, 0, null).get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME).Set((int)FamilyInstanceReferenceType.CenterElevation);

    /// <summary>Planes that stand on one another cannot be measured, so where nothing is between them now they are drawn apart.</summary>
    static double Start(double now) => now >= 1 ? now : 100;

    ReferencePlane New(int axis, double at, string? name)
    {
        var along = Facing.Axes[axis == 0 ? 1 : 0] * reach.Ft();
        var origin = frame.Zero() + Facing.Axes[axis] * at.Ft();
        var plane = doc.FamilyCreate.NewReferencePlane(origin - along, origin + along, axis == 2 ? XYZ.BasisY : XYZ.BasisZ, ViewOf(axis));
        if (name is not null) plane.Name = name;
        // How it takes part in snapping and dimensions in a project.
        plane.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME)?.Set((int)(name is null ? FamilyInstanceReferenceType.NotAReference : FamilyInstanceReferenceType.StrongReference));
        // Before the family is worked through no dimension takes it.
        doc.Regenerate();
        return plane;
    }

    /// <summary>A dimension across the planes, each in a row of its own so that they can be read.</summary>
    Dimension Measure(int axis, params Reference[] planes)
    {
        var all = new ReferenceArray();
        foreach (var r in planes) all.Append(r);
        var from = frame.Zero() + Facing.Axes[axis == 0 ? 1 : 0] * (reach + 100 * ++rows).Ft();
        return doc.FamilyCreate.NewLinearDimension(ViewOf(axis), Line.CreateBound(from, from + Facing.Axes[axis]), all);
    }
}
