using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TytDownloader;

/// <summary>
/// Drives the bundled official rqbit 9.1.0 Windows binary (Apache-2.0) for BT/magnet tasks.
/// HTTP API on 127.0.0.1 random port + basic auth. uTP + DHT + IPv6 dual-stack + PEX + LSD
/// + UPnP port forwarding are rqbit's own; public trackers are fed via --trackers-filename.
/// Note: rqbit puts torrent files directly into output_folder (no torrent-root subfolder),
/// so callers pass output_folder = saveDir/&lt;torrent name&gt; for multi-file torrents.
/// </summary>
public sealed class RqbitManager : IDisposable
{
    private readonly Settings _s;
    private Process? _proc;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan }; // per-request CTS governs
    public int Port { get; private set; }
    public int ListenPort => _s.BtPort + 1;
    public string Secret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public bool Running => _proc is { HasExited: false };
    public int ProcessId => _proc?.Id ?? -1;
    public TimeSpan StartupTime { get; private set; }
    public string? StartError { get; private set; }

    public RqbitManager(Settings s) => _s = s;

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public string TrackersFile
    {
        get
        {
            var path = Path.Combine(AppPaths.DataDir, "trackers.txt");
            try { File.WriteAllLines(path, Trackers.Effective(_s)); } catch { }
            return path;
        }
    }

    public async Task StartAsync()
    {
        var sw = Stopwatch.StartNew();
        Port = FreePort();
        Directory.CreateDirectory(_s.SaveDir);
        var stateDir = Path.Combine(AppPaths.DataDir, "rqbit-state");
        Directory.CreateDirectory(stateDir);
        var args = new List<string>
        {
            "-v", "warn",
            "--log-file", Path.Combine(AppPaths.LogDir, "rqbit.log"),
            "--log-file-rust-log", "info",
            "--http-api-listen-addr", $"127.0.0.1:{Port}",
            "--experimental-enable-utp-listen",
            "--listen-port", ListenPort.ToString(),
            "--peer-limit", _s.Extreme ? "300" : "100",
            "--tracker-refresh-interval", _s.Extreme ? "180s" : "300s",
            "--trackers-filename", TrackersFile,
            "server", "start",
            "--persistence-location", stateDir,
            _s.SaveDir,
        };
        if (_s.GlobalLimitKBps > 0)
        {
            int at = args.IndexOf("server");
            args.Insert(at, "--ratelimit-download");
            args.Insert(at + 1, (_s.GlobalLimitKBps * 1024).ToString());
        }
        var psi = new ProcessStartInfo(AppPaths.RqbitExe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = AppPaths.DataDir,
        };
        psi.Environment["RQBIT_HTTP_BASIC_AUTH_USERPASS"] = "tyt:" + Secret;
        foreach (var a in args) psi.ArgumentList.Add(a);
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("rqbit 引擎启动失败");
        Log.Write($"rqbit started pid={_proc.Id} api=127.0.0.1:{Port} listen={ListenPort} utp=on peerLimit={(_s.Extreme ? 300 : 100)}");

        for (int i = 0; i < 150; i++)
        {
            if (_proc.HasExited)
                throw new InvalidOperationException($"rqbit 引擎退出 code={_proc.ExitCode}，看 logs/rqbit.log");
            try
            {
                var v = await GetJsonAsync("/");
                StartupTime = sw.Elapsed;
                Log.Write($"rqbit api ready in {sw.ElapsedMilliseconds} ms version={S(v, "version")}");
                return;
            }
            catch { await Task.Delay(100); }
        }
        throw new TimeoutException("rqbit 引擎启动超时");
    }

    private HttpRequestMessage Req(HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
        r.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("tyt:" + Secret)));
        return r;
    }

    private async Task<JsonElement> SendJsonAsync(HttpRequestMessage req, int timeoutSec = 30)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        using var resp = await _http.SendAsync(req, cts.Token);
        var text = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"rqbit API {(int)resp.StatusCode}: {Trim(text)}");
        if (string.IsNullOrWhiteSpace(text)) text = "{}";
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private Task<JsonElement> GetJsonAsync(string path) => SendJsonAsync(Req(HttpMethod.Get, path));
    private Task<JsonElement> PostJsonAsync(string path, HttpContent? content = null, int timeoutSec = 30)
    {
        var r = Req(HttpMethod.Post, path);
        r.Content = content ?? new ByteArrayContent(Array.Empty<byte>());
        return SendJsonAsync(r, timeoutSec);
    }

    private static string S(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
    private static long L(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt64() : 0;
    private static bool B(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    private static double D(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : 0;

    public static string SanitizeFolder(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "torrent" : name;
    }

    private static bool LooksLikeFileName(string dn)
    {
        var ext = Path.GetExtension(dn).ToLowerInvariant();
        return ext.Length is >= 2 and <= 6 && ext != ".torrent" &&
               dn[..^ext.Length].Length > 0 && !dn.Contains(' ');
    }

    /// <summary>Add magnet. Blocks until metadata is fetched (rqbit API semantics) — callers
    /// show a pending placeholder. Trackers from settings go via --trackers-filename; explicit
    /// override trackers and web seeds are appended as tr/ws params.</summary>
    public async Task<int> AddMagnetAsync(string magnet, string? dir = null,
        IEnumerable<string>? backupLinks = null, IEnumerable<string>? trackers = null,
        string? outputFolderOverride = null, int timeoutSec = 180)
    {
        var m = magnet.Trim();
        foreach (var tr in trackers ?? Enumerable.Empty<string>())
            if (!m.Contains(Uri.EscapeDataString(tr))) m += "&tr=" + Uri.EscapeDataString(tr.Trim());
        foreach (var b in backupLinks ?? Enumerable.Empty<string>())
            if (b.Trim().StartsWith("http")) m += "&ws=" + Uri.EscapeDataString(b.Trim());
        var saveDir = string.IsNullOrWhiteSpace(dir) ? _s.SaveDir : dir;
        string output = outputFolderOverride ?? saveDir;
        if (outputFolderOverride == null)
        {
            var dn = Links.MagnetName(m);
            if (!string.IsNullOrWhiteSpace(dn) && !LooksLikeFileName(dn))
                output = Path.Combine(saveDir, SanitizeFolder(dn));
        }
        Directory.CreateDirectory(output);
        var q = $"?overwrite=true&output_folder={Uri.EscapeDataString(output)}";
        Log.Write($"rqbit add magnet name={Links.MagnetName(m)} output={output}");
        var r = await PostJsonAsync("/torrents" + q,
            new StringContent(m, Encoding.UTF8, "text/plain"), timeoutSec);
        int id = (int)L(r, "id");
        Log.Write($"rqbit magnet added id={id}");
        return id;
    }

    public async Task<int> AddTorrentAsync(byte[] torrent, string? dir = null,
        IReadOnlyCollection<int>? selectOnly0 = null, string? outputFolderOverride = null)
    {
        var saveDir = string.IsNullOrWhiteSpace(dir) ? _s.SaveDir : dir;
        string output = outputFolderOverride ?? saveDir;
        if (outputFolderOverride == null)
        {
            try
            {
                var (name, files) = TorrentFile.Parse(torrent);
                if (files.Count > 1) output = Path.Combine(saveDir, SanitizeFolder(name));
            }
            catch (Exception ex) { Log.Write("rqbit torrent parse for output folder: " + ex.Message); }
        }
        Directory.CreateDirectory(output);
        var q = $"?overwrite=true&output_folder={Uri.EscapeDataString(output)}";
        var r = await PostJsonAsync("/torrents" + q, new ByteArrayContent(torrent), 60);
        int id = (int)L(r, "id");
        Log.Write($"rqbit torrent added id={id} output={output}");
        if (selectOnly0 is { Count: > 0 })
            await SelectFilesAsync(id, selectOnly0);
        return id;
    }

    public async Task SelectFilesAsync(int id, IEnumerable<int> only0)
    {
        var body = JsonSerializer.Serialize(new { only_files = only0.ToArray() });
        // rqbit rejects file selection while the torrent is still
        // initializing; retry until it is ready (real users hit this too
        // when selecting files right after adding)
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await PostJsonAsync($"/torrents/{id}/update_only_files",
                    new StringContent(body, Encoding.UTF8, "application/json"));
                break;
            }
            catch (InvalidOperationException ex) when (attempt < 60 && ex.Message.Contains("initializing"))
            {
                await Task.Delay(500);
            }
        }
        Log.Write($"rqbit select files id={id} only=[{string.Join(",", only0)}]");
    }

    public Task PauseAsync(int id) => PostJsonAsync($"/torrents/{id}/pause");
    public async Task ResumeAsync(int id)
    {
        try { await PostJsonAsync($"/torrents/{id}/start"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("400"))
        {
            Log.Write($"rqbit start id={id} already live (400 ignored)");
        }
    }
    public async Task RemoveAsync(int id, bool deleteFiles)
    {
        await PostJsonAsync($"/torrents/{id}/{(deleteFiles ? "delete" : "forget")}");
        Log.Write($"rqbit removed id={id} deleteFiles={deleteFiles}");
    }

    /// <summary>Per-task 加速 for rqbit: rewrite tracker file + pause/start cycle to force
    /// tracker re-announce and fresh peer connections, then resume.</summary>
    public async Task AccelerateAsync(TaskInfo t)
    {
        _ = TrackersFile; // refresh on disk for next engine start
        int id = int.Parse(t.Gid);
        if (t.Status != "complete")
        {
            try { await PauseAsync(id); } catch { }
            await Task.Delay(300);
        }
        await ResumeAsync(id);
        Log.Write($"rqbit accelerate id={id} (tracker re-announce cycle)");
    }

    public async Task<(long routing, long routing6)> DhtStatsAsync()
    {
        try
        {
            var d = await GetJsonAsync("/dht/stats");
            return (L(d, "routing_table_size"), L(d, "routing_table_size_v6"));
        }
        catch { return (0, 0); }
    }

    public async Task<List<TaskInfo>> ListAsync()
    {
        var list = new List<TaskInfo>();
        var root = await GetJsonAsync("/torrents");
        if (!root.TryGetProperty("torrents", out var arr)) return list;
        foreach (var item in arr.EnumerateArray())
        {
            int id = (int)L(item, "id");
            try { list.Add(await StatusAsync(id, item)); }
            catch (Exception ex) { Log.Write($"rqbit status id={id} failed: {ex.Message}"); }
        }
        return list;
    }

    public async Task<TaskInfo> StatusAsync(int id, JsonElement? listItem = null)
    {
        var details = await GetJsonAsync($"/torrents/{id}");
        var stats = await GetJsonAsync($"/torrents/{id}/stats/v1");
        var t = new TaskInfo
        {
            Engine = "rqbit",
            Gid = id.ToString(),
            IsBt = true,
            Name = S(details, "name"),
            InfoHash = S(details, "info_hash"),
            Dir = S(details, "output_folder"),
            Total = L(stats, "total_bytes"),
            Completed = L(stats, "progress_bytes"),
        };
        string state = S(stats, "state");
        bool finished = B(stats, "finished");
        t.Status = state switch
        {
            "paused" => "paused",
            "live" => finished && t.Total > 0 && t.Completed >= t.Total ? "active" : "active",
            "error" => "error",
            _ => finished ? "complete" : "waiting",
        };
        if (finished && state != "live" && state != "paused") t.Status = "complete";
        if (stats.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            t.Status = "error";

        var fileProgress = new List<long>();
        if (stats.TryGetProperty("file_progress", out var fp))
            foreach (var x in fp.EnumerateArray()) fileProgress.Add(x.GetInt64());

        if (details.TryGetProperty("files", out var files))
        {
            int i = 0;
            foreach (var f in files.EnumerateArray())
            {
                var comps = new List<string>();
                if (f.TryGetProperty("components", out var cs))
                    foreach (var c in cs.EnumerateArray()) comps.Add(c.GetString() ?? "");
                if (comps.Count == 0) comps.Add(S(f, "name"));
                var path = Path.Combine(new[] { t.Dir }.Concat(comps).ToArray());
                bool included = B(f, "included");
                long done = i < fileProgress.Count ? fileProgress[i] : 0;
                t.Files.Add((i, path, L(f, "length"), included, done));
                if (t.Path == "" && included) t.Path = path;
                i++;
            }
        }
        if (t.Path == "" && t.Files.Count > 0) t.Path = t.Files[0].path;
        if (t.Name == "") t.Name = "磁力任务（获取信息中）";
        t.Link = "magnet:?xt=urn:btih:" + t.InfoHash +
                 (t.Name != "" ? "&dn=" + Uri.EscapeDataString(t.Name) : "");

        if (stats.TryGetProperty("live", out var live) && live.ValueKind == JsonValueKind.Object)
        {
            if (live.TryGetProperty("download_speed", out var ds))
                t.Speed = (long)(D(ds, "mbps") * 1024 * 1024);
            if (live.TryGetProperty("upload_speed", out var us))
                t.UploadSpeed = (long)(D(us, "mbps") * 1024 * 1024);
            if (live.TryGetProperty("snapshot", out var snap) &&
                snap.TryGetProperty("peer_stats", out var ps))
            {
                t.Connections = (int)L(ps, "live");
                t.Seeders = (int)L(ps, "live_seeders");
                t.SeenPeers = (int)L(ps, "seen");
            }
        }
        return t;
    }

    public async Task ShutdownAsync()
    {
        if (_proc == null) return;
        int pid = _proc.Id;
        try { _proc.Kill(entireProcessTree: true); } catch { }
        if (!_proc.WaitForExit(5000))
            Log.Write("rqbit did not exit in 5s after kill");
        Log.Write($"rqbit exited pid={pid} hasExited={_proc.HasExited}");
        _proc = null;
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        try { ShutdownAsync().GetAwaiter().GetResult(); } catch { }
        _http.Dispose();
    }
}
