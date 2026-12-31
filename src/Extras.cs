using System.ComponentModel;
using System.Diagnostics;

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
