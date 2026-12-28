using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Plain values of Revit parameters: feet and numbers, whole numbers, texts, references.</summary>
static class Props
{
    public static object? Value(this Parameter p) => !p.HasValue ? null : p.StorageType switch
    {
        StorageType.Double => p.AsDouble(),
        StorageType.Integer => p.AsInteger(),
        StorageType.String => p.AsString(),
        StorageType.ElementId => p.AsElementId(),
        _ => null,
    };

    public static bool Has(this Parameter p, object value) => p.Value() is { } now && (now is double x && value is double y ? Math.Abs(x - y) < 1e-9 : Equals(now, value));

    /// <summary>True when the parameter has the value now. One that has it already is not touched.</summary>
    public static bool Take(this Parameter p, object value)
    {
        if (p.Has(value)) return true;
        return !p.IsReadOnly && value switch { double d => p.Set(d), int i => p.Set(i), string s => p.Set(s), _ => p.Set((ElementId)value) };
    }

    /// <summary>A parameter that must take the value, otherwise the whole command is refused.</summary>
    public static void Set(this Element e, BuiltInParameter which, object value, string at)
    {
        var p = e.get_Parameter(which) ?? throw new Refusal("revit_refused", $"The element has no property {which}", at);
        if (!p.Take(value)) throw new Refusal("revit_refused", $"Revit does not allow changing '{p.Definition.Name}'", at);
    }

    public static bool IsIn(this Parameter p, ForgeTypeId group) => p.Definition.GetGroupTypeId() == group;
}

/// <summary>
/// What an element carries besides the values its kind knows: comments, the mark, phases, the workset, parameters
/// of the project, the pin. When Revit can only make the element anew, all this goes over to the new one, and what
/// does not is named.
/// </summary>
sealed class Extras
{
    readonly bool pinned;
    readonly string? purpose;
    readonly Action<Element>? keeps;
    readonly List<string> loses = [];
    /// <summary>What only a person could have done with the element and what a new one does not get.</summary>
    public IReadOnlyList<string> Loses => loses;
    /// <summary>What has been written about the element, for when there is no new one to take it.</summary>
    public IEnumerable<string> Told => values.Where(v => v.Carried && v.Value is string { Length: > 0 }).Select(v => $"{v.Name} '{v.Value}'");
    /// <summary>What its body is joined with, and whether it cuts the other one.</summary>
    readonly List<(ElementId Id, bool Cuts)> joined;
    readonly Coat paint;
    readonly ElementId self;
    /// <summary>Pits: a terrain and what digs it, one of them this element.</summary>
    readonly List<(ElementId Land, ElementId By)> pits;
    readonly List<(ElementId Id, string Name, object Value, bool Carried)> values = [];

    /// <param name="kind">Null for a part of an element, such as a run of a stair: it has no kind of its own, and of its shape and place nothing is said here.</param>
    public Extras(Element e, ElementKind? kind)
    {
        (pinned, purpose, keeps, paint) = (e.Pinned, Note.Purpose(e), kind?.Keeps(e), new Coat(e));
        if (kind?.Loses(e) is { } own) loses.Add(own);
        // A profile along the edge of a slab is joined with that slab by Revit itself.
        static bool Hosts(Element slab, Element profile) => profile is HostedSweep && slab.GetDependentElements(null).Contains(profile.Id);
        self = e.Id;
        pits = new FilteredElementCollector(e.Document).OfClass(typeof(Toposolid)).Cast<Toposolid>().Where(t => t.Id == self || Land.MayDig(t, e))
            .SelectMany(t => Land.Diggers(t).Select(by => (Land: t.Id, By: by))).Where(p => p.Land == self || p.By == self).ToList();
        // A pit is listed among the joints too, but put back as a joint it breaks the terrain: see Land.Pits.
        joined = JoinGeometryUtils.GetJoinedElements(e.Document, e).Select(e.Document.GetElement).Where(other => !Hosts(e, other) && !Hosts(other, e) && !pits.Any(p => p.Land == other.Id || p.By == other.Id))
            .Select(other => (other.Id, JoinGeometryUtils.IsCuttingElementInJoin(e.Document, e, other))).ToList();
        if (Overridden(e)) loses.Add("graphic hiding and overrides in views");
        foreach (var p in e.Parameters.Cast<Parameter>().DistinctBy(p => p.Id))
        {
            var which = (BuiltInParameter)p.Id.Value;
            if (p.IsReadOnly && kind?.Watches.Contains(which) != true || kind?.Covers.Contains(which) == true || kind?.Owned(e, p) == false || p.Value() is not { } value) continue;
            // The rest is mostly shape and place, which the kind itself writes: it is compared, not copied.
            var carried = p.Id.Value > 0 || p.IsIn(GroupTypeId.IdentityData) || p.IsIn(GroupTypeId.Phasing) || which == BuiltInParameter.WALL_ATTR_ROOM_BOUNDING || kind?.Carries.Contains(which) == true;
            if (carried || kind is not null) values.Add((p.Id, p.Definition.Name, value, carried));
        }
    }

    /// <summary>Writes them into the element made instead and returns the names of what it did not get. Others may have been made anew before it.</summary>
    public List<string> Put(Element e, ElementKind? kind, IReadOnlyDictionary<ElementId, ElementId> replaced)
    {
        e.Document.Regenerate();
        var there = e.Parameters.Cast<Parameter>().DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        var lost = values.Where(v => !(there.TryGetValue(v.Id, out var p) && (v.Carried ? kind?.Accepts(e, p, v.Value) != false && Takes(p, v.Value) : p.Has(v.Value)))).Select(v => v.Name).ToList();
        lost.AddRange(loses);
        // One that goes with it and is not made yet joins this one when its own turn comes.
        lost.AddRange(joined.Select(j => (Other: e.Document.GetElement(replaced.GetValueOrDefault(j.Id, j.Id)), j.Cuts)).Where(j => j.Other is not null && !Joins(e, j.Other, j.Cuts)).Select(j => $"geometry join with '{j.Other.Name}'"));
        ElementId Now(ElementId i) => i == self ? e.Id : replaced.GetValueOrDefault(i, i);
        lost.AddRange(pits.Where(p => !Digs(e.Document.GetElement(Now(p.Land)) as Toposolid, Now(p.By))).Select(p => p.Land == self ? $"excavation by '{e.Document.GetElement(Now(p.By))?.Name}'" : $"excavation in the terrain '{e.Document.GetElement(Now(p.Land))?.Name}'"));
        keeps?.Invoke(e);
        if (purpose is not null) Note.Give(e, purpose);
        lost.AddRange(paint.Put(e));
        return lost;
    }

    static bool Digs(Toposolid? land, ElementId by)
    {
        try
        {
            if (land is not null) Land.Dig(land, [by]);
            return land is not null;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }

    /// <summary>After everything else is done with the element: a pinned one is not moved.</summary>
    public void Pin(Element e) { if (pinned) e.Pinned = true; }

    static bool Joins(Element e, Element other, bool cuts)
    {
        try
        {
            if (!JoinGeometryUtils.AreElementsJoined(e.Document, e, other)) JoinGeometryUtils.JoinGeometry(e.Document, e, other);
            if (JoinGeometryUtils.IsCuttingElementInJoin(e.Document, e, other) != cuts) JoinGeometryUtils.SwitchJoinOrder(e.Document, e, other);
            return true;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }

    static bool Overridden(Element e)
    {
        var plain = new OverrideGraphicSettings();
        var settings = typeof(OverrideGraphicSettings).GetProperties();
        bool Set(object? now, object? usual) => now is Color color ? color.IsValid : !Equals(now, usual);
        return new FilteredElementCollector(e.Document).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.AreGraphicsOverridesAllowed())
            .Any(v => e.IsHidden(v) || v.GetElementOverrides(e.Id) is var now && settings.Any(s => Set(s.GetValue(now), s.GetValue(plain))));
    }

    static bool Takes(Parameter p, object value)
    {
        try { return p.Take(value); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }
}

/// <summary>
/// A part that can only be made anew while the element it belongs to changes. The new one stands for the old one in all that is
/// known of it, has all that the old one was told, and is not called deleted.
/// </summary>
sealed class Heir
{
    readonly (Work Work, Known Was, string Uid, ElementKind? Kind, Extras Extras) old;

    /// <param name="kind">Null when whoever makes it anew answers for its shape and place, see <see cref="Extras"/>.</param>
    /// <param name="why">For the refusal when something that only a person could have done would be lost: why it has to be made anew.</param>
    public Heir(Work work, Element part, ElementKind? kind, Args a, string why)
    {
        old = (work, work.Look(part), part.UniqueId, kind, new Extras(part, kind));
        if (!a.OverHand && old.Extras.Loses.Count > 0)
            throw new Refusal("changed_by_hand", $"{why}, and what a person did with it will be lost: {string.Join(", ", old.Extras.Loses)}. Ask the user; with their permission: over_hand_changes", a.At);
    }

    /// <summary>Tells how it is made anew: what did not go over, in words, or nothing.</summary>
    public string Take(Element made)
    {
        var lost = old.Extras.Put(made, old.Kind, new Dictionary<ElementId, ElementId>());
        old.Work.Swap(old.Was, old.Uid, made);
        return lost.Count > 0 ? $". Not carried over from the old one: {string.Join(", ", lost)}" : "";
    }
}
