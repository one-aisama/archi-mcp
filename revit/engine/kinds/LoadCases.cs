using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A word that load cases or combinations are marked with: it has nothing but a name.</summary>
abstract class LoadWordKind : ElementKind
{
    public override string Group => "analytical model";
    public override bool Is(Element e) => UniqueByName!.IsInstanceOfType(e);
    public override Field[] Fields => [new("name", Kind.Text, "Name")];
    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name };
    public override bool Change(Work work, Element e, Args a) { Rename(e, a); return true; }
}

sealed class LoadNatureKind : LoadWordKind
{
    public override string Name => "load_nature";
    public override string Title => "load nature: dead, snow. Load cases are marked with it";
    public override string Synonyms => "kind of load, dead or live load, long-term, short-term";
    public override Type UniqueByName => typeof(LoadNature);
    public override Element Create(Work work, Args a) => LoadNature.Create(work.Doc, Proper(a));
}

sealed class LoadUsageKind : LoadWordKind
{
    public override string Name => "load_usage";
    public override string Title => "load combination usage: strength, deflections. Combinations are marked with it";
    public override string Synonyms => "first group of limit states, second group of limit states, what the combination is for, ULS, SLS";
    public override Type UniqueByName => typeof(LoadUsage);
    public override Element Create(Work work, Args a) => LoadUsage.Create(work.Doc, Proper(a));
}

/// <summary>One of the actions a structure is calculated for. The loads themselves name the case they belong to.</summary>
sealed class LoadCaseKind : ElementKind
{
    static readonly (string Word, LoadCaseCategory Make, BuiltInCategory Of)[] Sorts =
    [
        ("dead", LoadCaseCategory.Dead, BuiltInCategory.OST_LoadCasesDead), ("live", LoadCaseCategory.Live, BuiltInCategory.OST_LoadCasesLive),
        ("wind", LoadCaseCategory.Wind, BuiltInCategory.OST_LoadCasesWind), ("snow", LoadCaseCategory.Snow, BuiltInCategory.OST_LoadCasesSnow),
        ("roof_live", LoadCaseCategory.RoofLive, BuiltInCategory.OST_LoadCasesRoofLive), ("accidental", LoadCaseCategory.Accidental, BuiltInCategory.OST_LoadCasesAccidental),
        ("temperature", LoadCaseCategory.Temperature, BuiltInCategory.OST_LoadCasesTemperature), ("seismic", LoadCaseCategory.Seismic, BuiltInCategory.OST_LoadCasesSeismic),
    ];

    public override string Name => "load_case";
    public override string Group => "analytical model";
    public override string Title => "load case: self-weight, live, snow, wind";
    public override string Synonyms => "load case, loading condition, snow load, wind load, live load, self-weight";
    public override Type UniqueByName => typeof(LoadCase);
    public override bool Is(Element e) => e is LoadCase;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Load case name"),
        Field.Ref<LoadNature>("nature", "Load nature"),
        new("category", Kind.Choice, "Category: dead, live, wind, snow, roof_live (live on the roof), accidental, temperature, seismic")
            { Options = Sorts.Select(s => s.Word).ToArray() },
        new("number", Kind.Number, "Sequence number, each load case has its own. If not named, Revit gives it") { Whole = true, Min = 1, Max = 1e6, Optional = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var c = (LoadCase)e;
        var word = Sorts.FirstOrDefault(s => (long)s.Of == c.SubcategoryId.Value).Word;
        return new() { ["name"] = c.Name, ["nature"] = work.Doc.GetElement(c.NatureId)?.UniqueId, ["category"] = word ?? $"custom: {Category.GetCategory(work.Doc, c.SubcategoryId)?.Name}",
            ["number"] = c.Number };
    }

    public override Element Create(Work work, Args a)
    {
        var made = LoadCase.Create(work.Doc, Proper(a), work.Get<LoadNature>(a, "nature").Id, Sorts.First(s => s.Word == a.Text("category")).Make);
        Number(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var c = (LoadCase)e;
        if (a.New("name")) Rename(c, a);
        if (a.New("nature")) c.NatureId = work.Get<LoadNature>(a, "nature").Id;
        if (a.New("category")) c.SubcategoryId = new(Sorts.First(s => s.Word == a.Text("category")).Of);
        Number(work, c, a);
        return true;
    }

    static void Number(Work work, LoadCase c, Args a)
    {
        if (!a.New("number") || a.Whole("number", 0) is var number && number == c.Number) return;
        if (!LoadCase.IsNumberUnique(work.Doc, number)) throw new Refusal("exists_different", $"Number {number} already belongs to another load case", a.Where("number"));
        c.Number = number;
    }
}

/// <summary>Load cases put together with factors. Which factors a code asks for, the agent decides.</summary>
sealed class LoadCombinationKind : ElementKind
{
    public override string Name => "load_combination";
    public override string Group => "analytical model";
    public override string Title => "load combination: load cases with factors. The agent gives the factors per the design codes";
    public override string Synonyms => "design load combinations, design force combinations, load combination, combinations of load cases, combination factors, combination";
    public override Type UniqueByName => typeof(LoadCombination);
    public override bool Is(Element e) => e is LoadCombination;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Combination name"),
        new("parts", Kind.List, "What is added up; on editing: the whole list")
            { AnyOrder = true, Item = [Field.Ref<Element>("case", "Load case or another combination", e => e is LoadCase or LoadCombination), new("factor", Kind.Number, "Factor")] },
        new("state", Kind.Choice, "Limit state: ultimate is strength (first group), service is deflections and cracks (second)") { Options = ["service", "ultimate"] },
        new("type", Kind.Choice, "sum: sum, envelope: the worst of what is named") { Options = ["sum", "envelope"], Optional = true, Otherwise = "sum" },
        new("usages", Kind.List, "Usages of the combination") { Optional = true, AnyOrder = true, Item = [Field.Ref<LoadUsage>("usage", "Usage (load_usage)")] },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var c = (LoadCombination)e;
        return new()
        {
            ["name"] = c.Name, ["state"] = Spec("state").Options[(int)c.State], ["type"] = Spec("type").Options[(int)c.Type],
            ["parts"] = new JsonArray(c.GetComponents().Select(p => (JsonNode)new JsonObject { ["case"] = work.Doc.GetElement(p.LoadCaseOrCombinationId)?.UniqueId,
                ["factor"] = Wire.Tidy(p.Factor) }).ToArray()),
            ["usages"] = new JsonArray(c.GetUsageIds().Select(i => (JsonNode)new JsonObject { ["usage"] = work.Doc.GetElement(i)?.UniqueId }).ToArray()),
        };
    }
    Field Spec(string name) => Fields.First(f => f.Name == name);

    public override Element Create(Work work, Args a)
    {
        var made = LoadCombination.Create(work.Doc, Proper(a), (LoadCombinationType)Index(a, "type"), (LoadCombinationState)Index(a, "state"));
        Fill(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var c = (LoadCombination)e;
        if (a.New("name")) Rename(c, a);
        if (a.New("type")) c.Type = (LoadCombinationType)Index(a, "type");
        if (a.New("state")) c.State = (LoadCombinationState)Index(a, "state");
        Fill(work, c, a);
        return true;
    }

    static int Index(Args a, string field) => Array.IndexOf(a.Spec(field).Options, a.Text(field));

    static void Fill(Work work, LoadCombination c, Args a)
    {
        if (a.New("parts"))
        {
            var parts = new List<LoadComponent>();
            foreach (var row in a.List("parts"))
            {
                var part = work.Get<Element>(row, "case");
                if (parts.Any(p => p.LoadCaseOrCombinationId == part.Id)) throw new Refusal("bad_args", $"'{part.Name}' is named twice: add up the factors", row.Where("case"));
                if (Holds(part, c)) throw new Refusal("bad_args", $"'{part.Name}' is itself made up of '{c.Name}'", row.Where("case"));
                parts.Add(new(part.Id, row.Number("factor")));
            }
            c.SetComponents(parts);
        }
        if (a.New("usages")) c.SetUsageIds(a.List("usages").Select(u => work.Get<LoadUsage>(u, "usage").Id).Distinct().ToList());
    }

    /// <summary>The combination is that one or is put together from it.</summary>
    static bool Holds(Element part, LoadCombination that) => part.Id == that.Id || part is LoadCombination c && c.GetCaseAndCombinationIds().Any(i => Holds(part.Document.GetElement(i), that));
}
