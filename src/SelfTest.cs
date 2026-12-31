using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TytDownloader;

/// <summary>
/// CI self-test: drives the real packaged app code paths (DownloadManager facade +
/// bundled aria2c.exe for http, bundled rqbit.exe for BT/magnet).
/// Local throttled HTTP server, local tracker + seeding aria2, legacy migration,
/// restart recovery, and a public Debian torrent peer probe.
/// </summary>
public static class SelfTest
{
    private static readonly List<string> Lines = new();
    private static int _fail;
    private static string _outDir = "";
    public static Process? SeedProc;
    public static DownloadManager? CurrentMgr;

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
    private static string HashFile(string p)
    {
        // engines keep seeding files open; read with sharing + retry
        for (int i = 0; ; i++)
        {
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return Hash(ms.ToArray());
            }
            catch (IOException) when (i < 10) { Thread.Sleep(500); }
        }
    }

    private static (string engine, string gid) SplitKey(string key)
    {
        var i = key.IndexOf(':');
        return (key[..i], key[(i + 1)..]);
    }

    private static async Task<bool> WaitComplete(DownloadManager m, string key, int timeoutSec)
    {
        var (engine, gid) = SplitKey(key);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            var t = await m.StatusAsync(engine, gid);
            if (t == null) return false;
            if (t.Status == "error") { Log.Write("task error " + key); return false; }
            if (t.FollowedBy.Count > 0) gid = t.FollowedBy[0]; // aria2 magnet metadata -> real task
            else if (t.Status == "complete") return true;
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

        // ---------- unit: xunlei handoff + firewall commands ----------
        var xlUrl = Xunlei.BuildThunderUrl("magnet:?xt=urn:btih:ABC&dn=x");
        Check("xunlei-thunder-url-roundtrip",
            xlUrl.StartsWith("thunder://") && Links.Decode(xlUrl) == "magnet:?xt=urn:btih:ABC&dn=x", xlUrl);
        var (xlOk, xlMsg) = Xunlei.Send("magnet:?xt=urn:btih:ABC", exeOverride: "");
        Check("xunlei-not-installed-msg", !xlOk && xlMsg.Contains("未检测到迅雷"), xlMsg);
        Check("xunlei-detect-no-crash", true, "detected=" + (Xunlei.Detect() ?? "null"));
        var fwCmds = Firewall.BuildAddCommands(new[]
            { @"C:\app\tyt-downloader.exe", @"C:\app\aria2\aria2c.exe", @"C:\app\rqbit\rqbit.exe" });
        Check("firewall-commands", fwCmds.Count == 3 && fwCmds.All(c =>
            c.Contains("dir=in") && c.Contains("action=allow") && c.Contains("protocol=any")
            && c.Contains("program=")), string.Join(" | ", fwCmds));
        var fwStatus = Firewall.Status();
        Check("firewall-status-detect", fwStatus.detail.Contains("放行"), fwStatus.detail);
        Check("rqbit-exe-bundled", File.Exists(AppPaths.RqbitExe), AppPaths.RqbitExe);
        Check("aria2-exe-bundled", File.Exists(AppPaths.Aria2Exe), AppPaths.Aria2Exe);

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
        var mgr = new DownloadManager(settings); CurrentMgr = mgr;
        await mgr.StartAsync();
        Check("aria2-start", mgr.Aria.Running, $"pid={mgr.Aria.ProcessId} startupMs={mgr.Aria.StartupTime.TotalMilliseconds:0}");
        Check("rqbit-start", mgr.Rq.Running, $"pid={mgr.Rq.ProcessId} startupMs={mgr.Rq.StartupTime.TotalMilliseconds:0}");
        Check("cold-start-under-10s", mgr.Aria.StartupTime.TotalSeconds < 10 && mgr.Rq.StartupTime.TotalSeconds < 10,
            $"aria2={mgr.Aria.StartupTime.TotalMilliseconds:0}ms rqbit={mgr.Rq.StartupTime.TotalMilliseconds:0}ms");

        // HTTP download + pause/resume + hash (via facade routing to aria2)
        server.ThrottleBytesPerSec = 256 * 1024;
        var key = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/a.bin", paused: true);
        var gid = SplitKey(key).gid;
        Check("http-routed-aria2", key.StartsWith("aria2:"), key);
        await mgr.Aria.ChangeOptionAsync(gid, new() { ["split"] = "2", ["max-connection-per-server"] = "2" });
        await mgr.Aria.ResumeAsync(gid);
        await Task.Delay(800);
        await mgr.Aria.PauseAsync(gid);
        await Task.Delay(600);
        var paused = await mgr.Aria.StatusAsync(gid);
        Check("http-pause", paused?.Status == "paused", paused?.Status ?? "null");
        await mgr.Aria.ResumeAsync(gid);
        bool done = await WaitComplete(mgr, key, 60);
        var dlA = Path.Combine(settings.SaveDir, "a.bin");
        var stA = await mgr.Aria.StatusAsync(gid);
        Check("http-download-hash", done && File.Exists(dlA) && HashFile(dlA) == Hash(fileA),
            $"done={done} status={stA?.Status} total={stA?.Total} completed={stA?.Completed} path={stA?.Path} exists={File.Exists(dlA)}");

        // ---------- acceleration proof: per-connection throttle, 1 conn vs multi ----------
        server.ThrottleBytesPerSec = 1024 * 1024;
        var dir1 = Path.Combine(work, "one"); Directory.CreateDirectory(dir1);
        var sw1 = Stopwatch.StartNew();
        var k1 = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/big.bin", dir1, paused: true);
        await mgr.Aria.ChangeOptionAsync(SplitKey(k1).gid, new() { ["split"] = "1", ["max-connection-per-server"] = "1" });
        await mgr.Aria.ResumeAsync(SplitKey(k1).gid);
        bool d1 = await WaitComplete(mgr, k1, 90);
        sw1.Stop();
        var dirN = Path.Combine(work, "multi"); Directory.CreateDirectory(dirN);
        var swN = Stopwatch.StartNew();
        var kN = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/big.bin", dirN);
        bool dN = await WaitComplete(mgr, kN, 90);
        swN.Stop();
        Check("accel-files-ok", d1 && dN
            && File.Exists(Path.Combine(dir1, "big.bin")) && HashFile(Path.Combine(dir1, "big.bin")) == Hash(fileBig)
            && File.Exists(Path.Combine(dirN, "big.bin")) && HashFile(Path.Combine(dirN, "big.bin")) == Hash(fileBig),
            $"d1={d1} dN={dN}");
        Check("accel-multi-faster", swN.Elapsed < sw1.Elapsed * 0.6,
            $"1conn={sw1.Elapsed.TotalSeconds:0.0}s multi16={swN.Elapsed.TotalSeconds:0.0}s (server throttles each connection to 1MB/s)");
        server.ThrottleBytesPerSec = 0;

        // ---------- BT via rqbit: local tracker + seeding aria2 ----------
        var btRoot = "tyt-test-pack";
        var btA = RandomBytes(2 * 1024 * 1024, 3);
        var btB = RandomBytes(2 * 1024 * 1024, 4);
        var tracker = new TestTracker();
        tracker.Start();
        var torrent = MakeTorrent(btRoot, new[] { ("a.bin", btA), ("b.bin", btB) },
            $"http://127.0.0.1:{tracker.Port}/announce", 64 * 1024, out var infoHashHex);
        var parsed = TorrentFile.Parse(torrent);
        Check("torrent-parse", parsed.name == btRoot && parsed.files.Count == 2);
        Check("torrent-infohash", TorrentFile.InfoHashHex(torrent) == infoHashHex, infoHashHex);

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
            "--seed-time=900", "--check-integrity=true", "--quiet=true",
            "--max-overall-upload-limit=1M", torrentPath,
        }) seedPsi.ArgumentList.Add(a);
        var seedProc = Process.Start(seedPsi)!; SeedProc = seedProc;
        await Task.Delay(3000);
        Check("seed-aria2-running", !seedProc.HasExited, $"pid={seedProc.Id}");

        var btDir = Path.Combine(work, "bt-dl"); Directory.CreateDirectory(btDir);
        var magnet = $"magnet:?xt=urn:btih:{infoHashHex}&dn={btRoot}&tr=" +
                     Uri.EscapeDataString($"http://127.0.0.1:{tracker.Port}/announce");
        var kBt = await mgr.AddLinkAsync(magnet, btDir, trackers: new[] { $"http://127.0.0.1:{tracker.Port}/announce" });
        Check("bt-routed-rqbit", kBt.StartsWith("rqbit:"), kBt);
        bool btDone = await WaitComplete(mgr, kBt, 120);
        var btOutA = Path.Combine(btDir, btRoot, "a.bin");
        var btOutB = Path.Combine(btDir, btRoot, "b.bin");
        var btTask = await mgr.StatusAsync("rqbit", SplitKey(kBt).gid);
        Check("rqbit-magnet-download-hash", btDone && File.Exists(btOutA) && File.Exists(btOutB)
            && HashFile(btOutA) == Hash(btA) && HashFile(btOutB) == Hash(btB),
            $"done={btDone} peers={btTask?.Connections} seeders={btTask?.Seeders} seen={btTask?.SeenPeers} progress={btTask?.Completed}/{btTask?.Total}");

        // rqbit pause/resume
        await mgr.PauseAsync(btTask!);
        await Task.Delay(600);
        var pausedBt = await mgr.StatusAsync("rqbit", SplitKey(kBt).gid);
        Check("rqbit-pause", pausedBt?.Status == "paused", pausedBt?.Status ?? "null");
        await mgr.ResumeAsync(pausedBt!);
        await Task.Delay(600);
        var resumedBt = await mgr.StatusAsync("rqbit", SplitKey(kBt).gid);
        Check("rqbit-resume", resumedBt?.Status == "active", resumedBt?.Status ?? "null");
        await mgr.RemoveAsync(resumedBt!, deleteFiles: false);
        await Task.Delay(500);

        // file selection via rqbit: only a.bin
        var selDir = Path.Combine(work, "bt-sel"); Directory.CreateDirectory(selDir);
        var kSel = await mgr.AddTorrentAsync(torrent, selDir, selectOnly0: new[] { 0 });
        bool selDone = await WaitComplete(mgr, kSel, 120);
        var selTask = await mgr.StatusAsync("rqbit", SplitKey(kSel).gid);
        var selA = Path.Combine(selDir, btRoot, "a.bin");
        long bProgress = selTask?.Files.Count > 1 ? selTask.Files[1].completed : -1;
        Check("rqbit-select-file", selDone && File.Exists(selA) && HashFile(selA) == Hash(btA) && bProgress == 0,
            $"done={selDone} bProgress={bProgress} total={selTask?.Total}");
        await mgr.RemoveAsync(selTask!, deleteFiles: false);
        await Task.Delay(500);

        // ---------- legacy migration: aria2 BT partial -> rqbit ----------
        var migDir = Path.Combine(work, "mig-dl"); Directory.CreateDirectory(migDir);
        var legacyGid = await mgr.Aria.AddTorrentAsync(torrent, migDir,
            trackers: new[] { $"http://127.0.0.1:{tracker.Port}/announce" });
        long partial = 0;
        for (int i = 0; i < 40 && partial == 0; i++)
        {
            await Task.Delay(500);
            var lt = await mgr.Aria.StatusAsync(legacyGid);
            if (lt != null) partial = lt.Completed;
            if (lt != null && lt.Total > 0 && lt.Completed >= lt.Total) break;
        }
        Check("legacy-aria2-bt-partial", partial > 0, $"partial={partial}");
        var (migrated, kept) = await mgr.MigrateLegacyBtAsync(timeoutSec: 60, trackers: new[] { $"http://127.0.0.1:{tracker.Port}/announce" });
        Check("legacy-migration", migrated >= 1, $"migrated={migrated} kept={kept}");
        var afterMig = await mgr.ListAsync();
        var migTask = afterMig.FirstOrDefault(t => t.Engine == "rqbit" && t.InfoHash == infoHashHex);
        bool migDone = migTask != null && await WaitComplete(mgr, "rqbit:" + migTask.Gid, 120);
        var migA = Path.Combine(migDir, btRoot, "a.bin");
        var migB = Path.Combine(migDir, btRoot, "b.bin");
        bool ariaBtGone = !afterMig.Any(t => t.Engine == "aria2" && t.IsBt);
        Check("legacy-migration-hash", migDone && File.Exists(migA) && File.Exists(migB)
            && HashFile(migA) == Hash(btA) && HashFile(migB) == Hash(btB) && ariaBtGone,
            $"done={migDone} ariaBtGone={ariaBtGone} rqbitTask={migTask?.Gid}");

        // ---------- restart recovery (both engines) ----------
        server.ThrottleBytesPerSec = 512 * 1024;
        var kRe = await mgr.AddLinkAsync($"http://127.0.0.1:{server.Port}/restart.bin", paused: true);
        await Task.Delay(500);
        int ariaPid = mgr.Aria.ProcessId, rqPid = mgr.Rq.ProcessId;
        await mgr.ShutdownAsync();
        Check("shutdown-no-residual", !IsAlive(ariaPid) && !IsAlive(rqPid),
            $"aria2pid={ariaPid} rqbitpid={rqPid}");
        mgr.Dispose();

        var mgr2 = new DownloadManager(settings); CurrentMgr = mgr2;
        await mgr2.StartAsync();
        await Task.Delay(1500);
        var restored = await mgr2.ListAsync();
        var reTask = restored.FirstOrDefault(t => t.Link.Contains("restart.bin") || t.Name == "restart.bin");
        var rqRestored = restored.FirstOrDefault(t => t.Engine == "rqbit" && t.InfoHash == infoHashHex);
        Check("restart-task-restored", reTask != null && rqRestored != null,
            "tasks=" + string.Join(",", restored.Select(t => t.Engine + ":" + t.Name + ":" + t.Status)));
        if (reTask != null)
        {
            server.ThrottleBytesPerSec = 0;
            try { await mgr2.ResumeAsync(reTask); } catch { }
            bool reDone = await WaitComplete(mgr2, reTask.Engine + ":" + reTask.Gid, 60);
            var reFile = Path.Combine(settings.SaveDir, "restart.bin");
            Check("restart-resume-hash", reDone && File.Exists(reFile) && HashFile(reFile) == Hash(fileA));
        }

        // ---------- public torrent probe: real peers or evidence ----------
        await PublicProbeAsync(mgr2, work);

        int pidA2 = mgr2.Aria.ProcessId, pidR2 = mgr2.Rq.ProcessId;
        await mgr2.ShutdownAsync();
        Check("shutdown2-no-residual", !IsAlive(pidA2) && !IsAlive(pidR2));
        mgr2.Dispose();

        try { seedProc.Kill(entireProcessTree: true); } catch { }
        server.Stop(); tracker.Stop();
    }

    private static async Task PublicProbeAsync(DownloadManager mgr, string work)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var listing = await http.GetStringAsync(
                "https://cdimage.debian.org/debian-cd/current/amd64/bt-cd/");
            var m = Regex.Match(listing, @"debian-[0-9.]+-amd64-netinst\.iso\.torrent");
            if (!m.Success) { Check("public-probe-peers", false, "debian listing parse failed"); return; }
            var torrentBytes = await http.GetByteArrayAsync(
                "https://cdimage.debian.org/debian-cd/current/amd64/bt-cd/" + m.Value);
            var hash = TorrentFile.InfoHashHex(torrentBytes);
            var name = m.Value.Replace(".torrent", "");
            var magnet = $"magnet:?xt=urn:btih:{hash}&dn={Uri.EscapeDataString(name)}" +
                         "&tr=" + Uri.EscapeDataString("http://bttracker.debian.org:6969/announce");
            var probeDir = Path.Combine(work, "probe"); Directory.CreateDirectory(probeDir);
            Log.Write($"public-probe start {name} hash={hash}");
            var key = await mgr.AddLinkAsync(magnet, probeDir);
            var gid = SplitKey(key).gid;
            int maxPeers = 0, maxSeeders = 0, maxSeen = 0;
            long maxBytes = 0;
            for (int i = 0; i < 15; i++)
            {
                await Task.Delay(5000);
                var t = await mgr.StatusAsync("rqbit", gid);
                if (t == null) break;
                maxPeers = Math.Max(maxPeers, t.Connections);
                maxSeeders = Math.Max(maxSeeders, t.Seeders);
                maxSeen = Math.Max(maxSeen, t.SeenPeers);
                maxBytes = Math.Max(maxBytes, t.Completed);
                var (dht, dht6) = await mgr.Rq.DhtStatsAsync();
                Log.Write($"public-probe t={(i + 1) * 5}s peers={t.Connections} seeders={t.Seeders} seen={t.SeenPeers} bytes={t.Completed} speed={t.Speed} dht={dht}/{dht6}");
                if (t.Completed > 200L * 1024 * 1024) break;
            }
            var (dhtFinal, dht6Final) = await mgr.Rq.DhtStatsAsync();
            Check("public-probe-peers", maxPeers > 0 || maxBytes > 0,
                $"{name} maxPeers={maxPeers} maxSeeders={maxSeeders} maxSeen={maxSeen} bytes={maxBytes} dhtRouting={dhtFinal}/{dht6Final}");
            var probeTask = await mgr.StatusAsync("rqbit", gid);
            if (probeTask != null) await mgr.RemoveAsync(probeTask, deleteFiles: true);
        }
        catch (Exception ex)
        {
            Check("public-probe-peers", false, "probe exception: " + ex.Message);
        }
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
