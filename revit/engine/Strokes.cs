using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A line as a view draws it, with its pen. The width is that on paper, in feet.</summary>
sealed record Stroke(ElementId Of, IReadOnlyList<XYZ> Points, double Width, ElementId Pattern, (byte Red, byte Green, byte Blue) Color)
{
    public bool SamePen(Stroke other) => Math.Abs(Width - other.Width) < 1e-7 && Pattern == other.Pattern && Color == other.Color;

    /// <summary>How far a point is from the line on the screen.</summary>
    public double Off(View view, XYZ p) => Foot(view, p).Off;
    /// <summary>The place on the line that is nearest to the point on the screen.</summary>
    public XYZ Nearest(View view, XYZ p) => Foot(view, p).At;

    /// <summary>The other line goes along this one through the point, not across it.</summary>
    public bool Over(View view, Stroke other, XYZ p)
    {
        var (one, two) = (Foot(view, p), other.Foot(view, p));
        return Math.Abs(one.Off - two.Off).Mm() < 0.5 && Math.Abs(one.Way.X * two.Way.Y - one.Way.Y * two.Way.X) < 0.01;
    }

    (double Off, XYZ At, XYZ Way) Foot(View view, XYZ p)
    {
        XYZ Flat(XYZ v) => new(v.DotProduct(view.RightDirection), v.DotProduct(view.UpDirection), 0);
        return Points.Zip(Points.Skip(1), (from, to) =>
        {
            var (start, way) = (Flat(from - p), Flat(to - from));
            var along = way.GetLength() < 1e-9 ? 0 : Math.Clamp(-start.DotProduct(way) / way.DotProduct(way), 0, 1);
            return ((start + way * along).GetLength(), from + (to - from) * along, way.Normalize());
        }).MinBy(f => f.Item1);
    }
}

/// <summary>
/// The lines of some elements as a view draws them. No property tells how Revit's own tools have changed the lines of a
/// view, but its export of a flat view does.
/// </summary>
sealed class Strokes : IExportContext2D
{
    readonly HashSet<ElementId> which;
    readonly List<Stroke> found = [];
    readonly List<string> words = [];
    ElementId now = ElementId.InvalidElementId;

    Strokes(IEnumerable<ElementId> which) => this.which = [.. which];

    public static List<Stroke> Read(View view, params ElementId[] which) => See(view, which).found;
    /// <summary>What is written there.</summary>
    public static List<string> Words(View view, params ElementId[] which) => See(view, which).words;
    /// <summary>Those of them that have any line there: what stands behind something else has none.</summary>
    public static HashSet<ElementId> Drawn(View view, IEnumerable<ElementId> which) => See(view, which).found.Select(s => s.Of).ToHashSet();

    static Strokes See(View view, IEnumerable<ElementId> which)
    {
        var seen = new Strokes(which);
        using var export = new CustomExporter(view.Document, seen) { IncludeGeometricObjects = true, Export2DIncludingAnnotationObjects = true, ShouldStopOnError = true };
        export.Export(new List<ElementId> { view.Id });
        return seen;
    }

    void Add(IEnumerable<XYZ> points, LineProperties pen)
    {
        if (which.Contains(now)) found.Add(new(now, points.ToList(), pen.LineWidth, pen.PatternId, (pen.Color.Red, pen.Color.Green, pen.Color.Blue)));
    }

    public RenderNodeAction OnElementBegin2D(ElementNode node) => which.Contains(now = node.ElementId) ? RenderNodeAction.Proceed : RenderNodeAction.Skip;
    public void OnElementEnd2D(ElementNode node) => now = ElementId.InvalidElementId;
    public void OnLineSegment(LineSegment line) => Add([line.StartPoint, line.EndPoint], line.LineProperties);
    public void OnPolylineSegments(PolylineSegments line) => Add(line.GetVertices(), line.LineProperties);
    public RenderNodeAction OnCurve(CurveNode node) => RenderNodeAction.Proceed;
    public RenderNodeAction OnPolyline(PolylineNode node) => RenderNodeAction.Proceed;
    public RenderNodeAction OnFaceEdge2D(FaceEdgeNode node) => RenderNodeAction.Proceed;
    public RenderNodeAction OnFaceSilhouette2D(FaceSilhouetteNode node) => RenderNodeAction.Proceed;

    public bool Start() => true;
    public void Finish() { }
    public bool IsCanceled() => false;
    public RenderNodeAction OnViewBegin(ViewNode node) => RenderNodeAction.Proceed;
    public void OnViewEnd(ElementId view) { }
    public RenderNodeAction OnElementBegin(ElementId element) => RenderNodeAction.Proceed;
    public void OnElementEnd(ElementId element) { }
    public RenderNodeAction OnInstanceBegin(InstanceNode node) => RenderNodeAction.Proceed;
    public void OnInstanceEnd(InstanceNode node) { }
    public RenderNodeAction OnLinkBegin(LinkNode node) => RenderNodeAction.Skip;
    public void OnLinkEnd(LinkNode node) { }
    public RenderNodeAction OnFaceBegin(FaceNode node) => RenderNodeAction.Proceed;
    public void OnFaceEnd(FaceNode node) { }
    public void OnRPC(RPCNode node) { }
    public void OnLight(LightNode node) { }
    public void OnMaterial(MaterialNode node) { }
    public void OnPolymesh(PolymeshTopology node) { }
    public void OnText(TextNode node) { if (which.Contains(now)) words.Add(node.Text); }
}
