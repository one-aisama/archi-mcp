using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>One line of the table of revisions: what was changed, when, by whom and for whom.</summary>
sealed class RevisionKind : ElementKind
{
    static readonly (string, RevisionVisibility)[] Shown = [("nothing", RevisionVisibility.Hidden), ("tag", RevisionVisibility.TagVisible), ("cloud_and_tag", RevisionVisibility.CloudAndTagVisible)];
    static readonly (string Field, Func<Revision, string> Get, Action<Revision, string> Set)[] Texts =
    [
        ("description", r => r.Description, (r, t) => r.Description = t), ("date", r => r.RevisionDate, (r, t) => r.RevisionDate = t),
        ("issued_to", r => r.IssuedTo, (r, t) => r.IssuedTo = t), ("issued_by", r => r.IssuedBy, (r, t) => r.IssuedBy = t),
    ];

    public override string Name => "revision";
    public override string Group => "sheets";
    public override string Title => "revision: a row of the project revision table";
    public override string Synonyms => "enter a revision, revision, revision number, revision table, add revision, issue revision, revision date, revision 2, "
        + "register revision, drawing version, revision schedule";
    public override bool Is(Element e) => e is Revision;
    public override Field[] Fields =>
    [
        Text("description", "What was changed"), Text("date", "Date, as it is to be written on the sheet"), Text("issued_to", "Issued to"), Text("issued_by", "Issued by"),
        new("issued", Kind.Bool, "Issued: after that Revit does not let it be edited until this is cleared") { Optional = true },
        new("shown", Kind.Choice, "What of it is visible on the drawings: nothing, only tags, clouds and tags") { Options = Shown.Keys(), Optional = true },
        Field.Ref<RevisionNumberingSequence>("numbering", "Numbering sequence its number is taken from") with { Optional = true },
        new("order", Kind.Number, "Its position among the revisions of the project; if not named, the last") { Whole = true, Min = 1, Optional = true, Computed = true },
    ];

    static Field Text(string name, string title) => new(name, Kind.Text, title) { Optional = true, None = true };

    public override JsonObject Read(Work work, Element e)
    {
        var r = (Revision)e;
        var o = new JsonObject { ["issued"] = r.Issued, ["shown"] = Shown.Key(r.Visibility), ["numbering"] = Look.Uid(work, r.RevisionNumberingSequenceId), ["order"] = (double)r.SequenceNumber };
        foreach (var (field, get, _) in Texts) o[field] = get(r) is { Length: > 0 } text ? text : null;
        return o;
    }

    /// <summary>The number it goes under on sheets. Numbered by sheets, it has one of its own on each.</summary>
    public override void Tell(Work work, Element e, JsonObject values)
    {
        var project = RevisionSettings.GetRevisionSettings(work.Doc).RevisionNumbering == RevisionNumbering.PerProject;
        if (project) values["number"] = ((Revision)e).RevisionNumber;
        values["on_sheets"] = new JsonArray(new FilteredElementCollector(work.Doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => s.GetAllRevisionIds().Contains(e.Id))
            .Select(s => (JsonNode)new JsonObject { ["sheet"] = s.SheetNumber, ["number"] = s.GetRevisionNumberOnSheet(e.Id) }).ToArray());
    }

    /// <summary>Its place moves when others come and go: that is nobody's edit of this one.</summary>
    public override JsonObject Recall(Work work, Element e, JsonObject values)
    {
        var rest = values.DeepClone().AsObject();
        rest.Remove("order");
        return rest;
    }

    public override Element Create(Work work, Args a)
    {
        var made = Revision.Create(work.Doc);
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var r = (Revision)e;
        if (a.New("issued") && !a.Flag("issued")) r.Issued = false;
        if (Texts.Select(t => t.Field).Append("numbering").FirstOrDefault(f => a.New(f) || !a.ForNew && a.Named(f) && !a.Has(f) && Has(r, f)) is { } edited && r.Issued)
            throw new Refusal("not_supported", "The revision is already issued, Revit does not let it be edited. Clear the issue with the same command: issued: false", a.Where(edited));
        foreach (var (field, get, set) in Texts) if (a.Named(field) && get(r) != (a.TextOr(field) ?? "")) set(r, a.TextOr(field) ?? "");
        if (a.New("numbering")) r.RevisionNumberingSequenceId = work.Get<RevisionNumberingSequence>(a, "numbering").Id;
        if (a.New("shown")) r.Visibility = Shown.Of(a.Text("shown"));
        if (a.New("order")) Put(r, a);
        if (a.New("issued") && a.Flag("issued")) r.Issued = true;
        return true;
    }

    static bool Has(Revision r, string field) => Texts.FirstOrDefault(t => t.Field == field).Get?.Invoke(r).Length > 0;

    static void Put(Revision r, Args a)
    {
        var all = Revision.GetAllRevisionIds(r.Document).ToList();
        var place = a.Whole("order", 1);
        if (place > all.Count) throw new Refusal("bad_args", $"Revisions in the project: {all.Count}, there is no position {place}", a.Where("order"));
        all.Remove(r.Id);
        all.Insert(place - 1, r.Id);
        Revision.ReorderRevisionSequence(r.Document, all);
        r.Document.Regenerate();
    }
}

/// <summary>A row of numbers for revisions: 1, 2, 3 or A, B, C.</summary>
sealed class RevisionNumberingKind : ElementKind
{
    public override string Name => "revision_numbering";
    public override string Group => "sheets";
    public override string Title => "numbering sequence for revisions: numbers or your own characters";
    public override string Synonyms => "how to number revisions, letter revision numbers, numbering of revisions, revision numbering, revision sequence";
    public override Type UniqueByName => typeof(RevisionNumberingSequence);
    public override bool Is(Element e) => e is RevisionNumberingSequence;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name of the sequence"),
        new("start", Kind.Number, "Numbers: which one to start from") { Whole = true, Min = 0, Max = 1e6, Optional = true, Of = "signs" }, new("digits", Kind.Number, "Numbers: at least how many digits, 2 means 01") { Whole = true, Min = 1, Max = 9, Optional = true, Of = "signs" },
        new("signs", Kind.Texts, "Or your own characters in order: A, B, C") { Optional = true, Of = "start digits", Alike = (_, asked, got) => JsonNode.DeepEquals(JsonNode.Parse(asked), got) },
        new("prefix", Kind.Text, "What to write before the number") { Optional = true, None = true }, new("suffix", Kind.Text, "What to write after the number") { Optional = true, None = true },
    ];

    static string? Some(string text) => text.Length > 0 ? text : null;

    public override JsonObject Read(Work work, Element e)
    {
        var row = (RevisionNumberingSequence)e;
        if (row.NumberType == RevisionNumberType.Alphanumeric)
        {
            var own = row.GetAlphanumericRevisionSettings();
            return new() { ["name"] = row.SequenceName, ["signs"] = new JsonArray(own.GetSequence().Select(s => (JsonNode)s).ToArray()), ["prefix"] = Some(own.Prefix), ["suffix"] = Some(own.Suffix) };
        }
        var numbers = row.GetNumericRevisionSettings();
        return new() { ["name"] = row.SequenceName, ["start"] = (double)numbers.StartNumber, ["digits"] = (double)numbers.MinimumDigits, ["prefix"] = Some(numbers.Prefix), ["suffix"] = Some(numbers.Suffix) };
    }

    public override Element Create(Work work, Args a) => a.Has("signs")
        ? RevisionNumberingSequence.CreateAlphanumericSequence(work.Doc, a.Text("name"), Signs(a)) : RevisionNumberingSequence.CreateNumericSequence(work.Doc, a.Text("name"), Numbers(a, new()));

    public override bool Change(Work work, Element e, Args a)
    {
        var row = (RevisionNumberingSequence)e;
        if (row.NumberType == RevisionNumberType.Alphanumeric != a.Has("signs")) throw new Refusal("not_supported", "Revit does not turn a numeric sequence into a character sequence or back: create a new one", a.Where(a.Has("signs") ? "signs" : "start"));
        if (a.New("name")) row.SequenceName = a.Text("name");
        if (a.Has("signs")) row.SetAlphanumericRevisionSettings(Signs(a));
        else row.SetNumericRevisionSettings(Numbers(a, row.GetNumericRevisionSettings()));
        return true;
    }

    static AlphanumericRevisionSettings Signs(Args a)
    {
        var signs = a.Texts("signs");
        if (signs.Length == 0 || signs.Any(s => s.Trim().Length == 0)) throw new Refusal("bad_args", "Give the characters in order, without empty ones", a.Where("signs"));
        return new(signs, a.TextOr("prefix") ?? "", a.TextOr("suffix") ?? "");
    }

    static NumericRevisionSettings Numbers(Args a, NumericRevisionSettings now) =>
        new(a.Whole("start", now.StartNumber), a.TextOr("prefix") ?? "", a.TextOr("suffix") ?? "") { MinimumDigits = a.Whole("digits", Math.Max(1, now.MinimumDigits)) };
}

/// <summary>A cloud round what was changed. It belongs to a revision, which then shows in the title block of the sheet by itself.</summary>
sealed class RevisionCloudKind : AnnotationKind
{
    public override string Name => "revision_cloud";
    public override string Title => "cloud around a changed place";
    public override string Synonyms => "revision cloud, circle a change, cloud, markup cloud, draw a cloud around, mark a change, show where it was changed";
    public override bool Is(Element e) => e is RevisionCloud;
    public override Field[] Fields =>
    [
        ViewField, Field.Ref<Revision>("revision", "The revision the cloud belongs to"),
        new("contour_mm", Kind.Contour, $"Cloud contour [x, y], mm. {Flat.Told}") { Moves = true },
        new("comment", Kind.Text, "Comment") { Optional = true, None = true },
    ];

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.REVISION_CLOUD_REVISION, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS];

    public override Element Create(Work work, Args a)
    {
        var (view, revision) = (ViewOf(work, a), work.Get<Revision>(a, "revision"));
        if (revision.Issued) throw new Refusal("not_supported", "The revision is already issued, Revit does not allow new clouds for it. Create a new one or clear the issue: revision.change, issued: false", a.Where("revision"));
        var made = RevisionCloud.Create(work.Doc, view, revision.Id, Plan.Loop(Flat.Outline(view, a)).ToList());
        if (a.Has("comment")) Comment(made).Set(a.Text("comment"));
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("view", "contour_mm")) return false;
        var cloud = (RevisionCloud)e;
        if (a.New("revision")) cloud.RevisionId = work.Get<Revision>(a, "revision").Id;
        if (a.Named("comment")) Comment(cloud).Set(a.TextOr("comment") ?? "");
        return true;
    }

    static Parameter Comment(RevisionCloud cloud) => cloud.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);

    public override JsonObject Read(Work work, Element e)
    {
        var cloud = (RevisionCloud)e;
        var view = (View)work.Doc.GetElement(cloud.OwnerViewId);
        var lines = cloud.GetSketchCurves();
        return new()
        {
            ["view"] = view.UniqueId, ["revision"] = Look.Uid(work, cloud.RevisionId), ["comment"] = Comment(cloud).AsString() is { Length: > 0 } text ? text : null,
            ["contour_mm"] = lines.All(c => c is Line) && Closed(view, lines) ? new JsonArray(lines.Select(c => (JsonNode)Flat.Point(view, c.GetEndPoint(0))).ToArray()) : "the contour is not made of line segments or is not closed",
        };
    }

    static bool Closed(View view, IList<Curve> lines) => lines.Count > 2 && Enumerable.Range(0, lines.Count).All(i => Flat.Near(view, lines[i].GetEndPoint(1), lines[(i + 1) % lines.Count].GetEndPoint(0)));

    public override void Tell(Work work, Element e, JsonObject values) =>
        values["on_sheets"] = new JsonArray(((RevisionCloud)e).GetSheetIds().Select(i => (JsonNode)((ViewSheet)work.Doc.GetElement(i)).SheetNumber).ToArray());
}

sealed class SetRevisions : EditCommand
{
    static readonly (string, RevisionNumbering)[] Ways = [("per_project", RevisionNumbering.PerProject), ("per_sheet", RevisionNumbering.PerSheet)];

    public override string Name => "revision.settings";
    public override string Group => "sheets";
    public override string Title => "How revisions are numbered and clouds are drawn in the project";
    public override string Synonyms => "revision clouds and numbers, revision settings, cloud arc length, numbering per sheet, numbering per project";
    public override Field[] Fields =>
    [
        new("numbers", Kind.Choice, "Revision number is one for the whole project or separate on each sheet") { Options = Ways.Keys(), Optional = true },
        Field.Mm("arc_mm", "Smallest arc length of a cloud on paper", 0.5, 200) with { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        if (!a.Has("numbers") && !a.Has("arc_mm")) throw new Refusal("bad_args", "It is not said what to set", a.At);
        JsonObject Now() => RevisionSettings.GetRevisionSettings(doc) is var s ? new() { ["numbers"] = Ways.Key(s.RevisionNumbering), ["arc_mm"] = s.RevisionCloudSpacing.Mm() } : [];
        bool Done() => Sheet.Compare(edit.Work, Fields, a.Json, JsonNode.Parse(Now().Text())!.AsObject()).Ok;
        var (was, already) = (Now(), Done());
        if (!already)
            edit.Do(Title, () =>
            {
                var settings = RevisionSettings.GetRevisionSettings(doc);
                if (a.Has("numbers")) settings.RevisionNumbering = Ways.Of(a.Text("numbers"));
                if (a.Has("arc_mm")) settings.RevisionCloudSpacing = a.Number("arc_mm").Ft();
            });
        edit.Prove(doc.ProjectInformation.Id, "revision settings", _ => { if (!Done()) throw Mismatch("Revision settings", a.At, a.Json, Now()); });
        edit.Row(new JsonObject { ["was"] = was, ["now"] = Now(), ["already"] = already });
    }
}
