using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Groups of model elements. Revit edits a group in place only by hand, so its make-up is changed by grouping anew.</summary>
abstract class GroupCommand : EditCommand
{
    public override string Group => "assemblies";

    protected static List<Autodesk.Revit.DB.Group> Instances(Document doc, ElementId type) =>
        new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Group)).Cast<Autodesk.Revit.DB.Group>().Where(g => g.GroupType.Id == type).ToList();

    protected static void ValidName(string name, string at)
    {
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", at);
    }

    protected static List<Element> Listed(Edit edit, string field) => edit.Args.List(field).Select(x => Any(edit, x)).DistinctBy(e => e.Id).ToList();

    /// <summary>What a person sees there besides the named elements and what hangs on them.</summary>
    public static List<string> Besides(Work work, ICollection<ElementId> named, IEnumerable<ElementId> inside)
    {
        var (doc, things) = (work.Doc, new Things(work));
        var known = named.SelectMany(i => doc.GetElement(i).GetDependentElements(null)).Concat(named).ToHashSet();
        return inside.Where(i => !known.Contains(i)).Select(doc.GetElement).Where(things.Has).Select(work.Words).ToList();
    }

    protected static void Free(Work work, IEnumerable<Element> elements, ElementId except, string at)
    {
        if (elements.FirstOrDefault(e => e.GroupId != ElementId.InvalidElementId && e.GroupId != except) is { } held)
            throw new Refusal("not_supported", $"'{work.Words(held)}' is already in group '{work.Doc.GetElement(held.GroupId).Name}'", at);
    }

    /// <summary>Names of the doors, windows and openings that stand in walls of the group and are not in it, or nothing.</summary>
    public static string? LeftOut(Work work, IEnumerable<ElementId> members)
    {
        var inside = members.ToHashSet();
        var left = inside.Select(work.Doc.GetElement).OfType<HostObject>().SelectMany(h => h.FindInserts(true, false, true, true)).Distinct().Where(i => !inside.Contains(i)).Select(work.Doc.GetElement).Select(work.Words).ToList();
        return left.Count == 0 ? null : string.Join("; ", left.Take(10)) + (left.Count > 10 ? $" and {left.Count - 10} more" : "");
    }

    /// <summary>What the batch is left with: the group of this name and these members in it.</summary>
    protected static void Result(Edit edit, Autodesk.Revit.DB.Group group, IReadOnlyCollection<ElementId> members, bool already)
    {
        var (name, at) = (group.GroupType.Name, edit.Args.At);
        edit.Prove(group.Id, "group", now =>
        {
            var inside = now is Autodesk.Revit.DB.Group g ? g.GetMemberIds().ToHashSet() : [];
            if ((now as Autodesk.Revit.DB.Group)?.GroupType.Name != name || !members.All(inside.Contains)) throw Mismatch($"Group '{name}'", at, members.Count, inside.Count);
        });
        var all = Instances(edit.Doc, group.GroupType.Id);
        edit.Row(new JsonObject { ["group"] = group.UniqueId, ["name"] = name, ["members"] = group.GetMemberIds().Count, ["copies"] = all.Count, ["already"] = already });
        if (LeftOut(edit.Work, all.SelectMany(g => g.GetMemberIds())) is { } left)
            edit.Work.Say($"These stand in walls of group '{name}' but are not part of it: {left}. Its copies do not have them; if needed, add them to the group (group.change, add)");
    }
}

sealed class CreateGroup : GroupCommand
{
    public override string Name => "group.create";
    public override string Title => "Group elements";
    public override string Synonyms => "group, make a group, block, typical bathroom unit, typical apartment, save a furniture set, identical bathrooms, repeating apartment, "
        + "typical unit";
    public override Field[] Fields => [Many, new("name", Kind.Text, "Group name"), OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var name = a.Text("name");
        ValidName(name, a.Where("name"));
        var listed = Listed(edit, "elements");
        if (listed.Count == 0) throw new Refusal("bad_args", "No element is named", a.Where("elements"));
        var ids = listed.Select(e => e.Id).ToList();
        var type = new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Cast<GroupType>().FirstOrDefault(t => Work.Same(t.Name, name));
        var all = type is null ? [] : Instances(doc, type.Id);
        var group = all.FirstOrDefault(g => ids.All(g.GetMemberIds().Contains));
        if (type is not null && group is null)
            throw new Refusal("exists_different", all.Count == 0 ? $"Group '{name}' is in the file but is not placed in the model: place it with group.place or name the new one differently" : $"Group '{name}' already exists, and its contents differ", a.Where("name"));
        if (group is not null && Besides(work, ids, group.GetMemberIds()) is { Count: > 0 } more)
            throw new Refusal("exists_different", $"Group '{name}' with these elements already exists, but it also contains: {string.Join("; ", more.Take(10))}. group.change (remove) removes them; give another group another name", a.Where("elements"));
        var already = group is not null;
        if (group is null)
        {
            var members = Editables(edit);
            Free(work, members, ElementId.InvalidElementId, a.Where("elements"));
            edit.Do(Title, () =>
            {
                group = doc.Create.NewGroup(ids);
                group.GroupType.Name = name;
            });
            edit.Adopt(group!);
        }
        Result(edit, group!, ids, already);
    }
}

sealed class PlaceGroup : GroupCommand
{
    public override string Name => "group.place";
    public override string Title => "Place one more copy of a model group at a point, or of a detail group in a view";
    public override string Synonyms => "insert group, place group";
    /// <summary>Revit makes the members in the phase of the view in front. When this file has no such phase, the copy comes out empty, without a refusal.</summary>
    public override bool OnScreen(Document doc) => !Stage.Known(doc);
    public override Field[] Fields =>
    [
        new("group", Kind.Text, "Group name or uid of its type"),
        Field.Numbers("at_mm", 3, "Where the group point goes [x, y, z], mm. revit_read: find with geometry shows where an existing copy is. For a detail group: [x, y, 0] in view view"),
        Field.Ref<View>("view", "View for a detail group", v => v is View { IsTemplate: false }) with { Optional = true },
        new("angle_deg", Kind.Number, "Rotate the copy around this point, degrees counterclockwise") { Optional = true, Min = -360, Max = 360 },
        new("new_id", Kind.Text, "Id of the copy in the project") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var type = work.Find(a.Text("group"), typeof(GroupType), at: a.Where("group")) as GroupType ?? throw new Refusal("not_found", $"Group '{a.Text("group")}' is not in the model", a.Where("group"));
        var detail = type.Category?.BuiltInCategory == BuiltInCategory.OST_IOSDetailGroups;
        if (detail != a.Has("view")) throw new Refusal("bad_args", detail ? "This is a detail group: name view, the view to place it in" : "A model group stands in the model, not in a view: remove view", a.Where("view"));
        var view = detail ? Flat.View(work, a) : null;
        var (at, id) = (a.Point3("at_mm"), a.TextOr("new_id"));
        if (view is not null) at = Flat.At(view, (a.Numbers("at_mm")[0], a.Numbers("at_mm")[1]));
        bool There(Element? e) => e is Autodesk.Revit.DB.Group g && g.GroupType.Id == type.Id && g.Location is LocationPoint p
            && (view is null ? Place.Near(p.Point, at) : g.OwnerViewId == view.Id && Flat.Near(view, p.Point, at));
        Autodesk.Revit.DB.Group Put(ElementId besides)
        {
            var made = view is null ? doc.Create.PlaceGroup(at, type) : CopyToView(doc, type, view, at, besides);
            if (a.Has("angle_deg")) ElementTransformUtils.RotateElement(doc, made.Id, Line.CreateBound(at, at + (view?.ViewDirection ?? XYZ.BasisZ)), a.Number("angle_deg") * Math.PI / 180);
            doc.Regenerate();
            return made;
        }
        // Revit does not tell how a group is turned. So another one is put there for a moment as asked, and their members, which come in the same order, are compared.
        bool Alike(Autodesk.Revit.DB.Group standing) => work.Transact.Glance(Title, () =>
        {
            var (here, there) = (standing.GetMemberIds(), Put(standing.Id).GetMemberIds());
            // A person may have left something out of this copy: then the order tells nothing.
            return here.Count != there.Count || here.Zip(there, (x, y) => Same(doc.GetElement(x), doc.GetElement(y))).All(same => same);
        });
        static bool Same(Element x, Element y) => Place.Same(Place.Points(x), Place.Points(y)) && ((Facts.Angle(x), Facts.Angle(y)) is not (double one, double other) || Math.Abs(Math.IEEERemainder(one - other, 360)) <= 0.001);

        var numbered = id is null ? null : work.ById(id);
        if (numbered is not null && !There(numbered)) throw new Refusal("exists_different", $"Id '{id}' is already taken by another element", a.Where("new_id"));
        var group = numbered as Autodesk.Revit.DB.Group ?? Instances(doc, type.Id).FirstOrDefault(g => There(g));
        var already = group is not null;
        if (group is not null)
        {
            if (!Alike(group)) throw new Refusal("exists_different", $"A copy of group '{type.Name}' already stands at this point but is rotated differently. If another angle is needed, delete it (element.delete, {work.NameOf(group)}) and place it again", a.Where("angle_deg"));
            if (id is not null && work.IdOf(group) is { } other && other != id) throw new Refusal("exists_different", $"A copy of this group already stands at this place under id '{other}': refer to it", a.Where("new_id"));
            if (id is not null && work.IdOf(group) is null)
            {
                work.Number(group, id);
                work.Say($"A copy without an id was already here, now it is '{id}'");
            }
        }
        else
        {
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                group = Put(ElementId.InvalidElementId);
                foreach (var e in work.Watch.Added.Except(before).Select(doc.GetElement).Where(e => e is not null).ToList()) work.Stage.Put(e);
            });
            edit.Adopt(group!, id);
            // Its members are Archi's work as well: otherwise removing the copy would be removing the work of a person.
            foreach (var member in group!.GetMemberIds().Select(doc.GetElement)) edit.Adopt(member);
        }
        edit.Prove(group!.Id, "group copy", now =>
        {
            if (!There(now)) throw Mismatch($"Copy of group '{type.Name}'", a.Where("at_mm"), Facts.Mm(at), (now?.Location as LocationPoint)?.Point is { } p ? Facts.Mm(p) : null);
        });
        Result(edit, group!, group!.GetMemberIds().ToList(), already);
    }

    /// <summary>Revit places a detail group only where the person looks: an instance is copied to the view instead.</summary>
    /// <param name="besides">Better not to be copied: the one that the copy is compared with.</param>
    static Autodesk.Revit.DB.Group CopyToView(Document doc, GroupType type, View view, XYZ at, ElementId besides)
    {
        var source = Instances(doc, type.Id).OrderBy(g => g.Id == besides).ThenByDescending(g => g.OwnerViewId == view.Id).FirstOrDefault()
            ?? throw new Refusal("not_found", $"Group '{type.Name}' has no copy to repeat from", "group");
        var from = (View)doc.GetElement(source.OwnerViewId);
        var ids = from.Id == view.Id ? ElementTransformUtils.CopyElement(doc, source.Id, XYZ.BasisX * 10)
            : ElementTransformUtils.CopyElements(from, [source.Id], view, Transform.Identity, new CopyPasteOptions());
        doc.Regenerate();
        var made = ids.Select(doc.GetElement).OfType<Autodesk.Revit.DB.Group>().Single();
        var move = at - ((LocationPoint)made.Location).Point;
        ElementTransformUtils.MoveElement(doc, made.Id, move - view.ViewDirection * move.DotProduct(view.ViewDirection));
        return made;
    }
}

sealed class ChangeGroup : GroupCommand
{
    public override string Name => "group.change";
    public override string Title => "Change a group: rename, add or remove elements";
    public override string Synonyms => "rename group, add to group, remove from group";
    public override Field[] Fields =>
    [
        new("group", Kind.Text, "Group copy: id in the project, uid or Revit element id"),
        new("name", Kind.Text, "New name. Required when the members change and the group has other copies: they stay as they were") { Optional = true },
        new("add", Kind.List, "Add elements") { Optional = true, Item = [One] },
        new("remove", Kind.List, "Remove elements from the group") { Optional = true, Item = [One] },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var group = work.Find(a.Text("group"), typeof(Element)) as Autodesk.Revit.DB.Group
            ?? (long.TryParse(a.Text("group"), out var number) ? doc.GetElement(new ElementId(number)) as Autodesk.Revit.DB.Group : null)
            ?? throw new Refusal("not_found", $"Group copy '{a.Text("group")}' is not in the model", a.Where("group"));
        var name = a.TextOr("name");
        if (name is not null) ValidName(name, a.Where("name"));
        var (add, remove) = (Listed(edit, "add"), Listed(edit, "remove"));
        var was = group.GetMemberIds().ToList();
        var adding = add.Where(e => !was.Contains(e.Id)).ToList();
        var removing = remove.Where(e => was.Contains(e.Id)).Select(e => e.Id).ToHashSet();
        var remade = adding.Count > 0 || removing.Count > 0;
        var renamed = name is not null && group.GroupType.Name != name;
        var members = was.Where(i => !removing.Contains(i)).Concat(adding.Select(e => e.Id)).ToList();
        if (remade || renamed)
        {
            Guard(work, group, a, a.Where("group"));
            var old = group.GroupType;
            var others = Instances(doc, old.Id).Count - 1;
            if (remade && others > 0 && !renamed) throw new Refusal("bad_args", $"Group '{old.Name}' has other copies: {others}. Name name: the changed one becomes a new type, the rest stay as they were", a.Where("name"));
            foreach (var e in adding) Guard(work, e, a, a.Where("add"));
            Free(work, adding, group.Id, a.Where("add"));
            if (members.Count == 0) throw new Refusal("bad_args", "Nothing would remain in the group: take it apart with group.ungroup", a.Where("remove"));
            if (renamed && new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Any(t => t.Id != old.Id && Work.Same(t.Name, name!)))
                throw new Refusal("exists_different", $"Group '{name}' already exists", a.Where("name"));
            var (keep, gone, id, spare) = (old.Name, group.Id, work.IdOf(group), (string?)null);
            edit.Outcome.Own.Add(group.Id);
            foreach (var i in members.Concat(removing)) edit.Outcome.Own.Add(i);
            if (!remade) edit.Do(Title, () => old.Name = name!);
            else
            {
                edit.Do(Title, () =>
                {
                    group.UngroupMembers();
                    // The type left without copies is kept, under another name when the new one takes its own: deleting it took other elements of the model along.
                    if (others == 0) spare = renamed ? keep : old.Name = Spare(doc, keep);
                    group = doc.Create.NewGroup(members);
                    group.GroupType.Name = name ?? keep;
                });
                edit.Outcome.Gone.Add(gone);
                edit.Outcome.Replaced[gone] = group.Id;
            }
            edit.Adopt(group, id);
            if (spare is not null) work.Say($"The previous members remain in the group list under the name '{spare}', it has no copies in the model");
        }
        Result(edit, group, members, !remade && !renamed);
    }

    static string Spare(Document doc, string name)
    {
        var taken = new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
            if (!taken.Contains($"{name} (previous members {n})")) return $"{name} (previous members {n})";
    }
}

sealed class Ungroup : GroupCommand
{
    public override string Name => "group.ungroup";
    public override string Title => "Ungroup a group copy: the elements remain";
    public override string Synonyms => "ungroup";
    public override Field[] Fields => [new("group", Kind.Text, "Group copy: id in the project, uid or Revit element id"), OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var group = work.Find(a.Text("group"), typeof(Element)) as Autodesk.Revit.DB.Group
            ?? (long.TryParse(a.Text("group"), out var number) ? doc.GetElement(new ElementId(number)) as Autodesk.Revit.DB.Group : null)
            ?? throw new Refusal("not_found", $"Group copy '{a.Text("group")}' is not in the model", a.Where("group"));
        Guard(work, group, a, a.Where("group"));
        var (gone, name) = (group.Id, group.GroupType.Name);
        ICollection<ElementId> members = [];
        edit.Outcome.Own.Add(gone);
        foreach (var i in group.GetMemberIds()) edit.Outcome.Own.Add(i);
        edit.Do(Title, () => members = group.UngroupMembers());
        edit.Outcome.Gone.Add(gone);
        edit.Prove(gone, "ungrouping", now =>
        {
            if (now is not null) throw Mismatch($"Group '{name}'", a.At, "disassembled", "still in place");
        });
        edit.Row(new JsonObject { ["ungrouped"] = name, ["elements"] = new JsonArray(members.Select(i => (JsonNode)work.NameOf(doc.GetElement(i))).ToArray()) });
    }
}
