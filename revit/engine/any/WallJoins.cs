using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How the ends of walls meet: whether they join at all, butt or miter, and which wall of the joint goes first.</summary>
sealed class WallJoinEnd : EditCommand
{
    static readonly (string Name, JoinType Type)[] Types = [("butt", JoinType.Abut), ("miter", JoinType.Miter), ("square", JoinType.SquareOff)];

    public override string Name => "wall.join_end";
    public override string Group => "walls";
    public override string Title => "Wall joint at an end: allow or disallow the join, butt, miter at 45° or square off, which wall comes first in the joint";
    public override string Synonyms => "walls do not meet at the corner, "
        + "wall corner, wall join, disallow join, miter, wall connection, "
        + "walls do not meet";
    public override Field[] Fields =>
    [
        One, new("end", Kind.Choice, "Which end of the wall") { Options = ["start", "end"] },
        new("allow", Kind.Bool, "Whether to join this end with neighboring walls (a partition abuts when allowed)") { Optional = true },
        new("type", Kind.Choice, "Joint type: butt — butt joint, miter — mitered, square — butt joint with a square cut") { Options = ["butt", "miter", "square"], Optional = true },
        new("first", Kind.Text, "Which of the walls of this joint comes first: id, uid or Revit id") { Optional = true },
        OverHand,
    ];

    /// <summary>Lets this end of the wall join its neighbours or keeps it apart from them.</summary>
    public static void Let(Document doc, Wall wall, int end, bool join)
    {
        if (join == WallUtils.IsWallJoinAllowedAtEnd(wall, end)) return;
        if (!join) { WallUtils.DisallowWallJoinAtEnd(wall, end); return; }
        WallUtils.AllowWallJoinAtEnd(wall, end);
        // Allowing alone does not bring the neighbours back: they are found when the end is drawn anew.
        var axis = (LocationCurve)wall.Location;
        if (axis.Curve is not Line line) return;
        XYZ kept = line.GetEndPoint(1 - end), moved = line.GetEndPoint(end);
        XYZ aside = moved + (kept - moved).Normalize() * 20.0.Ft();
        axis.Curve = end == 0 ? Line.CreateBound(aside, kept) : Line.CreateBound(kept, aside);
        doc.Regenerate();
        // From the points: the line read before is not to be trusted once the wall has moved.
        axis.Curve = end == 0 ? Line.CreateBound(moved, kept) : Line.CreateBound(kept, moved);
    }

    protected override void Apply(Edit edit)
    {
        var args = edit.Args;
        var wall = Editable(edit, args) as Wall ?? throw new Refusal("bad_args", "This is not a wall", args.Where("element"));
        var end = args.Text("end") == "start" ? 0 : 1;
        var words = edit.Work.Words(wall);
        LocationCurve Curve() => (LocationCurve)wall.Location;
        List<Element> At() => Curve().get_ElementsAtJoin(end).Cast<Element>().ToList();
        if (args.Has("allow") && args.Flag("allow") != WallUtils.IsWallJoinAllowedAtEnd(wall, end))
            edit.Do(Title, () => Let(edit.Doc, wall, end, args.Flag("allow")));
        Wall? first = null;
        JoinType? type = args.TextOr("type") is { } asked ? Types.First(t => t.Name == asked).Type : null;
        if (type is not null || args.Has("first"))
        {
            if (At().Count(x => x.Id != wall.Id) == 0) throw new Refusal("revit_refused", $"At this end of '{words}' there is no joint with other walls", args.Where("end"));
        }
        if (args.Has("first"))
        {
            var found = Any(edit, Args.Of(Fields, new JsonObject { ["element"] = args.Text("first") }, args.At));
            first = At().FirstOrDefault(x => x.Id == found.Id) as Wall ?? throw new Refusal("bad_args", $"'{edit.Work.Words(found)}' is not part of this joint", args.Where("first"));
            if (At()[0].Id != first.Id)
                edit.Do(Title, () =>
                {
                    var order = new ElementArray();
                    foreach (var x in At().OrderBy(x => x.Id == first.Id ? 0 : 1)) order.Append(x);
                    Curve().set_ElementsAtJoin(end, order);
                });
        }
        // Revit refuses to set the type the joint already has.
        if (type is { } wanted && Curve().get_JoinType(end) != wanted) edit.Do(Title, () => Curve().set_JoinType(end, wanted));
        var (id, firstId, at) = (wall.Id, first?.Id, args.At);
        edit.Prove(id, "joint " + end, now =>
        {
            if (now is not Wall w) return;
            var curve = (LocationCurve)w.Location;
            var joined = curve.get_ElementsAtJoin(end).Cast<Element>().ToList();
            if (args.Has("allow") && WallUtils.IsWallJoinAllowedAtEnd(w, end) != args.Flag("allow")) throw Mismatch($"Join at the end of '{words}'", at, args.Flag("allow"), !args.Flag("allow"));
            if (type is { } t && curve.get_JoinType(end) != t) throw Mismatch($"Joint type of '{words}'", at, args.Text("type"), curve.get_JoinType(end).ToString());
            if (firstId is not null && joined.FirstOrDefault()?.Id != firstId) throw Mismatch($"Wall order in the joint of '{words}'", at, args.Text("first"), "another wall is first");
        });
        var there = At();
        edit.Row(new JsonObject
        {
            ["element"] = edit.Work.NameOf(wall), ["end"] = args.Text("end"), ["allowed"] = WallUtils.IsWallJoinAllowedAtEnd(wall, end),
            ["type"] = there.Count(x => x.Id != id) > 0 ? Types.FirstOrDefault(t => t.Type == Curve().get_JoinType(end)).Name : null,
            ["walls"] = new JsonArray(there.Select(x => (JsonNode)edit.Work.NameOf(x)).ToArray()),
        });
    }
}
