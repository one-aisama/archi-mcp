using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>Draws the bodies and lines of a design in the document of a family, at the sizes of its current type, and fixes them to its planes.</summary>
/// <param name="sizes">All values it has to stand for, those it has now first.</param>
sealed class FamilyMaker(Document doc, FamilyParameters parameters, FamilyFrame frame, Skeleton skeleton, FamilyShapes now, List<Dictionary<string, double>> sizes)
{
    Autodesk.Revit.Creation.FamilyItemFactory Make => doc.FamilyCreate;
    /// <summary>Along these axes something moves. There even what has to stay is held, for Revit carries lines along with the planes near them.</summary>
    readonly bool[] moves = new bool[3];

    /// <summary>How a drawing is held: along which axes, and its arcs.</summary>
    sealed record Grip(bool U, bool V, List<(Corner From, Corner To, Bend Bend)> Arcs);

    Grip GripOf(Corner[] corners, Facing on, bool closed, bool outline)
    {
        var (u, v) = (moves[on.U], moves[on.V]);
        // The bulge of an outline goes out of it, whichever way it was drawn.
        int left = outline ? -Math.Sign(corners.Zip(corners.Skip(1).Append(corners[0]), (a, b) => now.Of(a.U) * now.Of(b.V) - now.Of(b.U) * now.Of(a.V)).Sum()) : 1;
        var arcs = corners.Select((c, i) => (From: c, To: corners[(i + 1) % corners.Length], Last: i == corners.Length - 1)).Where(s => s.From.Bulge is not null && (closed || !s.Last) && now.Of(s.From.Bulge) != 0).ToList();
        return new(u, v, u || v ? arcs.Select(s => (s.From, s.To, Bend.Of(s.From, s.To, left, sizes))).ToList() : []);
    }

    /// <summary>Everything whose place has to be held by a plane.</summary>
    public List<(int Axis, Expression Place)> Places(FamilyDesign design, List<Body> bodies)
    {
        // A body in a row is drawn in a family of its own. Here only the second one has its place.
        var rows = bodies.Where(b => b.Repeat.Length > 0).ToList();
        bodies = bodies.Except(rows).ToList();
        var drawn = bodies.SelectMany(b => b.Path.Length > 0 ? [(b.Path, b.On, b.Closed, false)] : b.Holes.Prepend(b.Section).Append(b.End).OfType<Drawing>().Select(d => (d.Corners, b.On, true, d.Diameter is null)))
            .Concat(design.Sections.Select(d => (d.Corners, Facing.Plan, true, d.Diameter is null))).Concat((design.Openings ?? []).Select(d => (d.Corners, Facing.Front, true, d.Diameter is null))).Concat(design.Lines.Select(l => (l.Circle?.Corners ?? l.Corners, l.On, l.Closed, false))).ToList();
        // An extrusion and a blend are told their ends by parameters, when these know the places.
        var single = bodies.Where(b => b.Axis is not null).Select(b => (b.Axis!.Value.Upright ? b.On.U : b.On.V, b.Axis.Value.At))
            .Concat(bodies.SelectMany(b => b.Shape is not ("box" or "extrusion" or "blend") ? !b.From.Fixed || frame.Rides[b.On.N] ? new[] { (b.On.N, b.From) } : [] : Walled(b.From) || Walled(b.To) ? [(b.On.N, b.From), (b.On.N, b.To)] : [])).ToList();
        var steps = rows.Select(b => (b.Repeat[^1].Axis, b.Repeat[^1].Step));

        for (int i = 0; i < 3; i++) moves[i] = frame.Rides[i];
        foreach (var (axis, place) in frame.Planes.Select(p => (p.Axis, p.Place)).Concat(design.Planes.Select(p => (p.Axis, p.Place))).Concat(single)) moves[axis] |= !place.Fixed;
        foreach (var (corners, on, _, _) in drawn) foreach (var c in corners) { moves[on.U] |= !c.U.Fixed || c.Bulge?.Fixed == false; moves[on.V] |= !c.V.Fixed || c.Bulge?.Fixed == false; }
        // The centre of an arc may move both ways as soon as its ends move one way, and with it whatever lies across.
        for (int i = 0; i < 2; i++) foreach (var (corners, on, _, _) in drawn) if (corners.Any(c => c.Bulge is not null) && (moves[on.U] || moves[on.V])) moves[on.U] = moves[on.V] = true;

        return drawn.SelectMany(d =>
        {
            var (corners, on, closed, outline) = d;
            var all = corners.Select(c => (c.U, c.V)).Concat(GripOf(corners, on, closed, outline).Arcs.Select(a => a.Bend.Centre).OfType<(Expression, Expression)>());
            return all.SelectMany(p => new[] { (on.U, p.Item1), (on.V, p.Item2) });
        }).Concat(single).Where(p => moves[p.Item1]).Concat(steps).ToList();
    }

    /// <summary>A family that a part of this one was made as. Its parameters of the same names follow those here.</summary>
    FamilySymbol Take(string name, byte[] file)
    {
        var family = FamilyPlaces.Load(doc, string.Join('_', name.Split(FamilyPlaces.Odd)), file);
        var symbol = (FamilySymbol)doc.GetElement(family.GetFamilySymbolIds().First());
        symbol.Activate();
        doc.Regenerate();
        Follow(symbol);
        return symbol;
    }

    void Follow(Element inner)
    {
        // Those that Archi makes for its places are called alike in both and say different things.
        foreach (var its in inner.Parameters.Cast<Parameter>().Where(p => p.Definition is InternalDefinition { BuiltInParameter: BuiltInParameter.INVALID } && !p.Definition.Name.StartsWith(FamilyParam.Helper, StringComparison.Ordinal) && parameters.Has(p.Definition.Name)).ToList())
            doc.FamilyManager.AssociateElementParameterToFamilyParameter(its, parameters[its.Definition.Name]);
    }

    /// <summary>Sets a body that is a family of its own and repeats it in a row, as far as its parameter says.</summary>
    /// <returns>The family.</returns>
    public Family Row(Body b, byte[] file)
    {
        var symbol = Take($"{b.Name}, row {b.Repeat.Length}", file);
        Note.Write(symbol.Family, new() { ["asked"] = b.Asked.DeepClone() });
        var one = Make.NewFamilyInstance(frame.Zero(), symbol, StructuralType.NonStructural);
        doc.Regenerate();
        Follow(one);
        for (int axis = 0; axis < 3; axis++) Stand(one, axis, new Expression.Number(0));

        var row = b.Repeat[^1];
        int count = now.Count(row), start = Math.Max(2, count);
        var array = LinearArray.Create(doc, skeleton.ViewOf(Facing.Front), one.Id, start, Facing.Axes[row.Axis] * now.Of(row.Step).Ft(), ArrayAnchorMember.Second);
        doc.Regenerate();
        if (!row.Count.Fixed) parameters.Hold(parameters.Helper(row.Count, SpecTypeId.Int.Integer), start != count, p => array.Label = p);
        var second = array.GetCopiedMemberIds().Select(doc.GetElement).Cast<Group>().SelectMany(g => g.GetMemberIds()).Select(doc.GetElement).OfType<FamilyInstance>().MinBy(i => i.GetTransform().Origin.DistanceTo(one.GetTransform().Origin))!;
        Stand(second, row.Axis, row.Step);
        return symbol.Family;

        void Stand(FamilyInstance what, int axis, Expression place)
        {
            var planes = what.GetReferences(axis switch { 0 => FamilyInstanceReferenceType.CenterLeftRight, 1 => FamilyInstanceReferenceType.CenterFrontBack, _ => FamilyInstanceReferenceType.CenterElevation });
            var why = new List<string>();
            // Planes of families inside that one are among them. Revit only says which stands at the place by taking it.
            foreach (var sight in Facing.All.Where(f => f.N != axis))
                foreach (var plane in planes)
                    try { Align(sight, axis, place, plane); return; }
                    catch (Autodesk.Revit.Exceptions.ArgumentException e) { why.Add($"{sight.Name}: {e.Message.Split('\n')[0]}"); }
            throw new InvalidOperationException($"'{what.Symbol.Family.Name}' stands at {what.GetTransform().Origin * 304.8}, and none of its {planes.Count} planes at {"xyz"[axis]} = {place} = {now.Of(place)}: {string.Join("; ", why.Distinct())}");
        }
    }

    /// <summary>The sections of a body that is carried along a path, as Revit lays them: the first axis goes to the left of the path as its plane is seen, the second along the normal of that plane.</summary>
    /// <param name="turn">Which way to lay them on a closed path, 0 to 3: Revit goes along it and looks at it as it likes, so it is found by trying.</param>
    public Drawing[][] Sections(Body b, int turn)
    {
        if (b.Path.Length == 0) return [];
        int up = (Held(b) && doc.GetElement(skeleton.At(b.On.N, b.From)!) is ReferencePlane p ? Math.Sign(p.GetPlane().Normal.DotProduct(Facing.Axes[b.On.N])) : 1) * (turn % 2 == 0 ? 1 : -1), right = b.On == Facing.Front != turn > 1 ? up : -up;
        return new[] { b.Holes.Prepend(b.Section), b.End is { } end ? [end] : [] }.Where(s => s.Any()).Select(s => s.Select(d => d.Moved(c => (right * c.U, up * c.V))).ToArray()).ToArray();
    }

    /// <summary>A section drawn in its own family.</summary>
    public void Section(Drawing d)
    {
        var lines = now.Profile([d])[0].Select(c => (CurveElement)Make.NewDetailCurve(skeleton.ViewOf(Facing.Plan), c)).ToList();
        doc.Regenerate();
        Fix(lines, [d], Facing.Plan, true, true);
    }

    /// <param name="own">Families of its sections, where these go with the parameters.</param>
    /// <returns>The body, or null when its section came out on the other side of a closed path.</returns>
    public GenericForm? Body(Body b, byte[]?[] own, int turn)
    {
        // What is closed is measured when it is made, and a cut has nothing to measure.
        bool solid = !b.Cut || b.Closed;
        GenericForm made;
        switch (b.Shape)
        {
            case "box" or "extrusion" or "blend":
                var (flat, way, from, to) = Base(b);
                double start = way * now.Of(from), end = way * now.Of(to);
                var bottom = now.Section(b, now.Of(b.From) - now.Of(from));
                if (b.Shape == "blend")
                {
                    made = Make.NewBlend(solid, One(now.End(b, now.Of(b.From) - now.Of(from))), One(bottom[0]), flat);
                    Tell(made, BuiltInParameter.BLEND_START_PARAM, from, way);
                    Tell(made, BuiltInParameter.BLEND_END_PARAM, to, way);
                    break;
                }
                // It begins at nought and goes to its ends one after the other, and is never of no thickness on the way.
                double first = new[] { end, 2 * end - start, 3 * end - 2 * start }.First(e => Math.Abs(e) > 1 && Math.Abs(e - start) > 1);
                made = Make.NewExtrusion(solid, All(bottom), flat, first.Ft());
                Tell(made, BuiltInParameter.EXTRUSION_START_PARAM, from, way);
                Tell(made, BuiltInParameter.EXTRUSION_END_PARAM, to, way);
                break;
            case "revolution":
                // Angles go by the right hand around the axis; Revit counts them towards the side its plane looks to.
                var (flat1, axis) = (PlaneOf(b), now.Axis(b));
                bool same = flat1.GetPlane().Normal.DotProduct(axis.Direction.CrossProduct(Facing.Axes[b.Axis!.Value.Upright ? b.On.U : b.On.V])) > 0;
                made = Make.NewRevolution(solid, All(now.Section(b)), flat1, axis, (same ? b.Turn.From : -b.Turn.To) * Math.PI / 180, (same ? b.Turn.To : -b.Turn.From) * Math.PI / 180);
                break;
            default:
                var sections = Sections(b, turn).Select((s, i) => own[i] is { } file ? doc.Application.Create.NewFamilySymbolProfile(Take($"{b.Name}, profile {i + 1}", file)) : (SweepProfile)doc.Application.Create.NewCurveLoopsProfile(All(now.Profile(s)))).ToList();
                made = b.Shape == "sweep" ? Make.NewSweep(solid, One(now.Path(b)), PlaneOf(b), sections[0], 0, ProfilePlaneLocation.Start) : Make.NewSweptBlend(solid, now.Path(b)[0], PlaneOf(b), sections[0], sections[1]);
                break;
        }
        if (b.Closed)
        {
            doc.Regenerate();
            if (turn < 3 && Weighed.Of([now.Make(b)]).Unlike(Weighed.Of(Bodies.Of(made))) is not null) { doc.Delete(made.Id); return null; }
            if (b.Cut) made.get_Parameter(BuiltInParameter.ELEMENT_IS_CUTTING).Set(1);
        }
        var note = new JsonObject { ["body"] = b.Name };
        if (own.Any(f => f is not null)) note["asked"] = b.Asked.DeepClone();
        Note.Write(made, note);
        return made;
    }

    static bool Walled(Expression e) => FamilyFrame.Walled(e);

    /// <summary>
    /// The plane a body is pulled from, which way it looks, and both ends counted from it. What goes with a face of the wall
    /// stands on that face, for no parameter knows where it is.
    /// </summary>
    (SketchPlane Flat, int Way, Expression From, Expression To) Base(Body b)
    {
        if (Walled(b.From) || Walled(b.To))
            foreach (var (_, place, reference) in frame.Planes.Where(p => p.Axis == b.On.N && Walled(p.Place)))
                if (((b.From - place).Tidy(), (b.To - place).Tidy()) is var (from, to) && !Walled(from) && !Walled(to))
                {
                    var flat = On(reference);
                    return (flat, Math.Sign(flat.GetPlane().Normal.DotProduct(Facing.Axes[b.On.N])), from, to);
                }
        var (plane, way) = frame.Flat(b.On);
        return (plane, way, b.From, b.To);
    }

    /// <summary>The plane something is drawn in: it goes with a reference plane when its place depends on parameters.</summary>
    SketchPlane PlaneOf(Body b) => Held(b) ? On(skeleton.At(b.On.N, b.From)!) : frame.Flat(b.On, now.Of(b.From)).Plane;
    bool Held(Body b) => (!b.From.Fixed || frame.Rides[b.On.N]) && skeleton.At(b.On.N, b.From) is not null;
    SketchPlane On(Reference held) => doc.GetElement(held) is ReferencePlane or Level ? SketchPlane.Create(doc, held.ElementId) : SketchPlane.Create(doc, held);

    /// <summary>Gives a number of an element, or the parameter it follows.</summary>
    public void Tell(Element e, BuiltInParameter which, Expression what, int way)
    {
        var p = e.get_Parameter(which);
        if (what.Fixed || Walled(what)) p.Set(way * now.Of(what).Ft());
        else doc.FamilyManager.AssociateElementParameterToFamilyParameter(p, parameters[parameters.Helper(way > 0 ? what : (-1 * what).Tidy())]);
    }

    /// <summary>Fixes a body that has been worked through to the planes.</summary>
    public void Fix(GenericForm made, Body b)
    {
        switch (made)
        {
            case Extrusion x:
                Fix(x.Sketch, b.Holes.Prepend(b.Section), b.On);
                // Through the wall from face to face: only planes know both ends.
                if (Base(b) is var (_, _, from, to) && (Walled(from) || Walled(to)))
                    foreach (var end in new[] { b.From, b.To }) Lock(b.On == Facing.Plan ? Facing.Front : Facing.Plan, b.On.N, end, EndFace(x, b.On.N, now.Of(end)));
                break;
            case Blend x: Fix(x.BottomSketch, [b.Section], b.On); Fix(x.TopSketch, [b.End!], b.On); break;
            case Revolution x:
                Fix(x.Sketch, b.Holes.Prepend(b.Section), b.On);
                if (b.Axis is var (at, upright) && moves[upright ? b.On.U : b.On.V]) Lock(b.On, upright ? b.On.U : b.On.V, at, x.Axis.GeometryCurve.Reference);
                break;
            case Sweep x: Fix(x.PathSketch, [new(b.Path, null, b.At)], b.On, b.Closed, false); break;
            case SweptBlend x: Fix(x.PathSketch, [new(b.Path, null, b.At)], b.On, false, false); break;
        }
        if (!b.Cut) Look(made, b.Looks);
    }

    Reference EndFace(Element e, int axis, double at) => Plan.Faces(e, true).OfType<PlanarFace>()
        .First(f => Math.Abs(f.FaceNormal.DotProduct(Facing.Axes[axis])) > 1 - 1e-9 && Math.Abs((f.Origin - frame.Zero()).DotProduct(Facing.Axes[axis]).Mm() - at) < 0.01).Reference;

    /// <summary>A hole through the wall the family is set in.</summary>
    /// <returns>The lines around it.</returns>
    public List<CurveElement> Open(Drawing d)
    {
        var hole = Make.NewOpening(frame.Wall!, One(now.Hole(d)));
        doc.Regenerate();
        var lines = LinesOf((Sketch)doc.GetElement(hole.SketchId));
        Fix(lines, [d], Facing.Front, true, true);
        return lines;
    }

    List<CurveElement> LinesOf(Sketch sketch) => sketch.GetAllElements().Select(doc.GetElement).OfType<CurveElement>().ToList();

    /// <summary>Fixes every line of a sketch to the planes of the places it was drawn at.</summary>
    void Fix(Sketch sketch, IEnumerable<Drawing> drawn, Facing on, bool closed = true, bool outline = true) => Fix(LinesOf(sketch), drawn, on, closed, outline);
    void Fix(List<CurveElement> lines, IEnumerable<Drawing> drawn, Facing on, bool closed, bool outline)
    {
        foreach (var d in drawn)
        {
            var grip = GripOf(d.Corners, on, closed, outline && d.Diameter is null);
            void Hold(Reference what, Corner c, bool byU, bool byV) { if (byU && grip.U) Lock(on, on.U, c.U, what); if (byV && grip.V) Lock(on, on.V, c.V, what); }
            if (d.Diameter is not null)
            {
                var round = lines.Where(l => l.GeometryCurve is Arc arc && Is(arc.Center, d.Corners[0], on) && Math.Abs(2 * arc.Radius.Mm() - now.Of(d.Diameter)) < 0.01).ToList();
                foreach (var half in round) Hold(half.CenterPointReference, d.Corners[0], true, true);
                if (!d.Diameter.Fixed && round.Count > 0) Label(Make.NewDiameterDimension(skeleton.ViewOf(on), round[0].GeometryCurve.Reference, round[0].GeometryCurve.Evaluate(0.3, true)), d.Diameter);
                continue;
            }
            foreach (var line in lines)
            {
                var ends = new[] { 0, 1 }.Select(i => d.Corners.FirstOrDefault(c => Is(line.GeometryCurve.GetEndPoint(i), c, on))).ToArray();
                if (ends is not [{ } a, { } b]) continue;
                bool level = line.GeometryCurve is Line && a.V.Key == b.V.Key, upright = line.GeometryCurve is Line && a.U.Key == b.U.Key;
                if (level || upright) Hold(line.GeometryCurve.Reference, a, upright, level);
                // The sides next to a straight one hold its ends, but an open line has nothing at its own.
                for (int i = 0; i < 2; i++)
                    if (!level && !upright) Hold(line.GeometryCurve.GetEndPointReference(i), ends[i]!, true, true);
                    else if (!closed && (ReferenceEquals(ends[i], d.Corners[0]) || ReferenceEquals(ends[i], d.Corners[^1]))) Hold(line.GeometryCurve.GetEndPointReference(i), ends[i]!, level, upright);
                if (line.GeometryCurve is not Arc || grip.Arcs.FirstOrDefault(s => s.From == a && s.To == b || s.From == b && s.To == a).Bend is not { } bend) continue;
                if (bend.Centre is var (u, v)) Hold(line.CenterPointReference, new(u, v), true, true);
                else Label(Make.NewRadialDimension(skeleton.ViewOf(on), line.GeometryCurve.Reference, line.GeometryCurve.Evaluate(0.3, true)), bend.Radius!);
            }
        }
    }

    bool Is(XYZ p, Corner c, Facing on)
    {
        var from = p - frame.Zero();
        return Math.Abs(from.DotProduct(Facing.Axes[on.U]).Mm() - now.Of(c.U)) < 0.01 && Math.Abs(from.DotProduct(Facing.Axes[on.V]).Mm() - now.Of(c.V)) < 0.01;
    }

    public View ViewOf(Facing on) => skeleton.ViewOf(on);
    public void Label(Dimension d, Expression size) => parameters.Hold(parameters.Helper(size), false, p => d.FamilyLabel = p);
    Reference PlaneAt(int axis, Expression place) => skeleton.At(axis, place) ?? throw new InvalidOperationException($"no plane at {place}");
    void Align(Facing on, int axis, Expression place, Reference what) => Make.NewAlignment(skeleton.ViewOf(on), PlaneAt(axis, place), what);
    void Lock(Facing on, int axis, Expression place, Reference what)
    {
        try { Align(on, axis, place, what); }
        catch (Autodesk.Revit.Exceptions.ArgumentException e)
        {
            string At(XYZ p) => $"{(p - frame.Zero()).DotProduct(Facing.Axes[axis]).Mm():0.####}";
            var plane = doc.GetElement(PlaneAt(axis, place)) as ReferencePlane;
            var ends = doc.GetElement(what) is CurveElement { GeometryCurve: { IsBound: true } c } ? $"{At(c.GetEndPoint(0))} and {At(c.GetEndPoint(1))}" : doc.GetElement(what)?.GetType().Name;
            throw new InvalidOperationException($"on {on.Name}, {"xyz"[axis]} = {place} = {now.Of(place):0.####}: the plane '{plane?.Name}' is at {(plane is null ? "?" : At(plane.GetPlane().Origin))}, what goes to it at {ends}: {e.Message.Split('\n')[0]}");
        }
    }

    public void Look(GenericForm made, Looks looks)
    {
        if (looks.Material is { } name)
        {
            if (parameters.Has(name)) doc.FamilyManager.AssociateElementParameterToFamilyParameter(made.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM), parameters[name]);
            else made.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM).Set(FamilyLooks.Material(doc, name).Id);
        }
        if (looks.Subcategory is { } sub) made.Subcategory = FamilyLooks.Subcategory(doc, sub);
        if (looks.Visible is { } when) doc.FamilyManager.AssociateElementParameterToFamilyParameter(made.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM), parameters[parameters.Helper(when, SpecTypeId.Boolean.YesNo)]);
        if (looks.Detail.Length > 0 || looks.Views.Length > 0) made.SetVisibility(FamilyLooks.Shown(looks, FamilyElementVisibilityType.Model));
    }

    /// <summary>A line that only shows on drawings, or a real one.</summary>
    public List<CurveElement> Line(FamilyLine l)
    {
        var flat = frame.Flat(l.On).Plane;
        var lines = now.Lines(l).Select(c => l.Model ? (CurveElement)Make.NewModelCurve(c, flat) : Make.NewSymbolicCurve(c, flat)).ToList();
        doc.Regenerate();
        Fix(lines, [l.Circle ?? new(l.Corners, null, l.At)], l.On, l.Closed, false);
        foreach (var line in lines)
        {
            if (l.Looks.Subcategory is { } name) line.LineStyle = FamilyLooks.Subcategory(doc, name).GetGraphicsStyle(GraphicsStyleType.Projection);
            if (l.Looks.Visible is { } when) doc.FamilyManager.AssociateElementParameterToFamilyParameter(line.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM), parameters[parameters.Helper(when, SpecTypeId.Boolean.YesNo)]);
            if (l.Looks.Detail.Length == 0 && l.Looks.Views.Length == 0) continue;
            var shown = FamilyLooks.Shown(l.Looks, l.Model ? FamilyElementVisibilityType.Model : FamilyElementVisibilityType.ViewSpecific);
            if (line is ModelCurve model) model.SetVisibility(shown); else ((SymbolicCurve)line).SetVisibility(shown);
        }
        return lines;
    }

    /// <summary>A place for a pipe, a duct or a wire. Its body is worked through and not cut yet.</summary>
    public ConnectorElement Connect(FamilyPort p, Element body)
    {
        var face = FamilyForms.Furthest(Plan.Solids(body, true), p.Axis, p.Way)?.Reference ?? throw p.NoFace();
        var made = p.For switch
        {
            "pipe" => ConnectorElement.CreatePipeConnector(doc, (PipeSystemType)p.System!, face),
            "duct" => ConnectorElement.CreateDuctConnector(doc, (DuctSystemType)p.System!, p.Diameter is null ? ConnectorProfileType.Rectangular : ConnectorProfileType.Round, face),
            "electric" => ConnectorElement.CreateElectricalConnector(doc, (ElectricalSystemType)p.System!, face),
            "conduit" => ConnectorElement.CreateConduitConnector(doc, face),
            _ => ConnectorElement.CreateCableTrayConnector(doc, face),
        };
        if (p.Diameter is not null) Size(made, p.Diameter, BuiltInParameter.CONNECTOR_DIAMETER, BuiltInParameter.CONNECTOR_RADIUS);
        if (p.Size is var (width, height)) { Size(made, width, BuiltInParameter.CONNECTOR_WIDTH); Size(made, height, BuiltInParameter.CONNECTOR_HEIGHT); }
        if (p.Flow is { } flow && (made.get_Parameter(BuiltInParameter.RBS_PIPE_FLOW_DIRECTION_PARAM) ?? made.get_Parameter(BuiltInParameter.RBS_DUCT_FLOW_DIRECTION_PARAM)) is { IsReadOnly: false } way)
            way.Set((int)(flow == "in" ? FlowDirectionType.In : flow == "out" ? FlowDirectionType.Out : FlowDirectionType.Bidirectional));
        if (p.Description is { } text) made.get_Parameter(BuiltInParameter.RBS_CONNECTOR_DESCRIPTION)?.Set(text);
        return made;
    }

    void Size(Element e, Expression size, params BuiltInParameter[] one)
    {
        // Some are told a diameter and some a radius.
        var which = one.First(p => e.get_Parameter(p) is { IsReadOnly: false });
        Tell(e, which, which == BuiltInParameter.CONNECTOR_RADIUS ? 0.5 * size : size, 1);
    }

    static CurveArrArray All(IEnumerable<CurveLoop> loops) { var all = new CurveArrArray(); foreach (var l in loops) all.Append(One(l)); return all; }
    static CurveArray One(IEnumerable<Curve> loop) { var one = new CurveArray(); foreach (var c in loop) one.Append(c); return one; }
}

/// <summary>Materials and visibility inside a family.</summary>
static class FamilyLooks
{
    /// <summary>A material of this name. When the family comes into a project that has one, the project keeps its own.</summary>
    public static Material Material(Document doc, string name) => new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => Work.Same(m.Name, name))
        ?? (Material)doc.GetElement(Autodesk.Revit.DB.Material.Create(doc, name));

    public static Category Subcategory(Document doc, string name)
    {
        var own = doc.OwnerFamily.FamilyCategory;
        return own.SubCategories.Cast<Category>().FirstOrDefault(c => Work.Same(c.Name, name)) ?? doc.Settings.Categories.NewSubcategory(own, name);
    }

    public static FamilyElementVisibility Shown(Looks looks, FamilyElementVisibilityType type)
    {
        bool At(string detail) => looks.Detail.Length == 0 || looks.Detail.Contains(detail);
        bool On(string view) => looks.Views.Length == 0 || looks.Views.Contains(view);
        var shown = new FamilyElementVisibility(type) { IsShownInCoarse = At("coarse"), IsShownInMedium = At("medium"), IsShownInFine = At("fine") };
        if (type == FamilyElementVisibilityType.Model) (shown.IsShownInTopBottom, shown.IsShownInPlanRCPCut, shown.IsShownInFrontBack, shown.IsShownInLeftRight) = (On("plan"), On("cut"), On("front"), On("side"));
        return shown;
    }
}
