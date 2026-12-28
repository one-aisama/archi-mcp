using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Another edge of what a view cuts, on this view only: a notch in the layer of a wall, a floor drawn a little longer.
/// Programs can only read such edges, so Revit's own tool draws them.
/// </summary>
sealed class CutProfileKind : AnnotationKind
{
    /// <summary>What the tool takes with a click: one face, or the border of two.</summary>
    const int Face = 2299, Border = 2300;

    public override string Name => "cut_profile";
    public override string Title => "cut profile edit: a different edge of a cut element, on this view only";
    public override string Synonyms => "adjust the cut profile on a section, edit cut profile, cut profile, fix section cut, change wall profile on section";
    public override bool OnScreen(Document doc) => true;
    public override bool ToBeSeen => false;
    /// <summary>One without a view divides a face of the model, see <see cref="SplitFaceKind"/>.</summary>
    public override bool Is(Element e) => e is FaceSplitter && e.OwnerViewId != ElementId.InvalidElementId;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "Plan, section or callout that cuts the element", v => v is ViewPlan { IsTemplate: false } or ViewSection { IsTemplate: false }),
        Field.Ref<Element>("element", "What is cut: wall, floor, roof, ceiling. A column, beam or other family only if joined to a neighbor or having an opening: while its solid is shared with the type, Revit does not edit it"),
        new("points_mm", Kind.List, "New edge in order, from a point on the current edge to a point on it. Walking along it, as the view shows, what remains is on the left and what is cut away is on the right")
        {
            Item = [Field.Numbers("at", 3, "Model point [x, y, z], mm. The coordinate across the view changes nothing")],
        },
        new("both_layers", Kind.Bool, "true: the boundary of two adjacent layers moves: one retreats, the other takes its place. false: one layer changes, a void remains next to it")
        {
            Optional = true, Otherwise = false,
        },
        Field.Numbers("edge_mm", 3, "Point of the edge by which to identify the layer that changes. Not named: by the start of the line. Needed if the edge there is common to two layers: name a point "
            + "where it belongs to one only, e.g. at the wall end. For a floor, slab or ceiling Revit takes on a section only the bottom layer and the boundary above it") with { Optional = true },
    ];

    static IEnumerable<FaceSplitter> On(Document doc, View view) => new FilteredElementCollector(doc).OfClass(typeof(FaceSplitter)).Cast<FaceSplitter>().Where(s => s.OwnerViewId == view.Id);
    static XYZ[] Points(Args a) => a.List("points_mm").Select(p => p.Point3("at")).ToArray();

    public override JsonObject Read(Work work, Element e)
    {
        var (splitter, view, note) = ((FaceSplitter)e, (View)work.Doc.GetElement(e.OwnerViewId), Note.Read(e));
        var o = new JsonObject { ["view"] = view.UniqueId, ["element"] = work.Doc.GetElement(splitter.SplitElementId)?.UniqueId };
        if (splitter.GetBoundaries() is not [var one] || one.Any(c => c is not Line)) o["points_mm"] = "the edge is not one line of straight segments";
        else
        {
            var path = Way(view, one.Select(c => c.GetEndPoint(0)).Append(one.Last().GetEndPoint(1))).ToList();
            // Across the view the point may be anywhere, so it stays as it was asked for.
            var asked = note?["points_mm"]?.AsArray().Select(p => p!["at"]!.AsArray()).ToList();
            var same = asked?.Count == path.Count && asked.Zip(path, (p, q) => Off(view, Plan3(p) - q)).All(d => d.Mm() <= 0.1);
            o["points_mm"] = same ? note!["points_mm"]!.DeepClone() : new JsonArray(path.Select(p => (JsonNode)new JsonObject { ["at"] = Facts.Mm(p) }).ToArray());
        }
        foreach (var said in Said) if (note?[said] is { } value) o[said] = value.DeepClone();
        return o;
    }

    /// <summary>What Revit does not tell of it afterwards.</summary>
    static readonly string[] Said = ["both_layers", "edge_mm"];

    static XYZ Plan3(JsonArray p) => new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft());
    /// <summary>
    /// Of the two sides of the line Revit keeps the left one where the view looks down or up, and the right one where it looks along the ground,
    /// whatever is cut there and on whichever edge. So on a section the line is drawn from its other end.
    /// </summary>
    static IEnumerable<XYZ> Way(View view, IEnumerable<XYZ> path) => Math.Abs(view.ViewDirection.Z) > 0.5 ? path : path.Reverse();
    static double Off(View view, XYZ way) => Math.Max(Math.Abs(way.DotProduct(view.RightDirection)), Math.Abs(way.DotProduct(view.UpDirection)));

    /// <summary>
    /// Why Revit did not take the lines after the click: it has taken another layer. Of a wall and of a roof that is the one which is clicked. Of a floor, a slab
    /// and a ceiling it is the lowest one in a section, wherever the click goes, and of their borders the one above that.
    /// </summary>
    static string Untaken(View view, Element host, Args a)
    {
        const string Ends = "Revit did not accept the line: its start and end must lie on", Rest = "for floors, slabs and ceilings it does not allow changing on a section, whatever point you name";
        var (border, known) = (a.Flag("both_layers"), a.Has("edge_mm") ? "point edge_mm" : "the start of the line");
        if (host is CeilingAndFloor && view is ViewSection && view.DetailLevel != ViewDetailLevel.Coarse
            && (host.Document.GetElement(host.GetTypeId()) as HostObjAttributes)?.GetCompoundStructure()?.LayerCount > 1)
            return border ? $"{Ends} the boundary above the bottom layer. Other boundaries {Rest}" : $"{Ends} the edge of the bottom layer. Other layers {Rest}; both_layers moves the boundary above the bottom one";
        return border ? $"{Ends} the boundary of the two layers that it took by {known}"
            : $"{Ends} the edge of one layer that it took by {known}. Name the other layer in edge_mm: a point where the edge belongs to it only, e.g. at the end face";
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var (doc, view, host, path) = (work.Doc, work.Get<View>(a, "view"), work.Get<Element>(a, "element"), Points(a));
        if (path.Length < 2 || path.Zip(path.Skip(1), (p, q) => Off(view, q - p)).Any(d => d.Mm() < 1))
            throw new Refusal("bad_args", "At least two points are needed, and adjacent ones no closer than a millimeter", a.Where("points_mm"));
        var (before, drawn) = (On(doc, view).Select(s => s.Id).ToHashSet(), Strokes.Read(view, host.Id));
        if (drawn.Count == 0) throw new Refusal("not_found", $"View '{view.Name}' does not draw '{work.Words(host)}': it is not visible there", a.Where("element"));
        // The body of a family that nothing cuts or joins is the one of its type, and Revit looks for the ends of the line on that: beside what the view shows. So no sketch is opened on it at all.
        if (host is FamilyInstance family && !family.HasModifiedGeometry())
            throw new Refusal("not_supported", $"'{work.Words(host)}' shares its solid with the type, and in a cut profile Revit edits only an element's own solid. Join the element to a neighbor (element.join), then the solid becomes its own", a.Where("element"));
        Tools.Alone(view, host, a.At, transact, ui => Tools.Trace(ui, "ID_EDIT_CUT_BOUNDARY", a.Has("edge_mm") ? a.Point3("edge_mm") : path[0], Way(view, path),
            $"At this point there is no edge of what view '{view.Name}' cuts in '{work.Words(host)}'", a.Where(a.Has("edge_mm") ? "edge_mm" : "points_mm"),
            () => Window.Bar(doc, a.Flag("both_layers") ? Border : Face, a.At), Untaken(view, host, a)));
        var made = On(doc, view).FirstOrDefault(s => !before.Contains(s.Id)) ?? throw new Refusal("revit_refused", "Revit did not change the cut profile", a.At);
        // Two places on every side, because a line that was there before may cross it at one.
        var (now, along) = (Strokes.Read(view, host.Id), path.Zip(path.Skip(1), (p, q) => new[] { p + (q - p) * 0.41, p + (q - p) * 0.59 }).SelectMany(p => p));
        if (!along.Any(p => Drawn(now, p) && !Drawn(drawn, p)))
            throw new Refusal("revit_refused", "Such an edge changes nothing: walking along the line, as the view shows, what remains must be on the left. Give the points in reverse order", a.Where("points_mm"));
        // Either side of the line may be meant to stay, so it is told whenever more has gone than the edge between its two ends. Other layers may keep the size as it was.
        var (left, whole) = (Size(now), Size(drawn));
        var lost = left.Zip(whole, (a, b) => Math.Abs(a - b).Mm()).Any(d => d >= 1) ? $"view '{view.Name}' now draws {Told(left)} mm of '{work.Words(host)}', it was {Told(whole)} mm"
            : Gone() is >= 1 and var gone ? $"on view '{view.Name}' the former lines of '{work.Words(host)}' disappeared also away from the new one, about {gone:0} mm" : null;
        if (lost is not null) work.Say($"Cut profile: {lost}. If the wrong part remains, give the points in reverse order");
        return made;

        bool Drawn(List<Stroke> lines, XYZ p) => lines.Any(s => s.Off(view, p).Mm() < 0.5);
        double[] Size(List<Stroke> lines) => new[] { view.RightDirection, view.UpDirection }
            .Select(way => lines.SelectMany(s => s.Points).Select(p => p.DotProduct(way)).ToList()).Select(x => x.Max() - x.Min()).ToArray();
        static string Told(double[] size) => $"{Math.Round(size[0].Mm(), 1)} × {Math.Round(size[1].Mm(), 1)}";

        double Gone()
        {
            const int Parts = 100;
            static List<(XYZ From, XYZ To)> Pieces(List<Stroke> lines) => lines.SelectMany(s => s.Points.Zip(s.Points.Skip(1))).ToList();
            var (there, between) = (Pieces(now), new Stroke(host.Id, [path[0], path[^1]], 0, ElementId.InvalidElementId, default));
            return Pieces(drawn).Where(l => !there.Any(m => m.From.IsAlmostEqualTo(l.From) && m.To.IsAlmostEqualTo(l.To))).Sum(l => l.From.DistanceTo(l.To).Mm() / Parts
                * Enumerable.Range(0, Parts).Select(i => l.From + (l.To - l.From) * ((i + 0.5) / Parts)).Count(p => between.Off(view, p).Mm() > 0.5 && !Drawn(now, p)));
        }
    }

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun!;
        var note = new JsonObject { ["points_mm"] = a.Json["points_mm"]!.DeepClone() };
        foreach (var said in Said) if (a.Has(said)) note[said] = a.Json[said]!.DeepClone();
        Note.Write(made, note);
        return made;
    }

    /// <summary>Drawn anew: nothing stands on such an edge.</summary>
    public override bool Change(Work work, Element e, Args a) => false;
}
