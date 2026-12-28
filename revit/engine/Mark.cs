using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace Archi.Revit.Engine;

/// <summary>
/// A note kept inside the element itself: its project id, its kind and how Archi left it. An empty kind means
/// that a person made the element and Archi only gave it a project id.
/// </summary>
static class Mark
{
    /// <summary>The kind of an element that Archi made but cannot describe by values, for example a copy of a chair.</summary>
    public const string Plain = "element";

    static readonly Guid Id = new("5b0f6b0e-8a43-4a3c-9f0e-6f1f6a8b2c32");

    static Schema Schema => Schema.Lookup(Id) ?? Create();

    static Schema Create()
    {
        var b = new SchemaBuilder(Id);
        b.SetSchemaName("ArchiMark");
        b.SetDocumentation("Archi: project id, kind and the state in which the element was left");
        b.SetReadAccessLevel(AccessLevel.Public);
        b.SetWriteAccessLevel(AccessLevel.Public);
        foreach (var f in new[] { "id", "kind", "left", "uid" }) b.AddSimpleField(f, typeof(string));
        return b.Finish();
    }

    public static IEnumerable<Element> All(Document doc) => new FilteredElementCollector(doc).WherePasses(new ExtensibleStorageFilter(Schema.GUID)).ToList().Where(e => Get(e, "uid") == e.UniqueId);

    public static void Write(Element e, string? id, string kind, JsonObject left)
    {
        var entity = new Entity(Schema);
        entity.Set("id", id ?? "");
        entity.Set("kind", kind);
        entity.Set("left", left.Text());
        entity.Set("uid", e.UniqueId);
        e.SetEntity(entity);
    }

    /// <summary>True when the element carries exactly this note already.</summary>
    public static bool Says(Element e, string? id, string kind, JsonObject left) =>
        Own(e, "uid") is not null && (Own(e, "id") ?? "") == (id ?? "") && (Own(e, "kind") ?? "") == kind && Own(e, "left") == left.Text();

    public static string? IdOf(Element e) => Own(e, "id");
    public static string? KindOf(Element e) => Own(e, "kind");
    public static JsonObject Left(Element e) => JsonNode.Parse(Own(e, "left") ?? "{}")!.AsObject();

    /// <summary>A copy made in Revit carries the note of its original, which is not its own.</summary>
    static string? Own(Element e, string field) => Get(e, "uid") == e.UniqueId ? Get(e, field) : null;

    static string? Get(Element e, string field)
    {
        var entity = e.GetEntity(Schema);
        return entity.IsValid() && entity.Get<string>(field) is { Length: > 0 } value ? value : null;
    }
}
