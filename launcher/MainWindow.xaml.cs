using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RoomServerManager;

public partial class MainWindow : Window
{
    private const int MaxLogLines = 1500;

    private readonly ServerController _controller = new();
    private readonly WorldManager _worldManager;
    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private readonly LinkedList<string> _logBuffer = new();
    private readonly List<string> _commandHistory = new();
    private readonly DispatcherTimer _logFlushTimer;
    private readonly string _startupCommand;

    private int _historyIndex = -1;
    private bool _isBusyWorkflow;
    private bool _allowCloseNow;
    private bool _firewallReady;
    private bool _suppressWorldSelectionEvent;
    private string? _publicAddress;

    public MainWindow(string startupCommand = "focus")
    {
        InitializeComponent();
        _startupCommand = startupCommand;
        _worldManager = new WorldManager(_controller.ProjectRoot);

        LocalAddressText.Text = _controller.GetLocalConnectAddress();
        RefreshNetworkSubtitle("확인 중...");
        RefreshWorldSelector();

        _controller.LogReceived += line => _pendingLogs.Enqueue(line);
        _controller.StateChanged += state => Dispatcher.InvokeAsync(() => UpdateUiState(state));

        _logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _logFlushTimer.Tick += (_, _) => FlushLogs();
        _logFlushTimer.Start();

        UpdateUiState(ServerState.Stopped);
        AppendLocalLog("Room Server Manager(외부 접속 모드)가 준비되었습니다. 서버 시작 시 항상 외부 접속이 허용됩니다.");
        AppendLocalLog($"본인 접속 주소: {_controller.GetLocalConnectAddress()}  |  내부 IP(포트포워딩용): {_controller.GetLanIPv4()}");

        Loaded += MainWindow_Loaded;
    }

    private void RefreshNetworkSubtitle(string firewallStatus)
    {
        RootPathText.Text = $"프로젝트: {_controller.ProjectRoot}  |  내부 IP: {_controller.GetLanIPv4()}  |  방화벽: {firewallStatus}";
    }

    private async Task RefreshExternalInfoAsync()
    {
        LocalAddressText.Text = _controller.GetLocalConnectAddress();
        _firewallReady = await _controller.IsFirewallRulePresentAsync();
        FirewallBtn.Visibility = _firewallReady ? Visibility.Collapsed : Visibility.Visible;
        RefreshNetworkSubtitle(_firewallReady ? $"{_controller.GetServerPort()} 허용됨" : "허용 필요");

        string? publicIp = await _controller.FetchPublicIpAsync();
        int port = _controller.GetServerPort();
        if (!string.IsNullOrEmpty(publicIp))
        {
            _publicAddress = $"{publicIp}:{port}";
            AddressText.Text = _publicAddress;
            AppendLocalLog($"외부(친구용) 접속 주소 확인 완료: {_publicAddress}");
        }
        else
        {
            _publicAddress = null;
            AddressText.Text = "조회 실패";
            AppendLocalLog("공인 IP를 자동 조회하지 못했습니다. (오프라인이거나 네트워크 지연)");
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _ = RefreshExternalInfoAsync();

        if (!string.Equals(_startupCommand, "focus", StringComparison.OrdinalIgnoreCase))
        {
            HandleExternalCommand(_startupCommand);
        }
    }

    public void HandleExternalCommand(string command)
    {
        BringToFront();

        switch (command.ToLowerInvariant())
        {
            case "start":
                _ = StartFlowAsync();
                break;
            case "stop":
                _ = StopFlowAsync();
                break;
            case "restart":
                _ = RestartFlowAsync();
                break;
            case "build-restart":
                _ = BuildAndStartFlowAsync();
                break;
            case "toggle":
                if (_controller.State == ServerState.Stopped)
                    _ = StartFlowAsync();
                else if (_controller.State is ServerState.Starting or ServerState.Running)
                    _ = StopFlowAsync();
                break;
        }
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void FlushLogs()
    {
        if (_pendingLogs.IsEmpty) return;

        bool wasAtBottom = ConsoleBox.VerticalOffset + ConsoleBox.ViewportHeight >= ConsoleBox.ExtentHeight - 24;
        bool changed = false;

        while (_pendingLogs.TryDequeue(out string? line))
        {
            _logBuffer.AddLast(line);
            while (_logBuffer.Count > MaxLogLines)
            {
                _logBuffer.RemoveFirst();
            }
            changed = true;
        }

        if (!changed) return;

        var sb = new StringBuilder(_logBuffer.Count * 64);
        foreach (string line in _logBuffer)
        {
            sb.AppendLine(line);
        }
        ConsoleBox.Text = sb.ToString();

        if (wasAtBottom)
        {
            ConsoleBox.ScrollToEnd();
        }
    }

    private void AppendLocalLog(string message)
    {
        _pendingLogs.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    private void RefreshWorldSelector()
    {
        _suppressWorldSelectionEvent = true;
        try
        {
            List<WorldInfo> worlds = _worldManager.ListWorlds();
            WorldSelectorBox.ItemsSource = worlds;
            WorldSelectorBox.DisplayMemberPath = "Name";
            WorldInfo? active = worlds.FirstOrDefault(w => w.IsActive) ?? worlds.FirstOrDefault();
            WorldSelectorBox.SelectedItem = active;
            WorldSummaryText.Text = active != null ? active.SummaryText : "";
        }
        finally
        {
            _suppressWorldSelectionEvent = false;
        }
    }

    private void WorldSelectorBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWorldSelectionEvent) return;
        if (_controller.State != ServerState.Stopped) return;
        if (WorldSelectorBox.SelectedItem is not WorldInfo selected) return;

        try
        {
            _worldManager.SelectWorld(selected.Name);
            AppendLocalLog($"활성 맵을 '{selected.Name}'(으)로 전환했습니다. ({selected.SummaryText})");
            RefreshWorldSelector();
        }
        catch (Exception ex)
        {
            AppendLocalLog($"맵 전환 실패: {ex.Message}");
            RefreshWorldSelector();
        }
    }

    private void OpenWorldManagerBtn_Click(object sender, RoutedEventArgs e)
    {
        bool running = _controller.State != ServerState.Stopped;
        var win = new WorldManagerWindow(_worldManager, running, AppendLocalLog)
        {
            Owner = this
        };
        win.ShowDialog();
        RefreshWorldSelector();
    }

    private void UpdateUiState(ServerState state)
    {
        bool canChangeWorld = state == ServerState.Stopped && !_isBusyWorkflow;
        WorldSelectorBox.IsEnabled = canChangeWorld;
        WorldSelectorBox.ToolTip = canChangeWorld ? "서버를 열 맵을 선택합니다." : "서버가 실행 중일 때는 맵을 변경할 수 없습니다.";

        switch (state)
        {
            case ServerState.Stopped:
                RefreshWorldSelector();
                StatusText.Text = "꺼짐";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(38, 49, 69));
                StartBtn.IsEnabled = !_isBusyWorkflow;
                StopBtn.IsEnabled = false;
                RestartBtn.IsEnabled = false;
                BuildRestartBtn.IsEnabled = !_isBusyWorkflow;
                BuildRestartBtn.Content = "⚙  플러그인 빌드 후 시작";
                ForceKillBtn.Visibility = Visibility.Collapsed;
                CommandInput.IsEnabled = false;
                SendCmdBtn.IsEnabled = false;
                Title = "Room Server Manager — 꺼짐";
                break;

            case ServerState.Starting:
                StatusText.Text = "시작 중...";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(250, 204, 21));
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(66, 54, 22));
                StartBtn.IsEnabled = false;
                StopBtn.IsEnabled = true;
                RestartBtn.IsEnabled = false;
                BuildRestartBtn.IsEnabled = false;
                ForceKillBtn.Visibility = Visibility.Collapsed;
                CommandInput.IsEnabled = true;
                SendCmdBtn.IsEnabled = true;
                Title = "Room Server Manager — 시작 중";
                break;

            case ServerState.Running:
                StatusText.Text = "실행 중";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(20, 62, 42));
                StartBtn.IsEnabled = false;
                StopBtn.IsEnabled = !_isBusyWorkflow;
                RestartBtn.IsEnabled = !_isBusyWorkflow;
                BuildRestartBtn.IsEnabled = !_isBusyWorkflow;
                BuildRestartBtn.Content = "⚙  빌드 후 재시작";
                ForceKillBtn.Visibility = Visibility.Collapsed;
                CommandInput.IsEnabled = true;
                SendCmdBtn.IsEnabled = true;
                Title = "Room Server Manager — 실행 중";
                break;

            case ServerState.Stopping:
                StatusText.Text = "종료 중...";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(251, 146, 60));
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(74, 41, 20));
                StartBtn.IsEnabled = false;
                StopBtn.IsEnabled = false;
                RestartBtn.IsEnabled = false;
                BuildRestartBtn.IsEnabled = false;
                ForceKillBtn.Visibility = Visibility.Visible;
                CommandInput.IsEnabled = false;
                SendCmdBtn.IsEnabled = false;
                Title = "Room Server Manager — 종료 중";
                break;

            case ServerState.Building:
                StatusText.Text = "플러그인 빌드 중...";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(96, 165, 250));
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(23, 47, 84));
                StartBtn.IsEnabled = false;
                StopBtn.IsEnabled = false;
                RestartBtn.IsEnabled = false;
                BuildRestartBtn.IsEnabled = false;
                ForceKillBtn.Visibility = Visibility.Collapsed;
                CommandInput.IsEnabled = false;
                SendCmdBtn.IsEnabled = false;
                Title = "Room Server Manager — 빌드 중";
                break;
        }
    }

    private bool EnsureEulaAccepted()
    {
        if (_controller.IsEulaAccepted()) return true;

        var result = MessageBox.Show(
            this,
            "Minecraft EULA(https://aka.ms/MinecraftEULA)에 동의해야 서버를 시작할 수 있습니다.\n지금 동의하고 서버를 시작할까요?",
            "Minecraft EULA 동의",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return false;

        _controller.AcceptEula();
        AppendLocalLog("Minecraft EULA 동의가 저장되었습니다.");
        return true;
    }

    private async Task StartFlowAsync()
    {
        if (_isBusyWorkflow || _controller.State != ServerState.Stopped) return;
        if (!EnsureEulaAccepted()) return;

        if (!_firewallReady)
        {
            AppendLocalLog("[안내] Windows 방화벽 25565 규칙이 아직 없습니다. 외부 접속이 막히면 상단 '방화벽 25565 열기' 버튼을 눌러주세요.");
        }
        await _controller.StartServerAsync();
    }

    private async Task StopFlowAsync()
    {
        if (_controller.State is not (ServerState.Starting or ServerState.Running)) return;
        await _controller.StopServerAsync();
    }

    private async Task RestartFlowAsync()
    {
        if (_isBusyWorkflow) return;
        _isBusyWorkflow = true;
        UpdateUiState(_controller.State);

        try
        {
            if (_controller.State is ServerState.Starting or ServerState.Running)
            {
                bool stopped = await _controller.StopServerAsync();
                if (!stopped) return;
            }
            if (!EnsureEulaAccepted()) return;
            await _controller.StartServerAsync();
        }
        finally
        {
            _isBusyWorkflow = false;
            UpdateUiState(_controller.State);
        }
    }

    private async Task BuildAndStartFlowAsync()
    {
        if (_isBusyWorkflow) return;
        _isBusyWorkflow = true;
        UpdateUiState(_controller.State);

        try
        {
            if (_controller.State is ServerState.Starting or ServerState.Running)
            {
                bool stopped = await _controller.StopServerAsync();
                if (!stopped) return;
            }

            bool built = await _controller.BuildPluginAsync();
            if (!built) return;

            if (!EnsureEulaAccepted()) return;
            await _controller.StartServerAsync();
        }
        finally
        {
            _isBusyWorkflow = false;
            UpdateUiState(_controller.State);
        }
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e) => _ = StartFlowAsync();
    private void StopBtn_Click(object sender, RoutedEventArgs e) => _ = StopFlowAsync();
    private void RestartBtn_Click(object sender, RoutedEventArgs e) => _ = RestartFlowAsync();
    private void BuildRestartBtn_Click(object sender, RoutedEventArgs e) => _ = BuildAndStartFlowAsync();
    private void ForceKillBtn_Click(object sender, RoutedEventArgs e) => _controller.ForceKillServer();

    private void CopyLocalBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string local = _controller.GetLocalConnectAddress();
            Clipboard.SetText(local);
            AppendLocalLog($"내 접속 주소 '{local}'를 클립보드에 복사했습니다.");
        }
        catch (Exception ex)
        {
            AppendLocalLog($"클립보드 복사 실패: {ex.Message}");
        }
    }

    private void CopyAddressBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_publicAddress))
        {
            AppendLocalLog("아직 외부 공인 IP를 확인하지 못했습니다.");
            return;
        }
        try
        {
            Clipboard.SetText(_publicAddress);
            AppendLocalLog($"친구 접속 주소 '{_publicAddress}'를 클립보드에 복사했습니다.");
        }
        catch (Exception ex)
        {
            AppendLocalLog($"클립보드 복사 실패: {ex.Message}");
        }
    }

    private async void FirewallBtn_Click(object sender, RoutedEventArgs e)
    {
        FirewallBtn.IsEnabled = false;
        try
        {
            AppendLocalLog("Windows 방화벽 포트 허용을 요청합니다. 관리자 권한 창에서 '예'를 눌러주세요...");
            bool ok = await _controller.AddFirewallRuleElevatedAsync();
            if (ok)
            {
                _firewallReady = true;
                FirewallBtn.Visibility = Visibility.Collapsed;
                RefreshNetworkSubtitle($"{_controller.GetServerPort()} 허용됨");
                AppendLocalLog($"Windows 방화벽 TCP {_controller.GetServerPort()} 포트가 허용되었습니다!");
            }
            else
            {
                AppendLocalLog("방화벽 규칙 추가가 취소되었거나 실패했습니다.");
            }
        }
        finally
        {
            FirewallBtn.IsEnabled = true;
        }
    }

    private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
    {
        while (_pendingLogs.TryDequeue(out _)) { }
        _logBuffer.Clear();
        ConsoleBox.Clear();
    }

    private void DesktopShortcutBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                AppendLocalLog("실행 파일 경로를 확인하지 못했습니다.");
                return;
            }

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string shortcutPath = Path.Combine(desktop, "Room Server Manager.lnk");

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                AppendLocalLog("Windows 바로가기 생성기(WScript.Shell)를 불러오지 못했습니다.");
                return;
            }

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = exePath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(exePath);
            shortcut.IconLocation = $"{exePath},0";
            shortcut.Description = "Room Project 마인크래프트 서버 매니저";
            shortcut.Save();

            AppendLocalLog($"바탕화면에 바로가기를 만들었습니다: {shortcutPath}");
            MessageBox.Show(this, $"바탕화면에 'Room Server Manager' 바로가기를 만들었습니다!\n\n스트림덱 '열기' 액션에는 아래 실행 파일을 지정하세요:\n{exePath}", "바로가기 생성 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLocalLog($"바로가기 생성 실패: {ex.Message}");
            MessageBox.Show(this, $"바로가기 생성에 실패했습니다.\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SendCmdBtn_Click(object sender, RoutedEventArgs e)
    {
        await SubmitCommandAsync();
    }

    private async void CommandInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SubmitCommandAsync();
        }
        else if (e.Key == Key.Up)
        {
            if (_commandHistory.Count == 0) return;
            e.Handled = true;
            if (_historyIndex < 0) _historyIndex = _commandHistory.Count - 1;
            else if (_historyIndex > 0) _historyIndex--;
            CommandInput.Text = _commandHistory[_historyIndex];
            CommandInput.CaretIndex = CommandInput.Text.Length;
        }
        else if (e.Key == Key.Down)
        {
            if (_commandHistory.Count == 0 || _historyIndex < 0) return;
            e.Handled = true;
            if (_historyIndex < _commandHistory.Count - 1)
            {
                _historyIndex++;
                CommandInput.Text = _commandHistory[_historyIndex];
                CommandInput.CaretIndex = CommandInput.Text.Length;
            }
            else
            {
                _historyIndex = -1;
                CommandInput.Clear();
            }
        }
    }

    private async Task SubmitCommandAsync()
    {
        string text = CommandInput.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;

        CommandInput.Clear();
        if (_commandHistory.Count == 0 || _commandHistory[^1] != text)
        {
            _commandHistory.Add(text);
        }
        _historyIndex = -1;

        await _controller.SendCommandAsync(text);
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowCloseNow) return;

        if (_controller.State == ServerState.Building)
        {
            e.Cancel = true;
            MessageBox.Show(this, "플러그인 빌드가 끝난 뒤 닫아주세요.", "빌드 진행 중", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_controller.State is ServerState.Starting or ServerState.Running or ServerState.Stopping)
        {
            e.Cancel = true;
            var answer = MessageBox.Show(
                this,
                "마인크래프트 서버가 아직 실행 중입니다.\n월드를 안전하게 저장(stop)한 뒤 프로그램을 종료할까요?",
                "서버 종료 확인",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes) return;

            bool stopped = await _controller.StopServerAsync(25);
            if (!stopped)
            {
                var forceAnswer = MessageBox.Show(
                    this,
                    "서버가 제시간에 종료되지 않았습니다. 강제 종료하고 창을 닫을까요?",
                    "강제 종료 확인",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Error);
                if (forceAnswer != MessageBoxResult.Yes) return;
                _controller.ForceKillServer();
            }

            _allowCloseNow = true;
            Close();
        }
    }
}
