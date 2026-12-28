using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// A part of a plan with a view range of its own. Programs can only copy one. So it is drawn with Revit's own command,
/// and its range, which nothing else tells, is read and changed in Revit's own window.
/// </summary>
sealed class PlanRegionKind : ElementKind
{
    const string Range = "ID_EDIT_VIEW_RANGE";
    const int TopLevel = 2265, Top = 2268;
    static readonly (string Field, int Level, int Offset)[] Planes = [("cut_mm", 2005, 2098), ("bottom_mm", 2266, 2097), ("depth_mm", 2267, 2099)];
    static readonly ViewType[] Plans = [ViewType.FloorPlan, ViewType.EngineeringPlan, ViewType.AreaPlan];

    public override string Name => "plan_region";
    public override string Group => "views";
    public override string Title => "plan region with its own view range";
    public override string Synonyms => "different cut height on part of a plan";
    public override bool OnScreen(Document doc) => true;
    public override bool ToBeSeen => false;
    public override bool Is(Element e) => e is not ElementType && e.Category?.BuiltInCategory == BuiltInCategory.OST_PlanRegion;
    public override Field[] Fields =>
    [
        Field.Ref<ViewPlan>("view", "Plan", v => v is ViewPlan { IsTemplate: false } plan && Plans.Contains(plan.ViewType)),
        new("contour_mm", Kind.Contour, "Outline corners [[x, y], …], mm") { Moves = true },
        Field.Mm("cut_mm", "Cut plane from the plan level"), Field.Mm("bottom_mm", "Bottom of the visible part from the plan level"), Field.Mm("depth_mm", "View depth from the plan level"),
    ];

    static IEnumerable<Element> Regions(Document doc, View on) =>
        new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PlanRegion).WhereElementIsNotElementType().Where(e => e.OwnerViewId == on.Id);
    static ViewPlan PlanOf(Element e) => (ViewPlan)e.Document.GetElement(e.OwnerViewId);

    public override JsonObject Read(Work work, Element e)
    {
        var o = new JsonObject { ["view"] = PlanOf(e).UniqueId, ["contour_mm"] = Tools.Contour(e) };
        var range = Seen(e);
        for (int i = 0; i < Planes.Length; i++) o[Planes[i].Field] = range?[i]?.DeepClone() ?? "visible only in the file itself on screen";
        return o;
    }

    static bool CanSee(Document doc) => !doc.IsModifiable && !doc.IsReadOnly && doc.Equals(new UIDocument(doc).Application.ActiveUIDocument?.Document);

    /// <summary>The heights as the window of the range shows them, or null when it cannot be opened now.</summary>
    static JsonNode[]? Seen(Element e)
    {
        if (!CanSee(e.Document)) return null;
        var rows = new (string Level, string Offset)[Planes.Length];
        InRange(e, "", w => { for (int i = 0; i < rows.Length; i++) rows[i] = (w.Text(Planes[i].Level), w.Text(Planes[i].Offset)); });
        return rows.Select(r => Height(e, r.Level, r.Offset)).ToArray();
    }

    /// <summary>Any view may be on the screen for that.</summary>
    static void InRange(Element e, string at, Action<Window> steps) => Tools.In(null, e.Document, ui =>
    {
        Tools.Choose(ui, at, e.Id);
        // In the window of a plan itself this list is off.
        Window.Open(e.Document, Range, at, w => { if (w.Enabled(Planes[0].Level)) steps(w); else throw new InvalidOperationException("the view range of the plan itself opened, not of the plan region"); });
    });

    /// <summary>From the level of the plan, whichever level the window counts from. That one is named as it is or in brackets, like "level of the parent view (Level 1)".</summary>
    static JsonNode Height(Element e, string level, string offset)
    {
        var (doc, own) = (e.Document, PlanOf(e).GenLevel);
        var from = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderByDescending(l => l.Name.Length)
            .FirstOrDefault(l => level == l.Name || level.EndsWith($"({l.Name})", StringComparison.Ordinal));
        return from is not null && UnitFormatUtils.TryParse(doc.GetUnits(), SpecTypeId.Length, offset, out var feet)
            ? Wire.Tidy(from.ProjectElevation.Mm() + feet.Mm() - own.ProjectElevation.Mm()) : $"other: {level}";
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var (doc, view) = (work.Doc, work.Get<ViewPlan>(a, "view"));
        var lines = Plan.Loop(Flat.Outline(view, a));
        if (e is null)
        {
            // Revit gives a new region the range of its plan, so it is drawn on a plan of its own that has the asked range.
            var bench = transact.Do("Archi: working view", a.At, () => { var b = Tools.Bench(doc, view); PlanKind.SetRange(b, a); return b; });
            Tools.In(bench, doc, ui => Tools.Sketch(ui, "ID_NEW_PLAN_REGION", null, lines, a.At, transact));
            return transact.Do("Archi: plan region on a plan", a.At, () =>
            {
                var made = ElementTransformUtils.CopyElements(bench, Regions(doc, bench).Select(r => r.Id).ToList(), view, null, new CopyPasteOptions()).Select(doc.GetElement).FirstOrDefault(Is);
                doc.Delete(bench.Id);
                return made;
            });
        }
        if (a.New("view")) return null;
        if (a.New("contour_mm")) Tools.In(view, doc, ui => Tools.Sketch(ui, null, e, lines, a.At, transact));
        var changed = Planes.Where(p => a.New(p.Field)).ToList();
        if (changed.Count == 0) return null;
        double cut = a.Number("cut_mm"), bottom = a.Number("bottom_mm"), depth = a.Number("depth_mm");
        if (bottom > cut || depth > bottom)
            throw new Refusal("bad_args", $"It must be: depth not above bottom, bottom not above the cut plane. It comes out: depth {depth}, bottom {bottom}, cut {cut}", a.Where(changed[0].Field));
        InRange(e, a.At, w =>
        {
            foreach (var p in changed) Put(p.Level, p.Offset, a.Number(p.Field));
            // The top is not asked for, it only must not be below the cut plane.
            if (Height(e, w.Text(TopLevel), w.Text(Top)) is JsonValue top && top.TryGetValue(out double mm) && mm < cut) Put(TopLevel, Top, cut);
            w.Accept();
            void Put(int level, int offset, double mm)
            {
                w.Choose(level, t => t == view.GenLevel.Name);
                w.Text(offset, Typed(doc, mm));
            }
        });
        return null;
    }

    /// <summary>A length as it can be typed in this project.</summary>
    static string Typed(Document doc, double mm)
    {
        var units = doc.GetUnits();
        var fine = new FormatOptions(units.GetFormatOptions(SpecTypeId.Length));
        fine.Accuracy = new[] { 0.0001, 0.001, 0.01, 1 / 256.0, 1 / 3072.0 }.FirstOrDefault(fine.IsValidAccuracy) is var a and > 0 ? a : fine.Accuracy;
        var options = new FormatValueOptions();
        options.SetFormatOptions(fine);
        return UnitFormatUtils.Format(units, SpecTypeId.Length, mm.Ft(), true, options);
    }

    public override Element Create(Work work, Args a) => work.Begun ?? throw new Refusal("revit_refused", "Revit did not make the plan region", a.At);
    public override bool Change(Work work, Element e, Args a) => !a.New("view");

    /// <summary>The range is not told by a file that is not on the screen.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        if (CanSee(e.Document)) return values;
        var known = values.DeepClone().AsObject();
        foreach (var p in Planes) known.Remove(p.Field);
        return known;
    }
}
