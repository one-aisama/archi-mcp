using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>
/// A straight length of pipe, duct, cable tray or conduit. Fittings shorten it, so an end held by a fitting is told as the point
/// where the run turns or branches: the values stay the same when lengths are joined.
/// </summary>
abstract class RunKind : ElementKind
{
    public override string Group => "MEP systems";
    protected abstract Type TypeClass { get; }
    protected abstract BuiltInCategory Category { get; }
    protected abstract Field[] SizeFields { get; }
    /// <summary>Ducts and pipes belong to a system; trays and conduits do not.</summary>
    protected virtual (Type Class, BuiltInParameter Parameter)? SystemType => null;
    protected virtual bool Slopes => false;
    public override bool Is(Element e) => e is MEPCurve { Location: LocationCurve { Curve: Line } } && e.Category?.BuiltInCategory == Category;

    static readonly string[] Heights = ["axis", "top", "bottom"];

    public override Field[] Fields =>
    [
        new("type", Kind.Ref, "Type: id or name") { Target = TypeClass },
        Field.Ref<Level>("level", "Level the heights are measured from") with { Moves = true },
        .. SystemType is { } s ? new[] { new Field("system", Kind.Ref, "System type: id or name") { Target = s.Class } } : [],
        new("start_mm", Kind.Point, "Start on plan [x, y], mm; where there is a fitting, the turn or branch point") { Moves = true },
        new("end_mm", Kind.Point, "End in plan [x, y], mm") { Moves = true },
        Field.Mm("z_mm", "Height of the start above the level") with { Moves = true },
        Field.Mm("end_z_mm", "Height of the end from the level; without it, as at the start or by the slope") with { Optional = true, Moves = true },
        new("z_at", Kind.Choice, "What is at the given heights: the section axis (usual), the top or the bottom, without insulation") { Options = Heights, Optional = true },
        .. Slopes ? new[] { new Field("slope_permille", Kind.Number, "Slope, ‰: plus: the end is below the start, minus: above") { Optional = true, Min = -1000, Max = 1000, Computed = true, Moves = true } } : [],
        .. SizeFields,
    ];

    protected abstract MEPCurve Make(Work work, Args a, ElementId level, XYZ start, XYZ end);
    protected abstract void Resize(MEPCurve run, Args a, Func<string, bool> wanted);
    protected abstract void ReadSize(MEPCurve run, JsonObject into);
    /// <summary>How a riser that is not round is turned in the plan, degrees; nothing for the rest: Revit does not turn a level tray round its axis.</summary>
    protected virtual double? Turned(MEPCurve run) => null;
    protected static bool Rises(MEPCurve run) => Math.Abs(((Line)((LocationCurve)run.Location).Curve).Direction.Z) > 0.9999;

    void Turn(MEPCurve run, Args a)
    {
        if (!a.Has("turn_deg")) return;
        run.Document.Regenerate();
        var now = Turned(run) ?? throw new Refusal("not_supported", "Only a riser can be rotated around its own axis: a cable tray or a duct with a non-round section", a.Where("turn_deg"));
        var by = Facts.Turn(a.Number("turn_deg") - now);
        // Written into the normal of a tray it changes what is told, and the body stays as it was.
        if (Math.Abs(by) > 1e-6) ElementTransformUtils.RotateElement(run.Document, run.Id, Line.CreateUnbound(((LocationCurve)run.Location).Curve.GetEndPoint(0), XYZ.BasisZ), by * Math.PI / 180);
    }

    public static Connector PortAt(MEPCurve run, int end)
    {
        var at = ((LocationCurve)run.Location).Curve.GetEndPoint(end);
        return run.ConnectorManager.Connectors.Cast<Connector>().Where(c => c.ConnectorType == ConnectorType.End).MinBy(c => c.Origin.DistanceTo(at))!;
    }

    /// <summary>The two ends of the run as the fields tell them.</summary>
    public static (XYZ Start, XYZ End) Ends(MEPCurve run)
    {
        var axis = (Line)((LocationCurve)run.Location).Curve;
        var note = Note.Read(run);
        XYZ Told(int end)
        {
            var (raw, port) = (axis.GetEndPoint(end), PortAt(run, end));
            if (!port.IsConnected) return raw;
            var asked = note?[end == 0 ? "start" : "end"] is JsonArray p ? Spot(p) : null;
            double Along(XYZ q) => (q - axis.Origin).DotProduct(axis.Direction);
            XYZ OnAxis(XYZ q) => axis.Origin + axis.Direction * Along(q);
            if (asked is not null && asked.DistanceTo(OnAxis(asked)).Mm() <= Sheet.LengthTolerance && asked.DistanceTo(raw).Mm() < 1500) return asked;
            var fitting = port.AllRefs.Cast<Connector>().Select(c => c.Owner).OfType<FamilyInstance>().FirstOrDefault();
            return fitting is { MEPModel: MechanicalFitting { PartType: PartType.Elbow or PartType.Tee or PartType.Cross }, Location: LocationPoint centre } ? OnAxis(centre.Point) : raw;
        }
        return (Told(0), Told(1));
    }

    /// <summary>Keeps the points a run was asked to reach, for the ends that fittings will shorten.</summary>
    /// <param name="whole">What it is a piece of now, see <see cref="Whole"/>; not named, as it was.</param>
    public static void Keep(MEPCurve run, XYZ start, XYZ end, string? zAt = null, JsonObject? whole = null)
    {
        var was = Note.Read(run);
        var note = new JsonObject { ["start"] = Spot(start), ["end"] = Spot(end), ["z_at"] = zAt ?? was?["z_at"]?.GetValue<string>() };
        if ((whole ?? was?["whole"])?.DeepClone() is { } kept) note["whole"] = kept;
        Note.Write(run, note);
    }
    static JsonArray Spot(XYZ p) => new(p.X, p.Y, p.Z);
    static XYZ Spot(JsonNode p) => new(p[0]!.GetValue<double>(), p[1]!.GetValue<double>(), p[2]!.GetValue<double>());

    /// <summary>
    /// The run as it was before a valve or a tee cut it in pieces. All of them keep it: whoever names the run or asks for it once more means the whole of it, and not the
    /// piece that has its number now.
    /// </summary>
    public static JsonObject Whole(Work work, MEPCurve run) => Note.Read(run)?["whole"]?.DeepClone().AsObject()
        ?? new JsonObject { ["id"] = work.IdOf(run) ?? run.UniqueId, ["start"] = Spot(Ends(run).Start), ["end"] = Spot(Ends(run).End) };

    /// <summary>The number of one more piece: after that of the run, from 2. The first one keeps the number of the run.</summary>
    public static string? NextId(Work work, MEPCurve run, JsonObject whole) => work.IdOf(run) is null ? null
        : Enumerable.Range(2, 10_000).Select(n => $"{whole["id"]}.{n}").First(id => work.ById(id) is null);

    /// <summary>All pieces of the run that this one is of, itself first; they are found along what stands between them.</summary>
    public static List<MEPCurve> Pieces(MEPCurve run)
    {
        List<MEPCurve> found = [run];
        if (Note.Read(run)?["whole"]?.ToJsonString() is not { } whole) return found;
        IEnumerable<Element> Next(Element e) => Ports.Of(e).Where(c => c.IsConnected).SelectMany(c => c.AllRefs.Cast<Connector>()).Select(c => c.Owner).Where(o => o.Id != e.Id);
        for (int i = 0; i < found.Count; i++)
            foreach (var other in Next(found[i]).SelectMany(o => o is MEPCurve ? new[] { o } : Next(o)).OfType<MEPCurve>())
                if (found.All(f => f.Id != other.Id) && Note.Read(other)?["whole"]?.ToJsonString() == whole) found.Add(other);
        return found;
    }

    /// <summary>The piece of a run that this point of it falls on.</summary>
    public static MEPCurve PieceAt(MEPCurve run, XYZ point) => Pieces(run).MinBy(p => ((LocationCurve)p.Location).Curve.Distance(point))!;

    public override void Meant(Work work, Element e, Args asked)
    {
        if (Note.Read(e)?["whole"] is not JsonObject whole) return;
        var ((from, to), up) = (Asked(work, asked), XYZ.BasisZ * Lift((MEPCurve)e, asked.TextOr("z_at")));
        var (start, end) = (Spot(whole["start"]!), Spot(whole["end"]!));
        var line = Line.CreateBound(start, end);
        static bool Near(XYZ a, XYZ b) => a.DistanceTo(b).Mm() <= Sheet.LengthTolerance;
        // Once the piece itself has been moved away, the run is no longer there.
        if (!Near(from + up, start) || !Near(to + up, end) || Ends((MEPCurve)e) is var (now, then) && (line.Distance(now).Mm() > 1 || line.Distance(then).Mm() > 1)) return;
        var read = Read(work, e);
        foreach (var name in new[] { "start_mm", "end_mm", "z_mm", "end_z_mm" }) if (asked.Has(name)) asked.Yield(name, read[name]?.DeepClone());
    }

    /// <summary>How far the axis lies above the height that z_at names, feet.</summary>
    double Lift(MEPCurve run, string? zAt)
    {
        if (zAt is null or "axis") return 0;
        var size = new JsonObject();
        ReadSize(run, size);
        var outer = run.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER) ?? run.get_Parameter(BuiltInParameter.RBS_CONDUIT_OUTER_DIAM_PARAM);
        var high = outer?.AsDouble() ?? (size["height_mm"] ?? size["diameter_mm"])!.GetValue<double>().Ft();
        return zAt == "bottom" ? high / 2 : -high / 2;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var run = (MEPCurve)e;
        var level = run.ReferenceLevel ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not attached to a level");
        var zAt = Note.Read(e)?["z_at"]?.GetValue<string>() ?? "axis";
        var (start, end) = Ends(run);
        var lift = Lift(run, zAt);
        var read = new JsonObject { ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["level"] = level.UniqueId };
        if (SystemType is { } s) read["system"] = work.Doc.GetElement(e.get_Parameter(s.Parameter).AsElementId())?.UniqueId;
        read["start_mm"] = Plan.Point(start);
        read["end_mm"] = Plan.Point(end);
        read["z_mm"] = Placed.From(start.Z - lift, level);
        read["end_z_mm"] = Placed.From(end.Z - lift, level);
        read["z_at"] = zAt;
        var flat = Plan.Down(end - start).GetLength();
        // Steeper than one to one the field does not take: the two heights say it then.
        if (Slopes && flat > 1e-6 && Math.Abs(start.Z - end.Z) <= flat) read["slope_permille"] = Wire.Tidy((start.Z - end.Z) / flat * 1000);
        ReadSize(run, read);
        return read;
    }

    /// <summary>What Revit has worked out from what is connected: no field, only told. No norms are applied.</summary>
    public override void Tell(Work work, Element e, JsonObject values)
    {
        foreach (var (name, unit, parameters) in new[]
        {
            ("flow_l_s", UnitTypeId.LitersPerSecond, new[] { BuiltInParameter.RBS_DUCT_FLOW_PARAM, BuiltInParameter.RBS_PIPE_FLOW_PARAM }),
            ("velocity_m_s", UnitTypeId.MetersPerSecond, new[] { BuiltInParameter.RBS_VELOCITY, BuiltInParameter.RBS_PIPE_VELOCITY_PARAM }),
        })
            if (parameters.Select(e.get_Parameter).FirstOrDefault(p => p is { HasValue: true }) is { } found)
                values[name] = Wire.Tidy(UnitUtils.ConvertFromInternalUnits(found.AsDouble(), unit));
        values["length_mm"] = Wire.Tidy(((LocationCurve)e.Location).Curve.Length.Mm());
    }

    /// <summary>The asked ends on the level, at the heights the request names.</summary>
    (XYZ Start, XYZ End) Asked(Work work, Args a)
    {
        var level = work.Get<Level>(a, "level");
        var z = level.ProjectElevation + a.Number("z_mm").Ft();
        XYZ start = Placed.Plan3(a, "start_mm", z), end = Placed.Plan3(a, "end_mm", z);
        double endZ = a.Has("end_z_mm") ? level.ProjectElevation + a.Number("end_z_mm").Ft() : z;
        if (Slopes && a.Has("slope_permille") && !(a.Has("end_z_mm") && !a.New("slope_permille")))
        {
            var sloped = z - Plan.Down(end - start).GetLength() * a.Number("slope_permille") / 1000;
            if (a.Has("end_z_mm") && Math.Abs(sloped - endZ).Mm() > Sheet.LengthTolerance)
                throw new Refusal("bad_args", $"The slope gives an end height of {(sloped - level.ProjectElevation).Mm():0.#} mm, but another one is given: remove end_z_mm or slope_permille", a.Where("end_z_mm"));
            endZ = sloped;
        }
        end = new(end.X, end.Y, endZ);
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end are closer than 10 mm to each other", a.Where("end_mm"));
        return (start, end);
    }

    void Lay(MEPCurve run, XYZ start, XYZ end, Args a)
    {
        var zAt = a.TextOr("z_at");
        var up = XYZ.BasisZ * Lift(run, zAt);
        var (from, to) = (start + up, end + up);
        var axis = (Line)((LocationCurve)run.Location).Curve;
        if (!axis.GetEndPoint(0).IsAlmostEqualTo(from) || !axis.GetEndPoint(1).IsAlmostEqualTo(to)) ((LocationCurve)run.Location).Curve = Line.CreateBound(from, to);
        // Laid anew, it is no piece of anything.
        Note.Write(run, []);
        Keep(run, from, to, zAt);
    }

    public override bool Packs => true;
    public override Element Create(Work work, Args a) => CreateAll(work, [a])[0];
    public override List<Element> CreateAll(Work work, List<Args> all)
    {
        var made = all.Select(a =>
        {
            var (start, end) = Asked(work, a);
            var run = Make(work, a, work.Get<Level>(a, "level").Id, start, end);
            Resize(run, a, _ => true);
            return (Run: run, Start: start, End: end, Asked: a);
        }).ToList();
        work.Doc.Regenerate();
        return made.Select(m =>
        {
            Lay(m.Run, m.Start, m.End, m.Asked);
            Turn(m.Run, m.Asked);
            return (Element)work.Stage.Put(m.Run);
        }).ToList();
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var run = (MEPCurve)e;
        var moved = a.AnyNew("level", "start_mm", "end_mm", "z_mm", "end_z_mm", "z_at") || Slopes && a.New("slope_permille")
            // A height told by the top or the bottom holds there when the section changes: the axis has to move.
            || a.TextOr("z_at") is not (null or "axis") && a.AnyNew(["type", .. SizeFields.Select(f => f.Name)]);
        // A height named for the start alone moves the whole length, keeping its slope.
        if (a.New("z_mm") && !a.New("end_z_mm") && a.Has("end_z_mm"))
        {
            var was = Read(work, e);
            a.Json["end_z_mm"] = was["end_z_mm"]!.GetValue<double>() + a.Number("z_mm") - was["z_mm"]!.GetValue<double>();
        }
        if (Slopes && a.New("slope_permille") && !a.New("end_z_mm")) a.Json.Remove("end_z_mm");
        else if (Slopes && !a.New("slope_permille")) a.Json.Remove("slope_permille");
        if (moved)
        {
            var (start, end) = Ends(run);
            var (to, till) = Asked(work, a);
            foreach (var (port, was, now, field) in new[] { (PortAt(run, 0), start, to, "start_mm"), (PortAt(run, 1), end, till, "end_mm") })
                if (port.IsConnected && !Plan.Near(was, now))
                    throw new Refusal("not_supported", $"This end of '{work.Words(e)}' is connected by a fitting: delete it first (element.delete) or move the whole run (element.move)", a.Where(field));
        }
        if (a.New("turn_deg") && (PortAt(run, 0).IsConnected || PortAt(run, 1).IsConnected))
            throw new Refusal("not_supported", $"'{work.Words(e)}' is connected by fittings and can no longer rotate around itself: delete them first (element.delete), then connect again (network.connect)", a.Where("turn_deg"));
        if (SystemType is { } s && a.New("system")) run.Set(s.Parameter, work.Get<ElementType>(a, "system").Id, a.Where("system"));
        if (a.New("type")) run.ChangeTypeId(work.Get<MEPCurveType>(a, "type").Id);
        Resize(run, a, a.New);
        if (a.New("level")) run.Set(BuiltInParameter.RBS_START_LEVEL_PARAM, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (moved)
        {
            var (start, end) = Asked(work, a);
            work.Doc.Regenerate();
            Lay(run, start, end, a);
        }
        // A riser laid down is not turned any more.
        if (moved && !a.New("turn_deg") && !Rises(run)) a.Json.Remove("turn_deg");
        if (moved || a.New("turn_deg")) Turn(run, a);
        return true;
    }

    protected static void Size(MEPCurve run, Args a, Func<string, bool> wanted, string field, BuiltInParameter parameter)
    {
        if (a.Has(field) && wanted(field)) run.Set(parameter, a.Number(field).Ft(), a.Where(field));
    }

    protected static void Told(MEPCurve run, JsonObject into, string field, BuiltInParameter parameter) => into[field] = Wire.Tidy(run.get_Parameter(parameter).AsDouble().Mm());
}

sealed class DuctKind : RunKind
{
    public override string Name => "duct";
    public override string Title => "duct segment: round, rectangular or oval";
    public override string Synonyms => "ventilation, exhaust, supply air, vent duct, duct, supply duct, exhaust duct, "
        + "duct under ceiling, kitchen exhaust, duct section, rectangular duct, return duct";
    protected override Type TypeClass => typeof(DuctType);
    protected override BuiltInCategory Category => BuiltInCategory.OST_DuctCurves;
    protected override (Type, BuiltInParameter)? SystemType => (typeof(MechanicalSystemType), BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM);
    protected override Field[] SizeFields =>
    [
        Field.Mm("diameter_mm", "Diameter of a round one", 1, 10000) with { Optional = true },
        Field.Mm("width_mm", "Width of a rectangular or oval one", 1, 10000) with { Optional = true },
        Field.Mm("height_mm", "Height of a rectangular or oval one", 1, 10000) with { Optional = true },
        new("turn_deg", Kind.Number, "Rotation of a rectangular or oval riser around its axis, counterclockwise on plan: 0: width along the X axis (as Revit places it), 90: along Y") { Optional = true, Min = 0, Max = 179.99 },
    ];
    /// <summary>Half a turn brings the section onto itself.</summary>
    protected override double? Turned(MEPCurve run) => Rises(run) && PortAt(run, 0) is { Shape: not ConnectorProfileType.Round } port
        ? Math.Round(XYZ.BasisX.AngleOnPlaneTo(port.CoordinateSystem.BasisX, XYZ.BasisZ) * 180 / Math.PI, 4) % 180 : null;
    protected override MEPCurve Make(Work work, Args a, ElementId level, XYZ start, XYZ end)
    {
        var type = work.Get<DuctType>(a, "type");
        var round = type.Shape == ConnectorProfileType.Round;
        foreach (var field in new[] { "diameter_mm", "width_mm", "height_mm" })
            if (a.Has(field) != (round == (field == "diameter_mm")))
                throw new Refusal("bad_args", $"Type '{type.Name}' {(round ? "is round: only diameter_mm is set" : "is not round: width_mm and height_mm are set")}", a.Where(field));
        return Duct.Create(work.Doc, work.Get<MechanicalSystemType>(a, "system").Id, type.Id, level, start, end);
    }
    protected override void Resize(MEPCurve run, Args a, Func<string, bool> wanted)
    {
        Size(run, a, wanted, "diameter_mm", BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
        Size(run, a, wanted, "width_mm", BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
        Size(run, a, wanted, "height_mm", BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
    }
    protected override void ReadSize(MEPCurve run, JsonObject into)
    {
        if (((Duct)run).DuctType.Shape == ConnectorProfileType.Round) Told(run, into, "diameter_mm", BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
        else
        {
            Told(run, into, "width_mm", BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
            Told(run, into, "height_mm", BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
            if (Turned(run) is { } turned) into["turn_deg"] = turned;
        }
    }
}

sealed class PipeKind : RunKind
{
    public override string Name => "pipe";
    public override string Title => "pipe segment, with or without slope";
    public override string Synonyms => "sewer, water supply, heating, riser, piping, sewer pipe, plumbing, sloped pipe, heating pipe, "
        + "pipe diameter, storm drain, gas pipe, PVC pipe, copper pipe, drain pipe";
    protected override Type TypeClass => typeof(PipeType);
    protected override BuiltInCategory Category => BuiltInCategory.OST_PipeCurves;
    protected override (Type, BuiltInParameter)? SystemType => (typeof(PipingSystemType), BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM);
    protected override bool Slopes => true;
    protected override Field[] SizeFields => [Field.Mm("diameter_mm", "Nominal diameter from the range of this pipe type's segment", 1, 5000)];
    protected override MEPCurve Make(Work work, Args a, ElementId level, XYZ start, XYZ end) =>
        Pipe.Create(work.Doc, work.Get<PipingSystemType>(a, "system").Id, work.Get<PipeType>(a, "type").Id, level, start, end);
    protected override void Resize(MEPCurve run, Args a, Func<string, bool> wanted) => Size(run, a, wanted, "diameter_mm", BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
    protected override void ReadSize(MEPCurve run, JsonObject into) => Told(run, into, "diameter_mm", BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
}

sealed class CableTrayKind : RunKind
{
    public override string Name => "cable_tray";
    public override string Title => "cable tray segment";
    public override string Synonyms => "cable route, tray for cables, cable tray, corridor tray, cable support system, lay cable, ladder tray";
    protected override Type TypeClass => typeof(CableTrayType);
    protected override BuiltInCategory Category => BuiltInCategory.OST_CableTray;
    protected override Field[] SizeFields =>
    [
        Field.Mm("width_mm", "Tray width", 1, 5000), Field.Mm("height_mm", "Side rail height", 1, 2000),
        new("turn_deg", Kind.Number, "Rotation of a riser around its axis, counterclockwise on plan: 0: bottom along the X axis, open toward +Y (as Revit places it), 90: open toward −X") { Optional = true, Min = -360, Max = 360 },
    ];
    protected override MEPCurve Make(Work work, Args a, ElementId level, XYZ start, XYZ end) => CableTray.Create(work.Doc, work.Get<CableTrayType>(a, "type").Id, start, end, level);
    protected override void Resize(MEPCurve run, Args a, Func<string, bool> wanted)
    {
        Size(run, a, wanted, "width_mm", BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM);
        Size(run, a, wanted, "height_mm", BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM);
    }
    protected override void ReadSize(MEPCurve run, JsonObject into)
    {
        Told(run, into, "width_mm", BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM);
        Told(run, into, "height_mm", BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM);
        if (Turned(run) is { } turned) into["turn_deg"] = turned;
    }
    protected override double? Turned(MEPCurve run) => Rises(run) ? Placed.Degrees(XYZ.BasisY.AngleOnPlaneTo(((CableTray)run).CurveNormal, XYZ.BasisZ)) : null;
}

sealed class ConduitKind : RunKind
{
    public override string Name => "conduit";
    public override string Title => "conduit or cable pipe segment";
    public override string Synonyms => "corrugated conduit, cable channel, chase, conduit for cable, cable pipe, embedded conduit, conduit in screed";
    protected override Type TypeClass => typeof(ConduitType);
    protected override BuiltInCategory Category => BuiltInCategory.OST_Conduit;
    protected override Field[] SizeFields => [Field.Mm("diameter_mm", "Size from the range of this type's standard", 1, 1000)];
    protected override MEPCurve Make(Work work, Args a, ElementId level, XYZ start, XYZ end) => Conduit.Create(work.Doc, work.Get<ConduitType>(a, "type").Id, start, end, level);
    protected override void Resize(MEPCurve run, Args a, Func<string, bool> wanted) => Size(run, a, wanted, "diameter_mm", BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM);
    protected override void ReadSize(MEPCurve run, JsonObject into) => Told(run, into, "diameter_mm", BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM);
}
