using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What stands between the rooms and the outside, layer by layer: walls, what is over the last storey, floors over other rooms and over the air.</summary>
sealed class Shells(Site site)
{
    const double Metre = 0.09290304;
    /// <summary>Two parts so near to each other are one wall, or one roof with its ceiling: there is air between them, and not a place.</summary>
    static readonly double Slit = 150.0.Ft(), Hung = 1000.0.Ft();
    /// <summary>What is closed all around and no wider is a shaft for pipes and not a yard.</summary>
    static readonly double Duct = 1500.0.Ft();
    static readonly Regex Air = new(Localized.Air + "|\\bair\\b", RegexOptions.IgnoreCase);

    sealed record Layer(string Name, double Mm, double? Lambda, bool Air);
    /// <summary>A part of a make-up as it is met on a way out: the element, its layers in that order, and where it begins and ends.</summary>
    sealed record Part(Element Of, List<Layer> Layers, double From, double To);
    /// <summary>A make-up of some parts with all the places where it is met.</summary>
    sealed record Pie(string Name, List<Layer> Layers, Dictionary<(ElementId Id, ElementId Room, ElementId? Under), double> At);

    readonly Dictionary<(string Part, string Key), Pie> found = [];
    readonly Dictionary<ElementId, (string Name, double? Lambda)> materials = [];

    public JsonArray Told()
    {
        foreach (var c in site.Chambers)
        {
            if (site.Late) { site.Lost(c.Room, "layers", "there was not enough time for the enclosing structures"); continue; }
            site.Try(c.Room, "layers", () => { Walls(c); Over(c); Below(c); });
        }
        return new(found.OrderBy(f => f.Key.Part, StringComparer.Ordinal).Select(f => (JsonNode)new JsonObject
        {
            ["part"] = f.Key.Part, ["name"] = f.Value.Name, ["layers"] = new JsonArray(f.Value.Layers.Select(l => (JsonNode)Told(l)).ToArray()),
            ["at"] = new JsonArray(f.Value.At.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Key.Id.Value, ["room"] = a.Key.Room.Value, ["under"] = a.Key.Under?.Value, ["area_m2"] = Math.Round(a.Value * Metre, 2),
            }).ToArray()),
        }).ToArray());
    }

    static JsonObject Told(Layer l)
    {
        var o = new JsonObject { ["name"] = l.Name, ["mm"] = Math.Round(l.Mm, 2), ["lambda"] = l.Lambda is { } x ? Math.Round(x, 5) : null };
        if (l.Air) o["air"] = true;
        return o;
    }

    /// <param name="parts">In the order of the way out of the room.</param>
    void Add(string part, List<Part> parts, Chamber c, ElementId? under, double area)
    {
        // Between parts that do not touch there is air.
        var layers = new List<Layer>();
        foreach (var (p, i) in parts.Select((p, i) => (p, i)))
        {
            if (i > 0 && (p.From - parts[i - 1].To).Mm() is > 5 and var gap) layers.Add(new("air", gap, null, true));
            layers.AddRange(p.Layers);
        }
        layers.Reverse();
        var key = (part, string.Join("+", parts.Select(p => p.Of.GetTypeId().Value)) + (under is null ? "" : "/"));
        if (!found.TryGetValue(key, out var pie)) found[key] = pie = new(string.Join(" + ", parts.Select(p => p.Of.Name).Distinct()), layers, []);
        // The thickest part gives its name to the place.
        var at = (parts.MaxBy(p => p.To - p.From)!.Of.Id, c.Room.Id, under);
        pie.At[at] = pie.At.GetValueOrDefault(at) + area;
    }

    // ---- layers ----

    /// <summary>From the outside in, as the type tells them.</summary>
    List<Layer> Layers(Element e)
    {
        var type = site.Doc.GetElement(e.GetTypeId()) as HostObjAttributes;
        using var all = type?.GetCompoundStructure();
        if (all is null) return [];
        return [.. all.GetLayers().Select(l =>
        {
            // A layer without a material takes that of its category.
            var id = l.MaterialId != ElementId.InvalidElementId ? l.MaterialId : e.Category?.Material?.Id ?? ElementId.InvalidElementId;
            var (name, lambda) = Material(id);
            return new Layer(name, l.Width.Mm(), lambda, Air.IsMatch(name));
        })];
    }

    (string Name, double? Lambda) Material(ElementId id)
    {
        if (materials.TryGetValue(id, out var known)) return known;
        if (site.Doc.GetElement(id) is not Material m) return materials[id] = ("layer without material", null);
        var asset = (site.Doc.GetElement(m.ThermalAssetId) as PropertySetElement)?.GetThermalAsset();
        var lambda = asset is null ? 0 : UnitUtils.ConvertFromInternalUnits(asset.ThermalConductivity, UnitTypeId.WattsPerMeterKelvin);
        return materials[id] = (m.Name, lambda > 0 ? lambda : null);
    }

    double Resistance(List<Part> parts) => parts.SelectMany(p => p.Layers).Sum(l => l.Lambda is > 0 and var x && !l.Air ? l.Mm / 1000 / x : 0);

    // ---- walls ----

    void Walls(Chamber c)
    {
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var (z, high) = (c.Floor + 1000.0.Ft(), c.Height ?? 2500.0.Ft());
        foreach (var side in c.Room.GetBoundarySegments(options).SelectMany(loop => loop))
        {
            var curve = side.GetCurve();
            var count = Math.Clamp((int)Math.Ceiling(curve.Length.Mm() / 1500), 1, 8);
            if (curve.Length.Mm() < 150) continue;
            for (int k = 0; k < count; k++)
            {
                var on = curve.ComputeDerivatives((k + 0.5) / count, true);
                var (p, way) = (Plan.Down(on.Origin), XYZ.BasisZ.CrossProduct(Plan.Down(on.BasisX)).Normalize());
                if (c.Holds(p + way * (Site.Little / 4))) way = -way;
                else if (!c.Holds(p - way * (Site.Little / 4))) continue;
                var (parts, end) = (new List<Part>(), 0.0);
                foreach (var (from, to, wall) in site.Along(p, way, z, 3000.0.Ft()))
                {
                    if (from > end + Slit) break;
                    // Where two walls meet at a corner, the way runs along one of them; and glass is a window and not a wall.
                    if (to <= end + 1e-6) continue;
                    if (wall.Glazed) { parts = []; break; }
                    var layers = Layers(wall.Wall);
                    if (wall.Wall.Orientation.DotProduct(way) > 0) layers.Reverse();
                    parts.Add(new(wall.Wall, layers, from, to));
                    end = to;
                }
                if (parts.Count == 0) continue;
                var behind = p + way * (end + 2 * Site.Little);
                if (site.At(behind, z) is null && site.Outside(behind, z) && !Shaft(behind, way, z)) Add("wall", parts, c, null, curve.Length / count * high);
            }
        }
    }

    /// <summary>The slab or the roof that covers a shaft often stands in another file, and then nothing seems to be over it.</summary>
    bool Shaft(XYZ p, XYZ way, double z) => site.Along(p, way, z, Duct).Count > 0
        && new[] { 1, -1 }.All(s => site.Along(p, XYZ.BasisZ.CrossProduct(way) * s, z, 10_000.0.Ft()).Count > 0);

    // ---- above and below ----

    /// <summary>The parts one over another at a place, the nearest first, put together where only a slit is between them.</summary>
    List<List<Part>> Stacks(IEnumerable<(double Z, Element Of)> through, double from, bool up)
    {
        var parts = through.GroupBy(x => x.Of.Id).Select(g => (g.First().Of, Low: g.Min(x => x.Z), High: g.Max(x => x.Z)))
            .Select(g => up ? (g.Of, From: g.Low - from, To: g.High - from) : (g.Of, From: from - g.High, To: from - g.Low)).OrderBy(g => g.From).ToList();
        var stacks = new List<List<Part>>();
        foreach (var (e, near, far) in parts)
        {
            var layers = Layers(e);
            // The type of a roof and of a floor tells its layers from the top down.
            if (up) layers.Reverse();
            var gap = stacks.Count == 0 ? 0 : near - stacks[^1][^1].To;
            if (stacks.Count > 0 && gap <= (stacks[^1][^1].Of is Ceiling || e is Ceiling ? Hung : 2 * Slit)) stacks[^1].Add(new(e, layers, near, far));
            else stacks.Add([new(e, layers, near, far)]);
        }
        return stacks;
    }

    static IEnumerable<XYZ> Some(Chamber c) => c.Spots.Where((_, i) => i % (c.Spots.Count / 12 + 1) == 0);

    /// <summary>What is over a room with no other room above it. Of a floor and a roof with an attic between them the one that keeps more of the warmth is told.</summary>
    void Over(Chamber c)
    {
        var (spots, begin) = (Some(c).ToList(), c.Floor + 1000.0.Ft());
        foreach (var p in spots)
        {
            var stacks = Stacks(site.Through(p, begin, c.Floor + 30_000.0.Ft()), c.Floor, true);
            if (stacks.Count == 0) continue;
            // Another room right over the first of them, or between two.
            bool Lives(double over) => site.At(p, c.Floor + over + 5 * Site.Little) is { } next && next != c;
            if (Lives(stacks[0][^1].To)) continue;
            var open = stacks.TakeWhile((s, i) => i == 0 || !Lives(stacks[i - 1][^1].To)).ToList();
            var best = open.Count > 1 && Resistance(open[^1]) > Resistance(open[0]) ? open[^1] : open[0];
            Add(open.Count > 1 && best == open[0] ? "attic" : "roof", best, c, null, c.Ground.Area / spots.Count);
        }
    }

    /// <summary>What is under a room that does not lie on the ground.</summary>
    void Below(Chamber c)
    {
        var spots = Some(c).ToList();
        foreach (var p in spots)
        {
            var stacks = Stacks(site.Through(p, c.Floor - 1500.0.Ft(), c.Floor + 3 * Site.Little), c.Floor + 3 * Site.Little, false);
            if (stacks.Count == 0) continue;
            var under = c.Floor + 3 * Site.Little - stacks[0][^1].To;
            if (site.At(p, under - 5 * Site.Little) is { } room) { if (room != c) Add("below", stacks[0], c, room.Room.Id, c.Ground.Area / spots.Count); continue; }
            // On the ground, or a little over it; and over a partition there is another room, whichever it is.
            if (under - 3 * Site.Little <= site.Soil || site.Inside(p, under - 10 * Site.Little)) continue;
            Add(site.Outside(p, under - 5 * Site.Little) ? "passage" : "below", stacks[0], c, null, c.Ground.Area / spots.Count);
        }
    }
}
