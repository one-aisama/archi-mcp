using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A round column: millimetres along its axis from below, and from the axis outwards.</summary>
/// <param name="Start">What bars have to keep from the lower end, zero when it stands on other concrete; End is the same above.</param>
/// <param name="Lost">How much higher it was before what is joined to it has cut its top off.</param>
sealed record Pillar(Transform Axes, double Radius, double Length, double Cover, double Start, double End, double Lost)
{
    public XYZ At(double along, double radius, double angle) => Axes.OfPoint(new(along.Ft(), radius.Ft() * Math.Cos(angle), radius.Ft() * Math.Sin(angle)));

    /// <summary>Null when the element is not a round one.</summary>
    public static Pillar? Of(FamilyInstance f, Covers covers)
    {
        var whole = Block.Whole(f);
        if (whole.Count != 1 || whole[0].Faces.OfType<CylindricalFace>().ToList() is not { Count: > 0 } round) return null;
        var (axis, centre, radius) = (round[0].Axis.Normalize(), round[0].Origin, round[0].get_Radius(0).GetLength());
        if (axis.Z < 0) axis = -axis;
        var ends = Block.Points(Plan.Bodies(f)).Select(p => (p - centre).DotProduct(axis)).ToList();
        var full = Block.Points(whole).Select(p => (p - centre).DotProduct(axis)).ToList();
        if (Math.Abs(whole[0].Volume / (Math.PI * radius * radius * (full.Max() - full.Min())) - 1) > 1e-3) return null;
        var side = axis.CrossProduct(Math.Abs(axis.X) < 0.9 ? XYZ.BasisX : XYZ.BasisY).Normalize();
        double End(XYZ way) => covers.Shows(way) ? covers.Over(way) : 0;
        return new(new Transform(Transform.Identity) { Origin = centre + axis * ends.Min(), BasisX = axis, BasisY = side, BasisZ = axis.CrossProduct(side) }, radius.Mm(),
            (ends.Max() - ends.Min()).Mm(), covers.Round, End(-axis), End(axis), (full.Max() - ends.Max()).Mm());
    }
}

/// <summary>
/// A rectangular piece of concrete, seen along the way its bars go: a column from below, a beam from its start, a footing along its
/// length. Millimetres: X along, Y and Z across from the middle.
/// </summary>
sealed class Block
{
    public enum Side { Start, End, Left, Right, Bottom, Top }

    /// <summary>From the axes of the block to the model, in feet.</summary>
    public Transform Axes { get; private init; } = Transform.Identity;
    public double Length { get; private init; }
    public double Width { get; private init; }
    public double Height { get; private init; }
    /// <summary>How much longer it was before what is joined to it has cut its end off.</summary>
    public double Lost { get; private init; }
    Covers covers = null!;

    /// <summary>What bars keep from a side of the block.</summary>
    public double Cover(Side side) => covers.Over(Look(side));
    /// <summary>What a bar has to keep from an end of the block: a side pressed to other concrete asks for nothing.</summary>
    public double End(Side side) => Shows(side) ? Cover(side) : 0;
    /// <summary>False when this side is pressed to other concrete.</summary>
    public bool Shows(Side side) => covers.Shows(Look(side));
    XYZ Look(Side side) => side switch
    {
        Side.Start => Way(-1, 0, 0), Side.End => Way(1, 0, 0), Side.Left => Way(0, 1, 0), Side.Right => Way(0, -1, 0), Side.Bottom => Way(0, 0, -1), _ => Way(0, 0, 1),
    };
    public XYZ At(double x, double y, double z) => Axes.OfPoint(new(x.Ft(), y.Ft(), z.Ft()));

    /// <summary>The way one of the axes goes in the model.</summary>
    public XYZ Way(double x, double y, double z) => Axes.OfVector(new(x, y, z));

    /// <param name="along">Axes with X along the bars and Z up, or across them where they stand; the place of the origin does not matter.</param>
    public static Block Of(Element host, Transform along, Covers covers, string at)
    {
        // Slabs and columns joined to it cut pieces out of it, but its bars go by the whole shape.
        var whole = host is FamilyInstance f ? Whole(f) : Plan.Bodies(host).ToList();
        if (whole.Count == 0) throw new Refusal("not_supported", $"'{host.Name}' has no solid to lay bars out by", at);
        var back = along.Inverse;
        (XYZ Min, XYZ Max) Reach(IEnumerable<Solid> solids)
        {
            var points = Points(solids).Select(back.OfPoint).ToList();
            return (new(points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z)), new(points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z)));
        }
        var (min, max) = Reach(whole);
        var (width, height) = (max.Y - min.Y, max.Z - min.Z);
        if (Math.Abs(whole.Sum(s => s.Volume) / ((max.X - min.X) * width * height) - 1) > 1e-3)
            throw new Refusal("not_supported", $"'{host.Name}' is not a rectangular prism: its bars are laid out as rows with rebar", at);
        // Where it really ends is seen on what is left of it.
        var (from, to) = Reach(Plan.Bodies(host).ToList()) is var real && host is FamilyInstance ? (real.Min.X, real.Max.X) : (min.X, max.X);
        return new()
        {
            Axes = new Transform(along) { Origin = along.OfPoint(new(from, (min.Y + max.Y) / 2, (min.Z + max.Z) / 2)) }, Length = (to - from).Mm(), Width = width.Mm(), Height = height.Mm(),
                Lost = (max.X - to).Mm(), covers = covers,
        };
    }

    /// <summary>Points of all the edges. The list that a body keeps of its own edges may lack some of a column that is cut, the faces know them all.</summary>
    public static IEnumerable<XYZ> Points(IEnumerable<Solid> solids) =>
        solids.SelectMany(s => s.Faces.Cast<Face>()).SelectMany(f => f.EdgeLoops.Cast<EdgeArray>()).SelectMany(l => l.Cast<Edge>()).SelectMany(e => e.Tessellate());

    /// <summary>The shape of the family itself, before anything joined to it cuts it.</summary>
    public static List<Solid> Whole(FamilyInstance f)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        static IEnumerable<Solid> Walk(GeometryElement? g) => g is null ? []
            : g.SelectMany(x => x switch { Solid s => [s], GeometryInstance i => Walk(i.GetInstanceGeometry()), _ => Enumerable.Empty<Solid>() });
        return Walk(f.GetOriginalGeometry(options)).Where(s => s.Volume > 0).Select(s => SolidUtils.CreateTransformed(s, f.GetTransform())).ToList();
    }
}
