using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The boundary of a plot of land. Programs cannot make one, so its sketch is drawn with Revit's own command.</summary>
sealed class PropertyLineKind : ElementKind
{
    const int BySketch = 1002;

    public override string Name => "property_line";
    public override string Group => "site";
    public override string Title => "property line";
    public override string Synonyms => "land plot boundary, building line, property boundary, fence along the boundary, bearing angles, bearings and distances";
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is PropertyLine;
    public override Field[] Fields =>
    [
        new("contour_mm", Kind.Contour, "Corners of the plot [x, y] in order, mm") { Moves = true },
        new("name", Kind.Text, "Plot name") { Optional = true },
    ];

    static IEnumerable<Element> Lines(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(PropertyLine));

    public override JsonObject Read(Work work, Element e) => new() { ["contour_mm"] = Tools.Contour(e), ["name"] = e.get_Parameter(BuiltInParameter.ROOM_NAME).AsString() };

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (!a.New("contour_mm")) return null;
        var (doc, before) = (work.Doc, Lines(work.Doc).Select(l => l.Id).ToHashSet());
        var bench = transact.Do("Archi: working view", a.At, () => Tools.Bench(doc));
        var outline = Plan.Loop(Plan.Outline(a, bench.GenLevel.ProjectElevation));
        Tools.In(bench, doc, ui => Tools.Sketch(ui, e is null ? "ID_SITE_PROPERTYLINE" : null, e, outline, a.At, transact, e is null ? BySketch : 0));
        transact.Do("Archi: remove the working view", a.At, () => doc.Delete(bench.Id));
        return Lines(doc).FirstOrDefault(l => !before.Contains(l.Id));
    }

    public override Element Create(Work work, Args a)
    {
        var e = work.Begun ?? throw new Refusal("revit_refused", "Revit did not draw the property line", a.At);
        Change(work, e, a);
        return e;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) e.Set(BuiltInParameter.ROOM_NAME, a.Text("name"), a.Where("name"));
        return true;
    }

    public override BuiltInParameter[] Covers => [BuiltInParameter.ROOM_NAME];
}
