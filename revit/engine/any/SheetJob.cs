using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// One sheet by one description: its title block, the drawings, tables and texts on it, and where they lie. What the job has put on a sheet is
/// known by its note, so a repeat moves only what has changed and takes off what the description does not name any more.
/// </summary>
sealed class SheetJob : Job
{
    const string Purpose = "job.sheet";
    static readonly string[] Places = ["auto", "top-left", "top", "top-right", "left", "center", "right", "bottom-left", "bottom", "bottom-right"];

    public override string Name => "job.sheet";
    public override string Title => "A whole sheet from one description: title block, views, diagrams from data, tables, texts; finds the places itself, a repeat changes only what has changed";
    public override string Synonyms => "assemble sheet, lay out sheet, sheet in one command, sheet from data, place on sheet without overlaps, general notes, "
        + "sheet with diagram, sheet with schedule, compose sheet, sheet layout, sheet from json";

    static Field[] Thing =>
    [
        new("view", Kind.Text, "View by name. With draw it is a drafting view: if there is none, it is created") { Optional = true },
        new("draw", Kind.Group, "What to draw in this view from data, as in view.draw") { Optional = true, Item = DrawScheme.Body },
        SheetTitle.Type, SheetTitle.Asked,
        new("table", Kind.Text, "Or a table: schedule by name. With columns and rows it is a free table: if there is none, it is created") { Optional = true },
        .. ElementKind.Of("free_table").Fields.Where(f => f.Name is "columns" or "rows" or "merged").Select(f => f with { Optional = true }),
        new("part", Kind.Number, "Number of the part of a split schedule, from 1") { Optional = true, Whole = true, Min = 1 },
        new("text", Kind.Text, "Or text right on the sheet, lines separated by line breaks") { Optional = true },
        Field.Ref<TextNoteType>("text_type", "Text type for text and for a free table") with { Optional = true },
        Field.Mm("width_mm", "Width of the text box: longer text wraps", 1, 5000) with { Optional = true },
        new("place", Kind.Choice, "Where in the free area: auto places it itself, top to bottom and left to right; or at the named edge. If taken, it goes next to it") { Options = Places, Optional = true, Otherwise = "auto" },
        new("center_mm", Kind.Point, "Or exactly: the center on the sheet [x, y] from the sheet origin, mm") { Optional = true },
    ];

    public override Field[] Fields =>
    [
        new("number", Kind.Text, "Sheet number. If there is no such sheet, it is created"), new("name", Kind.Text, "Sheet name; may be omitted for an existing sheet") { Optional = true },
        .. ElementKind.Of("sheet").Fields.Where(f => f.Name is "title_block" or "values" or "collection").Select(f => f.Name == "title_block" ? f with { Optional = true, Title = "Format and title block: " + f.Title + "; not named: as on most sheets" } : f),
        new("contents", Kind.List, "Everything that is on the sheet, the important first. A repeat names everything: what is not in the list Archi removes if it placed it itself") { Optional = true, Item = Thing },
        Field.Mm("gap_mm", "Clearance between neighbors, to the frame and to the title block", 0, 200) with { Optional = true, Otherwise = 5 },
        DrawScheme.FileField("{\"number\": …, \"contents\": […]}"), OverHand,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args asked, List<string> also)
    {
        var (doc, a) = (work.Doc, DrawScheme.Opened(asked, Fields));
        var (over, items) = (a.Flag("over_hand_changes"), a.List("contents").Select(t => new Item(t)).ToList());
        var home = Look.Ref<SheetCollection>(work, a, "collection", ElementId.InvalidElementId) ?? ElementId.InvalidElementId;
        var values = new JsonObject(new[] { "number", "name", "title_block", "values", "collection" }.Where(a.Names).Select(f => KeyValuePair.Create(f, a.Json[f]?.DeepClone())));
        var sheet = SheetKind.Numbered(doc, a.Text("number"), home);
        JsonObject Leave(JsonObject step) { if (over) step["over_hand_changes"] = true; return step; }
        var fresh = sheet is null;
        if (sheet is null)
        {
            if (!a.Has("name")) throw new Refusal("bad_args", $"Sheet '{a.Text("number")}' does not exist yet: give name", a.Where("number"));
            if (!a.Has("title_block")) values["title_block"] = Usual(doc, home, a);
            var made = new JobStep("sheet.create", values);
            yield return made;
            sheet = (ViewSheet)doc.GetElement(made.Element);
        }
        else if (values.Count > 1 + (a.Names("collection") ? 1 : 0))
        {
            values.Remove("number");
            values.Remove("collection");
            values["id"] = sheet.UniqueId;
            yield return new("sheet.change", Leave(values));
        }

        // First everything is drawn and filled in: how much room it takes is seen only then.
        foreach (var i in items)
        {
            var outline = i.IsView && i.Named(work) is View was ? Outline(was) : default((double, double, double, double)?);
            if (i.Args.Group("draw") is { } draw)
            {
                var step = Leave(draw.Json.DeepClone().AsObject());
                step["view"] = i.Name;
                yield return new("view.draw", step);
            }
            else if (i.Args.Has("rows"))
            {
                var step = new JsonObject(new[] { "columns", "rows", "merged", "text_type" }.Where(i.Args.Has).Select(f => KeyValuePair.Create(f, i.Args.Json[f]?.DeepClone())));
                if (!step.ContainsKey("merged")) step["merged"] = new JsonArray();
                if (i.Named(work) is not { } table) { step["name"] = i.Name; yield return new("free_table.create", step); }
                else if (!over && work.IsOurs(table) && work.Look(table).ByHand is not null) also.Add($"Table '{i.Name}' was edited by hand: left as the person has it. To restore it from the description: over_hand_changes, when they allow it");
                else { step["id"] = table.UniqueId; yield return new("free_table.change", Leave(step)); }
            }
            if (!i.IsText) i.Of = i.Named(work) ?? throw new Refusal("not_found", $"{(i.IsView ? "View" : "Table")} '{i.Name}' is not in the model{Work.Like(i.Others(doc), i.Name)}. {(i.IsView ? "To draw it from data: draw" : "A free table: columns and rows")}", i.Args.Where(i.IsView ? "view" : "table"));
            i.Redrawn = outline is { } before && before != Outline((View)i.Of!);
        }

        var standing = On(sheet);
        foreach (var i in items.Where(i => !i.IsText)) i.Stands = standing.FirstOrDefault(e => i.Is(e) && items.All(o => o.Stands?.Id != e.Id));
        var notes = standing.OfType<TextNote>().Where(Own).ToList();
        foreach (var same in new[] { true, false })
            foreach (var i in items.Where(i => i.IsText && i.Stands is null))
                if (notes.FirstOrDefault(n => !same || Item.Plain(n.Text) == Item.Plain(i.Name)) is { } note) { i.Stands = note; notes.Remove(note); }

        bool Touched(Element e) => !over && (!work.IsOurs(e) || work.Look(e).ByHand is not null);
        var (removed, held) = (new JsonArray(), new List<string>());
        foreach (var e in standing.Where(e => Own(e) && items.All(i => i.Stands?.Id != e.Id)).ToList())
        {
            var words = What(e);
            if (Touched(e)) { held.Add($"{words}: no longer in the description"); continue; }
            yield return new("element.delete", Leave(new() { ["id"] = e.UniqueId }));
            removed.Add((JsonNode)words);
        }
        foreach (var i in items.Where(i => i.Stands is not null && Touched(i.Stands))) { i.Held = true; held.Add(What(i.Stands!)); }
        if (held.Count > 0) also.Add($"Placed or moved by hand, left as the person has it: {string.Join("; ", held)}. To place as described: over_hand_changes, when they allow it");

        var room = new Room(work, sheet, a, items);
        room.Lay(items);
        var (count, told) = ((Made: 0, Moved: 0, Untouched: 0), new JsonArray());
        foreach (var i in items)
        {
            var how = "untouched";
            if (!i.Held)
            {
                var (at, step) = (Draw.Array(Math.Round(i.At.X, 1), Math.Round(i.At.Y, 1)), new JsonObject());
                var moves = i.Stands is null || Math.Abs(i.Was.X - i.At.X) > 0.1 || Math.Abs(i.Was.Y - i.At.Y) > 0.1;
                var other = i.Stands is not null && (Note.Purpose(i.Stands) != i.Told || i.Redrawn && i.Args.Has("title"));
                if (i.IsText) foreach (var (field, name) in new[] { ("text", "text"), ("text_type", "type"), ("width_mm", "width_mm") }) { if (i.Args.Has(field)) step[name] = i.Args.Json[field]!.DeepClone(); }
                else foreach (var field in i.IsView ? new[] { "type", "title" } : ["part"]) if (i.Args.Has(field)) step[field] = i.Args.Json[field]!.DeepClone();
                var place = i.IsView ? "center_mm" : i.IsText ? "position_mm" : "at_mm";
                if (moves) step[place] = at;
                if (i.Stands is null)
                {
                    step[i.IsText ? "view" : "sheet"] = sheet.UniqueId;
                    if (!i.IsText) step[i.IsView ? "view" : "schedule"] = i.Of!.UniqueId;
                    var made = new JobStep(i.Kind + ".create", step);
                    yield return made;
                    (i.Stands, how) = (doc.GetElement(made.Element), "made");
                    count.Made++;
                }
                else if (moves || other)
                {
                    step["id"] = i.Stands.UniqueId;
                    step.Remove("part");
                    var changed = new JobStep(i.Kind + ".change", Leave(step));
                    yield return changed;
                    (i.Stands, how) = (doc.GetElement(changed.Element), moves ? "moved" : "changed");
                    count.Moved++;
                }
                else count.Untouched++;
            }
            told.Add((JsonNode)new JsonObject { ["what"] = i.Short, ["how"] = i.Held ? "left_by_hand" : how, ["box_mm"] = Draw.Array(new[] { i.Box.X1, i.Box.Y1, i.Box.X2, i.Box.Y2 }.Select(x => Math.Round(x, 1)).ToArray()) });
        }
        if (items.Where(i => !i.Held && Note.Purpose(i.Stands!) != i.Told).ToList() is { Count: > 0 } unnoted)
            work.Transact.Do<object?>("Archi: what was placed by the sheet description", a.At, () => { foreach (var i in unnoted) Note.Give(i.Stands!, i.Told); return null; });

        yield return new("check.sheets", new() { ["sheets"] = new JsonArray(sheet.UniqueId) });
        yield return new(new JsonObject
        {
            ["sheet"] = Work.FullName(sheet), ["new_sheet"] = fresh, ["made"] = count.Made, ["changed"] = count.Moved, ["untouched"] = count.Untouched, ["removed"] = removed,
            ["field_mm"] = Draw.Array(new[] { room.Field.X1, room.Field.Y1, room.Field.X2, room.Field.Y2 }.Select(x => Math.Round(x, 1)).ToArray()), ["placed"] = told,
        });
    }

    static bool Own(Element e) => Note.Purpose(e)?.StartsWith(Purpose + " ") == true;

    static List<Element> On(ViewSheet sheet) => sheet.GetAllViewports().Select(sheet.Document.GetElement)
        .Concat(new FilteredElementCollector(sheet.Document, sheet.Id).WherePasses(new ElementMulticlassFilter([typeof(ScheduleSheetInstance), typeof(TextNote)]))
            .Where(e => e is not ScheduleSheetInstance { IsTitleblockRevisionSchedule: true })).ToList();

    static string What(Element e) => e switch
    {
        Viewport v => $"view '{e.Document.GetElement(v.ViewId)?.Name}'", ScheduleSheetInstance t => $"table '{e.Document.GetElement(t.ScheduleId)?.Name}'",
        TextNote t => $"text '{Item.Cut(t.Text)}'", _ => e.Name,
    };

    static (double, double, double, double) Outline(View v) => v.Outline is { } o ? (Math.Round(o.Min.U, 5), Math.Round(o.Min.V, 5), Math.Round(o.Max.U, 5), Math.Round(o.Max.V, 5)) : default;

    /// <summary>The title block that most sheets of the project have, or the only one there is.</summary>
    static string Usual(Document doc, ElementId home, Args a)
    {
        var used = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).Select(s => (Home: s.SheetCollectionId == home, Block: SheetKind.Block(s))).Where(s => s.Block is not null).ToList();
        if (used.GroupBy(s => s.Block!.GetTypeId()).OrderByDescending(g => g.Count(s => s.Home)).ThenByDescending(g => g.Count()).FirstOrDefault() is { } most) return doc.GetElement(most.Key).UniqueId;
        var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().ToList();
        return all is [var only] ? only.UniqueId : throw new Refusal("bad_args", all.Count == 0 ? "There are no title blocks in the file: family.load loads a sheet format with a title block"
            : $"There are no sheets yet, nothing to take the format from: name title_block. Available: {string.Join("; ", all.Take(12).Select(Work.FullName))}", a.Where("title_block"));
    }

    /// <summary>One thing of the description.</summary>
    sealed class Item
    {
        public readonly Args Args;
        public readonly bool IsView, IsText;
        /// <summary>The name of the view or the table, or the text itself.</summary>
        public readonly string Name;
        public readonly string Place;
        public Element? Of, Stands;
        public bool Held, Redrawn;
        /// <summary>What it takes on paper around the point it is placed by.</summary>
        public Extent Size;
        public (double X, double Y) Was, At;
        public PaperBox Box => Size.At(At);

        public Item(Args a)
        {
            var named = new[] { "view", "table", "text" }.Where(a.Has).ToList();
            if (named.Count != 1) throw new Refusal("bad_args", "Name exactly one of: view, table or text", a.At);
            (Args, IsView, IsText, Name, Place) = (a, named[0] == "view", named[0] == "text", a.Text(named[0]), a.TextOr("place") ?? "auto");
            void Only(bool so, string what, params string[] fields)
            {
                if (!so && fields.FirstOrDefault(a.Has) is { } odd) throw new Refusal("bad_args", $"'{odd}' is only for {what}", a.Where(odd));
            }
            Only(IsView, "a view (view)", "draw", "title", "type");
            Only(named[0] == "table", "a table (table)", "columns", "rows", "merged", "part");
            Only(IsText, "a text (text)", "width_mm");
            Only(IsText || a.Has("rows"), "a text and a free table", "text_type");
            if (a.Has("columns") != a.Has("rows")) throw new Refusal("bad_args", "A free table is described by both together: columns and rows", a.At);
        }

        public string Kind => IsView ? "sheet_view" : IsText ? "text_note" : "sheet_table";
        public string Short => IsText ? Cut(Name) : Name;
        /// <summary>What was asked about its place and look: a thing that stands as it was asked for is not placed again.</summary>
        public string Told => $"{Purpose} {DrawScheme.Short(string.Join("|", new[] { "type", "title", "part", "text", "text_type", "width_mm", "place", "center_mm" }.Select(f => Args.Json[f]?.ToJsonString() ?? "")))}";
        public Element? Named(Work work) => IsText ? null : IsView ? work.Find(Name, typeof(View), v => v is View { IsTemplate: false } and not ViewSchedule and not ViewSheet, Args.Where("view")) : work.Find(Name, typeof(ViewSchedule), v => v is ViewSchedule { IsTemplate: false }, Args.Where("table"));
        public IEnumerable<string> Others(Document doc) => new FilteredElementCollector(doc).OfClass(IsView ? typeof(View) : typeof(ViewSchedule)).Cast<View>().Where(v => !v.IsTemplate && v is not ViewSheet).Select(v => v.Name);
        public bool Is(Element e) => e is Viewport v ? IsView && v.ViewId == Of!.Id : e is ScheduleSheetInstance t && !IsView && t.ScheduleId == Of!.Id && t.SegmentIndex == Args.Whole("part", 0) - 1;

        public static string Plain(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        public static string Cut(string text) => Plain(text).Split('\n')[0] is var line && line.Length > 40 ? line[..40] + "…" : line;
    }

    /// <summary>How far a thing goes from the point it is placed by to each side, mm.</summary>
    readonly record struct Extent(double Left, double Right, double Down, double Up)
    {
        public Extent(PaperBox box, (double X, double Y) at) : this(at.X - box.X1, box.X2 - at.X, at.Y - box.Y1, box.Y2 - at.Y) { }
        public double Wide => Left + Right;
        public double High => Down + Up;
        public PaperBox At((double X, double Y) p) => new(p.X - Left, p.Y - Down, p.X + Right, p.Y + Up);
    }

    /// <summary>The room of a sheet and the things in it.</summary>
    sealed class Room
    {
        /// <summary>What meets by less than this only touches, mm.</summary>
        const double Hair = 0.3;
        readonly Args asked;
        readonly double gap;
        readonly SheetFrame? frame;
        readonly PaperBox? stamp;
        /// <summary>What lies on the sheet besides the description.</summary>
        readonly List<PaperBox> alien = [];
        public PaperBox Field { get; }

        public Room(Work work, ViewSheet sheet, Args a, List<Item> items)
        {
            (asked, gap) = (a, a.Number("gap_mm"));
            var block = SheetKind.Block(sheet);
            if (block?.get_BoundingBox(sheet) is not { } box) throw new Refusal("bad_args", $"Sheet {sheet.SheetNumber} has no title block with dimensions: name title_block", a.Where("title_block"));
            var paper = new PaperBox((box.Min, box.Max));
            frame = SheetFrame.Of(block, sheet, () => StampPicture.Try(work, block, a.At));
            var inner = frame?.Field ?? new(paper.X1 + Layout.Margins[0], paper.Y1 + Layout.Margins[1], paper.X2 - Layout.Margins[2], paper.Y2 - Layout.Margins[3]);
            stamp = frame?.Stamp(inner);
            Field = new(inner.X1 + gap, inner.Y1 + gap, inner.X2 - gap, inner.Y2 - gap);
            foreach (var other in SheetKind.Blocks(sheet).Skip(1)) if (other.get_BoundingBox(sheet) is { } its) alien.Add(new((its.Min, its.Max)));
            work.Transact.Look<object?>("Archi: how much room it takes", a.At, () => Measure(work, sheet, items), () => null);
        }

        void Measure(Work work, ViewSheet sheet, List<Item> items)
        {
            var doc = work.Doc;
            var taken = items.Where(i => i.Stands is not null).Select(i => i.Stands!.Id).ToHashSet();
            var others = new FilteredElementCollector(doc, sheet.Id).WhereElementIsNotElementType().Where(e => !taken.Contains(e.Id) && e is TextNote or CurveElement or ImageInstance or ImportInstance or FilledRegion or ScheduleSheetInstance { IsTitleblockRevisionSchedule: false }
                || e is FamilyInstance && e.Category?.BuiltInCategory != BuiltInCategory.OST_TitleBlocks).Where(e => !taken.Contains(e.Id)).ToList();
            alien.AddRange(others.Select(e => e.get_BoundingBox(sheet)).Where(b => b is not null).Select(b => new PaperBox((b.Min, b.Max))));
            alien.AddRange(sheet.GetAllViewports().Where(id => !taken.Contains(id)).Select(doc.GetElement).Cast<Viewport>().Where(p => !p.GetBoxOutline().IsEmpty).Select(p => Whole(p, null)));

            var put = new List<(Item Of, Element Made)>();
            foreach (var i in items)
                if (i.Stands is { } stands && (!i.IsText || i.Held)) put.Add((i, stands));
                else if (i.IsText)
                {
                    using var options = new TextNoteOptions(i.Args.Has("text_type") ? work.Get<TextNoteType>(i.Args, "text_type").Id : doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType));
                    put.Add((i, i.Args.Has("width_mm") ? TextNote.Create(doc, sheet.Id, XYZ.Zero, i.Args.Number("width_mm").Ft(), i.Name, options) : TextNote.Create(doc, sheet.Id, XYZ.Zero, i.Name, options)));
                }
                else if (!i.IsView) put.Add((i, ScheduleSheetInstance.Create(doc, sheet.Id, i.Of!.Id, XYZ.Zero, i.Args.Whole("part", 0) - 1)));
                else if (Viewport.CanAddViewToSheet(doc, sheet.Id, i.Of!.Id) && Viewport.Create(doc, sheet.Id, i.Of.Id, XYZ.Zero) is { } port) put.Add((i, port));
                else throw new Refusal("revit_refused", Layout.SheetOf(doc, i.Of.Id) is { } there && there.Id != sheet.Id
                    ? $"View '{i.Name}' is already on sheet {there.SheetNumber}, and Revit places a view on sheets only once. Remove it from there or take a copy of the view" : $"View '{i.Name}' cannot be placed on the sheet: it has nothing to show", i.Args.Where("view"));
            foreach (var (i, made) in put.Where(p => p.Of is { IsView: true, Held: false }))
            {
                if (i.Args.Has("type")) made.ChangeTypeId(work.Get<ElementType>(i.Args, "type").Id);
                if (i.Args.Group("title") is { } title && title.AnyNew("text", "line_mm")) { doc.Regenerate(); SheetTitle.Write((Viewport)made, title.With(new JsonObject(title.Json.Where(f => f.Key is "text" or "line_mm").Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))))); }
            }
            doc.Regenerate();
            foreach (var (i, made) in put)
            {
                var (box, at) = made switch
                {
                    Viewport p => (Whole(p, i.Held ? null : i.Args.Group("title")), SheetViewKind.Centre(p)),
                    ScheduleSheetInstance t => (made.get_BoundingBox(sheet) is { } b ? new PaperBox((b.Min, b.Max)) : default, t.Point),
                    TextNote n => (new PaperBox(n.Coord.X.Mm(), n.Coord.Y.Mm() - n.Height.Mm(), n.Coord.X.Mm() + n.Width.Mm(), n.Coord.Y.Mm()), n.Coord), _ => throw new InvalidOperationException(made.Name),
                };
                i.At = (at.X.Mm(), at.Y.Mm());
                i.Size = new(box, i.At);
                if (i.IsText && i.Stands is TextNote now) i.At = (now.Coord.X.Mm(), now.Coord.Y.Mm());
                i.Was = i.At;
            }
        }

        /// <summary>A view with all the room for its notes and with its title, where that is asked to be.</summary>
        static PaperBox Whole(Viewport port, Args? title)
        {
            var box = new PaperBox(SheetViewKind.Shown(port, null));
            if (SheetTitle.Box(port) is not { } its || title?.Has("center_mm") == true) return box;
            if (title?.TextOr("place") is { } place)
            {
                var off = title.Has("gap_mm") ? title.Number("gap_mm") : SheetTitle.Usual;
                its = its.By((box.X1 + box.X2 - its.X1 - its.X2) / 2, place == "above" ? box.Y2 + off - its.Y1 : box.Y1 - off - its.Y2);
            }
            return new(Math.Min(box.X1, its.X1), Math.Min(box.Y1, its.Y1), Math.Max(box.X2, its.X2), Math.Max(box.Y2, its.Y2));
        }

        static bool Meet(PaperBox a, PaperBox b) => a.With(b) is { Wide: > Hair, High: > Hair };
        PaperBox Grown(PaperBox b) => new(b.X1 - gap, b.Y1 - gap, b.X2 + gap, b.Y2 + gap);
        bool Stamped(PaperBox b) => stamp is { } s && Meet(s, b) && frame!.Stamp(b) is not null;
        bool Free(PaperBox b, List<PaperBox> there) => b.Beyond(Field) <= Hair && Grown(b) is var wide && !there.Any(o => Meet(o, wide)) && !Stamped(wide);

        /// <summary>Things are laid as they were asked for. What stands well already stays, unless the rest finds no room then.</summary>
        public void Lay(List<Item> items)
        {
            foreach (var i in items.Where(i => i.Args.Has("center_mm") && !i.Held))
            {
                var (x, y) = i.Args.Point("center_mm");
                // The middle of a view is that of its crop, as everywhere else.
                i.At = i.IsView ? (x, y) : (x + (i.Size.Left - i.Size.Right) / 2, y + (i.Size.Down - i.Size.Up) / 2);
            }
            var there = alien.Concat(items.Where(i => i.Held || i.Args.Has("center_mm")).Select(i => i.Box)).ToList();
            var loose = items.Where(i => !i.Held && !i.Args.Has("center_mm")).ToList();
            if (loose.Count == 0) return;
            if (loose.FirstOrDefault(i => i.Size.Wide > Field.Wide + Hair || i.Size.High > Field.High + Hair) is { } big) throw NoRoom(big, there, "larger than the free area of the sheet");
            var order = loose.OrderBy(i => i.Place == "auto").ToList();
            Item? lacks = null;
            foreach (var (keep, all) in new[] { (true, order), (false, order), (false, loose.OrderByDescending(i => i.Size.Wide * i.Size.High).ToList()) })
                if ((lacks = Try(all, keep, [.. there])) is null) return;
            throw NoRoom(lacks!, there, "no room was found");
        }

        /// <summary>Gives the thing that has found no room, or null.</summary>
        Item? Try(List<Item> all, bool keep, List<PaperBox> there)
        {
            var (laid, placed) = (there.ToList(), new List<Item>());
            var stay = all.Where(i => keep && i.Stands is not null && (i.Place == "auto" || Note.Purpose(i.Stands) == i.Told)).ToList();
            foreach (var i in stay)
                if (Free(i.Size.At(i.Was), laid)) { i.At = i.Was; laid.Add(i.Box); placed.Add(i); }
            var alone = laid.Count == 0 && all.Count == 1;
            foreach (var i in all.Where(i => !placed.Contains(i)))
            {
                if (Find(i, laid, alone) is not { } box) return i;
                i.At = (box.X1 + i.Size.Left, box.Y1 + i.Size.Down);
                laid.Add(i.Box);
            }
            var auto = all.Where(i => i.Place == "auto").ToList();
            if (placed.Count > 0 || auto.Count == 0 || alone) return null;
            // What stood itself up from the corner goes together into the middle of the room that is left.
            var still = there.Concat(all.Except(auto).Select(i => i.Box)).ToList();
            foreach (var (x, y) in new[] { ((Field.X2 - auto.Max(i => i.Box.X2)) / 2, 0.0), (0.0, (Field.Y1 - auto.Min(i => i.Box.Y1)) / 2) })
                if (auto.All(i => Free(i.Box.By(x, y), still))) foreach (var i in auto) i.At = (i.At.X + x, i.At.Y + y);
            return null;
        }

        PaperBox? Find(Item i, List<PaperBox> laid, bool alone)
        {
            var (w, h, about) = (i.Size.Wide, i.Size.High, stamp is { } s ? laid.Append(s).ToList() : laid);
            double Along(double from, double to, double size, string low, string high) => i.Place.Contains(low) ? from : i.Place.Contains(high) ? to - size : (from + to - size) / 2;
            var best = (X: Along(Field.X1, Field.X2, w, "left", "right"), Y: Along(Field.Y1, Field.Y2, h, "bottom", "top"));
            if (alone && i.Place == "auto" && (frame?.Free ?? Field) is var free) best = ((free.X1 + free.X2 - w) / 2, (free.Y1 + free.Y2 - h) / 2);
            var xs = about.SelectMany(o => new[] { o.X2 + gap, o.X1 - gap - w, o.X1, o.X2 - w }).Concat([best.X, Field.X1, Field.X2 - w]).Distinct();
            var ys = about.SelectMany(o => new[] { o.Y2 + gap, o.Y1 - gap - h, o.Y1, o.Y2 - h }).Concat([best.Y, Field.Y1, Field.Y2 - h]).Distinct().ToList();
            var all = xs.SelectMany(x => ys.Select(y => new PaperBox(x, y, x + w, y + h)));
            all = i.Place == "auto" && !alone ? all.OrderByDescending(b => Math.Round(b.Y2, 1)).ThenBy(b => b.X1) : all.OrderBy(b => Math.Pow(b.X1 - best.X, 2) + Math.Pow(b.Y1 - best.Y, 2));
            return all.Select(b => (PaperBox?)b).FirstOrDefault(b => Free(b!.Value, laid));
        }

        Refusal NoRoom(Item i, List<PaperBox> there, string why) => new("bad_args",
            $"'{i.Short}' {i.Size.Wide:0} × {i.Size.High:0} mm – {why}: the sheet area is {Field.Wide:0} × {Field.High:0} mm{(stamp is { } s ? $", of it the title block {s.Wide:0} × {s.High:0}" : "")}{(there.Count > 0 ? $", places already taken: {there.Count}" : "")}. "
            + (i.IsView ? "Take a larger sheet format (title_block), a smaller scale or crop the view" : i.IsText ? "Take a larger sheet format (title_block) or set width_mm for the text" : "Take a larger sheet format (title_block) or split the table into parts (schedule.change parts) and place them one at a time (part)")
            + ", move some to another sheet or reduce gap_mm", i.Args.At);
    }
}
