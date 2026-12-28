using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How the types of dimensions, heights, coordinates and slopes write their numbers. Revit keeps the format apart from the parameters, so element.set does not reach it.</summary>
sealed class TypeNumbers : EditCommand
{
    public override string Name => "type.numbers";
    public override string Group => "annotation";
    public override string Title => "Numbers of dimension, spot elevation and slope types: unit, rounding, plus, prefix and suffix, how zero is written. Without values: read only";
    public override string Synonyms => "dimension number format, dimension type units, elevations in meters, three decimals, plus before elevation, zero elevation, 0.000, ±0.000, no plus at zero, "
        + "dimension precision, dimension rounding, slope in percent, dimension prefix, dimension type units, spot elevation format, dimension precision, prefix, suffix";
    public override Field[] Fields =>
    [
        new("types", Kind.Texts, "Dimension, spot elevation, spot coordinate, spot slope types: name, 'Family: type' or uid"),
        new("format", Kind.Group, "How the number differs from the project numbers; null: in nothing") { Optional = true, None = true, Item = Formats.Fields },
        new("prefix", Kind.Text, "What to write before the number, Revit puts the space itself; null: nothing") { Optional = true, None = true },
        new("suffix", Kind.Text, "What to write after the number, also after a space; null: nothing. A spot elevation takes either a prefix or a suffix") { Optional = true, None = true },
        new("zero", Kind.Choice, "Zero spot elevation: plain: '0.000' without plus, plus_minus: '± 0.000'; null: like other numbers. The others do not change from this")
            { Options = [ZeroMarks.Plain, ZeroMarks.PlusMinus], Optional = true, None = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var a = edit.Args;
        var writes = new[] { "format", "prefix", "suffix", "zero" }.Any(a.Names);
        foreach (var type in a.Texts("types").Select(name => Find(edit.Work, name, a.Where("types"))).DistinctBy(t => t.Id).ToList())
        {
            if (!writes)
            {
                edit.Row(Row(type, [KeyValuePair.Create("now", (JsonNode?)Read(type))]));
                continue;
            }
            Guard(edit.Work, type, a, a.Where("types"));
            edit.Outcome.Own.Add(type.Id);
            var (was, format, asked) = (Read(type), a.Names("format") ? Format(type, a) : null, new JsonObject());
            foreach (var (name, value) in was) asked[name] = !a.Names(name) ? value?.DeepClone() : name == "format" ? Formats.Read(format!) : a.TextOr(name);
            Possible(type, asked, a);
            var (already, marks) = (JsonNode.DeepEquals(was, asked), (int?)null);
            if (!already)
                edit.Do(Title, () =>
                {
                    if (format is not null) type.SetUnitsFormatOptions(format);
                    if (a.Names("prefix") || a.Names("suffix")) Put(type, asked["prefix"]?.ToString(), asked["suffix"]?.ToString(), a.At);
                    if (type is SpotDimensionType { StyleType: DimensionStyleType.SpotElevation } spot) marks = ZeroMarks.Write(spot, asked["zero"]?.ToString(), a.Where("zero"));
                });
            edit.Prove(type.Id, "type numbers", now =>
            {
                if (now is not DimensionType t || Read(t) is var got && !JsonNode.DeepEquals(got, asked)) throw Mismatch($"Numbers of type '{edit.Work.NameOf(type)}'", a.At, asked, now is DimensionType left ? Read(left) : null);
            });
            var row = Row(type, [KeyValuePair.Create("was", (JsonNode?)was), KeyValuePair.Create("now", (JsonNode?)Read(type)), KeyValuePair.Create("already", (JsonNode?)already)]);
            if (marks > 0) row["marks_at_zero"] = marks;
            edit.Row(row);
        }
    }

    static JsonObject Row(DimensionType type, IEnumerable<KeyValuePair<string, JsonNode?>> values) => new([KeyValuePair.Create("type", (JsonNode?)Work.FullName(type)), KeyValuePair.Create("uid", (JsonNode?)type.UniqueId), .. values]);

    static DimensionType Find(Work work, string name, string at)
    {
        var found = work.Find(name, typeof(DimensionType), at: at) as DimensionType;
        if (found is null && work.Find(name, typeof(LevelType), at: at) is not null)
            throw new Refusal("not_supported", $"'{name}' is a level type: the number at its head is written by a label in the head family, and Revit keeps the format there. A different kind of number means a different head: its own level type with it", at);
        if (found is null) throw new Refusal("not_found", $"There is no dimension, spot elevation or slope type '{name}' in the model", at);
        return ZeroMarks.Usual(found) is { } usual ? throw new Refusal("bad_args", $"'{found.Name}' is how zero is written for type '{usual.Name}', it changes together with it: name that one", at) : found;
    }

    static FormatOptions Format(DimensionType type, Args a) => a.Group("format") is { } asked ? Formats.Of(type.Document, type.GetUnitsFormatOptions(), type.GetSpecTypeId(), asked) : new FormatOptions();

    static JsonObject Read(DimensionType type)
    {
        var (before, after) = Texts(type);
        var o = new JsonObject { ["format"] = Formats.Read(type.GetUnitsFormatOptions()), ["prefix"] = before, ["suffix"] = after };
        if (type is SpotDimensionType { StyleType: DimensionStyleType.SpotElevation } spot) o["zero"] = ZeroMarks.Read(spot);
        return o;
    }

    /// <summary>Refuses what Revit takes without a word and does not draw.</summary>
    static void Possible(DimensionType type, JsonObject asked, Args a)
    {
        var (before, after, zero) = (asked["prefix"], asked["suffix"], asked["zero"]);
        if (!asked.ContainsKey("zero") && a.Names("zero")) throw new Refusal("not_supported", $"'{type.Name}' is not a spot elevation type, it has no zero notation of its own", a.Where("zero"));
        if (type.StyleType is DimensionStyleType.SpotCoordinate or DimensionStyleType.SpotSlope && (a.Has("prefix") || a.Has("suffix")))
            throw new Refusal("not_supported", type.StyleType == DimensionStyleType.SpotSlope ? "Revit takes the prefix and suffix of a slope from the annotation itself, not from the type: spot_slope, prefix and suffix"
                : "Spot coordinates have their own prefix for each number: set them with type parameters, element.set", a.Where(a.Has("prefix") ? "prefix" : "suffix"));
        if (!asked.ContainsKey("zero")) return;
        if (before is not null && after is not null) throw new Refusal("not_supported", "A spot elevation has one label: before the number or after it. Give the other as null", a.Where(a.Has("suffix") ? "suffix" : "prefix"));
        if (zero?.ToString() == ZeroMarks.PlusMinus && (before ?? after) is { } text)
            throw new Refusal("not_supported", $"A spot elevation has one label, and at zero ± would take the place of '{text}': keep only one", a.Where(a.Names("zero") ? "zero" : a.Has("prefix") ? "prefix" : "suffix"));
    }

    /// <summary>What stands before the number and after it. A mark of heights writes one text on either side; what is called its prefix and suffix is taken by Revit and not drawn.</summary>
    public static (string? Before, string? After) Texts(DimensionType type)
    {
        static string? Some(string? text) => string.IsNullOrEmpty(text) ? null : text;
        if (type.StyleType != DimensionStyleType.SpotElevation) return (Some(type.Prefix), Some(type.Suffix));
        var text = Some(type.get_Parameter(BuiltInParameter.SPOT_ELEV_IND_ELEVATION)?.AsString());
        return type.get_Parameter(BuiltInParameter.SPOT_ELEV_IND_TYPE_ELEVATION)?.AsInteger() == 1 ? (null, text) : (text, null);
    }

    public static void Put(DimensionType type, string? before, string? after, string at)
    {
        if (type.StyleType == DimensionStyleType.SpotElevation)
        {
            type.Set(BuiltInParameter.SPOT_ELEV_IND_ELEVATION, before ?? after ?? "", at);
            type.Set(BuiltInParameter.SPOT_ELEV_IND_TYPE_ELEVATION, after is null ? 0 : 1, at);
        }
        else (type.Prefix, type.Suffix) = (before ?? "", after ?? "");
    }
}
