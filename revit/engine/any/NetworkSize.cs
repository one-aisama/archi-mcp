using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Archi.Revit.Engine;

/// <summary>
/// Picks the size of every length from the row of its type: the smallest one that keeps the velocity and the loss within what
/// the caller says. No norm is written here.
/// </summary>
sealed class SizeNetwork : EditCommand
{
    public override string Name => "job.size_network";
    public override string Group => "ready jobs";
    public override string Title => "Size pipes and ducts by flow: the smallest size of the type at which velocity and loss per meter are not above the named ones. The flow comes from the model or is named. Transitions are placed too";
    public override string Synonyms => "duct diameter from the airflow, pipe diameter from the flow, "
        + "size pipe diameter, size duct section, pipe diameters by flow, duct sizes by flow, "
        + "air velocity in duct, water velocity in pipe, duct sizing, pipe sizing, size the ducts";
    public override Field[] Fields =>
    [
        new("system", Kind.Text, "System name: all its segments") { Optional = true },
        new("elements", Kind.List, "Or segments one by one")
        {
            Optional = true, Item = [One, new("flow_l_s", Kind.Number, "Segment flow, L/s, if the model has none or it is different") { Optional = true, Min = 0.001, Max = 1_000_000 }],
        },
        new("velocity_m_s", Kind.Number, "Maximum velocity, m/s") { Optional = true, Min = 0.01, Max = 100 },
        new("loss_pa_m", Kind.Number, "Maximum loss per meter, Pa/m, as Revit calculates it from the flow of its system") { Optional = true, Min = 0.01, Max = 100_000 },
        OverHand,
    ];

    /// <summary>One size a length may take, feet; the area is that of the stream, square feet.</summary>
    sealed record Size(double Width, double Height, double Diameter, double Area)
    {
        public JsonNode Told => Diameter > 0 ? JsonValue.Create(Wire.Tidy(Diameter.Mm())) : JsonValue.Create($"{Wire.Tidy(Width.Mm())}×{Wire.Tidy(Height.Mm())}");
    }

    sealed record Length(MEPCurve Run, double? Flow, string At);

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        if (a.Has("system") == a.Has("elements")) throw new Refusal("bad_args", "Exactly one of system and elements is needed", a.Where("system"));
        if (!a.Has("velocity_m_s") && !a.Has("loss_pa_m")) throw new Refusal("bad_args", "A rule is needed: velocity_m_s or loss_pa_m (the person asking gives the norms)", a.Where("velocity_m_s"));
        var lengths = Lengths(edit);
        double? fastest = a.Has("velocity_m_s") ? UnitUtils.ConvertToInternalUnits(a.Number("velocity_m_s"), UnitTypeId.MetersPerSecond) : null;
        double? loss = a.Has("loss_pa_m") ? a.Number("loss_pa_m") : null;

        // The flow of every length is read before anything changes: it does not depend on sizes, and a broken joint would lose it.
        var flows = lengths.ToDictionary(l => l.Run.Id, l => l.Flow is { } said ? UnitUtils.ConvertToInternalUnits(said, UnitTypeId.LitersPerSecond) : Flow(l.Run));
        var dry = lengths.Where(l => flows[l.Run.Id] <= 1e-9).ToList();
        if (dry.Count > 0)
            throw new Refusal("bad_args", $"Segments with no flow in the model ({dry.Count}): {string.Join(", ", dry.Take(10).Select(l => work.NameOf(l.Run)))}. Set it on the fixtures (element.set) or name flow_l_s for the segments", a.Where(a.Has("system") ? "system" : "elements"));
        var rows = lengths.ToDictionary(l => l.Run.Id, l => Row(doc, l.Run, a));
        var was = lengths.ToDictionary(l => l.Run.Id, l => Now(l.Run));
        var chosen = new Dictionary<ElementId, Size>();
        foreach (var l in lengths)
        {
            var id = l.Run.Id;
            var fits = rows[id].Where(s => fastest is not { } v || flows[id] / s.Area <= v * (1 + 1e-9)).OrderBy(s => s.Area).ToList();
            chosen[id] = fits.FirstOrDefault() ?? throw new Refusal("not_supported",
                $"'{work.Words(l.Run)}': even the largest size of the range gives a velocity of {Speed(flows[id], rows[id].MaxBy(s => s.Area)!):0.##} m/s", a.Where("velocity_m_s"));
        }

        var changed = lengths.Where(l => !Same(was[l.Run.Id], chosen[l.Run.Id])).Select(l => l.Run).ToList();
        var losses = new Dictionary<ElementId, double>();
        if (changed.Count > 0 || loss is not null)
        {
            Forgo(changed.Select(work.Look).ToList(), a, "Sizing will change");
            void Set()
            {
                foreach (var run in changed) Put(run, chosen[run.Id]);
                doc.Regenerate();
                if (loss is null) return;
                // Revit counts the loss from the flow of its own system, so each length is widened until the loss is within the limit.
                foreach (var l in lengths)
                {
                    var id = l.Run.Id;
                    var wider = rows[id].Where(s => s.Area > chosen[id].Area).OrderBy(s => s.Area).GetEnumerator();
                    while (true)
                    {
                        var lost = Loss(l.Run) ?? throw new Refusal("not_supported", $"Revit does not calculate the loss for '{work.Words(l.Run)}' (there is no flow in its system): size by velocity_m_s", a.Where("loss_pa_m"));
                        losses[id] = lost;
                        if (lost <= loss * (1 + 1e-9)) break;
                        if (!wider.MoveNext()) throw new Refusal("not_supported", $"'{work.Words(l.Run)}': even the largest size of the range gives a loss of {lost:0.##} Pa/m", a.Where("loss_pa_m"));
                        chosen[id] = wider.Current;
                        if (!changed.Contains(l.Run)) changed.Add(l.Run);
                        Put(l.Run, chosen[id]);
                        doc.Regenerate();
                    }
                }
            }
            edit.Do("Archi: sizing", () =>
            {
                // Revit resizes a length and leaves its fittings as they were: the joints are taken apart first and made anew.
                var told = changed.ToDictionary(r => r.Id, r => RunKind.Ends(r));
                Set();
                var joints = Joints(doc, changed);
                Forgo(joints.SelectMany(j => j.Fittings).Select(work.Look).ToList(), a, "Sizing will replace fittings, and that is");
                foreach (var run in changed) edit.Outcome.Own.Add(run.Id);
                // What is made anew at a joint stands in the phase of its length.
                foreach (var joint in joints)
                    work.Stage.As<object?>(joint.Ends[0].Owner, () =>
                    {
                        var had = NetworkConnect.Fittings(doc);
                        Remake(edit, joint, told);
                        NetworkConnect.AdoptNew(doc, had, (e, id) => edit.Adopt(work.Stage.Put(e), id));
                        return null;
                    })();
                foreach (var (id, ends) in told) RunKind.Keep((MEPCurve)doc.GetElement(id), ends.Start, ends.End);
            });
            foreach (var run in changed)
            {
                var (id, size) = (run.Id, chosen[run.Id]);
                edit.Prove(id, "size", now =>
                {
                    if (now is MEPCurve r && Same(Now(r), size)) return;
                    throw Mismatch("Segment size", a.At, size.Told, now is MEPCurve other ? Now(other).Told : null);
                });
            }
        }
        if (changed.Count == 0) edit.Outcome.Already = true;
        foreach (var l in lengths)
        {
            var id = l.Run.Id;
            var row = new JsonObject
            {
                ["id"] = work.NameOf(l.Run), ["was"] = was[id].Told, ["now"] = chosen[id].Told, ["already"] = !changed.Contains(l.Run),
                ["flow_l_s"] = Wire.Tidy(UnitUtils.ConvertFromInternalUnits(flows[id], UnitTypeId.LitersPerSecond)), ["velocity_m_s"] = Math.Round(Speed(flows[id], chosen[id]), 3),
            };
            if (losses.TryGetValue(id, out var lost)) row["loss_pa_m"] = Math.Round(lost, 3);
            edit.Row(row);
        }
    }

    static double Speed(double flow, Size size) => UnitUtils.ConvertFromInternalUnits(flow / size.Area, UnitTypeId.MetersPerSecond);

    static List<Length> Lengths(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        static bool Sized(Element e) => e is Pipe or Duct;
        if (a.Has("elements"))
        {
            var listed = a.List("elements").Select(x => new Length(Any(edit, x) is var e && Sized(e) ? (MEPCurve)e : throw new Refusal("bad_args", "Only pipes and ducts are sized", x.Where("element")),
                x.Has("flow_l_s") ? x.Number("flow_l_s") : null, x.At)).DistinctBy(l => l.Run.Id).ToList();
            return listed.Count > 0 ? listed : throw new Refusal("bad_args", "No segment is named", a.Where("elements"));
        }
        var name = a.Text("system");
        var systems = new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>().Where(s => Work.Same(s.Name, name)).Select(s => s.Id).ToHashSet();
        if (systems.Count == 0) throw new Refusal("not_found", $"System '{name}' does not exist", a.Where("system"));
        var all = new FilteredElementCollector(doc).OfClass(typeof(MEPCurve)).Cast<MEPCurve>().Where(r => Sized(r) && r.MEPSystem is { } s && systems.Contains(s.Id)).OrderBy(r => r.Id.Value).Select(r => new Length(r, null, a.At)).ToList();
        return all.Count > 0 ? all : throw new Refusal("not_supported", $"System '{name}' has no pipes or ducts", a.Where("system"));
    }

    static double Flow(MEPCurve run) => run.get_Parameter(run is Pipe ? BuiltInParameter.RBS_PIPE_FLOW_PARAM : BuiltInParameter.RBS_DUCT_FLOW_PARAM)?.AsDouble() ?? 0;

    static double? Loss(MEPCurve run) => run.get_Parameter(run is Pipe ? BuiltInParameter.RBS_PIPE_FRICTION_PARAM : BuiltInParameter.RBS_FRICTION) is { HasValue: true } p && p.AsDouble() > 0
        ? UnitUtils.ConvertFromInternalUnits(p.AsDouble(), UnitTypeId.PascalsPerMeter) : null;

    static Size Round(double nominal, double inner) => new(0, 0, nominal, Math.PI * inner * inner / 4);
    static Size Box(double width, double height, bool oval) => new(width, height, 0, oval ? Math.PI * Math.Pow(Math.Min(width, height), 2) / 4 + Math.Abs(width - height) * Math.Min(width, height) : width * height);

    /// <summary>The sizes the type offers. A flat duct keeps its height and takes its width from the row.</summary>
    static List<Size> Row(Document doc, MEPCurve run, Args a)
    {
        if (run is Pipe pipe)
        {
            var rules = pipe.PipeType.RoutingPreferenceManager;
            // The first segment of the type is the one its sizes come from.
            var segment = rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments) > 0 ? doc.GetElement(rules.GetRule(RoutingPreferenceRuleGroupType.Segments, 0).MEPPartId) as Segment : null;
            var sizes = segment?.GetSizes().Where(s => s.UsedInSizing).Select(s => Round(s.NominalDiameter, s.InnerDiameter)).ToList();
            return sizes is { Count: > 0 } ? sizes : throw new Refusal("not_supported", $"Type '{pipe.PipeType.Name}' has no diameter range (network.sizes)", a.At);
        }
        var duct = (Duct)run;
        var shape = duct.DuctType.Shape;
        var wanted = shape == ConnectorProfileType.Round ? DuctShape.Round : shape == ConnectorProfileType.Oval ? DuctShape.Oval : DuctShape.Rectangular;
        var row = new List<double>();
        foreach (var pair in DuctSizeSettings.GetDuctSizeSettings(doc))
            if (pair.Key == wanted)
                row.AddRange(pair.Value.Where(s => s.UsedInSizing).Select(s => s.NominalDiameter));
        if (row.Count == 0) throw new Refusal("not_supported", "The project has no range of duct sizes for this section", a.At);
        if (shape == ConnectorProfileType.Round) return row.Select(d => Round(d, d)).ToList();
        var height = duct.Height;
        return row.Where(w => shape != ConnectorProfileType.Oval || w >= height).Select(w => Box(w, height, shape == ConnectorProfileType.Oval)).ToList();
    }

    static Size Now(MEPCurve run)
    {
        if (run is Pipe pipe)
        {
            var nominal = run.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble();
            return Round(nominal, pipe.get_Parameter(BuiltInParameter.RBS_PIPE_INNER_DIAM_PARAM).AsDouble());
        }
        var duct = (Duct)run;
        return duct.DuctType.Shape == ConnectorProfileType.Round ? Round(duct.Diameter, duct.Diameter) : Box(duct.Width, duct.Height, duct.DuctType.Shape == ConnectorProfileType.Oval);
    }

    static bool Same(Size a, Size b) => Math.Abs((a.Diameter - b.Diameter).Mm()) <= Sheet.LengthTolerance && Math.Abs((a.Width - b.Width).Mm()) <= Sheet.LengthTolerance && Math.Abs((a.Height - b.Height).Mm()) <= Sheet.LengthTolerance;

    static void Put(MEPCurve run, Size size)
    {
        if (run is Pipe) run.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(size.Diameter);
        else if (size.Diameter > 0) run.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM).Set(size.Diameter);
        else run.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM).Set(size.Width);
    }

    /// <summary>Ends of lengths that hang together through fittings, or straight, with a device among them when there is one.</summary>
    sealed record Joint(List<Connector> Ends, List<FamilyInstance> Fittings, Connector? Device, MEPCurve? Main);

    static IEnumerable<Connector> Next(Connector port) => port.AllRefs.Cast<Connector>().Where(c => c.ConnectorType != ConnectorType.Logical && c.Owner.Id != port.Owner.Id && c.Owner is MEPCurve or FamilyInstance);

    static bool IsFitting(Element e) => e is FamilyInstance { MEPModel: MechanicalFitting };

    /// <summary>The joints at the ends of these lengths that a change of size spoils.</summary>
    static List<Joint> Joints(Document doc, List<MEPCurve> runs)
    {
        var (joints, seen) = (new List<Joint>(), new HashSet<(ElementId, int)>());
        foreach (var run in runs)
            foreach (var port in Ports.Of(run).Where(c => c.ConnectorType == ConnectorType.End && c.IsConnected).ToList())
            {
                if (seen.Contains((run.Id, port.Id))) continue;
                var joint = new Joint([port], [], null, null);
                seen.Add((run.Id, port.Id));
                var queue = new Queue<Connector>([port]);
                while (queue.Count > 0)
                    foreach (var other in Next(queue.Dequeue()).ToList())
                    {
                        if (other.Owner is MEPCurve line)
                        {
                            if (other.ConnectorType != ConnectorType.End) joint = joint with { Main = line };
                            else if (seen.Add((line.Id, other.Id))) joint.Ends.Add(other);
                        }
                        else if (IsFitting(other.Owner))
                        {
                            var fitting = (FamilyInstance)other.Owner;
                            if (joint.Fittings.Any(f => f.Id == fitting.Id)) continue;
                            joint.Fittings.Add(fitting);
                            foreach (var c in Ports.Of(fitting)) queue.Enqueue(c);
                        }
                        else joint = joint with { Device = other };
                    }
                // A device of the same size joined straight stays as it is.
                if (joint.Fittings.Count == 0 && joint.Ends.Count == 1 && (joint.Device is null || Ports.Size(joint.Device) == Ports.Size(port))) continue;
                if (joint.Fittings.Count == 0 && joint.Ends.Count > 1 && joint.Ends.Select(Ports.Size).Distinct().Count() == 1) continue;
                joints.Add(joint);
            }
        return joints;
    }

    void Remake(Edit edit, Joint joint, Dictionary<ElementId, (XYZ Start, XYZ End)> told)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        var runs = joint.Ends.Select(c => (Run: (MEPCurve)c.Owner, At: RunKind.PortAt((MEPCurve)c.Owner, 0).Id == c.Id ? 0 : 1)).ToList();
        foreach (var (run, _) in runs)
            if (!told.ContainsKey(run.Id)) told[run.Id] = RunKind.Ends(run);
        XYZ Raw((MEPCurve Run, int At) end) => ((LocationCurve)end.Run.Location).Curve.GetEndPoint(end.At);
        var name = string.Join(", ", runs.Select(r => edit.Work.NameOf(r.Run)));
        var corners = joint.Fittings.Where(f => f.MEPModel is MechanicalFitting { PartType: PartType.Elbow or PartType.Tee or PartType.Cross }).ToList();
        if (corners.Count > 1 || joint.Device is not null && runs.Count > 1)
            throw new Refusal("not_supported", $"The joint at segments {name} is compound (several elbows and tees, or a fixture inside): Archi does not undertake to change its size itself", a.At);
        XYZ point;
        if (joint.Main is { } main)
        {
            var axis = (Line)((LocationCurve)main.Location).Curve;
            var raw = Raw(runs[0]);
            point = axis.Origin + axis.Direction * (raw - axis.Origin).DotProduct(axis.Direction);
        }
        else if (joint.Device is { } device) point = device.Origin;
        else if (corners.Count == 1) point = ((LocationPoint)corners[0].Location).Point;
        else point = (Raw(runs[0]) + Raw(runs[^1])) / 2;

        if (joint.Fittings.Count > 0)
        {
            foreach (var f in joint.Fittings) edit.Outcome.Gone.Add(f.Id);
            doc.Delete(joint.Fittings.Select(f => f.Id).ToList());
        }
        else
            foreach (var (one, i) in joint.Ends.Select((c, i) => (c, i)))
                foreach (var other in Next(one).ToList()) one.DisconnectFrom(other);
        doc.Regenerate();
        var ends = new List<NetworkConnect.End>();
        foreach (var (run, at) in runs)
        {
            var axis = (Line)((LocationCurve)run.Location).Curve;
            var (p, far) = (at == 0 ? (point, axis.GetEndPoint(1)) : (point, axis.GetEndPoint(0)));
            // A branch keeps to its own line up to the main, so only its length changes.
            ((LocationCurve)run.Location).Curve = at == 0 ? Line.CreateBound(p, far) : Line.CreateBound(far, p);
            told[run.Id] = at == 0 ? (point, told[run.Id].End) : (told[run.Id].Start, point);
            ends.Add(new(run, at, p, far));
        }
        doc.Regenerate();
        try
        {
            if (joint.Main is { } tapped) doc.Create.NewTakeoffFitting(ends[0].Port, tapped);
            else if (joint.Device is { } plug)
            {
                if (Ports.Size(plug) == Ports.Size(ends[0].Port)) ends[0].Port.ConnectTo(plug);
                else doc.Create.NewTransitionFitting(ends[0].Port, plug);
            }
            else NetworkConnect.Join(doc, ends, a.At);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException x)
        {
            throw new Refusal("not_supported", $"The joint at segments {name} cannot be assembled with the new sizes: the type settings lack a fitting or the segments are short. {x.Message.Split('\r')[0]}", a.At);
        }
        doc.Regenerate();
    }
}
