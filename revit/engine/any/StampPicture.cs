using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Where a title block draws something: the stamp, the tables beside the frame. Revit does not give these lines to
/// programs, so they are looked at in a picture of a sheet that has nothing else on it. The frame and the edge of the
/// paper do not count: a view may be as large as they are.
/// </summary>
sealed class StampPicture
{
    /// <summary>A view that ends at a line of the stamp does not lie over it, mm.</summary>
    const double Hair = 1.5;

    readonly Ink ink;
    /// <summary>The room within the frame: within the innermost lines that go along the whole sheet.</summary>
    public PaperBox Field { get; }

    StampPicture(Ink ink, double wide, double high)
    {
        this.ink = ink;
        var (rows, columns) = ink.TakeLong();
        static (double, double) Between(List<double> lines, double size) => (lines.Where(l => l < size / 2).DefaultIfEmpty(0).Max(), lines.Where(l => l > size / 2).DefaultIfEmpty(size).Min());
        var ((x1, x2), (y1, y2)) = (Between(columns, wide), Between(rows, high));
        Field = new(x1, y1, x2, y2);
    }

    /// <summary>What sets this title block apart from others of its type: its own values may show and hide parts of the stamp.</summary>
    public static string KeyOf(FamilyInstance block) => $"{block.GetTypeId()} {string.Join(' ', Set(block).Select(p => $"{p.Id}={p.Value()}"))}";
    static Parameter[] Set(FamilyInstance block) => block.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && p.HasValue && p.StorageType is StorageType.Integer or StorageType.Double).OrderBy(p => p.Id.Value).ToArray();

    /// <summary>Null when Revit draws no picture.</summary>
    public static StampPicture? Try(Work work, FamilyInstance block, string at)
    {
        try { return Of(work, block, at); }
        catch (Exception e) when (e is Refusal or Autodesk.Revit.Exceptions.ApplicationException or IOException or InvalidDataException) { return null; }
    }

    static StampPicture Of(Work work, FamilyInstance block, string at)
    {
        ViewSheet sheet = null!;
        return work.Transact.Look("Archi: title block", at, () =>
        {
            sheet = ViewSheet.Create(work.Doc, block.GetTypeId());
            work.Doc.Regenerate();
            foreach (var p in Set(block)) SheetKind.Block(sheet)?.get_Parameter(p.Definition)?.Take(p.Value()!);
        }, () =>
        {
            var paper = SheetKind.Block(sheet)?.get_BoundingBox(sheet) ?? throw new Refusal("not_supported", $"Title block '{block.Name}' has no dimensions", at);
            var (wide, high) = ((paper.Max.X - paper.Min.X).Mm(), (paper.Max.Y - paper.Min.Y).Mm());
            return new StampPicture(Ink.Of(sheet, wide, new(paper.Min.X, paper.Min.Y), at), wide, high);
        });
    }

    /// <summary>What the title block draws within a rectangle, or null when it draws nothing there. Millimetres from the lower left corner of the title block.</summary>
    public PaperBox? Within(PaperBox there) => ink.Within(new(there.X1 + Hair, there.Y1 + Hair, there.X2 - Hair, there.Y2 - Hair));
}

/// <summary>A title block where it lies on its sheet: the room its frame leaves, and what it draws itself. Millimetres from the zero of the sheet.</summary>
sealed class SheetFrame(StampPicture picture, PaperBox block)
{
    public PaperBox Field { get; } = picture.Field.By(block.X1, block.Y1);
    /// <summary>What the title block draws within a rectangle. The columns beside the frame do not count: whatever reaches them goes beyond the frame.</summary>
    public PaperBox? Stamp(PaperBox there) => there.With(Field) is { Wide: > 0, High: > 0 } both ? picture.Within(both.By(-block.X1, -block.Y1))?.By(block.X1, block.Y1) : null;
    /// <summary>The largest part of that room beside the stamp or over it.</summary>
    public PaperBox Free => Stamp(Field) is not { } stamp ? Field : new[] { Field with { Y1 = stamp.Y2 }, Field with { X2 = stamp.X1 }, Field with { X1 = stamp.X2 }, Field with { Y2 = stamp.Y1 } }.MaxBy(b => b.Wide * b.High);

    public static SheetFrame? Of(FamilyInstance block, ViewSheet sheet, Func<StampPicture?> look) =>
        block.get_BoundingBox(sheet) is { } box && look() is { } picture ? new(picture, new PaperBox((box.Min, box.Max))) : null;
}
