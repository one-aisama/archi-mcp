using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>What is in the model, in one look.</summary>
static class Survey
{
    const int IdsShown = 100;

    public static JsonObject Take(Document doc)
    {
        var all = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => e.Category is not null).ToList();
        var byLevel = all.GroupBy(e => Facts.LevelOf(e)?.Id ?? ElementId.InvalidElementId).ToDictionary(g => g.Key, g => g.Count());
        return new JsonObject
        {
            ["file"] = doc.PathName, ["elements"] = all.Count,
            ["categories"] = List(all.GroupBy(e => e.Category.Id).OrderByDescending(g => g.Count()).Select(g =>
            {
                var c = g.First().Category;
                return new JsonObject { ["category"] = c.Name, ["built_in"] = c.BuiltInCategory.ToString(), ["sort"] = c.CategoryType == CategoryType.Model ? "model" : c.CategoryType.ToString().ToLowerInvariant(), ["count"] = g.Count() };
            })),
            ["levels"] = List(new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation)
                .Select(l => new JsonObject { ["name"] = l.Name, ["elevation_mm"] = l.ProjectElevation.Mm(), ["elements"] = byLevel.GetValueOrDefault(l.Id) })),
            ["types_in_use"] = List(all.Where(e => e.GetTypeId() != ElementId.InvalidElementId).GroupBy(e => (Category: e.Category.Name, Type: e.GetTypeId()))
                .Select(g => (g.Key.Category, Type: doc.GetElement(g.Key.Type) as ElementType, Count: g.Count())).Where(x => x.Type is not null)
                .OrderBy(x => x.Category).ThenByDescending(x => x.Count)
                .Select(x => new JsonObject { ["category"] = x.Category, ["type"] = Facts.TypeName(x.Type!), ["uid"] = x.Type!.UniqueId, ["count"] = x.Count })),
            ["phases"] = List(doc.Phases.Cast<Phase>().Select(p => new JsonObject { ["name"] = p.Name, ["created_here"] = all.Count(e => e.CreatedPhaseId == p.Id) })),
            ["worksets"] = doc.IsWorkshared ? List(new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).Select(w => new JsonObject { ["name"] = w.Name, ["open"] = w.IsOpen })) : null,
            ["links"] = List(new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
                .Select(l => new JsonObject { ["name"] = l.Name, ["loaded"] = RevitLinkType.IsLoaded(doc, l.Id) })),
            ["warnings"] = List(doc.GetWarnings().GroupBy(w => w.GetDescriptionText()).OrderByDescending(g => g.Count()).Select(g =>
            {
                var ids = g.SelectMany(w => w.GetFailingElements().Concat(w.GetAdditionalElements())).Distinct().ToList();
                return new JsonObject { ["text"] = g.Key, ["count"] = g.Count(), ["elements_total"] = ids.Count, ["element_ids"] = new JsonArray(ids.Take(IdsShown).Select(i => (JsonNode)i.Value).ToArray()) };
            })),
            ["rooms"] = Rooms(doc),
        };
    }

    /// <summary>A placed room without area is not enclosed, or lies over another room.</summary>
    static JsonObject Rooms(Document doc)
    {
        var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).OfType<Room>().ToList();
        static JsonArray Name(IEnumerable<Room> some) => List(some.Select(r => new JsonObject { ["name"] = r.Name, ["number"] = r.Number, ["element_id"] = r.Id.Value, ["uid"] = r.UniqueId }));
        return new JsonObject
        {
            ["total"] = rooms.Count, ["unplaced"] = Name(rooms.Where(r => r.Location is null)), ["not_enclosed"] = Name(rooms.Where(r => r.Location is not null && r.Area <= 0)),
        };
    }

    static JsonArray List(IEnumerable<JsonObject> rows) => new(rows.Cast<JsonNode>().ToArray());
}
