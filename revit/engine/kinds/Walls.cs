using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class WallElementKind : ElementKind
{
    public override string Name => "wall";
    public override string Group => "walls";
    public override string Title => "wall by two points, straight or arc, with a flat top or its own profile, vertical or slanted";
    public override string Synonyms => "arched doorway, tie the wall to a level, bottom of the wall, "
        + "partition, pier, exterior wall, parapet, gable, arched opening, round opening in wall, "
        + "curved wall, aerated block wall, brick wall, "
        + "interior wall, retaining wall, bay window";
    public override bool Is(Element e) => e is Wall { WallType.Kind: WallKind.Basic, Location: LocationCurve { Curve: Line or Arc { IsBound: true } } } wall && !Stack.Marked(wall);
    public override Field[] Fields =>
    [
        Field.Ref<WallType>("type", "Wall type"), Field.Ref<Level>("level", "Level") with { Moves = true },
        new("start_mm", Kind.Point, "Start [x, y], mm. Where the wall meets another, the end lies on that wall's line (see line), not on its face: Revit itself extends it to the face") { Moves = true },
        new("end_mm", Kind.Point, "End [x, y], mm, the same way") { Moves = true },
        Bulge,
        new("lean_deg", Kind.Number, "Slant from vertical, degrees: plus means the top leans left, looking from start to end, minus right. start_mm and end_mm are then given at the level height") { Min = -85, Max = 85, Optional = true, Otherwise = 0, Moves = true },
        new("line", Kind.Choice, "Which face or axis of the wall passes through the start and end") { Options = [.. WallShape.Planes.Keys], Moves = true },
        new("outside", Kind.Choice, "Which side is outside, looking from start to end") { Options = ["left", "right"], Moves = true },
        Field.Mm("bottom_mm", "Wall base from the level; for a wall with contour_mm it is its lowest point, no need to give it") with { Moves = true, Optional = true, Of = "contour_mm" },
        Field.Mm("height_mm", "Height; for a wall with contour_mm it is between its lowest and highest points, no need to give it", 1, 1e6) with { Optional = true, Of = "contour_mm" },
        new("contour_mm", Kind.Contour, "The wall seen from the side, if it is not a rectangle: gable, sloped, stepped or round top, stepped bottom. Corners in order [along the wall from its start, height from the level], mm. "
            + "The contour runs from the start to the end of the wall. null: a rectangle. " + Figure.Arcs) { Optional = true, None = true, Arcs = true },
        new("holes", Kind.List, "Holes of any shape in the wall itself. For a rectangular opening there is opening.create") { Optional = true, Item = Holed },
        new("structural", Kind.Bool, "Structural") { Optional = true },
        new("free_ends", Kind.Choice, "At which ends the wall meets nothing and stands exactly where given: otherwise Revit pulls its end to the middle of a nearby wall. For insulation, cladding and screens placed as a separate wall") { Options = Ends, Optional = true },
    ];
    static readonly string[] Ends = ["none", "start", "end", "both"];
    static readonly Field[] Holed = [new("contour_mm", Kind.Contour, "Hole corners, as in the wall contour") { Arcs = true }];
    /// <summary>What the drawing of a wall with its own outline hangs on. Revit stretches and shifts it in its own way, so it is drawn again after a change of any of them.</summary>
    static readonly string[] Frame = ["type", "level", "start_mm", "end_mm", "lean_deg", "line", "outside", "bottom_mm", "height_mm", "contour_mm", "holes"];

    public static readonly Field Bulge = new("bulge_mm", Kind.Number, "For an arc, mm: how far the middle departs from the straight line between start and end. Plus is left, looking from start to end, minus right") { Min = -1e7, Max = 1e7, Optional = true, Otherwise = 0, Moves = true };

    public override JsonObject Read(Work work, Element e)
    {
        var wall = (Wall)e;
        var shape = new WallShape(wall);
        var level = (Level)work.Doc.GetElement(wall.LevelId);
        double zero = level.ProjectElevation;
        var (bottom, top) = Heights(wall, shape, zero);
        return new()
        {
            ["type"] = wall.WallType.UniqueId, ["level"] = level.UniqueId, ["start_mm"] = new JsonArray(shape.Start.X, shape.Start.Y), ["end_mm"] = new JsonArray(shape.Finish.X, shape.Finish.Y),
            ["bulge_mm"] = shape.BulgeMm, ["lean_deg"] = shape.LeanDeg, ["line"] = shape.Line, ["outside"] = shape.Outside, ["bottom_mm"] = Wire.Tidy(bottom - zero.Mm()), ["height_mm"] = Wire.Tidy(top - bottom),
            ["contour_mm"] = shape.Odd is { } why ? why : shape.Outline is { IsBox: false } outline ? outline.Json(zero) : null,
            ["holes"] = shape.Cuts.Count > 0 ? HolesOf(wall, shape, zero) : null,
            ["structural"] = wall.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT).AsInteger() == 1,
            ["free_ends"] = Ends[(WallUtils.IsWallJoinAllowedAtEnd(wall, 0) ? 0 : 1) + (WallUtils.IsWallJoinAllowedAtEnd(wall, 1) ? 0 : 2)],
        };
    }

    /// <summary>From where to where the wall goes. When beams or a slab that are joined to it cut it, its faces tell only what is left; the wall is as high as it was, and that Revit keeps.</summary>
    static (double Bottom, double Top) Heights(Wall wall, WallShape shape, double zero)
    {
        if (shape.Outline is not null || shape.Odd is not null || !Joints.Under(wall)) return (shape.BottomMm, shape.TopMm);
        double low = zero + wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble();
        return (low.Mm(), (low + wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble()).Mm());
    }

    /// <summary>In the order they were asked for.</summary>
    static JsonArray HolesOf(Wall wall, WallShape shape, double zero)
    {
        var asked = (Note.Read(wall)?["holes"]?.AsArray() ?? []).Select(h => Figure.Asked(Args.Of(Holed, h!.DeepClone().AsObject(), "holes"), zero)).ToList();
        return new(shape.Cuts.OrderBy(c => asked.FindIndex(c.Is) is var i && i < 0 ? int.MaxValue : i).ThenBy(c => c.Left).ThenBy(c => c.Low).Select(c => (JsonNode)new JsonObject { ["contour_mm"] = c.Json(zero) }).ToArray());
    }

    public override Element Create(Work work, Args a)
    {
        var (type, level) = (work.Get<WallType>(a, "type"), work.Get<Level>(a, "level"));
        var (place, look) = (Middle(type, a), new Look(work, a));
        var wall = work.Stage.Put(Wall.Create(work.Doc, place, type.Id, level.Id, look.High - look.Low, look.Low - level.ProjectElevation, a.Text("outside") == "right", a.Flag("structural")));
        // Before the first regeneration: that is when Revit takes the ends to the walls nearby.
        if (a.TextOr("free_ends") is { } free)
            for (int end = 0; end < 2; end++)
                if (Free(free, end)) WallUtils.DisallowWallJoinAtEnd(wall, end);
        wall.Set(BuiltInParameter.WALL_KEY_REF_PARAM, (int)WallShape.Planes[a.Text("line")], a.Where("line"));
        if (a.Number("lean_deg") != 0)
        {
            Lean(work, wall, a);
            Put(wall, place);
        }
        if (look.Drawn) look.Draw(work, wall, a, place);
        return wall;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var wall = (Wall)e;
        var type = work.Get<WallType>(a, "type");
        FreeTop(work, wall, a);
        if (!Stays(work, wall, a)) return false;
        bool drawn = wall.SketchId != ElementId.InvalidElementId, anew = a.AnyNew("contour_mm", "holes") || drawn && a.AnyNew(Frame);
        var place = anew || a.AnyNew("type", "outside", "line", "start_mm", "end_mm", "bulge_mm", "lean_deg") ? Middle(type, a) : null;
        var look = anew ? new Look(work, a) : null;
        void Heights()
        {
            // The top of a drawn wall may hang on a level: then its own height is not to be written, and it is not needed either.
            if (Top(wall) is not null) return;
            wall.Set(BuiltInParameter.WALL_BASE_OFFSET, look!.Low - work.Get<Level>(a, "level").ProjectElevation, a.Where("bottom_mm"));
            wall.Set(BuiltInParameter.WALL_USER_HEIGHT_PARAM, look.High - look.Low, a.Where("height_mm"));
        }
        if (anew && drawn)
        {
            wall.RemoveProfileSketch();
            // Until it is drawn again it is a rectangle, and what stands in it has to stay inside.
            Heights();
            work.Doc.Regenerate();
        }
        if (a.New("free_ends"))
            for (int end = 0; end < 2; end++) WallJoinEnd.Let(work.Doc, wall, end, !Free(a.Text("free_ends"), end));
        if (a.New("type")) wall.WallType = type;
        if (a.New("outside")) wall.Flip();
        if (a.New("line")) wall.Set(BuiltInParameter.WALL_KEY_REF_PARAM, (int)WallShape.Planes[a.Text("line")], a.Where("line"));
        if (a.New("lean_deg")) Lean(work, wall, a);
        if (place is not null) Lead(work, wall, place);
        if (a.New("level")) wall.Set(BuiltInParameter.WALL_BASE_CONSTRAINT, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (anew) Heights();
        else
        {
            if (a.New("bottom_mm")) wall.Set(BuiltInParameter.WALL_BASE_OFFSET, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
            if (a.New("height_mm")) wall.Set(BuiltInParameter.WALL_USER_HEIGHT_PARAM, a.Number("height_mm").Ft(), a.Where("height_mm"));
        }
        if (look?.Drawn == true) look.Draw(work, wall, a, place!);
        if (a.New("structural")) wall.Set(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT, a.Flag("structural") ? 1 : 0, a.Where("structural"));
        // Whoever names other heights wants the wall no longer under its roof.
        if (a.AnyNew("contour_mm", "bottom_mm", "height_mm")) FitWall.Bring(wall, null);
        return true;
    }

    /// <summary>
    /// Where a wall goes on into another one almost in the same direction, as a straight one into the arc of a rounded corner, Revit
    /// brings both ends to where the axes cross. An arc told by rounded numbers is not quite smooth there, and then that place is
    /// tenths of a millimetre further along the wall; across it nothing moves.
    /// </summary>
    public override IEnumerable<string> Settle(Element e, JsonObject asked, JsonObject real)
    {
        var wall = (Wall)e;
        for (int end = 0; end < 2; end++)
        {
            var field = end == 0 ? "start_mm" : "end_mm";
            if (asked[field] is not JsonArray a || real[field] is not JsonArray r) continue;
            var off = new XYZ(r[0]!.GetValue<double>() - a[0]!.GetValue<double>(), r[1]!.GetValue<double>() - a[1]!.GetValue<double>(), 0);
            if (off.GetLength() is <= Sheet.LengthTolerance or > Drift) continue;
            var way = Way(wall, end);
            if (off.CrossProduct(way).GetLength() > Sheet.LengthTolerance || !WallShape.Met(wall, end).Any(w => Enumerable.Range(0, 2).Any(i => WallShape.Met(w, i).Any(x => x.Id == wall.Id) && Way(w, i).CrossProduct(way).GetLength() < Smooth))) continue;
            asked[field] = r.DeepClone();
            yield return $"{field}: asked [{a[0]}, {a[1]}], stands at [{r[0]}, {r[1]}]: here the wall goes on into another one almost smoothly, and Revit brings their ends to where the axes cross";
        }
    }
    /// <summary>How far, mm, such an end may go, and the sine of the angle that still counts as smooth: about two degrees.</summary>
    const double Drift = 2, Smooth = 0.035;
    static XYZ Way(Wall wall, int end) => Axis(wall).ComputeDerivatives(end, true).BasisX.Normalize();

    static bool Free(string ends, int end) => (Array.IndexOf(Ends, ends) & 1 << end) != 0;

    /// <summary>False when Revit can only make such a wall anew.</summary>
    public static bool Stays(Work work, Wall wall, Args a)
    {
        var line = a.AnyNew("start_mm", "end_mm", "bulge_mm") ? Axis(a) : null;
        // A straight wall that is given an arc silently stays as it is, and so does a curved one that is given a line.
        if (line is not null && line.GetType() != ((LocationCurve)wall.Location).Curve.GetType()) return false;
        // Revit leaves what stands in a wall on the old level, and along an arc of another radius at the old angle instead of the old distance.
        bool bends = line is Arc arc && Math.Abs(arc.Radius.Mm() - (wall.IsStackedWall ? ((Arc)((LocationCurve)wall.Location).Curve).Radius.Mm() : new WallShape(wall).RadiusMm)) > Sheet.LengthTolerance;
        return !bends && !a.New("level") || wall.FindInserts(true, false, true, true).Count == 0;
    }

    public override void Tell(Work work, Element e, JsonObject values) => FitWall.Tell(work, (Wall)e, values);
    public override Action<Element>? Keeps(Element element) => FitWall.Keeps((Wall)element);

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        // A part of a stacked wall is measured by itself. Its holes are told only together with the others, so there the contour is not proved.
        var (wall, shape) = ((Wall)e, new WallShape((Wall)e));
        double asked = work.Get<WallType>(a, "type").Width.Mm(), got = shape.ThicknessMm;
        s.Add("thickness_mm", asked, got, Math.Abs(asked - got) <= Sheet.LengthTolerance);
        if (shape.Outline is null || !a.AnyNew(Frame) || Stack.Of(wall).Walls.Count > 1) return;
        var astray = new Holes(wall).Astray();
        s.Add("cut_by_contour", true, astray is null ? true : astray, astray is null);
    }

    /// <summary>What a wall, also one of glass, is asked to look like from the side. Heights are absolute, feet.</summary>
    public sealed class Look
    {
        /// <summary>Null for a plain rectangle.</summary>
        readonly Figure? outline;
        readonly List<Figure> holes = [];
        readonly double length;
        public readonly double Low, High;
        /// <summary>It is no plain rectangle, so it has to be drawn.</summary>
        public bool Drawn => outline is not null || holes.Count > 0;

        public Look(Work work, Args a)
        {
            double zero = work.Get<Level>(a, "level").ProjectElevation, up = zero;
            length = Plan.At(a.Point("start_mm")).DistanceTo(Plan.At(a.Point("end_mm")));
            if (!a.Has("contour_mm"))
            {
                if (!a.Has("bottom_mm") || !a.Has("height_mm")) throw new Refusal("bad_args", "Give the base and height of the wall, bottom_mm and height_mm, or its contour contour_mm", a.At);
                (Low, High) = (zero + a.Number("bottom_mm").Ft(), zero + (a.Number("bottom_mm") + a.Number("height_mm")).Ft());
            }
            else
            {
                if (!a.New("contour_mm") && a.New("height_mm")) throw new Refusal("bad_args", "The height of this wall is set by its contour: give contour_mm anew. With contour_mm: null the wall is rectangular again, then give both bottom_mm and height_mm", a.Where("height_mm"));
                // Such a wall goes up and down with all that is drawn in it.
                if (!a.New("contour_mm") && a.New("bottom_mm")) up += a.Number("bottom_mm").Ft() - Figure.Asked(a, 0).Low;
                outline = Figure.Asked(a, up);
                if (up != zero) a.Json["contour_mm"] = outline.Json(zero);
                (Low, High) = (outline.Low, outline.High);
                if (Math.Abs(outline.Left).Mm() > Sheet.LengthTolerance || Math.Abs(outline.Right - length).Mm() > Sheet.LengthTolerance)
                    throw new Refusal("bad_args", $"The contour runs along the wall from {outline.Left.Mm()} to {outline.Right.Mm()} mm, but must run from 0 to {length.Mm()} mm, from the start to the end of the wall{(a.New("contour_mm") ? "" : ": give contour_mm anew")}", a.Where("contour_mm"));
                if (outline.IsBox) throw new Refusal("bad_args", $"This contour is a plain rectangle. Instead of it give bottom_mm: {(Low - zero).Mm()} and height_mm: {(High - Low).Mm()}", a.Where("contour_mm"));
                foreach (var (name, got) in new[] { ("bottom_mm", (Low - zero).Mm()), ("height_mm", (High - Low).Mm()) })
                    if (a.Has(name) && Math.Abs(a.Number(name) - got) > Sheet.LengthTolerance) throw new Refusal("bad_args", $"By the contour it is {got} mm here. Remove the field or fix the contour", a.Where(name));
            }
            var around = outline ?? Figure.Box(0, Low, length, High);
            holes = around.Holes(a, a.New("holes") ? zero : up);
            if (up != zero && holes.Count > 0) a.Json["holes"] = new JsonArray(holes.Select(h => (JsonNode)new JsonObject { ["contour_mm"] = h.Json(zero) }).ToArray());
            var named = a.Where(outline is null ? "holes" : "contour_mm");
            if (Drawn && a.Number("bulge_mm") != 0) throw new Refusal("not_supported", "An arc wall cannot have its own contour: Revit draws one only for a straight wall", named);
            if (Drawn && a.Has("lean_deg") && a.Number("lean_deg") != 0) throw new Refusal("not_supported", "Archi does not draw the contour of a slanted wall: it lies in a slanted plane. opening.create makes a rectangular opening in it", named);
        }

        /// <param name="place">The middle of the wall from end to end, as it is asked.</param>
        public void Draw(Work work, Wall wall, Args a, Curve place)
        {
            work.Doc.Regenerate();
            if (work.Doc.GetElement(wall.SketchId) is not Sketch sketch)
            {
                if (!wall.CanHaveProfileSketch()) throw new Refusal("not_supported", "Revit does not give this wall its own contour", a.Where("contour_mm"));
                sketch = wall.CreateProfileSketch();
                work.Doc.Regenerate();
            }
            var (start, way) = (place.GetEndPoint(0), ((Line)place).Direction);
            var plane = WallShape.Flat(sketch, start, way);
            // Where two walls meet, Revit cuts the line of each off at the other when the wall is written. This is read after that: a wall drawn further does not join, and its line goes astray.
            IEnumerable<Curve> Lines()
            {
                double End(int which) => WallShape.Meets(wall, which) ? (((LocationCurve)wall.Location).Curve.GetEndPoint(which) - start).DotProduct(way) : which * length;
                foreach (var side in holes.Prepend((outline ?? Figure.Box(0, Low, length, High)).Between(End(0), End(1))).SelectMany(f => f.On(plane))) yield return side;
            }
            work.Transact.Redraw(sketch, Lines());
            var note = Note.Read(wall) ?? [];
            note["holes"] = a.Json["holes"]?.DeepClone();
            Note.Write(wall, note);
        }
    }

    /// <summary>
    /// Where another wall comes to the end of a drawn one, Revit cuts the drawing off at its line and leaves the corner
    /// as high as it was, so the slope gets steeper. When that wall goes, the end stays cut. It is drawn again as it stood.
    /// One that has gone somewhere itself, as a part of a stacked wall does, has its drawing with it.
    /// </summary>
    public override void Mend(Work work, Element e, JsonObject before, Transactor transact, string at)
    {
        var wall = (Wall)e;
        if (wall.SketchId == ElementId.InvalidElementId || Fields.Any(f => f.IsWords(before[f.Name])) || TryRead(work, e) is not { } now) return;
        var moved = Sheet.Compare(work, Fields, before, now).Different;
        if (moved.Count == 0 || moved.Contains("start_mm") && WallShape.Meets(wall, 0) || moved.Contains("end_mm") && WallShape.Meets(wall, 1) || moved.Except(["start_mm", "end_mm", "contour_mm", "bottom_mm", "height_mm"]).Any()) return;
        var was = Args.Of(Fields, before.DeepClone().AsObject(), at);
        if (Gone(was, Args.Of(Fields, now, at))) return;
        transact.Do("Archi: wall contour", at, () => { new Look(work, was).Draw(work, wall, was, Middle(wall.WallType, was)); return 0; });
    }

    /// <summary>Whether a straight wall is elsewhere: off its line, turned round, or with both ends gone the same way along it. What is only cut off at an end goes inwards.</summary>
    static bool Gone(Args was, Args now)
    {
        XYZ At(Args of, string end) => Plan.At(of.Point(end));
        var (start, end) = (At(was, "start_mm"), At(was, "end_mm"));
        var (way, first, last) = ((end - start).Normalize(), At(now, "start_mm") - start, At(now, "end_mm") - end);
        static bool Far(double feet) => Math.Abs(feet).Mm() > Sheet.LengthTolerance;
        double from = first.DotProduct(way), to = last.DotProduct(way);
        return Far(first.CrossProduct(way).GetLength()) || Far(last.CrossProduct(way).GetLength()) || Far(from) && Far(to) && from * to > 0
            || (At(now, "end_mm") - At(now, "start_mm")).DotProduct(way) < 0;
    }

    /// <summary>Takes a wall to another place of the plan. The height of the curve counts: a wall on an upper level would go down with a curve on the ground.</summary>
    public static void Put(Wall wall, Curve place)
    {
        var axis = (LocationCurve)wall.Location;
        axis.Curve = place.CreateTransformed(Transform.CreateTranslation(XYZ.BasisZ * axis.Curve.GetEndPoint(0).Z));
    }

    /// <summary>The same for a wall whose end may hang on another one: Revit keeps such an end where it is, so it is let go for the way.</summary>
    static void Lead(Work work, Wall wall, Curve place)
    {
        // What hangs on this wall where it will be no more is let go too: Revit refuses to keep it joined.
        bool Leaves((Wall Wall, int End) n)
        {
            var p = Axis(n.Wall).GetEndPoint(n.End);
            return place.Distance(new(p.X, p.Y, place.GetEndPoint(0).Z)) > (wall.Width + n.Wall.Width) / 2 + 1.0.Ft();
        }
        var left = Hanging(wall).Where(Leaves).ToList();
        foreach (var (neighbour, end) in left) WallUtils.DisallowWallJoinAtEnd(neighbour, end);
        Move(work, wall, place);
        foreach (var (neighbour, end) in left) WallUtils.AllowWallJoinAtEnd(neighbour, end);
    }

    static Curve Axis(Wall wall) => ((LocationCurve)wall.Location).Curve;

    /// <summary>The ends of other walls that are joined to this one anywhere along it.</summary>
    static IEnumerable<(Wall Wall, int End)> Hanging(Wall wall)
    {
        if (wall.get_BoundingBox(null) is not { } box) return [];
        var aside = new XYZ(1, 1, 1) * (wall.Width + 100.0.Ft());
        return new FilteredElementCollector(wall.Document).OfClass(typeof(Wall)).WherePasses(new BoundingBoxIntersectsFilter(new Outline(box.Min - aside, box.Max + aside))).Cast<Wall>()
            .Where(w => w.Id != wall.Id && w.Location is LocationCurve).SelectMany(w => new[] { (Wall: w, End: 0), (Wall: w, End: 1) })
            .Where(n => ((LocationCurve)n.Wall.Location).get_ElementsAtJoin(n.End) is { } met && met.Cast<Element>().Any(e => e.Id == wall.Id)).ToList();
    }

    static void Move(Work work, Wall wall, Curve place)
    {
        Put(wall, place);
        work.Doc.Regenerate();
        var held = Enumerable.Range(0, 2).Where(end => WallUtils.IsWallJoinAllowedAtEnd(wall, end) && !Plan.Near(((LocationCurve)wall.Location).Curve.GetEndPoint(end), place.GetEndPoint(end))).ToList();
        if (held.Count == 0) return;
        foreach (int end in held) WallUtils.DisallowWallJoinAtEnd(wall, end);
        Put(wall, place);
        work.Doc.Regenerate();
        foreach (int end in held) WallJoinEnd.Let(work.Doc, wall, end, true);
    }

    /// <summary>For Revit a plus takes the top to the right of the way from the start to the end, wherever the street is.</summary>
    static void Lean(Work work, Wall wall, Args a)
    {
        double lean = a.Number("lean_deg");
        var way = lean == 0 ? WallCrossSection.Vertical : WallCrossSection.SingleSlanted;
        if (lean != 0 && a.Number("bulge_mm") != 0) throw new Refusal("not_supported", "Archi builds a slanted wall only straight", a.Where("lean_deg"));
        if (!wall.IsWallCrossSectionValid(way)) throw new Refusal("not_supported", "Revit does not let this wall slant", a.Where("lean_deg"));
        if (wall.CrossSection != way)
        {
            wall.CrossSection = way;
            // The angle has no place to be written to before that.
            work.Doc.Regenerate();
        }
        if (lean != 0) wall.Set(BuiltInParameter.WALL_SINGLE_SLANT_ANGLE_FROM_VERTICAL, -lean * Math.PI / 180, a.Where("lean_deg"));
        // It leans around its reference plane, and only now its middle goes aside: whoever puts the wall in its place does it after that.
        work.Doc.Regenerate();
    }

    /// <summary>A wall whose top hangs on a level has no height of its own.</summary>
    public static void FreeTop(Work work, Wall wall, Args a)
    {
        if (a.AnyNew("level", "bottom_mm", "height_mm") && Top(wall) is { } top)
            throw new Refusal("not_supported", $"The wall top is attached to level '{work.Words(top)}', so that level sets the height. Detach it with element.set: parameter WALL_HEIGHT_TYPE, clear: true", a.At);
    }

    public static Level? Top(Wall wall) => wall.Document.GetElement(wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).AsElementId()) as Level;

    /// <summary>Revit puts the middle of the wall on the given line, whatever reference plane is chosen. A leaning wall is cut wider on the plan than it is thick.</summary>
    static Curve Middle(WallType type, Args a) =>
        Axis(a, (a.Seen("type", () => WallShape.DepthMm(type, a.Text("line"))) - type.Width * 304.8 / 2).Ft() * (a.Text("outside") == "left" ? 1 : -1) / Math.Cos(a.Number("lean_deg") * Math.PI / 180), type.Width);

    /// <summary>The line or the arc between the asked ends, moved aside to the left of the way between them.</summary>
    public static Curve Axis(Args a, double shift = 0, double width = 0)
    {
        XYZ start = Plan.At(a.Point("start_mm")), end = Plan.At(a.Point("end_mm"));
        double half = start.DistanceTo(end) / 2, bulge = a.Number("bulge_mm").Ft();
        if ((2 * half).Mm() < 1) throw new Refusal("bad_args", "The start and end of the wall coincide", a.Where("end_mm"));
        var left = XYZ.BasisZ.CrossProduct((end - start).Normalize());
        if (Math.Abs(bulge).Mm() <= Sheet.LengthTolerance) return Line.CreateBound(start + left * shift, end + left * shift);
        double radius = (half * half + bulge * bulge) / Math.Abs(2 * bulge), middle = radius + shift * Math.Sign(bulge);
        if (middle <= width / 2) throw new Refusal("bad_args", $"The arc radius is {radius.Mm()} mm and the wall thickness {width.Mm()} mm: no room is left for the inner face", a.Where("bulge_mm"));
        var (top, centre) = ((start + end) / 2 + left * bulge, (start + end) / 2 + left * (bulge - radius * Math.Sign(bulge)));
        XYZ Shifted(XYZ p) => centre + (p - centre) * (middle / radius);
        return Arc.Create(Shifted(start), Shifted(end), Shifted(top));
    }
}

sealed class OpeningKind : ElementKind
{
    public override string Name => "opening";
    public override string Group => "walls";
    public override string Title => "rectangular opening in a wall";
    public override string Synonyms => "opening, hole in wall, opening without door, wall opening, niche in wall, door opening, cut opening, "
        + "passage between rooms, cut through wall, doorway without door";
    public override bool Is(Element e) => e is Opening { Host: Wall, IsRectBoundary: true };
    public override Field[] Fields =>
    [
        Field.Ref<Wall>("wall", "Wall") with { Moves = true },
        Field.Mm("left_mm", "From the start of the wall to the near edge of the opening", 0) with { Moves = true }, Field.Mm("width_mm", "Width", 1),
        Field.Mm("bottom_mm", "Bottom of the opening from the wall level") with { Moves = true }, Field.Mm("height_mm", "Height", 1),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var holes = new Holes((Wall)((Opening)e).Host);
        var (left, bottom, width, height) = holes.Asked((Opening)e);
        return new() { ["wall"] = Stack.Of((Wall)((Opening)e).Host).Whole.UniqueId, ["left_mm"] = left, ["width_mm"] = width, ["bottom_mm"] = Wire.Tidy(bottom - holes.Zero), ["height_mm"] = height };
    }

    public override Element Create(Work work, Args a)
    {
        var wall = Stack.Called(work, a).Whole;
        var holes = a.Seen("wall", () => new Holes(wall));
        var wanted = new Hole(a.Number("left_mm"), holes.Zero + a.Number("bottom_mm"), a.Number("width_mm"), a.Number("height_mm"));
        holes.Fits(work, null, wanted, a, "width_mm", "height_mm");
        var host = holes.Host(wanted.Bottom);
        if (holes.Host(wanted.Top - 2 * Sheet.LengthTolerance).Id != host.Id) throw new Refusal("not_supported", $"The opening crosses from one part of a stacked wall into another, and Revit cuts only one: make a separate one in each. The boundary is at {Wire.Tidy(new WallShape(host).TopMm - holes.Zero)} mm from the level", a.Where("height_mm"));
        var made = work.Doc.Create.NewOpening(host, holes.Shape.OnFace(wanted.Left, wanted.Bottom), holes.Shape.OnFace(wanted.Right, wanted.Top));
        if (holes.Shape.LeanDeg != 0) Level(work, made, holes, wanted);
        return made;
    }

    /// <summary>
    /// In a leaning wall Revit cuts other heights than it is given, and how they differ depends on the wall. The two go
    /// evenly together, so what came out tells what has to be given.
    /// </summary>
    static void Level(Work work, Opening made, Holes holes, Hole wanted)
    {
        for (int i = 0; i < 3; i++)
        {
            work.Doc.Regenerate();
            var got = holes.Asked(made);
            if (Math.Abs(got.Bottom - wanted.Bottom) < 1e-3 && Math.Abs(got.Top - wanted.Top) < 1e-3) return;
            double low = made.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble(), high = made.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).AsDouble(), scale = got.Height.Ft() / (high - low);
            made.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).Set(low + (wanted.Bottom - got.Bottom).Ft() / scale);
            made.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).Set(high + (wanted.Top - got.Top).Ft() / scale);
        }
    }

    public override BuiltInParameter[] Covers =>
    [
        BuiltInParameter.WALL_BASE_CONSTRAINT, BuiltInParameter.WALL_BASE_OFFSET, BuiltInParameter.WALL_HEIGHT_TYPE, BuiltInParameter.WALL_TOP_OFFSET, BuiltInParameter.WALL_USER_HEIGHT_PARAM,
    ];

    /// <summary>Revit cannot resize such an opening, so it is made again.</summary>
    public override bool Change(Work work, Element e, Args a) => false;

    protected override bool Cuts(Work work, Element e)
    {
        var holes = new Holes((Wall)((Opening)e).Host);
        var (left, bottom, width, height) = holes.Asked((Opening)e);
        return holes.Shape.IsCut(left, bottom, width, height);
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) { bool cut = Works(work, e); s.Add("wall_is_cut", true, cut, cut); }
}
