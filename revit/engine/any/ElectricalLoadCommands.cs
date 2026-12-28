using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>Load areas in every closed contour of a level that has none yet.</summary>
sealed class LoadAreasCreate : EditCommand
{
    public override string Name => "electrical_load_area.create";
    public override string Group => "electrical";
    public override string Title => "Create electrical load zones in all closed loops of load_boundary on a level (walls do not form loops)";
    public override string Synonyms => "load zones for the whole floor, preliminary loads by floor";
    public override Field[] Fields => [Field.Ref<Level>("level", "Level")];

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        var level = edit.Work.Get<Level>(a, "level");
        var phase = edit.Work.Stage.Phase.Id;
        List<ElementId> made = [];
        edit.Do(Title, () =>
        {
            try
            {
                if (ElectricalLoadAreaData.HasCircuitsWithoutElectricalLoadAreas(doc, level.Id, phase)) made = ElectricalLoadAreaData.CreateElectricalLoadAreas(doc, level.Id, phase).ToList();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit does not create load zones: {e.Message} An MEP disciplines project is needed", a.Where("level")); }
        });
        foreach (var id in made)
        {
            edit.Outcome.Own.Add(id);
            edit.Prove(id, "load zone", now => { if (now is null) throw Mismatch("Load zone", a.At, "present", "absent"); });
        }
        var areas = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPLoadAreas).WhereElementIsNotElementType().ToList();
        if (made.Count == 0 && areas.Count == 0)
            throw new Refusal("not_enclosed", $"Level '{level.Name}' has no closed loops of load boundaries: outline them with load_boundary.create (walls do not form loops)", a.Where("level"));
        edit.Row(new JsonObject { ["made"] = made.Count, ["areas"] = new JsonArray(made.Select(id => (JsonNode)edit.Work.NameOf(doc.GetElement(id))).ToArray()) });
    }
}

/// <summary>The preliminary loads as a whole: areas, their loads and the scheme that feeds them.</summary>
sealed class ElectricalLoadsCheck : CheckCommand
{
    public override string Name => "check.electrical_loads";
    public override string Group => "electrical";
    public override string Title => "Preliminary loads: zones, loads by area and the power distribution tree";
    public override string Synonyms => "how many kilowatts for the building, building design load, load by area, electrical load summary";
    public override Field[] Fields => [];

    protected override JsonObject Tell(Work work, Args args)
    {
        var doc = work.Doc;
        double Va(double v) => Math.Round(UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.VoltAmperes), 2);
        var zones = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Mechanical.Zone)).Cast<Autodesk.Revit.DB.Mechanical.Zone>()
            .Select(z => (Zone: z, Data: z.GetDomainData() as AreaBasedLoadData)).Where(z => z.Data is not null).ToList();
        var nodes = new FilteredElementCollector(doc).OfClass(typeof(ElectricalAnalyticalNode)).Cast<ElectricalAnalyticalNode>().ToList();
        var taken = zones.SelectMany(z => z.Data!.GetElectricalLoadAreas()).ToHashSet();
        var areas = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPLoadAreas).WhereElementIsNotElementType().ToList();
        string Name(ElementId id) => doc.GetElement(id)?.Name ?? "";
        return new()
        {
            ["areas"] = areas.Count,
            ["areas_in_no_load"] = new JsonArray(areas.Where(x => !taken.Contains(x.Id)).Take(100).Select(x => (JsonNode)work.NameOf(x)).ToArray()),
            ["loads"] = new JsonArray(zones.Select(z => (JsonNode)new JsonObject
            {
                ["name"] = z.Zone.Name, ["areas"] = z.Data!.GetElectricalLoadAreas().Count, ["load_type"] = Name(z.Data.AreaBasedLoadType),
                ["apparent_va"] = Va(z.Data.ApparentLoad), ["fed_from"] = z.Data.GetUpstreamNodeId() is var up && up != ElementId.InvalidElementId ? Name(up) : null,
            }).ToArray()),
            ["nodes"] = new JsonArray(nodes.Select(n => (JsonNode)new JsonObject
            {
                ["name"] = n.Name, ["type"] = n.NodeType.ToString(), ["total_va"] = Va(n.TotalLoad),
                ["fed_from"] = new JsonArray(n.GetUpstreamNodeIds().Select(id => (JsonNode)Name(id)).ToArray()),
                ["feeds"] = new JsonArray(n.GetDownstreamNodeIds().Select(id => (JsonNode)Name(id)).ToArray()),
            }).ToArray()),
        };
    }
}
