using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The drawing of all columns by levels. Programs can only copy one, so a clean one is made by Revit's own command. Revit draws it and keeps it up to date itself.</summary>
sealed class ColumnScheduleKind : ViewKind<View>
{
    static readonly (string Field, BuiltInParameter By)[] Levels = [("bottom_level", BuiltInParameter.VIEW_GRAPH_SCHED_BOTTOM_LEVEL), ("top_level", BuiltInParameter.VIEW_GRAPH_SCHED_TOP_LEVEL)];
    static readonly (string Field, BuiltInParameter By)[] Flags = [("off_grid", BuiltInParameter.VIEW_GRAPH_SCHED_OFF_GRID), ("group_similar", BuiltInParameter.VIEW_GRAPH_SCHED_GROUP_SIMILAR)];
    static readonly (string Field, BuiltInParameter By)[] Texts =
        [("title", BuiltInParameter.VIEW_GRAPH_SCHED_TITLE), ("first_location", BuiltInParameter.VIEW_GRAPH_SCHED_LOCATIONS_LOW), ("last_location", BuiltInParameter.VIEW_GRAPH_SCHED_LOCATIONS_HIGH)];

    public override string Name => "column_schedule";
    public override string Title => "graphical column schedule";
    public override string Synonyms => "column schedule, graphical column schedule, column table, column list, schedule of columns";
    protected override bool Fits(View view) => view.ViewType == ViewType.ColumnSchedule;
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields =>
    [
        NameField, ScaleField, DetailField, TemplateField,
        Field.Ref<Level>("bottom_level", "Bottom level; null — the very bottom") with { Optional = true, None = true },
        Field.Ref<Level>("top_level", "Top level; null — the very top") with { Optional = true, None = true },
        new("per_segment", Kind.Number, "How many column locations in one row of the drawing") { Optional = true, Whole = true, Min = 1, Max = 1000 },
        new("off_grid", Kind.Bool, "Show columns off grid intersections") { Optional = true }, new("group_similar", Kind.Bool, "Identical locations in one column of the schedule") { Optional = true },
        new("title", Kind.Text, "Title above the drawing") { Optional = true, None = true },
        new("first_location", Kind.Text, "Which column location to start from, for example A-1") { Optional = true, None = true },
        new("last_location", Kind.Text, "Which location to end with") { Optional = true, None = true },
        new("locations", Kind.Number, "How many column locations in total") { Computed = true, Optional = true },
    ];

    IEnumerable<View> Schedules(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(Is);

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, before, made) = (work.Doc, Schedules(work.Doc).Select(v => v.Id).ToHashSet(), (View?)null);
        Tools.In(null, doc, ui =>
        {
            Window.Command(doc, "ID_VIEW_NEW_GRAPH_SCHED_COLUMN", a.At);
            made = Schedules(doc).FirstOrDefault(v => !before.Contains(v.Id));
            // Revit is going to show the new one, but a little later. Only after that the view of the person can come back.
            if (made is not null) Tools.Until(() => ui.ActiveView.Id == made.Id, 1000);
        });
        return made;
    }

    protected override View Make(Work work, Args a) => work.Begun as View ?? throw new Refusal("revit_refused", "Revit did not create the graphical column schedule", a.At);

    protected override void ReadOwn(Work work, View view, JsonObject into)
    {
        foreach (var (field, by) in Levels) into[field] = work.Doc.GetElement(view.get_Parameter(by).AsElementId())?.UniqueId;
        foreach (var (field, by) in Flags) into[field] = view.get_Parameter(by).AsInteger() == 1;
        foreach (var (field, by) in Texts) into[field] = view.get_Parameter(by).AsString() is { Length: > 0 } text ? text : null;
        into["per_segment"] = (double)view.get_Parameter(BuiltInParameter.VIEW_GRAPH_SCHED_NUMBER_COLUMNS).AsInteger();
        into["locations"] = (double)view.get_Parameter(BuiltInParameter.VIEW_GRAPH_SCHED_TOTAL_COLUMNS).AsInteger();
    }

    protected override void Apply(Work work, View view, Args a)
    {
        foreach (var (field, by) in Levels) if (a.New(field)) view.Set(by, a.Has(field) ? work.Get<Level>(a, field).Id : ElementId.InvalidElementId, a.Where(field));
        foreach (var (field, by) in Flags) if (a.New(field)) view.Set(by, a.Flag(field) ? 1 : 0, a.Where(field));
        foreach (var (field, by) in Texts) if (a.New(field)) view.Set(by, a.TextOr(field) ?? "", a.Where(field));
        if (a.New("per_segment")) view.Set(BuiltInParameter.VIEW_GRAPH_SCHED_NUMBER_COLUMNS, (int)a.Number("per_segment"), a.Where("per_segment"));
    }

    public override BuiltInParameter[] Covers => [.. base.Covers, .. Levels.Concat(Flags).Concat(Texts).Select(p => p.By), BuiltInParameter.VIEW_GRAPH_SCHED_NUMBER_COLUMNS];
}
