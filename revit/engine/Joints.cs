using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// Who cuts whom where joined bodies meet. The order goes pair by pair, and three pairs may close a ring: the column cuts the beam, the beam the slab, the slab the
/// column. In the place of all three nobody has a body then.
/// </summary>
static class Joints
{
    /// <summary>Who stays whole where concrete elements meet: columns, then beams, then walls. Slabs give way to all of them, and their nets go through.</summary>
    public static int Rank(Element e) => e.Category?.BuiltInCategory switch
    {
        BuiltInCategory.OST_StructuralColumns => 3, BuiltInCategory.OST_StructuralFraming => 2, BuiltInCategory.OST_Walls => 1, _ => 0,
    };

    public static bool Cuts(Element a, Element b) => JoinGeometryUtils.AreElementsJoined(a.Document, a, b) && JoinGeometryUtils.IsCuttingElementInJoin(a.Document, a, b);

    static IEnumerable<Element> Joined(Element e) => JoinGeometryUtils.GetJoinedElements(e.Document, e).OrderBy(id => id.Value).Select(e.Document.GetElement);

    /// <summary>Something joined to the element has cut its place out of it: the body tells no more how it is drawn. A slab that beams go through is parted into panels.</summary>
    public static bool Under(Element e) => Cutters(e).Any();
    public static IEnumerable<Element> Cutters(Element e) => Joined(e).Where(x => Cuts(x, e));

    /// <summary>
    /// The concrete that goes on where the element ends: what is joined to it, and whatever cuts those that cut it. A beam as wide as the column takes the place of both
    /// out of a slab, the column takes its own out of the beam, and nothing joins the column to the slab: they have no face in common any more.
    /// </summary>
    public static List<Element> Around(Element host)
    {
        var doc = host.Document;
        var around = RebarHostData.GetRebarHostDirectNeighbors(host).Select(doc.GetElement).Where(e => e is not null && e.Id != host.Id && RebarHostData.IsValidHost(e)).ToList();
        var known = around.Select(e => e.Id).Append(host.Id).ToHashSet();
        var over = new Queue<Element>(around.Where(e => Cuts(e, host)));
        while (over.TryDequeue(out var next))
            foreach (var e in Cutters(next).Where(e => RebarHostData.IsValidHost(e) && known.Add(e.Id)))
            {
                around.Add(e);
                over.Enqueue(e);
            }
        return around;
    }

    /// <summary>Those that cut the element and are themselves cut by what it cuts.</summary>
    public static List<Element> Rings(Element e)
    {
        var under = Joined(e).Where(x => Cuts(e, x)).ToList();
        return Joined(e).Where(x => Cuts(x, e) && under.Any(y => Cuts(y, x))).ToList();
    }

    /// <summary>The asked pairs, the one that cuts first, and those that have to be turned with them so that no ring is closed: each is opened where the order of ranks is broken.</summary>
    public static List<(Element Over, Element Under)> Order(IEnumerable<(Element Over, Element Under)> asked)
    {
        var (order, queue) = (new List<(Element Over, Element Under)>(), new Queue<(Element Over, Element Under)>());
        var (decided, near) = (new HashSet<(ElementId, ElementId)>(), new Dictionary<ElementId, List<Element>>());
        List<Element> Near(Element e) => near.TryGetValue(e.Id, out var found) ? found
            : near[e.Id] = Joined(e).ToList();
        bool Is(Element a, Element b) => decided.Contains((a.Id, b.Id)) || !decided.Contains((b.Id, a.Id)) && Cuts(a, b);
        void Decide(Element over, Element under)
        {
            if (decided.Contains((under.Id, over.Id)) || !decided.Add((over.Id, under.Id))) return;
            order.Add((over, under));
            queue.Enqueue((over, under));
        }
        foreach (var (over, under) in asked) Decide(over, under);
        while (queue.TryDequeue(out var pair))
            foreach (var x in Near(pair.Over).Where(x => x.Id != pair.Under.Id && Near(pair.Under).Any(y => y.Id == x.Id)))
                if (Is(pair.Under, x) && Is(x, pair.Over))
                {
                    if (Rank(x) > Rank(pair.Under)) Decide(x, pair.Under);
                    else Decide(pair.Over, x);
                }
        return order;
    }

    /// <summary>The same as commands, for the list "commands" of a request.</summary>
    public static JsonArray Commands(Work work, IEnumerable<(Element Over, Element Under)> order)
    {
        JsonArray Names(IEnumerable<Element> some) => new(some.Select(e => (JsonNode)new JsonObject { ["element"] = work.NameOf(e) }).ToArray());
        return new(order.GroupBy(p => p.Under.Id).Select(g => (JsonNode)new JsonObject
        {
            ["name"] = "element.join", ["args"] = new JsonObject { ["elements"] = Names(g.Select(p => p.Over)), ["with"] = Names([g.First().Under]), ["cuts"] = "elements" },
        }).ToArray());
    }

    /// <summary>What a new order of joins has lost: the pairs that open its rings and cubic feet that nobody has. Of rings where the three have no common place nothing is told.</summary>
    public static (List<(Element Over, Element Under)> Mend, double Lost) Loss(Document doc, List<(Element Over, Element Under)> made)
    {
        var mend = Order(made).Skip(made.Count).ToList();
        if (mend.Count == 0) return (mend, 0);
        var all = mend.SelectMany(p => new[] { p.Over, p.Under }).DistinctBy(e => e.Id).ToList();
        double Whole() => all.Sum(e => Bodies.Of(e).Sum(s => s.Volume));
        var now = Whole();
        using var attempt = new Attempt(doc);
        foreach (var (over, under) in mend)
            if (!Cuts(over, under)) JoinGeometryUtils.SwitchJoinOrder(doc, over, under);
        doc.Regenerate();
        return (mend, Whole() - now);
    }

    public static string Names(Work work, IEnumerable<Element> some) => some.DistinctBy(e => e.Id).Select(e => $"'{work.Words(e)}'").ToList() is var names && names.Count <= 5
        ? string.Join(", ", names) : $"{string.Join(", ", names.Take(5))} and {names.Count - 5} more";
}
