using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A rectangle on a sheet, millimetres from its zero.</summary>
readonly record struct PaperBox(double X1, double Y1, double X2, double Y2)
{
    public PaperBox((XYZ Min, XYZ Max) of) : this(of.Min.X.Mm(), of.Min.Y.Mm(), of.Max.X.Mm(), of.Max.Y.Mm()) { }
    /// <summary>What both of them take; without width or height when they do not meet.</summary>
    public PaperBox With(PaperBox o) => new(Math.Max(X1, o.X1), Math.Max(Y1, o.Y1), Math.Min(X2, o.X2), Math.Min(Y2, o.Y2));
    public PaperBox By(double x, double y) => new(X1 + x, Y1 + y, X2 + x, Y2 + y);
    /// <summary>How far it goes out of another one through the side where that is the most; below zero while it is inside.</summary>
    public double Beyond(PaperBox o) => new[] { o.X1 - X1, o.Y1 - Y1, X2 - o.X2, Y2 - o.Y2 }.Max();
    public double Wide => X2 - X1;
    public double High => Y2 - Y1;
    public JsonArray Size => Draw.Array(Math.Round(Wide, 1), Math.Round(High, 1));
}

/// <summary>
/// What a view draws on its sheet. The box Revit tells takes in the whole crop, empty or not, so what is really there is
/// looked at in a picture, and only when somebody asks. No transaction may be open then.
/// </summary>
sealed class DrawnView(Viewport port, string at)
{
    readonly View view = (View)port.Document.GetElement(port.ViewId);
    /// <summary>All the room the view may take, with the notes around it.</summary>
    public PaperBox Room { get; } = new(SheetViewKind.Shown(port, null));
    Ink? ink;
    bool looked;

    Ink? Look()
    {
        if (looked) return ink;
        looked = true;
        // A camera fills all of its frame, and a view that is turned on its sheet lies in its own picture another way.
        if (view is View3D { IsPerspective: true } || port.Rotation != ViewportRotation.None || !Picture.CanDraw(view)) return null;
        // The picture covers the outline of the view, and that is what the room on the sheet holds.
        try { return ink = Ink.Of(view, Room.Wide, new(view.Outline.Min.U - Room.X1.Ft(), view.Outline.Min.V - Room.Y1.Ft()), at, Ink.Any); }
        catch (Exception e) when (e is Refusal or Autodesk.Revit.Exceptions.ApplicationException or IOException or InvalidDataException) { return null; }
    }

    /// <summary>Null when the view is empty.</summary>
    public PaperBox? All => Look() is { } seen ? seen.All : Room;

    /// <summary>What the view draws within a rectangle, or null when nothing.</summary>
    public PaperBox? Under(PaperBox there) => Room.With(there) is not { Wide: > 0, High: > 0 } both ? null : Look() is { } seen ? seen.Within(both) : both;
}
