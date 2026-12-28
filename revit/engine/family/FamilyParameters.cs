using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The parameters of a family document. They are looked up by name every time: one whose making was taken back brings the
/// whole of Revit down when it is touched.
/// </summary>
sealed class FamilyParameters(Document doc)
{
    /// <summary>Parameters made for one place only, by what they hold and what they say.</summary>
    readonly Lazy<Dictionary<(string, string), string>> helpers = new(() => new FamilyParameters(doc).There().Where(p => p.IsHelper).GroupBy(p => (p.Data.TypeId, p.Formula!.Key)).ToDictionary(g => g.Key, g => g.First().Name));
    FamilyManager Manager => doc.FamilyManager;

    static FamilyParameters() => Expression.Mm = LabelUtils.GetLabelForSymbol(SymbolTypeId.Mm);

    public FamilyParameter this[string name] => Manager.get_Parameter(name) ?? throw new InvalidOperationException($"no parameter {name}");
    public bool Has(string name) => Manager.get_Parameter(name) is not null;
    public Expression.Name Name(string name) => new(name, FamilyParam.QuantityOf(this[name].Definition.GetDataType()));

    /// <summary>The name of a parameter that is this: the asked one itself, or one more with a formula.</summary>
    public string Helper(Expression what, ForgeTypeId? data = null)
    {
        data ??= SpecTypeId.Length;
        if (what is Expression.Name n && this[n.Of].Definition.GetDataType() == data) return n.Of;
        if (helpers.Value.TryGetValue((data.TypeId, what.Key), out var there) && Has(there)) return there;
        var name = Enumerable.Range(1, 1000).Select(i => FamilyParam.Helper + i).First(x => !Has(x));
        Manager.AddParameter(name, new ForgeTypeId(), data, what.Names().Any(x => this[x].IsInstance));
        Formula(name, what, "");
        return helpers.Value[(data.TypeId, what.Key)] = name;
    }

    /// <summary>Takes away those that nothing goes by any more.</summary>
    public void Tidy()
    {
        var acting = Acting();
        foreach (var p in There().Where(p => p.IsHelper && !acting.Contains(p.Name))) Manager.RemoveParameter(this[p.Name]);
    }

    public void Formula(string name, Expression what, string at)
    {
        var text = what.Formula(FamilyParam.QuantityOf(this[name].Definition.GetDataType()));
        try { Manager.SetFormula(this[name], text); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit did not accept the formula of parameter '{name}' = {text}: {e.Message.Split('\n')[0]}", at); }
    }

    /// <summary>Has a parameter hold a dimension or a number of copies.</summary>
    /// <param name="apart">It is drawn at another size than the parameter has. Revit gives the parameter the size drawn, and it has to get its own back.</param>
    public void Hold(string name, bool apart, Action<FamilyParameter> by)
    {
        var (own, formula) = (this[name], this[name].Formula);
        var now = Value(own);
        if (apart && formula is not null) Manager.SetFormula(own, null);
        by(own);
        if (!apart) return;
        doc.Regenerate();
        if (formula is not null) Manager.SetFormula(own, formula);
        else if (own.StorageType == StorageType.Integer) Manager.Set(own, now?.GetValue<int>() ?? 0);
        else Manager.Set(own, Archi.Revit.Engine.Measure.In(own.Definition.GetDataType(), now?.GetValue<double>() ?? 0));
        doc.Regenerate();
    }

    public void Add(FamilyParam p)
    {
        if (Has(p.Name))
        {
            if (p.PerInstance != this[p.Name].IsInstance)
            {
                if (IsOwn(p.Name)) throw new Refusal("not_supported", $"Families of this category always have parameter '{p.Name}', and its value is {(p.PerInstance ? "one per type" : "separate for each instance")}: Revit lets this be changed only by hand. Make your own parameter with another name", p.At);
                if (p.PerInstance) Manager.MakeInstance(this[p.Name]); else Manager.MakeType(this[p.Name]);
            }
            if (p.Formula is null && !string.IsNullOrEmpty(this[p.Name].Formula)) Manager.SetFormula(this[p.Name], null);
            if (p.Shared is not null && !this[p.Name].IsShared) ParameterKind.Shared(doc, p.Shared, p.Name, p.Data, p.At + ".shared", d => Manager.ReplaceParameter(this[p.Name], d, this[p.Name].Definition.GetGroupTypeId(), p.PerInstance));
            return;
        }
        var section = p.Section is { } asked ? Terms.SectionOf(asked) ?? throw new Refusal("not_found", $"There is no group '{asked}' in the properties palette", p.At + ".section")
            : p.IsMaterial ? GroupTypeId.Materials : p.IsYesNo ? GroupTypeId.Visibility : p.IsText ? GroupTypeId.IdentityData : GroupTypeId.Geometry;
        if (p.Shared is null) Manager.AddParameter(p.Name, section, p.Data, p.PerInstance);
        else ParameterKind.Shared(doc, p.Shared, p.Name, p.Data, p.At + ".shared", d => Manager.AddParameter(d, section, p.PerInstance));
    }

    /// <summary>Takes a parameter away. Revit would take away with it the formulas it stands in.</summary>
    public void Remove(string name, string at)
    {
        if (There().FirstOrDefault(p => p.Name != name && Stands(p).Contains(name)) is { } user) throw new Refusal("bad_args", $"Parameter '{name}' cannot be removed: '{user.Name}' is calculated from it", at);
        if (IsOwn(name)) throw new Refusal("not_supported", $"Families of this category always have parameter '{name}'", at);
        Manager.RemoveParameter(this[name]);
    }

    /// <summary>Revit's own parameter of the category: it is there in any family of this sort.</summary>
    public bool IsOwn(string name) => this[name].Definition is InternalDefinition { BuiltInParameter: not BuiltInParameter.INVALID };

    /// <summary>For the current type.</summary>
    public void Set(FamilyParam p, JsonNode value)
    {
        var parameter = this[p.Name];
        if (p.IsMaterial) Manager.Set(parameter, FamilyLooks.Material(doc, value.GetValue<string>()).Id);
        else if (p.IsText) Manager.Set(parameter, value.GetValue<string>());
        else if (parameter.StorageType == StorageType.Integer) Manager.Set(parameter, (int)FamilyParam.Count(value));
        else Manager.Set(parameter, Archi.Revit.Engine.Measure.In(p.Data, FamilyParam.Count(value)));
    }

    /// <summary>What the family has by itself, with the values of its current type.</summary>
    public List<FamilyParam> There()
    {
        var all = Manager.GetParameters().Where(p => p.StorageType != StorageType.None).ToList();
        var known = all.Select(p => new FamilyParam(p.Definition.Name, p.Definition.GetDataType(), p.IsInstance, Value(p), null, p.IsShared ? p.GUID.ToString() : null, Terms.Section(p.Definition.GetGroupTypeId()), "")).ToList();
        var measures = known.Where(p => p.Counts).GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Quantity);
        return known.Zip(all, (k, p) =>
        {
            if (string.IsNullOrEmpty(p.Formula)) return k;
            // A formula may hold what requests have no words for, such as texts and tables of sizes.
            try { return k with { Formula = Expression.Parse(p.Formula, measures, "") }; }
            catch (Refusal) { return k with { Raw = p.Formula }; }
        }).ToList();
    }

    /// <summary>What its formula is counted from.</summary>
    IEnumerable<string> Stands(FamilyParam p) => p.Formula?.Names() ?? (p.Raw is { } raw ? Manager.GetParameters().Select(q => q.Definition.Name).Where(raw.Contains) : []);

    /// <summary>The parameters that something in the family goes by, itself or through the formulas of others.</summary>
    public HashSet<string> Acting()
    {
        var acting = FamilyFrame.Labels(doc);
        acting.UnionWith(Manager.GetParameters().Where(p => !p.AssociatedParameters.IsEmpty).Select(p => p.Definition.Name));
        acting.UnionWith(new FilteredElementCollector(doc).OfClass(typeof(BaseArray)).Cast<BaseArray>().Select(a => a.Label?.Definition.Name).OfType<string>());
        return Down(acting);
    }

    /// <summary>These parameters and all that they are counted from.</summary>
    public HashSet<string> Down(IEnumerable<string> of)
    {
        var (all, down) = (There(), of.ToHashSet());
        for (int before = -1; before != down.Count;)
        {
            before = down.Count;
            foreach (var p in all.Where(p => down.Contains(p.Name)).ToList()) down.UnionWith(Stands(p));
        }
        return down;
    }

    public JsonNode? Value(FamilyParameter p, FamilyType? of = null)
    {
        if ((of ?? Manager.CurrentType) is not { } type || !type.HasValue(p)) return null;
        var data = p.Definition.GetDataType();
        return p.StorageType switch
        {
            StorageType.Double => type.AsDouble(p) is { } d ? Archi.Revit.Engine.Measure.Out(data, d) : null,
            StorageType.Integer => type.AsInteger(p) is { } i ? data == SpecTypeId.Boolean.YesNo ? i == 1 : i : null,
            StorageType.String => type.AsString(p),
            _ => type.AsElementId(p) is { } id && doc.GetElement(id) is { } e ? e.Name : null,
        };
    }
}
