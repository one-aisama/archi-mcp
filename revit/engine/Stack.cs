using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Walls one above another that are one wall for whoever designs the house: the members of a stacked wall of Revit, or
/// ordinary walls that Archi has joined, see <see cref="StackedWallKind"/>. Any other wall is a stack of itself alone.
/// </summary>
/// <param name="Whole">The wall by which all of them are called.</param>
/// <param name="Walls">From the bottom up.</param>
/// <param name="Lead">The one that tells where the whole begins and ends: at a corner a plinth that stands out begins farther away.</param>
/// <param name="OutMm">How far to the street the reference plane of that one is from the line of the whole.</param>
sealed record Stack(Wall Whole, IReadOnlyList<Wall> Walls, Wall Lead, double OutMm)
{
    public static Stack Of(Wall wall)
    {
        if (wall.IsStackedWallMember) wall = (Wall)wall.Document.GetElement(wall.StackedWallOwnerId);
        if (!wall.IsStackedWall) return Ours(wall) ?? new(wall, [wall], wall, 0);
        var members = wall.GetStackedWallMemberIds().Select(wall.Document.GetElement).Cast<Wall>().ToList();
        return new(wall, members, members[0], 0);
    }

    /// <summary>The walls that a request calls by one name. A part goes by the name of the whole.</summary>
    public static Stack Called(Work work, Args a)
    {
        var wall = work.Get<Wall>(a, "wall");
        return Of(wall) is var stack && stack.Whole.Id == wall.Id ? stack : throw new Refusal("bad_args", $"This is one of the parts of a stacked wall: name the wall itself, '{work.NameOf(stack.Whole)}'", a.Where("wall"));
    }

    static Stack? Ours(Wall wall)
    {
        if (!Has(wall, "stack") && !Has(wall, "over")) return null;
        for (; !Has(wall, "stack"); wall = Next(wall, up: false)!) if (Next(wall, up: false) is null) return null;
        var walls = new List<Wall> { wall };
        while (Next(walls[^1], up: true) is { } next) walls.Add(next);
        var note = Note.Read(wall)!["stack"]!;
        return new(wall, walls, walls[Math.Min((int)note["lead"]!, walls.Count - 1)], (double)note["out_mm"]!);
    }

    /// <summary>The lowest wall of one that Archi has put together.</summary>
    public static bool Marked(Wall wall) => Has(wall, "stack");
    static bool Has(Wall wall, string what) => Note.Read(wall)?.ContainsKey(what) == true;

    /// <summary>The wall that goes on over this one or under it. Archi has joined them, and a copy of both is joined too.</summary>
    static Wall? Next(Wall wall, bool up) => JoinGeometryUtils.GetJoinedElements(wall.Document, wall).Select(wall.Document.GetElement).OfType<Wall>()
        .Where(w => (up ? Has(w, "over") : Has(w, "over") || Has(w, "stack")) && Math.Abs(up ? Low(w) - High(wall) : High(w) - Low(wall)).Mm() <= Sheet.LengthTolerance)
        // A person may have joined the walls of a corner too.
        .MinBy(w => Middle(w).DistanceTo(Middle(wall)));
    static XYZ Middle(Wall wall) => ((LocationCurve)wall.Location).Curve.Evaluate(0.5, true);

    static double Low(Wall wall) => ((Level)wall.Document.GetElement(wall.LevelId)).ProjectElevation + wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble();
    static double High(Wall wall) => Low(wall) + wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble();

    /// <summary>The height of its level, mm.</summary>
    public double Zero => ((Level)Whole.Document.GetElement(Whole.LevelId)).ProjectElevation.Mm();

    /// <summary>The part that a height belongs to, mm from the zero of the project: of two that meet there the upper one.</summary>
    public Wall At(double heightMm) => Walls.LastOrDefault(w => Low(w).Mm() <= heightMm + Sheet.LengthTolerance) ?? Walls[0];

    /// <summary>Makes ordinary walls one. The first one has the name of the whole.</summary>
    public static void Bind(IReadOnlyList<Wall> walls, int lead, double outMm)
    {
        void Write(Wall wall, string what, JsonNode value)
        {
            var note = Note.Read(wall) ?? [];
            note[what] = value;
            Note.Write(wall, note);
        }
        Write(walls[0], "stack", new JsonObject { ["lead"] = lead, ["out_mm"] = outMm });
        foreach (var (under, over) in walls.Zip(walls.Skip(1)))
        {
            Write(over, "over", true);
            // Through a joined wall a door cuts the one over it as well.
            if (!JoinGeometryUtils.AreElementsJoined(under.Document, under, over)) JoinGeometryUtils.JoinGeometry(under.Document, under, over);
        }
    }
}
