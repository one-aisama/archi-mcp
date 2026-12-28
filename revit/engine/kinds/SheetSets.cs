using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A volume of the drawings: sheets in different volumes may have the same numbers.</summary>
sealed class SheetCollectionKind : ElementKind
{
    public override string Name => "sheet_collection";
    public override string Group => "sheets";
    public override string Title => "volume of the drawing set: a sheet collection with its own numbering. Sheets are put into it by the sheet's collection field";
    public override string Synonyms => "drawing set section, sheet package, group sheets, architectural set, structural set, sheet collection";
    public override Type UniqueByName => typeof(SheetCollection);
    public override bool Is(Element e) => e is SheetCollection;
    public override Field[] Fields => [new("name", Kind.Text, "Volume name")];

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name };
    public override Element Create(Work work, Args a) => SheetCollection.Create(work.Doc, a.Text("name"));
    public override bool Change(Work work, Element e, Args a) { Rename(e, a); return true; }

    public override void Tell(Work work, Element e, JsonObject values) => values["sheets"] = new JsonArray(new FilteredElementCollector(work.Doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
        .Where(s => s.SheetCollectionId == e.Id).Select(s => s.SheetNumber).Order(StringComparer.CurrentCulture).Select(n => (JsonNode)n).ToArray());
}

/// <summary>Sheets and views kept under a name to be printed or exported together.</summary>
sealed class PrintSetKind : ElementKind
{
    public override string Name => "print_set";
    public override string Group => "sheets";
    public override string Title => "set of sheets and views for printing and export";
    public override string Synonyms => "print set, set for printing, view/sheet set, publish set, sheet set for printing";
    public override Type UniqueByName => typeof(ViewSheetSet);
    public override bool Is(Element e) => e is ViewSheetSet;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Workset name"),
        new("views", Kind.List, "Sheets and views in print order") { Item = [Field.Ref<View>("view", "Sheet or view", v => v is View { IsTemplate: false, CanBePrinted: true })], Filled = true },
    ];

    static ViewSheetSetting Setting(Document doc)
    {
        try
        {
            var printer = doc.PrintManager;
            printer.PrintRange = PrintRange.Select;
            return printer.ViewSheetSetting;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit keeps print sets in the printer settings, and they cannot be opened now: {e.Message}"); }
    }

    static List<View> Views(Work work, Args a)
    {
        var all = a.List("views").Select(v => (View)work.Get<View>(v, "view")).ToList();
        return all.GroupBy(v => v.Id).FirstOrDefault(g => g.Count() > 1) is { } twice ? throw new Refusal("bad_args", $"'{twice.First().Name}' is named twice", a.Where("views")) : all;
    }

    static void Fill(IViewSheetSet set, IReadOnlyList<View> views)
    {
        set.IsAutomatic = false;
        set.OrderedViewList = views;
    }

    public override JsonObject Read(Work work, Element e) =>
        new() { ["name"] = e.Name, ["views"] = new JsonArray(((ViewSheetSet)e).OrderedViewList.Select(v => (JsonNode)new JsonObject { ["view"] = v.UniqueId }).ToArray()) };

    public override Element Create(Work work, Args a)
    {
        var (views, setting) = (Views(work, a), Setting(work.Doc));
        // The set that has no name yet is shared by everything that prints, so it gets back what it had.
        var session = setting.InSession;
        setting.CurrentViewSheetSet = session;
        var (order, was) = (session.IsAutomatic, session.OrderedViewList.ToList());
        Fill(session, views);
        if (!setting.SaveAs(a.Text("name"))) throw new Refusal("revit_refused", $"Revit did not save set '{a.Text("name")}'", a.At);
        var made = new FilteredElementCollector(work.Doc).OfClass(typeof(ViewSheetSet)).First(s => s.Name == a.Text("name"));
        setting.CurrentViewSheetSet = session;
        Fill(session, was);
        session.IsAutomatic = order;
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var setting = Setting(work.Doc);
        setting.CurrentViewSheetSet = (ViewSheetSet)e;
        if (a.New("views"))
        {
            Fill((ViewSheetSet)setting.CurrentViewSheetSet, Views(work, a));
            if (!setting.Save()) throw new Refusal("revit_refused", $"Revit did not save set '{e.Name}'", a.Where("views"));
        }
        if (a.New("name") && !setting.Rename(a.Text("name"))) throw new Refusal("revit_refused", $"Revit did not give the set the name '{a.Text("name")}'", a.Where("name"));
        return true;
    }
}

sealed class CopySheet : EditCommand
{
    static readonly (string, SheetDuplicateOption)[] Ways =
    [
        ("empty", SheetDuplicateOption.DuplicateEmptySheet), ("drawn", SheetDuplicateOption.DuplicateSheetWithDetailing), ("views", SheetDuplicateOption.DuplicateSheetWithViewsOnly),
        ("views_detailed", SheetDuplicateOption.DuplicateSheetWithViewsAndDetailing), ("views_dependent", SheetDuplicateOption.DuplicateSheetWithViewsAsDependent),
    ];

    public override string Name => "sheet.copy";
    public override string Group => "sheets";
    public override string Title => "Copy a sheet: the title block, what is drawn on it and, if needed, the views";
    public override string Synonyms => "duplicate a sheet, same sheet, duplicate sheet, copy sheet, same sheet with another number";
    public override Field[] Fields =>
    [
        One, new("number", Kind.Text, "Number of the new sheet"), new("name", Kind.Text, "Name of the new sheet; if not given, as the original") { Optional = true },
        new("how", Kind.Choice, "empty: only the title block; drawn: also what is drawn on the sheet; the others put view copies on the sheet: views: clean, views_detailed: with everything drawn, views_dependent: dependent") { Options = Ways.Keys() },
        new("new_id", Kind.Text, "Id of the sheet in the project. Needed when the original has an id") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (work, doc, a) = (edit.Work, edit.Doc, edit.Args);
        var source = Any(edit, a) as ViewSheet ?? throw new Refusal("bad_args", "This is not a sheet", a.Where("element"));
        var (number, name, id, how) = (a.Text("number"), a.TextOr("name") ?? source.Name, a.TextOr("new_id"), Ways.Of(a.Text("how")));
        if (id is null && work.IdOf(source) is not null) throw new Refusal("bad_args", $"Sheet '{source.SheetNumber}' has an id in the project, the copy needs its own new_id", a.Where("new_id"));
        int views = a.Text("how").StartsWith("views", StringComparison.Ordinal) ? source.GetAllViewports().Count : 0;

        string? Differs(ViewSheet copy) => copy.Name != name ? $"name '{copy.Name}'" : Type(copy) != Type(source) ? "a different title block" : views > 0 && copy.GetAllViewports().Count != views ? $"views: {copy.GetAllViewports().Count}, not {views}" : null;

        var old = SheetKind.Numbered(doc, number, source.SheetCollectionId);
        if (old?.Id == source.Id) throw new Refusal("bad_args", "The copy needs a different number", a.Where("number"));
        if (old is not null && Differs(old) is { } why) throw new Refusal("exists_different", $"Sheet '{number}' already exists, and it is different: {why}", a.Where("number"));
        var made = old?.Id;
        var added = new List<View>();
        if (made is null)
        {
            if (!source.CanBeDuplicated(how)) throw new Refusal("not_supported", $"Revit does not copy sheet '{source.SheetNumber}' this way", a.Where("how"));
            var before = work.Watch.Added.ToHashSet();
            edit.Do(Title, () =>
            {
                made = source.Duplicate(how);
                var copy = (ViewSheet)doc.GetElement(made);
                (copy.SheetNumber, copy.Name) = (number, name);
            });
            Adopt(edit, doc.GetElement(made), id, source);
            foreach (var e in work.Watch.Added.Except(before).Where(i => i != made).Select(doc.GetElement).Where(e => e is not null && work.Things.Has(e)).ToList())
            {
                Adopt(edit, e, null, null);
                if (e is View view) added.Add(view);
            }
        }
        edit.Prove(made!, "sheet copy", now =>
        {
            if ((now is ViewSheet copy ? copy.SheetNumber != number ? $"number '{copy.SheetNumber}'" : Differs(copy) : "it is missing") is { } wrong) throw Mismatch($"Copy of sheet '{number}': {wrong}", a.At, number, null);
        });
        var row = new JsonObject { ["element"] = work.NameOf(source), ["copy"] = work.NameOf(doc.GetElement(made)), ["already"] = old is not null };
        // Revit calls the new views itself: they have to be told, or nobody would find them.
        if (added.Count > 0) row["new_views"] = new JsonArray(added.Select(v => (JsonNode)new JsonObject { ["name"] = v.Name, ["uid"] = v.UniqueId }).ToArray());
        edit.Row(row);
    }

    static ElementId? Type(ViewSheet sheet) => SheetKind.Block(sheet)?.GetTypeId();
}
