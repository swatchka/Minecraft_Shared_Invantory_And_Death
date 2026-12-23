using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Windows;

namespace RoomServerManager;

public partial class App : Application
{
    private const string MutexName = "Local\\RoomProject_RoomServerManager_SingleInstance";
    private const string PipeName = "RoomProject_RoomServerManager_IPC";

    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _ipcCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"예상치 못한 오류가 발생했습니다:\n{args.Exception.Message}",
                "Room Server Manager 오류",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        string command = ParseCommand(e.Args);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SendIpcCommand(command);
            Shutdown();
            return;
        }

        _mainWindow = new MainWindow(command);
        MainWindow = _mainWindow;
        _mainWindow.Show();

        _ipcCts = new CancellationTokenSource();
        _ = ListenIpcAsync(_ipcCts.Token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcCts?.Cancel();
        _ipcCts?.Dispose();
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch
        {
            // Ignore if mutex was not owned
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static string ParseCommand(string[] args)
    {
        foreach (string arg in args)
        {
            string normalized = arg.Trim().ToLowerInvariant();
            if (normalized is "--start" or "/start" or "start") return "start";
            if (normalized is "--stop" or "/stop" or "stop") return "stop";
            if (normalized is "--toggle" or "/toggle" or "toggle") return "toggle";
            if (normalized is "--restart" or "/restart" or "restart") return "restart";
            if (normalized is "--build-restart" or "/build-restart" or "build-restart") return "build-restart";
        }
        return "focus";
    }

    private static void SendIpcCommand(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(command);
        }
        catch
        {
            // Existing instance might be closing
        }
    }

    private async Task ListenIpcAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server);
                string? command = await reader.ReadLineAsync(ct);

                if (!string.IsNullOrWhiteSpace(command) && _mainWindow != null)
                {
                    await Dispatcher.InvokeAsync(() => _mainWindow.HandleExternalCommand(command.Trim()));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }
}
