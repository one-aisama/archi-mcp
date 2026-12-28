using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A tag of anything: an element, its material, a keynote, a room, an area or a space. Revit has several classes for it, the request has one.</summary>
sealed class TagKind : AnnotationKind
{
    public override string Name => "tag";
    public override string Title => "tag: of an element, material, keynote, multi-category, room, area, space";
    public override string Synonyms => "element label, label a room, callout number, tag with leader, label, tag by category, tagging, note a material with a leader, "
        + "label a wall, door number on plan, window tag, door tag, wall tag";
    public override bool Is(Element e) => e is IndependentTag or SpatialElementTag && !RebarSpanKind.IsOne(e) && !BendingDetailKind.IsOne(e);
    public override Field[] Fields =>
    [
        new("element", Kind.Text, "What is tagged: id in the project, uid or Revit id; a room, area or space too") { Alike = (w, asked, got) => Named(w, asked, got.ToString()) },
        new("link", Kind.Text, "Linked file (link name) in which element is") { Optional = true, Of = "element", Alike = (w, asked, got) => Links.Instance(w, asked)?.UniqueId == got.ToString() },
        ViewField,
        Field.Ref<FamilySymbol>("tag_type", "Tag type; without it the project default for this category") with { Optional = true },
        PositionField,
        new("leader", Kind.Bool, "With a leader"),
        new("elbow_mm", Kind.Point, $"Leader elbow [x, y], mm; null is straight, without an elbow. {Flat.Told}") { Optional = true, None = true, Of = "element view", Moves = true },
        new("end_mm", Kind.Point, "Free end of the leader [x, y], mm; null or not given: the end stays attached to the element") { Optional = true, None = true, Of = "element view", Moves = true },
        new("orientation", Kind.Choice, "Orientation: horizontal, vertical or model (at angle angle_deg)") { Options = ["horizontal", "vertical", "model"], Optional = true },
        new("angle_deg", Kind.Number, "Tag angle in the view with orientation=model, degrees counterclockwise") { Optional = true, Of = "orientation", Min = -360, Max = 360 },
        new("material", Kind.Text, "For a material tag and a material keynote: whose material to show. The face of this material nearest to position_mm is taken") { Optional = true, Of = "element" },
        new("empty_ok", Kind.Bool, "Place it even if the tag has nothing to show yet: the parameter will be filled later") { Optional = true },
    ];

    /// <summary>
    /// The category of tags for each category of elements. Revit has names alike for them, OST_StairsRuns and OST_StairsRunTags;
    /// those that it names otherwise are listed.
    /// </summary>
    static readonly Lazy<Dictionary<BuiltInCategory, BuiltInCategory>> TagOf = new(() =>
    {
        var found = new Dictionary<BuiltInCategory, BuiltInCategory>
        {
            [BuiltInCategory.OST_DuctCurves] = BuiltInCategory.OST_DuctTags, [BuiltInCategory.OST_PipeCurves] = BuiltInCategory.OST_PipeTags,
            [BuiltInCategory.OST_FlexDuctCurves] = BuiltInCategory.OST_FlexDuctTags, [BuiltInCategory.OST_FlexPipeCurves] = BuiltInCategory.OST_FlexPipeTags,
            [BuiltInCategory.OST_HVAC_Zones] = BuiltInCategory.OST_ZoneTags, [BuiltInCategory.OST_StructuralFramingSystem] = BuiltInCategory.OST_BeamSystemTags,
            [BuiltInCategory.OST_StructuralTruss] = BuiltInCategory.OST_TrussTags, [BuiltInCategory.OST_StairsStringerCarriage] = BuiltInCategory.OST_StairsSupportTags,
            [BuiltInCategory.OST_RailingHandRail] = BuiltInCategory.OST_HandrailTags, [BuiltInCategory.OST_RailingTopRail] = BuiltInCategory.OST_TopRailTags,
            [BuiltInCategory.OST_EdgeSlab] = BuiltInCategory.OST_SlabEdgeTags, [BuiltInCategory.OST_Cornices] = BuiltInCategory.OST_WallSweepTags,
            [BuiltInCategory.OST_BuildingPad] = BuiltInCategory.OST_PadTags, [BuiltInCategory.OST_IOSModelGroups] = BuiltInCategory.OST_ModelGroupTags,
        };
        var names = Enum.GetNames<BuiltInCategory>().ToHashSet();
        foreach (var tags in names.Where(n => n.EndsWith("Tags", StringComparison.Ordinal)))
            if (tags[..^4] is var stem && new[] { stem + "s", stem, stem + "es", stem.TrimEnd('y') + "ies" }.FirstOrDefault(names.Contains) is { } of) found.TryAdd(Enum.Parse<BuiltInCategory>(of), Enum.Parse<BuiltInCategory>(tags));
        return found;
    });

    /// <summary>Tags that go on elements of any category.</summary>
    static bool ForAny(BuiltInCategory tag) => tag is BuiltInCategory.OST_MultiCategoryTags or BuiltInCategory.OST_MaterialTags or BuiltInCategory.OST_KeynoteTags;

    static BuiltInCategory CategoryOf(Element e) => e.Category?.BuiltInCategory ?? BuiltInCategory.INVALID;

    /// <summary>The type of tag that the project takes for elements of this category.</summary>
    public static FamilySymbol? Usual(Document doc, Element element)
    {
        if (!TagOf.Value.TryGetValue(CategoryOf(element), out var tag)) return null;
        return doc.GetElement(doc.GetDefaultFamilyTypeId(new ElementId(tag))) as FamilySymbol
            ?? new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(tag).Cast<FamilySymbol>().FirstOrDefault();
    }

    static Element? Own(Work work, Document doc, string asked) =>
        (doc.Equals(work.Doc) ? work.Find(asked, typeof(Element)) : asked.Length == 45 ? doc.GetElement(asked) : null)
        ?? (long.TryParse(asked, out var number) ? doc.GetElement(new ElementId(number)) : null);

    static bool Named(Work work, string asked, string uid) => Own(work, work.Doc, asked)?.UniqueId == uid
        || new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Select(l => l.GetLinkDocument()).Any(d => d is not null && Own(work, d, asked)?.UniqueId == uid);

    /// <summary>What is tagged. From here on it goes by its permanent id.</summary>
    static (RevitLinkInstance? Link, Element Element) Target(Work work, Args a)
    {
        var (asked, doc, link) = (a.Text("element"), work.Doc, (RevitLinkInstance?)null);
        if (a.Has("link"))
        {
            link = a.Seen("link", () => Links.Instance(work, a.Text("link"))) ?? throw new Refusal("not_found", $"There is no link '{a.Text("link")}' in the model", a.Where("link"));
            doc = link.GetLinkDocument() ?? throw new Refusal("not_found", $"Link '{link.Name}' is unloaded, load it", a.Where("link"));
            a.Yield("link", link.UniqueId);
        }
        var element = Own(work, doc, asked) ?? throw new Refusal("not_found", $"There is no element '{asked}' {(link is null ? "in the model" : "in the linked file")}", a.Where("element"));
        a.Yield("element", element.UniqueId);
        return (link, element);
    }

    static FamilySymbol TypeFor(Work work, Args a, Element element)
    {
        var type = a.Has("tag_type") ? work.Get<FamilySymbol>(a, "tag_type") : Usual(work.Doc, element)
            ?? throw new Refusal("not_found", $"The project has no tag for category '{element.Category?.Name}': load a tag family (family.load) or name tag_type", a.Where("tag_type"));
        var tag = type.Category.BuiltInCategory;
        // Revit itself lets, for example, a window tag sit on a wall.
        if (!ForAny(tag) && TagOf.Value.TryGetValue(CategoryOf(element), out var own) && own != tag)
            throw new Refusal("bad_args", $"Tag '{type.Name}' is not for this category: {element.Category?.Name}", a.Where("tag_type"));
        if (a.Has("material") && tag is not (BuiltInCategory.OST_MaterialTags or BuiltInCategory.OST_KeynoteTags))
            throw new Refusal("bad_args", "material is needed only for a material tag and a keynote", a.Where("material"));
        if (!type.IsActive) type.Activate();
        return type;
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, view) = (work.Doc, ViewOf(work, a));
        var (link, element) = Target(work, a);
        var type = TypeFor(work, a, element);
        var at = At(view, a);
        Element made;
        if (element is SpatialElement spatial)
        {
            var where = view is ViewSection ? (spatial.Location as LocationPoint)?.Point ?? throw new Refusal("not_supported", "This room has no location in the model", a.Where("element")) : at;
            var uv = new UV(where.X, where.Y);
            SpatialElementTag? put = spatial switch
            {
                Room room => doc.Create.NewRoomTag(link is null ? new LinkElementId(room.Id) : new LinkElementId(link.Id, room.Id), uv, view.Id),
                Area area => doc.Create.NewAreaTag(view as ViewPlan ?? throw new Refusal("not_supported", "An area is tagged only on an area plan", a.Where("view")), area, uv),
                Space space => doc.Create.NewSpaceTag(space, uv, view),
                _ => throw new Refusal("not_supported", "Such a room is not tagged", a.Where("element")),
            };
            made = put ?? throw new Refusal("revit_refused", "Revit did not place the tag: is this room visible in the view?", a.Where("view"));
            if (made.GetTypeId() != type.Id) made.ChangeTypeId(type.Id);
        }
        else
        {
            var ofFace = type.Category.BuiltInCategory == BuiltInCategory.OST_MaterialTags || a.Has("material");
            var row = ofFace ? null : element as Rebar;
            made = Tag(work, type, view, a, at, link, ofFace ? Faces(work, element, at, view, a) : row is null ? [new Reference(element)] : Bars(row, at, view), row);
        }
        Arrange(made, view, a, true);
        if (a.Flag("empty_ok")) Note.Write(made, new JsonObject { ["empty_ok"] = true });
        return made;
    }

    /// <summary>Revit does not say beforehand which faces can be tagged on a view, nor of which bars of a row it draws the tag: they are tried one by one.</summary>
    static IndependentTag Tag(Work work, FamilySymbol type, View view, Args a, XYZ at, RevitLinkInstance? link, IEnumerable<Reference> references, Rebar? row)
    {
        string? why = null;
        bool Drawn(IndependentTag tag) { work.Doc.Regenerate(); return tag.get_BoundingBox(view) is not null; }
        var byMaterial = type.Category.BuiltInCategory == BuiltInCategory.OST_MaterialTags;
        foreach (var reference in references.Take(24))
            try
            {
                var to = link is null ? reference : reference.CreateLinkReference(link);
                if (!byMaterial)
                {
                    var made = IndependentTag.Create(work.Doc, type.Id, view.Id, to, a.Flag("leader"), TagOrientation.Horizontal, at);
                    if (row is null || a.Flag("empty_ok") || Drawn(made)) return made;
                    work.Doc.Delete(made.Id);
                    continue;
                }
                // With a named type Revit refuses a face for a material tag: it is made the way the button makes it and then given the type.
                var tag = IndependentTag.Create(work.Doc, view.Id, to, a.Flag("leader"), TagMode.TM_ADDBY_MATERIAL, TagOrientation.Horizontal, at);
                if (tag.GetTypeId() != type.Id) tag.ChangeTypeId(type.Id);
                return tag;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException x) { why = x.Message; }
        if (row is not null && why is null)
            throw new Refusal("not_visible", $"View '{view.Name}' draws no bar of row '{work.Words(row)}', so its tag will not be visible. Which bars to draw is set by rebar.view (show: all), the view depth by depth_mm", a.Where("view"));
        throw new Refusal("not_supported", byMaterial ? $"Revit did not let a program place a material tag (no face was accepted: {why}). Place it with the 'Material Tag' button" : $"Revit does not place this tag in this view: {why}", a.Where("element"));
    }

    /// <summary>
    /// A row of bars Revit does not tag as a whole, only one bar of it, and the tag of a bar that the view leaves out it does not draw: of a row shown
    /// by its middle bar, or of one that goes deeper than the view. Those that are shown come first, and of them the nearest to the tag.
    /// </summary>
    static IEnumerable<Reference> Bars(Rebar r, XYZ at, View view)
    {
        var (bars, rods, look) = (r.GetSubelements(), Rod.In(r).ToList(), view.ViewDirection * 1000);
        double Away(Rod rod) => Enumerable.Range(1, rod.Axis.Length - 1).Min(j => Spot.Between(at - look, at + look, rod.Axis[j - 1], rod.Axis[j]));
        // Only a section has an even depth; a plan is cut in steps.
        var deep = view is ViewSection && view.CropBoxActive ? view.CropBox : null;
        var into = deep?.Transform.Inverse;
        double Beyond(Rod rod) => deep is null ? 0 : rod.Axis.Min(p => into!.OfPoint(new(p.X, p.Y, p.Z)).Z is var z ? Math.Max(0, Math.Max(deep.Min.Z - z, z - deep.Max.Z)) : 0);
        return Enumerable.Range(0, bars.Count).Select(i => (Bar: bars[i], Rod: rods.ElementAtOrDefault(i))).OrderBy(b => b.Rod is null || r.IsBarHidden(view, b.Rod.Number - 1))
            .ThenBy(b => b.Rod is null ? 0 : Math.Round(Beyond(b.Rod), 3)).ThenBy(b => b.Rod is null ? 0 : Away(b.Rod)).Select(b => b.Bar.GetReference());
    }

    /// <summary>Faces that show the asked material: those turned to the viewer first, then the nearest to the place of the tag.</summary>
    static List<Reference> Faces(Work work, Element element, XYZ at, View view, Args a)
    {
        var doc = element.Document;
        // Geometry as the view cuts it; for an element of a link the view of this file means nothing.
        List<Face> Seen(Options options) => element.get_Geometry(options)?.OfType<Solid>().SelectMany(s => s.Faces.Cast<Face>()).Where(f => f.Reference is not null).ToList() ?? [];
        var faces = Seen(new Options { ComputeReferences = true });
        if (doc.Equals(work.Doc)) faces.AddRange(Seen(new Options { ComputeReferences = true, View = view }));
        if (a.TextOr("material") is { } asked)
        {
            faces = faces.Where(f => doc.GetElement(f.MaterialElementId) is Material m && Work.Same(m.Name, asked)).ToList();
            if (faces.Count == 0) throw new Refusal("not_found", $"No face of '{work.Words(element)}' shows material '{asked}': inner layers are tagged only on parts (parts.create)", a.Where("material"));
        }
        (bool, double) Rank(Face f)
        {
            var box = f.GetBoundingBox();
            var middle = (box.Min + box.Max) / 2;
            var d = (f.Project(at)?.XYZPoint ?? f.Evaluate(middle)) - at;
            return (f.ComputeNormal(middle).DotProduct(view.ViewDirection) < 0.5, (d - view.ViewDirection * d.DotProduct(view.ViewDirection)).GetLength());
        }
        return faces.OrderBy(Rank).Select(f => f.Reference).ToList();
    }

    /// <summary>Writes what is new to the tag: the leader, then the places, the head last but one as Revit moves it with the rest.</summary>
    static void Arrange(Element tag, View view, Args a, bool made)
    {
        var doc = tag.Document;
        bool Wants(string field) => made ? a.Has(field) : a.New(field) && a.Has(field);
        void Lead(bool on) { if (tag is IndependentTag i) i.HasLeader = on; else ((SpatialElementTag)tag).HasLeader = on; }
        try
        {
            if (Wants("leader")) Lead(a.Flag("leader"));
            if (a.Has("angle_deg") && a.TextOr("orientation") != "model") throw new Refusal("bad_args", "angle_deg works only with orientation=model", a.Where("angle_deg"));
            if (Wants("orientation"))
            {
                var way = a.Text("orientation");
                if (tag is IndependentTag i) i.TagOrientation = way == "vertical" ? TagOrientation.Vertical : way == "model" ? TagOrientation.AnyModelDirection : TagOrientation.Horizontal;
                else ((SpatialElementTag)tag).TagOrientation = way == "vertical" ? SpatialElementTagOrientation.Vertical : way == "model" ? SpatialElementTagOrientation.Model : SpatialElementTagOrientation.Horizontal;
            }
            if (Wants("angle_deg"))
            {
                var angle = a.Number("angle_deg") * Math.PI / 180;
                if (tag is IndependentTag i) i.RotationAngle = angle;
                else ((SpatialElementTag)tag).RotationAngle = angle;
            }
            doc.Regenerate();
            if (a.Has("position_mm") && !a.Spec("position_mm").IsWords(a.Json["position_mm"]))
            {
                var at = At(view, a);
                if (tag is IndependentTag i) { if (made || !Flat.Near(view, i.TagHeadPosition, at)) i.TagHeadPosition = at; }
                else if (tag is SpatialElementTag s && (made || !Flat.Near(view, s.TagHeadPosition, at))) s.TagHeadPosition = at;
            }
            bool Off(string field) => !made && a.New(field) && !a.Has(field);
            var (elbow, end, straight, held) = (Wants("elbow_mm"), Wants("end_mm"), Off("elbow_mm"), Off("end_mm"));
            if (!elbow && !end && !straight && !held) return;
            // Without a leader there is nothing to straighten or to give back.
            if (!a.Flag("leader") && !elbow && !end) return;
            if (!a.Flag("leader")) throw new Refusal("bad_args", "Only a tag with a leader has an elbow and an end", a.Where(end ? "end_mm" : "elbow_mm"));
            if (held && tag is SpatialElementTag) throw new Refusal("bad_args", "On a room tag the leader end is always a point inside the room: give it", a.Where("end_mm"));
            // An elbow goes only with the leader itself. Whatever Revit lays out anew then is put back where it was.
            if (straight)
            {
                Lead(false);
                doc.Regenerate();
                Lead(true);
                doc.Regenerate();
                end |= a.Has("end_mm");
            }
            if (tag is IndependentTag t)
            {
                var to = t.GetTaggedReferences()[0];
                if (held)
                {
                    t.LeaderEndCondition = LeaderEndCondition.Attached;
                    elbow |= a.Has("elbow_mm");
                }
                if (end)
                {
                    t.LeaderEndCondition = LeaderEndCondition.Free;
                    t.SetLeaderEnd(to, Flat.At(view, a.Point("end_mm")));
                }
                if (elbow) t.SetLeaderElbow(to, Flat.At(view, a.Point("elbow_mm")));
                if ((straight || held) && a.Has("position_mm")) t.TagHeadPosition = At(view, a);
            }
            else
            {
                var s = (SpatialElementTag)tag;
                if (end) s.LeaderEnd = Flat.At(view, a.Point("end_mm"));
                if (elbow) s.LeaderElbow = Flat.At(view, a.Point("elbow_mm"));
                if (straight && a.Has("position_mm")) s.TagHeadPosition = At(view, a);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException x)
        {
            throw new Refusal("revit_refused", $"Revit did not accept the tag position. A room tag without a leader must be inside the room, and so must the leader end. {x.Message}", a.Where("position_mm"));
        }
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("element", "link", "view", "material")) return false;
        var view = (View)work.Doc.GetElement(e.OwnerViewId);
        if (a.New("tag_type"))
        {
            var type = TypeFor(work, a, Target(work, a).Element);
            if (type.Category.Id != e.Category.Id) return false;
            e.ChangeTypeId(type.Id);
        }
        // Revit lays the leader out anew with these: what nobody asked for by name stays as it comes out.
        if (a.AnyNew("leader", "position_mm", "tag_type", "orientation"))
            foreach (var field in new[] { "elbow_mm", "end_mm" })
                if (!a.Named(field)) a.Json.Remove(field);
        Arrange(e, view, a, false);
        return true;
    }

    public override string? Loses(Element e)
    {
        if (e is not IndependentTag tag) return (e as SpatialElementTag)?.HasLeader == true ? "leader elbows and ends" : null;
        var references = tag.GetTaggedReferences();
        if (references.Count > 1) return "a tag of several elements: the other leaders";
        return tag.HasLeader && (tag.LeaderEndCondition == LeaderEndCondition.Free || references.Any(tag.HasLeaderElbow)) ? "leader elbows and ends" : null;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.LEADER_LINE];
    public override BuiltInParameter[] Carries => [BuiltInParameter.TAG_LEADER_TYPE, BuiltInParameter.TAG_ORIENTATION_PARAM];

    public override JsonObject Read(Work work, Element e)
    {
        var doc = work.Doc;
        var view = (View)doc.GetElement(e.OwnerViewId);
        Element? element = null;
        RevitLinkInstance? link = null;
        string? material = null;
        XYZ head;
        XYZ? elbow = null, end = null;
        bool leader;
        string way;
        double angle;
        if (e is IndependentTag tag)
        {
            var references = tag.GetTaggedReferences();
            if (references.Count > 0)
            {
                var first = references[0];
                (link, element) = Tagged(doc, first);
                if (tag.IsMaterialTag && element is not null && element.GetGeometryObjectFromReference(link is null ? first : first.CreateReferenceInLink()) is Face face)
                    material = element.Document.GetElement(face.MaterialElementId)?.Name;
            }
            (head, leader) = (tag.TagHeadPosition, tag.HasLeader);
            if (leader && references.Count == 1)
            {
                if (tag.LeaderEndCondition == LeaderEndCondition.Free) end = tag.GetLeaderEnd(references[0]);
                if (tag.HasLeaderElbow(references[0])) elbow = tag.GetLeaderElbow(references[0]);
            }
            way = tag.TagOrientation == TagOrientation.Vertical ? "vertical" : tag.TagOrientation == TagOrientation.AnyModelDirection ? "model" : "horizontal";
            angle = way == "model" ? tag.RotationAngle : 0;
        }
        else
        {
            var spatial = (SpatialElementTag)e;
            element = e switch { RoomTag r => r.Room, AreaTag area => area.Area, SpaceTag s => s.Space, _ => null };
            if (e is RoomTag room && room.TaggedRoomId.LinkInstanceId != ElementId.InvalidElementId && doc.GetElement(room.TaggedRoomId.LinkInstanceId) is RevitLinkInstance other)
                (link, element) = (other, other.GetLinkDocument()?.GetElement(room.TaggedRoomId.LinkedElementId));
            (head, leader) = (spatial.TagHeadPosition, spatial.HasLeader);
            if (leader)
            {
                end = spatial.LeaderEnd;
                if (spatial.HasElbow) elbow = spatial.LeaderElbow;
            }
            way = spatial.TagOrientation == SpatialElementTagOrientation.Vertical ? "vertical" : spatial.TagOrientation == SpatialElementTagOrientation.Model ? "model" : "horizontal";
            angle = way == "model" ? spatial.RotationAngle : 0;
        }
        // Said in words what is tagged when there is no element to name: asked back, it is refused with the same words.
        var unnamed = link is not null ? $"an element of link '{link.Name}', the link itself is not loaded" : "an element that is no longer in the file";
        var read = new JsonObject
        {
            ["element"] = element?.UniqueId ?? unnamed, ["view"] = view.UniqueId, ["tag_type"] = doc.GetElement(e.GetTypeId()).UniqueId, ["position_mm"] = Place(view, head), ["leader"] = leader,
            ["elbow_mm"] = elbow is null ? null : Place(view, elbow), ["end_mm"] = end is null ? null : Place(view, end), ["orientation"] = way,
        };
        if (way == "model") read["angle_deg"] = Math.Round(angle * 180 / Math.PI, 6);
        if (link is not null) read["link"] = link.UniqueId;
        if (material is not null) read["material"] = material;
        if (Note.Read(e)?["empty_ok"] is not null) read["empty_ok"] = true;
        return read;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var tag = e as IndependentTag;
        // The tag itself is drawn, but nobody will see what it is about. The quick look first: to be sure takes a drawing of the whole view.
        if (work.Doc.GetElement(e.OwnerViewId) is ViewSection view && tag?.GetTaggedReferences().Select(r => Tagged(work.Doc, r)).FirstOrDefault() is (null, { } about) && !OnView.IsOpen(view, about) && OnView.Behind(view, [about]).Count > 0)
            work.Say($"'{work.Words(about)}' in view '{view.Name}' is hidden by other elements: the tag is visible, but the element itself is not");
        if (a.Flag("empty_ok")) return;
        var text = tag?.TagText ?? ((SpatialElementTag)e).TagText;
        // While its link is not loaded, a tag has nothing to show at all.
        if (!Blank(text) || tag?.GetTaggedReferences().Any(r => r.LinkedElementId != ElementId.InvalidElementId && (work.Doc.GetElement(r.ElementId) as RevitLinkInstance)?.GetLinkDocument() is null) == true) return;
        s.Add("tag_shows", $"not empty: the parameter this tag shows must be filled in on the element, its type or material{Empty(work, tag)}", text, false);
    }

    public static bool Blank(string? text) => string.IsNullOrWhiteSpace(text) || text.Trim() == "?";

    /// <summary>Which of the parameters that tags usually show are empty: Revit does not tell which one a family shows.</summary>
    static string Empty(Work work, IndependentTag? tag)
    {
        if (tag?.GetTaggedReferences().Select(r => Tagged(work.Doc, r).Element).FirstOrDefault() is not { } element) return "";
        var type = element.Document.GetElement(element.GetTypeId());
        var usual = new[] { (element, BuiltInParameter.ALL_MODEL_MARK), (type, BuiltInParameter.ALL_MODEL_TYPE_MARK), (type, BuiltInParameter.KEYNOTE_PARAM) };
        var empty = usual.Where(x => x.Item1?.get_Parameter(x.Item2) is { } p && string.IsNullOrEmpty(p.AsString())).Select(x => $"'{x.Item1!.get_Parameter(x.Item2).Definition.Name}' ({x.Item2})").ToList();
        return empty.Count == 0 ? "" : $". Empty among the usual ones: {string.Join(", ", empty)}{(element.Document.Equals(work.Doc) ? "" : ". The element is in a linked file: fill them in there")}";
    }

    /// <summary>The element that a reference of a tag means, in this file or in a linked one.</summary>
    static (RevitLinkInstance? Link, Element? Element) Tagged(Document doc, Reference r) => r.LinkedElementId == ElementId.InvalidElementId ? (null, doc.GetElement(r.ElementId))
        : doc.GetElement(r.ElementId) as RevitLinkInstance is var link ? (link, link?.GetLinkDocument()?.GetElement(r.LinkedElementId)) : default;
}
