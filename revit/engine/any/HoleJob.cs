using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Openings where pipes, ducts and trays go through walls, slabs, roofs and ceilings, with a gap around each. Near ones
/// become one. Where a hole is already there nothing runs into anything, so the job may be asked for again. It knows its
/// own holes by a note, and names those that nothing goes through any more.
/// </summary>
sealed class HolesJob : Job
{
    const string Purpose = "runs";
    static readonly BuiltInCategory[] Runs =
    [
        BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory, BuiltInCategory.OST_PipeInsulations,
        BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_DuctInsulations,
        BuiltInCategory.OST_CableTray, BuiltInCategory.OST_CableTrayFitting, BuiltInCategory.OST_Conduit, BuiltInCategory.OST_ConduitFitting,
    ];
    static readonly BuiltInCategory[] Solids =
    [
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings,
        BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns,
    ];
    static readonly Field[] Picked =
    [
        new("categories", Kind.Texts, "Categories") { Optional = true }, new("type", Kind.Text, "Type") { Optional = true }, new("level", Kind.Text, "Level") { Optional = true },
        Field.Box("box_mm", "What touches the box") with { Optional = true },
    ];

    public override string Name => "job.holes";
    public override string Title => "Openings for MEP systems: in walls, floors, roofs, ceilings for pipes, ducts, cable trays, your own and from a link; a table; where it failed; beams in the way. A repeat adds what is missing";
    public override string Synonyms => "openings for ducts, openings for pipes, openings for services, builders work openings, "
        + "sleeves, pipe sleeves, hole in wall for duct, cable tray openings, "
        + "wall penetrations, mep openings";
    public override Field[] Fields =>
    [
        new("through", Kind.Group, "What passes through; without categories: pipes, ducts, cable trays, conduits, their fittings and accessories: a flange, valve or sleeve inside a wall makes the opening wider. Insulation of what is chosen is always counted") { Optional = true, Item = Picked },
        new("in_links", Kind.Bool, "Take the MEP runs from the loaded linked files") { Optional = true },
        new("hosts", Kind.Group, "What to make openings in; without categories: walls, floors, roofs, ceilings. Beams, columns, isolated foundations are not cut but named in not_made") { Optional = true, Item = Picked },
        Field.Mm("gap_mm", "Clearance around the pipe or duct with its insulation, on each side", 0, 1000),
        Field.Mm("from_mm", "What is thinner than this in both dimensions needs no opening", 0) with { Optional = true, Otherwise = 0 },
        Field.Mm("join_mm", "Openings with less than this left between them are merged into one; without the field: only those that touch each other", 0) with { Optional = true, Otherwise = 0 },
        Field.Mm("step_mm", "Round sizes up to a multiple of", 1, 1000) with { Optional = true, Otherwise = 1 },
        new("widen", Kind.Bool, "Enlarge a rectangular opening that already stands nearby instead of refusing") { Optional = true },
        OverHand,
    ];

    /// <summary>A rectangle on the face of a host, mm, turned about the zero by an angle.</summary>
    readonly record struct Rect(double Turn, double Left, double Low, double Right, double High)
    {
        public double Width => Wire.Tidy(Right - Left);
        public double Height => Wire.Tidy(High - Low);
        public List<XYZ> Corners => (Math.Cos(Turn), Math.Sin(Turn), this) is var (c, s, r)
            ? new[] { (r.Left, r.Low), (r.Right, r.Low), (r.Right, r.High), (r.Left, r.High) }.Select(p => new XYZ((p.Item1 * c - p.Item2 * s).Ft(), (p.Item1 * s + p.Item2 * c).Ft(), 0)).ToList() : [];

        /// <summary>With a gap around, in whole millimetres and of a whole number of steps.</summary>
        public Rect Grown(double gap, double step)
        {
            static (double, double) Side(double from, double to, double step)
            {
                (from, to) = (Math.Floor(from + 0.01), Math.Ceiling(to - 0.01));
                var more = Math.Ceiling((to - from) / step - 1e-9) * step - (to - from);
                return (from - Math.Floor(more / 2), to + more - Math.Floor(more / 2));
            }
            var ((left, right), (low, high)) = (Side(Left - gap, Right + gap, step), Side(Low - gap, High + gap, step));
            return new(Turn, left, low, right, high);
        }

        /// <summary>The least one with the same turn that holds both.</summary>
        public Rect With(Rect other)
        {
            var (c, s) = (Math.Cos(Turn), Math.Sin(Turn));
            var (u, v) = (other.Corners.Select(p => (p.X * c + p.Y * s).Mm()).ToList(), other.Corners.Select(p => (p.Y * c - p.X * s).Mm()).ToList());
            return new(Turn, Math.Min(Left, u.Min()), Math.Min(Low, v.Min()), Math.Max(Right, u.Max()), Math.Max(High, v.Max()));
        }

        /// <summary>How much is left between the two, 0 when they meet.</summary>
        public double To(Rect other)
        {
            var (a, b) = (Corners, other.Corners);
            static IEnumerable<(XYZ A, XYZ B)> Sides(List<XYZ> p) => p.Select((q, i) => (q, p[(i + 1) % p.Count]));
            static double Near(List<XYZ> from, List<XYZ> to) => from.Min(p => Sides(to).Min(s => Plan.Nearest(s.A, s.B, p).DistanceTo(p)));
            return a.Any(p => Plan.Holds(b, p)) || b.Any(p => Plan.Holds(a, p)) || Sides(a).Any(s => Sides(b).Any(t => Plan.Cross(s.A, s.B, t.A, t.B))) ? 0 : Math.Min(Near(a, b), Near(b, a)).Mm();
        }
    }

    /// <summary>What goes into a host at one place: its edges there, and whether they come out on both sides.</summary>
    sealed record Spot(List<(Element Of, string? Link)> By, List<Curve> Edges, bool Front, bool Back, double Deep)
    {
        public bool Through => Front && Back;
        public Spot With(Spot o) => new([.. By, .. o.By], [.. Edges, .. o.Edges], Front || o.Front, Back || o.Back, Math.Max(Deep, o.Deep));
    }

    /// <summary>The side of a host on which its holes are drawn: along a wall and up, or on the plan.</summary>
    abstract class Board
    {
        /// <summary>The kind of the opening.</summary>
        public abstract string Kind { get; }
        public abstract double Thick { get; }
        /// <summary>How deep a point is from each of the two sides, mm.</summary>
        public abstract (double Front, double Back) Deep(XYZ p);
        public abstract Rect Around(List<Curve> edges);
        /// <summary>Why a hole cannot be there, or null. Self: the opening that is made larger.</summary>
        public abstract string? Against(Rect hole, Element? self);
        public abstract JsonObject Place(Rect hole);
        /// <summary>What a hole takes out of the host.</summary>
        public abstract Solid Body(Rect hole);
        /// <summary>The openings that stand here, those of them that can be made larger.</summary>
        public abstract List<(Element Opening, Rect At)> Standing();
        public virtual double Slack => 0;
    }

    sealed class WallBoard(Work work, Wall wall, Args a) : Board
    {
        readonly Holes holes = new(wall);
        public override string Kind => "opening";
        public override double Thick => holes.Shape.ThicknessMm;
        public override (double, double) Deep(XYZ p) => holes.Shape.DeepMm(p) is var deep ? (deep, Thick - deep) : default;
        public override Rect Around(List<Curve> edges) => holes.Shape.Around(edges) is var (left, right, bottom, top) ? new(0, left, bottom, right, top) : default;
        static Hole Of(Rect r) => new(r.Left, r.Low, r.Width, r.Height);

        public override string? Against(Rect hole, Element? self)
        {
            if (hole.Left < 0) return $"the opening starts {-hole.Left} mm before the start of the wall";
            try { holes.Fits(work, self, Of(hole), a); return null; }
            catch (Refusal r) { return r.Message; }
        }

        public override JsonObject Place(Rect r) => new() { ["left_mm"] = r.Left, ["width_mm"] = r.Width, ["bottom_mm"] = Wire.Tidy(r.Low - holes.Zero), ["height_mm"] = r.Height };
        public override Solid Body(Rect r)
        {
            var (shape, middle) = (holes.Shape, (r.Left + r.Right) / 2);
            var face = new[] { (r.Left, r.Low), (r.Right, r.Low), (r.Right, r.High), (r.Left, r.High) }.Select(p => shape.OnFace(p.Item1, p.Item2)).ToArray();
            return GeometryCreationUtilities.CreateExtrusionGeometry([Plan.Loop(face)], shape.Aside(middle, Thick) - shape.Aside(middle, 0), Thick.Ft());
        }
        public override List<(Element, Rect)> Standing() => wall.FindInserts(true, false, true, true).Select(wall.Document.GetElement).OfType<Opening>().Where(o => o.IsRectBoundary)
            .Select(o => ((Element)o, holes.Asked(o) is var h ? new Rect(0, h.Left, h.Bottom, h.Right, h.Top) : default)).ToList();
    }

    /// <summary>Beams, columns and walls whose places are cut out of the host where they are joined to it.</summary>
    static List<(Element Of, List<Solid> Bodies)> Cutters(HostObject host) => Joints.Cutters(host).Select(e => (e, Bodies.Of(e))).ToList();

    sealed class SlabBoard : Board
    {
        readonly Work work;
        readonly HostObject host;
        readonly Slab slab;
        readonly List<List<XYZ>> rims;
        readonly List<(Element Of, List<Solid> Bodies)> cutters;
        public override string Kind { get; }
        public override double Thick { get; }
        public override double Slack { get; }

        public SlabBoard(Work work, HostObject host, List<(Element Of, List<Solid> Bodies)> cutters)
        {
            (this.work, this.host, this.cutters) = (work, host, cutters);
            slab = new Slab(host);
            Kind = host switch { Floor => "floor_opening", RoofBase => "roof_opening", _ => "ceiling_opening" };
            var side = host is Ceiling ? slab.Lower : slab.Upper;
            rims = cutters.Count > 0 ? Cut.Whole(host, slab, side).Select(f => f.Straight).ToList() : Plan.Rims(side);
            // Across the slab where it is the thickest: between a plane above and the one under it.
            var middle = slab.Upper.MaxBy(f => f.Area)!;
            Thick = slab.Lower.Select(f => Math.Abs((f.Origin - middle.Origin).DotProduct(middle.FaceNormal))).DefaultIfEmpty(0).Min().Mm();
            // A tilted floor is cut across, not straight down, so the hole comes out aside on its other face.
            if (host is not RoofBase && !slab.Bent && middle.FaceNormal.Z < 1 - 1e-9) Slack = Math.Ceiling(Thick * Math.Tan(Math.Acos(middle.FaceNormal.Z)));
        }

        public override (double, double) Deep(XYZ p)
        {
            double To(IReadOnlyList<PlanarFace> side) => side.Min(f => Math.Abs((p - f.Origin).DotProduct(f.FaceNormal))).Mm();
            return (To(slab.Upper), To(slab.Lower));
        }

        public override Rect Around(List<Curve> edges)
        {
            Rect At(double turn)
            {
                var (u, v) = (new XYZ(Math.Cos(turn), Math.Sin(turn), 0), new XYZ(-Math.Sin(turn), Math.Cos(turn), 0));
                double Most(XYZ way) => edges.Max(c => WallShape.Furthest(c, p => p.DotProduct(way))).Mm();
                return new(turn, -Most(-u), -Most(-v), Most(u), Most(v));
            }
            var turns = edges.OfType<Line>().Select(l => l.Direction).Where(d => Math.Abs(d.Z) < 1e-6).Select(d => Math.Round((Math.Atan2(d.Y, d.X) + 2 * Math.PI) % (Math.PI / 2), 6)).Select(t => t > Math.PI / 2 - 1e-5 ? 0 : t);
            // The one along the axes of the project when another is no smaller.
            return turns.Prepend(0).Distinct().Select(At).Aggregate((best, next) => next.Width * next.Height < best.Width * best.Height * 0.999 ? next : best);
        }

        public override string? Against(Rect hole, Element? self)
        {
            var (at, own) = (hole.Corners, self is Opening o ? Cut.Corners(o) : null);
            if (!Plan.Within(at, rims[0])) return "the opening goes beyond the edge";
            if (!rims.Skip(1).Where(h => own is null || !Plan.Same(h, own)).All(h => Plan.Apart(at, h))) return "the opening overlaps another one that already exists";
            if (cutters.Count == 0) return null;
            var body = Body(hole);
            return cutters.FirstOrDefault(c => c.Bodies.Any(s => Crosses(s, body, host.get_BoundingBox(null)))).Of is { } met ? $"the opening falls on '{work.Words(met)}'" : null;
        }

        public override JsonObject Place(Rect r) => new() { ["contour_mm"] = Plan.Contour(r.Corners) };
        public override Solid Body(Rect r) => host.get_BoundingBox(null) is var box
            ? GeometryCreationUtilities.CreateExtrusionGeometry([Plan.Loop(r.Corners.Select(p => new XYZ(p.X, p.Y, box.Min.Z)).ToArray())], XYZ.BasisZ, box.Max.Z - box.Min.Z) : null!;
        public override List<(Element, Rect)> Standing() => new FilteredElementCollector(host.Document).OfClass(typeof(Opening)).Cast<Opening>().Where(o => o.Host?.Id == host.Id)
            .Select(o => (Of: o, Corners: Cut.Corners(o))).Where(x => x.Corners is { Count: 4 })
            .Select(x => (Opening: (Element)x.Of, At: Around(x.Corners!.Select((p, i) => (Curve)Line.CreateBound(p, x.Corners![(i + 1) % 4])).ToList()), Area: Plan.Area(x.Corners!)))
            .Where(x => Math.Abs(x.At.Width.Ft() * x.At.Height.Ft() - x.Area) < 0.001 * x.Area).Select(x => (x.Opening, x.At)).ToList();
    }

    /// <summary>A hole that is to be made. Larger: the opening that is made larger for it.</summary>
    sealed record Need(Rect At, Spot For, Element? Larger);

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (doc, told, made, left) = (work.Doc, new JsonObject(), new List<(HostObject Host, Need Need, JsonObject Place, JobStep Step)>(), new JsonArray());
        Args Set(string name, BuiltInCategory[] usual)
        {
            var asked = a.Group(name)?.Json.DeepClone().AsObject() ?? [];
            if (asked["categories"] is null) asked["categories"] = new JsonArray(usual.Select(c => (JsonNode)c.ToString()).ToArray());
            return Args.Check(asked, Picked, a.Where(name));
        }
        var (runs, picked) = (Set("through", Runs), Set("hosts", Solids));
        List<Others> nets = a.Flag("in_links") ? Linked(doc, runs, told, a.Where("in_links")) : [Own(work, runs)];
        void Leave(Element host, Spot spot, string why) => left.Add((JsonNode)new JsonObject { ["host"] = work.Words(host), ["through"] = Named(work, spot), ["why"] = why });

        var asked = Query.Filter(doc, picked).Where(work.Stage.Has).OrderBy(h => h.Id.Value).ToList();
        var (hosts, frame) = (asked.Where(e => e is Wall or Floor or RoofBase or Ceiling).Cast<HostObject>().ToList(), asked.OfType<FamilyInstance>().ToList());
        foreach (var one in frame)
            if (Across(one, nets) is { Count: > 0 } across)
                Leave(one, new(across, [], false, false, 0), "the job itself does not cut a load-bearing element: go around it or, if the structural engineer has allowed it, make an opening in the beam or column with command frame_opening.create");
        var named = frame.Select(e => e.Id).ToHashSet();
        foreach (var host in hosts)
        {
            var (board, needs) = Wanted(work, a, host, nets, named, Leave);
            foreach (var need in needs)
            {
                var values = board!.Place(need.At);
                made.Add((host, need, values.DeepClone().AsObject(), new(board.Kind + (need.Larger is null ? ".create" : ".change"), values)));
                if (need.Larger is null) values[host switch { Wall => "wall", Floor => "floor", RoofBase => "roof", _ => "ceiling" }] = host.UniqueId;
                else
                {
                    values["id"] = need.Larger.UniqueId;
                    if (a.Flag("over_hand_changes")) values["over_hand_changes"] = true;
                }
                yield return made[^1].Step;
            }
        }

        told["holes"] = new JsonArray(made.Select(m =>
        {
            var row = new JsonObject { ["opening"] = work.NameOf(doc.GetElement(m.Step.Element)), ["host"] = work.Words(m.Host), ["level"] = Facts.LevelOf(m.Host)?.Name };
            foreach (var (name, value) in m.Place) row[name] = value?.DeepClone();
            if (m.Host is Wall) row["bottom_elevation_mm"] = m.Need.At.Low;
            else (row["width_mm"], row["length_mm"]) = (m.Need.At.Width, m.Need.At.Height);
            row["through"] = Named(work, m.Need.For);
            if (m.Need.Larger is not null) row["made_larger"] = true;
            return (JsonNode)row;
        }).ToArray());
        if (left.Count > 0) told["not_made"] = left;
        if (Idle(work, a, hosts.Select(h => h.Id).ToHashSet(), also) is { Count: > 0 } idle)
        {
            told["empty"] = idle;
            also.Add($"Nothing passes through earlier MEP openings any more: {idle.Count}, they are in empty. The run was moved or removed; if they are not needed: element.delete");
        }
        if (made.Where(m => m.Need.Larger is null).ToList() is { Count: > 0 } fresh)
            work.Transact.Do<object?>("Archi: opening purpose", a.At, () => { foreach (var m in fresh) Note.Give(doc.GetElement(m.Step.Element), Purpose); return null; });
        yield return new(told);
    }

    /// <summary>What is picked together with its insulation: that has a category and a type of its own and no level, so by itself it would be left out.</summary>
    static List<ElementId> Clad(Document doc, IEnumerable<Element> picked)
    {
        var all = picked.Select(e => e.Id).ToHashSet();
        all.UnionWith(new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_PipeInsulations, BuiltInCategory.OST_DuctInsulations])).WhereElementIsNotElementType()
            .OfType<InsulationLiningBase>().Where(i => all.Contains(i.HostElementId)).Select(i => i.Id).ToList());
        return [.. all];
    }

    static Others Own(Work work, Args runs)
    {
        // Insulation stands as long as what it is on.
        bool Has(Element e) => work.Stage.Has(e is InsulationLiningBase cover && work.Doc.GetElement(cover.HostElementId) is { } on ? on : e);
        return new(work.Doc, Transform.Identity, Clad(work.Doc, Query.Filter(work.Doc, runs).Where(Has)), null);
    }

    static List<Others> Linked(Document doc, Args runs, JsonObject reply, string at) => Others.Linked(doc, (of, place) => Clad(of, Query.Filter(of, runs, place)).Select(of.GetElement), reply, at);

    /// <summary>
    /// Holes that this job made earlier and that nothing goes through any more. All runs count here, those of links too,
    /// whatever is asked about: a hole for a duct is not empty when the request is about pipes.
    /// </summary>
    static JsonArray Idle(Work work, Args a, HashSet<ElementId> hosts, List<string> also)
    {
        var (doc, told) = (work.Doc, new JsonArray());
        var own = Note.On<Opening>(doc).Where(o => o.Host is not null && hosts.Contains(o.Host.Id) && Note.Purpose(o) == Purpose).GroupBy(o => o.Host.Id).ToList();
        if (own.Count == 0) return told;
        var (every, passed) = (Args.Check(new JsonObject { ["categories"] = new JsonArray(Runs.Select(c => (JsonNode)c.ToString()).ToArray()) }, Picked, a.At), new JsonObject());
        List<Others> nets = [Own(work, every)];
        if (new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Any()) nets.AddRange(Linked(doc, every, passed, a.At));
        bool Used(Solid hole)
        {
            var box = Bodies.Box(hole);
            foreach (var net in nets)
                foreach (var one in net.Near(box.Min, box.Max).SelectMany(net.Body))
                    try { if (Bodies.Common(hole, one) is not null) return true; }
                    // Where Revit cannot tell, nothing is said against the hole.
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { return true; }
            return false;
        }
        foreach (var some in own)
        {
            var host = (HostObject)doc.GetElement(some.Key);
            Board board;
            try { board = host is Wall wall ? new WallBoard(work, wall, a) : new SlabBoard(work, host, Cutters(host)); }
            catch (Refusal) { continue; }
            foreach (var (opening, at) in board.Standing())
            {
                if (some.All(o => o.Id != opening.Id) || Used(board.Body(at))) continue;
                var row = new JsonObject { ["opening"] = work.NameOf(opening), ["host"] = work.Words(host), ["level"] = Facts.LevelOf(host)?.Name };
                foreach (var (name, value) in board.Place(at)) row[name] = value?.DeepClone();
                told.Add((JsonNode)row);
            }
        }
        if (told.Count > 0 && passed["links_skipped"] is JsonArray unseen) also.Add($"These links were not examined, and openings may be needed for their MEP systems: {string.Join("; ", unseen.Select(l => l!.ToString()))}");
        return told;
    }

    /// <summary>The holes that a host needs. The places where none can be made are left with the reason.</summary>
    /// <summary>The two have a common place, and it is not below or above the host.</summary>
    static bool Crosses(Solid cutter, Solid one, BoundingBoxXYZ host)
    {
        try
        {
            if (Bodies.Common(cutter, one) is not { } shared) return false;
            var box = Bodies.Box(shared);
            return Math.Min(box.Max.Z, host.Max.Z) - Math.Max(box.Min.Z, host.Min.Z) > Sheet.LengthTolerance.Ft();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
    }

    /// <summary>What goes into a beam, a column or a footing. An opening that is there already leaves nothing to share.</summary>
    static List<(Element Of, string? Link)> Across(FamilyInstance one, List<Others> nets)
    {
        if (one.get_BoundingBox(null) is not { } box) return [];
        var own = new Lazy<List<Solid>>(() => Bodies.Of(one));
        return nets.SelectMany(n => n.Near(box.Min, box.Max).Where(e => n.Body(e).Any(b => own.Value.Any(o => Crosses(o, b, box)))).Select(e => (e, n.Link))).ToList();
    }

    /// <param name="named">Beams and columns that are told by themselves.</param>
    static (Board?, List<Need>) Wanted(Work work, Args a, HostObject host, List<Others> nets, HashSet<ElementId> named, Action<HostObject, Spot, string> leave)
    {
        if (host.get_BoundingBox(null) is not { } box) return (null, []);
        var near = nets.SelectMany(n => n.Near(box.Min, box.Max).Select(e => (Net: n, Of: e))).ToList();
        var met = new List<Spot>();
        var body = near.Count == 0 ? [] : Bodies.Of(host);
        var cutters = near.Count == 0 ? [] : Cutters(host);
        foreach (var (net, e) in near)
        {
            var (edges, failed) = (new List<Curve>(), false);
            foreach (var one in net.Body(e))
                foreach (var own in body)
                    try { if (Bodies.Common(own, one) is { } shared) edges.AddRange(shared.Edges.Cast<Edge>().Select(x => x.AsCurve())); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { failed = true; }
            var spot = new Spot([(e, net.Link)], edges, false, false, 0);
            if (edges.Count > 0) met.Add(spot);
            else if (failed) leave(host, spot, "Revit could not calculate where they intersect");
            else if (cutters.FirstOrDefault(c => net.Body(e).Any(one => c.Bodies.Any(own => Crosses(own, one, box)))).Of is { } by && !named.Contains(by.Id)) leave(host, spot, $"at this place it is not this one but '{work.Words(by)}': the opening would have to be made there");
        }
        if (met.Count == 0) return (null, []);

        Board board;
        try { board = host is Wall wall ? new WallBoard(work, wall, a) : new SlabBoard(work, host, cutters); }
        catch (Refusal r) { leave(host, met.Aggregate((x, y) => x.With(y)), r.Message); return (null, []); }
        Rect Bare(Spot s) => board.Around(s.Edges);
        var pieces = met.Select(s =>
        {
            var deep = s.Edges.SelectMany(c => c.Tessellate()).Select(board.Deep).ToList();
            return s with { Front = deep.Min(d => d.Front) < 1, Back = deep.Min(d => d.Back) < 1, Deep = Math.Round(deep.Max(d => d.Front) - deep.Min(d => d.Front)) };
        }).ToList();
        var (through, inside) = (pieces.Where(p => p.Through).ToList(), pieces.Where(p => !p.Through).ToList());
        // A coupling, a flange or a damper inside of a wall is a part of what goes through it there, also as a bare shape of a file from another program.
        foreach (var part in inside.Where(p => p.By[0].Of is not MEPCurve or InsulationLiningBase).ToList())
            if (through.FindIndex(t => Bare(t).To(Bare(part)) < Apart) is var i and >= 0) { through[i] = through[i].With(part); inside.Remove(part); }
        foreach (var spot in Joined(inside, Bare, Apart))
            if (spot.Through) through.Add(spot);
            // What only leans against the host by a hair is no crossing.
            else if (spot.Deep >= 5) leave(host, spot, $"does not pass through: it goes in {spot.Deep} mm of {Math.Round(board.Thick)}");

        var (gap, step, between) = (a.Number("gap_mm") + board.Slack, a.Number("step_mm"), Math.Max(a.Number("join_mm"), Apart));
        var wide = new List<Spot>();
        foreach (var spot in Joined(through, Bare, Apart))
            if (Bare(spot) is var bare && bare.Width < a.Number("from_mm") && bare.Height < a.Number("from_mm")) leave(host, spot, $"thinner than from_mm: {bare.Width} x {bare.Height} mm");
            else wide.Add(spot);
        Rect Hole(Spot s) => Bare(s).Grown(gap, step);
        var needs = Joined(wide, Hole, between).Select(s => new Need(Hole(s), s, null)).ToList();
        var standing = needs.Count == 0 ? [] : board.Standing();
        if (a.Flag("widen"))
            foreach (var (opening, at) in standing)
            {
                var (all, spot) = (at, (Spot?)null);
                // Made larger for one, it may come near the next.
                while (needs.FindIndex(n => n.Larger is null && n.At.To(all) < between) is var i and >= 0)
                {
                    (all, spot) = (all.With(needs[i].At).Grown(0, step), spot?.With(needs[i].For) ?? needs[i].For);
                    needs.RemoveAt(i);
                }
                if (spot is not null) needs.Add(new(all, spot, opening));
            }
        return (board, needs.Where(n =>
        {
            if (board.Against(n.At, n.Larger) is not { } why) return true;
            leave(host, n.For, !a.Flag("widen") && standing.Any(s => s.At.To(n.At) < between) ? why.TrimEnd('.') + ". The opening that stands here will be enlarged by widen" : why);
            return false;
        }).ToList());
    }

    /// <summary>Holes with less than this between them are one hole, mm.</summary>
    const double Apart = 1;

    /// <summary>Those that are nearer to each other than asked become one, and that one may reach the next.</summary>
    static List<Spot> Joined(List<Spot> spots, Func<Spot, Rect> of, double near)
    {
        var rest = spots.Select(s => (Spot: s, At: of(s))).ToList();
        for (int i = 0; i < rest.Count; i++)
            while (rest.FindIndex(o => o.Spot != rest[i].Spot && o.At.To(rest[i].At) < near) is var j and >= 0)
            {
                var both = rest[i].Spot.With(rest[j].Spot);
                rest[i] = (both, of(both));
                rest.RemoveAt(j);
                if (j < i) i--;
            }
        return rest.Select(r => r.Spot).ToList();
    }

    static JsonArray Named(Work work, Spot spot) => new(spot.By.Where(b => b.Of is not InsulationLiningBase || spot.By.All(o => o.Of is InsulationLiningBase)).DistinctBy(b => (b.Link, b.Of.Id)).Select(b =>
    {
        string? Read(BuiltInParameter p) => b.Of.get_Parameter(p)?.AsValueString() is { Length: > 0 } v ? v : b.Of.get_Parameter(p)?.AsString() is { Length: > 0 } s ? s : null;
        var row = new JsonObject { ["name"] = b.Link is null ? work.Words(b.Of) : $"{b.Of.Category?.Name}: {b.Of.Name}", ["element_id"] = b.Of.Id.Value };
        if (Read(BuiltInParameter.RBS_CALCULATED_SIZE) is { } size) row["size"] = size;
        if (Read(BuiltInParameter.RBS_SYSTEM_NAME_PARAM) is { } system) row["system"] = system;
        if (b.Link is not null) row["link"] = b.Link;
        return (JsonNode)row;
    }).ToArray());
}
