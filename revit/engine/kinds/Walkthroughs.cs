using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A walk of the camera. Revit gives its walkthrough to no program, so it is a row of cameras: along a line of points
/// or in a circle around the building. Their pictures, one after another, are the walk; no video is put together.
/// </summary>
static class Walk
{
    static readonly BuiltInCategory[] Building =
    [
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns,
        BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_CurtainWallPanels,
    ];

    public static readonly Field[] Fields =
    [
        new("path_mm", Kind.List, "Camera path: points in order. Without a path the camera circles around the building") { Optional = true, Item = [Field.Numbers("eye", 3, "Where the camera is [x, y, z], mm")] },
        Field.Numbers("look_at_mm", 3, "Where to look all the time [x, y, z], mm. Without it: along a path, forward; around a circle, at the middle of the building") with { Optional = true },
        Field.Mm("radius_mm", "Circle only: distance from the middle; without it the whole building is in frame", 100) with { Optional = true },
        Field.Mm("eye_mm_z", "Circle only: camera height (z); without it slightly above the middle") with { Optional = true },
        new("frames", Kind.Number, "How many frames") { Min = 2, Max = 120, Whole = true, Optional = true, Otherwise = 12 },
        new("angle_deg", Kind.Number, "Horizontal field of view, degrees") { Min = 10, Max = 120, Optional = true, Otherwise = 60 },
    ];

    /// <summary>Where the camera stands and what it looks at, frame by frame, in feet.</summary>
    public static List<(XYZ Eye, XYZ Target)> Shots(Document doc, Args a)
    {
        int frames = a.Whole("frames", 12);
        XYZ? fixedAt = a.Has("look_at_mm") ? a.Point3("look_at_mm") : null;
        if (a.Has("path_mm"))
        {
            if (a.Has("radius_mm") || a.Has("eye_mm_z")) throw new Refusal("bad_args", "radius_mm and eye_mm_z are for a circle, but a path is given here", a.Where(a.Has("radius_mm") ? "radius_mm" : "eye_mm_z"));
            var points = a.List("path_mm").Select(p => p.Point3("eye")).ToList();
            var lengths = points.Zip(points.Skip(1), (p, q) => p.DistanceTo(q)).ToList();
            double all = lengths.Sum();
            if (all.Mm() < 10) throw new Refusal("bad_args", "A path needs at least two different points", a.Where("path_mm"));
            return Enumerable.Range(0, frames).Select(i =>
            {
                double left = all * i / (frames - 1);
                int leg = 0;
                while (leg < lengths.Count - 1 && left > lengths[leg] + 1e-9) left -= lengths[leg++];
                var direction = lengths[leg] > 1e-9 ? (points[leg + 1] - points[leg]).Normalize() : XYZ.BasisY;
                var eye = points[leg] + direction * Math.Min(left, lengths[leg]);
                var target = fixedAt ?? eye + direction * 5000.0.Ft();
                if (eye.DistanceTo(target).Mm() < 10) throw new Refusal("bad_args", "The path goes through the point to look at", a.Where("look_at_mm"));
                return (eye, target);
            }).ToList();
        }
        var (min, max) = Around(doc, a);
        var middle = fixedAt ?? (min + max) / 2;
        var half = (max - min) / 2;
        // The whole box stays inside the angle from any side.
        double radius = a.Has("radius_mm") ? a.Number("radius_mm").Ft() : 1.15 * half.GetLength() / Math.Sin(a.Number("angle_deg") * Math.PI / 360);
        double z = a.Has("eye_mm_z") ? a.Number("eye_mm_z").Ft() : middle.Z + radius * 0.3;
        return Enumerable.Range(0, frames).Select(i => 2 * Math.PI * i / frames - Math.PI / 2)
            .Select(turn => (new XYZ(middle.X + radius * Math.Cos(turn), middle.Y + radius * Math.Sin(turn), z), middle)).ToList();
    }

    static (XYZ Min, XYZ Max) Around(Document doc, Args a)
    {
        var boxes = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(Building)).WhereElementIsNotElementType()
            .Select(e => e.get_BoundingBox(null)).Where(b => b is not null).ToList();
        if (boxes.Count == 0) throw new Refusal("not_found", "Nothing to go around: the model has no walls, slabs or roofs. Give the path in path_mm", a.Where("path_mm"));
        return (new XYZ(boxes.Min(b => b!.Min.X), boxes.Min(b => b!.Min.Y), boxes.Min(b => b!.Min.Z)), new XYZ(boxes.Max(b => b!.Max.X), boxes.Max(b => b!.Max.Y), boxes.Max(b => b!.Max.Z)));
    }

    public static string Number(int i, int of) => (i + 1).ToString().PadLeft(Math.Max(2, of.ToString().Length), '0');
}

/// <summary>The cameras of a walk kept in the project.</summary>
sealed class WalkViews : Job
{
    public override string Name => "walkthrough.create";
    public override string Title => "Camera flyover or walkthrough: a series of perspective views along a path or around a circle, they stay in the project";
    public override string Synonyms => "building flyover, house walkthrough, apartment video, camera tour, animation, walkthrough animation, fly through";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name: the views are called 'name 01', 'name 02'…"), .. Walk.Fields,
        Views3D.StyleField with { Optional = true, Of = null, Otherwise = "shaded" },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var shots = Walk.Shots(work.Doc, a);
        for (int i = 0; i < shots.Count; i++)
            yield return new JobStep("camera_view.create", new JsonObject
            {
                ["name"] = $"{a.Text("name")} {Walk.Number(i, shots.Count)}", ["eye_mm"] = Facts.Mm(shots[i].Eye), ["target_mm"] = Facts.Mm(shots[i].Target),
                ["angle_deg"] = a.Number("angle_deg"), ["frame_mm"] = Draw.Array(240, 135), ["detail"] = "fine", ["style"] = a.Text("style"),
            });
    }
}

/// <summary>The pictures of a walk, with no views left in the project.</summary>
sealed class WalkPictures : FileCommand
{
    public override string Name => "walkthrough.export";
    public override string Group => "files";
    public override string Title => "Flyover or walkthrough as PNG images in order into a folder; the model is not changed";
    public override string Synonyms => "walkthrough frames, flyover video";
    public override Field[] Fields =>
    [
        new("folder", Kind.Text, "Full path of the folder for frames frame-01.png…"), .. Walk.Fields,
        Views3D.StyleField with { Optional = true, Of = null, Otherwise = "shaded" },
        Picture.WidthField,
    ];

    public override string[] CheckFirst(Work work, Args a)
    {
        var folder = a.Text("folder");
        if (!Path.IsPathFullyQualified(folder) || File.Exists(folder)) throw new Refusal("bad_args", "A full folder path is needed", a.Where("folder"));
        Screen.CanReturn(work.Doc);
        int frames = Walk.Shots(work.Doc, a).Count;
        var paths = Enumerable.Range(0, frames).Select(i => Path.Combine(folder, $"frame-{Walk.Number(i, frames)}.png")).ToArray();
        if (paths.FirstOrDefault(File.Exists) is { } taken) throw new Refusal("exists_different", $"File {taken} already exists, I do not overwrite it. Name another folder", a.Where("folder"));
        return paths;
    }

    public override string[] Produce(Work work, Args a)
    {
        var (doc, paths, shots) = (work.Doc, CheckFirst(work, a), Walk.Shots(work.Doc, a));
        using var group = new TransactionGroup(doc, "Archi: flyover");
        group.Start();
        try
        {
            View3D view = null!;
            var transact = new Transactor(doc);
            transact.Do<object?>("Archi: flyover camera", a.At, () =>
            {
                view = View3D.CreatePerspective(doc, Draw.FamilyType(doc, ViewFamily.ThreeDimensional));
                view.ViewTemplateId = ElementId.InvalidElementId;
                new Stage(doc).Put(view);
                view.DetailLevel = ViewDetailLevel.Fine;
                view.DisplayStyle = Views3D.Styles.Of(a.Text("style"));
                return null;
            });
            for (int i = 0; i < shots.Count; i++)
            {
                transact.Do<object?>("Archi: frame", a.At, () =>
                {
                    CameraViewKind.Aim(view, shots[i].Eye, shots[i].Target);
                    CameraViewKind.Frame(view, a.Number("angle_deg"), 240.0.Ft(), 135.0.Ft());
                    return null;
                });
                Picture.Draw(doc, view, paths[i], Picture.Width(a), a.Where("folder"));
            }
        }
        finally { group.RollBack(); }
        return paths;
    }
}
