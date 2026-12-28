using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A phase of the project. Programs can neither make nor name one, so both are done in Revit's own window.</summary>
sealed class PhaseKind : ElementKind
{
    const string Command = "ID_SETTINGS_PHASES";
    const int Table = 2302, Above = 2306, Below = 2300;

    public override string Name => "phase";
    public override string Group => "phases and options";
    public override string Title => "project phase";
    public override string Synonyms => "construction stage, construction sequence, existing and new, renovation phase, new phase, demolition and construction, renovation, "
        + "existing conditions, construction phase";
    public override Type UniqueByName => typeof(Phase);
    public override bool OnScreen(Document doc) => true;
    public override bool Is(Element e) => e is Phase;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Phase name"),
        Field.Ref<Phase>("after", "The phase it follows; null: the very first. If not named, the new one becomes the last") with { Optional = true, None = true, Computed = true },
    ];

    static List<Phase> Phases(Work work) => work.Doc.Phases.Cast<Phase>().ToList();

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["after"] = Phases(work).TakeWhile(p => p.Id != e.Id).LastOrDefault()?.UniqueId };

    public override Element? Begin(Work work, Element? e, Args a, Transactor transact)
    {
        var (all, name) = (Phases(work), a.Text("name"));
        var names = all.Select(p => p.Name).ToList();
        if (a.New("name") && !NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        if (a.New("name") && names.Any(n => Work.Same(n, name)) && (e is null || !Work.Same(e.Name, name))) throw new Refusal("exists_different", $"Phase '{name}' already exists", a.Where("name"));
        if (e is not null)
        {
            if (a.New("after")) throw new Refusal("not_supported", "Revit does not change the order of phases: the place is chosen when the phase is created", a.Where("after"));
            var was = e.Name;
            Window.Open(work.Doc, Command, a.At, w =>
            {
                w.Cell(Table, t => t == was);
                w.Write(Table, name);
                w.Accept();
            });
            return null;
        }
        var after = !a.Names("after") ? names[^1] : a.Has("after") ? work.Get<Phase>(a, "after").Name : null;
        Window.Open(work.Doc, Command, a.At, w =>
        {
            w.Cell(Table, t => t == (after ?? names[0]));
            w.Press(after is null ? Above : Below);
            // Revit gives the new one a name of its own.
            w.Cell(Table, t => !names.Contains(t));
            w.Write(Table, name);
            w.Accept();
        });
        return Phases(work).FirstOrDefault(p => all.All(o => o.Id != p.Id));
    }

    public override Element Create(Work work, Args a) => work.Begun ?? throw new Refusal("revit_refused", "Revit did not create a phase", a.At);
    public override bool Change(Work work, Element e, Args a) => true;
}
