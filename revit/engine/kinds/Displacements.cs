using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Elements shown moved apart in one 3D view, as an exploded diagram; the model stays where it is. Deleting the
/// displacement (element.delete) puts them back.
/// </summary>
sealed class DisplacementKind : ElementKind
{
    public override string Name => "displacement";
    public override string Group => "views";
    public override string Title => "displaced view: elements moved apart on a 3D view (the model itself does not change); element.delete returns them to place together with nested sets";
    public override string Synonyms => "displaced view, exploded view, take the building apart on a diagram, exploded diagram, displaced elements";
    public override bool Is(Element e) => e is DisplacementElement;
    /// <summary>It belongs to the view and moves others there, but is not drawn itself.</summary>
    public override bool ToBeSeen => false;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "3D view on which to move them apart", v => v is View3D { IsTemplate: false }),
        new("elements", Kind.Texts, "Elements: ids or uid; what is inserted in them (doors, windows, openings) goes with them")
        {
            Alike = (w, asked, got) =>
            {
                var named = JsonNode.Parse(asked)!.AsArray().Select(n => (w.ById(n!.ToString()) ?? w.ByUid(n.ToString()))).OfType<Element>().ToList();
                var held = got.AsArray().Select(n => w.ByUid(n!.ToString())).OfType<Element>().Select(e => e.Id).ToHashSet();
                return named.All(e => held.Contains(e.Id)) && held.Except(named.Select(e => e.Id)).All(i => named.Any(e => e.GetDependentElements(null).Contains(i)));
            },
        },
        Field.Numbers("offset_mm", 3, "How far to move [x, y, z], mm; inside another set, in addition to its shift"),
        Field.Ref<DisplacementElement>("inside", "Set inside which this one is; null: on its own") with { Optional = true, None = true },
        new("path", Kind.Bool, "Dashed path line from the new place to the real one") { Optional = true },
    ];

    /// <summary>A repeated request finds the displacement that already holds the first element in this view.</summary>
    public override Element? Twin(Work work, Args asked)
    {
        var view = work.Get<View3D>(asked, "view");
        var first = Members(work, asked)[0];
        return DisplacementElement.IsElementDisplacedInView(view, first) ? work.Doc.GetElement(DisplacementElement.GetDisplacementElementId(view, first)) : null;
    }

    static List<ElementId> Members(Work work, Args a) => a.Texts("elements").Select((n, i) => (work.ById(n) ?? work.ByUid(n))?.Id ?? throw new Refusal("not_found", $"There is no element '{n}' in the model", $"{a.Where("elements")}[{i}]")).Distinct().ToList();

    static XYZ Offset(Args a) => a.Point3("offset_mm");
    static IEnumerable<DisplacementPath> Paths(Element e) => e.GetDependentElements(new ElementClassFilter(typeof(DisplacementPath))).Select(e.Document.GetElement).OfType<DisplacementPath>();

    public override JsonObject Read(Work work, Element e)
    {
        var d = (DisplacementElement)e;
        return new()
        {
            ["view"] = Look.Uid(work, d.OwnerViewId),
            ["elements"] = new JsonArray(d.GetDisplacedElementIds().Select(work.Doc.GetElement).Where(x => x is not null).Select(x => (JsonNode)x.UniqueId).ToArray()),
            ["offset_mm"] = Facts.Mm(d.GetRelativeDisplacement()),
            ["inside"] = Look.Uid(work, d.ParentId),
            ["path"] = Paths(d).Any(),
        };
    }

    /// <summary>The paths are drawn anew with the set, so losing one is no loss of anybody's work.</summary>
    public override ICollection<ElementId> Remade(Element element) => Paths(element).Select(p => p.Id).ToList();

    public override void Tell(Work work, Element element, JsonObject values) => values["from_its_place_mm"] = Facts.Mm(((DisplacementElement)element).GetAbsoluteDisplacement());

    /// <summary>The named ones with what Revit says has to go with them, all free to be moved in this view.</summary>
    static List<ElementId> Whole(Work work, View view, Args a, ElementId own)
    {
        var all = new List<ElementId>();
        foreach (var (id, i) in Members(work, a).Select((id, i) => (id, i)))
        {
            var e = work.Doc.GetElement(id);
            var at = $"{a.Where("elements")}[{i}]";
            if (!DisplacementElement.IsAllowedAsDisplacedElement(e)) throw new Refusal("not_supported", $"Revit does not allow displacing '{work.Words(e)}'", at);
            if (DisplacementElement.IsElementDisplacedInView(view, id) && DisplacementElement.GetDisplacementElementId(view, id) != own)
                throw new Refusal("exists_different", $"'{work.Words(e)}' is already displaced on this view by another set", at);
            all.Add(id);
            all.AddRange(DisplacementElement.GetAdditionalElementsToDisplace(work.Doc, view, id)
                .Where(x => work.Doc.GetElement(x) is { } more && DisplacementElement.IsAllowedAsDisplacedElement(more) && (!DisplacementElement.IsElementDisplacedInView(view, x) || DisplacementElement.GetDisplacementElementId(view, x) == own)));
        }
        return all.Distinct().ToList();
    }

    /// <summary>Parts show only in a view that is told to show them.</summary>
    static void ShowParts(Work work, View view, IEnumerable<ElementId> members)
    {
        if (!members.Any(i => work.Doc.GetElement(i) is Autodesk.Revit.DB.Part) || view.PartsVisibility == PartsVisibility.ShowPartsOnly) return;
        view.PartsVisibility = PartsVisibility.ShowPartsOnly;
        work.Say($"On view '{view.Name}' showing parts instead of whole elements is turned on");
    }

    public override Element Create(Work work, Args a)
    {
        var view = work.Get<View3D>(a, "view");
        var parent = a.Has("inside") ? work.Get<DisplacementElement>(a, "inside") : null;
        if (parent is not null && !DisplacementElement.IsValidAsParentInView(view, parent)) throw new Refusal("bad_args", "The inside set was made on another view", a.Where("inside"));
        ShowParts(work, view, Members(work, a));
        work.Doc.Regenerate();
        var members = Whole(work, view, a, ElementId.InvalidElementId);
        var made = DisplacementElement.Create(work.Doc, members, Offset(a), view, parent);
        if (a.Flag("path")) Draw(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var d = (DisplacementElement)e;
        if (a.AnyNew("view", "inside")) throw new Refusal("not_supported", "A set does not move to another view or into another set: delete it (element.delete) and create a new one", a.Where(a.New("view") ? "view" : "inside"));
        var view = (View)work.Doc.GetElement(d.OwnerViewId);
        if (a.New("elements"))
        {
            ShowParts(work, view, Members(work, a));
            d.SetDisplacedElementIds(Whole(work, view, a, d.Id));
        }
        if (a.New("offset_mm")) d.SetRelativeDisplacement(Offset(a));
        if (a.New("path") || a.New("elements"))
        {
            var old = Paths(d).Select(p => p.Id).ToList();
            bool wanted = a.Flag("path");
            if (old.Count > 0) work.Doc.Delete(old);
            if (wanted) Draw(work, d, a);
        }
        return true;
    }

    /// <summary>One path, from the lowest edge point of an element of the set, so that it shows how the set has moved.</summary>
    static void Draw(Work work, DisplacementElement d, Args a)
    {
        work.Doc.Regenerate();
        using var options = new Options { ComputeReferences = true, View = (View)work.Doc.GetElement(d.OwnerViewId) };
        foreach (var e in d.GetDisplacedElementIds().Select(work.Doc.GetElement))
        {
            var edges = Solids(e.get_Geometry(options)).SelectMany(s => s.Edges.Cast<Edge>())
                .Where(x => x.Reference is not null && DisplacementPath.IsValidReference(d, x.Reference))
                .OrderBy(x => x.AsCurve().GetEndPoint(0).Z).ThenBy(x => x.AsCurve().GetEndPoint(0).X + x.AsCurve().GetEndPoint(0).Y);
            if (edges.FirstOrDefault() is not { } edge) continue;
            DisplacementPath.Create(work.Doc, d, edge.Reference, 0);
            return;
        }
        throw new Refusal("not_supported", "These elements have no edge to draw a path line from. Remove path", a.Where("path"));
    }

    static IEnumerable<Solid> Solids(GeometryElement? geometry) => (geometry ?? Enumerable.Empty<GeometryObject>())
        .SelectMany(g => g is GeometryInstance i ? Solids(i.GetInstanceGeometry()) : g is Solid { Faces.Size: > 0 } s ? [s] : []);
}

/// <summary>The whole exploded diagram at once.</summary>
sealed class ExplodeView : Job
{
    static readonly BuiltInCategory[][] Order =
    [
        [BuiltInCategory.OST_StructuralFoundation], [BuiltInCategory.OST_Floors],
        [BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_CurtainWallPanels, BuiltInCategory.OST_CurtainWallMullions, BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Casework, BuiltInCategory.OST_GenericModel],
        [BuiltInCategory.OST_StructuralFraming], [BuiltInCategory.OST_Ceilings], [BuiltInCategory.OST_Roofs],
    ];

    public override string Name => "view.explode";
    public override string Title => "Displaced view with one command: by floors, by building categories (foundation, floors, walls, ceilings, roofing) or by layers of the named walls and slabs";
    public override string Synonyms => "explode the building by floors, exploded view of building, show floors separately, explode building, displaced view by levels";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "3D view", v => v is View3D { IsTemplate: false }),
        new("by", Kind.Choice, "levels: each floor higher by one step; categories: in turn foundation, floors, walls with openings, beams, ceilings, roof; layers: layers of the named walls, slabs, roofs (they are split into parts)")
        {
            Options = ["levels", "categories", "layers"],
        },
        Field.Mm("step_mm", "Distance between adjacent sets", 1, 1e6),
        new("elements", Kind.Texts, "For layers: which walls, slabs, roofs to explode by layers") { Optional = true },
        new("path", Kind.Bool, "Path lines to the real place") { Optional = true },
    ];

    static JsonObject Step(View view, IEnumerable<Element> members, XYZ offset, bool path) => new()
    {
        ["view"] = view.UniqueId, ["elements"] = new JsonArray(members.Select(e => (JsonNode)e.UniqueId).ToArray()),
        ["offset_mm"] = Facts.Mm(offset), ["path"] = path,
    };

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var view = work.Get<View3D>(a, "view");
        var (by, step, path) = (a.Text("by"), a.Number("step_mm").Ft(), a.Flag("path"));
        if (by == "layers" != a.Has("elements")) throw new Refusal("bad_args", "The elements list is given together with by: layers, and only with it", a.Where(a.Has("elements") ? "elements" : "by"));
        if (by == "layers")
        {
            var whole = a.Texts("elements").Select((n, i) => work.ById(n) ?? work.ByUid(n) ?? throw new Refusal("not_found", $"There is no element '{n}' in the model", $"{a.Where("elements")}[{i}]")).DistinctBy(e => e.Id).ToList();
            yield return new JobStep("parts.create", new JsonObject { ["elements"] = new JsonArray(whole.Select(e => (JsonNode)new JsonObject { ["element"] = e.UniqueId }).ToArray()) });
            foreach (var e in whole)
            {
                // Outwards from the room for a wall, upwards for what lies flat.
                var away = e is Wall wall ? wall.Orientation : XYZ.BasisZ;
                var layers = PartUtils.GetAssociatedParts(work.Doc, e.Id, false, true).Select(work.Doc.GetElement).OfType<Autodesk.Revit.DB.Part>()
                    .Select(p => (Part: p, At: p.get_BoundingBox(null) is var box ? (box.Min + box.Max).DotProduct(away) / 2 : 0)).OrderBy(x => x.At).Select(x => (Element)x.Part).ToList();
                if (layers.Count < 2) also.Add($"'{work.Words(e)}': one layer only, nothing to separate");
                for (int i = 1; i < layers.Count; i++) yield return new JobStep("displacement.create", Step(view, [layers[i]], away * (step * i), path));
            }
            yield break;
        }

        var seen = new FilteredElementCollector(work.Doc, view.Id).WhereElementIsNotElementType()
            .Where(e => e.Category is { CategoryType: CategoryType.Model } && e.get_BoundingBox(null) is not null && e is not Autodesk.Revit.DB.Part && DisplacementElement.IsAllowedAsDisplacedElement(e)).ToList();
        var levels = new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        int Rank(Element e)
        {
            if (by == "categories") return Array.FindIndex(Order, o => o.Contains(e.Category!.BuiltInCategory));
            if (work.Doc.GetElement(e.LevelId) is Level own) return levels.FindIndex(l => l.Id == own.Id);
            // What has no level of its own goes with the storey it stands on.
            return Math.Max(0, levels.FindLastIndex(l => l.ProjectElevation <= e.get_BoundingBox(null).Min.Z + 1e-3));
        }
        var groups = seen.Select(e => (Element: e, Rank: Rank(e))).Where(x => x.Rank >= 0).GroupBy(x => x.Rank, x => x.Element).OrderBy(g => g.Key).ToList();
        int left = seen.Count - groups.Sum(g => g.Count());
        if (left > 0) also.Add($"Left in place (outside the layer order): {left}");
        if (groups.Count < 2) throw new Refusal("not_supported", by == "levels" ? "Everything on this view is on one floor, nothing to separate" : "This view has one building category, nothing to separate", a.Where("by"));
        for (int i = 1; i < groups.Count; i++) yield return new JobStep("displacement.create", Step(view, groups[i], XYZ.BasisZ * (step * i), path));
    }
}
