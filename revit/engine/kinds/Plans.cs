using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What a view cuts off at its sides, and how that is shown. On a plan by points of the project, on a section by the way from its left edge and by height.</summary>
static class Crops
{
    /// <summary>Revit lets annotations be cut no closer to the crop than this.</summary>
    const double Least = 3.175;

    public static readonly Field Contour = new("crop_contour_mm", Kind.Contour, "Crop by a polygon [x, y], mm; null: a rectangle again, set by crop_mm or the sides of the view. On a plan these are model x, y; on a section and elevation x is to the right in the view from the project origin, y is the elevation")
    {
        Optional = true, None = true, Of = "crop_mm start_mm end_mm looks bottom_mm top_mm box_mm side from_mm to_mm",
    };

    public static readonly Field[] Shown =
    [
        new("crop_shown", Kind.Bool, "Whether the crop region is visible") { Optional = true },
        Field.Numbers("annotation_crop_mm", 4, $"How far annotations may extend beyond the crop [left, top, right, bottom], mm on the sheet, at least {Least}; null: do not crop them") with { Optional = true, None = true },
        Contour,
    ];

    static Parameter? Active(View view) => view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
    static bool Upright(View view) => Math.Abs(view.ViewDirection.Z) < 0.5;

    public static void Read(View view, JsonObject into)
    {
        using var shape = view.GetCropRegionShapeManager();
        into["crop_shown"] = view.CropBoxVisible;
        into["annotation_crop_mm"] = view.CropBoxActive && Active(view)?.AsInteger() == 1 && shape.CanHaveAnnotationCrop
            ? Draw.Array(shape.LeftAnnotationCropOffset.Mm(), shape.TopAnnotationCropOffset.Mm(), shape.RightAnnotationCropOffset.Mm(), shape.BottomAnnotationCropOffset.Mm()) : null;
        into[Contour.Name] = !view.CropBoxActive ? Upright(view) ? "crop is off" : null
            : shape.Split ? "the crop is split into parts" : Corners(shape) is not { } corners ? "the crop is not a polygon"
            : Plain(view, corners) ? null : new JsonArray(corners.Select(p => (JsonNode)Flat.Point(view, p)).ToArray());
    }

    /// <summary>The scope box a view keeps to. It crops the view and turns it the way it lies itself, so the view has neither a crop nor a north of its own.</summary>
    public static Element? Box(View view) => view.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP)?.AsElementId() is { } id ? view.Document.GetElement(id) : null;

    /// <summary>Refuses to give a view what its scope box gives it.</summary>
    public static void Unboxed(View view, string lacks, string at)
    {
        if (Box(view) is not { } box) return;
        throw new Refusal("read_only_parameter", $"The view follows scope box '{box.Name}', it has no {lacks}. To remove the box from the view: element.set, VIEWER_VOLUME_OF_INTEREST_CROP, clear: true", at);
    }

    /// <summary>Has the crop an outline that somebody has drawn, not only its sides.</summary>
    public static bool Drawn(View view) { using var shape = view.GetCropRegionShapeManager(); return shape.ShapeSet; }

    static List<XYZ>? Corners(ViewCropRegionShapeManager shape) => shape.GetCropShape() is [var loop] && loop.All(c => c is Line) ? loop.Select(c => c.GetEndPoint(0)).ToList() : null;

    /// <summary>A rectangle that other fields tell: on a plan along the axes of the project, on a section along the view itself.</summary>
    static bool Plain(View view, IReadOnlyList<XYZ> corners)
    {
        var p = corners.Select(c => Upright(view) ? (X: c.DotProduct(view.RightDirection), Y: c.DotProduct(view.UpDirection)) : (c.X, c.Y)).ToList();
        double x1 = p.Min(q => q.X), x2 = p.Max(q => q.X), y1 = p.Min(q => q.Y), y2 = p.Max(q => q.Y);
        return p.Count == 4 && p.All(q => (Math.Abs(q.X - x1) < 1e-6 || Math.Abs(q.X - x2) < 1e-6) && (Math.Abs(q.Y - y1) < 1e-6 || Math.Abs(q.Y - y2) < 1e-6));
    }

    /// <summary>The rectangle [x1, y1, x2, y2] along the axes of the project, null without a crop, or words.</summary>
    public static JsonNode? Rectangle(View view)
    {
        if (!view.CropBoxActive) return null;
        using var shape = view.GetCropRegionShapeManager();
        return Corners(shape) is { } p && Plain(view, p) ? Draw.Array(p.Min(q => q.X).Mm(), p.Min(q => q.Y).Mm(), p.Max(q => q.X).Mm(), p.Max(q => q.Y).Mm()) : "the crop is not a rectangle along the project axes";
    }

    public static void Rectangle(View view, double z, Args a)
    {
        if (!a.New("crop_mm") && !(a.ForNew && a.Names("crop_mm"))) return;
        if (!a.Has("crop_mm")) { view.CropBoxActive = false; return; }
        var c = a.Numbers("crop_mm");
        if (c[2] - c[0] < 10 || c[3] - c[1] < 10) throw new Refusal("bad_args", "In a crop the second point must be greater than the first", a.Where("crop_mm"));
        Unboxed(view, "crop of its own", a.Where("crop_mm"));
        view.CropBoxActive = true;
        Set(view, [new(c[0].Ft(), c[1].Ft(), z), new(c[2].Ft(), c[1].Ft(), z), new(c[2].Ft(), c[3].Ft(), z), new(c[0].Ft(), c[3].Ft(), z)]);
        // The sides of the view are left where they are without an outline drawn in it, and a view that has one takes no scope box.
        view.Document.Regenerate();
        if (Math.Abs(view.RightDirection.X * view.RightDirection.Y) < 1e-9) Set(view, null);
    }

    /// <param name="corners">Null takes the drawn outline away: the rectangle is left.</param>
    static void Set(View view, XYZ[]? corners)
    {
        using var shape = view.GetCropRegionShapeManager();
        if (shape.Split) throw new Refusal("not_supported", "The crop of this view is split into parts. Join them in Revit itself");
        if (corners is not null) shape.SetCropShape(Plan.Loop(corners));
        else if (shape.ShapeSet) shape.RemoveCropRegionShape();
    }

    /// <summary>After the view has got its place: everything here is counted from it.</summary>
    public static void Apply(View view, Args a)
    {
        if (a.New(Contour.Name)) Outline(view, a);
        // A crop that is turned on shows its frame by itself.
        if (a.Has("crop_shown") && view.CropBoxVisible != a.Flag("crop_shown")) view.CropBoxVisible = a.Flag("crop_shown");
        Annotations(view, a);
    }

    static void Annotations(View view, Args a)
    {
        if (!view.CropBoxActive && a.Has("annotation_crop_mm"))
        {
            if (a.Named("annotation_crop_mm")) throw new Refusal("bad_args", "Annotations are cropped only together with the view, and the view has no crop", a.Where("annotation_crop_mm"));
            // It has gone with the crop of the view.
            a.Yield("annotation_crop_mm", null);
        }
        if (!a.Has("annotation_crop_mm"))
        {
            // Revit remembers it: the crop of a view, turned on again, would bring it back.
            if (view.CropBoxActive && a.Names("annotation_crop_mm") && Active(view) is { } on && on.AsInteger() == 1) on.Set(0);
            return;
        }
        if (!a.New("annotation_crop_mm")) return;
        var far = a.Numbers("annotation_crop_mm");
        if (far.Any(d => d < Least)) throw new Refusal("bad_args", $"Revit does not crop annotations closer than {Least} mm to the crop", a.Where("annotation_crop_mm"));
        Active(view)!.Set(1);
        view.Document.Regenerate();
        using var shape = view.GetCropRegionShapeManager();
        (shape.LeftAnnotationCropOffset, shape.TopAnnotationCropOffset, shape.RightAnnotationCropOffset, shape.BottomAnnotationCropOffset) = (far[0].Ft(), far[1].Ft(), far[2].Ft(), far[3].Ft());
    }

    static void Outline(View view, Args a)
    {
        view.Document.Regenerate();
        if (!a.Has(Contour.Name))
        {
            // The rectangle of a plan may be named along with it, or that there is none.
            if (a.Names("crop_mm")) return;
            view.CropBoxActive = true;
            Set(view, null);
            return;
        }
        Unboxed(view, "crop of its own", a.Where(Contour.Name));
        var outline = Flat.Outline(view, a, Contour.Name);
        if (Upright(view)) Reaches(view, a);
        if (Plain(view, outline))
            throw new Refusal("bad_args", Upright(view) ? "This is a rectangle over the whole view: the view is cropped that way even without an outline, give null here instead" : "This is a rectangle along the project axes: crop_mm sets it", a.Where(Contour.Name));
        view.CropBoxActive = true;
        Set(view, outline);
    }

    /// <summary>The four sides of a section are named by other fields: a contour that does not reach them would move them.</summary>
    static void Reaches(View view, Args a)
    {
        var (corners, box) = (a.Contour(Contour.Name), view.CropBox);
        double Right(double x) => Engine.Upright.Corner(box, x, 0, 0).DotProduct(view.RightDirection).Mm();
        double Up(double y) => Engine.Upright.Corner(box, 0, y, 0).Z.Mm();
        var (left, right, low, high) = (Right(box.Min.X), Right(box.Max.X), Up(box.Min.Y), Up(box.Max.Y));
        bool Meets(double a, double b) => Math.Abs(a - b) <= Sheet.LengthTolerance;
        if (!Meets(corners.Min(p => p.X), left) || !Meets(corners.Max(p => p.X), right) || !Meets(corners.Min(p => p.Y), low) || !Meets(corners.Max(p => p.Y), high))
            throw new Refusal("bad_args", $"The crop outline must touch all four sides of the view: left {Math.Round(left, 1)}, right {Math.Round(right, 1)}, bottom {Math.Round(low, 1)}, top {Math.Round(high, 1)}", a.Where(Contour.Name));
    }
}

/// <summary>The levels of a project from the bottom up. Those of one height are one storey.</summary>
sealed class Storeys(Document doc)
{
    readonly List<IGrouping<double, Level>> all = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().GroupBy(Height).OrderBy(g => g.Key).ToList();

    static double Height(Level level) => Math.Round(level.ProjectElevation.Mm());
    int Of(Level level) => all.FindIndex(g => g.Key == Height(level));
    public int Between(Level from, Level to) => Of(to) - Of(from);
    /// <summary>The level that lies so many storeys above this one, or null when there is none.</summary>
    public Level? By(Level level, int storeys) => storeys == 0 ? level : all.ElementAtOrDefault(Of(level) + storeys)?.First();
}

/// <summary>Views from above and from below: plans of floors, structures, ceilings, areas.</summary>
abstract class PlanKind : ViewKind<ViewPlan>
{
    static readonly (string, int)[] Norths = [("project", 0), ("true", 1)];
    static readonly (string, UnderlayOrientation)[] Sights = [("down", UnderlayOrientation.LookingDown), ("up", UnderlayOrientation.LookingUp)];

    protected static Field LevelField => Field.Ref<Level>("level", "Plan level");
    protected static Field CutField => Field.Mm("cut_mm", "Cut plane from the level") with { Of = "template", Unless = "template" };
    protected static Field TopField => Field.Mm("top_mm", $"Top of the visible part from the level{Endless}") with { Optional = true, None = true, Of = "template" };
    protected const string Endless = "; null: unlimited";
    /// <summary>The cut always goes by the level of the plan.</summary>
    protected static Field FromField => new("heights_from", Kind.Group, "From which level top, bottom and depth are measured: own is from the plan level, above from the nearest one above it, below from the nearest one below it")
    {
        Optional = true, Of = "template",
        Item = new[] { ("top", "Top"), ("bottom", "Bottom"), ("depth", "Depth") }.Select(p => new Field(p.Item1, Kind.Choice, p.Item2) { Options = Bases.Keys(), Optional = true }).ToArray(),
    };
    static (string, ElementId)[] Bases => [("own", PlanViewRange.Current), ("above", PlanViewRange.LevelAbove), ("below", PlanViewRange.LevelBelow)];
    protected static Field CropField => Field.Numbers("crop_mm", 4, "Crop [x1, y1, x2, y2] in mm; null: no crop") with { Optional = true, None = true, Rectangle = true, Of = Crops.Contour.Name };
    /// <summary>What a template of plans has as well.</summary>
    public static readonly Field[] SightFields =
    [
        new("underlay_looks", Kind.Choice, "Which way to look at the underlay: down, as on a floor plan, or up, as on a ceiling plan") { Options = Sights.Keys(), Optional = true, Of = "template" },
        new("north", Kind.Choice, "What is up on the plan: project north or true north") { Options = Norths.Keys(), Optional = true, Of = "template" },
    ];
    protected static readonly Field[] UnderlayFields =
    [
        new("underlay", Kind.Group, "Underlay: what to show faintly from other floors; null: nothing")
        {
            Optional = true, None = true,
            Item = [Field.Ref<Level>("from", "From which level"), Field.Ref<Level>("to", "Up to which level; if not named, up to the next one above it, null: everything above") with { Optional = true, None = true }],
        },
        .. SightFields,
    ];

    protected override ViewPlan Make(Work work, Args a) => ViewPlan.Create(work.Doc, TypeId(work, a), work.Get<Level>(a, "level").Id);

    public override Element Create(Work work, Args a)
    {
        var plan = (ViewPlan)base.Create(work, a);
        Axes(work, plan);
        return plan;
    }

    /// <summary>
    /// An axis is as high as the levels that stood when it was drawn, and a plan that goes over its end, as that of the roof, shows none and gives nothing to
    /// measure from. Where a plan shows at least one, a person has drawn them so.
    /// </summary>
    static void Axes(Work work, ViewPlan plan)
    {
        var doc = work.Doc;
        doc.Regenerate();
        if (plan.GenLevel is not { } level || OnView.Hides(plan, Category.GetCategory(doc, BuiltInCategory.OST_Grids)) is not null) return;
        using var range = plan.GetViewRange();
        var cut = level.ProjectElevation + range.GetOffset(PlanViewPlane.CutPlane);
        var all = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Select(g => { using var box = g.GetExtents(); return (Grid: g, Low: box.MinimumPoint.Z, High: box.MaximumPoint.Z); }).ToList();
        if (all.Any(g => g.Low <= cut && cut <= g.High)) return;
        List<string> longer = [];
        foreach (var (grid, low, high) in all)
            // One that a scope box holds is as high as the box.
            if (grid.get_Parameter(BuiltInParameter.DATUM_VOLUME_OF_INTEREST)?.AsElementId() is not { } box || box == ElementId.InvalidElementId)
            {
                grid.SetVerticalExtents(Math.Min(low, cut - 1), Math.Max(high, cut + 1));
                longer.Add(grid.Name);
            }
        if (longer.Count > 0) work.Say($"Grid lines did not reach plan '{plan.Name}' in height and were extended: {string.Join(", ", longer.Order())}");
    }

    protected override void ReadOwn(Work work, ViewPlan view, JsonObject into)
    {
        into["level"] = view.GenLevel.UniqueId;
        ReadRange(view, into);
        into["crop_mm"] = Crops.Rectangle(view);
        into["underlay"] = Look.Uid(work, view.GetUnderlayBaseLevel()) is { } from ? new JsonObject { ["from"] = from, ["to"] = Look.Uid(work, view.GetUnderlayTopLevel()) } : null;
        ReadSight(view, into);
    }

    public static void ReadSight(ViewPlan view, JsonObject into)
    {
        into["underlay_looks"] = Sights.Key(view.GetUnderlayOrientation());
        into["north"] = view.get_Parameter(BuiltInParameter.PLAN_VIEW_NORTH) is { } north && Norths.Key(north.AsInteger()) is { } known ? known
            : Crops.Box(view) is { } box ? $"by scope box '{box.Name}'" : null;
    }

    public static void ReadRange(ViewPlan view, JsonObject into)
    {
        using var range = view.GetViewRange();
        var (from, storeys) = (new JsonObject(), new Storeys(view.Document));
        foreach (var (name, plane) in Planes)
        {
            var id = range.GetLevelId(plane);
            var level = view.Document.GetElement(id) as Level;
            // Asked for the level above, Revit keeps the one it finds then, and a person may choose any.
            var of = Bases.Key(id) ?? (view.GenLevel is not { } own || level is null ? null : storeys.Between(own, level) switch { 0 => "own", 1 => "above", -1 => "below", _ => null });
            into[name] = id == PlanViewRange.Unlimited ? null : of is not null ? Wire.Tidy(range.GetOffset(plane).Mm()) : Above(view, range, plane) is { } mm ? mm : $"counted from level '{level?.Name}'";
            if (plane != PlanViewPlane.CutPlane) from[Part(name)] = of ?? "own";
        }
        into["heights_from"] = from;
    }

    static string Part(string field) => field[..^"_mm".Length];

    static readonly (string Field, PlanViewPlane Plane)[] Planes =
        [("top_mm", PlanViewPlane.TopClipPlane), ("cut_mm", PlanViewPlane.CutPlane), ("bottom_mm", PlanViewPlane.BottomClipPlane), ("depth_mm", PlanViewPlane.ViewDepthPlane)];
    /// <summary>The heights of a plan as fields, for what may have them or not.</summary>
    public static Field[] RangeFields => [CutField, .. PlanViewKind.DownFields, TopField, FromField];

    /// <summary>
    /// The heights of this plan the way they go on another level: what lies on the next level there lies on the next level
    /// here too, and where there is none the plan has no end. A level between two storeys, such as a landing, may lie below
    /// the cut: then the next one is meant.
    /// </summary>
    public static void Moved(ViewPlan view, Storeys storeys, Level to, JsonObject values)
    {
        using var range = view.GetViewRange();
        foreach (var (name, plane) in Planes)
        {
            var id = range.GetLevelId(plane);
            int by = id == PlanViewRange.LevelAbove ? 1 : id == PlanViewRange.LevelBelow ? -1 : view.Document.GetElement(id) is Level level ? storeys.Between(view.GenLevel, level) : 0;
            if (by == 0 || !values.ContainsKey(name)) continue;
            var there = storeys.By(to, by);
            double off = range.GetOffset(plane), cut = to.ProjectElevation + range.GetOffset(PlanViewPlane.CutPlane);
            while (by > 0 && there is not null && there.ProjectElevation + off < cut) there = storeys.By(there, 1);
            if (there is not null && Math.Abs(by) == 1 && storeys.Between(to, there) == by) continue;
            (values[name], values["heights_from"]![Part(name)]) = (there is null ? null : Wire.Tidy((there.ProjectElevation + off - to.ProjectElevation).Mm()), "own");
        }
    }

    /// <summary>The height of a plane of the view range from the level of the view, when it is counted from a level by name.</summary>
    static double? Above(ViewPlan view, PlanViewRange range, PlanViewPlane plane)
    {
        var id = range.GetLevelId(plane);
        if (id == PlanViewRange.Current) return Wire.Tidy(range.GetOffset(plane).Mm());
        return view.GenLevel is { } own && view.Document.GetElement(id) is Level from ? Wire.Tidy(from.ProjectElevation.Mm() + range.GetOffset(plane).Mm() - own.ProjectElevation.Mm()) : null;
    }

    protected override void Apply(Work work, ViewPlan view, Args a)
    {
        if (a.New("level") && view.GenLevel.Id != work.Get<Level>(a, "level").Id) throw new Refusal("not_supported", "Revit does not change the level of a plan: delete the view and create a new one", a.Where("level"));
        ApplySight(view, a);
        SetRange(view, a);
        if (a.New("underlay") || a.ForNew && a.Names("underlay")) Underlay(work, view, a.Group("underlay"));
        Crops.Rectangle(view, view.GenLevel.ProjectElevation, a);
    }

    public static void ApplySight(ViewPlan view, Args a)
    {
        if (a.New("underlay_looks")) view.SetUnderlayOrientation(Sights.Of(a.Text("underlay_looks")));
        if (!a.New("north")) return;
        Crops.Unboxed(view, "north of its own", a.Where("north"));
        view.get_Parameter(BuiltInParameter.PLAN_VIEW_NORTH)!.Set(Norths.Of(a.Text("north")));
    }

    static void Underlay(Work work, ViewPlan view, Args? asked)
    {
        if (asked is null) { view.SetUnderlayRange(ElementId.InvalidElementId, ElementId.InvalidElementId); return; }
        var from = work.Get<Level>(asked, "from");
        if (!asked.Names("to")) { view.SetUnderlayBaseLevel(from.Id); return; }
        var to = asked.Has("to") ? work.Get<Level>(asked, "to") : null;
        if (to is not null && to.ProjectElevation <= from.ProjectElevation) throw new Refusal("bad_args", $"The underlay goes from bottom to top: '{to.Name}' is not above '{from.Name}'", asked.Where("to"));
        view.SetUnderlayRange(from.Id, to?.Id ?? ElementId.InvalidElementId);
    }

    /// <summary>
    /// A plan looks down from its cut: depth, bottom, cut, top go upwards. A ceiling plan looks up: cut, top, depth. What
    /// is not asked for only must not stand in the way.
    /// </summary>
    public static void SetRange(ViewPlan view, Args a)
    {
        var from = a.Group("heights_from");
        // The level it goes by may change alone: the present number is counted from the new one then.
        bool Asked((string Field, PlanViewPlane Plane) p) => a.New(p.Field) || a.ForNew && a.Names(p.Field) || a.New("heights_from") && from?.Has(Part(p.Field)) == true && a.Names(p.Field);
        var asked = Planes.Where(Asked).ToList();
        if (asked.Count == 0) return;
        using var range = view.GetViewRange();
        foreach (var (name, plane) in asked)
        {
            if (a.Has(name)) { Put(plane, a.Number(name), from?.TextOr(Part(name))); continue; }
            range.SetLevelId(plane, PlanViewRange.Unlimited);
            if (from?.TextOr(Part(name)) is null or "own") continue;
            if (a.Named("heights_from")) throw new Refusal("bad_args", $"{name} is unlimited: there is nothing to measure it from", $"{a.Where("heights_from")}.{Part(name)}");
            var left = from.Json.DeepClone();
            left[Part(name)] = "own";
            a.Yield("heights_from", left);
            from = a.Group("heights_from");
        }
        double? top = Above(view, range, PlanViewPlane.TopClipPlane), cut = Above(view, range, PlanViewPlane.CutPlane), bottom = Above(view, range, PlanViewPlane.BottomClipPlane), depth = Above(view, range, PlanViewPlane.ViewDepthPlane);
        if (top < cut)
        {
            var next = range.GetLevelId(PlanViewPlane.TopClipPlane) is var id && id != view.GenLevel?.Id && view.Document.GetElement(id) is Level by ? $" (the nearest level above is '{by.Name}')" : "";
            if (a.Named("top_mm")) throw new Refusal("bad_args", $"The top of the visible part {top}{next} is below the cut plane {cut}", a.Where("top_mm"));
            Put(PlanViewPlane.TopClipPlane, (top = cut)!.Value);
        }
        if (view.ViewType == ViewType.CeilingPlan)
        {
            // Nothing is seen below the cut there, but a template may keep a height of its own.
            if (a.Named("bottom_mm") ? bottom > cut : bottom != cut) Put(PlanViewPlane.BottomClipPlane, cut ?? 0);
            if (depth < top)
            {
                if (a.Named("depth_mm")) throw new Refusal("bad_args", $"A ceiling plan looks up: the depth is not below the top. It comes out: top {top}, depth {depth}", a.Where("depth_mm"));
                Put(PlanViewPlane.ViewDepthPlane, top!.Value);
            }
        }
        else if (bottom > cut || depth > bottom) throw new Refusal("bad_args", $"It must be: depth not above bottom, bottom not above the cut plane. It comes out: depth {depth}, bottom {bottom}, cut {cut}", a.Where("cut_mm"));
        view.SetViewRange(range);

        void Put(PlanViewPlane plane, double mm, string? of = null)
        {
            // A template is for any level, so there it goes by the name of the level and not by the level itself.
            var level = view.GenLevel is not { } own ? null : of is null or "own" ? own : new Storeys(view.Document).By(own, of == "above" ? 1 : -1)
                ?? throw new Refusal("bad_args", $"There are no other levels {(of == "above" ? "above" : "below")} level '{own.Name}'", a.Where("heights_from"));
            range.SetLevelId(plane, level?.Id ?? Bases.Of(of ?? "own"));
            range.SetOffset(plane, mm.Ft());
        }
    }
}

sealed class PlanViewKind : PlanKind
{
    public override string Name => "plan_view";
    public override string Title => "floor plan or structural plan";
    public override string Synonyms => "second floor plan, rotate the plan, "
        + "floor layout, floor plan, view scale, hide on a plan, remove from a plan, crop a plan, cut plane, hide category, "
        + "visibility graphics, view depth, view range, crop view, crop region, show the plan, top view, plan at an elevation, "
        + "roof plan, basement plan, furniture plan, larger scale, hide furniture on a plan, what is visible below";
    protected override ViewFamily[] Families => [ViewFamily.FloorPlan, ViewFamily.StructuralPlan];
    protected override bool Fits(ViewPlan view) => view.ViewType is ViewType.FloorPlan or ViewType.EngineeringPlan && !view.IsCallout;
    public override Field[] Fields => [NameField, LevelField, ScaleField, CutField, .. DownFields, TopField, FromField, CropField, DetailField, TemplateField, .. UnderlayFields, .. ModelFields()];
    public static Field[] DownFields =>
    [
        Field.Mm("bottom_mm", $"Bottom of the visible part from the level{Endless}") with { None = true, Of = "template", Unless = "template" }, Field.Mm("depth_mm", $"View depth from the level{Endless}") with { None = true, Of = "template", Unless = "template" },
    ];
}

sealed class CeilingPlanKind : PlanKind
{
    public override string Name => "ceiling_plan";
    public override string Title => "ceiling plan: what is seen looking up";
    public override string Synonyms => "reflected ceiling plan, ceiling plan, light fixture plan, suspended ceiling plan, lighting plan";
    protected override ViewFamily[] Families => [ViewFamily.CeilingPlan];
    protected override bool Fits(ViewPlan view) => view.ViewType == ViewType.CeilingPlan && !view.IsCallout;
    public override Field[] Fields =>
    [
        NameField, LevelField, ScaleField, CutField, TopField, Field.Mm("depth_mm", $"View depth from the level, not below the top{Endless}") with { Optional = true, None = true, Of = "template" }, FromField,
        CropField, DetailField, TemplateField, .. UnderlayFields, .. ModelFields(),
    ];
}

sealed class AreaPlanKind : PlanKind
{
    public override string Name => "area_plan";
    public override string Title => "area plan";
    public override string Synonyms => "area plan, zoning plan";
    protected override ViewFamily[] Families => [ViewFamily.AreaPlan];
    protected override bool Fits(ViewPlan view) => view.ViewType == ViewType.AreaPlan && !view.IsCallout;
    public override Field[] Fields =>
    [
        NameField, Field.Ref<AreaScheme>("scheme", "Area scheme"), LevelField, ScaleField, CutField with { Optional = true }, .. PlanViewKind.DownFields.Select(f => f with { Optional = true }), TopField, FromField, CropField, DetailField, TemplateField,
        .. UnderlayFields, .. ModelFields().Where(f => f.Name != "type"),
    ];

    protected override ViewPlan Make(Work work, Args a) => ViewPlan.CreateAreaPlan(work.Doc, work.Get<AreaScheme>(a, "scheme").Id, work.Get<Level>(a, "level").Id);

    protected override void ReadOwn(Work work, ViewPlan view, JsonObject into)
    {
        base.ReadOwn(work, view, into);
        into["scheme"] = view.AreaScheme?.UniqueId;
    }

    protected override void Apply(Work work, ViewPlan view, Args a)
    {
        if (!a.ForNew && a.New("scheme")) throw new Refusal("not_supported", "Revit does not change the area scheme of an existing plan: delete the view and create a new one", a.Where("scheme"));
        base.Apply(work, view, a);
    }
}
