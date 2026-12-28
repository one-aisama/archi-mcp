using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A zone on a side of a wall or of a slab with a finish of its own. Programs can only read the lines around it, so Revit's
/// own tool draws them. It takes one closed line, or open ones that end on the edges of the face or on the lines of other zones.
/// </summary>
sealed class SplitFaceKind : ElementKind
{
    public static readonly Field Outline = new("contour_mm", Kind.Contour, "Zone corners in order [x, y], mm. On a wall x is from its start, y is the height from its level, as for openings; on a slab, plan coordinates. "
        + "What goes past the edge of the face or over an opening is cut off, so a strip right up to the edges is drawn with a margin. " + Figure.Arcs) { Arcs = true };

    public override string Name => "split_face";
    public override string Group => "walls";
    public override string Title => "a zone of its own finish on a side of a wall, floor, ceiling or roof: tile up to 1500, a strip, an insert";
    public override string Synonyms => "tile halfway up the wall, kitchen backsplash, split face, two finishes on one wall, wall panel";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is FaceSplitter && e.OwnerViewId == ElementId.InvalidElementId;
    public override Field[] Fields =>
    [
        Field.Ref<HostObject>("element", "Wall, floor, ceiling or roof", e => Facet.Sides(e).Length > 0),
        new("face", Kind.Choice, "Side: outside: from the street, inside: from within, top: top of the slab, bottom: the underside") { Options = ["outside", "inside", "top", "bottom"] },
        Outline,
        Field.Ref<Material>("material", "What covers the zone, null: nothing. The finish has no thickness, it goes into the material takeoff by area. The rest of the face is painted by element.paint: the whole face before the zones, the remainder after them, by a point on it") with { None = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        const string Other = "a non-flat side of a wall or slab is split";
        var o = new JsonObject { ["element"] = work.Doc.GetElement(((FaceSplitter)e).SplitElementId)?.UniqueId, ["face"] = Other, ["contour_mm"] = Other, ["material"] = null };
        try
        {
            if (FaceZones.With((FaceSplitter)e) is not { } side) return o;
            (o["element"], o["face"]) = (side.Facet.Whole.UniqueId, side.Side);
            var paints = side.Of(e).Select(Paint).Distinct().ToList();
            o["contour_mm"] = side.Contour(e) is not { } outline ? "the lines of this zone cannot be described by one contour" : paints.Count == 0 ? "the zone is not visible, there is an opening in its place" : paints.Count > 1 ? "parts of the zone are covered differently" : outline;
            if (paints.Count == 1) o["material"] = work.Doc.GetElement(paints[0])?.UniqueId;
        }
        catch (Refusal r) { o["contour_mm"] = r.Message; }
        return o;
    }

    static ElementId Paint(Facet.Plot part) => Surfaces.Paint(part.Bearer, part.Face);

    static void Cover(Facet.Plot part, ElementId with)
    {
        if (Paint(part) == with) return;
        if (with == ElementId.InvalidElementId) part.Bearer.Document.RemovePaint(part.Bearer.Id, part.Face);
        else part.Bearer.Document.Paint(part.Bearer.Id, part.Face, with);
    }

    /// <summary>What has to be drawn, and the face it is drawn on. Refused when it makes no sense there.</summary>
    static (FaceZones Side, Facet.Plot Plot, List<Curve> Lines) Drawing(Work work, Element? self, Args a)
    {
        var (host, side, at) = (work.Get<HostObject>(a, "element"), a.Text("face"), a.Where("contour_mm"));
        var words = work.Words(host);
        if (!Facet.Sides(host).Contains(side)) throw new Refusal("bad_args", $"'{words}' has no such side. There are: {string.Join(", ", Facet.Sides(host))}", a.Where("face"));
        FaceZones on;
        try { on = new(host, side); }
        catch (Refusal r) { throw r.About(words, a.Where("element")); }
        if (on.Facet.Whole.Id != host.Id) throw new Refusal("bad_args", $"This is one of the parts of a stacked wall: give the wall itself, '{work.NameOf(on.Facet.Whole)}'", a.Where("element"));
        if (on.Facet.Plots.Count == 0) throw new Refusal("not_supported", $"'{words}' has no flat face on this side, and Revit splits only such faces into zones", a.Where("face"));

        var (zone, up) = (Figure.Asked(a, on.Facet.Up), on.Facet.Up);
        string Extents(IEnumerable<Facet.Plot> of) => string.Join("; ", of.Select(p => $"x from {p.Around.Left.Mm():0.#} to {p.Around.Right.Mm():0.#}, y from {(p.Around.Low - up).Mm():0.#} to {(p.Around.High - up).Mm():0.#}"));
        var plots = on.Facet.Plots.Where(p => p.Inside(zone, []).Count > 0 || zone.Holds(p.Middle.X, p.Middle.Y)).ToList();
        if (plots.Count == 0) throw new Refusal("bad_args", $"The zone lies outside the face. Faces on this side: {Extents(on.Facet.Plots)}", at);
        if (plots.Count > 1) throw new Refusal("not_supported", $"On this side '{words}' has more than one face, and the zone lies on several: {Extents(plots)}. Draw it in parts, one on each face", at);
        if (on.Crossed(plots[0], zone, self) is { } other) throw new Refusal("bad_args", $"The zone overlaps '{work.Words(other)}'. Zones may touch and lie one inside another", at);
        var lines = plots[0].Inside(zone, on.Lines(self));
        if (lines.Count > 0) return (on, plots[0], lines);
        var here = plots[0].Parts.Where(p => zone.Holds(p.Middle.X, p.Middle.Y)).Select(p => Facts.Mm(p.On(p.Middle)).ToJsonString());
        throw new Refusal("bad_args", $"This part of the face need not be drawn, it is already separated by the edges and neighboring zones. element.paint paints it by point {string.Join(" and ", here)}", at);
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        // On another side it is made anew, and another finish needs no lines.
        if (e is not null && (a.AnyNew("element", "face") || !a.New("contour_mm"))) return null;
        if (!Tools.InFront(work.Doc)) throw new Refusal("busy", "Along with this Revit redraws the finish zones too, and it allows that only in the file on screen. Ask the user to bring this file to the screen", a.At);
        var (side, plot, lines) = Drawing(work, e, a);
        return Draw(work, e, side, plot, lines, !a.Has("material"), a.At, transact);
    }

    static bool IsBare(Facet.Plot part) => Paint(part) == ElementId.InvalidElementId;

    /// <param name="bare">The zone is to have no finish.</param>
    static Element Draw(Work work, Element? e, FaceZones side, Facet.Plot plot, List<Curve> lines, bool bare, string at, Transactor transact)
    {
        var own = e is null ? [] : side.Of(e);
        // All of it is asked for now: once the model changes, these faces tell nothing.
        var was = side.Parts.Except(own).Select(p => (Part: p, p.Middle, Paint: Paint(p))).ToList();
        var there = Splitters(plot.Bearer).Select(s => s.Id).ToHashSet();
        // The tool divides the part that is clicked.
        var part = plot.Parts.FirstOrDefault(p => p.Covers(lines[0].Evaluate(0.5, true))) ?? plot;
        // A part without a finish of its own takes, when the wall changes, that of what it was cut from. The first lines cut both parts
        // from the face, so nothing is left on the face itself. Later open lines cut off only what is on their left for who looks at
        // the face: that has to be the painted part, the zone or what is around a bare zone. A zone lies on the left of its lines.
        bool painted = !IsBare(part), turned = plot.IsMirrored != (bare && painted);
        var (pick, normal, drawn) = (plot.On(part.Middle), plot.Face.FaceNormal, lines.Select(plot.On).Select(c => turned ? c.CreateReversed() : c).ToList());
        if (painted && !plot.Face.HasRegions) transact.Do("Archi: finish around the zone", at, () => { Cover(plot, ElementId.InvalidElementId); return 0; });
        Tools.OnFace(plot.Bearer, pick, normal, "ID_SPLIT_FACE", e, drawn, $"Revit does not let this face of '{work.Words(side.Facet.Whole)}' be split", at, transact);
        var made = e ?? Splitters(plot.Bearer).FirstOrDefault(s => !there.Contains(s.Id)) ?? throw new Refusal("revit_refused", "Revit did not split the face. Everything is undone, the model is as before", at);
        // Whatever lies around the zone stays covered as it was. Where the zone has drawn back, it is covered as what it has become a part of.
        return transact.Do("Archi: finish around the zone", at, () =>
        {
            foreach (var now in new Facet(side.Facet.Whole, side.Side).Plots.SelectMany(p => p.Parts))
                if (was.Where(w => w.Part.Covers(now.Middle)).Concat(was.Where(w => now.Covers(w.Middle))).Select(w => w.Paint).FirstOrDefault() is { } paint) Cover(now, paint);
            return made;
        });
    }

    public static List<FaceSplitter> Splitters(Element host) => new FilteredElementCollector(host.Document).OfClass(typeof(FaceSplitter)).Cast<FaceSplitter>().Where(s => s.SplitElementId == host.Id && s.OwnerViewId == ElementId.InvalidElementId).ToList();

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun!;
        Drawn(work, made, a, true);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("element", "face")) return false;
        Drawn(work, e, a, a.New("contour_mm"));
        return true;
    }

    static void Drawn(Work work, Element e, Args a, bool lines)
    {
        if (lines) Note.Write(e, new() { ["contour_mm"] = a.Json["contour_mm"]!.DeepClone() });
        var side = FaceZones.With((FaceSplitter)e) ?? throw new Refusal("revit_refused", "Revit split the wrong face. Everything is undone, the model is as before", a.At);
        foreach (var part in side.Of(e)) Cover(part, a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId);
        if (FaceZones.With((FaceSplitter)e)?.Loose((FaceSplitter)e) is { } loose)
            work.Say($"Next to this zone part of the face is without finish. When the wall or slab is changed, Revit will carry the finish of the neighboring part onto it. To prevent that, cover it too: element.paint by point {Facts.Mm(loose.On(loose.Middle)).ToJsonString()}");
    }

    /// <summary>
    /// When an edge of a wall or of a slab goes elsewhere, Revit takes the nearest lines on its sides along, though no openings.
    /// So a zone is put back to where it was: it is moved, and where it has been stretched it is drawn again.
    /// </summary>
    public override void Mend(Work work, Element e, JsonObject before, Transactor transact, string at)
    {
        var splitter = (FaceSplitter)e;
        if (before["contour_mm"] is not JsonArray was || Known(e) is not { } side) return;
        if ((side.Facet.Whole is Wall wall ? Led(work, wall, was) : Kept(work, side.Facet.Whole, was)) is not { } wanted) return;
        void Write() { if (Note.Read(e) is not null) Note.Write(e, new() { ["contour_mm"] = wanted.DeepClone() }); }
        if (side.Stands(splitter, wanted))
        {
            if (!JsonNode.DeepEquals(was, wanted)) transact.Do("Archi: zone back in its place", at, () => { Write(); return e; });
        }
        else if (side.Back(splitter, wanted) is { } way) transact.Do("Archi: zone back in its place", at, () => { ElementTransformUtils.MoveElement(work.Doc, e.Id, way); Write(); return e; });
        else if (Tools.InFront(work.Doc) && side.Left(splitter, wanted) is ({ } plot, { Count: > 0 } lines))
        {
            using var group = new TransactionGroup(work.Doc, "Archi: zone back in its place");
            group.Start();
            try
            {
                var finish = (before["material"] is { } named ? work.Doc.GetElement((string)named!)?.Id : null) ?? ElementId.InvalidElementId;
                Draw(work, e, side, plot, lines, finish == ElementId.InvalidElementId, at, transact);
                transact.Do("Archi: zone back in its place", at, () =>
                {
                    Write();
                    // What is drawn again comes out bare.
                    foreach (var part in Known(e)?.Of(e) ?? []) Cover(part, finish);
                    return e;
                });
                group.Assimilate();
            }
            // Then it stays as Revit has left it, and the reply tells where that is.
            catch (Refusal) { group.RollBack(); }
        }
    }

    /// <summary>
    /// The outline that a zone has to have after its wall has got other ends or heights: it stays in its place, and what
    /// reached to an edge of the wall still does. A wall that has gone as a whole takes it along. Null when the wall was turned round.
    /// </summary>
    static JsonArray? Led(Work work, Wall wall, JsonArray outline)
    {
        if (Extent(work.Seen(wall.Id)?.State) is not var (from, to, low, high) || Extent(ElementKind.For(wall)?.TryRead(work, wall)) is not var (start, end, bottom, top)) return outline;
        XYZ way = (to - from).Normalize(), other = (end - start).Normalize();
        if (way.DotProduct(other) < -0.9) return null;
        double length = from.DistanceTo(to), first = (start - from).DotProduct(way), last = (end - to).DotProduct(way);
        if (!way.IsAlmostEqualTo(other)) (first, last) = (0, start.DistanceTo(end) - length);
        if (Math.Abs(first - last) <= Sheet.LengthTolerance) (first, last) = (0, 0);
        static double Goes(double at, double least, double most, double withLeast, double withMost) => at + (at <= least + Sheet.LengthTolerance ? withLeast : at >= most - Sheet.LengthTolerance ? withMost : 0);
        return new(outline.Select(c => c!.AsArray().Select(n => (double)n!).ToArray()).Select(c =>
            (JsonNode)new JsonArray([Wire.Tidy(Goes(c[0], 0, length, first, last) - first), Wire.Tidy(Goes(c[1], low, high, bottom - low, top - high)), .. c.Skip(2).Select(b => (JsonNode)b)])).ToArray());
    }

    /// <summary>
    /// The same for a slab: places on it are those of the plan, so its zones stay there, unless it has been moved as a whole. Turned
    /// or mirrored a slab with zones is not: Revit refuses that. Null when its outline cannot be told.
    /// </summary>
    static JsonArray? Kept(Work work, HostObject slab, JsonArray outline)
    {
        static List<XYZ>? Corners(JsonObject? of) => (of?["contour_mm"] as JsonArray)?.Select(c => new XYZ((double)c![0]!, (double)c[1]!, 0)).ToList();
        if (Corners(work.Seen(slab.Id)?.State) is not { } was || Corners(ElementKind.For(slab)?.TryRead(work, slab)) is not { } now) return null;
        // Its corners may be told from another one on.
        bool Goes(XYZ way, int first) => was.Select((p, i) => now[(first + i) % now.Count] - p).All(by => by.DistanceTo(way) <= Sheet.LengthTolerance);
        if (was.Count != now.Count || now.Select((p, i) => (Way: p - was[0], First: i)).FirstOrDefault(w => Goes(w.Way, w.First)).Way is not { } way) return outline;
        return new(outline.Select(c => c!.AsArray()).Select(c =>
            (JsonNode)new JsonArray([Wire.Tidy((double)c[0]! + way.X), Wire.Tidy((double)c[1]! + way.Y), .. c.Skip(2).Select(b => b!.DeepClone())])).ToArray());
    }

    /// <summary>Both ends of a wall, mm, and its heights from its level, as they are told.</summary>
    static (XYZ From, XYZ To, double Low, double High)? Extent(JsonObject? wall)
    {
        XYZ? At(string name) => wall?[name] is JsonArray p ? new((double)p[0]!, (double)p[1]!, 0) : null;
        double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double number) ? number : null;
        if (At("start_mm") is not { } from || At("end_mm") is not { } to || Number(wall!["bottom_mm"]) is not { } low) return null;
        return (Number(wall["height_mm"]) ?? (wall["parts"] as JsonArray)?.Sum(p => Number(p!["height_mm"]))) is { } height ? (from, to, low, low + height) : null;
    }

    protected override bool Cuts(Work work, Element e) => Known(e)?.Of(e).Count > 0;

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        if (Known(e) is { } side) s.Add("area_m2", null, Surfaces.Square(side.Of(e).Sum(p => p.Face.Area)), true);
    }

    /// <summary>The same, or null when the side of its wall cannot be measured any more.</summary>
    static FaceZones? Known(Element e)
    {
        try { return FaceZones.With((FaceSplitter)e); }
        catch (Refusal) { return null; }
    }

    /// <summary>A place on everything that is covered by zones: such a finish comes and goes with them, not with the wall.</summary>
    public static List<XYZ> Covered(Element e)
    {
        if (Splitters(e).Count == 0) return [];
        try { return Facet.Sides(e).Select(side => new FaceZones((HostObject)e, side)).SelectMany(z => z.Covered).ToList(); }
        catch (Refusal) { return []; }
    }
}

/// <summary>A side of a wall or of a slab with all the zones that are drawn on it, whoever has drawn them.</summary>
sealed class FaceZones
{
    public readonly string Side;
    public readonly Facet Facet;
    /// <summary>What the lines divide the faces into.</summary>
    public readonly IReadOnlyList<Facet.Plot> Parts;
    readonly List<(FaceSplitter By, List<Curve> Lines)> drawn = [];
    readonly Dictionary<ElementId, (Figure Around, JsonNode Contour)> zones = [];

    public FaceZones(HostObject host, string side)
    {
        (Side, Facet) = (side, new(host, side));
        Parts = Facet.Plots.SelectMany(p => p.Parts).ToList();
        foreach (var s in Facet.Plots.Select(p => p.Bearer).DistinctBy(b => b.Id).SelectMany(SplitFaceKind.Splitters))
            if (Facet.Drawn(s) is { } lines) drawn.Add((s, lines));
        foreach (var (by, lines) in drawn)
            if (Shape(by, lines) is { } shape) zones[by.Id] = shape;
    }

    /// <summary>The side that this one divides. Null when that is none of those with a name.</summary>
    public static FaceZones? With(FaceSplitter e) => e.Document.GetElement(e.SplitElementId) is HostObject host
        ? Facet.Sides(host).Select(side => new FaceZones(host, side)).FirstOrDefault(z => z.drawn.Any(d => d.By.Id == e.Id)) : null;

    /// <summary>The outline of a zone. Null when its lines are not those of one.</summary>
    public JsonNode? Contour(Element e) => zones.TryGetValue(e.Id, out var zone) ? zone.Contour.DeepClone() : null;

    /// <summary>What of the faces belongs to a zone: neither to one inside it nor to an opening.</summary>
    public IReadOnlyList<Facet.Plot> Of(Element e) => Parts.Where(p => Holder(p) == e.Id).ToList();

    public IEnumerable<XYZ> Covered => Parts.Where(p => Holder(p) is not null).Select(p => p.On(p.Middle));

    ElementId? Holder(Facet.Plot part) => zones.Where(z => z.Value.Around.Holds(part.Middle.X, part.Middle.Y)).OrderBy(z => z.Value.Around.Area).Select(z => z.Key).FirstOrDefault();

    /// <summary>All the lines, without those of one zone when it is to be drawn anew.</summary>
    public List<Curve> Lines(Element? without) => drawn.Where(d => d.By.Id != without?.Id).SelectMany(d => d.Lines).ToList();

    /// <summary>The zone that this outline goes through: a part of the one is in the other, and a part is not.</summary>
    public Element? Crossed(Facet.Plot plot, Figure outline, Element? self)
    {
        bool Through(Figure a, Figure b) => plot.Inside(a, b.Sides).Select(c => c.Evaluate(0.5, true)).Select(p => b.Holds(p.X, p.Y)).Distinct().Count() > 1;
        return drawn.Select(d => d.By).FirstOrDefault(s => s.Id != self?.Id && zones.TryGetValue(s.Id, out var zone) && (Through(outline, zone.Around) || Through(zone.Around, outline)));
    }

    List<Curve> Own(FaceSplitter e) => drawn.First(d => d.By.Id == e.Id).Lines;

    /// <summary>The lines are those of this outline, and nothing of it is left to draw. What it has in common with other zones may be drawn by them.</summary>
    public bool Stands(FaceSplitter e, JsonNode contour) => Asked(contour) is var outline && Lie(Own(e), outline.Sides) && Facet.Plots.All(p => p.Inside(outline, Lines(null)).Count == 0);

    /// <summary>What has to be drawn for a zone to have this outline, and on which face.</summary>
    public (Facet.Plot? Plot, List<Curve> Lines) Left(FaceSplitter e, JsonNode contour)
    {
        var plot = Facet.Plots.FirstOrDefault(p => p.Bearer.Id == e.SplitElementId && p.Inside(Asked(contour), Lines(e)).Count > 0);
        return (plot, plot?.Inside(Asked(contour), Lines(e)) ?? []);
    }

    /// <summary>How the lines have to go to lie on this outline again. Null when that is no help.</summary>
    public XYZ? Back(FaceSplitter e, JsonNode contour)
    {
        static Curve Moved(Curve c, XYZ by) => c.CreateTransformed(Transform.CreateTranslation(by));
        var (lines, outline) = (Own(e), Asked(contour).Sides);
        List<double> Ways(Func<XYZ, double> of) => lines.SelectMany(l => new[] { l.GetEndPoint(0), l.GetEndPoint(1) }).SelectMany(p => outline.Select(s => of(s.GetEndPoint(0)) - of(p))).Append(0).DistinctBy(d => Math.Round(d.Mm(), 3)).ToList();
        var plot = Facet.Plots.First(p => p.Bearer.Id == e.SplitElementId);
        return Ways(p => p.X).SelectMany(x => Ways(p => p.Y).Select(y => new XYZ(x, y, 0))).OrderBy(w => w.GetLength()).FirstOrDefault(w => Lie(lines.Select(l => Moved(l, w)), outline)) is { } way ? plot.On(way) - plot.On(XYZ.Zero) : null;
    }

    static bool Lie(IEnumerable<Curve> these, IReadOnlyCollection<Curve> on) => these.All(c => new[] { 0, 0.25, 0.5, 0.75, 1 }.All(t => on.Any(o => o.Distance(c.Evaluate(t, true)).Mm() <= Sheet.LengthTolerance)));

    Figure Asked(JsonNode contour) => Figure.Asked(Args.Of([SplitFaceKind.Outline], new() { ["contour_mm"] = contour.DeepClone() }, ""), Facet.Up);

    (Figure, JsonNode)? Shape(FaceSplitter e, List<Curve> lines)
    {
        var kept = Note.Read(e)?["contour_mm"];
        var asked = kept is null ? null : Asked(kept);
        // As it was asked for, while the lines are those of that outline.
        if (asked is not null && Stands(e, kept!)) return (asked, kept!);
        // A closed line is the zone itself.
        var around = IsClosed(e) ? Figure.Drawn(lines, Transform.Identity)[0] : Half(lines, asked);
        return around is null ? null : (around, around.Json(Facet.Up));
    }

    /// <summary>
    /// Open lines cut a face in two. The zone is the half that was asked for once, or else the lesser one. Openings may divide
    /// either half further, and a strip lies between two lines: who crosses a line always comes from one half into the other.
    /// </summary>
    Figure? Half(List<Curve> lines, Figure? asked)
    {
        var pairs = Beside(lines).ToList();
        if (pairs.Count == 0) return null;
        var (half, next) = (new Dictionary<Facet.Plot, bool> { [pairs[0].One] = true }, new Queue<Facet.Plot>([pairs[0].One]));
        while (next.TryDequeue(out var here))
            foreach (var (one, other) in pairs)
                if ((one == here ? other : other == here ? one : null) is { } over && half.TryAdd(over, !half[here])) next.Enqueue(over);
        if (pairs.Any(p => !half.ContainsKey(p.One) || half[p.One] == half[p.Other])) return null;
        var halves = half.GroupBy(h => h.Value, h => h.Key).OrderByDescending(g => g.Where(p => asked?.Holds(p.Middle.X, p.Middle.Y) == true).Sum(p => p.Face.Area)).ThenBy(g => g.Sum(p => p.Face.Area)).ToList();
        if (halves[0].Count() == 1) return halves[0].Single().Around;
        // Several parts are told by one outline when that is a rectangle over the openings between them.
        var all = halves[0].Select(p => p.Around).ToList();
        var box = Figure.Box(all.Min(f => f.Left), all.Min(f => f.Low), all.Max(f => f.Right), all.Max(f => f.High));
        return halves[1].Any(p => box.Holds(p.Middle.X, p.Middle.Y)) || Facet.Plots.Any(p => p.Inside(box, Lines(null)).Count > 0) ? null : box;
    }

    static bool IsClosed(FaceSplitter e) => e.GetBoundaries() is [var one] && !one.IsOpen();

    /// <summary>The parts on both sides of every piece of the lines, that on the left first.</summary>
    IEnumerable<(Facet.Plot One, Facet.Plot Other)> Beside(List<Curve> lines)
    {
        Facet.Plot? At(XYZ p) => Parts.FirstOrDefault(part => part.Covers(p));
        foreach (var piece in lines.SelectMany(l => Figure.Cut(l, Parts.SelectMany(p => p.Edges))))
        {
            using var there = piece.ComputeDerivatives(0.5, true);
            var aside = XYZ.BasisZ.CrossProduct(there.BasisX.Normalize()) * 1.0.Ft();
            if (At(there.Origin + aside) is { } one && At(there.Origin - aside) is { } other) yield return (one, other);
        }
    }

    /// <summary>
    /// A bare part beside the zone that will not stay bare, see where the lines are drawn: one that was cut off from a painted part.
    /// Lines that begin at another closed zone cut off what is outside, whichever way they go. Which part was cut off Revit tells by
    /// the splitter that has made it; the first lines on a face have made both. A closed line mixes nothing up.
    /// </summary>
    public Facet.Plot? Loose(FaceSplitter e)
    {
        if (IsClosed(e)) return null;
        bool New(Facet.Plot part) => part.Bearer.GetGeneratingElementIds(part.Face).Contains(e.Id);
        static bool IsBare(Facet.Plot part) => Surfaces.Paint(part.Bearer, part.Face) == ElementId.InvalidElementId;
        return Beside(Own(e)).Where(p => New(p.One) != New(p.Other)).Select(p => New(p.One) ? p : (p.Other, p.One)).Where(p => IsBare(p.Item1) && !IsBare(p.Item2)).Select(p => p.Item1).FirstOrDefault();
    }
}
