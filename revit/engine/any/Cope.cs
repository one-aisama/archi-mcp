using System;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Coping: the end of a steel beam or column is cut to the shape of its neighbour, with the gap the beam has as a parameter.</summary>
abstract class CopingCommand : PairCommand
{
    protected FamilyInstance Steel(Edit edit, Args from)
    {
        var e = Editable(edit, from);
        return e is FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns } i ? i
            : throw new Refusal("bad_args", $"'{edit.Work.Words(e)}' is not a beam or a structural column", from.Where("element"));
    }
}

sealed class CopeElement : CopingCommand
{
    static bool Apart(Element a, Element b)
    {
        var (first, second, near) = (a.get_BoundingBox(null), b.get_BoundingBox(null), 100.0.Ft());
        return first is null || second is null || Enumerable.Range(0, 3).Any(i => first.Min[i] > second.Max[i] + near || second.Min[i] > first.Max[i] + near);
    }

    public override string Name => "beam.cope";
    public override string Group => "structures";
    public override string Title => "Coping: trim a steel beam or column to the shape of its neighbors (with)";
    public override string Synonyms => "trim a beam, cut in a beam, beam connection, join a beam to a column, cut a beam corner, notch beam";
    public override Field[] Fields => [One, With with { Optional = false, Title = "By which elements to trim" }, OverHand];

    protected override void Apply(Edit edit)
    {
        var beam = Steel(edit, edit.Args);
        foreach (var item in edit.Args.List("with"))
        {
            if (Any(edit, item) is not FamilyInstance cutter || cutter.Id == beam.Id) throw new Refusal("bad_args", "Trimming is done by another beam or column", item.Where("element"));
            if (beam.GetCopingIds().Contains(cutter.Id)) continue;
            var words = $"'{edit.Work.Words(beam)}' by '{edit.Work.Words(cutter)}'";
            // Revit copes by a beam anywhere in the model and only warns that nothing was cut.
            if (Apart(beam, cutter)) throw new Refusal("revit_refused", $"'{edit.Work.Words(cutter)}' stands away from '{edit.Work.Words(beam)}': there is nothing to trim. Name the neighbor that it runs into", item.Where("element"));
            var was = Volume(beam);
            edit.Do(Title, () =>
            {
                try
                {
                    if (!beam.AddCoping(cutter)) throw new Refusal("revit_refused", $"Revit does not trim {words}: only steel ones have coping", item.Where("element"));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("revit_refused", $"Revit does not trim {words}: {x.Message}", item.Where("element")); }
            });
            Row(edit, beam, cutter, "coped", cutter);
            // Close by but clear of it, as behind the gap of a join: the coping stands and works when they meet.
            if (Math.Abs(was - Volume(beam)) < 1e-6) edit.Work.Say($"The coping '{words}' is placed but cuts nothing now: there is a gap between them (reduce start_cutback_mm or end_cutback_mm if a cut is needed)");
            Stays(edit, beam, cutter, "coping", (a, b) => ((FamilyInstance)a).GetCopingIds().Contains(b.Id));
        }
    }
}

sealed class UncopeElement : CopingCommand
{
    public override string Name => "beam.uncope";
    public override string Group => "structures";
    public override string Title => "Remove coping: by those named in with or (without the field) all";
    public override string Synonyms => "give the beam its whole end back, remove coping, uncope beam, remove beam notch, undo trim";
    public override Field[] Fields => [One, With with { Title = "By which elements it was trimmed" }, OverHand];

    protected override void Apply(Edit edit)
    {
        var beam = Steel(edit, edit.Args);
        var cutters = edit.Args.Has("with") ? edit.Args.List("with").Select(a => Any(edit, a)).ToList() : beam.GetCopingIds().Select(edit.Doc.GetElement).ToList();
        foreach (var cutter in cutters.OfType<FamilyInstance>().Where(c => beam.GetCopingIds().Contains(c.Id)).ToList())
        {
            edit.Do(Title, () => beam.RemoveCoping(cutter));
            Row(edit, beam, cutter, "uncoped");
            Stays(edit, beam, cutter, "coping removal", (a, b) => !((FamilyInstance)a).GetCopingIds().Contains(b.Id));
        }
    }
}
