using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>How a bar is bent, drawn beside it on a view with the lengths of its sides.</summary>
sealed class BendingDetailKind : AnnotationKind
{
    public override string Name => "rebar_bending";
    public override string Title => "bending detail of a bar on a view: with segment dimensions";
    public override string Synonyms => "bar sketch, bent bar sketch, bar shape on a drawing, bar bending detail, bending detail";
    public override bool Is(Element e) => IsOne(e);
    /// <summary>To Revit it is a tag of a kind of its own.</summary>
    public static bool IsOne(Element e) => e is IndependentTag && RebarBendingDetail.IsBendingDetail(e);

    public override Field[] Fields =>
    [
        Field.Ref<Element>("bar", "Bar or rebar set; it must be visible in this view", e => e is Rebar or RebarInSystem), ViewField, PositionField,
        Field.Ref<RebarBendingDetailType>("type", "Bending detail type. If not named: the first in the file") with { Optional = true },
        new("angle_deg", Kind.Number, "Rotation in the view, degrees counterclockwise") { Optional = true, Otherwise = 0, Min = -360, Max = 360, Moves = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var view = (View)e.Document.GetElement(e.OwnerViewId);
        return new()
        {
            ["bar"] = e.Document.GetElement(RebarBendingDetail.GetHost(e)?.ElementId ?? ElementId.InvalidElementId)?.UniqueId, ["view"] = view.UniqueId,
                ["position_mm"] = Place(view, RebarBendingDetail.GetPosition(e)),
            ["type"] = e.Document.GetElement(e.GetTypeId())?.UniqueId, ["angle_deg"] = Math.Round(RebarBendingDetail.GetRotation(e) * 180 / Math.PI, 6),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, view, bar) = (work.Doc, ViewOf(work, a), work.Get<Element>(a, "bar"));
        var type = a.Has("type") ? work.Get<RebarBendingDetailType>(a, "type")
            : new FilteredElementCollector(doc).OfClass(typeof(RebarBendingDetailType)).Cast<RebarBendingDetailType>().FirstOrDefault() ?? RebarBendingDetailType.CreateRealistic(doc);
        try { return RebarBendingDetail.Create(doc, view.Id, bar.Id, 0, type, At(view, a), a.Number("angle_deg") * Math.PI / 180); }
        catch (Autodesk.Revit.Exceptions.ArgumentException x) when (x.ParamName == "viewId")
        {
            throw new Refusal("bad_args", $"Revit does not place a bending detail of this bar on view '{view.Name}': the bar is not visible in it. A view is needed whose depth and crop it falls into", a.Where("view"));
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("bar", "view")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<RebarBendingDetailType>(a, "type").Id);
        if (a.New("position_mm")) RebarBendingDetail.SetPosition(e, At((View)e.Document.GetElement(e.OwnerViewId), a));
        if (a.New("angle_deg")) RebarBendingDetail.SetRotation(e, a.Number("angle_deg") * Math.PI / 180);
        return true;
    }
}

sealed class BendingDetailTypeKind : RebarTypeKindOf<RebarBendingDetailType>
{
    static readonly (string, BendingDetailDisplayMode)[] Modes = [("real", BendingDetailDisplayMode.Realistic), ("scheme", BendingDetailDisplayMode.Schematic)];

    /// <summary>To the element name of such a type Revit adds a word of how it draws.</summary>
    public static string Own(RebarBendingDetailType t) => t.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_NAME)?.AsString() ?? t.Name;

    public override string Name => "rebar_bending_type";
    public override string Title => "bending detail type: by real dimensions or as a scheme, with which dimensions";
    public override string Synonyms => "bar sketch type, bending detail type";
    public override Field[] Fields =>
    [
        NameField, new("draws", Kind.Choice, "real: the bar at the view scale, scheme: a diagram in a frame of its own size") { Options = Modes.Keys() },
        new("lengths", Kind.Bool, "Segment lengths") { Optional = true }, new("hook_lengths", Kind.Bool, "Hook lengths too") { Optional = true },
            new("overall", Kind.Bool, "Overall dimensions and the legs of inclined segments") { Optional = true },
        new("bends", Kind.Bool, "Bend radii") { Optional = true }, new("angles", Kind.Bool, "Angles") { Optional = true },
        Field.Ref<FamilySymbol>("tag", "Rebar tag that is part of the bending detail. null: without it", s => s.Category?.BuiltInCategory == BuiltInCategory.OST_RebarTags) with { Optional = true,
            None = true },
        Field.Mm("width_mm", "Width of the scheme frame on the sheet", 1, 1000) with { Optional = true, None = true, Of = "draws" },
            Field.Mm("height_mm", "Height of the scheme frame on the sheet", 1, 1000) with { Optional = true, None = true, Of = "draws" },
    ];

    protected override RebarBendingDetailType Make(Document doc, Args a) =>
        Modes.Of(a.Text("draws")) == BendingDetailDisplayMode.Realistic ? RebarBendingDetailType.CreateRealistic(doc) : RebarBendingDetailType.CreateSchematic(doc);

    public override JsonObject Read(Work work, Element e)
    {
        var t = (RebarBendingDetailType)e;
        var scheme = t.DisplayMode == BendingDetailDisplayMode.Schematic;
        return new()
        {
            ["name"] = Own(t), ["draws"] = Modes.Key(t.DisplayMode), ["lengths"] = t.SegmentLengthDimensionsEnabled, ["hook_lengths"] = t.SegmentLengthDimensionsForHooksEnabled,
                ["overall"] = t.OrthogonalAndOverallDimesionsEnabled,
            ["bends"] = t.BendDiameterDimensionsEnabled, ["angles"] = t.AngularDimensionsEnabled, ["tag"] = e.Document.GetElement(t.TagTypeId)?.UniqueId,
                ["width_mm"] = scheme ? t.SchematicWidth.Mm() : null, ["height_mm"] = scheme ? t.SchematicHeight.Mm() : null,
        };
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (RebarBendingDetailType)e;
        if (!a.ForNew && a.New("draws")) return false;
        if (Own(t) != a.Text("name")) t.Name = Proper(a);
        if (a.Has("lengths")) t.SegmentLengthDimensionsEnabled = a.Flag("lengths");
        if (a.Has("hook_lengths")) t.SegmentLengthDimensionsForHooksEnabled = a.Flag("hook_lengths");
        if (a.Has("overall")) t.OrthogonalAndOverallDimesionsEnabled = a.Flag("overall");
        if (a.Has("bends")) t.BendDiameterDimensionsEnabled = a.Flag("bends");
        if (a.Has("angles")) t.AngularDimensionsEnabled = a.Flag("angles");
        if (a.New("tag")) t.TagTypeId = a.Has("tag") ? work.Get<FamilySymbol>(a, "tag").Id : ElementId.InvalidElementId;
        foreach (var (name, set) in new (string, Action<double>)[] { ("width_mm", v => t.SchematicWidth = v), ("height_mm", v => t.SchematicHeight = v) })
        {
            if (!a.Has(name) || !a.New(name)) continue;
            if (t.DisplayMode == BendingDetailDisplayMode.Realistic) throw new Refusal("bad_args", "Only a scheme (draws: scheme) has a frame: a real bar is drawn at the view scale",
                a.Where(name));
            set(a.Number(name).Ft());
        }
        return true;
    }
}

/// <summary>One tag for all bars of a row or of several, with a dimension line that has a tick at every bar.</summary>
sealed class MultiTagKind : AnnotationKind
{
    public override string Name => "multi_tag";
    public override string Title => "tag of a group of bars: a common tag and a dimension line with a tick at each bar";
    public override string Synonyms => "leader to a row of rebar, one tag for several bars, label rebar, tag rebar, multi-rebar annotation, tag several bars";
    public override bool Is(Element e) => e is MultiReferenceAnnotation;

    public override Field[] Fields =>
    [
        new("bars", Kind.List, "Rebar sets and bars running in one direction") { AnyOrder = true, Filled = true, Item = [Field.Ref<Rebar>("bar", "Bar or bar set")] },
        ViewField, Field.Ref<MultiReferenceAnnotationType>("type", "Multi-rebar annotation type"),
        new("line_mm", Kind.Point, $"Point [x, y] through which the dimension line goes; the line itself runs across the bars. {Flat.Told}") { Moves = true },
        PositionField with { Title = $"Where the tag stands [x, y], mm. {Flat.Told}" },
    ];

    static IndependentTag? TagOf(MultiReferenceAnnotation m) => m.Document.GetElement(m.TagId) as IndependentTag;

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, m) = (e.Document, (MultiReferenceAnnotation)e);
        var (view, tag, line) = ((View)doc.GetElement(m.OwnerViewId), TagOf(m), (doc.GetElement(m.DimensionId) as Dimension)?.Curve as Line);
        // References of the dimension name every bar, and those of the tag may be only the first one.
        var bars = ((Dimension)doc.GetElement(m.DimensionId)).References.Cast<Reference>().Select(r => r.ElementId).Distinct().Select(doc.GetElement).OfType<Rebar>().Select(r =>
            (JsonNode)new JsonObject { ["bar"] = r.UniqueId }).ToArray();
        return new()
        {
            ["bars"] = new JsonArray(bars), ["view"] = view.UniqueId, ["type"] = doc.GetElement(m.GetTypeId()).UniqueId, ["line_mm"] = line is null ? null : Place(view, line.Origin),
                ["position_mm"] = tag is null ? null : Place(view, tag.TagHeadPosition),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var m = (MultiReferenceAnnotation)e;
        (values["text"], values["marks"]) = (TagOf(m)?.TagText, ((Dimension)e.Document.GetElement(m.DimensionId)).References.Size);
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, view, bars) = (work.Doc, ViewOf(work, a), a.List("bars").Select(b => work.Get<Rebar>(b, "bar")).DistinctBy(b => b.Id).ToList());
        var eye = view.ViewDirection;
        XYZ Seen(XYZ way) => way - eye * way.DotProduct(eye);
        // Bars seen from their side: the line goes across them. Bars seen from their ends: along the row.
        var lines = bars.Select(b => (Bar: b, Way: Seen(Longest(b)))).ToList();
        XYZ across;
        if (lines[0].Way.GetLength() > 1e-3) across = eye.CrossProduct(lines[0].Way.Normalize());
        else
        {
            var row = bars.FirstOrDefault(b => b.LayoutRule != RebarLayoutRule.Single)?.GetShapeDrivenAccessor().Normal ?? (bars.Count > 1 ? Start(bars[^1]) - Start(bars[0]) : view.RightDirection);
            across = Seen(row).GetLength() > 1e-3 ? Seen(row).Normalize() : throw new Refusal("bad_args", "The bars of the row lie one behind another in this view: there is nothing to put ticks on", a.Where("view"));
        }
        if (lines.FirstOrDefault(l => l.Way.GetLength() > 1e-3 && Math.Abs(l.Way.Normalize().DotProduct(across)) > 1e-3) is { Bar: { } odd }) throw new Refusal("bad_args",
            $"Bar '{work.NameOf(odd)}' runs in a different direction than the others", a.Where("bars"));
        using var options = new MultiReferenceAnnotationOptions(work.Get<MultiReferenceAnnotationType>(a, "type"))
        {
            DimensionLineDirection = across, DimensionPlaneNormal = eye, DimensionLineOrigin = Flat.At(view, a.Point("line_mm")), TagHeadPosition = At(view, a),
                DimensionStyleType = DimensionStyleType.Linear,
        };
        options.SetElementsToDimension(bars.Select(b => b.Id).ToList());
        try { return MultiReferenceAnnotation.Create(doc, view.Id, options); }
        catch (Autodesk.Revit.Exceptions.ArgumentException x)
        {
            throw new Refusal("revit_refused", $"Revit does not place such a tag on view '{view.Name}': the bars are seen in it neither fully from the side nor end on. Revit: {x.Message}", a.Where("view"));
        }
    }

    static XYZ Start(Rebar r) => r.GetCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, 0)[0].GetEndPoint(0);
    static XYZ Longest(Rebar r) => r.GetCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, 0).MaxBy(c => c.Length)!.ComputeDerivatives(0.5, true).BasisX.Normalize();

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("bars", "view", "line_mm")) return false;
        var m = (MultiReferenceAnnotation)e;
        if (a.New("type")) m.ChangeTypeId(work.Get<MultiReferenceAnnotationType>(a, "type").Id);
        if (a.New("position_mm") && TagOf(m) is { } tag) tag.TagHeadPosition = At((View)e.Document.GetElement(m.OwnerViewId), a);
        return true;
    }

    public override ICollection<ElementId> Remade(Element element) => [((MultiReferenceAnnotation)element).TagId, ((MultiReferenceAnnotation)element).DimensionId];
}

sealed class MultiTagTypeKind : RebarTypeKindOf<MultiReferenceAnnotationType>
{
    public override string Name => "multi_tag_type";
    public override string Title => "multi-rebar annotation type: which tag and which dimension line";
    public override string Synonyms => "leader type for a row of rebar, multi-rebar annotation type";
    public override Field[] Fields =>
    [
        NameField, Field.Ref<FamilySymbol>("tag", "Rebar tag", s => s.Category?.BuiltInCategory == BuiltInCategory.OST_RebarTags),
            Field.Ref<DimensionType>("dimension", "Linear dimension style", d => ((DimensionType)d).StyleType == DimensionStyleType.Linear),
        new("distances", Kind.Bool, "Whether to write the distances between bars") { Optional = true, Otherwise = false },
            new("one_head", Kind.Bool, "One tag for all bars rather than one for each") { Optional = true, Otherwise = true },
    ];

    /// <summary>Revit makes only the very first of them from nothing.</summary>
    protected override MultiReferenceAnnotationType Make(Document doc, Args a) =>
        new FilteredElementCollector(doc).OfClass(typeof(MultiReferenceAnnotationType)).FirstElement() is MultiReferenceAnnotationType first
            ? (MultiReferenceAnnotationType)first.Duplicate(a.Text("name")) : MultiReferenceAnnotationType.CreateDefault(doc);

    public override JsonObject Read(Work work, Element e)
    {
        var t = (MultiReferenceAnnotationType)e;
        return new() { ["name"] = t.Name, ["tag"] = e.Document.GetElement(t.TagTypeId)?.UniqueId, ["dimension"] = e.Document.GetElement(t.DimensionStyleId)?.UniqueId,
            ["distances"] = t.ShowDimensionText, ["one_head"] = t.GroupTagHeads };
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (MultiReferenceAnnotationType)e;
        Rename(t, a);
        if (a.New("tag")) t.TagTypeId = work.Get<FamilySymbol>(a, "tag").Id;
        if (a.New("dimension")) t.DimensionStyleId = work.Get<DimensionType>(a, "dimension").Id;
        (t.ShowDimensionText, t.GroupTagHeads) = (a.Flag("distances"), a.Flag("one_head"));
        return true;
    }
}

/// <summary>The sign on a plan that shows how far an area, a path or a fabric reaches and which way its bars go.</summary>
sealed class RebarSpanKind : AnnotationKind
{
    public override string Name => "rebar_span";
    public override string Title => "rebar span symbol on a plan: direction of bars and extent of the area";
    public override string Synonyms => "fabric sheet span symbols, rebar span arrow, reinforcement direction on a plan, rebar span symbol";
    public override bool Is(Element e) => IsOne(e);
    /// <summary>To Revit they are tags too.</summary>
    public static bool IsOne(Element e) => e is RebarSystemSpanSymbol or PathReinSpanSymbol or FabricReinSpanSymbol;

    static BuiltInCategory SignOf(Element e) => e switch { AreaReinforcement => BuiltInCategory.OST_AreaReinSpanSymbol, PathReinforcement => BuiltInCategory.OST_PathReinSpanSymbol,
        _ => BuiltInCategory.OST_FabricReinSpanSymbol };

    public override Field[] Fields =>
    [
        Field.Ref<Element>("of", "What it shows: area reinforcement, path reinforcement, fabric sheet", e => e is AreaReinforcement or PathReinforcement or FabricSheet),
            ViewField with { Title = "Plan: id or name" },
        Field.Ref<FamilySymbol>("type", "Symbol type. If not named: the first suitable one",
            s => s.Category?.BuiltInCategory is BuiltInCategory.OST_AreaReinSpanSymbol or BuiltInCategory.OST_PathReinSpanSymbol or BuiltInCategory.OST_FabricReinSpanSymbol) with { Optional = true },
        PositionField,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (tag, view) = ((IndependentTag)e, (View)e.Document.GetElement(e.OwnerViewId));
        return new() { ["of"] = tag.GetTaggedLocalElements().FirstOrDefault()?.UniqueId, ["view"] = view.UniqueId, ["type"] = e.Document.GetElement(e.GetTypeId()).UniqueId,
            ["position_mm"] = Place(view, tag.TagHeadPosition) };
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, view, of) = (work.Doc, ViewOf(work, a), work.Get<Element>(a, "of"));
        var type = a.Has("type") ? work.Get<FamilySymbol>(a, "type") : new FilteredElementCollector(doc).OfCategory(SignOf(of)).OfClass(typeof(FamilySymbol)).FirstElement() as FamilySymbol
            ?? throw new Refusal("not_found", "The file has no span symbol for this: load its family (family.load)", a.Where("type"));
        if (type.Category.BuiltInCategory != SignOf(of)) throw new Refusal("bad_args", $"Symbol '{type.Name}' is for another kind of reinforcement", a.Where("type"));
        if (!type.IsActive) type.Activate();
        var (host, at) = (new LinkElementId(of.Id), At(view, a));
        try
        {
            IndependentTag made = of switch
            {
                AreaReinforcement => RebarSystemSpanSymbol.Create(doc, view.Id, host, at, type.Id), PathReinforcement => PathReinSpanSymbol.Create(doc, view.Id, host, at, type.Id),
                    _ => FabricReinSpanSymbol.Create(doc, view.Id, host, at, type.Id),
            };
            doc.Regenerate();
            // The sign of a path jumps onto the middle of its bars.
            if (!Flat.Near(view, made.TagHeadPosition, at)) made.TagHeadPosition = at;
            return made;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException x)
        {
            throw new Refusal("revit_refused", $"Revit does not place this symbol on view '{view.Name}': a plan on which the reinforcement is visible is needed. Revit: {x.Message}", a.Where("view"));
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("of", "view", "type")) return false;
        if (a.New("position_mm")) ((IndependentTag)e).TagHeadPosition = At((View)e.Document.GetElement(e.OwnerViewId), a);
        return true;
    }
}
