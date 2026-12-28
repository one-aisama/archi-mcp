using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The way back from a reference of Revit to 'grid, level, plane, wall, opening or element, and part', for dimensions and
/// marks that a person has put. What the commands have no words for is told under 'cannot'.
/// </summary>
static class Holds
{
    /// <summary>The item, and where the thing is, when that can be told: the chain is read in the order of the places.</summary>
    /// <param name="mark">Where a mark stands: of several faces of a roof or a slab it holds on to the one that is there.</param>
    public static (JsonObject Item, XYZ? At) Of(Work work, View view, Reference reference, XYZ? mark = null)
    {
        try
        {
            var (doc, near) = (work.Doc, mark is null ? null : Near.On(view, mark, "read"));
            if (reference.LinkedElementId != ElementId.InvalidElementId) return OfLinked(work, view, reference, near) ?? Cannot("face of a linked file that a command cannot name");
            if (doc.GetElement(reference.ElementId) is not { } element) return Cannot("what it held on to is deleted");
            var key = Sides.Key(doc, reference);
            (JsonObject, XYZ?)? As(string field, string? part, bool probe = false)
            {
                var item = new JsonObject { [field] = element.UniqueId };
                if (part is not null) item["part"] = part;
                try
                {
                    var side = Sides.Of(work, view, Args.Check(item.DeepClone(), Sides.Item, "read"), probe, near);
                    return Sides.Key(doc, side.Reference) == key ? (item, side.Point) : null;
                }
                catch (Refusal) { return null; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
            }
            (JsonObject, XYZ?)? AnyOf(string field, params string[] parts) => parts.Select(p => As(field, p)).FirstOrDefault(x => x is not null);

            switch (element)
            {
                case Grid grid: return (new() { ["grid"] = grid.UniqueId }, grid.Curve.GetEndPoint(0));
                case Level level: return (new() { ["level"] = level.UniqueId }, new XYZ(0, 0, level.ProjectElevation));
                case ReferencePlane plane: return (new() { ["plane"] = plane.UniqueId }, plane.BubbleEnd);
                // Of a curtain wall only a trial tells which of its numbered references it is.
                case Wall { WallType.Kind: WallKind.Curtain }: return new[] { "center", "start", "end" }.Select(p => As("wall", p, probe: true)).FirstOrDefault(x => x is not null) ?? Cannot("a face or edge of a curtain wall, not its axis and not an end");
                case CurtainGridLine line: return OfGrid(doc, line) ?? Cannot("a grid line of a glazed roof or of a curtain wall not made from a wall");
                case Wall wall: return AnyOf("wall", "outside", "inside", "start", "end", "top", "bottom") ?? OfWall(work, view, wall, reference);
                case Opening opening: return AnyOf("opening", "left", "right", "top", "bottom") ?? Cannot("an opening edge that is not an outermost one");
                case FamilyInstance family:
                    return AnyOf("element", "left", "right", "front", "back", "center_left_right", "center_front_back", "center_elevation", "top", "bottom")
                        ?? (Sides.Axis(view, family) is { } axis && Sides.Key(doc, axis.Reference) == key ? As("element", "center_left_right") : null) ?? Cannot(
                        new[] { FamilyInstanceReferenceType.StrongReference, FamilyInstanceReferenceType.WeakReference }.Any(t => family.GetReferences(t).Any(r => Sides.Key(doc, r) == key))
                            ? $"a reference plane of family '{family.Symbol.FamilyName}' without a standard name" : $"a face or edge of family '{family.Symbol.FamilyName}', not a reference plane");
                case CurveElement:
                    return As("element", null) ?? AnyOf("element", "start", "end") ?? Cannot("a point of a line, not an end and not the whole line");
                case HostObject:
                    return AnyOf("element", "top", "bottom", "ridge") ?? Cannot($"a side face, an edge or not a main face: {work.Words(element)}");
                case StairsLanding:
                    return AnyOf("element", "top", "bottom") ?? Cannot($"an edge of a stair landing, not its top or bottom: {work.Words(element)}");
                default:
                    return Cannot($"geometry of something a command cannot name: {work.Words(element)}");
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { return Cannot($"Revit does not say what it holds on to: {e.Message}"); }
    }

    static (JsonObject, XYZ?) Cannot(string what, XYZ? at = null) => (new() { ["cannot"] = what }, at);

    /// <summary>An axis or a level of a linked file, a face of its wall, slab or roof.</summary>
    static (JsonObject, XYZ?)? OfLinked(Work work, View view, Reference reference, Near? near)
    {
        if (work.Doc.GetElement(reference.ElementId) is not RevitLinkInstance link || link.GetLinkDocument()?.GetElement(reference.LinkedElementId) is not { } element) return null;
        var key = Sides.Key(work.Doc, reference);
        foreach (var part in element switch { Grid or Level or ReferencePlane => new string?[] { null }, Wall => ["outside", "inside", "start", "end", "top", "bottom"], _ => ["top", "bottom", "ridge"] })
            try
            {
                var item = new JsonObject { ["link"] = link.UniqueId, ["in_link"] = element.UniqueId };
                if (part is not null) item["part"] = part;
                var side = Sides.Of(work, view, Args.Check(item.DeepClone(), Sides.Item, "read"), probe: false, near);
                if (Sides.Key(work.Doc, side.Reference) == key) return (item, side.Point);
            }
            catch (Refusal) { }
        return null;
    }

    /// <summary>A line of the grid of a curtain wall, by its number.</summary>
    static (JsonObject, XYZ?)? OfGrid(Document doc, CurtainGridLine line)
    {
        foreach (var wall in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.WallType.Kind == WallKind.Curtain && CurtainShape.PartsOf(w).Contains(line.Id)))
        {
            var shape = new CurtainShape(wall);
            foreach (var upright in new[] { true, false })
                if (shape.Of(upright).ToList().FindIndex(l => l.Element.Id == line.Id) is var i and >= 0)
                    return (new() { ["wall"] = wall.UniqueId, ["line"] = $"{(upright ? "v" : "h")}{i + 1}" }, line.FullCurve.GetEndPoint(0));
        }
        return null;
    }

    /// <summary>The faces of the core and the axis, the jambs and edges of openings: told by where they are.</summary>
    static (JsonObject, XYZ?) OfWall(Work work, View view, Wall wall, Reference reference)
    {
        var doc = work.Doc;
        (JsonObject, XYZ?) Part(string part, XYZ at) => (new() { ["wall"] = wall.UniqueId, ["part"] = part }, at);
        foreach (var opening in wall.FindInserts(true, false, false, false).Select(doc.GetElement).OfType<Opening>())
        {
            var (item, at) = Of(work, view, opening.Id, reference);
            if (item is not null) return (item, at);
        }
        if (wall.Location is not LocationCurve { Curve: Line axis }) return Cannot("an edge or face of an arc wall");
        var shape = wall.GetGeometryObjectFromReference(reference);
        // '…:SURFACE/17' is an edge or a corner of the face, though Revit hands out the whole face for it.
        if (shape is Edge || reference.ConvertToStableRepresentation(doc).Contains(":SURFACE/")) return Cannot("an edge or corner of a wall face (cutout edge, joint)");
        var outer = (PlanarFace)wall.GetGeometryObjectFromReference(HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior)[0]);
        if (reference.ConvertToStableRepresentation(doc).Contains(":INSTANCE:")) return Cannot("a face or edge of a family built into the wall (window, door), not a reference plane");
        double? depth = null;
        if (shape is PlanarFace face)
        {
            if (Math.Abs(face.FaceNormal.DotProduct(outer.FaceNormal)) > 1 - 1e-6) depth = (outer.Origin - face.Origin).DotProduct(outer.FaceNormal).Mm();
            else if (Math.Abs(face.FaceNormal.DotProduct(axis.Direction)) > 1 - 1e-6) return Cannot("a reveal of a wall opening for a window or door", face.Origin);
        }
        // The numbered references of the core and the axis give no face of their own: a trial dimension tells how deep they are.
        else if (reference.ConvertToStableRepresentation(doc).Contains(":-9999:")) depth = Depth(doc, view, outer, HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior)[0], reference);
        if (depth is not { } deep) return Cannot("a wall face outside its usual places", (shape as PlanarFace)?.Origin);
        foreach (var part in new[] { "center", "core_outside", "core_inside", "outside", "inside" })
            if (Math.Abs(WallShape.DepthMm(wall.WallType, part) - deep) <= Sheet.LengthTolerance)
                return Part(part, outer.Origin - outer.FaceNormal * deep.Ft());
        return Cannot($"a wall layer face at depth {Math.Round(deep, 1)} mm from the exterior one", outer.Origin - outer.FaceNormal * deep.Ft());
    }

    static (JsonObject?, XYZ?) Of(Work work, View view, ElementId opening, Reference reference)
    {
        var uid = work.Doc.GetElement(opening).UniqueId;
        foreach (var part in new[] { "left", "right", "top", "bottom" })
        {
            var item = new JsonObject { ["opening"] = uid, ["part"] = part };
            try
            {
                var side = Sides.Of(work, view, Args.Check(item.DeepClone(), Sides.Item, "read"), probe: false);
                if (Sides.Key(work.Doc, side.Reference) == Sides.Key(work.Doc, reference)) return (item, side.Point);
            }
            catch (Refusal) { }
        }
        return (null, null);
    }

    /// <summary>How deep behind the outer face a reference of a wall lies, mm; null when no dimension can be drawn to it.</summary>
    static double? Depth(Document doc, View view, PlanarFace outer, Reference face, Reference other)
    {
        var from = Flat.Onto(view, outer.Origin);
        using var attempt = new Attempt(doc);
        try
        {
            var pair = new ReferenceArray();
            pair.Append(face);
            pair.Append(other);
            var trial = doc.Create.NewDimension(view, Line.CreateBound(from, from - outer.FaceNormal * 10), pair);
            doc.Regenerate();
            return trial.Value?.Mm();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>One of the two ways along a line, the same whichever way Revit keeps it: to the right of the view, else up it.</summary>
    public static XYZ Forward(View view, XYZ way)
    {
        double right = way.DotProduct(view.RightDirection), up = way.DotProduct(view.UpDirection);
        return right < -1e-6 || Math.Abs(right) <= 1e-6 && up < 0 ? -way : way;
    }
}
