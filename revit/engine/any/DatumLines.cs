using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The sides of a view, the way a person looks at it.</summary>
static class ViewSide
{
    public static readonly string[] All = ["bottom", "top", "left", "right"];

    /// <summary>Where one goes to leave the view through this side.</summary>
    public static XYZ Way(View view, string side) => side switch { "bottom" => -view.UpDirection, "top" => view.UpDirection, "left" => -view.RightDirection, _ => view.RightDirection };

    /// <summary>The side that the end of a line looks at. The end of a slanting one looks where it goes the most.</summary>
    public static string Of(View view, XYZ away) => All.MaxBy(side => away.DotProduct(Way(view, side)))!;

    /// <summary>Along the side: to the right under and over a view, upwards beside it.</summary>
    public static XYZ Along(View view, string side) => side is "bottom" or "top" ? view.RightDirection : view.UpDirection;
}

/// <summary>An end of an axis or a level on a view. A head led aside stands off the line, to the right or upwards where the number is above zero.</summary>
/// <param name="CanHead">The type has a head, so one may stand here.</param>
/// <param name="Neck">How much of the line goes aside along with the head.</param>
/// <param name="Bend">How far before its end the line starts to go aside.</param>
sealed record Tip(DatumEnds End, XYZ At, XYZ Away, string Side, bool CanHead, bool Head, double Aside = 0, double Neck = 0, double Bend = 0);

/// <summary>The line of an axis or a level the way one view draws it.</summary>
sealed class DatumLine
{
    static readonly (DatumEnds End, int Which)[] Both = [(DatumEnds.End0, 0), (DatumEnds.End1, 1)];

    public required DatumPlane Datum { get; init; }
    public required View View { get; init; }
    public required Curve Curve { get; init; }
    /// <summary>The ends that may be moved: a broken axis has none where its parts meet.</summary>
    public required Tip[] Tips { get; init; }

    public static List<DatumLine> On(View view) => new FilteredElementCollector(view.Document, view.Id).WherePasses(new ElementMulticlassFilter([typeof(Grid), typeof(Level)]))
        .Cast<DatumPlane>().ToList().Select(d => Read(d, view)).OfType<DatumLine>().ToList();

    /// <summary>Null when the view does not draw it.</summary>
    public static DatumLine? Read(DatumPlane datum, View view)
    {
        try
        {
            if (datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault() is not { } curve || curve is not (Line or Arc)) return null;
            bool part = datum is Grid grid && MultiSegmentGrid.GetMultiSegementGridId(grid) != ElementId.InvalidElementId;
            var tips = new List<Tip>();
            foreach (var (end, which) in Both)
            {
                bool can = datum.HasBubbleInView(end, view);
                if (part && !can) continue;
                var (at, away) = (curve.GetEndPoint(which), curve.ComputeDerivatives(which, true).BasisX.Normalize() * (which == 0 ? -1 : 1));
                bool head = can && datum.IsBubbleVisibleInView(end, view);
                var tip = new Tip(end, at, away, ViewSide.Of(view, away), can, head);
                tips.Add(head && datum.GetLeader(end, view) is { } led
                    ? tip with { Aside = (led.Anchor - at).DotProduct(Across(view, tip)), Neck = (at - led.Elbow).DotProduct(away), Bend = (at - led.End).DotProduct(away) } : tip);
            }
            return new() { Datum = datum, View = view, Curve = curve, Tips = [.. tips] };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>Square to the line, to the right or upwards.</summary>
    public static XYZ Across(View view, Tip tip)
    {
        var across = view.ViewDirection.CrossProduct(tip.Away).Normalize();
        return across.DotProduct(ViewSide.Along(view, tip.Side)) < 0 ? -across : across;
    }

    /// <summary>How far aside a head has to go off its line to come so much further along the side.</summary>
    public double Off(Tip tip, double along) => along / Across(View, tip).DotProduct(ViewSide.Along(View, tip.Side));

    /// <summary>How much longer the line gets when this end comes to a given distance along a direction, or null when it never comes there.</summary>
    public double? To(Tip tip, XYZ way, double distance)
    {
        double left = distance - tip.At.DotProduct(way);
        if (Curve is not Arc arc) return left / tip.Away.DotProduct(way);
        // The points of a circle along a direction go as a wave: the place is met twice a turn, and the nearest one is taken.
        double a = arc.XDirection.DotProduct(way), b = arc.YDirection.DotProduct(way), high = arc.Radius * Math.Sqrt(a * a + b * b), wanted = distance - arc.Center.DotProduct(way);
        if (Math.Abs(wanted) > high) return null;
        double middle = Math.Atan2(b, a), off = Math.Acos(wanted / high), now = Angle(arc, tip);
        return new[] { middle - off, middle + off }.Select(x => Math.IEEERemainder(x - now, 2 * Math.PI)).MinBy(Math.Abs) * arc.Radius * Forth(tip);
    }

    /// <summary>The same for a point of the line itself.</summary>
    public double To(Tip tip, XYZ point) => Curve is Arc arc
        ? Math.IEEERemainder(Math.Atan2((point - arc.Center).DotProduct(arc.YDirection), (point - arc.Center).DotProduct(arc.XDirection)) - Angle(arc, tip), 2 * Math.PI) * arc.Radius * Forth(tip)
        : (point - tip.At).DotProduct(tip.Away);

    static double Angle(Arc arc, Tip tip) => arc.GetEndParameter(tip.End == DatumEnds.End0 ? 0 : 1);
    static int Forth(Tip tip) => tip.End == DatumEnds.End0 ? -1 : 1;

    /// <summary>The line with its ends moved outwards, or null when nothing would be left of it.</summary>
    public Curve? Longer(Func<Tip, double> by)
    {
        double By(DatumEnds end) => Tips.FirstOrDefault(t => t.End == end) is { } tip ? by(tip) : 0;
        var (start, finish) = (By(DatumEnds.End0), By(DatumEnds.End1));
        if (Curve.Length + start + finish < Datum.Document.Application.ShortCurveTolerance) return null;
        if (Curve is Arc arc) return Arc.Create(arc.Center, arc.Radius, arc.GetEndParameter(0) - start / arc.Radius, arc.GetEndParameter(1) + finish / arc.Radius, arc.XDirection, arc.YDirection);
        XYZ a = Curve.GetEndPoint(0), b = Curve.GetEndPoint(1), way = (b - a).Normalize();
        return Line.CreateBound(a - way * start, b + way * finish);
    }
}
