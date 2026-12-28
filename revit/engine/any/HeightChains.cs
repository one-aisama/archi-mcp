using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The heights of a section or a facade: left of the building the chain of levels, sills and heads of openings and the top of the
/// building, then the levels, then the overall height; right of it the marks of sills, heads and the top. Only what the
/// viewer sees counts, and on a section also what it cuts through.
/// </summary>
sealed class HeightChains(Work work, ViewSection section, double offsetMm, double stepMm, List<string> also) : Chains(work, section, offsetMm, stepMm, also)
{
    /// <summary>What a mark takes on paper in height and in width.</summary>
    const double MarkHigh = 4.5, MarkWide = 14;
    /// <summary>Between the last row or mark and the names of levels, millimetres of paper.</summary>
    const double Between = 2;

    readonly FacadeSight sight = new(section);

    /// <summary>From where to where an element goes along a direction, mm.</summary>
    (double From, double To) Reach(Element e, XYZ way) => sight.Reach(e, way) is var r ? (r.From.Mm(), r.To.Mm()) : default;

    protected override bool Shows(Element opening) => true;

    /// <summary>Seen at this height: at some of the places along it nothing stands in front.</summary>
    bool Seen(Wall wall, Element e, double height)
    {
        var (from, to) = Reach(e, view.RightDirection);
        var deep = ((LocationCurve)wall.Location).Curve.GetEndPoint(0).DotProduct(view.ViewDirection);
        return new[] { 0.5, 0.1, 0.9 }.Any(part => sight.Sees(view.RightDirection * (from + (to - from) * part).Ft() + XYZ.BasisZ * height.Ft() + view.ViewDirection * deep, e.Id, wall.Id));
    }

    public override IEnumerable<Wanted> All()
    {
        XYZ right = view.RightDirection, up = XYZ.BasisZ, near = view.ViewDirection;
        var plane = view.Origin.DotProduct(near).Mm();
        var walls = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.Location is LocationCurve && w.get_BoundingBox(null) is not null).ToList();
        if (walls.Count == 0) throw new Refusal("not_found", "There are no walls in the view", "view");
        var roofs = new FilteredElementCollector(doc, view.Id).OfClass(typeof(RoofBase)).Where(r => r.get_BoundingBox(null) is not null).ToList();
        var wide = walls.Concat(roofs).Select(e => Reach(e, right)).ToList();
        var high = walls.Concat(roofs).Select(e => (Element: e, Reach: Reach(e, up), Near: Reach(e, near).To)).ToList();
        var (left, far) = (wide.Min(r => r.From), wide.Max(r => r.To));
        // A view that shows a part of the building has its dimensions beside that part.
        if (view.CropBoxActive && view.CropBox is var crop)
        {
            double a = crop.Transform.OfPoint(crop.Min).DotProduct(right).Mm(), b = crop.Transform.OfPoint(crop.Max).DotProduct(right).Mm();
            (left, far) = (Math.Max(left, Math.Min(a, b)), Math.Min(far, Math.Max(a, b)));
        }

        var levels = Ordered(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<Level>().Select(l => Find(Item("level", l), up)));
        if (levels.Count < 2) also.Add("Fewer than two levels in the view: there is no dimension string by levels");
        TellTwins();

        // Walls that face the viewer or look away from him show their openings when nothing stands in front; those that go away from him, when the view cuts them.
        var edges = new List<(Element Element, Spot Spot)>();
        foreach (var wall in walls.Where(w => w.Location is LocationCurve { Curve: Line }))
        {
            var facing = Math.Abs(wall.Orientation.DotProduct(near));
            if (facing is > 0.001 and < 0.999) continue;
            foreach (var e in Inserts(wall))
            {
                var (low, head) = Reach(e, up);
                if (facing < 0.5 && !(Reach(e, near) is var cut && cut.From < plane && plane < cut.To)) continue;
                foreach (var (part, height) in new[] { ("bottom", low + (head - low) * 0.1), ("top", head - (head - low) * 0.1) })
                    if ((facing < 0.5 || Seen(wall, e, height)) && Find(Item(OpeningKey(e), e, part), up) is { } spot) edges.Add((e, spot));
            }
        }

        // The highest wall or roof is the top of the building, the lowest wall that is seen down there its foot.
        var (crown, foot, top) = ((Spot?)null, (Spot?)null, (Element?)null);
        foreach (var (e, _, _) in high.OrderByDescending(h => Math.Round(h.Reach.To)).ThenByDescending(h => h.Near))
            if ((crown = Find(Item(e is Wall ? "wall" : "element", e, e is Wall ? "top" : "ridge"), up, quiet: true)) is not null) { top = e; break; }
        if (crown is not null && high.Max(h => h.Reach.To) - crown.At > 1) also.Add($"There is nothing for a dimension to take hold of at the very top of the building ({high.Max(h => h.Reach.To) / 1000:0.000}): the overall height is set up to {crown.At / 1000:0.000}");
        foreach (var (e, reach, _) in high.Where(h => h.Element is Wall).OrderBy(h => Math.Round(h.Reach.From)).ThenByDescending(h => h.Near))
        {
            var wall = (Wall)e;
            var deep = Reach(wall, near);
            if (!(deep.From < plane && plane < deep.To) && !(Math.Abs(wall.Orientation.DotProduct(near)) > 0.999 && Seen(wall, wall, reach.From + 20))) continue;
            if ((foot = Find(Item("wall", wall, "bottom"), up, quiet: true)) is not null) break;
        }
        foot = foot is null ? levels.FirstOrDefault() : levels.FirstOrDefault(l => Math.Abs(l.At - foot.At) <= 1) ?? foot;

        var passed = new List<(DatumPlane, XYZ, Patch)>();
        var (free, half) = (offsetMm * Scale, (high.Min(h => h.Reach.From) + high.Max(h => h.Reach.To)) / 2);
        var row = -left + free;
        foreach (var (kind, chains) in Different(("openings", [Ordered([.. levels, .. edges.Select(x => x.Spot), foot, crown])]), ("levels", [levels]), ("overall", [Ordered([foot, crown])])))
        {
            var spots = chains[0];
            row = Past(row, spots, up, -right, passed);
            yield return new("dimension.create", Command(kind, spots, up, right * -row.Ft() + up * half.Ft(), right * left.Ft()));
            (row, free) = (row + stepMm * Scale, free + stepMm * Scale);
        }
        Tell("Left", passed, -right, -left, free - stepMm * Scale);

        // One mark for a height: of the opening nearest the right edge, so that the leader is short.
        var marked = edges.GroupBy(x => Math.Round(x.Spot.At)).Select(g => g.MaxBy(x => Reach(x.Element, right).To)).ToList();
        if (crown is not null && marked.All(m => Math.Abs(m.Spot.At - crown.At) > 1)) marked.Add((top!, crown));
        // Heights close to each other would be written one over another: the lower of them goes farther out, and its leader passes under the words of the higher one.
        var (columns, crowded) = (new List<double>(), new List<double>());
        foreach (var (element, spot) in marked.OrderByDescending(m => m.Spot.At))
        {
            var column = columns.FindIndex(lowest => lowest - spot.At >= MarkHigh * Scale);
            if (column < 0) (column, columns) = (columns.Count, [.. columns, 0]);
            columns[column] = spot.At;
            var ((from, to), end) = (Reach(element, right), far + (offsetMm + column * MarkWide) * Scale);
            var words = new Patch(Flat.Onto(view, right * end.Ft() + up * (spot.At + MarkHigh / 2 * Scale).Ft()), right, (MarkWide / 2 * Scale).Ft(), ((MarkHigh / 2 - 0.4) * Scale).Ft());
            if (names.Any(h => h.Patch.Over(words, near))) crowded.Add(spot.At);
            JsonObject On(JsonObject what) => new()
            {
                ["id"] = $"{Prefix(view)}mark-{Math.Round(spot.At)}", ["view"] = view.UniqueId, ["on"] = what.DeepClone(),
                ["point_mm"] = new JsonArray((from + to) / 2, spot.At), ["end_mm"] = new JsonArray(end, spot.At),
            };
            // The underside of a door may be no more than the foot of its jamb, off the plane of the view: Revit takes no point there. The level at that height will do.
            yield return new("spot.create", On(spot.Ref), levels.FirstOrDefault(l => Math.Abs(l.At - spot.At) <= 1) is { } level ? On(level.Ref) : null);
        }
        var onHouse = names.Any(h => h.Patch.Centre.DotProduct(right).Mm() is var at && h.Patch.Reach(right, near).Mm() is var reach && left + 1 < at + reach && at - reach < far - 1);
        if (crowded.Count == 0 && !onHouse) yield break;
        // Heads on the left go beyond the rows there by the same rule.
        double need = offsetMm + (columns.Count - 0.5) * MarkWide, rows = names.Any(h => h.Patch.Way.DotProduct(right) < 0) ? (row + left) / Scale - stepMm : 0;
        Aside = (new()
        {
            ["views"] = new JsonArray(view.UniqueId),
            ["levels"] = new JsonObject { ["from"] = "building", ["offset_mm"] = new[] { offsetMm, need, rows }.Max() + Between, ["tail_mm"] = null },
        }, crowded.Count == 0 ? "Level names sit on the building"
            : $"Elevations {string.Join(", ", crowded.Order().Select(h => (h / 1000).ToString("+0.000;-0.000;0.000", System.Globalization.CultureInfo.InvariantCulture)))} landed on the level names");
    }

    /// <summary>Names of levels at one height are written one over another, and only one of such levels is needed on a drawing.</summary>
    void TellTwins()
    {
        bool Bare(Level level) => !new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(new ElementLevelFilter(level.Id)).Any(e => e is not (View or SketchPlane or Level) && e.Category?.CategoryType == CategoryType.Model);
        foreach (var twins in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<Level>().GroupBy(l => Math.Round(l.ProjectElevation.Mm())).Where(g => g.Count() > 1))
        {
            var bare = twins.Where(Bare).ToList();
            var extra = bare.Count > 0 && bare.Count < twins.Count() ? $"nothing is built on {Quoted(bare)}, so that is the extra one" : "keep one";
            also.Add($"Levels {Quoted(twins)} are at the same height, their names get in each other's way: {extra}. To remove it from the view: view.look with visible: false");
        }
        static string Quoted(IEnumerable<Level> levels) => string.Join(", ", levels.Select(l => $"'{l.Name}'"));
    }
}
