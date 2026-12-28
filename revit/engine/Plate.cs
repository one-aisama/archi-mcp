using System;
using System.Collections.Generic;
using System.Linq;

namespace Archi.Revit.Engine;

/// <summary>
/// A flat piece of concrete seen from one of its faces, in millimetres of that face: its outline and the holes in it. Finds
/// where bars parallel to the U axis can lie: every bar keeps its cover from every edge and stops before a hole.
/// </summary>
sealed class Plate(IReadOnlyList<(double U, double V)[]> loops)
{
    /// <summary>Equal bars side by side: from A to B along U, the first one at V, the next ones after every step.</summary>
    public readonly record struct Run(double A, double B, double V, int Count, double Step);

    const double Same = 0.5;

    public IReadOnlyList<(double U, double V)[]> Loops => loops;
    /// <summary>The loop that goes round all the others.</summary>
    public (double U, double V)[] Outline => loops.MaxBy(l => l.Max(p => p.U) - l.Min(p => p.U) + l.Max(p => p.V) - l.Min(p => p.V))!;
    public double Low => loops.SelectMany(l => l).Min(p => p.V);
    public double High => loops.SelectMany(l => l).Max(p => p.V);

    /// <summary>The same piece for bars that go the other way.</summary>
    public Plate Turned() => new(loops.Select(l => l.Select(p => (p.V, p.U)).ToArray()).ToList());

    IEnumerable<((double U, double V) P, (double U, double V) Q)> Edges => loops.SelectMany(l => l.Select((p, i) => (p, l[(i + 1) % l.Length])));

    /// <summary>Where a bar at this height may lie.</summary>
    /// <param name="side">From an edge beside the bar to its axis: the cover and half of the bar.</param>
    /// <param name="half">Half of the bar.</param>
    /// <param name="end">From an edge to the end of the bar.</param>
    public List<(double A, double B)> At(double v, double side, double half, double end)
    {
        // A height that goes right through a corner would meet it twice or never.
        var crossings = Edges.Where(e => e.P.V > v + 1e-6 != e.Q.V > v + 1e-6).Select(e => e.P.U + (v + 1e-6 - e.P.V) / (e.Q.V - e.P.V) * (e.Q.U - e.P.U)).Order().ToList();
        var free = Enumerable.Range(0, crossings.Count / 2).Select(i => (A: crossings[2 * i], B: crossings[2 * i + 1])).ToList();
        foreach (var (p, q) in Edges)
        {
            var (du, dv) = (q.U - p.U, q.V - p.V);
            var length = Math.Sqrt(du * du + dv * dv);
            if (length < 1e-9) continue;
            var met = p.V > v + 1e-6 != q.V > v + 1e-6;
            // An edge that the bar would go through is minded as far as it lies in front of the end of the bar, any other one as far as it lies beside the bar.
            var beside = met ? Math.Max(side, half + end) : side;
            if (Math.Min(p.V, q.V) >= v + beside - 1e-6 || Math.Max(p.V, q.V) <= v - beside + 1e-6) continue;
            double U(double height) => Math.Abs(dv) < 1e-9 ? double.NaN : p.U + Math.Clamp((height - p.V) / dv, 0, 1) * du;
            var (a, b) = Math.Abs(dv) < 1e-9 ? (p.U, q.U) : (U(v - beside), U(v + beside));
            var (from, to) = (Math.Min(a, b) - end, Math.Max(a, b) + end);
            if (met)
            {
                // A slanting edge is met by a corner of the cut end first, and a long one is no nearer than its whole line.
                var (at, off) = (p.U + (v - p.V) / dv * du, (end + half * Math.Abs(du) / length) / (Math.Abs(dv) / length));
                (from, to) = (Math.Max(from, at - off), Math.Min(to, at + off));
            }
            Take(free, from, to);
        }
        return free;
    }

    static void Take(List<(double A, double B)> free, double from, double to)
    {
        for (int i = free.Count - 1; i >= 0; i--)
        {
            var (a, b) = free[i];
            if (to <= a || from >= b) continue;
            free.RemoveAt(i);
            if (b > to) free.Insert(i, (to, b));
            if (from > a) free.Insert(i, (a, from));
        }
    }

    /// <summary>What both lists of stretches have in common.</summary>
    static IEnumerable<(double A, double B)> Common(List<(double A, double B)> some, List<(double A, double B)> other) =>
        some.SelectMany(s => other.Select(o => (A: Math.Max(s.A, o.A), B: Math.Min(s.B, o.B)))).Where(c => c.B > c.A).OrderBy(c => c.A);

    /// <summary>Bars at these heights, equal neighbours put together into rows. Shorter ones than named are left out.</summary>
    /// <param name="only">Bars are wanted only over this part, whose own edges need no cover.</param>
    public List<Run> Lay(double first, double step, int count, double side, double half, double end, double shortest, Plate? only = null)
    {
        // With the farthest ends among the bars of each: along a slanting edge a row goes by its shortest bar.
        var (runs, open) = (new List<Run>(), new List<(Run Run, double A, double B)>());
        for (int i = 0; i < count; i++)
        {
            var v = first + i * step;
            var next = new List<(Run Run, double A, double B)>();
            var free = At(v, side, half, end);
            foreach (var (a, b) in (only is null ? free : Common(free, only.At(v, 0, 0, 0))).Where(f => f.B - f.A >= shortest))
            {
                var same = open.FindIndex(r => Math.Max(r.Run.A, a) - Math.Min(r.A, a) < Same && Math.Max(r.B, b) - Math.Min(r.Run.B, b) < Same);
                if (same < 0) { next.Add((new(a, b, v, 1, step), a, b)); continue; }
                var (run, low, high) = open[same];
                next.Add((run with { A = Math.Max(run.A, a), B = Math.Min(run.B, b), Count = run.Count + 1 }, Math.Min(low, a), Math.Max(high, b)));
                open.RemoveAt(same);
            }
            runs.AddRange(open.Select(r => r.Run));
            open = next;
        }
        return [.. runs, .. open.Select(r => r.Run)];
    }

    /// <summary>
    /// Bars from edge to edge with exactly this step. What is left at the far edge is less than a step, and one more bar closes it:
    /// so no gap is wider than asked, and drawings may name the step.
    /// </summary>
    public List<Run> Fill(double step, double side, double half, double end, double shortest)
    {
        double low = Low + side, high = High - side;
        if (high < low - 1e-6) return [];
        var count = (int)Math.Floor((high - low) / step + 1e-6) + 1;
        var runs = Lay(low, step, count, side, half, end, shortest);
        // The last one would lie on the bar beside it when hardly anything is left.
        if (high - (low + (count - 1) * step) is var left && left > 2 * half + 1) runs.AddRange(Lay(high, step, 1, side, half, end, shortest));
        return runs;
    }

    /// <summary>
    /// Bars longer than they come from the works, in pieces that overlap. Every other bar begins with a shorter piece, so that the
    /// laps of neighbours are apart. The second piece lies beside the first one, on the side where no edge is near, and the third is
    /// again in line with the first.
    /// </summary>
    /// <param name="apart">From a lap to that of the bar beside it, centre to centre.</param>
    public IEnumerable<Run> Cut(Run run, double longest, double lap, double apart, double thick, double side)
    {
        if (run.B - run.A <= longest) return [run];
        var pieces = new List<(double A, double B, double V)>();
        for (int bar = 0; bar < run.Count; bar++)
        {
            var (v, from, piece) = (run.V + bar * run.Step, run.A, 0);
            while (true)
            {
                var to = Math.Min(run.B, from + longest - (piece == 0 && bar % 2 == 1 ? apart : 0));
                // An edge that slants takes a little of the end, and that is no reason to go to the other side.
                bool Free(double at) => At(at, side, thick / 2, 0).Any(f => f.A <= from + thick && f.B >= to - thick);
                pieces.Add((from, to, piece % 2 == 0 ? v : Free(v + thick) || !Free(v - thick) ? v + thick : v - thick));
                if (to >= run.B - 1e-6) break;
                (from, piece) = (to - lap, piece + 1);
            }
        }
        return pieces.GroupBy(p => (Math.Round(p.A, 3), Math.Round(p.B, 3))).SelectMany(g => Places.Rows(g.Select(p => p.V)).Select(r => new Run(g.First().A, g.First().B, r.From, r.Count, r.Step)));
    }
}
