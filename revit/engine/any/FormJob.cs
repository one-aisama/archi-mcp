using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Floors and roofs by a form. Revit has them only as buttons, and what those make cannot be told apart by programs. So here
/// they are ordinary floors and roofs, worked out from the form; their numbers in the project come from it, and by these the
/// same request finds them again when the form has changed.
/// </summary>
sealed class FormSlabsJob : Job
{
    const double Steep = 60;

    public override string Name => "job.slabs_by_form";
    public override string Title => "Floors from the sections of a form at levels, and a roof on its top faces. The form has changed: the same request rebuilds them";
    public override string Synonyms => "floors from form, floors by mass, floors by building shape, mass floors";
    public override Field[] Fields =>
    [
        Form.Field,
        new("floors", Kind.Group, "Floors: at each level that crosses the form, a slab along its section")
        {
            Optional = true,
            Item =
            [
                Field.Ref<FloorType>("type", "Floor type", t => !((FloorType)t).IsFoundationSlab),
                new("levels", Kind.Texts, "Only at these levels: ids or names") { Optional = true },
                Field.Mm("top_mm", "Slab top from the level") with { Optional = true, Otherwise = 0 },
                Field.Mm("inset_mm", "How far the slab edge is set inward from the form surface", 0) with { Optional = true, Otherwise = 0 },
            ],
        },
        new("roof", Kind.Group, "Roof: adjacent faces become one")
        {
            Optional = true,
            Item =
            [
                Field.Ref<RoofType>("type", "Roof type, glazing is allowed"),
                new("faces", Kind.List, $"On which faces, one point on each. Not named: on all that face up and are less steep than {Steep}°") { Optional = true, Filled = true, Item = [Form.At] },
                new("side", Kind.Choice, "Which side of the roof lies on the faces: top: the top side, the roof is entirely inside the form; bottom: the bottom side, it is entirely above the form") { Options = ["top", "bottom"], Optional = true, Otherwise = "top" },
                Field.Ref<Level>("level", "Roof level; not named: the nearest one below it") with { Optional = true },
            ],
        },
        OverHand,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        if (!a.Has("floors") && !a.Has("roof")) throw new Refusal("bad_args", "It is not said what to place: floors or roof", a.At);
        var (doc, form, told) = (work.Doc, work.Get<Element>(a, "form"), new JsonObject());
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        static string Called(Work work, Element e) => work.IdOf(e) ?? e.Id.Value.ToString();
        string Number(string what, int piece) => $"{Called(work, form)}/{what}{(piece == 0 ? "" : $"/{piece + 1}")}";

        JobStep Slab(string kind, string id, JsonObject values)
        {
            values["id"] = id;
            bool there = work.ById(id) is not null;
            if (there && a.Has("over_hand_changes")) values["over_hand_changes"] = a.Flag("over_hand_changes");
            return new(kind + (there ? ".change" : ".create"), values);
        }
        void Left(string what, int from)
        {
            for (int i = from; work.ById(Number(what, i)) is { } old; i++) also.Add($"'{Number(what, i)}' is no longer on the form but remains: {work.Words(old)}. If not needed: element.delete");
        }

        if (a.Group("floors") is { } floors)
        {
            var (type, body, rows) = (work.Get<FloorType>(floors, "type"), Whole(form, a), new JsonArray());
            double low = body.Edges.Cast<Edge>().Min(e => e.Tessellate().Min(p => p.Z)), high = body.Edges.Cast<Edge>().Max(e => e.Tessellate().Max(p => p.Z)), up = floors.Number("top_mm").Ft(), near = Sheet.LengthTolerance.Ft();
            var named = floors.Texts("levels").Select((n, i) => (Level)(work.Find(n, typeof(Level)) ?? throw new Refusal("not_found", $"Level '{n}' is not in the model", $"{floors.Where("levels")}[{i}]"))).ToList();
            foreach (var level in levels)
            {
                // Where there is a slab is said by the level, and top_mm only moves it: one that lies under the finished floor is there on the lowest level too.
                double at = level.ProjectElevation, z = Math.Max(at + up, low);
                bool crosses = at > low - near && at < high - near;
                if (named.Any(l => l.Id == level.Id) && !crosses) throw new Refusal("bad_args", $"There is no form at level '{level.Name}': it runs from {low.Mm()} to {high.Mm()} mm", floors.Where("levels"));
                if (named.Count > 0 && named.All(l => l.Id != level.Id)) continue;
                if (crosses && z > high - near) throw new Refusal("bad_args", $"At level '{level.Name}' the slab top would be above the form: it runs from {low.Mm()} to {high.Mm()} mm. Lower the slab or name other levels in levels", floors.Where("top_mm"));
                var pieces = crosses ? InOrder(a.Seen("form", () => Section(body, z)), p => p[0]) : [];
                double inset = floors.Number("inset_mm").Ft();
                for (int i = 0; i < pieces.Count; i++)
                {
                    var outline = inset == 0 ? pieces[i] : floors.Seen("inset_mm", () => pieces[i].Select((f, k) => f.Led(k == 0 ? inset : -inset)).ToList());
                    var step = Slab("floor", Number(Called(work, level), i), new()
                    {
                        ["type"] = type.UniqueId, ["level"] = level.UniqueId, ["top_mm"] = floors.Number("top_mm"), ["contour_mm"] = outline[0].Json(0),
                        ["holes"] = new JsonArray(outline.Skip(1).Select(h => (JsonNode)new JsonObject { ["contour_mm"] = h.Json(0) }).ToArray()),
                    });
                    yield return step;
                    rows.Add(Row(work, step, level));
                }
                Left(Called(work, level), pieces.Count);
            }
            if (rows.Count == 0) throw new Refusal("bad_args", $"No level crosses the form: it runs from {low.Mm()} to {high.Mm()} mm", floors.At);
            (told["floors"], told["floors_m2"]) = (rows, Wire.Tidy(rows.Sum(r => (double)r!["area_m2"]!)));
        }

        if (a.Group("roof") is { } roof)
        {
            var (type, top, rows) = (work.Get<RoofType>(roof, "type"), roof.Text("side") == "top", new JsonArray());
            var faces = roof.Has("faces") ? Form.Asked(work, form, roof.List("faces")) : Form.Faces(form).Where(f => Form.Normal(f, Surfaces.Middle(f)).Z > Math.Cos(Steep * Math.PI / 180)).ToList();
            if (faces.Count == 0) throw new Refusal("bad_args", $"The form has no faces that face up and are less steep than {Steep}°: name the needed ones in faces", roof.At);
            if (faces.Any(f => f is not PlanarFace)) throw new Refusal("not_supported", "One of these faces is curved. A vault is placed by roof_extrusion.create: with a line in a section, extruded sideways", roof.Where("faces"));
            var groups = InOrder(roof.Seen("faces", () => Together(faces.Cast<PlanarFace>()).Select(g => (Faces: g, Outline: Plan.Shapes(g))).ToList()), g => g.Outline[0]);
            for (int i = 0; i < groups.Count; i++)
            {
                var pitches = groups[i].Faces.Select(Pitch.Of).ToList();
                if (groups[i].Outline is not [var outline]) throw new Refusal("not_supported", "There is a hole in these faces. The roof is built solid, and roof_opening.create makes the hole: name the faces so that there is no hole between them", roof.Where("faces"));
                var slopes = outline.Sides.Select(s => s is Arc ? 0 : RoofKind.Slope(pitches, (s.GetEndPoint(0), s.GetEndPoint(1))) ?? 0);
                var first = pitches.MinBy(p => p.Low)!;
                // The roof is told by its lower side, and that lies under the upper one by the thickness across the slope.
                double low = first.Low - (top ? (type.GetCompoundStructure()?.GetWidth() ?? 0) / first.Normal.Z : 0);
                var level = roof.Has("level") ? work.Get<Level>(roof, "level") : levels.LastOrDefault(l => l.ProjectElevation <= first.Low + Sheet.LengthTolerance.Ft()) ?? levels[0];
                var step = Slab("roof", Number("roof", i), new()
                {
                    ["type"] = type.UniqueId, ["level"] = level.UniqueId, ["bottom_mm"] = (low - level.ProjectElevation).Mm(), ["contour_mm"] = Figure.Json(outline.Sides, 0),
                    ["slopes"] = new JsonArray(slopes.Select(s => (JsonNode)new JsonObject { ["slope_deg"] = s }).ToArray()),
                });
                yield return step;
                var made = (FootPrintRoof)doc.GetElement(step.Element);
                var sides = GlazedRoof.Is(type) ? new GlazedRoof(made).Slopes : new Slab(made) is var slab && top ? slab.Upper.Select(Pitch.Of).ToList() : slab.Lower.Select(Pitch.Of).ToList();
                if (sides.Count != pitches.Count || !pitches.All(p => sides.Any(s => Math.Abs(s.Normal.DotProduct(p.Normal)) > 1 - 1e-9 && Math.Abs((s.Edges[0].A - p.Edges[0].A).DotProduct(p.Normal)).Mm() <= 1)))
                    throw new Refusal("not_supported", "A roof with slopes from its sides did not fit these faces: their slopes start at different heights or not from a horizontal side. Name one slope at a time in faces" + (top ? " or lay the roof on its underside: side bottom" : ""), roof.Where("faces"));
                rows.Add(Row(work, step, level));
            }
            Left("roof", groups.Count);
            told["roofs"] = rows;
        }
        yield return new(told);
    }

    static JsonObject Row(Work work, JobStep step, Level level)
    {
        var e = work.Doc.GetElement(step.Element);
        return new() { ["element"] = work.NameOf(e), ["level"] = level.Name, ["area_m2"] = e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED) is { } area ? Surfaces.Square(area.AsDouble()) : null };
    }

    /// <summary>From the left to the right on the plan, so that the numbers stay with their places when the form is changed.</summary>
    static List<T> InOrder<T>(IEnumerable<T> all, Func<T, Figure> outline) => all.OrderBy(p => Math.Round(outline(p).Left.Mm())).ThenBy(p => Math.Round(outline(p).Low.Mm())).ToList();

    /// <summary>All the bodies of the form as one.</summary>
    static Solid Whole(Element form, Args a)
    {
        var bodies = Plan.Bodies(form).ToList();
        if (bodies.Count == 0) throw new Refusal("bad_args", "This form has no solid", a.Where("form"));
        try { return bodies.Skip(1).Aggregate(bodies[0], (one, other) => BooleanOperationsUtils.ExecuteBooleanOperation(one, other, BooleanOperationsType.Union)); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new Refusal("not_supported", "Revit does not combine the solids of this form into one, and the section cannot be calculated", a.Where("form")); }
    }

    /// <summary>What a level plane cuts out of the body: the lower side of all that is above. Every piece with its holes.</summary>
    static List<List<Figure>> Section(Solid body, double z)
    {
        using var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new(0, 0, z));
        var above = body.Edges.Cast<Edge>().All(e => e.Evaluate(0).Z.Mm() >= z.Mm() - Sheet.LengthTolerance) ? body : BooleanOperationsUtils.CutWithHalfSpace(body, plane);
        var pieces = Plan.Pieces(above.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z < -1 + 1e-9 && Math.Abs(f.Origin.Z - z).Mm() <= Sheet.LengthTolerance));
        // Its faces are good only while it is there itself.
        GC.KeepAlive(above);
        return pieces;
    }

    /// <summary>Faces that go on from one another make one roof.</summary>
    static List<List<PlanarFace>> Together(IEnumerable<PlanarFace> faces)
    {
        var groups = new List<List<PlanarFace>>();
        foreach (var face in faces)
        {
            var near = groups.Where(g => g.Any(f => Plan.Adjoin(f, face))).ToList();
            groups.RemoveAll(near.Contains);
            groups.Add([.. near.SelectMany(g => g), face]);
        }
        return groups;
    }
}
