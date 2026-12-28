using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Mechanical;

namespace Archi.Revit.Engine;

/// <summary>Thermal properties of the envelope, a named set the calculation of loads goes by: what is not chosen is taken from the building.</summary>
sealed class SpaceConstructionKind : ElementKind
{
    static readonly (string Field, ConstructionType Type, string Title)[] Surfaces =
    [
        ("exterior_wall", ConstructionType.ExteriorWall, "Exterior walls"), ("interior_wall", ConstructionType.InteriorWall, "Interior walls"),
        ("underground_wall", ConstructionType.UndergroundWall, "Underground walls"), ("roof", ConstructionType.Roof, "Roof"), ("floor", ConstructionType.Floor, "Floor"),
        ("ceiling", ConstructionType.Ceiling, "Ceiling"), ("slab", ConstructionType.Slab, "Slab on grade"), ("door", ConstructionType.Door, "Doors"),
        ("exterior_window", ConstructionType.ExteriorWindow, "Exterior windows"), ("interior_window", ConstructionType.InteriorWindow, "Interior windows"),
        ("skylight", ConstructionType.Skylight, "Skylights"),
    ];

    public override string Name => "space_construction";
    public override string Group => "spaces";
    public override string Title => "thermal properties of the envelope for load calculation: a named set of constructions with U values from the Revit catalog";
    public override string Synonyms => "wall thermal properties for loads, envelope U values, building constructions, construction set, U-values";
    public override Type? UniqueByName => typeof(MEPBuildingConstruction);
    public override bool Is(Element e) => e is MEPBuildingConstruction;

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Set name"),
        .. Surfaces.Select(p => new Field(p.Field, Kind.Text, $"{p.Title}: name of a construction from the Revit catalog, as written there (with or without U). null: as for the building") { Optional = true, None = true }),
    ];

    static string Plain(string name) => name.IndexOf(" (U=", StringComparison.Ordinal) is var at && at > 0 ? name[..at] : name;

    public override JsonObject Read(Work work, Element e)
    {
        var set = (MEPBuildingConstruction)e;
        var values = new JsonObject { ["name"] = e.Name };
        foreach (var p in Surfaces) values[p.Field] = set.GetBuildingConstructionOverride(p.Type) ? set.GetBuildingConstruction(p.Type)?.Name : null;
        return values;
    }

    /// <summary>Revit makes a set only through the constructions of some space; the set itself belongs to the project.</summary>
    public override Element Create(Work work, Args a)
    {
        CheckName(work, a, null);
        var space = SpaceKind.Placed(work.Doc).FirstOrDefault()
            ?? throw new Refusal("not_supported", "Revit creates a construction set only when the project has at least one space: first space.create or job.spaces", a.Where("name"));
        var set = space.SpaceConstruction.NewConstruction(a.Text("name")) as Element
            ?? throw new Refusal("revit_refused", "Revit does not create a construction set", a.Where("name"));
        work.Doc.Regenerate();
        Write(work, (MEPBuildingConstruction)set, a);
        return set;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name"))
        {
            CheckName(work, a, e.Id);
            e.Name = a.Text("name");
        }
        Write(work, (MEPBuildingConstruction)e, a);
        return true;
    }

    static void CheckName(Work work, Args a, ElementId? own)
    {
        if (new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_EAConstructions).OfType<MEPBuildingConstruction>().Any(c => c.Id != own && Work.Same(c.Name, a.Text("name"))))
            throw new Refusal("exists_different", $"Set '{a.Text("name")}' already exists, take another name", a.Where("name"));
    }

    static void Write(Work work, MEPBuildingConstruction set, Args a)
    {
        foreach (var p in Surfaces)
        {
            if (!a.Named(p.Field) || !a.New(p.Field) && a.Has(p.Field)) continue;
            if (!a.Has(p.Field))
            {
                set.SetBuildingConstructionOverride(p.Type, false);
                continue;
            }
            var asked = a.Text(p.Field);
            var all = set.GetConstructions(p.Type).Cast<Construction>().ToList();
            var same = all.Where(c => Work.Same(c.Name, asked)).ToList();
            if (same.Count == 0) same = all.Where(c => Work.Same(Plain(c.Name), asked)).ToList();
            if (same.Count != 1)
                throw new Refusal(same.Count == 0 ? "not_found" : "ambiguous", $"'{asked}': {(same.Count == 0 ? "there is no such construction" : "there are several such, give it together with (U=…)")}. There are: {string.Join("; ", (same.Count == 0 ? all : same).Select(c => c.Name).Take(40))}", a.Where(p.Field));
            set.SetBuildingConstructionOverride(p.Type, true);
            set.SetBuildingConstruction(p.Type, same[0]);
            // The full name of the catalogue is what will be read back.
            if (same[0].Name != asked) a.Yield(p.Field, same[0].Name);
        }
    }
}
