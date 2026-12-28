using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// Reinforcement worked out for all the named elements at once, before the first bar is made: bars of one go on into another, and
/// where many meet, each has to find a way past the others.
/// </summary>
abstract class RebarWholeJob : RebarJob
{
    /// <summary>Hosts are gone through one by one, and all of them take their rows from the same plan. It lives as long as its request.</summary>
    static readonly ConditionalWeakTable<Args, Planned> plans = [];

    /// <summary>Rows with their hosts, and the bars of them as they will lie.</summary>
    protected sealed class Planned(List<Element> named)
    {
        readonly List<(Element Host, Row Row)> rows = [], alone = [];
        readonly List<Rod> there = [];
        readonly Dictionary<ElementId, List<Solid>> bodies = [];
        List<(Element Host, Row Row)>? homes;

        public IEnumerable<Row> Of(Element host) => (homes ??= rows.Concat(alone.GroupBy(r => r.Host.Id).SelectMany(g => Even(g.Select(r => r.Row)).Select(r => (g.First().Host, r))))
            .Select(r => Home(r.Item1, r.Item2)).ToList()).Where(r => r.Host.Id == host.Id).Select(r => r.Row);

        /// <summary>
        /// Gives a row to the element that has the greater part of it in its body. Where two of them meet, the concrete is that of one only,
        /// and a bar that has nothing in its own element is not taken. The numbers of the rows come from that element, so they are found there again.
        /// </summary>
        (Element Host, Row Row) Home(Element host, Row row)
        {
            // Bars of a row are alike: a few of them tell.
            var lines = row.Lines().Where((_, i) => row.Count <= 5 || i % (row.Count / 4) == 0).SelectMany(l => l).ToList();
            double In(Element e) => Concrete.Held(Body(e), lines).Mm();
            double all = lines.Sum(l => l.Length).Mm(), own = In(host);
            if (own > all / 2) return (host, row);
            var best = named.Where(e => e.Id != host.Id).Select(e => (Of: e, Has: In(e))).Append((Of: host, Has: own + 1)).MaxBy(e => e.Has).Of;
            if (best.Id == host.Id) return (host, row);
            var around = RebarHostData.GetRebarHostDirectNeighbors(best).Select(best.Document.GetElement).OfType<Element>().Where(RebarHostData.IsValidHost).Append(best);
            return (best, row with { Beyond = row.Beyond || around.Sum(In) < all - Sheet.LengthTolerance });
        }

        List<Solid> Body(Element e) => bodies.TryGetValue(e.Id, out var known) ? known : bodies[e.Id] = Archi.Revit.Engine.Plan.Bodies(e).ToList();

        /// <summary>Bars that are there already: the others keep clear of them.</summary>
        public void Take(IEnumerable<Rod> rods) => there.AddRange(rods);

        public void Put(Element host, Row row)
        {
            Take(Rods(host, row));
            rows.Add((host, row));
        }

        /// <summary>
        /// Puts a single bar the first of these ways in which it goes into no other; those that only touch do each other no harm. False when
        /// there is none, and the bar lies the first way. Of such bars those that are alike and stand evenly along To become a row.
        /// </summary>
        public bool Settle(Element host, IEnumerable<Row> ways) => Settle(host, ways, out _);

        /// <param name="taken">Which of the ways it was.</param>
        public bool Settle(Element host, IEnumerable<Row> ways, out int taken)
        {
            var first = ways.First();
            var reach = 150.0.Ft();
            var near = there.Where(Rods(host, first).First() is var middle ? t => middle.Near(t, reach) : _ => true).ToList();
            bool IsFree(Row way)
            {
                var rod = Rods(host, way).First();
                // Ways are shifts of the first one, as a rule by a few diameters: what is not around that cannot be met.
                var those = way.Axis.Length == first.Axis.Length && way.Axis.Zip(first.Axis).All(p => p.First.DistanceTo(p.Second) < reach) ? near : there;
                var met = those.FindIndex(t => rod.Near(t, 0) && rod.Clear(t).Mm() <= -0.1);
                // The next way most likely goes into the same bar.
                if (met > 0 && those == near) (near[0], near[met]) = (near[met], near[0]);
                return met < 0;
            }
            var free = ways.Select((w, i) => (Way: w, At: i)).FirstOrDefault(w => IsFree(w.Way));
            taken = free.At;
            Single(host, free.Way ?? first);
            return free.Way is not null;
        }

        /// <summary>The same for bars that go alike and are to stay one row: a way tells where all of them lie. When there is none for all, not one is put.</summary>
        public bool Settle(Element host, IEnumerable<Row[]> ways, out int taken)
        {
            taken = 0;
            foreach (var bars in ways)
            {
                if (bars.All(b => Rods(host, b).First() is var rod && !there.Any(t => rod.Near(t, 0) && rod.Clear(t).Mm() <= -0.1)))
                {
                    foreach (var b in bars) Single(host, b);
                    return true;
                }
                taken++;
            }
            return false;
        }

        void Single(Element host, Row row)
        {
            // One row may come out of bars that were put with their eyes in opposite ways.
            if (row.To.X < -1e-9 || Math.Abs(row.To.X) <= 1e-9 && (row.To.Y < -1e-9 || Math.Abs(row.To.Y) <= 1e-9 && row.To.Z < 0)) row = row with { To = -row.To };
            Take(Rods(host, row));
            alone.Add((host, row));
        }

        static IEnumerable<Row> Even(IEnumerable<Row> bars)
        {
            static double At(Row b) => b.Axis[0].DotProduct(b.To).Mm();
            static string Shape(Row b) => string.Join(' ', b.Axis.Select(p => p - b.To * At(b).Ft()).Select(p => $"{p.X.Mm():0.0} {p.Y.Mm():0.0} {p.Z.Mm():0.0}"));
            return bars.GroupBy(b => (b.Name, b.Type.Id, b.Beyond, b.Less, $"{b.To.X:0.0000} {b.To.Y:0.0000}", Shape(b))).SelectMany(g => Places.Rows(g.Select(At)).Select(r =>
                g.First() with { Axis = g.First().Axis.Select(p => p + g.First().To * (r.From - At(g.First())).Ft()).ToArray(), Count = r.Count, Step = r.Step }));
        }
    }

    /// <summary>All the ways to take one shift of each kind, those that are the least all together first.</summary>
    protected static IEnumerable<double[]> Least(params IEnumerable<double>[] shifts) => Nearest(new double[shifts.Length], shifts);

    /// <summary>The same, those that are the nearest to what is wished first.</summary>
    protected static IEnumerable<double[]> Nearest(double[] wish, params IEnumerable<double>[] shifts) =>
        shifts.Aggregate((IEnumerable<double[]>)[[]], (all, next) => all.SelectMany(a => next.Select(n => (double[])[.. a, n]))).OrderBy(w => w.Select((v, i) => (v - wish[i]) * (v - wish[i])).Sum());

    protected abstract void Compose(Work work, Args a, Planned plan, List<string> also);

    protected sealed override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (!plans.TryGetValue(a, out var plan))
        {
            var named = Elements(work, a).Select(e => e.Host).ToList();
            plan = new(named);
            // What others have put there stays, and bars go round it.
            foreach (var of in named)
                plan.Take(Cage.Of(of).Where(e => work.IdOf(e)?.StartsWith(work.NameOf(of) + Own) != true).SelectMany(Rod.In));
            Compose(work, a, plan, also);
            plans.Add(a, plan);
        }
        return plan.Of(host);
    }

    /// <summary>The concrete elements named in a field, with the place of each in the request.</summary>
    protected static List<(Element Host, string At)> Elements(Work work, Args a, string field = "elements") =>
        a.Texts(field).Select((name, i) => (Name: name, At: $"{a.Where(field)}[{i}]")).Select(e =>
        (work.Find(e.Name, typeof(Element), RebarHostData.IsValidHost, e.At) ?? throw (work.Find(e.Name, typeof(Element), null, e.At) is { } other
            ? new Refusal("wrong_category", $"'{work.Words(other)}' cannot host rebar in Revit" + other switch
            {
                StairsRun or StairsLanding => ": name the stair itself", Wall or Floor => ": it is not structural",
                _ => ". Rebar is hosted by structural walls and floors, beams, columns, foundations and stairs (stair)",
            }, e.At)
            : new Refusal("not_found", $"There is no element '{e.Name}' in the model", e.At)), e.At)).ToList();

    /// <summary>Shifts to both sides as far as this, and only inwards for the first and the last of a set.</summary>
    protected static IEnumerable<double> Aside(double at, double[] of, double d, double far)
    {
        var pace = Math.Max(2, d / 4);
        var ins = Enumerable.Range(0, (int)(far / pace) + 1).Select(n => n * pace).ToList();
        return of.Length > 0 && at == of[0] ? ins : of.Length > 0 && at == of[^1] ? ins.Select(n => -n) : ins.Concat(ins.Skip(1).Select(n => -n));
    }

    protected static readonly Field[] Pieces =
    [
        Field.Mm("longest_mm", "How long a bar may be: what is longer is lap spliced. If not named, the bars are whole", 500, 100_000) with { Optional = true },
        Field.Mm("lap_mm", "Lap length", 1) with { Optional = true },
            Field.Mm("apart_mm", "How far the splices of neighboring bars are staggered. If not named, all in one place") with { Optional = true, Otherwise = 0 },
    ];

    /// <summary>
    /// A long bar cut into pieces that overlap. Of neighbours every other one begins with a shorter piece, so that their laps are
    /// apart. The second piece lies beside the first one, the third is in line with the first again.
    /// </summary>
    protected static IEnumerable<(double From, double To, bool Beside)> Cut(Args a, double from, double to, int bar)
    {
        if (a.Has("longest_mm") != a.Has("lap_mm")) throw new Refusal("bad_args", "longest_mm and lap_mm are named together: a splice cannot be made without a lap",
            a.Where(a.Has("lap_mm") ? "longest_mm" : "lap_mm"));
        var (longest, lap, apart) = (a.Has("longest_mm") ? a.Number("longest_mm") : double.MaxValue, a.Has("lap_mm") ? a.Number("lap_mm") : 0, a.Number("apart_mm"));
        if (longest < 2 * lap + apart) throw new Refusal("bad_args", "A bar is shorter than its two laps", a.Where("longest_mm"));
        if (to - from <= longest) return [(from, to, false)];
        var pieces = new List<(double, double, bool)>();
        for (int n = 0; ; n++)
        {
            var end = Math.Min(to, from + longest - (n == 0 && bar % 2 == 1 ? apart : 0));
            pieces.Add((from, end, n % 2 == 1));
            if (end >= to - 1e-6) return pieces;
            from = end - lap;
        }
    }

    /// <summary>The bars of a row as Revit makes them: with bends and hooks.</summary>
    protected static IEnumerable<Rod> Rods(Element host, Row row)
    {
        var (type, p) = (row.Type, row.Axis);
        double d = type.BarModelDiameter, mandrel = row.Tie ? type.StirrupTieBendDiameter : type.StandardBendDiameter;
        var (curves, at) = (new List<Curve>(), p[0]);
        void To(XYZ point)
        {
            // Bends may take up the whole leg between them.
            if (at.DistanceTo(point) > 0.003) curves.Add(Line.CreateBound(at, point));
            at = point;
        }
        void Turn(XYZ centre, XYZ from, XYZ side, double angle, double radius)
        {
            XYZ On(double turned) => centre + (from * Math.Cos(turned) + side * Math.Sin(turned)) * radius;
            To(On(0));
            curves.Add(Arc.Create(On(0), On(angle), On(angle / 2)));
            at = On(angle);
        }
        // A hook begins where a leg across the bar would, and turns on from there. Its own bend is that of ties for a tie.
        void Hook((RebarHookType Type, XYZ? To) hook, XYZ end, XYZ way, XYZ inside, bool first)
        {
            var (to, angle, radius) = (hook.To ?? inside, hook.Type.HookAngle, ((row.Tie ? mandrel : type.StandardHookBendDiameter) + d) / 2);
            var (centre, tail) = (end - way * radius + to * radius, type.GetHookTangentLength(hook.Type.Id));
            var last = centre + (way * Math.Sin(angle) - to * Math.Cos(angle)) * radius;
            var on = way * Math.Cos(angle) + to * Math.Sin(angle);
            if (!first)
            {
                Turn(centre, -to, way, angle, radius);
                To(last + on * tail);
                return;
            }
            at = last + on * tail;
            To(last);
            // The same way back: from the tail to the bar.
            XYZ On(double turned) => centre + (way * Math.Sin(turned) - to * Math.Cos(turned)) * radius;
            curves.Add(Arc.Create(On(angle), On(0), On(angle / 2)));
            at = On(0);
        }
        XYZ Way(int i) => (p[i + 1] - p[i]).Normalize();
        static XYZ Side(XYZ way, XYZ along) => (way - along * way.DotProduct(along)).Normalize();
        if (row.Start is { } start) Hook(start, p[0], -Way(0), p.Length > 2 ? Side(Way(1), Way(0)) : XYZ.BasisZ, true);
        for (int i = 1; i < p.Length - 1; i++)
        {
            var (before, after, radius) = (Way(i - 1), Way(i), (mandrel + d) / 2);
            var side = Side(after, before);
            var angle = before.AngleTo(after);
            Turn(p[i] - before * radius * Math.Tan(angle / 2) + side * radius, -side, before, angle, radius);
        }
        if (row.End is { } end) Hook(end, p[^1], Way(p.Length - 2), p.Length > 2 ? Side(-Way(p.Length - 3), Way(p.Length - 2)) : XYZ.BasisZ, false);
        else To(p[^1]);
        for (int i = 0; i < row.Count; i++)
        {
            using var moved = Transform.CreateTranslation(row.To * (i * row.Step).Ft());
            yield return new(host, i + 1, i == 0 ? curves : curves.Select(c => c.CreateTransformed(moved)).ToList(), d, row.Tie ? mandrel / 2 : 0);
        }
    }
}
