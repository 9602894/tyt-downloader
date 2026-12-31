using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TytDownloader;

/// <summary>
/// CI self-test: drives the real packaged app code paths (Aria2Manager + bundled aria2c.exe).
/// Local throttled HTTP server, local BT tracker + second aria2 seeding, restart recovery.
/// </summary>
public static class SelfTest
{
    private static readonly List<string> Lines = new();
    private static int _fail;
    private static string _outDir = "";
    public static Process? SeedProc;
    public static Aria2Manager? CurrentMgr;

    private static void Check(string name, bool ok, string detail = "")
    {
        Lines.Add($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
        Console.WriteLine(Lines[^1]);
        try { File.WriteAllLines(Path.Combine(_outDir, "selftest-result.txt"), Lines); } catch { }
        if (!ok) _fail++;
    }

    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        _outDir = outDir;
        try { RunAsync(outDir).GetAwaiter().GetResult(); }
        catch (Exception ex) { Check("selftest-crash", false, ex.ToString()); }
        finally { try { SeedProc?.Kill(entireProcessTree: true); } catch { } try { CurrentMgr?.Dispose(); } catch { } }
        Lines.Add(_fail == 0 ? "ALL PASS" : $"FAILURES={_fail}");
        File.WriteAllLines(Path.Combine(outDir, "selftest-result.txt"), Lines);
        return _fail == 0 ? 0 : 1;
    }

    private static byte[] RandomBytes(int n, int seed)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }
    private static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    private static string HashFile(string p) => Hash(File.ReadAllBytes(p));

    private static async Task<bool> WaitComplete(Aria2Manager m, string gid, int timeoutSec)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            var t = await m.StatusAsync(gid);
            if (t == null) return false;
            if (t.Status == "error") { Log.Write("task error gid=" + gid); return false; }
            if (t.FollowedBy.Count > 0) gid = t.FollowedBy[0]; // magnet metadata -> real task
            else if (t.Status == "complete") return true;
            // BT finished downloading but seeding: aria2 keeps status=active
            else if (t.IsBt && t.Total > 0 && t.Completed >= t.Total) return true;
            await Task.Delay(400);
        }
        return false;
    }

    private static async Task RunAsync(string outDir)
    {
        // ---------- unit: link decoding / classification / mirrors ----------
        string thunder = "thunder://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("AAhttps://example.com/a.zipZZ"));
        Check("thunder-decode", Links.Decode(thunder) == "https://example.com/a.zip", Links.Decode(thunder));
        string qqdl = "qqdl://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("https://example.com/b.iso"));
        Check("qqdl-decode", Links.Decode(qqdl) == "https://example.com/b.iso");
        string fg = "flashget://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("[FLASHGET]https://example.com/c.rar[FLASHGET]"));
        Check("flashget-decode", Links.Decode(fg) == "https://example.com/c.rar", Links.Decode(fg));
        Check("magnet-parse", Links.MagnetHash("magnet:?xt=urn:btih:ABCDEF0123456789ABCDEF0123456789ABCDEF01&dn=test") != null
                              && Links.MagnetName("magnet:?xt=urn:btih:X&dn=hello%20world") == "hello world");
        var rw = Mirrors.Rewrite("https://github.com/9602894/tyt-downloader/releases/download/v1/x.exe");
        Check("github-mirror-rewrite", rw.Count == 8 && rw.All(u => u.EndsWith("https://github.com/9602894/tyt-downloader/releases/download/v1/x.exe")), $"count={rw.Count}");
        Check("non-github-no-mirror", Mirrors.Rewrite("https://example.com/x.exe").Count == 0);
        try { Links.EnsureSupported("ed2k://|file|a.iso|123|ABC|/"); Check("ed2k-unsupported-msg", false, "no exception"); }
        catch (UnsupportedLinkException ex) { Check("ed2k-unsupported-msg", ex.Message.Contains("暂不支持")); }
        try { Links.EnsureSupported("https://example.com/live.m3u8"); Check("m3u8-unsupported-msg", false, "no exception"); }
        catch (UnsupportedLinkException ex) { Check("m3u8-unsupported-msg", ex.Message.Contains("暂不支持")); }
        Check("builtin-trackers", Trackers.Builtin.Length >= 20, $"count={Trackers.Builtin.Length}");

        // ---------- local HTTP server (range + per-connection throttle) ----------
        var work = Path.Combine(Path.GetFullPath(outDir), "work");
        Directory.CreateDirectory(work);
        var fileA = RandomBytes(4 * 1024 * 1024, 1);
        var fileBig = RandomBytes(12 * 1024 * 1024, 2);
        var server = new TestHttpServer(new Dictionary<string, byte[]>
        {
            ["/a.bin"] = fileA, ["/big.bin"] = fileBig, ["/restart.bin"] = fileA,
        });
        server.Start();
        Check("http-server", true, $"port={server.Port}");

        var settings = new Settings
        {
            SaveDir = Path.Combine(work, "dl"),
            Mode = "extreme", GithubMirror = false, ClipboardWatch = false,
        };
        var mgr = new Aria2Manager(settings); CurrentMgr = mgr;
        await mgr.StartAsync();
        Check("aria2-start", mgr.Running, $"pid={mgr.ProcessId} startupMs={mgr.StartupTime.TotalMilliseconds:0}");
        Check("cold-start-under-10s", mgr.StartupTime.TotalSeconds < 10, $"{mgr.StartupTime.TotalMilliseconds:0}ms");

        // HTTP download + pause/resume + hash
        server.ThrottleBytesPerSec = 256 * 1024; // per connection; limit split so it cannot finish before pause
        var gid = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/a.bin", paused: true);
        await mgr.ChangeOptionAsync(gid, new() { ["split"] = "2", ["max-connection-per-server"] = "2" });
        await mgr.ResumeAsync(gid);
        await Task.Delay(800);
        await mgr.PauseAsync(gid);
        await Task.Delay(600);
        var paused = await mgr.StatusAsync(gid);
        Check("http-pause", paused?.Status == "paused", paused?.Status ?? "null");
        await mgr.ResumeAsync(gid);
        bool done = await WaitComplete(mgr, gid, 60);
        var dlA = Path.Combine(settings.SaveDir, "a.bin");
        var stA = await mgr.StatusAsync(gid);
        Check("http-download-hash", done && File.Exists(dlA) && HashFile(dlA) == Hash(fileA),
            $"done={done} status={stA?.Status} total={stA?.Total} completed={stA?.Completed} path={stA?.Path} exists={File.Exists(dlA)}");

        // ---------- acceleration proof: per-connection throttle, 1 conn vs multi ----------
        server.ThrottleBytesPerSec = 1024 * 1024; // 1 MB/s per connection
        var dir1 = Path.Combine(work, "one"); Directory.CreateDirectory(dir1);
        var sw1 = Stopwatch.StartNew();
        var g1 = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/big.bin", dir1, paused: true);
        await mgr.ChangeOptionAsync(g1, new() { ["split"] = "1", ["max-connection-per-server"] = "1" });
        await mgr.ResumeAsync(g1);
        bool d1 = await WaitComplete(mgr, g1, 90);
        sw1.Stop();
        var dirN = Path.Combine(work, "multi"); Directory.CreateDirectory(dirN);
        var swN = Stopwatch.StartNew();
        var gN = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/big.bin", dirN);
        bool dN = await WaitComplete(mgr, gN, 90);
        swN.Stop();
        var st1 = await mgr.StatusAsync(g1); var stN = await mgr.StatusAsync(gN);
        Check("accel-files-ok", d1 && dN
            && File.Exists(Path.Combine(dir1, "big.bin")) && HashFile(Path.Combine(dir1, "big.bin")) == Hash(fileBig)
            && File.Exists(Path.Combine(dirN, "big.bin")) && HashFile(Path.Combine(dirN, "big.bin")) == Hash(fileBig),
            $"d1={d1} st1={st1?.Status}/{st1?.Completed}/{st1?.Total} dN={dN} stN={stN?.Status}/{stN?.Completed}/{stN?.Total}");
        Check("accel-multi-faster", swN.Elapsed < sw1.Elapsed * 0.6,
            $"1conn={sw1.Elapsed.TotalSeconds:0.0}s multi16={swN.Elapsed.TotalSeconds:0.0}s (server throttles each connection to 1MB/s)");

        // ---------- BT: local tracker + seeding aria2, magnet download ----------
        server.ThrottleBytesPerSec = 0;
        var btRoot = "tyt-test-pack";
        var btA = RandomBytes(2 * 1024 * 1024, 3);
        var btB = RandomBytes(2 * 1024 * 1024, 4);
        var tracker = new TestTracker();
        tracker.Start();
        var torrent = MakeTorrent(btRoot, new[] { ("a.bin", btA), ("b.bin", btB) },
            $"http://127.0.0.1:{tracker.Port}/announce", 64 * 1024, out var infoHashHex);
        var parsed = TorrentFile.Parse(torrent);
        Check("torrent-parse", parsed.name == btRoot && parsed.files.Count == 2);

        var seedDir = Path.Combine(work, "seed");
        Directory.CreateDirectory(Path.Combine(seedDir, btRoot));
        File.WriteAllBytes(Path.Combine(seedDir, btRoot, "a.bin"), btA);
        File.WriteAllBytes(Path.Combine(seedDir, btRoot, "b.bin"), btB);
        var torrentPath = Path.Combine(work, "test.torrent");
        File.WriteAllBytes(torrentPath, torrent);
        int seedPort = FreePort();
        var seedPsi = new ProcessStartInfo(AppPaths.Aria2Exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[]
        {
            $"--dir={seedDir}", $"--listen-port={seedPort}", "--enable-dht=false",
            "--enable-peer-exchange=false", "--bt-enable-lpd=false", "--seed-ratio=100",
            "--seed-time=600", "--check-integrity=true", "--quiet=true", torrentPath,
        }) seedPsi.ArgumentList.Add(a);
        var seedProc = Process.Start(seedPsi)!; SeedProc = seedProc;
        await Task.Delay(3000);
        Check("seed-aria2-running", !seedProc.HasExited, $"pid={seedProc.Id}");

        var btDir = Path.Combine(work, "bt-dl"); Directory.CreateDirectory(btDir);
        var magnet = $"magnet:?xt=urn:btih:{infoHashHex}&dn={btRoot}&tr=" +
                     Uri.EscapeDataString($"http://127.0.0.1:{tracker.Port}/announce");
        var gBt = await mgr.AddLinkAsync(magnet, btDir, trackers: new[] { $"http://127.0.0.1:{tracker.Port}/announce" });
        bool btDone = await WaitComplete(mgr, gBt, 120);
        var btOutA = Path.Combine(btDir, btRoot, "a.bin");
        var btOutB = Path.Combine(btDir, btRoot, "b.bin");
        Check("bt-magnet-download-hash", btDone && File.Exists(btOutA) && File.Exists(btOutB)
            && HashFile(btOutA) == Hash(btA) && HashFile(btOutB) == Hash(btB),
            $"done={btDone}");

        // aria2 refuses the same infohash twice: drop the magnet task (keep files) before select test
        var btTasks = await mgr.ListAsync();
        foreach (var bt in btTasks.Where(t => t.IsBt))
            await mgr.RemoveAsync(bt.Gid, deleteFiles: false);
        await Task.Delay(500);

        // file selection: only a.bin
        var selDir = Path.Combine(work, "bt-sel"); Directory.CreateDirectory(selDir);
        var gSel = await mgr.AddTorrentAsync(torrent, selDir,
            trackers: new[] { $"http://127.0.0.1:{tracker.Port}/announce" }, selectFile: "1");
        bool selDone = await WaitComplete(mgr, gSel, 120);
        var selA = Path.Combine(selDir, btRoot, "a.bin");
        var selB = Path.Combine(selDir, btRoot, "b.bin");
        bool bAbsentOrIncomplete = !File.Exists(selB) || new FileInfo(selB).Length < btB.Length;
        Check("bt-select-file", selDone && File.Exists(selA) && HashFile(selA) == Hash(btA) && bAbsentOrIncomplete,
            $"done={selDone} bExists={File.Exists(selB)}");

        // ---------- restart recovery ----------
        server.ThrottleBytesPerSec = 512 * 1024;
        var gRe = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/restart.bin", paused: true);
        await Task.Delay(500);
        int ariaPid = mgr.ProcessId;
        await mgr.ShutdownAsync();
        Check("shutdown-no-residual", !IsAlive(ariaPid), $"pid={ariaPid}");
        mgr.Dispose();

        var mgr2 = new Aria2Manager(settings); CurrentMgr = mgr2;
        await mgr2.StartAsync();
        await Task.Delay(1000);
        var restored = await mgr2.ListAsync();
        var reTask = restored.FirstOrDefault(t => t.Link.Contains("restart.bin") || t.Name == "restart.bin");
        Check("restart-task-restored", reTask != null,
            "tasks=" + string.Join(",", restored.Select(t => t.Name + ":" + t.Status)));
        if (reTask != null)
        {
            server.ThrottleBytesPerSec = 0;
            try { await mgr2.ResumeAsync(reTask.Gid); } catch { }
            bool reDone = await WaitComplete(mgr2, reTask.Gid, 60);
            var reFile = Path.Combine(settings.SaveDir, "restart.bin");
            Check("restart-resume-hash", reDone && File.Exists(reFile) && HashFile(reFile) == Hash(fileA));
        }
        int pid2 = mgr2.ProcessId;
        await mgr2.ShutdownAsync();
        Check("shutdown2-no-residual", !IsAlive(pid2));
        mgr2.Dispose();

        try { seedProc.Kill(entireProcessTree: true); } catch { }
        server.Stop(); tracker.Stop();
    }

    private static bool IsAlive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; } catch { return false; }
    }
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    // ---- torrent creation (bencode) ----
    private static byte[] MakeTorrent(string name, (string path, byte[] data)[] files,
        string announce, int pieceLen, out string infoHashHex)
    {
        var all = files.SelectMany(f => f.data).ToArray();
        var pieces = new MemoryStream();
        for (int i = 0; i < all.Length; i += pieceLen)
        {
            int n = Math.Min(pieceLen, all.Length - i);
            pieces.Write(SHA1.HashData(all.AsSpan(i, n)));
        }
        var info = new MemoryStream();
        void W(string s) { var b = Encoding.ASCII.GetBytes(s); info.Write(b); }
        void WS(string s) { var b = Encoding.UTF8.GetBytes(s); W(b.Length + ":"); info.Write(b); }
        W("d");
        WS("files"); W("l");
        foreach (var f in files)
        {
            W("d"); WS("length"); W($"i{f.data.Length}e"); WS("path"); W("l"); WS(f.path); W("e"); W("e");
        }
        W("e");
        WS("name"); WS(name);
        WS("piece length"); W($"i{pieceLen}e");
        WS("pieces"); W(pieces.Length + ":"); info.Write(pieces.ToArray());
        W("e");
        var infoBytes = info.ToArray();
        infoHashHex = Convert.ToHexString(SHA1.HashData(infoBytes)).ToLowerInvariant();

        var root = new MemoryStream();
        void RW(string s) { var b = Encoding.ASCII.GetBytes(s); root.Write(b); }
        void RWS(string s) { var b = Encoding.UTF8.GetBytes(s); RW(b.Length + ":"); root.Write(b); }
        RW("d"); RWS("announce"); RWS(announce); RWS("info"); root.Write(infoBytes); RW("e");
        return root.ToArray();
    }
}

/// <summary>HTTP/1.1 file server with Range support and per-connection throttling (for the accel proof).</summary>
public sealed class TestHttpServer
{
    private readonly Dictionary<string, byte[]> _files;
    private TcpListener? _listener;
    private bool _stop;
    public int Port { get; private set; }
    public long ThrottleBytesPerSec;
    public TestHttpServer(Dictionary<string, byte[]> files) => _files = files;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }
    public void Stop() { _stop = true; _listener?.Stop(); }

    private async Task AcceptLoop()
    {
        while (!_stop)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buf = new byte[8192];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n"))
            {
                int n = await stream.ReadAsync(buf);
                if (n == 0) return;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
            var req = sb.ToString();
            var firstLine = req.Split("\r\n")[0];
            var path = firstLine.Split(' ')[1].Split('?')[0];
            if (!_files.TryGetValue(path, out var data))
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return;
            }
            long start = 0, end = data.Length - 1;
            bool ranged = false;
            foreach (var line in req.Split("\r\n"))
            {
                if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                {
                    var spec = line[6..].Trim().Replace("bytes=", "");
                    var parts = spec.Split('-');
                    if (long.TryParse(parts[0], out var s)) start = s;
                    if (parts.Length > 1 && long.TryParse(parts[1], out var e)) end = Math.Min(e, data.Length - 1);
                    ranged = true;
                }
            }
            long len = end - start + 1;
            var head = ranged
                ? $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {start}-{end}/{data.Length}\r\nAccept-Ranges: bytes\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n"
                : $"HTTP/1.1 200 OK\r\nContent-Length: {len}\r\nAccept-Ranges: bytes\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            long sent = 0;
            var sw = Stopwatch.StartNew();
            while (sent < len)
            {
                int chunk = (int)Math.Min(64 * 1024, len - sent);
                await stream.WriteAsync(data.AsMemory((int)(start + sent), chunk));
                sent += chunk;
                long rate = ThrottleBytesPerSec;
                if (rate > 0)
                {
                    double expectSec = (double)sent / rate;
                    double delay = expectSec - sw.Elapsed.TotalSeconds;
                    if (delay > 0.005) await Task.Delay(TimeSpan.FromSeconds(delay));
                }
            }
        }
    }
}

/// <summary>Minimal HTTP BT tracker: remembers peers per info_hash, returns compact peer list.</summary>
public sealed class TestTracker
{
    private TcpListener? _listener;
    private bool _stop;
    public int Port { get; private set; }
    private readonly Dictionary<string, HashSet<int>> _peers = new();
    private readonly object _gate = new();

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }
    public void Stop() { _stop = true; _listener?.Stop(); }

    private async Task AcceptLoop()
    {
        while (!_stop)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buf = new byte[8192];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n"))
            {
                int n = await stream.ReadAsync(buf);
                if (n == 0) return;
                sb.Append(Encoding.Latin1.GetString(buf, 0, n));
            }
            var req = sb.ToString();
            var target = req.Split("\r\n")[0].Split(' ')[1];
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            string infoHash = "", portStr = "0";
            foreach (var pair in query.Split('&'))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2) continue;
                if (kv[0] == "info_hash") infoHash = Uri.UnescapeDataString(kv[1]);
                if (kv[0] == "port") portStr = kv[1];
            }
            int peerPort = int.TryParse(portStr, out var pp) ? pp : 0;
            List<int> peers;
            lock (_gate)
            {
                if (!_peers.TryGetValue(infoHash, out var set)) _peers[infoHash] = set = new HashSet<int>();
                if (peerPort > 0) set.Add(peerPort);
                peers = set.ToList();
            }
            var body = new MemoryStream();
            void W(string s) { var b = Encoding.ASCII.GetBytes(s); body.Write(b); }
            W("d8:completei1e10:incompletei1e8:intervali5e5:peers");
            W((peers.Count * 6) + ":");
            foreach (var p in peers)
            {
                body.Write(new byte[] { 127, 0, 0, 1, (byte)(p >> 8), (byte)p });
            }
            W("e");
            var payload = body.ToArray();
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head);
            await stream.WriteAsync(payload);
        }
    }
}
