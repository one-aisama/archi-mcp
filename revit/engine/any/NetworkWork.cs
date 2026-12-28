using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What the commands that cut into a length share.</summary>
abstract class BrokenRunCommand : EditCommand
{
    public override string Group => "MEP systems";

    protected static MEPCurve Run(Edit edit, Args from)
    {
        var run = Any(edit, from) as MEPCurve;
        return run is Pipe or Duct && ((LocationCurve)run.Location).Curve is Line ? run
            : throw new Refusal("not_supported", "Revit lets programs cut only a straight pipe or duct", from.Where("element"));
    }

    /// <summary>Breaks a run at a point of its axis; the two pieces that are left, the one with its start first.</summary>
    protected static (MEPCurve Before, MEPCurve After) Break(Document doc, MEPCurve run, XYZ at)
    {
        var start = ((LocationCurve)run.Location).Curve.GetEndPoint(0);
        var id = run is Pipe ? PlumbingUtils.BreakCurve(doc, run.Id, at) : MechanicalUtils.BreakCurve(doc, run.Id, at);
        doc.Regenerate();
        var other = (MEPCurve)doc.GetElement(id);
        double From(MEPCurve r) { var c = ((LocationCurve)r.Location).Curve; return Math.Min(c.GetEndPoint(0).DistanceTo(start), c.GetEndPoint(1).DistanceTo(start)); }
        return From(run) < From(other) ? (run, other) : (other, run);
    }

    /// <summary>What a run is covered with goes on over a piece cut off it, where Revit has not done so.</summary>
    internal static List<Element> Coat(Document doc, MEPCurve run, MEPCurve piece)
    {
        List<Element> Of(MEPCurve on) => InsulationLiningBase.GetInsulationIds(doc, on.Id).Concat(on is Duct ? InsulationLiningBase.GetLiningIds(doc, on.Id) : []).Select(doc.GetElement).ToList();
        var there = Of(piece);
        var made = Of(run).OfType<InsulationLiningBase>().Where(coat => there.All(t => t.GetType() != coat.GetType())).Select(coat => (Element)(coat switch
        {
            PipeInsulation => PipeInsulation.Create(doc, piece.Id, coat.GetTypeId(), coat.Thickness),
            DuctInsulation => DuctInsulation.Create(doc, piece.Id, coat.GetTypeId(), coat.Thickness),
            _ => DuctLining.Create(doc, piece.Id, coat.GetTypeId(), coat.Thickness),
        })).ToList();
        return [.. there, .. made];
    }

    protected static Connector PortNear(MEPCurve run, XYZ at) => Ports.Of(run).Where(c => c.ConnectorType == ConnectorType.End).MinBy(c => c.Origin.DistanceTo(at))!;

    /// <summary>Lays a straight run between two points; the far end of each is kept where it was.</summary>
    /// <param name="told">What its ends are called, where a fitting has shortened it.</param>
    protected static void Stretch(MEPCurve run, XYZ from, XYZ to, (XYZ From, XYZ To)? told = null, JsonObject? whole = null)
    {
        ((LocationCurve)run.Location).Curve = Line.CreateBound(from, to);
        RunKind.Keep(run, told?.From ?? from, told?.To ?? to, whole: whole);
    }
}

/// <summary>A valve, a damper or a meter put into the break of a run, a grille on the face of a duct, a sensor on the axis.</summary>
sealed class NetworkInsert : BrokenRunCommand
{
    static readonly string[] Sides = ["down", "up", "left", "right"];

    public override string Name => "network.insert";
    public override string Title => "Insert a tap, valve, damper, filter or meter into a break in a pipe or duct: the run stays connected. Places an air terminal on a duct face, a sensor on the run axis";
    public override string Synonyms => "gate valve, check valve, shutoff valve, ball valve, valve, "
        + "filter in pipe, water meter, damper, fire damper, silencer, "
        + "grille on duct, sensor on pipe";
    public override Field[] Fields =>
    [
        new("id", Kind.Text, "Id of the accessory in the project"),
        One with { Title = "Segment: id, uid or Revit element id. If it has already been cut, the id means the whole former segment. The new piece gets the id <segment>.2, .3…" },
        Field.Ref<FamilySymbol>("type", "Family type: with two connectors it goes into a break, an air terminal onto a face, without connectors onto the axis without cutting"),
        new("point_mm", Kind.Point, "Where on the run [x, y], mm: the nearest point of its axis is taken"),
        Field.Mm("z_mm", "Height from the segment level: needed on a riser") with { Optional = true },
        new("turn_deg", Kind.Number, "Rotation around the segment axis. 0: the top of the family faces up, on a riser along the plan X axis (for a rectangular one, by the duct section). Counterclockwise: on a riser as seen in plan, otherwise as seen from the end of the segment toward its start")
            { Optional = true, Min = -360, Max = 360 },
        new("reverse", Kind.Bool, "Turn it around along the segment: without this the family inlet (or its left end) faces the start of the segment") { Optional = true },
        new("side", Kind.Choice, "For an air terminal: the duct face; left and right are as seen from the start of the segment. Usually down") { Options = Sides, Optional = true },
        OverHand,
    ];

    /// <summary>The place asked for, on the piece of the run that it falls on.</summary>
    static (MEPCurve Run, XYZ At) Place(MEPCurve named, Args a)
    {
        var (x, y) = a.Point("point_mm");
        var asked = new XYZ(x.Ft(), y.Ft(), 0);
        var axis = (Line)((LocationCurve)named.Location).Curve;
        var riser = Math.Abs(axis.Direction.Z) > 0.9999;
        if (riser && !a.Has("z_mm")) throw new Refusal("bad_args", "The segment is vertical: name the height z_mm", a.Where("z_mm"));
        var z = a.Has("z_mm") ? named.ReferenceLevel.ProjectElevation + a.Number("z_mm").Ft() : 0;
        var found = RunKind.Pieces(named).Select(piece =>
        {
            var line = ((LocationCurve)piece.Location).Curve;
            var (p, q) = (line.GetEndPoint(0), line.GetEndPoint(1));
            var along = Plan.Down(q - p);
            var at = p + (q - p) * Math.Clamp(riser ? (z - p.Z) / (q.Z - p.Z) : (asked - Plan.Down(p)).DotProduct(along) / along.DotProduct(along), 0, 1);
            return (Run: piece, At: at, Off: riser ? Math.Abs(at.Z - z) : Plan.Down(at).DistanceTo(asked));
        }).MinBy(x => x.Off);
        return !riser && a.Has("z_mm") && Math.Abs(found.At.Z - z).Mm() > Sheet.LengthTolerance
            ? throw new Refusal("bad_args", $"The segment axis here is at {Placed.From(found.At.Z, named.ReferenceLevel)} mm from the level: z_mm is needed only for a riser", a.Where("z_mm")) : (found.Run, found.At);
    }

    static List<Connector> Flowing(FamilyInstance i) => Ports.Of(i).Where(c => Ports.Flows(c) && c.ConnectorType == ConnectorType.End).ToList();
    static XYZ Middle(FamilyInstance i) => Flowing(i) is { Count: 2 } two ? (two[0].Origin + two[1].Origin) / 2 : ((LocationPoint)i.Location).Point;

    /// <summary>Whether it is where it is asked for. The axis ends at its own ports, so the asked point falls no farther from its middle than those are.</summary>
    static bool Stands(FamilyInstance own, XYZ at, XYZ along, bool aside)
    {
        var off = Middle(own) - at;
        var ahead = Math.Abs(off.DotProduct(along));
        return (ahead - (Flowing(own) is { Count: 2 } two ? two[0].Origin.DistanceTo(two[1].Origin) / 2 : 0)).Mm() <= Sheet.LengthTolerance
            && (aside || (off - along * off.DotProduct(along)).GetLength().Mm() <= Sheet.LengthTolerance);
    }

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var symbol = work.Get<FamilySymbol>(a, "type");
        var (run, at) = Place(Run(edit, a), a);
        var axis = (Line)((LocationCurve)run.Location).Curve;
        var terminal = symbol.Category.BuiltInCategory == BuiltInCategory.OST_DuctTerminal;
        if (work.ById(a.Text("id")) is { } there)
        {
            if (there is not FamilyInstance own || own.Symbol.Id != symbol.Id || !Stands(own, at, axis.Direction, terminal)) throw new Refusal("exists_different", $"Id '{a.Text("id")}' is already held by '{work.Words(there)}', and it is not here or is of another type: delete it or take another id", a.Where("id"));
            edit.Outcome.Already = true;
            return;
        }
        Forgo([work.Look(run)], a, "Cutting will change");
        if (a.Has("side") && !terminal) throw new Refusal("bad_args", "side is for air terminals; accessories are rotated around the axis by turn_deg", a.Where("side"));
        if (terminal && run is not Duct) throw new Refusal("bad_args", "An air terminal is placed on a duct", a.Where("element"));

        FamilyInstance? made = null;
        List<MEPCurve> pieces = [run];
        var (told, whole) = (RunKind.Ends(run), RunKind.Whole(work, run));
        var held = new[] { RunKind.PortAt(run, 0).IsConnected, RunKind.PortAt(run, 1).IsConnected };
        edit.Do("Archi: accessory on run", () =>
        {
            if (!symbol.IsActive) symbol.Activate();
            made = work.Stage.Put(doc.Create.NewFamilyInstance(at, symbol, run.ReferenceLevel, StructuralType.NonStructural));
            doc.Regenerate();
            var ports = Flowing(made);
            if (terminal)
            {
                Hang(doc, made, (Duct)run, at, axis.Direction, a);
                return;
            }
            if (ports.Count is not (0 or 2) || ports.Count == 2 && Math.Abs(ports[0].CoordinateSystem.BasisZ.DotProduct(ports[1].CoordinateSystem.BasisZ)) < 0.999)
                throw new Refusal("not_supported", $"Connectors of '{symbol.FamilyName}': {ports.Count}. What goes into a break has two of them, one opposite the other. Anything else is placed nearby (component.create) and connected to the run (network.tie)", a.Where("type"));
            var size = PortNear(run, at);
            Align(doc, made, at, axis.Direction, size, a);
            if (ports.Count == 2) Fit(doc, made, size);
            ElementTransformUtils.MoveElement(doc, made.Id, at - Middle(made));
            doc.Regenerate();
            if (ports.Count == 0) return;

            var (start, end) = (axis.GetEndPoint(0), axis.GetEndPoint(1));
            ports = Flowing(made).OrderBy(c => (c.Origin - start).DotProduct(axis.Direction)).ToList();
            if ((ports[0].Origin - start).DotProduct(axis.Direction).Mm() < 5 || (end - ports[1].Origin).DotProduct(axis.Direction).Mm() < 5)
                throw new Refusal("not_supported", $"There is no room here for an accessory {ports[0].Origin.DistanceTo(ports[1].Origin).Mm():0} mm long: a segment end, a fitting or another accessory is nearby. Move point_mm", a.Where("point_mm"));
            var (before, after) = Break(doc, run, at);
            pieces = [before, after];
            Stretch(before, start, ports[0].Origin, (told.Start, ports[0].Origin), whole);
            Stretch(after, ports[1].Origin, end, (ports[1].Origin, told.End), whole);
            doc.Regenerate();
            try
            {
                PortNear(before, ports[0].Origin).ConnectTo(ports[0]);
                PortNear(after, ports[1].Origin).ConnectTo(ports[1]);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("not_supported", $"The accessory does not connect to the segment — a different size or kind of system: {x.Message.Split('\r')[0]}", a.Where("type")); }
            foreach (var coat in Coat(doc, run, pieces.Single(p => p.Id != run.Id))) edit.Adopt(coat);
        });
        foreach (var piece in pieces)
        {
            edit.Outcome.Own.Add(piece.Id);
            if (piece.Id != run.Id) edit.Adopt(piece, RunKind.NextId(work, run, whole));
        }
        edit.Adopt(made!, a.Text("id"));
        var (many, wide) = (Flowing(made!).Count, Ports.Size(PortNear(run, at)));
        edit.Prove(made!.Id, "is on the run", now =>
        {
            if (now is not FamilyInstance i || Flowing(i).Count(c => c.IsConnected) != many) throw Mismatch("Accessory on run", a.Where("type"), "connected on all sides", "there is an open side");
            if (!terminal && Middle(i).DistanceTo(at).Mm() > Sheet.LengthTolerance) throw Mismatch("Accessory location", a.Where("point_mm"), Plan.Point(at), Plan.Point(Middle(i)));
        });
        // What the run was joined to stays joined.
        if (pieces.Count == 2)
            foreach (var (piece, end) in new[] { (pieces[0], axis.GetEndPoint(0)), (pieces[1], axis.GetEndPoint(1)) }.Where((_, n) => held[n]))
                edit.Prove(piece.Id, "previous connection", now =>
                {
                    if (now is not MEPCurve left || !PortNear(left, end).IsConnected) throw Mismatch("Previous segment connection", a.Where("element"), "remains", "broken");
                });
        var row = new JsonObject { ["uid"] = made.UniqueId, ["pieces"] = new JsonArray(pieces.Select(p => (JsonNode)work.NameOf(p)).ToArray()) };
        if (many == 0) row["note"] = "The family has no connectors: it sits on the axis, the run is not cut, it is not part of the system";
        else if (!terminal && Flowing(made).FirstOrDefault(c => Ports.Size(c) != wide) is { } other) row["note"] = $"The accessory size is {Ports.Size(other)} and the segment's is {wide}: it does not change in this family, take another type or place transitions";
        edit.Row(row);
    }

    /// <summary>
    /// Gives the ports of a family the size of the run. The connector itself refuses it, even when a parameter of the instance stands right behind it, so the parameter is looked for:
    /// the one that holds the old size and brings the connector along, by a formula too. What has none keeps its size, and that is told.
    /// </summary>
    static void Fit(Document doc, FamilyInstance made, Connector like)
    {
        if (Flowing(made).All(c => c.Shape != like.Shape)) return;
        var round = like.Shape == ConnectorProfileType.Round;
        foreach (var get in round ? new Func<Connector, double>[] { c => c.Radius } : [c => c.Width, c => c.Height])
        {
            var (was, now) = (get(Flowing(made)[0]), get(like));
            bool Fits() => Flowing(made).All(c => Math.Abs(get(c) - now).Mm() < 0.01);
            foreach (var p in made.Parameters.Cast<Parameter>().Where(p => p.StorageType == StorageType.Double && !p.IsReadOnly).ToList())
                foreach (var times in round ? new[] { 2, 1 } : [1])
                {
                    if (Fits()) break;
                    if (Math.Abs(p.AsDouble() - was * times).Mm() > 0.01) continue;
                    p.Set(now * times);
                    doc.Regenerate();
                    if (Fits()) break;
                    p.Set(was * times);
                    doc.Regenerate();
                }
        }
    }

    /// <summary>Turns a family so that its way through goes along the run, and its top up.</summary>
    static void Align(Document doc, FamilyInstance made, XYZ at, XYZ along, Connector beside, Args a)
    {
        void Turn(XYZ about, double angle)
        {
            if (Math.Abs(angle) < 1e-9) return;
            ElementTransformUtils.RotateElement(doc, made.Id, Line.CreateUnbound(at, about), angle);
            doc.Regenerate();
        }
        XYZ Through()
        {
            var own = made.GetTransform();
            if (Flowing(made) is not { Count: 2 } two) return own.BasisX;
            var way = (two[1].Origin - two[0].Origin).Normalize();
            var ahead = two.Any(c => c.Direction == FlowDirectionType.In) ? two[0].Direction == FlowDirectionType.In
                : way.DotProduct(own.BasisX + own.BasisY * 0.1) > 0;
            return ahead ? way : -way;
        }
        var (way, to) = (Through(), a.Flag("reverse") ? -along : along);
        var across = way.CrossProduct(to);
        Turn(across.GetLength() > 1e-6 ? across.Normalize() : Math.Abs(way.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX, way.AngleTo(to));
        var asked = (a.Has("turn_deg") ? a.Number("turn_deg") : 0) * Math.PI / 180;
        // On a riser its top goes along X, or its wide side along that of the duct.
        var (from, till) = beside.Shape != ConnectorProfileType.Round && Flowing(made).FirstOrDefault() is { } port ? (port.CoordinateSystem.BasisX, beside.CoordinateSystem.BasisX) : (made.GetTransform().BasisZ, XYZ.BasisX);
        if (Math.Abs(along.Z) > 0.9999) Turn(XYZ.BasisZ, (Math.Abs(from.Z) < 0.9 ? from.AngleOnPlaneTo(till, XYZ.BasisZ) : 0) + asked);
        else Turn(along, asked);
    }

    /// <summary>Revit puts a terminal on the nearest face of the duct and turns it by itself.</summary>
    static void Hang(Document doc, FamilyInstance made, Duct duct, XYZ at, XYZ along, Args a)
    {
        if (Math.Abs(along.Z) > 0.9 && !a.Has("side")) throw new Refusal("bad_args", "On a vertical duct name the face: left or right", a.Where("side"));
        var left = Math.Abs(along.Z) > 0.9 ? XYZ.BasisY : XYZ.BasisZ.CrossProduct(along).Normalize();
        var out_ = (a.TextOr("side") ?? Sides[0]) switch { "down" => -XYZ.BasisZ, "up" => XYZ.BasisZ, "left" => left, _ => -left };
        ElementTransformUtils.MoveElement(doc, made.Id, at + out_ * 1.0 - ((LocationPoint)made.Location).Point);
        doc.Regenerate();
        if (!MechanicalUtils.ConnectAirTerminalOnDuct(doc, made.Id, duct.Id))
            throw new Refusal("not_supported", "Revit does not place this air terminal on the duct: it may be wider than its face. Place it nearby (component.create) and connect it (network.tie)", a.Where("type"));
        doc.Regenerate();
    }
}

/// <summary>A run goes over, under or past what it runs into, with four elbows; what it was joined to stays joined.</summary>
sealed class RouteAround : BrokenRunCommand
{
    public override string Name => "job.route_around";
    public override string Group => "ready jobs";
    public override string Title => "Go around a clash with a bend of four elbows: above, below or to the side. The existing connections at the ends remain";
    public override string Synonyms => "move pipe off beam, go around beam, resolve clash, raise pipe above beam, offset around, "
        + "move duct below beam, raise duct, avoid clash";
    public override Field[] Fields =>
    [
        One with { Title = "The segment that goes around: id in the project, uid or Revit element id" },
        new("obstacle", Kind.Text, "What to go around: id in the project, uid or Revit element id (a pair from check.clash)"),
        new("side", Kind.Choice, "Which side; left and right are as seen from the start of the segment") { Options = ["up", "down", "left", "right"], Optional = true },
        Field.Mm("gap_mm", "Clearance to the obstacle", 0, 5000),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var run = Run(edit, a);
        var name = a.Text("obstacle");
        var obstacle = work.Find(name, typeof(Element), at: a.Where("obstacle")) ?? work.ByNumber(name) ?? throw new Refusal("not_found", $"Element '{name}' does not exist", a.Where("obstacle"));
        var box = obstacle.get_BoundingBox(null) ?? throw new Refusal("bad_args", "The obstacle has no solid", a.Where("obstacle"));
        var axis = (Line)((LocationCurve)run.Location).Curve;
        var (start, end, ahead) = (axis.GetEndPoint(0), axis.GetEndPoint(1), axis.Direction);
        if (Math.Abs(ahead.Z) > 0.5) throw new Refusal("not_supported", "An offset around is built for horizontal and gently sloping segments", a.Where("element"));
        var own = run.get_BoundingBox(null)!;
        var left = XYZ.BasisZ.CrossProduct(ahead).Normalize();
        var port = PortNear(run, start);
        var (half, wide) = port.Shape == ConnectorProfileType.Round ? (port.Radius, port.Radius) : (port.Height / 2, port.Width / 2);
        var corners = (from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } from z in new[] { box.Min.Z, box.Max.Z } select new XYZ(x, y, z) - start).ToList();
        var (near, far) = (corners.Min(c => c.DotProduct(ahead)), corners.Max(c => c.DotProduct(ahead)));
        if (far < 0 || near > axis.Length) return;
        var side = a.TextOr("side") ?? "up";
        var across = side is "up" or "down" ? XYZ.BasisZ : left;
        var sign = side is "down" or "right" ? -1 : 1;
        var (room, gap) = (side is "up" or "down" ? half : wide, a.Number("gap_mm").Ft());
        var reach = corners.Max(c => sign * c.DotProduct(across)) + gap + room;
        // Already past: nothing in the way.
        if (reach <= 0 || corners.Max(c => -sign * c.DotProduct(across)) - gap - room >= 0)
        {
            edit.Outcome.Already = true;
            return;
        }
        // Room for the elbows themselves.
        var margin = gap + 4 * Math.Max(half, wide);
        var (from, to) = (near - margin, far + margin);
        if (from < margin || to > axis.Length - margin) throw new Refusal("not_supported", $"The segment is not long enough to go around: {(2 * margin).Mm():0} mm is needed both before and after the obstacle", a.Where("element"));
        reach = Math.Max(reach, margin);
        var (toldStart, toldEnd) = RunKind.Ends(run);
        Forgo([work.Look(run)], a, "Going around will change");

        var made = new List<MEPCurve>();
        // The way round is a part of the run and stands in its phase.
        edit.Do("Archi: go around", () => work.Stage.As<object?>(run, () =>
        {
            var (p, q) = (start + ahead * from, start + ahead * to);
            var (first, rest) = Break(doc, run, p);
            var (middle, last) = Break(doc, rest, q);
            var up = across * sign * reach;
            var legs = new[] { (p, p + up), (p + up, q + up), (q + up, q) }.Select(leg =>
            {
                var copy = (MEPCurve)doc.GetElement(ElementTransformUtils.CopyElement(doc, middle.Id, XYZ.BasisZ * 100).Single());
                Stretch(copy, leg.Item1, leg.Item2);
                return work.Stage.Put(copy);
            }).ToList();
            doc.Delete(middle.Id);
            Stretch(first, start, p, (toldStart, p));
            Stretch(last, q, end, (q, toldEnd));
            doc.Regenerate();
            made = [first, .. legs, last];
            foreach (var (one, next, joint) in new[] { (first, legs[0], p), (legs[0], legs[1], p + up), (legs[1], legs[2], q + up), (legs[2], last, q) })
                try { edit.Adopt(work.Stage.Put(doc.Create.NewElbowFitting(PortNear(one, joint), PortNear(next, joint)))); }
                catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("not_supported", $"The elbow does not fit: the type settings have no fitting or the bend is too small. {x.Message.Split('\r')[0]}", a.Where("element")); }
            return null;
        })());
        foreach (var piece in made)
        {
            edit.Outcome.Own.Add(piece.Id);
            if (piece.Id != run.Id) edit.Adopt(piece);
            edit.Row(new JsonObject { ["id"] = work.NameOf(piece) });
        }
    }
}
