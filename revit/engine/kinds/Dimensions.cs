using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>One thing a dimension or a mark holds on to: a reference of Revit and where it really is.</summary>
/// <param name="Normal">Across a flat face or a straight line, that is the way a distance to it is measured.</param>
/// <param name="Round">The arc, when the thing is curved.</param>
sealed record Side(Reference Reference, XYZ Point, XYZ Normal, string At, Arc? Round = null)
{
    /// <summary>The asked point of the view brought onto the face, when the face was looked for by a point.</summary>
    public XYZ? Asked { get; init; }
}

/// <summary>A point of the view at which a face is asked for, and the field that names it.</summary>
/// <param name="Sight">The way to the viewer.</param>
/// <param name="Plane">How far along it the plane of the view stands: what is nearer to him is cut away.</param>
sealed record Near(XYZ Point, XYZ Sight, double Plane, string Where)
{
    public static Near On(View view, XYZ point, string where) => new(point, view.ViewDirection, view.Origin.DotProduct(view.ViewDirection), where);
    /// <summary>The same as it is seen from inside a linked file.</summary>
    public Near Inside(Transform link) => this with { Point = link.Inverse.OfPoint(Point), Sight = link.Inverse.OfVector(Sight), Plane = Plane - link.Origin.DotProduct(Sight) };
}

/// <summary>A change made only to learn something and taken back, whether or not a transaction is already open.</summary>
sealed class Attempt : IDisposable
{
    readonly Transaction? outside;
    readonly SubTransaction? inside;

    public Attempt(Document doc)
    {
        if (doc.IsModifiable) (inside = new SubTransaction(doc)).Start();
        else (outside = new Transaction(doc, "Archi: probe")).Start();
    }

    public void Dispose()
    {
        inside?.RollBack();
        inside?.Dispose();
        outside?.RollBack();
        outside?.Dispose();
    }
}

/// <summary>Finds what 'grid, level, plane, wall, opening or element, and part' means.</summary>
static class Sides
{
    static readonly string[] Named = ["grid", "level", "plane", "wall", "opening", "element", "in_link"];
    static readonly string[] Walls = ["outside", "core_outside", "core_inside", "inside", "center"];
    static readonly (string, FamilyInstanceReferenceType)[] Planes =
    [
        ("left", FamilyInstanceReferenceType.Left), ("right", FamilyInstanceReferenceType.Right), ("center_left_right", FamilyInstanceReferenceType.CenterLeftRight),
        ("front", FamilyInstanceReferenceType.Front), ("back", FamilyInstanceReferenceType.Back), ("center_front_back", FamilyInstanceReferenceType.CenterFrontBack),
        ("top", FamilyInstanceReferenceType.Top), ("bottom", FamilyInstanceReferenceType.Bottom), ("center_elevation", FamilyInstanceReferenceType.CenterElevation),
    ];

    public static Field[] Item =>
    [
        Field.Ref<Grid>("grid", "Grid line") with { Optional = true }, Field.Ref<Level>("level", "Level") with { Optional = true },
        Field.Ref<ReferencePlane>("plane", "Reference plane") with { Optional = true },
        Field.Ref<Wall>("wall", "Wall") with { Optional = true }, Field.Ref<Opening>("opening", "Opening") with { Optional = true },
        Field.Ref<Element>("element", "Family (window, door, column, beam), slab, roof, ceiling, stair landing or line") with { Optional = true },
        new("part", Kind.Choice, "Line: without part, the line itself, start and end are its ends. Wall: outside, core_outside, core_inside, inside, center, start, end, top, bottom. Curtain wall: center is its axis, start, end, top, bottom. Opening: left, right, top, bottom. "
            + "Family: left, right, front, back, center_left_right, center_front_back, center_elevation, top, bottom. Slab, roof, ceiling, stair landing: top, bottom. Roof: also ridge: the ridge or another highest edge")
        {
            Options = [.. Walls, "start", "end", .. Planes.Keys(), "ridge"], Optional = true,
        },
        new("line", Kind.Text, "Curtain grid line instead of part: v1, v2…: vertical from the start, h1, h2…: horizontal from the bottom") { Optional = true, AnyCase = true },
        new("link", Kind.Text, "Linked file: name, file name or uid") { Optional = true, AnyCase = true, Alike = (w, asked, got) => Links.Instance(w, asked)?.UniqueId == got.ToString() },
        new("in_link", Kind.Text, "What is in it, instead of grid, wall and others: grid line and level by name, wall, slab, roof by id in the project, uid or Revit id. part is as for your own") { Optional = true, Alike = (w, asked, got) => InAnyLink(w, asked, got.ToString()) },
        new("cannot", Kind.Text, "Read only: what the user's dimension holds on to when a command cannot name it") { Optional = true, Computed = true },
    ];

    /// <param name="near">For a mark: of several faces the one seen at this point is taken, and the point has to lie on it.</param>
    public static Side Of(Work work, View view, Args item, bool probe, Near? near = null)
    {
        if (item.Has("cannot")) throw new Refusal("not_supported", $"This place cannot be repeated by a command: {item.Text("cannot")}. Name another one", item.At);
        if (item.Has("in_link") || item.Has("link")) return OfLinked(work, view, item, probe, near);
        if (item.Has("line") && !item.Has("wall")) throw new Refusal("bad_args", "line is a curtain grid line: name the curtain wall in field wall", item.Where("line"));
        if (Named.Count(item.Has) != 1) throw new Refusal("bad_args", $"Give exactly one of: {string.Join(", ", Named)}", item.At);
        var part = item.TextOr("part");
        if (item.Has("grid"))
        {
            NoPart(item);
            var grid = work.Get<Grid>(item, "grid");
            return grid.Curve switch
            {
                Line axis => new(new Reference(grid), axis.Origin, XYZ.BasisZ.CrossProduct(axis.Direction), item.At),
                _ => throw new Refusal("not_supported", "The grid line is not straight", item.Where("grid")),
            };
        }
        if (item.Has("level"))
        {
            NoPart(item);
            var level = work.Get<Level>(item, "level");
            return new(level.GetPlaneReference(), new XYZ(0, 0, level.ProjectElevation), XYZ.BasisZ, item.At);
        }
        if (item.Has("plane"))
        {
            NoPart(item);
            var plane = work.Get<ReferencePlane>(item, "plane");
            return new(plane.GetReference(), plane.BubbleEnd, plane.Normal, item.At);
        }
        if (item.Has("wall")) return OfWall(work, view, work.Get<Wall>(item, "wall"), part, item, probe, near);
        if (item.Has("opening")) return OfOpening(item, work.Get<Opening>(item, "opening"), part);
        return work.Get<Element>(item, "element") switch
        {
            Wall wall => OfWall(work, view, wall, part, item, probe, near),
            Opening opening => OfOpening(item, opening, part),
            Grid => throw new Refusal("bad_args", "A grid line is named by field grid", item.Where("element")),
            FamilyInstance family => OfFamily(work, view, family, part, item, near),
            CurveElement line => OfLine(view, line, part, item),
            HostObject slab => OfSlab(work, slab, part, item, near),
            StairsLanding landing => OfLanding(work, landing, part, item, near),
            var other => throw new Refusal("not_supported", $"A dimension cannot be taken to '{work.Words(other)}'", item.Where("element")),
        };
    }

    static Element? InLink(Document there, string asked) =>
        new Work(there).Find(asked, typeof(Element)) ?? (long.TryParse(asked, out var number) ? there.GetElement(new ElementId(number)) : null)
        ?? new FilteredElementCollector(there).WherePasses(new ElementMulticlassFilter([typeof(Grid), typeof(Level), typeof(ReferencePlane)])).FirstOrDefault(e => Work.Same(e.Name, asked));

    static bool InAnyLink(Work work, string asked, string uid) => new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
        .Select(l => l.GetLinkDocument()).Any(d => d?.GetElement(uid) is not null && InLink(d, asked)?.UniqueId == uid);

    /// <summary>The link and what is meant in it.</summary>
    public static (RevitLinkInstance Link, Element Element) Linked(Work work, Args item)
    {
        foreach (var (field, what) in new[] { ("link", "the link"), ("in_link", "the element in it") })
            if (!item.Has(field)) throw new Refusal("bad_args", $"For a dimension to a linked file name {what} too: {field}", item.Where(field));
        var link = item.Seen("link", () => Links.Instance(work, item.Text("link"))) ?? throw new Refusal("not_found", $"There is no link '{item.Text("link")}'. Existing: {Links.Names(work.Doc)}", item.Where("link"));
        var there = link.GetLinkDocument() ?? throw new Refusal("not_supported", $"Link '{link.Name}' is unloaded, link.reload first", item.Where("link"));
        return (link, item.Seen("in_link", () => InLink(there, item.Text("in_link"))) ?? throw new Refusal("not_found", $"There is no '{item.Text("in_link")}' in link '{link.Name}'", item.Where("in_link")));
    }

    /// <summary>An axis, a level, a wall, a slab or a roof of a linked file: it is looked at there as an own one, then brought over to where the link stands.</summary>
    static Side OfLinked(Work work, View view, Args item, bool probe, Near? near)
    {
        if (Named.Count(item.Has) != 1) throw new Refusal("bad_args", "With a link (link) name only in_link and, if needed, part", item.At);
        var (link, element) = Linked(work, item);
        var (there, part, into) = (new Work(element.Document), item.TextOr("part"), link.GetTotalTransform());
        if (element is not (Grid or Level or ReferencePlane or HostObject) or Wall { WallType.Kind: WallKind.Curtain })
            throw new Refusal("not_supported", $"A dimension cannot be placed to '{there.Words(element)}' from a link: in a link, grid lines, levels, ordinary walls, slabs, ceilings and roofs are taken", item.Where("in_link"));
        var inner = new JsonObject { [FieldOf(element)] = element.UniqueId };
        if (part is not null) inner["part"] = part;
        var side = Of(there, view, Args.Check(inner, Item, item.At), probe: false, near?.Inside(into));
        // Revit hands out no reference to a datum of a link, but takes one that is written the way it writes it itself.
        var reference = element is Grid or Level or ReferencePlane ? Reference.ParseFromStableRepresentation(work.Doc, $"{link.UniqueId}:0:RVTLINK:{element.Id.Value}:0:SURFACE") : side.Reference.CreateLinkReference(link);
        if (probe && element is Wall { WallType.Kind: WallKind.Basic } wall && part is not null && Numbers.ContainsKey(part) && WallShape.DepthMm(wall.WallType, part) is var depth)
            reference = Numbered(work.Doc, view, wall, part, reference, into.OfPoint(side.Point + side.Normal * depth.Ft()), into.OfVector(side.Normal), depth, item, r => r.CreateLinkReference(link));
        return side with
        {
            Reference = reference, Point = into.OfPoint(side.Point), Normal = into.OfVector(side.Normal), Round = side.Round?.CreateTransformed(into) as Arc, Asked = side.Asked is { } asked ? into.OfPoint(asked) : null,
        };
    }

    static void NoPart(Args item)
    {
        if (item.Has("part")) throw new Refusal("bad_args", "A grid line, level and plane have no parts", item.Where("part"));
    }

    static Refusal Nothing(Args item) => new("not_supported", "There is no face here that can be picked", item.At);

    static List<PlanarFace> Faces(Element e)
    {
        // Not disposed: the faces live only as long as the options they were asked with.
        var options = new Options { ComputeReferences = true };
        return e.get_Geometry(options).OfType<Solid>().SelectMany(x => x.Faces.Cast<Face>()).OfType<PlanarFace>().Where(f => f.Reference is not null).ToList();
    }

    /// <summary>
    /// Of several faces the one that is seen at a point of the view: a slope of a roof, the part of a slab that falls to a drain. A
    /// face seen edge-on is a line: the nearest one that goes past the point is taken, and the point goes to it across.
    /// </summary>
    static Side Under(Work work, Element of, IEnumerable<(Reference Reference, PlanarFace Face)> faces, Near near, Args item)
    {
        var (sight, plane) = (near.Sight, near.Plane);
        XYZ? On(PlanarFace f)
        {
            double slope = f.FaceNormal.DotProduct(sight), off = (near.Point - f.Origin).DotProduct(f.FaceNormal);
            var loops = f.GetEdgesAsCurveLoops();
            if (Math.Abs(slope) > 1e-6)
            {
                var on = near.Point - sight * (off / slope);
                return f.Project(on) is { Distance: < 1e-3 } || loops.Any(l => l.Any(c => c.Distance(on) < 1.0.Ft())) ? on : null;
            }
            var (across, at) = (f.FaceNormal.CrossProduct(sight), near.Point - f.FaceNormal * off);
            var edges = loops.SelectMany(l => l).Select(c => c.Tessellate()).SelectMany(p => p.Zip(p.Skip(1))).ToList();
            // From the viewer the line of sight goes in and out of the face where it crosses its edges. A point at the very end of the face is on it too.
            foreach (var aside in new[] { 0, 1.0.Ft(), -1.0.Ft() })
            {
                var crossed = edges.Select(e => (A: e.First, B: e.Second, From: (e.First - at).DotProduct(across) + aside, To: (e.Second - at).DotProduct(across) + aside)).Where(e => e.From > 0 != e.To > 0)
                    .Select(e => (e.A + (e.B - e.A) * (e.From / (e.From - e.To))).DotProduct(sight)).OrderDescending().ToList();
                foreach (var pair in crossed.Chunk(2).Where(c => c.Length == 2 && Math.Min(c[0], plane) > c[1]))
                    return at + sight * ((Math.Min(pair[0], plane) + pair[1]) / 2 - at.DotProduct(sight));
            }
            return null;
        }
        var found = faces.Select(f => (f.Reference, f.Face, On: On(f.Face))).Where(x => x.On is not null)
            .OrderBy(x => Math.Abs(x.Face.FaceNormal.DotProduct(sight)) > 1e-6 ? 0 : Math.Abs((near.Point - x.On!).DotProduct(x.Face.FaceNormal))).ThenByDescending(x => x.On!.DotProduct(sight)).FirstOrDefault();
        return found.Face is null ? throw new Refusal("bad_args", $"At this point of the view '{work.Words(of)}' has no such face: the point misses it or is in a hole", near.Where)
            : new(found.Reference, Middle(found.Face), found.Face.FaceNormal, item.At) { Asked = found.On };
    }

    static IEnumerable<(Reference Reference, PlanarFace Face)> Planar(HostObject host, IEnumerable<Reference> faces)
    {
        foreach (var r in faces)
            if (host.GetGeometryObjectFromReference(r) is PlanarFace face) yield return (r, face);
    }

    static XYZ Middle(Face face)
    {
        var box = face.GetBoundingBox();
        return face.Evaluate((box.Min + box.Max) / 2);
    }

    /// <summary>
    /// A curtain wall has no faces of its own. Revit holds its axis and its ends as numbered references, and each line of its grid
    /// as a line.
    /// </summary>
    static Side OfCurtain(Work work, View view, Wall wall, string? part, Args item, bool probe)
    {
        if (((LocationCurve)wall.Location).Curve is not Line axis) throw new Refusal("not_supported", "Arc curtain wall: a dimension cannot be taken to it", item.At);
        if (item.TextOr("line") is { } line)
        {
            if (part is not null) throw new Refusal("bad_args", "Name only one: line or part", item.Where("line"));
            var upright = char.ToLowerInvariant(line[0]) == 'v';
            var lines = new CurtainShape(wall).Of(upright);
            if (char.ToLowerInvariant(line[0]) is not ('v' or 'h') || !int.TryParse(line.AsSpan(1), out var n) || n < 1) throw new Refusal("bad_args", "A grid line is written like this: v1, v2 are vertical, h1, h2 are horizontal", item.Where("line"));
            if (n > lines.Count) throw new Refusal("not_found", $"The curtain wall has {(upright ? "vertical" : "horizontal")} grid lines: {lines.Count}", item.Where("line"));
            var cut = lines[n - 1].Element;
            var drawn = cut.get_Geometry(new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view })?.OfType<Line>().FirstOrDefault(l => l.Reference is not null) ?? throw Nothing(item);
            return new(drawn.Reference, drawn.Origin, upright ? axis.Direction : XYZ.BasisZ, item.At);
        }
        var (at, normal) = part switch
        {
            "center" => (axis.Evaluate(0.5, true), wall.Orientation), "start" => (axis.GetEndPoint(0), axis.Direction), "end" => (axis.GetEndPoint(1), axis.Direction),
            "bottom" or "top" => new CurtainShape(wall) is var shape ? (shape.Point(shape.LengthMm / 2, part == "top" ? shape.HeightMm : 0), XYZ.BasisZ) : default,
            _ => throw new Refusal(part is null ? "bad_args" : "not_supported", "On a curtain wall a dimension is taken to the axis (part: center), to the edges (start, end, bottom, top) and to its grid lines (line: v1, h1)", item.Where("part")),
        };
        return new(probe ? Numbered(work.Doc, view, wall, at, normal, item) : new Reference(wall), at, normal, item.At);
    }

    /// <summary>The numbered reference of a wall that lies in this plane: each is tried with a dimension to a plane drawn a metre aside and taken back.</summary>
    static Reference Numbered(Document doc, View view, Wall wall, XYZ at, XYZ normal, Args item)
    {
        const double Aside = 1000;
        var (on, along) = (Flat.Onto(view, at), view.ViewDirection.CrossProduct(normal));
        if (along.IsZeroLength()) throw new Refusal("bad_args", "This place is not seen as an edge on the view: a distance to it cannot be placed here", item.At);
        using var attempt = new Attempt(doc);
        var from = on - normal * Aside.Ft();
        var plane = doc.Create.NewReferencePlane(from, from + along * 5, view.ViewDirection, view);
        doc.Regenerate();
        for (int n = 1; n <= 16; n++)
        {
            using var one = new Attempt(doc);
            try
            {
                var reference = Reference.ParseFromStableRepresentation(doc, $"{wall.UniqueId}:-9999:{n}:SURFACE");
                var pair = new ReferenceArray();
                pair.Append(plane.GetReference());
                pair.Append(reference);
                var trial = doc.Create.NewDimension(view, Line.CreateBound(from, on), pair);
                doc.Regenerate();
                if (trial.Value is { } v && Math.Abs(v.Mm() - Aside) <= Sheet.LengthTolerance) return reference;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        throw new Refusal("not_supported", "Revit did not give this place of the curtain wall: it cannot be picked on this view", item.At);
    }

    /// <summary>The top of a roof: its highest edge when that is level, a ridge or the upper edge of a single slope, or the point where the slopes meet.</summary>
    static Side OfRidge(HostObject roof, Args item, Near? near)
    {
        if (roof is not RoofBase) throw new Refusal("bad_args", "ridge exists only for a roof", item.Where("part"));
        // Not disposed: the edges live only as long as the options they were asked with.
        var options = new Options { ComputeReferences = true };
        var edges = (roof.get_Geometry(options)?.OfType<Solid>() ?? []).SelectMany(s => s.Edges.Cast<Edge>()).Where(e => e.Reference is not null).ToList();
        if (edges.Count == 0) throw Nothing(item);
        var high = edges.Max(e => Math.Max(e.Evaluate(0).Z, e.Evaluate(1).Z));
        bool Up(Edge e, int end) => high - e.Evaluate(end).Z < 0.1.Ft();
        if (edges.Where(e => Up(e, 0) && Up(e, 1)).MaxBy(e => e.ApproximateLength) is { } ridge)
        {
            var (a, b) = (ridge.Evaluate(0), ridge.Evaluate(1));
            if (near is null) return new(ridge.Reference, (a + b) / 2, XYZ.BasisZ, item.At);
            // Seen along itself the ridge is a point, and the end of it nearer to the viewer is meant.
            var way = b - a;
            var across = way - near.Sight * way.DotProduct(near.Sight);
            var t = across.GetLength() < 1.0.Ft() ? way.DotProduct(near.Sight) > 0 ? 1 : 0 : Math.Clamp((near.Point - a).DotProduct(across) / across.DotProduct(across), 0, 1);
            return new(ridge.Reference, (a + b) / 2, XYZ.BasisZ, item.At) { Asked = a + way * t };
        }
        var top = edges.First(e => Up(e, 0) || Up(e, 1));
        var i = Up(top, 0) ? 0 : 1;
        return new(top.GetEndPointReference(i) ?? throw Nothing(item), top.Evaluate(i), XYZ.Zero, item.At) { Asked = top.Evaluate(i) };
    }

    static Side OfWall(Work work, View view, Wall wall, string? part, Args item, bool probe, Near? near)
    {
        if (wall.WallType.Kind == WallKind.Curtain) return OfCurtain(work, view, wall, part, item, probe);
        if (item.Has("line")) throw new Refusal("bad_args", "Only a curtain wall has grid lines, and this is an ordinary wall", item.Where("line"));
        var curve = ((LocationCurve)wall.Location).Curve;
        if (part is "outside" or "inside" && curve is Arc)
        {
            var round = HostObjectUtils.GetSideFaces(wall, part == "outside" ? ShellLayerType.Exterior : ShellLayerType.Interior)[0];
            var cylinder = wall.GetGeometryObjectFromReference(round) as CylindricalFace ?? throw Nothing(item);
            var edge = cylinder.GetEdgesAsCurveLoops().SelectMany(l => l).OfType<Arc>().OrderBy(a => a.Center.Z).FirstOrDefault() ?? throw Nothing(item);
            return new(round, edge.Evaluate(0.5, true), XYZ.Zero, item.At, edge);
        }
        if (part is "start" or "end" && curve is Arc)
        {
            // The end face of a curved wall looks along its tangent there.
            var at = part == "end" ? 1 : 0;
            var away = curve.ComputeDerivatives(at, true).BasisX.Normalize() * (at == 1 ? 1 : -1);
            var tip = curve.GetEndPoint(at);
            var face = Faces(wall).Where(f => f.FaceNormal.DotProduct(away) > 1 - 1e-6).OrderBy(f => new XYZ(f.Origin.X, f.Origin.Y, tip.Z).DistanceTo(tip)).FirstOrDefault() ?? throw Nothing(item);
            return new(face.Reference, Middle(face), away, item.At);
        }
        var along = (curve as Line ?? throw new Refusal("not_supported", "Arc wall: it is dimensioned by radius, diameter or arc length", item.At)).Direction;
        var shape = item.Seen("wall", () => new WallShape(wall));
        if (part is not null && Walls.Contains(part))
        {
            if (shape.LeanDeg != 0) throw new Refusal("not_supported", "The wall is slanted: in plan it has no face to dimension to. Its end can be taken: start or end", item.Where("part"));
            var outer = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior)[0];
            var face = (PlanarFace)wall.GetGeometryObjectFromReference(outer);
            double depth = WallShape.DepthMm(wall.WallType, part);
            if (near is not null && part is "outside" or "inside")
                return Under(work, wall, Planar(wall, HostObjectUtils.GetSideFaces(wall, part == "outside" ? ShellLayerType.Exterior : ShellLayerType.Interior)), near, item);
            var reference = part == "outside" ? outer : part == "inside" ? HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior)[0]
                : probe ? Numbered(work.Doc, view, wall, part, outer, face.Origin, face.FaceNormal, depth, item, r => r) : outer;
            return new(reference, face.Origin - face.FaceNormal * depth.Ft(), face.FaceNormal, item.At);
        }
        if (part is "start" or "end")
        {
            var ends = Faces(wall).Where(f => f.FaceNormal.DotProduct(along) * (part == "end" ? 1 : -1) > 1 - 1e-9).OrderBy(f => shape.Along(f.Origin).Left).ToList();
            var face = (part == "end" ? ends.LastOrDefault() : ends.FirstOrDefault()) ?? throw Nothing(item);
            return new(face.Reference, Middle(face), along, item.At);
        }
        if (part is "top" or "bottom")
        {
            var level = Faces(wall).Where(f => f.FaceNormal.Z * (part == "top" ? 1 : -1) > 1 - 1e-9).OrderBy(f => f.Origin.Z).ToList();
            if (near is not null && level.Count > 0) return Under(work, wall, level.Select(f => (f.Reference, f)), near, item);
            var face = (part == "top" ? level.LastOrDefault() : level.FirstOrDefault()) ?? throw Nothing(item);
            return new(face.Reference, Middle(face), XYZ.BasisZ, item.At);
        }
        throw new Refusal("bad_args", "For a wall give part: outside, core_outside, core_inside, inside, center, start, end, top or bottom", item.Where("part"));
    }

    static Side OfOpening(Args item, Opening opening, string? part)
    {
        if (part is "center" or "center_left_right" or "center_elevation")
            throw new Refusal("not_supported", "For a plain opening Revit gives no middle for a dimension to hold: take its edge (left, right) and something else, or put a reference plane in the middle", item.Where("part"));
        if (part is not ("left" or "right" or "top" or "bottom")) throw new Refusal("bad_args", "For an opening give part: left, right, top or bottom", item.Where("part"));
        var wall = opening.Host as Wall ?? throw new Refusal("not_supported", "The opening is not in a wall", item.At);
        var shape = item.Seen("opening", () => new WallShape(wall));
        var along = (((LocationCurve)wall.Location).Curve as Line ?? throw new Refusal("not_supported", "Arc wall: its opening has no straight edges for a dimension", item.At)).Direction;
        var corners = opening.BoundaryRect;
        var across = part is "left" or "right";
        var places = corners.Select(p => across ? shape.Along(p).Left : p.Z.Mm()).ToList();
        var want = part is "left" or "bottom" ? places.Min() : places.Max();
        // The sides of the hole carry no references, but its edges on the faces of the wall do.
        var edge = Faces(wall).Where(f => Math.Abs(f.FaceNormal.DotProduct(along)) < 1e-9 && Math.Abs(f.FaceNormal.Z) < 1e-9)
            .SelectMany(f => f.EdgeLoops.Cast<EdgeArray>()).SelectMany(l => l.Cast<Edge>())
            .FirstOrDefault(x => x.Reference is not null && new[] { x.Evaluate(0), x.Evaluate(1) }.All(q => Math.Abs((across ? shape.Along(q).Left : q.Z.Mm()) - want) <= Sheet.LengthTolerance)) ?? throw Nothing(item);
        return new(edge.Reference, edge.Evaluate(0.5), across ? along : XYZ.BasisZ, item.At);
    }

    static Side OfFamily(Work work, View view, FamilyInstance family, string? part, Args item, Near? near)
    {
        if (part is null || !Planes.Keys().Contains(part)) throw new Refusal("bad_args", $"For a family give part: {string.Join(", ", Planes.Keys())}", item.Where("part"));
        var reference = family.GetReferences(Planes.Of(part)).FirstOrDefault();
        // Beams often have no planes of their own: their axis is the line they are drawn along.
        if (reference is null && part == "center_left_right" && Axis(view, family) is { } axis)
            return new(axis.Reference, axis.Origin, view.ViewDirection.CrossProduct(axis.Direction).Normalize(), item.At);
        if (reference is null && Outer(view, family, part, item, near) is { } face) return face;
        if (reference is null) throw new Refusal("not_supported", $"Family '{family.Symbol.FamilyName}' has no reference plane {part}", item.Where("part"));
        // A reference of a family does not tell where it is; a work plane laid on it does, and is taken back.
        using var attempt = new Attempt(work.Doc);
        try
        {
            using var laid = SketchPlane.Create(work.Doc, reference);
            var plane = laid.GetPlane();
            return new(reference, plane.Origin, plane.Normal, item.At);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { throw Nothing(item); }
    }

    /// <summary>
    /// For a family without planes of its own for its sides: the outermost flat face that looks that way. A mark stands only on the
    /// face itself, and the foot of a door is that of its jambs: of several faces the nearest to the asked point, or its middle, is taken.
    /// </summary>
    static Side? Outer(View view, FamilyInstance family, string part, Args item, Near? near)
    {
        XYZ? way = part switch
        {
            "left" => -XYZ.BasisX, "right" => XYZ.BasisX, "front" => -XYZ.BasisY, "back" => XYZ.BasisY, "bottom" => -XYZ.BasisZ, "top" => XYZ.BasisZ, _ => null,
        };
        if (way is null) return null;
        // Only the symbol geometry gives references that a dimension of an instance takes. They live as long as the options.
        var options = new Options { ComputeReferences = true, View = view };
        var faces = family.get_Geometry(options)?.OfType<GeometryInstance>().SelectMany(i => i.GetSymbolGeometry()).OfType<Solid>()
            .SelectMany(x => x.Faces.OfType<PlanarFace>()).Where(f => f.Reference is not null && f.FaceNormal.IsAlmostEqualTo(way)).ToList() ?? [];
        if (faces.Count == 0) return null;
        var (stands, far) = (family.GetTransform(), faces.Max(f => f.Origin.DotProduct(way)));
        var normal = stands.OfVector(way).Normalize();
        var sides = faces.Where(f => far - f.Origin.DotProduct(way) < 1.0.Ft()).Select(f =>
        {
            var middle = stands.OfPoint(Middle(f));
            if (near is null) return new Side(f.Reference, middle, normal, item.At);
            var at = near.Point + near.Sight * (middle - near.Point).DotProduct(near.Sight);
            at -= normal * (at - middle).DotProduct(normal);
            return new Side(f.Reference, middle, normal, item.At) { Asked = f.Project(stands.Inverse.OfPoint(at)) is { Distance: < 1e-3 } ? at : middle };
        });
        return near is null ? sides.First() : sides.MinBy(s => Math.Round((s.Asked! - near.Point).CrossProduct(near.Sight).GetLength(), 6));
    }

    public static Line? Axis(View view, FamilyInstance family)
    {
        if (family.Location is not LocationCurve { Curve: Line drawn }) return null;
        using var options = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view };
        var shape = family.get_Geometry(options)?.ToList() ?? [];
        return shape.Concat(shape.OfType<GeometryInstance>().SelectMany(i => i.GetSymbolGeometry().GetTransformed(i.Transform))).OfType<Line>()
            .FirstOrDefault(l => l.Reference is not null && l.Direction.CrossProduct(drawn.Direction).IsZeroLength()
                && Flat.Onto(view, drawn.Project(l.Origin).XYZPoint).DistanceTo(Flat.Onto(view, l.Origin)) < 1.0.Ft());
    }

    static Side OfLine(View view, CurveElement line, string? part, Args item)
    {
        if (part is not (null or "start" or "end")) throw new Refusal("bad_args", "A line has only ends: part start or end; without part, the line itself", item.Where("part"));
        Curve? Held(Options o) => line.get_Geometry(o)?.OfType<Curve>().FirstOrDefault(c => c.Reference is not null);
        // A line of the view shows its references on that view, a line of the model also without a view.
        var curve = Held(new Options { ComputeReferences = true, View = view }) ?? Held(new Options { ComputeReferences = true })
            ?? (line.GeometryCurve.Reference is not null ? line.GeometryCurve : null) ?? throw Nothing(item);
        if (part is not null)
        {
            var i = part == "start" ? 0 : 1;
            // A point has no side of its own: which way to measure from it, the other places tell, or direction_deg.
            return new(curve.GetEndPointReference(i) ?? throw Nothing(item), curve.GetEndPoint(i), XYZ.Zero, item.At);
        }
        return curve switch
        {
            Line straight => new(curve.Reference, straight.Origin, view.ViewDirection.CrossProduct(straight.Direction).Normalize(), item.At),
            Arc arc => new(curve.Reference, arc.Evaluate(0.5, true), XYZ.Zero, item.At, arc),
            _ => throw new Refusal("not_supported", "A dimension is taken to a straight line or an arc", item.At),
        };
    }

    static Side OfSlab(Work work, HostObject slab, string? part, Args item, Near? near)
    {
        if (part == "ridge") return OfRidge(slab, item, near);
        if (part is not ("top" or "bottom")) throw new Refusal("bad_args", "For a slab, roof and ceiling give part: top or bottom, for a roof also ridge", item.Where("part"));
        IList<Reference> faces;
        try { faces = part == "top" ? HostObjectUtils.GetTopFaces(slab) : HostObjectUtils.GetBottomFaces(slab); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw Nothing(item); }
        var flat = Planar(slab, faces).ToList();
        if (flat.Count == 0) throw new Refusal("not_supported", "This face has no plane: it is curved", item.At);
        if (near is not null) return Under(work, slab, flat, near, item);
        var (reference, face) = flat.MaxBy(x => x.Face.Area);
        return new(reference, Middle(face), face.FaceNormal, item.At);
    }

    static Side OfLanding(Work work, StairsLanding landing, string? part, Args item, Near? near)
    {
        if (part is not ("top" or "bottom")) throw new Refusal("bad_args", "For a stair landing give part: top or bottom", item.Where("part"));
        var flat = Faces(landing).Where(f => f.FaceNormal.Z * (part == "top" ? 1 : -1) > 1 - 1e-9).ToList();
        if (flat.Count == 0) throw Nothing(item);
        if (near is not null) return Under(work, landing, flat.Select(f => (f.Reference, f)), near, item);
        var face = flat.MaxBy(f => f.Area)!;
        return new(face.Reference, Middle(face), face.FaceNormal, item.At);
    }

    /// <summary>The numbers under which Revit keeps the planes of a wall of layers, as they were found in every wall tried.</summary>
    static readonly Dictionary<string, int> Numbers = new() { ["center"] = 1, ["core_outside"] = 2, ["core_inside"] = 3 };

    /// <summary>
    /// The API does not hand out the faces of the core and the axis of a wall. Revit still holds them as numbered references of
    /// the wall, so each number is tried with a real dimension and the one at the asked depth is taken.
    /// </summary>
    /// <param name="over">Brings a reference over from a linked file.</param>
    static Reference Numbered(Document doc, View view, Wall wall, string part, Reference outer, XYZ origin, XYZ normal, double depth, Args item, Func<Reference, Reference> over)
    {
        if (depth < Sheet.LengthTolerance) return outer;
        var from = Flat.Onto(view, origin);
        foreach (var n in Enumerable.Range(1, 8 + 2 * (wall.WallType.GetCompoundStructure()?.LayerCount ?? 0)).OrderBy(n => n == Numbers[part] ? 0 : 1))
        {
            using var attempt = new Attempt(doc);
            try
            {
                var reference = over(Reference.ParseFromStableRepresentation(wall.Document, $"{wall.UniqueId}:-9999:{n}:SURFACE"));
                var pair = new ReferenceArray();
                pair.Append(outer);
                pair.Append(reference);
                var trial = doc.Create.NewDimension(view, Line.CreateBound(from, from - normal * 10), pair);
                doc.Regenerate();
                if (trial.Value is { } v && Math.Abs(v.Mm() - depth) <= Sheet.LengthTolerance) return reference;
            }
            // A number that stands for nothing is not an error, the next one is tried.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        throw new Refusal("not_supported", "Revit did not give this wall face: it cannot be picked on this view", item.Where("part"));
    }

    /// <summary>A reference as one comparable line. A datum is known by itself, Revit rewrites a reference to it; the others it writes with or without the word at the end.</summary>
    public static string Key(Document doc, Reference r) =>
        doc.GetElement(r.ElementId) is { } e && e is Grid or Level or ReferencePlane ? e.UniqueId
            // Into a link Revit writes the type of the link as well, or leaves it out.
            : Regex.Replace(r.ConvertToStableRepresentation(doc).Replace(":SURFACE", ""), "RVTLINK/[^:]+", "RVTLINK");

    /// <summary>What was asked for, as a note keeps it: elements by their permanent ids, and the reference that Revit holds.</summary>
    public static JsonObject Kept(Work work, Args item, Reference reference)
    {
        var note = new JsonObject { ["ref"] = Key(work.Doc, reference) };
        foreach (var key in new[] { "grid", "level", "plane", "wall", "opening", "element" })
            if (item.Has(key)) note[key] = Thing(work, item, key).UniqueId;
        if (item.Has("in_link") && Linked(work, item) is var (link, element)) (note["link"], note["in_link"]) = (link.UniqueId, element.UniqueId);
        foreach (var key in new[] { "part", "line" }) if (item.TextOr(key) is { } said) note[key] = said;
        return note;
    }

    /// <summary>The element a field names. Each is looked for among its own sort, where a name is enough.</summary>
    public static Element Thing(Work work, Args item, string key) => key switch
    {
        "grid" => work.Get<Grid>(item, key), "level" => work.Get<Level>(item, key), "plane" => work.Get<ReferencePlane>(item, key),
        "wall" => work.Get<Wall>(item, key), "opening" => work.Get<Opening>(item, key), _ => work.Get<Element>(item, key),
    };

    /// <summary>The name of the field under which an element is told when a person has put the dimension onto it.</summary>
    public static string FieldOf(Element e) => e switch { Grid => "grid", Level => "level", ReferencePlane => "plane", Wall => "wall", _ => "element" };
}

/// <summary>
/// Dimensions on plans, sections, facades and drafting views between real faces and axes of the model, so that they follow
/// the model. Revit keeps the references in its own order, so the order they were asked in is kept in the note.
/// </summary>
sealed class DimensionKind : ElementKind
{
    static readonly (string, DimensionShape)[] Sorts =
    [
        ("linear", DimensionShape.Linear), ("angular", DimensionShape.Angular), ("radius", DimensionShape.Radial), ("diameter", DimensionShape.Diameter), ("arc_length", DimensionShape.ArcLength),
    ];

    /// <summary>The words around and instead of a number, on the dimension itself or on one segment of a chain.</summary>
    public static readonly (string Name, string Title, Func<object, string?> Get, Action<object, string> Set)[] Words =
    [
        ("prefix", "Text before the number", p => p is Dimension d ? d.Prefix : ((DimensionSegment)p).Prefix, (p, v) => { if (p is Dimension d) d.Prefix = v; else ((DimensionSegment)p).Prefix = v; }),
        ("suffix", "Text after the number", p => p is Dimension d ? d.Suffix : ((DimensionSegment)p).Suffix, (p, v) => { if (p is Dimension d) d.Suffix = v; else ((DimensionSegment)p).Suffix = v; }),
        ("above", "Text above the number", p => p is Dimension d ? d.Above : ((DimensionSegment)p).Above, (p, v) => { if (p is Dimension d) d.Above = v; else ((DimensionSegment)p).Above = v; }),
        ("below", "Text below the number", p => p is Dimension d ? d.Below : ((DimensionSegment)p).Below, (p, v) => { if (p is Dimension d) d.Below = v; else ((DimensionSegment)p).Below = v; }),
        ("instead", "A word instead of the number (the real number is then not visible)", p => p is Dimension d ? d.ValueOverride : ((DimensionSegment)p).ValueOverride,
            (p, v) => { if (p is Dimension d) d.ValueOverride = v; else ((DimensionSegment)p).ValueOverride = v; }),
    ];

    public override string Name => "dimension";
    public override string Group => "annotation";
    public override string Title => "dimension on a view";
    public override string Synonyms => "dimension line, dimension between grids, angular dimension, radius, diameter, linear dimension, add dimension, distance between walls, opening size, "
        + "dimension to grid, measure distance";
    public override bool Is(Element e) => e is Dimension { View: ViewPlan or ViewSection or ViewDrafting } and not SpotDimension;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View: plan, section, elevation, detail or drafting", Flat.Takes),
        new("kind", Kind.Choice, "linear: linear string (default), angular: angle, radius, diameter, arc_length: arc length") { Options = Sorts.Keys(), Optional = true },
        new("refs", Kind.List, "What to pick, in order. angular: two non-parallel ones; radius and diameter: one arc; arc_length: the arc and two ends") { Item = Sides.Item },
        new("position_mm", Kind.Point, $"Point [x, y], mm, through which the dimension line or arc passes. {Flat.Told}") { Moves = true },
        Field.Ref<DimensionType>("type", "Dimension type") with { Optional = true },
        new("segments", Kind.List, "Segments of the dimension string: the real distance of each and its texts; on creation name only those that have something to say")
        {
            Optional = true, Key = "n", Sparse = true,
            Item =
            [
                new("n", Kind.Number, "Number of the segment along the string from the first place, from 1") { Whole = true, Min = 1 },
                .. Words.Select(w => new Field(w.Name, Kind.Text, w.Title) { Optional = true }),
                new("locked", Kind.Bool, "Lock: the distance does not change") { Optional = true },
                new("text_mm", Kind.Point, "Position of the text [x, y], mm, if it is moved from the usual place") { Optional = true },
                new("value_mm", Kind.Number, "Real distance, mm (for an angle, degrees)") { Optional = true, Computed = true },
            ],
        },
        new("direction_deg", Kind.Number, "Direction to measure between points (line ends), degrees counterclockwise from the view's rightward direction; not needed when there is a face or grid line among the places") { Optional = true, Min = -360, Max = 360 },
        new("equal", Kind.Bool, "Equal segments: Revit puts the places at equal distances and writes EQ") { Optional = true },
    ];

    public override BuiltInParameter[] Covers => [];
    public override BuiltInParameter[] Carries => [BuiltInParameter.ELEM_TYPE_PARAM];

    /// <summary>True when the dimension measures to any of the elements, or was asked to measure to an opening among them.</summary>
    public static bool HoldsOn(Dimension dimension, ICollection<ElementId> elements)
    {
        try
        {
            return dimension.References.Cast<Reference>().Any(r => elements.Contains(r.ElementId))
                || (Note.Read(dimension)?["refs"]?.AsArray() ?? []).Any(n => n!["opening"] is { } uid && dimension.Document.GetElement(uid.ToString()) is { } opening && elements.Contains(opening.Id));
        }
        // Some service dimensions do not tell what they hold on to.
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }

    static string SortOf(Args a) => a.TextOr("kind") ?? "linear";

    static List<Side> Held(Work work, View view, Args a, bool probe = true)
    {
        var items = a.List("refs");
        var (sort, need) = SortOf(a) switch { "linear" => ("linear", 2), "angular" => ("angular", 2), "arc_length" => ("arc_length", 3), var one => (one, 1) };
        if (sort == "linear" ? items.Length < need : items.Length != need)
            throw new Refusal("bad_args", sort == "linear" ? "At least two places are needed for a dimension" : $"Places needed for {sort}: {need}", a.Where("refs"));
        var sides = items.Select(item => Sides.Of(work, view, item, probe)).ToList();
        foreach (var (side, i) in sides.Select((s, i) => (s, i)))
        {
            var round = sort is "radius" or "diameter" || sort == "arc_length" && i == 0;
            if (round != (side.Round is not null)) throw new Refusal("bad_args", round ? "An arc is needed here: an arc wall (outside or inside) or an arc line" : "A face or a straight line is needed here, not an arc", side.At);
        }
        return sides;
    }

    static bool Point(Side side) => side.Round is null && side.Normal.IsZeroLength();

    /// <summary>The way a chain is measured: across the first face, towards the second. Between points alone, as asked or from the first to the last.</summary>
    static XYZ Measure(View view, List<Side> sides, Args a)
    {
        var faces = sides.Where(x => !Point(x)).ToList();
        XYZ way;
        if (faces.Count > 0)
        {
            var first = faces[0];
            if (faces.FirstOrDefault(x => Math.Abs(x.Normal.DotProduct(first.Normal)) < 1 - 1e-6) is { } askew)
                throw new Refusal("bad_args", "Only parallel faces and grid lines can be dimensioned", askew.At);
            if (Math.Abs(first.Normal.DotProduct(view.ViewDirection)) > 1e-6) throw new Refusal("bad_args", "This distance is not visible on the view: the faces are turned toward the viewer", first.At);
            way = first.Normal;
        }
        else if (a.Has("direction_deg"))
        {
            var angle = a.Number("direction_deg") * Math.PI / 180;
            way = view.RightDirection * Math.Cos(angle) + view.UpDirection * Math.Sin(angle);
        }
        else
        {
            var apart = Flat.Onto(view, sides[^1].Point) - Flat.Onto(view, sides[0].Point);
            if (apart.GetLength().Mm() < 1) throw new Refusal("bad_args", "The points coincide on the view: there is nothing to measure between them", a.Where("refs"));
            way = apart.Normalize();
        }
        return (sides[^1].Point - sides[0].Point).DotProduct(way) < 0 ? -way : way;
    }

    /// <summary>The corner between two faces as seen on the view, and the two rays of it that hold the asked point between them.</summary>
    static (XYZ Center, XYZ From, XYZ To, double Radius) Corner(View view, List<Side> sides, XYZ at, string where)
    {
        var rays = sides.Select(s => view.ViewDirection.CrossProduct(s.Normal)).ToList();
        if (rays.Any(r => r.GetLength() < 1e-6) || rays[0].CrossProduct(rays[1]).GetLength() < 1e-6) throw new Refusal("bad_args", "An angle needs two non-parallel faces seen edge-on on the view", where);
        var (u, v) = (rays[0].Normalize(), rays[1].Normalize());
        var (p, q) = (Flat.Onto(view, sides[0].Point), Flat.Onto(view, sides[1].Point));
        var cross = u.CrossProduct(v);
        var center = p + u * ((q - p).CrossProduct(v).DotProduct(cross) / cross.DotProduct(cross));
        var to = at - center;
        double a = to.CrossProduct(v).DotProduct(cross), b = u.CrossProduct(to).DotProduct(cross);
        return (center, a < 0 ? -u : u, b < 0 ? -v : v, to.GetLength());
    }

    static Arc Around(XYZ center, XYZ from, XYZ to, double radius)
    {
        var up = (to - from * from.DotProduct(to)).Normalize();
        return Arc.Create(center, radius, 0, from.AngleTo(to), from, up);
    }

    public override Element Create(Work work, Args a)
    {
        var view = work.Get<View>(a, "view");
        var (doc, sort, sides) = (work.Doc, SortOf(a), Held(work, view, a));
        var at = Flat.At(view, a.Point("position_mm"));
        var type = a.Has("type") ? work.Get<DimensionType>(a, "type") : null;
        Dimension made;
        try
        {
            switch (sort)
            {
                case "linear":
                    var measure = Measure(view, sides, a);
                    var array = new ReferenceArray();
                    foreach (var s in sides) array.Append(s.Reference);
                    var line = Line.CreateBound(at - measure * 10, at + measure * 10);
                    made = type is null ? doc.Create.NewDimension(view, line, array) : doc.Create.NewDimension(view, line, array, type);
                    break;
                case "angular":
                    var corner = Corner(view, sides, at, a.Where("refs"));
                    var standard = type ?? (DimensionType)doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.AngularDimensionType));
                    made = AngularDimension.Create(doc, view, Around(corner.Center, corner.From, corner.To, corner.Radius), [sides[0].Reference, sides[1].Reference], standard);
                    break;
                case "arc_length":
                    var arc = sides[0].Round!;
                    var (center, radius) = (Flat.Onto(view, arc.Center), Flat.Onto(view, at).DistanceTo(Flat.Onto(view, arc.Center)));
                    var (from, to) = ((Flat.Onto(view, arc.GetEndPoint(0)) - center).Normalize(), (Flat.Onto(view, arc.GetEndPoint(1)) - center).Normalize());
                    made = ArcLengthDimension.Create(doc, view, Around(center, from, to, radius), sides[0].Reference, [sides[1].Reference, sides[2].Reference]);
                    break;
                default:
                    made = RadialDimension.Create(doc, view, sides[0].Reference, sort == "diameter");
                    break;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not place the dimension: {e.Message}", a.Where("refs")); }
        doc.Regenerate();
        var taken = made.References.Cast<Reference>().Select(r => Sides.Key(doc, r)).ToHashSet();
        if (sort == "linear" && !taken.SetEquals(sides.Select(s => Sides.Key(doc, s.Reference)))) throw new Refusal("revit_refused", "The dimension did not take what it was given", a.Where("refs"));
        if (type is not null && made.DimensionType.Id != type.Id) made.DimensionType = type;
        // A radius is put where Revit likes; its text is what a person would drag.
        if (sort is "radius" or "diameter") made.TextPosition = at;

        var kept = a.List("refs").Zip(sides, (item, side) => (JsonNode)Sides.Kept(work, item, side.Reference)).ToArray();
        var note = new JsonObject { ["refs"] = new JsonArray(kept), ["position"] = a.Json["position_mm"]!.DeepClone() };
        if (sort == "linear" && (sides[^1].Point - sides[0].Point).DotProduct(Measure(view, sides, a)) is var reach && Math.Abs(reach) > 1e-9)
        {
            var way = Measure(view, sides, a) * Math.Sign(reach);
            note["way"] = new JsonArray(way.X, way.Y, way.Z);
        }
        Note.Write(made, note);
        Write(work, made, a);
        return made;
    }

    /// <summary>The distances of segments follow from the model: how they were before does not have to stay.</summary>
    static void Unasked(JsonObject values, string what, Func<JsonNode, bool>? of = null)
    {
        foreach (var segment in (values["segments"] as JsonArray ?? []).OfType<JsonObject>())
            if (of?.Invoke(segment) != false) segment.Remove(what);
    }

    public override JsonObject Again(JsonObject values)
    {
        var told = values.DeepClone().AsObject();
        Unasked(told, "value_mm");
        return told;
    }
    public override JsonObject Recall(Work work, Element e, JsonObject values) => Again(values);

    /// <summary>
    /// Revit deletes a dimension and leaves in the model what it held: distances that are equal or locked, shown nowhere any more. So
    /// before it goes they are let go.
    /// </summary>
    /// <param name="told">The dimension goes for good, so what it held is worth a word.</param>
    public static void LetGo(Work work, IEnumerable<ElementId> going, bool told)
    {
        foreach (var d in going.Distinct().Select(work.Doc.GetElement).OfType<Dimension>().Where(d => d is not SpotDimension && d.View is not null).ToList())
            try
            {
                var locked = Pieces(d).Where(Locked).ToList();
                foreach (var piece in locked) Lock(piece, false);
                var equal = Turn(d, false);
                if (told && (equal || locked.Count > 0)) work.Say($"Together with dimension '{work.Words(d)}' what it held was also removed: {(equal ? locked.Count > 0 ? "segment equality and lock" : "segment equality" : "lock")}");
            }
            // A dimension of a sort that holds nothing.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
    }

    /// <summary>
    /// The words, the lock and the place of a number stay with the two places its segment goes between, wherever they come in the new
    /// chain. Those of a segment that is there no more go with it.
    /// </summary>
    static void Follow(Work work, JsonArray was, Args a)
    {
        var (now, taken) = (a.Json["refs"]!.AsArray(), a.Given("segments").Select(s => (int)s.Number("n")).ToHashSet());
        bool Same(JsonNode? x, JsonNode? y) => Sheet.Compare(work, Sides.Item, x!.AsObject(), y!.AsObject()).Ok;
        bool Between(int k, int n) => Same(now[k - 1], was[n - 1]) && Same(now[k], was[n]) || Same(now[k - 1], was[n]) && Same(now[k], was[n - 1]);
        var lost = new List<string>();
        a.Drop("segments", segment =>
        {
            var n = (int)segment.Number("n");
            if (n < was.Count && Enumerable.Range(1, now.Count - 1).FirstOrDefault(k => !taken.Contains(k) && Between(k, n)) is var k and > 0)
            {
                taken.Add(k);
                segment.Json["n"] = (double)k;
                return false;
            }
            if (segment.Json.Any(p => p.Key is not ("n" or "value_mm" or "text_mm"))) lost.Insert(0, $"{n}");
            return true;
        });
        if (lost.Count > 0) work.Say($"Texts and locks of segments {string.Join(", ", lost)} were not carried over: the new string has no such segments");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var dimension = (Dimension)e;
        var linear = dimension.DimensionShape == DimensionShape.Linear;
        var named = a.Given("segments").Select(s => s.Number("n")).ToHashSet();
        bool Carried(JsonNode segment) => !named.Contains(segment["n"]!.GetValue<double>());
        Unasked(a.Json, "value_mm", Carried);
        // Numbers dragged aside go with the line.
        if (a.New("position_mm")) Unasked(a.Json, "text_mm", Carried);
        if (linear && a.New("refs") && a.Has("segments")) Follow(work, ReadBack(work, e)["refs"]!.AsArray(), a);
        if (a.AnyNew("view", "refs", "kind", "direction_deg") || !linear && a.AnyNew("position_mm")) return false;
        if (a.New("type") && a.Has("type")) dimension.DimensionType = work.Get<DimensionType>(a, "type");
        if (a.New("position_mm"))
        {
            // Only the line moves, so the dimension stays attached to the same faces.
            var (view, line) = (dimension.View, (Line)dimension.Curve);
            var across = view.ViewDirection.CrossProduct(line.Direction);
            double by = (Flat.At(view, a.Point("position_mm")) - line.Origin).DotProduct(across);
            if (Math.Abs(by) > 1e-9) ElementTransformUtils.MoveElement(work.Doc, dimension.Id, across * by);
            // A dimension of a person has no note, and gets none for being moved.
            if (Note.Read(dimension) is { } note)
            {
                note["position"] = a.Json["position_mm"]!.DeepClone();
                Note.Write(dimension, note);
            }
        }
        Write(work, dimension, a);
        return true;
    }

    /// <summary>The pieces of a chain as they stand along it from its first place.</summary>
    public static List<object> Pieces(Dimension d)
    {
        if (d.NumberOfSegments == 0) return [d];
        var segments = d.Segments.Cast<DimensionSegment>().ToList();
        if (d.Curve is not Line line) return [.. segments];
        // The way the chain was asked is kept in the note; a chain of a person goes to the right of the view or up it.
        var way = Note.Read(d)?["way"] is JsonArray w ? new XYZ(w[0]!.GetValue<double>(), w[1]!.GetValue<double>(), w[2]!.GetValue<double>()) : Holds.Forward(d.View, line.Direction);
        var along = line.Direction.DotProduct(way) < 0 ? -line.Direction : line.Direction;
        return [.. segments.OrderBy(s => s.Origin.DotProduct(along))];
    }

    static void Write(Work work, Dimension dimension, Args a)
    {
        if (a.New("equal"))
        {
            if (dimension.NumberOfSegments < 2 && a.Flag("equal")) throw new Refusal("bad_args", "Equal segments exist only in a string of two or more", a.Where("equal"));
            Turn(dimension, a.Flag("equal"));
            work.Doc.Regenerate();
        }
        if (!a.New("segments")) return;
        var pieces = Pieces(dimension);
        var named = a.List("segments").ToDictionary(s => (int)s.Number("n"));
        foreach (var s in named.Values)
            if (s.Number("n") > pieces.Count) throw new Refusal("bad_args", $"Segments: {pieces.Count}", s.Where("n"));
        for (var i = 0; i < pieces.Count; i++)
        {
            var asked = named.GetValueOrDefault(i + 1);
            foreach (var w in Words)
            {
                var text = asked?.TextOr(w.Name) ?? "";
                if ((w.Get(pieces[i]) ?? "") == text) continue;
                try { w.Set(pieces[i], text); }
                catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not accept '{text}': {e.Message}", asked?.Where(w.Name) ?? a.Where("segments")); }
            }
            if (asked?.Has("text_mm") == true)
            {
                var at = Flat.At(dimension.View, asked.Point("text_mm"));
                if (pieces[i] is Dimension one) one.TextPosition = at; else ((DimensionSegment)pieces[i]).TextPosition = at;
            }
            var locked = asked?.Flag("locked") ?? false;
            if (Locked(pieces[i]) != locked) Lock(pieces[i], locked);
        }
    }

    static void Lock(object piece, bool on)
    {
        if (piece is Dimension d) d.IsLocked = on; else ((DimensionSegment)piece).IsLocked = on;
    }

    static bool Locked(object piece) => piece is Dimension d ? d.IsLocked : ((DimensionSegment)piece).IsLocked;
    public static double? Shown(object piece) => piece is Dimension d ? d.Value : ((DimensionSegment)piece).Value;
    static string? Text(object piece) => piece is Dimension d ? d.ValueString : ((DimensionSegment)piece).ValueString;
    static double Told(Dimension d, double value) => d.DimensionShape == DimensionShape.Angular ? Wire.Tidy(value * 180 / Math.PI) : value.Mm();

    /// <summary>What a dimension of the program holds, as it was asked; whatever was added by hand since is told from Revit.</summary>
    static JsonArray Noted(Work work, Dimension dimension, string sort, JsonObject note)
    {
        var held = dimension.References.Cast<Reference>().GroupBy(r => Sides.Key(work.Doc, r)).ToDictionary(g => g.Key, g => g.First());
        var refs = new JsonArray();
        foreach (var kept in note["refs"]!.AsArray().Select(n => n!.AsObject()))
        {
            var item = new JsonObject();
            var key = kept["ref"]!.ToString();
            var element = held.Remove(key, out var reference) ? work.Doc.GetElement(reference.ElementId) : null;
            // What Revit holds a radius or an arc by is not told the same way, so its note is trusted while its element is there.
            if (element is not null || sort != "linear" && kept.Any(p => p.Key is not ("ref" or "part" or "line" or "in_link") && work.Doc.GetElement(p.Value!.ToString()) is not null))
                foreach (var (name, value) in kept.Where(p => p.Key != "ref")) item[name] = value!.ToString();
            if (element is not null && item["opening"] is { } opening && (work.Doc.GetElement(opening.ToString()) as Opening)?.Host?.Id != element.Id) item.Clear();
            refs.Add(item);
        }
        // Whatever else the dimension holds on to, for example after a change by hand.
        if (sort == "linear")
            foreach (var reference in held.Values) refs.Add(Holds.Of(work, dimension.View, reference).Item);
        return refs;
    }

    /// <summary>What a dimension of a person holds, along the chain.</summary>
    static JsonArray Foreign(Work work, Dimension dimension, string sort)
    {
        var told = dimension.References.Cast<Reference>().Select(r => Holds.Of(work, dimension.View, r)).ToList();
        if (sort == "linear" && dimension.Curve is Line line)
        {
            var way = Holds.Forward(dimension.View, line.Direction);
            told = told.OrderBy(x => x.At?.DotProduct(way) ?? double.MaxValue).ToList();
        }
        return new JsonArray(told.Select(x => (JsonNode)x.Item).ToArray());
    }

    /// <summary>Segments of different lengths are surely not held equal.</summary>
    static bool Alike(Dimension d) => d.NumberOfSegments > 1 && d.get_Parameter(BuiltInParameter.DIM_DISPLAY_EQ) is not null && d.Segments.Cast<DimensionSegment>().Select(s => s.Value ?? 0).ToList() is var l && l.Max() - l.Min() < 0.1.Ft();

    /// <summary>
    /// Makes Revit hold the segments equal or let them go, and tells whether it held them before. Asked about that it always says no, and
    /// the property is a switch: set once it goes on, set again it goes off. How it stands is seen by what Revit shows then, a word or numbers.
    /// </summary>
    static bool Turn(Dimension d, bool on)
    {
        const int ByWord = 1;
        if (!on && !Alike(d) || d.NumberOfSegments < 2) return false;
        d.AreSegmentsEqual = true;
        var isOn = d.get_Parameter(BuiltInParameter.DIM_DISPLAY_EQ).AsInteger() == ByWord;
        if (isOn != on) d.AreSegmentsEqual = true;
        return !isOn;
    }

    /// <summary>
    /// What Revit tells only when it is tried, with one change that is taken back: whether it holds the segments equal, and for each
    /// piece where its number stands when it was dragged from its usual place, else null.
    /// </summary>
    static (bool Equal, XYZ?[] Moved) Tried(Document doc, Dimension dimension)
    {
        static XYZ Stands(object p) => p is Dimension d ? d.TextPosition : ((DimensionSegment)p).TextPosition;
        var pieces = Pieces(dimension);
        var moved = new XYZ?[pieces.Count];
        try
        {
            var can = pieces.Select(p => p is Dimension d ? d.IsTextPositionAdjustable() : ((DimensionSegment)p).IsTextPositionAdjustable()).ToList();
            if (!Alike(dimension) && !can.Contains(true)) return (false, moved);
            var now = pieces.Select((p, i) => can[i] ? Stands(p) : null).ToList();
            using var attempt = new Attempt(doc);
            for (var i = 0; i < pieces.Count; i++)
                if (can[i])
                {
                    if (pieces[i] is Dimension d) d.ResetTextPosition(); else ((DimensionSegment)pieces[i]).ResetTextPosition();
                }
            doc.Regenerate();
            var usual = Pieces(dimension);
            for (var i = 0; i < moved.Length; i++)
                if (now[i] is { } at && Stands(usual[i]).DistanceTo(at) > 0.005) moved[i] = at;
            return (Alike(dimension) && Turn(dimension, true), moved);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return (false, moved); }
    }

    public override JsonObject Read(Work work, Element e)
    {
        var dimension = (Dimension)e;
        var note = Note.Read(dimension);
        var view = dimension.View;
        var sort = Sorts.Key(dimension.DimensionShape) ?? throw new Refusal("not_supported", "A dimension of this kind cannot be named by a command", "");
        var refs = note?["refs"] is null ? Foreign(work, dimension, sort) : Noted(work, dimension, sort, note);
        // The line and the arc are where they really are: the point asked for is told as long as they pass through it, else the point of theirs nearest to it.
        var noted = note?["position"] is JsonArray p ? Flat.At(view, (p[0]!.GetValue<double>(), p[1]!.GetValue<double>())) : null;
        JsonArray position;
        if (dimension.Curve is Line line) position = Flat.Point(view, line.Origin + line.Direction * ((noted ?? line.Origin) - line.Origin).DotProduct(line.Direction));
        else if (dimension.Curve is Arc arc && sort is "angular" or "arc_length")
        {
            var (centre, on) = (Flat.Onto(view, arc.Center), Flat.Onto(view, noted ?? (arc.IsBound ? arc.Evaluate(0.5, true) : dimension.TextPosition)));
            position = Flat.Point(view, centre + (on - centre).Normalize() * arc.Radius);
        }
        else position = Flat.Point(view, dimension.TextPosition);
        var segments = new JsonArray();
        var (equal, moved) = Tried(work.Doc, dimension);
        // Asked only now: putting the numbers back for a moment leaves the objects of the segments stale.
        var pieces = Pieces(dimension);
        for (var i = 0; i < pieces.Count; i++)
        {
            var row = new JsonObject { ["n"] = i + 1 };
            foreach (var w in Words)
                if (w.Get(pieces[i]) is { Length: > 0 } text) row[w.Name] = text;
            if (Locked(pieces[i])) row["locked"] = true;
            if (moved[i] is { } place) row["text_mm"] = Flat.Point(view, place);
            if (Shown(pieces[i]) is { } value) row["value_mm"] = Told(dimension, value);
            segments.Add(row);
        }
        var read = new JsonObject
        {
            ["view"] = view?.UniqueId, ["kind"] = sort, ["refs"] = refs, ["position_mm"] = position, ["type"] = dimension.DimensionType.UniqueId,
            ["segments"] = segments, ["equal"] = equal,
        };
        var ends = refs.All(r => r!["element"] is { } uid && r["part"]?.ToString() is "start" or "end" && work.Doc.GetElement(uid.ToString()) is CurveElement);
        if (ends && view is not null && dimension.Curve is Line along)
        {
            var way = Holds.Forward(view, along.Direction);
            read["direction_deg"] = Wire.Tidy(Math.Atan2(way.DotProduct(view.UpDirection), way.DotProduct(view.RightDirection)) * 180 / Math.PI);
        }
        return read;
    }

    /// <summary>The numbers Revit shows against the distances computed from the geometry of the model.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var dimension = (Dimension)e;
        var view = dimension.View;
        var sides = Held(work, view, a, probe: false);
        var sort = SortOf(a);
        List<double> expected;
        if (sort == "linear")
        {
            var measure = Measure(view, sides, a);
            var places = sides.Select(x => x.Point.DotProduct(measure).Mm()).Order().ToList();
            expected = places.Zip(places.Skip(1), (x, y) => Wire.Tidy(y - x)).ToList();
        }
        else if (sort == "angular")
        {
            var corner = Corner(view, sides, Flat.At(view, a.Point("position_mm")), a.Where("refs"));
            expected = [Wire.Tidy(corner.From.AngleTo(corner.To) * 180 / Math.PI)];
        }
        else
        {
            var arc = sides[0].Round!;
            expected = [sort == "arc_length" ? arc.Length.Mm() : (sort == "diameter" ? 2 : 1) * arc.Radius.Mm()];
        }
        var pieces = Pieces(dimension);
        s.Add("segments_count", expected.Count, pieces.Count, pieces.Count == expected.Count);
        // An arc between two ends is measured along the dimension, not along the face the ends cut.
        if (sort == "arc_length") return;
        for (int i = 0; i < Math.Min(expected.Count, pieces.Count); i++)
            if (Shown(pieces[i]) is { } value)
                s.Add($"segment[{i}]_mm", expected[i], new JsonObject { ["mm"] = Told(dimension, value), ["shown"] = Text(pieces[i]) },
                    Math.Abs(Told(dimension, value) - expected[i]) <= (sort == "angular" ? 0.001 : Sheet.LengthTolerance));
    }
}
