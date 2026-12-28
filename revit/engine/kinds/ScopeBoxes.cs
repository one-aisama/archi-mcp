using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A scope box: the part of the model that views, levels and grids keep to. Programs can move, turn and name one, but
/// neither make it nor change its length and width. So it is drawn with Revit's own tool.
/// </summary>
sealed class ScopeBoxKind : ElementKind
{
    public override string Name => "scope_box";
    public override string Group => "views";
    public override string Title => "scope box";
    public override string Synonyms => "same crop for views, crop plans to the building, view boundary for all floors, matching plan boundaries, scope box";
    public override Type UniqueByName => typeof(Element);
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_VolumeOfInterest;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Scope box name"),
        new("contour_mm", Kind.Contour, "Four corners of the rectangle on plan [[x, y], …], mm; it may be rotated") { Moves = true },
        Field.Mm("bottom_mm", "Bottom from the project zero") with { Moves = true }, Field.Mm("top_mm", "Top from the project zero"),
    ];

    static IEnumerable<Element> Boxes(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_VolumeOfInterest).WhereElementIsNotElementType();

    public override JsonObject Read(Work work, Element e)
    {
        var (corners, bottom, top) = Shape(e);
        return new() { ["name"] = e.Name, ["contour_mm"] = Plan.Contour(corners), ["bottom_mm"] = bottom.Mm(), ["top_mm"] = top.Mm() };
    }

    /// <summary>From the twelve lines the box is drawn with: its corners seen from above go round counter-clockwise.</summary>
    static (List<XYZ> Corners, double Bottom, double Top) Shape(Element e)
    {
        var ends = e.get_Geometry(new Options()).OfType<Line>().SelectMany(l => new[] { l.GetEndPoint(0), l.GetEndPoint(1) }).ToList();
        double bottom = ends.Min(p => p.Z), top = ends.Max(p => p.Z);
        var centre = new XYZ(ends.Average(p => p.X), ends.Average(p => p.Y), bottom);
        var corners = ends.Where(p => p.Z - bottom < 1e-6).GroupBy(p => (Math.Round(p.X, 5), Math.Round(p.Y, 5))).Select(g => g.First())
            .OrderBy(p => Math.Atan2(p.Y - centre.Y, p.X - centre.X)).ToList();
        return corners.Count == 4 ? (corners, bottom, top) : throw new Refusal("not_supported", $"Scope box '{e.Name}' does not have four corners");
    }

    /// <summary>The asked rectangle, counter-clockwise too.</summary>
    static XYZ[] Asked(Args a)
    {
        var p = Plan.Outline(a);
        bool square = p.Length == 4 && (p[0] + p[2]).DistanceTo(p[1] + p[3]).Mm() <= Sheet.LengthTolerance && Math.Abs(p[0].DistanceTo(p[2]) - p[1].DistanceTo(p[3])).Mm() <= Sheet.LengthTolerance;
        if (!square) throw new Refusal("bad_args", "A scope box is only a rectangle: four corners, all right angles", a.Where("contour_mm"));
        if (a.Number("top_mm") - a.Number("bottom_mm") < 1) throw new Refusal("bad_args", "The top must be above the bottom", a.Where("top_mm"));
        return (p[1] - p[0]).CrossProduct(p[2] - p[1]).Z > 0 ? p : [p[0], p[3], p[2], p[1]];
    }

    /// <summary>By how much a box of these corners has to be turned to lie on the asked ones, or null when it is of another size.</summary>
    static double? Turn(IReadOnlyList<XYZ> now, XYZ[] asked)
    {
        for (int i = 0; i < 2; i++)
        {
            XYZ along = asked[1 + i] - asked[i], across = asked[2 + i] - asked[1 + i];
            if (Off(along.GetLength(), now[1].DistanceTo(now[0])) || Off(across.GetLength(), now[2].DistanceTo(now[1]))) continue;
            // Half a turn changes nothing in a rectangle.
            return Math.IEEERemainder(Angle(along) - Angle(now[1] - now[0]), Math.PI);
        }
        return null;
        static bool Off(double a, double b) => Math.Abs(a - b).Mm() > Sheet.LengthTolerance;
        static double Angle(XYZ v) => Math.Atan2(v.Y, v.X);
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var asked = Asked(a);
        if (e is not null) return null;
        var (doc, before) = (work.Doc, Boxes(work.Doc).Select(b => b.Id).ToHashSet());
        // Drawn straight and beside everything else; then it is turned and moved, which Revit does exactly.
        var bench = transact.Do("Archi: working view", a.At, () => Tools.Bench(doc));
        XYZ from = new(asked[0].X, asked[0].Y, bench.GenLevel.ProjectElevation), to = from + new XYZ(asked[0].DistanceTo(asked[1]), asked[1].DistanceTo(asked[2]), 0);
        Tools.In(bench, doc, ui => Tools.Click(ui, "ID_VOLUME_OF_INTEREST", a.At, from, to));
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(bench.Id));
        return Boxes(doc).FirstOrDefault(b => !before.Contains(b.Id));
    }

    public override Element Create(Work work, Args a)
    {
        var e = work.Begun ?? throw new Refusal("revit_refused", "Revit did not draw the scope box", a.At);
        return Change(work, e, a) ? e : throw new Refusal("revit_refused", "Revit drew the scope box with the wrong size", a.At);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (asked, doc) = (Asked(a), work.Doc);
        var (now, bottom, top) = Shape(e);
        if (Turn(now, asked) is not { } turn) return false;
        if (a.New("name")) Rename(e, a);
        double low = a.Number("bottom_mm").Ft(), height = a.Number("top_mm").Ft() - low;
        if (a.AnyNew("bottom_mm", "top_mm")) e.Set(BuiltInParameter.VOLUME_OF_INTEREST_HEIGHT, height, a.Where("top_mm"));
        if (!a.AnyNew("contour_mm", "bottom_mm")) return true;
        static XYZ Centre(IReadOnlyList<XYZ> p) => (p[0] + p[2]) / 2;
        if (Math.Abs(turn) > 1e-9) ElementTransformUtils.RotateElement(doc, e.Id, Line.CreateUnbound(Centre(now), XYZ.BasisZ), turn);
        doc.Regenerate();
        (now, bottom, _) = Shape(e);
        XYZ from = Centre(now), to = Centre(asked);
        ElementTransformUtils.MoveElement(doc, e.Id, new XYZ(to.X - from.X, to.Y - from.Y, low - bottom));
        return true;
    }

    public static readonly BuiltInParameter[] Uses = [BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP, BuiltInParameter.DATUM_VOLUME_OF_INTEREST];

    /// <summary>The box that such a parameter is to point to. While it points to none, nothing in it tells what may stand there.</summary>
    public static Element Named(Work work, string reference, string at) => work.Find(reference, typeof(Element), Of("scope_box").Is, at)
        ?? throw new Refusal("not_found", $"There is no scope box '{reference}' in the model{Work.Like(Boxes(work.Doc).Select(b => b.Name), reference)}", at);

    /// <summary>Views, levels and grids that keep to the old box keep to the new one.</summary>
    public override Action<Element>? Keeps(Element old)
    {
        var doc = old.Document;
        var users = new FilteredElementCollector(doc).WherePasses(new ElementMulticlassFilter([typeof(View), typeof(Level), typeof(Grid), typeof(MultiSegmentGrid), typeof(ReferencePlane)]))
            .SelectMany(u => Uses.Select(which => (u.Id, Which: which, Of: u.get_Parameter(which)?.AsElementId()))).Where(u => u.Of == old.Id).ToList();
        // Templates of views do not hold it: each view has a box of its own.
        return users.Count == 0 ? null : made => { foreach (var u in users) if (doc.GetElement(u.Id).get_Parameter(u.Which) is { IsReadOnly: false } p) p.Set(made.Id); };
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.VOLUME_OF_INTEREST_NAME, BuiltInParameter.VOLUME_OF_INTEREST_HEIGHT];
}
