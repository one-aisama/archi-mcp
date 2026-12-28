using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// Any loaded family that no other kind takes: furniture, devices, fixtures, lamps, trees. How it can stand is told by
/// the family itself. Its turn is read from the hand and facing directions: they hold mirrors and flips that the
/// transform of an instance may not show.
/// </summary>
sealed class ComponentKind : ElementKind
{
    /// <summary>How a family is placed.</summary>
    enum Mode { Level, Levels, Hosted, Plane, Line, Points }

    /// <summary>Families that have kinds of their own, or that Revit places by other means.</summary>
    static readonly HashSet<BuiltInCategory> Others =
    [
        BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation,
        BuiltInCategory.OST_CurtainWallPanels, BuiltInCategory.OST_CurtainWallMullions, BuiltInCategory.OST_StairsRailingBaluster, BuiltInCategory.OST_DetailComponents,
        BuiltInCategory.OST_GenericAnnotation, BuiltInCategory.OST_TitleBlocks, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_ConduitFitting,
        BuiltInCategory.OST_CableTrayFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_PipeAccessory,
    ];

    public override string Name => "component";
    public override string Group => "families";
    public override string Title => "instance of a loaded family: furniture, devices, panels, light fixtures, trees and everything else";
    public override string Synonyms => "furnish a room, furnish the living room, recessed light, downlight, light fixtures in rows, skylight, ceiling diffuser, "
        + "family, furniture, chair, table, bed, "
        + "toilet, sink, light fixture, "
        + "equipment, place component, appliance, tree, "
        + "video camera, boiler, pump, water heater, air conditioner, fan, air handling unit, grille, diffuser, fire cabinet, fire extinguisher, parking space, light pole, shrubs, people, elevator, sofa, desk, "
        + "bed, toilet, sink, lamp, outlet, tree, bollards, posts, sprinkler, heating units, classroom furniture, school desks, gurney, "
        + "bollard, sprinkler, plumbing fixtures";

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Family type (pipe and duct accessories are placed by network.insert, fittings by network.connect)", t => Takes((FamilySymbol)t)),
        Field.Ref<Level>("level", "Level: the height is measured from it. On a wall or slab, if not named: the level of the host") with { Optional = true },
        new("link", Kind.Text, "Linked file (link name) that holds the host named in on") { Optional = true, Alike = (w, asked, got) => Links.Instance(w, asked)?.UniqueId == got.ToString() },
        new("on", Kind.Text, "Host: wall, floor, ceiling, roof, grid line, reference plane or another family. None: on the level")
        {
            Optional = true, Moves = true, Alike = (w, asked, got) => OwnOrLinked(w, asked)?.UniqueId == got.ToString(),
        },
        new("side", Kind.Choice, "Side of the host: outside/inside for a wall, top/bottom for slabs, ceilings, roofs. None: the one nearest to the point. On a level, bottom means face down")
        {
            Options = ["outside", "inside", "top", "bottom"], Optional = true, Moves = true, Of = "on",
        },
        Field.Numbers("point_mm", 2, "Insertion point in plan [x, y], mm; for a line-based family, the start") with { Optional = true, Moves = true, Of = "along_mm" },
        Field.Mm("along_mm", "Instead of point_mm on a straight wall: from the start of its axis to the insertion point") with { Optional = true, Moves = true, Computed = true },
        Field.Mm("height_mm", "Height of the insertion point above the level. On a slab, ceiling or roof the surface itself sets it") with { Optional = true, Moves = true },
        new("angle_deg", Kind.Number, "Counterclockwise rotation: in plan from the X axis; on a wall in its plane, 0 is upright. Not set for a family inserted into a wall") { Optional = true, Moves = true, Min = -360, Max = 360 },
        new("mirrored", Kind.Bool, "Mirrored") { Optional = true },
        Field.Numbers("end_mm", 2, "End of a line-based family [x, y], mm") with { Optional = true, Moves = true },
        new("points_mm", Kind.List, "Points of an adaptive family, in order") { Optional = true, Item = [Field.Numbers("at", 3, "[x, y, z] from project zero, mm")] },
        Field.Ref<Level>("top_level", "Top level of a level-to-level family") with { Optional = true },
        Field.Mm("top_mm", "Offset of the top from the top level") with { Optional = true },
    ];

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_ELEVATION_PARAM, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM,
        BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM,
        BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM,
    ];

    /// <summary>The points that one is set by are elements of their own.</summary>
    public override bool Owns(Element element, Element part) => part.Category?.BuiltInCategory == BuiltInCategory.OST_AdaptivePoints || base.Owns(element, part);
    public override bool Is(Element e) => e is FamilyInstance { SuperComponent: null, Symbol: { } type } i && Takes(type) && !(i.Host is Wall && IsInsert(type)) && !IsTilted(i);

    /// <summary>A family on a level that was laid on its side or upside down, as grilles on ducts are: the fields cannot say that.</summary>
    static bool IsTilted(FamilyInstance i) => ModeOf(i.Symbol) is Mode.Level or Mode.Levels && i.GetTransform().BasisZ.Z < 0.999;

    static bool IsInsert(FamilySymbol type) => type.Category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;

    /// <summary>A door or a window that goes into a wall is for door.create and window.create.</summary>
    static bool Takes(FamilySymbol type) => type.Category is { } c && !Others.Contains(c.BuiltInCategory) && !type.Family.IsInPlace && ModeOf(type) is not null && !(IsInsert(type) && Hosting(type) == 1);

    static Mode? ModeOf(FamilySymbol type) => type.Family.FamilyPlacementType switch
    {
        FamilyPlacementType.OneLevelBased => Mode.Level,
        FamilyPlacementType.TwoLevelsBased => Mode.Levels,
        FamilyPlacementType.OneLevelBasedHosted => Mode.Hosted,
        FamilyPlacementType.WorkPlaneBased => Mode.Plane,
        FamilyPlacementType.CurveBased => Mode.Line,
        FamilyPlacementType.Adaptive => Mode.Points,
        _ => null,
    };

    /// <summary>What the family goes into: 1 wall, 2 floor, 3 ceiling, 4 roof, 5 any face, 0 nothing.</summary>
    static int Hosting(FamilySymbol type) => type.Family.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR)?.AsInteger() ?? 0;

    static readonly string[] HostNames = ["", "a wall", "a floor", "a ceiling", "a roof"];

    public override JsonObject Read(Work work, Element e)
    {
        var i = (FamilyInstance)e;
        var mode = ModeOf(i.Symbol)!.Value;
        var read = new JsonObject { ["type"] = i.Symbol.UniqueId };
        if (mode == Mode.Points)
        {
            read["points_mm"] = new JsonArray(Placement(i).Select(p => (JsonNode)new JsonObject { ["at"] = Facts.Mm(p.Position) }).ToArray());
            return read;
        }
        var level = LevelOf(i, mode);
        var (link, host) = HostOf(i);
        var at = At(i);
        read["level"] = level?.UniqueId;
        if (link is not null) read["link"] = link.UniqueId;
        if (host is not null and not Level) read["on"] = host.UniqueId;
        var normal = Normal(i, mode);
        if (mode == Mode.Hosted && host is Wall wall) read["side"] = i.FacingOrientation.DotProduct(wall.Orientation) > 0 ? "outside" : "inside";
        // A family of a work plane turned face down keeps its axes: only Revit's own mark tells.
        else if (mode == Mode.Plane && Hosting(i.Symbol) != 5 && (i.CanFlipWorkPlane && i.IsWorkPlaneFlipped || i.GetTransform().BasisZ.Z < -0.5)) read["side"] = "bottom";
        else if (mode is Mode.Plane or Mode.Line && Side(link, host, normal) is { } side) read["side"] = side;
        read["point_mm"] = Plan.Point(at);
        if (host is Wall straight && Along(link, straight, at) is { } along) read["along_mm"] = along;
        read["height_mm"] = HeightOf(i, mode, at, level);
        if (mode != Mode.Line && !(mode == Mode.Hosted && host is Wall)) read["angle_deg"] = Angle(i.HandOrientation, normal);
        read["mirrored"] = i.Mirrored;
        if (i.Location is LocationCurve { Curve: { IsBound: true } line }) read["end_mm"] = Plan.Point(line.GetEndPoint(1));
        if (mode == Mode.Levels)
        {
            read["top_level"] = (i.Document.GetElement(i.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM).AsElementId()) as Level)?.UniqueId;
            read["top_mm"] = i.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM).AsDouble().Mm();
        }
        return read;
    }

    /// <summary>A family on a line keeps its line on the level and lifts only itself; one between levels may not move its point at all.</summary>
    static double HeightOf(FamilyInstance i, Mode mode, XYZ at, Level? level) => mode == Mode.Levels
        ? i.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM).AsDouble().Mm()
        : Wire.Tidy((mode == Mode.Line ? i.GetTransform().Origin.Z : at.Z).Mm() - (level?.ProjectElevation.Mm() ?? 0));

    static XYZ At(FamilyInstance i) => i.Location switch
    {
        LocationPoint p => p.Point,
        LocationCurve c => c.Curve.GetEndPoint(0),
        _ => i.GetTransform().Origin,
    };

    public static List<ReferencePoint> Placement(FamilyInstance i) => AdaptiveComponentInstanceUtils.GetInstancePlacementPointElementRefIds(i).Select(id => (ReferencePoint)i.Document.GetElement(id)).ToList();

    static Level? LevelOf(FamilyInstance i, Mode mode)
    {
        var doc = i.Document;
        var own = mode is Mode.Plane or Mode.Line
            ? doc.GetElement(i.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Level ?? i.Host as Level ?? doc.GetElement(i.LevelId) as Level
            : doc.GetElement(i.LevelId) as Level ?? Facts.LevelOf(i);
        // Without one of its own, as on a face of a link, the height is counted from the level under it.
        return own ?? Under(doc, At(i).Z);
    }

    static Level? Under(Document doc, double z)
    {
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        return levels.LastOrDefault(l => l.ProjectElevation <= z + 1e-6) ?? levels.FirstOrDefault();
    }

    /// <summary>The element it stands on, in this file or in a linked one.</summary>
    static (RevitLinkInstance? Link, Element? Host) HostOf(FamilyInstance i)
    {
        if (i.Host is RevitLinkInstance link)
            return (link, i.HostFace is { } face && face.LinkedElementId != ElementId.InvalidElementId ? link.GetLinkDocument()?.GetElement(face.LinkedElementId) : null);
        return (null, i.Host);
    }

    /// <summary>The direction out of what the family stands on; up for those that stand on a level.</summary>
    static XYZ Normal(FamilyInstance i, Mode mode) => mode == Mode.Plane && Hosting(i.Symbol) == 5 || mode == Mode.Line ? i.GetTransform().BasisZ.Normalize() : XYZ.BasisZ;

    static string? Side(RevitLinkInstance? link, Element? host, XYZ normal)
    {
        if (host is Wall wall)
        {
            var d = normal.DotProduct(link is null ? wall.Orientation : link.GetTotalTransform().OfVector(wall.Orientation));
            if (Math.Abs(d) > 0.5) return d > 0 ? "outside" : "inside";
        }
        return normal.Z > 0.5 ? "top" : normal.Z < -0.5 ? "bottom" : null;
    }

    static double? Along(RevitLinkInstance? link, Wall wall, XYZ at)
    {
        try { return Wire.Tidy(new WallShape(wall).Along(link is null ? at : link.GetTotalTransform().Inverse.OfPoint(at)).Left); }
        catch (Refusal) { return null; }
    }

    /// <summary>The two directions in the plane from which angles are counted.</summary>
    static (XYZ Right, XYZ Up) Frame(XYZ normal)
    {
        if (Math.Abs(normal.Z) < 1e-6)
        {
            var right = XYZ.BasisZ.CrossProduct(normal).Normalize();
            return (right, normal.CrossProduct(right));
        }
        return (XYZ.BasisX, XYZ.BasisY);
    }

    static double Angle(XYZ hand, XYZ normal)
    {
        var (right, up) = Frame(normal);
        return Wire.Tidy(Facts.Turn(Math.Atan2(hand.DotProduct(up), hand.DotProduct(right)) * 180 / Math.PI));
    }

    /// <summary>The direction in the plane at an angle.</summary>
    static XYZ Direction(double degrees, XYZ normal)
    {
        var (right, up) = Frame(normal);
        var r = degrees * Math.PI / 180;
        var flat = right * Math.Cos(r) + up * Math.Sin(r);
        // On a slope the direction keeps its angle on the plan and lies in the slope.
        if (Math.Abs(normal.Z) > 1e-6) flat = new XYZ(flat.X, flat.Y, -(normal.X * flat.X + normal.Y * flat.Y) / normal.Z);
        return flat.Normalize();
    }

    public override Element Create(Work work, Args a)
    {
        var type = work.Get<FamilySymbol>(a, "type");
        var mode = ModeOf(type)!.Value;
        Check(type, mode, a);
        if (!type.IsActive) { type.Activate(); work.Doc.Regenerate(); }
        var made = mode switch
        {
            Mode.Level or Mode.Levels => OnLevel(work, type, mode, a),
            Mode.Hosted => Into(work, type, a),
            Mode.Plane => OnPlane(work, type, a),
            Mode.Line => OnLine(work, type, a),
            _ => ByPoints(work, type, a),
        };
        if (mode != Mode.Points) Arrange(work, made, mode, a);
        return made;
    }

    /// <summary>Values that mean nothing for this family are refused before anything is built.</summary>
    static void Check(FamilySymbol type, Mode mode, Args a)
    {
        var name = $"'{type.FamilyName}'";
        void Not(string field, string why) { if (a.Named(field) && a.Has(field)) throw new Refusal("bad_args", $"Family {name} {why}: remove this field", a.Where(field)); }
        void Need(string field) { if (!a.Has(field)) throw new Refusal("bad_args", $"Family {name} needs: {a.Spec(field).Title}", a.Where(field)); }
        if (mode != Mode.Line) Not("end_mm", "is not drawn along a line");
        if (mode != Mode.Points) Not("points_mm", "is not adaptive");
        if (mode != Mode.Levels) { Not("top_level", "does not run from level to level"); Not("top_mm", "does not run from level to level"); }
        switch (mode)
        {
            case Mode.Points:
                Need("points_mm");
                foreach (var field in new[] { "level", "on", "link", "side", "point_mm", "along_mm", "height_mm", "angle_deg", "mirrored" }) Not(field, "is placed by points only");
                return;
            case Mode.Level or Mode.Levels:
                foreach (var field in new[] { "on", "link", "side", "along_mm" }) Not(field, "is placed on a level, not on a host");
                Need("level");
                break;
            case Mode.Hosted:
                if (!a.Has("on")) throw new Refusal("bad_args", $"Family {name} is hosted in {HostNames[Hosting(type)]}: name it in on", a.Where("on"));
                Not("link", "is inserted only into its own file: it cannot be placed into a linked one");
                if (Hosting(type) == 1) Not("angle_deg", "sits upright in the wall");
                else Not("side", "sits in its host on one side only");
                break;
            case Mode.Plane:
                if (a.Has("link") && !a.Has("on")) throw new Refusal("bad_args", "A linked file is named: name the host in it too", a.Where("on"));
                if (a.Has("on")) break;
                Need("level");
                if (a.TextOr("side") is "outside" or "inside") throw new Refusal("bad_args", "Without a host the side can only be top or bottom", a.Where("side"));
                // Revit keeps a family made for a face exactly on the plane of the level: it cannot be lifted off it.
                if (Hosting(type) == 5 && a.Has("height_mm") && Math.Abs(a.Number("height_mm")) > Sheet.LengthTolerance)
                    throw new Refusal("bad_args", $"Family {name} is placed on a face: without a host it lies flat on the level. In on, name a ceiling, wall, slab or reference plane at the required height", a.Where("height_mm"));
                break;
            case Mode.Line:
                Need("end_mm");
                Not("angle_deg", "follows the direction of the line");
                if (!a.Has("on")) { Need("level"); Not("link", "needs no linked file without a host"); }
                break;
        }
        if (!a.Has("point_mm") && !a.Has("along_mm")) Need("point_mm");
        if (a.Has("along_mm") && !a.Has("on")) throw new Refusal("bad_args", "along_mm is measured along a wall: name it in on", a.Where("along_mm"));
    }

    static Level? Named(Work work, Args a) => a.Has("level") ? work.Get<Level>(a, "level") : null;

    static double Height(Args a) => a.Has("height_mm") ? a.Number("height_mm").Ft() : 0;

    Element OnLevel(Work work, FamilySymbol type, Mode mode, Args a)
    {
        var level = Named(work, a)!;
        var (x, y) = a.Point("point_mm");
        var i = work.Stage.Put(work.Doc.Create.NewFamilyInstance(new XYZ(x.Ft(), y.Ft(), level.ProjectElevation + Height(a)), type, level, StructuralType.NonStructural));
        SetHeight(i, mode, Height(a), a);
        if (mode == Mode.Levels) Top(work, i, a);
        return i;
    }

    static void SetHeight(FamilyInstance i, Mode mode, double height, Args a)
    {
        var which = mode == Mode.Levels ? BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM : BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM;
        if (i.get_Parameter(which) is { IsReadOnly: false } p) p.Take(height);
        else if (a.Has("height_mm")) i.Set(BuiltInParameter.INSTANCE_ELEVATION_PARAM, height, a.Where("height_mm"));
    }

    static void Top(Work work, FamilyInstance i, Args a)
    {
        if (a.Has("top_level")) i.Set(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, work.Get<Level>(a, "top_level").Id, a.Where("top_level"));
        if (a.Has("top_mm")) i.Set(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, a.Number("top_mm").Ft(), a.Where("top_mm"));
    }

    /// <summary>Into a wall, a floor, a ceiling or a roof of this file.</summary>
    FamilyInstance Into(Work work, FamilySymbol type, Args a)
    {
        var host = Target(work, a).Host;
        var hosting = Hosting(type);
        var fits = hosting switch { 1 => host is Wall, 2 => host is Floor, 3 => host is Ceiling, 4 => host is RoofBase, _ => true };
        if (!fits) throw new Refusal("bad_args", $"Family '{type.FamilyName}' is hosted in {HostNames[hosting]}, but this is '{work.Words(host)}'", a.Where("on"));
        var level = Named(work, a) ?? work.Doc.GetElement(host.LevelId) as Level ?? throw new Refusal("bad_args", "The level of the host is not visible, name level", a.Where("level"));
        FamilyInstance made;
        if (host is Wall wall)
        {
            var at = InWall(work, wall, level, a);
            made = work.Doc.Create.NewFamilyInstance(at, type, wall, level, StructuralType.NonStructural);
        }
        else
        {
            var surface = Surface(work, host, null, hosting == 3 ? "bottom" : "top", Asked(a, level), a, level);
            made = work.Doc.Create.NewFamilyInstance(surface.At, type, host, level, StructuralType.NonStructural);
        }
        return work.Stage.Put(made, host);
    }

    /// <summary>The asked point; the height of a surface is not asked, so the level stands for it.</summary>
    static XYZ Asked(Args a, Level? level)
    {
        var (x, y) = a.Point("point_mm");
        return new XYZ(x.Ft(), y.Ft(), (level?.ProjectElevation ?? 0) + Height(a));
    }

    /// <summary>The point inside a wall: on its axis, at the asked height.</summary>
    static XYZ InWall(Work work, Wall wall, Level level, Args a)
    {
        var axis = (wall.Location as LocationCurve)?.Curve ?? throw new Refusal("not_supported", "This wall has no axis", a.Where("on"));
        var z = level.ProjectElevation + Height(a);
        XYZ p;
        if (a.Has("along_mm") && !a.Has("point_mm"))
        {
            var shape = a.Seen("on", () => new WallShape(wall));
            if (a.Number("along_mm") < 0 || a.Number("along_mm") > shape.LengthMm) throw new Refusal("bad_args", $"along_mm is outside the wall: its length is {shape.LengthMm} mm", a.Where("along_mm"));
            p = shape.OnFace(a.Number("along_mm"), z.Mm());
        }
        else
        {
            var (x, y) = a.Point("point_mm");
            p = new XYZ(x.Ft(), y.Ft(), z);
        }
        var near = axis.Project(new XYZ(p.X, p.Y, axis.GetEndPoint(0).Z)).XYZPoint;
        var foot = new XYZ(near.X, near.Y, z);
        var off = foot.DistanceTo(new XYZ(p.X, p.Y, z)).Mm() - wall.Width.Mm() / 2;
        if (a.Has("point_mm") && off > Far) throw new Refusal("bad_args", $"The point is {Math.Round(off)} mm from the wall '{work.Words(wall)}'", a.Where("point_mm"));
        if (a.Has("point_mm") && foot.DistanceTo(new XYZ(p.X, p.Y, z)).Mm() > Sheet.LengthTolerance) Moved(work, a, foot, "onto the wall axis");
        return foot;
    }

    /// <summary>How far from its surface a point may be and still mean it, mm.</summary>
    const double Far = 500;

    static void Moved(Work work, Args a, XYZ to, string where)
    {
        a.Yield("point_mm", Plan.Point(to));
        work.Say($"The point is set {where}: [{to.X.Mm()}, {to.Y.Mm()}]");
    }

    Element OnPlane(Work work, FamilySymbol type, Args a)
    {
        var doc = work.Doc;
        var level = Named(work, a);
        var flat = Hosting(type) != 5;
        if (!a.Has("on"))
        {
            var (x, y) = a.Point("point_mm");
            var at = new XYZ(x.Ft(), y.Ft(), level!.ProjectElevation);
            FamilyInstance made;
            if (flat) made = doc.Create.NewFamilyInstance(at + XYZ.BasisZ * Height(a), type, level, StructuralType.NonStructural);
            else made = doc.Create.NewFamilyInstance(level.GetPlaneReference(), at, XYZ.BasisX, type);
            work.Stage.Put(made);
            doc.Regenerate();
            if (a.TextOr("side") == "bottom") Flip(made, a);
            if (flat) SetHeight(made, Mode.Level, Height(a), a);
            Schedule(made, level);
            return made;
        }
        var (link, host) = Target(work, a);
        level ??= link is null ? doc.GetElement(host.LevelId) as Level : null;
        if (a.Has("height_mm") && level is null) throw new Refusal("bad_args", "Name level: height_mm is measured from it", a.Where("level"));
        var surface = Surface(work, host, link, a.TextOr("side"), PointOn(work, host, link, level, a), a, level);
        if (flat && surface.Normal.Z < 0.999) throw new Refusal("not_supported", $"Family '{type.FamilyName}' stands on a horizontal plane, not on a face", a.Where("on"));
        var i = doc.Create.NewFamilyInstance(surface.Face, surface.At, Direction(a.Has("angle_deg") ? a.Number("angle_deg") : 0, surface.Normal), type);
        work.Stage.Put(i, link is null ? host : null);
        if (level is not null) Schedule(i, level);
        // A reference plane has no sides of its own: the family is turned over to the asked one.
        if (host is ReferencePlane && !flat && a.TextOr("side") is { } asked)
        {
            doc.Regenerate();
            if (Side(null, null, Normal(i, Mode.Plane)) is { } now && now != asked) Flip(i, a);
        }
        return i;
    }

    static void Schedule(FamilyInstance i, Level level)
    {
        if (i.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM) is { IsReadOnly: false } p) p.Take(level.Id);
    }

    static void Flip(FamilyInstance i, Args a)
    {
        if (!i.CanFlipWorkPlane) throw new Refusal("revit_refused", "This family cannot be flipped face down", a.Where("side"));
        i.IsWorkPlaneFlipped = !i.IsWorkPlaneFlipped;
    }

    /// <summary>The asked point in space; on a wall it may be named by its distance along the axis.</summary>
    static XYZ PointOn(Work work, Element host, RevitLinkInstance? link, Level? level, Args a)
    {
        if (a.Has("point_mm")) return Asked(a, level);
        var wall = host as Wall ?? throw new Refusal("bad_args", "along_mm works only on a wall, name point_mm here", a.Where("along_mm"));
        var shape = a.Seen("on", () => new WallShape(wall));
        if (a.Number("along_mm") < 0 || a.Number("along_mm") > shape.LengthMm) throw new Refusal("bad_args", $"along_mm is outside the wall: its length is {shape.LengthMm} mm", a.Where("along_mm"));
        var height = (level?.ProjectElevation ?? 0) + Height(a);
        var back = link?.GetTotalTransform().OfPoint(XYZ.Zero).Z ?? 0;
        var p = shape.OnFace(a.Number("along_mm"), (height - back).Mm());
        // The face that is asked for is chosen by the side, the street one by itself.
        if (a.TextOr("side") == "inside") p -= wall.Orientation * wall.Width;
        return link is null ? p : link.GetTotalTransform().OfPoint(p);
    }

    Element OnLine(Work work, FamilySymbol type, Args a)
    {
        var doc = work.Doc;
        var level = Named(work, a);
        var (from, to) = (Asked(a, level), End(a, level));
        if (from.DistanceTo(to).Mm() < 1) throw new Refusal("bad_args", "The start and end of the line coincide", a.Where("end_mm"));
        FamilyInstance made;
        if (!a.Has("on"))
        {
            var down = XYZ.BasisZ * Height(a);
            made = work.Stage.Put(doc.Create.NewFamilyInstance(Line.CreateBound(from - down, to - down), type, level!, StructuralType.NonStructural));
            doc.Regenerate();
            SetHeight(made, Mode.Level, Height(a), a);
        }
        else
        {
            var (link, host) = Target(work, a);
            var first = Surface(work, host, link, a.TextOr("side"), from, a, level);
            var second = to + first.Normal * (first.At - to).DotProduct(first.Normal);
            made = doc.Create.NewFamilyInstance(first.Face, Line.CreateBound(first.At, second), type);
            work.Stage.Put(made, link is null ? host : null);
            if (level is not null) Schedule(made, level);
        }
        return made;
    }

    static XYZ End(Args a, Level? level)
    {
        var (x, y) = a.Point("end_mm");
        return new XYZ(x.Ft(), y.Ft(), (level?.ProjectElevation ?? 0) + Height(a));
    }

    static Element ByPoints(Work work, FamilySymbol type, Args a)
    {
        var i = AdaptiveComponentInstanceUtils.CreateAdaptiveComponentInstance(work.Doc, type);
        work.Stage.Put(i);
        Points(i, a);
        return i;
    }

    static void Points(FamilyInstance i, Args a)
    {
        var (points, asked) = (Placement(i), a.List("points_mm"));
        if (points.Count != asked.Length) throw new Refusal("bad_args", $"Points of this family: {points.Count}, named: {asked.Length}", a.Where("points_mm"));
        for (int n = 0; n < points.Count; n++) points[n].Position = asked[n].Point3("at");
    }

    /// <summary>Flips, mirrors, turns and moves the instance until it stands as asked.</summary>
    void Arrange(Work work, Element element, Mode mode, Args a)
    {
        var i = (FamilyInstance)element;
        var doc = work.Doc;
        doc.Regenerate();
        var wall = mode == Mode.Hosted ? i.Host as Wall : null;
        if (wall is not null && a.Has("side"))
        {
            var now = i.FacingOrientation.DotProduct(wall.Orientation) > 0 ? "outside" : "inside";
            if (now != a.Text("side"))
            {
                if (!i.CanFlipFacing || !i.flipFacing()) throw new Refusal("revit_refused", "This family cannot be flipped to the other side of the wall", a.Where("side"));
                doc.Regenerate();
            }
        }
        var normal = Normal(i, mode);
        if (a.Has("mirrored") && i.Mirrored != a.Flag("mirrored"))
        {
            // In a wall the face it looks at is kept, elsewhere the direction of the hand: angles are counted by it.
            var keep = wall is not null ? i.HandOrientation : i.FacingOrientation;
            if (wall is null && i.CanFlipFacing) i.flipFacing();
            else if (i.CanFlipHand) i.flipHand();
            else ElementTransformUtils.MirrorElements(doc, [i.Id], Plane.CreateByNormalAndOrigin(keep, At(i)), false);
            doc.Regenerate();
            if (i.Mirrored != a.Flag("mirrored")) throw new Refusal("revit_refused", "This family cannot be mirrored", a.Where("mirrored"));
        }
        if (a.Has("angle_deg") && wall is null && mode != Mode.Line)
        {
            a.Yield("angle_deg", Wire.Tidy(Facts.Turn(a.Number("angle_deg"))));
            // Angles are counted as seen from above or from the front, a face that looks down turns the other way round.
            var axis = normal.Z < -1e-6 ? -normal : normal;
            // Twice: on a slope the angle on the plan is not quite the angle of the turn.
            for (var pass = 0; pass < 2; pass++)
            {
                var turn = a.Number("angle_deg") - Angle(i.HandOrientation, normal);
                turn -= 360 * Math.Round(turn / 360);
                if (Math.Abs(turn) <= 1e-6) break;
                var at = At(i);
                ElementTransformUtils.RotateElement(doc, i.Id, Line.CreateBound(at, at + axis), turn * Math.PI / 180);
                doc.Regenerate();
            }
        }
        if (mode is Mode.Level or Mode.Levels) Shift(work, i, a.Has("point_mm") ? Flat(a, "point_mm", At(i)) : At(i));
        else if (mode is Mode.Hosted or Mode.Plane && !a.ForNew && a.AnyNew("point_mm", "along_mm")) Slide(work, i, mode, a);
        // Some families put their point above what the offset says, and a mirror may move it: the point goes where it was asked to be.
        var free = mode == Mode.Level || mode == Mode.Plane && !a.Has("on") && Hosting(i.Symbol) != 5;
        if (free && a.Has("height_mm") && LevelOf(i, mode) is { } level) Raise(work, i, level.ProjectElevation + Height(a));
    }

    static XYZ Flat(Args a, string field, XYZ keep) { var (x, y) = a.Point(field); return new XYZ(x.Ft(), y.Ft(), keep.Z); }

    static void Shift(Work work, FamilyInstance i, XYZ to)
    {
        var by = to - At(i);
        if (by.GetLength().Mm() <= 1e-4) return;
        ElementTransformUtils.MoveElement(work.Doc, i.Id, by);
        work.Doc.Regenerate();
    }

    /// <summary>Moves an instance within its wall or surface.</summary>
    static void Slide(Work work, FamilyInstance i, Mode mode, Args a)
    {
        var from = At(i);
        var (link, host) = HostOf(i);
        XYZ to;
        if (a.New("along_mm") && host is Wall wall)
        {
            var shape = a.Seen("on", () => new WallShape(wall));
            var back = link is null ? from : link.GetTotalTransform().Inverse.OfPoint(from);
            var moved = back + (shape.OnFace(a.Number("along_mm"), 0) - shape.OnFace(shape.Along(back).Left, 0));
            to = link is null ? moved : link.GetTotalTransform().OfPoint(moved);
        }
        else to = Flat(a, "point_mm", from);
        var normal = mode == Mode.Plane ? Normal(i, mode) : XYZ.BasisZ;
        // What the surface decides is not asked: the point is brought into its plane.
        var by = to - from;
        if (mode == Mode.Plane) by -= normal * by.DotProduct(normal);
        if (by.GetLength().Mm() > 1e-4) ElementTransformUtils.MoveElement(work.Doc, i.Id, by);
        work.Doc.Regenerate();
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var i = (FamilyInstance)e;
        var mode = ModeOf(i.Symbol)!.Value;
        // The level of what lies on the plane of a level is that plane itself. What has lost the wall it stood on hangs in its own plane.
        var hangs = mode == Mode.Plane && (a.Has("on") || i.Host is null);
        if (a.AnyNew("on", "link") || a.New("level") && !hangs) return false;
        if (a.New("side") && mode == Mode.Plane && a.Has("on") || a.New("side") && mode == Mode.Line) return false;
        if (a.New("type"))
        {
            var type = work.Get<FamilySymbol>(a, "type");
            if (ModeOf(type) != mode || Hosting(type) != Hosting(i.Symbol))
                throw new Refusal("not_supported", $"'{type.FamilyName}' is placed differently than '{i.Symbol.FamilyName}': delete this instance and create a new one", a.Where("type"));
            if (!type.IsActive) { type.Activate(); work.Doc.Regenerate(); }
            i.Symbol = type;
            work.Doc.Regenerate();
        }
        if (mode == Mode.Points)
        {
            if (a.New("points_mm")) Points(i, a);
            return true;
        }
        if (a.New("level"))
        {
            var level = work.Get<Level>(a, "level");
            Schedule(i, level);
            // It stays on its wall: only the height is counted from another level now.
            if (!a.Named("height_mm"))
            {
                a.Yield("height_mm", HeightOf(i, mode, At(i), level));
                work.Say($"The position is kept: height {a.Number("height_mm")} mm from level '{level.Name}'. If you need another, name height_mm too");
            }
        }
        if (a.New("height_mm"))
        {
            var level = LevelOf(i, mode);
            if (hangs) Raise(work, i, a.Number("height_mm").Ft() + (level?.ProjectElevation ?? 0));
            else if (mode == Mode.Hosted && i.Host is not Wall) throw new Refusal("bad_args", "The surface itself sets the height here", a.Where("height_mm"));
            else if (mode == Mode.Hosted) Raise(work, i, a.Number("height_mm").Ft() + (level?.ProjectElevation ?? 0));
            else if (mode == Mode.Plane && Hosting(i.Symbol) == 5) throw new Refusal("bad_args", "Without a host a face-based family lies on the level: name on", a.Where("height_mm"));
            else if (mode == Mode.Level) Raise(work, i, a.Number("height_mm").Ft() + (level?.ProjectElevation ?? 0));
            else SetHeight(i, mode, a.Number("height_mm").Ft(), a);
        }
        if (mode == Mode.Levels) Top(work, i, a);
        if (mode == Mode.Plane && !a.Has("on") && a.New("side")) Flip(i, a);
        if (mode == Mode.Line && a.AnyNew("point_mm", "end_mm"))
        {
            var was = ((LocationCurve)i.Location).Curve;
            var from = a.New("point_mm") ? Flat(a, "point_mm", was.GetEndPoint(0)) : was.GetEndPoint(0);
            var to = a.New("end_mm") ? Flat(a, "end_mm", was.GetEndPoint(1)) : was.GetEndPoint(1);
            ((LocationCurve)i.Location).Curve = Line.CreateBound(from, to);
        }
        Arrange(work, i, mode, a);
        return true;
    }

    static void Raise(Work work, FamilyInstance i, double z)
    {
        var by = z - At(i).Z;
        if (Math.Abs(by.Mm()) > 1e-4) ElementTransformUtils.MoveElement(work.Doc, i.Id, XYZ.BasisZ * by);
        work.Doc.Regenerate();
    }

    public override void Reseat(Work work, Element e, Args a)
    {
        var mode = ModeOf(((FamilyInstance)e).Symbol)!.Value;
        if (mode != Mode.Points) Arrange(work, e, mode, a);
    }

    /// <summary>A point beside a wall or a slab was brought onto it: so it is with the same request again.</summary>
    public override void Meant(Work work, Element e, Args a)
    {
        if (!a.Has("on") || !a.Has("point_mm") || e is not FamilyInstance { Symbol: { } type } || ModeOf(type) is not { } mode) return;
        try
        {
            var (link, host) = Target(work, a);
            var level = Named(work, a) ?? (link is null ? work.Doc.GetElement(host.LevelId) as Level : null);
            if (mode == Mode.Hosted && host is Wall wall && level is not null) InWall(work, wall, level, a);
            else if (mode is Mode.Plane or Mode.Line) Surface(work, host, link, a.TextOr("side"), PointOn(work, host, link, level, a), a, level);
        }
        // It does not fit there any more: then the values differ, and that is what is told.
        catch (Refusal) { }
    }

    static Element? Find(Work work, Document doc, string asked)
    {
        if (doc.Equals(work.Doc))
        {
            if ((work.Find(asked, typeof(Element)) ?? work.Find(asked, typeof(Grid)) ?? work.Find(asked, typeof(ReferencePlane))) is { } found) return found;
        }
        else if (asked.Length == 45 && doc.GetElement(asked) is { } unique) return unique;
        else if (new FilteredElementCollector(doc).OfClass(typeof(Grid)).Concat(new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane))).FirstOrDefault(e => Work.Same(e.Name, asked)) is { } named) return named;
        return long.TryParse(asked, out var number) ? doc.GetElement(new ElementId(number)) : null;
    }

    static Element? OwnOrLinked(Work work, string asked) => Find(work, work.Doc, asked)
        ?? new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Select(l => l.GetLinkDocument())
            .Where(d => d is not null).Select(d => Find(work, d, asked)).FirstOrDefault(e => e is not null);

    /// <summary>What it stands on: an element of this file, or of the named link. From here on it goes by its permanent id.</summary>
    static (RevitLinkInstance? Link, Element Host) Target(Work work, Args a)
    {
        var (asked, doc, link) = (a.Text("on"), work.Doc, (RevitLinkInstance?)null);
        if (a.Has("link"))
        {
            link = a.Seen("link", () => Links.Instance(work, a.Text("link"))) ?? throw new Refusal("not_found", $"There is no link '{a.Text("link")}' in the model", a.Where("link"));
            doc = link.GetLinkDocument() ?? throw new Refusal("not_found", $"Link '{link.Name}' is unloaded, load it", a.Where("link"));
            a.Yield("link", link.UniqueId);
        }
        var host = a.Seen("on", () => Find(work, doc, asked)) ?? throw new Refusal("not_found", $"There is no element '{asked}' {(link is null ? "in the model" : "in the linked file")}", a.Where("on"));
        a.Yield("on", host.UniqueId);
        return (link, host);
    }

    sealed record Spot(Reference Face, XYZ At, XYZ Normal);

    /// <summary>The flat face of an element nearest to a point, on the asked side, and the point brought onto it.</summary>
    static Spot Surface(Work work, Element host, RevitLinkInstance? link, string? side, XYZ asked, Args a, Level? level)
    {
        var outer = link?.GetTotalTransform() ?? Transform.Identity;
        var p = outer.Inverse.OfPoint(asked);
        if (host is Grid or ReferencePlane) return OnDatum(work, host, link, asked, a);
        var faces = Faces(work, host, side, a).ToList();
        // A surface is level or sloped: only the place on the plan tells where on it, so it is looked for straight up or down.
        var best = faces.Select(f =>
            {
                var n = f.Normal;
                var lying = Math.Abs(n.Z) > 0.5;
                var on = lying ? p - XYZ.BasisZ * ((p - f.Origin).DotProduct(n) / n.Z) : p - n * (p - f.Origin).DotProduct(n);
                var local = f.Into.Inverse.OfPoint(on);
                var inside = f.Face.Project(local) is { Distance: < 1e-4 };
                return (f.Face, f.Reference, f.Into, On: on, Normal: n, Away: lying && !a.Has("height_mm") ? 0 : on.DistanceTo(p), Inside: inside, Within: inside || Encircled((PlanarFace)f.Face, local));
            })
            .OrderByDescending(f => f.Inside).ThenByDescending(f => f.Within).ThenBy(f => f.Away).FirstOrDefault();
        if (best.Face is null) throw new Refusal("not_found", $"'{work.Words(host)}' has no flat face{(side is null ? "" : $" on the {side} side")}", a.Where(side is null ? "on" : "side"));
        var at = outer.OfPoint(best.On);
        if (!best.Within) throw new Refusal("bad_args", $"The point misses the face of '{work.Words(host)}': it is off to the side of it", a.Where("point_mm"));
        // A fixture set into a ceiling cuts its own hole there, so a hole does not mean there is nothing to stand on.
        if (!best.Inside) work.Say($"There is a cutout in '{work.Words(host)}' under the point: check that there is something to stand on here");
        var off = best.On.DistanceTo(p).Mm();
        if (a.Has("point_mm"))
        {
            var across = Math.Sqrt(Math.Pow(at.X - asked.X, 2) + Math.Pow(at.Y - asked.Y, 2)).Mm();
            // A level surface takes its own height; one that was said must be near it.
            if ((Math.Abs(best.Normal.Z) <= 0.5 || a.Named("height_mm")) && off > Far) throw new Refusal("bad_args", $"The point is {Math.Round(off)} mm from the face of '{work.Words(host)}'", a.Where("point_mm"));
            if (across > Sheet.LengthTolerance) Moved(work, a, at, "onto the face");
        }
        // A height carried over from where it stood before means nothing on a level surface.
        if (Math.Abs(best.Normal.Z) > 0.5 && a.Has("height_mm") && !a.Named("height_mm")) a.Yield("height_mm", Wire.Tidy(at.Z.Mm() - (level?.ProjectElevation.Mm() ?? 0)));
        var reference = link is null ? best.Reference : best.Reference.CreateLinkReference(link);
        return new Spot(reference, at, outer.OfVector(best.Normal).Normalize());
    }

    /// <summary>Inside some outline of the face, holes included.</summary>
    static bool Encircled(PlanarFace face, XYZ point)
    {
        var (x, y) = (face.XVector, face.YVector);
        (double U, double V) Flatten(XYZ p) => ((p - face.Origin).DotProduct(x), (p - face.Origin).DotProduct(y));
        var at = Flatten(point);
        return face.GetEdgesAsCurveLoops().Any(loop =>
        {
            var ring = loop.SelectMany(c => c.Tessellate().SkipLast(1)).Select(Flatten).ToList();
            var odd = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
                if (ring[i].V > at.V != ring[j].V > at.V && at.U < (ring[j].U - ring[i].U) * (at.V - ring[i].V) / (ring[j].V - ring[i].V) + ring[i].U) odd = !odd;
            return odd;
        });
    }

    /// <summary>A grid or a reference plane: the whole plane, without edges.</summary>
    static Spot OnDatum(Work work, Element host, RevitLinkInstance? link, XYZ asked, Args a)
    {
        if (link is not null) throw new Refusal("not_supported", "Revit does not accept a grid line or reference plane of a linked file as a host", a.Where("on"));
        XYZ origin, normal;
        Reference face;
        if (host is ReferencePlane plane) (origin, normal, face) = (plane.GetPlane().Origin, plane.Normal, plane.GetReference());
        else
        {
            var line = ((Grid)host).Curve as Line ?? throw new Refusal("not_supported", "Cannot place onto an arc grid line", a.Where("on"));
            (origin, normal, face) = (line.GetEndPoint(0), line.Direction.CrossProduct(XYZ.BasisZ), new Reference(host));
        }
        // A level plane decides the height, a standing one decides the place on the plan.
        var at = Math.Abs(normal.Z) > 0.5 ? asked - XYZ.BasisZ * ((asked - origin).DotProduct(normal) / normal.Z) : asked - normal * (asked - origin).DotProduct(normal);
        var off = at.DistanceTo(asked).Mm();
        if (Math.Abs(normal.Z) <= 0.5 && off > Far) throw new Refusal("bad_args", $"The point is {Math.Round(off)} mm from '{work.Words(host)}'", a.Where("point_mm"));
        if (a.Has("point_mm") && Math.Sqrt(Math.Pow(at.X - asked.X, 2) + Math.Pow(at.Y - asked.Y, 2)).Mm() > Sheet.LengthTolerance) Moved(work, a, at, "onto the plane");
        return new Spot(face, at, normal.Normalize());
    }

    sealed record Facet(Face Face, Reference Reference, Transform Into, XYZ Origin, XYZ Normal);

    /// <summary>The flat faces of an element that a family may stand on, in the coordinates of its file.</summary>
    static IEnumerable<Facet> Faces(Work work, Element host, string? side, Args a)
    {
        var all = new List<Facet>();
        // Walls and slabs name their sides themselves; anything else, and the top of a wall, is found in the shape.
        if (host is HostObject solid && (host is Wall ? side is null or "outside" or "inside" : host is Floor or Ceiling or RoofBase))
        {
            var references = host is Wall
                ? (side is null ? new[] { "outside", "inside" } : [side]).SelectMany(s => s == "outside" ? HostObjectUtils.GetSideFaces(solid, ShellLayerType.Exterior) : s == "inside" ? HostObjectUtils.GetSideFaces(solid, ShellLayerType.Interior) : []).ToList()
                : (side is null ? new[] { host is Ceiling ? "bottom" : "top" } : [side]).SelectMany(s => s == "top" ? HostObjectUtils.GetTopFaces(solid) : s == "bottom" ? HostObjectUtils.GetBottomFaces(solid) : []).ToList();
            foreach (var r in references)
                if (host.GetGeometryObjectFromReference(r) is PlanarFace f) all.Add(new(f, r, Transform.Identity, f.Origin, f.FaceNormal));
            return all;
        }
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        void Walk(IEnumerable<GeometryObject> geometry, Transform into)
        {
            foreach (var g in geometry)
                if (g is Solid s)
                    foreach (var f in s.Faces.OfType<PlanarFace>().Where(f => f.Reference is not null))
                        all.Add(new(f, f.Reference, into, into.OfPoint(f.Origin), into.OfVector(f.FaceNormal).Normalize()));
                // References of a family are those of its symbol, placed by the instance.
                else if (g is GeometryInstance i) Walk(i.GetSymbolGeometry(), into.Multiply(i.Transform));
        }
        if (host.get_Geometry(options) is { } shape) Walk(shape, Transform.Identity);
        return all.Where(f => side switch { "top" => f.Normal.Z > 0.5, "bottom" => f.Normal.Z < -0.5, _ => true });
    }
}
