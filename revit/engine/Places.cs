using System;
using System.Collections.Generic;
using System.Linq;

namespace Archi.Revit.Engine;

/// <summary>Where bars stand along a line, in millimetres from its start.</summary>
static class Places
{
    /// <summary>
    /// Stretches with steps of their own, one after another from the start to the end, with a bar at both ends. Those before the one
    /// without a length are counted from the start, those after it from the end, and it takes what is left between them. Steps are kept
    /// exactly: what does not divide is a narrower gap at the end of a stretch.
    /// </summary>
    /// <param name="least">Bars nearer than this are one bar.</param>
    /// <returns>The places, or null when the stretches do not fit the length: they are longer, or shorter and none takes the rest.</returns>
    public static List<double>? Along(double length, IReadOnlyList<(double Step, double? Length)> stretches, double least)
    {
        var free = stretches.ToList().FindIndex(s => s.Length is null);
        var told = stretches.Sum(s => s.Length ?? 0);
        if (stretches.Count(s => s.Length is null) > 1 || (free < 0 ? Math.Abs(told - length) > 1 : told > length + 1e-6)) return null;
        var (low, high) = (new List<double>(), new List<double>());
        var at = 0.0;
        void Fill(List<double> into, Func<double, double> place, (double Step, double? Length) s)
        {
            for (int i = 0; i * s.Step <= s.Length!.Value + 1e-6; i++) into.Add(place(at + i * s.Step));
            at += s.Length!.Value;
        }
        foreach (var s in free < 0 ? stretches : stretches.Take(free)) Fill(low, x => x, s);
        at = 0;
        foreach (var s in free < 0 ? [] : stretches.Skip(free + 1).Reverse()) Fill(high, x => length - x, s);
        if (low.Count == 0) low.Add(0);
        if (high.Count == 0) high.Add(length);
        var (from, to) = (low.Max(), high.Min());
        if (free >= 0) for (var x = from + stretches[free].Step; x < to - least; x += stretches[free].Step) low.Add(x);
        var all = new List<double>();
        foreach (var x in low.Concat(high).Order()) if (all.Count == 0 || x - all[^1] >= least) all.Add(x);
        return all;
    }

    /// <summary>Places put together into rows of one step. A row has at least two of them unless one is left alone.</summary>
    public static List<(double From, double Step, int Count)> Rows(IEnumerable<double> places)
    {
        var (x, rows) = (places.Order().ToList(), new List<(double, double, int)>());
        for (int i = 0; i < x.Count;)
        {
            var n = 1;
            while (i + n < x.Count && Math.Abs(x[i + n] - x[i + n - 1] - (x[i + 1] - x[i])) < 0.01) n++;
            // Two bars on their own may be the first ones of a longer row that starts with the second.
            if (n == 2 && i + 3 < x.Count && Math.Abs(x[i + 3] - x[i + 2] - (x[i + 2] - x[i + 1])) < 0.01) n = 1;
            rows.Add((x[i], n > 1 ? (x[i + n - 1] - x[i]) / (n - 1) : 0, n));
            i += n;
        }
        return rows;
    }

    /// <summary>From the two sides of a corner to the middle of a bar that lies in it as deep as it can: a bend wider than the bar does not let it in all the way.</summary>
    /// <param name="bend">The inner radius of the bend.</param>
    public static double Corner(double bend, double radius) => radius >= bend ? radius : bend - (bend - radius) / Math.Sqrt(2);

    /// <summary>The start of a row of bars with this step that keeps farthest from the bars of another row.</summary>
    public static double Between(double from, double step, double otherFrom, double otherStep, int count)
    {
        double Nearest(double shift) => Enumerable.Range(0, Math.Min(count, 200)).Min(i =>
            { var x = (from + shift + i * step - otherFrom) / otherStep; return Math.Abs(x - Math.Round(x)) * otherStep; });
        return from + Enumerable.Range(0, 21).Select(i => step * i / 20).MaxBy(Nearest);
    }
}
