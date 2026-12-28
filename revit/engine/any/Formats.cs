using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How Revit writes a number: its unit, rounding and signs. The units of the project, the types of dimensions and the columns of schedules are all told in these words.</summary>
static class Formats
{
    public static Field[] Fields =>
    [
        new("unit", Kind.Text, "Unit: mm, m, m2, m3, deg… or as Revit calls it. Not named: as it is now") { Optional = true, AnyCase = true, Alike = SameUnit },
        new("accuracy", Kind.Number, "What to round to: 1, 0.1, 0.01") { Optional = true, Min = 1e-12 },
        new("symbol", Kind.Text, "What to write after the number, as in Revit ('mm', 'm²'); null: nothing") { Optional = true, None = true },
        new("trailing_zeros", Kind.Bool, "Show trailing zeros of the fraction") { Optional = true }, new("grouping", Kind.Bool, "Use digit grouping; the separator: units.set, group_by") { Optional = true },
        new("zero_feet", Kind.Bool, "Show zero feet: 0' - 6\"") { Optional = true }, new("spaces", Kind.Bool, "Spaces between feet and inches") { Optional = true },
        new("plus", Kind.Bool, "Put + before positive values; Revit then also writes zero with a plus") { Optional = true },
    ];

    /// <summary>A unit is read back by the name Revit gives it, and may be asked for by its short one.</summary>
    static bool SameUnit(Work work, string asked, JsonNode got) => SpecUtils.GetAllSpecs().Where(UnitUtils.IsMeasurableSpec)
        .Any(s => Measure.UnitOf(s, asked) is { } unit && Work.Same(LabelUtils.GetLabelForUnit(unit), got.ToString()));

    /// <summary>Null where the number goes by the project.</summary>
    public static JsonObject? Read(FormatOptions f)
    {
        if (f.UseDefault) return null;
        var symbol = f.CanHaveSymbol() ? f.GetSymbolTypeId() : new ForgeTypeId();
        return new JsonObject
        {
            ["unit"] = LabelUtils.GetLabelForUnit(f.GetUnitTypeId()), ["accuracy"] = Math.Round(f.Accuracy, 12), ["symbol"] = symbol.Empty() ? null : LabelUtils.GetLabelForSymbol(symbol),
            ["trailing_zeros"] = !f.CanSuppressTrailingZeros() || !f.SuppressTrailingZeros, ["grouping"] = f.UseDigitGrouping,
            ["zero_feet"] = !f.CanSuppressLeadingZeros() || !f.SuppressLeadingZeros, ["spaces"] = !f.CanSuppressSpaces() || !f.SuppressSpaces, ["plus"] = f.CanUsePlusPrefix() && f.UsePlusPrefix,
        };
    }

    public static bool Same(FormatOptions a, FormatOptions b) => JsonNode.DeepEquals(Read(a), Read(b));

    /// <summary>What is asked for, over what there is now. A number that has gone by the project begins with what the project has.</summary>
    public static FormatOptions Of(Document doc, FormatOptions now, ForgeTypeId spec, Args a)
    {
        var present = now.UseDefault ? doc.GetUnits().GetFormatOptions(spec) : now;
        var unit = !a.Has("unit") ? present.GetUnitTypeId() : Measure.UnitOf(spec, a.Text("unit"))
            ?? throw new Refusal("bad_unit", $"There is no unit '{a.Text("unit")}' here. There are: {string.Join(", ", UnitUtils.GetValidUnits(spec).Select(LabelUtils.GetLabelForUnit))}", a.Where("unit"));
        var asked = present.GetUnitTypeId() == unit ? new FormatOptions(present) : new FormatOptions(unit);
        if (a.Has("accuracy"))
        {
            if (!asked.IsValidAccuracy(a.Number("accuracy"))) throw new Refusal("bad_args", $"Revit has no such rounding for '{LabelUtils.GetLabelForUnit(unit)}'", a.Where("accuracy"));
            asked.Accuracy = a.Number("accuracy");
        }
        if (a.Names("symbol"))
        {
            var symbol = a.TextOr("symbol") is not { } label ? new ForgeTypeId() : asked.GetValidSymbols().FirstOrDefault(s => !s.Empty() && Work.Same(LabelUtils.GetLabelForSymbol(s), label))
                ?? throw new Refusal("bad_args", $"There is no such symbol. There are: {string.Join(", ", asked.GetValidSymbols().Where(s => !s.Empty()).Select(LabelUtils.GetLabelForSymbol))}", a.Where("symbol"));
            if (asked.CanHaveSymbol()) asked.SetSymbolTypeId(symbol);
        }
        if (a.Has("trailing_zeros") && asked.CanSuppressTrailingZeros()) asked.SuppressTrailingZeros = !a.Flag("trailing_zeros");
        if (a.Has("grouping")) asked.UseDigitGrouping = a.Flag("grouping");
        if (a.Has("zero_feet") && asked.CanSuppressLeadingZeros()) asked.SuppressLeadingZeros = !a.Flag("zero_feet");
        if (a.Has("spaces") && asked.CanSuppressSpaces()) asked.SuppressSpaces = !a.Flag("spaces");
        if (a.Has("plus"))
        {
            if (asked.CanUsePlusPrefix()) asked.UsePlusPrefix = a.Flag("plus");
            else if (a.Flag("plus")) throw new Refusal("not_supported", $"Revit does not put a + sign on a '{LabelUtils.GetLabelForSpec(spec)}' number", a.Where("plus"));
        }
        return asked;
    }
}
