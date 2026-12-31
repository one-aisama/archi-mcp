using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

sealed class RoomKind : ElementKind
{
    public override string Name => "room";
    public override string Group => "rooms";
    public override string Title => "room inside closed walls";
    public override string Synonyms => "room function, room name, kitchen zone, name a room, rename a room, room number, rename room";
    public override bool Is(Element e) => e is Room { Location: not null };
    public override Field[] Fields =>
    [
        Field.Ref<Level>("level", "Level") with { Moves = true }, new("point_mm", Kind.Point, "Point inside the room [x, y], mm") { Moves = true },
        Field.Mm("height_mm", "Top of the room above its level. If not named on creation: up to the next storey, or as Revit does it when there is none above", 1) with { Optional = true },
        new("name", Kind.Text, "Name"), new("number", Kind.Text, "Room number. It may repeat on another floor or in another apartment: this will be reported"),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var room = (Room)e;
        var enclosed = room.Location is LocationPoint && room.Area > 0;
        return new()
        {
            ["level"] = room.Level?.UniqueId, ["point_mm"] = room.Location is LocationPoint p ? Plan.Point(p.Point) : null,
            ["name"] = room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString(), ["number"] = room.Number,
            ["height_mm"] = Height(room),
            ["area_m2"] = enclosed ? Math.Round(UnitUtils.ConvertFromInternalUnits(room.Area, UnitTypeId.SquareMeters), 4) : null,
            ["perimeter_mm"] = enclosed ? room.Perimeter.Mm() : null,
        };
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.ROOM_NAME, BuiltInParameter.ROOM_NUMBER, BuiltInParameter.ROOM_LEVEL_ID, BuiltInParameter.ROOM_UPPER_LEVEL, BuiltInParameter.ROOM_UPPER_OFFSET];
    public override BuiltInParameter[] Carries => [BuiltInParameter.ROOM_LOWER_OFFSET];
    public override BuiltInParameter[] Watches => [BuiltInParameter.ROOM_PHASE];

    public override Element Create(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var (x, y) = a.Point("point_mm");
        var room = At(work, level, new XYZ(x.Ft(), y.Ft(), level.ProjectElevation), a);
        SetNames(room, a);
        // Revit's own default height knows nothing of the storeys.
        if (a.Has("height_mm")) SetTop(room, level, a.Number("height_mm").Ft(), a.Where("height_mm"));
        else if (new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.ProjectElevation - level.ProjectElevation).Where(h => h >= 1800.0.Ft()).DefaultIfEmpty(0).Min() is > 0 and var storey) SetTop(room, level, storey, a.Where("level"));
        CheckEnclosed(work, room, a);
        // Revit puts a tag into the plan of the level by itself. It came with the room, so it is not a person's.
        foreach (var tag in new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_RoomTags).OfType<RoomTag>().Where(t => t.Room?.Id == room.Id).ToList())
            if (ElementKind.For(tag) is { } kind) work.Saw(tag, null, kind, kind.TryRead(work, tag));
        return work.Stage.Put(room);
    }

    /// <summary>
    /// A new room around the point. Revit's own "new room at a point" puts it into the phase it considers current, even
    /// one of another file, and that cannot be changed afterwards. So rooms are made in the free enclosed areas of the
    /// right phase, the nearest alone and then ten at a time, until one of them has the point inside.
    /// </summary>
    static Room At(Work work, Level level, XYZ point, Args a)
    {
        var (doc, phase) = (work.Doc, work.Stage.Phase);
        // Revit puts rooms only on a level that has a plan.
        var plan = level.FindAssociatedPlanViewId() == ElementId.InvalidElementId ? work.Stage.Put(ViewPlan.Create(doc, Draw.FamilyType(doc, ViewFamily.FloorPlan), level.Id)) : null;
        // A step of the floor or a low ceiling may leave one of the heights outside.
        XYZ[] inside = [point + XYZ.BasisZ * 0.1, point + XYZ.BasisZ, point + XYZ.BasisZ * 3];
        foreach (var areas in doc.get_PlanTopology(level, phase).Circuits.Cast<PlanCircuit>().Where(c => !c.IsRoomLocated).OrderBy(c => Inner(c)?.DistanceTo(new UV(point.X, point.Y)) ?? double.MaxValue).Select((c, i) => (Circuit: c, Few: (i + 9) / 10)).GroupBy(x => x.Few, x => x.Circuit))
        {
            var made = areas.Select(c => doc.Create.NewRoom(doc.Create.NewRoom(phase), c)).ToList();
            doc.Regenerate();
            var room = made.FirstOrDefault(r => inside.Any(r.IsPointInRoom));
            doc.Delete(made.Where(r => r != room).Select(r => r.Id).ToList());
            if (room is null) continue;
            if (plan is not null) doc.Delete(plan.Id);
            Move(room, point);
            return room;
        }
        throw inside.Select(p => doc.GetRoomAtPoint(p, phase)).FirstOrDefault(r => r?.LevelId == level.Id) is { } taken
            ? new Refusal("not_enclosed", $"There is already a room here, '{work.Words(taken)}'. Give another point", a.Where("point_mm")) : NotEnclosed(phase, a);
    }

    static UV? Inner(PlanCircuit area)
    {
        try { return area.GetPointInside(); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    static void Move(Room room, XYZ to)
    {
        var at = ((LocationPoint)room.Location).Point;
        ElementTransformUtils.MoveElement(room.Document, room.Id, new XYZ(to.X - at.X, to.Y - at.Y, 0));
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var room = (Room)e;
        if (a.New("level"))
        {
            if (room.UpperLimit is { } top && top.Id != room.LevelId) throw new Refusal("not_supported", $"The top of the room is bound to level '{work.Words(top)}'. Fix it first with element.set (ROOM_UPPER_LEVEL)", a.Where("level"));
            return false;
        }
        SetNames(room, a);
        if (a.New("height_mm")) SetTop(room, (Level)work.Doc.GetElement(room.LevelId), a.Number("height_mm").Ft(), a.Where("height_mm"));
        if (!a.New("point_mm")) return true;
        var (x, y) = a.Point("point_mm");
        Move(room, new XYZ(x.Ft(), y.Ft(), 0));
        CheckEnclosed(work, room, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        if (a.New("number")) SameNumbers(work, (Room)e);
        // A room that a person left between open walls may still be renamed.
        if (!a.New("point_mm")) return;
        var read = Read(work, e);
        foreach (var name in new[] { "area_m2", "perimeter_mm" })
            s.Add(name, read[name]?.DeepClone() ?? "the room is enclosed", read[name]?.DeepClone(), read[name] is not null);
    }

    /// <summary>The level its top is tied to. Room.UpperLimit stays empty for a new room even after it is set: the parameter itself does not.</summary>
    static Level? Upper(Room room) => room.Document.GetElement(room.get_Parameter(BuiltInParameter.ROOM_UPPER_LEVEL)?.AsElementId() ?? ElementId.InvalidElementId) as Level;
    static double? Height(Room room) => room.Document.GetElement(room.LevelId) is Level on && Upper(room) is { } up && room.get_Parameter(BuiltInParameter.ROOM_UPPER_OFFSET) is { HasValue: true } off
        ? (up.ProjectElevation + off.AsDouble() - on.ProjectElevation).Mm() : null;

    /// <summary>The level its top is tied to stays: a person may have chosen it.</summary>
    static void SetTop(Room room, Level level, double height, string at)
    {
        if (Upper(room) is not { } top) room.Set(BuiltInParameter.ROOM_UPPER_LEVEL, (top = level).Id, at);
        room.Set(BuiltInParameter.ROOM_UPPER_OFFSET, level.ProjectElevation + height - top.ProjectElevation, at);
    }

    static void SetNames(Room room, Args a)
    {
        if (a.New("name")) room.Set(BuiltInParameter.ROOM_NAME, a.Text("name"), a.Where("name"));
        if (a.New("number")) room.Number = a.Text("number");
    }

    /// <summary>Revit lets numbers repeat and only warns: on every storey and in every flat rooms may be counted from 1.</summary>
    static void SameNumbers(Work work, Room room)
    {
        var same = new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().Where(r => r.Id != room.Id && r.Number == room.Number && Stage.Of(r)?.Id == Stage.Of(room)?.Id).ToList();
        if (same.Count > 0)
            work.Say($"Number '{room.Number}' is used not only by this room: {string.Join("; ", same.Take(5).Select(r => $"{r.Name}, {r.Level?.Name ?? "not placed"}"))}{(same.Count > 5 ? $" and {same.Count - 5} more" : "")}. If this is not on purpose, give it another one");
    }

    static void CheckEnclosed(Work work, Room room, Args a)
    {
        work.Doc.Regenerate();
        if (!(room.Area > 0)) throw NotEnclosed(Stage.Of(room), a);
    }

    static Refusal NotEnclosed(Phase? phase, Args a) => new("not_enclosed", $"A room does not form here: in phase '{phase?.Name}' the walls around the point are not closed, the point is inside a wall, or there is already a room here. Close the walls or give another point", a.Where("point_mm"));
}
