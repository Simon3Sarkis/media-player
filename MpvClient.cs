using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace ReelPlayer;

/// <summary>
/// Runs mpv.exe embedded in a window (--wid) and talks to it over mpv's JSON IPC named pipe.
/// Events are raised on a background thread.
/// </summary>
public sealed class MpvClient : IDisposable
{
    readonly string _pipeName = "reel-" + Guid.NewGuid().ToString("N");
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    readonly SemaphoreSlim _writeLock = new(1, 1);
    Process? _process;
    IntPtr _job;
    NamedPipeClientStream? _pipe;
    StreamWriter? _writer;
    long _nextRequestId;
    int _nextObserveId;
    bool _disposed;

    /// <summary>(property name, new value). The value's ValueKind is Undefined when the property is unavailable.</summary>
    public event Action<string, JsonElement>? PropertyChanged;

    /// <summary>(event name, whole event object) for every mpv event other than property-change.</summary>
    public event Action<string, JsonElement>? EventReceived;

    public event Action? Exited;

    public static string? FindMpv()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe"),
            Path.Combine(AppContext.BaseDirectory, "mpv.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(dir.Trim().Trim('"'), "mpv.exe")); }
            catch (ArgumentException) { }
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(programFiles, "MPV Player", "mpv.exe"));
        candidates.Add(Path.Combine(programFiles, "mpv", "mpv.exe"));
        candidates.Add(Path.Combine(localAppData, "Programs", "mpv", "mpv.exe"));
        try
        {
            var wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPackages))
                foreach (var pkg in Directory.GetDirectories(wingetPackages, "shinchiro.mpv*"))
                    candidates.AddRange(Directory.GetFiles(pkg, "mpv.exe", SearchOption.AllDirectories));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task StartAsync(string mpvPath, IntPtr wid, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(mpvPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(mpvPath)!,
        };
        if (wid != IntPtr.Zero) psi.ArgumentList.Add($"--wid={wid.ToInt64()}"); // none: a hidden helper (e.g. --vo=null)
        psi.ArgumentList.Add($@"--input-ipc-server=\\.\pipe\{_pipeName}");
        foreach (var a in args) psi.ArgumentList.Add(a);

        _process = Process.Start(psi) ?? throw new InvalidOperationException("mpv did not start.");
        _job = Native.CreateKillOnCloseJob(_process.Handle);
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => Exited?.Invoke();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(250);
                _pipe = pipe;
                break;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                pipe.Dispose();
            }
            if (_process.HasExited)
                throw new InvalidOperationException($"mpv exited during startup (exit code {_process.ExitCode}).");
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out connecting to mpv.");
            await Task.Delay(50);
        }

        _writer = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _ = Task.Run(ReadLoop);
    }

    async Task ReadLoop()
    {
        try
        {
            using var reader = new StreamReader(_pipe!, new UTF8Encoding(false));
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (root.TryGetProperty("event", out var ev))
                {
                    var name = ev.GetString() ?? "";
                    if (name == "property-change")
                    {
                        var prop = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var data = root.TryGetProperty("data", out var d) ? d : default;
                        PropertyChanged?.Invoke(prop, data);
                    }
                    else
                    {
                        EventReceived?.Invoke(name, root);
                    }
                }
                else if (root.TryGetProperty("request_id", out var rid) && rid.ValueKind == JsonValueKind.Number
                         && _pending.TryRemove(rid.GetInt64(), out var tcs))
                {
                    tcs.TrySetResult(root);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            foreach (var kv in _pending)
                kv.Value.TrySetCanceled();
        }
    }

    /// <summary>Sends a command and returns its "data", or null on error or timeout.</summary>
    public async Task<JsonElement?> CommandAsync(params object?[] args)
    {
        if (_writer == null || _disposed) return null;
        var id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["command"] = args, ["request_id"] = id });

        await _writeLock.WaitAsync();
        try
        {
            await _writer.WriteLineAsync(json);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _pending.TryRemove(id, out _);
            return null;
        }
        finally
        {
            _writeLock.Release();
        }

        if (await Task.WhenAny(tcs.Task, Task.Delay(5000)) != tcs.Task)
        {
            _pending.TryRemove(id, out _);
            return null;
        }
        if (!tcs.Task.IsCompletedSuccessfully) return null;
        var reply = tcs.Task.Result;
        if (reply.TryGetProperty("error", out var err) && err.GetString() != "success") return null;
        return reply.TryGetProperty("data", out var data) ? data : default(JsonElement);
    }

    public void Command(params object?[] args) => _ = CommandAsync(args);

    public void Set(string property, object value) => Command("set_property", property, value);

    public void Observe(string property) =>
        Command("observe_property", Interlocked.Increment(ref _nextObserveId), property);

    public async Task QuitAsync(bool saveWatchLater)
    {
        if (_process == null || _process.HasExited) return;
        Command(saveWatchLater ? "quit-watch-later" : "quit");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await _process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { _process.Kill(); } catch (InvalidOperationException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pipe?.Dispose(); } catch (IOException) { }
        if (_process is { HasExited: false })
        {
            try { _process.Kill(); } catch (InvalidOperationException) { }
        }
        _process?.Dispose();
        if (_job != IntPtr.Zero) Native.CloseHandle(_job);
        _job = IntPtr.Zero;
    }
}
