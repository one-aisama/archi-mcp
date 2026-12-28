using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

static class AreaPlans
{
    public static IEnumerable<ViewPlan> All(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate && v.ViewType == ViewType.AreaPlan && v.GenLevel is not null).OrderBy(v => v.Id.Value);

    static bool IsPlan(Element e) => e is ViewPlan { IsTemplate: false, ViewType: ViewType.AreaPlan };

    /// <summary>Plans of one scheme and level show the same areas, so any of them answers for the others.</summary>
    public static Field Field => new("view", Kind.Text, "Area plan (created by area_plan.create)")
    {
        Alike = (work, asked, got) => work.Find(asked, typeof(ViewPlan), IsPlan) is ViewPlan a && work.Doc.GetElement(got.GetValue<string>()) is ViewPlan b
            && a.AreaScheme.Id == b.AreaScheme.Id && a.GenLevel.Id == b.GenLevel.Id,
    };

    /// <summary>The asked plan answers for the one where the element is seen now. Its own plan may have been deleted.</summary>
    public static bool Same(Work work, Args a, JsonNode? now) => now is not null && Field.Alike!(work, a.Text("view"), now);

    /// <summary>A plan that is deleted takes nothing away from what is drawn on it, so that is no change of the element.</summary>
    public static JsonObject WithoutGone(Work work, JsonObject values)
    {
        if (values["view"]?.ToString() is not { Length: 45 } plan || work.ByUid(plan) is not null) return values;
        var rest = values.DeepClone().AsObject();
        rest.Remove("view");
        return rest;
    }

    public static ViewPlan Of(Work work, Args a) =>
        work.Find(a.Text("view"), typeof(ViewPlan), IsPlan, a.Where("view")) as ViewPlan
        ?? throw new Refusal("not_found", $"There is no area plan '{a.Text("view")}'. There are: {(string.Join("; ", All(work.Doc).Select(v => v.Name).Take(20)) is { Length: > 0 } names ? names : "none, area_plan.create creates one")}", a.Where("view"));
}

sealed class AreaKind : ElementKind
{
    public override string Name => "area";
    public override string Group => "rooms";
    public override string Title => "area inside boundaries on an area plan";
    public override string Synonyms => "floor area, building footprint area, gross area, area by exterior outline, "
        + "rentable area, gross floor area";
    public override bool Is(Element e) => e is Area { Location: LocationPoint };
    public override Field[] Fields =>
    [
        AreaPlans.Field with { Moves = true }, new("point_mm", Kind.Point, "Point inside the boundaries [x, y], mm") { Moves = true },
        new("name", Kind.Text, "Name") { Optional = true }, new("number", Kind.Text, "Area number") { Optional = true },
    ];

    public override BuiltInParameter[] Covers => [BuiltInParameter.ROOM_NAME, BuiltInParameter.ROOM_NUMBER, BuiltInParameter.ROOM_LEVEL_ID];
    public override JsonObject Recall(Work work, Element e, JsonObject values) => AreaPlans.WithoutGone(work, values);

    public override JsonObject Read(Work work, Element e)
    {
        var area = (Area)e;
        return new()
        {
            ["view"] = AreaPlans.All(work.Doc).FirstOrDefault(v => v.AreaScheme.Id == area.AreaScheme.Id && v.GenLevel.Id == area.LevelId)?.UniqueId,
            ["point_mm"] = Plan.Point(((LocationPoint)area.Location).Point),
            ["name"] = area.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() is { Length: > 0 } name ? name : null,
            ["number"] = area.Number is { Length: > 0 } number ? number : null,
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var area = (Area)e;
        values["scheme"] = area.AreaScheme.Name;
        values["area_m2"] = Math.Round(UnitUtils.ConvertFromInternalUnits(area.Area, UnitTypeId.SquareMeters), 4);
        values["perimeter_mm"] = area.Perimeter.Mm();
    }

    public override Element Create(Work work, Args a)
    {
        var view = AreaPlans.Of(work, a);
        var (x, y) = a.Point("point_mm");
        var area = work.Doc.Create.NewArea(view, new UV(x.Ft(), y.Ft()));
        SetNames(area, a);
        CheckEnclosed(work, area, a);
        return area;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var area = (Area)e;
        if (a.New("view") && !AreaPlans.Same(work, a, ReadBack(work, e)["view"])) return false;
        SetNames(area, a);
        if (!a.New("point_mm")) return true;
        var (at, (x, y)) = (((LocationPoint)area.Location).Point, a.Point("point_mm"));
        ElementTransformUtils.MoveElement(work.Doc, area.Id, new XYZ(x.Ft() - at.X, y.Ft() - at.Y, 0));
        CheckEnclosed(work, area, a);
        return true;
    }

    static void SetNames(Area area, Args a)
    {
        if (a.New("name")) area.Set(BuiltInParameter.ROOM_NAME, a.Text("name"), a.Where("name"));
        if (a.New("number")) area.Number = a.Text("number");
    }

    static void CheckEnclosed(Work work, Area area, Args a)
    {
        work.Doc.Regenerate();
        if (!(area.Area > 0)) throw new Refusal("not_enclosed", "No area comes out here: the boundaries around the point are not closed or there is already an area here. Close them with the command area_boundary.create", a.Where("point_mm"));
    }
}

sealed class AreaSettings : EditCommand
{
    static readonly (string Key, SpatialElementBoundaryLocation Value)[] Boundaries =
        [("finish", SpatialElementBoundaryLocation.Finish), ("center", SpatialElementBoundaryLocation.Center), ("core", SpatialElementBoundaryLocation.CoreBoundary), ("core_center", SpatialElementBoundaryLocation.CoreCenter)];

    public override string Name => "area_settings.set";
    public override string Group => "rooms";
    public override string Title => "How to compute room areas and volumes";
    public override string Synonyms => "area to finish face, room boundary at wall centerline, room volumes, area and volume computations, room area settings";
    public override Field[] Fields =>
    [
        new("volumes", Kind.Bool, "Compute volumes, not only areas") { Optional = true },
        new("room_boundary", Kind.Choice, "Where the room boundary is at a wall: at finish, at centerline, at core face, at core centerline") { Optional = true, Options = Boundaries.Keys() },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, settings) = (edit.Args, AreaVolumeSettings.GetAreaVolumeSettings(edit.Doc));
        if (!a.Has("volumes") && !a.Has("room_boundary")) throw new Refusal("bad_args", "Nothing to change: name volumes or room_boundary", a.At);
        bool Fits(AreaVolumeSettings s) => (!a.Has("volumes") || s.ComputeVolumes == a.Flag("volumes"))
            && (!a.Has("room_boundary") || s.GetSpatialElementBoundaryLocation(SpatialElementType.Room) == Boundaries.Of(a.Text("room_boundary")));
        var already = Fits(settings);
        if (!already)
            edit.Do(Title, () =>
            {
                if (a.Has("volumes")) settings.ComputeVolumes = a.Flag("volumes");
                if (a.Has("room_boundary")) settings.SetSpatialElementBoundaryLocation(Boundaries.Of(a.Text("room_boundary")), SpatialElementType.Room);
            });
        edit.Prove(settings.Id, "area computations", now => { if (!Fits((AreaVolumeSettings)now!)) throw Mismatch("Area computation settings", a.At, "as given", "different"); });
        edit.Row(new JsonObject
        {
            ["already"] = already, ["volumes"] = settings.ComputeVolumes, ["room_boundary"] = Boundaries.Key(settings.GetSpatialElementBoundaryLocation(SpatialElementType.Room)),
        });
    }
}
