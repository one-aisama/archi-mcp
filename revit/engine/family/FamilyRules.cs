using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// How the places of a family follow its parameters. It is learnt from the family itself: a parameter is changed a little, the
/// family is looked at, and the change is taken back. So it does not matter how whoever made it has tied it all together.
/// </summary>
sealed class FamilyRules
{
    /// <summary>What may be moved: a parameter, or the faces of the wall the family is set in.</summary>
    sealed record Knob(Expression.Name Name, double Value, double Step, Action<double> Set);

    readonly Transactor transact;
    readonly Func<Dictionary<string, double>> look;
    readonly Dictionary<string, Knob> knobs = [];
    /// <summary>By how much each was moved when it was learnt.</summary>
    readonly Dictionary<string, double> steps = [];
    readonly Action loosen;
    readonly Dictionary<string, Expression> rules = [];
    /// <summary>What could not be learnt, by the place, in words.</summary>
    public readonly Dictionary<string, string> Odd = [];
    /// <summary>Parameters that do not take another value, with what Revit says to it.</summary>
    public readonly Dictionary<string, string> Stuck = [];
    public IReadOnlyDictionary<string, double> Now { get; }

    public Expression? this[string place] => rules.GetValueOrDefault(place);

    /// <param name="among">The parameters to try; without them, all that may be given a value.</param>
    /// <param name="look">Every place that matters under a name of its own, in millimetres.</param>
    public FamilyRules(Document doc, FamilyParameters parameters, HashSet<string>? among, Func<Dictionary<string, double>> look)
    {
        (transact, this.look) = (new(doc), look);
        var tried = parameters.There().Where(p => (among is null || among.Contains(p.Name)) && p.Counts && !p.IsYesNo && p.Value is not null && !parameters[p.Name].IsReporting).ToList();
        // A formula that is not a sum shows nothing after a small change: 'if(Width > 1200, 2, 1)' stays as it is.
        var bent = tried.Where(p => !p.IsFree && !(p.Formula?.Linear() is var (of, _) && of.Count > 0)).ToList();
        loosen = () => { foreach (var p in bent) doc.FamilyManager.SetFormula(parameters[p.Name], null); };
        List<string> free = [], own = bent.Select(p => p.Name).ToList();
        foreach (var p in tried.Where(p => p.IsFree && !parameters[p.Name].IsReadOnly).Concat(bent))
        {
            knobs[p.Name] = new(parameters.Name(p.Name), FamilyParam.Count(p.Value!), p.Data == SpecTypeId.Int.Integer ? 1 : p.Quantity == Quantity.Mm ? 8 : p.Quantity == Quantity.Degrees ? 1 : 0.125, v => parameters.Set(p, v));
            if (p.IsFree) free.Add(p.Name);
        }
        if (FamilyFrame.WallOf(doc) is { } wall)
        {
            knobs[FamilyFrame.Outer.Of] = new(FamilyFrame.Outer, wall.Width.Mm() / 2, 8, v => FamilyFrame.Thicken(wall, 2 * v - wall.Width.Mm()));
            free.Add(FamilyFrame.Outer.Of);
        }
        Now = look();
        var rates = Now.Keys.ToDictionary(k => k, _ => new Dictionary<string, double>());
        var curved = Learn(free, false, rates);
        // Then such a one is moved by itself, let go of by its formula, and so are those it is counted from.
        var apart = rates;
        Dictionary<string, string> bowed = [];
        if (own.Count > 0)
        {
            var under = parameters.Down(own);
            var again = free.Where(under.Contains).Concat(own).ToList();
            apart = rates.ToDictionary(r => r.Key, r => r.Value.Where(x => !again.Contains(x.Key)).ToDictionary());
            bowed = Learn(again, true, apart);
        }

        // The inner face is the outer one with a minus, and reads better under its own name.
        (double, Expression.Name) Part(string name, double rate) => name == FamilyFrame.Outer.Of && rate < 0 ? (-rate, FamilyFrame.Inner) : (rate, knobs[name].Name);
        var helpers = bent.Where(p => p.IsHelper).ToDictionary(p => p.Name, p => p.Formula!);
        foreach (var (at, was) in Now)
        {
            if (Odd.ContainsKey(at)) continue;
            // What is told by such a one holds at any size, but an arc goes with its radius in no proportion, and keeps its bulge.
            bool through = apart[at].Keys.Any(own.Contains) && !bowed.ContainsKey(at);
            if (!through && curved.TryGetValue(at, out var why)) { Odd[at] = why; continue; }
            var by = (through ? apart : rates)[at].OrderByDescending(r => Math.Abs(r.Value * knobs[r.Key].Value)).ToList();
            rules[at] = Expression.SumOf(by.Select(r => Part(r.Key, r.Value)), Math.Round(was - by.Sum(r => r.Value * knobs[r.Key].Value), 3) + 0.0).With(helpers.GetValueOrDefault);
        }
    }

    /// <param name="loose">With the formulas that are not sums let go of.</param>
    Dictionary<string, double>? With(IEnumerable<string> of, double times, bool loose, string? about)
    {
        void Set()
        {
            if (loose) loosen();
            foreach (var k in of) knobs[k].Set(knobs[k].Value + times * steps[k]);
        }
        try { return transact.Look($"another value of '{about}'", "", Set, look); }
        catch (Refusal r) { if (about is not null) Stuck[about] = r.Message; return null; }
    }

    /// <summary>Moves these one by one and puts down how far every place goes for one of each.</summary>
    /// <returns>The places that do not go in proportion, with the reason in words.</returns>
    Dictionary<string, string> Learn(List<string> those, bool loose, Dictionary<string, Dictionary<string, double>> rates)
    {
        var curved = new Dictionary<string, string>();
        foreach (var name in those)
        {
            steps.Remove(name);
            foreach (var step in new[] { knobs[name].Step, -knobs[name].Step })
            {
                steps[name] = step;
                if (With([name], 1, loose, name) is not { } then) { steps.Remove(name); continue; }
                Stuck.Remove(name);
                foreach (var (at, was) in Now)
                    if (!then.TryGetValue(at, out var x)) (loose ? curved : Odd).TryAdd(at, $"at another value of '{name}' this is not in the family");
                    else if (Math.Abs(x - was) > 1e-3) rates[at][name] = Expression.Neat(Math.Round((x - was) / step, 5));
                break;
            }
        }

        // Everything at once and further: whatever is not a plain sum comes out somewhere else.
        double Expected(string at, IEnumerable<string> moved) => Now[at] + moved.Sum(n => rates[at].GetValueOrDefault(n) * 2 * steps[n]);
        var apart = new Dictionary<string, Dictionary<string, double>?>();
        if (With(steps.Keys, 2, loose, null) is not { } all) return curved;
        foreach (var at in Now.Keys.Where(k => !Odd.ContainsKey(k) && !curved.ContainsKey(k) && rates[k].Count > 0))
        {
            if (all.TryGetValue(at, out var x) && Math.Abs(x - Expected(at, steps.Keys)) < 5e-3) continue;
            var bow = rates[at].Keys.FirstOrDefault(n =>
            {
                if (!apart.TryGetValue(n, out var then)) apart[n] = then = With([n], 2, loose, null);
                return then is null || !then.TryGetValue(at, out var y) || Math.Abs(y - Expected(at, [n])) > 5e-3;
            });
            curved[at] = bow is null ? $"depends on several at once: {string.Join(", ", rates[at].Keys)}" : $"depends on '{bow}' not in direct proportion";
        }
        return curved;
    }
}
