using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MinecraftSessionTool;

/// <summary>A running Minecraft process the agent can be loaded into.</summary>
internal sealed record GameProcess(string Pid, string Label, string? Version)
{
    public override string ToString() => $"{Label} · PID {Pid}";
}

internal sealed record InjectResult(bool Ok, string Log);
internal sealed record ProxyGameClient(int ProcessId, DateTime StartedAtUtc, string Launcher, string Label)
{
    internal (int ProcessId, DateTime StartedAtUtc) Identity => (ProcessId, StartedAtUtc);
    public override string ToString() => $"{Label} · {Launcher} · PID {ProcessId}";
}

/// <summary>
/// Bridges the desktop app to the Java session agent: finds a usable JDK and the running game,
/// then loads <c>mc-session-agent.jar</c> into the game to swap the logged-in account. No mod
/// loader and no game restart — the next server login uses the chosen account.
/// </summary>
internal static class GameInjector
{
    private static readonly string AgentJar = Path.Combine(AppContext.BaseDirectory, "mc-session-agent.jar");
    private const string SessionAgentResource = "MinecraftAccountManager.mc-session-agent.jar";
    private const string ProxyAgentResource = "MinecraftAccountManager.mc-proxy-agent.jar";

    /// <summary>Main classes Minecraft launches through, across vanilla, Fabric, Forge and Quilt.</summary>
    private static readonly string[] GameMarkers =
    {
        "net.minecraft.client.main.Main",
        "net.fabricmc.loader.impl.launch.knot.KnotClient",
        "org.quiltmc.loader.impl.launch.knot.KnotClient",
        "cpw.mods.bootstraplauncher.BootstrapLauncher",
        "net.minecraftforge",
        // Prism Launcher, PolyMC and MultiMC start the game through their own entry point and pass
        // the real main class over stdin, so jps never shows a Minecraft class for them.
        "org.prismlauncher.EntryPoint",
        "org.polymc.EntryPoint",
        "org.multimc.EntryPoint",
        "minecraft",
    };

    internal static bool AgentAvailable => typeof(GameInjector).Assembly.GetManifestResourceInfo(SessionAgentResource) != null || File.Exists(AgentJar);
    internal static bool ProxyAgentAvailable => typeof(GameInjector).Assembly.GetManifestResourceInfo(ProxyAgentResource) != null;

    internal static async Task<IReadOnlyList<ProxyGameClient>> FindProxyClientsAsync(string jdkBin, CancellationToken token)
    {
        string jps = Path.Combine(jdkBin, JpsExe);
        var listTask = RunAsync(jps, ["-l", "-m"], token);
        var vmTask = RunAsync(jps, ["-v"], token);
        await Task.WhenAll(listTask, vmTask);
        var (exit, output, _) = listTask.Result;
        if (exit != 0) throw new IOException("JDK không liệt kê được tiến trình Java.");
        var vmArgs = ParseJps(vmTask.Result.StdOut);
        var clients = new List<ProxyGameClient>();
        foreach (var (pid, args) in ParseJps(output))
        {
            string? launcher = args.Split(' ', 2)[0] switch
            {
                "net.minecraft.client.main.Main" or "net.minecraft.client.main.MainKt" => "Java",
                "org.prismlauncher.EntryPoint" => "Prism",
                "net.fabricmc.loader.impl.launch.knot.KnotClient" => "Fabric",
                _ => null
            };
            if (launcher == null || !int.TryParse(pid, out int id)) continue;
            try
            {
                using var process = Process.GetProcessById(id);
                string? instanceDirectory = InstanceDirectory(vmArgs.GetValueOrDefault(pid, ""));
                string? version = GameVersion(args, instanceDirectory);
                string? instance = instanceDirectory == null ? null : Path.GetFileName(instanceDirectory);
                clients.Add(new ProxyGameClient(id, process.StartTime.ToUniversalTime(), launcher,
                    ProxyClientLabel(ReadWindowTitle(process), version, instance)));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The game closed or is not accessible to this desktop user.
            }
        }
        return clients.OrderBy(client => client.ProcessId).ToArray();
    }

    internal static async Task<InjectResult> SetClientProxyAsync(string jdkBin, ProxyGameClient client, WebProxy? proxy,
        CancellationToken token)
    {
        if (proxy != null && proxy.Address?.Scheme != "socks5")
            return new(false, "Client Minecraft hiện chỉ hỗ trợ SOCKS5.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(14));
        var ct = timeout.Token;
        var current = await FindProxyClientsAsync(jdkBin, ct);
        if (!current.Any(running => running.Identity == client.Identity))
            return new(false, "Client đã đóng hoặc đổi tiến trình. Hãy quét lại.");
        using var agent = typeof(GameInjector).Assembly.GetManifestResourceStream(ProxyAgentResource)
            ?? throw new IOException("Bản app này thiếu agent định tuyến.");
        using var buffer = new MemoryStream();
        await agent.CopyToAsync(buffer, ct);
        byte[] data = buffer.ToArray();
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        string agentFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MinecraftAccountManager", "agent");
        Directory.CreateDirectory(agentFolder);
        string jar = Path.Combine(agentFolder, $"mc-proxy-agent-{hash}.jar");
        var temporary = Directory.CreateTempSubdirectory("mam-game-proxy-");
        string request = Path.Combine(temporary.FullName, "request");
        string stagedJar = Path.Combine(agentFolder, $"proxy-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!File.Exists(jar) || !System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(jar, ct))
                .SequenceEqual(Convert.FromHexString(hash)))
            {
                await File.WriteAllBytesAsync(stagedJar, data, ct);
                File.Move(stagedJar, jar, overwrite: true);
            }
            static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
            long expires = DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds();
            var fields = new List<string> { $"expires={expires}", proxy == null ? "action=clear" : "action=set" };
            if (proxy?.Address is { } address)
            {
                var credential = proxy.Credentials as NetworkCredential;
                fields.Add($"host={Encode(address.IdnHost.Trim('[', ']'))}");
                fields.Add($"port={address.Port}");
                fields.Add($"user={Encode(credential?.UserName ?? "")}");
                fields.Add($"password={Encode(credential?.Password ?? "")}");
            }
            await File.WriteAllLinesAsync(request, fields, ct);
            var (exit, stdout, _) = await RunAsync(Path.Combine(jdkBin, JavaExe),
                ["-jar", jar, client.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), request], ct);
            var result = request + ".result";
            string report = File.Exists(result) ? await File.ReadAllTextAsync(result, ct) : stdout;
            bool ok = exit == 0 && report.Split('\n').FirstOrDefault()?.Trim() == "ok=true";
            string detail = StripOkLine(report);
            return new(ok, detail.Length > 0 ? detail : "Client không trả kết quả. Kiểm tra JDK và quyền tải agent.");
        }
        finally
        {
            TryDelete(stagedJar);
            TryDelete(request);
            TryDelete(request + ".result");
            try { temporary.Delete(); } catch (IOException) { }
        }
    }

    /// <summary>
    /// True when a Minecraft access token (a JWT) is still valid for at least <paramref name="margin"/>,
    /// read from its own <c>exp</c> claim. Tokens that cannot be read count as expired.
    /// </summary>
    internal static bool TokenStillValid(string? token, TimeSpan margin) =>
        TokenExpiry(token) is { } exp && exp > DateTimeOffset.UtcNow + margin;

    /// <summary>When a Minecraft access token (a JWT) expires, from its own <c>exp</c> claim; null if unreadable.</summary>
    internal static DateTimeOffset? TokenExpiry(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var parts = token.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!doc.RootElement.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out long seconds)) return null;
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch { return null; }
    }

    /// <summary>Locate a JDK (not a bare JRE) that ships <c>jps</c> and the attach tooling.</summary>
    internal static string? FindJdkBin()
    {
        foreach (var dir in JdkCandidates())
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var bin = Path.Combine(dir, "bin");
            if (File.Exists(Path.Combine(bin, JavaExe)) && File.Exists(Path.Combine(bin, JpsExe)))
                return bin;
        }
        return null;
    }

    private static string JavaExe => OperatingSystem.IsWindows() ? "java.exe" : "java";
    private static string JpsExe => OperatingSystem.IsWindows() ? "jps.exe" : "jps";

    private static IEnumerable<string> JdkCandidates()
    {
        if (Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } home) yield return home;

        // A JDK on PATH: java resolves to <jdk>/bin/java, so its parent is the JDK home.
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (File.Exists(Path.Combine(path, JavaExe)) && File.Exists(Path.Combine(path, JpsExe)))
                yield return Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar)) ?? path;
        }

        foreach (var root in InstallRoots())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root); } catch { continue; }
            foreach (var child in children) yield return child;
        }
    }

    private static IEnumerable<string> InstallRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var pf in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(pf)) continue;
                yield return Path.Combine(pf, "Eclipse Adoptium");
                yield return Path.Combine(pf, "Java");
                yield return Path.Combine(pf, "Microsoft");
                yield return Path.Combine(pf, "Zulu");
                yield return Path.Combine(pf, "BellSoft");
                yield return Path.Combine(pf, "Amazon Corretto");
            }
        }
        else
        {
            yield return "/usr/lib/jvm";
            yield return "/usr/java";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sdkman/candidates/java");
        }
    }

    /// <summary>The game window title set after a swap uses this after the account name.</summary>
    internal const string WindowTitleSuffix = " - Minecraft Account Manager by gelbau";
    private const string WindowProxyLabel = " | Proxy: ";

    /// <summary>List running Minecraft processes by asking the JDK's own <c>jps</c>.</summary>
    internal static async Task<List<GameProcess>> FindGamesAsync(string jdkBin, CancellationToken token)
    {
        string jps = Path.Combine(jdkBin, JpsExe);
        // Main class + program args decide what is a game; JVM args (asked separately so they can't
        // cause false matches) tell which launcher instance it is.
        var listTask = RunAsync(jps, new[] { "-l", "-m" }, token);
        var vmTask = RunAsync(jps, new[] { "-v" }, token);
        await Task.WhenAll(listTask, vmTask);
        var (exit, output, _) = listTask.Result;
        var games = new List<GameProcess>();
        if (exit != 0) return games;
        var vmArgs = ParseJps(vmTask.Result.StdOut);
        foreach (var (pid, rest) in ParseJps(output))
        {
            if (rest.Contains("mam.agent.SessionInjector") || rest.Contains("sun.tools.jps")) continue;
            if (!GameMarkers.Any(m => rest.Contains(m, StringComparison.OrdinalIgnoreCase))) continue;
            games.Add(DescribeGame(pid, rest, vmArgs.GetValueOrDefault(pid, "")));
        }
        return games.OrderBy(g => int.Parse(g.Pid)).ToList(); // stable order: the list doesn't jump after a swap
    }

    private static Dictionary<string, string> ParseJps(string output)
    {
        var map = new Dictionary<string, string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            int sp = line.IndexOf(' ');
            string pid = sp < 0 ? line : line.Substring(0, sp);
            if (pid.Length == 0 || !pid.All(char.IsDigit)) continue;
            map[pid] = sp < 0 ? "" : line.Substring(sp + 1);
        }
        return map;
    }

    /// <summary>
    /// "Minecraft 1.21.11", or "&lt;account&gt; 1.21.11" once this app has put an account in that game
    /// (read back from the window title it sets), so several open games are easy to tell apart.
    /// </summary>
    private static GameProcess DescribeGame(string pid, string args, string vmArgs)
    {
        string? version = GameVersion(args, InstanceDirectory(vmArgs));
        return new GameProcess(pid, GameLabel(AccountFromWindowTitle(WindowTitle(pid)), version), version);
    }

    private static string? GameVersion(string args, string? instanceDirectory)
    {
        string? version = null;
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length - 1; i++)
            if (words[i] == "--version") version = words[i + 1];

        // Prism Launcher, PolyMC and MultiMC pass the version over stdin; read it from the instance,
        // whose natives folder is on the JVM's library path.
        return version ?? (instanceDirectory != null ? ReadInstanceVersion(instanceDirectory) : null);
    }

    private static string? InstanceDirectory(string vmArgs)
    {
        var match = System.Text.RegularExpressions.Regex.Match(vmArgs, @"-Djava\.library\.path=(.+?)[/\\]natives(?=\s|$|[;:])");
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static string GameLabel(string? account, string? version) =>
        (account ?? "Minecraft") + (version != null ? " " + version : "");

    private static string? ReadInstanceVersion(string dir)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "mmc-pack.json")));
            foreach (var c in doc.RootElement.GetProperty("components").EnumerateArray())
                if (c.TryGetProperty("uid", out var u) && u.GetString() == "net.minecraft" && c.TryGetProperty("version", out var v))
                    return v.GetString();
        }
        catch { }
        return null;
    }

    private static string WindowTitle(string pid)
    {
        try
        {
            using var p = Process.GetProcessById(int.Parse(pid));
            return ReadWindowTitle(p);
        }
        catch { return ""; }
    }

    private static string ReadWindowTitle(Process process) => OperatingSystem.IsWindows() ? process.MainWindowTitle.Trim() : "";

    private static string? AccountFromWindowTitle(string title)
    {
        int proxyLabel = title.IndexOf(WindowTitleSuffix + WindowProxyLabel, StringComparison.Ordinal);
        if (proxyLabel >= 0) return title[..proxyLabel];
        return title.EndsWith(WindowTitleSuffix, StringComparison.Ordinal) ? title[..^WindowTitleSuffix.Length] : null;
    }

    internal static string ProxyClientLabel(string title, string? version, string? instance)
    {
        if (AccountFromWindowTitle(title) is { } account) return GameLabel(account, version);
        int proxyLabel = title.LastIndexOf(WindowProxyLabel, StringComparison.Ordinal);
        if (proxyLabel >= 0) title = title[..proxyLabel];
        if (string.IsNullOrWhiteSpace(title) || title == GameLabel(null, version))
            return string.IsNullOrWhiteSpace(instance) || instance == version ? GameLabel(null, version) : instance;
        return title;
    }

    /// <summary>Load the agent into the chosen game and swap its session to the given account.</summary>
    internal static async Task<InjectResult> InjectAsync(string jdkBin, string pid, string name, string uuid, string token,
        string? windowTitle, byte[]? windowIcon, CancellationToken cancel)
    {
        if (!AgentAvailable) return new InjectResult(false, "Thiếu file agent (mc-session-agent.jar) trong thư mục cài đặt.");

        // The token stays in a short-lived file instead of the command line, where other users could read it.
        string request = Path.Combine(Path.GetTempPath(), "mam-inject-" + Guid.NewGuid().ToString("N") + ".txt");
        string result = request + ".result";
        string icon = request + ".icon";
        try
        {
            var text = new StringBuilder($"name={name}\nuuid={uuid}\ntoken={token}\n");
            if (!string.IsNullOrWhiteSpace(windowTitle))
                text.Append("title=").Append(windowTitle.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
            if (windowIcon is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(icon, windowIcon, cancel);
                text.Append("icon=").Append(icon).Append('\n');
            }
            await File.WriteAllTextAsync(request, text.ToString(), new UTF8Encoding(false), cancel);
            string agentJar = await StageAgentJarAsync(cancel);
            var (exit, stdout, stderr) = await RunAsync(Path.Combine(jdkBin, JavaExe),
                new[] { "-cp", agentJar, "mam.agent.SessionInjector", pid, request }, cancel);

            // The agent writes the real outcome to the result file as UTF-8; the console may mangle it.
            string report = File.Exists(result) ? await File.ReadAllTextAsync(result, cancel) : stdout;
            bool ok = exit == 0 && report.Contains("ok=true");
            string log = StripOkLine(report);
            if (log.Length == 0) log = stderr.Trim();
            if (!ok && log.Contains("EnableDynamicAgentLoading"))
                log += "\nBản Java của game không cho nạp agent. Hãy thêm -XX:+EnableDynamicAgentLoading vào tham số JVM của game.";
            return new InjectResult(ok, log.Trim());
        }
        finally
        {
            TryDelete(request);
            TryDelete(result);
            TryDelete(icon);
        }
    }

    /// <summary>
    /// A game keeps the agent jar it loaded open until it exits, so loading the one in the install
    /// folder would make every app update ask to close the games. Load a copy instead, kept in the
    /// user's app data and named by its content hash: the same agent reuses one copy, a new agent
    /// gets a new file, and the install folder is never locked. Unused old copies are removed.
    /// </summary>
    private static async Task<string> StageAgentJarAsync(CancellationToken cancel)
    {
        using var embedded = typeof(GameInjector).Assembly.GetManifestResourceStream(SessionAgentResource);
        try
        {
            using var buffer = new MemoryStream();
            byte[] bytes;
            if (embedded == null) bytes = await File.ReadAllBytesAsync(AgentJar, cancel);
            else
            {
                await embedded.CopyToAsync(buffer, cancel);
                bytes = buffer.ToArray();
            }
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant();
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MinecraftAccountManager", "agent");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, $"mc-session-agent-{hash}.jar");
            if (!File.Exists(target) || new FileInfo(target).Length != bytes.Length)
            {
                string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes, cancel);
                try { File.Move(tmp, target, overwrite: true); } catch { TryDelete(tmp); if (!File.Exists(target)) throw; }
            }
            // Copies still loaded in a running game are locked and simply stay until next time.
            foreach (var old in Directory.EnumerateFiles(dir, "mc-session-agent-*.jar"))
                if (!string.Equals(old, target, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
            return target;
        }
        catch (Exception ex) when (embedded == null && ex is IOException or UnauthorizedAccessException)
        {
            return AgentJar; // fall back to the installed jar rather than fail the swap
        }
    }

    /// <summary>
    /// Packs a square RGBA avatar into the agent's icon format: for each size, [int w][int h] big-endian
    /// then w*h RGBA bytes. Sizes are nearest-neighbour scaled so the pixel-art face stays crisp.
    /// </summary>
    internal static byte[] PackIcon(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[8];
        foreach (int size in new[] { 16, 32, 48, 64 })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, size);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header[4..], size);
            ms.Write(header);
            var row = new byte[size * 4];
            for (int y = 0; y < size; y++)
            {
                int sy = y * height / size;
                for (int x = 0; x < size; x++)
                {
                    int sx = x * width / size;
                    Buffer.BlockCopy(rgba, (sy * width + sx) * 4, row, x * 4, 4);
                }
                ms.Write(row);
            }
        }
        return ms.ToArray();
    }

    private static string StripOkLine(string report)
    {
        var sb = new StringBuilder();
        foreach (var line in report.Split('\n'))
            if (!line.StartsWith("ok=", StringComparison.Ordinal)) sb.Append(line).Append('\n');
        return sb.ToString().Trim();
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private static async Task<(int Exit, string StdOut, string StdErr)> RunAsync(string file, string[] args, CancellationToken token)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }
}
