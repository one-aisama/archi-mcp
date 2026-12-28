using System;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// How much room a text takes on paper. Revit tells it to nobody, and cuts off without a word what does not go into its cell; so the letters
/// are measured by Windows in the font of the type.
/// </summary>
sealed class Letters
{
    /// <summary>Measured this big, a font is not fitted to the dots of a screen.</summary>
    const int Fine = 2048;
    /// <summary>Revit fits it to dots of its own: in five fonts texts came out wider by up to so much, and bold ones of a font that has no bold letters by more.</summary>
    const double Dots = 1.015, Thickened = 1.06;

    readonly string font;
    readonly bool bold, italic;
    readonly double size, wide;

    public Letters(Element? type)
    {
        double Number(BuiltInParameter p, double otherwise) => type?.get_Parameter(p)?.AsDouble() ?? otherwise;
        bool Is(BuiltInParameter p) => type?.get_Parameter(p)?.AsInteger() == 1;
        (font, bold, italic) = (type?.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString() ?? "Arial", Is(BuiltInParameter.TEXT_STYLE_BOLD), Is(BuiltInParameter.TEXT_STYLE_ITALIC));
        (size, wide) = (Number(BuiltInParameter.TEXT_SIZE, 0).Mm(), Number(BuiltInParameter.TEXT_WIDTH_SCALE, 1));
    }

    /// <summary>The width of a text in one line and the height of the line, in millimetres on a sheet.</summary>
    public (double Wide, double High) Takes(string text, bool heavy = false)
    {
        heavy |= bold;
        var (dc, face) = (CreateCompatibleDC(0), CreateFontW(-Fine, 0, 0, 0, heavy ? 700 : 400, italic ? 1u : 0, 0, 0, 1, 0, 0, 0, 0, font));
        try
        {
            SelectObject(dc, face);
            // What Revit calls the size of a text is the height of its capitals, whatever the font.
            GetGlyphOutlineW(dc, 'H', 0, out var capital, 0, 0, new() { XX = 1 << 16, YY = 1 << 16 });
            var scale = size / (capital.High > 0 ? capital.High : 0.716 * Fine);
            return GetTextExtentPoint32W(dc, text, text.Length, out var got) ? (got.X * scale * wide * (heavy ? Thickened : Dots), got.Y * scale) : default;
        }
        finally { DeleteDC(dc); DeleteObject(face); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Extent { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Glyph { public int Wide, High, X, Y; public short NextX, NextY; }
    [StructLayout(LayoutKind.Sequential)] struct Turn { public int XX, XY, YX, YY; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr like);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr thing);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr thing);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool GetTextExtentPoint32W(IntPtr dc, string text, int length, out Extent size);
    [DllImport("gdi32.dll")] static extern uint GetGlyphOutlineW(IntPtr dc, uint letter, uint what, out Glyph size, uint room, IntPtr into, in Turn by);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFontW(int height, int width, int slope, int turn, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);
}
