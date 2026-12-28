using System;
using System.Collections.Generic;
using System.Linq;

namespace Archi.Revit.Engine;

/// <summary>
/// How bars along a stair go in one vertical cut of it. Where the sides of a bend open outwards, they follow the face; where they close, a bar
/// that followed it would tear the cover off, so the bars of each slab go straight on to the far face of the other and turn there.
/// Nothing of Revit is in here: this can be tried on thousands of stairs in a moment.
/// </summary>
sealed class StairBars
{
    /// <param name="P">Its corners one after another the way the flight rises.</param>
    /// <param name="Beyond">It ends out of the stair, in what the stair rests on.</param>
    /// <param name="Held">How much of it lies there, at each end that comes up to it.</param>
    /// <param name="Less">So much of its cover is lacking under the first step, where the concrete runs out.</param>
    public sealed record Bar(List<(double X, double Z)> P, bool Beyond, List<(Incline.Plate In, double Long)> Held, double Less);

    /// <summary>Covers of a part of the cut, measured across its faces.</summary>
    /// <param name="Aside">At its end: 1 is the upper one, -1 the lower one.</param>
    public sealed record Keep(Func<Incline.Plate, double> Below, Func<Incline.Plate, double> Above, Func<Incline.Plate, int, double> Aside);

    const double Flat = 0.005;
    /// <summary>A cover is not given away for less than this.</summary>
    const double Exact = 0.05;

    readonly List<Incline.Plate> plates, all;
    readonly bool low;
    readonly double thick, mandrel, lift, least;
    readonly double? leg;
    readonly Keep keep;

    /// <param name="mandrel">What the bar is bent round, across.</param>
    /// <param name="leg">How far it goes along the far face, and into what the stair rests on. Null: it ends at that face.</param>
    /// <param name="lift">How much farther from the faces it lies in the landings.</param>
    public StairBars(List<Incline.Plate> plates, bool low, double thick, double mandrel, double? leg, double lift, Keep keep)
    {
        (this.plates, this.low, this.thick, this.mandrel, this.leg, this.lift, this.keep) = (plates, low, thick, mandrel, leg, lift, keep);
        least = mandrel / 2 + 2 * thick;
        // Parts that differ only from below are one for bars at the top.
        all = low ? plates : plates.Aggregate(new List<Incline.Plate>(), (done, p) =>
        {
            if (done.Count > 0 && done[^1] is var q && q.Kind == p.Kind && q.High.Goes(p.High, p.From))
                done[^1] = q with { To = p.To, Low = q.Low.At(p.From) > p.Low.At(p.From) ? q.Low : p.Low, Tops = [.. q.Tops, .. p.Tops] };
            else done.Add(p);
            return done;
        });
    }

    /// <summary>All of them at this face.</summary>
    /// <param name="reach">How far they go into the flights from the landings and the ends; what is over the middle is taken out. Null: all along.</param>
    /// <param name="mine">Whether to take a bar, by the flights it follows; one that keeps to a landing, by those beside it.</param>
    public List<Bar> Bars(double? reach, Func<List<Incline.Plate>, bool> mine)
    {
        static bool IsFlight(Incline.Plate p) => p.Kind == Incline.Sort.Flight;
        var bars = new List<List<(double X, double Z)>>();
        for (int i = 0; i < all.Count; i++)
        {
            var j = i;
            while (j + 1 < all.Count && Turn(j) > Flat && Upright(j) is null) j++;
            // Where a landing rises to the flight beside, that one has its own bars across, and the level strip left may be too narrow for any.
            var along = all.GetRange(i, j - i + 1);
            var flights = along.Any(IsFlight) ? along.Where(IsFlight).ToList() : new[] { all.Take(i).LastOrDefault(IsFlight), all.Skip(j + 1).FirstOrDefault(IsFlight) }.OfType<Incline.Plate>().ToList();
            if (along.Any(p => IsFlight(p) || p.Kind is Incline.Sort.Landing && p.To - p.From > least && (!low || Math.Abs(p.Low.L) < Flat)) && mine(flights))
            {
                var start = End(i, -1);
                start.Reverse();
                var bends = Enumerable.Range(i, j - i).Select(k => Near(all[k], low).Meets(Near(all[k + 1], low)) is var x ? (x, Near(all[k], low).At(x)) : default);
                bars.Add(Trimmed([.. start, .. bends, .. End(j, 1)]));
            }
            i = j;
        }
        if (reach is { } far) bars = Shorten(bars, far).Select(Trimmed).ToList();
        return bars.Select(Told).ToList();
    }

    /// <summary>What is wrong with a bar: it folds back, or a leg has no room for the bends at its ends. Nobody means such a shape.</summary>
    public string? Wrong(Bar bar)
    {
        var p = bar.P;
        for (int k = 0; k + 1 < p.Count; k++)
        {
            if (p[k + 1].X - p[k].X < -Exact) return "a bar folds back on itself";
            if (Length(p, k) < Need(p, k)) return $"a bar segment is {Length(p, k):0} mm, but with the bends at least {Math.Ceiling(Need(p, k)):0} is needed";
        }
        return null;
    }

    bool Has(int n) => n >= 0 && n < all.Count;
    bool Out(int n) => all[n].Kind == Incline.Sort.Support;
    double Border(int n, int way) => way > 0 ? all[n].From : all[n].To;
    double Turn(int i) => (low ? 1 : -1) * (all[i + 1].Low.K - all[i].Low.K);
    static double Nearer(double x, double y, int way) => way > 0 ? Math.Min(x, y) : Math.Max(x, y);

    /// <summary>The line of bars at a face of this part.</summary>
    Slope Near(Incline.Plate p, bool below) => (p.Kind == Incline.Sort.Landing ? lift : 0) + thick / 2 is var off && below ? p.Low.Above(keep.Below(p) + off) : p.High.Above(-keep.Above(p) - off);

    /// <summary>How far a bar on this line may go that way in this part: to its end, or to where the concrete is lower than the bar.</summary>
    double Edge(Incline.Plate p, Slope line, int way)
    {
        bool Under((double From, double To, double Z) t, double x) => line.At(x) <= t.Z - keep.Above(p) - thick / 2 + Exact;
        var there = (way > 0 ? p.Tops : p.Tops.AsEnumerable().Reverse()).SkipWhile(t => !Under(t, (t.From + t.To) / 2)).TakeWhile(t => Under(t, way > 0 ? t.From : t.To)).ToList();
        var end = there.Count == 0 ? (p.From, p.To) : (there[^1].From, there[^1].To);
        return (way > 0 ? end.Item2 : end.Item1) - way * (keep.Aside(p, way) + thick / 2 * Math.Sqrt(1 - line.Cos * line.Cos));
    }

    /// <summary>Whether from here on that way there is nothing of the stair any more.</summary>
    bool Ends(int n, int way)
    {
        for (; Has(n); n += way) if (!Out(n)) return false;
        return true;
    }

    /// <summary>How high a bar may lie before the next part, over what is there of the stair.</summary>
    double Roof(int n, double x) => plates.Where(p => p == all[n] || p.Kind != Incline.Sort.Support && p.Over.From <= x && p.Over.To >= x).Max(p => p.High.Above(-keep.Above(p) - thick / 2).At(x));

    /// <summary>Where a line comes into what the stair rests on. A flight that stands on a slab is over it at first.</summary>
    double Enters(Slope line, int n, int way) =>
        Border(n, way) is var x && way < 0 && line.K - all[n].High.K > Flat && line.At(x) > all[n].High.At(x) ? line.Meets(all[n].High) : x;

    /// <summary>
    /// Through the finish of a floor the concrete under the first step goes down past the bars, to what it stands on. There they turn down before
    /// its front and go in upright: the place of that leg. Null where they come in under its top by themselves.
    /// </summary>
    double? Upright(int n) => Has(n) && Has(n + 1) && Out(n) && all[n + 1] is { Kind: Incline.Sort.Flight } p && all[n].Over.To is var front && front <= all[n].To
        && Near(p, low).At(front) > all[n].High.At(front) - keep.Above(p) - thick / 2 + Exact ? front + keep.Aside(p, -1) + thick / 2 : null;

    /// <summary>As deep as they go into a support, and what is left of that along its lower face.</summary>
    List<(double X, double Z)> Down(Incline.Plate on, double x, double z)
    {
        var (top, floor) = (on.High.At(on.Over.To), Near(on, true).At(x));
        var rest = (leg ?? 0) - (top - floor);
        return leg is { } its && rest < least ? [(x, z), (x, Math.Max(floor, top - its))] : leg is null ? [(x, z), (x, floor)] : [(x, z), (x, floor), (x - rest, floor)];
    }

    /// <summary>How much of the cover is lacking there: the underside comes to the support a little behind that front.</summary>
    double Lacks(List<(double X, double Z)> p)
    {
        var n = all.FindIndex(q => q.Kind != Incline.Sort.Support) - 1;
        if (Upright(n) is not { } x || !p.Any(q => Math.Abs(q.X - x) < Exact && q.Z < all[n].High.At(x))) return 0;
        return Math.Max(0, Math.Ceiling((keep.Below(all[n + 1]) + thick / 2 - (all[n + 1].Low.Meets(all[n].High) - x)) * 10) / 10);
    }

    List<(double X, double Z)> End(int i, int way)
    {
        var (p, line, k) = (all[i], Near(all[i], low), i + way);
        List<(double X, double Z)> To(double x) => [(x, line.At(x))];
        if (Out(i))
        {
            // Bars follow the face of what the stair rests on, but those at the bottom do not go down to the bottom of a deep one: there the leg is enough.
            var (before, at) = (Near(all[i - way], low), Border(i, way));
            var turned = line.Meets(before);
            // What a flight comes to from below may be so thin that it begins above the bars, or so low that they would leave the flight at its underside.
            if (way > 0 && (before.At(at) < Near(p, true).At(at) - Exact || Math.Min(line.At(at), before.At(at)) < Near(all[i - way], true).At(at) - Exact))
                return Edge(all[i - way], before, way) is var own ? [(own, before.At(own))] : [];
            if (low && leg is { } deep && Enters(before, i, way) + way * deep * before.Cos is var stop && way * (turned - stop) > 0)
                return Nearer(stop, Edge(p, before, way), way) is var deepest ? [(deepest, before.At(deepest))] : [];
            return To(Nearer(Edge(p, line, way), turned + way * (leg ?? 0), way));
        }
        if (way < 0 && Upright(k) is { } front) return Down(all[k], front, line.At(front));
        // A step in the underside, or a wall or a beam that a landing ends in: straight on while there is concrete round the bar.
        for (; Has(k) && Math.Abs(all[k].Low.K - p.Low.K) < Flat; k += way)
        {
            var (z, stop) = (line.At(Border(k, way)), Border(i + way, way) + way * (leg ?? 0));
            if (leg is null || z < Near(all[k], true).At(Border(k, way)) - Exact || z > Near(all[k], false).At(Border(k, way)) + Exact) return To(Edge(all[k - way], line, way));
            if (!Has(k + way) || way * (Edge(all[k], line, way) - stop) >= 0) return To(Nearer(Edge(all[k], line, way), stop, way));
        }
        if (!Has(k)) return To(Edge(all[k - way], line, way));

        var (far, last) = (Near(all[k], !low), k);
        while (Has(last + way) && Near(all[last + way], !low).Goes(far, Border(last + way, way))) last += way;
        var (turn, edge) = (line.Meets(far), Edge(all[last], line, way));
        if (way * (turn - Border(k, way)) <= 0) return To(Edge(all[k - way], line, way));
        // In a landing it goes to the far face and turns there. What the stair rests on may be deep: there it ends when it has gone its leg.
        var held = leg is { } enough && Ends(k, way) ? Enters(line, k, way) + way * enough * line.Cos : turn;
        for (int n = k; low && way * (last - n) >= 0 && way * (Nearer(turn, held, way) - Border(n, way)) > 0; n += way)
        {
            // Along the cut it only falls away behind that edge, so what counts there is the edge itself; across the cut it goes on to both sides.
            if (line.At(Border(n, way)) > all[n].Low.At(Border(n, way)) + (keep.Below(all[n]) + thick / 2) * Math.Sqrt(1 + all[n].Low.L * all[n].Low.L) - Exact) continue;
            // The underside steps up there, to a thinner slab or to another flight: the bar goes up before that and on along the far side.
            var x = Border(n, way) - way * (keep.Aside(all[n], -way) + thick / 2);
            if (leg is null || far.At(x) > Roof(n - way, x) + Exact) return To(x);
            var over = Nearer(Edge(all[last], far, way), turn + way * leg.Value * far.Cos, way);
            List<(double X, double Z)> up = [(x - way, line.At(x - way)), (x, line.At(x)), (x, far.At(x)), (over, far.At(over))];
            return Length(up, 1) < Need(up, 1) ? To(x) : up.Skip(1).ToList();
        }
        if (way * (turn - held) > 0) return To(Nearer(held, edge, way));
        if (way * (turn - edge) > 0) return To(edge);
        return Nearer(Edge(all[last], far, way), turn + way * (leg ?? 0) * far.Cos, way) is var end && way * (end - turn) > 0 ? [(turn, line.At(turn)), (end, far.At(end))] : To(turn);
    }

    /// <summary>
    /// Takes away the last legs there is no room for. Such a one may even fold back: a narrow beam ends before the bars of the flight come up to its
    /// top. Then the bar goes on along the leg before it, as far as this one would have gone and no farther than their bend.
    /// </summary>
    List<(double X, double Z)> Trimmed(List<(double X, double Z)> p)
    {
        // The folds first: beside one no leg is long enough.
        foreach (var (fold, way) in new[] { (true, 1), (true, -1), (false, 1), (false, -1) })
        {
            if (way < 0) p.Reverse();
            while (p.Count > 2 && (fold ? way * (p[^1].X - p[^2].X) < -Exact : Length(p, p.Count - 2) < Need(p, p.Count - 2)))
            {
                var (a, b, x) = (p[^3], p[^2], Nearer(p[^2].X, p[^1].X, way));
                p.RemoveRange(p.Count - 2, 2);
                p.Add(Math.Abs(b.X - a.X) < Exact ? b : (x, a.Z + (b.Z - a.Z) * (x - a.X) / (b.X - a.X)));
            }
            if (way < 0) p.Reverse();
        }
        return p;
    }

    static double Length(List<(double X, double Z)> p, int k) => Math.Sqrt(Math.Pow(p[k + 1].X - p[k].X, 2) + Math.Pow(p[k + 1].Z - p[k].Z, 2));

    /// <summary>How much of a leg the bend at this corner takes.</summary>
    double Tangent(List<(double X, double Z)> p, int k)
    {
        if (k <= 0 || k >= p.Count - 1) return 0;
        var (x, z, u, w) = (p[k].X - p[k - 1].X, p[k].Z - p[k - 1].Z, p[k + 1].X - p[k].X, p[k + 1].Z - p[k].Z);
        return (mandrel + thick) / 2 * Math.Tan(Math.Abs(Math.Atan2(x * w - z * u, x * u + z * w)) / 2);
    }

    /// <summary>How long a leg has to be: its bends take their part, and an end that holds nothing is of no use.</summary>
    double Need(List<(double X, double Z)> p, int k)
    {
        var bent = Tangent(p, k) + Tangent(p, k + 1) + thick;
        return k == 0 || k == p.Count - 2 ? Math.Max(bent, least) : bent;
    }

    /// <summary>From where to where the top of a flight goes free of landings.</summary>
    public static (double From, double To) Free(List<Incline.Plate> all, int i) => (
        i > 0 ? all[i - 1].Kind == Incline.Sort.Foot ? all[i - 1].From : all[i - 1].Over.To : all[i].From,
        i + 1 < all.Count ? all[i + 1].Kind == Incline.Sort.Foot ? all[i + 1].To : all[i + 1].Over.From : all[i].To);

    /// <summary>Bars at the supports only: what is over the middle of every flight is taken out of them.</summary>
    List<List<(double X, double Z)>> Shorten(List<List<(double X, double Z)>> bars, double reach)
    {
        for (int i = 0; i < plates.Count; i++)
        {
            if (plates[i].Kind != Incline.Sort.Flight) continue;
            var (from, to) = (Free(plates, i).From + reach * plates[i].Low.Cos, Free(plates, i).To - reach * plates[i].Low.Cos);
            if (to - from < 1) continue;
            bars = bars.SelectMany(p =>
            {
                double At(double x) { var k = p.FindIndex(q => q.X >= x); return p[k - 1].Z + (p[k].Z - p[k - 1].Z) * (x - p[k - 1].X) / (p[k].X - p[k - 1].X); }
                if (p[0].X >= to || p[^1].X <= from) return [p];
                var parts = new List<List<(double X, double Z)>>();
                if (p[0].X < from) parts.Add([.. p.Where(q => q.X < from), (from, At(from))]);
                if (p[^1].X > to) parts.Add([(to, At(to)), .. p.Where(q => q.X > to)]);
                return parts;
            }).ToList();
        }
        return bars;
    }

    Bar Told(List<(double X, double Z)> p)
    {
        var held = new List<(Incline.Plate, double)>();
        foreach (var way in new[] { -1, 1 })
        {
            var n = way > 0 ? all.FindLastIndex(q => q.Kind != Incline.Sort.Support) + 1 : all.FindIndex(q => q.Kind != Incline.Sort.Support) - 1;
            // Also one that does not get in there though it comes up to it.
            if (Has(n) && Inside(p, n, way) is var part && (part > Exact || way * ((way > 0 ? p[^1] : p[0]).X - Border(n, way)) > -keep.Aside(all[n - way], way) - 2 * thick)) held.Add((all[n], part));
        }
        return new(p, held.Any(h => h.Item2 > Exact) || all.Any(q => q.Kind == Incline.Sort.Support && new[] { p[0], p[^1] }.Any(e => e.X > q.From && e.X < q.To && e.Z < q.High.At(e.X))), held, Lacks(p));
    }

    /// <summary>How much of a bar lies that way behind the border of this part and under its top.</summary>
    double Inside(List<(double X, double Z)> p, int n, int way)
    {
        double sum = 0;
        for (int k = 0; k + 1 < p.Count; k++)
        {
            var (from, to) = (0.0, 1.0);
            foreach (var over in new Func<(double X, double Z), double>[] { q => way * (q.X - Border(n, way)), q => all[n].High.At(q.X) - q.Z })
            {
                var (a, b) = (over(p[k]), over(p[k + 1]));
                if (a < 0 && b < 0) to = 0;
                else if (a < 0) from = Math.Max(from, a / (a - b));
                else if (b < 0) to = Math.Min(to, a / (a - b));
            }
            sum += Math.Max(0, to - from) * Length(p, k);
        }
        return sum;
    }
}
