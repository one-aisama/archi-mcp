using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>The arrow of the way up and the numbers of the steps of a stair on a view.</summary>
sealed class MarkStairs : EditCommand
{
    static readonly (string Key, StairsNumberSystemReferenceOption Option)[] Where =
    [
        ("center", StairsNumberSystemReferenceOption.Center), ("left", StairsNumberSystemReferenceOption.Left), ("right", StairsNumberSystemReferenceOption.Right),
        ("left_quarter", StairsNumberSystemReferenceOption.LeftQuarter), ("right_quarter", StairsNumberSystemReferenceOption.RightQuarter),
    ];

    public override string Name => "stair.marks";
    public override string Group => "annotation";
    public override string Title => "Stair up arrow and tread numbers on a view. A repeated request adds what is missing and changes only what is named";
    public override string Synonyms => "number the treads, number the steps, "
        + "label treads, direction of travel up, arrow on stair, stair path, tread numbers, stair walkline, mark the way up, stair up arrow, "
        + "label a stair, up and down on a stair";
    public override Field[] Fields =>
    [
        Field.Ref<Stairs>("stairs", "Stair"), Field.Ref<View>("view", "Floor plan (for numbers, an elevation too)", v => v is View { IsTemplate: false }),
        new("arrow", Kind.Bool, "Up arrow, exists only on a plan. If not given, placed on a plan; false: without it, an existing one is removed") { Optional = true },
        new("numbers", Kind.Choice, "Tread numbers: where across the run width, or none: without numbers, existing ones are removed. If not given, new ones in the center, existing ones stay in place") { Options = [.. Where.Keys(), "none"], Optional = true },
        new("up_text", Kind.Text, "Caption at the start of the arrow, for example 'Up'") { Optional = true },
        new("down_text", Kind.Text, "'Down' caption, on the plan of the upper floor") { Optional = true },
        Field.Ref<StairsPathType>("path_type", "Arrow type; without it, the first in the project, for an existing one the previous") with { Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var stairs = work.Get<Stairs>(a, "stairs");
        var view = work.Get<View>(a, "view");
        var (arrow, numbers) = (a.Flag("arrow", view is ViewPlan), a.TextOr("numbers"));
        if (arrow && view is not ViewPlan) throw new Refusal("not_supported", "Revit places the arrow only on a plan: on an elevation, without arrow", a.Where("arrow"));
        if (!arrow && new[] { "up_text", "down_text", "path_type" }.FirstOrDefault(a.Has) is { } idle) throw new Refusal("bad_args", "This belongs to the arrow, and there is no arrow here: remove the field or set arrow=true", a.Where(idle));
        var path = Every<StairsPath>(doc).FirstOrDefault(p => p.OwnerViewId == view.Id && p.StairsId.HostElementId == stairs.Id);
        var runs = stairs.GetStairsRuns().Select(doc.GetElement).Cast<StairsRun>().ToList();
        var there = Every<NumberSystem>(doc).Where(n => n.OwnerViewId == view.Id && runs.Any(r => r.Id == n.NumberedElementId.HostElementId)).ToList();
        var option = numbers is null or "none" ? StairsNumberSystemReferenceOption.Center : Where.Of(numbers);

        string Line(Reference r) => r.ConvertToStableRepresentation(doc);
        bool Stands(NumberSystem n) => Line(n.GetReferencePick()) == Line(((StairsRun)doc.GetElement(n.NumberedElementId.HostElementId)).GetNumberSystemReference(option));
        var missing = numbers == "none" ? [] : runs.Where(r => there.All(n => n.NumberedElementId.HostElementId != r.Id)).ToList();
        var aside = numbers is null or "none" ? [] : there.Where(n => !Stands(n)).ToList();
        List<Element> spare = [.. numbers == "none" ? there : [], .. !arrow && path is not null ? new[] { path } : []];
        // Once they are deleted, not even that can be asked of them.
        var spareIds = spare.Select(e => e.Id).ToList();
        var type = a.Has("path_type") ? work.Get<StairsPathType>(a, "path_type").Id : null;
        var write = new (string Field, Func<StairsPath, string> Read, Action<StairsPath, string> Write)[]
        {
            ("up_text", p => p.UpText, (p, t) => p.UpText = t), ("down_text", p => p.DownText, (p, t) => p.DownText = t),
        }.Where(x => a.Has(x.Field) && (path is null || x.Read(path) != a.Text(x.Field))).ToList();
        var retype = path is not null && type is not null && path.GetTypeId() != type;

        var touched = aside.Concat(spare).Concat(path is not null && (write.Count > 0 || retype) ? [path] : []).ToList();
        foreach (var e in touched) Guard(work, e, a, a.Where("stairs"));
        foreach (var e in touched) edit.Outcome.Own.Add(e.Id);
        var already = touched.Count == 0 && missing.Count == 0 && !(arrow && path is null);
        var made = new List<ElementId>();
        if (!already)
        {
            edit.Do(Title, () =>
            {
                try
                {
                    if (spare.Count > 0) doc.Delete(spareIds);
                    if (arrow && path is null)
                    {
                        path = StairsPath.Create(doc, new LinkElementId(stairs.Id), type ?? new FilteredElementCollector(doc).OfClass(typeof(StairsPathType)).FirstElementId(), view.Id);
                        made.Add(path.Id);
                    }
                    if (retype) path!.ChangeTypeId(type!);
                    foreach (var x in write) x.Write(path!, a.Text(x.Field));
                    foreach (var n in aside) n.SetReferencePick(((StairsRun)doc.GetElement(n.NumberedElementId.HostElementId)).GetNumberSystemReference(option));
                    foreach (var run in missing)
                        made.Add(NumberSystem.Create(doc, view.Id, new LinkElementId(run.Id), option, new LinkElementId(stairs.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM).AsElementId())).Id);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("not_supported", $"Revit does not place this on this view: is the stair visible on it? {x.Message}", a.Where("view")); }
            });
            foreach (var id in made) edit.Adopt(doc.GetElement(id));
        }
        foreach (var id in spareIds)
        {
            edit.Outcome.Gone.Add(id);
            edit.Prove(id, "what was removed from the stair", now => { if (now is not null) throw Mismatch($"Annotation of stair '{work.Words(stairs)}'", a.Where("stairs"), "absent", "present"); });
        }
        foreach (var id in made)
            edit.Prove(id, "stair annotation", now =>
            {
                if (now is null) throw Mismatch($"Annotation of stair '{work.Words(stairs)}'", a.Where("stairs"), "present", "absent");
            });
        foreach (var n in aside)
            edit.Prove(n.Id, "place of the numbers", now =>
            {
                if (now is not NumberSystem s || !Stands(s)) throw Mismatch("Place of the tread numbers", a.Where("numbers"), numbers, "different");
            });
        if (type is not null)
            edit.Prove(path!.Id, "arrow type", now =>
            {
                if (now?.GetTypeId() != type) throw Mismatch("Arrow type", a.Where("path_type"), a.Text("path_type"), "different");
            });
        foreach (var x in write)
        {
            var wanted = a.Text(x.Field);
            edit.Prove(path!.Id, x.Field, now =>
            {
                var got = now is StairsPath p ? x.Read(p) : null;
                if (got != wanted) throw Mismatch("Arrow caption", a.Where(x.Field), wanted, got);
            });
        }
        edit.Row(new JsonObject
        {
            ["stairs"] = work.NameOf(stairs), ["arrow"] = arrow ? path?.UniqueId : null, ["runs_numbered"] = numbers == "none" ? 0 : runs.Count,
            ["added"] = made.Count, ["changed"] = touched.Count - spare.Count, ["removed"] = spare.Count, ["already"] = already,
        });
    }

    static IEnumerable<T> Every<T>(Document doc) where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().ToList();
}
