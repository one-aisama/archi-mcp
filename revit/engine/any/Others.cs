using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Where elements are looked for: in this file, or in one placement of a linked one.</summary>
sealed record Others(Document Doc, Transform Place, List<ElementId> Ids, string? Link)
{
    /// <summary>Every loaded placement of a linked file with what is picked there. What is passed over is told in the reply.</summary>
    public static List<Others> Linked(Document doc, Func<Document, Transform, IEnumerable<Element>> pick, JsonObject reply, string at)
    {
        var (found, skipped) = (new List<Others>(), new JsonArray());
        foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            if (link.GetLinkDocument() is not { } of) { skipped.Add((JsonNode)$"{link.Name}: not loaded"); continue; }
            var place = link.GetTotalTransform();
            try { found.Add(new(of, place, pick(of, place).Select(e => e.Id).ToList(), link.Name)); }
            // A category or a level that this link does not have at all.
            catch (Refusal r) when (r.Code == "not_found") { skipped.Add((JsonNode)$"{link.Name}: {r.Message}"); }
        }
        if (found.Count == 0 && skipped.Count == 0) throw new Refusal("not_found", "There are no linked Revit files in the file", at);
        if (skipped.Count > 0) reply["links_skipped"] = skipped;
        return found;
    }

    /// <summary>Those of them that come near a box of this file.</summary>
    public List<Element> Near(XYZ min, XYZ max) => Ids.Count == 0 ? [] : new FilteredElementCollector(Doc, Ids).WherePasses(new BoundingBoxIntersectsFilter(Seen(min, max))).OrderBy(e => e.Id.Value).ToList();

    /// <summary>The solid bodies of one of them as they stand in this file.</summary>
    public List<Solid> Body(Element e) => Link is null ? Bodies.Of(e) : Bodies.Of(e).Select(s => SolidUtils.CreateTransformed(s, Place)).ToList();

    Outline Seen(XYZ min, XYZ max)
    {
        var there = Place.Inverse;
        var corners = Enumerable.Range(0, 8).Select(i => there.OfPoint(new XYZ((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z))).ToList();
        return new Outline(new XYZ(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z)), new XYZ(corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z)));
    }
}
