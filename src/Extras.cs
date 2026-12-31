using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace TytDownloader;

/// <summary>
/// Windows Firewall inbound allow rules for the app + both engines. v1 never added these,
/// so inbound BT peers were blocked and magnet tasks got almost no speed.
/// Installer is per-user (no admin), so rules are added by a one-time UAC elevation of
/// this same exe with --add-firewall-rules. Refusing UAC is reported, never silent.
/// </summary>
public static class Firewall
{
    public static string[] ExePaths() => new[]
    {
        AppPaths.AppExe, AppPaths.Aria2Exe, AppPaths.RqbitExe,
    };

    public static string RuleName(string exePath) =>
        "tyt-downloader-" + Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();

    public static List<string> BuildAddCommands(IEnumerable<string> exePaths) =>
        exePaths.Select(p =>
            $"advfirewall firewall add rule name=\"{RuleName(p)}\" dir=in action=allow " +
            $"program=\"{p}\" enable=yes profile=any protocol=any").ToList();

    public static List<string> BuildDeleteCommands(IEnumerable<string> exePaths) =>
        exePaths.Select(p =>
            $"advfirewall firewall delete rule name=\"{RuleName(p)}\"").ToList();

    private static (int code, string output) RunNetsh(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", arguments)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, output);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static bool RulePresent(string exePath)
    {
        var (code, output) = RunNetsh($"advfirewall firewall show rule name=\"{RuleName(exePath)}\"");
        return code == 0 && output.Contains(RuleName(exePath), StringComparison.OrdinalIgnoreCase)
               && output.Contains(exePath, StringComparison.OrdinalIgnoreCase);
    }

    public static (bool all, string detail) Status()
    {
        var parts = ExePaths().Select(p =>
            $"{Path.GetFileName(p)}:{(RulePresent(p) ? "已放行" : "未放行")}").ToList();
        return (parts.All(x => x.EndsWith("已放行")), string.Join("，", parts));
    }

    /// <summary>Run inside the elevated copy of this exe. Returns process exit code.</summary>
    public static int RunElevatedSetup()
    {
        int failures = 0;
        foreach (var cmd in BuildDeleteCommands(ExePaths())) RunNetsh(cmd);
        foreach (var cmd in BuildAddCommands(ExePaths()))
        {
            var (code, output) = RunNetsh(cmd);
            Log.Write($"firewall netsh code={code} {cmd} -> {output.Trim()}");
            if (code != 0) failures++;
        }
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Trigger one UAC prompt. Returns (ok, message). Cancelled UAC is explicit.</summary>
    public static async Task<(bool ok, string msg)> RequestElevationAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(AppPaths.AppExe, "--add-firewall-rules")
            {
                UseShellExecute = true,
                Verb = "runas",
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, "无法启动提权进程。");
            await p.WaitForExitAsync();
            if (p.ExitCode == 0)
            {
                Log.Write("firewall rules added via elevation");
                return (true, "防火墙已放行（程序和两个下载引擎的入站连接）。");
            }
            return (false, $"防火墙放行失败（提权进程退出码 {p.ExitCode}），看日志。入站连接受限，磁力速度会受影响。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log.Write("firewall elevation cancelled by user (UAC)");
            return (false, "你取消了管理员确认，防火墙没有放行。别人连不进来，磁力速度会明显受影响；之后可在设置页再点放行。");
        }
        catch (Exception ex)
        {
            Log.Write("firewall elevation failed: " + ex.Message);
            return (false, "防火墙放行失败：" + ex.Message + "。入站连接受限，磁力速度会受影响。");
        }
    }
}

/// <summary>
/// 发送到迅雷 (external handoff only). Detects an already-installed Xunlei and hands the
/// link/file to it. No Xunlei DLL/SDK is bundled, extracted or redistributed; tasks sent
/// this way are subject to Xunlei's own review/account rules (UI warns before sending).
/// Handoff format mirrors Xunlei's registered thunder:// protocol handler:
///   Thunder.exe "thunder://base64(AA + url + ZZ)" -StartType:thunder
/// </summary>
public static class Xunlei
{
    public static string BuildThunderUrl(string url) =>
        "thunder://" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("AA" + url.Trim() + "ZZ"));

    public static string? Detect()
    {
        // 1) thunder:// protocol handler registered by Xunlei
        foreach (var root in new[] { Registry.ClassesRoot, Registry.CurrentUser })
        {
            try
            {
                using var key = root.OpenSubKey(
                    root == Registry.ClassesRoot
                        ? @"thunder\shell\open\command"
                        : @"Software\Classes\thunder\shell\open\command");
                var cmd = key?.GetValue("") as string;
                var exe = ExtractExePath(cmd);
                if (exe != null && File.Exists(exe) &&
                    Path.GetFileName(exe).Contains("Thunder", StringComparison.OrdinalIgnoreCase))
                    return exe;
            }
            catch { }
        }
        // 2) App Paths
        foreach (var name in new[] { "Thunder.exe", "ThunderStart.exe" })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name);
                var exe = key?.GetValue("") as string;
                if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe)) return exe;
            }
            catch { }
        }
        // 3) Uninstall entries mentioning 迅雷 / Thunder
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        foreach (var sub in new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        })
        {
            try
            {
                using var root = hive.OpenSubKey(sub);
                if (root == null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(name);
                    var display = k?.GetValue("DisplayName") as string ?? "";
                    if (!display.Contains("迅雷") && !display.Contains("Thunder", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var icon = ExtractExePath(k?.GetValue("DisplayIcon") as string);
                    if (icon != null && File.Exists(icon)) return icon;
                    var loc = k?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc))
                        foreach (var cand in new[]
                        {
                            Path.Combine(loc, "Program", "Thunder.exe"),
                            Path.Combine(loc, "Thunder.exe"),
                            Path.Combine(loc, "Program", "ThunderStart.exe"),
                        })
                            if (File.Exists(cand)) return cand;
                }
            }
            catch { }
        }
        // 4) Common install paths
        foreach (var cand in new[]
        {
            @"C:\Program Files (x86)\Thunder Network\Thunder\Program\Thunder.exe",
            @"C:\Program Files\Thunder Network\Thunder\Program\Thunder.exe",
            @"D:\Thunder\Program\Thunder.exe",
            @"C:\Thunder\Program\Thunder.exe",
        })
            if (File.Exists(cand)) return cand;
        return null;
    }

    public static string? ExtractExePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }
        int exeEnd = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeEnd > 0 ? command[..(exeEnd + 4)].Trim() : null;
    }

    /// <summary>Hand a link (magnet/http/ftp) or a .torrent file path to installed Xunlei.
    /// exeOverride="" forces the not-installed path (used by self-test).</summary>
    public static (bool ok, string msg) Send(string? link, string? torrentPath = null,
        string? exeOverride = null, bool launch = true)
    {
        var exe = exeOverride ?? Detect();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return (false, "未检测到迅雷。请先安装迅雷，或继续用本程序下载（不受审查）。");
        string arg;
        if (!string.IsNullOrWhiteSpace(torrentPath))
        {
            if (!File.Exists(torrentPath)) return (false, "种子文件不存在：" + torrentPath);
            arg = torrentPath;
        }
        else if (!string.IsNullOrWhiteSpace(link))
        {
            var decoded = Links.Decode(link.Trim());
            arg = BuildThunderUrl(decoded);
        }
        else return (false, "没有可发送的链接。");

        Log.Write($"send to xunlei exe={exe} arg={(arg.Length > 120 ? arg[..120] + "…" : arg)}");
        if (!launch) return (true, "已构造迅雷拉起参数（未启动）。");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
            psi.ArgumentList.Add(arg);
            if (torrentPath == null) psi.ArgumentList.Add("-StartType:thunder");
            Process.Start(psi);
            return (true, "已发送到迅雷（该任务走迅雷，受其审查与账号规则）。");
        }
        catch (Exception ex)
        {
            Log.Write("send to xunlei failed: " + ex.Message);
            return (false, "拉起迅雷失败：" + ex.Message);
        }
    }
}
