using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

static class Views3D
{
    /// <summary>Where a view looks, by the place the viewer stands.</summary>
    public static readonly (string, XYZ)[] From =
    [
        ("southwest", new XYZ(1, 1, -1).Normalize()), ("southeast", new XYZ(-1, 1, -1).Normalize()),
        ("northeast", new XYZ(-1, -1, -1).Normalize()), ("northwest", new XYZ(1, -1, -1).Normalize()),
        ("south", XYZ.BasisY), ("north", -XYZ.BasisY), ("west", XYZ.BasisX), ("east", -XYZ.BasisX), ("top", -XYZ.BasisZ),
    ];

    public static Field FromField => new("from", Kind.Choice, "Where to look from") { Options = From.Keys() };

    public static void Look(View3D view, XYZ forward)
    {
        var side = Draw.Same(forward, -XYZ.BasisZ) ? XYZ.BasisX : forward.CrossProduct(XYZ.BasisZ).Normalize();
        view.SetOrientation(new ViewOrientation3D(-forward * 100, side.CrossProduct(forward), forward));
    }

    public static readonly (string, DisplayStyle)[] Styles =
    [
        ("wireframe", DisplayStyle.Wireframe), ("hidden_line", DisplayStyle.HLR), ("shaded", DisplayStyle.ShadingWithEdges), ("shaded_no_edges", DisplayStyle.Shading),
        ("consistent", DisplayStyle.FlatColors), ("textures", DisplayStyle.Textures), ("realistic", DisplayStyle.RealisticWithEdges), ("realistic_no_edges", DisplayStyle.Realistic),
    ];

    public static Field BoxField => Field.Box("box_mm", "Show only what is inside the box; null: show everything") with { Optional = true, None = true };

    public static JsonNode? ReadBox(View3D view)
    {
        if (!view.IsSectionBoxActive) return null;
        var box = view.GetSectionBox();
        return Math.Abs(box.Transform.BasisX.X * box.Transform.BasisX.Y) > 1e-9 ? "the box is rotated relative to the project axes"
            : Draw.Box(from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select box.Transform.OfPoint(new XYZ(x, y, z)));
    }

    public static void SetBox(View3D view, Args a)
    {
        if (a.Box("box_mm") is var (min, max)) view.SetSectionBox(new BoundingBoxXYZ { Min = min, Max = max });
        else view.IsSectionBoxActive = false;
    }

    public static Field StyleField => new("style", Kind.Choice, "Style: wireframe, hidden line, shaded, the same without edges, consistent colors, textures, realistic, the same without edges") { Options = Styles.Keys(), Of = "template" };
    public static string StyleOf(View view) => Styles.Key(view.DisplayStyle) ?? $"other: {view.DisplayStyle}";
}

sealed class ModelViewKind : ViewKind<View3D>
{
    public override string Name => "model_view";
    public override string Title => "3D view";
    public override string Synonyms => "see-through walls in 3D, building cut open in 3D, look from above without a roof, piping isometric, "
        + "3D view, axonometric, isometric, 3D view of one apartment, orthographic view, 3D view box, "
        + "section box, top view without roof, cutaway house in 3D, 3D section, "
        + "isometric view";
    protected override ViewFamily[] Families => [ViewFamily.ThreeDimensional];
    protected override bool Fits(View3D view) => !view.IsPerspective;
    public override Field[] Fields =>
    [
        NameField,
        Views3D.FromField,
        Views3D.BoxField,
        ScaleField, DetailField, Views3D.StyleField, TemplateField, .. ModelFields().Where(f => f.Name != "style" && Crops.Shown.All(c => c.Name != f.Name)),
    ];

    protected override View3D Make(Work work, Args a) => View3D.CreateIsometric(work.Doc, TypeId(work, a));

    protected override void Apply(Work work, View3D view, Args a)
    {
        if (a.New("from")) Views3D.Look(view, Views3D.From.Of(a.Text("from")));
        if (a.New("box_mm")) Views3D.SetBox(view, a);
    }

    protected override void ReadOwn(Work work, View3D view, JsonObject into)
    {
        var forward = view.GetOrientation().ForwardDirection;
        into["from"] = Views3D.From.Where(f => f.Item2.DistanceTo(forward) < 1e-6).Select(f => f.Item1).FirstOrDefault() ?? "custom direction";
        into["box_mm"] = Views3D.ReadBox(view);
    }
}
