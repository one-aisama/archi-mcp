using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class SheetKind : ElementKind
{
    public override string Name => "sheet";
    public override string Group => "sheets";
    public override string Title => "sheet with a title block";
    public override string Synonyms => "sheet size, title block, frame with title block, cover sheet, title block fields, new sheet, A1 sheet, A3 sheet, sheet border, "
        + "drawing sheet, name in title block, set cover, sheet number, sheet name, border";
    public override bool Is(Element e) => e is ViewSheet { IsPlaceholder: false };
    public override Field[] Fields =>
    [
        new("number", Kind.Text, "Sheet number"), new("name", Kind.Text, "Sheet name"),
        Field.Ref<FamilySymbol>("title_block", "Title block type", t => t.Category?.BuiltInCategory == BuiltInCategory.OST_TitleBlocks),
        new("values", Kind.List, "Fields of the title block or the sheet")
        {
            Optional = true, Key = "field", Of = "title_block",
            Item =
            [
                new("field", Kind.Text, "Field name, as in Revit"),
                new("value", Kind.Text, "Value: text; for dimensions and other quantities a number, 12.5; 'Yes' or 'No'; null: clear") { None = true, OrNumber = true, Alike = Alike },
                new("unit", Kind.Text, "Unit of the number. Reading reports it, no need to write it: lengths are always in mm, areas in m2") { Optional = true },
            ],
        },
        Field.Ref<SheetCollection>("collection", "Volume of the drawing set: a sheet collection with its own numbering inside; null: outside volumes") with { Optional = true, None = true },
        new("revisions", Kind.List, "Revisions entered on the sheet without a cloud on it. All are named; those whose clouds are visible on the sheet Revit adds itself")
        {
            Optional = true, Item = [Field.Ref<Revision>("revision", "Revision")],
        },
    ];

    public override bool KnownByItself => true;
    public override string KnownBy => "number";
    public override Type GoesByName => typeof(ViewSheet);
    public override Element? Twin(Work work, Args asked) => Numbered(work.Doc, asked.Text("number"), Home(work, asked));

    public override Element Create(Work work, Args a)
    {
        var type = TitleBlock(work, a);
        Free(work, a, null);
        var sheet = ViewSheet.Create(work.Doc, type.Id);
        if (a.Has("collection")) sheet.SheetCollectionId = Home(work, a);
        work.Doc.Regenerate();
        Change(work, sheet, a);
        return sheet;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var sheet = (ViewSheet)e;
        if (Home(work, a) is var home && home != sheet.SheetCollectionId)
        {
            Free(work, a, sheet.Id);
            // The present number may be taken there, so the sheet goes under one that nobody has.
            if (a.New("number")) sheet.SheetNumber = Guid.NewGuid().ToString("N");
            sheet.SheetCollectionId = home;
            sheet.SheetNumber = a.Text("number");
        }
        else if (a.New("number")) { Free(work, a, sheet.Id); sheet.SheetNumber = a.Text("number"); }
        if (a.New("revisions") || !a.ForNew && a.Named("revisions")) Revisions(work, sheet, a);
        // Unlike other names, the name of a sheet may have any signs in it.
        if (a.New("name")) sheet.Name = a.Text("name");
        if (!a.AnyNew("title_block", "values")) return true;
        if (a.New("title_block") && TitleBlock(work, a) is var type)
        {
            var (block, corner) = (Block(sheet), XYZ.Zero);
            if (block is null) block = work.Doc.Create.NewFamilyInstance(XYZ.Zero, type, sheet);
            else if (block.GetTypeId() != type.Id)
            {
                corner = block.get_BoundingBox(sheet)?.Min ?? corner;
                block.ChangeTypeId(type.Id);
            }
            Lay(sheet, block, corner);
        }
        work.Doc.Regenerate();
        if (a.New("values"))
            foreach (var v in a.List("values")) Write(sheet, v);
        return true;
    }

    public override JsonObject Read(Work work, Element e)
    {
        var sheet = (ViewSheet)e;
        var block = Block(sheet);
        return new()
        {
            ["number"] = sheet.SheetNumber, ["name"] = sheet.Name,
            ["title_block"] = block is null ? null : work.Doc.GetElement(block.GetTypeId()).UniqueId, ["collection"] = Look.Uid(work, sheet.SheetCollectionId),
            ["revisions"] = new JsonArray(Ordered(work.Doc, sheet.GetAdditionalRevisionIds()).Select(i => (JsonNode)new JsonObject { ["revision"] = Look.Uid(work, i) }).ToArray()),
            ["values"] = new JsonArray(Settable(sheet).Select(p =>
            {
                var row = new JsonObject { ["field"] = p.Definition.Name, ["value"] = Value(p) };
                if (Measure.Unit(p) is { Length: > 0 } unit) row["unit"] = unit;
                return (JsonNode)row;
            }).ToArray()),
        };
    }

    /// <summary>The title block, and the table of revisions that Revit makes for a title block which has one.</summary>
    public override bool Owns(Element sheet, Element part) => part.OwnerViewId == sheet.Id && part.Category?.BuiltInCategory == BuiltInCategory.OST_TitleBlocks || Remade(sheet).Contains(part.Id);
    /// <summary>Another title block comes with a table of its own, or without one.</summary>
    public override ICollection<ElementId> Remade(Element sheet) => new FilteredElementCollector(sheet.Document, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
        .Where(t => t.IsTitleblockRevisionSchedule).SelectMany(t => new[] { t.Id, t.ScheduleId }).ToList();

    static FamilySymbol TitleBlock(Work work, Args a)
    {
        var type = work.Get<FamilySymbol>(a, "title_block");
        if (!type.IsActive) type.Activate();
        return type;
    }

    /// <summary>
    /// Places on a sheet are counted from the lower left corner of the paper. Some families of title blocks have their zero elsewhere, say at the
    /// stamp, and Revit puts that zero into the zero of the sheet. A sign that sticks out of the paper a little does not count.
    /// </summary>
    static void Lay(ViewSheet sheet, FamilyInstance block, XYZ corner)
    {
        sheet.Document.Regenerate();
        if (block.get_BoundingBox(sheet) is not { } box || new XYZ(corner.X - box.Min.X, corner.Y - box.Min.Y, 0) is var off && off.GetLength() < 10.0.Ft()) return;
        ElementTransformUtils.MoveElement(sheet.Document, block.Id, off);
    }

    static ElementId Home(Work work, Args a) => Look.Ref<SheetCollection>(work, a, "collection", ElementId.InvalidElementId) ?? ElementId.InvalidElementId;

    /// <summary>Numbers are kept apart within one volume only.</summary>
    public static ViewSheet? Numbered(Document doc, string number, ElementId home) =>
        new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().FirstOrDefault(s => s.SheetNumber == number && s.SheetCollectionId == home);

    static void Free(Work work, Args a, ElementId? self)
    {
        if (Numbered(work.Doc, a.Text("number"), Home(work, a)) is { } other && other.Id != self)
            throw new Refusal("exists_different", $"A sheet with number '{a.Text("number")}' already exists{(a.Has("collection") ? " in this volume" : "")}", a.Where("number"));
    }

    static IEnumerable<ElementId> Ordered(Document doc, ICollection<ElementId> some) => Revision.GetAllRevisionIds(doc).Where(some.Contains);

    static void Revisions(Work work, ViewSheet sheet, Args a)
    {
        var asked = a.List("revisions").Select(r => work.Get<Revision>(r, "revision").Id).ToHashSet();
        if (!asked.SetEquals(sheet.GetAdditionalRevisionIds())) sheet.SetAdditionalRevisionIds(asked);
        // They stand in the order of the project, whatever order they are named in.
        a.Yield("revisions", new JsonArray(Ordered(work.Doc, asked).Select(i => (JsonNode)new JsonObject { ["revision"] = Look.Uid(work, i) }).ToArray()));
    }

    /// <summary>All revisions that the title block shows, with their numbers on this sheet.</summary>
    public override void Tell(Work work, Element e, JsonObject values)
    {
        var sheet = (ViewSheet)e;
        if (sheet.GetAllRevisionIds() is { Count: > 0 } all)
            values["shown_revisions"] = new JsonArray(all.Select(i => (JsonNode)new JsonObject { ["revision"] = Look.Uid(work, i), ["number"] = sheet.GetRevisionNumberOnSheet(i), ["description"] = ((Revision)work.Doc.GetElement(i)).Description }).ToArray());
    }

    /// <summary>The title block that is the sheet itself. An extra stamp or a list of approvals beside it is one too for Revit, but smaller.</summary>
    public static FamilyInstance? Block(ViewSheet sheet) => Blocks(sheet).FirstOrDefault();
    public static List<FamilyInstance> Blocks(ViewSheet sheet)
    {
        var all = new FilteredElementCollector(sheet.Document, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().OrderBy(b => b.Id.Value).ToList();
        return all.Count < 2 ? all : all.OrderByDescending(b => b.get_BoundingBox(sheet) is { } box ? Math.Round((box.Max.X - box.Min.X) * (box.Max.Y - box.Min.Y), 6) : 0).ToList();
    }

    /// <summary>Fields that can be filled, one under each name: of the title block first, then of the others on the sheet, then of the sheet.</summary>
    public static IEnumerable<Parameter> Settable(ViewSheet sheet) => Settable(sheet, Blocks(sheet));
    public static IEnumerable<Parameter> Settable(ViewSheet sheet, IEnumerable<FamilyInstance> blocks) => blocks.Append<Element>(sheet)
        .SelectMany(o => o.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && p.StorageType is StorageType.String or StorageType.Double or StorageType.Integer && !Own.Contains(p.Id)).OrderBy(p => p.Id.Value))
        .DistinctBy(p => p.Definition.Name).OrderBy(p => p.Definition.Name, StringComparer.Ordinal);

    /// <summary>The texts written on the sheet, as they may be asked for on another one.</summary>
    public static JsonArray Written(ViewSheet sheet) => new(Settable(sheet).Where(p => p.StorageType == StorageType.String && p.AsString() is { Length: > 0 })
        .Select(p => (JsonNode)new JsonObject { ["field"] = p.Definition.Name, ["value"] = p.AsString() }).ToArray());

    /// <summary>What has its own field in the command.</summary>
    static readonly ElementId[] Own = [new(BuiltInParameter.SHEET_NUMBER), new(BuiltInParameter.SHEET_NAME)];

    /// <summary>A text, a number in the unit it is told in, or a word that Revit has for it, such as yes and no. What Revit shows of a number is rounded.</summary>
    static JsonNode? Value(Parameter p) => p.StorageType == StorageType.String ? p.AsString() is { Length: > 0 } text ? text : null
        : Measure.Read(p) is { Is: double or int } number ? number.Json : p.HasValue && p.AsValueString() is { Length: > 0 } word ? word : null;

    static double? Number(string text) => TableFile.Number(text) is { } n && double.IsFinite(n) ? n : null;
    static bool Alike(Work work, string asked, JsonNode got) => got.GetValueKind() == System.Text.Json.JsonValueKind.Number && Number(asked) is { } a && Math.Abs(a - got.GetValue<double>()) <= 1e-4 + 1e-6 * Math.Abs(a);

    static void Write(ViewSheet sheet, Args v)
    {
        var name = v.Text("field");
        var all = Settable(sheet).ToList();
        if (all.FirstOrDefault(p => p.Definition.Name == name) is not { } p)
        {
            var elsewhere = Blocks(sheet).Append<Element>(sheet).Append(sheet.Document.ProjectInformation).SelectMany(o => o.GetParameters(name)).FirstOrDefault();
            throw elsewhere switch
            {
                null => new Refusal("not_found", $"There is no field '{name}'. There are: {string.Join(", ", all.Select(x => x.Definition.Name))}", v.Where("field")),
                { Element: ProjectInfo } => new Refusal("bad_args", $"Field '{name}' is common to the whole project, not to one sheet", v.Where("field")),
                _ => new Refusal("bad_args", $"Revit fills field '{name}' itself", v.Where("field")),
            };
        }
        var (value, unit) = (v.Json["value"]?.ToString().Trim() ?? "", Measure.Unit(p));
        if ((Value(p)?.ToString().Trim() ?? "") == value) return;
        Refusal Wrong(string need) => new("bad_args", $"Field '{name}' does not accept the value '{value}': needed: {need}", v.Where("value"));
        if (v.Has("unit") && v.Text("unit") != unit) throw new Refusal("bad_unit", unit.Length > 0 ? $"Field '{name}' is written in {unit}" : $"Field '{name}' has no unit", v.Where("unit"));
        var taken = p.StorageType switch
        {
            StorageType.String => p.Set(value),
            StorageType.Double when Measure.LabelOf(p.Definition.GetDataType()) is not null => p.Set(Measure.In(p.Definition.GetDataType(), Number(value) ?? throw Wrong($"a number{(unit.Length > 0 ? $", in {unit}" : "")}, for example 12.5"))),
            StorageType.Integer when Measure.IsYesNo(p) => value.ToLowerInvariant() is "yes" or "true" or "1" ? p.Set(1) : value.ToLowerInvariant() is "no" or "false" or "0" ? p.Set(0) : throw Wrong("'Yes' or 'No'"),
            StorageType.Integer => Number(value) is { } n && n % 1 == 0 && Math.Abs(n) < int.MaxValue ? p.Set((int)n) : p.SetValueString(value),
            _ => p.SetValueString(value),
        };
        if (!taken) throw Wrong("the way Revit itself writes it");
        // Yes and no are said in the words of this Revit.
        if (p.StorageType == StorageType.Integer && Measure.IsYesNo(p)) v.Yield("value", Value(p));
    }
}

sealed class SheetViewKind : ElementKind
{
    public override string Name => "sheet_view";
    public override string Group => "sheets";
    public override string Title => "view on a sheet";
    public override string Synonyms => "put the plan on a sheet, "
        + "put a view on a sheet, put a plan on a sheet, viewport, place view on sheet, position view on sheet, align view on sheet, "
        + "move view on sheet, center view on sheet, put plan on sheet, view name on sheet, title above the drawing, view title";
    public override bool Is(Element e) => e is Viewport;
    public override Field[] Fields =>
    [
        Field.Ref<ViewSheet>("sheet", "Sheet") with { Moves = true }, Field.Ref<View>("view", "View", v => v is View { IsTemplate: false } and not ViewSheet),
        new("center_mm", Kind.Point, "View center on the sheet [x, y] from the sheet origin, mm. For a cropped view it is the middle of the crop, whatever sticks out past its edge") { Moves = true },
        SheetTitle.Type, SheetTitle.Asked,
    ];

    /// <summary>A view stands on a sheet once.</summary>
    public override bool KnownByItself => true;
    public override string KnownBy => "view";
    public override Element? Twin(Work work, Args asked) => work.Get<ViewSheet>(asked, "sheet") is var sheet && work.Get<View>(asked, "view") is var view
        ? sheet.GetAllViewports().Select(work.Doc.GetElement).FirstOrDefault(p => ((Viewport)p).ViewId == view.Id) : null;

    public override BuiltInParameter[] Carries => [BuiltInParameter.VIEWPORT_ATTR_ORIENTATION_ON_SHEET, BuiltInParameter.VIEWPORT_DETAIL_NUMBER, BuiltInParameter.VIEWPORT_POSITIONING];

    /// <summary>A viewport shows the parameters of its view as well, and writing one of them would change the view.</summary>
    public override bool Owned(Element e, Parameter p) => p.Id.Value > 0
        ? e.Document.GetElement(((Viewport)e).ViewId).get_Parameter(p.Definition) is null
        : Carries.Contains((BuiltInParameter)p.Id.Value);

    public override Action<Element>? Keeps(Element e)
    {
        var (offset, length) = (((Viewport)e).LabelOffset, ((Viewport)e).LabelLineLength);
        return made =>
        {
            ((Viewport)made).LabelOffset = offset;
            ((Viewport)made).LabelLineLength = length;
        };
    }

    /// <summary>
    /// The centre of a view on its sheet goes with what the view shows: without a crop it moves whenever something is
    /// drawn at the side. So the mark also keeps where the zero of the model is on the sheet, which moves only together
    /// with the view itself. The title goes with the corner of the view, so of it the mark keeps how far it stands off that.
    /// </summary>
    public override JsonObject Stored(Work work, Element e, JsonObject values)
    {
        var kept = values.DeepClone().AsObject();
        (kept["zero_mm"], kept["title_off_mm"]) = (Zero((Viewport)e), Plan.Point(((Viewport)e).LabelOffset));
        return kept;
    }

    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var viewport = (Viewport)e;
        var rest = values.DeepClone().AsObject();
        rest.Remove("zero_mm", out var zero);
        rest.Remove("title_off_mm", out var off);
        static bool Same(JsonArray was, JsonArray now) => Plan.Near(Plan.At((was[0]!.GetValue<double>(), was[1]!.GetValue<double>())), Plan.At((now[0]!.GetValue<double>(), now[1]!.GetValue<double>())));
        var stays = zero is JsonArray was && Zero(viewport) is { } now ? Same(was, now) : work.Doc.GetElement(viewport.ViewId) is not View { CropBoxActive: true };
        if (stays) rest.Remove("center_mm");
        if ((off is not JsonArray stood || Same(stood, Plan.Point(viewport.LabelOffset))) && rest["title"] is JsonObject title) title.Remove("center_mm");
        return rest;
    }

    static JsonArray? Zero(Viewport viewport)
    {
        // A perspective has no one scale.
        if (viewport.Document.GetElement(viewport.ViewId) is not View view || view is View3D { IsPerspective: true }) return null;
        if (!view.HasViewTransforms() || !viewport.HasViewportTransforms())
        {
            // Drafting views and legends have no model under them, but a zero of their own, and the centre stands in the middle of what is drawn.
            if (view.Outline is not { } drawn) return null;
            var (middle, off) = (viewport.GetBoxCenter(), (drawn.Min + drawn.Max) / 2);
            return Plan.Point(middle - viewport.Rotation switch { ViewportRotation.Clockwise => new XYZ(off.V, -off.U, 0), ViewportRotation.Counterclockwise => new XYZ(-off.V, off.U, 0), _ => new XYZ(off.U, off.V, 0) });
        }
        var paper = view.GetModelToProjectionTransforms()[0].GetModelToProjectionTransform().OfPoint(XYZ.Zero);
        return Plan.Point(viewport.GetProjectionToSheetTransform().OfPoint(paper));
    }

    /// <summary>A number that another view on the sheet has already is left to that one.</summary>
    public override bool Accepts(Element made, Parameter p, object value) => p.Id.Value != (long)BuiltInParameter.VIEWPORT_DETAIL_NUMBER
        || ((ViewSheet)made.Document.GetElement(((Viewport)made).SheetId)).GetAllViewports().All(i => i == made.Id || made.Document.GetElement(i).get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER).AsString() != value as string);

    /// <summary>A view turned on its sheet turns around another point than its centre.</summary>
    public override void Reseat(Work work, Element e, Args a) => Change(work, e, a);

    public override Element Create(Work work, Args a)
    {
        var sheet = work.Get<ViewSheet>(a, "sheet");
        var view = work.Get<View>(a, "view");
        if (view is ViewSchedule) throw new Refusal("not_supported", $"'{view.Name}' is a schedule, sheet_table.create puts it on a sheet", a.Where("view"));
        if (!Viewport.CanAddViewToSheet(work.Doc, sheet.Id, view.Id))
            throw new FilteredElementCollector(work.Doc).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(v => v.ViewId == view.Id && v.SheetId != ElementId.InvalidElementId) is { } stands
                ? new Refusal("revit_refused", $"View '{view.Name}' is already on sheet '{Work.FullName(work.Doc.GetElement(stands.SheetId))}', and Revit puts it on sheets only once. To move it: sheet_view.change with id {work.NameOf(stands)}, to show it once more: view.copy", a.Where("view"))
                : new Refusal("revit_refused", $"View '{view.Name}' cannot be put on a sheet: it has nothing to show", a.Where("view"));
        // Revit says yes to an empty view and then puts nothing.
        var viewport = Viewport.Create(work.Doc, sheet.Id, view.Id, Plan.At(a.Point("center_mm"))) ?? throw new Refusal("revit_refused", $"View '{view.Name}' does not go onto the sheet: there is nothing in it yet", a.Where("view"));
        Change(work, viewport, a);
        return viewport;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var viewport = (Viewport)e;
        if (!a.ForNew && a.AnyNew("sheet", "view")) return false;
        if (a.New("type")) viewport.ChangeTypeId(work.Get<ElementType>(a, "type").Id);
        work.Doc.Regenerate();
        var wanted = Plan.At(a.Point("center_mm"));
        viewport.SetBoxCenter(viewport.GetBoxCenter() + wanted - Centre(viewport));
        if (a.New("title")) SheetTitle.Write(viewport, a.Group("title")!);
        // Of a title that nobody asks about it is only expected that it goes with its view.
        else if (a.Names("title")) a.Yield("title", SheetTitle.Read(viewport));
        return true;
    }

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (!a.Named("title") || !a.ForNew && a.AnyNew("sheet", "view")) return null;
        // So does a title that is only given other words.
        if (e is Viewport stands && SheetTitle.Read(stands)?["center_mm"] is { } was && a.Group("title") is { } title && JsonNode.DeepEquals(title.Json["center_mm"], was))
        {
            var by = Plan.At(a.Point("center_mm")) - Centre(stands);
            title.Yield("center_mm", Draw.Array(was[0]!.GetValue<double>() + by.X.Mm(), was[1]!.GetValue<double>() + by.Y.Mm()));
        }
        SheetTitle.Settle(work, a, () =>
        {
            if (e is null) return (Viewport)Create(work, a);
            Change(work, e, a);
            return (Viewport)e;
        });
        return null;
    }

    public override void Meant(Work work, Element e, Args a)
    {
        if (a.Has("title")) Begin(work, e, a, work.Transact);
    }

    /// <summary>Revit draws the box of a view on a sheet this much wider than what is in it, mm.</summary>
    const double Margin = 3.048;

    /// <summary>What a view takes on its sheet, feet from the zero of the sheet. A crop ends the view; the room that Revit leaves around it for notes may be empty.</summary>
    /// <param name="notes">False: without the notes outside of the crop. True: with them, where they are sure to be there. Null: with all the room for them.</param>
    public static (XYZ Min, XYZ Max) Shown(Viewport port, bool? notes)
    {
        var (view, box) = ((View)port.Document.GetElement(port.ViewId), port.GetBoxOutline());
        bool cropped = view.CropBoxActive && view is not View3D && view.HasViewTransforms() && port.HasViewportTransforms();
        // Where the notes are cropped as well, the room for them goes up to that crop, whatever is in it.
        if (!cropped || notes is null || notes == true && view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() != 1)
            return (box.MinimumPoint + new XYZ(Margin.Ft(), Margin.Ft(), 0), box.MaximumPoint - new XYZ(Margin.Ft(), Margin.Ft(), 0));
        var (crop, paper, sheet) = (view.CropBox, view.GetModelToProjectionTransforms()[0].GetModelToProjectionTransform(), port.GetProjectionToSheetTransform());
        var corners = new[] { (crop.Min.X, crop.Min.Y), (crop.Max.X, crop.Min.Y), (crop.Max.X, crop.Max.Y), (crop.Min.X, crop.Max.Y) }.Select(c => sheet.OfPoint(paper.OfPoint(crop.Transform.OfPoint(new(c.Item1, c.Item2, 0))))).ToList();
        return (new(corners.Min(c => c.X), corners.Min(c => c.Y), 0), new(corners.Max(c => c.X), corners.Max(c => c.Y), 0));
    }

    /// <summary>
    /// The middle of the crop, or of all that is shown when there is none. Dimensions or a mark at one side of the crop
    /// make the box of Revit wider at that side only, and a plan placed by that box would miss the place it was cropped for.
    /// </summary>
    public static XYZ Centre(Viewport port)
    {
        var (min, max) = Shown(port, false);
        return new((min.X + max.X) / 2, (min.Y + max.Y) / 2, 0);
    }

    public override JsonObject Read(Work work, Element e)
    {
        var viewport = (Viewport)e;
        return new()
        {
            ["sheet"] = work.Doc.GetElement(viewport.SheetId).UniqueId, ["view"] = work.Doc.GetElement(viewport.ViewId).UniqueId,
            ["center_mm"] = Plan.Point(Centre(viewport)), ["type"] = work.Doc.GetElement(viewport.GetTypeId()).UniqueId, ["title"] = SheetTitle.Read(viewport),
        };
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var viewport = (Viewport)e;
        var box = viewport.GetBoxOutline();
        XYZ min = box.MinimumPoint, max = box.MaximumPoint;
        var size = Draw.Array((max.X - min.X).Mm(), (max.Y - min.Y).Mm());
        var view = (View)work.Doc.GetElement(viewport.ViewId);
        if (view.CropBoxActive && view is not View3D)
        {
            // What the crop must take on paper; Revit's viewport may add annotations around it, never cut it.
            var crop = view.CropBox;
            double w = (crop.Max.X - crop.Min.X).Mm() / view.Scale, h = (crop.Max.Y - crop.Min.Y).Mm() / view.Scale;
            if (viewport.Rotation != ViewportRotation.None) (w, h) = (h, w);
            s.Add("size_on_paper_mm", Draw.Array(Wire.Tidy(w), Wire.Tidy(h)), size, (max.X - min.X).Mm() >= w - Sheet.LengthTolerance && (max.Y - min.Y).Mm() >= h - Sheet.LengthTolerance);
        }
        var paper = SheetKind.Block((ViewSheet)work.Doc.GetElement(viewport.SheetId))?.get_BoundingBox((View)work.Doc.GetElement(viewport.SheetId));
        if (paper is null) return;
        // A cover or a site plan may be as large as the sheet itself.
        var ((left, right), hair) = (Shown(viewport, false), 1.0.Ft());
        bool inside = left.X >= paper.Min.X - hair && left.Y >= paper.Min.Y - hair && right.X <= paper.Max.X + hair && right.Y <= paper.Max.Y + hair;
        var (leaf, taken) = (Draw.Array(paper.Min.X.Mm(), paper.Min.Y.Mm(), paper.Max.X.Mm(), paper.Max.Y.Mm()), Draw.Array(left.X.Mm(), left.Y.Mm(), right.X.Mm(), right.Y.Mm()));
        if (!inside)
            throw new Refusal("mismatch", $"View '{view.Name}' takes {(right.X - left.X).Mm():0} × {(right.Y - left.Y).Mm():0} mm on the sheet and goes past the edge of the {(paper.Max.X - paper.Min.X).Mm():0} × {(paper.Max.Y - paper.Min.Y).Mm():0} mm sheet. "
                + "Take a larger sheet or a smaller scale, crop the view (crop_mm) or move center_mm", null, new JsonArray(new JsonObject { ["field"] = "inside_sheet_mm", ["asked"] = leaf, ["got"] = taken, ["ok"] = false }));
        s.Add("inside_sheet_mm", leaf, taken, inside);
    }
}
