using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What the kinds of this file and materials have in common: colours, dashes, patterns.</summary>
static class Look
{
    public static string? Hex(Color? c) => c is { IsValid: true } ? $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}" : null;

    public static Color Colour(Args a, string field) => a.Text(field) is { Length: 7 } s && s[0] == '#' && int.TryParse(s.AsSpan(1), NumberStyles.HexNumber, null, out int c)
        ? new((byte)(c >> 16), (byte)(c >> 8), (byte)c) : throw new Refusal("bad_args", $"Color '{a.Text(field)}' is not in the form #RRGGBB", a.Where(field));

    public static Field ColourField(string name, string title) => new(name, Kind.Text, title + ", for example #9AA0A6") { Optional = true, AnyCase = true };

    /// <summary>A line of dashes always goes stroke, gap, stroke, gap, so they are given in pairs. A stroke of no length is a dot.</summary>
    public static Field Dashes(string name, string title) => new(name, Kind.List, title) { Item = [Field.Mm("dash_mm", "Dash, 0: a dot", 0), Field.Mm("gap_mm", "Space after it", 0)] };
    public static JsonObject Dash(double dash, double gap) => new() { ["dash_mm"] = dash.Mm(), ["gap_mm"] = gap.Mm() };

    /// <summary>Reads a reference that may be none on purpose. Nothing is returned when it is not named.</summary>
    public static ElementId? Ref<T>(Work work, Args a, string field, ElementId none) where T : Element => !a.Names(field) ? null : a.Has(field) ? work.Get<T>(a, field).Id : none;
    public static string? Uid(Work work, ElementId id) => work.Doc.GetElement(id)?.UniqueId;
}

sealed class LinePatternKind : ElementKind
{
    public override string Name => "line_pattern";
    public override string Group => "annotation";
    public override string Title => "line pattern: dashes, dots and spaces";
    public override string Synonyms => "dashed, dash-dot, dotted line, dashed line, line pattern";
    public override Type UniqueByName => typeof(LinePatternElement);
    public override bool Is(Element e) => e is LinePatternElement;
    public override Field[] Fields => [new("name", Kind.Text, "Name"), Look.Dashes("dashes", "Dashes in order, sizes on paper")];

    public override JsonObject Read(Work work, Element e)
    {
        var dashes = new JsonArray();
        LinePatternSegment? stroke = null;
        foreach (var s in ((LinePatternElement)e).GetLinePattern().GetSegments().Append(null))
        {
            var gap = s?.Type == LinePatternSegmentType.Space;
            if (stroke is not null || gap) dashes.Add((JsonNode)Look.Dash(stroke?.Type == LinePatternSegmentType.Dash ? stroke.Length : 0, gap ? s!.Length : 0));
            stroke = gap ? null : s;
        }
        return new() { ["name"] = e.Name, ["dashes"] = dashes };
    }

    public override Element Create(Work work, Args a) => LinePatternElement.Create(work.Doc, Pattern(a));

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("dashes")) ((LinePatternElement)e).SetLinePattern(Pattern(a));
        Rename(e, a);
        return true;
    }

    static LinePattern Pattern(Args a)
    {
        var pattern = new LinePattern(a.Text("name"));
        pattern.SetSegments(a.List("dashes").SelectMany(d => new LinePatternSegment[]
        {
            d.Number("dash_mm") > 0 ? new(LinePatternSegmentType.Dash, d.Number("dash_mm").Ft()) : new(LinePatternSegmentType.Dot, 0), new(LinePatternSegmentType.Space, d.Number("gap_mm").Ft()),
        }).ToList());
        return pattern;
    }
}

sealed class FillPatternKind : ElementKind
{
    static readonly (string, FillPatternTarget)[] Sorts = [("drafting", FillPatternTarget.Drafting), ("model", FillPatternTarget.Model)];
    const string Solid = "solid fill";

    public override string Name => "fill_pattern";
    public override string Group => "annotation";
    public override string Title => "fill pattern: made of any number of grids of parallel lines";
    public override string Synonyms => "hatch drawing, hatch sample, hatch pattern, change hatch, concrete hatch, brick hatch, tile hatch, tile layout pattern, "
        + "brick pattern";
    public override Type UniqueByName => typeof(FillPatternElement);
    public override bool Is(Element e) => e is FillPatternElement;
    public override Element? Twin(Work work, Args a) => FillPatternElement.GetFillPatternElementByName(work.Doc, Sorts.Of(a.Text("sort")), a.Text("name"));
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("sort", Kind.Choice, "drafting: a drafting pattern, sizes on paper (sections, legends); model: in building dimensions (tile, brick, board)") { Options = Sorts.Keys() },
        new("lines", Kind.List, "Line grids, as in .pat files")
        {
            Item =
            [
                new("angle_deg", Kind.Number, "Angle, degrees") { Min = -360, Max = 360 }, Field.Mm("offset_mm", "Spacing between the lines of the grid"),
                Field.Numbers("origin_mm", 2, "Origin of the first line [x, y], mm") with { Optional = true }, Field.Mm("shift_mm", "Shift of the dashes of each next line along it") with { Optional = true },
                Look.Dashes("dashes", "Dashes; if not given, the line is solid") with { Optional = true },
            ],
        },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var p = ((FillPatternElement)e).GetFillPattern();
        var lines = p.GetFillGrids().Select(g =>
        {
            var s = g.GetSegments();
            return (JsonNode)new JsonObject
            {
                ["angle_deg"] = Wire.Tidy(g.Angle * 180 / Math.PI), ["offset_mm"] = g.Offset.Mm(), ["origin_mm"] = Draw.Array(g.Origin.U.Mm(), g.Origin.V.Mm()), ["shift_mm"] = g.Shift.Mm(),
                ["dashes"] = new JsonArray(Enumerable.Range(0, s.Count / 2).Select(i => (JsonNode)Look.Dash(s[2 * i], s[2 * i + 1])).ToArray()),
            };
        });
        return new() { ["name"] = e.Name, ["sort"] = Sorts.Key(p.Target), ["lines"] = p.IsSolidFill ? Solid : new JsonArray(lines.ToArray()) };
    }

    public override Element Create(Work work, Args a) => FillPatternElement.Create(work.Doc, Pattern(a, FillPatternHostOrientation.ToView));

    public override bool Change(Work work, Element e, Args a)
    {
        var element = (FillPatternElement)e;
        if (a.New("sort")) throw new Refusal("not_supported", "Revit does not turn a drafting pattern into a model one or back: create a new one", a.Where("sort"));
        if (a.New("lines")) element.SetFillPattern(Pattern(a, element.GetFillPattern().HostOrientation));
        Rename(e, a);
        return true;
    }

    static FillPattern Pattern(Args a, FillPatternHostOrientation orientation)
    {
        var pattern = new FillPattern(a.Text("name"), Sorts.Of(a.Text("sort")), orientation);
        pattern.SetFillGrids(a.List("lines").Select(l =>
        {
            if (l.Number("offset_mm") == 0) throw new Refusal("bad_args", "There must be a distance between the lines of a grid", l.Where("offset_mm"));
            var grid = new FillGrid { Angle = l.Number("angle_deg") * Math.PI / 180, Offset = l.Number("offset_mm").Ft() };
            if (l.Has("origin_mm")) grid.Origin = l.Point("origin_mm") is var (x, y) ? new UV(x.Ft(), y.Ft()) : UV.Zero;
            if (l.Has("shift_mm")) grid.Shift = l.Number("shift_mm").Ft();
            if (l.Has("dashes")) grid.SetSegments(l.List("dashes").SelectMany(d => new[] { d.Number("dash_mm").Ft(), d.Number("gap_mm").Ft() }).ToList());
            return grid;
        }).ToList());
        return pattern;
    }
}

/// <summary>How the lines of a category are drawn. Revit keeps it in the category, and the element that stands for it is its graphics style.</summary>
abstract class StyleKind : ElementKind
{
    public override string Group => "annotation";
    public override Type UniqueByName => typeof(GraphicsStyle);
    public override bool Is(Element e) => e is GraphicsStyle { GraphicsStyleType: GraphicsStyleType.Projection, GraphicsStyleCategory: { } c } && Mine(c);
    protected abstract bool Mine(Category c);
    protected static bool IsLines(Category? c) => c?.BuiltInCategory == BuiltInCategory.OST_Lines;

    protected static readonly Field[] Common =
    [
        new("weight", Kind.Number, "Line weight: pen number from 1 to 16") { Optional = true, Whole = true, Min = 1, Max = 16 },
        Look.ColourField("color", "Color"),
        Field.Ref<LinePatternElement>("pattern", "Line pattern, null: solid") with { Optional = true, None = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var c = ((GraphicsStyle)e).GraphicsStyleCategory;
        return new() { ["name"] = c.Name, ["weight"] = c.GetLineWeight(GraphicsStyleType.Projection), ["color"] = Look.Hex(c.LineColor), ["pattern"] = Look.Uid(work, c.GetLinePatternId(GraphicsStyleType.Projection)) };
    }

    protected static Element Under(Work work, Category parent, Args a)
    {
        if (!NamingUtils.IsValidName(a.Text("name"))) throw new Refusal("bad_args", $"The name '{a.Text("name")}' has characters that Revit does not accept", a.Where("name"));
        var made = work.Doc.Settings.Categories.NewSubcategory(parent, a.Text("name"));
        work.Doc.Regenerate();
        return made.GetGraphicsStyle(GraphicsStyleType.Projection);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var c = ((GraphicsStyle)e).GraphicsStyleCategory;
        if (!a.ForNew && a.New("name")) throw new Refusal("not_supported", "Revit does not let programs rename a style: create a new one, move the lines to it and delete the old one", a.Where("name"));
        if (a.New("weight")) c.SetLineWeight(a.Whole("weight", 1), GraphicsStyleType.Projection);
        if (a.New("color")) c.LineColor = Look.Colour(a, "color");
        if (a.New("pattern")) c.SetLinePatternId(Look.Ref<LinePatternElement>(work, a, "pattern", LinePatternElement.GetSolidPatternId())!, GraphicsStyleType.Projection);
        return true;
    }
}

sealed class LineStyleKind : StyleKind
{
    public override string Name => "line_style";
    public override string Title => "line style";
    public override string Synonyms => "line weight, line color, dashed line, hidden line, thin line, centerline, red line on drawing";
    protected override bool Mine(Category c) => IsLines(c.Parent);
    public override Field[] Fields => [new("name", Kind.Text, "Name"), .. Common];
    /// <summary>A style by its looks alone, for whoever draws and needs no name for it.</summary>
    public static readonly Field[] Pen = Common;

    public override Element Create(Work work, Args a)
    {
        var made = Under(work, Category.GetCategory(work.Doc, BuiltInCategory.OST_Lines), a);
        Change(work, made, a);
        return made;
    }

    /// <summary>The style that looks so: one that was made for these looks before, or a new one, called by them.</summary>
    public static Element Like(Work work, Args pen)
    {
        var (kind, weight, color, pattern) = (Of("line_style"), pen.Whole("weight", 1), pen.Has("color") ? Look.Hex(Look.Colour(pen, "color"))! : "#000000", pen.Has("pattern") ? work.Get<LinePatternElement>(pen, "pattern") : null);
        var name = $"Pen {weight} {color}{(pattern is null ? "" : " " + pattern.Name)}";
        if (work.Find(name, typeof(GraphicsStyle), kind.Is) is { } old) return old;
        var made = kind.Create(work, Args.Check(new JsonObject { ["name"] = name, ["weight"] = (double)weight, ["color"] = color, ["pattern"] = pattern?.UniqueId }, kind.Fields, pen.At));
        work.Saw(made, null, kind, kind.TryRead(work, made));
        return made;
    }
}

sealed class ObjectStyleKind : StyleKind
{
    public override string Name => "object_style";
    public override string Title => "object style: how a category or its subcategory is drawn";
    public override string Synonyms => "category line weights, lineweight, thick lines on drawing, line weight on plan, line boldness, thin lines on plan, line thickness";
    protected override bool Mine(Category c) => !IsLines(c) && !IsLines(c.Parent);
    public override Element? Twin(Work work, Args a) => Of(work, a, a.TextOr("name"))?.GetGraphicsStyle(GraphicsStyleType.Projection);
    public override Field[] Fields =>
    [
        new("category", Kind.Text, "Category, as in Revit or OST_…") { Alike = (w, asked, got) => Terms.Categories(w.Doc, asked, "").Intersect(Terms.Categories(w.Doc, got.ToString(), "")).Any() },
        new("name", Kind.Text, "Subcategory. If not given, the category itself") { Optional = true, None = true },
        .. Common,
        new("cut_weight", Kind.Number, "Cut line weight: pen number from 1 to 16") { Optional = true, Whole = true, Min = 1, Max = 16 },
        Field.Ref<Material>("material", "Material, if the element itself has none given") with { Optional = true, None = true },
    ];

    static Category? Of(Work work, Args a, string? sub)
    {
        var parents = Terms.Categories(work.Doc, a.Text("category"), a.Where("category")).Select(id => Category.GetCategory(work.Doc, id)).Where(c => c is not null && c.Parent is null).ToList();
        if (parents.Count != 1) throw new Refusal(parents.Count == 0 ? "not_found" : "ambiguous", $"Category '{a.Text("category")}' must be a single one, found: {parents.Count}. Name it OST_…", a.Where("category"));
        return sub is null ? parents[0] : parents[0].SubCategories.Cast<Category>().FirstOrDefault(c => Work.Same(c.Name, sub));
    }

    public override JsonObject Read(Work work, Element e)
    {
        var (read, c) = (base.Read(work, e), ((GraphicsStyle)e).GraphicsStyleCategory);
        read["category"] = (c.Parent ?? c).Name;
        if (c.Parent is null) read["name"] = null;
        read["cut_weight"] = c.IsCuttable ? c.GetLineWeight(GraphicsStyleType.Cut) : null;
        read["material"] = c.CategoryType == CategoryType.Model ? c.Material?.UniqueId : null;
        return read;
    }

    public override Element Create(Work work, Args a)
    {
        var made = Under(work, Of(work, a, null)!, a);
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (!a.ForNew && a.New("category")) throw new Refusal("not_supported", "Revit does not move a subcategory: create a new one", a.Where("category"));
        base.Change(work, e, a);
        var c = ((GraphicsStyle)e).GraphicsStyleCategory;
        if (a.New("cut_weight"))
        {
            if (!c.IsCuttable) throw new Refusal("bad_args", $"'{c.Name}' is not drawn in cut", a.Where("cut_weight"));
            c.SetLineWeight(a.Whole("cut_weight", 1), GraphicsStyleType.Cut);
        }
        if (a.New("material")) c.Material = a.Has("material") ? work.Get<Material>(a, "material") : null;
        return true;
    }
}
