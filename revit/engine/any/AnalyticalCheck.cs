using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What would spoil a calculation before it has begun: nodes that do not meet, bars twice in one place, parts that hang in the air.</summary>
sealed class AnalyticalCheck : CheckCommand
{
    const int Shown = 40;
    public override string Name => "analytical.check";
    public override string Group => "analytical model";
    public override string Title => "Check the analytical model: nodes that did not meet, duplicate members, detached parts, parts without supports, what lags behind the building and what is missing from the analysis";
    public override string Synonyms => "check analytical scheme, check analytical model, nodes not joined, hanging members, detached elements of the scheme, member without support, "
        + "check analytical model, unconnected nodes";
    public override Field[] Fields => [];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, nodes) = (work.Doc, new AnalyticalNodes(work.Doc));
        var home = nodes.Elements.ToDictionary(e => e.Id, e => e.Id);
        ElementId Root(ElementId i) { while (home[i] != i) i = home[i] = home[home[i]]; return i; }
        var (missed, free, twins, seen) = (new List<JsonObject>(), new List<JsonObject>(), new List<JsonObject>(), new HashSet<(ElementId, ElementId, double)>());
        JsonObject Row(Element e)
        {
            var row = new JsonObject { ["element"] = work.NameOf(e) };
            // One without a number is known to people by what it stands for.
            if (work.IdOf(e) is null && AnalyticalKind.Real(e).FirstOrDefault() is { } real) row["stands_for"] = work.NameOf(real);
            return row;
        }
        foreach (var e in nodes.Elements)
        {
            var bar = e as AnalyticalMember;
            foreach (var p in nodes.Places(e))
            {
                var (met, near) = nodes.At(p, e.Id);
                foreach (var other in met) home[Root(other.Id)] = Root(e.Id);
                if (bar is null || met.Count > 0) continue;
                var row = Row(e);
                row["at_mm"] = Facts.Mm(p);
                if (near is not { } by) { free.Add(row); continue; }
                // Two ends that miss each other are one gap.
                seen.Add((e.Id, by.E.Id, Math.Round(by.Mm, 1)));
                if (seen.Contains((by.E.Id, e.Id, Math.Round(by.Mm, 1)))) continue;
                (row["misses"], row["by_mm"]) = (work.NameOf(by.E), Math.Round(by.Mm, 1));
                missed.Add(row);
            }
            if (bar?.GetCurve() is { } line && nodes.At(line.Evaluate(0.5, true),
                e.Id).Met.OfType<AnalyticalMember>().FirstOrDefault(o => o.Id.Value < e.Id.Value && o.GetCurve() is var c
                && new[] { 0, 0.5, 1 }.All(t => c.Distance(line.Evaluate(t, true)).Mm() < AnalyticalNodes.Together)) is { } twin)
            {
                var row = Row(e);
                row["lies_on"] = work.NameOf(twin);
                twins.Add(row);
            }
        }
        // A link holds together what does not meet.
        foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(AnalyticalLink)).Cast<AnalyticalLink>())
            if (nodes.At(link.Start, ElementId.InvalidElementId).Met.FirstOrDefault() is { } one
                && nodes.At(link.End, ElementId.InvalidElementId).Met.FirstOrDefault() is { } two) home[Root(two.Id)] = Root(one.Id);
        var supports = new FilteredElementCollector(doc).OfClass(typeof(BoundaryConditions)).Cast<BoundaryConditions>().Select(b => b.HostElementId).Where(home.ContainsKey).Select(Root).ToHashSet();
        var parts = nodes.Elements.GroupBy(e => Root(e.Id)).OrderByDescending(g => g.Count()).ToList();

        // Revit moves a beam and leaves the bar that stands for it where it was.
        var behind = new List<JsonObject>();
        foreach (var e in nodes.Elements)
        {
            var boxes = AnalyticalKind.Real(e).Select(r => r.get_BoundingBox(null)).OfType<BoundingBoxXYZ>().ToList();
            if (boxes.Count == 0 || nodes.Places(e).Max(p => boxes.Min(b => Away(b, p))).Mm() is var far && far <= AnalyticalNodes.Beside) continue;
            var row = Row(e);
            (row["stands_for"], row["by_mm"]) = (work.NameOf(AnalyticalKind.Real(e)[0]), Math.Round(far));
            behind.Add(row);
        }
        var without = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors]))
            .WhereElementIsNotElementType().Where(e => AnalyticalJob.Bears(e) && AnalyticalKind.Standing(e).Count == 0).ToList();

        JsonArray Few(List<JsonObject> rows) => new(rows.Take(Shown).Select(r => (JsonNode)r).ToArray());
        JsonObject Without(Func<Element, bool> what) => nodes.Elements.Where(what).ToList() is var all
            ? new() { ["count"] = all.Count, ["first"] = string.Join("; ", all.Take(8).Select(work.NameOf)) } : [];
        return new()
        {
            ["bars"] = nodes.Elements.Count(e => e is AnalyticalMember), ["panels"] = nodes.Elements.Count(e => e is AnalyticalPanel),
            ["not_joined_count"] = missed.Count, ["not_joined"] = Few(missed), ["free_ends_count"] = free.Count, ["free_ends"] = Few(free), ["twice_count"] = twins.Count, ["twice"] = Few(twins),
            ["parts_count"] = parts.Count,
            ["parts"] = new JsonArray(parts.Take(20).Select(g => (JsonNode)new JsonObject { ["elements"] = g.Count(), ["for_example"] = work.NameOf(g.First()),
                ["supported"] = supports.Contains(g.Key) }).ToArray()),
            ["parts_without_support"] = parts.Count(g => !supports.Contains(g.Key)),
            ["no_section"] = Without(e => e is AnalyticalMember m && doc.GetElement(m.SectionTypeId) is null), ["no_thickness"] = Without(e => e is AnalyticalPanel p && p.Thickness <= 0),
            ["left_behind_count"] = behind.Count, ["left_behind"] = Few(behind), ["structures_without"] = new JsonObject { ["count"] = without.Count, ["first"] = string.Join("; ", without.Take(8).Select(work.NameOf)) },
            ["no_material"] = Without(e => doc.GetElement(((AnalyticalElement)e).MaterialId) is null), ["no_physical"] = Without(e => AnalyticalKind.Real(e).Count == 0),
        };
    }

    static double Away(BoundingBoxXYZ box, XYZ p)
    {
        static double Out(double low, double high, double at) => Math.Max(0, Math.Max(low - at, at - high));
        return new XYZ(Out(box.Min.X, box.Max.X, p.X), Out(box.Min.Y, box.Max.Y, p.Y), Out(box.Min.Z, box.Max.Z, p.Z)).GetLength();
    }
}
