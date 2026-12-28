using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>Something that stands in the model, or in a linked file, with its surface as it lies in this one.</summary>
sealed record Thing(Element Element, string? Link, Surface Surface)
{
    public JsonObject Told() => Told(Element, Link);

    public static JsonObject Told(Element e, string? link = null)
    {
        var told = new JsonObject { ["uid"] = e.UniqueId, ["element_id"] = e.Id.Value, ["id"] = Mark.IdOf(e), ["category"] = e.Category?.Name, ["name"] = e.Name };
        if (link is not null) told["link"] = link;
        return told;
    }

    /// <summary>
    /// What is drawn of it on views. Of a group, an assembly, a beam system, a truss and a stair through many storeys Revit draws only the single
    /// things in them, and what is set on a view for the whole changes nothing there; reinforcement by area or by path is its outline and, apart
    /// from that, its bars; a section and a facade are seen as their mark. Everything else is drawn itself.
    /// </summary>
    public static IEnumerable<Element> Single(Element e)
    {
        if (e is ViewSection { IsTemplate: false } view) return [SignOf(view) ?? e];
        var bars = e switch { AreaReinforcement area => area.GetRebarInSystemIds(), PathReinforcement path => path.GetRebarInSystemIds(), FabricArea fabric => fabric.GetFabricSheetElementIds(), _ => null };
        var inside = e switch
        {
            Autodesk.Revit.DB.Group group => group.GetMemberIds(), AssemblyInstance assembly => assembly.GetMemberIds(), BeamSystem beams => beams.GetBeamIds(), Truss truss => truss.Members,
            MultistoryStairs storeys => storeys.GetAllStairsIds(), _ => bars,
        };
        if (inside is null) return [e];
        var things = inside.Select(e.Document.GetElement).Where(m => m is not null).SelectMany(Single);
        return bars is null ? things : things.Prepend(e);
    }

    /// <summary>With the families inside of a family that are elements of their own: they stay as they are when only the outer one is hidden or painted.</summary>
    public static IEnumerable<Element> Nested(Element e) => e is FamilyInstance family ? family.GetSubComponentIds().Select(e.Document.GetElement).SelectMany(Nested).Prepend(e) : [e];

    static Element? SignOf(ViewSection view)
    {
        try { return view.Document.GetElement(Upright.Sign(view)); }
        catch (Refusal r) when (r.Code == "not_supported") { return null; }
    }

    /// <summary>The whole that this is hidden on a view with. Families inside of a family and bars of reinforcement by area are not: they stay.</summary>
    public static Element? Over(Element e) => e switch
    {
        StairsRun run => run.GetStairs(), StairsLanding landing => landing.GetStairs(),
        { Category.BuiltInCategory: BuiltInCategory.OST_StairsStringerCarriage } => new FilteredElementCollector(e.Document).OfClass(typeof(Stairs)).Cast<Stairs>().FirstOrDefault(s => s.GetStairsSupports().Contains(e.Id)),
        Wall { IsStackedWallMember: true } layer => e.Document.GetElement(layer.StackedWallOwnerId),
        ContinuousRail rail => e.Document.GetElement(rail.HostRailingId),
        InsulationLiningBase cover => e.Document.GetElement(cover.HostElementId),
        // A wall in a cell stands there instead of a panel, and only the panel knows of both.
        Wall { Category.BuiltInCategory: BuiltInCategory.OST_CurtainWallPanels } =>
            new FilteredElementCollector(e.Document).OfCategory(BuiltInCategory.OST_CurtainWallPanels).WhereElementIsNotElementType().OfType<Panel>().FirstOrDefault(p => p.FindHostPanel() == e.Id)?.Host,
        _ => GlassOf(e),
    };

    /// <summary>The curtain wall, the curtain system or the glass roof whose panel, mullion, door or window this is.</summary>
    public static Element? GlassOf(Element e) => e is FamilyInstance { Host: { } host }
        && (e is Panel or Mullion || host is Wall { WallType.Kind: WallKind.Curtain } && e.Category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows) ? host : null;

    /// <summary>The outermost of its wholes that is hidden on this view. It is not drawn then, whatever it says of itself, and cannot be shown alone.</summary>
    public static Element? HiddenWith(Element e, View view)
    {
        Element? outer = null;
        for (var over = Over(e); over is not null; over = Over(over)) if (over.IsHidden(view)) outer = over;
        return outer;
    }

    /// <summary>The family that a nested one is a part of.</summary>
    public static Element Whole(Element e)
    {
        while (e is FamilyInstance { SuperComponent: { } over }) e = over;
        return e;
    }
}

/// <summary>All that has a body, found by place: in this file, in its stage and its primary options, and in the loaded linked files when asked.</summary>
sealed class Around
{
    /// <summary>Not things: spaces, parts of stairs and railings, which are met as the whole, and people and cars put in for a picture.</summary>
    internal static readonly BuiltInCategory[] Airy =
    [
        BuiltInCategory.OST_Rooms, BuiltInCategory.OST_MEPSpaces, BuiltInCategory.OST_Areas, BuiltInCategory.OST_HVAC_Zones, BuiltInCategory.OST_Mass, BuiltInCategory.OST_Parts, BuiltInCategory.OST_RvtLinks,
        BuiltInCategory.OST_StairsRuns, BuiltInCategory.OST_StairsLandings, BuiltInCategory.OST_StairsStringerCarriage, BuiltInCategory.OST_StairsRailingBaluster, BuiltInCategory.OST_RailingSupport,
        BuiltInCategory.OST_RailingTermination, BuiltInCategory.OST_RailingTopRail, BuiltInCategory.OST_RailingHandRail, BuiltInCategory.OST_StairsPaths, BuiltInCategory.OST_ShaftOpening, BuiltInCategory.OST_Lines,
        BuiltInCategory.OST_Entourage,
    ];
    /// <summary>So many triangles take about fifty megabytes; what was looked at before is then read again when met.</summary>
    const int Most = 700_000;

    readonly Work work;
    /// <summary>The request itself names categories of what may be met.</summary>
    readonly bool named;
    readonly List<(Document Doc, Transform? Place, string? Link, ICollection<ElementId>? Only)> files = [];
    readonly Dictionary<(string?, ElementId), Surface?> seen = [];
    int held;

    /// <param name="only">What may be met, as the fields of a selection; null for everything.</param>
    /// <param name="linked">Where the request asks for linked files, or null. Those that are not looked into are told in the reply.</param>
    public Around(Work work, Args? only, string? linked, JsonObject reply)
    {
        (this.work, named) = (work, only?.Has("categories") == true);
        files.Add((work.Doc, null, null, only is null ? null : Query.Filter(work.Doc, only).Select(e => e.Id).ToList()));
        if (linked is null) return;
        var skipped = new JsonArray();
        foreach (var link in new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            if (link.GetLinkDocument() is not { } of) { skipped.Add((JsonNode)$"{link.Name}: not loaded"); continue; }
            var place = link.GetTotalTransform();
            try { files.Add((of, place, link.Name, only is null ? null : Query.Filter(of, only, place).Select(e => e.Id).ToList())); }
            // A category or a level that this link does not have at all.
            catch (Refusal r) when (r.Code == "not_found") { skipped.Add((JsonNode)$"{link.Name}: {r.Message}"); }
        }
        if (files.Count == 1 && skipped.Count == 0) throw new Refusal("not_found", "There are no linked Revit files in the file", linked);
        if (skipped.Count > 0) reply["links_skipped"] = skipped;
    }

    /// <summary>What comes near this box.</summary>
    /// <param name="only">Of one category, whatever may be met otherwise.</param>
    /// <param name="option">The design option of what is looked at: things of the same one are near it, those of others are not.</param>
    public IEnumerable<Thing> Near(XYZ min, XYZ max, BuiltInCategory? only = null, DesignOption? option = null) => NearAny([(min, max)], only, option);

    /// <summary>What comes near any of these boxes, each thing once. All that is in the file is gone through once for all of them.</summary>
    public IEnumerable<Thing> NearAny(IReadOnlyList<(XYZ Min, XYZ Max)> boxes, BuiltInCategory? only = null, DesignOption? option = null)
    {
        foreach (var (doc, place, link, picked) in files)
        {
            if (only is null && picked is { Count: 0 }) continue;
            var at = boxes.Select(b => place is null ? b : Query.Around(place.Inverse, b.Min, b.Max))
                .Select(b => (ElementFilter)new BoundingBoxIntersectsFilter(new Outline(b.Min, b.Max))).ToList();
            var found = only is null && picked is not null ? new FilteredElementCollector(doc, picked) : new FilteredElementCollector(doc).WhereElementIsNotElementType();
            if (only is { } category) found.OfCategory(category);
            else if (!named) found.WherePasses(new ElementMulticategoryFilter(Airy, true));
            foreach (var e in found.WherePasses(at.Count == 1 ? at[0] : new LogicalOrFilter(at)))
            {
                if (e.Category?.CategoryType != CategoryType.Model || e.ViewSpecific || link is null && !work.Stage.Has(e)) continue;
                if (e.DesignOption is { IsPrimary: false } own && own.Id != option?.Id) continue;
                if (Of(e, place, link) is { } surface) yield return new(e, link, surface);
            }
        }
    }

    public Surface? Of(Element e) => Of(e, null, null);

    Surface? Of(Element e, Transform? place, string? link)
    {
        if (seen.TryGetValue((link, e.Id), out var found)) return found;
        found = Surface.Of(e, place);
        if ((held += found?.Count ?? 0) > Most) { seen.Clear(); held = found?.Count ?? 0; }
        return seen[(link, e.Id)] = found;
    }
}

/// <summary>What a check is asked about: things called by name, or found by what they are and where they stand.</summary>
static class Chosen
{
    public static readonly Field[] ByKind =
    [
        new("categories", Kind.Texts, "Categories") { Optional = true }, new("type", Kind.Text, "Type") { Optional = true }, new("level", Kind.Text, "Level") { Optional = true },
        Field.Box("box_mm", "What touches the box") with { Optional = true },
    ];
    public static readonly Field[] Fields = [new("elements", Kind.Texts, "Exactly these: ids, uid or names; then no other filtering is needed") { Optional = true }, .. ByKind];

    public static List<Element> Of(Work work, Args side) => side.Has("elements")
        ? side.Texts("elements").Select((n, i) => work.Find(n, typeof(Element), at: $"{side.Where("elements")}[{i}]") ?? throw new Refusal("not_found", $"There is no '{n}' in the model", $"{side.Where("elements")}[{i}]")).ToList()
        : Query.Filter(work.Doc, side).OrderBy(e => e.Id.Value).ToList();
}
