using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// The column of a schedule of bars in which Revit draws every bar as it is bent, with the lengths of its legs. Which numbers it puts there and
/// how they look is kept with the column and not with the schedule.
/// </summary>
sealed class BarSketchCommand : EditCommand
{
    const string Heading = "Sketch";
    const double Wide = 70;

    public override string Name => "schedule.bar_sketch";
    public override string Group => "reinforcement";
    public override string Title => "Bar sketches as a column in the rebar schedule: the true bend shape with segment lengths. If there is no column, it is added";
    public override string Synonyms => "bend sketch in a table, bar picture in a schedule, dimensions on the sketch, bending detail schedule, bending detail in schedule, bar sketch column";
    static readonly (string Name, string Title)[] Shown =
        [("lengths", "Segment lengths"), ("hook_lengths", "Hook lengths"), ("overall", "Overall sizes and legs of sloped segments"), ("bends", "Bend radii or diameters"), ("angles", "Angles")];

    public override Field[] Fields =>
    [
        Field.Ref<ViewSchedule>("schedule", "Rebar schedule", v => v is ViewSchedule { IsTemplate: false }),
        new("heading", Kind.Text, $"Column heading; for a new one without this: '{Heading}'") { Optional = true },
        Field.Mm("width_mm", $"Column width; for a new one without this: {Wide}", 5, 1000) with { Optional = true },
        Field.Mm("row_mm", "Height of rows with sketches on the sheet", 3, 1000) with { Optional = true },
        .. Shown.Select(s => new Field(s.Name, Kind.Bool, s.Title + (s.Name is "lengths" or "hook_lengths" ? "; on in a new column" : "; off in a new column")) { Optional = true }),
        Field.Ref<DimensionType>("numbers", "Linear dimension type in which the lengths are written. Not named: the current one; if it writes 'mm', a copy of it without units is taken",
            t => t is DimensionType { StyleType: DimensionStyleType.Linear }) with { Optional = true },
        OverHand,
    ];

    static BendingDetailCustomFieldProperties? Of(CustomFieldData? data) => data?.GetCustomFieldProperties() as BendingDetailCustomFieldProperties;

    static ScheduleField? Column(ScheduleDefinition d) =>
        d.GetFieldOrder().Select(d.GetField).FirstOrDefault(f => f.FieldType == ScheduleFieldType.CustomField && Of(f.GetCustomFieldData()) is not null);

    static ScheduleField? Add(ScheduleDefinition d)
    {
        // Revit tells what a field of this kind draws only when it is in the table.
        foreach (var one in d.GetSchedulableFields().Where(f => f.FieldType == ScheduleFieldType.CustomField))
        {
            var field = d.AddField(one);
            if (Of(field.GetCustomFieldData()) is not null) return field;
            d.RemoveField(field.FieldId);
        }
        return null;
    }

    static bool Get(BendingDetailCustomFieldProperties p, string name) => name switch
    {
        "lengths" => p.SegmentLengthDimensionsEnabled, "hook_lengths" => p.SegmentLengthDimensionsForHooksEnabled, "overall" => p.OrthogonalAndOverallDimesionsEnabled,
        "bends" => p.BendDiameterDimensionsEnabled, _ => p.AngularDimensionsEnabled,
    };

    static void Set(BendingDetailCustomFieldProperties p, string name, bool value)
    {
        switch (name)
        {
            case "lengths": p.SegmentLengthDimensionsEnabled = value; break;
            case "hook_lengths": p.SegmentLengthDimensionsForHooksEnabled = value; break;
            case "overall": p.OrthogonalAndOverallDimesionsEnabled = value; break;
            case "bends": p.BendDiameterDimensionsEnabled = value; break;
            default: p.AngularDimensionsEnabled = value; break;
        }
    }

    /// <summary>How the numbers of these dimensions are written on a sketch: a type without a format of its own takes that of lengths of bars.</summary>
    static FormatOptions Format(Document doc, DimensionType type) =>
        type.GetUnitsFormatOptions() is { UseDefault: false } own ? own : doc.GetUnits().GetFormatOptions(SpecTypeId.ReinforcementLength);

    static bool HasUnit(Document doc, DimensionType type)
    {
        using var format = Format(doc, type);
        return format.CanHaveSymbol() && !format.GetSymbolTypeId().Empty();
    }

    /// <summary>The same type of dimensions, but its numbers go without the unit: on drawings lengths are plain millimetres.</summary>
    static DimensionType Plain(Edit edit, DimensionType type)
    {
        var doc = edit.Doc;
        if (!HasUnit(doc, type)) return type;
        using var format = Format(doc, type);
        format.SetSymbolTypeId(new ForgeTypeId());
        // Sides of bars Revit rounds as the project says, but not in a type with a format of its own: that one has to do it itself.
        using var rounding = ReinforcementSettings.GetReinforcementSettings(doc).GetRebarRoundingManager();
        var to = type.StyleType == DimensionStyleType.Linear && type.GetUnitsFormatOptions().UseDefault && rounding.IsActiveOnElement
            ? Math.Round(UnitUtils.Convert(rounding.ApplicableSegmentLengthRounding, rounding.GetLengthUnitTypeId(), format.GetUnitTypeId()), 6) : 0;
        var rounded = to > format.Accuracy && format.IsValidAccuracy(to);
        if (rounded) format.Accuracy = to;
        var name = $"{type.Name}, no units{(rounded ? $", to {to:0.######}" : "")}";
        var there = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(t => t.StyleType == type.StyleType && t.Name == name);
        if (there is not null && !HasUnit(doc, there)) return there;
        if (there is not null) throw new Refusal("exists_different", $"The dimension type '{name}' exists, but it writes units. Name your own type in numbers", edit.Args.Where("numbers"));
        var made = (DimensionType)type.Duplicate(name);
        made.SetUnitsFormatOptions(format);
        edit.Work.Say($"So that numbers on the sketches go without units, the dimension type '{name}' was created");
        edit.Adopt(made);
        return made;
    }

    static JsonObject Told(Document doc, ViewSchedule schedule, ScheduleField field)
    {
        var p = Of(field.GetCustomFieldData())!;
        var o = new JsonObject { ["heading"] = field.ColumnHeading, ["width_mm"] = Math.Round(field.SheetColumnWidth.Mm(), 2),
            ["row_mm"] = schedule.RowHeightOverride == RowHeightOverrideOptions.None ? null : Math.Round(schedule.RowHeight.Mm(), 2) };
        foreach (var (name, _) in Shown) o[name] = Get(p, name);
        o["numbers"] = doc.GetElement(p.SegmentLengthDimensionTypeId)?.Name;
        return o;
    }

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var schedule = work.Get<ViewSchedule>(a, "schedule");
        var d = schedule.Definition;
        Guard(work, schedule, a, a.Where("schedule"));
        edit.Outcome.Own.Add(schedule.Id);
        var was = Column(d) is { } there ? Told(doc, schedule, there) : null;
        edit.Do("Archi: bar sketches", () =>
        {
            var field = Column(d) ?? Add(d)
                ?? throw new Refusal("wrong_category", $"'{schedule.Name}' is not a structural rebar schedule: it cannot have bend sketches", a.Where("schedule"));
            var heading = a.TextOr("heading") ?? (was is null ? Heading : field.ColumnHeading);
            if (field.ColumnHeading != heading) field.ColumnHeading = heading;
            if (a.Has("width_mm") || was is null) field.SheetColumnWidth = (a.Has("width_mm") ? a.Number("width_mm") : Wide).Ft();
            if (a.Has("row_mm"))
            {
                // Only the rows with sketches: the headings stay as high as their text.
                if (schedule.RowHeightOverride == RowHeightOverrideOptions.None) schedule.RowHeightOverride = RowHeightOverrideOptions.ImageRows;
                schedule.RowHeight = a.Number("row_mm").Ft();
            }

            var data = field.GetCustomFieldData();
            var p = Of(data)!;
            foreach (var (name, _) in Shown)
                if (a.Has(name) || was is null) Set(p, name, a.Flag(name, name is "lengths" or "hook_lengths"));
            var present = doc.GetElement(p.SegmentLengthDimensionTypeId) as DimensionType
                ?? throw new Refusal("revit_refused", "The sketch column has no dimension type. Name it in numbers", a.Where("numbers"));
            p.SegmentLengthDimensionTypeId = (a.Has("numbers") ? work.Get<DimensionType>(a, "numbers") : was is null ? Plain(edit, present) : present).Id;
            if (p.BendDiameterDimensionsEnabled && was is null)
            {
                if (doc.GetElement(p.RadialDimensionTypeId) is DimensionType radial) p.RadialDimensionTypeId = Plain(edit, radial).Id;
                if (doc.GetElement(p.DiameterDimensionTypeId) is DimensionType diameter) p.DiameterDimensionTypeId = Plain(edit, diameter).Id;
            }
            if (data.ValidateCustomFieldProperties(p) is { Length: > 0 } wrong) throw new Refusal("revit_refused", $"Revit did not accept such a sketch column: {wrong}", a.At);
            data.SetCustomFieldProperties(p);
            schedule.RefreshData();
        });
        var now = Told(doc, schedule, Column(d) ?? throw new Refusal("revit_refused", "Revit did not add the sketch column", a.At));
        foreach (var name in Fields.Select(f => f.Name).Where(n => n is not ("schedule" or "numbers" or "over_hand_changes") && a.Has(n)))
            if (now[name]?.ToJsonString() is var got && (name.EndsWith("_mm") ? Math.Abs((now[name]?.GetValue<double>() ?? 0) - a.Number(name)) > 0.1 : got != a.Json[name]!.ToJsonString()))
                throw Mismatch($"Sketch column, {name}", a.Where(name), a.Json[name], now[name]);
        edit.Prove(schedule.Id, $"sketch column in '{schedule.Name}'", e =>
        {
            var kept = e is ViewSchedule s && Column(s.Definition) is { } f ? Told(doc, s, f) : null;
            if (!JsonNode.DeepEquals(kept, now)) throw Mismatch("Sketch column", a.At, now, kept);
        });
        var row = new JsonObject { ["schedule"] = schedule.Name, ["added"] = was is null };
        foreach (var (name, value) in now) row[name] = value?.DeepClone();
        row["already"] = edit.Outcome.Already = was is not null && JsonNode.DeepEquals(was, now);
        edit.Row(row);
    }
}
