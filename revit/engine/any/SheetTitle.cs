using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The title of a view on its sheet: its words, its line and the place where it stands.</summary>
static class SheetTitle
{
    /// <summary>Between a drawing and its title when nobody says, mm.</summary>
    public const double Usual = 5;
    /// <summary>What lies over something by less than this only touches it, mm.</summary>
    const double Hair = 1;

    public static readonly Field Type = Field.Ref<ElementType>("type", "Viewport type: it decides whether the title has a line, has none, or there is no title", IsType) with { Optional = true };
    public static readonly Field Asked = new("title", Kind.Group, "View title on the sheet")
    {
        Optional = true, Of = "view", Echoes = "center_mm",
        Item =
        [
            new("place", Kind.Choice, "above: over what is drawn in the view, centered; below: under it") { Options = ["above", "below"], Optional = true },
            Field.Mm("gap_mm", $"Clearance between the drawing and the title for place; not named: {Usual:0}", 0, 1000) with { Optional = true },
            new("center_mm", Kind.Point, "Or by a point: the center of the title on the sheet [x, y], mm") { Optional = true, Of = "place" },
            Field.Mm("line_mm", "Length of the title line; null: by the length of the text", 1, 1000) with { Optional = true, None = true },
            new("text", Kind.Text, "Text; null: the view name") { Optional = true, None = true },
        ],
    };

    static bool IsType(Element e) => e.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_LABEL) is not null;

    /// <summary>What the title takes on the sheet, or null when the view has none.</summary>
    public static PaperBox? Box(Viewport port) => port.GetLabelOutline() is { IsEmpty: false } o ? new PaperBox((o.MinimumPoint, o.MaximumPoint)) : null;

    static View ViewOf(Viewport port) => (View)port.Document.GetElement(port.ViewId);
    static Parameter? Words(Viewport port) => ViewOf(port).get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
    static string Called(Viewport port) => $"Title '{(Words(port)?.AsString() is { Length: > 0 } text ? text : ViewOf(port).Name)}'";

    public static JsonObject? Read(Viewport port) => Box(port) is not { } box ? null : new()
    {
        ["center_mm"] = Draw.Array(Middle(box).X, Middle(box).Y), ["line_mm"] = Wire.Tidy(port.LabelLineLength.Mm()), ["text"] = Words(port)?.AsString() is { Length: > 0 } text ? text : null,
    };

    static (double X, double Y) Middle(PaperBox box) => (Wire.Tidy((box.X1 + box.X2) / 2), Wire.Tidy((box.Y1 + box.Y2) / 2));

    /// <summary>Writes what is named, but the place only as a point, see <see cref="Settle"/>.</summary>
    public static void Write(Viewport port, Args a)
    {
        var doc = port.Document;
        doc.Regenerate();
        if (Box(port) is null)
            throw new Refusal("bad_args", $"View '{ViewOf(port).Name}' has no title on the sheet: its type is '{doc.GetElement(port.GetTypeId()).Name}'. With a title: "
                + string.Join(", ", port.GetValidTypes().Select(doc.GetElement).Where(t => t.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_LABEL)?.AsInteger() > 0).Select(t => $"'{t.Name}'").Order()), a.At);
        if (a.Names("text")) Words(port)?.Set(a.TextOr("text") ?? "");
        if (a.Has("line_mm")) port.LabelLineLength = a.Number("line_mm").Ft();
        else if (a.Names("line_mm"))
        {
            // Beside the shortest line only the words are left to tell where the title ends.
            port.LabelLineLength = 1.0.Ft();
            doc.Regenerate();
            port.LabelLineLength = Math.Max(1, Box(port)!.Value.X2 - (port.GetBoxOutline().MinimumPoint.X + port.LabelOffset.X).Mm()).Ft();
            a.Yield("line_mm", Wire.Tidy(port.LabelLineLength.Mm()));
        }
        doc.Regenerate();
        if (!a.Has("center_mm")) return;
        var ((x, y), now) = (a.Point("center_mm"), Middle(Box(port)!.Value));
        port.LabelOffset += new XYZ((x - now.X).Ft(), (y - now.Y).Ft(), 0);
        doc.Regenerate();
    }

    /// <summary>
    /// Finds the place of the title on trial and puts it into the request as a point. The title keeps off its own drawing, the
    /// frame and the stamp. Of what else it lies on it is only told: that may be moved next.
    /// </summary>
    /// <param name="make">Puts the view on the sheet as it is asked for.</param>
    public static void Settle(Work work, Args a, Func<Viewport> make)
    {
        var title = a.Group(Asked.Name)!;
        if (title.Has("place") && title.Has("center_mm")) throw new Refusal("bad_args", "Give the title position in one way only: place or center_mm", title.Where("center_mm"));
        if (title.Has("gap_mm") && !title.Has("place")) throw new Refusal("bad_args", "The gap_mm clearance is measured together with place", title.Where("gap_mm"));
        var sheet = work.Get<ViewSheet>(a, "sheet");
        var frames = SheetKind.Blocks(sheet).Select(b => SheetFrame.Of(b, sheet, () => StampPicture.Try(work, b, title.At))).ToList();
        if (frames.Contains(null)) work.Say("The sheet frame could not be made out: check in the sheet picture whether the title goes beyond it and onto the title block");
        Viewport port = null!;
        var (x, y) = work.Transact.Look("Archi: title position", title.At, () => port = make(), () => Middle(Place(work, port, title, frames.OfType<SheetFrame>().ToList())));
        foreach (var name in new[] { "place", "gap_mm" }) title.Json.Remove(name);
        title.Yield("center_mm", Draw.Array(x, y));
    }

    static PaperBox Place(Work work, Viewport port, Args a, List<SheetFrame> frames)
    {
        var (box, own, called, at) = (Box(port)!.Value, new DrawnView(port, a.At), Called(port), a.Where(a.Has("place") ? "place" : "center_mm"));
        if (a.TextOr("place") is { } place)
        {
            if (own.All is not { } drawn) throw new Refusal("bad_args", $"Nothing is drawn in view '{ViewOf(port).Name}': give the title position as a point, center_mm", at);
            var gap = a.Has("gap_mm") ? a.Number("gap_mm") : Usual;
            box = box.By((drawn.X1 + drawn.X2 - box.X1 - box.X2) / 2, place == "above" ? drawn.Y2 + gap - box.Y1 : drawn.Y1 - gap - box.Y2);
            foreach (var field in frames.Select(f => f.Field))
            {
                if (box.Wide > field.Wide) throw new Refusal("bad_args", $"{called} of length {box.Wide:0} mm does not fit in the sheet frame, which has {field.Wide:0} mm: shorten text or line_mm", at);
                var along = Math.Max(field.X1 - box.X1, 0) - Math.Max(box.X2 - field.X2, 0);
                if (Math.Abs(along) > 0) work.Say($"{called} is not centered under the drawing but {Math.Abs(along):0.#} mm {(along > 0 ? "to the right" : "to the left")}: otherwise it goes beyond the sheet frame");
                box = box.By(along, 0);
            }
        }
        foreach (var frame in frames)
        {
            if (box.Beyond(frame.Field) is > Hair and var beyond)
                throw new Refusal("bad_args", $"{called} goes beyond the sheet frame by {beyond:0.#} mm: move the view (center_mm), take another position or reduce the clearance", at);
            if (frame.Stamp(box) is { } stamp) throw new Refusal("bad_args", $"{called} lies on the title block, {stamp.Wide:0} × {stamp.High:0} mm: move the view (center_mm) or take another position", at);
        }
        if (own.Under(box) is { Wide: > Hair, High: > Hair } over)
            throw new Refusal("bad_args", $"{called} lies on its own drawing, {over.Wide:0} × {over.High:0} mm: take another point or place", at);
        foreach (var (what, both) in Others(port, box, a.At))
            if (both is { Wide: > Hair, High: > Hair }) work.Say($"{called} lies on {what}, {both.Wide:0} × {both.High:0} mm");
        return box;
    }

    /// <summary>What else on the sheet lies under a title of this view.</summary>
    static IEnumerable<(string What, PaperBox Both)> Others(Viewport port, PaperBox box, string at)
    {
        var (doc, sheet) = (port.Document, (ViewSheet)port.Document.GetElement(port.SheetId));
        foreach (var other in sheet.GetAllViewports().Where(i => i != port.Id).Select(doc.GetElement).Cast<Viewport>())
        {
            if (new DrawnView(other, at).Under(box) is { } drawn) yield return ($"view '{ViewOf(other).Name}'", drawn);
            if (Box(other) is { } title) yield return ($"title of view '{ViewOf(other).Name}'", title.With(box));
        }
        foreach (var e in new FilteredElementCollector(doc, sheet.Id).WherePasses(new ElementMulticlassFilter([typeof(ScheduleSheetInstance), typeof(TextNote)])))
            if (e is not ScheduleSheetInstance { IsTitleblockRevisionSchedule: true } && e.get_BoundingBox(sheet) is { } its)
                yield return (e is TextNote note ? $"text '{Short(note.Text)}'" : $"table '{e.Name}'", new PaperBox((its.Min, its.Max)).With(box));

        static string Short(string text) => text.Trim().Split('\r', '\n')[0] is var line && line.Length > 40 ? line[..40] + "…" : line;
    }
}
