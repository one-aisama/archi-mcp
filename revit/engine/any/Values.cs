using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A parameter value in project-independent units. Value is null when it cannot be read exactly.</summary>
sealed record Value(object? Is, string? Unit = null, string? Shown = null)
{
    /// <summary>What a reference points to: several elements may go under one name.</summary>
    public ElementId? To { get; init; }
    /// <summary>The global parameter this value comes from.</summary>
    public ElementId? Global { get; init; }
    public bool Empty => Is is null && To is null && string.IsNullOrEmpty(Shown) || Is is "";

    public JsonNode? Json => Is switch { double d => Wire.Tidy(d), int i => i, bool b => b, string s => s, _ => null };

    public JsonObject ToJson(Parameter p)
    {
        var o = new JsonObject { ["title"] = p.Definition.Name, ["value"] = Json };
        if (!string.IsNullOrEmpty(Unit)) o["unit"] = Unit;
        if (Shown is not null && Shown != Is as string) o["shown"] = Shown;
        if (Global is not null) o["global"] = p.Element.Document.GetElement(Global)?.Name;
        return o;
    }
}

/// <summary>Units of numbers, taken from what the parameter measures. A measure that is not listed here has no number, only Revit's own text.</summary>
static class Measure
{
    sealed record Units(string Label, ForgeTypeId Unit, (string Label, ForgeTypeId Unit)[] Also);

    static readonly Dictionary<string, Units> Table = Build();

    static Dictionary<string, Units> Build()
    {
        var t = new Dictionary<string, Units>();
        void Add(string label, ForgeTypeId unit, ForgeTypeId[] specs, params (string, ForgeTypeId)[] also)
        {
            foreach (var spec in specs) t[Key(spec)] = new(label, unit, also);
        }
        Add("mm", UnitTypeId.Millimeters,
            [SpecTypeId.Length, SpecTypeId.SheetLength, SpecTypeId.Distance, SpecTypeId.SectionDimension, SpecTypeId.PipeSize, SpecTypeId.DuctSize, SpecTypeId.PipeDimension, SpecTypeId.CableTraySize, SpecTypeId.ConduitSize,
             SpecTypeId.BarDiameter, SpecTypeId.ReinforcementLength, SpecTypeId.ReinforcementCover, SpecTypeId.ReinforcementSpacing, SpecTypeId.DuctInsulationThickness, SpecTypeId.DuctLiningThickness, SpecTypeId.PipeInsulationThickness],
            ("cm", UnitTypeId.Centimeters), ("m", UnitTypeId.Meters));
        Add("m2", UnitTypeId.SquareMeters, [SpecTypeId.Area]);
        Add("m3", UnitTypeId.CubicMeters, [SpecTypeId.Volume, SpecTypeId.PipingVolume, SpecTypeId.ReinforcementVolume], ("l", UnitTypeId.Liters));
        Add("deg", UnitTypeId.Degrees, [SpecTypeId.Angle, SpecTypeId.RotationAngle, SpecTypeId.SiteAngle]);
        Add("W/(m·K)", UnitTypeId.WattsPerMeterKelvin, [SpecTypeId.ThermalConductivity]);
        Add("W/(m2·K)", UnitTypeId.WattsPerSquareMeterKelvin, [SpecTypeId.HeatTransferCoefficient]);
        Add("m2·K/W", UnitTypeId.SquareMeterKelvinsPerWatt, [SpecTypeId.ThermalResistance]);
        Add("kg/m3", UnitTypeId.KilogramsPerCubicMeter, [SpecTypeId.MassDensity, SpecTypeId.PipingDensity, SpecTypeId.HvacDensity]);
        Add("kg", UnitTypeId.Kilograms, [SpecTypeId.Mass, SpecTypeId.PipingMass]);
        Add("kg/m", UnitTypeId.KilogramsPerMeter, [SpecTypeId.MassPerUnitLength, SpecTypeId.PipeMassPerUnitLength]);
        Add("W", UnitTypeId.Watts, [SpecTypeId.HvacPower, SpecTypeId.ElectricalPower, SpecTypeId.Wattage, SpecTypeId.HeatingLoad, SpecTypeId.CoolingLoad, SpecTypeId.HeatGain]);
        Add("V", UnitTypeId.Volts, [SpecTypeId.ElectricalPotential]);
        Add("A", UnitTypeId.Amperes, [SpecTypeId.Current]);
        Add("m3/h", UnitTypeId.CubicMetersPerHour, [SpecTypeId.AirFlow, SpecTypeId.Flow], ("l/s", UnitTypeId.LitersPerSecond));
        Add("m/s", UnitTypeId.MetersPerSecond, [SpecTypeId.Speed, SpecTypeId.HvacVelocity, SpecTypeId.PipingVelocity]);
        Add("Pa", UnitTypeId.Pascals, [SpecTypeId.HvacPressure, SpecTypeId.PipingPressure], ("kPa", UnitTypeId.Kilopascals));
        Add("MPa", UnitTypeId.Megapascals, [SpecTypeId.Stress]);
        Add("kN", UnitTypeId.Kilonewtons, [SpecTypeId.Force]);
        Add("degC", UnitTypeId.Celsius, [SpecTypeId.HvacTemperature, SpecTypeId.PipingTemperature, SpecTypeId.ElectricalTemperature]);
        Add("s", UnitTypeId.Seconds, [SpecTypeId.Time, SpecTypeId.Period]);
        Add("lm", UnitTypeId.Lumens, [SpecTypeId.LuminousFlux]);
        Add("lx", UnitTypeId.Lux, [SpecTypeId.Illuminance]);
        Add("", UnitTypeId.General, [SpecTypeId.Number]);
        return t;
    }

    /// <summary>Spec ids carry a version at the end, which does not change the meaning.</summary>
    static string Key(ForgeTypeId spec) => spec.TypeId.Split('-')[0];
    static Units? Of(Parameter p) => Table.GetValueOrDefault(Key(p.Definition.GetDataType()));

    /// <summary>The unit its numbers are told in, also while it is empty. Empty for a number without one.</summary>
    public static string Unit(Parameter p) => Of(p)?.Label ?? "";

    /// <summary>A number of this measure in the unit it is told in, and back. What has no unit of its own here goes in Revit's.</summary>
    public static double Out(ForgeTypeId spec, double inside) => Table.TryGetValue(Key(spec), out var u) ? Wire.Tidy(UnitUtils.ConvertFromInternalUnits(inside, u.Unit)) : inside;
    public static double In(ForgeTypeId spec, double told) => Table.TryGetValue(Key(spec), out var u) ? UnitUtils.ConvertToInternalUnits(told, u.Unit) : told;

    /// <summary>A unit by its short name, like mm, by the name Revit shows, or by the sign it writes after a number, like %.</summary>
    public static ForgeTypeId? UnitOf(ForgeTypeId spec, string name)
    {
        var known = Table.TryGetValue(Key(spec), out var u) ? u.Also.Prepend((u.Label, u.Unit)).FirstOrDefault(x => x.Item1 == name).Item2 : null;
        var all = UnitUtils.GetValidUnits(spec);
        return known ?? all.FirstOrDefault(id => Work.Same(LabelUtils.GetLabelForUnit(id), name)) ?? all.FirstOrDefault(id => FormatOptions.GetValidSymbols(id).Any(s => !s.Empty() && LabelUtils.GetLabelForSymbol(s).Trim() == name));
    }

    public static bool IsYesNo(Parameter p) => Key(p.Definition.GetDataType()) == Key(SpecTypeId.Boolean.YesNo);

    public static Value Read(Parameter p) => p.GetAssociatedGlobalParameter() is var g && g == ElementId.InvalidElementId ? Own(p) : Own(p) with { Global = g };

    static Value Own(Parameter p)
    {
        var doc = p.Element.Document;
        switch (p.StorageType)
        {
            case StorageType.String: return new(p.HasValue ? p.AsString() ?? "" : null);
            case StorageType.Integer:
                if (!p.HasValue) return new(null);
                if (IsYesNo(p)) return new(p.AsInteger() == 1);
                return new(p.AsInteger(), Shown: p.AsValueString());
            case StorageType.Double:
                if (!p.HasValue) return new(null);
                return Of(p) is { } u ? new(UnitUtils.ConvertFromInternalUnits(p.AsDouble(), u.Unit), u.Label, p.AsValueString()) : new(null, Shown: p.AsValueString());
            case StorageType.ElementId:
                var id = p.AsElementId();
                if (id == ElementId.InvalidElementId) return new(null);
                var name = doc.GetElement(id) is { } e ? e.Name : p.AsValueString();
                return new(string.IsNullOrEmpty(name) ? null : name, Shown: p.AsValueString()) { To = id };
            default: return new(null);
        }
    }

    static IEnumerable<(string Label, ForgeTypeId Unit)> Labels(Units u) => u.Also.Prepend((u.Label, u.Unit));
    /// <summary>The unit its numbers are told in, empty for a plain number, null when none is known here.</summary>
    public static string? LabelOf(ForgeTypeId spec) => Table.GetValueOrDefault(Key(spec))?.Label;
    /// <summary>In Revit's own units, by the name of the unit alone.</summary>
    public static double? In(string? unit, double told) => Table.Values.SelectMany(Labels).FirstOrDefault(l => l.Label == (unit ?? "?")).Unit is { } found ? UnitUtils.ConvertToInternalUnits(told, found) : null;

    /// <summary>The same amount, maybe told in two units.</summary>
    public static bool Same(double a, string unit, double b, string other)
    {
        if (unit == other) return Close(a, b, unit);
        foreach (var u in Table.Values)
            if (Labels(u).FirstOrDefault(l => l.Label == unit).Unit is { } x && Labels(u).FirstOrDefault(l => l.Label == other).Unit is { } y) return Close(UnitUtils.Convert(a, x, u.Unit), UnitUtils.Convert(b, y, u.Unit), u.Label);
        return false;
    }

    /// <summary>Turns a number with its unit into the unit of <see cref="Read"/> and into Revit's own.</summary>
    public static (double Read, double Internal) Number(Parameter p, double number, string? unit, string at) => Number(p.Definition.GetDataType(), p.Definition.Name, number, unit, at);
    public static (double Read, double Internal) Number(ForgeTypeId spec, string title, double number, string? unit, string at)
    {
        var u = Table.GetValueOrDefault(Key(spec)) ?? throw new Refusal("not_supported", $"'{title}': the units of this quantity are unknown to me, the number cannot be written", at);
        var allowed = string.Join(", ", Labels(u).Select(l => l.Label));
        var found = Labels(u).FirstOrDefault(l => l.Label == (unit ?? ""));
        if (found.Unit is null) throw new Refusal("bad_unit", u.Label.Length == 0 ? $"'{title}' is a number without units, unit is not needed" : $"'{title}': specify unit, allowed: {allowed}", at);
        var inside = UnitUtils.ConvertToInternalUnits(number, found.Unit);
        return (UnitUtils.ConvertFromInternalUnits(inside, u.Unit), inside);
    }

    public static bool Close(double asked, double got, string? unit) =>
        Math.Abs(asked - got) <= unit switch { "mm" => Sheet.LengthTolerance, "deg" => 0.001, _ => 1e-6 * Math.Max(1, Math.Abs(asked)) };

    /// <summary>All parameters under this name: a built-in name like WALL_BASE_OFFSET, or the name shown in Revit.</summary>
    public static IList<Parameter> Find(Element e, string name)
    {
        if (!char.IsAsciiLetterUpper(name[0]) || !Enum.TryParse<BuiltInParameter>(name, out var builtIn)) return e.GetParameters(name);
        return e.get_Parameter(builtIn) is { } p ? [p] : [];
    }
}

/// <summary>The ways to compare a value, the same in a search and in the rules of a filter.</summary>
static class Compare
{
    static readonly string[] Texts = ["contains", "begins", "ends"];
    public static readonly string[] Ops = ["eq", "ne", "gt", "ge", "lt", "le", .. Texts.SelectMany(t => new[] { t, "not_" + t }), "empty", "not_empty"];

    public static bool IsText(string op) => Texts.Any(op.EndsWith);
    public static bool Text(string op, string text, string part)
    {
        const StringComparison Any = StringComparison.CurrentCultureIgnoreCase;
        var not = op.StartsWith("not_", StringComparison.Ordinal);
        return not != (not ? op[4..] : op) switch { "contains" => text.Contains(part, Any), "begins" => text.StartsWith(part, Any), _ => text.EndsWith(part, Any) };
    }

    public static bool IsOrder(string op) => op is "gt" or "ge" or "lt" or "le";
    public static bool Number(string op, double got, double asked, bool equal) => op switch { "eq" => equal, "ne" => !equal, "gt" => !equal && got > asked, "ge" => equal || got > asked, "lt" => !equal && got < asked, _ => equal || got < asked };
}

/// <summary>Plain facts about any element.</summary>
static class Facts
{
    static readonly BuiltInParameter[] LevelParameters =
    [
        BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
        BuiltInParameter.RBS_START_LEVEL_PARAM, BuiltInParameter.STAIRS_BASE_LEVEL_PARAM, BuiltInParameter.ROOF_BASE_LEVEL_PARAM, BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM,
    ];

    public static Level? LevelOf(Element e)
    {
        if (e.Document.GetElement(e.LevelId) is Level own) return own;
        foreach (var which in LevelParameters)
            if (e.get_Parameter(which) is { StorageType: StorageType.ElementId } p && e.Document.GetElement(p.AsElementId()) is Level level) return level;
        return null;
    }

    public static string TypeName(ElementType t) => t.FamilyName.Length > 0 ? $"{t.FamilyName}: {t.Name}" : t.Name;

    public static JsonArray Mm(XYZ p) => new(p.X.Mm(), p.Y.Mm(), p.Z.Mm());

    /// <summary>The point by which an element is placed: its own point, the start of its line, or else the lowest corner of its box.</summary>
    public static (XYZ At, string Of)? Position(Element e) => e.Location switch
    {
        LocationPoint p => (p.Point, "point"),
        LocationCurve { Curve.IsBound: true } c => (c.Curve.GetEndPoint(0), "curve_start"),
        _ => e.get_BoundingBox(null) is { } box ? (box.Min, "box_min") : null,
    };

    /// <summary>Angle on the plan in degrees, 0..360, or null when the element has no direction.</summary>
    public static double? Angle(Element e)
    {
        double? radians = null;
        if (e.Location is LocationPoint p)
        {
            try { radians = p.Rotation; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        else if (e.Location is LocationCurve { Curve: Line line } && Math.Abs(line.Direction.Z) < 1e-9) radians = Math.Atan2(line.Direction.Y, line.Direction.X);
        return radians is { } r ? Turn(r * 180 / Math.PI) : null;
    }

    public static double Turn(double degrees) => (degrees % 360 + 360) % 360 is var a && a > 359.9999 ? 0 : a;
}
