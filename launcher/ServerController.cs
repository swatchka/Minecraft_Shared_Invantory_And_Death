using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace RoomServerManager;

public enum ServerState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Building
}

public sealed class ServerController
{
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex DoneRegex = new(@"Done \([0-9.,]+s\)!", RegexOptions.Compiled);
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    public const string FirewallRuleName = "Minecraft Paper Server (25565)";

    private readonly object _gate = new();
    private Process? _serverProcess;
    private ServerState _state = ServerState.Stopped;

    public string ProjectRoot { get; private set; }
    public ServerState State
    {
        get { lock (_gate) return _state; }
        private set
        {
            lock (_gate)
            {
                if (_state == value) return;
                _state = value;
            }
            StateChanged?.Invoke(value);
        }
    }

    public event Action<string>? LogReceived;
    public event Action<ServerState>? StateChanged;

    public ServerController()
    {
        ProjectRoot = ResolveProjectRoot();
    }

    public static string ResolveProjectRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (IsProjectRoot(dir)) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        const string defaultRoot = @"F:\RoomProject";
        if (IsProjectRoot(defaultRoot)) return defaultRoot;

        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }

    public static bool IsProjectRoot(string path)
    {
        return Directory.Exists(Path.Combine(path, "jdk"))
            && File.Exists(Path.Combine(path, "server", "paper.jar"));
    }

    private static string[] ReadAllLinesShared(string path)
    {
        if (!File.Exists(path)) return Array.Empty<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
            return lines.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public int GetServerPort()
    {
        string propsPath = Path.Combine(ProjectRoot, "server", "server.properties");
        foreach (string rawLine in ReadAllLinesShared(propsPath))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("server-port=", StringComparison.OrdinalIgnoreCase))
            {
                string val = line["server-port=".Length..].Trim();
                if (int.TryParse(val, out int parsed) && parsed is > 0 and <= 65535)
                {
                    return parsed;
                }
            }
        }
        return 25565;
    }

    public string GetLocalConnectAddress() => $"127.0.0.1:{GetServerPort()}";

    public string GetLanIPv4()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string name = ni.Name.ToLowerInvariant();
                if (name.Contains("hamachi") || name.Contains("vmware") || name.Contains("virtual") || name.Contains("vethernet"))
                    continue;

                IPInterfaceProperties ipProps = ni.GetIPProperties();
                if (ipProps.GatewayAddresses.All(g => g.Address.AddressFamily != AddressFamily.InterNetwork))
                    continue;

                foreach (UnicastIPAddressInformation addr in ipProps.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }
        catch
        {
            // Ignore lookup failures
        }
        return "확인 불가";
    }

    public async Task<string?> FetchPublicIpAsync()
    {
        string[] endpoints = { "https://api.ipify.org", "https://ifconfig.me/ip" };
        foreach (string url in endpoints)
        {
            try
            {
                string text = (await SharedHttp.GetStringAsync(url)).Trim();
                if (IPAddress.TryParse(text, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                {
                    return parsed.ToString();
                }
            }
            catch
            {
                // Try next endpoint
            }
        }
        return null;
    }

    public bool EnsureExternalBindInServerProperties()
    {
        string propsPath = Path.Combine(ProjectRoot, "server", "server.properties");
        if (!File.Exists(propsPath)) return false;

        try
        {
            string[] lines = ReadAllLinesShared(propsPath);
            if (lines.Length == 0) return false;

            bool found = false;
            bool modified = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("server-ip=", StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    string val = trimmed["server-ip=".Length..].Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        lines[i] = "server-ip=";
                        modified = true;
                    }
                }
            }

            if (!found)
            {
                var list = lines.ToList();
                list.Add("server-ip=");
                lines = list.ToArray();
                modified = true;
            }

            if (modified)
            {
                File.WriteAllLines(propsPath, lines, new UTF8Encoding(false));
                Emit("[매니저] 외부 접속 허용을 위해 server.properties의 server-ip 설정을 자동으로 비웠습니다.");
            }
            return modified;
        }
        catch (Exception ex)
        {
            Emit($"[경고] server.properties 확인 중 건너뜀: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> IsFirewallRulePresentAsync()
    {
        try
        {
            int port = GetServerPort();
            string ruleName = port == 25565 ? FirewallRuleName : $"Minecraft Paper Server ({port})";
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"{ruleName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> AddFirewallRuleElevatedAsync()
    {
        try
        {
            int port = GetServerPort();
            string ruleName = port == 25565 ? FirewallRuleName : $"Minecraft Paper Server ({port})";
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public bool IsEulaAccepted()
    {
        string eulaPath = Path.Combine(ProjectRoot, "server", "eula.txt");
        return ReadAllLinesShared(eulaPath)
            .Any(line => line.Trim().Equals("eula=true", StringComparison.OrdinalIgnoreCase));
    }

    public void AcceptEula()
    {
        string serverDir = Path.Combine(ProjectRoot, "server");
        Directory.CreateDirectory(serverDir);
        File.WriteAllText(Path.Combine(serverDir, "eula.txt"), "eula=true" + Environment.NewLine, Encoding.ASCII);
    }

    private string? FindJdkTool(string exeName)
    {
        string jdkDir = Path.Combine(ProjectRoot, "jdk");
        if (!Directory.Exists(jdkDir)) return null;
        return Directory.EnumerateFiles(jdkDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
    }

    public Task<bool> StartServerAsync()
    {
        lock (_gate)
        {
            if (_serverProcess != null && !_serverProcess.HasExited)
            {
                Emit("[매니저] 서버가 이미 실행 중입니다.");
                return Task.FromResult(false);
            }
            if (_state == ServerState.Building)
            {
                Emit("[매니저] 플러그인 빌드 중에는 서버를 시작할 수 없습니다.");
                return Task.FromResult(false);
            }
        }

        string? javaExe = FindJdkTool("java.exe");
        string serverDir = Path.Combine(ProjectRoot, "server");
        string paperJar = Path.Combine(serverDir, "paper.jar");

        if (string.IsNullOrEmpty(javaExe) || !File.Exists(javaExe))
        {
            Emit($"[오류] jdk 폴더에서 java.exe를 찾지 못했습니다. (경로: {ProjectRoot})");
            return Task.FromResult(false);
        }
        if (!File.Exists(paperJar))
        {
            Emit($"[오류] paper.jar를 찾지 못했습니다. (경로: {paperJar})");
            return Task.FromResult(false);
        }

        EnsureExternalBindInServerProperties();

        var psi = new ProcessStartInfo
        {
            FileName = javaExe,
            Arguments = "-Xms1G -Xmx2G -Dfile.encoding=UTF-8 -jar paper.jar --nogui",
            WorkingDirectory = serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };

        var proc = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        int serverPort = GetServerPort();
        string localAddr = $"127.0.0.1:{serverPort}";

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            try
            {
                string cleaned = CleanLine(e.Data);
                Emit(cleaned);
                if (State == ServerState.Starting && DoneRegex.IsMatch(cleaned))
                {
                    State = ServerState.Running;
                    Emit($"[매니저] 서버가 외부 접속 가능 상태로 준비되었습니다! (포트 {serverPort} / 본인 접속: {localAddr})");
                }
            }
            catch
            {
                // Never crash on log callback
            }
        };

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            try { Emit(CleanLine(e.Data)); } catch { }
        };

        proc.Exited += (_, _) =>
        {
            try
            {
                int code = 0;
                try { code = proc.ExitCode; } catch { }
                lock (_gate)
                {
                    if (_serverProcess == proc)
                    {
                        _serverProcess = null;
                    }
                }
                proc.Dispose();
                if (State != ServerState.Building)
                {
                    State = ServerState.Stopped;
                }
                Emit($"[매니저] 서버 프로세스가 종료되었습니다. (종료 코드: {code})");
            }
            catch
            {
                // Never crash on exit callback
            }
        };

        try
        {
            Emit($"[매니저] 서버를 시작합니다... ({ProjectRoot})");
            State = ServerState.Starting;
            proc.Start();
            lock (_gate)
            {
                _serverProcess = proc;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            State = ServerState.Stopped;
            proc.Dispose();
            Emit($"[오류] 서버 시작 실패: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    public async Task<bool> StopServerAsync(int timeoutSeconds = 30)
    {
        Process? proc;
        lock (_gate)
        {
            proc = _serverProcess;
        }

        if (proc == null)
        {
            State = ServerState.Stopped;
            return true;
        }

        try
        {
            if (proc.HasExited)
            {
                State = ServerState.Stopped;
                return true;
            }

            State = ServerState.Stopping;
            Emit("[매니저] 서버에 정상 종료(stop) 명령을 전송합니다...");
            await proc.StandardInput.WriteLineAsync("stop");
            await proc.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                Emit($"[경고] {timeoutSeconds}초 동안 서버가 종료되지 않았습니다. 필요 시 '강제 종료'를 사용하세요.");
                return false;
            }
        }
        catch (Exception ex)
        {
            Emit($"[오류] 종료 명령 전송 실패: {ex.Message}");
            return false;
        }
    }

    public void ForceKillServer()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _serverProcess;
        }
        if (proc == null) return;

        try
        {
            if (!proc.HasExited)
            {
                Emit("[경고] 서버 프로세스를 강제 종료합니다.");
                proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            Emit($"[오류] 강제 종료 실패: {ex.Message}");
        }
    }

    public async Task<bool> SendCommandAsync(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;

        Process? proc;
        lock (_gate)
        {
            proc = _serverProcess;
        }

        if (proc == null || proc.HasExited)
        {
            Emit("[매니저] 서버가 실행 중이 아니어서 명령어를 보낼 수 없습니다.");
            return false;
        }

        string trimmed = command.Trim();
        try
        {
            Emit($"> {trimmed}");
            if (trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                State = ServerState.Stopping;
            }
            await proc.StandardInput.WriteLineAsync(trimmed);
            await proc.StandardInput.FlushAsync();
            return true;
        }
        catch (Exception ex)
        {
            Emit($"[오류] 명령어 전송 실패: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> BuildPluginAsync()
    {
        lock (_gate)
        {
            if (_serverProcess != null && !_serverProcess.HasExited)
            {
                Emit("[매니저] 플러그인을 빌드하려면 먼저 서버를 종료해야 합니다.");
                return false;
            }
        }

        string? javacExe = FindJdkTool("javac.exe");
        string? jarExe = javacExe != null ? Path.Combine(Path.GetDirectoryName(javacExe)!, "jar.exe") : null;
        if (string.IsNullOrEmpty(javacExe) || string.IsNullOrEmpty(jarExe) || !File.Exists(jarExe))
        {
            Emit("[오류] jdk 폴더에서 javac.exe / jar.exe를 찾지 못했습니다.");
            return false;
        }

        string libsDir = Path.Combine(ProjectRoot, "server", "libraries");
        var libJars = Directory.Exists(libsDir)
            ? Directory.EnumerateFiles(libsDir, "*.jar", SearchOption.AllDirectories).ToList()
            : new List<string>();

        if (!libJars.Any(p => Path.GetFileName(p).StartsWith("paper-api-", StringComparison.OrdinalIgnoreCase)))
        {
            Emit("[오류] server/libraries에 Paper API JAR가 없습니다. 서버를 한 번 먼저 실행해 주세요.");
            return false;
        }

        string srcDir = Path.Combine(ProjectRoot, "plugin", "src");
        var javaFiles = Directory.Exists(srcDir)
            ? Directory.EnumerateFiles(srcDir, "*.java", SearchOption.AllDirectories).ToList()
            : new List<string>();

        if (javaFiles.Count == 0)
        {
            Emit("[오류] plugin/src 폴더에 컴파일할 .java 파일이 없습니다.");
            return false;
        }

        State = ServerState.Building;
        Emit("[빌드] RoomProject 플러그인 빌드를 시작합니다...");

        try
        {
            string buildDir = Path.Combine(ProjectRoot, "plugin", "build");
            string classesDir = Path.Combine(buildDir, "classes");
            string pluginsDir = Path.Combine(ProjectRoot, "server", "plugins");
            if (Directory.Exists(classesDir)) Directory.Delete(classesDir, true);
            Directory.CreateDirectory(classesDir);
            Directory.CreateDirectory(pluginsDir);

            string classPath = string.Join(";", libJars).Replace('\\', '/');
            string argsFile = Path.Combine(buildDir, "javac.args");

            var argsLines = new List<string>
            {
                "--release",
                "25",
                "-encoding",
                "UTF-8",
                "-classpath",
                $"\"{classPath}\"",
                "-d",
                $"\"{classesDir.Replace('\\', '/')}\""
            };
            foreach (string javaFile in javaFiles)
            {
                argsLines.Add($"\"{javaFile.Replace('\\', '/')}\"");
            }
            await File.WriteAllLinesAsync(argsFile, argsLines, Encoding.UTF8);

            int compileExit = await RunToolAsync(javacExe, $"\"@{argsFile}\"", ProjectRoot);
            if (compileExit != 0)
            {
                Emit($"[빌드 실패] javac 컴파일 오류 (종료 코드: {compileExit})");
                return false;
            }

            string outJar = Path.Combine(pluginsDir, "RoomProject.jar");
            string pluginDir = Path.Combine(ProjectRoot, "plugin");
            int jarExit = await RunToolAsync(
                jarExe,
                $"--create --file \"{outJar}\" -C \"{classesDir}\" . -C \"{pluginDir}\" plugin.yml",
                ProjectRoot);

            if (jarExit != 0)
            {
                Emit($"[빌드 실패] jar 패키징 오류 (종료 코드: {jarExit})");
                return false;
            }

            Emit("[빌드 완료] server/plugins/RoomProject.jar 생성 완료!");
            return true;
        }
        catch (Exception ex)
        {
            Emit($"[빌드 오류] {ex.Message}");
            return false;
        }
        finally
        {
            State = ServerState.Stopped;
        }
    }

    private async Task<int> RunToolAsync(string exePath, string arguments, string workingDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Emit(CleanLine(e.Data)); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Emit(CleanLine(e.Data)); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }

    private static string CleanLine(string input) => AnsiRegex.Replace(input, string.Empty);

    private void Emit(string message) => LogReceived?.Invoke(message);
}
