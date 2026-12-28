using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A drawing from data: thousands of lines, fills, texts and dimensions on one view by one command. Each thing of the description is known by
/// all that is told of it, and the view keeps which elements stand for it. So a repeat draws only what is new and takes away only what is gone.
/// </summary>
sealed class DrawScheme : EditCommand
{
    const string Kept = "schemes", Right = "The third number of a point: the segment to the next one is an arc: its middle departs from the straight line by that many mm to the right in the direction of travel, minus: to the left; on a closed line: outward, minus: inward";
    static readonly string[] Aligns = ["left", "center", "right"], Heights = ["top", "middle", "bottom"];

    static Field[] Shape(bool closed) =>
    [
        new("points", Kind.Contour, $"Points [x, y] in order, mm. {Right}") { Optional = true, Open = true, Arcs = true },
        .. closed ? new[] { new Field("closed", Kind.Bool, "Close: the last point connects to the first") { Optional = true } } : [],
        new("at", Kind.Point, "Or a circle: center [x, y]") { Optional = true }, Field.Mm("r_mm", "Circle radius", 0.01) with { Optional = true },
    ];
    static readonly Field[] LayerFields =
    [
        Field.Ref<GraphicsStyle>("line", "Line style by name, for example 'Wide Lines'", IsLineStyle) with { Optional = true },
        new("pen", Kind.Group, "Or a pen instead of a style: Archi finds or creates a style with these properties") { Optional = true, Item = LineStyleKind.Pen },
        new("fill", Kind.Text, "What to fill fills with: filled region type, hatch pattern ('Concrete') or color #RRGGBB; white covers what is under it") { Optional = true },
        Field.Ref<TextNoteType>("text", "Text type, for example '2.5mm Arial'; not named: the usual one of the file") with { Optional = true },
        Field.Ref<DimensionType>("dimension", "Dimension type, for example 'Linear - 2.5mm Arial'", e => e is DimensionType { StyleType: DimensionStyleType.Linear }) with { Optional = true },
        new("fills", Kind.List, "Fills and hatches: contours or circles, placed first. The boundary is visible if line or pen is named for the layer")
            { Optional = true, Item = [.. Shape(false), new("holes", Kind.List, "Holes") { Optional = true, Item = Shape(false) }] },
        new("lines", Kind.List, "Lines: polylines with arcs, and circles") { Optional = true, Item = Shape(true) },
        new("texts", Kind.List, "Text notes, the text type sets the letter size on paper")
        {
            Optional = true,
            Item =
            [
                new("at", Kind.Point, "Anchor point [x, y]"), new("text", Kind.Text, "Text, lines separated by a line break"),
                new("align", Kind.Choice, "The point is: left edge, middle or right edge; usually left") { Options = Aligns, Optional = true },
                new("valign", Kind.Choice, "The point is: top, middle or bottom; usually top") { Options = Heights, Optional = true },
                new("angle_deg", Kind.Number, "Rotation counterclockwise") { Min = -360, Max = 360, Optional = true },
                Field.Mm("width_mm", "Width on paper: longer text wraps", 1, 5000) with { Optional = true },
            ],
        },
        new("marks", Kind.List, "Tags: a leader with a shelf (the second line of text goes under the shelf) or a number in a circle")
        {
            Optional = true,
            Item =
            [
                new("text", Kind.Text, "What is written"), new("to", Kind.Point, "Start of the shelf or center of the circle [x, y]"),
                new("at", Kind.Point, "What the leader points at [x, y]; without it: only the shelf or circle") { Optional = true },
                new("shape", Kind.Choice, "shelf: a shelf, circle: a circle; usually shelf") { Options = ["shelf", "circle"], Optional = true },
                new("end", Kind.Choice, "How the leader ends; usually none") { Options = ["none", "dot", "arrow"], Optional = true },
            ],
        },
        new("dims", Kind.List, "Dimension strings made of real Revit dimensions: it calculates the numbers itself")
        {
            Optional = true,
            Item =
            [
                new("points", Kind.Contour, "Points between which the dimensions go, in order [x, y]") { Open = true }, new("through", Kind.Point, "Point the dimension line passes through [x, y]"),
                new("along", Kind.Choice, "What to measure along: x, y; not named: from the first point to the last") { Options = ["x", "y"], Optional = true },
                new("labels", Kind.Texts, "Words instead of numbers, in order, \"\" means the number") { Optional = true },
            ],
        },
    ];
    /// <summary>What a drawing is told by, wherever it is told.</summary>
    public static readonly Field[] Body =
    [
        new("scale", Kind.Number, "Drafting view scale: 1: coordinates are in sheet mm (diagrams), 10: in full-size mm, 10 times smaller on the sheet (details). A new view without it gets 1") { Optional = true, Whole = true, Min = 1, Max = 24000 },
        new("layers", Kind.List, "Layers in order, each on top of the previous one: a layer is its formatting and everything drawn with it") { Optional = true, Item = LayerFields },
        FileField("{\"layers\": […]}"),
    ];
    public static Field FileField(string holds) => new("file", Kind.Text, $"Full path to a .json file with the same description: {holds}. For a large drawing your own program writes it there, and the numbers do not pass through the command") { Optional = true };

    public override string Name => "view.draw";
    public override string Group => "annotation";
    public override string Title => "Diagram from data: lines, arcs, hatches, texts, tags and dimensions in one command; a repeat changes only what changed";
    public override string Synonyms => "single line diagram, panel schematic, axonometric diagram, detail from data, wall elevation, schematic, draw by coordinates, "
        + "drawing from json, drawing from file, chart, riser diagram, draw from data";
    public override Field[] Fields =>
    [
        new("view", Kind.Text, $"Drafting view name; if there is none, it is created. Or an existing plan, section, elevation: drawn over it. {Flat.Told}"),
        new("part", Kind.Text, "Name of the drawing in this view if there are several: a repeat changes only its own") { Optional = true },
        .. Body, OverHand,
    ];

    static bool IsLineStyle(Element e) => e is GraphicsStyle { GraphicsStyleType: GraphicsStyleType.Projection, GraphicsStyleCategory.Parent.BuiltInCategory: BuiltInCategory.OST_Lines };

    /// <summary>The same request with what its file tells instead of the name of the file.</summary>
    public static Args Opened(Args a, Field[] fields)
    {
        if (!a.Has("file")) return a;
        var path = a.Text("file");
        if (!Path.IsPathFullyQualified(path)) throw new Refusal("bad_args", "The full path to a .json file is needed", a.Where("file"));
        if (!File.Exists(path)) throw new Refusal("not_found", $"There is no file {path}", a.Where("file"));
        JsonObject whole;
        try { whole = JsonNode.Parse(File.ReadAllText(path), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? throw new JsonException("not an object"); }
        catch (JsonException e) { throw new Refusal("bad_args", $"Cannot read file {path}: {e.Message}", a.Where("file")); }
        foreach (var (name, value) in a.Json)
            if (name == "file") continue;
            else if (whole.ContainsKey(name)) throw new Refusal("bad_args", $"'{name}' is named both in the command and in file {Path.GetFileName(path)}: keep one", a.Where(name));
            else whole[name] = value?.DeepClone();
        return Args.Check(whole, fields.Where(f => f.Name != "file").ToArray(), $"{a.Where("file")}: ");
    }

    protected override void Apply(Edit edit)
    {
        var (work, doc, a) = (edit.Work, edit.Doc, Opened(edit.Args, Fields));
        if (!a.Has("layers")) throw new Refusal("bad_args", "Nothing to draw: name layers or file. To remove what was drawn: layers: []", edit.Args.At);
        var (name, part) = (a.Text("view"), a.TextOr("part") ?? "");
        // A sheet often goes under the same name as the drawing on it.
        var view = work.Find(name, typeof(View), v => v is View { IsTemplate: false } and not ViewSheet, a.Where("view")) as View;
        if (view is null && work.Find(name, typeof(ViewSheet)) is ViewSheet sheet && sheet.Name != name) throw new Refusal("not_supported", "Revit does not draw hatches directly on a sheet: draw in your own view and place it on the sheet (job.sheet)", a.Where("view"));
        if (view is not null && !Flat.Takes(view)) throw new Refusal("not_supported", $"'{name}' is not a flat view, it cannot be drawn on", a.Where("view"));
        var made = view is null;
        var scale = a.Whole("scale", view?.Scale ?? 1);
        var rescaled = view is not null && scale != view.Scale;
        if (rescaled && view is not ViewDrafting) throw new Refusal("bad_args", $"View '{name}' has scale 1:{view!.Scale}: a different one is set by the command of the view itself", a.Where("scale"));
        if (rescaled) Guard(work, view!, a);

        var plan = new Plotter(work, scale, doc.Application.ShortCurveTolerance.Mm());
        var things = plan.Things(a).DistinctBy(t => t.Hash).ToList();
        var was = view is null ? [] : Record(view, part);
        // What stands as it was left goes on standing. What a person has changed or taken away is theirs, unless they gave leave.
        var (over, now) = (a.Flag("over_hand_changes"), was.ToDictionary(r => r.Hash, r => Stands(doc, r)));
        var asked = things.Select(t => t.Hash).ToHashSet();
        var fresh = things.Where(t => !now.TryGetValue(t.Hash, out var stands) || !stands && over).ToList();
        var gone = was.Where(r => asked.Contains(r.Hash) ? !now[r.Hash] && over : now[r.Hash] || over).ToList();
        var left = was.Where(r => !now[r.Hash] && !over).ToList();
        var already = !made && !rescaled && fresh.Count == 0 && gone.Count == 0;
        if (!already)
        {
            edit.Outcome.Drawing = true;
            edit.Do(Title, () =>
            {
                if (view is null)
                {
                    view = (View)ElementKind.Of("drafting_view").Create(work, Args.Check(new JsonObject { ["name"] = name, ["scale"] = (double)scale, ["detail"] = "fine" }, ElementKind.Of("drafting_view").Fields, edit.Args.At));
                    edit.Adopt(view);
                }
                else if (rescaled) view.Scale = scale;
                foreach (var row in gone) edit.Outcome.Gone.UnionWith(Whole(doc, row));
                if (gone.SelectMany(r => r.Uids).Select(doc.GetElement).Where(e => e is not null).Select(e => e.Id).ToList() is { Count: > 0 } dead) doc.Delete(dead);
                plan.Draw(view, fresh);
                var kept = was.Except(gone).Where(r => asked.Contains(r.Hash)).ToDictionary(r => r.Hash);
                var rows = things.Select(t => kept.TryGetValue(t.Hash, out var r) ? r : new Row(t.Hash, Sign(t.Made), t.Made.Select(e => e.UniqueId).ToList())).ToList();
                if (kept.Count > 0) InOrder(view, things, kept);
                foreach (var e in fresh.SelectMany(t => t.Made)) Mark.Write(e, null, Mark.Plain, []);
                Keep(view, part, rows);
            });
        }
        foreach (var kind in fresh.SelectMany(t => t.Made).GroupBy(e => e.GetType())) edit.Outcome.Unseen.Add(kind.First().Id);
        var (uid, count) = (view!.UniqueId, fresh.Sum(t => t.Made.Count));
        edit.Prove(view.Id, $"drawing{(part == "" ? "" : $" '{part}'")}", v =>
        {
            if (v is null || Record((View)v, part).Count != things.Count) throw Mismatch("Drawing", edit.Args.At, things.Count, v is null ? null : Record((View)v, part).Count);
        });
        var paper = view.Outline;
        var row = new JsonObject
        {
            ["view"] = made ? view.Name : work.NameOf(view), ["scale"] = view.Scale, ["already"] = already, ["drawn"] = fresh.Count, ["removed"] = gone.Count(r => !asked.Contains(r.Hash)), ["untouched"] = things.Count - fresh.Count,
            ["elements_made"] = count, ["on_paper_mm"] = Draw.Array(Math.Round((paper.Max.U - paper.Min.U).Mm(), 1), Math.Round((paper.Max.V - paper.Min.V).Mm(), 1)),
        };
        if (made) row["made_view"] = true;
        edit.Row(row);
        if (left.Count > 0) edit.Outcome.Also.Add($"A person edited or removed items drawn by Archi: {left.Count}. Left as the person has them; to restore from the description: over_hand_changes, once the person allows it");
        if (plan.Short > 0) edit.Outcome.Also.Add($"Revit does not draw segments shorter than {doc.Application.ShortCurveTolerance.Mm():0.0#} mm, skipped: {plan.Short}, the first: {plan.FirstShort}. If they are needed, draw larger: scale 10 and coordinates 10 times greater");
        foreach (var note in Lettering.Faults(view, things.SelectMany(t => t.Made).Concat(was.Where(r => asked.Contains(r.Hash)).SelectMany(r => r.Uids).Select(doc.GetElement)).OfType<TextNote>().Where(t => t.IsValidObject))) edit.Outcome.Also.Add(note);
    }

    /// <summary>What stands on the view for one thing of the description, and how it was left.</summary>
    sealed record Row(string Hash, string Sign, List<string> Uids);

    static List<Row> Record(View view, string part)
    {
        // A copy of a view carries the record of its original, and that one names other elements.
        if (Note.Read(view) is not { } note || note[Kept] is not JsonObject all || all["of"]?.ToString() != view.UniqueId || all["parts"]?[part] is not JsonArray rows) return [];
        return rows.Select(r => r!.AsArray().Select(x => x!.ToString()).ToList()).Select(r => new Row(r[0], r[1], r[2..])).ToList();
    }

    static void Keep(View view, string part, List<Row> rows)
    {
        var note = Note.Read(view) ?? [];
        if (note[Kept] is not JsonObject all || all["of"]?.ToString() != view.UniqueId) note[Kept] = all = new JsonObject { ["of"] = view.UniqueId, ["parts"] = new JsonObject() };
        all["parts"]![part] = new JsonArray(rows.Select(r => (JsonNode)new JsonArray([r.Hash, r.Sign, .. r.Uids.Select(u => (JsonNode)u)])).ToArray());
        Note.Write(view, note);
    }

    static bool Stands(Document doc, Row row) => row.Uids.Select(doc.GetElement).ToList() is var all && all.All(e => e is not null) && Sign(all) == row.Sign;

    /// <summary>With the sketches of fills, which go with them: they are no loss to anybody.</summary>
    static IEnumerable<ElementId> Whole(Document doc, Row row) => row.Uids.Select(doc.GetElement).Where(e => e is not null)
        .SelectMany(e => e is FilledRegion ? e.GetDependentElements(new ElementMulticlassFilter([typeof(Sketch), typeof(SketchPlane), typeof(CurveElement)])).Append(e.Id) : [e.Id]);

    /// <summary>How the elements look now, in a few letters: enough to see that a person has moved or rewritten one.</summary>
    static string Sign(IEnumerable<Element> all)
    {
        static string P(XYZ p) => $"{p.X.Mm():0.00} {p.Y.Mm():0.00} {p.Z.Mm():0.00}";
        static string C(Curve c) => c.IsBound ? $"{P(c.GetEndPoint(0))} {P(c.Evaluate(0.5, true))} {P(c.GetEndPoint(1))}" : c is Arc round ? $"{P(round.Center)} {round.Radius.Mm():0.00}" : "";
        return Short(string.Join("|", all.Select(e => e switch
        {
            DetailCurve c => $"{c.LineStyle.Id} {C(c.GeometryCurve)}",
            TextNote t => $"{t.GetTypeId()} {P(t.Coord)} {P(t.BaseDirection)} {t.HorizontalAlignment} {t.VerticalAlignment} {t.Text}",
            FilledRegion r => $"{r.GetTypeId()} {string.Join(" ", r.GetBoundaries().SelectMany(l => l).Select(C))}",
            Dimension d => $"{d.GetTypeId()} {(d.Curve is Line l ? P(l.Origin) : "")} {string.Join(" ", Plotter.Shown(d).Select(s => s.Override))}",
            _ => e.UniqueId,
        })));
    }
    public static string Short(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    /// <summary>
    /// Revit puts what is new over all that lies there. Where the drawing has fills, those that come later in the description are lifted over
    /// it again, run by run.
    /// </summary>
    static void InOrder(View view, List<Thing> things, Dictionary<string, Row> kept)
    {
        var doc = view.Document;
        var first = things.FindIndex(t => !kept.ContainsKey(t.Hash));
        if (first < 0 || !things.Skip(first).Any(t => t.IsFill) || things.Skip(first).All(t => !kept.ContainsKey(t.Hash))) return;
        var seen = new FilteredElementCollector(doc, view.Id).ToElementIds().ToHashSet();
        var (run, old) = (new List<ElementId>(), false);
        void Lift()
        {
            if (run.Count > 0) DetailElementOrderUtils.BringToFront(doc, view, run);
            run = [];
        }
        foreach (var t in things.Skip(first).Where(t => t.IsFill || (t.Curves is not null && t.Then is null)))
        {
            if (old != (old = kept.ContainsKey(t.Hash))) Lift();
            run.AddRange((old ? kept[t.Hash].Uids.Select(doc.GetElement).OfType<Element>() : t.Made).Where(e => e is DetailCurve or FilledRegion).Select(e => e.Id).Where(seen.Contains));
        }
        Lift();
    }

    /// <summary>One thing of the description and the elements drawn for it.</summary>
    sealed class Thing
    {
        public required string Hash;
        /// <summary>Lines go to Revit all together, that is three times quicker.</summary>
        public Func<View, List<Curve>>? Curves;
        public Func<ElementId>? Style;
        public Func<View, Element>? Make;
        /// <summary>What can be made only of lines that are there already.</summary>
        public Func<View, List<Element>, Element>? Then;
        public bool IsFill;
        public List<Element> Made = [];
    }

    /// <summary>Turns the description into elements. Its own numbers are millimetres of the view.</summary>
    sealed class Plotter(Work work, int scale, double least)
    {
        readonly Document doc = work.Doc;
        readonly Dictionary<string, ElementId> ready = [];
        public int Short;
        public string FirstShort = "";

        public IEnumerable<Thing> Things(Args a)
        {
            foreach (var layer in a.List("layers"))
            {
                string Said(params string[] fields) => string.Join(";", fields.Select(f => Plain(layer.Json[f])));
                var (pen, text) = (Said("line", "pen"), Said("text"));
                Func<ElementId> line = () => Line(layer), letters = () => Letters(layer);
                foreach (var f in layer.List("fills"))
                {
                    if (!layer.Has("fill")) throw new Refusal("bad_args", "For a layer with fills name fill: filled region type, hatch pattern or color", layer.At);
                    yield return new Thing { Hash = Key("fill", Said("fill"), pen, Plain(f.Json)), IsFill = true, Make = view => Fill(view, layer, [Path(f, true), .. f.List("holes").Select(h => Path(h, true))], f.At) };
                }
                foreach (var l in layer.List("lines"))
                {
                    var path = Path(l, l.Flag("closed"));
                    if (path.Count > 0) yield return new Thing { Hash = Key("line", pen, Plain(l.Json)), Style = line, Curves = view => On(view, path) };
                }
                foreach (var t in layer.List("texts")) yield return Text(t.Text("text"), t.Point("at"), t.TextOr("align") ?? "left", t.TextOr("valign") ?? "top", t.Has("angle_deg") ? t.Number("angle_deg") : 0, t.Has("width_mm") ? t.Number("width_mm") : null, letters, text, t.At);
                foreach (var m in layer.List("marks")) foreach (var t in Mark(m, layer, line, letters, pen, text)) yield return t;
                foreach (var d in layer.List("dims")) yield return Chain(d, layer, Key("dim", Said("dimension"), Plain(d.Json), $"{scale}"));
            }
        }

        static string Key(params string[] said) => DrawScheme.Short(string.Join("|", said));
        /// <summary>The same values give the same words, however the numbers and the order of the fields are written.</summary>
        static string Plain(JsonNode? node) => node switch
        {
            null => "",
            JsonArray list => $"[{string.Join(",", list.Select(Plain))}]",
            JsonObject o => $"{{{string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{Plain(p.Value)}"))}}}",
            _ => node.GetValueKind() == JsonValueKind.Number ? Math.Round(node.GetValue<double>(), 3).ToString("R") : node.ToString(),
        };

        /// <summary>A line of the description on paper: stretches shorter than Revit can draw are left out, and the next one begins from where the last ended.</summary>
        List<Curve> Path(Args a, bool closed)
        {
            static XYZ P(double x, double y) => new(x, y, 0);
            if (a.Has("points") == (a.Has("at") && a.Has("r_mm"))) throw new Refusal("bad_args", "Name either points or a circle: at and r_mm", a.At);
            if (!a.Has("points"))
            {
                var (c, r) = (a.Point("at"), a.Number("r_mm"));
                if (Math.PI * r < least) { Skip(a); return []; }
                // Two halves: a boundary of a fill cannot be one line without ends.
                return [Arc.Create(P(c.X - r, c.Y), P(c.X + r, c.Y), P(c.X, c.Y - r)), Arc.Create(P(c.X + r, c.Y), P(c.X - r, c.Y), P(c.X, c.Y + r))];
            }
            var p = a.Rows("points");
            double turn = closed ? p.Select((c, i) => c[0] * p[(i + 1) % p.Length][1] - p[(i + 1) % p.Length][0] * c[1]).Sum() : 1;
            var (path, from) = (new List<Curve>(), P(p[0][0], p[0][1]));
            for (int i = 0; i < (closed ? p.Length : p.Length - 1); i++)
            {
                var to = P(p[(i + 1) % p.Length][0], p[(i + 1) % p.Length][1]);
                if (from.DistanceTo(to) < least) { if (!closed || i < p.Length - 1) Skip(a); continue; }
                var bulge = p[i].Length > 2 ? p[i][2] * (turn < 0 ? -1 : 1) : 0;
                var way = (to - from).Normalize();
                path.Add(Math.Abs(bulge) < 0.01 ? Autodesk.Revit.DB.Line.CreateBound(from, to) : Arc.Create(from, to, (from + to) / 2 + new XYZ(way.Y, -way.X, 0) * bulge));
                from = to;
            }
            // The last side of a closed line that was too short is taken up by the one before it.
            if (closed && path.Count > 1 && from.DistanceTo(path[0].GetEndPoint(0)) > 1e-9 && path[^1] is Line last) path[^1] = Autodesk.Revit.DB.Line.CreateBound(last.GetEndPoint(0), path[0].GetEndPoint(0));
            return path;
        }

        void Skip(Args a) { if (Short++ == 0) FirstShort = a.At; }

        static XYZ At(View view, XYZ p) => Flat.At(view, (p.X, p.Y));
        static List<Curve> On(View view, IEnumerable<Curve> path) => path.Select(c => c is Arc
            ? (Curve)Arc.Create(At(view, c.GetEndPoint(0)), At(view, c.GetEndPoint(1)), At(view, c.Evaluate(0.5, true)))
            : Autodesk.Revit.DB.Line.CreateBound(At(view, c.GetEndPoint(0)), At(view, c.GetEndPoint(1)))).ToList();

        ElementId Once(string key, Func<ElementId> find) => ready.TryGetValue(key, out var id) ? id : ready[key] = find();

        ElementId Line(Args layer) => Once("line" + Plain(layer.Json["line"]) + Plain(layer.Json["pen"]), () =>
        {
            if (layer.Has("line") && layer.Has("pen")) throw new Refusal("bad_args", "Name either line or pen", layer.Where("pen"));
            if (layer.Has("line")) return work.Get<GraphicsStyle>(layer, "line").Id;
            if (layer.Group("pen") is { } pen) return LineStyleKind.Like(work, pen).Id;
            return Lines(BuiltInCategory.OST_CurvesThinLines);
        });
        /// <summary>Only the edge of a fill can be left undrawn. A line of that style is printed grey, and hidden it takes its dimension with it.</summary>
        ElementId None => Once("none", () => Lines(BuiltInCategory.OST_InvisibleLines));
        ElementId White => Once("white", () => LineStyleKind.Like(work, Args.Check(new JsonObject { ["weight"] = 1.0, ["color"] = "#FFFFFF" }, LineStyleKind.Pen, "")).Id);
        /// <summary>A style that Revit has in every file.</summary>
        ElementId Lines(BuiltInCategory own) => new FilteredElementCollector(doc).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>()
            .First(s => s.GraphicsStyleType == GraphicsStyleType.Projection && s.GraphicsStyleCategory?.Id == new ElementId(own)).Id;
        ElementId Letters(Args layer) => Once("text" + Plain(layer.Json["text"]), () => layer.Has("text") ? work.Get<TextNoteType>(layer, "text").Id : doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType));

        /// <summary>A type of fill by its own name, by that of a hatch or by a colour.</summary>
        ElementId Filling(string said, string at) => Once("fill" + said, () =>
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            if (all.FirstOrDefault(t => Work.Same(t.Name, said)) is { } own) return own.Id;
            var colour = said.StartsWith('#');
            var hatches = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().ToList();
            var hatch = colour ? hatches.First(h => h.GetFillPattern().IsSolidFill) : hatches.Where(h => Work.Same(h.Name, said)).OrderBy(h => h.GetFillPattern().Target).FirstOrDefault()
                ?? throw new Refusal("not_found", $"The file has no filled region type or hatch pattern '{said}'{Work.Like(all.Select(t => t.Name).Concat(hatches.Select(h => h.Name)), said)}. A color is given as #RRGGBB", at);
            var ink = colour ? Look.Colour(Args.Check(new JsonObject { ["fill"] = said }, [new("fill", Kind.Text, "Color")], at), "fill") : new Color(0, 0, 0);
            var name = colour ? $"Fill {said.ToUpperInvariant()}" : $"Hatch {hatch.Name}";
            if (all.FirstOrDefault(t => Work.Same(t.Name, name)) is { } before) return before.Id;
            var made = (FilledRegionType)all[0].Duplicate(name);
            (made.ForegroundPatternId, made.ForegroundPatternColor, made.BackgroundPatternId, made.IsMasking) = (hatch.Id, ink, ElementId.InvalidElementId, colour);
            return made.Id;
        });

        FilledRegion Fill(View view, Args layer, List<List<Curve>> loops, string at) => Fill(view, layer.Text("fill"), layer.Where("fill"), layer.Has("line") || layer.Has("pen") ? Line(layer) : None, loops, at);
        FilledRegion Fill(View view, string filling, string named, ElementId edge, List<List<Curve>> loops, string at)
        {
            loops = loops.Where(l => l.Count > 1).ToList();
            if (loops.Count == 0) throw new Refusal("bad_args", "The fill contour is smaller than Revit can draw", at);
            try
            {
                var made = FilledRegion.Create(doc, Filling(filling, named), view.Id, loops.Select(l => CurveLoop.Create(On(view, l))).ToList());
                made.SetLineStyleId(edge);
                return made;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("bad_args", $"No fill can be made from this contour: it intersects itself or its holes ({e.Message.Split('\n')[0]})", at); }
        }

        Thing Text(string text, (double X, double Y) at, string align, string valign, double angle, double? width, Func<ElementId> type, string typed, string where) => new()
        {
            Hash = Key("text", typed, text, $"{at.X:0.###} {at.Y:0.###} {align} {valign} {angle:0.###} {width:0.###}"),
            Make = view =>
            {
                var id = type();
                using var options = new TextNoteOptions(id)
                {
                    HorizontalAlignment = Enum.Parse<HorizontalTextAlignment>(align, true), VerticalAlignment = Enum.Parse<VerticalTextAlignment>(valign, true), Rotation = angle * Math.PI / 180,
                };
                if (width is not { } wide) return TextNote.Create(doc, view.Id, Flat.At(view, at), text, options);
                double low = TextElement.GetMinimumAllowedWidth(doc, id), high = TextElement.GetMaximumAllowedWidth(doc, id);
                return wide.Ft() >= low && wide.Ft() <= high ? TextNote.Create(doc, view.Id, Flat.At(view, at), wide.Ft(), text, options)
                    : throw new Refusal("bad_args", $"Text width of this type: from {low.Mm():0} to {high.Mm():0} mm", where + ".width_mm");
            },
        };

        /// <summary>A text covers what is under its box, so it keeps off the line it stands on, mm of paper.</summary>
        const double Off = 0.3;

        IEnumerable<Thing> Mark(Args m, Args layer, Func<ElementId> line, Func<ElementId> letters, string pen, string typed)
        {
            var (to, text, round) = (m.Point("to"), m.Text("text"), m.TextOr("shape") == "circle");
            var rows = text.Split('\n', 2);
            // Its size follows the letters, so it is worked out by the type that stands in the file now.
            var type = layer.Has("text") ? work.Get<TextNoteType>(layer, "text") : doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType));
            var wide = rows.Max(r => new Letters(type).Takes(r).Wide) * scale;
            var (at, shape) = (m.Has("at") ? m.Point("at") : to, new List<Curve>());
            var (tip, start) = (new XYZ(at.X, at.Y, 0), new XYZ(to.X, to.Y, 0));
            if (round)
            {
                var r = Math.Max(4 * scale, wide / 2 + scale);
                shape.Add(Arc.Create(start - XYZ.BasisX * r, start + XYZ.BasisX * r, start - XYZ.BasisY * r));
                shape.Add(Arc.Create(start + XYZ.BasisX * r, start - XYZ.BasisX * r, start + XYZ.BasisY * r));
                if (tip.DistanceTo(start) > r + least) shape.Add(Autodesk.Revit.DB.Line.CreateBound(tip, start + (tip - start).Normalize() * r));
                yield return Text(text, to, "center", "middle", 0, null, letters, typed, m.At);
            }
            else
            {
                var way = to.X >= at.X ? 1 : -1;
                shape.Add(Autodesk.Revit.DB.Line.CreateBound(start, start + XYZ.BasisX * way * (wide + 2 * scale)));
                if (tip.DistanceTo(start) > least) shape.Add(Autodesk.Revit.DB.Line.CreateBound(tip, start));
                for (int i = 0; i < rows.Length; i++) yield return Text(rows[i], (to.X + way * (wide / 2 + scale), to.Y + (i == 0 ? Off : -Off) * scale), "center", i == 0 ? "bottom" : "top", 0, null, letters, typed, m.At);
            }
            var said = Plain(m.Json);
            yield return new Thing { Hash = Key("mark", pen, typed, said, $"{wide:0.00}"), Style = line, Curves = view => On(view, shape) };
            var end = m.TextOr("end") ?? "none";
            if (end == "none" || tip.DistanceTo(start) <= least) yield break;
            var (dir, colour) = ((start - tip).Normalize(), layer.Group("pen")?.TextOr("color") ?? "#000000");
            var side = new XYZ(-dir.Y, dir.X, 0);
            List<Curve> Sharp(params XYZ[] p) => p.Select((q, i) => (Curve)Autodesk.Revit.DB.Line.CreateBound(q, p[(i + 1) % p.Length])).ToList();
            List<Curve> outline = end == "arrow" ? Sharp(tip, tip + (dir * 3 + side * 0.5) * scale, tip + (dir * 3 - side * 0.5) * scale)
                : [Arc.Create(tip - dir * 0.6 * scale, tip + dir * 0.6 * scale, tip + side * 0.6 * scale), Arc.Create(tip + dir * 0.6 * scale, tip - dir * 0.6 * scale, tip - side * 0.6 * scale)];
            yield return new Thing { Hash = Key("end", said, colour, $"{scale}"), IsFill = true, Make = view => Fill(view, colour, m.At, None, [outline], m.At) };
        }

        /// <summary>Revit measures between lines, not points, so each point gets a short white one, and it lies under everything else.</summary>
        Thing Chain(Args d, Args layer, string hash)
        {
            var (points, through) = (d.Contour("points").Select(p => new XYZ(p.X, p.Y, 0)).ToList(), d.Point("through"));
            var along = d.TextOr("along") switch { "x" => XYZ.BasisX, "y" => XYZ.BasisY, _ => points[^1].DistanceTo(points[0]) > least ? (points[^1] - points[0]).Normalize() : throw new Refusal("bad_args", "The first and last points coincide", d.Where("points")) };
            var (across, places) = (new XYZ(-along.Y, along.X, 0), points.Select(p => p.DotProduct(along)).ToList());
            if (places.Zip(places.Skip(1)).Any(p => Math.Abs(p.First - p.Second) < 0.01)) throw new Refusal("bad_args", "Neighboring dimension points are at the same place along the dimension", d.Where("points"));
            var labels = d.Texts("labels");
            if (labels.Length > points.Count - 1) throw new Refusal("bad_args", $"Segments: {points.Count - 1}, labels: {labels.Length}", d.Where("labels"));
            var half = across * Math.Max(0.5 * scale, least * 0.6);
            return new Thing
            {
                Hash = hash, Style = () => White, Curves = view => On(view, points.Select(p => (Curve)Autodesk.Revit.DB.Line.CreateBound(p - half, p + half))),
                Then = (view, stubs) =>
                {
                    var refs = new ReferenceArray();
                    foreach (var s in stubs) refs.Append(((DetailCurve)s).GeometryCurve.Reference);
                    XYZ On(double place) => At(view, along * place + across * new XYZ(through.X, through.Y, 0).DotProduct(across));
                    var line = Autodesk.Revit.DB.Line.CreateBound(On(places.Min()), On(places.Max()));
                    var made = layer.Has("dimension") ? doc.Create.NewDimension(view, line, refs, work.Get<DimensionType>(layer, "dimension")) : doc.Create.NewDimension(view, line, refs);
                    doc.Regenerate();
                    var (shown, want) = (Shown(made).Select(s => s.Value).Order().ToList(), places.Order().Zip(places.Order().Skip(1), (p, q) => q - p).Order().ToList());
                    if (shown.Count != want.Count || shown.Zip(want).Any(p => Math.Abs(p.First - p.Second) > Sheet.LengthTolerance)) throw Mismatch("Dimension", d.At, new JsonArray(want.Select(w => (JsonNode)Math.Round(w, 2)).ToArray()), new JsonArray(shown.Select(w => (JsonNode)Math.Round(w, 2)).ToArray()));
                    for (int i = 0; i < labels.Length; i++)
                        if (labels[i].Length == 0) continue;
                        else if (made.NumberOfSegments > 0) made.Segments.get_Item(i).ValueOverride = labels[i];
                        else made.ValueOverride = labels[i];
                    return made;
                },
            };
        }

        public static IEnumerable<(double Value, string Override)> Shown(Dimension d) => d.NumberOfSegments > 0
            ? d.Segments.Cast<DimensionSegment>().Select(s => (s.Value.GetValueOrDefault().Mm(), s.ValueOverride)) : [(d.Value.GetValueOrDefault().Mm(), d.ValueOverride)];

        /// <summary>Everything in its order: lines that follow each other go together, and what stands on them comes last.</summary>
        public void Draw(View view, List<Thing> things)
        {
            var (batch, asked) = (new List<(Thing Of, Curve Line)>(), new List<(Element Made, Curve Asked, ElementId Style)>());
            void Flush()
            {
                if (batch.Count == 0) return;
                var array = new CurveArray();
                foreach (var (_, line) in batch) array.Append(line);
                foreach (var ((of, line), made) in batch.Zip(doc.Create.NewDetailCurveArray(view, array).Cast<DetailCurve>()))
                {
                    var style = of.Style!();
                    made.LineStyle = doc.GetElement(style);
                    of.Made.Add(made);
                    asked.Add((made, line, style));
                }
                batch.Clear();
            }
            foreach (var t in things)
                if (t.Curves is not null) batch.AddRange(t.Curves(view).Select(c => (t, c)));
                else
                {
                    if (t.IsFill) Flush();
                    t.Made.Add(t.Make!(view));
                }
            Flush();
            doc.Regenerate();
            var stubs = things.Where(t => t.Then is not null).SelectMany(t => t.Made).Select(e => e.Id).ToList();
            foreach (var t in things.Where(t => t.Then is not null)) t.Made.Add(t.Then!(view, t.Made));
            if (stubs.Count > 0 && stubs.Intersect(new FilteredElementCollector(doc, view.Id).ToElementIds()).ToList() is { Count: > 0 } under) DetailElementOrderUtils.SendToBack(doc, view, under);
            foreach (var (made, line, style) in asked)
                if (made is not DetailCurve { GeometryCurve: { } got } c || Apart(got, line) > Sheet.LengthTolerance) throw Mismatch("Line", "", Ends(line), made is DetailCurve { GeometryCurve: { } wrong } ? Ends(wrong) : null);
                // Revit has several styles of one kind of lines, and gives back another of them.
                else if (Sort(c.LineStyle) != Sort(doc.GetElement(style))) throw Mismatch("Line style", "", doc.GetElement(style).Name, c.LineStyle.Name);
        }

        static ElementId? Sort(Element style) => (style as GraphicsStyle)?.GraphicsStyleCategory?.Id;
        static double Apart(Curve a, Curve b) => new[] { 0, 0.5, 1 }.Max(t => a.Evaluate(t, true).DistanceTo(b.Evaluate(t, true))).Mm();
        static JsonArray Ends(Curve c) => new(Facts.Mm(c.GetEndPoint(0)), Facts.Mm(c.GetEndPoint(1)));
    }
}

/// <summary>What is wrong with the texts of a view as they come out on paper.</summary>
static class Lettering
{
    /// <summary>Letters of 2.5 mm are the least that drawings are written by; those of 1.8 mm are not read on a copy.</summary>
    public const double Least = 2.5;

    public static double Size(Element? type) => type?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble().Mm() ?? 0;

    /// <summary>Pairs of texts that lie over each other.</summary>
    public static List<(TextNote A, TextNote B)> Over(View view, IEnumerable<TextNote> texts)
    {
        var boxes = texts.Select(t => (Text: t, Box: Corners(view, t))).Select(t => (t.Text, t.Box, Left: t.Box.Min(p => p.X), Right: t.Box.Max(p => p.X))).OrderBy(t => t.Left).ToList();
        var over = new List<(TextNote, TextNote)>();
        for (int i = 0; i < boxes.Count; i++)
            for (int j = i + 1; j < boxes.Count && boxes[j].Left < boxes[i].Right; j++)
                if (Meet(boxes[i].Box, boxes[j].Box)) over.Add((boxes[i].Text, boxes[j].Text));
        return over;
    }

    /// <summary>What the letters of a text take on a sheet, mm.</summary>
    public static PaperBox Box(View sheet, TextNote t) => Corners(sheet, t) is var c ? new(c.Min(p => p.X), c.Min(p => p.Y), c.Max(p => p.X), c.Max(p => p.Y)) : default;

    public static string Cut(TextNote t) => t.Text.Trim().Replace('\r', ' ') is var s && s.Length > 30 ? s[..30] + "…" : s;

    public static IEnumerable<string> Faults(View view, IEnumerable<TextNote> texts)
    {
        var all = texts.ToList();
        if (Over(view, all) is { Count: > 0 } over) yield return $"Texts overlap, pairs: {over.Count}: {string.Join("; ", over.Take(6).Select(p => $"'{Cut(p.A)}' and '{Cut(p.B)}'"))}";
        if (all.Select(t => t.TextNoteType).DistinctBy(t => t.Id).Where(t => Size(t) < Least - 0.01).ToList() is { Count: > 0 } small)
            yield return $"Small text, less than {Least:0.0} mm on paper: {string.Join(", ", small.Select(t => $"{t.Name} – {Size(t):0.0#}"))}";
    }

    /// <summary>The letters themselves without the air Revit leaves above and below a line, in millimetres of paper.</summary>
    static XYZ[] Corners(View view, TextNote t)
    {
        var (along, up, size) = (t.BaseDirection, t.UpDirection, Size(t.TextNoteType));
        var at = new XYZ(t.Coord.DotProduct(view.RightDirection), t.Coord.DotProduct(view.UpDirection), 0) * (1.0.Mm() / Math.Max(1, view.Scale));
        XYZ Flatten(XYZ v) => new(v.DotProduct(view.RightDirection), v.DotProduct(view.UpDirection), 0);
        var (x, y, wide, high) = (Flatten(along), Flatten(up), t.Width.Mm(), t.Height.Mm());
        double left = t.HorizontalAlignment switch { HorizontalTextAlignment.Center => -wide / 2, HorizontalTextAlignment.Right => -wide, _ => 0 };
        double top = t.VerticalAlignment switch { VerticalTextAlignment.Middle => high / 2, VerticalTextAlignment.Bottom => high, _ => 0 };
        double low = top - high + size * 0.3;
        top -= size * 0.25;
        return [at + x * left + y * low, at + x * (left + wide) + y * low, at + x * (left + wide) + y * top, at + x * left + y * top];
    }

    /// <summary>Two rectangles, turned as they may be, have a place in common deeper than a hair.</summary>
    static bool Meet(XYZ[] a, XYZ[] b) => new[] { a[1] - a[0], a[3] - a[0], b[1] - b[0], b[3] - b[0] }.Where(w => w.GetLength() > 1e-9).Select(w => w.Normalize()).All(w =>
        Math.Min(a.Max(p => p.DotProduct(w)), b.Max(p => p.DotProduct(w))) - Math.Max(a.Min(p => p.DotProduct(w)), b.Min(p => p.DotProduct(w))) > 0.2);
}
