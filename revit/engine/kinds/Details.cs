using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What is drawn on one view only: lines, hatched and masking regions, detail items.</summary>
abstract class DetailKind : AnnotationKind
{
    protected static Field Point(string name, string title) => new(name, Kind.Point, $"{title} [x, y], mm. {Flat.Told}") { Moves = true };

    protected static Field StyleField => Field.Ref<GraphicsStyle>("style", "Line style", IsLineStyle) with { Optional = true };
    static bool IsLineStyle(Element e) => e is GraphicsStyle { GraphicsStyleType: GraphicsStyleType.Projection, GraphicsStyleCategory.Parent.BuiltInCategory: BuiltInCategory.OST_Lines };

    protected static XYZ At(View view, Args a, string field) => Flat.At(view, a.Point(field));
    protected static View Of(Work work, Element e) => (View)work.Doc.GetElement(e.OwnerViewId);

    /// <summary>A point of the view as two numbers in feet, for work in the plane of the view.</summary>
    protected static XYZ Down(View view, XYZ p) => view is ViewSection ? new(p.DotProduct(view.RightDirection), p.DotProduct(view.UpDirection), 0) : new(p.X, p.Y, 0);
}

sealed class DetailLineKind : DetailKind
{
    public override string Name => "detail_line";
    public override string Title => "detail line on a view: segment or arc; a chain is several commands with shared ends";
    public override string Synonyms => "draw a line, line on a drawing, segment on a view, draw line, auxiliary line, add a line, freehand line, underline on a drawing, sketch line";
    public override bool Is(Element e) => e is DetailCurve { ViewSpecific: true } c && c.Category?.BuiltInCategory == BuiltInCategory.OST_Lines;
    public override Field[] Fields =>
    [
        ViewField, Point("start_mm", "Start"), Point("end_mm", "End"),
        new("through_mm", Kind.Point, "The arc passes through this point [x, y], mm; without it, a segment") { Optional = true, None = true, Moves = true },
        StyleField,
    ];

    Curve Curve(View view, Args a)
    {
        var (start, end) = (At(view, a, "start_mm"), At(view, a, "end_mm"));
        if (start.DistanceTo(end).Mm() < 1) throw new Refusal("bad_args", "The start and end coincide (a circle is two arcs)", a.Where("end_mm"));
        if (!a.Has("through_mm")) return Line.CreateBound(start, end);
        var through = At(view, a, "through_mm");
        if (Line.CreateBound(start, end).Distance(through).Mm() < 1) throw new Refusal("bad_args", "The arc point lies on the straight line between the ends", a.Where("through_mm"));
        return Arc.Create(start, end, through);
    }

    public override Element Create(Work work, Args a)
    {
        var view = ViewOf(work, a);
        var line = work.Doc.Create.NewDetailCurve(view, Curve(view, a));
        if (a.Has("style")) line.LineStyle = work.Get<GraphicsStyle>(a, "style");
        Meant(work, line, a);
        return line;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("view")) return false;
        var line = (DetailCurve)e;
        if (a.AnyNew("start_mm", "end_mm", "through_mm")) line.SetGeometryCurve(Curve(Of(work, e), a), true);
        Meant(work, e, a);
        if (a.New("style")) line.LineStyle = work.Get<GraphicsStyle>(a, "style");
        return true;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (view, line) = (Of(work, e), (DetailCurve)e);
        var curve = line.GeometryCurve;
        if (!curve.IsBound || curve is not (Line or Arc)) throw new Refusal("not_supported", $"'{work.Words(e)}': not a segment or an arc");
        return new()
        {
            ["view"] = view.UniqueId, ["start_mm"] = Place(view, curve.GetEndPoint(0)), ["end_mm"] = Place(view, curve.GetEndPoint(1)),
            ["through_mm"] = curve is Arc ? Place(view, curve.Evaluate(0.5, true)) : null, ["style"] = line.LineStyle.UniqueId,
        };
    }

    /// <summary>Any point of an arc names the same arc, and the model tells the middle one.</summary>
    public override void Meant(Work work, Element e, Args a)
    {
        var view = Of(work, e);
        if (a.Has("through_mm") && ((DetailCurve)e).GeometryCurve is Arc arc && arc.Distance(At(view, a, "through_mm")).Mm() <= Sheet.LengthTolerance) a.Yield("through_mm", Place(view, arc.Evaluate(0.5, true)));
    }
}

sealed class RegionKind : DetailKind
{
    public override string Name => "region";
    public override string Title => "region on a view: hatch (colored) or masking";
    public override string Synonyms => "hatch, color fill on a view, cover with white, filled region, color region, "
        + "masking region, soil hatch, fill, concrete hatch on a detail, paint a wall on a drawing, hide under white, solid fill";
    public override bool Is(Element e) => e is FilledRegion;
    public override Field[] Fields =>
    [
        ViewField,
        new("contour_mm", Kind.Contour, $"Outer contour: corners [x, y] in order, mm. {Flat.Told}") { Moves = true },
        new("holes", Kind.List, "Holes inside the contour and pieces of the same region separate from it") { Optional = true, Item = [new("contour_mm", Kind.Contour, "Corners [x, y], mm")] },
        Field.Ref<FilledRegionType>("type", "Filled region type with a hatch; without it, the first in the project") with { Optional = true },
        new("masking", Kind.Bool, "Masking: covers everything under it, without hatch") { Optional = true },
        Field.Ref<GraphicsStyle>("style", "Boundary line style", x => x is GraphicsStyle { GraphicsStyleType: GraphicsStyleType.Projection }) with { Optional = true },
    ];

    static CurveLoop Loop(View view, Args a) => Plan.Loop(Flat.Outline(view, a));

    public override Element Create(Work work, Args a)
    {
        var (doc, view) = (work.Doc, ViewOf(work, a));
        if (view is ViewSheet) throw new Refusal("not_supported", "Revit does not let programs draw a region on a sheet: a view is needed", a.Where("view"));
        var loops = new List<CurveLoop> { Loop(view, a) };
        var outline = Plan.Outline(a);
        foreach (var hole in a.List("holes"))
        {
            var inner = Plan.Outline(hole);
            if (!Plan.Within(inner, outline) && !Plan.Apart(inner, outline)) throw new Refusal("bad_args", "This contour crosses or touches the main one", hole.Where("contour_mm"));
            loops.Add(Loop(view, hole));
        }
        FilledRegion made;
        if (a.Flag("masking"))
        {
            if (a.Has("type")) throw new Refusal("bad_args", "A masking region has no filled region type", a.Where("type"));
            made = FilledRegion.CreateMaskingRegion(doc, view.Id, loops);
        }
        else
        {
            var type = a.Has("type") ? work.Get<FilledRegionType>(a, "type").Id
                : new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).FirstElementId();
            made = FilledRegion.Create(doc, type, view.Id, loops);
        }
        if (a.Has("style")) Style(work, made, a);
        Note.Write(made, new JsonObject { ["holes"] = a.Json["holes"]?.DeepClone() });
        return made;
    }

    static void Style(Work work, FilledRegion region, Args a)
    {
        var style = work.Get<GraphicsStyle>(a, "style");
        if (!FilledRegion.IsValidLineStyleIdForFilledRegion(work.Doc, style.Id)) throw new Refusal("bad_args", $"Style '{style.Name}' is not suitable for region boundaries", a.Where("style"));
        region.SetLineStyleId(style.Id);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("view", "contour_mm", "holes", "masking")) return false;
        var region = (FilledRegion)e;
        if (a.New("type")) region.ChangeTypeId(work.Get<FilledRegionType>(a, "type").Id);
        if (a.New("style")) Style(work, region, a);
        return true;
    }

    public override string? Loses(Element e) => Styles(e).Count > 1 ? "different line styles on the sides of the region" : null;

    static List<Element> Styles(Element region) => region.GetDependentElements(new ElementClassFilter(typeof(CurveElement))).Select(region.Document.GetElement)
        .OfType<CurveElement>().Select(c => c.LineStyle).DistinctBy(s => s.Id).ToList();

    public override JsonObject Read(Work work, Element e)
    {
        var (view, region) = (Of(work, e), (FilledRegion)e);
        var loops = region.GetBoundaries()
            .Select(loop => Plan.Turns(loop.Select(c => c is Line ? Down(view, c.GetEndPoint(0)) : throw new Refusal("not_supported", "The region contour is not made of straight segments"))))
            .ToList();
        var asked = (Note.Read(e)?["holes"]?.AsArray() ?? []).Select(h => Plan.Points(h!["contour_mm"])).ToList();
        // The main outline is the largest of those that were not asked for as holes or separate pieces.
        loops = loops.OrderBy(h => asked.Any(q => Plan.Same(h, q))).ThenByDescending(Plan.Area).ToList();
        var holes = loops.Skip(1).OrderBy(h => asked.FindIndex(q => Plan.Same(h, q)) is var i && i < 0 ? int.MaxValue : i).ThenBy(h => h.Min(p => p.X)).ThenBy(h => h.Min(p => p.Y))
            .Select(h => (JsonNode)new JsonObject { ["contour_mm"] = Plan.Contour(h) }).ToArray();
        var styles = Styles(e);
        var read = new JsonObject
        {
            ["view"] = view.UniqueId, ["contour_mm"] = Plan.Contour(loops[0]), ["holes"] = holes.Length > 0 ? new JsonArray(holes) : null, ["masking"] = region.IsMasking,
        };
        if (!region.IsMasking) read["type"] = work.Doc.GetElement(region.GetTypeId()).UniqueId;
        if (styles.Count == 1) read["style"] = styles[0].UniqueId;
        return read;
    }
}

sealed class DetailItemKind : DetailKind
{
    public override string Name => "detail_item";
    public override string Title => "detail component or annotation symbol: by point or by line. A repeating detail is a row of them by command element.array";
    public override string Synonyms => "break line, break on a detail, bolt on a detail, typical detail, detail component, symbol, repeating detail, weld on a detail, "
        + "anchor on a detail, angle on a detail, outlet symbol, north arrow";
    public override bool Is(Element e) => e is FamilyInstance { ViewSpecific: true } i && Takes(i.Symbol);
    static bool Takes(Element e) => e is FamilySymbol s && s.Category?.BuiltInCategory is BuiltInCategory.OST_DetailComponents or BuiltInCategory.OST_GenericAnnotation;

    public override Field[] Fields =>
    [
        ViewField, Field.Ref<FamilySymbol>("type", "Type of the detail component or symbol", Takes),
        Point("position_mm", "Position (for a point-based element)") with { Optional = true },
        Point("start_mm", "Start (for a line-based element)") with { Optional = true },
        Point("end_mm", "End (for a line-based element)") with { Optional = true },
        new("angle_deg", Kind.Number, "Rotation of a point-based element on the view, degrees counterclockwise") { Optional = true, Min = -360, Max = 360, Moves = true },
        new("mirrored", Kind.Bool, "Mirrored") { Optional = true },
    ];

    static bool ByLine(FamilySymbol type) => type.Family.FamilyPlacementType == FamilyPlacementType.CurveBasedDetail;

    static Line Line(View view, Args a)
    {
        foreach (var field in new[] { "start_mm", "end_mm" }) if (!a.Has(field)) throw new Refusal("bad_args", "This element is placed by a line: name start_mm and end_mm", a.Where(field));
        var (start, end) = (At(view, a, "start_mm"), At(view, a, "end_mm"));
        return start.DistanceTo(end).Mm() >= 1 ? Autodesk.Revit.DB.Line.CreateBound(start, end) : throw new Refusal("bad_args", "The start and end coincide", a.Where("end_mm"));
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, view) = (work.Doc, ViewOf(work, a));
        var type = work.Get<FamilySymbol>(a, "type");
        if (!type.IsActive) type.Activate();
        var unused = ByLine(type) ? new[] { "position_mm", "angle_deg" } : ["start_mm", "end_mm"];
        if (unused.FirstOrDefault(a.Has) is { } extra) throw new Refusal("bad_args", ByLine(type) ? "This element is placed by a line" : "This element is placed by a point", a.Where(extra));
        FamilyInstance made;
        if (ByLine(type)) made = doc.Create.NewFamilyInstance(Line(view, a), type, view);
        else
        {
            if (!a.Has("position_mm")) throw new Refusal("bad_args", "This element is placed by a point: name position_mm", a.Where("position_mm"));
            made = doc.Create.NewFamilyInstance(At(view, a, "position_mm"), type, view);
        }
        doc.Regenerate();
        Arrange(made, view, a);
        return made;
    }

    static XYZ Hand(FamilyInstance i) => i.Mirrored ? -i.HandOrientation : i.HandOrientation;
    static double Angle(View view, FamilyInstance i) => Math.Atan2(Hand(i).DotProduct(view.UpDirection), Hand(i).DotProduct(view.RightDirection)) * 180 / Math.PI;

    static void Arrange(FamilyInstance i, View view, Args a)
    {
        var doc = i.Document;
        if (a.Has("mirrored") && i.Mirrored != a.Flag("mirrored"))
        {
            // Few detail items have arrows to flip them by, but Revit mirrors any: so that its place and its turn stay, across the way it looks or along its line.
            var (at, across) = i.Location is LocationCurve { Curve: Line line } ? (line.GetEndPoint(0), view.ViewDirection.CrossProduct(line.Direction)) : (((LocationPoint)i.Location).Point, i.HandOrientation);
            ElementTransformUtils.MirrorElements(doc, [i.Id], Plane.CreateByNormalAndOrigin(across, at), false);
            doc.Regenerate();
            if (i.Mirrored != a.Flag("mirrored")) throw new Refusal("revit_refused", "Revit did not mirror this element", a.Where("mirrored"));
        }
        if (i.Location is not LocationPoint point) return;
        if (a.Has("angle_deg") && Math.Abs(Math.IEEERemainder(a.Number("angle_deg") - Angle(view, i), 360)) > 1e-6)
        {
            var axis = Autodesk.Revit.DB.Line.CreateBound(point.Point, point.Point + view.ViewDirection);
            ElementTransformUtils.RotateElement(doc, i.Id, axis, Math.IEEERemainder(a.Number("angle_deg") - Angle(view, i), 360) * Math.PI / 180);
            doc.Regenerate();
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var i = (FamilyInstance)e;
        if (a.New("view")) return false;
        var view = Of(work, e);
        if (a.New("type"))
        {
            var type = work.Get<FamilySymbol>(a, "type");
            if (ByLine(type) != ByLine(i.Symbol)) return false;
            if (!type.IsActive) type.Activate();
            i.ChangeTypeId(type.Id);
        }
        if (i.Location is LocationCurve curve && a.AnyNew("start_mm", "end_mm")) curve.Curve = Line(view, a);
        if (i.Location is LocationPoint point && a.New("position_mm"))
        {
            var move = At(view, a, "position_mm") - point.Point;
            ElementTransformUtils.MoveElement(work.Doc, i.Id, move - view.ViewDirection * move.DotProduct(view.ViewDirection));
        }
        work.Doc.Regenerate();
        Arrange(i, view, a);
        return true;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (view, i) = (Of(work, e), (FamilyInstance)e);
        var read = new JsonObject { ["view"] = view.UniqueId, ["type"] = i.Symbol.UniqueId, ["mirrored"] = i.Mirrored };
        if (i.Location is LocationCurve { Curve: var curve })
            (read["start_mm"], read["end_mm"]) = (Place(view, curve.GetEndPoint(0)), Place(view, curve.GetEndPoint(1)));
        else if (i.Location is LocationPoint point)
            (read["position_mm"], read["angle_deg"]) = (Place(view, point.Point), Math.Round(Angle(view, i), 6));
        return read;
    }
}

sealed class DetailOrder : EditCommand
{
    static readonly (string Key, string Title)[] Ways = [("front", "to front"), ("back", "to back"), ("forward", "one step forward"), ("backward", "one step backward")];

    public override string Name => "detail.order";
    public override string Group => "annotation";
    public override string Title => "Draw order on a view: which of the lines, regions and detail components lies on top of what";
    public override string Synonyms => "bring to front, send to back, draw order, bring forward, send backward";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View", v => v is View { IsTemplate: false }), Many,
        new("to", Kind.Choice, "Where to: " + string.Join(", ", Ways.Select(w => $"{w.Key} — {w.Title}"))) { Options = Ways.Keys() }, OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (view, to) = (work.Get<View>(a, "view"), a.Text("to"));
        var ids = a.List("elements").Select(x => Any(edit, x).Id).Distinct().ToList();
        if (ids.Count == 0 || !DetailElementOrderUtils.AreDetailElements(doc, view, ids))
            throw new Refusal("not_supported", "Only lines, regions, detail components and detail groups of this view have a draw order", a.Where("elements"));
        var all = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElementIds()
            .Where(i => DetailElementOrderUtils.IsDetailElement(doc, view, i)).ToHashSet();
        List<ElementId> Sorted() => DetailElementOrderUtils.GetDrawOrderForDetails(view, all).ToList();
        bool Done(List<ElementId> order) => to switch
        {
            "front" => order.TakeLast(ids.Count).All(ids.Contains),
            "back" => order.Take(ids.Count).All(ids.Contains),
            _ => false,
        };
        var before = Sorted();
        var already = Done(before);
        if (!already)
        {
            Editables(edit);
            edit.Do(Title, () =>
            {
                if (to == "front") DetailElementOrderUtils.BringToFront(doc, view, ids);
                else if (to == "back") DetailElementOrderUtils.SendToBack(doc, view, ids);
                else if (to == "forward") DetailElementOrderUtils.BringForward(doc, view, ids);
                else DetailElementOrderUtils.SendBackward(doc, view, ids);
            });
        }
        var order = Sorted();
        if (to is "front" or "back" && !Done(order)) throw new Refusal("mismatch", "The order did not change as specified", a.Where("to"));
        edit.Row(new JsonObject { ["moved"] = ids.Count, ["of"] = all.Count, ["changed"] = !order.SequenceEqual(before), ["already"] = already });
    }
}
