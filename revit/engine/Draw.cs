using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Small things shared by the kinds that make drawings.</summary>
static class Draw
{
    public static JsonArray Array(params double[] values) => new(values.Select(v => (JsonNode)v).ToArray());
    /// <summary>The box round the points, by its two corners.</summary>
    public static JsonObject Box(IEnumerable<XYZ> points)
    {
        var p = points.ToList();
        return new() { ["min"] = Array(p.Min(q => q.X).Mm(), p.Min(q => q.Y).Mm(), p.Min(q => q.Z).Mm()), ["max"] = Array(p.Max(q => q.X).Mm(), p.Max(q => q.Y).Mm(), p.Max(q => q.Z).Mm()) };
    }

    public static string? Key<T>(this (string Key, T Value)[] map, T value) => map.Where(p => Equals(p.Value, value)).Select(p => p.Key).FirstOrDefault();
    public static T Of<T>(this (string Key, T Value)[] map, string key) => map.First(p => p.Key == key).Value;
    public static string[] Keys<T>(this (string Key, T Value)[] map) => map.Select(p => p.Key).ToArray();

    public static ElementId FamilyType(Document doc, ViewFamily family) =>
        new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(t => t.ViewFamily == family)?.Id
        ?? throw new Refusal("not_found", $"There is no view type {family} in the file");

    public static bool Same(XYZ a, XYZ b) => a.DistanceTo(b) < 1e-6;
}
