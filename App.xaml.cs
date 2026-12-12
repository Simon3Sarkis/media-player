using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows;

namespace ReelPlayer;

/// <summary>
/// One window per user: launching again (e.g. double-clicking another video in Explorer)
/// hands the files to the window that's already open instead of starting a second player.
/// </summary>
public partial class App : Application
{
    static readonly string InstanceName = $"MediaPlayer-{Environment.UserName}-{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
    Mutex? _instanceMutex;
    CancellationTokenSource? _serverStop;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var files = e.Args.Select(a => { try { return Path.GetFullPath(a); } catch { return a; } }).ToArray();

        _instanceMutex = new Mutex(true, @"Local\" + InstanceName, out bool first);
        if (!first && SendToRunningInstance(files))
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        var window = new MainWindow(files);
        MainWindow = window;
        window.Show();
        _serverStop = new CancellationTokenSource();
        _ = ListenForOtherInstances(window, _serverStop.Token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _serverStop?.Cancel();
        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    static bool SendToRunningInstance(string[] files)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", InstanceName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            Native.AllowSetForegroundWindow(-1); // ASFW_ANY: let the open window come to the front
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", files));
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false; // the other window is closing or stuck: just open a new one
        }
    }

    static async Task ListenForOtherInstances(MainWindow window, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(InstanceName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                var text = await reader.ReadToEndAsync(stop);
                var files = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                window.Dispatcher.Invoke(() => window.OpenFromOtherInstance(files));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }
}
