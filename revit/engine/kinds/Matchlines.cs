using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Where a plan that does not fit on one sheet is parted. Programs cannot make this line, so its sketch is drawn with Revit's own command.</summary>
sealed class MatchlineKind : ElementKind
{
    static readonly (string Level, string Offset, BuiltInParameter By, BuiltInParameter Shift, string Title)[] Limits =
    [
        ("bottom_level", "bottom_offset_mm", BuiltInParameter.MATCHLINE_BOTTOM_PLANE, BuiltInParameter.MATCHLINE_BOTTOM_OFFSET, "bottom"),
        ("top_level", "top_offset_mm", BuiltInParameter.MATCHLINE_TOP_PLANE, BuiltInParameter.MATCHLINE_TOP_OFFSET, "top"),
    ];

    public override string Name => "matchline";
    public override string Group => "annotation";
    public override string Title => "matchline: where a plan is split between sheets. Visible on all plans between its limits";
    public override string Synonyms => "sheet joint, joint of plan parts, where the plan is cut into sheets, match line, sheet boundary, continued on another sheet";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_Matchline;
    public override Field[] Fields =>
    [
        new("line_mm", Kind.Contour, "Points of the line [x, y] in order, mm") { Open = true, Moves = true },
        .. Limits.SelectMany(l => new[]
        {
            Field.Ref<Level>(l.Level, $"{l.Title} limit: level; null: no limit") with { Optional = true, None = true },
            Field.Mm(l.Offset, $"Offset of the {l.Title} limit from its level") with { Optional = true, None = true, Of = l.Level },
        }),
    ];

    static IEnumerable<Element> Lines(Document doc) => new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Matchline).WhereElementIsNotElementType();

    public override JsonObject Read(Work work, Element e)
    {
        var o = new JsonObject { ["line_mm"] = Tools.Path(e) };
        foreach (var l in Limits)
        {
            var level = work.Doc.GetElement(e.get_Parameter(l.By).AsElementId());
            o[l.Level] = level?.UniqueId;
            o[l.Offset] = level is null ? null : e.get_Parameter(l.Shift).AsDouble().Mm();
        }
        return o;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (!a.New("line_mm")) return null;
        var (doc, before, p) = (work.Doc, Lines(work.Doc).Select(l => l.Id).ToHashSet(), a.Corners("line_mm"));
        for (int i = 1; i < p.Length; i++)
            if (Plan.Near(p[i - 1], p[i])) throw new Refusal("bad_args", $"Line points {i} and {i + 1} coincide", a.Where("line_mm"));
        var bench = transact.Do("Archi: working view", a.At, () => Tools.Bench(doc));
        var up = XYZ.BasisZ * bench.GenLevel.ProjectElevation;
        var line = p.Zip(p.Skip(1), (from, to) => (Curve)Line.CreateBound(from + up, to + up)).ToList();
        Tools.In(bench, doc, ui => Tools.Sketch(ui, e is null ? "ID_NEW_MATCHLINE" : null, e, line, a.At, transact));
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(bench.Id));
        return Lines(doc).FirstOrDefault(l => !before.Contains(l.Id));
    }

    public override Element Create(Work work, Args a)
    {
        var e = work.Begun ?? throw new Refusal("revit_refused", "Revit did not draw the matchline", a.At);
        Change(work, e, a);
        return e;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        foreach (var l in Limits)
        {
            if (a.New(l.Level)) e.Set(l.By, a.Has(l.Level) ? work.Get<Level>(a, l.Level).Id : ElementId.InvalidElementId, a.Where(l.Level));
            if (!a.New(l.Offset) || !a.Has(l.Offset)) continue;
            if (!a.Has(l.Level)) throw new Refusal("bad_args", $"The offset is counted from a level: name {l.Level}", a.Where(l.Offset));
            work.Doc.Regenerate();
            e.Set(l.Shift, a.Number(l.Offset).Ft(), a.Where(l.Offset));
        }
        return true;
    }

    public override BuiltInParameter[] Covers => [.. Limits.SelectMany(l => new[] { l.By, l.Shift })];
}
