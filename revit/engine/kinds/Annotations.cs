using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How two numbers [x, y] name a place on a flat view.</summary>
static class Flat
{
    public const string Told = "On a plan this is model x, y; on a sheet and drafting view, from their origin; on a section and elevation, x is to the right across the view from the project origin, y is the elevation";

    public static View View(Work work, Args a, string field = "view")
    {
        var view = work.Get<View>(a, field);
        return view is ViewPlan or ViewSheet or ViewDrafting or ViewSection ? view
            : throw new Refusal("not_supported", "In a 3D view and in a schedule a point [x, y] does not define a place: a plan, section, elevation, detail, drafting view or sheet is needed", a.Where(field));
    }

    public static XYZ At(View view, (double X, double Y) p) => view is ViewSection
        ? view.RightDirection * p.X.Ft() + view.UpDirection * p.Y.Ft() + view.ViewDirection * view.Origin.DotProduct(view.ViewDirection)
        : Plan.At(p, (view as ViewPlan)?.GenLevel.ProjectElevation ?? 0);

    public static JsonArray Point(View view, XYZ at) => view is ViewSection ? new(at.DotProduct(view.RightDirection).Mm(), at.DotProduct(view.UpDirection).Mm()) : Plan.Point(at);

    /// <summary>A view that shows the model or a drawing flat and can carry dimensions; sheets and templates cannot.</summary>
    public static bool Takes(Element e) => e is ViewPlan or ViewSection or ViewDrafting && e is View { IsTemplate: false };

    /// <summary>The same point brought onto the plane of the view.</summary>
    public static XYZ Onto(View view, XYZ p) => view is ViewSection
        ? p - view.ViewDirection * (p - view.Origin).DotProduct(view.ViewDirection)
        : new XYZ(p.X, p.Y, (view as ViewPlan)?.GenLevel.ProjectElevation ?? 0);

    /// <summary>The corners of a checked contour, laid on the view.</summary>
    public static XYZ[] Outline(View view, Args a, string field = "contour_mm") => Plan.Outline(a, name: field).Select(p => At(view, (p.X.Mm(), p.Y.Mm()))).ToArray();

    /// <summary>The same place on the view, at whatever depth the points are.</summary>
    public static bool Near(View view, XYZ a, XYZ b)
    {
        return Along(view, a - b).GetLength().Mm() <= Sheet.LengthTolerance;
    }

    /// <summary>The part of a shift that is seen on the view.</summary>
    public static XYZ Along(View view, XYZ by) => by - view.ViewDirection * by.DotProduct(view.ViewDirection);
}

/// <summary>What is drawn on top of a flat view at a point [x, y].</summary>
abstract class AnnotationKind : ElementKind
{
    public override string Group => "annotation";

    protected static Field ViewField => Field.Ref<View>("view", "Plan, section, elevation, detail, drafting view or sheet", v => v is View { IsTemplate: false });
    protected static Field PositionField => new("position_mm", Kind.Point, $"Place [x, y], mm. {Flat.Told}") { Moves = true };

    protected static View ViewOf(Work work, Args a) => Flat.View(work, a);
    protected static XYZ At(View view, Args a) => Flat.At(view, a.Point("position_mm"));
    protected static JsonNode Place(View view, XYZ at) => Flat.Point(view, at);
}

sealed class TextNoteKind : AnnotationKind
{
    public override string Name => "text_note";
    public override string Title => "text: multiline, with leaders, of a set width, rotated, with bold and underlined pieces";
    public override string Synonyms => "text note, note, annotation, label, leader text, "
        + "write text, comment, general notes";
    public override bool Is(Element e) => e is TextNote;
    public override Field[] Fields =>
    [
        ViewField, PositionField, new("text", Kind.Text, "Text, lines are separated by a line break"),
        Field.Ref<TextNoteType>("type", "Text type") with { Optional = true },
        Field.Mm("width_mm", "Width of the text box on the sheet: longer text wraps", 1, 5000) with { Optional = true },
        new("align", Kind.Choice, "Alignment; position_mm is the left edge, middle or right edge of the top line") { Options = Aligns, Optional = true },
        new("angle_deg", Kind.Number, "Rotation of the text in the view, degrees counterclockwise") { Optional = true, Min = -360, Max = 360, Moves = true },
        new("leaders", Kind.List, "Leaders; Archi picks the side by whether the end is left or right of the text")
        {
            Optional = true, Of = "view",
            Item = [new("end_mm", Kind.Point, $"Leader end [x, y], mm. {Flat.Told}"), Field.Mm("elbow_x_mm", "Elbow: x only, Revit keeps the elbow height by the text line") with { Optional = true }],
        },
        new("styles", Kind.List, "Highlighted pieces of the text: each is named by its own words from text")
        {
            Optional = true, Key = "part", Sparse = true, Of = "text",
            Item = [new("part", Kind.Text, "Words from text"), new("bold", Kind.Bool, "Bold") { Optional = true, Otherwise = false },
                new("italic", Kind.Bool, "Italic") { Optional = true, Otherwise = false }, new("underline", Kind.Bool, "Underlined") { Optional = true, Otherwise = false }],
        },
    ];

    public override Element Create(Work work, Args a)
    {
        var view = ViewOf(work, a);
        var type = a.Has("type") ? work.Get<TextNoteType>(a, "type").Id : work.Doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
        using var options = new TextNoteOptions(type);
        if (a.Has("align")) options.HorizontalAlignment = Align(a);
        var note = TextNote.Create(work.Doc, view.Id, At(view, a), a.Text("text"), options);
        Arrange(work, note, view, a, _ => true);
        return note;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("view")) return false;
        var note = (TextNote)e;
        var view = (View)work.Doc.GetElement(note.OwnerViewId);
        if (a.New("type")) note.ChangeTypeId(work.Get<TextNoteType>(a, "type").Id);
        if (a.New("text")) Reword(note, a.Text("text"));
        // Revit sets the width by the new text and drags the leaders along with the note: what was not named is not demanded,
        // and the ends of the leaders go back to what they point at.
        var redone = a.New("text") || a.New("type");
        var moved = redone || a.New("position_mm") || a.New("width_mm") || a.New("angle_deg") || a.New("align");
        var relaid = moved && !a.New("leaders") && a.Json["leaders"] is JsonArray;
        if (redone && !a.New("width_mm")) a.Json.Remove("width_mm");
        if (relaid)
            foreach (var leader in a.Json["leaders"]!.AsArray()) leader!.AsObject().Remove("elbow_x_mm");
        if (a.New("align")) note.HorizontalAlignment = Align(a);
        if (a.New("position_mm") || a.New("align")) note.Coord = At(view, a);
        Arrange(work, note, view, a, field => a.New(field) || relaid && field == "leaders");
        return true;
    }

    static readonly string[] Aligns = ["left", "center", "right"];
    static HorizontalTextAlignment Align(Args a) => Enum.Parse<HorizontalTextAlignment>(a.Text("align"), ignoreCase: true);

    static double Angle(View view, TextNote note) => Math.Atan2(note.BaseDirection.DotProduct(view.UpDirection), note.BaseDirection.DotProduct(view.RightDirection)) * 180 / Math.PI;

    static void Arrange(Work work, TextNote note, View view, Args a, Func<string, bool> wanted)
    {
        var doc = note.Document;
        if (a.Has("width_mm") && wanted("width_mm"))
        {
            var width = a.Number("width_mm").Ft();
            double least = TextElement.GetMinimumAllowedWidth(doc, note.GetTypeId()), most = TextElement.GetMaximumAllowedWidth(doc, note.GetTypeId());
            note.Width = width >= least && width <= most ? width : throw new Refusal("bad_args", $"Text width of this type: from {least.Mm():0} to {most.Mm():0} mm", a.Where("width_mm"));
        }
        if (a.Has("angle_deg") && wanted("angle_deg"))
        {
            doc.Regenerate();
            var turn = Math.IEEERemainder(a.Number("angle_deg") - Angle(view, note), 360);
            if (Math.Abs(turn) > 1e-6) ElementTransformUtils.RotateElement(doc, note.Id, Line.CreateBound(note.Coord, note.Coord + view.ViewDirection), turn * Math.PI / 180);
        }
        if (a.Has("styles") && wanted("styles")) Style(work, note, a);
        if (!a.Has("leaders") || !wanted("leaders")) return;
        note.RemoveLeaders();
        foreach (var asked in a.List("leaders"))
        {
            doc.Regenerate();
            var end = Flat.At(view, asked.Point("end_mm"));
            var leader = note.AddLeader((end - note.Coord).DotProduct(view.RightDirection) < 0 ? TextNoteLeaderTypes.TNLT_STRAIGHT_L : TextNoteLeaderTypes.TNLT_STRAIGHT_R);
            if (asked.Has("elbow_x_mm")) leader.Elbow = Flat.At(view, (asked.Number("elbow_x_mm"), Flat.Point(view, leader.Elbow)[1]!.GetValue<double>()));
            leader.End = end;
        }
    }

    readonly record struct Face(bool Bold, bool Italic, bool Underline)
    {
        /// <summary>Of a piece with letters of several looks nothing is said.</summary>
        public static Face Of(FormattedText text, int at, int length = 1) => new TextRange(at, length) is var r
            ? new(text.GetBoldStatus(r) == FormatStatus.All, text.GetItalicStatus(r) == FormatStatus.All, text.GetUnderlineStatus(r) == FormatStatus.All) : default;
        public void Put(FormattedText text, int at, int length)
        {
            var range = new TextRange(at, length);
            text.SetBoldStatus(range, Bold);
            text.SetItalicStatus(range, Italic);
            text.SetUnderlineStatus(range, Underline);
        }
    }

    /// <summary>Another text word by word: what stays of the old one keeps its look, new words take that of the words they stand instead of or of those on both sides.</summary>
    static void Reword(TextNote note, string text)
    {
        var formatted = note.GetFormattedText();
        var plain = formatted.GetPlainText().TrimEnd('\r');
        var (was, now) = (Pieces(plain), Pieces(text.Replace("\r\n", "\r").Replace('\n', '\r')));
        var all = plain.Length > 0 ? Face.Of(formatted, 0, plain.Length) : default;
        // From the end: the places before stay where they are.
        foreach (var (first, count, words) in Enumerable.Reverse(Differences(was, now)))
        {
            var (at, length, put) = (was.Take(first).Sum(w => w.Length), was.Skip(first).Take(count).Sum(w => w.Length), string.Concat(words));
            var face = all != default ? all : length > 0 ? Face.Of(formatted, at, length) : at > 0 && at < plain.Length && Face.Of(formatted, at - 1) == Face.Of(formatted, at) ? Face.Of(formatted, at) : default;
            formatted.SetPlainText(new TextRange(at, length), put);
            if (put.Length > 0) face.Put(formatted, at, put.Length);
        }
        note.SetFormattedText(formatted);
    }

    static string[] Pieces(string text) => Regex.Matches(text, @"\w+|\s|[^\w\s]").Select(m => m.Value).ToArray();

    /// <summary>Where the two lists part: from which piece of the old one, how many go, and what comes instead.</summary>
    static List<(int At, int Count, string[] Words)> Differences(string[] was, string[] now)
    {
        int head = 0, tail = 0, least = Math.Min(was.Length, now.Length);
        while (head < least && was[head] == now[head]) head++;
        while (tail < least - head && was[^(tail + 1)] == now[^(tail + 1)]) tail++;
        var (a, b, found) = (was[head..^tail], now[head..^tail], new List<(int, int, string[])>());
        // Two long texts with little in common: the whole middle is new.
        if ((long)a.Length * b.Length > 4_000_000) return [(head, a.Length, b)];
        // How much the rests of both have in common, for every two places in them.
        var common = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--) common[i, j] = a[i] == b[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        for (int i = 0, j = 0; i < a.Length || j < b.Length; i++, j++)
        {
            var (from, start) = (i, j);
            while (!(i < a.Length && j < b.Length && a[i] == b[j]) && (i < a.Length || j < b.Length))
                if (j == b.Length || i < a.Length && common[i + 1, j] >= common[i, j + 1]) i++;
                else j++;
            if (i > from || j > start) found.Add((head + from, i - from, b[start..j]));
        }
        return found;
    }

    /// <summary>The look of the named words; what the request does not name stays as it is. Words that come more than once get it everywhere.</summary>
    static void Style(Work work, TextNote note, Args a)
    {
        var text = note.GetFormattedText();
        var plain = text.GetPlainText();
        foreach (var style in a.Given("styles"))
        {
            var part = style.Text("part").Replace("\n", "\r");
            var places = Regex.Matches(plain, Regex.Escape(part)).Select(m => m.Index).ToList();
            if (places.Count == 0) throw new Refusal("bad_args", $"The words '{part}' are not in the text", style.Where("part"));
            // A short word may be a piece of longer ones: those are not meant while it stands somewhere by itself.
            var whole = places.Where(at => !(at > 0 && char.IsLetterOrDigit(plain[at - 1]) && char.IsLetterOrDigit(part[0])) && !(at + part.Length < plain.Length && char.IsLetterOrDigit(plain[at + part.Length]) && char.IsLetterOrDigit(part[^1]))).ToList();
            if (whole.Count > 0) places = whole;
            foreach (var at in places) new Face(style.Flag("bold"), style.Flag("italic"), style.Flag("underline")).Put(text, at, part.Length);
            if (places.Count > 1) work.Say($"'{style.Text("part")}' occurs more than once in the text (places: {places.Count}): the formatting is set on all of them");
        }
        note.SetFormattedText(text);
    }

    /// <summary>The runs of characters that look alike and are not plain.</summary>
    static JsonArray Styles(TextNote note)
    {
        var text = note.GetFormattedText();
        var plain = text.GetPlainText().TrimEnd('\r');
        var runs = new JsonArray();
        for (int i = 0, j; i < plain.Length; i = j)
        {
            var style = Face.Of(text, i);
            for (j = i + 1; j < plain.Length && Face.Of(text, j) == style; j++) { }
            var part = plain[i..j].Trim();
            if (style == default || part.Length == 0 || runs.Any(r => r!["part"]!.GetValue<string>() == Lines(part))) continue;
            runs.Add((JsonNode)new JsonObject { ["part"] = Lines(part), ["bold"] = style.Bold, ["italic"] = style.Italic, ["underline"] = style.Underline });
        }
        return runs;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.TEXT_TEXT];

    public override JsonObject Read(Work work, Element e)
    {
        var note = (TextNote)e;
        var view = (View)work.Doc.GetElement(note.OwnerViewId);
        var leaders = note.GetLeaders().Select(l => (JsonNode)new JsonObject { ["end_mm"] = Place(view, l.End), ["elbow_x_mm"] = Flat.Point(view, l.Elbow)[0]!.DeepClone() }).ToArray();
        var styles = Styles(note);
        return new()
        {
            ["view"] = view.UniqueId, ["position_mm"] = Place(view, note.Coord), ["text"] = Lines(note.Text), ["type"] = work.Doc.GetElement(note.GetTypeId()).UniqueId,
            ["width_mm"] = note.Width.Mm(), ["align"] = note.HorizontalAlignment.ToString().ToLowerInvariant(), ["angle_deg"] = Math.Round(Angle(view, note), 6),
            ["leaders"] = leaders.Length > 0 ? new JsonArray(leaders) : null, ["styles"] = styles.Count > 0 ? styles : null,
        };
    }

    /// <summary>Revit ends lines with a carriage return and adds one at the end.</summary>
    static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
}
