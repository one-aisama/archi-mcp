using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Commands on pairs of elements: one side is named, the other is named too or found by category among what touches it.</summary>
abstract class PairCommand : EditCommand
{
    protected static readonly Field With = new("with", Kind.List, "Second participants") { Optional = true, Item = [One] };
    protected static readonly Field Categories = new("with_categories", Kind.Texts, "Or all of these categories ('Walls', OST_Walls)") { Optional = true };

    /// <summary>Elements of the named categories whose box reaches the box of this one.</summary>
    static IEnumerable<Element> Near(Edit edit, Element e)
    {
        var ids = edit.Args.Texts("with_categories").SelectMany((c, i) => Terms.Categories(edit.Doc, c, $"{edit.Args.Where("with_categories")}[{i}]")).ToList();
        if (e.get_BoundingBox(null) is not { } box) return [];
        var reach = new XYZ(1, 1, 1) * 2.0.Ft();
        return new FilteredElementCollector(edit.Doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(ids))
            .WherePasses(new BoundingBoxIntersectsFilter(new Outline(box.Min - reach, box.Max + reach))).Where(x => x.Id != e.Id).ToList();
    }

    /// <summary>The named elements of the list "with", or null when categories are named instead.</summary>
    protected static List<Element>? Named(Edit edit)
    {
        if (edit.Args.Has("with") == edit.Args.Has("with_categories")) throw new Refusal("bad_args", "Name just one: with or with_categories", edit.Args.Where("with"));
        return edit.Args.Has("with") ? edit.Args.List("with").Select(a => Any(edit, a)).ToList() : null;
    }

    /// <summary>Every element of "elements" with every partner; partners found by category are only those that pass.</summary>
    protected static IEnumerable<(Element First, Element Second, bool Asked)> Pairs(Edit edit, List<Element>? named, Func<Element, Element, bool> fits)
    {
        HashSet<(ElementId, ElementId)> seen = [];
        var firsts = edit.Args.List("elements").Select(a => (At: a, Element: Any(edit, a))).ToList();
        foreach (var (at, first) in firsts)
            foreach (var second in named ?? Near(edit, first).Where(x => fits(first, x)).ToList())
            {
                if (first.Id == second.Id) throw new Refusal("bad_args", $"'{edit.Work.Words(first)}' is named on both sides", at.Where("element"));
                if (seen.Add((first.Id, second.Id)) && !seen.Contains((second.Id, first.Id))) yield return (first, second, named is not null);
            }
    }

    /// <summary>Both are about to change: what a person made or edited needs permission.</summary>
    protected static void Take(Edit edit, params Element[] both)
    {
        foreach (var e in both)
            if (edit.Outcome.Own.Add(e.Id)) Guard(edit.Work, e, edit.Args, edit.Args.At);
    }

    protected static double Volume(Element e) => Bodies.Of(e).Sum(s => s.Volume);
    protected static double Cubic(double feet) => Math.Round(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.CubicMeters), 6);

    /// <summary>Revit takes a cut that does not reach and only warns: the request was not done then.</summary>
    protected static void Reaching(Edit edit, Element target, Element cutter, params FailureDefinitionId[] warnings)
    {
        foreach (var warning in warnings)
            edit.Work.Transact.Refuses(warning, $"'{edit.Work.Words(cutter)}' does not reach '{edit.Work.Words(target)}': there is nothing to cut. Move them together or name another element", "with", target.Id, cutter.Id);
    }

    protected static void Row(Edit edit, Element first, Element second, string done, Element? cutter = null) =>
        edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(first), ["with"] = edit.Work.NameOf(second), ["done"] = done, ["cuts"] = cutter is null ? null : edit.Work.NameOf(cutter) });

    protected static void Stays(Edit edit, Element first, Element second, string what, Func<Element, Element, bool> holds)
    {
        var (doc, words, at) = (edit.Doc, $"'{edit.Work.Words(first)}' and '{edit.Work.Words(second)}'", edit.Args.At);
        // The proof of the later command replaces this one: the key is the pair, whichever of the two is named first.
        var straight = first.Id.Value < second.Id.Value;
        var (one, other) = straight ? (first, second) : (second, first);
        edit.Prove(one.Id, $"join with '{edit.Work.Words(other)}'{(Mark.IdOf(other) is null ? $", Revit element id {other.Id.Value}" : "")}", e =>
        {
            if (e is not null && doc.GetElement(other.Id) is { } partner && !(straight ? holds(e, partner) : holds(partner, e))) throw Mismatch($"{what}: {words}", at, what, "not so");
        });
    }
}

sealed class JoinElements : PairCommand
{
    public override string Name => "element.join";
    public override string Title => "Join solids (like 'Join Geometry'): each of elements with each of with, or with all touching ones from the categories";
    public override string Synonyms => "join geometry, join solids, merge geometry, walls with floors, attach geometry, "
        + "join wall to slab, line visible between walls, wall and slab joint, clean up intersection";
    public override Field[] Fields =>
    [
        Many, With, Categories,
        new("cuts", Kind.Choice, "Who cuts whom: elements: those named in elements, with: the second ones. Without the field: as Revit decides. In a frame to be reinforced, columns cut beams and slabs, beams cut slabs")
            { Options = ["elements", "with"], Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (doc, cuts, at, done) = (edit.Doc, edit.Args.TextOr("cuts"), edit.Args.At, 0);
        Refusal? passed = null;
        // What was only found by category is passed over and named; the rest of the request stands.
        void Pass(Element a, Element b, Refusal why)
        {
            passed = why;
            edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(a), ["with"] = edit.Work.NameOf(b), ["done"] = "skipped", ["why"] = why.Message });
        }
        string Both(Element a, Element b) => $"'{edit.Work.Words(a)}' and '{edit.Work.Words(b)}'";
        var bodies = new Dictionary<ElementId, List<Solid>>();
        List<Solid> Body(Element e) => bodies.TryGetValue(e.Id, out var found) ? found : bodies[e.Id] = Bodies.Of(e);
        bool Joined(Element a, Element b) => JoinGeometryUtils.AreElementsJoined(doc, a, b);
        bool Meet(Element a, Element b) => Joined(a, b) || Bodies.Touch(Body(a), Body(b));
        bool Cuts(Element a, Element b) => cuts is null || JoinGeometryUtils.IsCuttingElementInJoin(doc, a, b) == (cuts == "elements");
        bool Right(Element a, Element b) => Joined(a, b) && Cuts(a, b);
        void Join(Element a, Element b)
        {
            try
            {
                if (!Joined(a, b)) JoinGeometryUtils.JoinGeometry(doc, a, b);
                if (!Cuts(a, b)) JoinGeometryUtils.SwitchJoinOrder(doc, a, b);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("revit_refused", $"Revit does not join {Both(a, b)}: {x.Message}", at); }
        }

        var pairs = Pairs(edit, Named(edit), Meet).ToList();
        if (pairs.Count == 0) throw new Refusal("not_found", "None of the named ones touches elements of these categories", edit.Args.Where("with_categories"));
        // Lists are named whole, balconies with the walls all round: an element has to meet one of them, not every one.
        var strangers = pairs.Where(p => p.Asked && !Meet(p.First, p.Second)).ToList();
        pairs = pairs.Except(strangers).ToList();
        foreach (var (first, second, _) in strangers)
        {
            var why = new Refusal("revit_refused", $"{Both(first, second)} do not touch or intersect: there is nothing to join", at);
            if (!pairs.Any(p => p.First.Id == first.Id)) throw why;
            Pass(first, second, why);
        }
        var left = new List<(Element First, Element Second, bool Asked, bool Was)>();
        foreach (var (first, second, asked) in pairs)
        {
            if (Right(first, second)) { done++; continue; }
            // A slab digs in the ground instead: joined with it, it either keeps Revit from counting the pits or loses its own body.
            if ((first, second) is (Toposolid, Floor or RoofBase) or (Floor or RoofBase, Toposolid))
            {
                var (land, slab) = first is Toposolid ? (first, second) : (second, first);
                var why = new Refusal("not_supported", $"'{edit.Work.Words(slab)}' is not joined with terrain '{edit.Work.Words(land)}': after that Revit either cannot read the terrain cuts or leaves the element itself without a solid. terrain.excavate can cut it out of the terrain", edit.Args.At);
                if (asked) throw why;
                Pass(first, second, why);
                continue;
            }
            Take(edit, first, second);
            left.Add((first, second, asked, Joined(first, second)));
        }
        // Beams before columns. A slab with a balcony that columns have cut and beams not yet hangs together by the edges of the columns, and such a body Revit cannot cut any further.
        left = left.OrderBy(p => Joints.Rank(cuts == "elements" ? p.First : p.Second)).ToList();

        // At first all of them at once. One by one Revit counts the model anew after every pair, and between two pairs of one node it may meet a shape that it cannot make.
        var all = left;
        void Together() { foreach (var p in all) try { Join(p.First, p.Second); } catch (Refusal) { } }
        while (all.Count > 1)
        {
            try { edit.Do(Title, Together); break; }
            catch (Refusal) { }
            // What it names goes one by one, to know the reason; the others still go together.
            var (_, broken) = edit.Work.Transact.Learn<object?>(Title, at, () => { Together(); return null; });
            var clean = all.Where(p => !broken.Contains(p.First.Id) && !broken.Contains(p.Second.Id)).ToList();
            all = clean.Count < all.Count ? clean : [];
        }
        // Then one by one, and what did not go once more, when all the rest stands.
        for (var (round, rest) = (1, left); round <= 2 && rest.Count > 0; round++)
        {
            var again = new List<(Element First, Element Second, bool Asked, bool Was)>();
            foreach (var p in rest)
            {
                var (first, second, asked, _) = p;
                if (Right(first, second)) continue;
                // Nothing that was read of the bodies before a change may be used after it.
                bodies.Clear();
                // An earlier pair may have taken away all that the two had in common: a column stands on a slab, and the one under it goes through the slab now.
                if (!Meet(first, second)) continue;
                Refusal? why = null;
                try
                {
                    edit.Do(Title, () => Join(first, second));
                    if (!Joined(first, second)) why = new("revit_refused", $"Revit joined {Both(first, second)} and then unjoined them itself", at);
                }
                catch (Refusal r) { why = r; }
                if (why is null) continue;
                if (round == 1) again.Add(p);
                else if (asked) throw why;
                else Pass(first, second, why);
            }
            rest = again;
        }

        bodies.Clear();
        var made = new List<(Element Over, Element Under)>();
        foreach (var (first, second, asked, was) in left)
        {
            if (!Right(first, second))
            {
                if (asked && !Meet(first, second)) Pass(first, second, new("revit_refused", "After the other joins of this request they do not touch each other: there is nothing to join", at));
                continue;
            }
            done++;
            var over = JoinGeometryUtils.IsCuttingElementInJoin(doc, first, second) ? first : second;
            made.Add((over, over.Id == first.Id ? second : first));
            Row(edit, first, second, was ? "order" : "joined", over);
            Stays(edit, first, second, "join", (a, b) => Joined(a, b) ? Cuts(a, b) : !Bodies.Touch(Bodies.Of(a), Bodies.Of(b)));
        }
        if (done == 0) throw passed ?? new Refusal("revit_refused", "After joining they do not touch each other", at);
        var (mend, lost) = made.Count > 0 ? Joints.Loss(doc, made) : ([], 0);
        if (Cubic(lost) > 1e-4)
            edit.Work.Say($"The order of joins closed into a ring, and where three meet, none of them kept a solid: {Cubic(lost):0.####} m³ is lost. It is broken by "
                + string.Join("; ", mend.GroupBy(p => p.Under.Id).Select(g => $"element.join, elements — {Joints.Names(edit.Work, g.Select(p => p.Over))}, with — {Joints.Names(edit.Work, [g.First().Under])}, cuts — elements")));
    }
}

sealed class UnjoinElements : PairCommand
{
    public override string Name => "element.unjoin";
    public override string Title => "Unjoin solids: from the named ones, from the categories or (without them) from all joined";
    public override string Synonyms => "unjoin";
    public override Field[] Fields => [Many, With, Categories, OverHand];

    protected override void Apply(Edit edit)
    {
        var doc = edit.Doc;
        List<(Element, Element)> pairs;
        if (!edit.Args.Has("with") && !edit.Args.Has("with_categories"))
            pairs = edit.Args.List("elements").Select(a => Any(edit, a)).SelectMany(e => JoinGeometryUtils.GetJoinedElements(doc, e).Select(id => (e, doc.GetElement(id)))).ToList();
        else
            pairs = Pairs(edit, Named(edit), (a, b) => JoinGeometryUtils.AreElementsJoined(doc, a, b)).Select(p => (p.First, p.Second)).ToList();
        foreach (var (first, second) in pairs)
        {
            if (!JoinGeometryUtils.AreElementsJoined(doc, first, second)) continue;
            Take(edit, first, second);
            edit.Do(Title, () => JoinGeometryUtils.UnjoinGeometry(doc, first, second));
            Row(edit, first, second, "unjoined");
            Stays(edit, first, second, "unjoining", (a, b) => !JoinGeometryUtils.AreElementsJoined(doc, a, b));
        }
    }
}

/// <summary>
/// Revit cuts one element out of another in two ways besides joining: a family with loose voids cuts a host, and the solid
/// form of one family cuts the solid form of another.
/// </summary>
abstract class CutCommand : PairCommand
{
    protected static bool Voids(Element target, Element cutter) => InstanceVoidCutUtils.IsVoidInstanceCuttingElement(cutter) && InstanceVoidCutUtils.CanBeCutWithVoid(target);
    protected static bool Cut(Element target, Element cutter) =>
        InstanceVoidCutUtils.IsVoidInstanceCuttingElement(cutter) && InstanceVoidCutUtils.InstanceVoidCutExists(target, (FamilyInstance)cutter)
        || SolidSolidCutUtils.CutExistsBetweenElements(target, cutter, out var firstCuts) && !firstCuts;

}

sealed class CutElements : CutCommand
{
    public override string Name => "element.cut";
    public override string Title => "Cut: with the solids of with out of elements (families with voids, and cutting one solid with another)";
    public override string Synonyms => "subtract, subtract solid, cut geometry, cutting, void";
    public override Field[] Fields => [Many, With with { Optional = false, Title = "What to cut with" }, OverHand];

    protected override void Apply(Edit edit)
    {
        var (doc, cutters) = (edit.Doc, edit.Args.List("with").Select(a => Any(edit, a)).ToList());
        foreach (var (target, cutter, _) in Pairs(edit, cutters, (_, _) => true).ToList())
        {
            if (Cut(target, cutter)) continue;
            var names = $"'{edit.Work.Words(cutter)}' out of '{edit.Work.Words(target)}'";
            var voids = Voids(target, cutter);
            if (!voids && !SolidSolidCutUtils.CanElementCutElement(cutter, target, out var reason))
                throw new Refusal("revit_refused", $"Revit does not cut {names} this way ({reason}). Walls, floors and framing cut each other by joining: element.join with cuts", edit.Args.At);
            Take(edit, target, cutter);
            var was = Volume(target);
            edit.Do(Title, () =>
            {
                Reaching(edit, target, cutter, BuiltInFailures.CutFailures.CannotCutGeometry, BuiltInFailures.CutFailures.CannotCutGeometryWarn, BuiltInFailures.CutFailures.InstanceNotCuttingAnything);
                try
                {
                    if (voids) InstanceVoidCutUtils.AddInstanceVoidCut(doc, target, (FamilyInstance)cutter);
                    else SolidSolidCutUtils.AddCutBetweenSolids(doc, target, cutter);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("revit_refused", $"Revit does not cut {names}: {x.Message}", edit.Args.At); }
            });
            edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(target), ["with"] = edit.Work.NameOf(cutter), ["done"] = "cut", ["volume_m3_was"] = Cubic(was), ["volume_m3"] = Cubic(Volume(target)) });
            Stays(edit, target, cutter, "cut", Cut);
        }
    }
}

sealed class UncutElements : CutCommand
{
    public override string Name => "element.uncut";
    public override string Title => "Remove a cut: by those named in with or (without the field) by everything that cuts elements";
    public override string Synonyms => "restore what was cut";
    public override Field[] Fields => [Many, With with { Title = "What it was cut with" }, OverHand];

    protected override void Apply(Edit edit)
    {
        var doc = edit.Doc;
        List<(Element, Element)> pairs = edit.Args.Has("with")
            ? Pairs(edit, edit.Args.List("with").Select(a => Any(edit, a)).ToList(), (_, _) => true).Select(p => (p.First, p.Second)).ToList()
            : edit.Args.List("elements").Select(a => Any(edit, a)).SelectMany(e =>
                InstanceVoidCutUtils.GetCuttingVoidInstances(e).Concat(SolidSolidCutUtils.IsAllowedForSolidCut(e) ? SolidSolidCutUtils.GetCuttingSolids(e) : []).Select(id => (e, doc.GetElement(id)))).ToList();
        foreach (var (target, cutter) in pairs)
        {
            if (!Cut(target, cutter)) continue;
            Take(edit, target, cutter);
            var was = Volume(target);
            var voids = InstanceVoidCutUtils.IsVoidInstanceCuttingElement(cutter) && InstanceVoidCutUtils.InstanceVoidCutExists(target, (FamilyInstance)cutter);
            edit.Do(Title, () =>
            {
                if (voids) InstanceVoidCutUtils.RemoveInstanceVoidCut(doc, target, (FamilyInstance)cutter);
                else SolidSolidCutUtils.RemoveCutBetweenSolids(doc, target, cutter);
            });
            edit.Row(new JsonObject { ["element"] = edit.Work.NameOf(target), ["with"] = edit.Work.NameOf(cutter), ["done"] = "uncut", ["volume_m3_was"] = Cubic(was), ["volume_m3"] = Cubic(Volume(target)) });
            Stays(edit, target, cutter, "cut removal", (a, b) => !Cut(a, b));
        }
    }
}
