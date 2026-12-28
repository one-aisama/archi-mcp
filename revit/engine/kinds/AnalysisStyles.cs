using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;

namespace Archi.Revit.Engine;

/// <summary>How Revit draws the values of a calculation over the model: as colours of a face, as numbers, as a diagram, as arrows.</summary>
sealed class AnalysisStyleKind : ElementKind
{
    static readonly string[] Ways = ["surface", "markers", "diagram", "vectors", "deformed"], Labels = ["all", "none", "main"]; // labels in the order of Revit

    public override string Name => "analysis_style";
    public override string Group => "analytical model";
    public override string Title => "graphic style for displaying analysis results";
    public override string Synonyms => "result color scale, diagram colors, deflection scale, results legend, analysis display style, contour colours";
    public override Type UniqueByName => typeof(AnalysisDisplayStyle);
    public override bool Is(Element e) => e is AnalysisDisplayStyle;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Style name"),
        new("way", Kind.Choice, "surface — color fill of a face, markers — points with numbers, diagram — a diagram, vectors — arrows, deformed — the deformed shape") { Options = Ways },
        Look.ColourField("low_color", "Color of the smallest value"), Look.ColourField("high_color", "Color of the largest"),
        new("labels", Kind.Choice, "Numbers at the points: all — every one, main — the main ones, none — no numbers. A fill has no numbers") { Options = Labels, Optional = true },
        new("rounding", Kind.Number, "What to round numbers to, for example 0.1") { Min = 0, Optional = true },
        new("legend", Kind.Bool, "Show the scale next to the view") { Optional = true }, new("steps", Kind.Number, "How many steps in the scale") { Whole = true, Min = 1, Max = 100, Optional = true },
        new("transparency", Kind.Number, "Transparency of the fill or diagram, 0–100") { Whole = true, Min = 0, Max = 100, Optional = true },
    ];

    static string Way(AnalysisDisplayStyle s) => s.HasColoredSurfaceSettings() ? "surface" : s.HasMarkersAndTextSettings() ? "markers" : s.HasDiagramSettings() ? "diagram"
        : s.HasVectorSettings() ? "vectors" : "deformed";

    public override JsonObject Read(Work work, Element e)
    {
        var s = (AnalysisDisplayStyle)e;
        var (way, colors, legend) = (Way(s), s.GetColorSettings(), s.GetLegendSettings());
        return new()
        {
            ["name"] = s.Name, ["way"] = way, ["low_color"] = Look.Hex(colors.MinColor), ["high_color"] = Look.Hex(colors.MaxColor),
            ["labels"] = way switch { "markers" => Labels[(int)s.GetMarkersAndTextSettings().TextLabelType], "diagram" => Labels[(int)s.GetDiagramSettings().TextLabelType],
                "vectors" => Labels[(int)s.GetVectorSettings().VectorTextType], "deformed" => Labels[(int)s.GetDeformedShapeSettings().TextLabelType], _ => null },
            ["rounding"] = Wire.Tidy(way switch { "markers" => s.GetMarkersAndTextSettings().Rounding, "diagram" => s.GetDiagramSettings().Rounding, "vectors" => s.GetVectorSettings().Rounding,
                "deformed" => s.GetDeformedShapeSettings().Rounding, _ => legend.Rounding }),
            ["legend"] = legend.ShowLegend, ["steps"] = legend.NumberOfSteps,
            ["transparency"] = way switch { "surface" => s.GetColoredSurfaceSettings().Transparency, "diagram" => s.GetDiagramSettings().Transparency, _ => null },
        };
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, name) = (work.Doc, Proper(a));
        var (colors, legend) = (new AnalysisDisplayColorSettings(), new AnalysisDisplayLegendSettings { ShowLegend = true, ShowUnits = true, ShowDataName = true, ShowDataDescription = true });
        // A diagram is drawn only in steps of colour.
        if (a.Text("way") == "diagram") colors.ColorSettingsType = AnalysisDisplayStyleColorSettingsType.SolidColorRanges;
        var made = a.Text("way") switch
        {
            "surface" => AnalysisDisplayStyle.CreateAnalysisDisplayStyle(doc, name, new AnalysisDisplayColoredSurfaceSettings(), colors, legend),
            "markers" => AnalysisDisplayStyle.CreateAnalysisDisplayStyle(doc, name, new AnalysisDisplayMarkersAndTextSettings(), colors, legend),
            "diagram" => AnalysisDisplayStyle.CreateAnalysisDisplayStyle(doc, name, new AnalysisDisplayDiagramSettings(), colors, legend),
            "vectors" => AnalysisDisplayStyle.CreateAnalysisDisplayStyle(doc, name, new AnalysisDisplayVectorSettings(), colors, legend),
            _ => AnalysisDisplayStyle.CreateAnalysisDisplayStyle(doc, name, new AnalysisDisplayDeformedShapeSettings(), colors, legend),
        };
        Dress(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("way")) return false;
        var s = (AnalysisDisplayStyle)e;
        if (a.New("name")) s.SetName(AnalysisDisplayStyle.IsNameUnique(work.Doc, a.Text("name"), s) ? a.Text("name")
            : throw new Refusal("exists_different", $"Style '{a.Text("name")}' already exists", a.Where("name")));
        Dress(s, a);
        return true;
    }

    static void Dress(AnalysisDisplayStyle s, Args a)
    {
        if (a.AnyNew("low_color", "high_color"))
        {
            var colors = s.GetColorSettings();
            if (a.New("low_color")) colors.MinColor = Look.Colour(a, "low_color");
            if (a.New("high_color")) colors.MaxColor = Look.Colour(a, "high_color");
            s.SetColorSettings(colors);
        }
        if (a.AnyNew("legend", "steps", "rounding"))
        {
            var legend = s.GetLegendSettings();
            if (a.New("legend")) legend.ShowLegend = a.Flag("legend");
            if (a.New("steps")) legend.NumberOfSteps = a.Whole("steps", 1);
            if (a.New("rounding")) legend.Rounding = a.Number("rounding");
            s.SetLegendSettings(legend);
        }
        var way = Way(s);
        if (way == "surface" && a.New("labels")) throw new Refusal("bad_args", "A fill has no numbers at points: the markers style shows numbers", a.Where("labels"));
        if (way is not ("surface" or "diagram") && a.New("transparency")) throw new Refusal("bad_args", "Only a fill and a diagram have transparency", a.Where("transparency"));
        if (!a.AnyNew("labels", "rounding", "transparency")) return;
        int? label = a.New("labels") ? Array.IndexOf(Labels, a.Text("labels")) : null, clear = a.New("transparency") ? a.Whole("transparency", 0) : null;
        double? round = a.New("rounding") ? a.Number("rounding") : null;
        switch (way)
        {
            case "surface": { var its = s.GetColoredSurfaceSettings(); its.Transparency = clear ?? its.Transparency; s.SetColoredSurfaceSettings(its); break; }
            case "markers": { var its = s.GetMarkersAndTextSettings(); (its.TextLabelType, its.Rounding) = ((AnalysisDisplayStyleMarkerTextLabelType)(label ?? (int)its.TextLabelType),
                round ?? its.Rounding); s.SetMarkersAndTextSettings(its); break; }
            case "diagram": { var its = s.GetDiagramSettings(); (its.TextLabelType, its.Rounding,
                its.Transparency) = ((AnalysisDisplayStyleDiagramTextLabelType)(label ?? (int)its.TextLabelType), round ?? its.Rounding, clear ?? its.Transparency); s.SetDiagramSettings(its); break; }
            case "vectors": { var its = s.GetVectorSettings(); (its.VectorTextType, its.Rounding) = ((AnalysisDisplayStyleVectorTextType)(label ?? (int)its.VectorTextType),
                round ?? its.Rounding); s.SetVectorSettings(its); break; }
            default: { var its = s.GetDeformedShapeSettings(); (its.TextLabelType, its.Rounding) = ((AnalysisDisplayStyleDeformedShapeTextLabelType)(label ?? (int)its.TextLabelType),
                round ?? its.Rounding); s.SetDeformedShapeSettings(its); break; }
        }
    }
}
