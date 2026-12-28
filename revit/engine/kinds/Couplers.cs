using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A coupler between the ends of two bars or of two equal rows, or a head on one end.</summary>
sealed class CouplerKind : ElementKind
{
    static readonly string[] Ends = ["start", "end"];

    public override string Name => "rebar_coupler";
    public override string Group => "reinforcement";
    public override string Title => "coupler between two bars or bar sets, anchor head at the end";
    public override string Synonyms => "rebar coupler, mechanical splice, join bars with a coupler, threaded coupler, coupler";
    public override bool Is(Element e) => e is RebarCoupler;

    static Field[] End => [Field.Ref<Rebar>("bar", "Bar or bar set"), new("end", Kind.Choice, "Which of its ends: start is the start of the axis, end is the end") { Options = Ends }];

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Coupler type; it fits only its own diameters", s => s.Category?.BuiltInCategory == BuiltInCategory.OST_Coupler),
        new("first", Kind.Group, "First end") { Item = End },
        new("second", Kind.Group, "Second one: butts in one straight line with the first, and Revit shortens it by the gap inside the coupler. null: head on one end") { Optional = true,
            None = true, Item = End },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, c) = (e.Document, (RebarCoupler)e);
        var ends = c.GetCoupledReinforcementData().OfType<RebarReinforcementData>().Select(d => new JsonObject { ["bar"] = doc.GetElement(d.RebarId)?.UniqueId,
            ["end"] = Ends[doc.GetElement(d.RebarId) is Rebar bar ? RebarKind.EndOf(bar, d.End) : d.End] }).ToList();
        return new() { ["type"] = doc.GetElement(c.GetTypeId()).UniqueId, ["first"] = ends.FirstOrDefault(), ["second"] = ends.Count > 1 ? ends[1] : null };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var c = (RebarCoupler)e;
        (values["count"], values["number"], values["mark"]) = (c.GetCouplerQuantity(), c.get_Parameter(BuiltInParameter.COUPLER_NUMBER)?.AsValueString(), c.CouplerMark);
        values["at_mm"] = new JsonArray(c.GetPointsForPlacement().Take(1).Select(p => (JsonNode)new JsonArray(Wire.Tidy(p.X.Mm()), Wire.Tidy(p.Y.Mm()), Wire.Tidy(p.Z.Mm()))).ToArray());
    }

    static readonly Dictionary<RebarCouplerError, string> Why = new()
    {
        [RebarCouplerError.BarsNotTouching] = "the bar ends do not butt together", [RebarCouplerError.BarSegmentsAreNotOnSameLine] = "the bars are not on one straight line",
            [RebarCouplerError.BarSegementsAreNotParallel] = "the bars are not on one straight line",
        [RebarCouplerError.DifferentLayout] = "the bar sets differ in bar count or spacing", [RebarCouplerError.VaryingDistanceBetweenDistributionsBars] = "the bars of the sets do not face each other",
            [RebarCouplerError.InvalidDiameter] = "the coupler does not fit this diameter: suitable diameters are set in its type",
        [RebarCouplerError.IncorrectEndTreatmentHook] = "there is a hook on this end", [RebarCouplerError.IncorrectEndTreatmentCoupler] = "there is already a coupler on this end",
            [RebarCouplerError.BendingPlanesAreNotParallel] = "the bars are bent in different planes",
        [RebarCouplerError.BarSegmentSmallerThanEngagement] = "the straight part at the end is shorter than the depth it enters the coupler", [RebarCouplerError.ArcToStraightSegment] = "a straight end cannot connect to an arc",
    };

    public override Element Create(Work work, Args a)
    {
        var doc = work.Doc;
        (Rebar Bar, RebarReinforcementData Data) Of(Args end)
        {
            var bar = work.Get<Rebar>(end, "bar");
            RebarKind.Remember(bar);
            return (bar, RebarReinforcementData.Create(bar.Id, RebarKind.EndOf(bar, Array.IndexOf(Ends, end.Text("end")))));
        }
        var type = work.Get<FamilySymbol>(a, "type");
        if (!type.IsActive) type.Activate();
        var first = Of(a.Group("first")!);
        (Rebar Bar, RebarReinforcementData? Data) second = a.Group("second") is { } other ? Of(other) : (first.Bar, null);
        var made = RebarCoupler.Create(doc, type.Id, first.Data, second.Data, out var error);
        if (made is null || error != RebarCouplerError.ValidationSuccessfuly) throw new Refusal("bad_args",
            $"Coupler '{type.Name}' does not fit here: {Why.GetValueOrDefault(error, error.ToString())}", a.At);
        return work.Stage.Put(made, first.Bar);
    }

    public override bool Change(Work work, Element e, Args a) => !a.AnyNew("type", "first", "second");
}
