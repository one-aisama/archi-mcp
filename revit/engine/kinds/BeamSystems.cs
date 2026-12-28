using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A row of beams that Revit lays out itself inside a contour and keeps by a rule.</summary>
sealed class BeamSystemKind : ElementKind
{
    static readonly (string Name, BeamSystemJustifyType Type)[] Justify =
        [("start", BeamSystemJustifyType.Beginning), ("center", BeamSystemJustifyType.Center), ("end", BeamSystemJustifyType.End), ("line", BeamSystemJustifyType.DirectionLine)];

    public override string Name => "beam_system";
    public override string Group => "structures";
    public override string Title => "beam system: a row of beams at a spacing inside an outline";
    public override string Synonyms => "joists, floor framing, beam spacing, framing, beam system, "
        + "timber floor beams, roof framing, purlins, rafters, battens, deck support beams";
    public override bool Is(Element e) => e is BeamSystem;

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Beam type", s => s.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFraming),
        Field.Ref<Level>("level", "A level that has a plan") with { Moves = true },
        Field.Mm("top_mm", "Height of the beams from the level") with { Moves = true },
        new("contour_mm", Kind.Contour, "Outline: corners [x, y] in order, straight sides") { Moves = true },
        new("direction_deg", Kind.Number, "Which way the beams run: angle from the X axis, degrees") { Min = -360, Max = 360, Moves = true },
        new("layout", Kind.Choice, "How to lay out: spacing — a fixed spacing, max_spacing — spacing no more than, clear_spacing — clear distance between beams, number — number of beams")
            { Options = ["spacing", "max_spacing", "clear_spacing", "number"] },
        Field.Mm("spacing_mm", "Spacing, maximum spacing or clear distance", 1) with { Optional = true, Of = "layout" },
        new("number", Kind.Number, "Number of beams (with layout number)") { Optional = true, Whole = true, Min = 1, Max = 1000, Of = "layout" },
        new("justify", Kind.Choice, "Where to measure spacing and clear distance from: from the start, from the middle, from the end of the outline or from the direction line (default center)")
            { Options = ["start", "center", "end", "line"], Optional = true, Of = "layout" },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var system = (BeamSystem)e;
        var level = system.Level ?? throw new Refusal("not_supported", "This beam system is not on a level: it cannot be described by the fields");
        var profile = system.Profile.Cast<Curve>().ToList();
        var (layout, spacing, number, justify) = system.LayoutRule switch
        {
            LayoutRuleFixedDistance r => ("spacing", (double?)r.Spacing, (int?)null, (BeamSystemJustifyType?)r.JustifyType),
            LayoutRuleMaximumSpacing r => ("max_spacing", r.Spacing, null, null),
            LayoutRuleClearSpacing r => ("clear_spacing", r.Spacing, null, r.JustifyType),
            LayoutRuleFixedNumber r => ("number", null, r.NumberOfLines, null),
            _ => throw new Refusal("not_supported", "Archi does not know the layout rule of this system"),
        };
        return new()
        {
            ["type"] = system.BeamType?.UniqueId, ["level"] = level.UniqueId, ["top_mm"] = Wire.Tidy(system.Elevation.Mm()),
            ["contour_mm"] = profile.All(c => c is Line) ? Plan.Contour(Plan.Corners(profile)) : "not made of straight sides",
            ["direction_deg"] = Placed.Degrees(Math.Atan2(system.Direction.Y, system.Direction.X)),
            ["layout"] = layout, ["spacing_mm"] = spacing is { } s ? Wire.Tidy(s.Mm()) : null, ["number"] = number,
            ["justify"] = justify is { } j ? Justify.First(x => x.Type == j).Name : null,
        };
    }

    public override BuiltInParameter[] Covers => TypeOf;
    public override ICollection<ElementId> Remade(Element element) => ((BeamSystem)element).GetBeamIds();

    public override Element Create(Work work, Args a)
    {
        var doc = work.Doc;
        var level = work.Get<Level>(a, "level");
        var corners = Plan.Outline(a, level.ProjectElevation);
        var sides = corners.Select((p, i) => (Curve)Line.CreateBound(p, corners[(i + 1) % corners.Length])).ToList();
        var angle = a.Number("direction_deg") * Math.PI / 180;
        var rule = Rule(a);
        var type = work.Get<FamilySymbol>(a, "type");
        type.Activate();
        if (!new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Any(v => !v.IsTemplate && v.GenLevel?.Id == level.Id))
            throw new Refusal("revit_refused", $"Revit places a beam system only on a level with a plan, and '{level.Name}' has no plan: create it (plan_view.create)", a.Where("level"));
        var system = BeamSystem.Create(doc, sides, level, new XYZ(Math.Cos(angle), Math.Sin(angle), 0), false);
        system.LayoutRule = rule;
        system.BeamType = type;
        system.Elevation = a.Number("top_mm").Ft();
        return work.Stage.Put(system);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var system = (BeamSystem)e;
        // The sketch of a system is not rewritten in place.
        if (a.AnyNew("level", "contour_mm", "direction_deg")) return false;
        if (a.New("type"))
        {
            var type = work.Get<FamilySymbol>(a, "type");
            type.Activate();
            system.BeamType = type;
        }
        if (a.New("top_mm")) system.Elevation = a.Number("top_mm").Ft();
        if (a.AnyNew("layout", "spacing_mm", "number", "justify")) system.LayoutRule = Rule(a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var beams = ((BeamSystem)e).GetBeamIds().Select(work.Doc.GetElement).ToList();
        if (beams.Count == 0) throw new Refusal("revit_refused", "Not a single beam fits in this outline with this spacing", a.Where(a.Has("number") ? "number" : "spacing_mm"));
        s.Add("beams", null, beams.Count, true);
        s.Add("beams_length_mm", null, Wire.Tidy(beams.Sum(b => b.Location is LocationCurve c ? c.Curve.Length : 0).Mm()), true);
    }

    static LayoutRule Rule(Args a)
    {
        var layout = a.Text("layout");
        var needed = layout == "number" ? "number" : "spacing_mm";
        var other = layout == "number" ? "spacing_mm" : "number";
        if (!a.Has(needed)) throw new Refusal("bad_args", $"For layout {layout} name {needed}", a.Where(needed));
        if (a.Has(other)) throw new Refusal("bad_args", $"With layout {layout} the field {other} has no effect", a.Where(other));
        var takesJustify = layout is "spacing" or "clear_spacing";
        if (a.Has("justify") && !takesJustify) throw new Refusal("bad_args", $"With layout {layout} the measuring origin is not chosen: remove justify", a.Where("justify"));
        var justify = Justify.First(x => x.Name == (a.TextOr("justify") ?? "center")).Type;
        return layout switch
        {
            "number" => new LayoutRuleFixedNumber(a.Whole("number", 0)),
            "max_spacing" => new LayoutRuleMaximumSpacing(a.Number("spacing_mm").Ft()),
            "clear_spacing" => new LayoutRuleClearSpacing(a.Number("spacing_mm").Ft(), justify),
            _ => new LayoutRuleFixedDistance(a.Number("spacing_mm").Ft(), justify),
        };
    }
}
