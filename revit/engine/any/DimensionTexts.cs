using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A rectangle on a view, turned along <paramref name="Way"/>; sizes in feet of the model.</summary>
sealed record Patch(XYZ Centre, XYZ Way, double HalfLong, double HalfHigh)
{
    public bool Over(Patch other, XYZ normal)
    {
        var apart = other.Centre - Centre;
        // Hundreds of places are tried against all that a view shows, and most of that is far away.
        if (apart.GetLength() > HalfLong + HalfHigh + other.HalfLong + other.HalfHigh) return false;
        foreach (var axis in new[] { Way, normal.CrossProduct(Way), other.Way, normal.CrossProduct(other.Way) })
            if (Math.Abs(apart.DotProduct(axis)) > Reach(axis, normal) + other.Reach(axis, normal) - 1e-4) return false;
        return true;
    }

    /// <summary>How far it goes from its centre in a direction.</summary>
    public double Reach(XYZ axis, XYZ normal) => HalfLong * Math.Abs(Way.DotProduct(axis)) + HalfHigh * Math.Abs(normal.CrossProduct(Way).DotProduct(axis));
}

/// <summary>The heads of axes and levels on a view: the circle with a name at the end of the line, and beside a level its name and height.</summary>
static class Heads
{
    /// <summary>What the words of a level take before its end and to both sides of its line, millimetres of paper.</summary>
    const double Words = 24, Around = 5.5;

    /// <summary>What the family of a head takes on a view, feet of the model: along the line and across it. Null when the type has no head.</summary>
    public static (double Wide, double High)? Size(View view, DatumPlane datum)
    {
        var doc = view.Document;
        var symbol = doc.GetElement(doc.GetElement(datum.GetTypeId())?.get_Parameter(datum is Grid ? BuiltInParameter.GRID_HEAD_TAG : BuiltInParameter.LEVEL_HEAD_TAG)?.AsElementId()) as FamilySymbol;
        return symbol?.get_BoundingBox(view) is { } box ? ((box.Max.X - box.Min.X) * view.Scale, (box.Max.Y - box.Min.Y) * view.Scale) : null;
    }

    public static List<(DatumPlane Datum, XYZ End, Patch Patch)> On(View view)
    {
        var found = new List<(DatumPlane, XYZ, Patch)>();
        foreach (var datum in new FilteredElementCollector(view.Document, view.Id).WherePasses(new ElementMulticlassFilter([typeof(Grid), typeof(Level)])).Cast<DatumPlane>().ToList())
            try
            {
                if (datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault() is not Line line) continue;
                if (Size(view, datum) is not var (wide, high)) continue;
                foreach (var (end, which) in new[] { (DatumEnds.End0, 0), (DatumEnds.End1, 1) })
                {
                    if (!datum.HasBubbleInView(end, view) || !datum.IsBubbleVisibleInView(end, view)) continue;
                    var away = line.Direction * (which == 0 ? -1 : 1);
                    // The head may be led aside: it stands at the anchor of its leader, and the end of the leader is where that leaves the line.
                    var from = datum.GetLeader(end, view)?.Anchor ?? line.GetEndPoint(which);
                    var before = datum is Level ? Words.Ft() * view.Scale : 0;
                    found.Add((datum, Flat.Onto(view, from), new(Flat.Onto(view, from + away * ((wide - before) / 2)), away, (wide + before) / 2, datum is Level ? Around.Ft() * view.Scale : high / 2)));
                }
            }
            // One that is not drawn on this view has no ends here.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return found;
    }
}

/// <summary>
/// Room for words on a view: for tags and for the numbers of dimensions. Revit draws a number over the middle of its segment whether it
/// fits there or not, so one that lies on other words, on the line of another dimension or on the head of an axis is moved aside, to where
/// the view draws the least. The width of a number is judged by its letters.
/// </summary>
sealed class TextRoom(View view)
{
    /// <summary>How near a number may come to a line, and with its end to a line across it, millimetres of paper.</summary>
    const double Clear = 0.7, Across = 0.3;
    /// <summary>So much of a segment its number leaves free at both ends together: with less, the numbers of two segments read as one.</summary>
    const double Between = 1;
    /// <summary>So much of its room may be drawn over: a line that touches a corner of it, not one that goes through the words.</summary>
    const double Faint = 0.02;

    /// <summary>One number: which segment, the point Revit keeps for it, where it is drawn, and how long its segment is.</summary>
    /// <param name="Raised">How high over the line of the dimension the middle of its letters stands.</param>
    /// <param name="Out">Along the way out of its row when the segment is the last one there: 1 or -1 of <paramref name="Way"/>, otherwise 0.</param>
    sealed record Word(int N, XYZ Grip, XYZ Way, XYZ Up, Patch Drawn, double Raised, double Length, int Out);

    /// <summary>Where no words may lie, with the name of what is there: what other words and signs take, and the lines of dimensions and of tags.</summary>
    readonly List<(Patch Patch, string What)> taken = [.. Heads.On(view).Select(h => (h.Patch, h.Datum.Category.Name))], lines = [];
    readonly string sizes = Category.GetCategory(view.Document, BuiltInCategory.OST_Dimensions).Name;
    bool read, looked;
    Ink? ink;

    /// <summary>Takes in what the view draws now, before the new words come. No transaction may be open. A view that Revit makes no picture of is judged without one.</summary>
    public void Look(string at)
    {
        if (looked || !Picture.CanDraw(view)) return;
        looked = true;
        try { ink = Ink.Of(view, (view.Outline.Max.U - view.Outline.Min.U).Mm(), new UV(0, 0), at, Ink.Any, fine: 2); }
        catch (Exception e) when (e is Refusal or Autodesk.Revit.Exceptions.ApplicationException or IOException or InvalidDataException) { }
    }

    /// <summary>How much of a place the view has drawn over, a part of one.</summary>
    double Covered(Patch box)
    {
        double On(XYZ way) => (box.Centre - view.Origin).DotProduct(way).Mm() / view.Scale;
        double Half(XYZ way) => box.Reach(way, view.ViewDirection).Mm() / view.Scale;
        var (x, y, wide, high) = (On(view.RightDirection), On(view.UpDirection), Half(view.RightDirection), Half(view.UpDirection));
        return ink?.Share(new(x - wide, y - high, x + wide, y + high)) ?? 0;
    }

    /// <summary>Numbers that were tight where Revit had put them, and those of them for which no better place was found.</summary>
    public int Crossed { get; private set; }
    public int Left { get; private set; }

    public void Take(Patch box, string what) => taken.Add((box, what));

    /// <summary>A line that is there or is going to be drawn.</summary>
    /// <param name="across">It goes at right angles to the numbers: they fill their segments up to such lines.</param>
    /// <param name="what">Whose line it is, a dimension's when nothing is said.</param>
    public void Reserve(XYZ from, XYZ to, bool across = false, string? what = null)
    {
        if (Thread(from, to, (across ? Across : Clear).Ft() * view.Scale) is { } line) lines.Add((line, what ?? sizes));
    }

    Patch? Thread(XYZ from, XYZ to, double half) =>
        (Flat.Onto(view, from), Flat.Onto(view, to)) is var (a, b) && a.DistanceTo(b) > 1e-6 ? new((a + b) / 2, (b - a).Normalize(), a.DistanceTo(b) / 2, half) : null;

    /// <summary>What lies on a place, or nearer to it than that. Lines have their own room around them.</summary>
    IEnumerable<string> Met(Patch box, double apart)
    {
        var wide = box with { HalfLong = box.HalfLong + apart, HalfHigh = box.HalfHigh + apart };
        return taken.Where(t => wide.Over(t.Patch, view.ViewDirection)).Concat(lines.Where(l => box.Over(l.Patch, view.ViewDirection))).Select(t => t.What);
    }

    /// <param name="apart">How far from other words it has to be besides.</param>
    public bool Free(Patch box, double apart = 0) => !Met(box, apart).Any();

    /// <summary>A leader from one point to another would go through words.</summary>
    public bool Strikes(XYZ from, XYZ to) => Thread(from, to, 0) is { } leader && taken.Any(t => leader.Over(t.Patch, view.ViewDirection));

    /// <summary>What lies on these places, that which takes the most of them first.</summary>
    public IEnumerable<string> InWay(IEnumerable<Patch> places, double apart = 0) =>
        places.SelectMany(p => Met(p, apart).Distinct()).GroupBy(what => what).OrderByDescending(g => g.Count()).Select(g => g.Key);

    /// <summary>Of places in the order they are liked, the first free one where nothing is drawn, or else the first of those where the view draws the least.</summary>
    /// <param name="apart">How far from other words it has to be.</param>
    /// <param name="clean">Only where nothing is drawn.</param>
    public T? Best<T>(IEnumerable<T> places, Func<T, Patch> box, double apart = 0, bool clean = false) where T : class
    {
        var (best, least) = ((T?)null, double.MaxValue);
        foreach (var place in places.Where(p => Free(box(p), apart)))
        {
            var covered = Covered(box(place));
            if (covered <= Faint) return place;
            if (covered < least - Faint) (best, least) = (place, covered);
        }
        return clean ? null : best;
    }

    Patch Around(BoundingBoxXYZ box)
    {
        var (right, up) = (view.RightDirection, view.UpDirection);
        var corners = (from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select new XYZ(x, y, z)).ToList();
        double l = corners.Min(p => p.DotProduct(right)), r = corners.Max(p => p.DotProduct(right)), b = corners.Min(p => p.DotProduct(up)), t = corners.Max(p => p.DotProduct(up));
        return new(Flat.Onto(view, right * ((l + r) / 2) + up * ((b + t) / 2)), right, (r - l) / 2, (t - b) / 2);
    }

    /// <summary>Takes in the words that stand on the view already: tags, texts, marks, the numbers and lines of the dimensions that are not being placed.</summary>
    public void Read(ElementId? placing = null)
    {
        if (read) return;
        read = true;
        foreach (var e in new FilteredElementCollector(view.Document, view.Id).WhereElementIsNotElementType())
        {
            if (e.Id == placing) continue;
            if (e is Dimension and not SpotDimension)
                try
                {
                    var d = (Dimension)e;
                    taken.AddRange(Words(d).Select(w => (w.Drawn, sizes)));
                    if (d.Curve is Line line && Ends(d, line) is { } ends) Reserve(ends.From, ends.To);
                }
                // One of a sort that does not tell its places is no reason to stop.
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            else if (e is IndependentTag or TextNote or SpatialElementTag or SpotDimension && e.get_BoundingBox(view) is { } box) Take(Around(box), e.Category.Name);
        }
    }

    static (XYZ From, XYZ To)? Ends(Dimension d, Line line)
    {
        var all = DimensionKind.Pieces(d).Select(p => p is DimensionSegment s ? (At: s.Origin, Half: (s.Value ?? 0) / 2) : (At: ((Dimension)p).Origin, Half: (((Dimension)p).Value ?? 0) / 2))
            .Select(p => (Middle: (p.At - line.Origin).DotProduct(line.Direction), p.Half)).ToList();
        return all.Count == 0 ? null : (line.Origin + line.Direction * all.Min(p => p.Middle - p.Half), line.Origin + line.Direction * all.Max(p => p.Middle + p.Half));
    }

    /// <summary>Where the numbers of a dimension are drawn.</summary>
    public IEnumerable<Patch> Drawn(Dimension d) => Words(d).Select(w => w.Drawn);

    /// <param name="outwards">The way out of the row for a dimension of one segment at its end.</param>
    List<Word> Words(Dimension d, XYZ? outwards = null)
    {
        if (d.Curve is not Line line) return [];
        double high = (d.DimensionType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.5.Ft()) * view.Scale;
        var way = Holds.Forward(view, line.Direction);
        var up = view.ViewDirection.CrossProduct(way).Normalize();
        var words = new List<Word>();
        var pieces = DimensionKind.Pieces(d).ToList();
        // Segments go one after another along the line of the dimension.
        int Out(int i) => Math.Sign((pieces.Count == 1 ? outwards ?? XYZ.Zero : i == 0 ? -line.Direction : i == pieces.Count - 1 ? line.Direction : XYZ.Zero).DotProduct(way));
        foreach (var (piece, i) in pieces.Select((p, i) => (p, i)))
        {
            var (text, value, grip) = piece switch
            {
                DimensionSegment s when s.IsTextPositionAdjustable() => (s.Prefix + (s.ValueOverride is { Length: > 0 } o ? o : s.ValueString) + s.Suffix, s.Value, s.TextPosition),
                Dimension one when one.IsTextPositionAdjustable() => (one.Prefix + (one.ValueOverride is { Length: > 0 } o ? o : one.ValueString) + one.Suffix, one.Value, one.TextPosition),
                _ => default,
            };
            // The words stand on the point by which a person drags them, their letters a little above it: measured by the box of a dimension.
            if (string.IsNullOrEmpty(text) || grip is null) continue;
            var drawn = new Patch(Flat.Onto(view, grip) + up * (high * 0.72), way, (text.Length * 0.76 + 0.1) * high / 2, high * 0.6);
            words.Add(new(i + 1, grip, way, up, drawn, (drawn.Centre - line.Origin).DotProduct(up), value ?? 0, Out(i)));
        }
        return words;
    }

    /// <summary>The numbers of a chain just made that have to move, and where to, as segments of dimension.change.</summary>
    public JsonArray Place(Dimension d, XYZ? outwards = null)
    {
        Read(d.Id);
        var (moves, tight) = (new JsonArray(), new List<(Word Word, bool Fits)>());
        // Those that are well where they are keep their places: another one must not push them off.
        foreach (var word in Words(d, outwards))
        {
            var fits = word.Drawn.HalfLong * 2 + Between.Ft() * view.Scale <= word.Length && Free(word.Drawn);
            if (!fits) Crossed++;
            if (fits && Covered(word.Drawn) <= Faint) Take(word.Drawn, sizes);
            else tight.Add((word, fits));
        }
        // Where one has gone from there may be room for another, so they are asked twice. Those that have found nothing then stand closer to others than is good.
        foreach (var last in new[] { false, false, true })
            foreach (var one in tight.ToList())
            {
                var word = one.Word;
                Patch At(XYZ by) => word.Drawn with { Centre = word.Drawn.Centre + by };
                // One that has no place yet may have to stay where it is.
                bool Kept(XYZ by) => !tight.Any(t => t.Word != word && At(by).Over(t.Word.Drawn, view.ViewDirection));
                var along = Along(word).Where(Kept).ToList();
                // A number that has its room does not leave its segment for a clean place, only goes along it.
                var move = one.Fits ? Best(along.Prepend(XYZ.Zero), At) : Aside(word, At, along, Kept, last);
                if (move is null && !last) continue;
                if (last) Left++;
                tight.Remove(one);
                Take(At(move ?? XYZ.Zero), sizes);
                if (move is { } by && !by.IsZeroLength()) moves.Add(new JsonObject { ["n"] = word.N, ["text_mm"] = Flat.Point(view, word.Grip + by) });
            }
        return moves;
    }

    /// <summary>Where a number that has no room goes. It stands off the others by the height of its letters, or as far as it can.</summary>
    XYZ? Aside(Word word, Func<XYZ, Patch> at, List<XYZ> along, Func<XYZ, bool> kept, bool last)
    {
        double high = High(word), aside = word.Length / 2 + word.Drawn.HalfLong + high / 4;
        // Over the numbers of its row; as far on the other side of the line as they stand on this one; the same closer, for rows that are near to each other.
        double over = high * 2.12, under = -2 * word.Raised, low = high * 1.6, below = -(word.Raised + word.Drawn.HalfHigh + 1.2 * Clear.Ft() * view.Scale);
        List<XYZ> Places(params (double Along, double Up)[] all) => all.Select(p => word.Way * p.Along + word.Up * p.Up).Where(kept).ToList();
        List<XYZ> near = [.. along, .. word.Out == 0 ? [] : Places((word.Out * aside, 0)), .. Places((0, over), (0, under), (aside, 0), (-aside, 0), (aside, over), (-aside, over), (aside, under), (-aside, under),
            (0, low), (0, below), (aside, low), (-aside, low), (aside, below), (-aside, below))];
        // Past the next row, only when there is nothing better: the numbers of that row have to go there.
        var far = Places((0, over * 2), (aside, over * 2), (-aside, over * 2));
        return last ? Best(near.Concat(far), at) : Best(along, at, high * 0.4, clean: true) ?? Best(near, at, high * 0.9, clean: true) ?? Best(near, at, high * 0.4, clean: true)
            ?? Best(far, at, high * 0.9, clean: true) ?? Best(near.Concat(far), at, high * 0.4);
    }

    static double High(Word word) => word.Drawn.HalfHigh / 0.6;

    /// <summary>Along its own segment while that is long enough, the nearest first.</summary>
    static IEnumerable<XYZ> Along(Word word)
    {
        double high = High(word), spare = word.Length / 2 - word.Drawn.HalfLong;
        for (var by = high / 2; by <= spare; by += high / 2)
        {
            yield return word.Way * by;
            yield return word.Way * -by;
        }
    }
}
