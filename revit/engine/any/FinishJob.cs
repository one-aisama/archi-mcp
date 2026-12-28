using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The finish of rooms as thin walls, floors and ceilings of their own, and how much of each there is: from it a schedule
/// of finishes is made. What stands already stays and is counted, what is missing is made, so the job may be asked for
/// again after changes.
/// </summary>
sealed class FinishesJob : Job
{
    public override string Name => "job.finishes";
    public override string Title => "Room finishes: layers on walls, floors, ceilings by the boundaries, cut through by doors and windows. Writes the areas of each room for the finish schedule. A repeat only adds what is missing";
    public override string Synonyms => "tile the bathroom walls, "
        + "room finishes, wallpaper, laminate, wall tiling, finish floor, "
        + "tile floor, heated floor, wall finish, finish schedule, parquet, "
        + "ceiling finish, turnkey finishing";
    public override Field[] Fields =>
    [
        new("rooms", Kind.Texts, "Rooms: numbers from the plan or uid") { Optional = true },
        Field.Ref<Level>("level", "Or all rooms of this level") with { Optional = true },
        new("walls", Kind.List, "Wall finish: one or several bands one above another. Layers on top of each other are layers of one wall type")
        {
            Optional = true, Filled = true,
            Item =
            [
                Field.Ref<WallType>("type", "Type: a thin wall, its exterior side faces into the room"),
                Field.Mm("bottom_mm", "Bottom from the floor") with { Optional = true, Otherwise = 0 },
                Field.Mm("top_mm", "Top from the floor; not named: up to the ceiling, and without one up to the underside of the slab or roof above the room or to the top of the wall, whichever is lower. The height taken is in the reply") with { Optional = true },
            ],
        },
        new("floor", Kind.Group, "Floor from finish to finish. Goes around a stair opening, a shaft and a hole in the floor slab under it")
        {
            Optional = true, Item = [Field.Ref<FloorType>("type", "Floor type", t => !((FloorType)t).IsFoundationSlab), Field.Mm("top_mm", "Finished floor top from the level") with { Optional = true, Otherwise = 0 }],
        },
        new("ceiling", Kind.Group, "Ceiling from finish to finish, going around the stair opening") { Optional = true, Item = [Field.Ref<CeilingType>("type", "Ceiling type"), Field.Mm("height_mm", "Ceiling underside from the level")] },
        new("write", Kind.Group, "Which room parameters to write to; in text ones each layer goes on a new line. Without this field: only calculate")
        {
            Optional = true, Item = Written.Select(w => new Field(w.Name, Kind.Text, w.Title) { Optional = true }).ToArray(),
        },
        OverHand,
    ];

    static readonly (string Name, string Title)[] Written =
    [
        ("walls", "Wall finish"), ("walls_m2", "Its area"), ("floor", "Floor"), ("floor_m2", "Its area"),
        ("ceiling", "Ceiling"), ("ceiling_m2", "Its area"), ("rooms", "Numbers of all rooms of the request with the same finish"),
    ];

    /// <summary>One finish of a room with what stands of it, for the statement.</summary>
    sealed record Row(string Part, ElementType Type, List<Element> Things)
    {
        public string Words => Type.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString() is { Length: > 0 } told ? told : Type.Name;
        /// <summary>Square metres of it within the room, known when everything stands.</summary>
        public double Area { get; set; }
        /// <summary>Of a floor and a ceiling: where in the room there is a place for it.</summary>
        public Bearing? Place { get; set; }
    }

    /// <summary>One finish of the walls, mm from the floor. High is null when the request does not tell it.</summary>
    sealed record Belt(Args Asked, WallType Type, double Low, double? High)
    {
        /// <summary>How much of these heights is within the belt.</summary>
        public double Shares((double Low, double High) h) => Math.Min(h.High, High ?? double.MaxValue) - Math.Max(h.Low, Low);
        /// <summary>A wall of these heights is a part of the belt and does not only touch it. The belt may be as low as a skirting.</summary>
        public bool Has((double Low, double High) h) => Shares(h) > Math.Min(100, ((High ?? double.MaxValue) - Low) / 2);
    }

    static void Once(List<string> also, string line) { if (!also.Contains(line)) also.Add(line); }
    static double SquareMetres(double feet) => Math.Round(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.SquareMeters), 2, MidpointRounding.AwayFromZero);
    static string Called(Room room) => $"{room.Number} {room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString()}";
    static JsonArray One(Element e) => new(new JsonObject { ["element"] = e.UniqueId });

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        if (!a.Names("walls") && !a.Has("floor") && !a.Has("ceiling")) throw new Refusal("bad_args", "It is not said what to finish: walls, floor or ceiling", a.Where("walls"));
        var (rows, before, tops, ceiling) = (new List<(Room Room, List<Row> Rows)>(), new Dictionary<ElementId, double>(), new List<(string Room, double High, string To)>(), a.Group("ceiling"));
        var belts = a.List("walls").Select(l => new Belt(l, work.Get<WallType>(l, "type"), l.Number("bottom_mm"), l.Has("top_mm") ? l.Number("top_mm") : ceiling?.Number("height_mm"))).ToList();
        foreach (var l in belts)
        {
            if (l.High <= l.Low) throw new Refusal("bad_args", $"Band top {l.High} is not above its bottom {l.Low}", l.Asked.Where("top_mm"));
            if (belts.Any(o => o != l && o.Low <= l.Low && l.Low < (o.High ?? double.MaxValue))) throw new Refusal("bad_args", "Two finish bands at the same height. Layers on top of each other are set by one wall type", l.Asked.Where("bottom_mm"));
        }

        foreach (var room in RoomViewsJob.Rooms(work, a))
        {
            var mine = new List<Row>();
            before[room.Id] = room.Area;
            rows.Add((room, mine));
            // A ceiling is told by its height over the level, a belt by that over the floor.
            var here = belts.Select(l => l.High is null || l.Asked.Has("top_mm") ? l : l with { High = l.High - room.BaseOffset.Mm() }).ToList();
            if (here.Count > 0) foreach (var step in Walls(work, room, here, mine, tops, also, a.Flag("over_hand_changes"))) yield return step;
            foreach (var (part, asked) in new[] { ("floor", a.Group("floor")), ("ceiling", ceiling) })
                if (asked is not null) foreach (var step in Slabs(work, room, part, asked, mine, also)) yield return step;
        }
        Count(rows, before, also);
        if (tops.Count > 0)
            also.Add($"Wall finish top is not named, taken {string.Join("; ", tops.GroupBy(t => (t.High, t.To)).Select(g => $"up to {g.Key.To}: {g.Key.High} mm from the floor ({string.Join(", ", g.Select(t => t.Room).Distinct())})"))}");

        yield return new(Told(rows));
        if (a.Group("write") is not { } write) yield break;
        var written = new Values(a);
        string Key(List<Row> all) => string.Join('\n', all.Select(r => $"{r.Part} {r.Type.Id}"));
        foreach (var (room, all) in rows)
        {
            foreach (var part in new[] { "walls", "floor", "ceiling" })
            {
                var (some, area) = (all.Where(r => r.Part == part).ToList(), part + "_m2");
                if (some.Count == 0) continue;
                if (write.Has(part)) written.Put(room, write.Text(part), write.Where(part), string.Join("\r\n", some.Select(r => r.Words)));
                if (write.Has(area)) written.Put(room, write.Text(area), write.Where(area), string.Join("\r\n", some.Select(r => r.Area.ToString("0.00", CultureInfo.InvariantCulture))), Math.Round(some.Sum(r => r.Area), 2), "m2");
            }
            if (write.Has("rooms")) written.Put(room, write.Text("rooms"), write.Where("rooms"), string.Join(", ", rows.Where(r => Key(r.Rows) == Key(all)).Select(r => r.Room.Number).OrderBy(Pattern.Ordered, StringComparer.Ordinal)));
        }
        foreach (var step in written.Steps()) yield return step;
    }

    static IEnumerable<JobStep> Walls(Work work, Room room, List<Belt> belts, List<Row> mine, List<(string Room, double High, string To)> tops, List<string> also, bool overHand)
    {
        var (called, ground) = (Called(room), new Ground(room));
        // All belts go by the bare walls: once the first one stands, it is the edge of the room itself.
        var above = belts.Any(l => l.High is null) ? new Above(work, room, ground) : null;
        foreach (var (belt, sides) in belts.Select(l => (l, Sides(work, room, l, also))).ToList())
        {
            var (type, thick) = (belt.Type, belt.Type.Width);
            var stands = Standing(work, room, ground, belt);
            // One wall through two belts of the same type is counted in the one where most of it is.
            var row = new Row("walls", type, stands.Where(w => belts.Where(o => o.Type.Id == type.Id).MaxBy(o => o.Shares(Heights(room, w))) == belt).Cast<Element>().ToList());
            mine.Add(row);
            foreach (var h in row.Things.Select(w => Heights(room, (Wall)w)).Distinct().Where(h => Math.Abs(h.Low - belt.Low) > 5 || Math.Abs(h.High - (belt.High ?? h.High)) > 5))
                also.Add($"{called}: '{type.Name}' already stands from {h.Low} to {h.High} mm from the floor, and the request is from {belt.Low}{(belt.High is { } top ? $" to {top}" : "")}: not touched");
            int made = 0;
            foreach (var chain in sides.Select(loop => loop.SelectMany(side => Stretches(side, stands, thick)).ToList()))
            {
                var walls = chain.Select(s => s.There).ToArray();
                foreach (var (i, axis) in Middles(chain, thick))
                {
                    var side = chain[i];
                    if (side.There is not null) continue;
                    var (high, to) = belt.High is { } named ? (named, "") : above!.Over(side.Edge, thick, side.Top);
                    if (high - belt.Low < 10)
                    {
                        Once(also, $"{called}: '{type.Name}' from {belt.Low} mm is not built where there is no room: up to {to} it is {high} mm from the floor");
                        continue;
                    }
                    if (belt.High is null) tops.Add((room.Number, high, to));
                    var (from, till) = (axis.GetEndPoint(0), axis.GetEndPoint(1));
                    var values = new JsonObject
                    {
                        ["type"] = type.UniqueId, ["level"] = room.Level.UniqueId, ["start_mm"] = Plan.Point(from), ["end_mm"] = Plan.Point(till), ["line"] = "center", ["outside"] = "left",
                        ["bottom_mm"] = room.BaseOffset.Mm() + belt.Low, ["height_mm"] = high - belt.Low, ["structural"] = false,
                    };
                    if (axis is Arc) values["bulge_mm"] = (axis.Evaluate(0.5, true) - (from + till) / 2).DotProduct(Left(from, till)).Mm();
                    var step = new JobStep("wall.create", values);
                    yield return step;
                    var wall = walls[i] = (Wall)work.Doc.GetElement(step.Element);
                    row.Things.Add(wall);
                    made++;
                    // Joined to the wall behind, it is cut by its doors and windows.
                    var body = Bodies.Of(wall);
                    foreach (var behind in side.Behind.Where(b => Bodies.Touch(body, Bodies.Of(b)))) yield return new("element.join", new() { ["elements"] = One(wall), ["with"] = One(behind), ["over_hand_changes"] = overHand });
                }
                // Butted in a corner, one wall would cover a strip of the other, and the areas would count it.
                for (int i = 0; i < chain.Count; i++)
                {
                    var next = (i + 1) % chain.Count;
                    var (fresh, other, end) = chain[i].There is null ? (walls[i], walls[next], 1) : (walls[next], walls[i], 0);
                    if (fresh is null || other is null || fresh.Id == other.Id || chain[i].There is not null && chain[next].There is not null) continue;
                    if (chain[i].Edge is Line one && chain[next].Edge is Line two && Math.Abs(Way(one).DotProduct(Way(two))) > 1 - 1e-6) continue;
                    var (corner, past) = (((LocationCurve)fresh.Location).Curve.GetEndPoint(end), ((LocationCurve)other.Location).Curve);
                    // One that goes on past the corner, along the next room, cannot be mitered with it.
                    if (((LocationCurve)fresh.Location).get_ElementsAtJoin(end).Cast<Element>().Any(e => e.Id == other.Id) && new[] { 0, 1 }.Any(k => past.GetEndPoint(k).DistanceTo(corner) < thick))
                        yield return new("wall.join_end", new() { ["element"] = fresh.UniqueId, ["end"] = end == 1 ? "end" : "start", ["type"] = "miter" });
                }
            }
            if (stands.Count > 0 && made > 0) also.Add($"{called}: '{type.Name}' was not everywhere, walls added: {made}");
        }
    }

    static IEnumerable<JobStep> Slabs(Work work, Room room, string part, Args asked, List<Row> mine, List<string> also)
    {
        var (floor, ground, level) = (part == "floor", new Ground(room), room.Level.ProjectElevation);
        var type = (HostObjAttributes)(floor ? work.Get<FloorType>(asked, "type") : work.Get<CeilingType>(asked, "type"));
        var there = new FilteredElementCollector(work.Doc).OfClass(floor ? typeof(Floor) : typeof(Ceiling)).WherePasses(ground.Near(level - 100, level + 100))
            .Where(e => e.GetTypeId() == type.Id && e.LevelId == room.LevelId && work.Stage.Has(e) && !(ground.Of(e) < 0.01 * ground.Area)).ToList();
        var row = new Row(part, type, there);
        mine.Add(row);
        var (field, height) = floor ? ("top_mm", BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM) : ("height_mm", BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM);
        foreach (var at in there.Select(e => e.get_Parameter(height)?.AsDouble().Mm()).OfType<double>().Distinct().Where(at => Math.Abs(at - asked.Number(field)) > 1))
            also.Add($"{Called(room)}: '{type.Name}' already lies at {at} mm from the level, and the request is {asked.Number(field)}: not touched");
        if (ground.Outline is not { } outline)
        {
            if (there.Count == 0) also.Add($"{Called(room)}: the boundary is not made of lines and arcs, {(floor ? "floor" : "ceiling")} not placed");
            yield break;
        }
        double face = level + asked.Number(field).Ft(), thick = type.GetCompoundStructure()?.GetWidth() ?? 0;
        try { row.Place = new(work, ground, outline, type.Id, floor ? face - thick : face, floor ? face : face + thick, !floor); }
        catch (Refusal r) when (there.Count == 0) { throw new Refusal(r.Code, $"{Called(room)}: {r.Message}. Place the {(floor ? "floor" : "ceiling")} here yourself with command {part}.create, with a contour that goes around the opening", asked.At); }
        catch (Refusal) { }
        if (there.Count > 0 || row.Place is not { } place) yield break;
        if (place.Parts.Count == 0) { also.Add($"{Called(room)}: {(floor ? "there is no floor slab under the room, only an opening: the floor" : "under the floor slab there is only a stair opening: the ceiling")} is not placed"); yield break; }
        if (place.Gaps.Count > 0) also.Add($"{Called(room)}: {(floor ? "the floor goes around floor slab openings" : "the ceiling goes around the stair opening")} — {string.Join(", ", place.Gaps.Select(Size))}");
        if (SquareMetres(place.Doubt) is > 0 and var bare) also.Add($"{Called(room)}: a floor slab was found only under {(SquareMetres(ground.Area) - bare).ToString(CultureInfo.InvariantCulture)} of {SquareMetres(ground.Area).ToString(CultureInfo.InvariantCulture)} m², the rest was not counted as an opening, the floor is laid over the whole room");
        foreach (var piece in place.Parts)
        {
            var values = new JsonObject { ["type"] = type.UniqueId, ["level"] = room.Level.UniqueId, ["contour_mm"] = piece[0].Json(0), [field] = asked.Number(field) };
            if (piece.Count > 1) values["holes"] = new JsonArray(piece.Skip(1).Select(h => (JsonNode)new JsonObject { ["contour_mm"] = h.Json(0) }).ToArray());
            var step = new JobStep(part + ".create", values);
            yield return step;
            there.Add(work.Doc.GetElement(step.Element));
        }
        if (there.Sum(e => ground.Of(e) ?? 0) > 1.02 * place.Area)
            throw new Refusal("mismatch", $"{Called(room)}: the shaft did not cut the {(floor ? "floor" : "ceiling")}, and it closed the shaft. Check the shaft bottom and top: shaft.change", asked.At);
    }

    /// <summary>How great a hole is: by its sides when it is a rectangle, however it is turned.</summary>
    static string Size(Figure hole) => hole.Sides is [Line a, Line b, Line c, Line] && Math.Abs(Way(a).DotProduct(Way(b))) < 1e-6 && Math.Abs(a.Length - c.Length) < 1e-3
        ? $"{Math.Round(a.Length.Mm()).ToString(CultureInfo.InvariantCulture)} × {Math.Round(b.Length.Mm()).ToString(CultureInfo.InvariantCulture)} mm" : $"{SquareMetres(hole.Area).ToString(CultureInfo.InvariantCulture)} m²";

    /// <summary>The areas when everything stands. Each room gets only what is in it.</summary>
    static void Count(List<(Room Room, List<Row> Rows)> rows, Dictionary<ElementId, double> before, List<string> also)
    {
        var whole = new HashSet<string>();
        foreach (var (room, mine) in rows)
        {
            var ground = new Ground(room);
            double Part(Element e)
            {
                if (ground.Of(e) is { } within) return within;
                whole.Add(e.Name);
                return e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble();
            }
            foreach (var row in mine)
            {
                var area = row.Things.Sum(Part);
                row.Area = SquareMetres(area);
                if (row.Part == "walls" || row.Things.Count == 0) continue;
                var place = row.Place?.Area ?? ground.Area;
                if (area < 0.98 * place) also.Add($"{Called(room)}: '{row.Type.Name}' does not cover the whole room — {row.Area.ToString(CultureInfo.InvariantCulture)} of {SquareMetres(place).ToString(CultureInfo.InvariantCulture)} m²");
                else if (area > 1.02 * place) also.Add($"{Called(room)}: '{row.Type.Name}' covers a floor slab opening — {string.Join(", ", row.Place!.Gaps.Select(Size))}. It was there before and is not touched, {row.Part}.change changes the contour");
            }
        }
        if (whole.Count > 0) also.Add($"Revit does not divide these by room, counted whole: {string.Join("; ", whole)}");
        var smaller = rows.Select(r => (r.Room, Was: SquareMetres(before[r.Room.Id]), Now: SquareMetres(r.Room.Area))).Where(r => r.Was != r.Now).ToList();
        if (smaller.Count > 0)
            also.Add($"Room area is now measured to the finish, m²: {string.Join("; ", smaller.Take(20).Select(r => $"{r.Room.Number} — {r.Was.ToString(CultureInfo.InvariantCulture)} → {r.Now.ToString(CultureInfo.InvariantCulture)}"))}{(smaller.Count > 20 ? $" and {smaller.Count - 20} more" : "")}");
    }

    static JsonObject Told(List<(Room Room, List<Row> Rows)> rows)
    {
        JsonObject Of(string part, string type, double area) => new() { ["part"] = part, ["type"] = type, ["m2"] = Math.Round(area, 2) };
        JsonObject In(Room room, Row row)
        {
            var told = Of(row.Part, row.Type.Name, row.Area);
            if (row.Part == "walls") told["from_to_mm"] = new JsonArray(row.Things.Select(w => Heights(room, (Wall)w)).Distinct().Order().Select(h => (JsonNode)Draw.Array(h.Low, h.High)).ToArray());
            return told;
        }
        return new()
        {
            ["rooms"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject
            {
                ["room"] = Called(r.Room), ["room_m2"] = SquareMetres(r.Room.Area), ["finishes"] = new JsonArray(r.Rows.Select(x => (JsonNode)In(r.Room, x)).ToArray()),
            }).ToArray()),
            ["total"] = new JsonArray(rows.SelectMany(r => r.Rows).GroupBy(x => (x.Part, x.Type.Name)).Select(g => (JsonNode)Of(g.Key.Part, g.Key.Name, g.Sum(x => x.Area))).ToArray()),
        };
    }

    /// <summary>From where to where a wall goes, mm from the floor of the room.</summary>
    static (double Low, double High) Heights(Room room, Wall w)
    {
        var low = Math.Round((w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble() - room.BaseOffset).Mm(), 1);
        return (low, Math.Round(low + w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble().Mm(), 1));
    }

    /// <summary>The walls of the type of this belt that look into the room at its height.</summary>
    static List<Wall> Standing(Work work, Room room, Ground ground, Belt belt) => new FilteredElementCollector(work.Doc).OfClass(typeof(Wall)).WherePasses(ground.Near(room.Level.ProjectElevation - 100, room.Level.ProjectElevation + 100)).Cast<Wall>()
        .Where(w => w.GetTypeId() == belt.Type.Id && w.LevelId == room.LevelId && work.Stage.Has(w) && belt.Has(Heights(room, w)) && ground.Meets(w)).ToList();

    /// <summary>
    /// A stretch of the edge of the room that is finished in one piece, the room on its left, the walls behind it and the
    /// height they come to, feet. Meets: the next one begins where it ends. There: the finish that stands along it already.
    /// </summary>
    sealed record Side(Curve Edge, List<Wall> Behind, double Top, bool Meets, Wall? There = null);

    static XYZ Left(XYZ from, XYZ to) => XYZ.BasisZ.CrossProduct((to - from).Normalize());
    static XYZ Way(Curve line) => (line.GetEndPoint(1) - line.GetEndPoint(0)).Normalize();

    /// <summary>
    /// The edges of the room, one loop after another, without what needs no finish: lines that part rooms and glazed walls.
    /// Where this finish stands already, or a thin one that ends lower than this belt begins, the edge is that of the wall
    /// behind it. Any other finish is what this one is laid on.
    /// </summary>
    static List<List<Side>> Sides(Work work, Room room, Belt belt, List<string> also)
    {
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var (doc, sides, linked) = (work.Doc, new List<List<Side>>(), false);
        foreach (var loop in room.GetBoundarySegments(options))
        {
            var (chain, open) = (new List<Side>(), false);
            foreach (var s in loop)
            {
                var by = doc.GetElement(s.ElementId);
                if (by is CurveElement or Wall { WallType.Kind: WallKind.Curtain })
                {
                    if (chain.Count > 0) chain[^1] = chain[^1] with { Meets = false }; else open = true;
                    continue;
                }
                linked |= by is RevitLinkInstance;
                var curve = s.GetCurve();
                XYZ from = Plan.Down(curve.GetEndPoint(0)), to = Plan.Down(curve.GetEndPoint(1));
                Curve edge = curve is Line ? Line.CreateBound(from, to) : Arc.Create(from, to, Plan.Down(curve.Evaluate(0.5, true)));
                if (by is Wall skin && (skin.GetTypeId() == belt.Type.Id || skin.Width.Mm() <= Thin && !belt.Has(Heights(room, skin))) && Against(work, skin, edge) is { } behind)
                {
                    // The end of a finish that stops short.
                    if (edge is Line && ((LocationCurve)skin.Location).Curve is Line axis && Math.Abs(Way(edge).DotProduct(axis.Direction)) < 0.5) continue;
                    chain.Add(new(Inward(edge, -skin.Width), behind.OfType<Wall>().ToList(), behind.Select(e => Top(e)).DefaultIfEmpty(double.MaxValue).Max(), true));
                }
                else chain.Add(new(edge, by is Wall wall ? [wall] : [], Top(by, s.LinkElementId), true));
            }
            if (open && chain.Count > 0) chain[^1] = chain[^1] with { Meets = false };
            // Edges put back to the bare walls go on until they meet again.
            for (int i = 0; i < chain.Count && chain.Count > 1; i++)
            {
                var next = (i + 1) % chain.Count;
                Curve one = chain[i].Edge, two = chain[next].Edge;
                XYZ end = one.GetEndPoint(1), start = two.GetEndPoint(0);
                if (!chain[i].Meets || end.DistanceTo(start) < 1e-4 || Cross(one, two, end, 100.0.Ft()) is not { } corner) continue;
                chain[i] = chain[i] with { Edge = Between(one, one.GetEndPoint(0), corner) };
                chain[next] = chain[next] with { Edge = Between(two, corner, two.GetEndPoint(1)) };
            }
            // One wall of the room may stand along several, and the loop may begin in the middle of it.
            for (int i = 0; i < chain.Count && chain.Count > 1;)
            {
                var (a, next) = (chain[i], (i + 1) % chain.Count);
                var b = chain[next];
                if (!a.Meets || a.Edge is not Line || b.Edge is not Line || Way(a.Edge).DotProduct(Way(b.Edge)) < 1 - 1e-9 || a.Edge.GetEndPoint(1).DistanceTo(b.Edge.GetEndPoint(0)) > 1e-3 || Math.Abs(a.Top - b.Top) > 1e-3) { i++; continue; }
                chain[i] = new(Line.CreateBound(a.Edge.GetEndPoint(0), b.Edge.GetEndPoint(1)), a.Behind.Concat(b.Behind).DistinctBy(w => w.Id).ToList(), a.Top, b.Meets);
                chain.RemoveAt(next);
                if (next == 0) i--;
            }
            sides.Add(chain);
        }
        if (linked) Once(also, $"{Called(room)}: walls from a link are finished, but doors and windows of the link do not cut the finish");
        return sides;

        double Top(Element? e, ElementId? inLink = null)
        {
            if (e is RevitLinkInstance link) return link.GetLinkDocument()?.GetElement(inLink)?.get_BoundingBox(null) is { } there ? Query.Around(link.GetTotalTransform(), there.Min, there.Max).Max.Z : double.MaxValue;
            return e?.get_BoundingBox(null)?.Max.Z ?? double.MaxValue;
        }
    }

    /// <summary>What a wall of the room stands against, or null when it is no finish at all: it is thick, and there is nothing behind it.</summary>
    static List<Element>? Against(Work work, Wall skin, Curve face)
    {
        var (found, box) = (new Dictionary<ElementId, Element>(), skin.get_BoundingBox(null));
        foreach (var share in new[] { 0.2, 0.5, 0.8 })
        {
            var at = face.ComputeDerivatives(share, true);
            var p = at.Origin - XYZ.BasisZ.CrossProduct(at.BasisX.Normalize()) * (skin.Width + 10.0.Ft());
            var near = new BoundingBoxIntersectsFilter(new Outline(new(p.X - 0.01, p.Y - 0.01, box.Min.Z), new(p.X + 0.01, p.Y + 0.01, box.Max.Z)));
            foreach (var e in new FilteredElementCollector(work.Doc).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_Walls, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns])).WhereElementIsNotElementType().WherePasses(near))
                if (e.Id != skin.Id && e.GetTypeId() != skin.GetTypeId() && work.Stage.Has(e) && Plan.Heights(e, p).Any()) found[e.Id] = e;
        }
        return found.Count > 0 ? [.. found.Values] : skin.Width.Mm() <= Thin ? [] : null;
    }

    /// <summary>A wall no thicker than this is a finish and stands by nothing but another wall, mm.</summary>
    const double Thin = 60;

    /// <summary>The side cut where the finish along it begins and ends. A gap less than a hand is left alone.</summary>
    static List<Side> Stretches(Side side, List<Wall> stands, double thick)
    {
        if (side.Edge is not Line)
            return [side with { There = stands.FirstOrDefault(w => ((LocationCurve)w.Location).Curve is Arc arc && side.Edge.Distance(Plan.Down(arc.Evaluate(0.5, true))) < w.Width + 60.0.Ft()) }];
        var (from, way, length) = (side.Edge.GetEndPoint(0), Way(side.Edge), side.Edge.Length);
        var least = Math.Min(length / 2, Math.Max(100.0.Ft(), 3 * thick));
        Curve On(double a, double b) => Line.CreateBound(from + way * a, from + way * b);
        var parts = new List<(double From, double To, Wall? There)>();
        double at = 0;
        foreach (var (wall, a, b) in stands.Where(w => ((LocationCurve)w.Location).Curve is Line axis && Math.Abs(axis.Direction.DotProduct(way)) > 1 - 1e-6
                && Math.Abs((Plan.Down(axis.Origin) - from).DotProduct(XYZ.BasisZ.CrossProduct(way))) < w.Width + 60.0.Ft())
            .Select(w => (Wall: w, Ends: new[] { 0, 1 }.Select(i => (((LocationCurve)w.Location).Curve.GetEndPoint(i) - from).DotProduct(way)).Order().ToArray()))
            // Its end lies on the middle of the next one.
            .Select(x => (x.Wall, From: Math.Max(0, x.Ends[0] - x.Wall.Width), To: Math.Min(length, x.Ends[1] + x.Wall.Width))).Where(x => x.To - x.From > least).OrderBy(x => x.From))
        {
            if (b - at < least) continue;
            var start = a - at > least ? a : at;
            if (start > at) parts.Add((at, start, null));
            parts.Add((start, b, wall));
            at = b;
        }
        if (length - at > least || parts.Count == 0) parts.Add((at, length, null)); else parts[^1] = (parts[^1].From, length, parts[^1].There);
        return parts.Select((p, i) => side with { Edge = On(p.From, p.To), There = p.There, Meets = i < parts.Count - 1 || side.Meets }).ToList();
    }

    /// <summary>
    /// The middle lines of walls that lie against the edges. In a corner each ends on the middle of the other, clear of the
    /// walls behind: an end that touches one of those Revit would pull into it.
    /// </summary>
    static IEnumerable<(int Of, Curve Axis)> Middles(List<Side> loop, double thick)
    {
        var axes = loop.Select(s => s.Edge.Length > thick ? Inward(s.Edge, thick / 2) : null).ToList();
        for (int i = 0; i < loop.Count; i++)
        {
            if (axes[i] is not { } own) continue;
            var (before, after) = ((i + loop.Count - 1) % loop.Count, (i + 1) % loop.Count);
            XYZ? from = loop.Count > 1 && loop[before].Meets && axes[before] is { } a ? Cross(own, a, own.GetEndPoint(0), thick) : null, to = loop.Count > 1 && loop[i].Meets && axes[after] is { } b ? Cross(own, b, own.GetEndPoint(1), thick) : null;
            yield return (i, Between(own, from ?? own.GetEndPoint(0), to ?? own.GetEndPoint(1)));
        }
    }

    static Curve Inward(Curve edge, double by)
    {
        if (edge is not Arc arc) return edge.CreateTransformed(Transform.CreateTranslation(Left(edge.GetEndPoint(0), edge.GetEndPoint(1)) * by));
        // To the left of an arc that turns left lies its centre.
        XYZ On(XYZ p) => arc.Center + (p - arc.Center) * ((arc.Radius - by * Math.Sign(arc.Normal.Z)) / arc.Radius);
        return Arc.Create(On(arc.GetEndPoint(0)), On(arc.GetEndPoint(1)), On(arc.Evaluate(0.5, true)));
    }

    /// <summary>Where two lines meet near this place, or null when they run past each other.</summary>
    static XYZ? Cross(Curve a, Curve b, XYZ near, double thick)
    {
        Curve Whole(Curve c) { var whole = c.Clone(); whole.MakeUnbound(); return whole; }
        if (Whole(a).Intersect(Whole(b), out var met) != SetComparisonResult.Overlap || met is null) return null;
        var p = met.Cast<IntersectionResult>().Select(r => r.XYZPoint).MinBy(q => q.DistanceTo(near));
        return p is null || p.DistanceTo(near) > 5 * thick ? null : p;
    }

    static Curve Between(Curve axis, XYZ from, XYZ to)
    {
        if (axis is not Arc arc) return Line.CreateBound(from, to);
        var (was, now) = (arc.Evaluate(0.5, true) - arc.Center, from + to - arc.Center * 2);
        var middle = now.GetLength() < 1e-6 ? was : now.Normalize() * arc.Radius * (now.DotProduct(was) < 0 ? -1 : 1);
        return Arc.Create(from, to, arc.Center + middle);
    }
}
