using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A door or a window: a family placed in a wall. Where it stands is measured from the hole it cuts.</summary>
abstract class InsertKind : ElementKind
{
    protected abstract BuiltInCategory Category { get; }
    protected abstract BuiltInParameter WidthParameter { get; }
    protected abstract BuiltInParameter HeightParameter { get; }
    public override string Group => "walls";
    public override bool Is(Element e) => e is FamilyInstance { SuperComponent: null, Host: Wall { WallType.Kind: WallKind.Basic or WallKind.Stacked } } && e.Category?.BuiltInCategory == Category;
    public override Field[] Fields =>
    [
        Field.Ref<Wall>("wall", "Wall") with { Moves = true }, Field.Ref<FamilySymbol>("type", "Type from a loaded family", t => t.Category?.BuiltInCategory == Category),
        Field.Mm("left_mm", "From the start of the wall axis to the near edge of the opening", 0) with { Moves = true }, Field.Mm("bottom_mm", "Bottom of the opening from the wall level") with { Moves = true },
        new("opens_to", Kind.Choice, "Right or left hand, looking at the wall from outdoors") { Options = ["left", "right"], Optional = true },
        new("faces", Kind.Choice, "Where the front side of the family faces") { Options = ["outside", "inside"], Optional = true },
    ];

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM, BuiltInParameter.FAMILY_LEVEL_PARAM,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var insert = (FamilyInstance)e;
        var wall = (Wall)insert.Host;
        var holes = Holes.In(wall);
        var hole = holes?.Of(insert);
        return new()
        {
            ["wall"] = Stack.Of(wall).Whole.UniqueId, ["type"] = insert.Symbol.UniqueId, ["left_mm"] = hole?.Left, ["bottom_mm"] = hole is { } h ? Wire.Tidy(h.Bottom - holes!.Zero) : null,
            ["width_mm"] = hole?.Width, ["height_mm"] = hole?.Height,
            ["opens_to"] = OpensTo(insert, wall), ["faces"] = Faces(insert, wall),
        };
    }

    public static string OpensTo(FamilyInstance insert, Wall wall) => insert.HandOrientation.DotProduct(XYZ.BasisZ.CrossProduct(Street(insert, wall))) > 0 ? "right" : "left";
    public static string Faces(FamilyInstance insert, Wall wall) => insert.FacingOrientation.DotProduct(Street(insert, wall)) > 0 ? "outside" : "inside";

    /// <summary>The way to the street where the insert stands: a curved wall looks another way at each of its points, and the orientation of a curtain wall does not turn when it is flipped.</summary>
    static XYZ Street(FamilyInstance insert, Wall wall)
    {
        if (wall.Location is not LocationCurve { Curve: { } axis } || axis is Line && wall.WallType.Kind != WallKind.Curtain || axis.Project(insert.Location is LocationPoint own ? own.Point : insert.GetTransform().Origin) is not { } at) return wall.Orientation;
        return XYZ.BasisZ.CrossProduct(axis.ComputeDerivatives(at.Parameter, false).BasisX.Normalize()) * (wall.Flipped ? -1 : 1);
    }

    public override Element Create(Work work, Args a)
    {
        var wall = Stack.Called(work, a).Whole;
        var type = work.Get<FamilySymbol>(a, "type");
        var holes = a.Seen("wall", () => new Holes(wall));
        var expected = Expected(holes, type, a);
        holes.Fits(work, null, expected, a, slanted: true);
        wall = holes.Host(expected.Bottom);
        if (!type.IsActive) { type.Activate(); work.Doc.Regenerate(); }
        var insert = work.Stage.Put(work.Doc.Create.NewFamilyInstance(holes.Shape.OnFace(expected.Left + expected.Width / 2, holes.Zero), type, wall, (Level)work.Doc.GetElement(wall.LevelId), StructuralType.NonStructural), wall);
        // At once, before it is looked at: at the height Revit gives it by itself its hole may run into another one.
        insert.Set(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        Arrange(work, insert, wall, a);
        return insert;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var insert = (FamilyInstance)e;
        // In walls one above another it belongs to the one it begins in.
        if (a.New("wall") || a.New("bottom_mm") && Holes.In((Wall)insert.Host) is { } there && there.Host(there.Zero + a.Number("bottom_mm")).Id != insert.Host.Id && !((Wall)insert.Host).IsStackedWall) return false;
        if (a.New("type"))
        {
            var type = work.Get<FamilySymbol>(a, "type");
            if (!type.IsActive) { type.Activate(); work.Doc.Regenerate(); }
            insert.Symbol = type;
            work.Doc.Regenerate();
            if (!(a.Has("left_mm") && a.Has("bottom_mm")) && Works(work, insert))
                throw new Refusal("bad_args", "Where the previous opening stood cannot be read from the model: name left_mm and bottom_mm", a.Where(a.Has("left_mm") ? "bottom_mm" : "left_mm"));
        }
        Arrange(work, insert, (Wall)insert.Host, a);
        if (!Works(work, insert)) work.Say("Where the opening stands cannot be read from the model: the wall has a complex shape, or the opening goes beyond its edge, merges with another one or is not a single one. This place was not verified");
        return true;
    }

    public override void Reseat(Work work, Element e, Args a) => Arrange(work, (FamilyInstance)e, (Wall)((FamilyInstance)e).Host, a);

    protected override bool Cuts(Work work, Element e) => new Holes((Wall)((FamilyInstance)e).Host).Of(e) is not null;

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var insert = (FamilyInstance)e;
        var hole = Holes.In((Wall)insert.Host)?.Of(insert);
        // A family may cut what cannot be measured: the hole is asked of a new element and of one that had it.
        if (a.ForNew || a.Has("left_mm") || a.Has("bottom_mm")) s.Add("wall_is_cut", true, hole is not null, hole is not null);
        if (hole is not { } h) return;
        // The size comes from the family: both the named size and the real hole are reported, they may differ.
        s.Add("hole_width_mm", Nominal(insert.Symbol, WidthParameter) ?? h.Width, h.Width, true);
        s.Add("hole_height_mm", Nominal(insert.Symbol, HeightParameter) ?? h.Height, h.Height, true);
    }

    /// <summary>Turns the family the asked way, then moves it until the real hole stands where asked.</summary>
    void Arrange(Work work, FamilyInstance insert, Wall wall, Args a)
    {
        work.Doc.Regenerate();
        Turn(work, a, "faces", Faces(insert, wall), insert.CanFlipFacing, insert.flipFacing);
        work.Doc.Regenerate();
        Turn(work, a, "opens_to", OpensTo(insert, wall), insert.CanFlipHand, insert.flipHand);
        // A family that cuts nothing measurable has no place of its hole to keep.
        if (!a.Has("left_mm") && !a.Has("bottom_mm")) return;
        // Whether the hole is known to be as the type names it: then one that comes out smaller is cut off by the edge of the wall.
        bool own = a.ForNew;
        // Once more after every move: the hole may be cut otherwise in the new place.
        for (var (pass, moved) = (0, true); moved; pass++)
        {
            work.Doc.Regenerate();
            var holes = a.Seen(a.Has("left_mm") ? "left_mm" : "bottom_mm", () => new Holes(wall));
            var expected = Expected(holes, insert.Symbol, a);
            var hole = holes.Of(insert);
            moved = hole is null;
            // A closed hole of the size that the type names is all in the wall, whatever its shape is.
            bool whole = hole is not null && Math.Abs(hole.Width - expected.Width) < Sheet.LengthTolerance && Math.Abs(hole.Height - expected.Height) < Sheet.LengthTolerance && !holes.OutAtTop(hole);
            if (whole) own = true;
            else if (own && (hole is not null || pass > 0)) holes.Fits(work, insert, expected, a);
            bool unseen = hole is null && own;
            if (hole is null && pass > 0) throw new Refusal("revit_refused", "A separate opening does not come out here: it goes beyond the edge of the wall, or the family does not cut the wall with a single opening. Choose another place or family", a.Where("left_mm"));
            // Where it stands now its hole is not its own or goes out of the wall: first it goes about where it must be, by the size its type names.
            if (hole is null) hole = expected with { Left = holes.Shape.Along(((LocationPoint)insert.Location).Point).Left - expected.Width / 2, Bottom = holes.Zero + insert.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM).AsDouble().Mm() };
            else expected = expected with { Width = hole.Width, Height = hole.Height };
            holes.Fits(work, insert, expected, a, slanted: whole || unseen);
            if (pass == 3) return;
            if (Math.Abs(hole.Left - expected.Left) > 1e-4)
            {
                Command.Unpinned(work, insert, a.Where("left_mm"));
                ElementTransformUtils.MoveElement(work.Doc, insert.Id, holes.Shape.Along(((LocationPoint)insert.Location).Point).Left is var now ? holes.Shape.Step(now, now + expected.Left - hole.Left) : XYZ.Zero);
                moved = true;
            }
            if (Math.Abs(hole.Bottom - expected.Bottom) > 1e-4)
            {
                Command.Unpinned(work, insert, a.Where("bottom_mm"));
                insert.Set(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, insert.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM).AsDouble() + (expected.Bottom - hole.Bottom).Ft(), a.Where("bottom_mm"));
                moved = true;
            }
        }
    }

    /// <summary>The asked place with the size that the type names; the real hole may differ.</summary>
    Hole Expected(Holes holes, FamilySymbol type, Args a) => new(a.Number("left_mm"), holes.Zero + a.Number("bottom_mm"), Nominal(type, WidthParameter) ?? 0, Nominal(type, HeightParameter) ?? 0);

    /// <summary>What a family cannot do is refused when it was asked for, and otherwise stays the way it came out.</summary>
    public static void Turn(Work work, Args a, string field, string now, bool can, Func<bool> flip, bool? named = null)
    {
        if (!a.New(field) || a.Text(field) == now || can && flip()) return;
        if (named ?? a.Named(field)) throw new Refusal("revit_refused", "This family does not flip that way. Remove this value or take another family", a.Where(field));
        work.Say($"{field}: was {a.Text(field)}, became {now}. This family does not flip");
        a.Yield(field, now);
    }

    static double? Nominal(FamilySymbol type, BuiltInParameter which) => (type.get_Parameter(which) ?? type.Family.get_Parameter(which)) is { HasValue: true } p ? p.AsDouble().Mm() : null;
}

sealed class DoorKind : InsertKind
{
    public override string Name => "door";
    public override string Title => "door in a wall";
    public override string Synonyms => "entrance door, front door, vestibule door, "
        + "gate, door leaf, swing side, rehang a door, door opening direction, door opens the wrong way, wicket door, interior door, "
        + "door block, sliding door, emergency exit, move a door, swing direction";
    protected override BuiltInCategory Category => BuiltInCategory.OST_Doors;
    protected override BuiltInParameter WidthParameter => BuiltInParameter.DOOR_WIDTH;
    protected override BuiltInParameter HeightParameter => BuiltInParameter.DOOR_HEIGHT;
}

sealed class WindowKind : InsertKind
{
    public override string Name => "window";
    public override string Title => "window in a wall";
    public override string Synonyms => "window unit, double glazing, glazing, window sill, attic glazing, wider window, move a window";
    protected override BuiltInCategory Category => BuiltInCategory.OST_Windows;
    protected override BuiltInParameter WidthParameter => BuiltInParameter.WINDOW_WIDTH;
    protected override BuiltInParameter HeightParameter => BuiltInParameter.WINDOW_HEIGHT;
}
