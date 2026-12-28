using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>The settings of the project that tell how supports, loads and steel are drawn. There is one set of them in a file.</summary>
sealed class StructuralSettingsEdit : EditCommand
{
    static readonly (string Name, string Title, Func<StructuralSettings, double> Get, Action<StructuralSettings, double> Set)[] Lengths =
    [
        ("support_spacing_mm", "Spacing of the symbols at line and area supports", s => s.BoundaryConditionAreaAndLineSymbolSpacing, (s, v) => s.BoundaryConditionAreaAndLineSymbolSpacing = v),
        ("beam_cutback_mm", "Cutback of the symbolic line of a beam and truss from the support in coarse views", s => s.SymbolicCutbackForBeamAndTruss, (s, v) => s.SymbolicCutbackForBeamAndTruss = v),
        ("brace_cutback_mm", "The same for a brace", s => s.SymbolicCutbackForBrace, (s, v) => s.SymbolicCutbackForBrace = v),
        ("column_cutback_mm", "The same for a column", s => s.SymbolicCutbackForColumn, (s, v) => s.SymbolicCutbackForColumn = v),
        ("brace_offset_mm", "Offset of the brace symbol from its line in plan", s => s.BraceParallelLineOffset, (s, v) => s.BraceParallelLineOffset = v),
    ];
    static readonly (string Name, string Title, Func<StructuralSettings, bool> Get, Action<StructuralSettings, bool> Set)[] Switches =
    [
        ("loads_scaled", "Draw load arrows with length by their magnitude", s => s.UseLoadsDisplayScaling, (s, v) => s.UseLoadsDisplayScaling = v),
        ("braces_above", "Show braces above the floor in plan", s => s.ShowBraceAbove, (s, v) => s.ShowBraceAbove = v),
        ("braces_below", "Show braces below the floor in plan", s => s.ShowBraceBelow, (s, v) => s.ShowBraceBelow = v),
    ];
    static readonly (string Name, string Title, Func<StructuralSettings, ElementId> Get, Action<StructuralSettings, ElementId> Set)[] Symbols =
    [
        ("fixed_symbol", "Fixed support symbol", s => s.BoundaryConditionFamilySymbolFixed, (s, v) => s.BoundaryConditionFamilySymbolFixed = v),
            ("pinned_symbol", "Pinned support symbol", s => s.BoundaryConditionFamilySymbolPinned, (s, v) => s.BoundaryConditionFamilySymbolPinned = v),
        ("roller_symbol", "Roller support symbol", s => s.BoundaryConditionFamilySymbolRoller, (s, v) => s.BoundaryConditionFamilySymbolRoller = v),
            ("other_symbol", "Other support symbol", s => s.BoundaryConditionFamilySymbolUserDefined, (s, v) => s.BoundaryConditionFamilySymbolUserDefined = v),
    ];

    public override string Name => "structural.settings";
    public override string Group => "analytical model";
    public override string Title => "Structural settings of the project: how supports, loads, braces are drawn. Without fields: read only";
    public override string Synonyms => "support symbol size, load arrow size, how loads are shown, structural settings";
    public override Field[] Fields =>
    [
        .. Switches.Select(s => new Field(s.Name, Kind.Bool, s.Title) { Optional = true }),
        new("scale", Kind.Group, "Arrow length: two loads and the length to draw them with, the others fall between them")
            { Optional = true, Item = [new("small_kn", Kind.Number, "Small load, kN") { Min = 0 }, Field.Mm("small_mm", "Length of its arrow", 1),
                new("large_kn", Kind.Number, "Large load, kN") { Min = 0 }, Field.Mm("large_mm", "Length of its arrow", 1)] },
        .. Symbols.Select(s => Field.Ref<FamilySymbol>(s.Name, s.Title) with { Optional = true }), .. Lengths.Select(l => Field.Mm(l.Name, l.Title, 0, 10000) with { Optional = true }),
    ];

    static double Drawn(StructuralSettings s, double kn) => s.GetLoadForceVectorReprLine(LoadType.Point, new(0, 0, -UnitUtils.ConvertToInternalUnits(kn, UnitTypeId.Kilonewtons))).GetLength().Mm();

    static JsonObject Now(Work work, StructuralSettings s) => new(Switches.Select(x => KeyValuePair.Create(x.Name, (JsonNode?)x.Get(s)))
        .Concat(Symbols.Select(x => KeyValuePair.Create(x.Name, (JsonNode?)(work.Doc.GetElement(x.Get(s)) is { } symbol ? Work.FullName(symbol) : null)))).Concat(Lengths.Select(x =>
            KeyValuePair.Create(x.Name, (JsonNode?)x.Get(s).Mm()))));

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var s = StructuralSettings.GetStructuralSettings(edit.Doc);
        var scale = a.Group("scale");
        if (scale is not null && (scale.Number("large_kn") <= scale.Number("small_kn") || scale.Number("large_mm") < scale.Number("small_mm"))) throw new Refusal("bad_args",
            "The large load must be greater than the small one and drawn no shorter", scale.At);
        bool Asks() => Switches.Any(x => a.Has(x.Name) && x.Get(s) != a.Flag(x.Name)) || Lengths.Any(x => a.Has(x.Name) && Math.Abs(x.Get(s).Mm() - a.Number(x.Name)) > Sheet.LengthTolerance)
            || Symbols.Any(x => a.Has(x.Name) && x.Get(s) != work.Get<FamilySymbol>(a, x.Name).Id) || scale is not null
                && (Math.Abs(Drawn(s, scale.Number("small_kn")) - scale.Number("small_mm")) > 1 || Math.Abs(Drawn(s, scale.Number("large_kn")) - scale.Number("large_mm")) > 1);
        var before = Now(work, s);
        if (Asks())
        {
            edit.Do("Archi: structural settings", () =>
            {
                foreach (var x in Switches) if (a.Has(x.Name)) x.Set(s, a.Flag(x.Name));
                foreach (var x in Lengths) if (a.Has(x.Name)) x.Set(s, a.Number(x.Name).Ft());
                foreach (var x in Symbols) if (a.Has(x.Name)) x.Set(s, work.Get<FamilySymbol>(a, x.Name).Id);
                if (scale is not null) s.SetValuesForLoadsDisplayScaling(UnitUtils.ConvertToInternalUnits(scale.Number("small_kn"), UnitTypeId.Kilonewtons), scale.Number("small_mm").Ft(),
                    UnitUtils.ConvertToInternalUnits(scale.Number("large_kn"), UnitTypeId.Kilonewtons), scale.Number("large_mm").Ft());
            });
            if (Asks()) throw Mismatch("Structural settings", a.At, a.Json, Now(work, s));
        }
        var now = Now(work, s);
        edit.Row(new() { ["now"] = now, ["changed"] = new JsonArray(now.Where(n => !JsonNode.DeepEquals(n.Value, before[n.Key])).Select(n => (JsonNode)n.Key).ToArray()) });
    }
}
