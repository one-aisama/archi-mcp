using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;

namespace Archi.Revit.Engine;

/// <summary>A joint that Autodesk ships ready with Revit. It has to be loaded into a file before it is used there.</summary>
/// <param name="Order">Which elements it wants and in what order, in the words of the maker.</param>
sealed record ReadyJoint(string Command, string Title, Guid Id, string Group, string Order, bool AtPoint, bool OnlyCuts)
{
    static (string From, List<ReadyJoint> All)? read;

    public static List<ReadyJoint> All(Document doc)
    {
        var app = doc.Application;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", $"Revit Steel Connections {app.VersionNumber}");
        var tongue = app.Language switch { Autodesk.Revit.ApplicationServices.LanguageType.Russian => "ru-RU", Autodesk.Revit.ApplicationServices.LanguageType.German => "de-DE",
            Autodesk.Revit.ApplicationServices.LanguageType.French => "fr-FR", _ => "en-US" };
        var file = new[] { tongue, "en-US" }.Select(t => Path.Combine(folder, t, "SteelConnectionsData.xml")).FirstOrDefault(File.Exists)
            ?? throw new Refusal("not_supported", "There is no catalog of ready steel connections on this computer: it is installed with Revit");
        if (read is { } known && known.From == file) return known.All;
        static string Word(XElement e, string name) => e.Element(name)?.Value.Trim() ?? "";
        var all = XDocument.Load(file).Descendants("PaletteCategory").SelectMany(c =>
            c.Descendants("PaletteItem").Select(i => new ReadyJoint(Word(i, "Command"), Word(i, "Description"), Guid.TryParse(Word(i, "TypeId"), out var id) ? id : Guid.Empty,
            Word(c, "Name"), string.Join(" ", Word(i, "PreviewText").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), i.Element("InputPointsInfo") is not null,
                Word(i, "RvtObjectStyle") == "OST_StructSubConnections"))).Where(j => j.Id != Guid.Empty).ToList();
        read = (file, all);
        return all;
    }

    public static ReadyJoint? Named(Document doc, string name) => All(doc).FirstOrDefault(j => Work.Same(j.Title, name)) ?? All(doc).FirstOrDefault(j => Work.Same(j.Command, name));
    public static ReadyJoint? Of(Document doc, Guid id) => All(doc).FirstOrDefault(j => j.Id == id);

    public StructuralConnectionHandlerType Load(Document doc, string name) => StructuralConnectionHandlerType.Create(doc, name, Id, Title,
        new(OnlyCuts ? BuiltInCategory.OST_StructSubConnections : BuiltInCategory.OST_StructConnections));
}

/// <summary>A type of a ready joint. Several of them may be made from one ready joint.</summary>
sealed class SteelJointTypeKind : ElementKind
{
    public override string Name => "steel_joint_type";
    public override string Group => "steel";
    public override string Title => "steel connection type loaded from the Revit installation";
    public override string Synonyms => "load a steel connection, connection from the library, steel connection type, load steel connection, connection type";
    public override Type UniqueByName => typeof(StructuralConnectionHandlerType);
    public override bool Is(Element e) => e is StructuralConnectionHandlerType;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"),
        new("ready", Kind.Text, "Ready connection: a name from steel.joint_types, for example 'Base plate'. null: your own connection made in Revit") { None = true,
            Alike = (work, asked, got) => ReadyJoint.Named(work.Doc, asked)?.Title == got.ToString() },
    ];

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["ready"] = ReadyJoint.Of(work.Doc, ((StructuralConnectionHandlerType)e).ConnectionGuid)?.Title };

    public override Element Create(Work work, Args a)
    {
        var ready = (a.Has("ready") ? ReadyJoint.Named(work.Doc, a.Text("ready")) : null)
            ?? throw new Refusal("not_found", $"There is no ready connection '{a.TextOr("ready")}' in the Revit installation. steel.joint_types gives the whole list", a.Where("ready"));
        return ready.Load(work.Doc, Proper(a));
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("ready")) throw new Refusal("not_supported", "The ready connection of a type does not change. Create another type", a.Where("ready"));
        Rename(e, a);
        return true;
    }
}

/// <summary>A word that tells how far a joint is agreed.</summary>
sealed class SteelApprovalKind : ElementKind
{
    public override string Name => "steel_approval";
    public override string Group => "steel";
    public override string Title => "approval status of steel connections: approved, rejected";
    public override string Synonyms => "approve a connection, connection approval, connection status, approval status";
    public override Type UniqueByName => typeof(StructuralConnectionApprovalType);
    public override bool Is(Element e) => e is StructuralConnectionApprovalType;
    public override Field[] Fields => [new("name", Kind.Text, "Status name")];
    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name };
    public override Element Create(Work work, Args a) => StructuralConnectionApprovalType.IsValidApprovalTypeName(work.Doc, a.Text("name"))
        ? StructuralConnectionApprovalType.Create(work.Doc, a.Text("name")) : throw new Refusal("bad_args", $"Revit does not accept the name '{a.Text("name")}' for a status", a.Where("name"));
    public override bool Change(Work work, Element e, Args a) { Rename(e, a); return true; }
}

/// <summary>
/// A ready joint between beams, columns and braces. Its plates, bolts and welds are worked out by the library of Revit from
/// the sections and the parameters. Revit keeps them as parts of the joint and not as elements.
/// </summary>
sealed class SteelJointKind : ElementKind
{
    public override string Name => "steel_joint";
    public override string Group => "steel";
    public override string Title => "ready steel connection between beams, columns, braces: base plate, splice, angle cleat. Archi does not check strength";
    public override string Synonyms => "beam-to-column connection, "
        + "fixing a beam to a column, connect a beam to a column, beam to column connection, flange connection, end plate connection, pinned connection, rigid connection, "
        + "frame connection, angle connection, brace connection, steel connection, end plate, shear tab, clip angle, moment connection";
    public override bool Is(Element e) => e is StructuralConnectionHandler;
    static readonly string[] Ends = ["start", "end"];

    public override Field[] Fields =>
    [
        Field.Ref<StructuralConnectionHandlerType>("type", "Connection: a type already in the file, or the name of a ready one from steel.joint_types, then it is loaded by itself"),
        new("elements", Kind.List, "What to connect, in the order named by steel.joint_types") { Item = [Field.Ref<Element>("element", "Beam, column, brace",
            e => e.Category?.BuiltInCategory is BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns or BuiltInCategory.OST_Walls or BuiltInCategory.OST_Floors or BuiltInCategory.OST_StructuralFoundation)] },
        new("end", Kind.Choice, "For a connection on one element: at which of its ends. For a column start is the bottom") { Options = Ends, Optional = true, None = true },
        Field.Numbers("point_mm", 3, "Place of the connection along the element [x, y, z], mm. Needed only for the connections steel.joint_types says so about: for example a stiffener") with { Optional = true, None = true },
        new("parameters", Kind.List, "Dimensions and settings of the connection, only those that change. steel.joint_parameters gives all names and values: plate thickness BaseThickness, number and diameter of bolts")
            { Optional = true, Key = "name", Item = [new("name", Kind.Text, "Parameter name") { Alike = (_, asked, got) => Work.Same(asked, got.ToString()) },
                new("value", Kind.Text, "Value: lengths in mm") { OrNumber = true, Alike = SameValue }] },
        new("own_sizes", Kind.Bool, "Its own dimensions, not the dimensions of the type. false: reset to the type dimensions") { Optional = true, Computed = true },
        Field.Ref<StructuralConnectionApprovalType>("approval", "Approval status") with { Optional = true, None = true },
    ];

    static bool SameValue(Work work, string asked, JsonNode got) => double.TryParse(asked, System.Globalization.CultureInfo.InvariantCulture, out var x)
        && double.TryParse(got.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) <= 1e-6 * Math.Max(1, Math.Abs(x));

    static CT.UserAutoConstructionObject? Its(Element e) => Steel.Of<CT.UserAutoConstructionObject>(e);

    /// <summary>All the joint can be told, as its own library names it.</summary>
    public static List<(string Name, object? Value)> Values(Work work, Element e) =>
        Steel.Look(work.Doc, () => Its(e) is { } joint ? joint.Save().GetItems().Select(i => (i.Key, (object?)i.Value)).OrderBy(i => i.Key, StringComparer.Ordinal).ToList() : []);
    public static JsonNode? Plain(object? value) => value switch { double d => Wire.Tidy(d), float f => Wire.Tidy(f), int i => i, short s => s, long l => l, bool b => b ? 1 : 0, null => null,
        _ => value.ToString() };

    public override JsonObject Read(Work work, Element e)
    {
        var h = (StructuralConnectionHandler)e;
        var points = h.GetInputPoints();
        return new()
        {
            ["type"] = work.Doc.GetElement(h.GetTypeId())?.UniqueId,
            ["elements"] = new JsonArray(h.GetConnectedElementIds().Select(i => (JsonNode)new JsonObject { ["element"] = work.Doc.GetElement(i)?.UniqueId }).ToArray()),
            ["end"] = End(h),
            ["point_mm"] = points.Count > 0 ? Facts.Mm(points[0].Point) : null,
            ["parameters"] = new JsonArray(Values(work, e).Where(v => Plain(v.Value) is not null).Select(v => (JsonNode)new JsonObject { ["name"] = v.Name, ["value"] = Plain(v.Value) }).ToArray()),
            ["own_sizes"] = h.OverrideTypeParams, ["approval"] = work.Doc.GetElement(h.ApprovalTypeId)?.UniqueId,
        };
    }

    /// <summary>
    /// Base plates. On a column the library puts them at its foot whatever end it is told, and Revit goes on answering with the end that was
    /// asked for. Seen on columns above, below and across zero and on a slanted one; on a beam they go by the end.
    /// </summary>
    static readonly string[] Bases = ["baseplate", "tubebaseplate", "cornerbaseplate", "baseplatecut", "groundingjointbolted", "groundingjointwelded"];
    static bool OnlyAtFoot(Document doc, Guid ready, ElementId on) => doc.GetElement(on) is FamilyInstance { StructuralType: StructuralType.Column } && Bases.Contains(ReadyJoint.Of(doc, ready)?.Command);

    static string? End(StructuralConnectionHandler h) => h.SingleElementEndIndex switch
    {
        0 => Ends[0],
        1 => h.Document.GetElement(h.GetTypeId()) is StructuralConnectionHandlerType type && h.GetConnectedElementIds() is [var on] && OnlyAtFoot(h.Document, type.ConnectionGuid, on) ? Ends[0] : Ends[1],
        _ => null,
    };

    /// <summary>The sizes of a type come with the type, only own ones have to be given again.</summary>
    public override JsonObject Again(JsonObject values)
    {
        var again = values.DeepClone().AsObject();
        if (again["own_sizes"]?.GetValue<bool>() != true) again.Remove("parameters");
        again.Remove("own_sizes");
        return again;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var h = (StructuralConnectionHandler)e;
        // A ready joint has two hundred of them, and steel.joint_parameters tells them by a word of their names.
        if (values["parameters"] is JsonArray sizes && values.Remove("parameters")) values["parameters_count"] = sizes.Count;
        values["made_of"] = MadeOf(h);
        values["code_check"] = h.CodeCheckingStatus.ToString();
    }

    static string MadeOf(StructuralConnectionHandler h) => string.Join(", ", h.GetSubelements().GroupBy(s => s.Category?.Name ?? "?").Select(g => $"{g.Key} {g.Count()}"));

    static StructuralConnectionHandlerType Type(Work work, Args a, Transactor transact)
    {
        var name = a.Text("type");
        if (work.Find(name, typeof(StructuralConnectionHandlerType), at: a.Where("type")) is StructuralConnectionHandlerType there) return there;
        var ready = ReadyJoint.Named(work.Doc, name) ?? throw new Refusal("not_found", $"There is no connection '{name}' either in the file or in the Revit installation. steel.joint_types gives the whole list", a.Where("type"));
        if (new FilteredElementCollector(work.Doc).OfClass(typeof(StructuralConnectionHandlerType)).Cast<StructuralConnectionHandlerType>().FirstOrDefault(t => t.ConnectionGuid == ready.Id
            && Work.Same(t.Name, ready.Title)) is { } loaded) return loaded;
        return transact.Do("Archi: loading a connection", a.Where("type"), () => ready.Load(work.Doc, ready.Title));
    }

    /// <summary>The library works a joint out only when the transaction it was made in is over, and before that it has no parameters.</summary>
    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null) return null;
        var type = Type(work, a, transact);
        var on = a.List("elements").Select(x => work.Get<Element>(x, "element")).ToList();
        if (on.DistinctBy(x => x.Id).Count() < on.Count) throw new Refusal("bad_args", "One element is named twice", a.Where("elements"));
        // A joint cuts its beams. Known beforehand, they do not make the batch work it out a second time.
        foreach (var x in on) work.Look(x);
        var ready = ReadyJoint.Of(work.Doc, type.ConnectionGuid);
        if (ready?.AtPoint == true != a.Has("point_mm")) throw new Refusal("bad_args",
            ready?.AtPoint == true ? "This connection needs a point along the element" : "The place of this connection is set by the elements themselves, it needs no point", a.Where("point_mm"));
        if (a.TextOr("end") == Ends[1] && on is [var only] && OnlyAtFoot(work.Doc, type.ConnectionGuid, only.Id)) throw new Refusal("not_supported",
            $"'{type.Name}' on a column is placed only at the bottom: the Revit connection library does not listen to the other end for it. For the column top there is connection '{ReadyJoint.Named(work.Doc, "capplate")?.Title}'", a.Where("end"));
        var (clock, tell) = (System.Diagnostics.Stopwatch.StartNew(), Steel.Moved(work, on, a.Where("elements")));
        var made = transact.Do("Archi: connection", a.At, () =>
        {
            var ids = on.Select(x => x.Id).ToList();
            if (a.Has("point_mm")) return work.Stage.Put(StructuralConnectionHandler.Create(work.Doc, ids, type.Id, [new ConnectionInputPoint(a.Point3("point_mm"))]));
            if (ids.Count > 1 || !a.Has("end")) return work.Stage.Put(StructuralConnectionHandler.Create(work.Doc, ids, type.Id));
            // The library asks for the end once, when the joint gets its type. So does Revit's own tool: a joint of no kind first, then the end, then the type.
            var h = work.Stage.Put(StructuralConnectionHandler.CreateGenericConnection(work.Doc, ids));
            h.SingleElementEndIndex = Array.IndexOf(Ends, a.Text("end"));
            h.ChangeTypeId(type.Id);
            return h;
        });
        if (clock.Elapsed.TotalSeconds > 20) work.Say($"The connection library took {clock.Elapsed.TotalSeconds:0} s: this happens while it is loading, after that connections are built faster");
        if (!made.IsValidObject || made.GetSubelements().Count == 0)
            throw new Refusal("revit_refused", $"Connection '{type.Name}' did not come out on these elements: Revit did not make a single part. {(ready is null ? "" : $"What it needs: {ready.Order}")}",
                a.Where("elements"));
        tell();
        return made;
    }

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun ?? throw new Refusal("revit_refused", "Revit did not make the connection", a.At);
        Dress(work, (StructuralConnectionHandler)made, a);
        return made;
    }

    static void Dress(Work work, StructuralConnectionHandler h, Args a)
    {
        if (a.New("approval")) h.ApprovalTypeId = a.Has("approval") ? work.Get<StructuralConnectionApprovalType>(a, "approval").Id : ElementId.InvalidElementId;
        if (a.New("own_sizes")) h.OverrideTypeParams = a.Flag("own_sizes");
        var asked = a.Given("parameters");
        if (asked.Length > 0 && a.Named("own_sizes") && !a.Flag("own_sizes")) throw new Refusal("bad_args", "Resetting the dimensions and setting your own at once is not possible", a.Where("own_sizes"));
        if (!a.New("parameters") || asked.Length == 0) return;
        if (!h.OverrideTypeParams) h.OverrideTypeParams = true;
        Steel.Do(work, a.Where("parameters"), () =>
        {
            var joint = Its(h) ?? throw new Refusal("not_supported", "This connection has no parameters: it is not a ready one but assembled from parts", a.Where("parameters"));
            var filer = joint.Save();
            var all = filer.GetItems();
            foreach (var row in asked)
            {
                var name = all.Keys.FirstOrDefault(k => string.Equals(k, row.Text("name"), StringComparison.OrdinalIgnoreCase))
                    ?? throw new Refusal("not_found", $"This connection has no parameter '{row.Text("name")}'. Similar: {Work.Like(all.Keys, row.Text("name"))}", row.Where("name"));
                var text = row.Json["value"]!.ToString();
                // Carried over from the joint as it was: most of them are the same in the new one.
                if (Plain(all[name]) is { } there && (Work.Same(text, there.ToString()) || SameValue(work, text, there))) continue;
                double Number() => double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var x) ? x
                    : throw new Refusal("bad_args", $"Parameter {name} is a number, but '{text}' is given", row.Where("value"));
                switch (all[name])
                {
                    case double: filer.WriteItem(Number(), name); break;
                    case int: filer.WriteItem(Number() % 1 == 0 ? (int)Number() : throw new Refusal("bad_args", $"Parameter {name} is an integer", row.Where("value")), name); break;
                    case bool: filer.WriteItem(Number() != 0, name); break;
                    default: filer.WriteItem(text, name); break;
                }
            }
            joint.Load(filer);
            joint.Update();
        });
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var h = (StructuralConnectionHandler)e;
        var anew = a.AnyNew("type", "elements", "point_mm", "end");
        // The library works some sizes out of others, so those that nobody asks for now may change too. Only its own sizes go along with a
        // joint that is made anew, and among them not the end that it stood at.
        a.Drop("parameters", p => !anew || !h.OverrideTypeParams || p.Text("name") is "BeamEnd" or "BeamEndSelected");
        if (anew) return false;
        Dress(work, h, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var h = (StructuralConnectionHandler)e;
        s.Add("made_of", null, MadeOf(h), h.GetSubelements().Count > 0);
    }
}

sealed class SteelJointTypes : CheckCommand
{
    public override string Name => "steel.joint_types";
    public override string Group => "steel";
    public override string Title => "What ready steel connections there are: those loaded into the file and those that can be loaded, the order of elements for each";
    public override string Synonyms => "what steel connections exist, steel connection library, list of connections, available steel connections";
    public override Field[] Fields => [new("like", Kind.Text, "Only those whose name, group or description contain this word, for example 'plate'. Without a word, only the names") { Optional = true }];

    protected override JsonObject Tell(Work work, Args a)
    {
        var loaded = new FilteredElementCollector(work.Doc).OfClass(typeof(StructuralConnectionHandlerType)).Cast<StructuralConnectionHandlerType>().ToList();
        var like = a.TextOr("like");
        var all = ReadyJoint.All(work.Doc);
        var fit = like is null ? all : all.Where(j => new[] { j.Title, j.Group, j.Order, j.Command }.Any(w => w.Contains(like, StringComparison.CurrentCultureIgnoreCase))).ToList();
        return new()
        {
            ["loaded"] = new JsonArray(loaded.Select(t => (JsonNode)new JsonObject { ["type"] = t.Name, ["ready"] = ReadyJoint.Of(work.Doc, t.ConnectionGuid)?.Title,
                ["detailed"] = t.IsDetailed() }).ToArray()),
            ["count"] = fit.Count,
            ["ready"] = like is null ? new JsonObject(all.GroupBy(j => j.Group).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)string.Join("; ", g.Select(j => j.Title)))))
                : new JsonArray(fit.Take(30).Select(j => { var row = new JsonObject { ["type"] = j.Title, ["group"] = j.Group,
                    ["about"] = j.Order }; if (j.AtPoint) row["needs_point"] = true; return (JsonNode)row; }).ToArray()),
        };
    }
}

sealed class SteelJointParameters : CheckCommand
{
    public override string Name => "steel.joint_parameters";
    public override string Group => "steel";
    public override string Title => "Settings of a steel connection: all dimensions and the rest with their current values";
    public override string Synonyms => "connection dimensions, what can be changed in a connection, steel connection parameters, connection parameters";
    public override Field[] Fields => [Field.Ref<StructuralConnectionHandler>("joint", "Connection"), new("like", Kind.Text, "Only those whose name contains this word, for example Bolt") { Optional = true }];

    protected override JsonObject Tell(Work work, Args a)
    {
        var h = work.Get<StructuralConnectionHandler>(a, "joint");
        var all = SteelJointKind.Values(work, h).Where(v => a.TextOr("like") is not { } like || v.Name.Contains(like, StringComparison.OrdinalIgnoreCase)).ToList();
        return new() { ["joint"] = work.NameOf(h), ["type"] = h.Name, ["own"] = h.OverrideTypeParams, ["count"] = all.Count,
            ["parameters"] = new JsonObject(all.Select(v => KeyValuePair.Create(v.Name, SteelJointKind.Plain(v.Value)))) };
    }
}

/// <summary>The sign that a drawing shows at the end of a beam or a column: a moment joint, a hinge.</summary>
sealed class ConnectionSymbolKind : ElementKind
{
    static readonly (string Word, StructuralConnectionApplyTo To)[] Places =
        [("beam", StructuralConnectionApplyTo.BeamsAndBraces), ("column_top", StructuralConnectionApplyTo.ColumnTop), ("column_base", StructuralConnectionApplyTo.ColumnBase),
            ("joint", StructuralConnectionApplyTo.Connection)];

    public override string Name => "connection_symbol";
    public override string Group => "steel";
    public override string Title => "symbol of the connection of a beam or column end on the drawing. It is set by the beam parameter 'Start Connection' or 'End Connection'";
    public override string Synonyms => "pinned connection symbol, rigid connection symbol, connection mark on beam plan, moment connection symbol, moment symbol";
    public override Type UniqueByName => typeof(StructuralConnectionType);
    public override bool Is(Element e) => e is StructuralConnectionType;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Symbol name"), new("for", Kind.Choice, "What it is for: beam: end of a beam or brace, column_top: top of a column, column_base: its bottom, joint: steel connection") { Options = Places.Select(p => p.Word).ToArray() },
        Field.Ref<FamilySymbol>("symbol", "Family type of the symbol", e => e.Category?.BuiltInCategory == BuiltInCategory.OST_StructConnectionSymbols),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var t = (StructuralConnectionType)e;
        return new() { ["name"] = t.Name, ["for"] = Places.First(p => p.To == t.ApplyTo).Word, ["symbol"] = work.Doc.GetElement(t.GetFamilySymbolId())?.UniqueId };
    }

    static ElementId Symbol(Work work, Args a)
    {
        var symbol = work.Get<FamilySymbol>(a, "symbol");
        return StructuralConnectionType.ValidFamilySymbolId(work.Doc, Places.First(p => p.Word == a.Text("for")).To, symbol.Id) ? symbol.Id
            : throw new Refusal("bad_args", $"Symbol '{symbol.Name}' is made for another place: its family says so", a.Where("symbol"));
    }

    public override Element Create(Work work, Args a) => StructuralConnectionType.Create(work.Doc, Places.First(p => p.Word == a.Text("for")).To, Proper(a), Symbol(work, a));

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (StructuralConnectionType)e;
        if (a.New("for")) throw new Refusal("not_supported", "Revit does not change what a symbol is for. Create another one", a.Where("for"));
        if (a.New("symbol")) t.SetFamilySymbolId(Symbol(work, a));
        if (a.New("name")) Rename(e, a);
        return true;
    }
}
