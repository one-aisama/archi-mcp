using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A separate foundation: a pad, a pile cap, a pile, a machine base. Placed by a point on a level.</summary>
sealed class FootingKind : ElementKind
{
    public override string Name => "footing";
    public override string Group => "structures";
    public override string Title => "isolated foundation: column footing, pile, pile cap";
    public override string Synonyms => "column footing, pile foundation, pedestal, socket foundation, isolated foundation, pile, pile field, bored pile, "
        + "isolated footing, pile cap, pad footing, piles in a grid";
    static bool Placeable(Family f) => f is { IsInPlace: false, FamilyPlacementType: FamilyPlacementType.OneLevelBased or FamilyPlacementType.WorkPlaneBased };
    public override bool Is(Element e) => e is FamilyInstance { SuperComponent: null, Host: null or Level, Location: LocationPoint } i
        && i.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFoundation && Placeable(i.Symbol.Family);

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Foundation family type", t => t is FamilySymbol s && s.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFoundation && Placeable(s.Family)),
        Field.Ref<Level>("level", "Level") with { Moves = true },
        new("point_mm", Kind.Point, "Where it stands, in plan [x, y], mm") { Moves = true },
        Field.Mm("offset_mm", "Height of the insertion point above the level (for column footings and piles it is usually at the top)") with { Moves = true },
        new("angle_deg", Kind.Number, "Rotation in plan, degrees counterclockwise") { Optional = true, Min = -360, Max = 360 },
    ];

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM, BuiltInParameter.INSTANCE_ELEVATION_PARAM,
        BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM,
    ];

    static Level LevelOf(Work work, FamilyInstance e) => e.Host as Level ?? Facts.LevelOf(e) ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not attached to a level");

    public override JsonObject Read(Work work, Element e)
    {
        var footing = (FamilyInstance)e;
        var level = LevelOf(work, footing);
        var at = (LocationPoint)footing.Location;
        return new()
        {
            ["type"] = footing.Symbol.UniqueId, ["level"] = level.UniqueId, ["point_mm"] = Plan.Point(at.Point),
            ["offset_mm"] = Placed.From(at.Point.Z, level), ["angle_deg"] = Placed.Degrees(at.Rotation),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var type = Placed.Symbol(work, a);
        var level = work.Get<Level>(a, "level");
        var footing = work.Stage.Put(work.Doc.Create.NewFamilyInstance(Placed.Plan3(a, "point_mm", level.ProjectElevation), type, level, StructuralType.Footing));
        Apply(work, footing, a);
        return footing;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var footing = (FamilyInstance)e;
        if (a.New("level") && footing.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM) is not { IsReadOnly: false }) return false;
        Apply(work, footing, a);
        return true;
    }

    static void Apply(Work work, FamilyInstance footing, Args a)
    {
        var doc = work.Doc;
        if (a.New("type")) footing.Symbol = Placed.Symbol(work, a);
        if (a.New("level") && !a.ForNew) footing.Set(BuiltInParameter.FAMILY_LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        doc.Regenerate();
        if (a.AnyNew("level", "point_mm", "offset_mm"))
        {
            var at = ((LocationPoint)footing.Location).Point;
            var to = Placed.Plan3(a, "point_mm", work.Get<Level>(a, "level").ProjectElevation + a.Number("offset_mm").Ft());
            // Families differ in how they take the height given at creation, so the element is moved to the asked point.
            if (!Place.Near(at, to)) ElementTransformUtils.MoveElement(doc, footing.Id, to - at);
        }
        if (a.New("angle_deg")) Placed.Turn(work, footing, a.Number("angle_deg"));
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var level = LevelOf(work, (FamilyInstance)e);
        if (e.get_BoundingBox(null) is not { } box) return;
        s.Add("top_mm", null, Placed.From(box.Max.Z, level), true);
        s.Add("bottom_mm", null, Placed.From(box.Min.Z, level), true);
    }
}

/// <summary>A strip under a wall. Its place, length and ends follow the wall, its section comes from the type.</summary>
sealed class WallFootingKind : ElementKind
{
    public override string Name => "wall_footing";
    public override string Group => "structures";
    public override string Title => "strip foundation under a wall";
    public override string Synonyms => "strip footing, continuous footing, wall foundation, foundation under walls, foundation strip, "
        + "strip under walls, footing under load-bearing walls";
    public override bool Is(Element e) => e is WallFoundation;
    public override Field[] Fields =>
    [
        Field.Ref<WallFoundationType>("type", "Wall foundation type (the section and end extension are set in it)"),
        Field.Ref<Wall>("wall", "Wall") with { Moves = true },
        Field.Mm("eccentricity_mm", "Eccentricity: how far the footing is shifted sideways from the middle of the wall (default 0)") with { Optional = true, Moves = true },
    ];
    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.CONTINUOUS_FOOTING_ECCENTRICITY];

    static void Shift(Element e, Args a)
    {
        if (a.Has("eccentricity_mm") && a.New("eccentricity_mm")) e.Set(BuiltInParameter.CONTINUOUS_FOOTING_ECCENTRICITY, a.Number("eccentricity_mm").Ft(), a.Where("eccentricity_mm"));
    }

    public override JsonObject Read(Work work, Element e) =>
        new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["wall"] = work.Doc.GetElement(((WallFoundation)e).WallId).UniqueId,
            ["eccentricity_mm"] = e.get_Parameter(BuiltInParameter.CONTINUOUS_FOOTING_ECCENTRICITY) is { } shift ? Wire.Tidy(shift.AsDouble().Mm()) : null,
        };

    public override Element Create(Work work, Args a)
    {
        var (type, wall) = (work.Get<WallFoundationType>(a, "type"), work.Get<Wall>(a, "wall"));
        // Revit puts a second strip into the first one and only warns.
        if (new FilteredElementCollector(work.Doc).OfClass(typeof(WallFoundation)).Cast<WallFoundation>().FirstOrDefault(f => f.WallId == wall.Id) is { } there)
            throw new Refusal("exists_different", $"There is already foundation '{work.Words(there)}' under this wall: change it", a.Where("wall"));
        var made = work.Stage.Put(WallFoundation.Create(work.Doc, type.Id, wall.Id), wall);
        Shift(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("wall")) return false;
        if (a.New("type")) e.ChangeTypeId(work.Get<WallFoundationType>(a, "type").Id);
        Shift(e, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        foreach (var (name, which) in new[] { ("width_mm", BuiltInParameter.CONTINUOUS_FOOTING_WIDTH), ("length_mm", BuiltInParameter.CONTINUOUS_FOOTING_LENGTH) })
            if (e.get_Parameter(which) is { HasValue: true } p) s.Add(name, null, p.AsDouble().Mm(), true);
        if (e.get_BoundingBox(null) is { } box) s.Add("height_span_mm", null, new JsonArray(box.Min.Z.Mm(), box.Max.Z.Mm()), true);
    }
}

/// <summary>A foundation slab is a floor of a foundation type: made, read and changed the same way.</summary>
sealed class FoundationSlabKind : FloorKind
{
    public override string Name => "foundation_slab";
    public override string Group => "structures";
    public override string Title => "foundation slab by contour";
    public override string Synonyms => "mat foundation, slab under building, blinding, foundation mat, raft, monolithic base slab, foundation slab, concrete base";
    protected override bool Foundation => true;
}
