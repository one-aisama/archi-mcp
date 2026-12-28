using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

/// <summary>
/// Revit's drawing tools, used by code the way a person uses them: in the view on the screen, by its commands and by
/// clicks. They open transactions of their own, so none may be open here.
/// </summary>
static class Tools
{
    const string Leave = "ID_CANCEL_EDITOR", Finish = "ID_FINISH_SKETCH", GiveUp = "ID_CANCEL_SKETCH", Edit = "ID_EDIT_SKETCH", Pointer = "ID_BUTTON_SELECT", Lines = "ID_OBJECTS_CURVE_LINE",
        Untaken = "Revit did not accept the sketch";
    const uint Command = 0x0111, Move = 0x0200, Down = 0x0201, Up = 0x0202, WheelDown = 0x0207, WheelUp = 0x0208, Outermost = 2;

    /// <summary>
    /// Does the work with this view on the screen, or with the one that is there. Afterwards the person has the view, the place in it and the selection they had.
    /// Revit hears the mouse only while its main window is the active one of its thread. In a Revit that was started out of sight another window is, and every
    /// click is lost without a word. Making it active does not bring it to the front.
    /// </summary>
    public static void In(View? view, Document doc, Action<UIDocument> work)
    {
        var ui = new UIDocument(doc);
        var (before, chosen, open, active) = (ui.ActiveView, ui.Selection.GetElementIds(), ui.GetOpenUIViews().Select(v => v.ViewId).ToHashSet(), GetActiveWindow());
        // A view that has no size yet has no place in it either.
        var corners = Open(ui, before) is { } was && Sized(was) ? was.GetZoomCorners() : null;
        SetActiveWindow(ui.Application.MainWindowHandle);
        try
        {
            if (view is not null && before.Id != view.Id) ui.ActiveView = view;
            work(ui);
        }
        finally
        {
            if (ui.ActiveView.Id != before.Id) ui.ActiveView = before;
            foreach (var v in ui.GetOpenUIViews().Where(v => !open.Contains(v.ViewId))) v.Close();
            if (corners is not null) Open(ui, before)?.ZoomAndCenterRectangle(corners[0], corners[1]);
            ui.Selection.SetElementIds(chosen.Where(i => doc.GetElement(i) is not null).ToList());
            SetActiveWindow(active);
        }
    }

    /// <summary>The same while nothing but one element is seen there, so that a click can hit nothing else. What a person has hidden for a time stays as it is.</summary>
    public static void Alone(View view, Element e, Action<string, Action> change, Action<UIDocument> work)
    {
        var alone = !view.IsTemporaryHideIsolateActive();
        if (alone) change("Archi: this element only", () => view.IsolateElementTemporary(e.Id));
        In(view, view.Document, work);
        if (alone) change("Archi: everything again", () => view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate));
    }

    public static void Alone(View view, Element e, string at, Transactor transact, Action<UIDocument> work) =>
        Alone(view, e, (title, body) => transact.Do<object?>(title, at, () => { body(); return null; }), work);

    /// <summary>
    /// Chooses elements for a command. It sees them only while Revit's pointer is in the hand, and after a tool the hand
    /// stays empty until Revit is idle again, that is till the end of the request.
    /// </summary>
    public static void Choose(UIDocument ui, string at, params ElementId[] which)
    {
        Window.Command(ui.Document, Pointer, at);
        ui.Selection.SetElementIds(which);
    }

    /// <summary>The point in the plane where a view takes its lines.</summary>
    public static XYZ Onto(View view, XYZ p) => view is ViewPlan plan ? new(p.X, p.Y, plan.GenLevel.ProjectElevation) : p - view.ViewDirection * (p - view.Origin).DotProduct(view.ViewDirection);

    static UIView? Open(UIDocument ui, View view) => ui.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
    static bool Sized(UIView view) => view.GetWindowRectangle() is var r && r.Right - r.Left > 100 && r.Bottom - r.Top > 100;

    /// <summary>One to copy from: its copy takes over nothing that a person has written about it, and no group and no option holds it.</summary>
    public static bool Bare(Element e) => e.GroupId == ElementId.InvalidElementId && e.DesignOption is null
        && e.Parameters.Cast<Parameter>().All(p => p.IsReadOnly || p.Value() is null or "" or 0 or 0.0 or ElementId { Value: -1 }
            || !(p.Id.Value > 0 || p.IsIn(GroupTypeId.IdentityData) || p.IsIn(GroupTypeId.Phasing))
            || (BuiltInParameter)p.Id.Value is BuiltInParameter.PHASE_CREATED or BuiltInParameter.ELEM_PARTITION_PARAM or BuiltInParameter.LEGEND_COMPONENT);

    /// <summary>
    /// A plan to work in instead of the person's own: whatever is drawn there is copied where it belongs, and then this
    /// view goes away. The model is hidden in it, so that it opens at once.
    /// </summary>
    public static ViewPlan Bench(Document doc, ViewPlan? like = null)
    {
        var level = like?.GenLevel ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.ProjectElevation)).First();
        var bench = like?.ViewType == ViewType.AreaPlan ? ViewPlan.CreateAreaPlan(doc, like.AreaScheme.Id, level.Id)
            : ViewPlan.Create(doc, like?.GetTypeId() ?? Draw.FamilyType(doc, ViewFamily.FloorPlan), level.Id);
        bench.ViewTemplateId = ElementId.InvalidElementId;
        bench.CropBoxActive = false;
        bench.AreModelCategoriesHidden = bench.AreImportCategoriesHidden = bench.ArePointCloudsHidden = true;
        return bench;
    }

    /// <summary>
    /// Draws a sketch, the one that the command opens or the one of an element instead of what is there. In a sketch
    /// Revit lets a program make no line, but it lets copy them there. So the lines are drawn beside it first.
    /// </summary>
    public static void Sketch(UIDocument ui, string? command, Element? of, IEnumerable<Curve> lines, string at, Transactor transact, int answer = 0)
    {
        var (doc, view) = (ui.Document, ui.ActiveView);
        var drawn = transact.Do("Archi: sketch lines", at, () => lines.Select(l => doc.Create.NewDetailCurve(view, l).Id).ToList());
        if (of is not null) Choose(ui, at, of.Id);
        Window.Command(doc, command ?? Edit, at, answer);
        try
        {
            if (!Busy(doc)) throw new Refusal("revit_refused", "Revit did not open the sketch. Everything is undone, the model is as before", at);
            transact.Do("Archi: sketch", at, () =>
            {
                if (of is not null) Clear(of);
                return ElementTransformUtils.CopyElements(view, drawn, view, null, new CopyPasteOptions());
            });
            Window.Command(doc, Finish, at);
            if (Busy(doc)) throw new Refusal("revit_refused", $"{Untaken}. Everything is undone, the model is as before", at);
        }
        finally { Discard(doc, at); }
        transact.Do("Archi: sketch lines", at, () => doc.Delete(drawn));
    }

    public static Sketch? Sketched(Element e) => e.GetDependentElements(new ElementClassFilter(typeof(Sketch))).Select(e.Document.GetElement).Cast<Sketch>().FirstOrDefault();

    /// <summary>The corners of the only outline in the sketch of an element, or words about what else is there.</summary>
    public static JsonNode Contour(Element e)
    {
        var loops = Sketched(e)?.Profile.Cast<CurveArray>().Select(l => l.Cast<Curve>().ToList()).ToList() ?? [];
        return loops is [var one] && one.All(c => c is Line) ? Plan.Contour(Plan.Corners(one)) : loops.Count == 1 ? "the contour is not made of straight segments" : $"{loops.Count} contours";
    }

    /// <summary>The points of the only line in the sketch of an element, or words about what else is there.</summary>
    public static JsonNode Path(Element e)
    {
        var rest = Sketched(e)?.GetAllElements().Select(e.Document.GetElement).OfType<CurveElement>().Select(c => c.GeometryCurve).ToList() ?? [];
        if (rest.Count == 0 || rest.Any(c => c is not Line)) return "the line is not made of straight segments";
        var ends = rest.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
        // It begins where only one piece ends. One that comes back to itself begins anywhere.
        var points = new List<XYZ> { ends.FirstOrDefault(p => ends.Count(q => Plan.Near(p, q)) == 1) ?? ends[0] };
        while (rest.Count > 0)
        {
            int next = rest.FindIndex(c => Plan.Near(c.GetEndPoint(0), points[^1]) || Plan.Near(c.GetEndPoint(1), points[^1]));
            if (next < 0) return "the line consists of several parts";
            points.Add(rest[next].GetEndPoint(Plan.Near(rest[next].GetEndPoint(0), points[^1]) ? 1 : 0));
            rest.RemoveAt(next);
        }
        return Plan.Contour(points);
    }

    /// <summary>A sketch or another mode is open. Of a family Revit lets nobody ask that, and only labels are placed there.</summary>
    static bool Busy(Document doc)
    {
        if (doc.IsFamilyDocument) return false;
        using var scope = new SketchEditScope(doc, "Archi");
        return !scope.IsPermitted;
    }

    /// <summary>
    /// Clicks through the points with a tool of Revit. A click can hit a point only as exactly as a dot of the screen
    /// shows it. So the view is brought so close to every point that a dot is some hundredths of a millimetre, and
    /// nothing else is near enough there for the tool to hold on to.
    /// </summary>
    public static void Click(UIDocument ui, string command, string at, params XYZ[] points) => Click(ui, command, at, points, null);

    /// <summary>The same for a tool that opens a window first, or that wants something set when it is in the hand.</summary>
    public static void Click(UIDocument ui, string command, string at, XYZ[] points, Action<Window>? steps, Action? ready = null)
    {
        try
        {
            Window.Open(ui.Document, command, at, steps);
            ready?.Invoke();
            foreach (var p in points) Hit(ui, p, at);
        }
        finally { PutAway(ui.Document, at); }
    }

    /// <summary>The same for a tool that opens a window at every click: each point has its own steps in it.</summary>
    public static void Click(UIDocument ui, string command, string at, IEnumerable<(XYZ Point, Action<Window> Steps)> clicks)
    {
        try
        {
            Window.Command(ui.Document, command, at);
            foreach (var (p, steps) in clicks) Hit(ui, p, at, steps);
        }
        finally { PutAway(ui.Document, at); }
    }

    /// <summary>
    /// Draws the lines of a sketch that a click opens, one after another through the points. Copied lines are not enough
    /// there: Revit takes only those that its own tool has drawn along the edges of the picture.
    /// </summary>
    /// <param name="closed">Told when the click opens no sketch.</param>
    /// <param name="ready">Sets what is on the bar of the tool, when that is in the hand.</param>
    /// <param name="untaken">Told when it does, but Revit does not take the lines.</param>
    public static void Trace(UIDocument ui, string command, XYZ pick, IEnumerable<XYZ> path, string closed, string at, Action ready, string untaken = Untaken) =>
        Filled(ui, () => Pick(ui, command, pick, at, ready), closed, at, () =>
        {
            Window.Command(ui.Document, Lines, at);
            foreach (var p in path) Hit(ui, p, at);
        }, untaken);

    /// <summary>
    /// Draws exact lines on a face of an element: in a sketch that a tool opens there by a click, or in the one that is there
    /// already instead of what it shows. The click goes into the middle of the face, in a view of its own that looks straight
    /// at it and shows nothing else. Revit hears it only while faces can be chosen by a click. That is a person's own choice, so it is given back.
    /// </summary>
    public static void OnFace(Element host, XYZ pick, XYZ normal, string tool, Element? old, IReadOnlyList<Curve> lines, string closed, string at, Transactor transact)
    {
        var doc = host.Document;
        var (view, plane, drawn) = transact.Do("Archi: sketch lines", at, () =>
        {
            using var flat = Plane.CreateByNormalAndOrigin(normal, pick);
            var on = SketchPlane.Create(doc, flat);
            return (Facing(host, pick, normal), on, lines.Select(l => doc.Create.NewModelCurve(l, on).Id).ToList());
        });
        In(view, doc, ui =>
        {
            using var choosing = SelectionUIOptions.GetSelectionUIOptions();
            bool faces = choosing.SelectFaces;
            choosing.SelectFaces = true;
            try
            {
                Filled(ui, () =>
                {
                    if (old is null) { Pick(ui, tool, pick, at); return; }
                    Choose(ui, at, old.Id);
                    Window.Command(doc, Edit, at);
                }, closed, at, () => transact.Do("Archi: sketch", at, () =>
                {
                    if (old is not null) Clear(old);
                    return ElementTransformUtils.CopyElements(doc, drawn, XYZ.Zero);
                }));
            }
            finally { choosing.SelectFaces = faces; }
        });
        transact.Do("Archi: sketch lines", at, () => doc.Delete([.. drawn, plane.Id, view.Id]));
    }

    /// <summary>A view straight at a face, with nothing in it but the element.</summary>
    static View3D Facing(Element e, XYZ at, XYZ normal)
    {
        const double Away = 50;
        var view = View3D.CreateIsometric(e.Document, Draw.FamilyType(e.Document, ViewFamily.ThreeDimensional));
        view.ViewTemplateId = ElementId.InvalidElementId;
        view.DisplayStyle = DisplayStyle.HLR;
        view.Set(BuiltInParameter.VIEW_PHASE, e.CreatedPhaseId, "");
        view.Set(BuiltInParameter.VIEW_PHASE_FILTER, ElementId.InvalidElementId, "");
        var right = (Math.Abs(normal.Z) > 0.9 ? XYZ.BasisY : XYZ.BasisZ).CrossProduct(normal).Normalize();
        view.SetOrientation(new ViewOrientation3D(at + normal * Away, normal.CrossProduct(right), -normal));
        // The members of a stacked wall are seen only together with it.
        view.IsolateElementsTemporary(e is Wall { IsStackedWallMember: true } member ? [e.Id, member.StackedWallOwnerId] : [e.Id]);
        return view;
    }

    /// <summary>Its tools work only in the file that is on the screen.</summary>
    public static bool InFront(Document doc) => doc.Equals(new UIDocument(doc).Application.ActiveUIDocument?.Document);

    /// <summary>Has a sketch opened, filled and finished. Whatever happens, none stays open.</summary>
    static void Filled(UIDocument ui, Action open, string closed, string at, Action fill, string untaken = Untaken)
    {
        var doc = ui.Document;
        try
        {
            open();
            if (!Busy(doc)) throw new Refusal("revit_refused", closed, at);
            fill();
            try { Window.Command(doc, Finish, at); }
            catch (Refusal r) { throw new Refusal("revit_refused", $"{untaken}. {r.Message}", at); }
            if (Busy(doc)) throw new Refusal("revit_refused", $"{untaken}. Everything is undone, the model is as before", at);
        }
        finally
        {
            Discard(doc, at);
            PutAway(doc, at);
        }
    }

    /// <summary>Opens a sketch by a click with a tool.</summary>
    static void Pick(UIDocument ui, string command, XYZ pick, string at, Action? ready = null)
    {
        // The view goes there before the tool is taken: one that comes to a face with the tool in the hand does not see it.
        Aim(ui, pick, at);
        Window.Command(ui.Document, command, at);
        ready?.Invoke();
        for (int i = 0; i < 3 && !Busy(ui.Document); i++) Hit(ui, pick, at);
    }

    /// <summary>
    /// Leaves a sketch that Revit has not taken: while one is open, nothing can be changed, not even back. Whether to throw the
    /// lines away it asks in windows of two kinds, and each knows only its own answer.
    /// </summary>
    static void Discard(Document doc, string at)
    {
        foreach (var yes in new[] { 1001, 6 })
            if (Busy(doc)) Window.Command(doc, GiveUp, at, yes);
    }

    static void Clear(Element of) => of.Document.Delete(Sketched(of)!.GetAllElements().Where(i => of.Document.GetElement(i) is CurveElement).ToList());

    /// <summary>Pulls what is chosen by its grip. The view shows both places, so over a long way a dot of the screen is coarse, and what is left has to be pulled once more.</summary>
    public static void Pull(UIDocument ui, Element e, XYZ from, XYZ to, string at)
    {
        const int Steps = 6;
        Choose(ui, at, e.Id);
        var (canvas, where) = Aim(ui, from, at, Math.Max(10, 1.2 * from.DistanceTo(to).Mm()));
        // The grips are there when the view has drawn it as chosen.
        ui.RefreshActiveView();
        Window.Guard(ui.Document, at, _ =>
        {
            SendMessageW(canvas, Move, IntPtr.Zero, where(from));
            SendMessageW(canvas, Down, (IntPtr)1, where(from));
            for (int i = 1; i <= Steps; i++) SendMessageW(canvas, Move, (IntPtr)1, where(from + (to - from) * i / Steps));
            SendMessageW(canvas, Up, IntPtr.Zero, where(to));
        });
    }

    /// <summary>A tool left in the hand would keep Revit from answering anybody. Some have to be put away twice, and the pointer puts away whatever is still there.</summary>
    static void PutAway(Document doc, string at)
    {
        for (int i = 0; i == 0 || i < 4 && Busy(doc); i++) Window.Command(doc, Leave, at);
        Window.Command(doc, Pointer, at);
    }

    /// <summary>One click with the tool in the hand, see <see cref="Click(UIDocument, string, string, XYZ[])"/>.</summary>
    static void Hit(UIDocument ui, XYZ p, string at, Action<Window>? steps = null)
    {
        var (canvas, where) = Aim(ui, p, at);
        Window.Guard(ui.Document, at, _ =>
        {
            SendMessageW(canvas, Move, IntPtr.Zero, where(p));
            SendMessageW(canvas, Down, (IntPtr)1, where(p));
            SendMessageW(canvas, Up, IntPtr.Zero, where(p));
        }, steps);
    }

    /// <summary>
    /// Brings the view close to a point and tells where that one, or another in sight, is there. With the first button pressed in a view Revit brings back the scale
    /// the view was opened with, and a tool would take what lies centimetres away. So the wheel is pressed first: no tool answers to it.
    /// </summary>
    static (IntPtr Canvas, Func<XYZ, IntPtr> Where) Aim(UIDocument ui, XYZ p, string at, double nearMm = 10)
    {
        var (canvas, where) = Near(ui, p, at, nearMm);
        SendMessageW(canvas, WheelDown, (IntPtr)0x10, where(p));
        SendMessageW(canvas, WheelUp, IntPtr.Zero, where(p));
        return Near(ui, p, at, nearMm);
    }

    static (IntPtr Canvas, Func<XYZ, IntPtr> Where) Near(UIDocument ui, XYZ p, string at, double nearMm)
    {
        const int LongestMs = 10000;
        var (view, canvas, where, seen) = (ui.ActiveView, IntPtr.Zero, (Func<XYZ, IntPtr>)(_ => IntPtr.Zero), "the view is not on screen");
        var (half, told) = ((view.RightDirection + view.UpDirection) * nearMm.Ft(), false);
        // A view that has only just opened still takes its place on the screen and fits its picture into it, so its place is asked for until everything agrees.
        if (Until(() =>
        {
            if (Open(ui, view) is not { } shown) return false;
            var r = shown.GetWindowRectangle();
            seen = $"view area {r.Right - r.Left} × {r.Bottom - r.Top} pixels";
            if (!Sized(shown)) return false;
            shown.ZoomAndCenterRectangle(p - half, p + half);
            var corners = shown.GetZoomCorners();
            canvas = Window.Over(ui.Application.MainWindowHandle, r);
            double wide = (corners[1] - corners[0]).DotProduct(view.RightDirection), high = (corners[1] - corners[0]).DotProduct(view.UpDirection);
            seen += $", visible {wide.Mm():0.#} × {high.Mm():0.#} mm, window {(canvas != IntPtr.Zero && GetClientRect(canvas, out var c) ? $"{c.Right} × {c.Bottom}" : "not found")}";
            if (canvas == IntPtr.Zero || !GetClientRect(canvas, out var size) || Math.Min(wide, high) > 3 * nearMm.Ft()) return false;
            if (Math.Abs(size.Right - r.Right + r.Left) > 3 || Math.Abs(size.Bottom - r.Bottom + r.Top) > 3) return false;
            // The person may have gone over to another program since the work began, and a view may stand in a window of its own.
            if (!told && GetAncestor(canvas, Outermost) is var window && GetActiveWindow() != window)
            {
                told = true;
                SetActiveWindow(window);
                return false;
            }
            (double X, double Y) Part(XYZ q) => ((q - corners[0]).DotProduct(view.RightDirection) / wide, 1 - (q - corners[0]).DotProduct(view.UpDirection) / high);
            where = q => { var (x, y) = Part(q); return (IntPtr)((int)Math.Round(y * size.Bottom) << 16 | (int)Math.Round(x * size.Right)); };
            return Part(p) is { X: > 0 and < 1, Y: > 0 and < 1 };
        }, LongestMs)) return (canvas, where);
        throw new Refusal("revit_refused", "The view on screen is too small to draw in it. Ask the user to enlarge the Revit window", at, new JsonObject { ["seen"] = seen });
    }

    /// <summary>
    /// Revit lays out its windows and shows a new view when it is idle again, that is after this request. So its messages
    /// are let through here until that is done, all but those of the mouse and the keyboard: what the person does must not
    /// get into the middle of the work.
    /// </summary>
    public static bool Until(Func<bool> done, int ms = 3000)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(5))
        {
            if (clock.ElapsedMilliseconds > ms) return false;
            foreach (var (first, last) in new[] { (0x0001u, 0x009Fu), (0x0112u, 0x01FFu), (0x0210u, 0xFFFFu) })
                for (int i = 0; i < 200 && PeekMessageW(out var m, IntPtr.Zero, first, last, 1); i++) DispatchMessageW(ref m);
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Message { public IntPtr Window; public uint Id; public IntPtr W, L; public uint Time; public Point At; public uint Rest; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint which);
    [DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Message m, IntPtr h, uint first, uint last, uint remove);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref Message m);
}
