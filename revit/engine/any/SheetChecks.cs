using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>What an album lacks before it is given out. Only what can be told for sure from the model: how good a drawing is, a person decides.</summary>
sealed class SheetsCheck : CheckCommand
{
    public static readonly BuiltInParameter[] Signatures = [BuiltInParameter.SHEET_DESIGNED_BY, BuiltInParameter.SHEET_DRAWN_BY, BuiltInParameter.SHEET_CHECKED_BY, BuiltInParameter.SHEET_APPROVED_BY, BuiltInParameter.SHEET_ISSUE_DATE];
    static readonly BuiltInParameter[] Project = [BuiltInParameter.PROJECT_NAME, BuiltInParameter.PROJECT_NUMBER, BuiltInParameter.PROJECT_ADDRESS, BuiltInParameter.CLIENT_NAME, BuiltInParameter.PROJECT_STATUS, BuiltInParameter.PROJECT_ISSUE_DATE];

    public override string Name => "check.sheets";
    public override string Title => "Check sheets before issue: what is not on sheets, empty title block fields, untagged elements, drawings without dimensions, overlaps with each other and the title block, small text, gaps in numbering";
    public override string Synonyms => "check drawing set, pre-issue check, drawing set readiness, qa sheets, check sheets before issue, empty title block fields, what is not on sheets, "
        + "drawing set review, missing on sheets, no dimensions on drawings, unfilled title block, sheets without number, qc drawings";
    public override Field[] Fields =>
    [
        new("sheets", Kind.Texts, "Which sheets: numbers. Not named: all") { Optional = true },
        new("stamp", Kind.Texts, "Which title block fields must be filled. Not named: signatures, date and everything that is filled on at least one sheet") { Optional = true },
        new("tags", Kind.Texts, "Categories in which everything on plans must be tagged. Not named: rooms and what is only partly tagged on a plan") { Optional = true },
        new("limit", Kind.Number, "How many examples of each kind to name") { Optional = true, Otherwise = 20, Whole = true, Min = 1, Max = 500 },
    ];

    protected override JsonObject Tell(Work work, Args a)
    {
        var (doc, limit, found, titles) = (work.Doc, (int)a.Number("limit"), new JsonArray(), new Titles(work.Doc));
        void Found(string what, IEnumerable<JsonNode> which)
        {
            var all = which.ToList();
            if (all.Count > 0) found.Add((JsonNode)new JsonObject { ["what"] = what, ["count"] = all.Count, ["which"] = new JsonArray(all.Take(limit).ToArray()) });
        }
        IEnumerable<JsonNode> Names(IEnumerable<View> views) => views.OrderBy(v => v.ViewType).ThenBy(v => Pattern.Ordered(v.Name), StringComparer.Ordinal).Select(titles.Of);

        var sheets = Every<ViewSheet>(doc).Where(s => !s.IsPlaceholder).OrderBy(s => Pattern.Ordered(s.SheetNumber), StringComparer.Ordinal).ToList();
        if (a.Names("sheets")) sheets = a.Texts("sheets").Select((n, i) => work.Find(n, typeof(ViewSheet), at: $"{a.Where("sheets")}[{i}]") as ViewSheet ?? throw new Refusal("not_found", $"There is no sheet '{n}'{Work.Like(sheets.Select(Work.FullName), n)}", $"{a.Where("sheets")}[{i}]")).ToList();
        var ports = Every<Viewport>(doc).ToLookup(p => p.SheetId);
        var tables = Every<ScheduleSheetInstance>(doc).Where(t => !t.IsTitleblockRevisionSchedule).ToLookup(t => t.OwnerViewId);

        // About the whole project, whatever sheets are asked about.
        if (!a.Names("sheets"))
        {
            var shown = ports.SelectMany(p => p).Select(p => p.ViewId).Concat(tables.SelectMany(t => t).Select(t => t.ScheduleId)).ToHashSet();
            // Of a view divided into parts, the parts stand on sheets.
            shown.UnionWith(shown.Select(doc.GetElement).OfType<View>().Select(v => v.GetPrimaryViewId()).ToList());
            var off = Every<View>(doc).Where(v => !v.IsTemplate && !shown.Contains(v.Id) && !v.Name.StartsWith('{')).ToList();
            Found("Views not on sheets", Names(off.Where(v => Picture.CanDraw(v) && v is not ViewSheet)));
            Found("Schedules not on sheets", Names(off.OfType<ViewSchedule>().Where(s => !s.IsTitleblockRevisionSchedule && !s.IsInternalKeynoteSchedule)));
            Found("Gaps in sheet numbers", Gaps(sheets));
            Found("Empty project information", Project.Select(p => doc.ProjectInformation.get_Parameter(p)).Where(p => p is not null && State.Unfilled(p)).Select(p => (JsonNode)p.Definition.Name));
        }

        Found("Empty sheets", sheets.Where(s => !ports[s.Id].Any() && !tables[s.Id].Any() && !Drawn(s)).Select(titles.Of));
        Found("Unfilled title block fields", Stamps(work, a, sheets, titles));
        var pictures = new Pictures(work, a.At);
        Found("Overlap each other or the title block, or leave the sheet", sheets.SelectMany(s => Clashes(s, ports[s.Id], tables[s.Id], titles, pictures, a.At)));

        // Texts are looked for as they are seen: a crop or a part of a view leaves some of them out.
        var written = sheets.SelectMany(s => ports[s.Id].Select(p => (View)doc.GetElement(p.ViewId)).Append(s).Select(v => (Sheet: s, View: v, Texts: new FilteredElementCollector(doc, v.Id).OfClass(typeof(TextNote)).Cast<TextNote>().ToList()))).Where(w => w.Texts.Count > 0).ToList();
        Found("Texts overlap each other", written.SelectMany(w => Lettering.Over(w.View, w.Texts).Select(p =>
            (JsonNode)new JsonObject { ["sheet"] = titles.Of(w.Sheet), ["view"] = titles.Of(w.View), ["one"] = Lettering.Cut(p.A), ["other"] = Lettering.Cut(p.B) })));
        Found($"Small text: less than {Lettering.Least:0.0} mm on paper", Small(doc, sheets, written, ports, tables).GroupBy(t => t.Type.Id).Select(g =>
            (JsonNode)new JsonObject { ["type"] = Work.FullName(g.First().Type), ["size_mm"] = Math.Round(Lettering.Size(g.First().Type), 2), ["sheets"] = new JsonArray(g.Select(t => t.Sheet).DistinctBy(s => s.Id).Take(limit).Select(titles.Of).ToArray()) }));

        var views = sheets.SelectMany(s => ports[s.Id].Select(p => (Sheet: s, View: (View)doc.GetElement(p.ViewId)))).ToList();
        // A mark of a height is a dimension too for Revit, but it measures nothing on the drawing.
        var measured = Every<Dimension>(doc).Where(d => d is not SpotDimension).Select(d => d.OwnerViewId).ToHashSet();
        // What is drawn on a part of a view belongs to the whole of it.
        ElementId Owner(View v) => v.GetPrimaryViewId() is var whole && whole != ElementId.InvalidElementId ? whole : v.Id;
        Found("Plans and sections without dimensions", views.Where(v => v.View.ViewType is ViewType.FloorPlan or ViewType.EngineeringPlan or ViewType.Section or ViewType.Detail && !measured.Contains(Owner(v.View)))
            .Select(v => (JsonNode)new JsonObject { ["sheet"] = titles.Of(v.Sheet), ["view"] = titles.Of(v.View) }));
        Found("Not tagged", Untagged(work, a, views.Where(v => v.View is ViewPlan).ToList(), Owner, titles));

        var told = new JsonObject { ["sheets"] = sheets.Count, ["views_on_them"] = views.Count, ["found"] = found };
        if (pictures.Missed() is { } missed) told["not_checked"] = missed;
        told["project"] = new JsonObject(Project.Select(p => doc.ProjectInformation.get_Parameter(p)).OfType<Parameter>().DistinctBy(p => p.Definition.Name).Select(p => KeyValuePair.Create(p.Definition.Name, (JsonNode?)p.AsString())));
        return told;
    }

    /// <summary>A sheet goes by its number and a view by its name, for a person reads this too. Where these repeat, the permanent id tells them apart. All names are counted at once: a project has thousands of views.</summary>
    sealed class Titles(Document doc)
    {
        readonly Dictionary<string, int> numbers = Every<ViewSheet>(doc).GroupBy(s => s.SheetNumber).ToDictionary(g => g.Key, g => g.Count());
        readonly Dictionary<string, int> names = Every<View>(doc).Where(v => !v.IsTemplate && v is not ViewSheet).GroupBy(v => v.Name).ToDictionary(g => g.Key, g => g.Count());

        public JsonNode Of(View view) => view is ViewSheet sheet
            ? numbers.GetValueOrDefault(sheet.SheetNumber) <= 1 ? sheet.SheetNumber : new JsonObject { ["number"] = sheet.SheetNumber, ["name"] = sheet.Name, ["uid"] = sheet.UniqueId }
            : names.GetValueOrDefault(view.Name) <= 1 ? view.Name : new JsonObject { ["name"] = view.Name, ["type"] = doc.GetElement(view.GetTypeId())?.Name ?? view.ViewType.ToString(), ["uid"] = view.UniqueId };
    }

    static IEnumerable<T> Every<T>(Document doc) where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>();

    /// <summary>Somebody drew or wrote on the sheet itself.</summary>
    public static bool Drawn(ViewSheet sheet) => new FilteredElementCollector(sheet.Document, sheet.Id).WhereElementIsNotElementType()
        .Any(e => e is TextNote or CurveElement or ImageInstance or ImportInstance or FilledRegion or PanelScheduleSheetInstance || e is FamilyInstance && e.Category?.BuiltInCategory != BuiltInCategory.OST_TitleBlocks);

    /// <summary>A-1, A-2, A-4: numbers that go one after another, with one missing.</summary>
    static IEnumerable<JsonNode> Gaps(List<ViewSheet> sheets) => sheets.Select(s => (Match: Regex.Match(s.SheetNumber, @"^(.*?)(\d{1,6})$"), Home: s.SheetCollectionId)).Where(x => x.Match.Success)
        .GroupBy(x => (Start: x.Match.Groups[1].Value, x.Home)).SelectMany(g =>
        {
            var there = g.Select(x => int.Parse(x.Match.Groups[2].Value)).ToHashSet();
            // Numbers far apart, such as 101 and 201, are floors and not a gap.
            return there.Where(n => !there.Contains(n + 1)).SelectMany(n => Enumerable.Range(n + 1, 3).TakeWhile(m => !there.Contains(m)).ToList() is var gone && there.Contains(n + gone.Count + 1) ? gone : []).Order().Select(n => (JsonNode)$"{g.Key.Start}{n}");
        });

    static IEnumerable<JsonNode> Stamps(Work work, Args a, List<ViewSheet> sheets, Titles titles)
    {
        var read = sheets.Select(s => (Sheet: s, Block: SheetKind.Block(s), Values: Values(s))).ToList();
        // A new sheet comes with words such as "author" in its stamp: nobody has filled them in.
        var usual = read.Where(r => r.Block is not null).Select(r => r.Block!.GetTypeId()).Distinct().ToDictionary(type => type, type => work.Transact.Learn("Archi: title block of a new sheet", a.At, () =>
        {
            var sheet = ViewSheet.Create(work.Doc, type);
            work.Doc.Regenerate();
            return Values(sheet);
        }).Result);
        bool Empty((ViewSheet Sheet, FamilyInstance? Block, Dictionary<string, (string Text, bool Signs)> Values) r, string field) =>
            !r.Values.TryGetValue(field, out var v) || v.Text.Length == 0 || v.Signs && r.Block is not null && usual[r.Block.GetTypeId()].TryGetValue(field, out var fresh) && fresh.Text == v.Text;

        var asked = a.Names("stamp") ? a.Texts("stamp") : null;
        if (asked?.FirstOrDefault(f => read.All(r => r.Values.Keys.All(k => !Work.Same(k, f)))) is { } odd)
            throw new Refusal("not_found", $"There is no field '{odd}' on the sheets{Work.Like(read.SelectMany(r => r.Values.Keys), odd)}", a.Where("stamp"));
        var used = read.SelectMany(r => r.Values.Keys.Where(k => r.Values[k].Signs || !Empty(r, k))).ToHashSet();
        foreach (var r in read)
        {
            var gone = r.Values.Keys.Where(k => asked is null ? used.Contains(k) : asked.Any(f => Work.Same(f, k))).Where(k => Empty(r, k)).Select(k => (JsonNode)k).ToArray();
            if (gone.Length > 0) yield return new JsonObject { ["sheet"] = titles.Of(r.Sheet), ["fields"] = new JsonArray(gone) };
        }
    }

    static Dictionary<string, (string Text, bool Signs)> Values(ViewSheet sheet) => SheetKind.Settable(sheet).Where(p => p.StorageType == StorageType.String)
        .GroupBy(p => p.Definition.Name).ToDictionary(g => g.Key, g => (g.First().AsString()?.Trim() ?? "", g.Any(p => Signatures.Contains((BuiltInParameter)p.Id.Value))));

    /// <summary>Types of letters under the least size, with the sheets they are seen on: of texts, dimensions and tables.</summary>
    static IEnumerable<(Element Type, ViewSheet Sheet)> Small(Document doc, List<ViewSheet> sheets, List<(ViewSheet Sheet, View View, List<TextNote> Texts)> written, ILookup<ElementId, Viewport> ports, ILookup<ElementId, ScheduleSheetInstance> tables)
    {
        var used = written.SelectMany(w => w.Texts.Select(t => (Id: t.GetTypeId(), w.Sheet)))
            .Concat(sheets.SelectMany(s => tables[s.Id].Select(t => doc.GetElement(t.ScheduleId)).OfType<ViewSchedule>().SelectMany(t => new[] { t.TitleTextTypeId, t.HeaderTextTypeId, t.BodyTextTypeId }).Select(id => (Id: id, Sheet: s))))
            .Concat(sheets.SelectMany(s => ports[s.Id].SelectMany(p => new FilteredElementCollector(doc, p.ViewId).OfClass(typeof(Dimension)).Select(d => (Id: d.GetTypeId(), Sheet: s)))));
        return used.Distinct().Select(u => (Type: doc.GetElement(u.Id), u.Sheet)).Where(u => u.Type is not null && Lettering.Size(u.Type) is > 0 and < Lettering.Least - 0.01);
    }

    /// <summary>What title blocks draw. Many sheets have the same one, so each is looked at once.</summary>
    sealed class Pictures(Work work, string at)
    {
        /// <summary>A picture takes a tenth of a second and more, and a number of its own in the stamp would ask for one on every sheet.</summary>
        const int Most = 40;
        readonly Dictionary<string, StampPicture?> made = [];
        readonly HashSet<string> failed = [], late = [];

        public StampPicture? Of(ViewSheet sheet, FamilyInstance block)
        {
            var key = StampPicture.KeyOf(block);
            if (!made.TryGetValue(key, out var picture) && made.Count < Most) made[key] = picture = StampPicture.Try(work, block, at);
            if (picture is null) (made.ContainsKey(key) ? failed : late).Add(sheet.SheetNumber);
            return picture;
        }

        /// <summary>On which sheets a view may lie over the stamp without a word about it, and why.</summary>
        public string? Missed()
        {
            string? Named(HashSet<string> some, string why) => some.Count == 0 ? null : $"sheets {string.Join(", ", some.Take(20))}{(some.Count > 20 ? $" and {some.Count - 20} more" : "")} — {why}";
            var all = new[] { Named(failed, "Revit gave no picture of a sheet with the title block alone"), Named(late, $"{Most} different title blocks are compared at a time; ask about these sheets separately, naming them in sheets") }.OfType<string>().ToList();
            return all.Count == 0 ? null : $"Whether views lie on the title block: {string.Join("; ", all)}";
        }
    }

    /// <summary>What lies over something else is told from this many millimetres on, and what leaves the sheet or its frame, from half of that.</summary>
    const double Hair = 1;

    static IEnumerable<JsonNode> Clashes(ViewSheet sheet, IEnumerable<Viewport> ports, IEnumerable<ScheduleSheetInstance> tables, Titles titles, Pictures pictures, string at)
    {
        JsonNode Called(ElementId what) => titles.Of((View)sheet.Document.GetElement(what));
        JsonObject Row(JsonNode one) => new() { ["sheet"] = titles.Of(sheet), ["one"] = one.DeepClone() };
        JsonObject Over(JsonNode one, JsonNode other, PaperBox both) { var row = Row(one); (row["other"], row["overlap_mm"]) = (other.DeepClone(), both.Size); return row; }
        static bool Meets(PaperBox? both) => both is { Wide: > Hair, High: > Hair };

        // Two views are looked at with all the room for notes around them, a view over the stamp only with notes that are sure to be there, one over the edge of the sheet by itself.
        var views = ports.Where(p => !p.GetBoxOutline().IsEmpty).Select(p => (Port: p, Name: Called(p.ViewId), Drawn: new DrawnView(p, at))).ToList();
        var lists = tables.Select(t => (Name: Called(t.ScheduleId), Box: t.get_BoundingBox(sheet))).Where(t => t.Box is not null).Select(t => (t.Name, Box: new PaperBox((t.Box.Min, t.Box.Max)))).ToList();
        var there = views.Select(v => (v.Name, Whole: v.Drawn.Room, Noted: new PaperBox(SheetViewKind.Shown(v.Port, true)), Bare: new PaperBox(SheetViewKind.Shown(v.Port, false))))
            .Concat(lists.Select(t => (t.Name, Whole: t.Box, Noted: t.Box, Bare: t.Box))).ToList();
        for (int i = 0; i < there.Count; i++)
            for (int j = i + 1; j < there.Count; j++)
                if (there[i].Whole.With(there[j].Whole) is var both && Meets(both)) yield return Over(there[i].Name, there[j].Name, both);

        // A title is small, so it is held against what is really drawn under it.
        var heads = views.Select(v => (v.Port, Name: (JsonNode)new JsonObject { ["title_of"] = v.Name.DeepClone() }, Box: SheetTitle.Box(v.Port))).Where(h => h.Box is not null).Select(h => (h.Port, h.Name, Box: h.Box!.Value)).ToList();
        // A text on the sheet itself is small too, and often stands on purpose where a view is empty.
        heads.AddRange(new FilteredElementCollector(sheet.Document, sheet.Id).OfClass(typeof(TextNote)).Cast<TextNote>().Select(t => ((Viewport)null!, (JsonNode)new JsonObject { ["text"] = Lettering.Cut(t) }, Lettering.Box(sheet, t))));
        for (int i = 0; i < heads.Count; i++)
        {
            foreach (var view in views)
                if (view.Drawn.Under(heads[i].Box) is { } under && Meets(under)) yield return Over(heads[i].Name, view.Name, under);
            foreach (var other in lists.Concat(heads.Skip(i + 1).Select(h => (h.Name, h.Box))))
                if (heads[i].Box.With(other.Box) is var both && Meets(both)) yield return Over(heads[i].Name, other.Name, both);
        }

        if (there.Count == 0 || SheetKind.Block(sheet)?.get_BoundingBox(sheet) is not { } box) yield break;
        var paper = new PaperBox((box.Min, box.Max));
        foreach (var (name, beyond) in there.Select(v => (v.Name, v.Bare.Beyond(paper))).Concat(heads.Select(h => (h.Name, h.Box.Beyond(paper)))))
            if (beyond > Hair / 2) { var row = Row(name); row["beyond_sheet_mm"] = Math.Round(beyond, 1); yield return row; }
        foreach (var block in SheetKind.Blocks(sheet))
        {
            if (SheetFrame.Of(block, sheet, () => pictures.Of(sheet, block)) is not { } frame) continue;
            foreach (var (name, noted) in there.Select(v => (v.Name, v.Noted)).Concat(heads.Select(h => (h.Name, h.Box))))
                if (frame.Stamp(noted) is { } stamp) yield return Over(name, $"title block, {block.Symbol.FamilyName}", stamp);
            // Most of the room of a view may be empty, so one that seems to leave the frame is looked at.
            foreach (var (name, drawn) in views.Where(v => v.Drawn.Room.Beyond(frame.Field) > Hair).Select(v => (v.Name, v.Drawn.All)).Concat(lists.Select(t => (t.Name, (PaperBox?)t.Box))).Concat(heads.Select(h => (h.Name, (PaperBox?)h.Box))))
                if (drawn?.Beyond(frame.Field) is > Hair and var beyond && drawn.Value.Beyond(paper) <= Hair / 2) { var row = Row(name); row["beyond_frame_mm"] = Math.Round(beyond, 1); yield return row; }
        }
    }

    /// <summary>On each plan, by categories. Of linked files nothing is told: their elements are tagged from here only sometimes.</summary>
    static IEnumerable<JsonNode> Untagged(Work work, Args a, List<(ViewSheet Sheet, View View)> plans, Func<View, ElementId> owner, Titles titles)
    {
        var doc = work.Doc;
        var tagged = Every<IndependentTag>(doc).Select(t => (View: t.OwnerViewId, Of: t.GetTaggedLocalElementIds()))
            .Concat(new FilteredElementCollector(doc).OfClass(typeof(SpatialElementTag)).Cast<SpatialElementTag>().Select(t => (View: t.OwnerViewId, Of: (ISet<ElementId>)new HashSet<ElementId> { SpaceOf(t) }))).ToLookup(t => t.View, t => t.Of);
        var asked = a.Texts("tags").Select((name, i) => (work.Sorts.Find(name) ?? throw new Refusal("not_found", $"There is no category '{name}'", $"{a.Where("tags")}[{i}]")).Id).ToList();
        foreach (var (sheet, view) in plans)
        {
            var known = tagged[owner(view)].SelectMany(ids => ids).ToHashSet();
            var sorts = asked.Count > 0 ? asked : known.Select(doc.GetElement).Select(e => e?.Category?.Id).OfType<ElementId>().Append(new(BuiltInCategory.OST_Rooms)).Distinct().ToList();
            foreach (var sort in sorts)
            {
                var there = new FilteredElementCollector(doc, view.Id).OfCategoryId(sort).WhereElementIsNotElementType().Where(e => e is not FamilyInstance { SuperComponent: not null } && e is not SpatialElement { Area: 0 }).ToList();
                var left = there.Where(e => !known.Contains(e.Id)).ToList();
                if (left.Count == 0) continue;
                yield return new JsonObject
                {
                    ["sheet"] = titles.Of(sheet), ["view"] = titles.Of(view), ["category"] = Category.GetCategory(doc, sort)?.Name, ["without"] = left.Count, ["of"] = there.Count,
                    ["elements"] = new JsonArray(left.Take(10).Select(e => (JsonNode)(e is Room room ? $"{room.Number} {room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}" : work.NameOf(e))).ToArray()),
                };
            }
        }
    }

    static ElementId SpaceOf(SpatialElementTag tag) => tag switch
    {
        RoomTag t => t.TaggedLocalRoomId,
        SpaceTag t => t.Space?.Id,
        AreaTag t => t.Area?.Id,
        _ => null,
    } ?? ElementId.InvalidElementId;
}
