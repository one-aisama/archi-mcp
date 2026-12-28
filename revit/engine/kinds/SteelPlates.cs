using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Steel;
using Autodesk.AdvanceSteel.Modeler;
using CA = Autodesk.AdvanceSteel.CADAccess;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;
using G = Autodesk.AdvanceSteel.Geometry;
using M = Autodesk.AdvanceSteel.Modelling;

namespace Archi.Revit.Engine;

/// <summary>A steel plate of any outline on any plane.</summary>
sealed class SteelPlateKind : ElementKind
{
    public override string Name => "steel_plate";
    public override string Group => "steel";
    public override string Title => "steel plate by contour: gusset, stiffener, cover plate, base plate";
    public override string Synonyms => "gusset, stiffener, steel sheet, shaped plate, small plate, plate, gusset plate";
    public override bool Is(Element e) => Steel.Is(e, GeomObjectType.Plate);

    const string ByMiddle = "the contour is neither on a face nor in the middle of the thickness";

    public override Field[] Fields =>
    [
        PlaneFigure.Field("corners_mm", "Plate contour"),
        Field.Mm("thickness_mm", "Thickness", 0.5, 500),
        Field.Numbers("toward_mm", 3, "Any point [x, y, z] on the side of the contour plane where the body of the plate lies. null: the contour in the middle of the thickness") with { Optional = true, None = true,
            Moves = true },
        Field.Ref<Material>("material", "Material") with { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (flat, thick, share, up) = Steel.Look(work.Doc, () => Its(work, e) is var p ? (Outline(e, p), p.Thickness, p.Portioning, Steel.Way(p.PlateNormal)) : default);
        if (flat is null) throw new Refusal("not_supported", $"'{work.Words(e)}' is a bent plate or a complex contour");
        // Where the body lies: along the normal, against it or on both sides.
        JsonNode? toward = Math.Abs(share - 0.5) < 1e-6 ? null : share is > 1e-6 and < 1 - 1e-6 ? ByMiddle : Facts.Mm(Toward(e, flat, share > 0.5 ? up : -up, thick));
        return new() { ["corners_mm"] = flat.Json(), ["thickness_mm"] = Wire.Tidy(thick), ["toward_mm"] = toward,
            ["material"] = work.Doc.GetElement(e.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.UniqueId };
    }

    /// <summary>
    /// The library keeps a polygon with sharp corners, and an arc is one or more of them made round. So the polygon alone is not
    /// the outline: this is the one with its arcs.
    /// </summary>
    static G.Polyline3d Drawn(M.PlateBase p) => p.GetOuterContour(new G.Matrix3d(), false, true, BodyContext.eBodyContext.kNormal);

    /// <summary>The outline as it was asked. A corner that steel.cut has made round or cut off is sharp in it: that is a cut.</summary>
    static PlaneFigure? Outline(Element e, M.PlateBase p)
    {
        var cut = SteelCuts.Of(e).OfType<M.PlateFeatVertFillet>().Select(f => f.VertexIndex).ToList();
        if (cut.Count == 0) return Steel.Figure(Drawn(p));
        var sides = Steel.Curves(Drawn(p)).ToList();
        p.GetBaseContourPolygon(0, out G.Point3d[] all);
        var corners = all.Select(Steel.Ft).ToList();
        foreach (var i in cut.Where(i => i < corners.Count))
        {
            XYZ corner = corners[i], before = corners[(i + corners.Count - 1) % corners.Count], after = corners[(i + 1) % corners.Count];
            bool On(XYZ point, XYZ side) => point.DistanceTo(corner).Mm() > 0.01 && Line.CreateBound(corner, side).Distance(point).Mm() < 0.01;
            // What the cut has left there goes from one side of the corner to the other.
            var at = sides.FindIndex(c => (c.GetEndPoint(0), c.GetEndPoint(1)) is var (a, b) && (On(a, before) && On(b, after) || On(a, after) && On(b, before)));
            if (at < 0) continue;
            var (from, to) = (sides[at].GetEndPoint(0), sides[at].GetEndPoint(1));
            sides = [.. sides.Skip(at + 1), .. sides.Take(at)];
            if (sides[^1] is Line last) (from, sides) = (last.GetEndPoint(0), sides[..^1]);
            if (sides.Count > 0 && sides[0] is Line first) (to, sides) = (first.GetEndPoint(1), sides[1..]);
            sides.AddRange([Line.CreateBound(from, corner), Line.CreateBound(corner, to)]);
        }
        return PlaneFigure.Of(sides);
    }

    /// <summary>Corners that steel.cut has made round or cut off. The library makes the arcs of an outline the same way, so which are cuts is written in the plate.</summary>
    const string CutCorners = "cut_corners";
    /// <summary>An arc of the outline and not a cut. A corner cut off straight is always a cut, also in a copy, where cuts have other ids than the note.</summary>
    public static bool Draws(Element e, CT.FeatureObject f) => f is M.PlateFeatVertFillet { FilletType: not CA.FilerObject.eFilletTypes.kFilletStraight } && f.GetUniqueId().ToString() is var id
        && (Note.Read(e)?[CutCorners] is not JsonArray cut || cut.All(c => c!.GetValue<string>() != id));
    public static void Remember(Element e, IEnumerable<Guid> corners)
    {
        var note = Note.Read(e) ?? [];
        note[CutCorners] = new JsonArray(corners.Select(c => (JsonNode)c.ToString()).ToArray());
        Note.Write(e, note);
    }

    /// <summary>The asked point while it still lies on the side of the body, otherwise one on the other face.</summary>
    static XYZ Toward(Element e, PlaneFigure flat, XYZ way, double thick)
    {
        if (Note.Read(e)?["toward_mm"] is JsonArray told && new XYZ(told[0]!.GetValue<double>().Ft(), told[1]!.GetValue<double>().Ft(), told[2]!.GetValue<double>().Ft()) is var asked
            && flat.From(asked) * flat.Normal.DotProduct(way) > 0) return asked;
        return flat.Middle + way * thick.Ft();
    }

    public override Element? Twin(Work work, Args asked)
    {
        Steel.Meant(asked);
        var corner = PlaneFigure.Asked(asked, "corners_mm").Corners[0];
        return Steel.Twin(work, this, BuiltInCategory.OST_StructConnectionPlates, asked, o =>
        {
            if (o is not M.Plate p || Math.Abs(p.Thickness - asked.Number("thickness_mm")) > Sheet.LengthTolerance) return false;
            p.GetBaseContourPolygon(0, out G.Point3d[] sharp);
            return sharp.Any(c => Steel.Ft(c).DistanceTo(corner).Mm() < 1) || Steel.Curves(Drawn(p)).Any(c => c.Distance(corner).Mm() < 1);
        });
    }

    static M.Plate Its(Work work, Element e) => Steel.Of<M.Plate>(e) ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is a bent plate: it cannot be described by corners");

    /// <summary>The share of the thickness that lies where the normal of the plate looks.</summary>
    static double Share(PlaneFigure flat, XYZ normal, Args a)
    {
        if (!a.Has("toward_mm")) return 0.5;
        var off = flat.From(a.Point3("toward_mm"));
        if (Math.Abs(off).Mm() < 1) throw new Refusal("bad_args", "The point lies on the contour plane itself: it does not tell on which side the body is", a.Where("toward_mm"));
        return off * flat.Normal.DotProduct(normal) > 0 ? 1 : 0;
    }

    public override void Meant(Work work, Element element, Args asked) => Steel.Meant(asked);

    public override Element Create(Work work, Args a)
    {
        Steel.Meant(a);
        var flat = PlaneFigure.Asked(a, "corners_mm");
        var id = Steel.Do(work, a.At, () =>
        {
            var p = flat.Figure.HasArcs ? M.Plate.Create(Steel.Line(flat)) : new M.Plate(new G.Plane(Steel.Mm(flat.Plane.Origin), Steel.Way(flat.Normal)), flat.Corners.Select(Steel.Mm).ToArray());
            p.Thickness = a.Number("thickness_mm");
            p.Portioning = Share(flat, Steel.Way(p.PlateNormal), a);
            p.WriteToDb();
            return p.GetUniqueId();
        });
        var made = work.Stage.Put(Steel.Made(work.Doc, id, a.At));
        Dress(made, work, a);
        return made;
    }

    static void Dress(Element e, Work work, Args a)
    {
        if (a.New("material")) e.Set(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM, work.Get<Material>(a, "material").Id, a.Where("material"));
        if (!a.New("toward_mm")) return;
        var note = Note.Read(e) ?? [];
        note["toward_mm"] = a.Json["toward_mm"]?.DeepClone();
        Note.Write(e, note);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        Steel.Meant(a);
        var flat = PlaneFigure.Asked(a, "corners_mm");
        // The plane of a plate is given to it only when it is made.
        if (a.New("corners_mm") && Steel.Look(work.Doc, () => Outline(e, Its(work, e)))?.SharesPlane(flat) != true) return false;
        List<Guid>? cut = null;
        if (a.AnyNew("corners_mm", "thickness_mm", "toward_mm"))
            Steel.Do(work, a.At, () =>
            {
                var p = Its(work, e);
                if (a.New("corners_mm")) cut = Redraw(work, e, p, flat, a);
                if (a.New("thickness_mm")) p.Thickness = a.Number("thickness_mm");
                if (a.New("toward_mm")) p.Portioning = Share(flat, Steel.Way(p.PlateNormal), a);
                if (a.AnyNew("thickness_mm", "toward_mm")) Drill(work, e, p, a);
            });
        if (cut is not null) Remember(e, cut);
        Dress(e, work, a);
        return true;
    }

    /// <summary>
    /// Another outline on the same plane, taken over the way Revit does it with a sketch: the library names the cuts that have no
    /// place in it, and round corners that it does not have are among them. A corner that was cut and is still there is cut again.
    /// </summary>
    /// <returns>The corners that are cut now.</returns>
    static List<Guid> Redraw(Work work, Element e, M.Plate p, PlaneFigure flat, Args a)
    {
        var were = SteelCuts.Of(e).Select(c => (Id: c.GetUniqueId(), Told: SteelCuts.Tell(p, c))).ToList();
        p.SetOuterContour(Steel.Line(flat), out var gone, out _);
        foreach (var id in gone?.ToList() ?? []) CA.DatabaseManager.Open(id)?.DelFromDb();
        var left = SteelCuts.Of(e).ToDictionary(c => c.GetUniqueId());
        var corners = left.Where(c => c.Value is M.PlateFeatVertFillet).Select(c => c.Key).ToList();
        foreach (var (id, told) in were.Where(w => !left.ContainsKey(w.Id)))
            if (told is ("corner", var values) && SteelCuts.Args("corner", values, a.At) is var cut && flat.Corners.Any(c => c.DistanceTo(cut.Point3("at_mm")).Mm() < 1))
            {
                corners.Add(SteelCuts.Make(p, "corner", cut, a).GetUniqueId());
                work.Say($"The plate corner is cut anew: the cut was {id}, now {corners[^1]}");
            }
            else work.Say($"In the new contour there is no place for cut {id}, and it is gone");
        return corners;
    }

    /// <summary>Holes that steel.cut has made go in from a face of the plate and as deep as it was, so with other faces they are made anew.</summary>
    static void Drill(Work work, Element e, M.Plate p, Args a)
    {
        foreach (var hole in SteelCuts.Of(e).OfType<M.ConnectionHolePlate>().ToList())
        {
            if (SteelCuts.Tell(p, hole) is not ("holes", var values)) continue;
            var was = hole.GetUniqueId();
            p.DelFeature(hole);
            var again = SteelCuts.Make(p, "holes", SteelCuts.Args("holes", SteelCuts.Within(p, values), a.At), a);
            work.Say($"The plate holes are drilled anew for the new thickness: the cut was {was}, now {again.GetUniqueId()}");
        }
    }

    public override string? Loses(Element e) => Steel.Look(e.Document, () =>
    {
        if (Steel.Of<M.Plate>(e) is not { } p) return null;
        var held = Steel.Held(p);
        var gone = new[] { ("bolts", held.Any(o => o is M.ScrewBoltPattern and not M.AnchorPattern)), ("anchors", held.Any(o => o is M.AnchorPattern)), ("welds", held.Any(o => o is M.WeldPattern)),
            ("studs", held.Any(o => o is M.Connector)), ("cuts", IsCut(e, p)) }.Where(w => w.Item2).Select(w => w.Item1).ToList();
        return gone.Count > 0 ? $"{string.Join(", ", gone)} of this plate" : null;
    });
    static bool IsCut(Element e, M.PlateBase p) => p.GetFeatures(true).Select(CA.DatabaseManager.Open).OfType<CT.FeatureObject>().Any(f => !Draws(e, f));

    /// <summary>The body itself: as thick as asked and of the volume that the outline and the thickness give.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (volume, thick, cut) = Steel.Look(work.Doc, () => { var p = Its(work, e); return (p.Volume, p.UpperZPos - p.LowerZPos, IsCut(e, p)); });
        s.Add("body_thickness_mm", a.Json["thickness_mm"]?.DeepClone(), Wire.Tidy(thick), Math.Abs(thick - a.Number("thickness_mm")) <= Sheet.LengthTolerance);
        if (!cut)
        {
            var flat = PlaneFigure.Asked(a, "corners_mm");
            var due = flat.Area * Math.Pow(304.8, 2) * a.Number("thickness_mm");
            // The library makes many short sides of an arc.
            s.Add("body_volume_cm3", Math.Round(due / 1000, 3), Math.Round(volume / 1000, 3), Math.Abs(volume - due) <= due * (flat.Figure.HasArcs ? 0.01 : 1e-5));
        }
        if (e.get_Parameter(BuiltInParameter.STEEL_ELEM_PLATE_EXACT_WEIGHT) is { } kg) s.Add("weight_kg", null, Math.Round(kg.AsDouble(), 2), true);
    }
}
