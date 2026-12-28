using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A way to divide the building into areas. Programs cannot make one, but they can copy any and give the copy another name.</summary>
sealed class AreaSchemeKind : ElementKind
{
    public override string Name => "area_scheme";
    public override string Group => "rooms";
    public override string Title => "area scheme";
    public override string Synonyms => "area types, area scheme, area calculations, area schemes list, rentable and gross areas";
    public override System.Type UniqueByName => typeof(AreaScheme);
    public override bool Is(Element e) => e is AreaScheme;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Scheme name"),
        new("gross", Kind.Bool, "true — the gross building area: walls count in the area up to the exterior face; false — ordinary. Cannot be changed later") { Optional = true },
    ];

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["gross"] = ((AreaScheme)e).IsGrossBuildingArea };

    static AreaScheme? Like(Document doc, Args a) => new FilteredElementCollector(doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>()
        .FirstOrDefault(s => s.IsGrossBuildingArea == (a.Has("gross") && a.Flag("gross")));

    /// <summary>A person may have deleted all schemes of this sort, but a blank project of Revit always has one.</summary>
    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        if (e is not null || Like(work.Doc, a) is not null) return null;
        var blank = work.Doc.Application.NewProjectDocument(UnitSystem.Metric);
        try
        {
            var like = Like(blank, a) ?? throw new Refusal("not_supported", "There is no scheme of this kind either in the file or in an empty Revit project", a.Where("gross"));
            return transact.Do("Archi: scheme from an empty project", a.At, () =>
                work.Doc.GetElement(ElementTransformUtils.CopyElements(blank, [like.Id], work.Doc, null, new CopyPasteOptions()).First()));
        }
        finally { blank.Close(false); }
    }

    public override Element Create(Work work, Args a)
    {
        var made = work.Begun ?? work.Doc.GetElement(ElementTransformUtils.CopyElement(work.Doc, Like(work.Doc, a)!.Id, XYZ.Zero).First());
        Rename(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("gross")) throw new Refusal("not_supported", "Revit does not change the kind of a scheme. Create another one", a.Where("gross"));
        Rename(e, a);
        return true;
    }
}
