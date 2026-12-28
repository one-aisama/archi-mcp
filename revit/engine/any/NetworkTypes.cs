using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>Which fittings a type of pipe or duct takes.</summary>
sealed class NetworkRouting : EditCommand
{
    static readonly (string Field, RoutingPreferenceRuleGroupType Group, string Title)[] Groups =
    [
        ("elbows", RoutingPreferenceRuleGroupType.Elbows, "Elbows"), ("junctions", RoutingPreferenceRuleGroupType.Junctions, "Tees and taps"), ("crosses", RoutingPreferenceRuleGroupType.Crosses, "Crosses"),
        ("transitions", RoutingPreferenceRuleGroupType.Transitions, "Transitions"), ("unions", RoutingPreferenceRuleGroupType.Unions, "Couplings"), ("caps", RoutingPreferenceRuleGroupType.Caps, "Caps"),
    ];

    public override string Name => "network.routing";
    public override string Group => "MEP systems";
    public override string Title => "Which fittings connect a pipe or duct type: show or set. A named group is replaced entirely, the first fitting is the primary one";
    public override string Synonyms => "elbow and tee settings, fitting selection rules, routing preferences";
    public override Field[] Fields =>
    [
        new("type", Kind.Text, "Pipe or duct type"),
        .. Groups.Select(g => new Field(g.Field, Kind.Texts, $"{g.Title}: family types 'family: type'") { Optional = true }),
        new("junction", Kind.Choice, "What to place at a branch: a tee (tee) or a tap (tap)") { Options = ["tee", "tap"], Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var type = work.Find(a.Text("type"), typeof(MEPCurveType), at: a.Where("type")) as MEPCurveType ?? throw new Refusal("not_found", $"Type '{a.Text("type")}' does not exist", a.Where("type"));
        var rules = type.RoutingPreferenceManager ?? throw new Refusal("not_supported", "For cable trays and conduits the fittings are set in the type properties (element.set)", a.Where("type"));
        List<ElementId> Now(RoutingPreferenceRuleGroupType group) => Enumerable.Range(0, rules.GetNumberOfRules(group)).Select(i => rules.GetRule(group, i).MEPPartId).ToList();
        var wanted = Groups.Where(g => a.Has(g.Field))
            .Select(g => (g.Group, g.Field, Parts: a.Texts(g.Field).Select((n, i) => (work.Find(n, typeof(FamilySymbol), at: $"{a.Where(g.Field)}[{i}]") ?? throw new Refusal("not_found", $"Family type '{n}' does not exist (family.load)", $"{a.Where(g.Field)}[{i}]")).Id).ToList()))
            .Where(g => !Now(g.Group).SequenceEqual(g.Parts)).ToList();
        var junction = a.TextOr("junction") is { } j ? (j == "tap" ? PreferredJunctionType.Tap : PreferredJunctionType.Tee) : rules.PreferredJunctionType;
        if (wanted.Count > 0 || junction != rules.PreferredJunctionType)
        {
            edit.Outcome.Own.Add(type.Id);
            edit.Do("Archi: type fittings", () =>
            {
                foreach (var (group, field, parts) in wanted)
                    try
                    {
                        while (rules.GetNumberOfRules(group) > 0) rules.RemoveRule(group, 0);
                        foreach (var part in parts) rules.AddRule(group, new RoutingPreferenceRule(part, ""));
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("bad_args", $"These fittings do not suit here: {x.Message.Split('\r')[0]}", a.Where(field)); }
                rules.PreferredJunctionType = junction;
            });
        }
        foreach (var g in Groups)
            edit.Row(new JsonObject { ["group"] = g.Field, ["parts"] = new JsonArray(Now(g.Group).Select(id => (JsonNode)(doc.GetElement(id) is FamilySymbol s ? Work.FullName(s) : "")).ToArray()) });
        edit.Row(new JsonObject { ["junction"] = rules.PreferredJunctionType == PreferredJunctionType.Tap ? "tap" : "tee" });
    }
}

/// <summary>The row of diameters of the pipe segment a type draws with.</summary>
sealed class NetworkSizes : EditCommand
{
    public override string Name => "network.sizes";
    public override string Group => "MEP systems";
    public override string Title => "Diameter range of the segment from which a pipe type takes its sizes: show, add, remove";
    public override string Synonyms => "pipe diameters, diameter list, add diameter, pipe sizes";
    public override Field[] Fields =>
    [
        new("type", Kind.Text, "Pipe type"),
        new("add", Kind.List, "Add sizes")
        {
            Optional = true, Item = [Field.Mm("diameter_mm", "Nominal diameter", 1, 5000), Field.Mm("inner_mm", "Inner", 0.5, 5000), Field.Mm("outer_mm", "Outer", 1, 5000)],
        },
        new("remove", Kind.List, "Remove sizes") { Optional = true, Item = [Field.Mm("diameter_mm", "Nominal diameter", 1, 5000)] },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var type = work.Find(a.Text("type"), typeof(PipeType), at: a.Where("type")) as PipeType ?? throw new Refusal("not_found", $"Pipe type '{a.Text("type")}' does not exist", a.Where("type"));
        var rules = type.RoutingPreferenceManager;
        var segment = (rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments) > 0 ? doc.GetElement(rules.GetRule(RoutingPreferenceRuleGroupType.Segments, 0).MEPPartId) as Segment : null)
            ?? throw new Refusal("not_supported", $"Type '{type.Name}' has no segment set", a.Where("type"));
        double? Has(double mm) => segment.GetSizes().Select(s => (double?)s.NominalDiameter).FirstOrDefault(d => Math.Abs(d!.Value.Mm() - mm) <= Sheet.LengthTolerance);
        var add = a.List("add").Where(x => Has(x.Number("diameter_mm")) is null).ToList();
        var remove = a.List("remove").Select(x => Has(x.Number("diameter_mm"))).OfType<double>().ToList();
        if (add.Count + remove.Count > 0)
        {
            edit.Outcome.Own.Add(segment.Id);
            edit.Do("Archi: diameter range", () =>
            {
                foreach (var x in add) segment.AddSize(new MEPSize(x.Number("diameter_mm").Ft(), x.Number("inner_mm").Ft(), x.Number("outer_mm").Ft(), true, true));
                foreach (var d in remove) segment.RemoveSize(d);
            });
        }
        edit.Row(new JsonObject { ["segment"] = segment.Name, ["diameters_mm"] = new JsonArray(segment.GetSizes().Select(s => (JsonNode)Wire.Tidy(s.NominalDiameter.Mm())).OrderBy(n => n.GetValue<double>()).ToArray()) });
    }
}

/// <summary>A type of pipe of its own: a segment of a material with its row of diameters, put into the settings of the type.</summary>
sealed class NetworkPipeType : EditCommand
{
    public override string Name => "network.pipe_type";
    public override string Group => "MEP systems";
    public override string Title => "A pipe type of its own material: a segment (material and size range) with diameters and wall. Elbows and other fittings as in type from. If it exists, the range is extended";
    public override string Synonyms => "polypropylene pipe, ppr pipe, copper pipe, pex pipe, multilayer pipe, pipe size list, "
        + "new pipe material, pipe type, pipe segment, add pipe sizes";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Pipe type name"),
        new("from", Kind.Text, "Which pipe type to copy: needed only for a new one") { Optional = true },
        Field.Ref<Material>("material", "Pipe material (material.create if there is none)"),
        new("schedule", Kind.Text, "Name of the size range (standard, series): together with the material it is the segment name"),
        new("sizes", Kind.List, "Diameters with wall") { Item = [Field.Mm("diameter_mm", "Nominal diameter", 1, 5000), Field.Mm("inner_mm", "Inner", 0.5, 5000), Field.Mm("outer_mm", "Outer", 1, 5000)] },
        Field.Mm("roughness_mm", "Wall roughness; without it, stays as it is", 0.0001, 100) with { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.Text("name");
        var material = work.Get<Material>(a, "material");
        var schedule = a.Text("schedule");
        var sizes = a.List("sizes");
        if (sizes.Length == 0) throw new Refusal("bad_args", "At least one diameter is needed", a.Where("sizes"));
        foreach (var s in sizes)
            if (!(s.Number("inner_mm") < s.Number("outer_mm"))) throw new Refusal("bad_args", "The inner diameter must be smaller than the outer one", s.Where("inner_mm"));
        if (sizes.Select(s => s.Number("diameter_mm")).Distinct().Count() != sizes.Length) throw new Refusal("bad_args", "A diameter is named twice", a.Where("sizes"));
        var types = new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().ToList();
        var type = types.FirstOrDefault(t => Work.Same(t.Name, name));
        var source = type is null ? types.FirstOrDefault(t => a.TextOr("from") is { } f && (t.UniqueId == f || Work.Same(t.Name, f))) : null;
        if (type is null && source is null)
            throw new Refusal(a.Has("from") ? "not_found" : "bad_args", a.Has("from") ? $"Pipe type '{a.Text("from")}' does not exist" : "A new type needs from: which type to copy", a.Where("from"));
        var row = new FilteredElementCollector(doc).OfClass(typeof(PipeScheduleType)).FirstOrDefault(s => Work.Same(s.Name, schedule));
        var segment = row is null ? null : new FilteredElementCollector(doc).OfClass(typeof(PipeSegment)).Cast<PipeSegment>().FirstOrDefault(s => s.MaterialId == material.Id && s.ScheduleTypeId == row.Id);

        MEPSize? There(Args s) => segment?.GetSizes().FirstOrDefault(x => Math.Abs(x.NominalDiameter.Mm() - s.Number("diameter_mm")) <= Sheet.LengthTolerance);
        foreach (var s in sizes)
            if (There(s) is { } was && (Math.Abs(was.InnerDiameter.Mm() - s.Number("inner_mm")) > Sheet.LengthTolerance || Math.Abs(was.OuterDiameter.Mm() - s.Number("outer_mm")) > Sheet.LengthTolerance))
                throw new Refusal("exists_different", $"Segment '{segment!.Name}' already has diameter {s.Number("diameter_mm"):0.#} with a different wall ({was.InnerDiameter.Mm():0.##} and {was.OuterDiameter.Mm():0.##}): remove it (network.sizes) or name another range", s.Where("inner_mm"));
        var missing = sizes.Where(s => There(s) is null).ToList();
        var rough = a.Has("roughness_mm") && (segment is null || Math.Abs(segment.Roughness.Mm() - a.Number("roughness_mm")) > 1e-4);
        bool Uses(PipeType t) => segment is not null && t.RoutingPreferenceManager is var r && r.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments) == 1
            && r.GetRule(RoutingPreferenceRuleGroupType.Segments, 0).MEPPartId == segment.Id;
        if (type is not null && missing.Count == 0 && !rough && Uses(type))
        {
            edit.Outcome.Already = true;
            return;
        }
        // Only another segment in place of the one in use takes something from whoever made the type.
        if (type is not null && !Uses(type)) Guard(work, type, a, a.Where("name"));

        static MEPSize Size(Args s) => new(s.Number("diameter_mm").Ft(), s.Number("inner_mm").Ft(), s.Number("outer_mm").Ft(), true, true);
        edit.Do("Archi: pipe type", () =>
        {
            if (segment is null)
            {
                var rowId = row?.Id ?? PipeScheduleType.Create(doc, schedule).Id;
                segment = PipeSegment.Create(doc, material.Id, rowId, sizes.Select(Size).ToList());
                edit.Outcome.Own.Add(segment.Id);
            }
            else
            {
                foreach (var s in missing) segment.AddSize(Size(s));
                edit.Outcome.Own.Add(segment.Id);
            }
            if (rough) segment.Roughness = a.Number("roughness_mm").Ft();
            if (type is null)
            {
                type = (PipeType)source!.Duplicate(name);
                edit.Outcome.Own.Add(type.Id);
            }
            edit.Outcome.Own.Add(type.Id);
            var rules = type.RoutingPreferenceManager;
            if (!Uses(type))
            {
                while (rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments) > 0) rules.RemoveRule(RoutingPreferenceRuleGroupType.Segments, 0);
                rules.AddRule(RoutingPreferenceRuleGroupType.Segments, new RoutingPreferenceRule(segment.Id, ""));
            }
        });
        var (id, part) = (type!.Id, segment!.Id);
        edit.Prove(id, "pipe type", now =>
        {
            if (now is PipeType t && t.RoutingPreferenceManager.GetRule(RoutingPreferenceRuleGroupType.Segments, 0).MEPPartId == part
                && doc.GetElement(part) is PipeSegment s && sizes.All(x => s.GetSizes().Any(g => Math.Abs(g.NominalDiameter.Mm() - x.Number("diameter_mm")) <= Sheet.LengthTolerance))) return;
            throw Mismatch("Pipe type", a.Where("name"), "with its own segment and diameters", "not so");
        });
        edit.Row(new JsonObject { ["uid"] = type.UniqueId, ["name"] = type.Name, ["segment"] = segment.Name });
    }
}
