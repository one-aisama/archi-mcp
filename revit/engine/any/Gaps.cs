using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// How wide the free place is that a way goes through: between what stands to the left of it and to the right, at the heights between
/// low and high. Things are kept as their outlines on the plan, by square tiles, and read only where a way goes.
/// </summary>
/// <param name="through">What is no obstacle, as doors for who walks through them.</param>
sealed class Gaps(Around around, double low, double high, Func<Element, bool> through)
{
    static readonly double Tile = 2000.0.Ft(), Reach = 3000.0.Ft();
    /// <summary>A chair of thousands of triangles is taken by its outline from above.</summary>
    const int Fine = 500;

    readonly List<(Element What, string? Link)> things = [];
    readonly HashSet<(string?, ElementId)> known = [];
    readonly HashSet<(int, int)> read = [];
    readonly Dictionary<(int, int), List<(double X1, double Y1, double X2, double Y2, int Thing)>> tiles = [];

    static int At(double x) => (int)Math.Floor(x / Tile);

    void Read(int i, int j)
    {
        if (!read.Add((i, j))) return;
        foreach (var t in around.Near(new(i * Tile, j * Tile, low), new((i + 1) * Tile, (j + 1) * Tile, high)))
        {
            if (through(t.Element) || !known.Add((t.Link, t.Element.Id))) continue;
            things.Add((t.Element, t.Link));
            var lines = t.Surface.Outline(low, high).ToList();
            if (t.Surface.Count > Fine && (t.Surface.Max - t.Surface.Min) is { X: < 7, Y: < 7 }) lines = Hull(lines);
            foreach (var (x1, y1, x2, y2) in lines)
                for (int x = At(Math.Min(x1, x2)); x <= At(Math.Max(x1, x2)); x++)
                    for (int y = At(Math.Min(y1, y2)); y <= At(Math.Max(y1, y2)); y++)
                    {
                        if (!tiles.TryGetValue((x, y), out var tile)) tiles[(x, y)] = tile = [];
                        tile.Add((x1, y1, x2, y2, things.Count - 1));
                    }
        }
    }

    static List<(double, double, double, double)> Hull(List<(double X1, double Y1, double X2, double Y2)> lines)
    {
        var points = lines.SelectMany(l => new[] { (X: l.X1, Y: l.Y1), (X: l.X2, Y: l.Y2) }).Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (points.Count < 3) return lines;
        List<(double X, double Y)> Half(IEnumerable<(double X, double Y)> all)
        {
            List<(double X, double Y)> half = [];
            foreach (var p in all)
            {
                while (half.Count > 1 && (half[^1].X - half[^2].X) * (p.Y - half[^2].Y) - (half[^1].Y - half[^2].Y) * (p.X - half[^2].X) <= 0) half.RemoveAt(half.Count - 1);
                half.Add(p);
            }
            return half;
        }
        List<(double X, double Y)> round = [.. Half(points).SkipLast(1), .. Half(Enumerable.Reverse(points)).SkipLast(1)];
        return round.Select((p, i) => round[(i + 1) % round.Count] is var q ? (p.X, p.Y, q.X, q.Y) : default).ToList();
    }

    /// <summary>The first thing that way on the plan, within three metres.</summary>
    (double Free, int Thing)? Ray(XYZ p, XYZ way)
    {
        (double Free, int Thing)? first = null;
        var end = p + way * Reach;
        for (int i = At(Math.Min(p.X, end.X)); i <= At(Math.Max(p.X, end.X)); i++)
            for (int j = At(Math.Min(p.Y, end.Y)); j <= At(Math.Max(p.Y, end.Y)); j++)
            {
                Read(i, j);
                if (!tiles.TryGetValue((i, j), out var tile)) continue;
                foreach (var (x1, y1, x2, y2, thing) in tile)
                {
                    double ax = x1 - p.X, ay = y1 - p.Y, bx = x2 - p.X, by = y2 - p.Y;
                    double a = way.X * ay - way.Y * ax, b = way.X * by - way.Y * bx;
                    if (a > 0 == b > 0 || Math.Abs(a - b) < 1e-12) continue;
                    var share = a / (a - b);
                    var free = (ax + (bx - ax) * share) * way.X + (ay + (by - ay) * share) * way.Y;
                    if (free >= 0 && free <= Reach && (first is null || free < first.Value.Free)) first = (free, thing);
                }
            }
        return first;
    }

    public sealed record Gap(double Width, XYZ At, (Element What, string? Link) One, (Element What, string? Link) Other);

    /// <summary>The width straight across this way. Null when one of the sides is far.</summary>
    Gap? Across(XYZ p, XYZ across) => Ray(p, across) is var (one, first) && Ray(p, -across) is var (two, second) ? new(one + two, p + across * ((one - two) / 2), things[first], things[second]) : null;

    /// <summary>The narrowest place on a line, or null when it is wide all along.</summary>
    /// <param name="skip">Parts of it that do not count, by the length from its beginning: a corner where it begins, the doors.</param>
    public Gap? Narrowest(IReadOnlyList<XYZ> line, Func<double, bool> skip)
    {
        var (step, passed, found) = (100.0.Ft(), 0.0, new List<(double Width, XYZ P, XYZ Across)>());
        for (int i = 0; i + 1 < line.Count; i++)
        {
            var length = line[i].DistanceTo(line[i + 1]);
            if (length < 1e-6) continue;
            var (way, across) = ((line[i + 1] - line[i]) / length, XYZ.BasisZ.CrossProduct(line[i + 1] - line[i]) / length);
            for (double at = 0; at <= length; at += step)
                if (!skip(passed + at) && line[i] + way * at is var p && Across(p, across) is { } gap) found.Add((gap.Width, p, across));
            passed += length;
        }
        // The way may go through a gap aslant: there it is looked at from all sides.
        return found.OrderBy(f => f.Width).Take(8).SelectMany(f => Enumerable.Range(-12, 25).Select(k => k * Math.PI / 36).Select(turn => Across(f.P, f.Across * Math.Cos(turn) + XYZ.BasisZ.CrossProduct(f.Across) * Math.Sin(turn))))
            .OfType<Gap>().MinBy(g => g.Width);
    }
}
