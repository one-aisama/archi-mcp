using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>Connectors of whatever takes part in pipes and ducts.</summary>
static class Ports
{
    public static IEnumerable<Connector> Of(Element e)
    {
        var manager = e switch { MEPCurve run => run.ConnectorManager, FamilyInstance { MEPModel: { } model } => model.ConnectorManager, _ => null };
        return manager?.Connectors.Cast<Connector>().Where(c => c.ConnectorType != ConnectorType.Logical) ?? [];
    }
    public static bool Flows(Connector c) => c.Domain is Domain.DomainPiping or Domain.DomainHvac;
    public static string Size(Connector c) => c.Shape == ConnectorProfileType.Round ? $"Ø{c.Radius.Mm() * 2:0.#}" : $"{c.Width.Mm():0.#}×{c.Height.Mm():0.#}";

    public static JsonObject Told(Work work, Connector c)
    {
        var told = new JsonObject
        {
            ["point_mm"] = new JsonArray(Wire.Tidy(c.Origin.X.Mm()), Wire.Tidy(c.Origin.Y.Mm()), Wire.Tidy(c.Origin.Z.Mm())),
            ["direction"] = new JsonArray(Math.Round(c.CoordinateSystem.BasisZ.X, 4), Math.Round(c.CoordinateSystem.BasisZ.Y, 4), Math.Round(c.CoordinateSystem.BasisZ.Z, 4)),
            ["for"] = c.Domain == Domain.DomainPiping ? "pipe" : c.Domain == Domain.DomainHvac ? "duct" : c.Domain == Domain.DomainElectrical ? "electric" : "tray",
            ["connected"] = c.IsConnected,
        };
        if (c.Domain != Domain.DomainElectrical) told["size"] = Size(c);
        if (c.Domain == Domain.DomainPiping) told["system"] = c.PipeSystemType.ToString();
        if (c.Domain == Domain.DomainHvac) told["system"] = c.DuctSystemType.ToString();
        return told;
    }
}

sealed class NetworkPorts : CheckCommand
{
    public override string Name => "network.ports";
    public override string Group => "MEP systems";
    public override string Title => "Element connectors: where, which way they face, what size, for which system and whether occupied. network.run is laid from them";
    public override string Synonyms => "fixture connectors, connectors, where to connect a pipe";
    public override Field[] Fields => [new("element", Kind.Text, "Id in the project, uid or Revit element id")];

    protected override JsonObject Tell(Work work, Args a)
    {
        var name = a.Text("element");
        var e = work.Find(name, typeof(Element), at: a.Where("element")) ?? work.ByNumber(name) ?? throw new Refusal("not_found", $"Element '{name}' does not exist", a.Where("element"));
        var ports = Ports.Of(e).Select(c => (JsonNode)Ports.Told(work, c)).ToArray();
        if (ports.Length == 0) throw new Refusal("not_supported", $"'{work.Words(e)}' has no connectors", a.Where("element"));
        return new() { ["ports"] = new JsonArray(ports) };
    }
}

/// <summary>What is wrong with the networks that the model itself can tell. Norms are for whoever asks.</summary>
sealed class NetworkCheck : CheckCommand
{
    public override string Name => "check.network";
    public override string Title => "Check MEP systems: open ends, unconnected fixtures and equipment, sewer pipes without slope, joints of different sizes, empty systems";
    public override string Synonyms => "system is not connected, anything left unconnected, "
        + "network not connected, pipes not connected, gap in network, check ventilation, check pipes, disconnected network, "
        + "show disconnects, fixtures without system, check connections, unconnected elements, "
        + "open connectors, uncapped ends";
    public override Field[] Fields => [new("limit", Kind.Number, "How many examples of each kind to name") { Optional = true, Otherwise = 20, Whole = true, Min = 1, Max = 500 }];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, limit, found) = (work.Doc, (int)a.Number("limit"), new JsonArray());
        void Found(string what, IEnumerable<JsonNode> which)
        {
            var all = which.ToList();
            if (all.Count > 0) found.Add((JsonNode)new JsonObject { ["what"] = what, ["count"] = all.Count, ["which"] = new JsonArray(all.Take(limit).ToArray()) });
        }
        JsonNode Called(Element e) => new JsonObject { ["id"] = work.NameOf(e), ["title"] = work.Words(e) };

        var parts = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(new LogicalOrFilter(new ElementClassFilter(typeof(MEPCurve)), new ElementClassFilter(typeof(FamilyInstance))))
            .Select(e => (Element: e, Ports: Ports.Of(e).Where(Ports.Flows).ToList())).Where(x => x.Ports.Count > 0).ToList();
        bool Fitting(Element e) => e is FamilyInstance { MEPModel: MechanicalFitting };
        Found("Open ends of segments and fittings", parts.Where(x => x.Element is MEPCurve || Fitting(x.Element)).SelectMany(x => x.Ports.Where(c => !c.IsConnected && c.ConnectorType == ConnectorType.End)
            .Select(c => { var row = Ports.Told(work, c); row["id"] = work.NameOf(x.Element); return (JsonNode)row; })));
        Found("Fixtures and equipment with unconnected connectors", parts.Where(x => x.Element is FamilyInstance && !Fitting(x.Element) && x.Ports.Any(c => !c.IsConnected)).Select(x => Called(x.Element)));
        Found("Joints of different sizes without a transition", parts.Where(x => x.Element is MEPCurve).SelectMany(x => x.Ports.Where(c => c.IsConnected).SelectMany(c => c.AllRefs.Cast<Connector>()
            .Where(o => (o.Owner is MEPCurve && o.Owner.Id.Value > x.Element.Id.Value || o.Owner is FamilyInstance && !Fitting(o.Owner)) && o.ConnectorType == ConnectorType.End && c.ConnectorType == ConnectorType.End && Ports.Size(o) != Ports.Size(c))
            .Select(o => (JsonNode)$"{work.Words(x.Element)} {Ports.Size(c)} and {work.Words(o.Owner)} {Ports.Size(o)}"))));

        // Where some of a drain system fall and others lie level, the level ones are most likely forgotten.
        var drains = new FilteredElementCollector(doc).OfClass(typeof(Pipe)).Cast<Pipe>()
            .Where(p => p.MEPSystem is PipingSystem s && doc.GetElement(s.GetTypeId()) is PipingSystemType { SystemClassification: MEPSystemClassification.Sanitary })
            .Select(p => (Pipe: p, Axis: ((LocationCurve)p.Location).Curve)).Where(x => Plan.Down(x.Axis.GetEndPoint(1) - x.Axis.GetEndPoint(0)).GetLength() > 1)
            .GroupBy(x => x.Pipe.MEPSystem.GetTypeId());
        Found("Sewer without slope where neighboring pipes have a slope", drains.Where(g => g.Any(x => Fall(x.Axis) > 1e-4)).SelectMany(g => g.Where(x => Fall(x.Axis) <= 1e-4)).Select(x => Called(x.Pipe)));
        Found("Empty systems", new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>().Where(s => s.Elements.IsEmpty && (s as PipingSystem)?.PipingNetwork.IsEmpty != false && (s as MechanicalSystem)?.DuctNetwork.IsEmpty != false).Select(Called));
        return new() { ["found"] = found };

        static double Fall(Curve c) => Math.Abs(c.GetEndPoint(0).Z - c.GetEndPoint(1).Z);
    }
}

/// <summary>A named system, its type and what belongs to it.</summary>
sealed class NetworkSystem : EditCommand
{
    public override string Name => "network.system";
    public override string Group => "MEP systems";
    public override string Title => "Pipe or duct system: create with a name and type, rename, add and remove fixtures and equipment";
    public override string Synonyms => "ventilation system, heating system, name a system, assign system, duct system, piping system, "
        + "cold water system, assign system to pipes, create piping system";
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "System name: it is found by it, and if there is none, it is created"),
        new("system_type", Kind.Text, "System type: id or name; needed for a new one") { Optional = true },
        new("rename", Kind.Text, "New name") { Optional = true },
        new("add", Kind.List, "Fixtures and equipment that belong to the system") { Optional = true, Item = [One] },
        new("remove", Kind.List, "What to remove from it") { Optional = true, Item = [One] },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.TextOr("rename") is { } renamed && Named(doc, renamed) is not null ? renamed : a.Text("name");
        var system = Named(doc, name);
        var type = a.Has("system_type") ? work.Find(a.Text("system_type"), typeof(MEPSystemType), at: a.Where("system_type")) as MEPSystemType
            ?? throw new Refusal("not_found", $"System type '{a.Text("system_type")}' does not exist", a.Where("system_type")) : null;
        if (system is null && type is null) throw new Refusal("bad_args", $"System '{name}' does not exist: to create it, name system_type", a.Where("system_type"));
        if (system is not null && type is not null && system.GetTypeId() != type.Id) throw new Refusal("exists_different", $"System '{name}' already exists and is of a different type", a.Where("system_type"));
        var air = (system as object ?? type) is MechanicalSystem or MechanicalSystemType;
        var domain = air ? Domain.DomainHvac : Domain.DomainPiping;

        List<Element> Members(string field) => a.List(field).Select(x => Any(edit, x)).ToList();
        bool In(Element e) => system is not null && Ports.Of(e).Any(c => c.Domain == domain && c.MEPSystem?.Id == system.Id);
        var (adding, removing) = (Members("add").Where(e => !In(e)).ToList(), Members("remove").Where(In).ToList());
        var rename = a.TextOr("rename") is { } to && system?.Name != to ? to : null;
        if (system is not null && rename is null && adding.Count == 0 && removing.Count == 0)
        {
            edit.Outcome.Already = true;
            return;
        }
        ConnectorSet Set(List<Element> elements)
        {
            var set = new ConnectorSet();
            foreach (var e in elements)
                set.Insert(Ports.Of(e).Where(c => c.Domain == domain).OrderBy(c => c.IsConnected).FirstOrDefault()
                    ?? throw new Refusal("not_supported", $"'{work.Words(e)}' has no {(air ? "duct" : "pipe")} connector", a.Where("add")));
            return set;
        }
        edit.Do("Archi: system", () =>
        {
            if (system is null)
            {
                system = air ? MechanicalSystem.Create(doc, type!.Id, name) : PipingSystem.Create(doc, type!.Id, name);
                edit.Outcome.Own.Add(system.Id);
            }
            try
            {
                if (adding.Count > 0) system.Add(Set(adding));
                if (removing.Count > 0) system.Remove(removing.Select(e => e.Id).ToList());
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("revit_refused", $"Revit did not change the system members: {x.Message.Split('\r')[0]}", a.At); }
            if (rename is not null) system.Name = rename;
        });
        var (id, wanted) = (system!.Id, rename ?? name);
        edit.Prove(id, "system", now =>
        {
            var there = (now as MEPSystem)?.Name;
            if (there != wanted) throw Mismatch("System name", a.Where("name"), wanted, there);
            foreach (var (elements, member) in new[] { (adding, true), (removing, false) })
                foreach (var e in elements)
                    if (Ports.Of(e).Any(c => c.Domain == domain && c.MEPSystem?.Id == id) != member) throw Mismatch($"'{work.Words(e)}' in the system", a.Where(member ? "add" : "remove"), member ? "is a member" : "is not a member", member ? "is not a member" : "is a member");
        });
        edit.Row(new JsonObject { ["uid"] = system.UniqueId, ["name"] = wanted, ["added"] = adding.Count, ["removed"] = removing.Count });
    }

    static MEPSystem? Named(Document doc, string name) => new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>().FirstOrDefault(s => Work.Same(s.Name, name));
}
