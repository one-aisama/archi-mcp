using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The runs and landings of a stair before it is laid anew. A straight run and an arc Revit lays anew as they are, so all that a
/// person has told them and all that holds on to them stays. Landings do not follow such a run, and an automatic one is not drawn
/// anew at all. So where another part has to come instead, what was told goes over to it, tags and spot heights are put on it
/// again, and what else holds on to the old one goes away. Runs and landings are counted from the bottom.
/// </summary>
sealed class OldStair
{
    enum Sort { Run, Landing, Top }

    /// <summary>A tag or a spot height on a part that goes: all that it takes to put it on the new one.</summary>
    sealed record Label(View View, ElementKind Kind, JsonObject State, string Words, Heir Heir);

    sealed class Part(Sort sort, int place, Element element, StairShape shape)
    {
        public Sort Sort => sort;
        public int Place => place;
        public string Words => sort switch { Sort.Run => $"run {place + 1}", Sort.Landing => $"landing {place + 1}", _ => "top landing" };
        public ElementId Id { get; } = element.Id;
        public string Uid { get; } = element.UniqueId;
        public XYZ Middle { get; } = MiddleOf(element, shape);
        public Extras Extras { get; } = new(element, null);
        public List<Label> Labels { get; } = [];
    }

    /// <summary>For every asked run the one that stays; null where one has to be made.</summary>
    public StairsRun?[] Runs { get; } = [];
    /// <summary>How far the first run goes down past its own bottom, when that run goes; feet.</summary>
    public double Below { get; }
    /// <summary>Somebody has put numbers of the steps on its runs.</summary>
    public bool Numbered { get; }
    readonly List<Part> goes;

    /// <param name="a">What is asked for; null when the whole stair is made anew.</param>
    public OldStair(StairShape shape, Args? a = null)
    {
        if (a is not null)
        {
            var parts = a.List("runs");
            Runs = StairKind.Flights(parts).Select((r, i) => i < shape.Runs.Count && shape.Runs[i] is { IsPlain: true } run && r.End.Value - r.Start.Value == 1
                && run.Bend is not null == (parts.ElementAtOrDefault(r.Start.Value)?.Has("radius_mm") == true) ? run.Run : null).ToArray();
        }
        goes = shape.Runs.Select((r, i) => (Sort.Run, i, Element: (Element)r.Run)).Where(r => Runs.All(stays => stays?.Id != r.Element.Id))
            .Concat(Between(shape).Select((l, i) => (Sort.Landing, i, (Element)l))).Concat(shape.Top is { } top ? [(Sort.Top, 0, top)] : []).Select(p => new Part(p.Item1, p.Item2, p.Item3, shape)).ToList();
        if (shape.Runs[0].Run is { BeginsWithRiser: true } first && Runs.FirstOrDefault() is null) Below = first.ExtensionBelowRiserBase;
        Numbered = shape.Runs.Any(r => r.Run.GetDependentElements(new ElementClassFilter(typeof(NumberSystem))).Count > 0);
    }

    static IEnumerable<StairsLanding> Between(StairShape shape) => shape.Landings.Where(l => l.Id != shape.Top?.Id);

    /// <summary>A place on the way over a part, half of it done: other places on the part are told from it.</summary>
    static XYZ MiddleOf(Element part, StairShape shape)
    {
        if (part is StairsRun run && new Flight(run) is var flight) return flight.On(flight.Length / 2).At + XYZ.BasisZ * (shape.Low + (run.BaseElevation + run.TopElevation) / 2);
        var landing = (StairsLanding)part;
        var way = landing.GetStairsPath().ToList();
        if (way.Count == 0) way = [.. landing.GetFootprintBoundary()];
        double left = way.Sum(c => c.Length) / 2;
        int i = 0;
        for (; i < way.Count - 1 && left > way[i].Length; i++) left -= way[i].Length;
        return Plan.Down(way[i].Evaluate(Math.Min(1, left / way[i].Length), true)) + XYZ.BasisZ * (shape.Low + landing.BaseElevation);
    }

    /// <summary>
    /// Takes away, before the stair is edited, all that a person sees on those that go: while it is edited nothing but its own parts may
    /// be deleted, and they do not go because of it. So do warnings of Revit about the runs, which hang on them as elements without a name.
    /// What is not put again is asked about and named by the batch like all that a command takes along.
    /// </summary>
    public void Free(Work work, Stairs stairs, Args a)
    {
        var doc = work.Doc;
        if (!a.OverHand && goes.SelectMany(p => p.Extras.Loses).Distinct().ToList() is { Count: > 0 } lost)
            throw new Refusal("changed_by_hand", $"Not all runs and landings can stay as they were, and what a person did with them will be lost: {string.Join(", ", lost)}. Ask the user; with their permission: over_hand_changes", a.At);
        var held = stairs.GetDependentElements(null).Select(doc.GetElement).Where(e => e.GetType() == typeof(Element) && e.Category is null).Select(e => e.Id).ToHashSet();
        foreach (var part in goes)
        {
            var supports = doc.GetElement(part.Id) switch { StairsRun r => r.GetAllSupports(), StairsLanding l => l.GetAllSupports(), _ => [] };
            foreach (var e in supports.Append(part.Id).SelectMany(i => doc.GetElement(i).GetDependentElements(null)).Distinct().Select(doc.GetElement).Where(work.Things.Has))
            {
                held.Add(e.Id);
                if (work.Look(e) is { Kind: TagKind or SpotKind, State: { } state } known && (state["element"] ?? state["on"]?["element"])?.ToString() == part.Uid && doc.GetElement(e.OwnerViewId) is View view)
                    part.Labels.Add(new(view, known.Kind, state.DeepClone().AsObject(), known.Words, new Heir(work, e, null, a, $"'{known.Words}' is placed anew")));
            }
        }
        if (held.Count > 0) doc.Delete(held);
    }

    public void Delete(Document doc) { if (goes.Count > 0) doc.Delete(goes.Select(p => p.Id).ToList()); }

    /// <summary>Gives the new ones what the old ones had. What there was nobody to take is told.</summary>
    /// <param name="work">Null when only words go over.</param>
    public void Give(StairShape now, Work? work = null, Args? a = null)
    {
        List<string> lost = [], again = [];
        foreach (var part in goes)
        {
            Element? made = part.Sort switch { Sort.Run => now.Runs.ElementAtOrDefault(part.Place)?.Run, Sort.Landing => Between(now).ElementAtOrDefault(part.Place), _ => now.Top };
            var words = made is null ? part.Extras.Told.ToList() : part.Extras.Put(made, null, new Dictionary<ElementId, ElementId>());
            if (words.Count > 0) lost.Add($"{part.Words} — {string.Join(", ", words)}");
            if (made is null || work is null || part.Labels.Count == 0) continue;
            // Their values call the old part by its permanent id.
            work.Remember(part.Uid, made);
            var middle = MiddleOf(made, now);
            foreach (var label in part.Labels)
                if (Put(work, label, made, middle, middle - part.Middle, a!.At) is { } stands) again.Add(label.Words + label.Heir.Take(stands));
        }
        if (lost.Count > 0) work?.Say($"Lost together with the previous runs and landings: {string.Join("; ", lost)}");
        if (again.Count > 0) work?.Say($"Placed anew, at the same place on the new runs and landings: {string.Join("; ", again)}");
    }

    /// <summary>Puts a label where it was, seen from the middle of its part. Null when Revit does not take it: then it goes like all that a command takes along, and the batch asks about it.</summary>
    static Element? Put(Work work, Label label, Element made, XYZ middle, XYZ by, string at)
    {
        var (view, kind, state) = (label.View, label.Kind, label.State);
        foreach (var f in kind.Fields.Where(f => f.Kind == Kind.Point && state[f.Name] is JsonArray))
        {
            var to = Flat.At(view, (state[f.Name]![0]!.GetValue<double>(), state[f.Name]![1]!.GetValue<double>())) + by;
            // A smaller landing may not reach there, and a height is not told of nothing.
            if (f.Name == "point_mm" && made is StairsLanding landing && !Shown(view, landing, to)) to = middle;
            state[f.Name] = Flat.Point(view, to);
        }
        foreach (var f in kind.Fields.Where(f => f.Computed)) state.Remove(f.Name);
        using var attempt = new SubTransaction(work.Doc);
        attempt.Start();
        try
        {
            var element = kind.Create(work, Args.Of(kind.Fields, state, at));
            work.Doc.Regenerate();
            attempt.Commit();
            return element;
        }
        catch (Refusal)
        {
            attempt.RollBack();
            return null;
        }
    }

    static bool Shown(View view, StairsLanding landing, XYZ p)
    {
        if (StairShape.Outline(landing) is not { } corners) return true;
        if (view is not ViewSection) return Plan.Holds(corners, p);
        double at = p.DotProduct(view.RightDirection);
        return corners.Min(c => c.DotProduct(view.RightDirection)) < at && at < corners.Max(c => c.DotProduct(view.RightDirection));
    }
}
