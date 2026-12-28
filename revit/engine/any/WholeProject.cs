using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Turns or mirrors the whole project at once: pinned elements, groups, rooms, views and what is drawn on them. Programs
/// can move only elements one by one, and much of it not at all, so Revit's own command does it. Every element that has
/// a place is looked at afterwards.
/// </summary>
abstract class WholeProject : EditCommand
{
    const int Listed = 20;

    public override bool OnScreen(Document doc) => true;
    protected static Field From => Field.Numbers("from_mm", 3, "Where this element stands now [x, y, z], mm: its point or either end of its line. It shows, when the request is repeated, that everything is already done");
    protected static Field Witness => One with { Title = "Any element of the model that stands neither on the axis nor in the middle: " + One.Title };

    /// <summary>Revit's command, the answer to its question and what becomes of a point.</summary>
    protected abstract (string Command, int Answer, Transform How) Way(Document doc, Args a);

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (e, from, (command, answer, how)) = (Any(edit, a), a.Point3("from_mm"), Way(doc, a));
        if (!HasPlace(e)) throw new Refusal("not_supported", $"'{work.Words(e)}' does not show where the project stands. Name a wall, a door or a column", a.Where("element"));
        if (Place.Near(from, how.OfPoint(from)))
            throw new Refusal("on_axis", "This place will not move, and a repeated request cannot be told from the first. Name the other end or another element", a.Where("from_mm"));
        var was = Place.Points(e);
        var (here, there) = (was.Any(p => Place.Near(p, from)), was.Any(p => Place.Near(p, how.OfPoint(from))));
        if (here && there) throw new Refusal("on_axis", $"The ends of '{work.Words(e)}' will simply swap places, and a repeated request cannot be told from the first. Name another element", a.Where("element"));
        if (!here && !there)
            throw new Refusal("moved_already", $"'{work.Words(e)}' does not stand where expected. Read its place again", a.Where("from_mm"),
                new JsonObject { ["expected"] = Facts.Mm(from), ["now"] = Place.Json(was) });
        var row = new JsonObject { ["element"] = work.NameOf(e), ["was_mm"] = Place.Json(was) };
        if (here) Turn(edit, command, answer, how, row);
        var now = Place.Points(e);
        edit.Prove(e.Id, "place after rotating the whole project", later =>
        {
            if (later is null || !Place.Same(now, Place.Points(later))) throw Mismatch($"Place of '{work.Words(e)}'", a.At, Place.Json(now), later is null ? null : Place.Json(Place.Points(later)));
        });
        (row["now_mm"], row["already"]) = (Place.Json(now), !here);
        edit.Row(row);
    }

    static void Turn(Edit edit, string command, int answer, Transform how, JsonObject row)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var before = Placed(doc).Select(e => (e.Id, Points: Place.Points(e))).ToList();
        if (!a.Flag("over_hand_changes") && before.Select(b => doc.GetElement(b.Id)).FirstOrDefault(e => !work.IsOurs(e)) is { } hand)
            throw new Refusal("changed_by_hand", $"The project has things created by a person, for example '{work.Words(hand)}'. The whole project can be moved only with their permission (over_hand_changes)", a.At);
        // Their marks tell where they stood, so they are read before and after.
        foreach (var e in Mark.All(doc).ToList()) work.Look(e);
        edit.Outcome.Whole = true;
        Tools.In(null, doc, _ => Window.Command(doc, command, a.At, answer));
        // Revit may name the ends of a line the other way round.
        bool Went((ElementId Id, XYZ[] Points) b)
        {
            var (to, now) = (b.Points.Select(how.OfPoint).ToArray(), doc.GetElement(b.Id) is { } e ? Place.Points(e) : []);
            return Place.Same(to, now) || Place.Same(to, now.Reverse().ToArray());
        }
        var left = before.Where(b => !Went(b)).ToList();
        if (left.Count == before.Count) throw new Refusal("revit_refused", "Revit moved nothing. Everything was undone, the model is as before", a.At);
        row["moved"] = before.Count - left.Count;
        if (left.Count == 0) return;
        row["not_as_expected"] = left.Count;
        row["for_example"] = new JsonArray(left.Take(Listed).Select(b => (JsonNode)(doc.GetElement(b.Id) is { } e ? work.Words(e) : $"{b.Id}, deleted")).ToArray());
    }

    /// <summary>What stands in the model by a point or by a line of its own. The rest hangs on it.</summary>
    static IEnumerable<Element> Placed(Document doc) => new FilteredElementCollector(doc).WhereElementIsNotElementType()
        .Where(e => !e.ViewSpecific && e.Category?.CategoryType == CategoryType.Model && HasPlace(e) && e is not (CurveElement or FamilyInstance { SuperComponent: not null }));

    static bool HasPlace(Element e) => e.Location is LocationPoint or LocationCurve { Curve.IsBound: true };
}

sealed class RotateProject : WholeProject
{
    public override string Name => "project.rotate";
    public override string Group => "coordinates";
    public override string Title => "Rotate the whole project around its base point: everything in the model and on the views. True north stays where it was";
    public override string Synonyms => "rotate building, turn project, rotate project north, project rotation";
    public override Field[] Fields => [Witness, From, new("by_deg", Kind.Number, "90 — counterclockwise, -90 — clockwise, 180") { Min = -90, Max = 180 }, OverHand];

    protected override (string, int, Transform) Way(Document doc, Args a)
    {
        var by = a.Number("by_deg");
        var answer = by switch { -90 => 1001, 90 => 1002, 180 => 1003, _ => 0 };
        if (answer == 0) throw new Refusal("bad_args", "Revit rotates the whole project only by 90, -90 or 180 degrees", a.Where("by_deg"));
        return ("ID_ROTATE_PROJECT", answer, Transform.CreateRotationAtPoint(XYZ.BasisZ, by * Math.PI / 180, BasePoint.GetProjectBasePoint(doc).Position));
    }
}

sealed class MirrorProject : WholeProject
{
    static readonly (string, (int Answer, XYZ X, XYZ Y))[] Axes =
    [
        ("x", (1001, XYZ.BasisX, -XYZ.BasisY)), ("y", (1002, -XYZ.BasisX, XYZ.BasisY)), ("diagonal", (1004, XYZ.BasisY, XYZ.BasisX)), ("other_diagonal", (1003, -XYZ.BasisY, -XYZ.BasisX)),
    ];

    public override string Name => "project.mirror";
    public override string Group => "coordinates";
    public override string Title => "Mirror the whole project in place about an axis through the origin: everything in the model and on the views";
    public override string Synonyms => "mirror project, flip project, mirror whole building, mirrored project, reflect building";
    public override Field[] Fields =>
    [
        Witness, From,
        new("axis", Kind.Choice, "What stays in place: x — the X axis, north and south swap; y — the Y axis; diagonal — the line x = y; other_diagonal — the line x = -y") { Options = Axes.Keys() },
        OverHand,
    ];

    protected override (string, int, Transform) Way(Document doc, Args a)
    {
        var (answer, x, y) = Axes.Of(a.Text("axis"));
        var how = Transform.Identity;
        (how.BasisX, how.BasisY) = (x, y);
        return ("ID_MIRROR_PROJECT", answer, how);
    }
}
