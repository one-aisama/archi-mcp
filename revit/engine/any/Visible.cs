using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>Why something is not seen on a view. All the reasons at once: who takes away only the first of them meets the next one.</summary>
sealed class VisibleCheck : CheckCommand
{
    public override string Name => "check.visible";
    public override string Title => "Why an element is not visible in a view: all reasons at once, with numbers, and which command removes each";
    public override string Synonyms => "why not visible, element disappeared from view, not shown on plan, where did the wall go, cannot see beam on plan, furniture vanished from plan, element is hidden, "
        + "why is it not visible, hidden element, not shown in plan";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View", v => v is View { IsTemplate: false }),
        new("what", Kind.Group, "What should be visible") { Item = Chosen.Fields },
        new("from", Kind.Number, "Which element in the count to continue from") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many elements to name, first those that are not visible") { Optional = true, Otherwise = 50, Whole = true, Min = 1, Max = 500 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 30;

    protected override JsonObject Tell(Work work, Args a)
    {
        var (view, clock, from) = (work.Get<View>(a, "view"), Stopwatch.StartNew(), a.Whole("from", 0));
        var all = Chosen.Of(work, a.Group("what")!).SelectMany(Thing.Single).DistinctBy(e => e.Id).ToList();
        var sights = new Sight(work, view).Of(all.Skip(from).ToList(), () => clock.Elapsed.TotalSeconds > Seconds);
        var hidden = sights.Where(s => s.Reasons.Count > 0).ToList();
        var reply = new JsonObject { ["view"] = view.Name, ["asked"] = all.Count, ["visible"] = sights.Count - hidden.Count, ["hidden"] = hidden.Count };
        if (view.IsTemporaryViewPropertiesModeEnabled()) reply["temporary_template"] = $"The view has temporary template properties of '{view.GetTemporaryViewPropertiesName()}' turned on, the reasons are given with them";
        if (from + sights.Count < all.Count) reply["next_from"] = from + sights.Count;
        if (hidden.Count > 0) reply["by_reason"] = new JsonObject(hidden.SelectMany(s => s.Reasons.Select(r => r.Why).Distinct()).GroupBy(w => w).OrderByDescending(g => g.Count()).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        reply["elements"] = new JsonArray(hidden.Concat(sights.Except(hidden)).Take(a.Whole("limit", 50)).Select(s =>
        {
            var row = new JsonObject { ["element"] = Thing.Told(s.Element), ["visible"] = s.Reasons.Count == 0 };
            if (s.Reasons.Count > 0) row["reasons"] = new JsonArray(s.Reasons.Select(r => (JsonNode)r.ToJson()).ToArray());
            if (s.Proved is { } proved) row["proved"] = proved;
            if (s.Pale is { } pale) row["pale"] = pale;
            return (JsonNode)row;
        }).ToArray());
        if (hidden.Count < sights.Count) reply["note"] = "What Revit draws in this view is named visible. If it is still not in the picture, another element covers it";
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }
}

/// <param name="Fix">A command that takes it away, when there is one.</param>
/// <param name="Lift">Takes it away on a view for a moment, to see what is left. Null when that cannot be done by the view.</param>
/// <param name="Alone">Things for which it is taken away in different ways are tried apart from each other.</param>
sealed record Reason(string Why, string Words, JsonObject? Fix = null, Action<View>? Lift = null, string Alone = "")
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["why"] = Why, ["words"] = Words };
        if (Fix is not null) o["fix"] = Fix.DeepClone();
        return o;
    }
}

/// <param name="Proved">Revit shows it once all of these reasons are taken away, or does not. Null when that was not tried.</param>
/// <param name="Pale">It is drawn so that the eye does not see it.</param>
sealed record Seen(Element Element, List<Reason> Reasons, bool? Proved = null, string? Pale = null);

/// <summary>
/// What one view shows and why it does not show the rest. Revit itself only says whether it draws a thing. The reasons are read one by one
/// from what may hide it, and then tried: with all of them taken away in a transaction that is rolled back Revit has to draw the thing.
/// </summary>
sealed class Sight(Work work, View view)
{
    readonly Document doc = work.Doc;
    readonly View? template = work.Doc.GetElement(view.ViewTemplateId) as View;
    /// <summary>From the model to the view: to the right, up, and towards who looks. Zero is its plane.</summary>
    readonly Transform look = new Transform(Transform.Identity) { BasisX = view.RightDirection, BasisY = view.UpDirection, BasisZ = view.ViewDirection, Origin = view.Origin }.Inverse;
    const double Far = 1e5;
    /// <summary>More sorts of reasons than this in one request are not tried: every one makes Revit draw the view again.</summary>
    const int Tries = 6;

    static bool HasModel(View v) => v.ViewType is ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.AreaPlan or ViewType.Section or ViewType.Elevation or ViewType.Detail or ViewType.ThreeD or ViewType.Walkthrough or ViewType.Rendering;

    /// <param name="enough">True when there is no time for more.</param>
    public List<Seen> Of(List<Element> all, Func<bool> enough)
    {
        if (all.Count == 0) return [];
        if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id)) return all.Select(e => new Seen(e, [NoModel(e, false)])).ToList();
        var (drawn, seen) = (Drawn(view, all), new List<Seen>());
        foreach (var e in all)
        {
            if (seen.Count > 0 && enough()) break;
            var reasons = drawn.Contains(e.Id) ? Despite(e).ToList() : Hidden(e);
            seen.Add(new(e, reasons, Pale: reasons.Count == 0 && drawn.Contains(e.Id) ? Pale(e) : null));
        }
        Prove(seen, drawn);
        return seen;
    }

    HashSet<ElementId> Drawn(View v, IEnumerable<Element> all) => [.. new FilteredElementCollector(doc, v.Id).WherePasses(new ElementIdSetFilter(all.Select(e => e.Id).ToList())).ToElementIds()];

    /// <summary>A category or a part of one the way requests name it.</summary>
    Sort? SortOf(ElementId category) => work.Sorts.All.FirstOrDefault(s => s.Id == category);

    /// <summary>The command that changes a property of the view, or of its template when that is what sets it.</summary>
    JsonObject? Change(BuiltInParameter[] by, string field, JsonNode? value)
    {
        var target = Template.Holds(view, by) ? template! : view;
        return ElementKind.For(target) is { } kind && kind.Fields.Any(f => f.Name == field)
            ? new() { ["command"] = $"{kind.Name}.change", ["args"] = new JsonObject { ["id"] = target.UniqueId, [field] = value } } : null;
    }

    /// <summary>Who edits a template edits all of its views.</summary>
    string Whose(params BuiltInParameter[] by) => !Template.Holds(view, by) ? ""
        : $"; this is set by view template '{template!.Name}', shared by views: {new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Count(v => v.ViewTemplateId == template.Id)}";

    Reason NoModel(Element e, bool listed)
    {
        if (view is ViewSheet sheet)
        {
            var on = sheet.GetAllPlacedViews().Select(doc.GetElement).Select(v => v.Name).Order().ToList();
            return new("no_model", on.Count == 0 ? "There is no view on the sheet" : $"A sheet shows not the model but the views on it: ask about them: '{string.Join("', '", on.Take(12))}'{(on.Count > 12 ? $" and {on.Count - 12} more" : "")}");
        }
        return new("no_model", view is ViewSchedule ? $"This is a schedule: in its rows the element {(listed ? "is listed" : "is not counted")}" : "There is no model in such a view, only what is drawn on it");
    }

    /// <summary>Revit says that it draws the thing. That may be not all of it: what is cut away is taken out later, and parts are drawn instead of the whole.</summary>
    IEnumerable<Reason> Despite(Element e)
    {
        if (!HasModel(view)) { if (e.OwnerViewId != view.Id) yield return NoModel(e, true); yield break; }
        if (e.ViewSpecific) yield break;
        if ((Parts(e) ?? Beyond(e, Body(e)) ?? Empty(e)) is { } reason) yield return reason;
    }

    List<Reason> Hidden(Element e)
    {
        if (e is View) return [new("not_placed", "This is a view: other views carry only its mark, and it is not here")];
        if (e is ElementType) return [new("not_placed", "This is a type: views show the elements of this type")];
        if (e is SpatialElement { Location: null }) return [new("not_placed", "Not placed: it has no boundary and no location in the model")];
        if (e.ViewSpecific && e.OwnerViewId != view.Id && e.OwnerViewId != view.GetPrimaryViewId() && doc.GetElement(e.OwnerViewId) is View home) return [new("other_view", $"Drawn in view '{home.Name}', it does not appear in other views")];
        if (!HasModel(view)) return [NoModel(e, false)];
        var found = new List<Reason>();
        if (view is View3D && e is SpatialElement || e is Area area && !Shows(area)) found.Add(new("sort_of_view", e is Area ? "Areas are visible only in an area plan of their own scheme and level" : "Rooms, spaces and areas do not appear in 3D views"));
        if (e is DatumPlane datum && !datum.CanBeVisibleInView(view)) found.Add(new("sort_of_view", "Grids, levels and reference planes are visible where they are seen edge-on, and here it lies flat"));
        if (e is RevitLinkInstance && !RevitLinkType.IsLoaded(doc, e.GetTypeId())) found.Add(new("not_loaded", "The linked file is not loaded"));
        found.AddRange([.. Itself(e), .. Categories(e), .. Worksets(e), .. Filters(e), .. Phases(e), .. Options(e), .. Marked(e)]);
        if (Parts(e) is { } parts) found.Add(parts);
        if (view.HasViewDiscipline() && view.Discipline == ViewDiscipline.Structural && e is Wall && e.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT)?.AsInteger() == 0)
            found.Add(new("discipline", $"A view of the 'structural' discipline does not show non-bearing walls{Whose(BuiltInParameter.VIEW_DISCIPLINE)}", Change([BuiltInParameter.VIEW_DISCIPLINE], "discipline", "coordination"), v => v.Discipline = ViewDiscipline.Coordination));
        if (!e.ViewSpecific)
        {
            if (e.get_BoundingBox(null) is null && e.get_BoundingBox(view) is null && e is not (DatumPlane or RevitLinkInstance)) { if (found.Count == 0) found.Add(new("no_body", "It has no body and no lines: there is nothing to draw")); }
            else if (Body(e) is var body) found.AddRange(new[] { Beyond(e, body), Deep(body), Boxed(e, body), Ranged(e, body) }.OfType<Reason>());
            if (Empty(e) is { } empty) found.Add(empty);
        }
        return found;
    }

    bool Shows(Area area) => view is ViewPlan { ViewType: ViewType.AreaPlan } plan && plan.AreaScheme?.Id == area.AreaScheme?.Id && plan.GenLevel?.Id == area.LevelId;

    /// <summary>Hidden by hand, itself or with the whole that it is a part of.</summary>
    IEnumerable<Reason> Itself(Element e)
    {
        if ((Thing.HiddenWith(e, view) ?? (e.IsHidden(view) ? e : null)) is { } one)
            yield return new("hidden_itself", one.Id == e.Id ? "Hidden in this view itself" : $"The whole that it is a part of is hidden in this view: '{work.Words(one)}'",
                new() { ["command"] = "view.look", ["args"] = new JsonObject { ["view"] = view.UniqueId, ["elements"] = new JsonArray(new JsonObject { ["element"] = one.UniqueId }), ["visible"] = true } }, v => { if (one.IsHidden(v)) v.UnhideElements([one.Id]); });
        if (view.IsTemporaryHideIsolateActive() && !view.IsElementVisibleInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate, e.Id))
            yield return new("temporary", "Temporary hide or isolate is on in the view. A person did this and they turn it off themselves: the glasses icon on the bar at the bottom of the view", null, v => v.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate));
    }

    IEnumerable<Reason> Categories(Element e)
    {
        if (e.Category is null || !view.AreGraphicsOverridesAllowed()) yield break;
        var own = new List<Category>();
        for (var c = e.Category; c is not null; c = c.Parent) own.Add(c);
        if (e is CurveElement { LineStyle: GraphicsStyle { GraphicsStyleCategory: { } style } } && own.All(c => c.Id != style.Id)) own.Add(style);
        foreach (var c in own)
        {
            // CanCategoryBeHidden says no about all that the template of the view sets, so it is not asked. The category of parts is told by Parts.
            if (c.BuiltInCategory == BuiltInCategory.OST_Parts || SortOf(c.Id) is not { } sort || !view.GetCategoryHidden(c.Id)) continue;
            yield return new("category", $"Category '{sort.Name}' is turned off in the view{Whose(sort.By)}",
                Change([sort.By], "categories", new JsonArray(new JsonObject { ["category"] = sort.Name, ["visible"] = true })), v => v.SetCategoryHidden(c.Id, false));
        }
        var kind = SortOf(own[^1].Id) is { Import: true } ? "import" : e is PointCloudInstance ? "point_cloud" : e.Category.CategoryType switch { CategoryType.Annotation => "annotation", CategoryType.AnalyticalModel => "analytical", _ => "model" };
        var group = Graphics.Groups.First(g => g.Name == kind);
        if (!group.Hidden(view)) yield break;
        var words = kind switch { "import" => "imported drawings", "point_cloud" => "point clouds", "annotation" => "annotations", "analytical" => "analytical model categories", _ => "model categories" };
        BuiltInParameter[] by = [kind switch { "import" => BuiltInParameter.VIS_GRAPHICS_IMPORT, "annotation" => BuiltInParameter.VIS_GRAPHICS_ANNOTATION, "analytical" => BuiltInParameter.VIS_GRAPHICS_ANALYTICAL_MODEL, _ => BuiltInParameter.VIS_GRAPHICS_MODEL }];
        yield return new("all_categories", $"All {words} are turned off at once in the view{Whose(by)}", Change(by, "hide_all", new JsonArray(Graphics.Groups.Where(g => g.Name != kind && g.Hidden(view)).Select(g => (JsonNode)g.Name).ToArray())), v => group.Hide(v, false));
    }

    IEnumerable<Reason> Worksets(Element e)
    {
        if (!doc.IsWorkshared || doc.GetWorksetTable().GetWorkset(e.WorksetId) is not { Kind: WorksetKind.UserWorkset } set) yield break;
        if (!set.IsOpen) yield return new("workset_closed", $"Workset '{set.Name}' is closed. It is opened in Revit itself, in the worksets window");
        var here = view.GetWorksetVisibility(set.Id);
        if (here == WorksetVisibility.Visible || here == WorksetVisibility.UseGlobalSetting && set.IsVisibleByDefault) yield break;
        yield return new("workset", $"Workset '{set.Name}' {(here == WorksetVisibility.Hidden ? "is turned off in this view" : "is turned off in all views and not turned on separately in this one")}{Whose(BuiltInParameter.VIS_GRAPHICS_WORKSETS)}. It is turned on in Revit itself: Visibility/Graphics, Worksets",
            null, v => v.SetWorksetVisibility(set.Id, WorksetVisibility.Visible));
    }

    /// <summary>One filter that hides is enough, whatever the others say and whichever comes first.</summary>
    IEnumerable<Reason> Filters(Element e)
    {
        if (!view.AreGraphicsOverridesAllowed()) yield break;
        var all = view.GetOrderedFilters();
        foreach (var id in all.Where(id => view.GetIsFilterEnabled(id) && !view.GetFilterVisibility(id) && Catches(doc.GetElement(id), e)))
            yield return new("filter", $"Hidden by view filter '{doc.GetElement(id).Name}'{Whose(BuiltInParameter.VIS_GRAPHICS_FILTERS)}",
                Change([BuiltInParameter.VIS_GRAPHICS_FILTERS], "filters", new JsonArray(all.Select(f => new JsonObject { ["filter"] = doc.GetElement(f).UniqueId } is var o && f == id ? Sheet.Over(o, new() { ["visible"] = true }) : o).Select(o => (JsonNode)o).ToArray())),
                v => v.SetFilterVisibility(id, true));
    }

    static bool Catches(Element filter, Element e) => filter is SelectionFilterElement chosen ? chosen.Contains(e.Id)
        : filter is ParameterFilterElement rules && e.Category is { } c && rules.GetCategories().Contains(c.Id) && (rules.GetElementFilter()?.PassesFilter(e) ?? true);

    IEnumerable<Reason> Phases(Element e)
    {
        if (view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() is not { } id || doc.GetElement(id) is not Phase shown) yield break;
        string Named(ElementId phase) => doc.GetElement(phase)?.Name ?? "";
        Reason Other(ElementId phase, string words) => new("phase", $"{words}, but the view shows '{shown.Name}'", Change([BuiltInParameter.VIEW_PHASE], "phase", doc.GetElement(phase)?.UniqueId), v => v.get_Parameter(BuiltInParameter.VIEW_PHASE).Set(phase));
        if (e is SpatialElement)
        {
            if (e.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() is { } own && own != ElementId.InvalidElementId && own != id) yield return Other(own, $"Belongs to phase '{Named(own)}'");
            yield break;
        }
        if (!e.HasPhases()) yield break;
        var status = e.GetPhaseStatus(id);
        if (status == ElementOnPhaseStatus.Future) yield return Other(e.CreatedPhaseId, $"Appears in phase '{Named(e.CreatedPhaseId)}'");
        else if (status == ElementOnPhaseStatus.Past) yield return Other(e.CreatedPhaseId, $"Demolished in phase '{Named(e.DemolishedPhaseId)}'");
        else if (status != ElementOnPhaseStatus.None && doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId() ?? ElementId.InvalidElementId) is PhaseFilter filter && filter.GetPhaseStatusPresentation(status) == PhaseStatusPresentation.DontShow)
        {
            var sort = status switch { ElementOnPhaseStatus.New => "what is new", ElementOnPhaseStatus.Existing => "what is existing", ElementOnPhaseStatus.Demolished => "what is demolished", _ => "what is temporary" };
            yield return new("phase_filter", $"Phase filter '{filter.Name}' does not show {sort}{Whose(BuiltInParameter.VIEW_PHASE_FILTER)}", Change([BuiltInParameter.VIEW_PHASE_FILTER], "phase_filter", null), v => v.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER).Set(ElementId.InvalidElementId));
        }
    }

    IEnumerable<Reason> Options(Element e)
    {
        if (e.DesignOption is not { } own) yield break;
        var set = DesignOptionKind.SetOf(own).Id;
        var bound = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEWER_OPTION_VISIBILITY)?.AsElementId() ?? ElementId.InvalidElementId) as DesignOption;
        var shown = new[] { bound, DesignOptionKind.Active(doc) }.FirstOrDefault(o => o is not null && DesignOptionKind.SetOf(o).Id == set) ?? DesignOptionKind.Every(doc).FirstOrDefault(o => o.IsPrimary && DesignOptionKind.SetOf(o).Id == set);
        if (shown is null || shown.Id == own.Id) yield break;
        yield return new("design_option", $"It is in option '{DesignOptionKind.Words(own)}', but the view shows '{DesignOptionKind.NameOf(shown)}'. Another option is assigned to a view in Revit itself: Visibility/Graphics, Design Options; or make this one primary: design_option.change, primary",
            null, v => v.get_Parameter(BuiltInParameter.VIEWER_OPTION_VISIBILITY)?.Set(own.Id));
    }

    /// <summary>A tag and a dimension go away with what they are about.</summary>
    IEnumerable<Reason> Marked(Element e)
    {
        var about = e switch
        {
            IndependentTag tag => tag.GetTaggedLocalElementIds().ToList(),
            RoomTag { Room: { } room } => [room.Id],
            Dimension dimension => dimension.References.Cast<Reference>().Select(r => r.ElementId).ToList(),
            _ => new List<ElementId>(),
        };
        var things = about.Distinct().Select(doc.GetElement).Where(t => t is not (null or RevitLinkInstance)).ToList();
        if (things.Count == 0) yield break;
        var drawn = Drawn(view, things);
        foreach (var gone in things.Where(t => !drawn.Contains(t.Id)))
            yield return new("what_it_marks", $"Belongs to '{work.Words(gone)}', which itself is not visible in the view: ask with this same command about {gone.UniqueId}");
    }

    /// <summary>Parts or what they are made of: one setting of the view, which is also the category of parts. That being on shows both, being off only the whole.</summary>
    Reason? Parts(Element e)
    {
        bool part = e is Autodesk.Revit.DB.Part;
        if (part ? view.PartsVisibility != PartsVisibility.ShowOriginalOnly : view.PartsVisibility != PartsVisibility.ShowPartsOnly || !PartUtils.HasAssociatedParts(doc, e.Id)) return null;
        BuiltInParameter[] by = [BuiltInParameter.VIEW_PARTS_VISIBILITY, BuiltInParameter.VIS_GRAPHICS_MODEL];
        return new("parts", (part ? "This is a part, but the view shows original elements" : "Divided into parts, and the view shows the parts instead") + Whose(by),
            Change(by, "categories", new JsonArray(new JsonObject { ["category"] = SortOf(new(BuiltInCategory.OST_Parts))!.Name, ["visible"] = part })), v => v.PartsVisibility = PartsVisibility.ShowPartsAndOriginal);
    }

    /// <summary>A family may draw nothing on a view of this sort or at its level of detail.</summary>
    Reason? Empty(Element e)
    {
        if (e is not FamilyInstance) return null;
        bool Draws(Options how) { using (how) return Any(e.get_Geometry(how)); }
        if (Draws(new Options { View = view })) return null;
        var levels = new[] { ("fine", ViewDetailLevel.Fine), ("medium", ViewDetailLevel.Medium), ("coarse", ViewDetailLevel.Coarse) }.Where(l => l.Item2 != view.DetailLevel && Draws(new Options { DetailLevel = l.Item2 })).ToList();
        if (levels.Count == 0 || Draws(new Options { DetailLevel = view.DetailLevel })) return null;
        return new("detail", $"At the detail level of this view the family draws nothing; it draws at: {string.Join(", ", levels.Select(l => l.Item1))}{Whose(BuiltInParameter.VIEW_DETAIL_LEVEL)}",
            Change([BuiltInParameter.VIEW_DETAIL_LEVEL], "detail", levels[0].Item1), v => v.DetailLevel = levels[0].Item2);
    }

    static bool Any(GeometryElement? drawn) => drawn is not null && drawn.Any(g => g switch { GeometryInstance i => Any(i.GetSymbolGeometry()), Solid s => s.Faces.Size > 0, Mesh m => m.NumTriangles > 0, Curve or PolyLine or Point => true, _ => false });

    /// <summary>The thing with its lines; its box when it has no other body.</summary>
    static Surface? Body(Element e) => Surface.Of(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }), lines: true) ?? (e.get_BoundingBox(null) is { } box ? Surface.Of(box) : null);

    static string Mm(double ft) => $"{Math.Round(ft.Mm())} mm";

    /// <summary>Wholly outside of the crop.</summary>
    Reason? Beyond(Element e, Surface? whole)
    {
        if (!view.CropBoxActive || view is View3D { IsPerspective: true } || whole?.In(look) is not { } body) return null;
        using var shape = view.GetCropRegionShapeManager();
        var loops = shape.GetCropShape();
        if (loops.Count == 0 || loops.SelectMany(Pieces).Any(cell => body.In(cell).Count > 0)) return null;
        var corners = loops.SelectMany(l => l).SelectMany(c => c.Tessellate()).Select(look.OfPoint).ToList();
        var (left, right, down, up) = (corners.Min(p => p.X), corners.Max(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.Y));
        var off = new[] { ("to the right of", body.Min.X - right), ("to the left of", left - body.Max.X), ("above", body.Min.Y - up), ("below", down - body.Max.Y) }.Where(o => o.Item2 > -1e-6).ToList();
        var words = off.Count == 0 ? "Entirely outside the view crop boundary" : $"Entirely outside the view crop: {string.Join(" and ", off.Select(o => $"{Mm(o.Item2)} {o.Item1}, past its edge on the sheet"))}";
        return new("crop", words, Wider(e), v => v.CropBoxActive = false);
    }

    /// <summary>The same rectangle, let out as far as the thing.</summary>
    JsonObject? Wider(Element e)
    {
        const double Margin = 500;
        if (view is not ViewPlan || Crops.Rectangle(view) is not JsonArray now || e.get_BoundingBox(null) is not { } box) return null;
        double At(int i) => now[i]!.GetValue<double>();
        return Change([], "crop_mm", Draw.Array(Math.Min(At(0), Math.Floor(box.Min.X.Mm() - Margin)), Math.Min(At(1), Math.Floor(box.Min.Y.Mm() - Margin)), Math.Max(At(2), Math.Ceiling(box.Max.X.Mm() + Margin)), Math.Max(At(3), Math.Ceiling(box.Max.Y.Mm() + Margin))));
    }

    /// <summary>What a crop leaves, cut into convex pieces that go through the whole model.</summary>
    IEnumerable<Cell> Pieces(CurveLoop loop)
    {
        var flat = Plan.Loop(Down(loop.SelectMany(c => c.Tessellate().SkipLast(1)).Select(look.OfPoint)));
        using var solid = GeometryCreationUtilities.CreateExtrusionGeometry([flat], XYZ.BasisZ, 1);
        var top = solid.Faces.OfType<PlanarFace>().First(f => f.FaceNormal.Z > 0.9).Triangulate();
        return Enumerable.Range(0, top.NumTriangles).Select(top.get_Triangle).Select(t => new Cell([t.get_Vertex(0), t.get_Vertex(1), t.get_Vertex(2)], XYZ.Zero, -Far, Far)).ToList();
    }

    static XYZ[] Down(IEnumerable<XYZ> points) => points.Select(Plan.Down).ToArray();

    /// <summary>Before the plane of a section, or farther than it goes.</summary>
    Reason? Deep(Surface? whole)
    {
        if (view is ViewPlan or View3D || whole?.In(look) is not { } body) return null;
        if (body.Min.Z > -1e-6) return new("before_view", $"Entirely in front of the view plane, the point nearest to it is at {Mm(body.Min.Z)}: a section and an elevation show only what is beyond the line. Another view line is needed");
        if (Upright.Depth(view) is not { } depth || body.Max.Z > -depth) return null;
        return new("depth", $"Starts {Mm(-body.Max.Z)} from the view line, but the view depth is {Mm(depth)}", Change([BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING, BuiltInParameter.VIEWER_BOUND_OFFSET_FAR], "depth_mm", Math.Ceiling(-body.Min.Z.Mm() / 10) * 10),
            v => v.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING).Set(0));
    }

    /// <summary>Outside of the box of a 3D view.</summary>
    Reason? Boxed(Element e, Surface? whole)
    {
        if (view is not View3D { IsSectionBoxActive: true } space) return null;
        var box = space.GetSectionBox();
        if (whole?.In(box.Transform.Inverse) is not { } body) return null;
        XYZ low = box.Min, high = box.Max;
        if (body.In(new Cell([new(low.X, low.Y, 0), new(high.X, low.Y, 0), new(high.X, high.Y, 0), new(low.X, high.Y, 0)], XYZ.Zero, low.Z, high.Z)).Count > 0) return null;
        var off = Enumerable.Range(0, 3).Max(i => Math.Max(body.Min[i] - high[i], low[i] - body.Max[i]));
        JsonObject? fix = null;
        if (box.Transform.BasisX.IsAlmostEqualTo(XYZ.BasisX) && box.Transform.BasisZ.IsAlmostEqualTo(XYZ.BasisZ) && e.get_BoundingBox(null) is { } own)
        {
            XYZ from = box.Transform.OfPoint(low), to = box.Transform.OfPoint(high);
            fix = Change([], "box_mm", new JsonObject
            {
                ["min"] = Draw.Array(Enumerable.Range(0, 3).Select(i => Math.Floor(Math.Min(from[i], own.Min[i]).Mm())).ToArray()), ["max"] = Draw.Array(Enumerable.Range(0, 3).Select(i => Math.Ceiling(Math.Max(to[i], own.Max[i]).Mm())).ToArray()),
            });
        }
        return new("section_box", off > 0 ? $"Entirely outside the 3D section box of the view, {Mm(off)} away from it" : "Entirely outside the 3D section box of the view", fix, v => ((View3D)v).IsSectionBoxActive = false);
    }

    /// <summary>What Revit shows from above although it is above the cut.</summary>
    static readonly HashSet<BuiltInCategory> SeenAbove = [BuiltInCategory.OST_Windows, BuiltInCategory.OST_Casework, BuiltInCategory.OST_GenericModel];

    /// <summary>Above or below what a plan goes through.</summary>
    Reason? Ranged(Element e, Surface? body)
    {
        if (view is not ViewPlan { GenLevel: { } level } plan) return null;
        var heights = e is DatumPlane datum ? Reach(datum) : body is null ? ((double Low, double High)?)null : (body.Min.Z, body.Max.Z);
        if (heights is not var (low, high)) return null;
        using var range = plan.GetViewRange();
        double? At(PlanViewPlane plane) => Height(plan, range, plane);
        var (cut, zero) = (At(PlanViewPlane.CutPlane) ?? level.ProjectElevation, level.ProjectElevation);
        var (up, through) = (Up(plan), e is SpatialElement or DatumPlane);
        string Is(double z) => $"{Math.Round((z - zero).Mm())}";
        string? words = null;
        if (through) words = low > cut || high < cut ? $"The cut plane at {Is(cut)} mm from the view level does not intersect it: it runs from {Is(low)} to {Is(high)} mm" : null;
        else if (up)
        {
            var end = new[] { At(PlanViewPlane.TopClipPlane), At(PlanViewPlane.ViewDepthPlane) } is [{ } top, { } depth] ? Math.Max(top, depth) : (double?)null;
            words = high <= cut + 1e-6 ? $"It is entirely below the cut plane: its top is at {Is(high)} mm from the view level, the plane is at {Is(cut)}, and a ceiling plan looks up from it (field cut_mm)"
                : low >= end - 1e-6 ? $"It is entirely above the visible part: its bottom is at {Is(low)} mm from the view level, the view reaches up to {Is(end!.Value)} (fields top_mm and depth_mm)" : null;
        }
        else
        {
            var over = e.Category is { } c && SeenAbove.Contains(c.BuiltInCategory);
            var (most, name) = over ? (At(PlanViewPlane.TopClipPlane), "the top of the visible part") : (cut, "the cut plane");
            words = low >= most - 1e-6 ? $"It is entirely above: its bottom is at {Is(low)} mm from the view level, and {name} is at {Is(most!.Value)} (field {(over ? "top_mm" : "cut_mm, with top_mm not below it")})"
                : high <= At(PlanViewPlane.ViewDepthPlane) + 1e-6 ? $"It is entirely below: its top is at {Is(high)} mm from the view level, and the view reaches down to {Is(At(PlanViewPlane.ViewDepthPlane)!.Value)} (field depth_mm)" : null;
        }
        var middle = (low + high) / 2;
        return words is null ? null : new("view_range", words + Whose(BuiltInParameter.PLAN_VIEW_RANGE), null, v => Open((ViewPlan)v, middle, through), through ? $" {middle:0.0}" : "");
    }

    bool Up(ViewPlan plan) => plan.ViewType == ViewType.CeilingPlan || (doc.GetElement(plan.GetTypeId()) as ViewFamilyType)?.PlanViewDirection == PlanViewDirection.Up;

    static (double, double)? Reach(DatumPlane datum)
    {
        if (datum is not Grid grid) return null;
        using var box = grid.GetExtents();
        return (box.MinimumPoint.Z, box.MaximumPoint.Z);
    }

    /// <summary>In the model; null where the plan has no end.</summary>
    double? Height(ViewPlan plan, PlanViewRange range, PlanViewPlane plane)
    {
        var id = range.GetLevelId(plane);
        if (id == PlanViewRange.Unlimited) return null;
        var from = id == PlanViewRange.Current ? plan.GenLevel : id == PlanViewRange.LevelAbove ? new Storeys(doc).By(plan.GenLevel, 1) : id == PlanViewRange.LevelBelow ? new Storeys(doc).By(plan.GenLevel, -1) : doc.GetElement(id) as Level;
        return from?.ProjectElevation + range.GetOffset(plane);
    }

    /// <summary>A plan that goes through everything. Its cut goes past this height too, or right through it.</summary>
    void Open(ViewPlan plan, double at, bool through)
    {
        using var range = plan.GetViewRange();
        foreach (var plane in new[] { PlanViewPlane.TopClipPlane, PlanViewPlane.BottomClipPlane, PlanViewPlane.ViewDepthPlane }) range.SetLevelId(plane, PlanViewRange.Unlimited);
        var (old, cut) = (range.GetOffset(PlanViewPlane.CutPlane), at - plan.GenLevel.ProjectElevation);
        range.SetOffset(PlanViewPlane.CutPlane, through ? cut : Up(plan) ? Math.Min(old, cut) : Math.Max(old, cut));
        plan.SetViewRange(range);
    }

    /// <summary>White or see-through on purpose: Revit draws it, the eye does not see it.</summary>
    string? Pale(Element e)
    {
        if (!view.AreGraphicsOverridesAllowed()) return null;
        IEnumerable<(string, OverrideGraphicSettings)> looks = [("by its own override", view.GetElementOverrides(e.Id))];
        looks = looks.Concat(view.GetOrderedFilters().Where(id => view.GetIsFilterEnabled(id) && Catches(doc.GetElement(id), e)).Select(id => ($"by the filter '{doc.GetElement(id).Name}'", view.GetFilterOverrides(id))));
        if (e.Category is { } c && view.IsCategoryOverridable(c.Id)) looks = looks.Append(($"by the category '{c.Name}'", view.GetCategoryOverrides(c.Id)));
        foreach (var (whose, look) in looks.ToList())
            using (look)
            {
                if (look.ProjectionLineColor is { IsValid: true, Red: > 250, Green: > 250, Blue: > 250 }) return $"Lines are overridden to white: {whose}";
                if (look.Transparency == 100) return $"Transparency 100%: {whose}";
            }
        return null;
    }

    /// <summary>The other things that may hide on this view: tried when what is known is not enough.</summary>
    IEnumerable<Reason> Rest(List<Element> all)
    {
        if (view.CropBoxActive) yield return new("crop", "View crop", null, v => v.CropBoxActive = false);
        if (view is not (ViewPlan or View3D) && Upright.Depth(view) is not null) yield return new("depth", "View depth", null, v => v.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING).Set(0));
        if (view is View3D { IsSectionBoxActive: true }) yield return new("section_box", "3D section box", null, v => ((View3D)v).IsSectionBoxActive = false);
        if (view is ViewPlan { GenLevel: not null } && all.Select(e => e.get_BoundingBox(null)).Where(b => b is not null).Select(b => (b.Min.Z + b.Max.Z) / 2).ToList() is { Count: > 0 } middles) yield return new("view_range", "Plan view range", null, v => middles.ForEach(m => Open((ViewPlan)v, m, false)));
        // They have a range of their own, which programs cannot read.
        if (new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PlanRegion).WhereElementIsNotElementType().Where(r => r.OwnerViewId == view.Id).Select(r => r.Id).ToList() is { Count: > 0 } regions)
            yield return new("plan_region", "Plan region with its own view range", null, v => { if (v.Id == view.Id) doc.Delete(regions); });
        if (view.HasDetailLevel() && view.DetailLevel != ViewDetailLevel.Fine) yield return new("detail", "View detail level", null, v => v.DetailLevel = ViewDetailLevel.Fine);
        if (view.HasViewDiscipline() && view.Discipline != ViewDiscipline.Coordination) yield return new("discipline", "View discipline", null, v => v.Discipline = ViewDiscipline.Coordination);
        if (view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId() is { } filter && filter != ElementId.InvalidElementId) yield return new("phase_filter", "Phase filter", null, v => v.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER).Set(ElementId.InvalidElementId));
        if (view.PartsVisibility != PartsVisibility.ShowPartsAndOriginal) yield return new("parts", "Parts visibility", null, v => v.PartsVisibility = PartsVisibility.ShowPartsAndOriginal);
    }

    /// <summary>What hides the wholes of these parts: a panel goes away with the category of its wall. Tried as well, for not every part does.</summary>
    IEnumerable<Reason> OfWholes(IEnumerable<Element> parts) => parts.Select(Thing.Over).OfType<Element>().DistinctBy(e => e.Id)
        .SelectMany(e => (Reason[])[.. Categories(e), .. Filters(e), .. Phases(e), .. Worksets(e), .. Options(e)]).Where(r => r.Lift is not null).DistinctBy(r => r.Words);

    /// <summary>Takes the reasons away on the view and looks whether Revit draws the things then. What is still missing is looked for among the rest.</summary>
    void Prove(List<Seen> seen, HashSet<ElementId> drawn)
    {
        // A closed file or another view cannot be opened by the way.
        var tried = Enumerable.Range(0, seen.Count).Where(i => !drawn.Contains(seen[i].Element.Id) && seen[i].Reasons.All(r => r.Lift is not null))
            .GroupBy(i => string.Join(" ", seen[i].Reasons.Select(r => r.Why + r.Alone).Distinct())).OrderByDescending(g => g.Count()).Take(Tries).ToList();
        if (tried.Count == 0 || !HasModel(view)) return;
        // The view of another person is not to be touched even for a moment, and what is hidden for a while would come back.
        bool own = (!doc.IsWorkshared || WorksharingUtils.GetCheckoutStatus(doc, view.Id) == CheckoutStatus.OwnedByCurrentUser) && !view.IsTemporaryHideIsolateActive() && !view.IsTemporaryViewPropertiesModeEnabled();
        if (!own && !view.CanViewBeDuplicated(ViewDuplicateOption.Duplicate)) return;
        work.Transact.Glance("Archi: visibility check", () =>
        {
            var v = own ? view : (View)doc.GetElement(view.Duplicate(ViewDuplicateOption.Duplicate));
            v.ViewTemplateId = ElementId.InvalidElementId;
            foreach (var group in tried)
            {
                // What is drawn on the view itself is not on its copy.
                var those = group.Where(i => own || !seen[i].Element.ViewSpecific).ToList();
                if (those.Count == 0) continue;
                HashSet<ElementId>? Try(IEnumerable<Reason> away)
                {
                    using var step = new SubTransaction(doc);
                    step.Start();
                    try
                    {
                        foreach (var r in away) r.Lift!(v);
                        doc.Regenerate();
                        return Drawn(v, those.Select(i => seen[i].Element));
                    }
                    // A dependent view does not give up its crop: then nothing is proved.
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
                    finally { step.RollBack(); }
                }
                var known = those.SelectMany(i => seen[i].Reasons).ToList();
                if ((known.Count == 0 ? [] : Try(known)) is not { } shown) continue;
                foreach (var i in those) seen[i] = seen[i] with { Proved = shown.Contains(seen[i].Element.Id) };
                var left = those.Where(i => seen[i].Proved == false).ToList();
                if (left.Count == 0) continue;
                var things = left.Select(i => seen[i].Element).ToList();
                var rest = Rest(things).Where(r => known.All(k => k.Why != r.Why)).Concat(OfWholes(things).Where(r => known.All(k => k.Words != r.Words))).ToList();
                if ((rest.Count == 0 ? [] : Try(known.Concat(rest))) is not { } open) continue;
                foreach (var r in open.Count == 0 ? [] : rest)
                    if (Try(known.Append(r)) is { Count: > 0 } by)
                        foreach (var i in left.Where(i => seen[i].Proved == false && by.Contains(seen[i].Element.Id)))
                        {
                            seen[i].Reasons.Add(new(r.Why, $"{r.Words}: without this Revit shows it", r.Fix));
                            seen[i] = seen[i] with { Proved = true };
                        }
                foreach (var i in left.Where(i => seen[i].Proved == false))
                    seen[i].Reasons.Add(new("unknown", open.Contains(seen[i].Element.Id) ? $"Several of these hide it at once: {string.Join(", ", rest.Select(r => r.Words.ToLowerInvariant()))}" : "Revit does not show it even with everything known taken off: I do not know the reason"));
            }
            return true;
        });
    }
}
