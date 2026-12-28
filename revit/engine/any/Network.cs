using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>Joins lengths that meet: the fitting follows from how they meet and comes from the settings of the type.</summary>
sealed class NetworkConnect : EditCommand
{
    public override string Name => "network.connect";
    public override string Group => "MEP systems";
    public override string Title => "Connect segments everywhere they meet: ends with an elbow, transition, coupling, tee or cross; the end of one with the middle of another with a tee or a tap; "
        + "a segment with a fixture at its connector";
    public override string Synonyms => "connect pipes, connect ducts, tee, elbow, tap, coupling, "
        + "connect ends, pipe fittings, reconnect, disconnect pipes, "
        + "connect whole run, elbows at all corners";
    public override Field[] Fields => [Many with { Title = "Segments: two or more, or one segment and a fixture" }, OverHand];

    /// <summary>One end of a run at the joint, and its other end.</summary>
    internal sealed record End(MEPCurve Run, int At, XYZ Point, XYZ Far)
    {
        public Connector Port => RunKind.PortAt(Run, At);
        public XYZ Away => (Far - Point).Normalize();
    }

    /// <summary>One place where runs meet: by their ends, or one by its end in the middle of another.</summary>
    sealed record Joint(List<End> Ends, MEPCurve? Main)
    {
        public XYZ Point => Ends[0].Point;
        public bool Done => Main is null ? Ends.All(e => e.Port.IsConnected) && Ends.Skip(1).All(e => Joined(Ends[0].Port, e.Port))
            : Ends[0].Port.IsConnected && Ends[0].Port.AllRefs.Cast<Connector>().Any(c => c.Owner is FamilyInstance);
        public string Words(Work work) => string.Join(" and ", Ends.Select(e => e.Run).Append(Main).OfType<MEPCurve>().Select(r => $"'{work.Words(r)}'"));
    }

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        var named = a.List("elements").Select(x => Any(edit, x)).ToList();
        if (named.Count == 2 && named.OfType<FamilyInstance>().FirstOrDefault() is { } device && named.OfType<MEPCurve>().FirstOrDefault() is { } length)
        {
            Plug(edit, device, length);
            return;
        }
        var runs = named.Select((e, i) => e as MEPCurve ?? throw new Refusal("bad_args", "Segments of pipes, ducts, cable trays and conduits are connected (or one segment with a fixture)", $"{a.Where("elements")}[{i}]")).DistinctBy(r => r.Id).ToList();
        if (runs.Count < 2) throw new Refusal("bad_args", "At least two different segments must be named", a.Where("elements"));
        if (runs.Select(r => r.Category.Id).Distinct().Count() > 1) throw new Refusal("bad_args", "Segments of different kinds are not connected: pipe to pipe, duct to duct", a.Where("elements"));
        var joints = Meet(work, runs, a).Where(j => !j.Done).ToList();
        if (joints.Count == 0)
        {
            edit.Outcome.Already = true;
            return;
        }
        foreach (var joint in joints)
            if (joint.Ends.FirstOrDefault(e => e.Port.IsConnected) is { } busy) throw new Refusal("exists_different", $"The end of '{work.Words(busy.Run)}' is already connected to something else", a.Where("elements"));
        var touched = joints.SelectMany(j => j.Ends.Select(e => e.Run).Append(j.Main)).OfType<MEPCurve>().DistinctBy(r => r.Id).ToList();
        Forgo(touched.Select(work.Look).ToList(), a, "Connecting will change");

        // Revit goes through the whole system at the end of every change, so all joints are made in one.
        edit.Do("Archi: connection", () =>
        {
            foreach (var run in touched) edit.Outcome.Own.Add(run.Id);
            var before = touched.ToDictionary(r => r.Id, RunKind.Ends);
            var (had, made) = (Fittings(edit.Doc), new List<(FamilyInstance Fitting, Joint At)>());
            foreach (var joint in joints.Where(j => j.Main is null)) Made(joint, () => Join(edit.Doc, joint.Ends, a.Where("elements")));
            foreach (var run in touched) RunKind.Keep(run, before[run.Id].Start, before[run.Id].End);
            foreach (var joint in joints.Where(j => j.Main is not null))
            {
                edit.Doc.Regenerate();
                Made(joint, () => Branch(edit, joint.Ends[0], RunKind.PieceAt(joint.Main!, joint.Point)));
                RunKind.Keep(joint.Ends[0].Run, before[joint.Ends[0].Run.Id].Start, before[joint.Ends[0].Run.Id].End);
            }
            AdoptNew(edit.Doc, had, (e, id) => edit.Adopt(work.Stage.Put(e), id));
            foreach (var (fitting, at) in made)
                edit.Row(new JsonObject { ["uid"] = fitting.UniqueId, ["fitting"] = $"{fitting.Symbol.FamilyName} : {fitting.Name}", ["between"] = new JsonArray(at.Ends.Select(e => e.Run).Append(at.Main).OfType<MEPCurve>().Select(r => (JsonNode)work.NameOf(r)).ToArray()) });

            void Made(Joint joint, Func<FamilyInstance?> make)
            {
                try { if (make() is { } fitting) made.Add((fitting, joint)); }
                // For a cable tray Revit fails with a plain NullReferenceException where a fitting is missing.
                catch (Exception x) when (x is Autodesk.Revit.Exceptions.ApplicationException or NullReferenceException)
                {
                    var angle = joint.Ends.Count == 2 ? $" at an angle of {180 - joint.Ends[0].Away.AngleTo(joint.Ends[1].Away) * 180 / Math.PI:0.#}°" : "";
                    var why = x is NullReferenceException ? "The cable tray or conduit type has no such fitting: take a type 'with fittings' or set the fitting in its properties" : x.Message.Split('\r')[0];
                    throw new Refusal("not_supported", $"Revit did not connect segments {joint.Words(work)}{angle}: the type settings have no suitable fitting or the segments are too short. {why}", a.Where("elements"));
                }
            }
        });
        foreach (var end in joints.SelectMany(j => j.Ends))
        {
            var where = end.Point;
            edit.Prove(end.Run.Id, $"connection at point {Plan.Point(where).ToJsonString()}", now =>
            {
                if (now is MEPCurve run && run.ConnectorManager.Connectors.Cast<Connector>().Where(c => c.ConnectorType == ConnectorType.End).MinBy(c => c.Origin.DistanceTo(where)) is { IsConnected: true }) return;
                throw Mismatch("Segment connection", a.Where("elements"), "connected", "open end");
            });
        }
    }

    /// <summary>The end of a run onto the connector of a device that it has reached.</summary>
    void Plug(Edit edit, FamilyInstance device, MEPCurve run)
    {
        var (a, work) = (edit.Args, edit.Work);
        var domain = Ports.Of(run).First().Domain;
        var (end, port, apart) = (from at in new[] { 0, 1 }
                                  from p in Ports.Of(device).Where(p => p.Domain == domain)
                                  let at_ = RunKind.PortAt(run, at)
                                  select (end: at_, port: p, apart: p.Origin.DistanceTo(at_.Origin).Mm())).OrderBy(x => x.apart).FirstOrDefault();
        if (port is null) throw new Refusal("not_supported", $"'{work.Words(device)}' has no connector for this kind of system", a.Where("elements"));
        if (end.IsConnectedTo(port)) { edit.Outcome.Already = true; return; }
        if (apart > Sheet.LengthTolerance) throw new Refusal("bad_args", $"The segment end falls short of the connector by {apart:0} mm: run it up to it (network.tie or network.ports)", a.Where("elements"));
        if (end.IsConnected || port.IsConnected) throw new Refusal("exists_different", "The segment end or the fixture connector is already occupied", a.Where("elements"));
        Forgo([work.Look(run)], a, "Connecting will change");
        var (start, finish) = RunKind.Ends(run);
        edit.Do("Archi: connection to fixture", () =>
        {
            edit.Outcome.Own.Add(run.Id);
            try
            {
                if (Ports.Size(end) == Ports.Size(port)) end.ConnectTo(port);
                else edit.Adopt(work.Stage.Put(edit.Doc.Create.NewTransitionFitting(end, port)));
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException x) { throw new Refusal("not_supported", $"Revit did not connect segment {Ports.Size(end)} to connector {Ports.Size(port)}: {x.Message.Split('\r')[0]}", a.Where("elements")); }
            RunKind.Keep(run, start, finish);
        });
        var id = run.Id;
        edit.Prove(id, "join", now =>
        {
            if (now is MEPCurve r && r.ConnectorManager.Connectors.Cast<Connector>().Any(c => c.IsConnected)) return;
            throw Mismatch("Connection to fixture", a.Where("elements"), "connected", "open end");
        });
    }

    internal static HashSet<ElementId> Fittings(Document doc) => new FilteredElementCollector(doc).WhereElementIsNotElementType()
        .WherePasses(new ElementMulticategoryFilter(new[] { BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_CableTrayFitting, BuiltInCategory.OST_ConduitFitting }))
        .ToElementIds().ToHashSet();

    /// <summary>Revit may add fittings of its own beside the asked one, such as a transition at a tee: they are our work too.</summary>
    internal static void AdoptNew(Document doc, HashSet<ElementId> had, Action<Element, string?> adopt)
    {
        doc.Regenerate();
        foreach (var id in Fittings(doc))
            if (!had.Contains(id)) adopt(doc.GetElement(id), null);
    }

    static bool Joined(Connector a, Connector b) => a.IsConnectedTo(b) || a.AllRefs.Cast<Connector>().Any(r => r.Owner is FamilyInstance f && b.AllRefs.Cast<Connector>().Any(s => s.Owner.Id == f.Id));

    /// <summary>All the places where the runs meet. A run that has been cut since is all of its pieces.</summary>
    static List<Joint> Meet(Work work, List<MEPCurve> runs, Args a)
    {
        var pieces = runs.SelectMany(run => RunKind.Pieces(run).Select(p => (Piece: p, Of: run))).DistinctBy(p => p.Piece.Id).ToList();
        var ends = pieces.SelectMany(p => RunKind.Ends(p.Piece) is var (s, e) ? new[] { new End(p.Piece, 0, s, e), new End(p.Piece, 1, e, s) } : []).ToList();
        var joints = new List<Joint>();
        // In the order they are named, so that the first two of a straight joint are the first two of the request.
        for (var rest = ends; rest.Count > 0;)
        {
            var here = rest.Where(e => e.Point.DistanceTo(rest[0].Point).Mm() <= Sheet.LengthTolerance).ToList();
            rest = rest.Except(here).ToList();
            if (here.Count > 4) throw new Refusal("not_supported", $"Ends meeting at one point: {here.Count}: a fitting can have two, three or four", a.Where("elements"));
            if (here.Count > 1) joints.Add(new(here, null));
            else if (pieces.FirstOrDefault(p => p.Piece.Id != here[0].Run.Id && Within(p.Piece, here[0].Point)) is { Piece: { } main }) joints.Add(new(here, main));
        }
        var met = joints.SelectMany(j => j.Ends.Select(e => e.Run).Append(j.Main)).OfType<MEPCurve>().Select(r => r.Id).ToHashSet();
        if (runs.FirstOrDefault(r => !pieces.Any(p => p.Of.Id == r.Id && met.Contains(p.Piece.Id))) is { } alone)
            throw new Refusal("bad_args", $"The segments do not meet: '{work.Words(alone)}' reaches none of the named ones. Ends at one point, or the end of one on the axis of another, are needed (the heights must match too)", a.Where("elements"));
        return joints;

        static bool Within(MEPCurve run, XYZ point) => RunKind.Ends(run) is var (from, to) && point.DistanceTo(from).Mm() > 1 && point.DistanceTo(to).Mm() > 1
            && Line.CreateBound(from, to).Distance(point).Mm() <= Sheet.LengthTolerance;
    }

    internal static FamilyInstance? Join(Document doc, List<End> ends, string at)
    {
        var make = doc.Create;
        if (ends.Count > 2)
        {
            // The two that go on straight are the main of the branch.
            var (i, j) = (from x in Enumerable.Range(0, ends.Count) from y in Enumerable.Range(x + 1, ends.Count - x - 1) select (x, y)).MinBy(p => ends[p.x].Away.DotProduct(ends[p.y].Away));
            var rest = ends.Where((_, k) => k != i && k != j).Select(e => e.Port).ToList();
            return ends.Count == 3 ? make.NewTeeFitting(ends[i].Port, ends[j].Port, rest[0]) : make.NewCrossFitting(ends[i].Port, ends[j].Port, rest[0], rest[1]);
        }
        var (a, b) = (ends[0].Port, ends[1].Port);
        var turn = ends[0].Away.DotProduct(ends[1].Away);
        if (turn > -0.999999) return turn > 0.999999 ? throw new Refusal("bad_args", "The segments lie on top of each other", at) : make.NewElbowFitting(a, b);
        var same = a.Shape == b.Shape && (a.Shape == ConnectorProfileType.Round ? Math.Abs(a.Radius - b.Radius) < 1e-6 : Math.Abs(a.Width - b.Width) < 1e-6 && Math.Abs(a.Height - b.Height) < 1e-6);
        if (!same) return make.NewTransitionFitting(a, b);
        if (Rules(ends[0].Run)?.GetNumberOfRules(RoutingPreferenceRuleGroupType.Unions) > 0) return make.NewUnionFitting(a, b);
        a.ConnectTo(b);
        return null;
    }

    static RoutingPreferenceManager? Rules(MEPCurve run) => run.Document.GetElement(run.GetTypeId()) is PipeType or DuctType ? ((MEPCurveType)run.Document.GetElement(run.GetTypeId())).RoutingPreferenceManager : null;

    /// <summary>A branch into the middle of a run: a tap, or the run is broken in two and a tee goes between.</summary>
    static FamilyInstance Branch(Edit edit, End branch, MEPCurve main)
    {
        var doc = edit.Doc;
        if (Rules(main)?.PreferredJunctionType == PreferredJunctionType.Tap) return doc.Create.NewTakeoffFitting(branch.Port, main);
        var ((from, to), whole) = (RunKind.Ends(main), RunKind.Whole(edit.Work, main));
        var id = main switch
        {
            Pipe => PlumbingUtils.BreakCurve(doc, main.Id, branch.Point),
            Duct => MechanicalUtils.BreakCurve(doc, main.Id, branch.Point),
            _ => throw new Refusal("not_supported", "Revit lets programs cut in a tee only in a pipe or duct: run the cable tray or conduit as two segments", edit.Args.Where("elements")),
        };
        var piece = (MEPCurve)doc.GetElement(id);
        doc.Regenerate();
        var halves = new[] { main, piece }.Select(run =>
        {
            var axis = ((LocationCurve)run.Location).Curve;
            var at = axis.GetEndPoint(0).DistanceTo(branch.Point) < axis.GetEndPoint(1).DistanceTo(branch.Point) ? 0 : 1;
            var far = axis.GetEndPoint(1 - at);
            far = far.DistanceTo(from) < far.DistanceTo(to) ? from : to;
            return new End(run, at, branch.Point, far);
        }).ToArray();
        var fitting = doc.Create.NewTeeFitting(halves[0].Port, halves[1].Port, branch.Port);
        foreach (var half in halves) RunKind.Keep(half.Run, half.At == 0 ? half.Point : half.Far, half.At == 0 ? half.Far : half.Point, whole: whole);
        edit.Outcome.Own.Add(main.Id);
        edit.Adopt(piece, RunKind.NextId(edit.Work, main, whole));
        foreach (var coat in BrokenRunCommand.Coat(doc, main, piece)) edit.Adopt(coat);
        return fitting;
    }
}

/// <summary>Closes the open ends of a pipe with the cap its type names.</summary>
sealed class NetworkCap : EditCommand
{
    public override string Name => "network.cap";
    public override string Group => "MEP systems";
    public override string Title => "Place caps on open pipe ends — the fitting is taken from the settings of its type";
    public override string Synonyms => "cap pipe";
    public override Field[] Fields => [One, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var pipe = Any(edit, a) as Pipe ?? throw new Refusal("not_supported", "Revit lets programs place a cap only on a pipe: on a duct place it with the button or as a family (component)", a.Where("element"));
        List<Connector> Open() => pipe.ConnectorManager.Connectors.Cast<Connector>().Where(c => c.ConnectorType == ConnectorType.End && !c.IsConnected).ToList();
        if (Open().Count == 0)
        {
            edit.Outcome.Already = true;
            return;
        }
        var rules = pipe.PipeType.RoutingPreferenceManager;
        if (rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Caps) == 0) throw new Refusal("not_supported", $"The settings of type '{pipe.PipeType.Name}' have no cap", a.Where("element"));
        var cap = (FamilySymbol)doc.GetElement(rules.GetRule(RoutingPreferenceRuleGroupType.Caps, 0).MEPPartId);
        Forgo([work.Look(pipe)], a, "The caps will change");
        var (start, end) = RunKind.Ends(pipe);
        edit.Do("Archi: caps", () =>
        {
            if (!cap.IsActive) cap.Activate();
            var before = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeFitting).WhereElementIsNotElementType().ToElementIds().ToHashSet();
            PlumbingUtils.PlaceCapOnOpenEnds(doc, pipe.Id, cap.Id);
            doc.Regenerate();
            RunKind.Keep(pipe, start, end);
            edit.Outcome.Own.Add(pipe.Id);
            foreach (var fitting in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeFitting).WhereElementIsNotElementType().Where(f => !before.Contains(f.Id)).ToList()) edit.Adopt(work.Stage.Put(fitting));
        });
        edit.Prove(pipe.Id, "caps", now =>
        {
            if (now is Pipe run && run.ConnectorManager.Connectors.Cast<Connector>().Where(c => c.ConnectorType == ConnectorType.End).All(c => c.IsConnected)) return;
            throw Mismatch("Caps", a.Where("element"), "ends are closed", "there is an open end");
        });
    }
}
