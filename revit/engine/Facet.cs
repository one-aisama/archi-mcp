using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A side of a wall or of a slab as on a drawing: places on a wall are told by the distance from its start and by their
/// height, as those of openings are, places on a slab as on the plan. A side that leans is seen level or from above. In feet.
/// </summary>
sealed class Facet
{
    /// <summary>From the drawing to the model. Its Z goes across the drawing.</summary>
    readonly Transform sheet = Transform.Identity;
    /// <summary>The height that heights on a wall are counted from.</summary>
    public readonly double Up;
    /// <summary>What a request calls by one name: for a part of a stacked wall that is the whole wall.</summary>
    public readonly HostObject Whole;
    /// <summary>The flat faces of that side: more than one when openings cut a wall into pieces, a slab is bent or a wall is stacked.</summary>
    public readonly IReadOnlyList<Plot> Plots;

    /// <summary>The sides that such an element has.</summary>
    public static string[] Sides(Element e) => e switch { Wall => ["outside", "inside"], Floor or Ceiling or RoofBase => ["top", "bottom"], _ => [] };

    public Facet(HostObject e, string side)
    {
        IEnumerable<HostObject> bearers = [e];
        Whole = e;
        if (e is Wall wall)
        {
            var stack = Stack.Of(wall);
            (sheet, Up, Whole, bearers) = (new WallShape(stack).Side(0), stack.Zero.Ft(), stack.Whole, stack.Walls);
        }
        Plots = bearers.SelectMany(b => Surfaces.On(b, side).OfType<PlanarFace>().Select(f => new Plot(this, b, f))).ToList();
    }

    XYZ Seen(XYZ p) => Plan.Down(sheet.Inverse.OfPoint(p));
    Curve Seen(Curve c) => Plan.Flat(c, sheet.Inverse.OfPoint);

    /// <summary>The lines by which something divides a face here. Null when it divides another side.</summary>
    public List<Curve>? Drawn(FaceSplitter e) =>
        e.GetBoundaries().SelectMany(l => l).ToList() is { Count: > 0 } lines && Plots.Any(p => p.Bearer.Id == e.SplitElementId && lines.All(p.Has)) ? lines.Select(Seen).ToList() : null;

    /// <summary>One face, or one of the parts that lines split it into: its outline and the holes in it.</summary>
    public sealed class Plot
    {
        readonly Facet of;
        /// <summary>The element that has the face.</summary>
        public readonly HostObject Bearer;
        public readonly PlanarFace Face;
        public readonly Figure Around;
        public readonly IReadOnlyList<Curve> Edges;
        readonly IReadOnlyList<Figure> holes;
        IReadOnlyList<Plot>? parts;
        XYZ? middle;

        public Plot(Facet of, HostObject bearer, PlanarFace face)
        {
            (this.of, Bearer, Face) = (of, bearer, face);
            var all = Figure.Drawn(face.GetEdgesAsCurveLoops().SelectMany(l => l).Select(of.Seen), Transform.Identity).OrderByDescending(f => f.Area).ToList();
            (Around, holes, Edges) = (all[0], all[1..], all.SelectMany(f => f.Sides).ToList());
        }

        /// <summary>The parts it is split into, or itself.</summary>
        public IReadOnlyList<Plot> Parts => parts ??= Face.HasRegions ? Face.GetRegions().OfType<PlanarFace>().Select(f => new Plot(of, Bearer, f)).ToList() : [this];

        /// <summary>Who looks straight at the face sees the drawing from behind, so that left and right change places.</summary>
        public bool IsMirrored => of.sheet.BasisZ.DotProduct(Face.FaceNormal) < 0;

        /// <summary>The line lies in the plane of the face.</summary>
        public bool Has(Curve c) => new[] { 0, 0.5, 1 }.All(t => Math.Abs((c.Evaluate(t, true) - Face.Origin).DotProduct(Face.FaceNormal)).Mm() < 0.01);
        /// <summary>The place is on the face, not in a hole in it and not on an edge.</summary>
        public bool Covers(XYZ p) => Edges.Min(e => e.Distance(p)).Mm() > Sheet.LengthTolerance && Around.Holds(p.X, p.Y) && !holes.Any(h => h.Holds(p.X, p.Y));

        /// <summary>What of an outline lies on the face, not on its edges and not on the lines that are there already.</summary>
        public List<Curve> Inside(Figure outline, IReadOnlyCollection<Curve> there) =>
            outline.Sides.SelectMany(s => Figure.Cut(s, Edges.Concat(there))).Where(c => c.Evaluate(0.5, true) is var middle && Covers(middle) && !there.Any(t => t.Distance(middle).Mm() <= Sheet.LengthTolerance)).ToList();

        /// <summary>A place well inside: midway between the edges on one of some lines up the face, the farthest from every edge.</summary>
        public XYZ Middle => middle ??= Between().Where(Covers).DefaultIfEmpty(of.Seen(Surfaces.Middle(Face))).MaxBy(p => Edges.Min(e => e.Distance(p)))!;

        IEnumerable<XYZ> Between()
        {
            const int Lines = 16;
            foreach (var x in Enumerable.Range(0, Lines).Select(i => Around.Left + (Around.Right - Around.Left) * (i + 0.4) / Lines))
            {
                var heights = holes.Append(Around).SelectMany(f => f.Heights(x)).Order().ToList();
                for (int i = 0; i + 1 < heights.Count; i += 2) yield return new(x, (heights[i] + heights[i + 1]) / 2, 0);
            }
        }

        /// <summary>The face goes through the drawing at an angle, so an arc on the one is no arc on the other.</summary>
        bool Tilted => Math.Abs(of.sheet.BasisZ.DotProduct(Face.FaceNormal)) < 1 - 1e-9;

        /// <summary>A place on the drawing, on the face itself.</summary>
        public XYZ On(XYZ p)
        {
            var (there, across) = (of.sheet.OfPoint(p), of.sheet.BasisZ);
            return there + across * ((Face.Origin - there).DotProduct(Face.FaceNormal) / across.DotProduct(Face.FaceNormal));
        }

        public Curve On(Curve c)
        {
            var (from, to) = (On(c.GetEndPoint(0)), On(c.GetEndPoint(1)));
            if (c is Line) return Line.CreateBound(from, to);
            return Tilted ? throw new Refusal("not_supported", "A zone cannot be outlined with an arc on a slanted face: use straight sides") : Arc.Create(from, to, On(c.Evaluate(0.5, true)));
        }
    }
}
