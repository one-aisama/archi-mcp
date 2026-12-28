using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// The phase of everything new. Revit takes it from the view in front of the person, even when that view is of another
/// file. Then new elements refer to a phase that their own file does not have: rooms cannot be placed, copying and
/// drawing fail. So the phase is always set here, right after an element is made.
/// </summary>
sealed class Stage
{
    readonly Document doc;
    bool named;
    public Phase Phase { get; private set; }
    /// <summary>Something new has got it, so it is worth telling.</summary>
    public bool Used { get; private set; }

    /// <param name="asked">Its name, or null: then it is the one the person works in now, and the last one of the project when another file is in front.</param>
    public Stage(Document doc, string? asked = null, string? at = null)
    {
        (this.doc, named) = (doc, asked is not null);
        var all = doc.Phases.Cast<Phase>().ToList();
        Phase = asked is null ? InFront(doc) ?? all[^1]
            : all.FirstOrDefault(p => Work.Same(p.Name, asked)) ?? throw new Refusal("not_found", $"There is no phase '{asked}' in the model. Available: {string.Join("; ", all.Select(p => p.Name))}", at);
    }

    static Phase? InFront(Document doc) => new UIDocument(doc).Application.ActiveUIDocument is { } shown && shown.Document.Equals(doc) && shown.ActiveView is { } view ? Of(view) : null;

    /// <summary>The phase that Revit gives to what is new, that of the view in front, is there in this file.</summary>
    public static bool Known(Document doc) => new UIDocument(doc).Application.ActiveUIDocument?.ActiveView is not { } shown || shown.Document.Equals(doc) || IdOf(shown) is not { } id || doc.GetElement(id) is Phase;

    int Order(Phase phase) => doc.Phases.Cast<Phase>().TakeWhile(p => p.Id != phase.Id).Count();

    static ElementId? IdOf(Element e) => e.HasPhases() ? e.CreatedPhaseId : (e.get_Parameter(BuiltInParameter.ROOM_PHASE) ?? e.get_Parameter(BuiltInParameter.VIEW_PHASE))?.AsElementId();

    /// <summary>The phase an element belongs to, or null when it has none.</summary>
    public static Phase? Of(Element e) => IdOf(e) is { } id ? e.Document.GetElement(id) as Phase : null;

    /// <summary>The element stands there in this phase: made by then and not demolished yet. What has no phases always does.</summary>
    public static bool Stands(Element e, Phase phase) => e.HasPhases() ? e.GetPhaseStatus(phase.Id) is ElementOnPhaseStatus.New or ElementOnPhaseStatus.Existing : Of(e) is not { } own || own.Id == phase.Id;
    public bool Has(Element e) => Stands(e, Phase);

    static Parameter? Filter(Element e) => e is View ? e.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER) : null;

    static bool Stray(Document doc, ElementId? id) => id is not null && id != ElementId.InvalidElementId && doc.GetElement(id) is null;

    /// <summary>The element refers to a phase or to a phase filter of another file. A room or a space loses its phase altogether then.</summary>
    static bool IsStray(Element e) => Stray(e.Document, IdOf(e)) || Stray(e.Document, Filter(e)?.AsElementId()) || e.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == ElementId.InvalidElementId;

    /// <summary>Gives the phase to a new element. What stands in another one is not older than that one.</summary>
    public T Put<T>(T made, Element? host = null) where T : Element
    {
        var phase = Phase;
        if (host is not null && Of(host) is { } own && Order(own) > Order(Phase))
            phase = !named ? own : throw new Refusal("bad_args", $"'{host.Name}' appears in phase '{own.Name}', but what stands in it is requested in the earlier '{Phase.Name}'", "phase");
        if (made.HasPhases())
        {
            if (made.CreatedPhaseId != phase.Id && made.ArePhasesModifiable()) made.CreatedPhaseId = phase.Id;
        }
        else if (made is View && made.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } shown) shown.Set(phase.Id);
        Used |= Equals(IdOf(made), Phase.Id);
        if (Filter(made) is { IsReadOnly: false } filter && Stray(doc, filter.AsElementId()))
            filter.Set(new FilteredElementCollector(doc).OfClass(typeof(PhaseFilter)).Cast<PhaseFilter>().FirstOrDefault(f => f.IsDefault)?.Id ?? ElementId.InvalidElementId);
        return made;
    }

    /// <summary>What Revit itself has made along with a command may still refer to the file in front.</summary>
    public void Claim(IEnumerable<ElementId> added, Transactor transact, string at)
    {
        var strays = added.Select(doc.GetElement).Where(e => e is not null && IsStray(e)).ToList();
        if (strays.Count == 0) return;
        transact.Do("Archi: phase", at, () => strays.Select(e => Put(e)).ToList());
        if (strays.FirstOrDefault(e => e.IsValidObject && IsStray(e)) is { } left)
            throw new Refusal("revit_refused", $"Revit assigned '{left.Name}' ({left.Category?.Name ?? left.GetType().Name}) to a phase of another file, the one on screen, and does not allow changing it. Show this file itself on screen and repeat", at);
    }

    /// <summary>What is made instead of an old element belongs to the phase of the old one.</summary>
    public Func<T> As<T>(Element old, Func<T> make)
    {
        var phase = Of(old);
        return () =>
        {
            var before = (Phase, Used, named);
            (Phase, named) = (phase ?? Phase, false);
            try { return make(); }
            finally { (Phase, Used, named) = before; }
        };
    }
}
