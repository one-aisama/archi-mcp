using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A shape in the library of the project: straight stretches, each as long as one of its sizes, with bends between them.
/// Bars told by points need no shape made beforehand; this one is for a list of shapes that an office works by.
/// </summary>
sealed class RebarShapeKind : ElementKind
{
    static readonly (string, RebarHookOrientation)[] Sides = [("left", RebarHookOrientation.Left), ("right", RebarHookOrientation.Right)];

    /// <summary>
    /// The sizes that templates and shape families of Autodesk call by these letters. Made with other ids, they would stand twice
    /// under one name as soon as somebody loads a shape, and tags and schedules would show only one of the two.
    /// </summary>
    static readonly Dictionary<string, Guid> Common = new()
    {
        ["A"] = new("b5ef18b4-453e-49bd-b26c-dfb3bd3ca79c"), ["B"] = new("bef64550-0992-4b59-a616-1acaa2e24065"), ["C"] = new("4d1d1719-6bd9-4357-9378-a1d77871e0fd"),
        ["D"] = new("93ddaf87-08af-4bb9-b48f-87994feec729"), ["E"] = new("ba55593e-d70c-410c-ba60-6e935aa1c169"), ["F"] = new("99509457-fdd5-40cf-a4cd-522b20acdd64"),
        ["G"] = new("64aa0034-0c4d-400a-b048-d40e47637914"), ["H"] = new("098420cf-d8fe-4c71-939b-fc441b9ffcae"), ["J"] = new("750b510b-4034-403d-afa7-436272cffa36"),
        ["K"] = new("88529a68-7b86-489c-9709-87a1da8a00f8"), ["O"] = new("fa80b19d-866f-40e3-85f3-0847d56825e0"), ["P"] = new("356b1df0-d24b-4764-adf7-f346b0be2af9"),
        ["Q"] = new("0954f62b-8ce0-4e75-b968-f44653dbb242"), ["R"] = new("451baa80-7503-48d3-8c39-ff293fe0bad9"),
    };

    public override string Name => "rebar_shape";
    public override string Group => "reinforcement";
    public override string Title => "rebar shape in the project library: segments with dimensions and bends";
    public override string Synonyms => "bend shape, stirrup shape, rebar shape, L-shaped bar, U-shaped bar, shape of rebar";
    public override Type UniqueByName => typeof(RebarShape);
    public override bool Is(Element e) => e is RebarShape;

    static Field Hook(string name, string where) => new(name, Kind.Group, $"Which hook this shape has at the {where}. null: none")
    {
        Optional = true, None = true,
        Item = [new("angle_deg", Kind.Number, "By how much it is bent, degrees") { Whole = true, Min = 1, Max = 180 },
            new("side", Kind.Choice, "Which way, looking from the end of the bar outward with the shape in front of your eyes: left, right") { Options = Sides.Keys() }],
    };

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name: the shape number from the list, for example '21'"),
        new("as", Kind.Choice, "bar: a main or detailing bar, tie: a stirrup or cross tie") { Options = RebarKind.Uses.Keys(), Optional = true, Otherwise = "bar" },
        new("segments", Kind.List, "Straight segments in order")
        {
            Ordered = true, Filled = true,
            Item =
            [
                new("size", Kind.Text, "Dimension name: A, B, C… One dimension can belong to several segments: a stirrup has A, B, A, B"),
                Field.Mm("length_mm", "Length by the outer faces until the bar has its own", 1),
                new("turn_deg", Kind.Number, "By how much it is turned from the previous segment: greater than zero is to the left. The first has none") { Min = -179, Max = 179, Optional = true, None = true },
            ],
        },
        Hook("start_hook", "start"), Hook("end_hook", "end"),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, s) = (e.Document, (RebarShape)e);
        JsonNode? HookAt(int end) => s.GetDefaultHookAngle(end) is > 0 and var angle ? new JsonObject { ["angle_deg"] = angle, ["side"] = Sides.Key(s.GetDefaultHookOrientation(end)) } : null;
        return new() { ["name"] = s.Name, ["as"] = RebarKind.Uses.Key(s.RebarStyle), ["segments"] = Segments(doc, s), ["start_hook"] = HookAt(0), ["end_hook"] = HookAt(1) };
    }

    static JsonNode Segments(Document doc, RebarShape s)
    {
        if (s.GetMultiplanarDefinition() is not null) return "3D shape: not bent in one plane";
        if (s.GetRebarShapeDefinition() is not RebarShapeDefinitionBySegments d) return "shape of an arc, or a spiral";
        var rows = new JsonArray();
        UV? before = null;
        for (int i = 0; i < d.NumberOfSegments; i++)
        {
            var all = d.GetSegment(i).GetConstraints();
            if (all.Count != 2 || all.OfType<RebarShapeConstraintFixedSegmentDir>().FirstOrDefault() is not { Direction: { } way }
                || all.OfType<RebarShapeConstraintSegmentLength>().FirstOrDefault() is not { } length)
                return "the segments are tied by more than lengths: projections, variable angles";
            if (d.GetParameterFormula(length.GetParamId()).Length > 0) return "the dimensions are tied by formulas";
            rows.Add((JsonNode)new JsonObject
            {
                ["size"] = doc.GetElement(length.GetParamId())?.Name, ["length_mm"] = d.GetParameterDefaultValue(length.GetParamId()).Mm(),
                ["turn_deg"] = before is null ? null : Math.Round(Math.Atan2(before.CrossProduct(way), before.DotProduct(way)) * 180 / Math.PI, 6) + 0.0,
            });
            before = way;
        }
        return rows;
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, rows, at) = (work.Doc, a.List("segments").Select(r =>
            (Size: r.Text("size"), Length: r.Number("length_mm").Ft(), Turn: r.Has("turn_deg") ? r.Number("turn_deg") : (double?)null, Args: r)).ToList(), a.Where("segments"));
        for (int i = 0; i < rows.Count; i++)
        {
            if (i == 0 != rows[i].Turn is null) throw new Refusal("bad_args",
                i == 0 ? "The first segment has nothing to turn from: remove turn_deg" : "It is not said by how much the segment is turned from the previous one: turn_deg", rows[i].Args.Where("turn_deg"));
            if (rows[i].Turn is { } turn && Math.Abs(turn) < 1) throw new Refusal("bad_args", "The segment goes straight on from the previous one: that is one segment", rows[i].Args.Where("turn_deg"));
            if (rows.FindIndex(r => r.Size == rows[i].Size) is var first && Math.Abs(rows[first].Length - rows[i].Length) > 1e-6) throw new Refusal("bad_args",
                $"Dimension '{rows[i].Size}' is named twice and with different lengths", rows[i].Args.Where("length_mm"));
        }
        var sizes = Sizes(doc, rows.Select(r => r.Size).Distinct().ToList());
        var d = new RebarShapeDefinitionBySegments(doc, rows.Count);
        foreach (var row in rows.DistinctBy(r => r.Size)) d.AddParameter(sizes[row.Size], row.Length);
        var angle = 0.0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Turn is { } turn)
            {
                angle += turn * Math.PI / 180;
                d.AddBendDefaultRadius(i, turn > 0 ? RebarShapeVertexTurn.Left : RebarShapeVertexTurn.Right,
                    Math.Abs(turn) < 89.999 ? RebarShapeBendAngle.Acute : Math.Abs(turn) > 90.001 ? RebarShapeBendAngle.Obtuse : RebarShapeBendAngle.Right);
            }
            d.SetSegmentFixedDirection(i, Math.Cos(angle), Math.Sin(angle));
            d.AddConstraintParallelToSegment(i, sizes[rows[i].Size], true, true);
        }
        if (!d.Complete || !d.CheckDefaultParameterValues(0, 0)) throw new Refusal("bad_args", "With such lengths and turns the shape does not come together", at);
        var hooks = new[] { a.Group("start_hook"), a.Group("end_hook") }.Select(h =>
            (Angle: h?.Whole("angle_deg", 0) ?? 0, Side: h is null ? RebarHookOrientation.Left : Sides.Of(h.Text("side")))).ToArray();
        var made = RebarShape.Create(doc, d, null, RebarKind.Uses.Of(a.Text("as")), StirrupTieAttachmentType.InteriorFace, hooks[0].Angle, hooks[0].Side, hooks[1].Angle, hooks[1].Side, 0);
        made.Name = a.Text("name");
        return made;
    }

    /// <summary>The parameters behind the sizes: those that shapes of the project have already, and new ones for the rest.</summary>
    static Dictionary<string, ElementId> Sizes(Document doc, List<string> names)
    {
        var all = new Dictionary<string, ElementId>();
        foreach (var id in RebarShapeParameters.GetAllRebarShapeParameters(doc)) if (doc.GetElement(id)?.Name is { } name) all.TryAdd(name, id);
        if (names.Where(n => !all.ContainsKey(n)).ToList() is { Count: > 0 } missing)
            ParameterKind.InTemporary(doc, group =>
            {
                foreach (var name in missing)
                    all[name] = RebarShapeParameters.GetOrCreateElementIdForExternalDefinition(doc,
                        (ExternalDefinition)group.Definitions.Create(new ExternalDefinitionCreationOptions(name,
                        SpecTypeId.ReinforcementLength) { GUID = Common.GetValueOrDefault(name, Guid.NewGuid()) }));
            });
        return all;
    }

    /// <summary>What a shape is made of Revit does not let change.</summary>
    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("as", "segments", "start_hook", "end_hook")) return false;
        Rename(e, a);
        return true;
    }
}
