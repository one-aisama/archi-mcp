// Archi host: lives inside Revit, listens on a local pipe and runs every request on Revit's own thread.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Autodesk.Revit.UI;

namespace Archi.Revit;

public sealed class Host : IExternalApplication
{
    public Result OnStartup(UIControlledApplication app)
    {
        try
        {
            var engine = new EngineSlot();
            var runner = new Runner(engine);
            var year = app.ControlledApplication.VersionNumber;
            var server = new PipeServer($"archi.revit.{year}.{Environment.ProcessId}", runner, engine, app.MainWindowHandle, year);
            server.Start();
            Log.Write($"started, Revit {year} build {app.ControlledApplication.VersionBuild}, pipe {server.Name}");
            return Result.Succeeded;
        }
        catch (Exception e)
        {
            Log.Write("start failed: " + e);
            return Result.Failed;
        }
    }

    public Result OnShutdown(UIControlledApplication app)
    {
        Log.Write("stopped");
        return Result.Succeeded;
    }
}

/// <summary>One request on its way to Revit. A request that was given up on is never executed later.</summary>
sealed class Job(string id, string request)
{
    const int Waiting = 0, Running = 1, Done = 2, Dropped = 3;
    int state;
    public readonly string Id = id, Request = request;
    public readonly ManualResetEventSlim Finished = new();
    public string Reply = "";

    public bool TryStart() => Interlocked.CompareExchange(ref state, Running, Waiting) == Waiting;
    public bool TryDrop() => Interlocked.CompareExchange(ref state, Dropped, Waiting) == Waiting;
    public void Finish(string reply) { Reply = reply; Volatile.Write(ref state, Done); Finished.Set(); }
}

/// <summary>Runs queued jobs when Revit gives control to the add-in.</summary>
sealed class Runner : IExternalEventHandler
{
    readonly ConcurrentQueue<Job> queue = new();
    readonly EngineSlot engine;
    readonly ExternalEvent signal;

    public Runner(EngineSlot engine) { this.engine = engine; signal = ExternalEvent.Create(this); }

    public void Submit(Job job) { queue.Enqueue(job); signal.Raise(); }

    public void Execute(UIApplication app)
    {
        while (queue.TryDequeue(out var job))
        {
            if (!job.TryStart()) continue;
            string reply;
            try { reply = engine.Handle(app, job.Request); }
            catch (Exception e) { Log.Write("engine: " + e); reply = Wire.Error(job.Id, "internal", (e.InnerException ?? e).Message); }
            job.Finish(reply);
        }
    }

    public string GetName() => "Archi";
}

/// <summary>Holds the command engine. It is read from memory, so a new build can be taken without restarting Revit.</summary>
sealed class EngineSlot
{
    static readonly string Dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
    public static bool DevMode => File.Exists(Path.Combine(Dir, "archi.dev"));
    volatile Func<UIApplication, string, string>? handle;
    public string Build { get; private set; } = "";

    public string Handle(UIApplication app, string request) => (handle ?? Load())(app, request);

    public Func<UIApplication, string, string> Load()
    {
        var path = Path.Combine(Dir, "Archi.Revit.Engine.dll");
        var context = new AssemblyLoadContext("archi-engine", isCollectible: true);
        var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
        var method = assembly.GetType("Archi.Revit.Engine.Entry", true)!.GetMethod("Handle", BindingFlags.Public | BindingFlags.Static)!;
        var next = method.CreateDelegate<Func<UIApplication, string, string>>();
        Build = File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss");
        handle = next;
        Log.Write("engine loaded, build " + Build);
        return next;
    }
}

/// <summary>One JSON object per line in both directions. Only the current Windows user can connect.</summary>
sealed class PipeServer(string name, Runner runner, EngineSlot engine, IntPtr window, string year)
{
    readonly ConcurrentDictionary<string, Job> running = new();
    public string Name => name;

    public void Start() => new Thread(Accept) { IsBackground = true, Name = "archi-pipe" }.Start();

    void Accept()
    {
        while (true)
        {
            try
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                pipe.WaitForConnection();
                new Thread(() => Serve(pipe)) { IsBackground = true, Name = "archi-client" }.Start();
            }
            catch (Exception e) { Log.Write("pipe: " + e.Message); Thread.Sleep(1000); }
        }
    }

    void Serve(NamedPipeServerStream pipe)
    {
        try
        {
            using (pipe)
            {
                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(pipe, utf8, false, 1 << 16, leaveOpen: true);
                using var writer = new StreamWriter(pipe, utf8, 1 << 16, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
                while (reader.ReadLine() is { } line)
                    if (line.Length > 0) writer.WriteLine(Safely(line));
            }
        }
        catch (IOException) { /* the client left */ }
        catch (Exception e) { Log.Write("client: " + e); }
    }

    /// <summary>A client that got no answer would wait to the end and not know what became of its request.</summary>
    string Safely(string line)
    {
        try { return Answer(line); }
        catch (Exception e) { Log.Write("answer: " + e); return Wire.Error("", "internal", e.Message); }
    }

    string Answer(string line)
    {
        JsonObject request;
        try { request = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("not an object"); }
        catch (JsonException e) { return Wire.Error("", "bad_request", e.Message); }
        var id = request["id"]?.ToString() ?? "";
        if (request["wait_ms"] is { } ms && !(ms is JsonValue v && v.TryGetValue(out int n) && n >= 0)) return Wire.Error(id, "bad_request", "wait_ms is a whole number of milliseconds");
        var wait = request["wait_ms"]?.GetValue<int>() ?? 50_000;
        switch (request["op"]?.ToString())
        {
            case "ping":
                return Wire.Ok(id, new JsonObject { ["revit"] = year, ["pid"] = Environment.ProcessId, ["engine"] = engine.Build, ["busy_with"] = OpenDialog() });
            case "reload" when EngineSlot.DevMode:
                try { engine.Load(); return Wire.Ok(id, new JsonObject { ["engine"] = engine.Build }); }
                catch (Exception e) { return Wire.Error(id, "internal", (e.InnerException ?? e).Message); }
            case "result":
                return running.TryGetValue(request["job"]?.ToString() ?? "", out var old) ? Await(old, wait) : Wire.Error(id, "not_found", "There is no such job or its answer has already been taken");
            case null:
                return Wire.Error(id, "bad_request", "The op field is not given");
        }
        var job = new Job(id.Length > 0 ? id : Guid.NewGuid().ToString("N"), line);
        running[job.Id] = job;
        runner.Submit(job);
        return Await(job, wait);
    }

    string Await(Job job, int wait)
    {
        if (job.Finished.Wait(wait)) { running.TryRemove(job.Id, out _); return job.Reply; }
        if (!job.TryDrop())
            return job.Finished.IsSet ? Await(job, 0) : Wire.Error(job.Id, "still_running", "Revit is still running this job, ask for the result later");
        running.TryRemove(job.Id, out _);
        var dialog = OpenDialog();
        return Wire.Error(job.Id, "busy", dialog is null ? "Revit is busy and did not take the job. It is canceled, the model was not changed" : $"A '{dialog}' window is open in Revit. The job is canceled, the model was not changed");
    }

    /// <summary>A modal dialog disables the main window; its title tells the agent what Revit is waiting for.</summary>
    string? OpenDialog()
    {
        if (window == IntPtr.Zero || IsWindowEnabled(window)) return null;
        var text = new StringBuilder(256);
        GetWindowText(GetLastActivePopup(window), text, text.Capacity);
        return text.Length > 0 ? text.ToString() : "untitled";
    }

    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
}

static class Wire
{
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Ok(string id, JsonNode result) => new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result }.ToJsonString(Plain);
    public static string Error(string id, string code, string message) =>
        new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString(Plain);
}

static class Log
{
    static readonly object Gate = new();
    static readonly string File = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "archi.log");
    public static void Write(string text)
    {
        try { lock (Gate) System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n"); }
        catch { /* logging must never break Revit */ }
    }
}
