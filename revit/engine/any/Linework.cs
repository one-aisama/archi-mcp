using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// One line of an element is drawn with another style on one view. Programs can neither do nor see it, so it is done
/// by Revit's own tool and proved by the pen with which the view draws the line afterwards.
/// </summary>
sealed class RestyleLine : EditCommand
{
    const string Tool = "ID_EDIT_LINEWORK";
    const long ByCategory = -1;

    public override string Name => "view.linework";
    public override string Title => "Linework editing: one line of an element in one view is drawn with another style, for example thicker or invisible";
    public override string Synonyms => "thinner line, thicker line, hide one line, invisible line, make line dashed, hide extra line, bold outline";
    public override string Group => "annotation";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "Plan, section, elevation or callout", v => v is ViewPlan { IsTemplate: false } or ViewSection { IsTemplate: false }), One,
        Field.Numbers("at_mm", 3, "Model point [x, y, z] on this line, away from its ends. The coordinate across the view changes nothing"),
        Field.Ref<GraphicsStyle>("style", "Line style, null: back to the category's", IsOfLines) with { None = true },
    ];

    static bool IsOfLines(Element e) => e is GraphicsStyle { GraphicsStyleType: GraphicsStyleType.Projection, GraphicsStyleCategory.Parent.BuiltInCategory: BuiltInCategory.OST_Lines };

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (view, e, style) = (work.Get<View>(a, "view"), Any(edit, a), a.Has("style") ? work.Get<GraphicsStyle>(a, "style") : null);
        var (line, wanted) = Look(edit, view, e, style);
        // Of a curve the view tells only points, and between them it goes its own way.
        var at = line[0].Points.Count == 2 ? line[0].Nearest(view, a.Point3("at_mm")) : a.Point3("at_mm");
        var was = Pens(line);
        List<Stroke> Now() => Strokes.Read(view, e.Id).Where(s => line.Any(l => l.Over(view, s, at))).ToList();
        var already = wanted is not null && line.Any(l => l.SamePen(wanted));
        if (!already)
            Tools.Alone(view, e, edit.Do, ui =>
            {
                void Draw(Func<long, bool> with) => Tools.Click(ui, Tool, a.At, [at], null, () =>
                {
                    if (!Ribbon.Choose("PP_Linework", "EDGE_LINEWORK", with)) throw new Refusal("not_supported", "Revit does not offer this among the linework styles", a.Where("style"));
                });
                // A line that is as its category says cannot be told from one that only looks so. So it gets another pen first, and must lose it then.
                if (style is null) Draw(Unlike(doc, line).Contains);
                var before = style is null ? Pens(Now()) : was;
                Draw(v => v == (style?.Id.Value ?? ByCategory));
                if (Pens(Now()) == before) throw new Refusal("revit_refused", "Revit did not change this line. Everything is undone, the model is as before", a.Where("at_mm"));
            });
        var now = Now();
        already |= Pens(now) == was;
        edit.Outcome.Own.Add(e.Id);
        edit.Prove(e.Id, $"line in view '{view.Name}' at point {a.Json["at_mm"]!.Text()}", _ =>
        {
            var there = Now();
            if (Pens(there) != Pens(now)) throw Mismatch("Line", a.At, Pens(now), Pens(there));
        });
        edit.Row(new JsonObject { ["element"] = work.NameOf(e), ["view"] = view.Name, ["was"] = Told(doc, line, now), ["now"] = Told(doc, now, line), ["already"] = already });
    }

    /// <summary>The lines of the element that go through the point, and the pen of the style on this view.</summary>
    static (List<Stroke> Line, Stroke? Wanted) Look(Edit edit, View view, Element e, GraphicsStyle? style)
    {
        const double Reach = 5;
        var (a, doc, at) = (edit.Args, edit.Doc, edit.Args.Point3("at_mm"));
        CurveElement? sample = null;
        if (style is not null) edit.Do("Archi: line sample", () =>
        {
            var from = Tools.Onto(view, at);
            sample = doc.Create.NewDetailCurve(view, Line.CreateBound(from, from + view.RightDirection * 0.1));
            sample.LineStyle = style;
        });
        var drawn = Strokes.Read(view, sample is null ? [e.Id] : [e.Id, sample.Id]);
        var wanted = sample is null ? null : drawn.FirstOrDefault(s => s.Of == sample.Id);
        if (sample is not null) edit.Do("Archi: remove line sample", () => doc.Delete(sample.Id));
        var all = drawn.Where(s => s.Of == e.Id).Select(s => (Line: s, Off: s.Off(view, at).Mm())).OrderBy(s => s.Off).ToList();
        if (all.Count == 0) throw new Refusal("not_found", $"View '{view.Name}' does not draw '{edit.Work.Words(e)}': it is not visible there", a.Where("element"));
        if (all[0].Off > Reach)
            throw new Refusal("not_found", $"At this point view '{view.Name}' draws no lines of this element. Its nearest lines are listed", a.Where("at_mm"),
                new JsonArray(all.Take(20).Select(s => Row(s.Line, s.Off)).ToArray()));
        var near = all.TakeWhile(s => s.Off < all[0].Off + 0.5).Select(s => s.Line).ToList();
        if (near.Any(s => !near[0].Over(view, s, at))) throw new Refusal("ambiguous", "Several lines meet at this point. Take a point on the same line away from its ends", a.Where("at_mm"));
        return (near, wanted);
    }

    static JsonNode Row(Stroke line, double off) => new JsonObject { ["start_mm"] = Facts.Mm(line.Points[0]), ["end_mm"] = Facts.Mm(line.Points[^1]), ["off_mm"] = Wire.Tidy(off) };

    /// <summary>The styles that the line surely does not have now: with a pattern that it is not drawn with.</summary>
    static HashSet<long> Unlike(Document doc, List<Stroke> line) => new FilteredElementCollector(doc).OfClass(typeof(GraphicsStyle)).Where(IsOfLines).Cast<GraphicsStyle>()
        .Where(s => s.GraphicsStyleCategory.GetLinePatternId(GraphicsStyleType.Projection) is { Value: > 0 } pattern && line.All(l => l.Pattern != pattern)).Select(s => s.Id.Value).ToHashSet();

    static string Pens(List<Stroke> lines) => string.Join("; ", lines.Select(s => $"{s.Width.Mm()} {s.Pattern} {s.Color}").Order());

    /// <summary>Of lines one above another only one has changed.</summary>
    static JsonObject Told(Document doc, List<Stroke> these, List<Stroke> those)
    {
        var s = these.FirstOrDefault(s => !those.Any(s.SamePen)) ?? these[0];
        return new() { ["width_mm"] = Wire.Tidy(s.Width.Mm()), ["pattern"] = doc.GetElement(s.Pattern)?.Name, ["color"] = $"#{s.Color.Red:X2}{s.Color.Green:X2}{s.Color.Blue:X2}" };
    }
}
