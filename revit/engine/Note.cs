using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace Archi.Revit.Engine;

/// <summary>
/// What the geometry alone cannot tell, kept inside the element: which of several equal namings was asked for.
/// The first corner of an outline, the side a cut looks from, the point on a dimension line and what its ends
/// were called. The values themselves are always read from the model.
/// </summary>
static class Note
{
    static readonly Guid Id = new("8d3f4b7a-2c51-4f0e-9b64-1a7e0c9d5e22");

    static Schema Schema => Schema.Lookup(Id) ?? Create();

    static Schema Create()
    {
        var b = new SchemaBuilder(Id);
        b.SetSchemaName("ArchiNote");
        b.SetReadAccessLevel(AccessLevel.Public);
        b.SetWriteAccessLevel(AccessLevel.Public);
        b.AddSimpleField("data", typeof(string));
        return b.Finish();
    }

    public static void Write(Element e, JsonObject data)
    {
        var entity = new Entity(Schema);
        entity.Set("data", data.Text());
        e.SetEntity(entity);
    }

    /// <summary>All elements of the class that carry a note.</summary>
    public static IEnumerable<T> On<T>(Document doc) where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).WherePasses(new ExtensibleStorageFilter(Schema.GUID)).Cast<T>().ToList();

    public static JsonObject? Read(Element e)
    {
        var entity = e.GetEntity(Schema);
        return entity.IsValid() ? JsonNode.Parse(entity.Get<string>("data"))!.AsObject() : null;
    }

    const string Began = "template_until";
    /// <summary>What a new file has got from its template is nobody's work. Revit counts elements as they come, so the last one of that moment tells them from all that is drawn later.</summary>
    public static void Begin(Document doc)
    {
        using var t = new Transaction(doc, "Archi: notes");
        t.Start();
        var note = Read(doc.ProjectInformation) ?? [];
        note[Began] = new FilteredElementCollector(doc).WherePasses(new LogicalOrFilter(new ElementIsElementTypeFilter(), new ElementIsElementTypeFilter(true))).ToElementIds().Max(i => i.Value);
        Write(doc.ProjectInformation, note);
        t.Commit();
    }
    /// <summary>The number of the last element that came with the template, or none when the file was not begun by Archi.</summary>
    public static long Template(Document doc) => Read(doc.ProjectInformation)?[Began]?.GetValue<long>() ?? -1;

    /// <summary>What a job has made the element for, such as a hole for pipes. Its kind knows nothing of that, so it is kept apart and goes over to an element made instead, see <see cref="Extras"/>.</summary>
    public static string? Purpose(Element e) => Read(e)?["for"]?.ToString();
    public static void Give(Element e, string purpose)
    {
        var note = Read(e) ?? [];
        note["for"] = purpose;
        Write(e, note);
    }

    /// <summary>How a note calls another element: by its project id, which stays when Archi makes that element anew.</summary>
    public static string Call(Work work, Element e) => work.IdOf(e) ?? e.UniqueId;
    /// <summary>The permanent id of what a note calls so, or the call itself when there is no such element any more.</summary>
    public static string Called<T>(Work work, JsonNode? call) where T : Element => call!.GetValue<string>() is var name && work.Find(name, typeof(T)) is { } found ? found.UniqueId : name;

    /// <summary>The same for a list of walls, as the commands name them.</summary>
    public static JsonArray CallWalls(Work work, Args a) => new(a.List("walls").Select(w => (JsonNode)new JsonObject { ["wall"] = Call(work, work.Get<Wall>(w, "wall")) }).ToArray());
    public static JsonArray CalledWalls(Work work, JsonNode? calls) => new(calls!.AsArray().Select(w => (JsonNode)new JsonObject { ["wall"] = Called<Wall>(work, w!["wall"]) }).ToArray());

    /// <summary>
    /// The values of something worked out, together with how it was drawn: while it is as Archi left it, a person has not changed it.
    /// The roof and the walls that it does not fit any more have marks of their own.
    /// </summary>
    public static JsonObject With(JsonObject values, string? drawn)
    {
        var kept = values.DeepClone().AsObject();
        kept["drawn"] = drawn;
        return kept;
    }
    public static bool Stands(JsonObject left, string? drawn) => drawn is not null && left["drawn"]?.GetValue<string>() == drawn;

    /// <summary>
    /// What Archi has worked out from the walls, roofs and forms that the command has changed, made anew or deleted: soffits, openings
    /// of dormers, walls and glass on the faces of a form. Revit does not know of that and does not call them changed.
    /// </summary>
    public static IEnumerable<Element> WorkedOut(Work work)
    {
        var (doc, changed) = (work.Doc, work.Watch.Modified.Concat(work.Watch.Added).ToHashSet());
        if (work.Watch.Deleted.Count == 0 && !changed.Any(i => doc.GetElement(i) is { } e && (e is RoofBase or Wall || Form.Is(e)))) return [];
        static IEnumerable<JsonNode?> Sources(Element e) => e is not (Ceiling or Opening or FaceWall or CurtainSystem) || Read(e) is not { } note ? [] : (note["soffit"] ?? note["dormer"]) is not { } told ? [note["form"]]
            : told["walls"]!.AsArray().Select(w => w!["wall"]).Append(told["roof"]).Append(told["cap"]);
        return new FilteredElementCollector(doc).WherePasses(new ExtensibleStorageFilter(Schema.GUID)).Where(e => Sources(e).Any(name => name is not null && work.Find(name.GetValue<string>(), typeof(Element)) is var called && (called is null || changed.Contains(called.Id))));
    }
}
