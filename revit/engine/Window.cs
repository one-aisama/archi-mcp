using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace Archi.Revit.Engine;

/// <summary>
/// Revit's own commands, run by code: the way to what its API cannot make. A command that opens a window waits in it,
/// so another thread does the steps there. Controls are called by their numbers, because Revit speaks many languages.
/// Whatever happens, no window is left open: while one is, Revit answers nobody. See also <see cref="Tools"/>.
/// </summary>
sealed class Window
{
    const uint WmNull = 0, WmText = 0x000C, WmGetText = 0x000D, WmClose = 0x0010, WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmChar = 0x0102, WmCommand = 0x0111, WmDown = 0x0201, WmUp = 0x0202,
        BmChecked = 0x00F0, BmClick = 0x00F5, EmSelect = 0x00B1, CbCount = 0x0146, CbLine = 0x0148, CbChoose = 0x014E, LbSelect = 0x0185, LbChoose = 0x0186, LbLine = 0x0189, LbCount = 0x018B,
        LvCount = 0x1004, LvState = 0x102B, LvText = 0x1073, TaskButton = 0x0400 + 102;
    const int Ok = 1, Cancel = 2, StepMs = 5000, Seconds = 20;
    /// <summary>A window gets all its time, even when Revit has answered nothing for seconds before: it often has, busy with what went before the window.</summary>
    const uint Patiently = 0;

    /// <summary>A window that Archi has opened itself is on the screen: nobody else answers it.</summary>
    public static bool Served { get; private set; }

    readonly IntPtr main;
    readonly HashSet<IntPtr> before;
    readonly Stopwatch clock = Stopwatch.StartNew();
    volatile bool returned;
    Exception? trouble;

    Window(IntPtr main) => (this.main, before) = (main, [.. Shown(main)]);

    /// <summary>
    /// Runs a command of Revit that opens no window. Its document must be the one on the screen. A question that a tool
    /// begins with is answered before it is shown: while it is on the screen, Revit takes its pointer into the hand after
    /// the tool used before, over the one that asks, and falls.
    /// </summary>
    public static void Command(Document doc, string command, string at, int answer = 0) => Answered(doc, answer, () => Open(doc, command, at, null));

    static void Answered(Document doc, int answer, Action body)
    {
        void Reply(object? sender, DialogBoxShowingEventArgs e) => e.OverrideResult(answer);
        var app = new UIDocument(doc).Application;
        if (answer != 0) app.DialogBoxShowing += Reply;
        try { body(); }
        finally { if (answer != 0) app.DialogBoxShowing -= Reply; }
    }

    /// <summary>Runs a command and does the steps in the window it opens. Returns when no window is left.</summary>
    public static void Open(Document doc, string command, string at, Action<Window>? steps) => Guard(doc, at, Run(command, at), steps);

    static Action<IntPtr> Run(string command, string at)
    {
        var id = RevitCommandId.LookupCommandId(command) ?? throw new Refusal("not_supported", $"This version of Revit has no command {command}", at);
        return main => SendMessageW(main, WmCommand, (IntPtr)id.Id, IntPtr.Zero);
    }

    /// <summary>Presses a button on the bar of the tool that is in the hand. Whatever a person has chosen there last stays chosen, so it is always told.</summary>
    public static void Bar(Document doc, int id, string at)
    {
        var button = Inside(new UIDocument(doc).Application.MainWindowHandle).FirstOrDefault(h => GetDlgCtrlID(h) == id && IsWindowVisible(h) && Class(h) == "Button");
        if (button == IntPtr.Zero) throw new Refusal("revit_refused", $"There is no button {id} on the Revit options bar. Everything is undone, the model is as before", at);
        SendMessageW(button, BmClick, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Runs a command whose window stays open beside the work, does the steps there and closes it.</summary>
    public static void Panel(Document doc, string command, string at, Action<Side> steps)
    {
        var main = new UIDocument(doc).Application.MainWindowHandle;
        var before = Shown(main);
        Guard(doc, at, Run(command, at), null, true);
        var panel = Shown(main).FirstOrDefault(h => !before.Contains(h) && Class(h) == "#32770");
        if (panel == IntPtr.Zero) throw new Refusal("revit_refused", "Revit did not open its window. Everything is undone, the model is as before", at);
        try { steps(new(doc, panel, at)); }
        finally { SendMessageW(panel, WmCommand, (IntPtr)Ok, IntPtr.Zero); }
    }

    /// <summary>A window that stays open beside the work: whatever is pressed there is done at once.</summary>
    public sealed class Side(Document doc, IntPtr panel, string at)
    {
        IntPtr Control(int id) => Inside(panel).FirstOrDefault(c => GetDlgCtrlID(c) == id);
        public bool Enabled(int id) => Control(id) is var c && c != IntPtr.Zero && IsWindowEnabled(c);

        /// <param name="answer">To the question that comes then, before it is shown.</param>
        public void Press(int id, int answer = 0)
        {
            if (!Enabled(id)) throw new Refusal("revit_refused", $"The button {id} in the Revit window cannot be pressed. Everything is undone, the model is as before", at);
            Answered(doc, answer, () => Guard(doc, at, _ => SendMessageW(Control(id), BmClick, IntPtr.Zero, IntPtr.Zero)));
        }

        /// <summary>Presses a button that opens a window, and does the steps there.</summary>
        public void Through(int id, Action<Window> steps) => Guard(doc, at, _ => SendMessageW(Control(id), BmClick, IntPtr.Zero, IntPtr.Zero), steps);

        /// <summary>Chooses a line of a list that Revit draws itself, counted from the first one. By keys: a click beside a short name chooses nothing.</summary>
        public void Line(int list, int number)
        {
            const int Home = 0x24, Next = 0x28;
            var h = Control(list);
            Guard(doc, at, _ =>
            {
                for (int i = 0; i <= number; i++)
                    foreach (var way in new[] { WmKeyDown, WmKeyUp }) SendMessageW(h, way, (IntPtr)(i == 0 ? Home : Next), (IntPtr)1);
            });
        }
    }

    /// <summary>Does what may open a window. Without steps none is expected, and one that comes is closed and told about, unless it is one that stays.</summary>
    public static void Guard(Document doc, string at, Action<IntPtr> body, Action<Window>? steps = null, bool stays = false)
    {
        var window = new Window(new UIDocument(doc).Application.MainWindowHandle);
        var hand = new Thread(() => window.Work(steps, stays)) { IsBackground = true, Name = "archi-window" };
        Served = true;
        try
        {
            hand.Start();
            body(window.main);
        }
        finally
        {
            window.returned = true;
            hand.Join();
            Served = false;
        }
        if (window.trouble is not { } e) return;
        throw e as Refusal ?? new Refusal("revit_refused", $"The Revit window did not work: {e.Message}. Everything is undone, the model is as before", at);
    }

    void Work(Action<Window>? steps, bool stays)
    {
        try
        {
            // Revit may think for long before a window comes. Until then there is nothing to do but to wait for either.
            while (Top == IntPtr.Zero && !returned) Thread.Sleep(20);
            clock.Restart();
            // The command behind a window that stays goes on at once, one that asks something waits.
            while (stays && !returned && clock.Elapsed.TotalSeconds < Seconds) Thread.Sleep(20);
            if (stays && returned) return;
            if (steps is not null && Top != IntPtr.Zero) steps(this);
            else if (steps is not null) throw new InvalidOperationException("the command opened no window");
            else if (Top is var asked && asked != IntPtr.Zero) throw new InvalidOperationException($"Revit asked '{Words(asked)}'");
        }
        catch (Exception e) { trouble = e; }
        finally { if (!stays || !returned) Close(); }
    }

    /// <summary>The window that waits for an answer now. Newer windows of Revit are of another class than the old ones, and so are its panels.</summary>
    IntPtr Top => Shown(main).FirstOrDefault(h => !before.Contains(h) && IsWindowEnabled(h)
        && (Class(h) == "#32770" || !IsWindowEnabled(main) && IsNew(h)));
    static bool IsNew(IntPtr h) => Class(h).StartsWith("HwndWrapper", StringComparison.Ordinal);

    void Pause(string otherwise)
    {
        if (clock.Elapsed.TotalSeconds > Seconds) throw new TimeoutException(otherwise);
        Thread.Sleep(20);
    }

    /// <summary>
    /// First the soft ways, then the hard ones, the uppermost window first. A window that is being closed may ask
    /// something again and again, so each has a count of its own: otherwise the two would get only what does not fit them.
    /// </summary>
    void Close()
    {
        var tried = new Dictionary<IntPtr, int>();
        for (int i = 0; i < 60 && Top is var h && h != IntPtr.Zero; i++)
        {
            var times = tried[h] = tried.GetValueOrDefault(h) + 1;
            if (IsNew(h) && times % 4 == 1 && Dismiss(h)) { }
            else switch (times % 4)
            {
                case 1: PostMessageW(h, WmCommand, (IntPtr)Cancel, IntPtr.Zero); break;
                case 2: PostMessageW(h, WmClose, IntPtr.Zero, IntPtr.Zero); break;
                case 3: foreach (var b in new[] { 2, 8, 7 }) PostMessageW(h, TaskButton, (IntPtr)b, IntPtr.Zero); break;
                default: PostMessageW(h, WmCommand, (IntPtr)Ok, IntPtr.Zero); break;
            }
            // A window that let the command go on hears nothing until this request is over.
            if (returned && i > 0) return;
            for (int k = 0; k < 15 && Top == h; k++) Thread.Sleep(20);
        }
    }

    /// <summary>
    /// Newer windows of Revit hear none of these messages, not even the one to close. The button itself is pressed there, the way programs for those who cannot see do it.
    /// </summary>
    static bool Dismiss(IntPtr h)
    {
        try
        {
            // The lines to choose from do something, and the header only unfolds what is under it. The button that changes nothing is the last one.
            var button = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>()
                .LastOrDefault(b => b.Current.IsEnabled && b.Current.AutomationId is var id && !id.StartsWith("ID_TaskDialog", StringComparison.Ordinal) && id != "HeaderSite");
            if (button is null) return false;
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return true;
        }
        catch (Exception e) when (e is ElementNotAvailableException or ElementNotEnabledException or InvalidOperationException or COMException) { return false; }
    }

    /// <summary>The control of this number in the window that waits now. Its own one comes first: panels inside may count theirs from 1 again.</summary>
    IntPtr Control(int id)
    {
        while (true)
        {
            var top = Top;
            // Until Revit has done with the last step, the panels may still be those before it. It answers when it is ready.
            SendMessageTimeoutW(top, WmNull, IntPtr.Zero, IntPtr.Zero, Patiently, StepMs, out _);
            var found = Inside(top).Where(c => GetDlgCtrlID(c) == id).OrderByDescending(IsWindowVisible).ThenByDescending(c => GetParent(c) == top).FirstOrDefault();
            if (found != IntPtr.Zero) return found;
            Pause($"the window has no element {id}");
        }
    }

    /// <summary>Presses a button and waits until Revit has done what it stands for.</summary>
    public void Press(int id) => Send(Control(id), BmClick, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Presses a button that opens one more window, and waits for that one.</summary>
    public void Further(int id)
    {
        var h = Top;
        PostMessageW(Control(id), BmClick, IntPtr.Zero, IntPtr.Zero);
        while (Top is var next && (next == h || next == IntPtr.Zero)) Pause($"the button {id} did not open a window");
    }

    /// <summary>Accepts the window and waits until it is gone.</summary>
    public void Accept()
    {
        var (h, there) = (Top, Shown(main));
        PostMessageW(Control(Ok), BmClick, IntPtr.Zero, IntPtr.Zero);
        while (IsWindow(h) && IsWindowVisible(h))
        {
            if (Top is var next && next != IntPtr.Zero && !there.Contains(next)) throw new InvalidOperationException($"Revit asked '{Words(next)}'");
            Pause("the window did not accept what was set");
        }
    }

    /// <summary>For a window that only shows how the work goes, such as that of rendering: waits until it is gone by itself.</summary>
    public void Wait(int seconds)
    {
        var h = Top;
        var began = clock.Elapsed.TotalSeconds;
        while (IsWindow(h) && IsWindowVisible(h))
        {
            if (clock.Elapsed.TotalSeconds - began > seconds) throw new TimeoutException($"Revit did not finish within {seconds} s, on screen: '{Words(h)}'");
            Thread.Sleep(100);
        }
    }

    /// <param name="left">Some windows take what is written only when the person has left the field.</param>
    public void Text(int id, string text, bool left = false)
    {
        var h = Control(id);
        SendMessageTimeoutW(h, WmText, IntPtr.Zero, text, Patiently, StepMs, out _);
        Send(GetParent(h), WmCommand, (IntPtr)(0x0300 << 16 | id), h);
        if (Text(h) != text) throw new InvalidOperationException($"'{text}' was not entered in field {id}");
        if (left) Send(GetParent(h), WmCommand, (IntPtr)(0x0200 << 16 | id), h);
    }

    public string Text(int id) => Text(Control(id));
    public bool Enabled(int id) => IsWindowEnabled(Control(id));

    /// <summary>Sets a check box, or clears it.</summary>
    public void Check(int id, bool on)
    {
        if ((Ask(Control(id), BmChecked, 0) == 1) != on) Press(id);
        if ((Ask(Control(id), BmChecked, 0) == 1) != on) throw new InvalidOperationException($"checkbox {id} did not switch");
    }

    /// <summary>The lines of a drop-down list or of a plain one.</summary>
    public List<string> Lines(int id) => Lines(Control(id));

    static bool Plain(IntPtr list) => Class(list) == "ListBox";
    static List<string> Lines(IntPtr list)
    {
        var (count, read) = Plain(list) ? (LbCount, LbLine) : (CbCount, CbLine);
        return Enumerable.Range(0, (int)Ask(list, count, 0)).Select(i =>
        {
            var line = new StringBuilder(1000);
            SendMessageTimeoutW(list, read, (IntPtr)i, line, Patiently, StepMs, out _);
            return line.ToString();
        }).ToList();
    }

    /// <summary>Chooses the only line of a drop-down list or of a plain one.</summary>
    public void Choose(int id, Func<string, bool> fits)
    {
        const int Style = -16, Several = 0x0800 | 0x0008;
        var h = Control(id);
        var at = Lines(h).FindIndex(l => fits(l));
        if (at < 0) throw new InvalidOperationException($"list {id} does not have the needed row");
        // A list where several can be chosen adds to the choice, so that is cleared first.
        if (!Plain(h)) Ask(h, CbChoose, at);
        else if ((GetWindowLongPtrW(h, Style) & Several) == 0) Ask(h, LbChoose, at);
        else foreach (var (on, line) in new[] { (0, -1), (1, at) }) Ask(h, LbSelect, on, line);
        Send(GetParent(h), WmCommand, (IntPtr)(1 << 16 | id), h);
    }

    /// <summary>Chooses the line of a list with columns by the text of the first one.</summary>
    public void Row(int id, Func<string, bool> fits)
    {
        const int Most = 1000;
        var (h, text, asked) = (Control(id), Marshal.AllocHGlobal(2 * Most), Marshal.AllocHGlobal(Marshal.SizeOf<Line>()));
        try
        {
            for (int i = 0; i < (int)Ask(h, LvCount, 0); i++)
            {
                Marshal.StructureToPtr(new Line { Text = text, Most = Most }, asked, false);
                Ask(h, LvText, i, asked);
                if (!fits(Marshal.PtrToStringUni(text) ?? "")) continue;
                Marshal.StructureToPtr(new Line { State = 3, Which = 3 }, asked, false);
                Ask(h, LvState, i, asked);
                return;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(asked);
        }
        throw new InvalidOperationException($"list {id} does not have the needed row");
    }

    /// <summary>
    /// Opens the cell of a table with such a text. Revit draws its tables itself, and only a cell that was clicked
    /// becomes a field, so the first column is clicked through from the top.
    /// </summary>
    public void Cell(int table, Func<string, bool> fits)
    {
        var grid = Control(table);
        GetClientRect(grid, out var r);
        for (int y = 2; y < r.Bottom; y += 5)
        {
            var at = (IntPtr)(y << 16 | r.Right / 5);
            Send(grid, WmDown, (IntPtr)1, at);
            Send(grid, WmUp, IntPtr.Zero, at);
            if (Field(grid) is var f && f != IntPtr.Zero && fits(Text(f))) return;
        }
        throw new InvalidOperationException("the table in the window does not have the needed row");
    }

    /// <summary>A place inside a control, in dots of the screen.</summary>
    public readonly record struct Area(int Left, int Top, int Right, int Bottom);

    /// <summary>Clicks a table at this place and tells the field that a cell has become there, or null when it has not.</summary>
    public (Area Place, string Text)? Cell(int table, int x, int y)
    {
        var grid = Control(table);
        var at = (IntPtr)(y << 16 | x);
        Send(grid, WmDown, (IntPtr)1, at);
        Send(grid, WmUp, IntPtr.Zero, at);
        var field = Field(grid);
        if (field == IntPtr.Zero) return null;
        GetWindowRect(field, out var r);
        GetWindowRect(grid, out var all);
        // A click that opens nothing leaves the field that was open before.
        var place = new Area(r.Left - all.Left, r.Top - all.Top, r.Right - all.Left, r.Bottom - all.Top);
        return x >= place.Left - 2 && x <= place.Right + 2 && y >= place.Top - 2 && y <= place.Bottom + 2 ? (place, Text(field)) : null;
    }

    public (int Wide, int High) Size(int table) { GetClientRect(Control(table), out var r); return (r.Right, r.Bottom); }

    /// <summary>Writes into the cell that is open, the way a person does: letter by letter.</summary>
    public void Write(int table, string text)
    {
        var field = Field(Control(table));
        Send(field, EmSelect, IntPtr.Zero, (IntPtr)(-1));
        foreach (var c in text) Send(field, WmChar, (IntPtr)c, (IntPtr)1);
        if (Text(field) != text) throw new InvalidOperationException($"'{text}' was not entered in the table");
    }

    static IntPtr Field(IntPtr grid) => Inside(grid).FirstOrDefault(c => Class(c) == "GXEDIT" && IsWindowVisible(c));

    static void Send(IntPtr h, uint message, IntPtr w, IntPtr l) => Ask(h, message, w, l);
    static IntPtr Ask(IntPtr h, uint message, IntPtr w, IntPtr l = 0) =>
        SendMessageTimeoutW(h, message, w, l, Patiently, Seconds * 1000, out var said) != IntPtr.Zero ? said : throw new TimeoutException("the window does not respond");

    /// <summary>What a window says: its title and its texts.</summary>
    static string Words(IntPtr h) => string.Join(" ", Inside(h).Where(c => Class(c) is "Static" or "Edit").Select(Text).Prepend(Text(h)).Where(t => t.Length > 0).Distinct()).Replace("\r\n", " ");

    static string Text(IntPtr h) { var s = new StringBuilder(1000); SendMessageTimeoutW(h, WmGetText, (IntPtr)s.Capacity, s, Patiently, StepMs, out _); return s.ToString(); }
    static string Class(IntPtr h) { var s = new StringBuilder(200); GetClassNameW(h, s, s.Capacity); return s.ToString(); }
    static List<IntPtr> Inside(IntPtr h) { var all = new List<IntPtr>(); if (h != IntPtr.Zero) EnumChildWindows(h, (c, _) => { all.Add(c); return true; }, IntPtr.Zero); return all; }

    /// <summary>Windows over the main one, those of its own thread only.</summary>
    static List<IntPtr> Shown(IntPtr main)
    {
        var all = new List<IntPtr>();
        EnumThreadWindows(GetWindowThreadProcessId(main, out _), (h, _) => { if (h != main && IsWindowVisible(h)) all.Add(h); return true; }, IntPtr.Zero);
        return all;
    }

    /// <summary>The innermost window that covers this place of the screen: there a view takes its clicks. A view may also stand in a window of its own.</summary>
    public static IntPtr Over(IntPtr main, Rectangle place) => Shown(main).Prepend(main).SelectMany(Inside)
        .LastOrDefault(h => IsWindowVisible(h) && GetWindowRect(h, out var r) && r.Left <= place.Left + 3 && r.Top <= place.Top + 3 && r.Right >= place.Right - 3 && r.Bottom >= place.Bottom - 3);

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    /// <summary>LVITEMW: a line of a list with columns.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Line
    {
        public uint Mask;
        public int Row, Column;
        public uint State, Which;
        public IntPtr Text;
        public int Most, Image;
        public IntPtr Data;
        public int Indent, Group;
        public uint Columns;
        public IntPtr Order, Forms;
        public int Part;
    }
    delegate bool Each(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, Each each, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, Each each, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint process);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr h, int which);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int most);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint message, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr said);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint message, IntPtr w, string l, uint flags, uint ms, out IntPtr said);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint message, IntPtr w, StringBuilder l, uint flags, uint ms, out IntPtr said);
}
