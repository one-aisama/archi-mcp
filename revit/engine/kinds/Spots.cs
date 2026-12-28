using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A mark of the height or of the coordinates of one point of a face, on a plan, a section or a facade.</summary>
sealed class SpotKind : ElementKind
{
    static readonly (string, BuiltInCategory)[] Sorts = [("elevation", BuiltInCategory.OST_SpotElevations), ("coordinate", BuiltInCategory.OST_SpotCoordinates)];

    public override string Name => "spot";
    public override string Group => "annotation";
    public override string Title => "spot elevation or spot coordinate of a point";
    public override string Synonyms => "height mark, level elevation, floor elevation, spot elevation, elevations on section, spot coordinate, elevation on plan, ceiling elevation, bottom elevation, "
        + "top elevation, roof elevation, level mark";
    public override bool Is(Element e) => e is SpotDimension { View: ViewPlan or ViewSection or ViewDrafting } && e.Category is { } c && Sorts.Any(s => s.Item2 == c.BuiltInCategory);
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View", Flat.Takes),
        new("sort", Kind.Choice, "elevation: height (the default), coordinate: coordinates of the point") { Options = Sorts.Keys(), Optional = true },
        new("on", Kind.Group, "What it stands on: top or bottom of a slab, wall, opening, a level or another face") { Item = Sides.Item },
        new("point_mm", Kind.Point, $"Spot point [x, y], mm; it is carried onto the given face. {Flat.Told}"),
        new("bend_mm", Kind.Point, "Leader bend; the shoulder from it to end_mm is horizontal, so their height is the same. If not given, halfway") { Optional = true },
        new("end_mm", Kind.Point, "End of the leader with a shoulder; without it there is no leader") { Optional = true },
        Field.Ref<SpotDimensionType>("type", "Spot type; it sets which zero it is counted from and what is written. Its own notation of zero, if given in type.numbers, is picked automatically", t => ZeroMarks.Usual(t) is null) with { Optional = true },
        new("height_mm", Kind.Number, "The real height of the point from the project zero, mm") { Optional = true, Computed = true },
    ];

    public override BuiltInParameter[] Covers => [];
    public override BuiltInParameter[] Carries => [BuiltInParameter.ELEM_TYPE_PARAM];

    /// <summary>The asked point brought onto the face: along the sight where the face looks at the viewer, across the face where it is seen edge-on.</summary>
    static (Side Side, XYZ Point) Place(Work work, View view, Args on, Near asked, bool probe = true)
    {
        var side = Sides.Of(work, view, on, probe, asked);
        if (side.Round is not null) throw new Refusal("not_supported", "A spot elevation is not placed on an arc face", on.At);
        if (side.Asked is { } there) return (side, there);
        // An axis, a level and a plane of a family have no edges: every point of the view falls onto them.
        var at = asked.Point;
        double off = (at - side.Point).DotProduct(side.Normal), slope = view.ViewDirection.DotProduct(side.Normal);
        if (Math.Abs(slope) > 1e-6) return (side, at - view.ViewDirection * (off / slope));
        // Seen edge-on, the face is behind the plane of the view: the point goes to it across the face and then away from the viewer.
        var onPlane = at - side.Normal * off;
        return (side, onPlane + view.ViewDirection * (side.Point - onPlane).DotProduct(view.ViewDirection));
    }

    /// <summary>Where a leader turns when nobody has said: under or over the middle of the way, already at the height of its end.</summary>
    static XYZ Halfway(View view, XYZ point, XYZ end) => end - view.RightDirection * ((end - point).DotProduct(view.RightDirection) / 2);

    static Near Asked(View view, Args a) => Near.On(view, Flat.At(view, a.Point("point_mm")), a.Where("point_mm"));

    public override Element Create(Work work, Args a)
    {
        var view = work.Get<View>(a, "view");
        var (side, point) = Place(work, view, a.Group("on")!, Asked(view, a));
        var leader = a.Has("end_mm");
        if (a.Has("bend_mm") && !leader) throw new Refusal("bad_args", "Only a leader has a bend: give end_mm", a.Where("bend_mm"));
        var end = leader ? Flat.At(view, a.Point("end_mm")) : point;
        var bend = a.Has("bend_mm") ? Flat.At(view, a.Point("bend_mm")) : Halfway(view, point, end);
        // Revit would move the end to the height of the bend and say nothing.
        if ((bend - end).DotProduct(view.UpDirection).Mm() is < -Sheet.LengthTolerance or > Sheet.LengthTolerance)
            throw new Refusal("bad_args", "The leader shoulder is horizontal: bend_mm and end_mm must have the same height on the view", a.Where("bend_mm"));
        SpotDimension made;
        try
        {
            made = (a.TextOr("sort") ?? "elevation") == "elevation"
                ? work.Doc.Create.NewSpotElevation(view, side.Reference, point, bend, end, point, leader)
                : work.Doc.Create.NewSpotCoordinate(view, side.Reference, point, bend, end, point, leader);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e)
        {
            // Here Revit speaks of wrong coordinates, though the point is right.
            if (view is ViewSection && Math.Abs(side.Normal.DotProduct(view.ViewDirection)) > 0.001)
                throw new Refusal("not_supported", "In this view the face is turned toward the viewer, and on an elevation or section a spot elevation is placed only on what is seen edge-on. For a roof take part: ridge or a view across the slope, for a point on a slope, a plan", a.Where("on"));
            throw new Refusal("revit_refused", $"Revit did not place a spot elevation on this: {e.Message}", a.Where("on"));
        }
        if (a.Has("type")) made.SpotDimensionType = work.Get<SpotDimensionType>(a, "type");
        ZeroMarks.Settle(made);
        var note = new JsonObject { ["on"] = Sides.Kept(work, a.Group("on")!, side.Reference), ["point"] = a.Json["point_mm"]!.DeepClone() };
        foreach (var name in new[] { "bend_mm", "end_mm" })
            if (a.Has(name)) note[name] = a.Json[name]!.DeepClone();
        Note.Write(made, note);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        // Revit does not move the point or the leader of a mark that stands: it is made anew.
        if (!a.ForNew && a.AnyNew("view", "sort", "on", "point_mm", "bend_mm", "end_mm")) return false;
        if (!a.New("type") || !a.Has("type")) return true;
        ((SpotDimension)e).SpotDimensionType = work.Get<SpotDimensionType>(a, "type");
        ZeroMarks.Settle((SpotDimension)e);
        return true;
    }

    /// <summary>The type goes over from the mark that stood here, and the new one may stand at another height.</summary>
    public override void Reseat(Work work, Element e, Args asked) => ZeroMarks.Settle((SpotDimension)e);

    /// <summary>What the mark stands on may have moved to nought or away from it.</summary>
    public override void Mend(Work work, Element e, JsonObject before, Transactor transact, string at)
    {
        if (ZeroMarks.Wrong((SpotDimension)e)) transact.Do("Archi: zero notation of the spot elevation", at, () => { ZeroMarks.Settle((SpotDimension)e); return e; });
    }

    public override JsonObject Read(Work work, Element e)
    {
        var spot = (SpotDimension)e;
        var (view, note) = (spot.View, Note.Read(spot));
        var held = spot.References.Size > 0 ? spot.References.get_Item(0) : null;
        // What was asked is told in its own words while the mark holds on to the same; a person may have moved it onto something else.
        var on = held is null ? new JsonObject { ["cannot"] = "is not attached to anything" }
            : note?["on"] is JsonObject kept && Sides.Key(work.Doc, held) == kept["ref"]!.ToString() ? new JsonObject(kept.Where(p => p.Key != "ref").Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())))
            : Holds.Of(work, view, held, spot.Origin).Item;
        var o = new JsonObject
        {
            ["view"] = view.UniqueId, ["sort"] = Sorts.Key(spot.Category!.BuiltInCategory), ["on"] = on, ["point_mm"] = Point(work, spot, on, note?["point"]),
            ["type"] = (ZeroMarks.Usual(spot.SpotDimensionType) ?? spot.SpotDimensionType).UniqueId, ["height_mm"] = spot.Origin.Z.Mm(),
        };
        try
        {
            if (spot.HasLeader)
            {
                o["end_mm"] = Flat.Point(view, spot.LeaderEndPosition);
                // A turn that nobody has asked for is told only when it is not where it would be by itself.
                if (spot.LeaderHasShoulder && (note?["bend_mm"] is not null || !Flat.Near(view, spot.LeaderShoulderPosition, Halfway(view, spot.Origin, spot.LeaderEndPosition)))) o["bend_mm"] = Flat.Point(view, spot.LeaderShoulderPosition);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return o;
    }

    /// <summary>Where the mark really stands. The point it was asked at may lie off the face: it is told as long as the mark stands where that point falls.</summary>
    static JsonArray Point(Work work, SpotDimension spot, JsonObject on, JsonNode? asked)
    {
        var view = spot.View;
        if (asked is JsonArray p && !on.ContainsKey("cannot"))
            try
            {
                var at = Near.On(view, Flat.At(view, (p[0]!.GetValue<double>(), p[1]!.GetValue<double>())), "");
                if (Flat.Near(view, Place(work, view, Args.Check(on.DeepClone(), Sides.Item, ""), at, probe: false).Point, spot.Origin)) return p.DeepClone().AsArray();
            }
            catch (Refusal) { }
        return Flat.Point(view, spot.Origin);
    }

    public override JsonObject Again(JsonObject values)
    {
        var asked = values.DeepClone().AsObject();
        asked.Remove("height_mm");
        return asked;
    }

    /// <summary>The height of the mark against the face of the model it was asked to stand on.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var spot = (SpotDimension)e;
        var (_, point) = Place(work, spot.View, a.Group("on")!, Asked(spot.View, a), probe: false);
        var got = spot.Origin.Z.Mm();
        s.Add("height_on_model_mm", point.Z.Mm(), got, Math.Abs(got - point.Z.Mm()) <= Sheet.LengthTolerance);
    }
}
