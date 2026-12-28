using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Reads the model back into the shared data form. What does not fit the form is listed, not dropped.</summary>
static class Reader
{
    public static JsonObject Read(Document doc, Args request)
    {
        var wanted = request.Has("ids") ? request.Texts("ids").ToHashSet() : null;
        var work = new Work(doc);
        var skipped = new JsonArray();
        var walls = new JsonArray();
        foreach (var wall in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().OrderBy(work.NameOf, StringComparer.Ordinal))
        {
            if (wanted is not null && !wanted.Remove(work.NameOf(wall)) && !wanted.Remove(wall.UniqueId)) continue;
            try { walls.Add(ReadWall(work, wall, skipped)); }
            catch (Exception e) when (e is Refusal or Autodesk.Revit.Exceptions.ApplicationException) { skipped.Add(Skip(work, wall, e.Message)); }
        }
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).Select(l => (JsonNode)Signed(work.NameOf(l), Values(work, "level", l)));
        return new JsonObject
        {
            ["levels"] = new JsonArray(levels.ToArray()), ["walls"] = walls, ["skipped"] = skipped,
            ["not_found"] = new JsonArray((wanted ?? []).Select(i => (JsonNode)i).ToArray()),
        };
    }

    static JsonObject Values(Work work, string kind, Element e) => work.Show(ElementKind.Of(kind).Fields, ElementKind.Of(kind).ReadBack(work, e));

    static JsonObject ReadWall(Work work, Wall wall, JsonArray skipped)
    {
        if (Stack.Of(wall).Walls.Count > 1) throw new Refusal("not_supported", "Stacked wall: only basic walls are read here");
        var w = Signed(work.NameOf(wall), Values(work, "wall", wall));
        if (w["bulge_mm"]!.GetValue<double>() != 0) throw new Refusal("not_supported", "Arc wall: only straight walls are read here");
        if (w["lean_deg"]!.GetValue<double>() != 0) throw new Refusal("not_supported", "Slanted wall: only vertical walls are read here");
        if (w["contour_mm"] is not null || w["holes"] is not null) throw new Refusal("not_supported", "Wall with its own profile: only rectangular walls are read here");
        var type = Values(work, "wall_type", wall.WallType);
        w.Remove("type");
        w.Remove("structural");
        foreach (var other in new[] { "bulge_mm", "lean_deg", "contour_mm", "holes" }) w.Remove(other);
        w["external"] = type["external"]?.DeepClone();
        w["layers"] = new JsonArray(type["layers"]!.AsArray().Select(l => (JsonNode)Signed(null, l!.DeepClone().AsObject())).ToArray());
        var openings = new JsonArray();
        foreach (var insert in wall.FindInserts(true, true, true, true).Select(work.Doc.GetElement))
        {
            var kind = ElementKind.For(insert);
            if (kind?.Name is not ("opening" or "door" or "window") || kind.TryRead(work, insert) is not { } values || values["left_mm"] is null)
            {
                skipped.Add(Skip(work, insert, "In a wall only rectangular openings, doors and windows are read"));
                continue;
            }
            openings.Add(Signed(work.NameOf(insert), new JsonObject
            {
                ["use"] = kind.Name == "opening" ? null : kind.Name, ["left_mm"] = values["left_mm"]!.DeepClone(), ["width_mm"] = values["width_mm"]?.DeepClone(),
                ["bottom_mm"] = values["bottom_mm"]?.DeepClone(), ["height_mm"] = values["height_mm"]?.DeepClone(),
            }));
        }
        w["openings"] = openings;
        return w;
    }

    static JsonObject Signed(string? id, JsonObject o)
    {
        if (id is not null) o["id"] = id;
        o["from"] = new JsonObject { ["*"] = "model" };
        return o;
    }

    static JsonObject Skip(Work work, Element e, string why) => new() { ["id"] = work.NameOf(e), ["name"] = e.Name, ["category"] = e.Category?.Name, ["why"] = why };
}
