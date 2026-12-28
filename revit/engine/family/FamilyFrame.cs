using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// What stands in the document of a family before anything is drawn in it: the point it is set by, its planes with the
/// parameters they follow, the wall it cuts. All places are counted from that point, which itself may go with a parameter.
/// </summary>
sealed class FamilyFrame
{
    /// <summary>The faces of the wall in expressions. In a project they stand where the wall has them.</summary>
    public static readonly Expression.Name Outer = new("Exterior", Quantity.Mm), Inner = new("Interior", Quantity.Mm);

    readonly Document doc;
    public readonly Wall? Wall;
    /// <summary>Along these axes the point itself goes with a parameter, so nothing may be left without a plane.</summary>
    public readonly bool[] Rides;
    public readonly List<(int Axis, Expression Place, Reference Reference)> Planes = [];
    /// <summary>What the planes are called, for expressions.</summary>
    public readonly Dictionary<string, Expression> Places = [];

    public static Wall? WallOf(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().FirstOrDefault();
    /// <summary>Another thickness of the wall in the family: in a project it may be any.</summary>
    public static void Thicken(Wall wall, double by)
    {
        var (manager, labels) = (wall.Document.FamilyManager, Labels(wall.Document));
        var held = manager.GetParameters().Where(p => p.StorageType == StorageType.Double && !p.IsReporting && !p.IsReadOnly && string.IsNullOrEmpty(p.Formula) && labels.Contains(p.Definition.Name)).Select(p => (Of: p, Value: manager.CurrentType?.AsDouble(p) ?? 0)).ToList();
        // A plane that a parameter holds from the face stays where it was here, and it is the parameter that follows, so it is given its value back.
        // In a project it is the other way. And a face that has gone past the plane would have it on the other side: it goes by less than the shortest of them at a time.
        int steps = (int)Math.Clamp(Math.Ceiling(Math.Abs(by) / 2 / held.Select(p => 0.9 * p.Value.Mm()).Where(v => v > 1).DefaultIfEmpty(double.MaxValue).Min()), 1, 60);
        for (int i = 0; i < steps; i++)
        {
            var layers = wall.WallType.GetCompoundStructure();
            int core = layers.GetFirstCoreLayerIndex();
            layers.SetLayerWidth(core, layers.GetLayerWidth(core) + (by / steps).Ft());
            wall.WallType.SetCompoundStructure(layers);
            wall.Document.Regenerate();
            foreach (var (of, value) in held) if (manager.CurrentType?.AsDouble(of) is { } now && Math.Abs(now - value) > 1e-9) manager.Set(of, value);
        }
    }

    /// <summary>Planes across the axes of the family, and which axis each goes across.</summary>
    static List<(ReferencePlane Plane, int Axis)> Level(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>()
        .Select(p => (p, Array.FindIndex(Facing.Axes, a => Math.Abs(p.GetPlane().Normal.DotProduct(a)) > 1 - 1e-9))).Where(p => p.Item2 >= 0).ToList();
    /// <summary>The name a person gave to a plane, or null: one without it answers with the name of its category.</summary>
    public static string? NameOf(ReferencePlane p) => p.get_Parameter(BuiltInParameter.DATUM_TEXT)?.AsString() is { Length: > 0 } name ? name : null;
    static double At(ReferencePlane p, int axis) => p.GetPlane().Origin.DotProduct(Facing.Axes[axis]).Mm();
    static ReferencePlane? ZeroPlane(Document doc, int axis) => Level(doc).FirstOrDefault(p => p.Axis == axis && p.Plane.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() == 1).Plane;

    /// <summary>The point the family is set by, where it is now.</summary>
    public static XYZ ZeroOf(Document doc) => Enumerable.Range(0, 3).Select(i => ZeroPlane(doc, i) is { } p ? Facing.Axes[i] * At(p, i).Ft() : XYZ.Zero).Aggregate((a, b) => a + b);
    public XYZ Zero() => ZeroOf(doc);

    /// <summary>Where everything here stands now, for learning its rules.</summary>
    public static Dictionary<string, double> Look(Document doc)
    {
        var zero = ZeroOf(doc);
        var now = Level(doc).ToDictionary(p => p.Plane.UniqueId, p => At(p.Plane, p.Axis) - zero.DotProduct(Facing.Axes[p.Axis]).Mm());
        for (int i = 0; i < 3; i++) now[$"zero {i}"] = zero.DotProduct(Facing.Axes[i]).Mm();
        return now;
    }

    /// <param name="rules">How it all goes, when that is learnt already.</param>
    public FamilyFrame(Document doc, FamilyParameters parameters, FamilyRules? rules = null)
    {
        (this.doc, Wall) = (doc, WallOf(doc));
        rules ??= new FamilyRules(doc, parameters, Labels(doc), () => Look(doc));
        Rides = Enumerable.Range(0, 3).Select(i => rules[$"zero {i}"] is not { Fixed: true }).ToArray();
        foreach (var (p, axis) in Level(doc))
        {
            if (rules[p.UniqueId] is not { } place) continue;
            Planes.Add((axis, place, p.GetReference()));
            if (NameOf(p) is { } name) Places.TryAdd(name, place);
        }
        // Families that stand on a floor may have no plane there, only the level.
        if (!Planes.Any(p => p.Axis == 2 && p.Place.Key == "0") && !Rides[2] && new FilteredElementCollector(doc).OfClass(typeof(Level)).FirstElement() is Level level)
            Planes.Add((2, new Expression.Number(0), level.GetPlaneReference()));
        if (Wall is not null)
            foreach (var (face, side) in new[] { (Outer, ShellLayerType.Exterior), (Inner, ShellLayerType.Interior) })
                if (!Planes.Any(p => p.Axis == 1 && p.Place.Key == face.Key)) Planes.Add((1, face, HostObjectUtils.GetSideFaces(Wall, side)[0]));
    }

    /// <summary>The parameters that hold some dimension.</summary>
    public static HashSet<string> Labels(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>().Select(LabelOf).OfType<string>().ToHashSet();
    static string? LabelOf(Dimension d)
    {
        // Revit does not say which dimensions may have one: it refuses to answer.
        try { return d.FamilyLabel?.Definition.Name; }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
    }

    /// <summary>Where the faces of the wall are now.</summary>
    public Dictionary<string, double> Faces => Wall is null ? [] : FacesAt(Wall.Width.Mm());
    public static Dictionary<string, double> FacesAt(double thickness) => new() { [Outer.Of] = thickness / 2, [Inner.Of] = -thickness / 2 };
    /// <summary>It goes with a face of the wall, which no parameter knows.</summary>
    public static bool Walled(Expression e) => e.Names().Any(n => n == Outer.Of || n == Inner.Of);

    /// <summary>The plane something is drawn in, and which way it looks along its axis.</summary>
    public (SketchPlane Plane, int Way) Flat(Facing on, double at = 0)
    {
        if (at != 0 || !Rides[on.N]) return (SketchPlane.Create(doc, on.PlaneAt(at + Zero().DotProduct(Facing.Axes[on.N]).Mm())), 1);
        var flat = SketchPlane.Create(doc, ZeroPlane(doc, on.N)!.Id);
        return (flat, Math.Sign(flat.GetPlane().Normal.DotProduct(Facing.Axes[on.N])));
    }
}
