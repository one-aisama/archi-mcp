using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The opening under a dormer. Revit's own one is not for programs, so this is an upright opening whose outline is worked
/// out: inside of the walls of the dormer, as far as the roof over it is above the roof of the house.
/// </summary>
sealed class DormerKind : RoofOpeningKind
{
    public override string Name => "dormer";
    public override string Title => "roof opening under a dormer: inside its walls and up to the line where its roof runs into the house roof. The dormer walls and roof are built before it";
    public override string Synonyms => "dormer, dormer window, roof dormer, attic window, dormer opening";
    public override bool Is(Element e) => e is Opening { Host: RoofBase } && Marked(e);
    public override Field[] Fields =>
    [
        Field.Ref<RoofBase>("roof", "House roof") with { Moves = true }, Field.Ref<RoofBase>("cap", "Dormer roof") with { Moves = true },
        new("walls", Kind.List, "Dormer walls, front and sides: the opening reaches their inner faces") { Item = [Field.Ref<Wall>("wall", "Wall")] },
    ];

    public static bool Marked(Element e) => Note.Read(e)?.ContainsKey("dormer") == true;

    public override JsonObject Read(Work work, Element e)
    {
        var note = Note.Read(e)!["dormer"]!.AsObject();
        var values = new JsonObject { ["roof"] = ((Opening)e).Host.UniqueId, ["cap"] = Note.Called<RoofBase>(work, note["cap"]), ["walls"] = Note.CalledWalls(work, note["walls"]) };
        string? off = null;
        try { if (Cut.Corners((Opening)e) is not { } there || !Plan.Same(there, Outline(work, Args.Of(Fields, values, "")))) off = "the opening no longer follows the dormer walls and roof: something in them changed. Name the walls and it will be cut again"; }
        catch (Refusal r) { off = "the opening can no longer be derived from the dormer walls and roof: " + r.Message; }
        if (off is not null) values["walls"] = off;
        return values;
    }

    static string? Shape(Element e) => Cut.Corners((Opening)e) is { } corners ? Plan.Contour(corners).ToJsonString() : null;
    public override JsonObject Stored(Work work, Element e, JsonObject values) => Note.With(values, Shape(e));
    public override JsonObject Recall(Work work, Element e, JsonObject values) => Note.Stands(values, Shape(e)) ? TryRead(work, e) ?? values : values;

    public override void Tell(Work work, Element e, JsonObject values) => values["contour_mm"] = Cut.Corners((Opening)e) is { } corners ? Plan.Contour(corners) : null;

    public override Element Create(Work work, Args a)
    {
        var opening = Pierce(work, work.Get<RoofBase>(a, "roof"), Figure.Of(Outline(work, a)), a, "walls");
        Note.Write(opening, new() { ["dormer"] = new JsonObject { ["roof"] = Note.Call(work, opening.Host), ["cap"] = Note.Call(work, work.Get<RoofBase>(a, "cap")), ["walls"] = Note.CallWalls(work, a) } });
        return opening;
    }

    static XYZ[] Outline(Work work, Args a)
    {
        var (house, cap) = (a.Seen("roof", () => new Slab(work.Get<RoofBase>(a, "roof"))), a.Seen("cap", () => new Slab(work.Get<RoofBase>(a, "cap"))));
        var over = Plan.Rims(cap.Lower)[0];
        var middle = new XYZ((over.Min(p => p.X) + over.Max(p => p.X)) / 2, (over.Min(p => p.Y) + over.Max(p => p.Y)) / 2, 0);
        var slope = house.Upper.FirstOrDefault(f => Plan.Covers(Plan.Loops(f)[0], [], middle)) ?? throw new Refusal("bad_args", "The dormer is not on this roof: there is none of it under the middle of the dormer roof", a.Where("cap"));

        // What bounds it, as heights that are above zero on the inner side: the inner faces of the walls...
        var bounds = a.List("walls").Select(w =>
        {
            var (from, to) = w.Seen("wall", () => new WallShape(work.Get<Wall>(w, "wall")).Sides()).MinBy(f => Math.Abs(Off(f, middle)));
            double side = Math.Sign(Off((from, to), middle));
            return (Func<XYZ, double>)(p => Off((from, to), p) * side);
        }).ToList();
        // ...and the line where the roof over it goes down into the roof of the house.
        var parts = cap.Lower.Select(f => bounds.Prepend(p => Slab.Height(f, p) - Slab.Height(slope, p)).Aggregate(Plan.Loops(f)[0].Select(p => new XYZ(p.X, p.Y, 0)).ToList(), Clip)).Where(p => p.Count > 2 && Plan.Area(p) > 1e-3).ToList();
        if (parts.Count == 0) throw new Refusal("bad_args", "Inside these walls the dormer roof is nowhere higher than the house roof", a.Where("walls"));
        // The line between two slopes of the cap belongs to both of them and not to the outline.
        var sides = parts.SelectMany(p => p.Select((q, i) => (A: q, B: p[(i + 1) % p.Count]))).ToList();
        var loops = Plan.Chains(sides.Where((s, i) => !sides.Where((_, j) => j != i).Any(o => Plan.Same([s.A, s.B], [o.A, o.B]))).Select(s => (Curve)Line.CreateBound(s.A, s.B)));
        var outline = loops is [var only] ? Plan.Corners(only) : throw new Refusal("bad_args", "The opening falls into parts: the dormer roof runs into the house roof inside its walls", a.Where("walls"));
        return outline.All(p => Plan.Covers(Plan.Loops(slope)[0], [], p)) ? [.. outline]
            : throw new Refusal("not_supported", "The dormer extends beyond one slope of the house roof", a.Where("cap"));
    }

    /// <summary>How far a place is from a line, to the left of it.</summary>
    static double Off((XYZ From, XYZ To) line, XYZ p) => XYZ.BasisZ.CrossProduct((line.To - line.From).Normalize()).DotProduct(p - line.From);

    /// <summary>What is left of an area where something that grows evenly over the plan is above zero.</summary>
    static List<XYZ> Clip(List<XYZ> area, Func<XYZ, double> height)
    {
        var left = new List<XYZ>();
        for (int i = 0; i < area.Count; i++)
        {
            var (p, q) = (area[i], area[(i + 1) % area.Count]);
            double a = height(p), b = height(q);
            if (a >= 0) left.Add(p);
            if (a * b < 0) left.Add(p + (q - p) * (a / (a - b)));
        }
        return left;
    }
}
