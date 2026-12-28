using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A view in perspective. It has no scale: its size on a sheet is the size of its frame.</summary>
sealed class CameraViewKind : ViewKind<View3D>
{
    public override string Name => "camera_view";
    public override string Title => "perspective view: where the camera looks from, where to and at what angle";
    public override string Synonyms => "standing inside a room, "
        + "perspective, camera, perspective view, interior view, view from inside, "
        + "eye level view, street view, interior rendering, room view";
    protected override ViewFamily[] Families => [ViewFamily.ThreeDimensional];
    protected override bool Fits(View3D view) => view.IsPerspective && view.ViewType == ViewType.ThreeD;
    public override Field[] Fields =>
    [
        NameField, Field.Numbers("eye_mm", 3, "Where the camera is [x, y, z], mm. The eye of a standing person is 1600 above the floor"), Field.Numbers("target_mm", 3, "The point it looks at [x, y, z], mm"),
        new("angle_deg", Kind.Number, "Horizontal field of view, degrees: 45 — a calm view, 90 — the whole room") { Min = 1, Max = 170 },
        Field.Numbers("frame_mm", 2, "Size of the picture on the sheet [width, height], mm") with { Optional = true },
        Field.Mm("far_mm", "Do not show farther than this; null — visible to the end", 1) with { Optional = true, None = true },
        Views3D.BoxField, DetailField, Common.Style, TemplateField, .. ModelFields().Where(f => f.Name != "style" && Crops.Shown.All(c => c.Name != f.Name)),
    ];

    /// <summary>How far from the eye the crop of a perspective is measured, in feet. The near side of the crop box moves with the far one and tells nothing about it.</summary>
    const double Focus = 0.1;

    protected override View3D Make(Work work, Args a) => View3D.CreatePerspective(work.Doc, TypeId(work, a));

    static XYZ Point(JsonNode? p) => new(p![0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft());

    protected override void ReadOwn(Work work, View3D view, JsonObject into)
    {
        var (looks, crop, outline) = (view.GetOrientation(), view.CropBox, view.Outline);
        into["eye_mm"] = Facts.Mm(looks.EyePosition);
        // Any point of the ray names the same look: the asked one is told while the camera still looks at it.
        var asked = Note.Read(view)?["target_mm"] is { } note ? Point(note) : null;
        into["target_mm"] = Facts.Mm(asked is not null && Draw.Same((asked - looks.EyePosition).Normalize(), looks.ForwardDirection) ? asked : looks.EyePosition + looks.ForwardDirection * 10000.0.Ft());
        into["angle_deg"] = Math.Abs(crop.Min.X + crop.Max.X) > 1e-6 * (crop.Max.X - crop.Min.X) ? "the frame is shifted sideways" : 2 * Math.Atan(crop.Max.X / Focus) * 180 / Math.PI;
        into["frame_mm"] = Draw.Array((outline.Max.U - outline.Min.U).Mm(), (outline.Max.V - outline.Min.V).Mm());
        into["far_mm"] = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR)?.AsInteger() == 1 ? view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR).AsDouble().Mm() : null;
        into["box_mm"] = Views3D.ReadBox(view);
    }

    protected override void Apply(Work work, View3D view, Args a)
    {
        if (a.AnyNew("eye_mm", "target_mm"))
        {
            XYZ eye = a.Point3("eye_mm"), target = a.Point3("target_mm");
            if (eye.DistanceTo(target).Mm() < 10) throw new Refusal("bad_args", "The camera is at the same point it looks at", a.Where("target_mm"));
            Aim(view, eye, target);
            Note.Write(view, new JsonObject { ["target_mm"] = Facts.Mm(target) });
        }
        if (a.AnyNew("angle_deg", "frame_mm"))
        {
            view.Document.Regenerate();
            var (width, height) = a.Has("frame_mm") ? a.Point("frame_mm") is var f ? (f.X.Ft(), f.Y.Ft()) : default : (view.Outline.Max.U - view.Outline.Min.U, view.Outline.Max.V - view.Outline.Min.V);
            if (width <= 0 || height <= 0) throw new Refusal("bad_args", "The width and height of the picture must be greater than zero", a.Where("frame_mm"));
            Frame(view, a.Number("angle_deg"), width, height);
        }
        if (a.New("far_mm") || a.ForNew && a.Names("far_mm"))
        {
            view.Set(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR, a.Has("far_mm") ? 1 : 0, a.Where("far_mm"));
            if (a.Has("far_mm")) view.Set(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR, a.Number("far_mm").Ft(), a.Where("far_mm"));
        }
        if (a.New("box_mm")) Views3D.SetBox(view, a);
    }

    public static void Aim(View3D view, XYZ eye, XYZ target)
    {
        var forward = (target - eye).Normalize();
        var side = Math.Abs(forward.Z) > 1 - 1e-9 ? XYZ.BasisX : forward.CrossProduct(XYZ.BasisZ).Normalize();
        if (view.IsLocked) view.Unlock();
        view.SetOrientation(new ViewOrientation3D(eye, side.CrossProduct(forward), forward));
    }

    /// <summary>The crop box sets the angle and the picture at once, so the picture is brought to its size after that.</summary>
    public static void Frame(View3D view, double angle, double width, double height)
    {
        view.Document.Regenerate();
        double Wide(BoundingBoxUV on) => on.Max.U - on.Min.U;
        var crop = view.CropBox;
        double x = Focus * Math.Tan(angle * Math.PI / 360), y = x * height / width;
        view.CropBox = new BoundingBoxXYZ { Transform = crop.Transform, Min = new(-x, -y, crop.Min.Z), Max = new(x, y, crop.Max.Z) };
        view.Document.Regenerate();
        if (Math.Abs(width / Wide(view.Outline) - 1) > 1e-9) view.ScalePerspectiveCropBox(width / Wide(view.Outline));
        view.Document.Regenerate();
    }
}
