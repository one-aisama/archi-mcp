using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A hole through a beam, a brace or a column, rectangular or round, drawn in the middle plane of its section.</summary>
sealed class FrameOpeningKind : ElementKind
{
    public override string Name => "frame_opening";
    public override string Group => "structures";
    public override string Title => "opening in a beam, brace or column";
    public override string Synonyms => "hole in beam, pipe through beam, opening in column, web opening, beam penetration";
    public override bool Is(Element e) => e is Opening { Host: FamilyInstance };

    public override Field[] Fields =>
    [
        Field.Ref<FamilyInstance>("host", "Beam, brace or column", Framed) with { Moves = true },
        new("through", Kind.Choice, "Through what: for a beam side: from the side, top: from top down; for a column x or y: along its local axis") { Options = ["side", "top", "x", "y"], Moves = true },
        Field.Mm("at_mm", "Middle of the opening along the element: from the beam start or from the column bottom") with { Moves = true },
        Field.Mm("across_mm", "Middle of the opening from the middle of the section: up (side), left (top), along the other local axis for a column") with { Optional = true, Moves = true },
        Field.Mm("width_mm", "Size along the element", 1) with { Optional = true, Moves = true },
        Field.Mm("height_mm", "Size across", 1) with { Optional = true, Moves = true },
        Field.Mm("diameter_mm", "Or the diameter of a round opening", 1) with { Optional = true, Moves = true },
    ];

    static bool Framed(Element e) => e is FamilyInstance i && i.Category?.BuiltInCategory is BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns;

    /// <summary>The own directions of a host: along it, and the two its section is measured in, each with the middle of the section.</summary>
    sealed record Frame(XYZ Origin, XYZ Axis, XYZ First, XYZ Second, bool Column)
    {
        /// <summary>The direction the hole goes through, and the one across it in the plane of the profile.</summary>
        public (XYZ Normal, XYZ Across) Of(string through) => through is "side" or "y" ? (First, Second) : (Second, First);
    }

    static Frame Framing(Work work, FamilyInstance host, string at)
    {
        var words = work.Words(host);
        XYZ origin, axis, first, second;
        var column = host.Location is LocationPoint;
        if (column)
        {
            var box = host.get_BoundingBox(null)!;
            var point = ((LocationPoint)host.Location).Point;
            (origin, axis, first, second) = (new XYZ(point.X, point.Y, box.Min.Z), XYZ.BasisZ, host.FacingOrientation, host.HandOrientation);
        }
        else if (host.Location is LocationCurve { Curve: Line line })
        {
            (origin, axis) = (line.GetEndPoint(0), line.Direction);
            var side = XYZ.BasisZ.CrossProduct(axis);
            if (side.GetLength() < 1e-6) throw new Refusal("not_supported", $"'{words}' stands vertically", at);
            var turn = host.get_Parameter(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE)?.AsDouble() ?? 0;
            first = Transform.CreateRotation(axis, turn).OfVector(side.Normalize());
            second = axis.CrossProduct(first).Normalize();
        }
        else throw new Refusal("not_supported", $"Archi makes openings only in straight beams and columns, and '{words}' is not straight", at);
        // The middle of the section does not have to lie on the line the element was drawn by.
        var points = Bodies.Of(host).SelectMany(s => s.Faces.Cast<Face>()).SelectMany(f => f.Triangulate().Vertices).ToList();
        XYZ Middle(XYZ along) => along * ((points.Max(p => (p - origin).DotProduct(along)) + points.Min(p => (p - origin).DotProduct(along))) / 2);
        return new Frame(origin + Middle(first) + Middle(second), axis, first, second, column);
    }

    public override JsonObject Read(Work work, Element e)
    {
        var opening = (Opening)e;
        var host = (FamilyInstance)opening.Host;
        var frame = Framing(work, host, "host");
        var curves = opening.BoundaryCurves?.Cast<Curve>().ToList() ?? throw new Refusal("not_supported", $"Revit does not give the contour of opening '{work.Words(e)}'");
        var points = curves.SelectMany(c => c.Tessellate()).ToList();
        double Spread(XYZ d) => points.Max(p => p.DotProduct(d)) - points.Min(p => p.DotProduct(d));
        var through = Spread(frame.First) < Spread(frame.Second) ? (frame.Column ? "y" : "side") : (frame.Column ? "x" : "top");
        var (_, across) = frame.Of(through);
        var round = curves.All(c => c is Arc);
        // The exact ends of a circle: its centre and radius.
        var arc = curves[0] as Arc;
        double Along(XYZ d, bool high) => round ? (arc!.Center - frame.Origin).DotProduct(d) + (high ? arc.Radius : -arc.Radius)
            : high ? points.Max(p => (p - frame.Origin).DotProduct(d)) : points.Min(p => (p - frame.Origin).DotProduct(d));
        double a0 = Along(frame.Axis, false), a1 = Along(frame.Axis, true), c0 = Along(across, false), c1 = Along(across, true);
        var box = !round && curves.Count == 4 && curves.All(c => c is Line l && Math.Min(Math.Abs(l.Direction.DotProduct(frame.Axis)), Math.Abs(l.Direction.DotProduct(across))) < 1e-6);
        const string Odd = "the contour is not rectangular and not round";
        return new()
        {
            ["host"] = host.UniqueId, ["through"] = through, ["at_mm"] = Wire.Tidy(((a0 + a1) / 2).Mm()), ["across_mm"] = Wire.Tidy(((c0 + c1) / 2).Mm()),
            ["width_mm"] = round ? null : box ? Wire.Tidy((a1 - a0).Mm()) : Odd, ["height_mm"] = round ? null : box ? Wire.Tidy((c1 - c0).Mm()) : Odd,
            ["diameter_mm"] = round ? Wire.Tidy((c1 - c0).Mm()) : null,
        };
    }

    public override Element Create(Work work, Args a)
    {
        var host = work.Get<FamilyInstance>(a, "host");
        var frame = Framing(work, host, a.Where("host"));
        var through = a.Text("through");
        if (frame.Column != through is "x" or "y") throw new Refusal("bad_args", frame.Column ? "A column takes through: x or y" : "A beam takes through: side or top", a.Where("through"));
        var round = a.Has("diameter_mm");
        if (round == (a.Has("width_mm") || a.Has("height_mm")) || !round && !(a.Has("width_mm") && a.Has("height_mm")))
            throw new Refusal("bad_args", "Name width_mm and height_mm, or a single diameter_mm", a.Where("diameter_mm"));
        var (_, across) = frame.Of(through);
        var centre = frame.Origin + frame.Axis * a.Number("at_mm").Ft() + across * (a.Has("across_mm") ? a.Number("across_mm").Ft() : 0);
        var profile = new CurveArray();
        if (round)
        {
            var r = a.Number("diameter_mm").Ft() / 2;
            profile.Append(Arc.Create(centre, r, 0, Math.PI, frame.Axis, across));
            profile.Append(Arc.Create(centre, r, Math.PI, 2 * Math.PI, frame.Axis, across));
        }
        else
        {
            XYZ w = frame.Axis * (a.Number("width_mm").Ft() / 2), h = across * (a.Number("height_mm").Ft() / 2);
            XYZ[] corners = [centre - w - h, centre + w - h, centre + w + h, centre - w + h];
            for (var i = 0; i < 4; i++) profile.Append(Line.CreateBound(corners[i], corners[(i + 1) % 4]));
        }
        var face = through switch { "side" => Autodesk.Revit.Creation.eRefFace.CenterY, "top" => Autodesk.Revit.Creation.eRefFace.CenterZ, "x" => Autodesk.Revit.Creation.eRefFace.CenterX, _ => Autodesk.Revit.Creation.eRefFace.CenterY };
        return work.Stage.Put(work.Doc.Create.NewOpening(host, profile, face), host);
    }

    // A sketch is not rewritten in place.
    public override bool Change(Work work, Element e, Args a) => false;

    protected override bool Cuts(Work work, Element e)
    {
        var values = ReadBack(work, e);
        var host = (FamilyInstance)((Opening)e).Host;
        var frame = Framing(work, host, "host");
        var (normal, across) = frame.Of(values["through"]!.GetValue<string>());
        var centre = frame.Origin + frame.Axis * values["at_mm"]!.GetValue<double>().Ft() + across * values["across_mm"]!.GetValue<double>().Ft();
        var through = Line.CreateBound(centre - normal * 10, centre + normal * 10);
        return Bodies.Of(host).All(s => s.IntersectWithCurve(through, new SolidCurveIntersectionOptions()).SegmentCount == 0);
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var through = Cuts(work, e);
        s.Add("cut_through", true, through, through);
    }
}
