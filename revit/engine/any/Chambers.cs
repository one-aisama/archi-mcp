using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>A room and what can be measured on its plan. Lengths are in feet.</summary>
sealed class Chamber
{
    public readonly Room Room;
    public readonly Ground Ground;
    public readonly double Floor;
    /// <summary>What is higher over the floor belongs to it no more.</summary>
    public readonly double Top;
    /// <summary>Half of the room is not lower. Null when nothing covers it.</summary>
    public readonly double? Height;
    /// <summary>What covers it is not level.</summary>
    public readonly bool Sloped;
    /// <summary>Its floor lies deeper under the ground than half of its height.</summary>
    public bool Deep;
    /// <summary>Places all over the room, equally far from each other.</summary>
    public readonly List<XYZ> Spots = [];
    readonly List<(XYZ A, XYZ B)> sides;

    public Chamber(Site site, Room room)
    {
        (Room, Ground, Floor) = (room, new(room), room.Level.ProjectElevation + room.BaseOffset);
        sides = Ground.Rims.SelectMany(rim => rim.Select((p, i) => (p, rim[(i + 1) % rim.Count]))).ToList();
        var step = Math.Max(150.0.Ft(), Math.Sqrt(Ground.Area / 80));
        for (var x = Ground.Min.X + step / 2; x < Ground.Max.X; x += step)
            for (var y = Ground.Min.Y + step / 2; y < Ground.Max.Y; y += step)
                if (new XYZ(x, y, 0) is var p && Ground.Holds(p)) Spots.Add(p);
        if (Spots.Count == 0 && Heart.Of(room) is { } heart) Spots.Add(Plan.Down(heart));

        // Lower than a meter over the floor there are steps and tables, and higher than twenty other storeys.
        double least = 1000.0.Ft(), most = 20_000.0.Ft(), aside = 50.0.Ft();
        var over = new List<(double High, bool Leans)>();
        foreach (var p in Spots)
        {
            if (site.Through(p, Floor + least, Floor + most).ToList() is not { Count: > 0 } above) continue;
            var (z, of) = above.MinBy(x => x.Z);
            // The finish lies on the level or a little over it, and sometimes under.
            var low = site.Through(p, Floor - 3 * Site.Little, Floor + 3 * Site.Little).Select(x => x.Z).DefaultIfEmpty(Floor).Max();
            bool Leans(XYZ way) => site.Of(of)!.Heights(p.X + way.X, p.Y + way.Y).Select(other => Math.Abs(other - z).Mm()).Where(d => d < 150).DefaultIfEmpty(0).Min() > 1;
            over.Add((z - low, Leans(XYZ.BasisX * aside) || Leans(XYZ.BasisY * aside)));
        }
        if (over.Count * 2 > Spots.Count) Height = Middle(over.Select(o => o.High));
        Sloped = over.Count(o => o.Leans) * 6 > Spots.Count;
        Top = Floor + over.Select(o => o.High).Append(2500.0.Ft()).Max();
    }

    static double Middle(IEnumerable<double> all) => all.Order().ToList() is var sorted ? sorted[sorted.Count / 2] : 0;

    public bool Holds(XYZ p) => p.X > Ground.Min.X && p.X < Ground.Max.X && p.Y > Ground.Min.Y && p.Y < Ground.Max.Y && Ground.Holds(p);

    /// <summary>The first place inside on a way that begins in a wall.</summary>
    public XYZ? Enter(XYZ from, XYZ way) => Enumerable.Range(1, 30).Select(i => Plan.Down(from) + way * (i * Site.Little / 2)).FirstOrDefault(Holds);

    /// <summary>How far it is from this place to the edge of the room.</summary>
    double Free(XYZ p, XYZ way)
    {
        var least = double.MaxValue;
        foreach (var (a, b) in sides)
        {
            double ax = a.X - p.X, ay = a.Y - p.Y, bx = b.X - p.X, by = b.Y - p.Y, one = way.X * ay - way.Y * ax, other = way.X * by - way.Y * bx;
            if (one > 0 == other > 0) continue;
            var share = one / (one - other);
            var free = (ax + (bx - ax) * share) * way.X + (ay + (by - ay) * share) * way.Y;
            if (free >= 0 && free < least) least = free;
        }
        return least;
    }

    /// <summary>From edge to edge through this place.</summary>
    public double Across(XYZ p, XYZ way) => Free(p, way) + Free(p, -way);

    /// <summary>The usual width: at every place the shorter of the ways along the longest side and square to it, and of all the places the middle one.</summary>
    public double? Width()
    {
        if (Spots.Count == 0) return null;
        var (a, b) = sides.MaxBy(s => s.A.DistanceTo(s.B));
        var (along, aside) = ((b - a).Normalize(), XYZ.BasisZ.CrossProduct((b - a).Normalize()));
        return Middle(Spots.Select(p => Math.Min(Across(p, along), Across(p, aside))));
    }

    /// <summary>How many times it is deeper, seen from this place at a window, than it is wide.</summary>
    public double Depth(XYZ p, XYZ way)
    {
        var (deep, aside) = (Free(p, way), XYZ.BasisZ.CrossProduct(way));
        return Across(p, way) / Middle(new[] { 0.25, 0.5, 0.75 }.Select(share => Across(p + way * (deep * share), aside)));
    }

    /// <summary>
    /// The width of the tightest place that one has to pass between these doors. The room is laid out in squares, and they are put together
    /// beginning with the widest places, until all the doors are joined: the last square is that place.
    /// </summary>
    public double? Passage(List<XYZ> doors)
    {
        const int Turns = 12;
        var step = Math.Max(Site.Little, Math.Sqrt(Ground.Area / 800));
        var (m, n) = ((int)Math.Ceiling((Ground.Max.X - Ground.Min.X) / step), (int)Math.Ceiling((Ground.Max.Y - Ground.Min.Y) / step));
        var ways = Enumerable.Range(0, Turns).Select(i => i * Math.PI / Turns).Select(a => new XYZ(Math.Cos(a), Math.Sin(a), 0)).ToList();
        var wide = new double[m * n];
        XYZ At(int k) => new(Ground.Min.X + (k / n + 0.5) * step, Ground.Min.Y + (k % n + 0.5) * step, 0);
        for (int k = 0; k < wide.Length; k++)
            if (At(k) is var p && Ground.Holds(p)) wide[k] = ways.Min(w => Across(p, w));
        IEnumerable<int> Beside(int k)
        {
            if (k >= n) yield return k - n;
            if (k + n < wide.Length) yield return k + n;
            if (k % n > 0) yield return k - 1;
            if (k % n < n - 1) yield return k + 1;
        }
        // Right at a wall and in a corner it is narrow everywhere: from a door one steps to where it is wider.
        int Step(XYZ door)
        {
            var k = Enumerable.Range(0, wide.Length).Where(i => wide[i] > 0).MinBy(i => At(i).DistanceTo(Plan.Down(door)));
            while (Beside(k).Append(k).MaxBy(i => wide[i]) is var next && wide[next] > wide[k] + 1.0.Ft()) k = next;
            return k;
        }
        if (!wide.Any(w => w > 0)) return null;
        var ends = doors.Select(Step).Distinct().ToList();
        var of = Enumerable.Repeat(-1, wide.Length).ToArray();
        int Root(int k) { while (of[k] != k) k = of[k] = of[of[k]]; return k; }
        foreach (var k in Enumerable.Range(0, wide.Length).Where(i => wide[i] > 0).OrderByDescending(i => wide[i]))
        {
            of[k] = k;
            foreach (var other in Beside(k)) if (of[other] >= 0) of[Root(other)] = Root(k);
            if (ends.All(e => of[e] >= 0) && ends.All(e => Root(e) == Root(ends[0]))) return wide[k];
        }
        return null;
    }
}

/// <summary>Rooms with all that a norm asks about them.</summary>
sealed class Rooms(Site site)
{
    const double Metre = 0.09290304;
    /// <summary>Through what lets this part of the light in one sees, percent.</summary>
    const int Clear = 30;
    static readonly BuiltInCategory[] Things =
    [
        BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_PlumbingEquipment, BuiltInCategory.OST_Furniture, BuiltInCategory.OST_FurnitureSystems, BuiltInCategory.OST_Casework,
        BuiltInCategory.OST_SpecialityEquipment, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_GenericModel,
        BuiltInCategory.OST_FoodServiceEquipment,
    ];
    static readonly Regex Flat = new(Localized.Flat + "|apartment|\\bflat\\b|\\bunit\\b", RegexOptions.IgnoreCase);
    static readonly Regex NotFlat = new(Localized.NotFlat + "|type|area|count|rooms|level|floor", RegexOptions.IgnoreCase);
    static readonly Regex Purpose = new(Localized.Purpose + "|purpose|function|room type|usage", RegexOptions.IgnoreCase);

    readonly Document doc = site.Doc;
    /// <summary>What gives light to a room; from which place at it, and where the room is from there.</summary>
    readonly Dictionary<ElementId, List<(JsonObject Told, XYZ At, XYZ Into)>> lights = [];
    readonly Dictionary<ElementId, List<string>> things = [];
    readonly Dictionary<ElementId, double> panes = [];

    public JsonArray Told()
    {
        Windows();
        Curtains();
        GlassDoors();
        Stand();
        var joined = Ways.Between(doc, site.Phase, site.Chambers.Select(c => c.Room).ToList(), []).Where(w => w.By is not FamilyInstance).ToList();
        var names = site.Chambers.Select(c => c.Room).FirstOrDefault()?.Parameters.Cast<Parameter>().Select(p => p.Definition.Name).Distinct().ToList() ?? [];
        var flats = Flats(names.Where(n => Flat.IsMatch(n) && !NotFlat.IsMatch(n)).ToList());
        var purposes = names.Where(n => Purpose.IsMatch(n)).ToList();
        return new(site.Chambers.Select(c => (JsonNode)Told(c, joined, flats.GetValueOrDefault(c.Room.Id, ""), purposes)).ToArray());
    }

    /// <summary>Before which windows a railing stands. Railings are read after the rooms, the reply has these windows already.</summary>
    public void Guarded(Falls falls)
    {
        foreach (var c in site.Chambers)
            foreach (var (told, at, _) in lights.GetValueOrDefault(c.Room.Id, []))
                if (falls.Guards(at, c.Floor, 600.0.Ft())) told["railed"] = true;
    }

    static string Text(Element e, string name) => e.GetParameters(name).Select(p => p.AsString() ?? p.AsValueString()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
    static JsonArray Ids(IEnumerable<ElementId> all) => new(all.Distinct().Select(id => (JsonNode)id.Value).ToArray());

    JsonObject Told(Chamber c, List<Ways.Way> joined, string flat, List<string> purposes)
    {
        var room = c.Room;
        var o = new JsonObject
        {
            ["id"] = room.Id.Value, ["name"] = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "", ["number"] = room.Number ?? "",
            ["level"] = room.Level.Name, ["area_m2"] = Math.Round(c.Ground.Area * Metre, 3),
        };
        void Put(string name, double? feet) { if (feet is { } x and < 1e5) o[name] = Math.Round(x.Mm(), 1); }
        Put("height_mm", c.Height);
        Put("width_mm", c.Width());
        if (c.Sloped) o["sloped"] = true;
        if (c.Deep) o["below_ground"] = true;
        if (flat.Length > 0) o["flat"] = flat;
        BuiltInParameter[] told = [BuiltInParameter.ROOM_OCCUPANCY, BuiltInParameter.ROOM_DEPARTMENT, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS];
        var said = told.Select(p => room.get_Parameter(p)?.AsString()?.Trim() ?? "").Concat(purposes.Select(p => Text(room, p))).Where(t => t.Length is > 0 and < 100).Distinct().ToList();
        if (said.Count > 0) o["said"] = new JsonArray(said.Select(t => (JsonNode)t).ToArray());

        var gates = site.Doors.Where(d => d.Ahead != d.Behind && (d.Ahead == c || d.Behind == c)).ToList();
        var open = joined.Where(w => w.One == room.Id || w.Other == room.Id).ToList();
        if (open.Count > 0) o["joined"] = Ids(open.Select(w => w.One == room.Id ? w.Other : w.One));
        var ends = gates.Select(g => g.Door.Middle).Concat(open.Select(w => w.At)).ToList();
        if (ends.Count > 1) Put("passage_mm", c.Passage(ends));
        var deep = gates.Select(g => g.Door.Across * (g.Ahead == c ? 1 : -1) is var way && c.Enter(g.Door.Middle, way) is { } p ? c.Across(p, way) : (double?)null).OfType<double>().ToList();
        if (deep.Count > 0) Put("door_depth_mm", deep.Min());

        if (lights.TryGetValue(room.Id, out var windows))
        {
            o["windows"] = new JsonArray(windows.Select(w => (JsonNode)w.Told).ToArray());
            var shares = windows.Where(w => w.Told["to"] is null && !w.Into.IsZeroLength())
                .Select(w => c.Enter(w.At, w.Into) is { } p ? c.Depth(p, w.Into) : (double?)null).OfType<double>().Where(double.IsFinite).ToList();
            if (shares.Count > 0) o["depth_share"] = Math.Round(shares.Min(), 3);
        }
        if (things.TryGetValue(room.Id, out var stand)) o["things"] = new JsonArray(stand.Take(60).Select(t => (JsonNode)t).ToArray());
        // The room under it is a storey lower, whatever the slab between them.
        var under = c.Spots.Select(p => site.At(p, c.Floor - 1000.0.Ft())).OfType<Chamber>().GroupBy(u => u.Room.Id).Where(g => g.Count() * 10 > c.Spots.Count).Select(g => g.Key).ToList();
        if (under.Count > 0) o["over"] = Ids(under);
        return o;
    }

    // ---- light ----

    void Light(Chamber? to, Element e, double area, double? sill, Chamber? behind, XYZ at, XYZ into, bool sloped = false, bool door = false)
    {
        if (to is null || area * Metre < 0.05) return;
        var o = new JsonObject { ["id"] = e.Id.Value, ["area_m2"] = Math.Round(area * Metre, 3) };
        if (sill is { } low) o["sill_mm"] = Math.Round((low - to.Floor).Mm(), 1);
        if (behind is not null) o["to"] = behind.Room.Id.Value;
        if (sloped) o["sloped"] = true;
        if (door) o["door"] = true;
        if (!lights.TryGetValue(to.Room.Id, out var all)) lights[to.Room.Id] = all = [];
        all.Add((o, at, into));
    }

    void Windows()
    {
        var walls = new Dictionary<ElementId, Holes?>();
        foreach (var w in site.All(BuiltInCategory.OST_Windows).OfType<FamilyInstance>().Where(w => w.SuperComponent is null))
            site.Try(w, "", () =>
            {
                if (w.Host is Wall { WallType.Kind: WallKind.Basic or WallKind.Stacked } wall)
                {
                    if (!walls.TryGetValue(wall.Id, out var holes)) walls[wall.Id] = holes = Holes.In(wall);
                    if (holes?.Of(w) is { } hole)
                    {
                        XYZ On(double left) => Plan.Down(holes.Shape.Aside(left, holes.Shape.ThicknessMm / 2));
                        var (from, to) = (On(hole.Left), On(hole.Right));
                        Sides(w, (from + to) / 2, XYZ.BasisZ.CrossProduct((to - from).Normalize()), holes.Shape.ThicknessMm.Ft() / 2, hole.Bottom.Ft(), hole.Width.Ft() * hole.Height.Ft());
                        return;
                    }
                }
                if (site.Of(w) is not { } body) { site.Lost(w, "", "the window has no solid"); return; }
                double Named(BuiltInParameter by, BuiltInParameter or, double otherwise) =>
                    new Element[] { w, w.Symbol }.SelectMany(e => new[] { by, or }.Select(p => e.get_Parameter(p)?.AsDouble() ?? 0)).FirstOrDefault(v => v > 0.1, otherwise);
                double Area(double wide, double high) =>
                    Named(BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, wide) * Named(BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, high);
                var middle = Plan.Down((body.Min + body.Max) / 2);
                if (Doorways.Flat(w.FacingOrientation) is { } across && w.Host is not RoofBase)
                {
                    var (left, right) = body.Along(XYZ.BasisZ.CrossProduct(across));
                    Sides(w, middle, across, 150.0.Ft(), body.Min.Z, Area(right - left, body.Max.Z - body.Min.Z));
                    return;
                }
                // In a slope it looks into the room that is under it.
                var under = Enumerable.Range(1, 6).Select(i => site.At(middle, body.Min.Z - i * 5 * Site.Little)).FirstOrDefault(c => c is not null);
                var size = (body.Max - body.Min).GetLength() / Math.Sqrt(2);
                Light(under, w, Area(size, size), body.Min.Z, null, middle, XYZ.Zero, sloped: true);
            });
    }

    /// <summary>The same window belongs to both rooms when there is one on each side.</summary>
    void Sides(Element e, XYZ middle, XYZ across, double half, double bottom, double area)
    {
        Chamber? Side(int sign) => Enumerable.Range(1, 4).Select(i => site.At(middle + across * (sign * (half + i * Site.Little)), bottom + 3 * Site.Little)).FirstOrDefault(c => c is not null);
        var (one, other) = (Side(1), Side(-1));
        if (one == other) return;
        Light(one, e, area, bottom, other, middle, across);
        Light(other, e, area, bottom, one, middle, -across);
    }

    bool IsClear(Element e) => e.GetMaterialIds(false).Select(doc.GetElement).OfType<Material>().Any(m => m.Transparency >= Clear);

    /// <summary>Glass from floor to ceiling. A curtain wall may go along several rooms and storeys, so it is walked along.</summary>
    void Curtains()
    {
        foreach (var w in site.Walls.Where(w => w.Glazed))
            site.Try(w.Wall, "", () =>
            {
                var (all, glass, low) = (0.0, 0.0, double.MaxValue);
                foreach (var e in (w.Wall.CurtainGrid?.GetPanelIds() ?? []).Select(doc.GetElement))
                {
                    if (e?.get_BoundingBox(null) is not { } box) continue;
                    var area = e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() is { } told and > 0 ? told : (box.Max.Z - box.Min.Z) * Plan.Down(box.Max - box.Min).GetLength();
                    all += area;
                    if (IsClear(e)) (glass, low) = (glass + area, Math.Min(low, box.Min.Z));
                }
                if (glass == 0) return;
                var beside = site.Chambers.Where(c => c.Floor < w.High - 1000.0.Ft() && c.Top > w.Low + 500.0.Ft()).ToList();
                var along = new Dictionary<(Chamber In, Chamber? Other), (double Length, XYZ At, XYZ Into)>();
                for (int i = 0; i + 1 < w.Line.Count; i++)
                {
                    var (from, length) = (w.Line[i], w.Line[i].DistanceTo(w.Line[i + 1]));
                    if (length < 1e-3) continue;
                    var (way, count) = ((w.Line[i + 1] - from) / length, Math.Max(1, (int)(length / (3 * Site.Little))));
                    var across = XYZ.BasisZ.CrossProduct(way);
                    for (int k = 0; k < count; k++)
                    {
                        var p = from + way * ((k + 0.5) * length / count);
                        // Set into a thick wall, it stands deep in it.
                        List<Chamber> Side(int sign) => Enumerable.Range(1, 4).Select(j => p + across * (sign * j * 1.5 * Site.Little))
                            .Select(q => beside.Where(c => c.Holds(q)).ToList()).FirstOrDefault(found => found.Count > 0) ?? [];
                        var sides = new[] { (Here: Side(1), There: Side(-1), Into: across), (Here: Side(-1), There: Side(1), Into: -across) };
                        foreach (var (here, there, into) in sides)
                            foreach (var c in here)
                            {
                                var other = there.FirstOrDefault(o => Math.Abs(o.Floor - c.Floor) < 1000.0.Ft());
                                if (other == c) continue;
                                var before = along.GetValueOrDefault((c, other), (0, p, into));
                                along[(c, other)] = before with { Length = before.Length + length / count };
                            }
                    }
                }
                foreach (var ((c, other), (length, at, into)) in along)
                    Light(c, w.Wall, length * (Math.Min(w.High, c.Floor + (c.Height ?? c.Top - c.Floor)) - Math.Max(w.Low, c.Floor)) * glass / all, Math.Max(low, c.Floor), other, at, into);
            });
    }

    /// <summary>The glass of doors to balconies gives light too.</summary>
    void GlassDoors()
    {
        foreach (var (door, ahead, behind) in site.Doors)
        {
            // Of a door in a curtain wall the glass is counted with the wall.
            if (ahead == behind || door.Door.Host is Wall { WallType.Kind: WallKind.Curtain }) continue;
            if (!panes.TryGetValue(door.Door.Symbol.Id, out var glass))
                panes[door.Door.Symbol.Id] = glass = !IsClear(door.Door) ? 0 : Plan.Bodies(door.Door).SelectMany(b => b.Faces.OfType<PlanarFace>())
                    .Where(f => Math.Abs(f.FaceNormal.DotProduct(door.Across)) > 0.95 && doc.GetElement(f.MaterialElementId) is Material { Transparency: >= Clear })
                    // A pane has two sides, and a double one four: one plane of them is the glass.
                    .GroupBy(f => Math.Round(f.Origin.DotProduct(door.Across).Mm())).Select(g => g.Sum(f => f.Area)).DefaultIfEmpty(0).Max();
            Light(ahead, door.Door, glass, null, behind, door.Middle, door.Across, door: true);
            Light(behind, door.Door, glass, null, ahead, door.Middle, -door.Across, door: true);
        }
    }

    // ---- what else tells one room from another ----

    void Stand()
    {
        foreach (var e in Things.SelectMany(site.All).OfType<FamilyInstance>())
        {
            var room = e.get_Room(site.Phase)?.Id ?? (e.Location is LocationPoint { Point: var p } ? site.At(p, p.Z + Site.Little)?.Room.Id : null);
            if (room is null) continue;
            if (!things.TryGetValue(room, out var all)) things[room] = all = [];
            all.Add(e.Symbol.FamilyName + ": " + e.Name);
        }
    }

    /// <summary>
    /// The number of the flat that a parameter gives to a room. Flats are often counted from one on every storey: the same number on two of
    /// them is one flat only when a stair inside joins them.
    /// </summary>
    Dictionary<ElementId, string> Flats(List<string> names)
    {
        var by = names.OrderByDescending(n => Regex.IsMatch(n, Localized.Number + "|number|no\\b", RegexOptions.IgnoreCase)).FirstOrDefault(n => site.Chambers.Any(c => Text(c.Room, n).Length > 0));
        if (by is null) return [];
        var (told, stairs) = (new Dictionary<ElementId, string>(), Ways.Up(doc, site.Phase, site.Chambers.Select(c => c.Room).ToList()));
        foreach (var flat in site.Chambers.Where(c => Text(c.Room, by).Length > 0).GroupBy(c => Text(c.Room, by)))
        {
            var one = flat.Select(c => c.Room.LevelId).Distinct().Count() == 1 || stairs.Any(s => flat.Any(c => c.Room.Id == s.From) && flat.Any(c => c.Room.Id == s.To));
            foreach (var c in flat) told[c.Room.Id] = one ? flat.Key : $"{flat.Key}, {c.Room.Level.Name}";
        }
        return told;
    }
}
