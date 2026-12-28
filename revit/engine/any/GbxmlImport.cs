using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Loads of a building from a gbXML file, as Revit's own import brings them.</summary>
sealed class GbxmlImport : EditCommand
{
    public override string Name => "import.gbxml";
    public override string Group => "energy";
    public override string Title => "Import gbXML: loads from a file";
    public override string Synonyms => "import loads";
    public override Field[] Fields => [new("path", Kind.Text, "Full path to the .xml or .gbxml file")];

    protected override void Apply(Edit edit)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        var path = a.Text("path");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new Refusal("not_found", $"File '{path}' does not exist. The full path is needed", a.Where("path"));
        HashSet<ElementId> All() => new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElementIds().ToHashSet();
        var before = All();
        var done = false;
        edit.Do(Title, () =>
        {
            var options = new GBXMLImportOptions();
            try { done = doc.Import(path, options); }
            catch (Autodesk.Revit.Exceptions.ApplicationException e) { throw new Refusal("revit_refused", $"Revit cannot read this gbXML: {e.Message}", a.Where("path")); }
        });
        var made = All().Except(before).Select(doc.GetElement).Where(e => e is not null).ToList();
        if (!done || made.Count == 0) throw new Refusal("revit_refused", "Revit took nothing from the file: it has no analysis results, or the project is not suitable (import works only in MEP disciplines projects)", a.Where("path"));
        foreach (var e in made) edit.Outcome.Own.Add(e.Id);
        var first = made[0].Id;
        edit.Prove(first, "gbXML import", now => { if (now is null) throw Mismatch("gbXML import", a.At, "elements", "absent"); });
        edit.Row(new JsonObject
        {
            ["made"] = made.Count,
            ["by_category"] = new JsonObject(made.GroupBy(e => e.Category?.Name ?? e.GetType().Name).OrderByDescending(g => g.Count()).Take(15).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
        });
    }
}
