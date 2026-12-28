using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace Archi.Revit.Engine;

/// <summary>The places of a panel as its schedule shows them: a place is moved and filled only there.</summary>
static class Slots
{
    public static (int Row, int Column) Cell(PanelScheduleView view, int slot, string at)
    {
        view.GetCellsBySlotNumber(slot, out var rows, out var columns);
        return rows.Count > 0 && columns.Count > 0 ? (rows[0], columns[0]) : throw new Refusal("bad_args", $"The panel has no slot {slot}", at);
    }

    public static void Move(Work work, PanelScheduleView view, ElectricalSystem c, int to, string at)
    {
        var from = Cell(view, c.StartSlot, at);
        var there = Cell(view, to, at);
        if (!view.CanMoveSlotTo(from.Row, from.Column, there.Row, there.Column))
            throw new Refusal("revit_refused", $"Revit does not move circuit '{work.Words(c)}' from slot {c.StartSlot} to slot {to}: occupied, locked or not enough slots for all its poles", at);
        view.MoveSlotTo(from.Row, from.Column, there.Row, there.Column);
        work.Doc.Regenerate();
        if (c.StartSlot != to) throw new Refusal("revit_refused", $"The circuit went to slot {c.StartSlot}, not {to}: on this panel such a slot does not suit it", at);
    }
}

/// <summary>The schedule of a panel: a view made from a template, with the circuits in their places.</summary>
sealed class PanelScheduleKind : ElementKind
{
    public override string Name => "panel_schedule";
    public override string Group => "electrical";
    public override string Title => "panel schedule by template";
    public override string Synonyms => "panel diagram, single-line diagram, panel calculation, panelboard schedule, panel load, load on a panel, fill a panel, "
        + "one-line diagram, panel table, single line diagram";
    public override bool KnownByItself => true;
    public override string KnownBy => "panel";
    public override bool Is(Element e) => e is PanelScheduleView { IsTemplate: false } v && !v.IsPanelScheduleTemplate();
    public override Field[] Fields =>
    [
        Field.Ref<FamilyInstance>("panel", "Panel", e => e is FamilyInstance { MEPModel: ElectricalEquipment }),
        Field.Ref<PanelScheduleTemplate>("template", "Schedule template; if not named, the one Revit takes for such a panel") with { Optional = true, Computed = true },
        new("slots", Kind.Number, "Number of panel slots; if not named, as in the template. Set through the panel: its maximum number of single-pole breakers") { Whole = true, Min = 2, Max = 200, Optional = true, Computed = true },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var view = (PanelScheduleView)e;
        return new() { ["panel"] = work.Doc.GetElement(view.GetPanel())?.UniqueId, ["template"] = work.Doc.GetElement(view.GetTemplate())?.UniqueId, ["slots"] = view.GetTableData().NumberOfSlots };
    }

    public override Element? Twin(Work work, Args asked)
    {
        var panel = work.Get<FamilyInstance>(asked, "panel").Id;
        return new FilteredElementCollector(work.Doc).OfClass(typeof(PanelScheduleView)).Cast<PanelScheduleView>().FirstOrDefault(v => Is(v) && v.GetPanel() == panel);
    }

    public override Element Create(Work work, Args a)
    {
        var panel = work.Get<FamilyInstance>(a, "panel").Id;
        PanelScheduleView view;
        try
        {
            view = work.Stage.Put(a.Has("template") ? PanelScheduleView.CreateInstanceView(work.Doc, work.Get<PanelScheduleTemplate>(a, "template").Id, panel)
                : PanelScheduleView.CreateInstanceView(work.Doc, panel));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e)
        {
            throw new Refusal("revit_refused", $"Revit did not make the schedule of this panel (the panel must have the 'panelboard' part type, and the template must suit it): {e.Message}", a.Where("panel"));
        }
        if (a.Has("slots")) Places(work, view, a);
        return view;
    }

    /// <summary>The places follow the panel only in a schedule that is told so; otherwise the template sets them.</summary>
    static void Places(Work work, PanelScheduleView view, Args a)
    {
        var (wanted, at) = (a.Whole("slots", 0), a.Where("slots"));
        work.Doc.Regenerate();
        var data = view.GetTableData();
        if (data.NumberOfSlots == wanted) return;
        var panel = (FamilyInstance)work.Doc.GetElement(view.GetPanel());
        if (panel.get_Parameter(BuiltInParameter.RBS_ELEC_MAX_POLE_BREAKERS) is not { IsReadOnly: false } most)
            throw new Refusal("not_supported", $"Panel '{work.Words(panel)}' has no maximum number of breakers: there are as many slots as in the schedule template, {data.NumberOfSlots}", at);
        most.Set(wanted);
        data.ShowSlotFromDeviceInsteadOfTemplate = true;
        data.UpdateCircuitTableForInstance(panel);
        work.Doc.Regenerate();
        if (view.GetTableData().NumberOfSlots is var now && now != wanted)
            throw new Refusal("revit_refused", $"Revit left {now} slots, not {wanted}: for this panel they are set by the schedule template '{work.Doc.GetElement(view.GetTemplate())?.Name}', another template is needed (template)", at);
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("panel", "template")) throw new Refusal("not_supported", "The panel and template of an existing schedule are not changed: delete it and create another", a.At);
        if (a.New("slots")) Places(work, (PanelScheduleView)e, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args asked, Sheet s)
    {
        var told = new JsonObject();
        Tell(work, e, told);
        foreach (var (name, value) in told) s.Add(name, null, value?.DeepClone(), true);
    }

    /// <summary>The whole table as it is printed: heading, circuits, load summary and footer one after another.</summary>
    public static JsonObject Table(PanelScheduleView view, Args request)
    {
        var rows = new List<JsonNode>();
        foreach (var section in new[] { SectionType.Header, SectionType.Body, SectionType.Summary, SectionType.Footer })
        {
            var data = view.GetTableData().GetSectionData(section);
            if (data is null) continue;
            for (var r = data.FirstRowNumber; r <= data.LastRowNumber; r++)
                rows.Add(new JsonArray(Enumerable.Range(data.FirstColumnNumber, data.LastColumnNumber - data.FirstColumnNumber + 1).Select(c => (JsonNode)view.GetCellText(section, r, c)).ToArray()));
        }
        int offset = request.Whole("offset", 0), limit = request.Whole("limit", 200);
        return new() { ["schedule"] = view.Name, ["total"] = rows.Count, ["offset"] = offset, ["rows"] = new JsonArray(rows.Skip(offset).Take(limit).ToArray()) };
    }

    /// <summary>The places as they stand: what is in each, and which are free.</summary>
    public override void Tell(Work work, Element e, JsonObject values)
    {
        var view = (PanelScheduleView)e;
        var slots = view.GetTableData().NumberOfSlots;
        var told = new JsonArray();
        for (var slot = 1; slot <= slots; slot++)
        {
            view.GetCellsBySlotNumber(slot, out var rows, out var columns);
            if (rows.Count == 0 || view.GetCircuitByCell(rows[0], columns[0]) is not { } c) continue;
            told.Add((JsonNode)new JsonObject
            {
                ["slot"] = slot, ["circuit"] = work.NameOf(c), ["kind"] = c.CircuitType switch { CircuitType.Spare => "spare", CircuitType.Space => "space", _ => "circuit" },
                ["load_name"] = c.LoadName, ["locked"] = view.IsSlotLocked(rows[0], columns[0]),
            });
        }
        values["taken"] = told;
    }
}

/// <summary>Arranging the places of one panel: move a circuit, keep a spare or a space, free it again.</summary>
sealed class PanelSlot : EditCommand
{
    public override string Name => "panel.slot";
    public override string Group => "electrical";
    public override string Title => "Panel slot: move a circuit, fill with a spare or a space, free, lock";
    public override string Synonyms => "move a breaker, spare breaker";
    public override Field[] Fields =>
    [
        new("schedule", Kind.Text, "Panel schedule (panel_schedule): id, name or uid"), new("slot", Kind.Number, "Slot in the panel") { Whole = true, Min = 1, Max = 200 },
        new("action", Kind.Choice, "move: move the circuit from here to to; spare: spare; space: empty space; clear: remove a spare or space; lock, unlock")
            { Options = ["move", "spare", "space", "clear", "lock", "unlock"] },
        new("to", Kind.Number, "Where to move") { Whole = true, Min = 1, Max = 200, Optional = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (work, args) = (edit.Work, edit.Args);
        var view = work.Find(args.Text("schedule"), typeof(PanelScheduleView), at: args.Where("schedule")) as PanelScheduleView
            ?? throw new Refusal("not_found", $"There is no panel schedule '{args.Text("schedule")}': panel_schedule.create", args.Where("schedule"));
        Guard(work, view, args, args.Where("schedule"));
        edit.Outcome.Own.Add(view.Id);
        var (slot, action, at) = (args.Whole("slot", 0), args.Text("action"), args.Where("slot"));
        var (row, column) = Slots.Cell(view, slot, at);
        var there = view.GetCircuitByCell(row, column);
        if (action == "move")
        {
            if (there is null) throw new Refusal("not_found", $"There is no circuit in slot {slot}", at);
            if (!args.Has("to")) throw new Refusal("bad_args", "Where to move: to", args.Where("to"));
            var to = args.Whole("to", 0);
            if (to == there.StartSlot) return;
            edit.Outcome.Own.Add(there.Id);
            edit.Do(Title, () => Slots.Move(work, view, there, to, args.Where("to")));
        }
        else if (action is "spare" or "space")
        {
            var wanted = action == "spare" ? CircuitType.Spare : CircuitType.Space;
            if (there?.CircuitType == wanted) return;
            if (there is not null) throw new Refusal("exists_different", $"Slot {slot} is occupied: '{work.Words(there)}'", at);
            edit.Do(Title, () =>
            {
                if (wanted == CircuitType.Spare) view.AddSpare(row, column);
                else view.AddSpace(row, column);
            });
        }
        else if (action == "clear")
        {
            if (there is null) return;
            if (there.CircuitType == CircuitType.Circuit) throw new Refusal("bad_args", $"Slot {slot} holds a real circuit: it is removed by element.delete or circuit.change panel null", at);
            var id = there.Id;
            edit.Outcome.Gone.Add(id);
            edit.Do(Title, () =>
            {
                if (((ElectricalSystem)edit.Doc.GetElement(id)).CircuitType == CircuitType.Spare) view.RemoveSpare(row, column);
                else view.RemoveSpace(row, column);
            });
        }
        else
        {
            var locked = action == "lock";
            if (view.IsSlotLocked(row, column) != locked) edit.Do(Title, () => view.SetLockSlot(row, column, locked));
        }
        var now = view.GetCircuitByCell(row, column);
        edit.Row(new JsonObject { ["slot"] = slot, ["action"] = action, ["now"] = now is null ? null : work.NameOf(now) });
    }
}
