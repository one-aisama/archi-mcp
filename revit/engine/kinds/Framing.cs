using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>Structural framing that runs along a line or an arc: beams and braces.</summary>
abstract class FramingKind : ElementKind
{
    protected abstract StructuralType Role { get; }
    public override string Group => "structures";
    public override bool Is(Element e) => e is FamilyInstance { SuperComponent: null, Location: LocationCurve } i && i.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFraming
        && i.Symbol.Family.FamilyPlacementType == FamilyPlacementType.CurveDrivenStructural && i.StructuralType == StructuralType.Brace == (Role == StructuralType.Brace);

    // In the order of Revit's own numbers.
    static readonly string[] Across = ["left", "center", "origin", "right"], Up = ["top", "center", "origin", "bottom"];
    static readonly string[] Justified = ["y_at", "z_at", "y_offset_mm", "z_offset_mm"];

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Structural framing type", t => t is FamilySymbol s && s.Family.FamilyPlacementType == FamilyPlacementType.CurveDrivenStructural),
        Field.Ref<Level>("level", "Reference level") with { Moves = true },
        new("start_mm", Kind.Point, "Start in plan [x, y], mm") { Moves = true },
        new("end_mm", Kind.Point, "End in plan [x, y], mm") { Moves = true },
        Field.Mm("start_z_mm", "Height of the start above the level") with { Moves = true },
        Field.Mm("end_z_mm", "Height of the end above the level (by default the same as the start)") with { Optional = true, Moves = true },
        new("middle_mm", Kind.Point, "Arc: a point in the middle of the arc in plan [x, y], mm. null: straight") { Optional = true, None = true, Moves = true },
        new("y_at", Kind.Choice, "Which point of the section runs along the line, crosswise, looking from start to end") { Options = Across, Optional = true },
        new("z_at", Kind.Choice, "The same for the height") { Options = Up, Optional = true },
        Field.Mm("y_offset_mm", "Offset of the section crosswise, positive to the left") with { Optional = true },
        Field.Mm("z_offset_mm", "Offset of the section in height, positive up") with { Optional = true },
        new("angle_deg", Kind.Number, "Rotation of the section about the line, degrees") { Optional = true, Min = -360, Max = 360 },
        new("join_start", Kind.Bool, "Whether Revit is allowed to join the start to its neighbors (yes by default)") { Optional = true },
        new("join_end", Kind.Bool, "The same for the end") { Optional = true },
        // Which of the two Revit lets set depends on whether the end is joined, so both only follow when not named.
        Field.Mm("start_extension_mm", "Extension of a free (not joined) start: positive makes the body longer, negative shorter") with { Optional = true, Computed = true },
        Field.Mm("end_extension_mm", "The same for the end") with { Optional = true, Computed = true },
        Field.Mm("start_cutback_mm", "Setback of the start from the neighbor at a joint, negative makes the body run into the neighbor") with { Optional = true, Computed = true },
        Field.Mm("end_cutback_mm", "The same for the end") with { Optional = true, Computed = true },
    ];

    static readonly (string Field, BuiltInParameter Parameter)[] Setbacks =
    [
        ("start_extension_mm", BuiltInParameter.START_EXTENSION), ("end_extension_mm", BuiltInParameter.END_EXTENSION),
        ("start_cutback_mm", BuiltInParameter.START_JOIN_CUTBACK), ("end_cutback_mm", BuiltInParameter.END_JOIN_CUTBACK),
    ];

    public override BuiltInParameter[] Covers =>
    [
        .. TypeOf, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM, BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION, BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION,
        BuiltInParameter.YZ_JUSTIFICATION, BuiltInParameter.Y_JUSTIFICATION, BuiltInParameter.Z_JUSTIFICATION, BuiltInParameter.Y_OFFSET_VALUE, BuiltInParameter.Z_OFFSET_VALUE,
        BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE, BuiltInParameter.START_EXTENSION, BuiltInParameter.END_EXTENSION, BuiltInParameter.START_JOIN_CUTBACK, BuiltInParameter.END_JOIN_CUTBACK,
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var beam = (FamilyInstance)e;
        var level = work.Doc.GetElement(beam.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Level
            ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not placed relative to a level (it is on a face or plane): the fields of this command cannot describe it");
        var curve = ((LocationCurve)beam.Location).Curve;
        if (curve is not (Line or Arc)) throw new Refusal("not_supported", $"'{work.Words(e)}' does not run along a line or an arc");
        XYZ start = curve.GetEndPoint(0), end = curve.GetEndPoint(1);
        JsonNode? middle = null;
        if (curve is Arc arc)
        {
            if (Math.Abs(Math.Abs(arc.Normal.Z) - 1) > 1e-9) throw new Refusal("not_supported", $"'{work.Words(e)}': the arc does not lie horizontally");
            middle = Plan.Point(Middle(work, e, arc));
        }
        var uneven = beam.get_Parameter(BuiltInParameter.YZ_JUSTIFICATION)?.AsInteger() == 1;
        JsonNode? Choice(BuiltInParameter which, string[] words) => uneven ? "the justification differs at the two ends" : beam.get_Parameter(which) is { } p ? words[p.AsInteger()] : null;
        JsonNode? Shift(BuiltInParameter which) => uneven ? "the justification differs at the two ends" : beam.get_Parameter(which) is { } p ? p.AsDouble().Mm() : null;
        var told = new JsonObject
        {
            ["type"] = beam.Symbol.UniqueId, ["level"] = level.UniqueId, ["start_mm"] = Plan.Point(start), ["end_mm"] = Plan.Point(end),
            ["start_z_mm"] = Placed.From(start.Z, level), ["end_z_mm"] = Placed.From(end.Z, level), ["middle_mm"] = middle,
            ["y_at"] = Choice(BuiltInParameter.Y_JUSTIFICATION, Across), ["z_at"] = Choice(BuiltInParameter.Z_JUSTIFICATION, Up),
            ["y_offset_mm"] = Shift(BuiltInParameter.Y_OFFSET_VALUE), ["z_offset_mm"] = Shift(BuiltInParameter.Z_OFFSET_VALUE),
            ["angle_deg"] = beam.get_Parameter(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE) is { } turn ? Placed.Degrees(turn.AsDouble()) : null,
            ["join_start"] = StructuralFramingUtils.IsJoinAllowedAtEnd(beam, 0), ["join_end"] = StructuralFramingUtils.IsJoinAllowedAtEnd(beam, 1),
        };
        foreach (var (field, which) in Setbacks) told[field] = beam.get_Parameter(which) is { IsReadOnly: false } p ? p.AsDouble().Mm() : null;
        return told;
    }

    /// <summary>The asked point of the arc when it still lies on it, otherwise its middle: any point of an arc defines the same arc.</summary>
    static XYZ Middle(Work work, Element e, Arc arc)
    {
        if (Note.Read(e)?["middle_mm"] is JsonArray asked)
        {
            var p = new XYZ(asked[0]!.GetValue<double>().Ft(), asked[1]!.GetValue<double>().Ft(), arc.GetEndPoint(0).Z);
            if (arc.Distance(p).Mm() <= Sheet.LengthTolerance) return p;
        }
        return arc.Evaluate(0.5, true);
    }

    static Curve Path(Work work, Args a, Level level)
    {
        var low = level.ProjectElevation + a.Number("start_z_mm").Ft();
        var high = a.Has("end_z_mm") ? level.ProjectElevation + a.Number("end_z_mm").Ft() : low;
        XYZ start = Placed.Plan3(a, "start_mm", low), end = Placed.Plan3(a, "end_mm", high);
        if (start.DistanceTo(end).Mm() < 10) throw new Refusal("bad_args", "The start and end are closer than 10 mm to each other", a.Where("end_mm"));
        if (!a.Has("middle_mm")) return Line.CreateBound(start, end);
        if (Math.Abs(high - low) > 1e-9) throw new Refusal("not_supported", "Archi builds only horizontal arcs: the heights of the ends must be equal", a.Where("end_z_mm"));
        var middle = Placed.Plan3(a, "middle_mm", low);
        var (u, v) = (end - start, middle - start);
        if ((Math.Abs(u.X * v.Y - u.Y * v.X) / u.GetLength()).Mm() < 1) throw new Refusal("bad_args", "The arc point lies on the straight line between the ends", a.Where("middle_mm"));
        return Arc.Create(start, end, middle);
    }

    public override Element Create(Work work, Args a)
    {
        var type = Placed.Symbol(work, a);
        var level = work.Get<Level>(a, "level");
        var beam = work.Stage.Put(work.Doc.Create.NewFamilyInstance(Path(work, a, level), type, level, Role));
        Apply(work, beam, a);
        return beam;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var beam = (FamilyInstance)e;
        // A beam held by its level takes another one only by being made anew.
        if (a.New("level") && beam.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM).IsReadOnly) return false;
        Apply(work, beam, a);
        return true;
    }

    void Apply(Work work, FamilyInstance beam, Args a)
    {
        var doc = work.Doc;
        if (a.New("type")) beam.Symbol = Placed.Symbol(work, a);
        foreach (var (field, end) in new[] { ("join_start", 0), ("join_end", 1) })
        {
            if (!a.New(field)) continue;
            if (a.Flag(field)) StructuralFramingUtils.AllowJoinAtEnd(beam, end);
            else StructuralFramingUtils.DisallowJoinAtEnd(beam, end);
        }
        if (a.AnyNew(Justified) && beam.get_Parameter(BuiltInParameter.YZ_JUSTIFICATION) is { } own && own.AsInteger() == 1)
        {
            // Made even, both ends take all four: those not named would change by themselves.
            if (!Justified.All(a.Named))
                throw new Refusal("bad_args", "The section of this beam is justified differently at its two ends. To change the justification, name all four at once: y_at, z_at, y_offset_mm, z_offset_mm; they become common to both ends",
                    a.Where(Justified.First(a.New)));
            beam.Set(BuiltInParameter.YZ_JUSTIFICATION, 0, a.Where("y_at"));
        }
        if (a.New("y_at")) beam.Set(BuiltInParameter.Y_JUSTIFICATION, Array.IndexOf(Across, a.Text("y_at")), a.Where("y_at"));
        if (a.New("z_at")) beam.Set(BuiltInParameter.Z_JUSTIFICATION, Array.IndexOf(Up, a.Text("z_at")), a.Where("z_at"));
        if (a.New("y_offset_mm")) beam.Set(BuiltInParameter.Y_OFFSET_VALUE, a.Number("y_offset_mm").Ft(), a.Where("y_offset_mm"));
        if (a.New("z_offset_mm")) beam.Set(BuiltInParameter.Z_OFFSET_VALUE, a.Number("z_offset_mm").Ft(), a.Where("z_offset_mm"));
        if (a.New("angle_deg")) beam.Set(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE, a.Number("angle_deg") * Math.PI / 180, a.Where("angle_deg"));

        doc.Regenerate();
        foreach (var (field, which) in Setbacks.Where(s => a.New(s.Field)))
        {
            if (Steel.Entered(beam)) throw new Refusal("not_supported", "This beam has cuts, bolts, welds or connections, and Revit no longer changes its extensions and setbacks. A plane places the end: steel.cut, plane. "
                + "steel.uncut removes the previous one, steel.cuts gives the ids", a.Where(field));
            beam.Set(which, a.Number(field).Ft(), a.Where(field));
        }

        if (!a.ForNew && !a.AnyNew("level", "start_mm", "end_mm", "start_z_mm", "end_z_mm", "middle_mm", "join_start", "join_end"))
        {
            if (a.New("middle_mm")) Note.Write(beam, new JsonObject { ["middle_mm"] = a.Json["middle_mm"]?.DeepClone() });
            return;
        }
        var level = work.Get<Level>(a, "level");
        // Also for a new beam: Revit may give it another reference level than the one it was drawn from.
        if (beam.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM) is { IsReadOnly: false } held && held.AsElementId() != level.Id) beam.Set(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM, level.Id, a.Where("level"));
        doc.Regenerate();
        var path = Path(work, a, level);
        if (a.Has("middle_mm")) Note.Write(beam, new JsonObject { ["middle_mm"] = a.Json["middle_mm"]!.DeepClone() });
        doc.Regenerate();
        // Revit may have drawn an end elsewhere while the beam was made; asked once more it often stays.
        if (!Lies(beam, path)) ((LocationCurve)beam.Location).Curve = path;
    }

    static bool Lies(FamilyInstance beam, Curve path) => ((LocationCurve)beam.Location).Curve is var now
        && Place.Near(now.GetEndPoint(0), path.GetEndPoint(0)) && Place.Near(now.GetEndPoint(1), path.GetEndPoint(1)) && Place.Near(now.Evaluate(0.5, true), path.Evaluate(0.5, true));

    /// <summary>Revit may draw an end to a column, a wall or another beam. Says which, instead of a bare difference.</summary>
    static void Hold(Work work, FamilyInstance beam, Args a)
    {
        if (!a.Has("start_mm") || !a.Has("end_mm") || !a.Has("start_z_mm")) return;
        var path = Path(work, a, work.Get<Level>(a, "level"));
        var now = ((LocationCurve)beam.Location).Curve;
        var moved = new[] { 0, 1 }.Where(end => !Place.Near(now.GetEndPoint(end), path.GetEndPoint(end))).ToList();
        if (moved.Count == 0) return;
        var end = moved[0];
        var near = Neighbours(work, beam, end);
        throw new Refusal("revit_refused",
            $"Revit moved the {(end == 0 ? "start" : "end")} by itself from {Plan.Point(path.GetEndPoint(end)).Text()} to {Plan.Point(now.GetEndPoint(end)).Text()}"
            + (near.Length > 0 ? $": it is held by '{near}'" : "") + $". Set this point or disallow the join of this end ({(end == 0 ? "join_start" : "join_end")}: false)",
            a.Where(end == 0 ? "start_mm" : "end_mm"));
    }

    static string Neighbours(Work work, FamilyInstance beam, int end)
    {
        var at = ((LocationCurve)beam.Location).get_ElementsAtJoin(end);
        var all = at.Cast<Element>().Concat(JoinGeometryUtils.GetJoinedElements(work.Doc, beam).Select(work.Doc.GetElement));
        return string.Join("; ", all.Where(e => e.Id != beam.Id).DistinctBy(e => e.Id).Take(3).Select(work.Words));
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var beam = (FamilyInstance)e;
        Hold(work, beam, a);
        s.Add("length_mm", null, ((LocationCurve)beam.Location).Curve.Length.Mm(), true);
        var joined = new[] { 0, 1 }.Select(end => ((LocationCurve)beam.Location).get_ElementsAtJoin(end).Cast<Element>().Where(x => x.Id != e.Id).Select(work.Words).ToList()).ToList();
        if (joined[0].Count > 0) s.Add("start_joined_to", null, string.Join("; ", joined[0]), true);
        if (joined[1].Count > 0) s.Add("end_joined_to", null, string.Join("; ", joined[1]), true);
    }
}

sealed class BeamKind : FramingKind
{
    public override string Name => "beam";
    public override string Title => "beam, girder, purlin along a segment or an arc";
    public override string Synonyms => "beam between columns, I-section, I-sections along the grids, "
        + "lintel, wall plate, girder, steel beam, concrete beam, i-beam, main beam, secondary beam, "
        + "edge beam, joist, rafter, beams along grid lines, crossbeam";
    protected override StructuralType Role => StructuralType.Beam;
}

sealed class BraceKind : FramingKind
{
    public override string Name => "brace";
    public override string Title => "diagonal or brace";
    public override string Synonyms => "strut, spacer, diagonal brace, stiffening brace, frame bracing, cross bracing, diagonal, "
        + "vertical bracing, horizontal bracing, portal bracing";
    protected override StructuralType Role => StructuralType.Brace;
}
