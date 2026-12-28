using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A straight or arched line that stands in the model by itself. A chain is asked for segment by segment.</summary>
abstract class LineKind : ElementKind
{
    protected abstract BuiltInCategory Category { get; }
    /// <summary>2 for a line flat on a level, 3 for one anywhere in space.</summary>
    protected virtual int Dims => 2;
    /// <summary>What says where a flat line lies, besides its points.</summary>
    protected abstract Field[] Where { get; }

    public override bool Is(Element e) => e is ModelCurve { GeometryCurve: Line or Arc { IsBound: true } } && e.Category?.BuiltInCategory == Category;

    public override Field[] Fields =>
    [
        .. Where,
        new("start_mm", Kind.Point, "Start, mm") { Dims = Dims, Moves = true },
        new("end_mm", Kind.Point, "End, mm") { Dims = Dims, Moves = true },
        new("mid_mm", Kind.Point, "Any point of the arc between the ends, mm (the middle is read back); null: a straight segment") { Dims = Dims, OnArc = "start_mm end_mm", Optional = true, None = true, Moves = true },
    ];

    JsonArray Out(XYZ p) => Dims == 2 ? Plan.Point(p) : new(p.X.Mm(), p.Y.Mm(), p.Z.Mm());

    public override JsonObject Read(Work work, Element e)
    {
        var curve = ((ModelCurve)e).GeometryCurve;
        var values = new JsonObject
        {
            ["start_mm"] = Out(curve.GetEndPoint(0)), ["end_mm"] = Out(curve.GetEndPoint(1)),
            ["mid_mm"] = curve is Arc ? Out(curve.Evaluate(0.5, true)) : null,
        };
        ReadWhere(work, (ModelCurve)e, values);
        return values;
    }

    protected abstract void ReadWhere(Work work, ModelCurve line, JsonObject values);

    /// <summary>Revit may pull the end of a new boundary to a neighbour a millimetre away; the asked line is set again.</summary>
    protected static ModelCurve Exactly(ModelCurve line, Curve asked)
    {
        line.Document.Regenerate();
        var got = line.GeometryCurve;
        if (!Plan.Near(got.GetEndPoint(0), asked.GetEndPoint(0)) || !Plan.Near(got.GetEndPoint(1), asked.GetEndPoint(1)) || !Plan.Near(got.Evaluate(0.5, true), asked.Evaluate(0.5, true)))
            line.SetGeometryCurve(asked, true);
        return line;
    }

    /// <param name="height">Where a flat line lies.</param>
    protected Curve Geometry(Args a, double height)
    {
        XYZ At(string field)
        {
            if (Dims == 2) return Plan.At(a.Point(field), height);
            return a.Point3(field);
        }
        XYZ start = At("start_mm"), end = At("end_mm");
        if (start.DistanceTo(end).Mm() < 1) throw new Refusal("bad_args", "The start and end of the line coincide or are closer than 1 mm", a.Where("end_mm"));
        if (!a.Has("mid_mm")) return Line.CreateBound(start, end);
        var mid = At("mid_mm");
        if ((mid - start).CrossProduct(end - start).GetLength() / start.DistanceTo(end) < 1.0.Ft())
            throw new Refusal("bad_args", "The arc point lies on the straight line between the ends: no arc comes out", a.Where("mid_mm"));
        return Arc.Create(start, end, mid);
    }
}

sealed class ModelLineKind : LineKind
{
    public override string Name => "model_line";
    public override string Group => "annotation";
    public override string Title => "model line";
    public override string Synonyms => "line in space, 3D line";
    protected override BuiltInCategory Category => BuiltInCategory.OST_Lines;
    protected override int Dims => 3;
    protected override Field[] Where => [new("style", Kind.Text, "Line style by name") { Optional = true }];

    protected override void ReadWhere(Work work, ModelCurve line, JsonObject values) => values["style"] = line.LineStyle.Name;

    static SketchPlane PlaneOf(Document doc, Curve curve)
    {
        XYZ start = curve.GetEndPoint(0), end = curve.GetEndPoint(1), normal;
        if (curve is Arc arc) normal = arc.Normal;
        else
        {
            var along = (end - start).Normalize();
            // Level if it can be, else upright through the line.
            normal = Math.Abs(along.Z) < 1e-9 ? XYZ.BasisZ : Math.Abs(along.Z) > 1 - 1e-9 ? XYZ.BasisX : along.CrossProduct(XYZ.BasisZ).Normalize();
        }
        return SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, start));
    }

    static void SetStyle(ModelCurve line, Args a)
    {
        if (!a.New("style")) return;
        var styles = line.GetLineStyleIds().Select(line.Document.GetElement).ToList();
        line.LineStyle = styles.FirstOrDefault(s => Work.Same(s.Name, a.Text("style")))
            ?? throw new Refusal("not_found", $"There is no line style '{a.Text("style")}'. There are: {string.Join(", ", styles.Select(s => s.Name).Take(30))}", a.Where("style"));
    }

    public override Element Create(Work work, Args a)
    {
        var curve = Geometry(a, 0);
        var line = work.Doc.Create.NewModelCurve(curve, PlaneOf(work.Doc, curve));
        SetStyle(line, a);
        return work.Stage.Put(line);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var line = (ModelCurve)e;
        SetStyle(line, a);
        if (!a.AnyNew("start_mm", "end_mm", "mid_mm")) return true;
        var (curve, plane) = (Geometry(a, 0), line.SketchPlane.GetPlane());
        // A line stays itself only while it stays in its plane.
        if (new[] { curve.GetEndPoint(0), curve.GetEndPoint(1), curve.Evaluate(0.5, true) }.Any(p => Math.Abs((p - plane.Origin).DotProduct(plane.Normal)) > 1e-6)) return false;
        line.SetGeometryCurve(curve, true);
        return true;
    }
}

class RoomSeparatorKind : LineKind
{
    public override string Name => "room_separator";
    public override string Group => "rooms";
    public override string Title => "room separator";
    public override string Synonyms => "room boundary, divide a room without a wall, open kitchen, close a room, separate the kitchen from the living room without a wall, zone boundary in a studio";
    protected override BuiltInCategory Category => BuiltInCategory.OST_RoomSeparationLines;
    protected override Field[] Where => [Field.Ref<Level>("level", "Level") with { Moves = true }];

    protected override void ReadWhere(Work work, ModelCurve line, JsonObject values)
    {
        var z = line.GeometryCurve.GetEndPoint(0).Z;
        values["level"] = (work.Doc.GetElement(line.LevelId) as Level ?? new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => Math.Abs(l.ProjectElevation - z) < 1e-6))?.UniqueId;
    }

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var view = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id)
            ?? throw new Refusal("not_found", $"Level '{level.Name}' has no floor plan, and a separator is placed on a plan: plan_view.create", a.Where("level"));
        var curves = new CurveArray();
        var curve = Geometry(a, level.ProjectElevation);
        curves.Append(curve);
        var plane = SketchPlane.Create(work.Doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, level.ProjectElevation)));
        var line = Draw(work.Doc, plane, curves, view);
        return work.Stage.Put(Exactly(line, curve));
    }

    protected virtual ModelCurve Draw(Document doc, SketchPlane plane, CurveArray curves, ViewPlan view) => doc.Create.NewRoomBoundaryLines(plane, curves, view).get_Item(0);

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("level")) return false;
        if (a.AnyNew("start_mm", "end_mm", "mid_mm")) ((ModelCurve)e).SetGeometryCurve(Geometry(a, ((ModelCurve)e).GeometryCurve.GetEndPoint(0).Z), true);
        return true;
    }
}

sealed class AreaBoundaryKind : LineKind
{
    public override string Name => "area_boundary";
    public override string Group => "rooms";
    public override string Title => "area boundary on an area plan";
    public override string Synonyms => "area outline, area boundary";
    protected override BuiltInCategory Category => BuiltInCategory.OST_AreaSchemeLines;
    protected override Field[] Where => [AreaPlans.Field with { Moves = true }];
    public override JsonObject Recall(Work work, Element e, JsonObject values) => AreaPlans.WithoutGone(work, values);

    protected override void ReadWhere(Work work, ModelCurve line, JsonObject values)
    {
        var z = line.GeometryCurve.GetEndPoint(0).Z;
        values["view"] = AreaPlans.All(work.Doc).FirstOrDefault(v => Math.Abs(v.GenLevel.ProjectElevation - z) < 1e-6 && new FilteredElementCollector(work.Doc, v.Id).OfCategory(Category).ToElementIds().Contains(line.Id))?.UniqueId;
    }

    public override Element Create(Work work, Args a)
    {
        var view = AreaPlans.Of(work, a);
        var height = view.GenLevel.ProjectElevation;
        var plane = SketchPlane.Create(work.Doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, height)));
        var curve = Geometry(a, height);
        return Exactly(work.Doc.Create.NewAreaBoundaryLine(plane, curve, view), curve);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("view") && !AreaPlans.Same(work, a, ReadBack(work, e)["view"])) return false;
        if (a.AnyNew("start_mm", "end_mm", "mid_mm")) ((ModelCurve)e).SetGeometryCurve(Geometry(a, ((ModelCurve)e).GeometryCurve.GetEndPoint(0).Z), true);
        return true;
    }
}
