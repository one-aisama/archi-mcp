using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// Ready values of a calculation drawn over the model in one view. Arch counts nothing here: the numbers come from the
/// designer or from a calculation. Revit tells back only their range, so the values themselves are kept beside.
/// </summary>
static class AnalysisResults
{
    const int Most = 1000; // points in one piece, more Revit does not take
    const string Key = "analysis";

    public static SpatialFieldManager? On(View view) => SpatialFieldManager.GetSpatialFieldManager(view);
    public static int? Index(SpatialFieldManager all, string name) => all.GetRegisteredResults().Cast<int?>().FirstOrDefault(i => Work.Same(all.GetResultSchema(i!.Value).Name, name));

    /// <summary>What Archi drew in this view: names of results, for each the pieces it is made of and what was asked. It is kept where Revit keeps the results, to go with them.</summary>
    public static JsonObject Kept(SpatialFieldManager? all) => all is null ? [] : Note.Read(all)?[Key]?.DeepClone().AsObject() ?? [];
    public static void Keep(SpatialFieldManager all, JsonObject kept) => Note.Write(all, new() { [Key] = kept.DeepClone() });

    /// <summary>Draws the points and returns the numbers of the pieces.</summary>
    public static List<int> Draw(Work work, SpatialFieldManager all, int index, Args a)
    {
        var rows = a.List("values");
        var pieces = new List<int>();
        void Add(int piece, Func<int[], FieldDomainPoints> where, int[] which)
        {
            all.UpdateSpatialFieldPrimitive(piece, where(which), Values(rows, which), index);
            pieces.Add(piece);
        }
        var points = rows.Select(r => r.Point3("at_mm")).ToList();
        if (!a.Has("on"))
        {
            foreach (var part in Enumerable.Range(0, rows.Length).Chunk(Most)) Add(all.AddSpatialFieldPrimitive(), w => new FieldDomainPointsByXYZ(w.Select(i => points[i]).ToList()), part);
            return pieces;
        }
        var on = work.Get<Element>(a, "on");
        if (on is AnalyticalMember bar)
        {
            var line = bar.GetCurve();
            for (int i = 0; i < points.Count; i++) if (line.Distance(points[i]).Mm() > 1) throw Off(work, on, line.Distance(points[i]).Mm(), rows[i]);
            var order = Enumerable.Range(0, rows.Length).OrderBy(i => line.Project(points[i]).Parameter).ToArray();
            Add(all.AddSpatialFieldPrimitive(line, Transform.Identity), w => new FieldDomainPointsByParameter(w.Select(i => line.Project(points[i]).Parameter).ToList()), order);
            return pieces;
        }
        var faces = Faces(on);
        if (faces.Count == 0) throw new Refusal("not_supported", $"'{work.Words(on)}' has no faces on which values can be shown. Remove on: the points will be shown by themselves", a.Where("on"));
        var place = new (int Face, UV At)[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            var near = faces.Select((f, n) => (n, Hit: f.Face.Project(f.Back.OfPoint(points[i])))).Where(x => x.Hit is not null).OrderBy(x => x.Hit.Distance).FirstOrDefault();
            if (near.Hit is null || near.Hit.Distance.Mm() > 1) throw Off(work, on, near.Hit?.Distance.Mm() ?? double.NaN, rows[i]);
            place[i] = (near.n, near.Hit.UVPoint);
        }
        // A point on an edge lies on two faces: it goes to the one that most of the points are on.
        foreach (var group in Enumerable.Range(0, rows.Length).GroupBy(i => place[i].Face))
            foreach (var part in group.Chunk(Most)) Add(all.AddSpatialFieldPrimitive(faces[group.Key].Face.Reference), w => new FieldDomainPointsByUV(w.Select(i => place[i].At).ToList()), part);
        return pieces;
    }

    static Refusal Off(Work work, Element on, double mm, Args row) => new("bad_args", $"The point does not lie on '{work.Words(on)}'" + (double.IsNaN(mm) ? "" : $": it is {Math.Round(mm, 1)} mm away"),
        row.Where("at_mm"));

    /// <summary>Faces that Revit can call by name, and for a family the way back from the model to where it was drawn.</summary>
    static List<(Face Face, Transform Back)> Faces(Element on)
    {
        var all = new List<(Face, Transform)>();
        void Walk(GeometryElement? g, Transform back)
        {
            foreach (var x in g ?? Enumerable.Empty<GeometryObject>())
                if (x is Solid s) all.AddRange(s.Faces.Cast<Face>().Where(f => f.Reference is not null).Select(f => (f, back)));
                else if (x is GeometryInstance i) Walk(i.GetSymbolGeometry(), i.Transform.Inverse.Multiply(back));
        }
        Walk(on.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = true }), Transform.Identity);
        return all;
    }

    static FieldValues Values(Args[] rows, int[] which) => rows[which[0]].Has("vector")
        ? new(which.Select(i => new VectorAtPoint([new XYZ(rows[i].Numbers("vector")[0], rows[i].Numbers("vector")[1], rows[i].Numbers("vector")[2])])).ToList())
        : new(which.Select(i => new ValueAtPoint([rows[i].Number("value")])).ToList());

    public static JsonObject Tell(View view, SpatialFieldManager all, int index)
    {
        var s = all.GetResultSchema(index);
        var units = s.GetNumberOfUnits() > 0 ? s.GetUnitsName(s.CurrentUnits) : null;
        var o = new JsonObject { ["name"] = s.Name, ["about"] = s.Description, ["units"] = units, ["style"] = view.Document.GetElement(s.AnalysisDisplayStyleId)?.Name, ["visible"] = s.IsVisible };
        try { (o["min"], o["max"]) = (Wire.Tidy(all.GetMinimum(index, false)), Wire.Tidy(all.GetMaximum(index, false))); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return o;
    }
}

sealed class ShowAnalysis : EditCommand
{
    public override string Name => "analysis.show";
    public override string Group => "analytical model";
    public override string Title => "Show ready analysis values on a view: deflections, forces, illuminance. Archi computes nothing here itself. Revit keeps the display only while the file "
        + "is open: it is not saved into the file";
    public override string Synonyms => "show deflections in color, deflection map, contours, diagram on the view, stress picture, color illuminance map, show analysis results, "
        + "heat map, contour plot";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "On which view: 3D, plan, section"),
        new("name", Kind.Text, "Result name. An earlier one with the same name on this view is replaced"),
        new("about", Kind.Text, "Caption under the name") { Optional = true, Otherwise = "" }, new("units", Kind.Text, "Unit for the caption, for example mm") { Optional = true, Otherwise = "" },
        Field.Ref<AnalysisDisplayStyle>("style", "Display style (analysis_style). Not named: as set on the view") with { Optional = true },
        Field.Ref<Element>("on", "Element on whose faces the points lie, or an analytical member for a diagram. Not named: the points stand by themselves") with { Optional = true },
        new("values", Kind.List, "Points with values") { Item = [Field.Numbers("at_mm", 3, "Point [x, y, z], mm"), new("value", Kind.Number, "Value") { Unless = "vector" },
            Field.Numbers("vector", 3, "Or an arrow [x, y, z]: direction and magnitude, for the vectors style") with { Optional = true }] },
        new("scale", Kind.Number, "How many times to enlarge the diagram or arrows") { Min = 1e-6, Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var (view, name, rows) = (work.Get<View>(a, "view"), a.Text("name"), a.List("values"));
        if (view.IsTemplate) throw new Refusal("bad_args", "This is a view template, not a view", a.Where("view"));
        if (rows.Select(r => r.Has("vector")).Distinct().Count() > 1) throw new Refusal("bad_args", "Numbers and arrows are not mixed in one result", a.Where("values"));
        var asked = new JsonObject(new[] { "about", "units", "on", "values", "scale" }.Select(f => KeyValuePair.Create(f, a.Json[f]?.DeepClone())));
        var (low, high) = rows[0].Has("vector") ? (double.NaN, double.NaN) : (rows.Min(r => r.Number("value")), rows.Max(r => r.Number("value")));
        var kept = AnalysisResults.Kept(AnalysisResults.On(view));
        var style = a.Has("style") ? work.Get<AnalysisDisplayStyle>(a, "style") : null;
        if (AnalysisResults.On(view) is { } there && AnalysisResults.Index(there, name) is { } old)
        {
            if (kept[name] is not { } its)
            {
                if (there.GetResultSchema(old).IsVisible) throw new Refusal("exists_different", $"The result '{name}' on this view was made by another program. Take another name", a.Where("name"));
            }
            else if (its["asked"]?.Text() == asked.Text() && (style is null || there.GetResultSchema(old).AnalysisDisplayStyleId == style.Id))
            {
                edit.Row(new() { ["view"] = view.Name, ["result"] = AnalysisResults.Tell(view, there, old), ["already"] = true });
                return;
            }
        }
        edit.Do(Title, () =>
        {
            var all = AnalysisResults.On(view);
            if (all is null)
                try { all = SpatialFieldManager.CreateSpatialFieldManager(view, 1); }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new Refusal("not_supported",
                    $"Revit does not show results on view '{view.Name}': take a 3D view, plan, section or elevation", a.Where("view")); }
            if (all.NumberOfMeasurements != 1) throw new Refusal("not_supported", "This view holds results of another program with several measurements. Take another view", a.Where("view"));
            foreach (var piece in kept[name]?["pieces"]?.AsArray().Select(p => p!.GetValue<int>()) ?? []) all.RemoveSpatialFieldPrimitive(piece);
            var schema = new AnalysisResultSchema(name, a.TextOr("about") ?? "");
            if (style is not null) schema.AnalysisDisplayStyleId = style.Id;
            if (a.TextOr("units") is { Length: > 0 } units) schema.SetUnits([units], [1]);
            if (a.Has("scale")) schema.Scale = a.Number("scale");
            var index = AnalysisResults.Index(all, name) ?? -1;
            if (index < 0) index = all.RegisterResult(schema); else all.SetResultSchema(index, schema);
            var pieces = AnalysisResults.Draw(work, all, index, a);
            all.ResultsVisibleInView = true;
            kept[name] = new JsonObject { ["pieces"] = new JsonArray(pieces.Select(p => (JsonNode)p).ToArray()), ["asked"] = asked };
            AnalysisResults.Keep(all, kept);
        });
        var row = new JsonObject { ["view"] = view.Name, ["points"] = rows.Length };
        edit.Row(row);
        edit.Prove(view.Id, "result " + name, now =>
        {
            var all = AnalysisResults.On((View)now!) ?? throw Mismatch("Result", a.Where("view"), true, false);
            var told = AnalysisResults.Tell((View)now!, all, AnalysisResults.Index(all, name) ?? throw Mismatch("Result", a.Where("name"), name, null));
            if (!double.IsNaN(low) && (Math.Abs(told["min"]!.GetValue<double>() - low) > 1e-3 || Math.Abs(told["max"]!.GetValue<double>() - high) > 1e-3))
                throw Mismatch("Smallest and largest value", a.Where("values"), new JsonArray(low, high), new JsonArray(told["min"]!.DeepClone(), told["max"]!.DeepClone()));
            row["result"] = told;
        });
    }
}

sealed class ClearAnalysis : EditCommand
{
    public override string Name => "analysis.clear";
    public override string Group => "analytical model";
    public override string Title => "Remove shown analysis values from a view: those that Archi showed";
    public override string Synonyms => "clear analysis results, erase the diagram, remove the color map, delete analysis results, remove deflection map";
    public override Field[] Fields => [Field.Ref<View>("view", "View"), new("name", Kind.Text, "Result name. Not named: all that Archi showed") { Optional = true }];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var view = work.Get<View>(a, "view");
        var kept = AnalysisResults.Kept(AnalysisResults.On(view));
        var names = kept.Select(k => k.Key).Where(k => a.TextOr("name") is not { } one || Work.Same(k, one)).ToList();
        if (a.Has("name") && names.Count == 0) throw new Refusal("not_found", $"Archi did not show a result '{a.Text("name")}' on view '{view.Name}'." + (kept.Count > 0
            ? $" Available: {string.Join("; ", kept.Select(k => k.Key))}" : ""), a.Where("name"));
        if (names.Count == 0) return;
        edit.Do(Title, () =>
        {
            var all = AnalysisResults.On(view)!;
            // Revit forgets the name of a result only together with its manager, so when all go, the manager does.
            if (names.Count == kept.Count && all.GetRegisteredResults().Count <= names.Count) { edit.Doc.Delete(all.Id); return; }
            foreach (var name in names)
            {
                foreach (var piece in kept[name]!["pieces"]!.AsArray().Select(p => p!.GetValue<int>())) all.RemoveSpatialFieldPrimitive(piece);
                kept.Remove(name);
                // The name stays with Revit: empty and not shown.
                if (AnalysisResults.Index(all, name) is { } index) { var schema = all.GetResultSchema(index); schema.IsVisible = false; all.SetResultSchema(index, schema); }
            }
            AnalysisResults.Keep(all, kept);
        });
        foreach (var name in names) edit.Row(new() { ["view"] = view.Name, ["cleared"] = name });
    }
}

sealed class ReadAnalysis : CheckCommand
{
    public override string Name => "analysis.read";
    public override string Group => "analytical model";
    public override string Title => "Which analysis results are shown on views: name, unit, smallest and largest. The values themselves are known only for those shown by Archi";
    public override string Synonyms => "read analysis results, what is the largest deflection shown, values on the deflection map";
    public override Field[] Fields => [Field.Ref<View>("view", "View. Not named: all views") with { Optional = true },
        new("values", Kind.Bool, "Return the values at the points too") { Optional = true, Otherwise = false }];

    protected override JsonObject Tell(Work work, Args a)
    {
        var views = a.Has("view") ? [work.Get<View>(a, "view")] : new FilteredElementCollector(work.Doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
        var rows = new JsonArray();
        foreach (var view in views)
        {
            if (AnalysisResults.On(view) is not { } all) continue;
            var kept = AnalysisResults.Kept(all);
            foreach (var index in all.GetRegisteredResults())
            {
                // One that was cleared: Revit still has its name, but nothing is drawn.
                if (!all.GetResultSchema(index).IsVisible && kept[all.GetResultSchema(index).Name] is null) continue;
                var row = new JsonObject { ["view"] = view.Name };
                foreach (var (field, value) in AnalysisResults.Tell(view, all, index)) row[field] = value?.DeepClone();
                if (kept[row["name"]!.GetValue<string>()] is { } its)
                {
                    row["by_archi"] = true;
                    if (a.Flag("values")) row["values"] = its["asked"]!["values"]?.DeepClone();
                }
                rows.Add((JsonNode)row);
            }
        }
        return new() { ["results"] = rows };
    }
}
