using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A leaf of a door as the plan of its family shows it, by an arc. The ways are unit vectors on the plan, lengths are in feet.</summary>
/// <param name="Shut">From the hinge along the closed leaf.</param>
/// <param name="Open">From the hinge along the leaf where it stops, never less than a quarter of a circle away.</param>
sealed record Leaf(XYZ Hinge, XYZ Shut, XYZ Open, double Width)
{
    /// <summary>Square to the closed leaf, to the side where it opens.</summary>
    XYZ Aside => (Open - Shut * Open.DotProduct(Shut)).Normalize();

    /// <summary>How far it turns, and how far it has turned when it meets the point, in degrees.</summary>
    public double Degrees => Turn(Hinge + Open);
    public double Turn(XYZ p) => (p - Hinge) is var v ? Math.Atan2(v.DotProduct(Aside), v.DotProduct(Shut)) * 180 / Math.PI : 0;

    /// <summary>What it goes over, seen from above: the hinge and points along its end.</summary>
    public List<XYZ> Sweep()
    {
        const int Steps = 24;
        return [Hinge, .. Enumerable.Range(0, Steps + 1).Select(i => Degrees * Math.PI / 180 * i / Steps).Select(a => Hinge + (Shut * Math.Cos(a) + Aside * Math.Sin(a)) * Width)];
    }

    /// <summary>The leaf that this arc of a door shows, or null when it is another arc.</summary>
    /// <param name="along">The way of the wall.</param>
    /// <param name="place">Where a point of the family is in the model.</param>
    public static Leaf? Of(Arc arc, XYZ along, Func<XYZ, XYZ> place)
    {
        if (!arc.IsBound || Math.Abs(Math.Abs(arc.Normal.Z) - 1) > 1e-3 || arc.Radius < 200.0.Ft()) return null;
        XYZ hinge = Plan.Down(place(arc.Center)), one = (Plan.Down(place(arc.GetEndPoint(0))) - hinge).Normalize(), other = (Plan.Down(place(arc.GetEndPoint(1))) - hinge).Normalize();
        var (shut, open) = Math.Abs(one.DotProduct(along)) >= Math.Abs(other.DotProduct(along)) ? (one, other) : (other, one);
        // A closed leaf lies in its wall, and a leaf never makes more than half a turn.
        if (Math.Abs(shut.DotProduct(along)) < 0.95 || arc.Length > Math.PI * arc.Radius + 1e-6 || shut.CrossProduct(open).GetLength() < 0.1) return null;
        var aside = (open - shut * open.DotProduct(shut)).Normalize();
        return new(hinge, shut, open.DotProduct(shut) > 0 ? aside : open, arc.Radius);
    }
}

/// <summary>A door as one goes through it: where its hole is, how wide, and how its leaves turn. Ways are unit vectors on the plan, lengths are in feet.</summary>
/// <param name="Middle">The middle of the hole, at its bottom.</param>
/// <param name="Across">The way through, to the side its family faces.</param>
sealed record Doorway(FamilyInstance Door, XYZ Middle, XYZ Across, XYZ Along, double Width, double Height, IReadOnlyList<Leaf> Leaves)
{
    /// <summary>The door opens to this side. Neither side when its family draws no arc, both when it swings.</summary>
    public bool OpensTo(XYZ way) => Leaves.Any(l => l.Open.DotProduct(way) > 0.1);
    /// <summary>From the hinge to the handle; null for two leaves and where no arc is drawn.</summary>
    public XYZ? Handle => Leaves.Count > 0 && Leaves.All(l => l.Shut.DotProduct(Leaves[0].Shut) > 0.9) ? Leaves[0].Shut : null;
}

/// <summary>Reads doors of any origin, those of curtain walls too.</summary>
sealed class Doorways(Work work)
{
    readonly Dictionary<ElementId, Holes?> walls = [];
    /// <summary>Arcs of a type in its own coordinates.</summary>
    readonly Dictionary<ElementId, List<Arc>> drawn = [];

    /// <summary>Arcs are drawn on plans only: the types are looked at on a plan that is made for this and taken back, so that no settings of a real one hide them.</summary>
    public void Look(IEnumerable<FamilyInstance> doors)
    {
        var types = doors.Select(d => d.Symbol).DistinctBy(t => t.Id).Where(t => !drawn.ContainsKey(t.Id)).ToList();
        if (types.Count == 0) return;
        work.Transact.Glance("Archi: doors in plan", () =>
        {
            var plan = Scratch.Plan(work.Doc, new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).FirstElementId(), empty: true);
            foreach (var type in types) drawn[type.Id] = Arcs(type.get_Geometry(new Options { View = plan })).ToList();
            return true;
        });
    }

    static IEnumerable<Arc> Arcs(GeometryElement? drawn) => drawn is null ? [] : drawn.SelectMany(g => g is GeometryInstance i ? Arcs(i.GetInstanceGeometry()) : g is Arc a ? [a] : []);

    public Doorway Of(FamilyInstance door)
    {
        Look([door]);
        if (Flat(door.FacingOrientation) is not { } across || Flat(door.HandOrientation) is not { } along) throw new Refusal("not_supported", "the door is lying flat, not standing");
        var (middle, width, height) = Hole(door) ?? Itself(door, across, along);
        // The transform of a door does not tell that it was flipped, its hand and facing do.
        var origin = door.GetTransform().Origin;
        var leaves = drawn[door.Symbol.Id].Select(a => Leaf.Of(a, along, p => origin + door.HandOrientation * p.X + door.FacingOrientation * p.Y)).OfType<Leaf>()
            // Two arcs of one leaf are drawn over one another, the leaf itself and its frame.
            .GroupBy(l => (Math.Round(l.Hinge.X, 1), Math.Round(l.Hinge.Y, 1), Math.Sign(Math.Round(l.Open.DotProduct(across), 1)))).Select(g => g.MaxBy(l => l.Width)!).ToList();
        return new(door, middle, across, along, width, height, leaves);
    }

    public static XYZ? Flat(XYZ way) => Plan.Down(way) is var flat && flat.GetLength() > 0.7 ? flat.Normalize() : null;

    (XYZ, double, double)? Hole(FamilyInstance door)
    {
        if (door.Host is not Wall { WallType.Kind: WallKind.Basic or WallKind.Stacked } wall) return null;
        if (!walls.TryGetValue(wall.Id, out var holes)) walls[wall.Id] = holes = Holes.In(wall);
        if (holes?.Of(door) is not { } hole) return null;
        XYZ At(double left) => Plan.Down(holes.Shape.Aside(left, holes.Shape.ThicknessMm / 2));
        var (from, to) = (At(hole.Left), At(hole.Right));
        return ((from + to) / 2 + XYZ.BasisZ * hole.Bottom.Ft(), from.DistanceTo(to), hole.Height.Ft());
    }

    /// <summary>Where the hole cannot be measured, the size its type names is taken, or else the door itself.</summary>
    static (XYZ, double, double) Itself(FamilyInstance door, XYZ across, XYZ along)
    {
        if (Surface.Of(door) is not { } body) throw new Refusal("not_supported", "the door has no solid");
        var (left, right) = body.Along(along);
        double Named(BuiltInParameter by, double otherwise) => new Element[] { door, door.Symbol }.Select(e => e.get_Parameter(by)?.AsDouble() ?? 0).FirstOrDefault(v => v > 0.1, otherwise);
        var width = Named(BuiltInParameter.DOOR_WIDTH, right - left);
        return (along * ((left + right) / 2) + across * across.DotProduct(door.GetTransform().Origin) + XYZ.BasisZ * body.Min.Z, width, Named(BuiltInParameter.DOOR_HEIGHT, body.Max.Z - body.Min.Z));
    }
}

/// <summary>Views made for a look and taken back.</summary>
static class Scratch
{
    /// <summary>A plan that shows everything: no template, no crop.</summary>
    /// <param name="empty">Only types are looked at on it: it is cropped far aside from the model, for to draw all of a big one takes Revit seconds, and it may fail at that.</param>
    public static ViewPlan Plan(Document doc, ElementId level, bool empty = false)
    {
        var plan = ViewPlan.Create(doc, Draw.FamilyType(doc, ViewFamily.FloorPlan), level);
        plan.ViewTemplateId = ElementId.InvalidElementId;
        plan.DetailLevel = ViewDetailLevel.Fine;
        plan.CropBoxActive = empty;
        if (empty && plan.CropBox is var box)
        {
            (box.Min, box.Max) = (new(10_000, 10_000, box.Min.Z), new(10_001, 10_001, box.Max.Z));
            plan.CropBox = box;
        }
        doc.Regenerate();
        return plan;
    }
}
