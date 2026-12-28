using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Which picture decals show. Programs can only read that, so it is named in Revit's own window.</summary>
sealed class DecalTypeKind : ElementKind
{
    const string Command = "ID_SETTINGS_DECAL_TYPES";
    const int New = 2001, NewName = 2041, Types = 2566, Source = 3;
    static readonly string[] Sorts = [".bmp", ".jpg", ".jpeg", ".png", ".tif", ".tiff"];

    public override string Name => "decal_type";
    public override string Group => "families";
    public override string Title => "decal type: which image is on it";
    public override string Synonyms => "sticker type, image for a sign, picture on the facade, logo, banner";
    public override Type UniqueByName => typeof(ElementType);
    /// <summary>Revit has no class for them. The parameter is on the list of a type, but asked for by its name it is not given.</summary>
    public override bool Is(Element e) => e.GetType() == typeof(ElementType) && e.Category?.BuiltInCategory == BuiltInCategory.OST_GenericModel
        && e.Parameters.Cast<Parameter>().Any(p => p.Id.Value == (long)BuiltInParameter.DECAL_ATTRIBUTES);
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"),
        new("picture", Kind.Text, "Full path to a BMP, JPG, PNG or TIF image. Revit remembers only the path, the file must stay in place")
        {
            Alike = (_, asked, got) => Same(asked, got.ToString()),
        },
    ];

    static bool Same(string a, string b)
    {
        try { return Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    static IEnumerable<ElementType> Every(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>().Where(ElementKind.Of("decal_type").Is);

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name,
        ["picture"] = ExternalFileUtils.IsExternalFileReference(work.Doc, e.Id)
            ? ModelPathUtils.ConvertModelPathToUserVisiblePath(ExternalFileUtils.GetExternalFileReference(work.Doc, e.Id).GetAbsolutePath()) : "no picture is named",
    };

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var (doc, was) = (work.Doc, e?.Name);
        if (e is not null && !a.New("picture")) return null;
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", $"The name '{a.Text("name")}' has characters that Revit does not accept", a.Where("name"));
        var picture = a.Text("picture");
        if (!File.Exists(picture)) throw new Refusal("bad_args", $"There is no picture '{picture}', the full path to the file is needed", a.Where("picture"));
        if (!Sorts.Contains(Path.GetExtension(picture).ToLowerInvariant())) throw new Refusal("bad_args", "For a decal Revit takes BMP, JPG, PNG and TIF images", a.Where("picture"));
        Window.Open(doc, Command, a.At, w =>
        {
            if (was is not null) w.Row(Types, t => t == was);
            else
            {
                w.Further(New);
                w.Text(NewName, a.Text("name"));
                w.Accept();
            }
            w.Text(Source, Path.GetFullPath(picture), left: true);
            w.Accept();
        });
        return e ?? Every(doc).FirstOrDefault(t => t.Name == a.Text("name")) ?? throw new Refusal("revit_refused", "Revit did not create the decal type. Everything is undone, the model is as it was", a.At);
    }

    public override Element Create(Work work, Args a) => work.Begun!;

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        return true;
    }
}

/// <summary>A picture on a face. Revit's own tool puts it there with one click, in a view that looks straight at the face.</summary>
sealed class DecalKind : ElementKind
{
    const string Tool = "ID_RM_CREATE_DECAL";
    /// <summary>Revit draws it a little off its face, less than this, mm.</summary>
    const double Reach = 10;

    public override string Name => "decal";
    public override string Group => "families";
    public override string Title => "decal: an image on a flat face: sign, poster, signboard. Visible in the Realistic view and in renderings, on other views a frame";
    public override string Synonyms => "logo, sticker, banner, image on a wall, photo on the facade, image on a surface, poster, wall picture, photo wallpaper, picture sign, "
        + "sign image";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e.GetType() == typeof(Element) && e.Category?.BuiltInCategory == BuiltInCategory.OST_GenericModel
        && e.Document.GetElement(e.GetTypeId()) is { } type && Of("decal_type").Is(type);
    public override Field[] Fields =>
    [
        Field.Ref<ElementType>("type", "Type: which image, see decal_type", Of("decal_type").Is),
        Field.Ref<Element>("element", "What it is on: wall, floor, roof, column"),
        Field.Numbers("point_mm", 3, "Lower left corner of the image on the face [x, y, z], mm, looking at it from outside. On a horizontal face the X axis points right") with { Moves = true },
        Field.Mm("width_mm", "Width", 1),
        Field.Mm("height_mm", "Height. For a new one it may be omitted: then it follows the image proportions", 1) with { Optional = true },
        new("angle_deg", Kind.Number, "Rotation around this corner, degrees counterclockwise, looking from outside") { Min = -360, Max = 360, Optional = true, Moves = true },
        new("mirrored", Kind.Bool, "The image is mirrored, text on it reads right to left. It stays so after mirroring") { Optional = true, Otherwise = false },
    ];

    /// <summary>Its frame as Revit draws it: four lines, the last one from the lower left corner to the right, the one before it up.</summary>
    readonly record struct Frame(XYZ Corner, XYZ Right, XYZ Up, double Width, double Height, bool Mirrored = false)
    {
        public XYZ Normal => Right.CrossProduct(Up);
        public double Angle => Facts.Turn(Math.Atan2(Right.DotProduct(Normal.CrossProduct(Level(Normal))), Right.DotProduct(Level(Normal))) * 180 / Math.PI);

        public static Frame Of(Element e) => e.get_Geometry(new Options())?.OfType<Line>().ToList() is [_, _, var up, var right]
            ? new(right.GetEndPoint(0), right.Direction, up.Direction, right.Length, up.Length) : throw new Refusal("not_supported", "This decal is not on a flat face");
    }

    /// <summary>To the right, level, for one who looks at a face from outside.</summary>
    static XYZ Level(XYZ normal) => Math.Abs(normal.Z) > 0.9999 ? XYZ.BasisX : XYZ.BasisZ.CrossProduct(normal).Normalize();

    static List<PlanarFace> Faces(Element host) => Flat(host.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })).OfType<Solid>().SelectMany(s => s.Faces.OfType<PlanarFace>()).ToList();
    static IEnumerable<GeometryObject> Flat(GeometryElement? all) => (all ?? Enumerable.Empty<GeometryObject>()).SelectMany(g => g is GeometryInstance inner ? Flat(inner.GetInstanceGeometry()) : [g]);
    static double Off(PlanarFace face, XYZ p) => (p - face.Origin).DotProduct(face.FaceNormal);

    /// <summary>
    /// How it looks to one who stands before its face, what that is of, and how far off it is drawn. Revit does not tell the
    /// host, but the decal goes away with it. When it has been mirrored, its frame looks into the face.
    /// </summary>
    static (Frame Frame, Element? Host, double Off) Seen(Element e)
    {
        var frame = Frame.Of(e);
        var (a, b, reach) = (frame.Corner, frame.Corner + frame.Right * frame.Width + frame.Up * frame.Height, Reach.Ft() * new XYZ(1, 1, 1));
        var box = new Outline(new XYZ(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)) - reach, new XYZ(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)) + reach);
        var itself = new ElementIdSetFilter([e.Id]);
        var (host, face, off) = new FilteredElementCollector(e.Document).WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(box))
            .Where(h => h.Id != e.Id && h.GetDependentElements(itself).Count > 0)
            .SelectMany(h => Faces(h).Where(f => Math.Abs(f.FaceNormal.DotProduct(frame.Normal)) > 0.99999).Select(f => (Host: h, Face: f, Off: Off(f, a))))
            .Where(f => Math.Abs(f.Off) < Reach.Ft()).OrderBy(f => Math.Abs(f.Off)).FirstOrDefault();
        if (host is not null && face.FaceNormal.DotProduct(frame.Normal) < 0) frame = new(frame.Corner + frame.Right * frame.Width, -frame.Right, frame.Up, frame.Width, frame.Height, true);
        return (frame, host, off);
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (frame, host, off) = Seen(e);
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["element"] = host?.UniqueId, ["point_mm"] = Facts.Mm(frame.Corner - frame.Normal * off),
            ["width_mm"] = frame.Width.Mm(), ["height_mm"] = frame.Height.Mm(), ["angle_deg"] = Wire.Tidy(frame.Angle), ["mirrored"] = frame.Mirrored,
        };
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, host) = (work.Doc, work.Get<Element>(a, "element"));
        var (face, before) = (Under(work, host, a), Every(doc).Select(d => d.Id).ToHashSet());
        var (normal, spot) = (face.FaceNormal, Inside(face));
        var view = transact.Do("Archi: working view", a.At, () =>
        {
            var straight = View3D.CreateIsometric(doc, Draw.FamilyType(doc, ViewFamily.ThreeDimensional));
            straight.ViewTemplateId = ElementId.InvalidElementId;
            straight.SetOrientation(new ViewOrientation3D(spot + normal * 30, normal.CrossProduct(Level(normal)), normal.Negate()));
            straight.IsolateElementTemporary(host.Id);
            return straight;
        });
        Tools.In(view, doc, ui => Tools.Click(ui, Tool, a.At, spot));
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(view.Id));
        return Every(doc).FirstOrDefault(d => !before.Contains(d.Id)) ?? throw new Refusal("revit_refused", $"Revit did not put the decal on '{work.Words(host)}'. Everything is undone, the model is as it was", a.At);
    }

    static IEnumerable<Element> Every(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GenericModel).WhereElementIsNotElementType().Where(Of("decal").Is);

    /// <summary>The face that the corner lies on. At an edge of two it is the one that the picture is on.</summary>
    static PlanarFace Under(Work work, Element host, Args a)
    {
        var (at, all, turn) = (a.Point3("point_mm"), Faces(host), (a.Has("angle_deg") ? a.Number("angle_deg") : 0) * Math.PI / 180);
        double wide = a.Number("width_mm").Ft(), high = a.Has("height_mm") ? a.Number("height_mm").Ft() : wide;
        XYZ Middle(XYZ normal)
        {
            var (right, up) = (Level(normal), normal.CrossProduct(Level(normal)));
            return at + (right * Math.Cos(turn) + up * Math.Sin(turn)) * wide / 2 + (up * Math.Cos(turn) - right * Math.Sin(turn)) * high / 2;
        }
        double Far(PlanarFace face, XYZ p) => face.Project(p) is { } hit ? hit.Distance.Mm() : double.MaxValue;
        var here = all.Where(f => Math.Abs(Off(f, at).Mm()) <= Sheet.LengthTolerance).ToList();
        if ((here.FirstOrDefault(f => Far(f, Middle(f.FaceNormal)) < 1) ?? here.FirstOrDefault(f => Far(f, at) < 1)) is { } found) return found;
        var near = all.Select(f => (Point: f.Project(at)?.XYZPoint, Far: Far(f, at))).Where(n => n.Point is not null).OrderBy(n => n.Far).FirstOrDefault();
        if (near.Point is null) throw new Refusal("bad_args", $"The point is not on any flat face of '{work.Words(host)}'", a.Where("point_mm"));
        throw new Refusal("bad_args", $"The point is not on a face of '{work.Words(host)}', the nearest is {near.Far:0.#} mm away", a.Where("point_mm"), new JsonObject { ["nearest_mm"] = Facts.Mm(near.Point) });
    }

    /// <summary>A point that is surely inside of a face, whatever its outline is.</summary>
    static XYZ Inside(PlanarFace face)
    {
        var mesh = face.Triangulate();
        return Enumerable.Range(0, mesh.NumTriangles).Select(mesh.get_Triangle).Select(t => (A: t.get_Vertex(0), B: t.get_Vertex(1), C: t.get_Vertex(2)))
            .OrderByDescending(t => (t.B - t.A).CrossProduct(t.C - t.A).GetLength()).Select(t => (t.A + t.B + t.C) / 3).First();
    }

    public override Element Create(Work work, Args a)
    {
        Fit(work, work.Begun!, a);
        return work.Begun!;
    }

    /// <summary>It moves along its face only.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var (frame, _, off) = Seen(e);
        if (a.New("element") || a.New("point_mm") && Math.Abs(((a.Point3("point_mm") - frame.Corner).DotProduct(frame.Normal) + off).Mm()) > Sheet.LengthTolerance) return false;
        Fit(work, e, a);
        return true;
    }

    static void Fit(Work work, Element e, Args a)
    {
        if (a.New("type")) e.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        // With another picture comes another size, unless it is told once more.
        if (a.AnyNew("type", "width_mm", "height_mm"))
        {
            e.Set(BuiltInParameter.DECAL_LOCK_PROPORTIONS, a.Has("height_mm") ? 0 : 1, a.Where("height_mm"));
            e.Set(BuiltInParameter.DECAL_WIDTH, a.Number("width_mm").Ft(), a.Where("width_mm"));
            if (a.Has("height_mm")) e.Set(BuiltInParameter.DECAL_HEIGHT, a.Number("height_mm").Ft(), a.Where("height_mm"));
        }
        work.Doc.Regenerate();
        var frame = Seen(e).Frame;
        if (frame.Mirrored != a.Flag("mirrored"))
        {
            ElementTransformUtils.MirrorElements(work.Doc, [e.Id], Plane.CreateByNormalAndOrigin(frame.Right, frame.Corner + frame.Right * frame.Width / 2), false);
            work.Doc.Regenerate();
            frame = Seen(e).Frame;
        }
        var turn = (a.Has("angle_deg") ? a.Number("angle_deg") : 0) - frame.Angle;
        if (Math.Abs(Facts.Turn(turn)) > 1e-6) ElementTransformUtils.RotateElement(work.Doc, e.Id, Line.CreateUnbound(frame.Corner, frame.Normal), turn * Math.PI / 180);
        var way = a.Point3("point_mm") - frame.Corner;
        ElementTransformUtils.MoveElement(work.Doc, e.Id, way - frame.Normal * way.DotProduct(frame.Normal));
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.DECAL_WIDTH, BuiltInParameter.DECAL_HEIGHT, BuiltInParameter.DECAL_LOCK_PROPORTIONS];
}
