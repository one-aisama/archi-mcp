using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>From the connector of a device down or up to the height of a run and across into it.</summary>
sealed class NetworkTie : Job
{
    public override string Name => "network.tie";
    public override string Title => "Connect a fixture, air terminal or equipment to a run: a segment from the connector, an elbow and a tap or tee into the run";
    public override string Synonyms => "connect toilet, connect air terminal, connect radiator, connect sink, connect sprinkler, connect fixture, "
        + "connect shower, connect to main, hook up, tap fixture into pipe, connect water, connect equipment";
    public override Field[] Fields =>
    [
        new("id", Kind.Text, "Id of the branch connection: the segments get ids <id>.1, <id>.2"),
        new("element", Kind.Text, "Fixture or equipment: id in the project, uid or Revit element id"),
        new("to", Kind.Text, "Run segment to connect to: id or name"),
        new("type", Kind.Text, "Branch connection type; without this: same as the run") { Optional = true },
        Field.Mm("diameter_mm", "Branch connection diameter; without this: same as the fixture connector", 1, 10000) with { Optional = true },
        Field.Mm("width_mm", "Width of a rectangular branch connection", 1, 10000) with { Optional = true },
        Field.Mm("height_mm", "Height of a rectangular branch connection", 1, 10000) with { Optional = true },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        Element Found(string field)
        {
            var name = a.Text(field);
            return work.Find(name, typeof(Element), at: a.Where(field)) ?? throw new Refusal("not_found", $"Element '{name}' does not exist", a.Where(field));
        }
        var device = Found("element");
        var run = Found("to") as MEPCurve ?? throw new Refusal("bad_args", "A connection goes to a segment of a pipe, duct, cable tray or conduit", a.Where("to"));
        var domain = Ports.Of(run).First().Domain;
        var mine = Ports.Of(device).Where(p => p.Domain == domain).ToList();
        if (mine.Count == 0) throw new Refusal("not_supported", $"'{work.Words(device)}' has no connector for this kind of system", a.Where("element"));
        var system = run.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM) ?? run.get_Parameter(BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM);
        var systemType = system is null ? null : work.Doc.GetElement(system.AsElementId()) as MEPSystemType;
        var fitting = systemType?.SystemClassification.ToString();
        // A drain goes to the drain point, cold water to the cold one.
        bool Suits(Connector c) => fitting is null || (c.Domain == Domain.DomainPiping ? c.PipeSystemType.ToString() : c.DuctSystemType.ToString()) is var s && (s == fitting || s is "Global" or "UndefinedSystemType" or "Fitting");
        var free = mine.Where(p => !p.IsConnected && Suits(p)).ToList();
        if (free.Count == 0 && mine.Any(p => p.IsConnected && Suits(p))) yield break;
        var port = free.FirstOrDefault() ?? throw new Refusal("not_supported", $"'{work.Words(device)}' has no free connector for system '{systemType?.Name}' (network.ports)", a.Where("element"));

        var level = run.ReferenceLevel;
        var axis = (Line)((LocationCurve)run.Location).Curve;
        var (from, out_) = (port.Origin, port.CoordinateSystem.BasisZ);
        var (p0, p1) = (axis.GetEndPoint(0), axis.GetEndPoint(1));
        var along = Plan.Down(p1 - p0);
        var t = Math.Clamp(Plan.Down(from - p0).DotProduct(along) / along.DotProduct(along), 0, 1);
        var to = p0 + (p1 - p0) * t;
        var way = new List<XYZ> { from };
        var level_ = Math.Abs(from.Z - to.Z).Mm() <= Sheet.LengthTolerance;
        var above = Plan.Down(from - to).GetLength().Mm() <= Sheet.LengthTolerance;
        if (Math.Abs(out_.Z) > 0.99)
        {
            // Up or down first, then across at the height of the run.
            if ((to.Z - from.Z) * out_.Z <= 0 && !above) throw new Refusal("not_supported", "The fixture connector faces away from the run: define such a branch connection by points (network.run)", a.Where("element"));
            if (!level_ && !above) way.Add(new(from.X, from.Y, to.Z));
        }
        else if (Math.Abs(out_.Z) < 0.01)
        {
            if (Plan.Down(to - from).DotProduct(out_) <= 0) throw new Refusal("not_supported", "The fixture connector faces away from the run: define such a branch connection by points (network.run)", a.Where("element"));
            // Across first, then down or up into the run.
            if (!level_) way.Add(new(to.X, to.Y, from.Z));
        }
        else throw new Refusal("not_supported", "The fixture connector is slanted: define such a branch connection by points (network.run)", a.Where("element"));
        way.Add(to);

        var round = port.Shape == ConnectorProfileType.Round;
        var id = a.Text("id");
        var category = run.Category.BuiltInCategory;
        var sort = category == BuiltInCategory.OST_PipeCurves ? "pipe" : category == BuiltInCategory.OST_DuctCurves ? "duct" : category == BuiltInCategory.OST_CableTray ? "cable_tray" : "conduit";
        for (var i = 0; i + 1 < way.Count; i++)
        {
            var (s, e) = (way[i], way[i + 1]);
            var segment = new JsonObject
            {
                ["id"] = $"{id}.{i + 1}", ["type"] = a.TextOr("type") ?? work.Doc.GetElement(run.GetTypeId()).UniqueId, ["level"] = level.UniqueId,
                ["start_mm"] = Plan.Point(s), ["end_mm"] = Plan.Point(e), ["z_mm"] = Placed.From(s.Z, level), ["end_z_mm"] = Placed.From(e.Z, level),
            };
            if (systemType is not null) segment["system"] = systemType.UniqueId;
            if (new[] { "diameter_mm", "width_mm", "height_mm" }.Any(a.Has))
                foreach (var size in new[] { "diameter_mm", "width_mm", "height_mm" }.Where(a.Has)) segment[size] = a.Number(size);
            else if (round) segment["diameter_mm"] = Wire.Tidy(port.Radius.Mm() * 2);
            else (segment["width_mm"], segment["height_mm"]) = (Wire.Tidy(port.Width.Mm()), Wire.Tidy(port.Height.Mm()));
            yield return new JobStep(sort + ".create", segment);
        }

        static JobStep Connect(params string[] ids) => new("network.connect", new() { ["elements"] = new JsonArray(ids.Select(i => (JsonNode)new JsonObject { ["element"] = i }).ToArray()) });
        if (way.Count == 3) yield return Connect($"{id}.1", $"{id}.2");
        yield return Connect($"{id}.1", device.UniqueId);
        // The end of the run itself takes an elbow, its middle a tee or a tap.
        yield return Connect($"{id}.{way.Count - 1}", run.UniqueId);
    }
}
