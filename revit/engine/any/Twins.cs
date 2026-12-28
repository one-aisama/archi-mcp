using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How two things that go under one name differ, in words: a type of ours and that of another file, or a type and what it was to be a copy of.</summary>
/// <param name="Ours">How ours is called in the reply.</param>
sealed record Twins(string Ours, string Theirs)
{
    const int Most = 4;

    /// <summary>The name itself, pictures, and numbers that every file gives anew. What Revit computes of the layers follows from them.</summary>
    static bool Matters(Parameter p) => !p.IsIn(GroupTypeId.AnalyticalProperties) && (BuiltInParameter)p.Id.Value is not (BuiltInParameter.IFC_TYPE_GUID or BuiltInParameter.IFC_GUID or BuiltInParameter.ALL_MODEL_TYPE_IMAGE
        or BuiltInParameter.ALL_MODEL_IMAGE or BuiltInParameter.SYMBOL_NAME_PARAM or BuiltInParameter.ALL_MODEL_TYPE_NAME or BuiltInParameter.ALL_MODEL_FAMILY_NAME or BuiltInParameter.SYMBOL_ID_PARAM
        or BuiltInParameter.ELEM_TYPE_PARAM or BuiltInParameter.ELEM_FAMILY_PARAM or BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM or BuiltInParameter.MATERIAL_NAME);

    /// <summary>Nothing when all that can be compared is the same.</summary>
    public string? Differ(Element ours, Element theirs)
    {
        var told = new List<string>();
        void Add(string what, string? one, string? other) { if ((one ?? "") != (other ?? "")) told.Add($"{what} — {Ours} {Said(one)}, {Theirs} {Said(other)}"); }
        if (ours is Family f && theirs is Family g)
            foreach (var (one, other) in Types(f).Join(Types(g), t => t.Name, t => t.Name, (x, y) => (x, y), StringComparer.CurrentCultureIgnoreCase))
                if (Differ(one, other) is { } of) told.Add($"type '{one.Name}': {of}");
        if (ours is HostObjAttributes a && theirs is HostObjAttributes b) Add("layers", Layers(a), Layers(b));
        if (ours is Material m && theirs is Material n) Add("color", m.Color.IsValid ? Look.Hex(m.Color) : null, n.Color.IsValid ? Look.Hex(n.Color) : null);
        foreach (var other in theirs.Parameters.Cast<Parameter>().Where(Matters).OrderBy(p => p.Definition.Name, StringComparer.Ordinal))
        {
            // A parameter that a project has added goes by a number of its own in each file.
            var one = other.Id.Value < 0 ? ours.get_Parameter((BuiltInParameter)other.Id.Value) : other.IsShared ? ours.get_Parameter(other.GUID) : ours.LookupParameter(other.Definition.Name);
            if (one is null || one.StorageType != other.StorageType) continue;
            var (x, y) = (Measure.Read(one), Measure.Read(other));
            if (x.Is is double p && y.Is is double q ? !Measure.Close(p, q, x.Unit) : (Text(x) ?? "") != (Text(y) ?? "")) Add(other.Definition.Name, Text(x), Text(y));
        }
        return told.Count == 0 ? null : string.Join("; ", told.Take(Most)) + (told.Count > Most ? $"; more differences: {told.Count - Most}" : "");
    }

    static string Said(string? value) => string.IsNullOrEmpty(value) ? "not set" : value;
    static string? Text(Value v) => v.Is as string ?? (string.IsNullOrEmpty(v.Shown) ? v.Is?.ToString() : v.Shown);
    static IEnumerable<ElementType> Types(Family family) => family.GetFamilySymbolIds().Select(family.Document.GetElement).OfType<ElementType>();
    static string? Layers(HostObjAttributes type) => type.GetCompoundStructure() is not { } structure ? null
        : string.Join(" + ", structure.GetLayers().Select(l => $"{type.Document.GetElement(l.MaterialId)?.Name ?? "material not named"} {l.Width.Mm():0.##} mm"));
}
