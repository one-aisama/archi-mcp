using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Parts: the layers of a wall or a slab as elements of their own, cut further into portions of work.</summary>
abstract class PartsCommand : EditCommand
{
    public override string Group => "assemblies";

    /// <summary>The parts of an element that are not cut any further.</summary>
    protected static List<Autodesk.Revit.DB.Part> Leaves(Document doc, ElementId of) => PartUtils.GetAssociatedParts(doc, of, true, true)
        .Where(i => !PartUtils.HasAssociatedParts(doc, i)).Select(doc.GetElement).OfType<Autodesk.Revit.DB.Part>().OrderBy(p => p.Id.Value).ToList();

    protected static JsonArray Describe(IEnumerable<Autodesk.Revit.DB.Part> parts) => new(parts.Select(p =>
    {
        var row = new JsonObject { ["uid"] = p.UniqueId };
        if (p.get_Parameter(BuiltInParameter.DPART_MATERIAL_ID_PARAM)?.AsElementId() is { } m && p.Document.GetElement(m) is Material material) row["material"] = material.Name;
        if (p.get_Parameter(BuiltInParameter.DPART_VOLUME_COMPUTED) is { HasValue: true } v) row["volume_m3"] = Math.Round(UnitUtils.ConvertFromInternalUnits(v.AsDouble(), UnitTypeId.CubicMeters), 4);
        return (JsonNode)row;
    }).ToArray());
}

sealed class CreateParts : PartsCommand
{
    public override string Name => "parts.create";
    public override string Title => "Divide walls, slabs and roofs into parts by layers";
    public override string Synonyms => "show layers separately, split wall into layers, parts, create parts, layer by layer";
    public override Field[] Fields => [Many, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var listed = a.List("elements").Select(x => Any(edit, x)).DistinctBy(e => e.Id).ToList();
        if (listed.Count == 0) throw new Refusal("bad_args", "No element is named", a.Where("elements"));
        var fresh = listed.Where(e => !PartUtils.HasAssociatedParts(doc, e.Id)).ToList();
        if (fresh.Count > 0)
        {
            foreach (var e in fresh)
            {
                if (!PartUtils.AreElementsValidForCreateParts(doc, [e.Id])) throw new Refusal("not_supported", $"'{work.Words(e)}' cannot be divided into parts", a.Where("elements"));
                Guard(work, e, a, a.Where("elements"));
                edit.Outcome.Own.Add(e.Id);
            }
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                PartUtils.CreateParts(doc, fresh.Select(e => e.Id).ToList());
                doc.Regenerate();
                foreach (var e in work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null).ToList()) work.Stage.Put(e);
            });
            foreach (var part in fresh.SelectMany(e => Leaves(doc, e.Id))) edit.Adopt(part);
        }
        foreach (var e in listed)
        {
            var (id, words) = (e.Id, work.Words(e));
            edit.Prove(id, "parts", now =>
            {
                if (now is null || !PartUtils.HasAssociatedParts(now.Document, id)) throw Mismatch($"Parts of '{words}'", a.At, "present", "absent");
            });
            edit.Row(new JsonObject { ["element"] = work.NameOf(e), ["parts"] = Describe(Leaves(doc, id)), ["already"] = !fresh.Contains(e) });
        }
    }
}

sealed class DivideParts : PartsCommand
{
    public override string Name => "parts.divide";
    public override string Title => "Divide the parts of an element into pour sections by levels, grid lines or reference planes";
    public override string Synonyms => "pour sections, divide wall into sections, concrete pour segments, divide parts, pour breaks, panel joints, splitting into panels, construction joints";
    public override Field[] Fields => [One, new("by", Kind.List, "What to cut with: levels, grid lines, reference planes") { Item = [One] }, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var element = Any(edit, a);
        var by = a.List("by").Select(x =>
        {
            var asked = x.Text("element");
            return work.Find(asked, typeof(Level)) ?? work.Find(asked, typeof(Grid)) ?? work.Find(asked, typeof(ReferencePlane))
                ?? (Any(edit, x) is var other and (Level or Grid or ReferencePlane) ? other : throw new Refusal("bad_args", $"'{asked}' is not a level, a grid line or a reference plane", x.Where("element")));
        }).Select(e => e.Id).ToList();
        if (by.Count == 0) throw new Refusal("bad_args", "It is not said what to cut with", a.Where("by"));
        if (!PartUtils.HasAssociatedParts(doc, element.Id)) throw new Refusal("not_found", $"'{work.Words(element)}' has no parts: parts.create first", a.Where("element"));
        var parts = Leaves(doc, element.Id);
        var done = parts.SelectMany(p => PartUtils.GetSplittingElements(doc, p.Id)).ToHashSet();
        var cut = by.Where(i => !done.Contains(i)).ToList();
        if (cut.Count > 0)
        {
            Guard(work, element, a, a.Where("element"));
            var ids = parts.Select(p => p.Id).ToList();
            foreach (var i in ids.Append(element.Id)) edit.Outcome.Own.Add(i);
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                // Revit asks for a work plane even when no lines are drawn on it.
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                if (PartUtils.DivideParts(doc, ids, cut, [], plane.Id) is null)
                    throw new Refusal("revit_refused", "Nothing was cut: the named levels, grid lines or planes do not pass through the parts", a.Where("by"));
                doc.Regenerate();
                foreach (var e in work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null).ToList()) work.Stage.Put(e);
            });
            foreach (var part in Leaves(doc, element.Id)) edit.Adopt(part);
        }
        var after = Leaves(doc, element.Id);
        var count = after.Count;
        edit.Prove(element.Id, "pour sections", now =>
        {
            var got = now is null ? 0 : Leaves(now.Document, now.Id).Count;
            if (got != count || cut.Count > 0 && got <= parts.Count) throw Mismatch($"Pour sections of '{work.Words(element)}'", a.At, cut.Count > 0 ? $"more than {parts.Count}" : count, got);
        });
        edit.Row(new JsonObject { ["element"] = work.NameOf(element), ["parts"] = Describe(after), ["already"] = cut.Count == 0 });
    }
}
