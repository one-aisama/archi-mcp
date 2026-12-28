using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Where something is drawn on a sheet or a view, as a person sees it: found in a picture, whatever draws it there.
/// Everything is in millimetres of paper from the corner the picture is counted from.
/// </summary>
sealed class Ink
{
    /// <summary>What counts as drawn, by its brightness out of 255: lines and words, or anything that is not white.</summary>
    public const int Lines = 160, Any = 245;

    readonly int wide, high;
    readonly bool[] drawn;
    /// <summary>The lower left corner of the picture and the size of its pixel, mm.</summary>
    readonly double left, low, across, up;

    Ink(byte[] file, BoundingBoxUV shown, UV corner, int light)
    {
        int At(int place) => BitConverter.ToInt32(file, place);
        (wide, high) = (At(18), At(22));
        var (from, bytes) = (At(10), BitConverter.ToInt16(file, 28) / 8);
        if (bytes is not (3 or 4) || high <= 0) throw new InvalidDataException($"{bytes * 8} bits, height {high}");
        var line = (wide * bytes + 3) / 4 * 4;
        drawn = new bool[wide * high];
        // Lines are told from the bottom up, as heights on a sheet are.
        for (int y = 0; y < high; y++)
            for (int x = 0; x < wide; x++)
                drawn[y * wide + x] = from + y * line + x * bytes is var p && file[p] + file[p + 1] + file[p + 2] < 3 * light;
        (across, up) = ((shown.Max.U - shown.Min.U).Mm() / wide, (shown.Max.V - shown.Min.V).Mm() / high);
        (left, low) = ((shown.Min.U - corner.U).Mm(), (shown.Min.V - corner.V).Mm());
    }

    /// <summary>No transaction may be open: Revit draws only what is kept.</summary>
    /// <param name="width">How wide the paper is, mm.</param>
    /// <param name="corner">The point everything is counted from.</param>
    /// <param name="fine">Pixels in a millimetre. Revit draws the thinnest line one pixel wide, and twice as many pixels take twice the time.</param>
    public static Ink Of(View view, double width, UV corner, string at, int light = Lines, double fine = 1)
    {
        Ink? made = null;
        Picture.Shoot(view.Document, view, Math.Clamp((int)(width * fine), 400, 4000), at, ImageFileType.BMP, file => made = new(File.ReadAllBytes(file.FullName), view.Outline, corner, light));
        return made!;
    }

    /// <summary>Takes away lines that go through more than 0.6 of the picture and tells where they were: the frame of a sheet, the edge of the paper.</summary>
    public (List<double> Across, List<double> Up) TakeLong()
    {
        var rows = Enumerable.Range(0, high).Where(y => Enumerable.Range(0, wide).Count(x => drawn[y * wide + x]) > 0.6 * wide).ToList();
        var columns = Enumerable.Range(0, wide).Where(x => Enumerable.Range(0, high).Count(y => drawn[y * wide + x]) > 0.6 * high).ToList();
        foreach (var y in rows) Array.Clear(drawn, y * wide, wide);
        foreach (var x in columns) for (int y = 0; y < high; y++) drawn[y * wide + x] = false;
        return (rows.Select(y => low + (y + 0.5) * up).ToList(), columns.Select(x => left + (x + 0.5) * across).ToList());
    }

    /// <summary>What is drawn within a rectangle takes this much, or null when nothing is.</summary>
    public PaperBox? Within(PaperBox there)
    {
        int X(double mm) => (int)Math.Round(Math.Clamp((mm - left) / across, 0, wide));
        int Y(double mm) => (int)Math.Round(Math.Clamp((mm - low) / up, 0, high));
        var (from, to, bottom, top) = (X(there.X1), X(there.X2), Y(there.Y1), Y(there.Y2));
        int least = int.MaxValue, most = -1, lowest = int.MaxValue, highest = -1;
        for (int y = bottom; y < top; y++)
            for (int x = from; x < to; x++)
                if (drawn[y * wide + x]) (least, most, lowest, highest) = (Math.Min(least, x), Math.Max(most, x), Math.Min(lowest, y), Math.Max(highest, y));
        return most < 0 ? null : new(left + least * across, low + lowest * up, left + (most + 1) * across, low + (highest + 1) * up);
    }

    public PaperBox? All => Within(new(double.MinValue, double.MinValue, double.MaxValue, double.MaxValue));

    /// <summary>How much of a rectangle is drawn over, a part of one.</summary>
    public double Share(PaperBox there)
    {
        int X(double mm) => (int)Math.Clamp(mm, 0, wide);
        int Y(double mm) => (int)Math.Clamp(mm, 0, high);
        var (from, to, bottom, top) = (X((there.X1 - left) / across), X(Math.Ceiling((there.X2 - left) / across)), Y((there.Y1 - low) / up), Y(Math.Ceiling((there.Y2 - low) / up)));
        int all = 0, dark = 0;
        for (int y = bottom; y < top; y++)
            for (int x = from; x < to; x++, all++)
                if (drawn[y * wide + x]) dark++;
        return all == 0 ? 0 : (double)dark / all;
    }
}
