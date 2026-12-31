using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>
/// Tags everything of the named categories on a view, so that no tag lies over another, a dimension, a text or its own element, and as
/// little of the drawing as may be lies under it. A room has its tag inside, or beside itself on a leader when there is no room inside.
/// </summary>
sealed class TagAll : Job
{
    /// <summary>How far from a room its tag may stand, how close to each other places are tried, and how far into the room its leader goes, millimetres of paper.</summary>
    const double Aside = 60, Apart = 1.5, Within = 3;
    /// <summary>In a large hall places are farther apart: so many along its longer side are enough.</summary>
    const int Many = 60;

    public override string Name => "tag.all";
    public override string Title => "Tag in the view everything named that has no tag yet. Tags do not overlap each other, dimensions, texts or the elements themselves; where it is tight they are moved out on a leader, room tags too";
    public override string Synonyms => "label all, label doors and windows, tags on all doors, room tags, tag all doors, tag windows, tags for everything, "
        + "tag rooms, tag all not tagged, tags where missing, forgotten tags, label room names, label rooms with area, tag the whole plan, "
        + "tag every room, tag untagged";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "Plan, section, elevation or detail", v => v is ViewPlan or ViewSection),
        new("categories", Kind.List, "What to tag")
        {
            Item =
            [
                new("category", Kind.Text, "Category, as in Revit or OST_…: walls, doors, rooms"),
                Field.Ref<FamilySymbol>("tag_type", "Tag type; without it the one used in the project") with { Optional = true },
            ],
        },
        new("leader", Kind.Bool, "May be moved out on a leader when there is no room nearby") { Optional = true, Otherwise = true },
    ];

    /// <summary>A rectangle on the view, in feet along its right and up directions.</summary>
    readonly record struct Rect(double Left, double Down, double Right, double Up)
    {
        public double Wide => Right - Left;
        public double High => Up - Down;
        public (double X, double Y) Middle => ((Left + Right) / 2, (Down + Up) / 2);
        public bool Meets(Rect o) => Left < o.Right - 1e-6 && o.Left < Right - 1e-6 && Down < o.Up - 1e-6 && o.Down < Up - 1e-6;
        public bool Holds(Rect o) => Left <= o.Left && o.Right <= Right && Down <= o.Down && o.Up <= Up;
        public Rect Wider(double by) => new(Left - by, Down - by, Right + by, Up + by);
        public static Rect Around((double X, double Y) c, double wide, double high) => new(c.X - wide / 2, c.Y - high / 2, c.X + wide / 2, c.Y + high / 2);

        /// <summary>A line goes through it or lies in it.</summary>
        public bool Cut(XYZ a, XYZ b)
        {
            var (from, to) = (0.0, 1.0);
            foreach (var (at, way, low, high) in new[] { (a.X, b.X - a.X, Left, Right), (a.Y, b.Y - a.Y, Down, Up) })
                if (Math.Abs(way) < 1e-9)
                {
                    if (at <= low || high <= at) return false;
                }
                else
                {
                    var (p, q) = ((low - at) / way, (high - at) / way);
                    (from, to) = (Math.Max(from, Math.Min(p, q)), Math.Min(to, Math.Max(p, q)));
                }
            return from < to;
        }
    }

    /// <summary>The size of the head of a tag and where its middle stands from its point.</summary>
    readonly record struct Size(double Wide, double High, double X, double Y);

    /// <summary>A place for a tag: what its words take and the point Revit keeps for them.</summary>
    /// <param name="End">Where its leader ends, null when it stands without one.</param>
    sealed record Place(Rect Box, (double X, double Y) Head, (double X, double Y)? End)
    {
        public static Place At((double X, double Y) centre, Size size, (double X, double Y)? end) => new(Rect.Around(centre, size.Wide, size.High), (centre.X - size.X, centre.Y - size.Y), end);
        public double Long => End is var (x, y) ? Math.Sqrt((Box.Middle.X - x) * (Box.Middle.X - x) + (Box.Middle.Y - y) * (Box.Middle.Y - y)) : 0;
    }

    /// <summary>What a room takes on a view: its outline on a plan, its width and height on a section.</summary>
    sealed class Shape(View view, SpatialElement room, Rect box)
    {
        readonly List<(XYZ From, XYZ To)> edges = view is ViewPlan ? Heart.Edges(room).Select(e => (On(view, e.From), On(view, e.To))).ToList() : [];

        static XYZ On(View view, XYZ p) => Flatten(view, p) is var (x, y) ? new(x, y, 0) : p;
        bool Has((double X, double Y) p) => Heart.Holds(edges, new(p.X, p.Y, 0));
        bool Crosses(Rect r) => edges.Any(e => r.Cut(e.From, e.To));

        public bool Holds(Place p) => edges.Count == 0 ? box.Holds(p.Box) : Has(p.Head) && Has(p.Box.Middle) && !Crosses(p.Box);
        public bool IsClearOf(Place p) => edges.Count == 0 ? !box.Meets(p.Box) : !Has(p.Box.Middle) && !Crosses(p.Box);

        /// <summary>The nearest to a point outside that is still in the room, a little way from its wall. Null where the corner is too narrow for that.</summary>
        public (double X, double Y)? Near((double X, double Y) p)
        {
            if (edges.Count == 0) return null;
            var from = new XYZ(p.X, p.Y, 0);
            var wall = edges.Select(e => Plan.Nearest(e.From, e.To, from)).MinBy(from.DistanceTo)!;
            var within = wall + (wall - from).Normalize() * view.Scale * Within.Ft();
            return Has((within.X, within.Y)) ? (within.X, within.Y) : null;
        }
    }

    static (double X, double Y) Flatten(View view, XYZ p) => (p.DotProduct(view.RightDirection), p.DotProduct(view.UpDirection));
    /// <summary>On the plane of the view, where TextRoom has all that is there already.</summary>
    static XYZ Lift(View view, (double X, double Y) p) => Flat.Onto(view, view.RightDirection * p.X + view.UpDirection * p.Y);
    static Patch On(View view, Rect r) => new(Lift(view, r.Middle), view.RightDirection, r.Wide / 2, r.High / 2);

    static Rect? Box(View view, Element e)
    {
        if (e.get_BoundingBox(view) is not { } box) return null;
        var corners = from x in new[] { box.Min.X, box.Max.X }
                      from y in new[] { box.Min.Y, box.Max.Y }
                      from z in new[] { box.Min.Z, box.Max.Z }
                      select Flatten(view, box.Transform.OfPoint(new XYZ(x, y, z)));
        var all = corners.ToList();
        return new Rect(all.Min(c => c.X), all.Min(c => c.Y), all.Max(c => c.X), all.Max(c => c.Y));
    }

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var doc = work.Doc;
        var view = work.Get<View>(a, "view");
        var gap = view.Scale * 1.0.Ft();
        var tagged = Tagged(view);
        var room = new TextRoom(view);
        room.Read();
        // Symbols of what is being tagged are not to be written over; whatever is much larger than a tag may be.
        foreach (var wanted in a.List("categories"))
            foreach (var e in Terms.Categories(doc, wanted.Text("category"), wanted.Where("category")).SelectMany(c => new FilteredElementCollector(doc, view.Id).OfCategoryId(c).WhereElementIsNotElementType()))
                if (e.Location is LocationPoint && e is not SpatialElement && Box(view, e) is { } symbol && Math.Max(symbol.Wide, symbol.High) < view.Scale * 15.0.Ft()) room.Take(On(view, symbol), e.Category.Name);
        // Sizes of the tags already there: what has no room is then known without putting it down.
        var sizes = new Dictionary<ElementId, Size>();
        foreach (var t in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>().Where(t => !t.HasLeader))
            if (Box(view, t) is { } drawn) sizes[t.GetTypeId()] = Measured(view, drawn, t.TagHeadPosition);
        var viewUid = view.UniqueId;
        var (done, leader) = (new HashSet<ElementId>(), a.Flag("leader"));

        // The tags of rooms are the largest and have the fewest places: the others find theirs beside them.
        bool OfRooms(Args wanted) => Terms.Categories(doc, wanted.Text("category"), wanted.Where("category")).Any(c => c.Value is (long)BuiltInCategory.OST_Rooms or (long)BuiltInCategory.OST_MEPSpaces or (long)BuiltInCategory.OST_Areas);
        foreach (var wanted in a.List("categories").OrderByDescending(OfRooms))
        {
            var (categories, called) = (Terms.Categories(doc, wanted.Text("category"), wanted.Where("category")), $"'{wanted.Text("category")}'");
            // The small rooms come last: their tags may have to stand beside them, and that must not take the only place of a larger one.
            var there = categories.SelectMany(c => new FilteredElementCollector(doc, view.Id).OfCategoryId(c).WhereElementIsNotElementType()).Where(e => done.Add(e.Id))
                .OrderByDescending(e => (e as SpatialElement)?.Area ?? 0).ThenBy(e => e.Id.Value).ToList();
            if (there.Count == 0) also.Add($"{called}: view '{view.Name}' has no such element");
            also.AddRange(InLinks(view, categories).Select(l => $"{called}: in linked file '{l.Link}' there are {l.Count} more of them in this view. tag.all does not tag them; one at a time: tag.create with the link field"));
            var types = there.Select(e => e.Category.Id).Distinct().ToDictionary(c => c, c => wanted.Has("tag_type") ? work.Get<FamilySymbol>(wanted, "tag_type") : TagKind.Usual(doc, there.First(e => e.Category.Id == c)));
            foreach (var c in types.Where(t => t.Value is null).Select(t => t.Key)) also.Add($"'{Category.GetCategory(doc, c)?.Name}': the project has no tag of this category (family.load or tag_type)");
            // A tag of another sort, such as a keynote, does not stand for this one.
            var bare = there.Where(e => types[e.Category.Id] is { } type && !tagged.Contains((e.Id, type.Category.Id))).ToList();
            foreach (var tag in bare.Select(e => types[e.Category.Id]!.Category).DistinctBy(c => c.Id))
                if (OnView.Hides(view, tag) is { } off) throw new Refusal("not_visible", $"Tags will not be visible in view '{view.Name}': {off}. {OnView.Turn(view)}", a.Where("view"));
            var had = there.Count(e => types[e.Category.Id] is not null) - bare.Count;
            if (had > 0) also.Add($"{called}: already tagged: {had}");
            var hidden = view is ViewSection ? OnView.Behind(view, bare) : [];
            var (empty, crowded, behind, unseen) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
            // A name led out of its room would look like that of any other room it stands in.
            Dictionary<ElementId, Shape>? rooms = null;
            List<Shape> Others(Element of) => [.. (rooms ??= there.OfType<SpatialElement>().Where(r => r.Area > 0 && Box(view, r) is not null).ToDictionary(r => r.Id, r => new Shape(view, r, Box(view, r)!.Value))).Where(r => r.Key != of.Id).Select(r => r.Value)];
            foreach (var element in bare)
            {
                var type = types[element.Category.Id]!;
                if (hidden.Contains(element.Id))
                {
                    behind.Add(work.Words(element));
                    continue;
                }
                if (Box(view, element) is not { } box)
                {
                    unseen.Add(work.Words(element));
                    continue;
                }
                room.Look(a.At);
                var spatial = element as SpatialElement;
                var id = $"M{view.Id.Value}.{element.Id.Value}";
                var anchor = spatial?.Location is LocationPoint own ? Flatten(view, own.Point) : box.Middle;
                Patch Words(Place p) => On(view, p.Box);
                (IEnumerable<Place> Near, IEnumerable<Place> Far) Places(Size size) => spatial is not null ? Of(view, spatial, box, anchor, size) : Of(view, element, box, anchor, size, gap);
                Place? Find(Size size)
                {
                    var (near, far) = Places(size);
                    // The name of a room is better over a line inside it than beside it, any other tag is better on a leader than over a line.
                    var close = room.Best(near, Words, gap / 2, clean: leader && spatial is null);
                    if (close is not null || !leader) return close;
                    var others = Others(element);
                    bool Reached(Place p) => !room.Strikes(Lift(view, p.Box.Middle), Lift(view, p.End!.Value));
                    return room.Best(far.Where(p => others.All(o => o.IsClearOf(p)) && Reached(p)), Words, gap / 2, clean: spatial is null)
                        ?? room.Best(near, Words, gap / 2) ?? room.Best(far.Where(Reached), Words, gap / 2) ?? room.Best(far, Words, gap / 2);
                }
                void GiveUp(Size size)
                {
                    var (near, far) = Places(size);
                    var what = room.InWay((leader ? near.Concat(far) : near).Select(Words), gap / 2).Take(3).ToList();
                    crowded.Add($"{work.Words(element)} — {(what.Count > 0 ? $"in the way: {string.Join(", ", what)}" : "the tag is larger than the room")}");
                }
                // The tag of a room is as wide as its name: it is put down first and measured.
                Size? known = spatial is null && sizes.TryGetValue(type.Id, out var before) ? before : null;
                var place = known is { } size ? Find(size) : null;
                if (known is { } small && place is null)
                {
                    GiveUp(small);
                    continue;
                }
                var step = new JobStep("tag.create", new()
                {
                    ["id"] = id, ["element"] = element.UniqueId, ["view"] = viewUid, ["tag_type"] = type.UniqueId, ["position_mm"] = Flat.Point(view, Lift(view, place?.Head ?? anchor)),
                    ["leader"] = place?.End is not null, ["empty_ok"] = true,
                });
                yield return step;
                var tag = doc.GetElement(step.Element);
                if (TagKind.Blank((tag as IndependentTag)?.TagText ?? (tag as SpatialElementTag)?.TagText)) empty.Add(work.Words(element));
                if (Box(view, tag) is not { } drawn)
                {
                    unseen.Add(work.Words(element));
                    yield return new JobStep("element.delete", new() { ["id"] = id });
                    continue;
                }
                var at = tag is IndependentTag it ? it.TagHeadPosition : ((SpatialElementTag)tag).TagHeadPosition;
                var head = Flatten(view, at);
                // A leader is part of the drawn box, so the size is taken only from a tag without one.
                var real = place?.End is not null && known is { } k ? k : Measured(view, drawn, at);
                sizes[type.Id] = real;
                var placed = Rect.Around((head.X + real.X, head.Y + real.Y), real.Wide, real.High);
                if (place is null || !room.Free(On(view, placed)))
                {
                    if (Find(real) is not { } better)
                    {
                        yield return new JobStep("element.delete", new() { ["id"] = id });
                        GiveUp(real);
                        continue;
                    }
                    if (Math.Abs(better.Head.X - head.X) > 1e-4 || Math.Abs(better.Head.Y - head.Y) > 1e-4 || better.End is null != place?.End is null)
                    {
                        var change = new JsonObject { ["id"] = id, ["position_mm"] = Flat.Point(view, Lift(view, better.Head)), ["leader"] = better.End is not null };
                        if (spatial is not null && better.End is { } end) change["end_mm"] = Flat.Point(view, Lift(view, end));
                        yield return new JobStep("tag.change", change);
                    }
                    (place, placed) = (better, better.Box);
                }
                room.Take(On(view, placed), tag.Category.Name);
                // Another tag at the end of a leader would look like the one it belongs to.
                if (place.End is { } tip) room.Reserve(Lift(view, placed.Middle), Lift(view, tip), what: tag.Category.Name);
            }
            void Tell(string what, List<string> which) { if (which.Count > 0) also.Add($"{what} ({which.Count}): {string.Join("; ", which.Take(10))}{(which.Count > 10 ? "…" : "")}"); }
            Tell("The tag is empty for now: the parameter it shows is not filled in", empty);
            Tell("Not placed, no free space", crowded);
            Tell("Without a tag: hidden by other elements in this view", behind);
            Tell("Without a tag: Revit lists them in the view but does not draw them", unseen);
        }
    }

    /// <summary>What has a tag on the view, with the category of the tag. One that a person has hidden there counts too.</summary>
    static HashSet<(ElementId Element, ElementId Tag)> Tagged(View view)
    {
        var doc = view.Document;
        var sorts = new ElementMulticlassFilter([typeof(IndependentTag), typeof(SpatialElementTag)]);
        return new FilteredElementCollector(doc, view.Id).WherePasses(sorts).Concat(new FilteredElementCollector(doc).WherePasses(sorts).WherePasses(new ElementOwnerViewFilter(view.Id))).SelectMany(t => t switch
        {
            IndependentTag i => i.GetTaggedLocalElementIds().Select(e => (e, i.Category.Id)),
            RoomTag { Room: { } room } => [(room.Id, t.Category.Id)],
            AreaTag { Area: { } area } => [(area.Id, t.Category.Id)],
            SpaceTag { Space: { } space } => [(space.Id, t.Category.Id)],
            _ => Enumerable.Empty<(ElementId, ElementId)>(),
        }).ToHashSet();
    }

    /// <summary>How many elements of the categories stand on the view out of each linked file.</summary>
    static IEnumerable<(string Link, int Count)> InLinks(View view, List<ElementId> categories)
    {
        var doc = view.Document;
        if (OnView.Hides(view, Category.GetCategory(doc, BuiltInCategory.OST_RvtLinks)) is not null) return [];
        return new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Where(l => l.GetLinkDocument() is not null).ToList()
            .Select(l => (l.GetLinkDocument().Title, OnView.Within(view, l, new ElementMulticategoryFilter(categories)).Count)).Where(l => l.Item2 > 0);
    }

    static Size Measured(View view, Rect drawn, XYZ head) => Flatten(view, head) is var p ? new Size(drawn.Wide, drawn.High, drawn.Middle.X - p.X, drawn.Middle.Y - p.Y) : default;

    /// <summary>The part of the model a cropped view shows. The name of a room beyond it would lie on whatever stands beside this view on a sheet.</summary>
    static Rect? Cropped(View view)
    {
        if (!view.CropBoxActive || view.CropBox is not { } crop) return null;
        var corners = new[] { (crop.Min.X, crop.Min.Y), (crop.Max.X, crop.Max.Y), (crop.Min.X, crop.Max.Y), (crop.Max.X, crop.Min.Y) }.Select(c => Flatten(view, crop.Transform.OfPoint(new(c.Item1, c.Item2, 0)))).ToList();
        return new(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y));
    }

    /// <summary>Where the tag of a room may stand: all over the inside, the nearest to its point first, and around it on a leader.</summary>
    static (IEnumerable<Place> Near, IEnumerable<Place> Far) Of(View view, SpatialElement room, Rect box, (double X, double Y) anchor, Size size)
    {
        var (shape, seen) = (new Shape(view, room, box), Cropped(view));
        bool Seen(Place p) => seen is not { } s || s.Holds(p.Box);
        IEnumerable<(double X, double Y)> Over(Rect r)
        {
            var step = Math.Max(view.Scale * Apart.Ft(), Math.Max(r.Wide, r.High) / Many);
            IEnumerable<double> Along(double low, double high, double from) =>
                (int)Math.Ceiling((low - from) / step) is var first ? Enumerable.Range(first, Math.Max(0, (int)Math.Floor((high - from) / step) - first + 1)).Select(i => from + i * step) : [];
            return from x in Along(r.Left, r.Right, anchor.X) from y in Along(r.Down, r.Up, anchor.Y) select (x, y);
        }
        return (Over(box).OrderBy(p => (p.X - anchor.X) * (p.X - anchor.X) + (p.Y - anchor.Y) * (p.Y - anchor.Y)).Select(p => Place.At(p, size, null)).Where(p => Seen(p) && shape.Holds(p)),
            Over(box.Wider(view.Scale * Aside.Ft())).Select(p => Place.At(p, size, null)).Where(p => Seen(p) && shape.IsClearOf(p)).Select(p => p with { End = shape.Near(p.Box.Middle) ?? anchor }).OrderBy(p => p.Long));
    }

    /// <summary>Where the tag of anything else may stand: close by first, then farther, on a leader.</summary>
    static (IEnumerable<Place> Near, IEnumerable<Place> Far) Of(View view, Element element, Rect box, (double X, double Y) anchor, Size size, double gap)
    {
        // It is kept clear of its element unless that is much larger than the tag.
        var large = box.Wide * box.High > 6 * size.Wide * size.High;
        var all = Around(view, element, box, anchor, size, gap, large).Select(p => Place.At(p.Centre, size, p.Far ? anchor : null)).Where(p => large || element.Location is LocationCurve || !p.Box.Meets(box)).Where(OffWall(view, element)).ToList();
        return (all.Where(p => p.End is null), all.Where(p => p.End is not null));
    }

    /// <summary>The tag of a door or a window stands beside its wall on a plan, not on the hatch of it.</summary>
    static Func<Place, bool> OffWall(View view, Element element)
    {
        if (view is not ViewPlan || element is not FamilyInstance { Host: Wall { Location: LocationCurve { Curve: Line line } } wall }) return _ => true;
        var (from, to) = (Flatten(view, line.GetEndPoint(0)), Flatten(view, line.GetEndPoint(1)));
        var (dx, dy) = (to.X - from.X, to.Y - from.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-9) return _ => true;
        var (ux, uy) = (dx / length, dy / length);
        return p =>
        {
            var (x, y) = p.Box.Middle;
            var (along, aside) = ((x - from.X) * ux + (y - from.Y) * uy, Math.Abs((y - from.Y) * ux - (x - from.X) * uy));
            var (wide, high) = ((p.Box.Wide * Math.Abs(ux) + p.Box.High * Math.Abs(uy)) / 2, (p.Box.Wide * Math.Abs(uy) + p.Box.High * Math.Abs(ux)) / 2);
            return aside - high >= wall.Width / 2 - 1e-3 || along + wide < 0 || along - wide > length;
        };
    }

    static IEnumerable<((double X, double Y) Centre, bool Far)> Around(View view, Element element, Rect box, (double X, double Y) anchor, Size size, double gap, bool large)
    {
        if (element.Location is LocationCurve { Curve: var curve } && curve.IsBound)
        {
            var half = element is Wall wall ? wall.Width / 2 : 0;
            foreach (var reach in new[] { 0, 1, 2, 3 })
                foreach (var t in new[] { 0.5, 0.3, 0.7, 0.15, 0.85 })
                {
                    var on = Flatten(view, curve.Evaluate(t, true));
                    var next = Flatten(view, curve.Evaluate(Math.Min(1, t + 0.01), true));
                    var (dx, dy) = (next.X - on.X, next.Y - on.Y);
                    var length = Math.Sqrt(dx * dx + dy * dy);
                    var (nx, ny) = length < 1e-9 ? (0.0, 1.0) : (-dy / length, dx / length);
                    // As far from the line as the tag itself reaches towards it.
                    var away = half + gap + (Math.Abs(nx) * size.Wide + Math.Abs(ny) * size.High) / 2 + reach * (size.High + 2 * gap);
                    foreach (var side in new[] { 1, -1 }) yield return ((on.X + side * nx * away, on.Y + side * ny * away), reach > 0);
                }
            // Lines that run close together leave room only past their ends.
            foreach (var reach in new[] { 0, 1, 2, 3 })
                foreach (var end in new[] { 0, 1 })
                {
                    var (tip, other) = (Flatten(view, curve.GetEndPoint(end)), Flatten(view, curve.GetEndPoint(1 - end)));
                    var (dx, dy) = (tip.X - other.X, tip.Y - other.Y);
                    var length = Math.Sqrt(dx * dx + dy * dy);
                    if (length < 1e-9) continue;
                    var (ux, uy) = (dx / length, dy / length);
                    var away = half + gap + (Math.Abs(ux) * size.Wide + Math.Abs(uy) * size.High) / 2 + reach * (size.Wide + 2 * gap);
                    yield return ((tip.X + ux * away, tip.Y + uy * away), true);
                }
            yield break;
        }
        if (large) yield return (anchor, false);
        foreach (var reach in new[] { 0, 1, 2, 3 })
        {
            var (x, y) = (box.Wide / 2 + size.Wide / 2 + gap + reach * size.Wide / 2, box.High / 2 + size.High / 2 + gap + reach * size.High);
            foreach (var (i, j) in new[] { (0, 1), (0, -1), (1, 0), (-1, 0), (1, 1), (-1, 1), (1, -1), (-1, -1) })
                yield return ((anchor.X + i * x, anchor.Y + j * y), reach > 0);
        }
    }
}
