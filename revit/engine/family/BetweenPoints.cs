using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Bodies of a family that is set by points: bars from one to another and plates over several. They go wherever the points are put.</summary>
sealed class BetweenPoints(Document doc, FamilyMaker maker, FamilyShapes now)
{
    Autodesk.Revit.Creation.FamilyItemFactory Make => doc.FamilyCreate;
    List<ReferencePoint> points = PointsOf(doc);

    public static bool Is(Document doc) => AdaptiveComponentFamilyUtils.IsAdaptiveComponentFamily(doc.OwnerFamily);
    /// <summary>The points it is set by, one after another.</summary>
    public static List<ReferencePoint> PointsOf(Document doc)
    {
        // Only a point that a family is set by has a number, and for any other Revit refuses to answer.
        int Number(ReferencePoint p) { try { return AdaptiveComponentFamilyUtils.GetPlacementNumber(doc, p.Id); } catch (Autodesk.Revit.Exceptions.ApplicationException) { return 0; } }
        return !Is(doc) ? [] : new FilteredElementCollector(doc).OfClass(typeof(ReferencePoint)).Cast<ReferencePoint>().Select(p => (Point: p, Number: Number(p))).Where(p => p.Number > 0).OrderBy(p => p.Number).Select(p => p.Point).ToList();
    }

    /// <summary>Sets the points, but for a family that has them already.</summary>
    public void Points(List<XYZ> at)
    {
        if (points.Count == at.Count) return;
        points = at.Select(p => Make.NewReferencePoint(p)).ToList();
        foreach (var p in points) AdaptiveComponentFamilyUtils.MakeAdaptivePoint(doc, p.Id, AdaptivePointType.PlacementPoint);
        doc.Regenerate();
    }

    public Autodesk.Revit.DB.Form Draw(Body b)
    {
        var made = b.Shape == "bar" ? Bar(b) : Plate(b);
        Note.Write(made, new JsonObject { ["body"] = b.Name, ["asked"] = b.Asked.DeepClone() });
        doc.Regenerate();
        maker.Look(made, b.Looks);
        return made;
    }

    CurveByPoints Way(int from, int to)
    {
        var ends = new ReferencePointArray();
        ends.Append(points[from - 1]);
        ends.Append(points[to - 1]);
        var way = Make.NewCurveByPoints(ends);
        way.IsReferenceLine = true;
        doc.Regenerate();
        return way;
    }

    Autodesk.Revit.DB.Form Bar(Body b)
    {
        var way = Way(b.Between[0], b.Between[1]);
        var along = ((Line)way.GeometryCurve).Direction;
        // A section at one place would change its size there and keep the old one at both ends.
        var ends = new[] { 0, 1 }.Select(Section).ToList();
        if (ends[0].Lines[0].GeometryCurve is Arc { IsBound: false } first && ends[1].Lines[0].GeometryCurve is Arc second)
        {
            // Revit draws a bar from the beginning of one circle to that of the other, and puts them where it likes: a quarter apart, and the bar is twisted to two thirds of itself.
            var turn = ends[1].At.get_Parameter(BuiltInParameter.POINT_ELEMENT_ROTATION_ANGLE);
            turn.Set((turn.AsDouble() + first.XDirection.AngleOnPlaneTo(second.XDirection, along)) % (2 * Math.PI));
            doc.Regenerate();
        }
        var (path, sections) = (new ReferenceArray(), new ReferenceArrayArray());
        path.Append(way.GeometryCurve.Reference);
        foreach (var (_, lines) in ends)
        {
            var section = new ReferenceArray();
            foreach (var line in lines) section.Append(line.GeometryCurve.Reference);
            sections.Append(section);
        }
        return Make.NewSweptBlendForm(!b.Cut, path, sections);

        (ReferencePoint At, List<ModelCurve> Lines) Section(int end)
        {
            var at = Make.NewReferencePoint(doc.Application.Create.NewPointOnEdge(way.GeometryCurve.Reference, new PointLocationOnCurve(PointOnCurveMeasurementType.NormalizedCurveParameter, end, PointOnCurveMeasureFrom.Beginning)));
            doc.Regenerate();
            var across = new[] { at.GetCoordinatePlaneReferenceXY(), at.GetCoordinatePlaneReferenceYZ(), at.GetCoordinatePlaneReferenceXZ() }
                .Select(r => SketchPlane.Create(doc, r)).First(p => Math.Abs(p.GetPlane().Normal.DotProduct(along)) > 1 - 1e-6);
            var curves = now.Across(b, at.Position).ToList();
            // Of the two halves of a circle only the one that is measured would go with the parameter.
            if (b.Section.Diameter is not null && curves[0] is Arc half) curves = [Arc.Create(half.Center, half.Radius, 0, 2 * Math.PI, half.XDirection, half.YDirection)];
            var lines = curves.Select(c => Make.NewModelCurve(c, across)).ToList();
            doc.Regenerate();
            if (b.Section.Sizes.Any(e => !e.Fixed)) Follow(b, lines, along);
            return (at, lines);
        }
    }

    /// <summary>A circle takes a parameter for its size where some view of the family looks along the bar.</summary>
    void Follow(Body b, List<ModelCurve> lines, XYZ along)
    {
        var facing = Facing.All.FirstOrDefault(f => Math.Abs(Facing.Axes[f.N].DotProduct(along)) > 1 - 1e-6);
        if (b.Section.Diameter is null || facing is null)
            throw new Refusal("not_supported", $"Body '{b.Name}': a size from a parameter is possible only for a round bar that in its initial position (points) runs along x, y or z. Otherwise write the size as a number", b.At);
        maker.Label(Make.NewDiameterDimension(maker.ViewOf(facing), lines[0].GeometryCurve.Reference, lines[0].GeometryCurve.Evaluate(0.3, false)), b.Section.Diameter);
    }

    Autodesk.Revit.DB.Form Plate(Body b)
    {
        var around = new ReferenceArray();
        for (int i = 0; i < b.Between.Length; i++) around.Append(Way(b.Between[i], b.Between[(i + 1) % b.Between.Length]).GeometryCurve.Reference);
        var (from, to) = (now.Of(b.From), now.Of(b.To));
        var made = Make.NewFormByThickenSingleSurface(!b.Cut, Make.NewFormByCap(true, around), now.Normal(b) * to.Ft());
        doc.Regenerate();
        maker.Tell(made, BuiltInParameter.LOCKED_BASE_OFFSET, b.From, -1);
        maker.Tell(made, BuiltInParameter.LOCKED_TOP_OFFSET, b.To, 1);
        return made;
    }
}
