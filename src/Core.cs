using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TytDownloader;

public static class AppPaths
{
    public static string DataDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("TYT_DOWNLOADER_DATA");
            var dir = !string.IsNullOrWhiteSpace(env)
                ? env
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "tyt-downloader");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
    public static string LogDir => Directory.CreateDirectory(Path.Combine(DataDir, "logs")).FullName;
    public static string LogFile => Path.Combine(LogDir, "download.log");
    public static string ExeDir => AppContext.BaseDirectory;
    public static string Aria2Exe
    {
        get
        {
            foreach (var p in new[]
            {
                Path.Combine(ExeDir, "aria2", "aria2c.exe"),
                Path.Combine(ExeDir, "aria2c.exe"),
            })
                if (File.Exists(p)) return p;
            return Path.Combine(ExeDir, "aria2", "aria2c.exe");
        }
    }
    public static string RqbitExe
    {
        get
        {
            foreach (var p in new[]
            {
                Path.Combine(ExeDir, "rqbit", "rqbit.exe"),
                Path.Combine(ExeDir, "rqbit.exe"),
            })
                if (File.Exists(p)) return p;
            return Path.Combine(ExeDir, "rqbit", "rqbit.exe");
        }
    }
    public static string AppExe => Environment.ProcessPath ?? Path.Combine(ExeDir, "tyt-downloader.exe");
}

public static class Log
{
    private static readonly object Gate = new();
    public static string BeijingNow() =>
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "China Standard Time")
            .ToString("yyyy-MM-dd HH:mm:ss");
    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
                File.AppendAllText(AppPaths.LogFile, $"[{BeijingNow()} +08:00] {msg}\r\n", Encoding.UTF8);
        }
        catch { }
    }
}

public sealed class Settings
{
    public string SaveDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "tyt下载");
    public string Mode { get; set; } = "extreme"; // extreme | balanced
    public int MaxConcurrent { get; set; } = 5;
    public int Connections { get; set; } = 16;     // per server, aria2 cap is 16
    public int Split { get; set; } = 16;
    public long GlobalLimitKBps { get; set; } = 0; // 0 = unlimited
    public double SeedRatio { get; set; } = 1.0;
    public int SeedMinutes { get; set; } = 0;      // 0 = no time cap
    public bool Sequential { get; set; } = false;  // 边下边播: head pieces first
    public bool FirstLast { get; set; } = false;
    public string Proxy { get; set; } = "";        // empty = direct, never touch system proxy
    public bool ClipboardWatch { get; set; } = true;
    public bool GithubMirror { get; set; } = true;
    public bool FileAssoc { get; set; } = false;
    public int BtPort { get; set; } = 51413;      // aria2 legacy BT port; rqbit uses BtPort+1
    public bool FirewallGranted { get; set; } = false;
    public bool FirewallAsked { get; set; } = false;
    public List<string> Trackers { get; set; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");
    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception ex) { Log.Write("settings load failed: " + ex.Message); }
        return new Settings();
    }
    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { Log.Write("settings save failed: " + ex.Message); }
    }
    public bool Extreme => Mode != "balanced";
}

public sealed class UnsupportedLinkException(string message) : Exception(message);

public static class Links
{
    public static string Classify(string s)
    {
        s = s.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.StartsWith("magnet:")) return "magnet";
        if (lower.StartsWith("ed2k://")) return "ed2k";
        if (lower.StartsWith("thunder://")) return "thunder";
        if (lower.StartsWith("qqdl://")) return "qqdl";
        if (lower.StartsWith("flashget://")) return "flashget";
        if (lower.StartsWith("ftp://") || lower.StartsWith("ftps://")) return "ftp";
        if (lower.StartsWith("http://") || lower.StartsWith("https://"))
        {
            var path = lower.Split('?')[0];
            if (path.EndsWith(".m3u8")) return "m3u8";
            if (path.EndsWith(".torrent")) return "torrent-url";
            if (path.EndsWith(".meta4") || path.EndsWith(".metalink")) return "metalink-url";
            return "http";
        }
        return "unknown";
    }

    private static string B64Decode(string s)
    {
        s = s.Trim().TrimEnd('/');
        s = s.Replace('-', '+').Replace('_', '/');
        while (s.Length % 4 != 0) s += "=";
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    /// <summary>Decode thunder/qqdl/flashget wrappers to the real URL. Others pass through.</summary>
    public static string Decode(string s)
    {
        s = s.Trim();
        var kind = Classify(s);
        try
        {
            switch (kind)
            {
                case "thunder":
                {
                    var inner = B64Decode(s["thunder://".Length..]);
                    if (inner.StartsWith("AA")) inner = inner[2..];
                    if (inner.EndsWith("ZZ")) inner = inner[..^2];
                    return inner.Trim();
                }
                case "qqdl":
                    return B64Decode(s["qqdl://".Length..]).Trim();
                case "flashget":
                {
                    var inner = B64Decode(s["flashget://".Length..]);
                    inner = inner.Replace("[FLASHGET]", "").Trim();
                    // flashget may append &... params after the url
                    var amp = inner.IndexOf('&');
                    if (amp > 0 && !inner[..amp].Contains('?')) inner = inner[..amp];
                    return inner;
                }
            }
        }
        catch (Exception ex)
        {
            throw new UnsupportedLinkException("链接解码失败：" + ex.Message);
        }
        return s;
    }

    public static void EnsureSupported(string s)
    {
        switch (Classify(Decode(s)))
        {
            case "ed2k":
                throw new UnsupportedLinkException("暂不支持 ed2k 链接（v1 未实现电驴协议），没有添加任务。");
            case "m3u8":
                throw new UnsupportedLinkException("暂不支持 m3u8 分片合并下载（v1 未实现），没有添加任务。");
            case "unknown":
                throw new UnsupportedLinkException("无法识别的链接，没有添加任务。支持：磁力、.torrent、http/https/ftp、metalink、thunder/qqdl/flashget。");
        }
    }

    public static string? MagnetName(string magnet)
    {
        var m = Regex.Match(magnet, @"[?&]dn=([^&]+)");
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value.Replace("+", " ")) : null;
    }
    public static string? MagnetHash(string magnet)
    {
        var m = Regex.Match(magnet, @"xt=urn:btih:([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }
    public static bool LooksLikeLink(string s)
    {
        s = s.Trim();
        return s.Length is > 8 and < 4096 && Classify(s) != "unknown";
    }
}

/// <summary>GitHub mirror acceleration: same 8 built-in mirrors as the user's xiaogoujiasu.</summary>
public static class Mirrors
{
    public static readonly string[] Prefixes =
    {
        "https://gh-proxy.com/", "https://down.mxw.xx.kg/", "https://tvv.tw/",
        "https://fastgit.cc/", "https://ghproxy.felicity.land/", "https://gg.z321.cc.cd/",
        "https://xsadwsd.kdns.fr/", "https://ghfast.top/",
    };
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "raw.githubusercontent.com", "codeload.github.com",
        "objects.githubusercontent.com", "release-assets.githubusercontent.com",
    };
    public static bool IsMirrorable(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && Hosts.Contains(u.Host);
    public static List<string> Rewrite(string url) =>
        IsMirrorable(url) ? Prefixes.Select(p => p + url).ToList() : new List<string>();
}

public static class Trackers
{
    public static readonly string[] Builtin =
    {
        "udp://tracker.opentrackr.org:1337/announce",
        "udp://open.stealth.si:80/announce",
        "udp://tracker.torrent.eu.org:451/announce",
        "udp://tracker.bittor.pw:1337/announce",
        "udp://public.popcorn-tracker.org:6969/announce",
        "udp://tracker.dler.org:6969/announce",
        "udp://exodus.desync.com:6969/announce",
        "udp://open.demonii.com:1337/announce",
        "udp://tracker.openbittorrent.com:6969/announce",
        "udp://opentracker.i2p.rocks:6969/announce",
        "udp://tracker-udp.gbitt.info:80/announce",
        "udp://tracker.tiny-vps.com:6969/announce",
        "udp://retracker.lanta-net.ru:2710/announce",
        "udp://tracker.moeking.me:6969/announce",
        "udp://tracker1.bt.moack.co.kr:80/announce",
        "udp://tracker2.bt.moack.co.kr:80/announce",
        "http://tracker.openbittorrent.com:80/announce",
        "https://tracker.gbitt.info:443/announce",
        "https://tracker.tamersunion.org:443/announce",
        "udp://explodie.org:6969/announce",
        "udp://tracker.srv00.com:6969/announce",
        "udp://tracker.0x7c0.com:6969/announce",
        "udp://tracker.qu.ax:6969/announce",
        "udp://tracker.peerfect.org:6969/announce",
        "udp://tracker.therarbg.to:6969/announce",
    };
    public static List<string> Effective(Settings s) =>
        s.Trackers.Count >= 5 ? s.Trackers : Builtin.ToList();

    public static async Task<(bool ok, string msg)> UpdateAsync(Settings s)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var text = await http.GetStringAsync(
                "https://raw.githubusercontent.com/ngosang/trackerslist/master/trackers_best.txt");
            var list = text.Split('\n').Select(x => x.Trim())
                .Where(x => x.StartsWith("udp://") || x.StartsWith("http")).Distinct().ToList();
            if (list.Count < 5) return (false, "更新源返回的 tracker 太少，已保留内置列表。");
            s.Trackers = list; s.Save();
            Log.Write($"trackers updated: {list.Count}");
            return (true, $"已更新 {list.Count} 个公共 tracker。");
        }
        catch (Exception ex)
        {
            Log.Write("tracker update failed: " + ex.Message);
            return (false, "更新失败（" + ex.Message + "），继续使用内置列表，不影响下载。");
        }
    }
}

public sealed class TaskInfo
{
    public string Gid = "";           // aria2 gid, or rqbit numeric id as string, or pending key
    public string Engine = "aria2";   // aria2 | rqbit | pending
    public string InfoHash = "";
    public int SeenPeers;
    public string Status = "";        // active waiting paused complete error removed
    public string Name = "";
    public long Total, Completed, Speed, UploadSpeed;
    public int Connections, Seeders;
    public string Dir = "";
    public string Path = "";          // first file path
    public string Link = "";
    public bool IsBt;
    public List<string> FollowedBy = new();
    public List<(int index, string path, long length, bool selected, long completed)> Files = new();
    public double Progress => Total > 0 ? (double)Completed / Total : 0;
    public string Eta => Speed > 0 && Total > Completed
        ? Format.Time((Total - Completed) / Speed) : (Status == "complete" ? "已完成" : "--");
    public string StatusText => Status switch
    {
        "active" => Seeders > 0 || (IsBt && Total > 0 && Completed >= Total) ? "做种中" : "下载中",
        "waiting" => "排队中", "paused" => "已暂停", "complete" => "已完成",
        "error" => "出错", "removed" => "已删除", _ => Status,
    };
}

public static class Format
{
    public static string Size(long b)
    {
        if (b < 1024) return b + " B";
        string[] u = { "KB", "MB", "GB", "TB" };
        double v = b;
        foreach (var x in u) { v /= 1024; if (v < 1024) return $"{v:0.##} {x}"; }
        return $"{v:0.##} PB";
    }
    public static string Speed(long b) => b <= 0 ? "0 B/s" : Size(b) + "/s";
    public static string Time(long sec)
    {
        if (sec < 60) return sec + " 秒";
        if (sec < 3600) return $"{sec / 60} 分 {sec % 60} 秒";
        if (sec < 86400) return $"{sec / 3600} 时 {sec % 3600 / 60} 分";
        return $"{sec / 86400} 天 {sec % 86400 / 3600} 时";
    }
}

/// <summary>Drives the bundled official aria2 binary over local JSON-RPC (127.0.0.1 only, random port + secret).</summary>
public sealed class Aria2Manager : IDisposable
{
    private readonly Settings _s;
    private Process? _proc;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private int _id;
    public int Port { get; private set; }
    public string Secret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public bool Running => _proc is { HasExited: false };
    public int ProcessId => _proc?.Id ?? -1;
    public TimeSpan StartupTime { get; private set; }

    public Aria2Manager(Settings s) => _s = s;

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public Dictionary<string, string> ExtremeOptions() => new()
    {
        ["split"] = "16",
        ["max-connection-per-server"] = "16",
        ["min-split-size"] = "1M",
        ["disk-cache"] = "64M",
        ["enable-http-pipelining"] = "true",
        ["uri-selector"] = "adaptive",
        ["bt-max-peers"] = "200",
        ["bt-request-peer-speed-limit"] = "500K",
        ["lowest-speed-limit"] = "5K",
        ["timeout"] = "30",
        ["connect-timeout"] = "10",
        ["retry-wait"] = "3",
        ["max-tries"] = "0",
        ["file-allocation"] = "none",
    };
    public Dictionary<string, string> BalancedOptions() => new()
    {
        ["split"] = Math.Clamp(_s.Split, 1, 16).ToString(),
        ["max-connection-per-server"] = Math.Clamp(_s.Connections, 1, 16).ToString(),
        ["min-split-size"] = "4M",
        ["disk-cache"] = "16M",
        ["enable-http-pipelining"] = "true",
        ["bt-max-peers"] = "55",
        ["bt-request-peer-speed-limit"] = "50K",
        ["lowest-speed-limit"] = "0",
        ["timeout"] = "60",
        ["connect-timeout"] = "15",
        ["retry-wait"] = "5",
        ["max-tries"] = "0",
        ["file-allocation"] = "none",
    };
    public Dictionary<string, string> ModeOptions() => _s.Extreme ? ExtremeOptions() : BalancedOptions();

    public async Task StartAsync()
    {
        var sw = Stopwatch.StartNew();
        Port = FreePort();
        Directory.CreateDirectory(_s.SaveDir);
        var session = Path.Combine(AppPaths.DataDir, "aria2.session");
        var args = new List<string>
        {
            "--enable-rpc=true", "--rpc-listen-all=false", $"--rpc-listen-port={Port}",
            $"--rpc-secret={Secret}", "--rpc-allow-origin-all=false",
            $"--dir={_s.SaveDir}", "--continue=true", "--auto-file-renaming=false",
            "--allow-overwrite=false", "--always-resume=true",
            $"--save-session={session}", "--save-session-interval=5", "--force-save=true",
            $"--max-concurrent-downloads={Math.Clamp(_s.MaxConcurrent, 1, 20)}",
            "--enable-dht=true", "--enable-dht6=true", "--enable-peer-exchange=true",
            "--bt-enable-lpd=true", $"--listen-port={_s.BtPort}", $"--dht-listen-port={_s.BtPort}",
            $"--dht-file-path={Path.Combine(AppPaths.DataDir, "dht.dat")}",
            $"--dht-file-path6={Path.Combine(AppPaths.DataDir, "dht6.dat")}",
            "--bt-save-metadata=true", "--bt-load-saved-metadata=true",
            $"--seed-ratio={_s.SeedRatio:0.##}",
            "--check-integrity=false", "--bt-hash-check-seed=true",
            "--user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36",
            "--quiet=true", "--console-log-level=warn",
            $"--log={Path.Combine(AppPaths.LogDir, "aria2.log")}", "--log-level=warn",
        };
        if (_s.SeedMinutes > 0) args.Add($"--seed-time={_s.SeedMinutes}");
        if (_s.GlobalLimitKBps > 0) args.Add($"--max-overall-download-limit={_s.GlobalLimitKBps}K");
        if (!string.IsNullOrWhiteSpace(_s.Proxy)) args.Add($"--all-proxy={_s.Proxy.Trim()}");
        foreach (var kv in ModeOptions()) args.Add($"--{kv.Key}={kv.Value}");
        if (File.Exists(session) && new FileInfo(session).Length > 0)
            args.Add($"--input-file={session}");

        var psi = new ProcessStartInfo(AppPaths.Aria2Exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = AppPaths.DataDir,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("aria2 引擎启动失败");
        Log.Write($"aria2 started pid={_proc.Id} rpc=127.0.0.1:{Port} mode={_s.Mode}");

        for (int i = 0; i < 100; i++)
        {
            if (_proc.HasExited) throw new InvalidOperationException($"aria2 引擎退出 code={_proc.ExitCode}，看 logs/aria2.log");
            try { await RpcAsync("aria2.getVersion"); StartupTime = sw.Elapsed; Log.Write($"aria2 rpc ready in {sw.ElapsedMilliseconds} ms"); return; }
            catch { await Task.Delay(100); }
        }
        throw new TimeoutException("aria2 引擎启动超时");
    }

    public async Task<JsonElement> RpcAsync(string method, params object?[] ps)
    {
        var all = new List<object?> { "token:" + Secret };
        all.AddRange(ps);
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = Interlocked.Increment(ref _id).ToString(), method, @params = all });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"http://127.0.0.1:{Port}/jsonrpc", content);
        var text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("error", out var err))
            throw new InvalidOperationException(err.TryGetProperty("message", out var m) ? m.GetString() : text);
        return doc.RootElement.GetProperty("result").Clone();
    }

    private Dictionary<string, string> TaskOptions(string? dir, bool sequential, bool firstLast, IEnumerable<string>? trackers)
    {
        var o = ModeOptions();
        if (!string.IsNullOrWhiteSpace(dir)) o["dir"] = dir;
        o["continue"] = "true";
        o["seed-ratio"] = _s.SeedRatio.ToString("0.##");
        if (_s.SeedMinutes > 0) o["seed-time"] = _s.SeedMinutes.ToString();
        if (sequential) o["bt-prioritize-piece"] = "head";
        else if (firstLast) o["bt-prioritize-piece"] = "head,tail";
        var tr = (trackers ?? Trackers.Effective(_s)).ToList();
        if (tr.Count > 0) o["bt-tracker"] = string.Join(",", tr);
        return o;
    }

    /// <summary>Probe GitHub mirrors quickly; keep healthy ones as parallel URIs for the same file.</summary>
    public async Task<List<string>> ProbeMirrorsAsync(string url)
    {
        var mirrors = Mirrors.Rewrite(url);
        if (mirrors.Count == 0) return new List<string>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        var checks = mirrors.Select(async m =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, m);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                var ct = resp.Content.Headers.ContentType?.MediaType ?? "";
                bool ok = ((int)resp.StatusCode is 200 or 206) && !ct.Contains("text/html");
                return ok ? m : null;
            }
            catch { return null; }
        }).ToList();
        var results = await Task.WhenAll(checks);
        var good = results.Where(x => x != null).Cast<string>().Take(4).ToList();
        Log.Write($"github mirror probe: {good.Count}/{mirrors.Count} healthy for {url}");
        return good;
    }

    public async Task<string> AddLinkAsync(string rawLink, string? dir = null,
        bool sequential = false, bool firstLast = false, IEnumerable<string>? backupLinks = null,
        IEnumerable<string>? trackers = null, bool paused = false)
    {
        Links.EnsureSupported(rawLink);
        var link = Links.Decode(rawLink);
        var kind = Links.Classify(link);
        var opts = TaskOptions(dir, sequential || _s.Sequential, firstLast || _s.FirstLast, trackers);
        if (paused) opts["pause"] = "true";

        if (kind == "magnet")
        {
            var magnet = link;
            foreach (var b in backupLinks ?? Enumerable.Empty<string>())
                if (b.StartsWith("http")) magnet += "&ws=" + Uri.EscapeDataString(b.Trim()); // web seed
            var gid = await RpcAsync("aria2.addUri", new[] { magnet }, opts);
            Log.Write($"add magnet gid={gid.GetString()} name={Links.MagnetName(link)}");
            return gid.GetString()!;
        }
        if (kind == "metalink-url")
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await http.GetByteArrayAsync(link);
            return await AddMetalinkAsync(bytes, dir, paused);
        }
        if (kind == "torrent-url")
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await http.GetByteArrayAsync(link);
            return await AddTorrentAsync(bytes, dir, sequential, firstLast, trackers, paused: paused);
        }
        // http/https/ftp: parallel multi-source URIs for the same file
        var uris = new List<string> { link };
        foreach (var b in backupLinks ?? Enumerable.Empty<string>())
        {
            var d = Links.Decode(b.Trim());
            if (d.StartsWith("http") || d.StartsWith("ftp")) uris.Add(d);
        }
        if (_s.GithubMirror && Mirrors.IsMirrorable(link))
            uris.AddRange(await ProbeMirrorsAsync(link));
        var g = await RpcAsync("aria2.addUri", uris.ToArray(), opts);
        Log.Write($"add uri gid={g.GetString()} sources={uris.Count} url={link}");
        return g.GetString()!;
    }

    public async Task<string> AddTorrentAsync(byte[] torrent, string? dir = null,
        bool sequential = false, bool firstLast = false, IEnumerable<string>? trackers = null,
        string? selectFile = null, bool paused = false)
    {
        var opts = TaskOptions(dir, sequential || _s.Sequential, firstLast || _s.FirstLast, trackers);
        if (!string.IsNullOrWhiteSpace(selectFile)) opts["select-file"] = selectFile;
        if (paused) opts["pause"] = "true";
        var gid = await RpcAsync("aria2.addTorrent", Convert.ToBase64String(torrent), Array.Empty<string>(), opts);
        Log.Write($"add torrent gid={gid.GetString()} select={selectFile ?? "all"}");
        return gid.GetString()!;
    }

    public async Task<string> AddMetalinkAsync(byte[] metalink, string? dir = null, bool paused = false)
    {
        var opts = TaskOptions(dir, false, false, null);
        if (paused) opts["pause"] = "true";
        var gid = await RpcAsync("aria2.addMetalink", Convert.ToBase64String(metalink), opts);
        return gid.GetString()!;
    }

    private static long L(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && long.TryParse(v.GetString(), out var n) ? n : 0;
    private static string S(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";

    private TaskInfo Parse(JsonElement e)
    {
        var t = new TaskInfo
        {
            Gid = S(e, "gid"), Status = S(e, "status"), Dir = S(e, "dir"),
            Total = L(e, "totalLength"), Completed = L(e, "completedLength"),
            Speed = L(e, "downloadSpeed"), UploadSpeed = L(e, "uploadSpeed"),
            Connections = (int)L(e, "connections"), Seeders = (int)L(e, "numSeeders"),
        };
        if (e.TryGetProperty("bittorrent", out var bt))
        {
            t.IsBt = true;
            if (bt.TryGetProperty("info", out var info)) t.Name = S(info, "name");
        }
        if (e.TryGetProperty("files", out var files))
        {
            foreach (var f in files.EnumerateArray())
            {
                var path = S(f, "path");
                bool sel = S(f, "selected") == "true";
                int idx = (int)L(f, "index");
                t.Files.Add((idx, path, L(f, "length"), sel, L(f, "completedLength")));
                if (t.Path == "" && path != "") t.Path = path;
                if (t.Link == "" && f.TryGetProperty("uris", out var uris) && uris.GetArrayLength() > 0)
                    t.Link = S(uris[0], "uri");
            }
        }
        if (t.Name == "" && t.Path != "") t.Name = Path.GetFileName(t.Path);
        if (t.Name == "" && t.Link != "")
        {
            try { t.Name = Uri.UnescapeDataString(Path.GetFileName(new Uri(t.Link).AbsolutePath)); } catch { }
        }
        if (t.Name == "") t.Name = t.IsBt ? "磁力任务（获取信息中）" : "下载任务";
        if (e.TryGetProperty("followedBy", out var fb))
            foreach (var x in fb.EnumerateArray()) t.FollowedBy.Add(x.GetString() ?? "");
        if (t.IsBt && t.Link == "" && e.TryGetProperty("infoHash", out var ih))
            t.Link = "magnet:?xt=urn:btih:" + ih.GetString();
        return t;
    }

    public async Task<List<TaskInfo>> ListAsync()
    {
        var keys = new[] { "gid", "status", "totalLength", "completedLength", "downloadSpeed",
            "uploadSpeed", "connections", "numSeeders", "dir", "files", "bittorrent", "infoHash" };
        var list = new List<TaskInfo>();
        var seen = new HashSet<string>();
        foreach (var (method, ps) in new (string, object?[])[]
        {
            ("aria2.tellActive", new object?[] { keys }),
            ("aria2.tellWaiting", new object?[] { 0, 200, keys }),
            ("aria2.tellStopped", new object?[] { 0, 200, keys }),
        })
        {
            var r = await RpcAsync(method, ps);
            foreach (var e in r.EnumerateArray())
            {
                var t = Parse(e);
                if (seen.Add(t.Gid)) list.Add(t);
            }
        }
        return list;
    }

    public async Task<TaskInfo?> StatusAsync(string gid)
    {
        try { return Parse(await RpcAsync("aria2.tellStatus", gid)); }
        catch { return null; }
    }

    public Task PauseAsync(string gid) => RpcAsync("aria2.pause", gid);
    public Task ResumeAsync(string gid) => RpcAsync("aria2.unpause", gid);
    public Task PauseAllAsync() => RpcAsync("aria2.pauseAll");
    public Task ResumeAllAsync() => RpcAsync("aria2.unpauseAll");

    public async Task RemoveAsync(string gid, bool deleteFiles)
    {
        var t = await StatusAsync(gid);
        try { await RpcAsync("aria2.remove", gid); } catch { }
        try { await RpcAsync("aria2.removeDownloadResult", gid); } catch { }
        if (deleteFiles && t != null)
        {
            foreach (var f in t.Files)
            {
                try { if (File.Exists(f.path)) File.Delete(f.path); } catch { }
                try { if (File.Exists(f.path + ".aria2")) File.Delete(f.path + ".aria2"); } catch { }
            }
            // remove empty torrent folder
            if (t.IsBt && t.Path != "")
            {
                var d = Path.GetDirectoryName(t.Path);
                try { if (d != null && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
            }
        }
        Log.Write($"removed gid={gid} deleteFiles={deleteFiles}");
    }

    public async Task ChangeOptionAsync(string gid, Dictionary<string, string> opts) =>
        await RpcAsync("aria2.changeOption", gid, opts);

    public async Task AddBackupUrisAsync(string gid, IEnumerable<string> uris)
    {
        var add = uris.Select(u => Links.Decode(u.Trim()))
            .Where(u => u.StartsWith("http") || u.StartsWith("ftp")).ToArray();
        if (add.Length == 0) return;
        await RpcAsync("aria2.changeUri", gid, 1, Array.Empty<string>(), add);
        Log.Write($"backup uris added gid={gid} count={add.Length}");
    }

    /// <summary>Per-task 加速: extreme params + refreshed trackers (+ GitHub mirrors as parallel URIs) + resume.</summary>
    public async Task AccelerateAsync(TaskInfo t)
    {
        var opts = ExtremeOptions();
        opts["bt-tracker"] = string.Join(",", Trackers.Effective(_s));
        await ChangeOptionAsync(t.Gid, opts);
        if (!t.IsBt && _s.GithubMirror && Mirrors.IsMirrorable(t.Link))
        {
            var mirrors = await ProbeMirrorsAsync(t.Link);
            if (mirrors.Count > 0) await AddBackupUrisAsync(t.Gid, mirrors);
        }
        try { await ResumeAsync(t.Gid); } catch { }
        Log.Write($"accelerate gid={t.Gid} bt={t.IsBt}");
    }

    public async Task ApplyGlobalAsync()
    {
        var o = ModeOptions();
        o["max-concurrent-downloads"] = Math.Clamp(_s.MaxConcurrent, 1, 20).ToString();
        o["max-overall-download-limit"] = _s.GlobalLimitKBps > 0 ? _s.GlobalLimitKBps + "K" : "0";
        o["all-proxy"] = _s.Proxy.Trim();
        try { await RpcAsync("aria2.changeGlobalOption", o); } catch (Exception ex) { Log.Write("global option: " + ex.Message); }
    }

    public async Task ShutdownAsync()
    {
        if (_proc == null) return;
        try { await RpcAsync("aria2.saveSession"); } catch { }
        try { await RpcAsync("aria2.shutdown"); } catch { }
        if (!_proc.WaitForExit(5000))
        {
            Log.Write("aria2 did not exit in 5s, killing process tree");
            try { _proc.Kill(entireProcessTree: true); } catch { }
            _proc.WaitForExit(3000);
        }
        Log.Write($"aria2 exited={_proc.HasExited}");
        _proc = null;
    }

    public void Dispose()
    {
        try { ShutdownAsync().GetAwaiter().GetResult(); } catch { }
        _http.Dispose();
    }
}

/// <summary>Minimal bencode reader, enough to list files inside a .torrent before adding.</summary>
public static class TorrentFile
{
    public static (string name, List<(string path, long length)> files) Parse(byte[] data)
    {
        int pos = 0;
        var root = (Dictionary<string, object>)Read(data, ref pos);
        var info = (Dictionary<string, object>)root["info"];
        string name = Str(info["name"]);
        var files = new List<(string, long)>();
        if (info.TryGetValue("files", out var fl))
        {
            foreach (var item in (List<object>)fl)
            {
                var d = (Dictionary<string, object>)item;
                var parts = ((List<object>)d["path"]).Select(Str);
                files.Add((name + "/" + string.Join("/", parts), (long)d["length"]));
            }
        }
        else files.Add((name, (long)info["length"]));
        return (name, files);
    }
    public static string InfoHashHex(byte[] data)
    {
        int pos = 0;
        // walk top-level dict to find raw span of "info" value
        if ((char)data[pos] != 'd') throw new InvalidOperationException("not a torrent");
        pos++;
        while ((char)data[pos] != 'e')
        {
            var key = Str(Read(data, ref pos));
            int start = pos;
            Read(data, ref pos);
            if (key == "info")
                return Convert.ToHexString(
                    System.Security.Cryptography.SHA1.HashData(data.AsSpan(start, pos - start))).ToLowerInvariant();
        }
        throw new InvalidOperationException("torrent has no info dict");
    }
    private static string Str(object o) => Encoding.UTF8.GetString((byte[])o);
    private static object Read(byte[] b, ref int pos)
    {
        char c = (char)b[pos];
        if (c == 'i')
        {
            int end = Array.IndexOf(b, (byte)'e', pos);
            long v = long.Parse(Encoding.ASCII.GetString(b, pos + 1, end - pos - 1));
            pos = end + 1; return v;
        }
        if (c == 'l')
        {
            pos++; var list = new List<object>();
            while ((char)b[pos] != 'e') list.Add(Read(b, ref pos));
            pos++; return list;
        }
        if (c == 'd')
        {
            pos++; var dict = new Dictionary<string, object>();
            while ((char)b[pos] != 'e')
            {
                var key = Str(Read(b, ref pos));
                dict[key] = Read(b, ref pos);
            }
            pos++; return dict;
        }
        int colon = Array.IndexOf(b, (byte)':', pos);
        int len = int.Parse(Encoding.ASCII.GetString(b, pos, colon - pos));
        var bytes = new byte[len];
        Array.Copy(b, colon + 1, bytes, 0, len);
        pos = colon + 1 + len;
        return bytes;
    }
}

/// <summary>Best-effort UPnP / NAT-PMP port mapping for BT. Never blocks startup; failure is only reported.</summary>
public static class PortMapping
{
    public static string Status { get; private set; } = "未尝试";

    public static async Task<string> TryMapAsync(int port)
    {
        try
        {
            var upnp = await TryUpnpAsync(port).ConfigureAwait(false);
            if (upnp != null) { Status = upnp; Log.Write("port mapping: " + upnp); return Status; }
            var natpmp = await TryNatPmpAsync(port).ConfigureAwait(false);
            Status = natpmp ?? "失败（路由器未开启 UPnP/NAT-PMP，或不在局域网）——不影响下载，只是连入的做种者可能少一些";
        }
        catch (Exception ex) { Status = "失败（" + ex.Message + "）——不影响下载"; }
        Log.Write("port mapping: " + Status);
        return Status;
    }

    private static IPAddress? LocalIp()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ua.Address))
                    return ua.Address;
        }
        return null;
    }
    private static IPAddress? Gateway()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var g in ni.GetIPProperties().GatewayAddresses)
                if (g.Address.AddressFamily == AddressFamily.InterNetwork)
                    return g.Address;
        }
        return null;
    }

    private static async Task<string?> TryUpnpAsync(int port)
    {
        var local = LocalIp();
        if (local == null) return null;
        using var udp = new UdpClient();
        udp.Client.ReceiveTimeout = 2500;
        var search = Encoding.ASCII.GetBytes(
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n");
        await udp.SendAsync(search, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
        string? location = null;
        using var cts = new CancellationTokenSource(3000);
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                var text = Encoding.ASCII.GetString(r.Buffer);
                var m = Regex.Match(text, @"LOCATION:\s*(\S+)", RegexOptions.IgnoreCase);
                if (m.Success) { location = m.Groups[1].Value; break; }
            }
        }
        catch { }
        if (location == null) return null;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var xml = XDocument.Parse(await http.GetStringAsync(location));
        string? control = null, serviceType = null;
        foreach (var svc in xml.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            var st = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value ?? "";
            if (st.Contains("WANIPConnection") || st.Contains("WANPPPConnection"))
            {
                serviceType = st;
                control = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value;
                break;
            }
        }
        if (control == null || serviceType == null) return null;
        var controlUrl = new Uri(new Uri(location), control).ToString();
        foreach (var proto in new[] { "TCP", "UDP" })
        {
            var soap = $"""<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:AddPortMapping xmlns:u="{serviceType}"><NewRemoteHost></NewRemoteHost><NewExternalPort>{port}</NewExternalPort><NewProtocol>{proto}</NewProtocol><NewInternalPort>{port}</NewInternalPort><NewInternalClient>{local}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>tyt-downloader</NewPortMappingDescription><NewLeaseDuration>0</NewLeaseDuration></u:AddPortMapping></s:Body></s:Envelope>""";
            using var req = new HttpRequestMessage(HttpMethod.Post, controlUrl);
            req.Content = new StringContent(soap, Encoding.UTF8, "text/xml");
            req.Headers.Add("SOAPAction", $"\"{serviceType}#AddPortMapping\"");
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
        }
        return $"成功（UPnP 已映射 {port} TCP/UDP 到 {local}）";
    }

    private static async Task<string?> TryNatPmpAsync(int port)
    {
        var gw = Gateway(); var local = LocalIp();
        if (gw == null || local == null) return null;
        using var udp = new UdpClient();
        foreach (var proto in new byte[] { 1, 2 }) // 1=UDP 2=TCP
        {
            var req = new byte[12];
            req[0] = 0; req[1] = proto;
            req[4] = (byte)(port >> 8); req[5] = (byte)port;
            req[6] = (byte)(port >> 8); req[7] = (byte)port;
            req[10] = 0x0E; req[11] = 0x10; // 3600s
            await udp.SendAsync(req, new IPEndPoint(gw, 5351));
            using var cts = new CancellationTokenSource(2000);
            try
            {
                var r = await udp.ReceiveAsync(cts.Token);
                if (r.Buffer.Length < 16 || r.Buffer[2] != 0 || r.Buffer[3] != 0) return null;
            }
            catch { return null; }
        }
        return $"成功（NAT-PMP 已映射 {port} TCP/UDP）";
    }
}
