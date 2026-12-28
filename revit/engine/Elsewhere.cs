using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Bars that have nothing in the body of their own element. Joined concrete has one body in one place: the top of a beam that a slab cuts is the slab, and the
/// upper bars of the beam lie wholly outside of it. Revit builds them and only warns. Not the bars are to be mended then, but who cuts whom.
/// </summary>
/// <param name="In">In whose bodies they lie; nobody when there is no concrete at all.</param>
/// <param name="Cut">The place would be that of the host, had those not cut it out.</param>
sealed record Elsewhere(Element Host, List<Element> In, bool Cut)
{
    public string Words(Work work, string bars) => Cut ? $"{bars} outside the solid of '{work.Words(Host)}': at joining, this place was cut off it by {Joints.Names(work, In)}. Bars are placed after '{work.Words(Host)}' "
            + $"cuts it itself: the command is in details{Others(work, [this])}"
        : In.Count > 0 ? $"{bars} outside the solid of '{work.Words(Host)}', inside the solid of {Joints.Names(work, In)}: name that one as the host" : $"{bars} outside the solid of '{work.Words(Host)}' and outside any other concrete";

    static List<(Element Over, Element Under)> Order(IEnumerable<Elsewhere> all) => Joints.Order(all.Where(x => x.Cut).SelectMany(x => x.In.Select(by => (x.Host, by))));

    static string Others(Work work, List<Elsewhere> all) => Order(all).Select(p => p.Over).Where(e => all.All(x => x.Host.Id != e.Id)).ToList() is { Count: > 0 } more
        ? $", and {Joints.Names(work, more)} too: otherwise the order closes into a ring and where they meet nobody is left with a solid" : "";

    /// <summary>The commands after which these elements have their places back; null when that is not what is wrong.</summary>
    public static JsonObject? Mend(Work work, IEnumerable<Elsewhere> all) => Joints.Commands(work, Order(all)) is { Count: > 0 } commands ? new() { ["commands"] = commands } : null;

    /// <summary>The refusal of a whole job. It names all its elements at once: one by one an agent would go through the beams of a house.</summary>
    public static Refusal Refusal(Work work, List<Elsewhere> all, string at) => new("mismatch", all is [var one] ? one.Words(work, "Some of the bars would lie entirely")
        : $"In {all.Count} elements some of the bars would lie entirely outside their solids: {Joints.Names(work, all.Select(x => x.Host))}. At joining, this place was cut off them by {Joints.Names(work, all.SelectMany(x => x.In))}. "
            + $"Bars are placed after these elements cut it themselves: the commands are in details{Others(work, all)}", at, Mend(work, all));
}
