using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The solid bodies of any element, and what two of them share.</summary>
static class Bodies
{
    public static List<Solid> Of(Element e) => Plan.Bodies(e).Where(s => s.Volume > 1e-9).ToList();

    static readonly HashSet<BuiltInCategory> Coverable =
    [
        BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
        BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory,
    ];

    /// <summary>What a pipe or a duct is clad with: an element of its own in Revit, without a level and in another category.</summary>
    public static IEnumerable<Element> Cover(Element e) => e.Category is { } c && Coverable.Contains(c.BuiltInCategory) && e is MEPCurve or FamilyInstance && InsulationLiningBase.GetInsulationIds(e.Document, e.Id) is { } on
        ? on.Select(e.Document.GetElement) : [];

    /// <summary>A sleeve with its hollow filled, from the end that has a hole in it to the other one. Solid: it had none, as a pipe drawn for a sleeve.</summary>
    public static (Solid Whole, bool Solid) Filled(Solid s)
    {
        if (s.Faces.OfType<PlanarFace>().Where(f => f.EdgeLoops.Size > 1).MaxBy(f => f.Area) is not { } end) return (s, true);
        var deep = s.Edges.Cast<Edge>().SelectMany(e => e.Tessellate()).Max(p => (end.Origin - p).DotProduct(end.FaceNormal));
        return (GeometryCreationUtilities.CreateExtrusionGeometry([end.GetEdgesAsCurveLoops().MaxBy(l => l.GetExactLength())!], -end.FaceNormal, deep), false);
    }

    /// <summary>The box around a solid, along the axes of the project.</summary>
    public static (XYZ Min, XYZ Max) Box(Solid s) => s.GetBoundingBox() is var box ? Query.Around(box.Transform, box.Min, box.Max) : default;

    /// <summary>The part both solids fill, or null. Throws where Revit cannot work it out.</summary>
    public static Solid? Common(Solid a, Solid b) =>
        BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Intersect) is { Volume: > 1e-7 } shared ? shared : null;

    /// <summary>What is left of the first out of the second, or null.</summary>
    public static Solid? Outside(Solid a, Solid b) =>
        BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Difference) is { Volume: > 1e-7 } rest ? rest : null;

    /// <summary>Whether the bodies overlap or lie against each other: a face of one, moved by a millimetre, then runs into the other.</summary>
    public static bool Touch(List<Solid> first, List<Solid> second)
    {
        XYZ[] ways = [XYZ.Zero, XYZ.BasisX, -XYZ.BasisX, XYZ.BasisY, -XYZ.BasisY, XYZ.BasisZ, -XYZ.BasisZ];
        foreach (var way in ways)
        {
            var moved = second.Select(s => way.IsZeroLength() ? s : SolidUtils.CreateTransformed(s, Transform.CreateTranslation(way * 1.0.Ft()))).ToList();
            foreach (var a in first)
                foreach (var b in moved)
                {
                    try { if (Common(a, b) is not null) return true; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                }
        }
        return false;
    }
}
