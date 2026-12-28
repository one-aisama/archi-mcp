using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Colouring of rooms, areas, pipes and ducts by one of their parameters. Revit makes a new one only as a copy.</summary>
sealed class ColorSchemeKind : ElementKind
{
    public static readonly (string Key, BuiltInCategory Category)[] Painted =
    [
        ("rooms", BuiltInCategory.OST_Rooms), ("areas", BuiltInCategory.OST_Areas), ("spaces", BuiltInCategory.OST_MEPSpaces),
        ("zones", BuiltInCategory.OST_HVAC_Zones), ("pipes", BuiltInCategory.OST_PipeCurves), ("ducts", BuiltInCategory.OST_DuctCurves),
    ];

    public override string Name => "color_scheme";
    public override string Group => "rooms";
    public override string Title => "color scheme (colors are set by color_scheme.colors, it is put on a view by color_scheme.apply and color_legend)";
    public override string Synonyms => "color fill, colored plan, color rooms, room colors, color by department, "
        + "department plan, color scheme, colour scheme, colour plan, color ducts by system";
    public override Type UniqueByName => typeof(ColorFillScheme);
    public override bool Is(Element e) => e is ColorFillScheme;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Scheme name"),
        new("category", Kind.Choice, "What it colors; set at creation") { Options = Painted.Keys() },
        new("area_scheme", Kind.Text, "For areas: the area scheme name") { Optional = true },
        new("parameter", Kind.Text, "The parameter by whose values the color is set, as it is called in Revit (Name, Department)") { Optional = true },
        new("title", Kind.Text, "Legend title") { Optional = true },
    ];

    static BuiltInCategory CategoryOf(ColorFillScheme s) => (BuiltInCategory)s.CategoryId.Value;

    public static string ParameterName(Document doc, ElementId id) =>
        id.Value < 0 ? LabelUtils.GetLabelFor((BuiltInParameter)id.Value) : doc.GetElement(id)?.Name ?? id.Value.ToString();

    public override JsonObject Read(Work work, Element e)
    {
        var s = (ColorFillScheme)e;
        return new()
        {
            ["name"] = s.Name, ["category"] = Painted.Key(CategoryOf(s)),
            ["area_scheme"] = work.Doc.GetElement(s.AreaSchemeId)?.Name, ["parameter"] = ParameterName(work.Doc, s.ParameterDefinition), ["title"] = s.Title,
        };
    }

    public override Element Create(Work work, Args a)
    {
        var (name, category) = (a.Text("name"), Painted.Of(a.Text("category")));
        var alike = new FilteredElementCollector(work.Doc).OfClass(typeof(ColorFillScheme)).Cast<ColorFillScheme>().Where(s => CategoryOf(s) == category).ToList();
        if (category == BuiltInCategory.OST_Areas && a.Has("area_scheme")) alike = alike.Where(s => Work.Same(work.Doc.GetElement(s.AreaSchemeId)?.Name ?? "", a.Text("area_scheme"))).ToList();
        // A copy of a scheme by values that already goes by the asked parameter needs the least changing.
        var from = alike.OrderBy(s => s.IsByRange).ThenBy(s => a.Has("parameter") && !Work.Same(ParameterName(work.Doc, s.ParameterDefinition), a.Text("parameter"))).FirstOrDefault() ?? throw new Refusal("not_supported", $"The file has no such scheme at all, and Revit makes a new one only as a copy of an existing one", a.Where(a.Has("area_scheme") ? "area_scheme" : "category"));
        if (!from.IsValidSchemeName(name)) throw new Refusal("bad_args", $"The name '{name}' is taken or Revit does not accept it", a.Where("name"));
        var made = (ColorFillScheme)work.Doc.GetElement(from.Duplicate(name));
        Set(work, made, a);
        return made;
    }

    static void Set(Work work, ColorFillScheme s, Args a)
    {
        if (a.New("parameter"))
        {
            var supported = s.GetSupportedParameterIds();
            var id = supported.FirstOrDefault(i => Work.Same(ParameterName(work.Doc, i), a.Text("parameter")))
                ?? throw new Refusal("not_found", $"This scheme cannot color by '{a.Text("parameter")}'. There are: {string.Join(", ", supported.Select(i => ParameterName(work.Doc, i)).Order())}", a.Where("parameter"));
            if (s.ParameterDefinition != id)
            {
                // Told once more that it goes by values, a scheme that does so already is refused.
                if (s.IsByRange) s.IsByRange = false;
                s.ParameterDefinition = id;
            }
        }
        if (a.New("title")) s.Title = a.Text("title");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("category") || a.New("area_scheme")) throw new Refusal("not_supported", "What an existing scheme colors cannot be changed: create another one", a.Where(a.New("category") ? "category" : "area_scheme"));
        if (a.New("name")) Rename(e, a);
        Set(work, (ColorFillScheme)e, a);
        return true;
    }
}

/// <summary>Gives values of a scheme their colours.</summary>
sealed class ColorSchemeColors : EditCommand
{
    public override string Name => "color_scheme.colors";
    public override string Group => "rooms";
    public override string Title => "Set colors for values of a color scheme; the other values stay";
    public override string Synonyms => "change fill colors, edit color scheme, scheme colors, set colors, value colors";
    public override Field[] Fields =>
    [
        new("scheme", Kind.Text, "Color scheme name"),
        new("entries", Kind.List, "Values and their colors")
        {
            Item =
            [
                new("value", Kind.Text, "A value of the scheme parameter, as seen in Revit"), new("color", Kind.Text, "Color #RRGGBB"),
                new("caption", Kind.Text, "Caption in the legend") { Optional = true },
            ],
        },
        OverHand,
    ];

    static string Hex(Color c) => $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}";

    static Color Parse(Args a)
    {
        var text = a.Text("color").TrimStart('#');
        return text.Length == 6 && int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var n)
            ? new Color((byte)(n >> 16), (byte)(n >> 8), (byte)n) : throw new Refusal("bad_args", "A color is written as #RRGGBB", a.Where("color"));
    }

    static string ValueOf(Document doc, ColorFillSchemeEntry entry) => entry.StorageType switch
    {
        StorageType.String => entry.GetStringValue(),
        StorageType.Integer => entry.GetIntegerValue().ToString(),
        StorageType.ElementId => doc.GetElement(entry.GetElementIdValue())?.Name ?? "",
        _ => entry.GetDoubleValue().ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var scheme = edit.Work.Find(a.Text("scheme"), typeof(ColorFillScheme), at: a.Where("scheme")) as ColorFillScheme
            ?? throw new Refusal("not_found", $"There is no color scheme '{a.Text("scheme")}'. There are: {string.Join("; ", new FilteredElementCollector(edit.Doc).OfClass(typeof(ColorFillScheme)).Select(s => s.Name))}", a.Where("scheme"));
        Guard(edit.Work, scheme, a, a.Where("scheme"));
        edit.Outcome.Own.Add(scheme.Id);
        if (scheme.IsByRange) throw new Refusal("not_supported", "Archi does not fill a by-range scheme, only a by-value one", a.Where("scheme"));
        if (scheme.StorageType == StorageType.Double) throw new Refusal("not_supported", "Archi does not enter numeric values with units into a scheme", a.Where("scheme"));
        var asked = a.List("entries").Select(x => (Args: x, Value: x.Text("value"), Color: Parse(x), Caption: x.TextOr("caption"))).ToList();
        ColorFillSchemeEntry? Held(ColorFillScheme s, string value) => s.GetEntries().FirstOrDefault(e => Work.Same(ValueOf(edit.Doc, e), value));
        bool Fits(ColorFillScheme s, string value, Color color, string? caption) =>
            Held(s, value) is { } now && Hex(now.Color) == Hex(color) && (caption is null || now.Caption == caption);

        var already = asked.All(x => Fits(scheme, x.Value, x.Color, x.Caption));
        if (!already)
            edit.Do(Title, () =>
            {
                foreach (var (item, value, color, caption) in asked)
                {
                    if (Fits(scheme, value, color, caption)) continue;
                    var held = Held(scheme, value);
                    var entry = held ?? new ColorFillSchemeEntry(scheme.StorageType);
                    if (held is null)
                    {
                        if (scheme.StorageType == StorageType.String) entry.SetStringValue(value);
                        else if (scheme.StorageType == StorageType.Integer && int.TryParse(value, out var whole)) entry.SetIntegerValue(whole);
                        else throw new Refusal("not_found", $"There is no value '{value}' in the scheme, and only text and integers can be added", item.Where("value"));
                    }
                    entry.Color = color;
                    if (caption is not null) entry.Caption = caption;
                    if (held is null) scheme.AddEntry(entry);
                    else scheme.UpdateEntry(entry);
                }
            });
        edit.Prove(scheme.Id, "colors", now =>
        {
            foreach (var x in asked)
                if (!Fits((ColorFillScheme)now!, x.Value, x.Color, x.Caption)) throw Mismatch($"Color of value '{x.Value}'", x.Args.At, Hex(x.Color), Held((ColorFillScheme)now!, x.Value) is { } e ? Hex(e.Color) : null);
        });
        edit.Row(new JsonObject
        {
            ["scheme"] = scheme.Name, ["already"] = already,
            ["entries"] = new JsonArray(scheme.GetEntries().Take(100).Select(e => (JsonNode)new JsonObject { ["value"] = ValueOf(edit.Doc, e), ["color"] = Hex(e.Color), ["used"] = e.IsInUse }).ToArray()),
        });
    }
}

/// <summary>Which scheme colours a view.</summary>
sealed class ColorSchemeApply : EditCommand
{
    public override string Name => "color_scheme.apply";
    public override string Group => "rooms";
    public override string Title => "Color a view with a color scheme or remove the coloring";
    public override string Synonyms => "colored plan, remove color fill, color fill, color by room, show coloring on plan";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View"), new("scheme", Kind.Text, "Color scheme name; null — remove") { None = true },
        new("category", Kind.Choice, "When removing: what was colored") { Optional = true, Options = ColorSchemeKind.Painted.Keys() },
        OverHand,
    ];

    public static ColorFillScheme Scheme(Work work, Args a) =>
        work.Find(a.Text("scheme"), typeof(ColorFillScheme), at: a.Where("scheme")) as ColorFillScheme
        ?? throw new Refusal("not_found", $"There is no color scheme '{a.Text("scheme")}'", a.Where("scheme"));

    /// <summary>Refuses a view that this scheme cannot colour.</summary>
    public static void CheckView(View view, ColorFillScheme scheme, Args a)
    {
        if (!view.SupportedColorFillCategoryIds().Contains(scheme.CategoryId)) throw new Refusal("not_supported", $"View '{view.Name}' is not colored by such a scheme", a.Where("view"));
        if (view is ViewPlan { AreaScheme: { } areas } && scheme.AreaSchemeId != areas.Id) throw new Refusal("not_supported", $"The scheme is not of the same area scheme as plan '{view.Name}'", a.Where("scheme"));
    }

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var view = edit.Work.Get<View>(a, "view");
        var scheme = a.Has("scheme") ? Scheme(edit.Work, a) : null;
        if (scheme is null && !a.Has("category")) throw new Refusal("bad_args", "To remove the coloring, name category", a.Where("category"));
        var category = scheme?.CategoryId ?? new ElementId(ColorSchemeKind.Painted.Of(a.Text("category")));
        if (scheme is not null) CheckView(view, scheme, a);
        else if (!view.SupportedColorFillCategoryIds().Contains(category)) throw new Refusal("not_supported", $"This is not colored in view '{view.Name}'", a.Where("category"));
        Guard(edit.Work, view, a, a.Where("view"));
        edit.Outcome.Own.Add(view.Id);
        var target = scheme?.Id ?? ElementId.InvalidElementId;
        var already = view.GetColorFillSchemeId(category) == target;
        if (!already) edit.Do(Title, () => view.SetColorFillSchemeId(category, target));
        edit.Prove(view.Id, "coloring", now => { if (((View)now!).GetColorFillSchemeId(category) != target) throw Mismatch("View coloring", a.At, a.TextOr("scheme"), "another"); });
        edit.Row(new JsonObject { ["view"] = view.Name, ["scheme"] = scheme?.Name, ["already"] = already });
    }
}

sealed class ColorLegendKind : ElementKind
{
    public override string Name => "color_legend";
    public override string Group => "rooms";
    public override string Title => "color scheme legend on a view; it also colors the view with this scheme";
    public override string Synonyms => "what plan colors mean, color fill legend, color legend, room color key, scheme legend";
    public override bool Is(Element e) => e is ColorFillLegend;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "View"), new("scheme", Kind.Text, "Color scheme name") { Alike = (work, asked, got) => work.Find(asked, typeof(ColorFillScheme))?.UniqueId == got.GetValue<string>() },
        new("at_mm", Kind.Point, $"Top left corner of the legend [x, y], mm. {Flat.Told}") { Moves = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (legend, view) = ((ColorFillLegend)e, (View)work.Doc.GetElement(e.OwnerViewId));
        return new()
        {
            ["view"] = view.UniqueId, ["scheme"] = work.Doc.GetElement(view.GetColorFillSchemeId(legend.ColorFillCategoryId))?.UniqueId,
            ["at_mm"] = Flat.Point(view, legend.Origin),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var view = work.Get<View>(a, "view");
        var scheme = ColorSchemeApply.Scheme(work, a);
        ColorSchemeApply.CheckView(view, scheme, a);
        Paint(work, view, scheme, a);
        return ColorFillLegend.Create(work.Doc, view.Id, scheme.CategoryId, Flat.At(view, a.Point("at_mm")));
    }

    /// <summary>A legend tells what the view is coloured by, so the view takes its scheme. The view of a person is coloured anew only by the command that asks for permission.</summary>
    static void Paint(Work work, View view, ColorFillScheme scheme, Args a)
    {
        var now = view.GetColorFillSchemeId(scheme.CategoryId);
        if (now == scheme.Id) return;
        var old = work.Doc.GetElement(now)?.Name;
        if (work.Look(view) is not { Ours: true, ByHand: null })
            throw new Refusal("changed_by_hand", $"View '{view.Name}' was made or edited by a person, {(old is null ? "it is not colored by a scheme" : $"it is colored by scheme '{old}'")}, and the legend '{scheme.Name}' would change the coloring. With the user's permission run color_scheme.apply with over_hand_changes first, then the legend", a.Where("scheme"));
        view.SetColorFillSchemeId(scheme.CategoryId, scheme.Id);
        if (old is not null) work.Say($"View '{view.Name}' was colored by scheme '{old}', now by '{scheme.Name}'");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("view")) return false;
        var (legend, view) = ((ColorFillLegend)e, (View)work.Doc.GetElement(e.OwnerViewId));
        if (a.New("scheme"))
        {
            var scheme = ColorSchemeApply.Scheme(work, a);
            if (scheme.CategoryId != legend.ColorFillCategoryId) return false;
            ColorSchemeApply.CheckView(view, scheme, a);
            Paint(work, view, scheme, a);
        }
        if (a.New("at_mm")) legend.Origin = Flat.At(view, a.Point("at_mm"));
        return true;
    }
}
