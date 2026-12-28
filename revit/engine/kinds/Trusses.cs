using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A truss along a straight line of a level. Its chords and webs come from the family of its type.</summary>
sealed class TrussKind : ElementKind
{
    public override string Name => "truss";
    public override string Group => "structures";
    public override string Title => "truss along a line: the family sets chords and web members";
    public override string Synonyms => "rafter truss, roof framing truss, steel truss, timber truss, roof truss";
    public override bool Is(Element e) => e is Truss;

    public override Field[] Fields =>
    [
        Field.Ref<FamilySymbol>("type", "Truss type", t => t is FamilySymbol s && s.Category?.BuiltInCategory == BuiltInCategory.OST_Truss),
        Field.Ref<Level>("level", "Level of the truss line") with { Moves = true },
        new("start_mm", Kind.Point, "Start in plan [x, y], mm") { Moves = true },
        new("end_mm", Kind.Point, "End in plan [x, y], mm") { Moves = true },
        Field.Mm("start_z_mm", "Rise of the start above the level (default 0)") with { Optional = true, Moves = true },
        Field.Mm("end_z_mm", "Rise of the end above the level (default 0)") with { Optional = true, Moves = true },
        Field.Mm("height_mm", "Truss height (by default as in the family)", 1) with { Optional = true, Computed = true },
    ];

    static readonly (string Field, BuiltInParameter Parameter)[] Sizes =
    [
        ("start_z_mm", BuiltInParameter.TRUSS_ELEMENT_END0_ELEVATION), ("end_z_mm", BuiltInParameter.TRUSS_ELEMENT_END1_ELEVATION), ("height_mm", BuiltInParameter.TRUSS_HEIGHT),
    ];

    static void Lift(Work work, Element e, Args a)
    {
        foreach (var (field, which) in Sizes)
            if (a.Has(field) && a.New(field)) e.Set(which, a.Number(field).Ft(), a.Where(field));
        work.Doc.Regenerate();
    }

    static Line Path(Work work, Element e) => e.Location is LocationCurve { Curve: Line line } ? line : throw new Refusal("not_supported", $"'{work.Words(e)}' does not run along a straight segment");

    public override JsonObject Read(Work work, Element e)
    {
        var truss = (Truss)e;
        var line = Path(work, e);
        // The line runs as high as the ends are lifted.
        var height = line.GetEndPoint(0).Z - truss.get_Parameter(BuiltInParameter.TRUSS_ELEMENT_END0_ELEVATION).AsDouble();
        // Several levels may stand at one height: the one the truss was drawn on goes first.
        var own = work.Doc.GetElement(truss.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Level;
        var level = new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().OrderByDescending(l => l.Id == own?.Id)
            .FirstOrDefault(l => Math.Abs((l.ProjectElevation - height).Mm()) <= Sheet.LengthTolerance)
            ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not based on a level (it is on its own plane): the fields of this command cannot describe it");
        var told = new JsonObject
        {
            ["type"] = work.Doc.GetElement(truss.GetTypeId()).UniqueId, ["level"] = level.UniqueId,
            ["start_mm"] = Plan.Point(line.GetEndPoint(0)), ["end_mm"] = Plan.Point(line.GetEndPoint(1)),
        };
        foreach (var (field, which) in Sizes) told[field] = Wire.Tidy(truss.get_Parameter(which).AsDouble().Mm());
        return told;
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, .. Sizes.Select(s => s.Parameter)];
    // Besides its members a truss drags along an instance of its family that Revit keeps for it.
    public override ICollection<ElementId> Remade(Element element) =>
        [.. ((Truss)element).Members, .. element.GetDependentElements(new ElementCategoryFilter(BuiltInCategory.OST_Truss)).Where(id => id != element.Id)];

    static Line Asked(Work work, Args a)
    {
        var height = work.Get<Level>(a, "level").ProjectElevation;
        XYZ start = Placed.Plan3(a, "start_mm", height), end = Placed.Plan3(a, "end_mm", height);
        return start.DistanceTo(end).Mm() >= 100 ? Line.CreateBound(start, end) : throw new Refusal("bad_args", "The start and end of the truss are closer than 100 mm to each other", a.Where("end_mm"));
    }

    public override Element Create(Work work, Args a)
    {
        var line = Asked(work, a);
        var type = Placed.Symbol(work, a);
        var plane = SketchPlane.Create(work.Doc, work.Get<Level>(a, "level").Id);
        var truss = Truss.Create(work.Doc, type.Id, plane.Id, line);
        work.Stage.Put(truss);
        // Chords and webs appear only when the model is computed anew, and giving the truss its phase takes them away until then.
        work.Doc.Regenerate();
        Lift(work, truss, a);
        return truss;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        // The plane of a truss stays where it was made.
        if (a.New("level")) return false;
        if (a.New("type")) e.ChangeTypeId(Placed.Symbol(work, a).Id);
        if (a.AnyNew("start_mm", "end_mm"))
        {
            // Moved in plan at the heights it has: those are set by their own parameters.
            var (now, asked) = (Path(work, e), Asked(work, a));
            XYZ At(int end) => new(asked.GetEndPoint(end).X, asked.GetEndPoint(end).Y, now.GetEndPoint(end).Z);
            ((LocationCurve)e.Location).Curve = Line.CreateBound(At(0), At(1));
        }
        Lift(work, e, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) => s.Add("members", null, ((Truss)e).Members.Count, true);
}
