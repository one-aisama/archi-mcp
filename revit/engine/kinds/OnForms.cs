using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A wall on a face of a form: it leans, bends and ends as the face does.</summary>
sealed class FaceWallKind : ElementKind
{
    const string Gone = "the wall does not lie wholly on any face of the form: the form or the wall has been changed since. To place it on a face again, name at_mm";

    public override string Name => "wall_by_face";
    public override string Group => "walls";
    public override string Title => "wall on a face of a mass: slanted, round, of any outline. It does not follow the form by itself: if the form changed, change with a point on the face places it anew";
    public override string Synonyms => "slanted wall following a form, wall by face, wall by mass";
    public override bool Is(Element e) => e is FaceWall;
    public override Field[] Fields =>
    [
        Field.Ref<WallType>("type", "Wall type", t => ((WallType)t).Kind == WallKind.Basic), Form.Mass, Form.At,
        new("line", Kind.Choice, "Which plane of the wall lies on the face: outside means the wall is entirely inside the form, inside means entirely outside it. The exterior side of the wall is where the face looks")
        {
            Options = [.. WallShape.Planes.Keys], Optional = true, Otherwise = "outside", Moves = true,
        },
    ];

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.WALL_KEY_REF_PARAM];

    public override JsonObject Read(Work work, Element e)
    {
        var (form, at) = Under(work, (FaceWall)e);
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["form"] = form?.UniqueId, ["at_mm"] = at is null ? Gone : Facts.Mm(at[0]),
            ["line"] = WallShape.PlaneOf(e),
        };
    }

    static List<Face> Side(FaceWall wall, ShellLayerType which) => HostObjectUtils.GetSideFaces(wall, which).Select(r => wall.GetGeometryObjectFromReference(r)).OfType<Face>().ToList();

    /// <summary>Where two such walls meet, Revit leads the end of each to the far side of the other. So much it may be off its own face, mm.</summary>
    static double Play(FaceWall wall) => wall.get_BoundingBox(null) is not { } box ? 0 : new FilteredElementCollector(wall.Document).OfClass(typeof(FaceWall)).WherePasses(new BoundingBoxIntersectsFilter(new(box.Min, box.Max)))
        .Where(w => w.Id != wall.Id).Select(w => 2 * ((WallType)wall.Document.GetElement(w.GetTypeId())).Width.Mm()).DefaultIfEmpty(0).Max();

    static (Element? Form, List<XYZ>? At) Under(Work work, FaceWall wall)
    {
        double play = 1 + Play(wall);
        var (street, further) = (Side(wall, ShellLayerType.Exterior), WallShape.DepthMm((WallType)wall.Document.GetElement(wall.GetTypeId()), WallShape.PlaneOf(wall)).Ft());
        // The top and the bottom of such a wall are level, so its sides stand level from the face and not straight across it.
        XYZ Beside(XYZ p, XYZ looks) => new XYZ(looks.X, looks.Y, 0) is var level && level.GetLength() > 1e-6 ? p + level * (further / level.DotProduct(level)) : p;
        return Form.Under<List<Face>>(work, wall, [street],
            (sides, face) => Surfaces.Middle(face) is var m && Form.Normal(face, m) is var looks && Beside(m, looks) is var there && sides.Any(s => s.Project(there) is { } hit && hit.Distance.Mm() <= 1 && Form.Normal(s, there).DotProduct(looks) > 0.9),
            (sides, face) => sides.SelectMany(Form.Corners).ToList() is var corners && Form.Corners(face).All(c => corners.Any(q => q.At.DistanceTo(Beside(c.At, c.Looks)).Mm() <= play)));
    }

    public override Element Create(Work work, Args a)
    {
        var (type, form) = (work.Get<WallType>(a, "type"), work.Get<Element>(a, "form"));
        if (!FaceWall.IsWallTypeValidForFaceWall(work.Doc, type.Id)) throw new Refusal("bad_args", $"Revit does not place a wall of type '{type.Name}' on a face", a.Where("type"));
        var face = Form.Asked(work, form, [a])[0];
        if (!FaceWall.IsValidFaceReferenceForFaceWall(work.Doc, face.Reference))
            throw new Refusal("not_supported", Math.Abs(Form.Normal(face, a.Point3("at_mm")).Z) > 0.999 ? "This face lies horizontally, there is no wall on it: floors and a roof on a form are placed by job.slabs_by_form" : "Revit does not place a wall on this face", a.Where("at_mm"));
        var wall = work.Stage.Put(FaceWall.Create(work.Doc, type.Id, WallShape.Planes[a.Text("line")], face.Reference));
        Form.Keep(work, wall, form, [a], [face]);
        return wall;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("form")) return false;
        if (a.New("at_mm"))
        {
            // Another point of the face that it lies on already moves nothing.
            var form = work.Get<Element>(a, "form");
            var face = Form.Asked(work, form, [a])[0];
            if (Under(work, (FaceWall)e).At is not [var was] || face.Project(was) is not { Distance: < 1e-3 }) return false;
            Form.Keep(work, e, form, [a], [face]);
        }
        if (a.New("type")) e.ChangeTypeId(work.Get<WallType>(a, "type").Id);
        if (a.New("line")) e.Set(BuiltInParameter.WALL_KEY_REF_PARAM, (int)WallShape.Planes[a.Text("line")], a.Where("line"));
        return true;
    }

    /// <summary>That it is as thick as its type, and as great as the face where both are flat.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (wall, asked) = ((FaceWall)e, work.Get<WallType>(a, "type").Width.Mm());
        if (Side(wall, ShellLayerType.Exterior) is not [PlanarFace street] || Side(wall, ShellLayerType.Interior) is not [PlanarFace inside]) return;
        double thick = Wire.Tidy((street.Origin - inside.Origin).DotProduct(street.FaceNormal).Mm());
        s.Add("thickness_mm", asked, thick, Math.Abs(asked - thick) <= Sheet.LengthTolerance);
        // Its type may change where it stands while the form is not under it any more.
        if (a.Json["at_mm"] is not JsonArray) return;
        var face = Form.Asked(work, work.Get<Element>(a, "form"), [a])[0];
        double whole = Surfaces.Square(face.Area), got = Surfaces.Square(street.Area), around = face.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).Sum(x => x.ApproximateLength).Mm();
        s.Add("area_m2", whole, got, Math.Abs(whole - got) <= 1e-3 * whole + around * Play(wall) / 1e6);
    }
}

/// <summary>Glass on the faces of a form, with a grid of its own on each.</summary>
sealed class CurtainSystemKind : ElementKind
{
    const string Gone = "the curtain wall does not lie wholly on faces of the form: the form or the curtain wall has been changed since. To place it anew, name faces";

    public override string Name => "curtain_system";
    public override string Group => "curtain walls";
    public override string Title => "curtain system on the faces of a mass: slanted, triangular, of any outline, each face with its own grid. When the form changes, change with points on the faces places it anew";
    public override string Synonyms => "curtain system, glass dome, curtain wall on a surface, slanted curtain wall";
    public override bool Is(Element e) => e is CurtainSystem;
    public override Field[] Fields =>
    [
        Field.Ref<CurtainSystemType>("type", "Type: it lays out lines, mullions and panels"), Form.Field,
        new("faces", Kind.List, "Faces, a point on each") { AnyOrder = true, Moves = true, Item = [Form.At] },
    ];

    /// <summary>Its grids; whoever takes them disposes of them.</summary>
    public static IEnumerable<CurtainGrid> Grids(Element e) => ((CurtainSystem)e).CurtainGrids?.Cast<CurtainGrid>().ToList() ?? [];

    /// <summary>The corners of every cell, grid by grid.</summary>
    static List<List<List<XYZ>>> Cells(CurtainSystem system)
    {
        var all = new List<List<List<XYZ>>>();
        foreach (var grid in Grids(system))
            using (grid)
            {
                var cells = new List<List<XYZ>>();
                foreach (var cell in grid.GetCurtainCells()) using (cell) cells.AddRange(CurtainShape.Outlines(cell));
                all.Add(cells);
            }
        return all;
    }

    static (Element? Form, List<XYZ>? At) Under(Work work, CurtainSystem system)
    {
        static bool On(Face face, XYZ p) => face is PlanarFace flat ? Math.Abs((p - flat.Origin).DotProduct(flat.FaceNormal)).Mm() <= Sheet.LengthTolerance : face.Project(p) is not { } hit || hit.Distance.Mm() <= Sheet.LengthTolerance;
        return Form.Under(work, system, Cells(system),
            (cells, face) => cells.Count > 0 && cells.SelectMany(c => c).All(p => On(face, p)) && cells.Any(c => face.Project(c.Aggregate((a, b) => a + b) / c.Count) is not null),
            (cells, face) => cells.SelectMany(c => c).ToList() is var corners && Form.Corners(face).All(c => corners.Any(q => q.DistanceTo(c.At).Mm() <= 1)));
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (form, at) = Under(work, (CurtainSystem)e);
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["form"] = form?.UniqueId,
            ["faces"] = at is null ? Gone : new JsonArray(at.Select(p => (JsonNode)new JsonObject { ["at_mm"] = Facts.Mm(p) }).ToArray()),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var (panels, mullions) = (0, 0);
        foreach (var grid in Grids(e)) using (grid) (panels, mullions) = (panels + grid.NumPanels, mullions + grid.GetMullionIds().Count);
        (values["panels"], values["mullions"], values["area_m2"]) = (panels, mullions, Surfaces.Square(Cells((CurtainSystem)e).SelectMany(g => g).Sum(Area)));
    }

    static double Area(List<XYZ> p) => p.Select((a, i) => (a - p[0]).CrossProduct(p[(i + 1) % p.Count] - p[0])).Aggregate((a, b) => a + b).GetLength() / 2;

    public override Element Create(Work work, Args a)
    {
        var (type, form, points) = (work.Get<CurtainSystemType>(a, "type"), work.Get<Element>(a, "form"), a.List("faces"));
        var faces = Form.Asked(work, form, points);
        try
        {
            var system = work.Stage.Put(Form.IsMass(form) ? Tied(work.Doc, faces, type) : Alone(work.Doc, faces, type));
            Form.Keep(work, system, form, points, faces);
            return system;
        }
        catch (Exception e) when (e is Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException) { throw new Refusal("revit_refused", "Revit does not place a curtain system on these faces", a.Where("faces")); }
    }

    static CurtainSystem Tied(Document doc, List<Face> faces, CurtainSystemType type)
    {
        var refs = new ReferenceArray();
        foreach (var face in faces) refs.Append(face.Reference);
        return (CurtainSystem)doc.GetElement(doc.Create.NewCurtainSystem2(refs, type).Single());
    }

    /// <summary>
    /// Tied to a generic model glass comes out without a single cell, and Revit says nothing. By the faces alone it is whole. A face that is nowhere in the
    /// model would leave it without some of the mullions at its edges, so each flat one is cast for this moment.
    /// </summary>
    static CurtainSystem Alone(Document doc, List<Face> faces, CurtainSystemType type)
    {
        var casts = new Dictionary<Face, DirectShape>();
        foreach (var flat in faces.OfType<PlanarFace>()) (casts[flat] = DirectShape.CreateElement(doc, new(BuiltInCategory.OST_GenericModel))).SetShape([Form.Upright(flat)]);
        doc.Regenerate();
        var all = new FaceArray();
        static Face Same(DirectShape cast, PlanarFace of) => Plan.Bodies(cast, true).SelectMany(b => b.Faces.OfType<PlanarFace>()).First(f => f.FaceNormal.DotProduct(of.FaceNormal) > 1 - 1e-9);
        foreach (var face in faces) all.Append(face is PlanarFace flat ? Same(casts[flat], flat) : face);
        var system = doc.Create.NewCurtainSystem(all, type);
        doc.Delete(casts.Values.Select(c => c.Id).ToList());
        return system;
    }

    /// <summary>What a person has changed on the faces that stay is left alone.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("form")) return false;
        var system = (CurtainSystem)e;
        if (a.New("faces"))
        {
            // Faces are given to glass and taken from it by what ties it to them.
            if (!Form.IsMass(work.Get<Element>(a, "form"))) return false;
            if (Under(work, system).At is not { } was) return false;
            var (form, points) = (work.Get<Element>(a, "form"), a.List("faces"));
            var asked = Form.Asked(work, form, points);
            bool Taken(Face face) => was.Any(p => face.Project(p) is { Distance: < 1e-3 });
            foreach (var face in asked.Where(f => !Taken(f))) system.AddCurtainGrid(face.Reference);
            foreach (var face in Form.Faces(form).Where(f => Taken(f) && !asked.Any(o => o.Reference.EqualTo(f.Reference)))) system.RemoveCurtainGrid(face.Reference);
            Form.Keep(work, system, form, points, asked);
        }
        if (a.New("type")) GridRules.Retype(work.Doc, system, work.Get<CurtainSystemType>(a, "type"), Grids);
        return true;
    }

    /// <summary>That the cells together are as great as the faces, where these are flat.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var told = new JsonObject();
        Tell(work, e, told);
        foreach (var name in new[] { "panels", "mullions" }) s.Add(name, null, told[name]?.DeepClone(), true);
        if (a.Json["faces"] is not JsonArray) return;
        var faces = Form.Asked(work, work.Get<Element>(a, "form"), a.List("faces"));
        var (whole, got) = (Surfaces.Square(faces.Sum(f => f.Area)), (double)told["area_m2"]!);
        s.Add("area_m2", whole, got, faces.Any(f => f is not PlanarFace) || Math.Abs(whole - got) <= 1e-3 * whole);
    }
}
