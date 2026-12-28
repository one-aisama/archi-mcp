using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class LevelKind : ElementKind
{
    public override string Name => "level";
    public override string Group => "grids and levels";
    public override string Title => "level";
    public override string Synonyms => "add a floor to the building, second floor elevation, raise the second floor, "
        + "storey, story, floor level, new floor, floor height, "
        + "ground level, basement level, finished floor elevation, mezzanine, attic, floor to floor height";
    public override Type UniqueByName => typeof(Level);
    public override bool Is(Element e) => e is Level;
    public override Field[] Fields => [new("name", Kind.Text, "Level name"), Field.Mm("elevation_mm", "Elevation from the project zero") with { Moves = true }];

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["elevation_mm"] = ((Level)e).ProjectElevation.Mm() };

    public override Element Create(Work work, Args a)
    {
        var level = Level.Create(work.Doc, a.Number("elevation_mm").Ft());
        Change(work, level, a);
        return level;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var level = (Level)e;
        if (a.New("elevation_mm")) level.Elevation += a.Number("elevation_mm").Ft() - level.ProjectElevation;
        Rename(level, a);
        return true;
    }
}

sealed class GridKind : ElementKind
{
    public override string Name => "grid";
    public override string Group => "grids and levels";
    public override string Title => "straight grid line";
    public override string Synonyms => "structural grid, grid spacing, "
        + "grid line, gridlines, axes, building grid, grid spacing, "
        + "column grid, structural grid, lettered grid, numbered grid";
    public override Type UniqueByName => typeof(Grid);
    public override BuiltInParameter[] Covers => [BuiltInParameter.DATUM_TEXT];
    public override BuiltInParameter[] Carries => [BuiltInParameter.ELEM_TYPE_PARAM];
    public override bool Is(Element e) => e is Grid { Curve: Line };
    public override Field[] Fields => [new("name", Kind.Text, "Grid line name"), new("start_mm", Kind.Point, "Start [x, y], mm") { Moves = true }, new("end_mm", Kind.Point, "End [x, y], mm") { Moves = true }];

    public override JsonObject Read(Work work, Element e)
    {
        var line = ((Grid)e).Curve;
        return new() { ["name"] = e.Name, ["start_mm"] = Plan.Point(line.GetEndPoint(0)), ["end_mm"] = Plan.Point(line.GetEndPoint(1)) };
    }

    public override Element Create(Work work, Args a)
    {
        var grid = Grid.Create(work.Doc, Ends(a));
        Rename(grid, a);
        return grid;
    }

    /// <summary>
    /// Revit does not take another line for a grid, but lets it be moved, turned and made longer. So the grid stays
    /// itself, with its type, bubbles and dimensions.
    /// </summary>
    public override bool Change(Work work, Element e, Args a)
    {
        var grid = (Grid)e;
        if (a.AnyNew("start_mm", "end_mm"))
        {
            var (now, asked) = (grid.Curve, Ends(a));
            var view = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && grid.CanBeVisibleInView(v));
            if (view is null) return false;
            XYZ from = now.GetEndPoint(0), along = Flat(now.GetEndPoint(1) - from), to = Flat(asked.Direction), step = Flat(asked.GetEndPoint(0) - from);
            if (!step.IsZeroLength()) ElementTransformUtils.MoveElement(work.Doc, grid.Id, step);
            var turn = along.AngleOnPlaneTo(to, XYZ.BasisZ);
            if (Math.Abs(Math.IEEERemainder(turn, 2 * Math.PI)) > 1e-9) ElementTransformUtils.RotateElement(work.Doc, grid.Id, Line.CreateUnbound(asked.GetEndPoint(0), XYZ.BasisZ), turn);
            work.Doc.Regenerate();
            if (Math.Abs(grid.Curve.Length - asked.Length) > 1e-6)
            {
                // A view may list the ends the other way round, and takes a line only in its own order.
                var drawn = grid.GetCurvesInView(DatumExtentType.Model, view)[0];
                var (height, first) = (drawn.GetEndPoint(0).Z, (drawn.GetEndPoint(1) - drawn.GetEndPoint(0)).DotProduct(to) < 0 ? 1 : 0);
                grid.SetCurveInView(DatumExtentType.Model, view, Line.CreateBound(At(asked, first, height), At(asked, 1 - first, height)));
            }
        }
        Rename(grid, a);
        return true;
    }

    static Line Ends(Args a)
    {
        XYZ start = Plan.At(a.Point("start_mm")), end = Plan.At(a.Point("end_mm"));
        return start.DistanceTo(end).Mm() >= 1 ? Line.CreateBound(start, end) : throw new Refusal("bad_args", "The start and end of the grid line coincide", a.Where("end_mm"));
    }

    static XYZ Flat(XYZ v) => new(v.X, v.Y, 0);
    static XYZ At(Line line, int end, double z) => new(line.GetEndPoint(end).X, line.GetEndPoint(end).Y, z);
}
