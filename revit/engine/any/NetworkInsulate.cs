using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>Insulation of one type and thickness over lengths, whole runs or a whole system, with the fittings between them.</summary>
sealed class NetworkInsulate : Job
{
    static readonly BuiltInCategory[] Lengths = [BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves];
    static readonly BuiltInCategory[] Fittings = [BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_DuctFitting];

    public override string Name => "network.insulate";
    public override string Group => "MEP systems";
    public override string Title => "Insulate pipes and ducts with one command: segments, whole network.run runs or a whole system, together with elbows and tees. A repeat changes type and thickness";
    public override string Synonyms => "insulate pipes, insulate a pipeline, system insulation, riser insulation, duct insulation, insulation thickness, pipe insulation";
    public override Field[] Fields =>
    [
        new("elements", Kind.Texts, "Segments and fittings: ids in the project, uid or Revit element ids") { Optional = true },
        new("runs", Kind.Texts, "Runs laid by network.run: their ids; all segments and branches are taken") { Optional = true },
        new("system", Kind.Text, "Everything in a system: system name or system type name") { Optional = true },
        new("fittings", Kind.Bool, "Together with the fittings at the segment ends (usually yes)") { Optional = true },
        new("type", Kind.Text, "Insulation type: id or name. insulation_type.create makes a new one"),
        Field.Mm("thickness_mm", "Thickness", 0.5, 1000),
        OverHand,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        if (!a.Has("elements") && !a.Has("runs") && !a.Has("system")) throw new Refusal("bad_args", "Name what to insulate: elements, runs or system", a.At);
        var hosts = Hosts(work, a).DistinctBy(e => e.Id).ToList();
        if (a.Flag("fittings", true))
            hosts = hosts.Concat(hosts.Where(e => Is(e, Lengths)).SelectMany(Ports.Of).Where(c => c.IsConnected).SelectMany(c => c.AllRefs.Cast<Connector>()).Select(c => c.Owner).Where(o => Is(o, Fittings))).DistinctBy(e => e.Id).ToList();

        var types = new Dictionary<bool, ElementType>();
        foreach (var (host, n) in hosts.Select((h, n) => (h, n)))
        {
            var pipe = Is(host, [BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_PipeFitting]);
            if (!types.TryGetValue(pipe, out var type)) types[pipe] = type = Type(work, a, pipe);
            var there = InsulationLiningBase.GetInsulationIds(work.Doc, host.Id).Select(work.Doc.GetElement).FirstOrDefault();
            var values = new JsonObject
            {
                ["id"] = there is null ? $"{work.NameOf(host)}/insulation" : work.NameOf(there), ["element"] = host.UniqueId, ["type"] = type.UniqueId, ["thickness_mm"] = a.Number("thickness_mm"),
            };
            if (there is not null && a.Flag("over_hand_changes")) values["over_hand_changes"] = true;
            yield return new($"{(pipe ? "pipe" : "duct")}_insulation.{(there is null ? "create" : "change")}", values) { Loose = n + 1 < hosts.Count };
        }
    }

    static bool Is(Element e, BuiltInCategory[] sorts) => e.Category is { } c && sorts.Contains(c.BuiltInCategory);

    static IEnumerable<Element> Hosts(Work work, Args a)
    {
        foreach (var (name, i) in a.Texts("elements").Select((n, i) => (n, i)))
        {
            var at = $"{a.Where("elements")}[{i}]";
            var found = work.Find(name, typeof(Element), at: at) ?? (long.TryParse(name, out var number) ? work.Doc.GetElement(new ElementId(number)) : null) ?? throw new Refusal("not_found", $"Element '{name}' does not exist", at);
            // A run that has been cut is all of its pieces.
            foreach (var piece in found is Pipe or Duct ? RunKind.Pieces((MEPCurve)found) : new List<Element> { found }.AsEnumerable())
                yield return Is(piece, Lengths) || Is(piece, Fittings) ? piece : throw new Refusal("bad_args", $"'{work.Words(piece)}' is not a pipe, duct or a fitting of theirs", at);
        }
        var all = new FilteredElementCollector(work.Doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(Lengths.Concat(Fittings).ToList())).ToList();
        foreach (var (name, i) in a.Texts("runs").Select((n, i) => (n, i)))
        {
            var mine = all.Where(e => Is(e, Lengths) && work.IdOf(e)?.StartsWith(name + ".") == true).ToList();
            if (mine.Count == 0) throw new Refusal("not_found", $"Run '{name}' has no segments", $"{a.Where("runs")}[{i}]");
            foreach (var e in mine) yield return e;
        }
        if (a.TextOr("system") is not { } system) yield break;
        var whole = all.Where(e => Work.Same(e.get_Parameter(BuiltInParameter.RBS_SYSTEM_NAME_PARAM)?.AsString() ?? "", system)
            || new[] { BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM, BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM }.Any(p => work.Doc.GetElement(e.get_Parameter(p)?.AsElementId() ?? ElementId.InvalidElementId) is MEPSystemType t
                && (Work.Same(t.Name, system) || t.UniqueId == system || work.IdOf(t) == system))).ToList();
        if (whole.Count == 0) throw new Refusal("not_found", $"System '{system}' has no segments", a.Where("system"));
        foreach (var e in whole) yield return e;
    }

    static ElementType Type(Work work, Args a, bool pipe)
    {
        var sort = pipe ? typeof(PipeInsulationType) : typeof(DuctInsulationType);
        if (work.Find(a.Text("type"), sort, at: a.Where("type")) is ElementType found) return found;
        var have = new FilteredElementCollector(work.Doc).OfClass(sort).Select(t => t.Name).Order().ToList();
        throw new Refusal("not_found", $"There is no {(pipe ? "pipe" : "duct")} insulation type '{a.Text("type")}'. There are: {(have.Count > 0 ? string.Join("; ", have.Take(8)) : "none")}. insulation_type.create makes a new one", a.Where("type"));
    }
}
