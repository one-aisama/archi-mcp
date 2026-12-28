using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>One value for the whole project, which parameters of any elements may take: element.set with global.</summary>
sealed class GlobalParameterKind : ElementKind
{
    public override string Name => "global_parameter";
    public override string Group => "parameters";
    public override string Title => "global parameter: one value for the whole project, element parameters take theirs from it";
    public override string Synonyms => "project variable, global parameter, one number for the whole project, control dimensions with one number";
    public override Type UniqueByName => typeof(GlobalParameter);
    public override bool Is(Element e) => e is GlobalParameter;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Name"),
        new("data", Kind.Text, $"What it stores: {Terms.CommonData}, or as Revit calls it") { Alike = (_, asked, got) => Terms.DataOf(asked) is { } a && a == Terms.DataOf(got.ToString()) },
        new("value", Kind.Text, "Value: length in mm, area in m², angle in degrees, 1 or 0 for 'yes' and 'no', material name") { Optional = true, OrNumber = true, Of = "formula", Alike = Alike },
        new("formula", Kind.Text, "Formula, as in Revit: 'Floor height / 2'. Revit calculates the value from it") { Optional = true, None = true, Of = "value" },
        Field.Ref<Dimension>("from_dimension", "Take the value from this dimension") with { Optional = true, None = true, Of = "value" },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var p = (GlobalParameter)e;
        var data = p.GetDefinition().GetDataType();
        return new()
        {
            ["name"] = p.Name, ["data"] = Terms.Data(data), ["value"] = p.GetValue() switch
            {
                DoubleParameterValue d => Measure.Out(data, d.Value), IntegerParameterValue i => i.Value, StringParameterValue s => s.Value,
                ElementIdParameterValue id => Look.Uid(work, id.Value), _ => null,
            },
            ["formula"] = p.IsDrivenByFormula ? p.GetFormula() : null, ["from_dimension"] = p.IsDrivenByDimension ? Look.Uid(work, p.GetLabeledDimensions().First()) : null,
        };
    }

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        if (!GlobalParametersManager.IsUniqueName(work.Doc, name) || !NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"Revit does not accept the name '{name}' for a global parameter", a.Where("name"));
        if (new[] { "value", "formula", "from_dimension" }.Count(a.Has) != 1) throw new Refusal("bad_args", "Exactly one of value, formula, from_dimension is needed", a.At);
        var data = Terms.DataOf(a, "data");
        var made = GlobalParameter.Create(work.Doc, name, data);
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var p = (GlobalParameter)e;
        if (a.New("data") && !a.ForNew) throw new Refusal("not_supported", "Revit does not change the data type of an existing parameter: create a new one", a.Where("data"));
        Rename(p, a);
        if (a.AnyNew("value", "formula") || a.Names("from_dimension") && !a.Has("from_dimension"))
        {
            if (p.IsDrivenByDimension) p.UnlabelDimension(p.GetLabeledDimensions().First());
            if (p.IsReporting) p.IsReporting = false;
            if (p.IsDrivenByFormula) p.SetFormula("");
        }
        if (a.New("from_dimension") && a.Has("from_dimension"))
        {
            if (!p.HasValidTypeForReporting()) throw new Refusal("bad_args", "Only a length or an angle can be taken from a dimension", a.Where("from_dimension"));
            p.SetDrivingDimension(work.Get<Dimension>(a, "from_dimension").Id);
        }
        else if (a.New("formula") && a.Has("formula"))
        {
            if (!p.IsValidFormula(a.Text("formula"))) throw new Refusal("bad_args", $"Revit does not accept the formula '{a.Text("formula")}'", a.Where("formula"));
            p.SetFormula(a.Text("formula"));
        }
        else if (a.New("value")) p.SetValue(Given(work, p, a));
        return true;
    }

    static ParameterValue Given(Work work, GlobalParameter p, Args a)
    {
        var (text, data) = (a.Json["value"]!.ToString().Trim(), p.GetDefinition().GetDataType());
        Refusal Wrong(string need) => new("bad_args", $"'{p.Name}': {need} is needed", a.Where("value"));
        switch (p.GetValue())
        {
            case DoubleParameterValue: return new DoubleParameterValue(Measure.In(data, Plain(text) ?? throw Wrong("a number")));
            case IntegerParameterValue: return new IntegerParameterValue(Plain(text) is { } n && n % 1 == 0 && Math.Abs(n) < int.MaxValue ? (int)n : throw Wrong("a whole number; for 'yes' and 'no' use 1 or 0"));
            case ElementIdParameterValue: return new ElementIdParameterValue((work.Find(text, typeof(Material), at: a.Where("value")) ?? work.Find(text, typeof(Element), at: a.Where("value")) ?? throw Wrong("the name or uid of something that is in the project")).Id);
            default: return new StringParameterValue(text);
        }
    }

    static double? Plain(string text) => double.TryParse(text.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) && double.IsFinite(x) ? x : null;

    static bool Alike(Work work, string asked, JsonNode got) => got.GetValueKind() == JsonValueKind.Number
        ? Plain(asked) is { } a && Math.Abs(a - got.GetValue<double>()) <= 1e-6 * Math.Max(1, Math.Abs(a))
        : work.ByUid(got.ToString()) is { } e && work.Find(asked, e.GetType())?.Id == e.Id;
}

/// <summary>In which units and with which signs the project shows its numbers. Commands take and give their own units whatever is set here.</summary>
sealed class SetUnits : EditCommand
{
    static readonly (string, DecimalSymbol)[] Decimals = [("comma", DecimalSymbol.Comma), ("dot", DecimalSymbol.Dot)];
    static readonly (string, DigitGroupingSymbol)[] Groups = [("space", DigitGroupingSymbol.Space), ("comma", DigitGroupingSymbol.Comma), ("dot", DigitGroupingSymbol.Dot), ("apostrophe", DigitGroupingSymbol.Apostrophe)];

    public override string Name => "units.set";
    public override string Group => "annotation";
    public override string Title => "Project units: how Revit shows numbers on drawings, in tags and schedules, comma or point in decimals";
    public override string Synonyms => "space between thousands, "
        + "millimeters or meters, units of measure, number rounding, project units, decimal places, degrees or percent, "
        + "feet and inches, square feet, imperial units, decimal symbol, digit grouping, thousands separator";
    public override Field[] Fields =>
    [
        new("units", Kind.List, "Number format by what is measured")
        {
            Optional = true, Item = [new("data", Kind.Text, $"What is measured: {Terms.CommonData}, or as Revit calls it"), .. Formats.Fields.Where(f => f.Name != "plus")],
        },
        new("decimal", Kind.Choice, "Decimal symbol in all numbers of the project") { Options = Decimals.Keys(), Optional = true },
        new("group_by", Kind.Choice, "What separates digit groups where they are separated (grouping)") { Options = Groups.Keys(), Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        if (!a.Has("units") && !a.Has("decimal") && !a.Has("group_by")) throw new Refusal("bad_args", "Name what to set: units, decimal or group_by", a.At);
        var before = doc.GetUnits();
        var all = a.List("units").Select(x => Read(doc, before, x)).ToList();
        if (all.GroupBy(x => x.Data).FirstOrDefault(g => g.Count() > 1) is { } twice) throw new Refusal("bad_args", $"'{twice.First().Title}' is given twice", twice.Last().At);
        var signs = Signs(a, before);
        var needed = all.Where(x => !Formats.Same(before.GetFormatOptions(x.Data), x.Asked)).ToList();
        if (needed.Count > 0 || Signs(before) != signs)
            edit.Do(Title, () =>
            {
                var units = doc.GetUnits();
                foreach (var x in needed) units.SetFormatOptions(x.Data, x.Asked);
                (units.DecimalSymbol, units.DigitGroupingSymbol) = signs;
                doc.SetUnits(units);
            });
        // The units belong to the file, not to an element; the information about the project stands for the file.
        foreach (var x in all)
        {
            edit.Prove(doc.ProjectInformation.Id, $"units '{x.Title}'", _ =>
            {
                if (doc.GetUnits().GetFormatOptions(x.Data) is var got && !Formats.Same(got, x.Asked)) throw Mismatch($"Units '{x.Title}'", x.At, Formats.Read(x.Asked), Formats.Read(got));
            });
            edit.Row(new JsonObject { ["data"] = x.Title, ["was"] = Formats.Read(before.GetFormatOptions(x.Data)), ["now"] = Formats.Read(doc.GetUnits().GetFormatOptions(x.Data)), ["already"] = !needed.Contains(x) });
        }
        if (!a.Has("decimal") && !a.Has("group_by")) return;
        edit.Prove(doc.ProjectInformation.Id, "symbols in numbers", _ =>
        {
            if (Signs(doc.GetUnits()) is var got && got != signs) throw Mismatch("Symbols in numbers", a.At, Told(signs), Told(got));
        });
        edit.Row(new JsonObject { ["was"] = Told(Signs(before)), ["now"] = Told(Signs(doc.GetUnits())), ["already"] = Signs(before) == signs });
    }

    static (DecimalSymbol Decimal, DigitGroupingSymbol Group) Signs(Autodesk.Revit.DB.Units units) => (units.DecimalSymbol, units.DigitGroupingSymbol);
    static JsonObject Told((DecimalSymbol Decimal, DigitGroupingSymbol Group) signs) => new() { ["decimal"] = Decimals.Key(signs.Decimal), ["group_by"] = Groups.Key(signs.Group) };

    /// <summary>The same sign cannot do both. When only one is asked for, the other gives way: thousands go by a space then.</summary>
    static (DecimalSymbol Decimal, DigitGroupingSymbol Group) Signs(Args a, Autodesk.Revit.DB.Units now)
    {
        var (sign, group) = (a.Has("decimal") ? Decimals.Of(a.Text("decimal")) : now.DecimalSymbol, a.Has("group_by") ? Groups.Of(a.Text("group_by")) : now.DigitGroupingSymbol);
        if (Decimals.Key(sign) != Groups.Key(group)) return (sign, group);
        if (a.Has("group_by")) throw new Refusal("bad_args", $"The same symbol separates decimals: name decimal {(sign == DecimalSymbol.Comma ? "dot" : "comma")} or a different group_by", a.Where("group_by"));
        return (sign, DigitGroupingSymbol.Space);
    }

    static (ForgeTypeId Data, string Title, FormatOptions Asked, string At) Read(Document doc, Autodesk.Revit.DB.Units now, Args a)
    {
        var data = Terms.DataOf(a, "data");
        if (!UnitUtils.IsMeasurableSpec(data)) throw new Refusal("bad_args", $"'{a.Text("data")}' has no units", a.Where("data"));
        return (data, LabelUtils.GetLabelForSpec(data), Formats.Of(doc, now.GetFormatOptions(data), data, a), a.At);
    }
}
