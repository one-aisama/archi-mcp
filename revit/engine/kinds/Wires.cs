using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Sheath = Autodesk.Revit.DB.Electrical.Wire;

namespace Archi.Revit.Engine;

/// <summary>The line of a wire on a plan: between the devices, or from a device towards its panel.</summary>
sealed class WireKind : ElementKind
{
    public override string Name => "wire";
    public override string Group => "electrical";
    public override string Title => "wire on a plan: between devices or from a device toward the panel (Revit draws a free end as an arrow)";
    public override string Synonyms => "wiring, cable on plan";
    public override bool Is(Element e) => e is Sheath;
    public override Field[] Fields =>
    [
        Field.Ref<ViewPlan>("view", "Floor or ceiling plan", v => v is ViewPlan { IsTemplate: false }),
        new("shape", Kind.Choice, "arc: an arc; chamfer: straight segments") { Options = ["arc", "chamfer"], Optional = true, Otherwise = "arc" },
        Field.Ref<FamilyInstance>("from", "Device at the start") with { Optional = true, Computed = true },
        Field.Ref<FamilyInstance>("to", "Device at the end; not given: the end is free") with { Optional = true, Computed = true },
        new("points_mm", Kind.List, "Points between the ends in order (for a free end, that end too). An arc needs one middle point, without it one is taken to the side of the straight line")
            { Item = [Field.Numbers("point_mm", 2, "[x, y] on the plan, mm")], Optional = true, Computed = true },
        Field.Ref<WireType>("type", "Wire type") with { Optional = true, Computed = true },
        new("hot", Kind.Number, "Number of hot conductors") { Whole = true, Min = 0, Max = 100, Optional = true, Computed = true },
        new("neutral", Kind.Number, "Number of neutral conductors") { Whole = true, Min = 0, Max = 100, Optional = true, Computed = true },
        new("ground", Kind.Number, "Number of ground conductors") { Whole = true, Min = 0, Max = 100, Optional = true, Computed = true },
    ];

    /// <summary>The connector of a device a wire goes to: the power one, else the first electrical.</summary>
    public static Connector Socket(Work work, FamilyInstance device, string at)
    {
        var all = device.MEPModel?.ConnectorManager?.Connectors.Cast<Connector>().Where(c => c.Domain == Domain.DomainElectrical).ToList() ?? [];
        return all.OrderByDescending(c => c.ElectricalSystemType is ElectricalSystemType.PowerCircuit or ElectricalSystemType.PowerBalanced or ElectricalSystemType.PowerUnBalanced)
            .FirstOrDefault() ?? throw new Refusal("not_supported", $"'{work.Words(device)}' has no electrical connector", at);
    }

    static List<XYZ> Vertices(Sheath w) => Enumerable.Range(0, w.NumberOfVertices).Select(w.GetVertex).ToList();

    static bool Above(XYZ a, XYZ b) => new XYZ(a.X - b.X, a.Y - b.Y, 0).GetLength().Mm() <= Sheet.LengthTolerance;

    /// <summary>Which device each end stands on: a connector of the wire is told apart by the vertex it is at.</summary>
    public static (FamilyInstance? From, FamilyInstance? To) Ends(Sheath w)
    {
        var (from, to) = ((FamilyInstance?)null, (FamilyInstance?)null);
        var points = Vertices(w);
        foreach (Connector c in w.ConnectorManager.Connectors)
        {
            var device = c.AllRefs.Cast<Connector>().Select(r => r.Owner).OfType<FamilyInstance>().FirstOrDefault();
            if (device is null) continue;
            if (Above(c.Origin, points[0])) from = device;
            else to = device;
        }
        return (from, to);
    }

    public override JsonObject Read(Work work, Element e)
    {
        var w = (Sheath)e;
        var (from, to) = Ends(w);
        var points = Vertices(w);
        var between = points.Skip(from is null ? 0 : 1).SkipLast(to is null ? 0 : 1);
        return new()
        {
            ["view"] = work.Doc.GetElement(w.OwnerViewId)?.UniqueId, ["shape"] = w.WiringType == WiringType.Arc ? "arc" : "chamfer",
            ["from"] = from?.UniqueId, ["to"] = to?.UniqueId,
            ["points_mm"] = new JsonArray(between.Select(p => (JsonNode)new JsonObject { ["point_mm"] = Plan.Point(p) }).ToArray()),
            ["type"] = work.Doc.GetElement(w.GetTypeId())?.UniqueId, ["hot"] = w.HotConductorNum, ["neutral"] = w.NeutralConductorNum, ["ground"] = w.GroundConductorNum,
        };
    }

    public override string KnownBy => "from";
    public override Element? Twin(Work work, Args a)
    {
        if (!a.Has("from") || !a.Has("to")) return null;
        var view = work.Get<ViewPlan>(a, "view").Id;
        var (from, to) = (work.Get<FamilyInstance>(a, "from").Id, work.Get<FamilyInstance>(a, "to").Id);
        return new FilteredElementCollector(work.Doc, view).OfClass(typeof(Sheath)).Cast<Sheath>().FirstOrDefault(w => Ends(w) is var (f, t) && f?.Id == from && t?.Id == to);
    }

    public override Element Create(Work work, Args a)
    {
        var view = work.Get<ViewPlan>(a, "view");
        var from = a.Has("from") ? Socket(work, work.Get<FamilyInstance>(a, "from"), a.Where("from")) : null;
        var to = a.Has("to") ? Socket(work, work.Get<FamilyInstance>(a, "to"), a.Where("to")) : null;
        var between = a.Has("points_mm") ? a.List("points_mm").Select(i => i.Numbers("point_mm")).Select(p => Flat.At(view, (p[0], p[1]))).ToList() : [];
        var type = a.Has("type") ? work.Get<WireType>(a, "type").Id
            : new FilteredElementCollector(work.Doc).OfClass(typeof(WireType)).FirstElementId() is var first && first != ElementId.InvalidElementId ? first
            : throw new Refusal("not_found", "The model has no wire type", a.Where("type"));
        return Draw(work, view, type, a.Text("shape") == "arc" ? WiringType.Arc : WiringType.Chamfer, from, to, between, a);
    }

    public static Sheath Draw(Work work, ViewPlan view, ElementId type, WiringType shape, Connector? from, Connector? to, List<XYZ> between, Args a)
    {
        if ((from is null ? 0 : 1) + (to is null ? 0 : 1) + between.Count < 2) throw new Refusal("bad_args", "A wire has two ends: devices from and to, or points points_mm", a.At);
        if (shape == WiringType.Arc && between.Count == 0 && from is not null && to is not null)
        {
            var (p, q) = (new XYZ(from.Origin.X, from.Origin.Y, 0), new XYZ(to.Origin.X, to.Origin.Y, 0));
            between.Add((p + q) / 2 + XYZ.BasisZ.CrossProduct(q - p) * 0.15 + XYZ.BasisZ * (view.GenLevel.ProjectElevation));
        }
        try
        {
            var w = Sheath.Create(work.Doc, type, view.Id, shape, between, from, to);
            if (a.Has("hot")) w.HotConductorNum = a.Whole("hot", 0);
            if (a.Has("neutral")) w.NeutralConductorNum = a.Whole("neutral", 0);
            if (a.Has("ground")) w.GroundConductorNum = a.Whole("ground", 0);
            return work.Stage.Put(w);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not run the wire (a floor or ceiling plan where the devices are visible is needed): {e.Message}", a.At); }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("view", "from", "to", "points_mm")) return false;
        var w = (Sheath)e;
        if (a.New("type")) w.ChangeTypeId(work.Get<WireType>(a, "type").Id);
        if (a.New("shape")) w.WiringType = a.Text("shape") == "arc" ? WiringType.Arc : WiringType.Chamfer;
        if (a.New("hot")) w.HotConductorNum = a.Whole("hot", 0);
        if (a.New("neutral")) w.NeutralConductorNum = a.Whole("neutral", 0);
        if (a.New("ground")) w.GroundConductorNum = a.Whole("ground", 0);
        return true;
    }
}

/// <summary>Draws the wires of a whole circuit: from device to the nearest next one, and one home run towards the panel.</summary>
sealed class CircuitWires : EditCommand
{
    public override string Name => "circuit.wires";
    public override string Group => "electrical";
    public override string Title => "Run the circuit wires on a plan: through the devices, from each to the nearest one, and an arrow to the panel";
    public override string Synonyms => "wiring on plan, connect lights with wires, lighting wires, wires by circuit, run cable to lights, lighting layout on plan";
    public override Field[] Fields =>
    [
        new("circuit", Kind.Text, "Circuit: id or uid"), Field.Ref<ViewPlan>("view", "Floor or ceiling plan", v => v is ViewPlan { IsTemplate: false }),
        new("home_run", Kind.Bool, "Whether to draw the arrow to the panel from the device nearest to it") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var c = work.Find(a.Text("circuit"), typeof(ElectricalSystem), at: a.Where("circuit")) as ElectricalSystem
            ?? throw new Refusal("not_found", $"There is no circuit '{a.Text("circuit")}'", a.Where("circuit"));
        var view = work.Get<ViewPlan>(a, "view");
        var left = c.Elements.Cast<Element>().OfType<FamilyInstance>().Where(d => d.Location is LocationPoint).ToList();
        if (left.Count == 0) throw new Refusal("not_found", "The circuit has no devices a wire can be run to", a.Where("circuit"));
        static XYZ Flat2(FamilyInstance d) => ((LocationPoint)d.Location).Point is var p ? new XYZ(p.X, p.Y, 0) : XYZ.Zero;
        var panel = c.BaseEquipment is { Location: LocationPoint } b ? b : null;
        var chain = new List<FamilyInstance> { panel is null ? left[0] : left.MinBy(d => Flat2(d).DistanceTo(Flat2(panel)))! };
        left.Remove(chain[0]);
        var links = new List<(FamilyInstance From, FamilyInstance? To)>();
        while (left.Count > 0)
        {
            // The pair that is closest, so a new branch starts from whichever device is already wired.
            var (near, next) = chain.SelectMany(x => left.Select(y => (x, y))).MinBy(p => Flat2(p.x).DistanceTo(Flat2(p.y)));
            links.Add((near, next));
            chain.Add(next);
            left.Remove(next);
        }
        if (panel is not null && a.Flag("home_run", true)) links.Add((chain[0], null));

        var here = new FilteredElementCollector(work.Doc, view.Id).OfClass(typeof(Sheath)).Cast<Sheath>().Select(WireKind.Ends).ToList();
        bool Drawn((FamilyInstance From, FamilyInstance? To) l) => here.Any(w => l.To is null ? w.From?.Id == l.From.Id && w.To is null
            : w.From?.Id == l.From.Id && w.To?.Id == l.To.Id || w.From?.Id == l.To.Id && w.To?.Id == l.From.Id);
        var type = c.WireType?.Id ?? new FilteredElementCollector(work.Doc).OfClass(typeof(WireType)).FirstElementId();
        var needed = links.Where(l => !Drawn(l)).ToList();
        var made = new List<Sheath>();
        if (needed.Count > 0) edit.Do(Title, () =>
        {
            foreach (var (from, to) in needed)
            {
                List<XYZ> between = [];
                if (to is null)
                {
                    var (p, q) = (Flat2(from), Flat2(panel!));
                    var along = (q - p).IsZeroLength() ? XYZ.BasisX : (q - p).Normalize();
                    var z = XYZ.BasisZ * view.GenLevel.ProjectElevation;
                    between = [p + along * 500.0.Ft() + XYZ.BasisZ.CrossProduct(along) * 150.0.Ft() + z, p + along * 1000.0.Ft() + z];
                }
                made.Add(WireKind.Draw(work, view, type, WiringType.Arc, WireKind.Socket(work, from, a.Where("circuit")), to is null ? null : WireKind.Socket(work, to, a.Where("circuit")), between, a));
            }
        });
        foreach (var w in made) edit.Outcome.Own.Add(w.Id);
        edit.Row(new JsonObject { ["drawn"] = made.Count, ["already"] = links.Count - needed.Count, ["wires"] = new JsonArray(made.Select(w => (JsonNode)w.UniqueId).ToArray()) });
    }
}
