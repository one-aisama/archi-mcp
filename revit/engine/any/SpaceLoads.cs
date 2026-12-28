using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>
/// What a calculation of heating and cooling loads needs to know about each space. Revit opens its own load report only
/// for a person, so the data are collected here: the calculation itself and the climate come from the agent.
/// </summary>
sealed class SpaceLoadsCheck : CheckCommand
{
    public override string Name => "check.space_loads";
    public override string Title => "Data for heat loss and heat gain calculation by spaces: envelope with areas and orientations, windows, neighbors, volume, people, lighting, equipment";
    public override string Synonyms => "room heat loss, heat gain, heating load, thermal calculation input data, heat loss, cooling load";
    public override Field[] Fields =>
    [
        new("spaces", Kind.Texts, "Spaces: ids, numbers in the project or uid; not named: all on the level or in the model") { Optional = true },
        Field.Ref<Level>("level", "Only this level") with { Optional = true },
        new("limit", Kind.Number, "How many spaces to process at once: the rest are given as a count") { Optional = true, Otherwise = 50, Whole = true, Min = 1, Max = 500 },
        new("skip", Kind.Number, "How many spaces to skip from the start: to get the next part") { Optional = true, Otherwise = 0, Whole = true, Min = 0, Max = 1e6 },
    ];

    protected override JsonObject Tell(Work work, Args a)
    {
        var doc = work.Doc;
        var level = a.Has("level") ? work.Get<Level>(a, "level") : null;
        var all = SpaceKind.Placed(doc).Where(s => s.Area > 0 && (level is null || s.LevelId == level.Id) && Stage.Of(s)?.Id == work.Stage.Phase.Id)
            .OrderBy(s => s.Level.ProjectElevation).ThenBy(s => Pattern.Ordered(s.Number), StringComparer.Ordinal).ToList();
        if (a.Has("spaces"))
        {
            var asked = a.Texts("spaces");
            all = asked.Select((x, i) => all.FirstOrDefault(s => s.UniqueId == x || Work.Same(s.Number, x) || work.ById(x)?.Id == s.Id)
                ?? throw new Refusal("not_found", $"Space '{x}' is not among the placed and enclosed spaces in phase '{work.Stage.Phase.Name}'", $"{a.Where("spaces")}[{i}]")).ToList();
        }
        var (skip, limit) = ((int)a.Number("skip"), (int)a.Number("limit"));
        using var reader = new Enclosure(work);
        var answer = new JsonObject
        {
            ["spaces_total"] = all.Count,
            ["list"] = new JsonArray(all.Skip(skip).Take(limit).Select(s => (JsonNode)reader.Of(s)).ToArray()),
            ["note"] = "Wall areas are by the inner faces of the space, windows and doors are not subtracted from them. azimuth_deg is where the envelope faces: 0 north, 90 east (true north). u_w_m2k comes from the type in the model, null: not set there",
        };
        if (all.Count > skip + limit) answer["more"] = all.Count - skip - limit;
        if (all.Count == 0) work.Say("There are no placed and enclosed spaces: space.create or job.spaces");
        return answer;
    }
}

/// <summary>What bounds a space, read from the faces of its solid.</summary>
sealed class Enclosure : IDisposable
{
    readonly Work work;
    readonly Document doc;
    readonly SpatialElementGeometryCalculator calculator;
    readonly XYZ north, east;

    public Enclosure(Work work)
    {
        (this.work, doc) = (work, work.Doc);
        calculator = new SpatialElementGeometryCalculator(doc);
        // Where north is, from two points of the model: no sign of the angle to guess.
        var (at, up) = (doc.ActiveProjectLocation.GetProjectPosition(XYZ.Zero), doc.ActiveProjectLocation.GetProjectPosition(XYZ.BasisY));
        var (x, y) = (up.EastWest - at.EastWest, up.NorthSouth - at.NorthSouth);
        // The model Y direction is (x, y) in east and north; so true north and east in model coordinates are these.
        (north, east) = (new XYZ(x, y, 0), new XYZ(y, -x, 0));
    }

    public void Dispose() => calculator.Dispose();

    static double M2(double area) => Math.Round(UnitUtils.ConvertFromInternalUnits(area, UnitTypeId.SquareMeters), 3);
    double Azimuth(XYZ normal) => Math.Round((Math.Atan2(normal.DotProduct(east), normal.DotProduct(north)) * 180 / Math.PI + 360) % 360, 1);
    static double? U(ThermalProperties? t) => t is { HeatTransferCoefficient: > 0 } ? Math.Round(UnitUtils.ConvertFromInternalUnits(t.HeatTransferCoefficient, UnitTypeId.WattsPerSquareMeterKelvin), 3) : null;

    static ThermalProperties? Thermal(Element? type) => type switch { WallType w => w.ThermalProperties, FloorType f => f.ThermalProperties, RoofType r => r.ThermalProperties, CeilingType c => c.ThermalProperties, _ => null };

    public JsonObject Of(Space space)
    {
        var row = SpaceKind.Loads(work, space);
        var surfaces = new JsonArray();
        SpatialElementGeometryResults result;
        try { result = calculator.CalculateSpatialElementGeometry(space); }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            row["surfaces"] = "Revit does not build the volume of this space: check its height and boundaries";
            return row;
        }
        using var done = result;
        var solid = result.GetGeometry();
        // The same element bounds a space by several faces (a wall with a niche): one row for each element, direction and what is behind.
        var rows = new Dictionary<string, (JsonObject Row, double Area)>();
        foreach (Face face in solid.Faces)
        {
            var subfaces = result.GetBoundaryFaceInfo(face);
            if (subfaces.Count == 0) { Add(rows, face, face.Area, Sort(face), null, null, space); continue; }
            foreach (var sub in subfaces)
            {
                var of = sub.GetSubface();
                var link = doc.GetElement(sub.SpatialBoundaryElement.LinkInstanceId) as RevitLinkInstance;
                var element = link is null ? doc.GetElement(sub.SpatialBoundaryElement.HostElementId) : link.GetLinkDocument()?.GetElement(sub.SpatialBoundaryElement.LinkedElementId);
                Add(rows, of, of.Area, sub.SubfaceType switch { SubfaceType.Top => "top", SubfaceType.Bottom => "bottom", _ => "side" }, element, link, space);
            }
        }
        foreach (var (made, area) in rows.Values)
        {
            made["area_m2"] = M2(area);
            surfaces.Add((JsonNode)made);
        }
        row["surfaces"] = surfaces;
        return row;
    }

    static string Sort(Face face) => face.ComputeNormal(new UV(0.5, 0.5)).Z is > 0.7 ? "top" : face.ComputeNormal(new UV(0.5, 0.5)).Z is < -0.7 ? "bottom" : "side";

    static (XYZ At, XYZ Normal) Middle(Face face)
    {
        var box = face.GetBoundingBox();
        var uv = (box.Min + box.Max) / 2;
        return (face.Evaluate(uv), face.ComputeNormal(uv));
    }

    void Add(Dictionary<string, (JsonObject, double)> rows, Face face, double area, string side, Element? element, RevitLinkInstance? link, Space space)
    {
        var (at, normal) = Middle(face);
        var type = element is null ? null : element.Document.GetElement(element.GetTypeId());
        var row = new JsonObject { ["side"] = side };
        if (element is null) row["what"] = "bounded by nothing: the space height ends below the structures";
        else
        {
            row["element"] = link is null ? work.NameOf(element) : element.UniqueId;
            row["type"] = type?.Name;
            if (link is not null) row["link"] = link.Name;
        }
        row["u_w_m2k"] = U(Thermal(type));
        var thickness = element switch { Wall w => w.Width, HostObject h => (type as HostObjAttributes)?.GetCompoundStructure()?.GetWidth() ?? 0, _ => 0 };
        var (neighbour, words) = Behind(at, normal, thickness, space);
        bool? outside = neighbour is not null ? false : side == "top" && element is RoofBase ? true : element is Wall { WallType.Function: WallFunction.Exterior } ? true : null;
        row["outside"] = outside;
        if (neighbour is not null) row["behind"] = words;
        else if (outside is null && element is not null) row["behind"] = side == "bottom" ? "there is no space below it: soil, basement or outdoors" : "there is no space or room behind it, and it is not marked exterior";
        if (side == "side") row["azimuth_deg"] = Azimuth(normal);
        var openings = element is Wall wall ? Openings(wall, link, face) : [];
        if (openings.Count > 0) row["openings"] = new JsonArray(openings.ToArray());
        var key = $"{side}|{element?.UniqueId}|{row["behind"]}|{row["azimuth_deg"]}";
        if (rows.TryGetValue(key, out var had))
        {
            // Another part of the same wall: its windows come on top, one that reaches into both is told once.
            if (row["openings"] is JsonArray more)
            {
                if (had.Item1["openings"] is not JsonArray list) had.Item1["openings"] = list = [];
                foreach (var opening in more.Where(o => list.All(x => x!["element"]?.ToString() != o!["element"]?.ToString())).ToList()) list.Add(opening!.DeepClone());
            }
            rows[key] = (had.Item1, had.Item2 + area);
        }
        else rows[key] = (row, area);
    }

    /// <summary>The space or the room on the other side of what bounds this one.</summary>
    (string? Sort, string? Words) Behind(XYZ at, XYZ normal, double thickness, Space own)
    {
        foreach (var further in new[] { 0.3, 1.5 })
        {
            var p = at + normal * (thickness + further);
            if (doc.GetSpaceAtPoint(p, work.Stage.Phase) is { } space && space.Id != own.Id) return ("space", $"space {space.Number} '{space.get_Parameter(BuiltInParameter.ROOM_NAME).AsString()}'");
            if (doc.GetRoomAtPoint(p, work.Stage.Phase) is { } room) return ("room", $"room {room.Number} without a space");
            foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                if (link.GetLinkDocument() is { } other && other.GetRoomAtPoint(link.GetTotalTransform().Inverse.OfPoint(p)) is { } linked)
                    return ("room", $"room {linked.Number} of a link, without a space");
        }
        return (null, null);
    }

    /// <summary>Doors and windows of the wall that stand against this face.</summary>
    List<JsonNode> Openings(Wall wall, RevitLinkInstance? link, Face face)
    {
        var (at, normal) = Middle(face);
        var shift = link?.GetTotalTransform() ?? Transform.Identity;
        var found = new List<JsonNode>();
        if (wall.WallType.Kind == WallKind.Curtain) return [new JsonObject { ["kind"] = "curtain_wall", ["area_m2"] = M2(face.Area), ["u_w_m2k"] = null }];
        foreach (var insert in wall.FindInserts(true, false, false, false).Select(wall.Document.GetElement).OfType<FamilyInstance>())
        {
            if (insert.Category?.BuiltInCategory is not (BuiltInCategory.OST_Windows or BuiltInCategory.OST_Doors) || insert.Location is not LocationPoint point) continue;
            double? Size(params BuiltInParameter[] which) => which.Select(b => insert.Symbol.get_Parameter(b) ?? insert.get_Parameter(b)).FirstOrDefault(p => p is { HasValue: true } && p.AsDouble() > 0)?.AsDouble();
            var width = Size(BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.DOOR_WIDTH);
            var height = Size(BuiltInParameter.FAMILY_ROUGH_HEIGHT_PARAM, BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.DOOR_HEIGHT);
            // Its middle, pushed onto the plane of the face, has to fall within the face.
            var middle = shift.OfPoint(point.Point + XYZ.BasisZ * ((height ?? 3) / 2));
            var on = middle - normal * (middle - at).DotProduct(normal);
            if (face.Project(on) is not { } hit || hit.Distance > 0.01) continue;
            var thermal = insert.Symbol.HasThermalProperties() ? insert.Symbol.GetThermalProperties() : null;
            found.Add(new JsonObject
            {
                ["kind"] = insert.Category.BuiltInCategory == BuiltInCategory.OST_Windows ? "window" : "door", ["element"] = link is null ? work.NameOf(insert) : insert.UniqueId, ["type"] = insert.Symbol.Name,
                ["area_m2"] = width is { } w && height is { } h ? M2(w * h) : null,
                ["u_w_m2k"] = thermal is { HeatTransferCoefficient: > 0 } ? Math.Round(UnitUtils.ConvertFromInternalUnits(thermal.HeatTransferCoefficient, UnitTypeId.WattsPerSquareMeterKelvin), 3) : null,
            });
        }
        return found;
    }
}
