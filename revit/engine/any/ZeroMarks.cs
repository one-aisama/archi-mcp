using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The number at nought of a mark of heights. Revit puts a plus before it together with all the others, so the marks that stand at
/// nought have a type of their own: a twin of the usual one. They go over to it and back by themselves, and are told by the usual type.
/// </summary>
static class ZeroMarks
{
    const string Key = "zero_of", Both = "±";
    /// <summary>How nought may be written: as it is, or with both signs.</summary>
    public const string Plain = "plain", PlusMinus = "plus_minus";

    static SpotDimensionType? Twin(SpotDimensionType usual) => Note.On<SpotDimensionType>(usual.Document).Where(t => Note.Read(t)![Key]?.ToString() == usual.UniqueId).MinBy(t => t.Id.Value);

    /// <summary>The usual type of such a twin, null for any other type. A copy that a person has made of a twin is a type like all others.</summary>
    public static SpotDimensionType? Usual(Element? type) =>
        type is SpotDimensionType t && Note.Read(t)?[Key]?.ToString() is { } uid && t.Document.GetElement(uid) is SpotDimensionType usual && Twin(usual)?.Id == t.Id ? usual : null;

    /// <summary>How the marks of this type write nought, null when they do it as any other number.</summary>
    public static string? Read(SpotDimensionType usual) => Twin(usual) is not { } twin ? null : TypeNumbers.Texts(twin).Before == Both ? PlusMinus : Plain;

    /// <summary>Gives the marks of the type another way to write nought, or takes it away. Returns how many of them stand at nought now.</summary>
    public static int Write(SpotDimensionType usual, string? how, string at)
    {
        var twin = Twin(usual);
        var marks = new FilteredElementCollector(usual.Document).OfClass(typeof(SpotDimension)).Cast<SpotDimension>().Where(m => m.GetTypeId() == usual.Id || m.GetTypeId() == twin?.Id).ToList();
        if (how is null)
        {
            if (twin is null) return 0;
            foreach (var mark in marks) mark.SpotDimensionType = usual;
            usual.Document.Delete(twin.Id);
            return 0;
        }
        if (twin is null)
        {
            twin = (SpotDimensionType)usual.Duplicate(Name(usual, at));
            Note.Write(twin, new JsonObject { [Key] = usual.UniqueId });
        }
        Follow(usual, twin, how == PlusMinus, at);
        usual.Document.Regenerate();
        foreach (var mark in marks.Where(Wrong).ToList()) mark.SpotDimensionType = Needed(mark, (usual, twin));
        return marks.Count(m => m.GetTypeId() == twin.Id);
    }

    /// <summary>After a change of the usual type: its marks at nought look the same.</summary>
    public static void Follow(Element type, string at)
    {
        if (type is SpotDimensionType usual && Twin(usual) is { } twin) Follow(usual, twin, Read(usual) == PlusMinus, at);
    }

    static void Follow(SpotDimensionType usual, SpotDimensionType twin, bool signed, string at)
    {
        if (twin.Name != Name(usual)) twin.Name = Name(usual, at);
        foreach (var p in usual.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly && p.Id.Value is not ((long)BuiltInParameter.ALL_MODEL_TYPE_NAME or (long)BuiltInParameter.SYMBOL_NAME_PARAM)))
            if (p.Value() is { } value && twin.get_Parameter(p.Definition)?.Take(value) != true) throw new Refusal("revit_refused", $"Revit did not let the zero spot elevation type take the same value of '{p.Definition.Name}'", at);
        var format = new FormatOptions(usual.GetUnitsFormatOptions());
        if (!format.UseDefault && format.CanUsePlusPrefix()) format.UsePlusPrefix = false;
        twin.SetUnitsFormatOptions(format);
        if (signed) TypeNumbers.Put(twin, Both, null, at);
    }

    static string Name(SpotDimensionType usual) => $"{usual.Name} – zero";
    static string Name(SpotDimensionType usual, string at) => Name(usual) is var name && new FilteredElementCollector(usual.Document).OfClass(typeof(SpotDimensionType)).Any(t => Work.Same(t.Name, name))
        ? throw new Refusal("exists_different", $"Zero spot elevations of type '{usual.Name}' need their own type '{name}', but it already exists and was not made by Archi", at) : name;

    /// <summary>The usual type of the mark and its twin, null while it writes nought as any other number.</summary>
    static (SpotDimensionType Usual, SpotDimensionType Nought)? Pair(SpotDimension mark) =>
        (Usual(mark.SpotDimensionType) ?? mark.SpotDimensionType) is var usual && Twin(usual) is { } twin ? (usual, twin) : null;

    static SpotDimensionType Needed(SpotDimension mark, (SpotDimensionType Usual, SpotDimensionType Nought) pair) => AtNought(mark, pair.Usual) ? pair.Nought : pair.Usual;

    /// <summary>The height of the mark needs the other type of the two.</summary>
    public static bool Wrong(SpotDimension mark) => Pair(mark) is { } pair && Needed(mark, pair).Id != mark.GetTypeId();

    /// <summary>Gives the mark that has just been drawn, or has got a type, the one its height needs.</summary>
    public static void Settle(SpotDimension mark)
    {
        if (Pair(mark) is not { } pair) return;
        mark.Document.Regenerate();
        if (Wrong(mark)) mark.SpotDimensionType = Needed(mark, pair);
    }

    /// <summary>What the mark shows is nought after the rounding of its type.</summary>
    static bool AtNought(SpotDimension mark, SpotDimensionType usual)
    {
        if (mark.get_Parameter(BuiltInParameter.SPOT_ELEV_SINGLE_OR_UPPER_VALUE) is not { HasValue: true } shown) return false;
        var format = usual.GetUnitsFormatOptions();
        if (format.UseDefault) format = mark.Document.GetUnits().GetFormatOptions(SpecTypeId.Length);
        return Math.Abs(UnitUtils.ConvertFromInternalUnits(shown.AsDouble(), format.GetUnitTypeId())) < format.Accuracy / 2;
    }
}
