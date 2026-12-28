using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What the ready works in steel say and take alike.</summary>
abstract class SteelJob : Job
{
    protected const string NotChecked = "Archi did not check the strength: all sizes are taken from the request, a calculation or the user provides them";

    protected static Field Count(string name, string title, int most = 50) => new(name, Kind.Number, title) { Whole = true, Min = 1, Max = most };
    protected static readonly Field[] Screw =
    [
        new("diameter_mm", Kind.Number, "Diameter, mm") { Min = 1, Max = 200 }, new("standard", Kind.Text, "Standard, as in Revit") { Optional = true },
        new("grade", Kind.Text, "Strength class or grade") { Optional = true }, new("set", Kind.Text, "Set of nuts and washers") { Optional = true },
    ];
    protected static JsonObject Words(Args a, JsonObject to)
    {
        foreach (var name in new[] { "diameter_mm", "standard", "grade", "set", "length_mm" }) if (a.Json[name] is { } value) to[name] = value.DeepClone();
        return to;
    }

    /// <param name="way">Along the first side of the rectangle, and across it.</param>
    protected static XYZ[] Rectangle(XYZ middle, XYZ way, double length, XYZ across, double width) =>
        [middle - way * (length / 2) - across * (width / 2), middle + way * (length / 2) - across * (width / 2), middle + way * (length / 2) + across * (width / 2),
            middle - way * (length / 2) + across * (width / 2)];

    /// <param name="toward">The side the body lies on. None: the corners go along the middle of the thickness.</param>
    protected static JobStep Plate(XYZ[] corners, double thick, XYZ? toward, Args? from = null)
    {
        var args = new JsonObject { ["corners_mm"] = SteelSection.Json(corners), ["thickness_mm"] = thick.Mm(), ["toward_mm"] = toward is null ? null : Facts.Mm(toward) };
        if (from?.TextOr("material") is { } material) args["material"] = material;
        return new("steel_plate.create", args);
    }

    /// <summary>A grid of bolts or anchors about a middle: so many along the way over that length, and across it.</summary>
    protected static JsonObject Grid(XYZ middle, XYZ way, int along, double length, XYZ across, int rows, double width)
    {
        var first = middle - way * (along > 1 ? length / 2 : 0) - across * (rows > 1 ? width / 2 : 0);
        var o = new JsonObject { ["first_mm"] = Facts.Mm(first), ["in_row"] = along, ["rows"] = rows };
        if (along > 1) o["row_end_mm"] = Facts.Mm(first + way * length);
        if (rows > 1) o["column_end_mm"] = Facts.Mm(first + across * width);
        return o;
    }

    protected static JobStep Weld(Element one, Element other, double size, params XYZ[] line) => new("steel_weld.create", new()
        { ["parts"] = new JsonArray(SteelSection.PartOf(one), SteelSection.PartOf(other)), ["line_mm"] = SteelSection.Json(line), ["size_mm"] = size.Mm() });
}

sealed class SteelBaseJob : SteelJob
{
    public override string Name => "job.steel_base";
    public override string Title => "Steel column base with the given sizes: base plate, anchors, stiffeners, welds. Strength is not checked";
    public override string Synonyms => "column base, base plate under column, column shoe, column support connection, fix column to foundation, steel column anchoring, "
        + "column base, base plate";
    public override Field[] Fields =>
    [
        Field.Ref<FamilyInstance>("column", "Steel column", e => e is FamilyInstance { StructuralType: StructuralType.Column } && Steel.IsMember(e)),
        new("plate", Kind.Group, "Base plate, its middle under the column axis")
        {
            Item = [Field.Mm("along_web_mm", "Size along the column web, from flange to flange", 10, 5000), Field.Mm("across_mm", "Size across the web", 10, 5000),
                Field.Mm("thickness_mm", "Thickness", 1, 300), Field.Ref<Material>("material", "Material") with { Optional = true }],
        },
        new("place", Kind.Choice, "under: plate below the column bottom; inside: the plate bottom is where the column bottom is now, and the column is shortened by the plate thickness") { Options = ["under", "inside"],
            Optional = true, Otherwise = "under" },
        new("anchors", Kind.Group, "Anchors in a grid, the grid middle under the column axis")
        {
            Optional = true, Item = [Count("along_web", "Number in a row along the web"), Count("across", "Number of rows across"),
                Field.Mm("along_web_mm", "Between the outermost along the web", 0, 5000), Field.Mm("across_mm", "Between the outermost across", 0, 5000), .. Screw, Field.Mm("length_mm", "Anchor length", 1, 10000)],
        },
        new("ribs", Kind.Group, "Stiffeners between the column and the plate")
        {
            Optional = true, Item = [new("where", Kind.Choice, "web: two beyond the flanges, in the plane of the web; across: two on the sides of the web, perpendicular to it; both: all four") { Options = ["web",
                "across", "both"] },
                Field.Mm("height_mm", "Height at the column", 10, 3000), Field.Mm("toe_mm", "Height at the plate edge", 0, 3000) with { Optional = true, Otherwise = 20 },
                    Field.Mm("thickness_mm", "Thickness", 1, 100), Field.Mm("edge_mm", "Stops short of the plate edge by this much", 0, 1000) with { Optional = true, Otherwise = 10 }],
        },
        Field.Mm("weld_mm", "Leg size of the welds of the column and stiffeners to the plate. Not named: no welds", 1, 50) with { Optional = true },
        OverHand,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var column = work.Get<FamilyInstance>(a, "column");
        var s = new SteelSection(work, column, a.Where("column"));
        var plate = a.Group("plate")!;
        var (web, across, thick) = (plate.Number("along_web_mm").Ft(), plate.Number("across_mm").Ft(), plate.Number("thickness_mm").Ft());
        // Down the column, whichever of its ends is the lower one.
        var (foot, down, whole) = s.Along.Z > 0 ? (s.Start, -s.Along, s.Whole.Start) : (s.End, s.Along, s.Whole.End);
        if (a.Text("place") == "inside")
        {
            // Asked for again: the column has been cut off for this very plate.
            if ((foot + down * thick).DistanceTo(whole).Mm() < Sheet.LengthTolerance) foot = whole;
            yield return new("steel.cut", new() { ["element"] = column.UniqueId,
                ["plane"] = new JsonObject { ["at_mm"] = Facts.Mm(foot - down * thick), ["toward_mm"] = Facts.Mm(foot + down * 100.0.Ft()) }, ["over_hand_changes"] = a.Flag("over_hand_changes") });
            foot -= down * thick;
        }
        if (web < s.Height || across < s.Width) also.Add($"Plate {web.Mm():0} × {across.Mm():0} mm is smaller than the column section {s.Height.Mm():0} × {s.Width.Mm():0} mm");
        var step = Plate(Rectangle(foot, s.Up, web, s.Side, across), thick, foot + down * thick, plate);
        yield return step;
        var under = work.Doc.GetElement(step.Element);

        if (a.Group("anchors") is { } anchors)
        {
            var (n, m, wide, deep) = (anchors.Whole("along_web", 1), anchors.Whole("across", 1), anchors.Number("along_web_mm").Ft(), anchors.Number("across_mm").Ft());
            if (n > 1 && wide.Mm() < n || m > 1 && deep.Mm() < m) throw new Refusal("bad_args", "It is not said how far apart the anchors are",
                anchors.Where(n > 1 && wide.Mm() < n ? "along_web_mm" : "across_mm"));
            if (wide >= web || deep >= across) throw new Refusal("bad_args", "The anchors go beyond the plate edge", anchors.Where(wide >= web ? "along_web_mm" : "across_mm"));
            var args = Words(anchors, Grid(foot + down * (thick / 2), s.Up, n, wide, s.Side, m, deep));
            args["parts"] = new JsonArray(SteelSection.PartOf(under));
            yield return new("steel_anchors.create", args);
        }

        double? weld = a.Has("weld_mm") ? a.Number("weld_mm").Ft() : null;
        if (weld is { } size)
        {
            // Along the outer faces of both flanges and along both sides of the web.
            foreach (var side in new[] { 1, -1 }) yield return Weld(column, under, size, foot + s.Up * (side * s.Height / 2) - s.Side * (s.Width / 2),
                foot + s.Up * (side * s.Height / 2) + s.Side * (s.Width / 2));
            if (s.Web > 0) foreach (var side in new[] { 1, -1 }) yield return Weld(column, under, size, foot + s.Side * (side * s.Web / 2) - s.Up * (s.Height / 2 - s.Flange),
                foot + s.Side * (side * s.Web / 2) + s.Up * (s.Height / 2 - s.Flange));
        }

        if (a.Group("ribs") is { } ribs)
        {
            var (high, toe, t, edge, where) = (ribs.Number("height_mm").Ft(), ribs.Number("toe_mm").Ft(), ribs.Number("thickness_mm").Ft(), ribs.Number("edge_mm").Ft(), ribs.Text("where"));
            if (toe > high) throw new Refusal("bad_args", "At the plate edge the stiffener is taller than at the column", ribs.Where("toe_mm"));
            var ways = new List<(XYZ Way, double From, double To, XYZ Across)>();
            if (where != "across") ways.AddRange(new[] { 1, -1 }.Select(k => (s.Up * k, s.Height / 2, web / 2 - edge, s.Side)));
            if (where != "web") ways.AddRange(new[] { 1, -1 }.Select(k => (s.Side * k, s.Web > 0 ? s.Web / 2 : s.Width / 2, across / 2 - edge, s.Up)));
            foreach (var (way, from, to, wide) in ways)
            {
                if ((to - from).Mm() < 10) throw new Refusal("bad_args", $"No room for a stiffener: from the column to the plate edge is {(to - from + edge).Mm():0} mm", ribs.Where("where"));
                XYZ low = foot + way * from, far = foot + way * to;
                XYZ[] shape = toe.Mm() < 1 ? [low, far, low - down * high] : [low, far, far - down * toe, low - down * high];
                // On both sides of the middle plane, so that the rib stands in the plane of the web.
                var rib = Plate(shape, t, null, plate);
                yield return rib;
                if (weld is not { } leg) continue;
                var made = work.Doc.GetElement(rib.Element);
                yield return Weld(made, under, leg, low + wide * (t / 2), far + wide * (t / 2));
                yield return Weld(made, column, leg, low + wide * (t / 2), low - down * high + wide * (t / 2));
            }
        }
        also.Add(NotChecked);
        yield return new(new JsonObject
        {
            ["section_mm"] = new JsonObject { ["height"] = s.Height.Mm(), ["width"] = s.Width.Mm(), ["web"] = s.Web.Mm(), ["flange"] = s.Flange.Mm() },
            ["plate_top_mm"] = foot.Z.Mm(), ["plate_bottom_mm"] = (foot + down * thick).Z.Mm(),
        });
    }
}

sealed class SteelSpliceJob : SteelJob
{
    public override string Name => "job.steel_splice";
    public override string Title => "Splice of two steel beams with flange and web cover plates, bolted or welded. Strength is not checked";
    public override string Synonyms => "beam splice, field splice, join beams, splice cover plates, bolted beam splice, extend beam, connect two beams into one, "
        + "bolted splice";

    static Field[] Bolts(string along, string across) =>
    [
        Count("along", "Bolts along the beam on each side of the splice"), Count("rows", $"Rows {across}"), Field.Mm("from_end_mm", "From the beam end to the first bolt", 1, 5000),
        Field.Mm("step_mm", "Bolt spacing along the beam", 0, 5000) with { Optional = true, Otherwise = 0 },
            Field.Mm("between_mm", $"Between the outermost rows {across}", 0, 5000) with { Optional = true, Otherwise = 0 }, .. Screw,
    ];

    public override Field[] Fields =>
    [
        Field.Ref<FamilyInstance>("first", "First beam", Steel.IsMember), Field.Ref<FamilyInstance>("second", "Second beam: on the same axis as the first, of the same section", Steel.IsMember),
        new("flanges", Kind.Group, "Cover plates on the outside of both flanges") { Optional = true,
            Item = [Field.Mm("length_mm", "Length along the beam", 10, 10000), Field.Mm("width_mm", "Width", 10, 3000), Field.Mm("thickness_mm", "Thickness", 1, 200),
            new("bolts", Kind.Group, "Bolts of the cover plate. Without them the cover plate is welded") { Optional = true, Item = Bolts("", "across the flange") }] },
        new("web", Kind.Group, "Web cover plates") { Optional = true, Item = [Field.Mm("length_mm", "Length along the beam", 10, 10000), Field.Mm("height_mm", "Height", 10, 3000),
            Field.Mm("thickness_mm", "Thickness", 1, 200), new("sides", Kind.Number, "On one side of the web or on two") { Whole = true, Min = 1, Max = 2, Optional = true, Otherwise = 2 },
            new("bolts", Kind.Group, "Bolts of the cover plate. Without them the cover plate is welded") { Optional = true, Item = Bolts("", "over the web height") }] },
        Field.Mm("weld_mm", "Leg size of the welds of cover plates without bolts", 1, 50) with { Optional = true },
        Field.Ref<Material>("material", "Material of the cover plates") with { Optional = true },
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (one, two) = (new SteelSection(work, work.Get<FamilyInstance>(a, "first"), a.Where("first"), true), new SteelSection(work, work.Get<FamilyInstance>(a, "second"), a.Where("second"), true));
        if (one.Member.Id == two.Member.Id) throw new Refusal("bad_args", "The same beam is named twice", a.Where("second"));
        // From the first beam into the second one.
        var (end, start) = new[] { (one.End, two.Start), (one.End, two.End), (one.Start, two.Start), (one.Start, two.End) }.MinBy(p => p.Item1.DistanceTo(p.Item2));
        var way = end.IsAlmostEqualTo(one.End) ? one.Along : -one.Along;
        var aside = (start - end) - way * (start - end).DotProduct(way);
        if (aside.GetLength().Mm() > 1 || Math.Abs(one.Along.DotProduct(two.Along)) < 0.99999) throw new Refusal("bad_args",
            $"The beams are not on one axis: at the splice they are off by {Math.Round(aside.GetLength().Mm(), 1)} mm", a.Where("second"));
        if (Math.Abs(one.Height - two.Height).Mm() > 0.5 || Math.Abs(one.Width - two.Width).Mm() > 0.5 || Math.Abs(one.Up.DotProduct(two.Up)) < 0.9999) throw new Refusal("bad_args",
            "The beam sections differ or are rotated differently: a cover plate will not fit on them", a.Where("second"));
        var gap = (start - end).DotProduct(way);
        if (gap.Mm() is < -0.5 or > 100) throw new Refusal("bad_args", gap < 0 ? $"The beams overlap each other by {-gap.Mm():0.#} mm"
            : $"There is {gap.Mm():0.#} mm between the beam ends: a splice will not work", a.Where("second"));
        if (!a.Has("flanges") && !a.Has("web")) throw new Refusal("bad_args", "It is not said which cover plates to put: flanges, web or both", a.At);
        var middle = (end + start) / 2;

        var covers = new List<(Args Asked, XYZ Out, double Off, XYZ Across, double Wide)>();
        if (a.Group("flanges") is { } f) covers.AddRange(new[] { 1, -1 }.Select(k => (f, one.Up * k, one.Height / 2, one.Side, f.Number("width_mm").Ft())));
        if (a.Group("web") is { } w)
        {
            if (one.Web == 0) throw new Refusal("not_supported", "This section has no web", a.Where("web"));
            if (w.Number("height_mm").Ft() > one.Height - 2 * one.Flange) throw new Refusal("bad_args", $"The cover plate does not fit between the flanges: there is {(one.Height - 2 * one.Flange).Mm():0} mm there",
                w.Where("height_mm"));
            covers.AddRange(new[] { 1, -1 }.Take(w.Whole("sides", 2)).Select(k => (w, one.Side * k, one.Web / 2, one.Up, w.Number("height_mm").Ft())));
        }
        var webs = new List<Element>();
        foreach (var (asked, side, off, across, wide) in covers)
        {
            var (length, thick, face, web) = (asked.Number("length_mm").Ft(), asked.Number("thickness_mm").Ft(), middle + side * off, asked.At == a.Where("web"));
            var step = Plate(Rectangle(face, way, length, across, wide), thick, face + side * thick, a);
            yield return step;
            var cover = work.Doc.GetElement(step.Element);
            if (web) webs.Add(cover);
            if (asked.Group("bolts") is not { } bolts)
            {
                if (!a.Has("weld_mm")) throw new Refusal("bad_args", "A cover plate needs bolts (bolts) or a weld leg size (weld_mm)", asked.At);
                // Along both long edges, apart on each beam, and across both ends.
                foreach (var (beam, sign) in new[] { (one.Member, -1), (two.Member, 1) })
                {
                    XYZ near = face + way * (sign * gap / 2), far = face + way * (sign * length / 2);
                    yield return Weld(cover, beam, a.Number("weld_mm").Ft(), near - across * (wide / 2), far - across * (wide / 2), far + across * (wide / 2), near + across * (wide / 2));
                }
                continue;
            }
            // Bolts of the web go through the covers of both its sides, so they wait for the second one.
            if (web && webs.Count < asked.Whole("sides", 2)) continue;
            var (n, m, first, pitch, apart, d) = (bolts.Whole("along", 1), bolts.Whole("rows", 1), bolts.Number("from_end_mm").Ft(), bolts.Number("step_mm").Ft(),
                bolts.Number("between_mm").Ft(), bolts.Number("diameter_mm").Ft());
            if (n > 1 && pitch < d) throw new Refusal("bad_args", "The bolt spacing is less than the bolt diameter", bolts.Where("step_mm"));
            if (m > 1 && apart < d * (m - 1)) throw new Refusal("bad_args", "The bolt rows overlap each other", bolts.Where("between_mm"));
            if (gap / 2 + first + pitch * (n - 1) + d / 2 >= length / 2 || apart + d >= wide) throw new Refusal("bad_args", "The bolts do not fit on the cover plate", bolts.At);
            foreach (var (beam, sign) in new[] { (one.Member, -1), (two.Member, 1) })
            {
                var at = face + way * (sign * (gap / 2 + first + pitch * (n - 1) / 2));
                var args = Words(bolts, Grid(at, way, n, pitch * (n - 1), across, m, apart));
                args["parts"] = new JsonArray((web ? webs : [cover]).Append(beam).Select(e => (JsonNode)SteelSection.PartOf(e)).ToArray());
                yield return new("steel_bolts.create", args);
            }
        }
        also.Add(NotChecked);
        yield return new(new JsonObject { ["gap_mm"] = gap.Mm(), ["joint_at_mm"] = Facts.Mm(middle),
            ["section_mm"] = new JsonObject { ["height"] = one.Height.Mm(), ["width"] = one.Width.Mm(), ["web"] = one.Web.Mm(), ["flange"] = one.Flange.Mm() } });
    }
}
