using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What holds the analytical model: the foot of a column, a wall along its bottom, a slab on the ground.</summary>
sealed class SupportKind : ElementKind
{
    public override string Name => "support";
    public override string Group => "analytical model";
    public override string Title => "analytical model support: at a node, along a line or over an area";
    public override string Synonyms => "fix the column base, rigid base, "
        + "restraint, fixity, hinged support, restrain column bases, elastic foundation, bearing on soil, "
        + "boundary condition, fixed support, pinned support";
    public override bool Is(Element e) => e is BoundaryConditions;

    static readonly string[] Places = ["node", "line", "area"];
    /// <summary>What Revit asks about each kind of support. The rest it does not know.</summary>
    static readonly int[] Ways = [6, 4, 3];
    static readonly BuiltInParameter[] States =
    [
        BuiltInParameter.BOUNDARY_DIRECTION_X, BuiltInParameter.BOUNDARY_DIRECTION_Y, BuiltInParameter.BOUNDARY_DIRECTION_Z,
        BuiltInParameter.BOUNDARY_DIRECTION_ROT_X, BuiltInParameter.BOUNDARY_DIRECTION_ROT_Y, BuiltInParameter.BOUNDARY_DIRECTION_ROT_Z,
    ];
    static readonly BuiltInParameter[][] Stiff =
    [
        [BuiltInParameter.BOUNDARY_RESTRAINT_X, BuiltInParameter.BOUNDARY_RESTRAINT_Y, BuiltInParameter.BOUNDARY_RESTRAINT_Z, BuiltInParameter.BOUNDARY_RESTRAINT_ROT_X,
            BuiltInParameter.BOUNDARY_RESTRAINT_ROT_Y, BuiltInParameter.BOUNDARY_RESTRAINT_ROT_Z],
        [BuiltInParameter.BOUNDARY_LINEAR_RESTRAINT_X, BuiltInParameter.BOUNDARY_LINEAR_RESTRAINT_Y, BuiltInParameter.BOUNDARY_LINEAR_RESTRAINT_Z, BuiltInParameter.BOUNDARY_LINEAR_RESTRAINT_ROT_X],
        [BuiltInParameter.BOUNDARY_AREA_RESTRAINT_X, BuiltInParameter.BOUNDARY_AREA_RESTRAINT_Y, BuiltInParameter.BOUNDARY_AREA_RESTRAINT_Z],
    ];
    static readonly (ForgeTypeId Shift, ForgeTypeId Turn)[] Units =
    [
        (UnitTypeId.KilonewtonsPerMeter, UnitTypeId.KilonewtonMetersPerDegree), (UnitTypeId.KilonewtonsPerSquareMeter, UnitTypeId.KilonewtonMetersPerDegreePerMeter),
            (UnitTypeId.KilonewtonsPerCubicMeter, UnitTypeId.KilonewtonsPerCubicMeter),
    ];
    static ForgeTypeId Unit(int place, int way) => way < 3 ? Units[place].Shift : Units[place].Turn;

    public override Field[] Fields =>
    [
        Field.Ref<AnalyticalElement>("on", "Analytical member or panel", e => e is AnalyticalMember or AnalyticalPanel) with { Moves = true },
        new("place", Kind.Choice, "node: a node at point at_mm, the end of a member or a corner of a panel; line: the whole member or the side of a panel on which at_mm lies; area: the whole panel") { Options = Places, Moves = true },
        Field.Numbers("at_mm", 3, "Point [x, y, z] of the node, for a panel side any point on it, mm") with { Optional = true, None = true, Moves = true },
        Freedom.Field("fixed", "What the support does not allow: x, y, z are translations, rx, ry, rz rotations. Fixed is all six, pinned is x, y, z, roller is z. A line has x, y, z, rx, an area has x, y, z") with { Optional = false },
        new("springs", Kind.List, "Spring directions: they allow movement but resist it. What is named neither here nor in fixed is free")
        {
            Optional = true, AnyOrder = true,
            Item = [new("way", Kind.Choice, "Direction") { Options = Freedom.Names },
                new("stiffness", Kind.Number, "Stiffness. Node: translation in kN/m, rotation in kN·m/°; line: kN/m² and kN·m/° per meter; area: kN/m³") { Min = 0 }],
        },
        new("axes", Kind.Choice, "Whose axes the directions are in: project is the project's, z up; element is the element's own") { Options = ["project", "element"], Optional = true, Otherwise = "project" },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var b = (BoundaryConditions)e;
        var place = (int)b.GetBoundaryConditionsType();
        var on = work.Doc.GetElement(b.HostElementId) ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not held by an analytical element: supports were placed that way before Revit 2023");
        var states = Enumerable.Range(0, Ways[place]).Select(i => b.get_Parameter(States[i])?.AsInteger()).ToArray();
        return new()
        {
            ["on"] = on.UniqueId, ["place"] = Places[place], ["at_mm"] = At(b, place, on) is { } p ? Facts.Mm(p) : null,
            ["fixed"] = Freedom.Json(states.Select(s => s == (int)TranslationRotationValue.Fixed)),
            ["springs"] = new JsonArray(states.Select((s, i) => (s, i)).Where(x => x.s == (int)TranslationRotationValue.Spring).Select(x => (JsonNode)new JsonObject
                { ["way"] = Freedom.Names[x.i], ["stiffness"] = Wire.Tidy(UnitUtils.ConvertFromInternalUnits(b.get_Parameter(Stiff[place][x.i]).AsDouble(), Unit(place, x.i))) }).ToArray()),
            ["axes"] = b.GetOrientTo() == BoundaryConditionsOrientTo.Project ? "project" : "element",
        };
    }

    /// <summary>The node, or a point on the side of a panel: the asked one while the side still goes through it.</summary>
    static XYZ? At(BoundaryConditions b, int place, Element on)
    {
        if (place == 0) return b.Point;
        if (place == 2 || on is AnalyticalMember) return null;
        var side = b.GetCurve();
        return Note.Read(b)?["at_mm"] is JsonArray told && new XYZ(told[0]!.GetValue<double>().Ft(), told[1]!.GetValue<double>().Ft(), told[2]!.GetValue<double>().Ft()) is var asked
            && side.Distance(asked).Mm() <= Sheet.LengthTolerance
            ? asked : side.Evaluate(0.5, true);
    }

    static Reference Held(Work work, AnalyticalElement on, string place, Args a)
    {
        if (place == "area") return on is AnalyticalPanel ? new Reference(on) : throw new Refusal("bad_args", "Only a panel can have an area support", a.Where("place"));
        if (place == "line" && on is AnalyticalMember) return new Reference(on);
        if (!a.Has("at_mm")) throw new Refusal("bad_args", $"Not given: {a.Spec("at_mm").Title}", a.Where("at_mm"));
        var p = a.Point3("at_mm");
        var sides = on is AnalyticalMember m ? [m.GetCurve()] : ((AnalyticalPanel)on).GetOuterContour().ToList();
        var side = sides.OrderBy(c => place == "line" ? c.Distance(p) : Math.Min(c.GetEndPoint(0).DistanceTo(p), c.GetEndPoint(1).DistanceTo(p))).First();
        if (place == "line")
        {
            if (side.Distance(p).Mm() > AnalyticalNodes.Together) throw new Refusal("bad_args",
                $"The point lies on no side of the panel: the nearest side is {Math.Round(side.Distance(p).Mm(), 1)} mm away", a.Where("at_mm"));
            return on.GetReference(new AnalyticalModelSelector(side));
        }
        var first = side.GetEndPoint(0).DistanceTo(p) <= side.GetEndPoint(1).DistanceTo(p);
        var off = side.GetEndPoint(first ? 0 : 1).DistanceTo(p).Mm();
        if (off > AnalyticalNodes.Together) throw new Refusal("bad_args", $"The point is not a node of '{work.Words(on)}': the nearest one, {Facts.Mm(side.GetEndPoint(first ? 0 : 1)).Text()}, is another {Math.Round(off, 1)} mm away", a.Where("at_mm"));
        var end = first ? AnalyticalCurveSelector.StartPoint : AnalyticalCurveSelector.EndPoint;
        return on.GetReference(on is AnalyticalMember ? new AnalyticalModelSelector(end) : new AnalyticalModelSelector(side, end));
    }

    public override Element Create(Work work, Args a)
    {
        var (on, place) = (work.Get<AnalyticalElement>(a, "on"), a.Text("place"));
        var (kind, held) = (Array.IndexOf(Places, place), Held(work, on, place, a));
        var able = Freedom.Names[..Ways[kind]];
        var holds = Freedom.Asked(a, "fixed", able);
        var springs = a.List("springs").ToDictionary(s => Array.IndexOf(able, s.Text("way")) is var i and >= 0 ? i
            : throw new Refusal("bad_args", $"A {place} support has no direction {s.Text("way")}", s.Where("way")), s => s);
        if (springs.FirstOrDefault(s => holds[s.Key]) is { Value: { } twice }) throw new Refusal("bad_args", $"Direction {twice.Text("way")} is named both in fixed and in springs", twice.Where("way"));
        if (!holds.Any(h => h) && springs.Count == 0) throw new Refusal("bad_args", "The support holds nothing", a.Where("fixed"));
        TranslationRotationValue State(int i) => holds[i] ? TranslationRotationValue.Fixed : springs.ContainsKey(i) ? TranslationRotationValue.Spring : TranslationRotationValue.Release;
        double Spring(int i) => springs.TryGetValue(i, out var s) ? UnitUtils.ConvertToInternalUnits(s.Number("stiffness"), Unit(kind, i)) : 0;
        var make = work.Doc.Create;
        var made = kind switch
        {
            0 => make.NewPointBoundaryConditions(held, State(0), Spring(0), State(1), Spring(1), State(2), Spring(2), State(3), Spring(3), State(4), Spring(4), State(5), Spring(5)),
            1 => make.NewLineBoundaryConditions(held, State(0), Spring(0), State(1), Spring(1), State(2), Spring(2), State(3), Spring(3)),
            _ => make.NewAreaBoundaryConditions(held, State(0), Spring(0), State(1), Spring(1), State(2), Spring(2)),
        } ?? throw new Refusal("revit_refused", "Revit did not place the support: there may already be one at this node or on this line", a.At);
        work.Stage.Put(made);
        if (a.Text("axes") == "element") made.SetOrientTo(BoundaryConditionsOrientTo.HostLocalCoordinateSystem);
        if (kind == 1 && a.Has("at_mm")) Note.Write(made, new JsonObject { ["at_mm"] = a.Json["at_mm"]!.DeepClone() });
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        // The way of holding is given to a support when it is made.
        if (a.AnyNew("on", "place", "at_mm", "fixed", "springs")) return false;
        if (a.New("axes")) ((BoundaryConditions)e).SetOrientTo(a.Text("axes") == "element" ? BoundaryConditionsOrientTo.HostLocalCoordinateSystem : BoundaryConditionsOrientTo.Project);
        return true;
    }
}
