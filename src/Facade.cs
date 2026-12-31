namespace TytDownloader;

/// <summary>
/// Unified task facade over both engines:
///   BT/magnet/.torrent -> rqbit (uTP/DHT/IPv6), http/https/ftp/metalink -> aria2.
/// Legacy aria2 BT tasks from v1 stay visible and keep downloading in aria2 unless
/// migrated; migration moves incomplete ones to rqbit reusing the partial files.
/// Magnet adds block on metadata inside rqbit, so a pending placeholder task is shown.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private readonly Settings _s;
    public Aria2Manager Aria { get; }
    public RqbitManager Rq { get; }
    private readonly List<TaskInfo> _pending = new();
    private readonly object _pendingGate = new();

    public DownloadManager(Settings s)
    {
        _s = s;
        Aria = new Aria2Manager(s);
        Rq = new RqbitManager(s);
    }

    public async Task StartAsync()
    {
        await Aria.StartAsync();
        try { await Rq.StartAsync(); }
        catch (Exception ex)
        {
            Log.Write("rqbit start failed (BT unavailable, http still works): " + ex.Message);
        }
    }

    public async Task<List<TaskInfo>> ListAsync()
    {
        var list = new List<TaskInfo>();
        try { list.AddRange(await Aria.ListAsync()); }
        catch (Exception ex) { Log.Write("aria2 list failed: " + ex.Message); }
        if (Rq.Running)
        {
            try { list.AddRange(await Rq.ListAsync()); }
            catch (Exception ex) { Log.Write("rqbit list failed: " + ex.Message); }
        }
        lock (_pendingGate) list.AddRange(_pending);
        return list;
    }

    public async Task<TaskInfo?> StatusAsync(string engine, string gid)
    {
        if (engine == "rqbit" && int.TryParse(gid, out var id))
        {
            try { return await Rq.StatusAsync(id); } catch { return null; }
        }
        return await Aria.StatusAsync(gid);
    }

    private void AddPending(TaskInfo t) { lock (_pendingGate) _pending.Add(t); }
    private void RemovePending(string key)
    {
        lock (_pendingGate) _pending.RemoveAll(t => t.Gid == key);
    }

    public async Task<string> AddLinkAsync(string rawLink, string? dir = null,
        bool sequential = false, bool firstLast = false, IEnumerable<string>? backupLinks = null,
        IEnumerable<string>? trackers = null, bool paused = false)
    {
        Links.EnsureSupported(rawLink);
        var link = Links.Decode(rawLink);
        var kind = Links.Classify(link);
        if (kind == "magnet")
        {
            EnsureRqbit();
            if (firstLast) Log.Write("note: 首尾块优先 rqbit 不支持，已忽略（BT 内核默认顺序下载）");
            var key = "pending-" + (Links.MagnetHash(link) ?? Guid.NewGuid().ToString("N")[..8]);
            AddPending(new TaskInfo
            {
                Engine = "pending", Gid = key, IsBt = true, Status = "waiting",
                Name = Links.MagnetName(link) ?? "磁力任务（获取信息中）",
                Link = link, Dir = dir ?? _s.SaveDir,
            });
            try
            {
                int id = await Rq.AddMagnetAsync(link, dir, backupLinks, trackers);
                if (paused) await Rq.PauseAsync(id);
                return "rqbit:" + id;
            }
            finally { RemovePending(key); }
        }
        if (kind == "torrent-url")
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await http.GetByteArrayAsync(link);
            return await AddTorrentAsync(bytes, dir, trackers: trackers, paused: paused);
        }
        return "aria2:" + await Aria.AddLinkAsync(rawLink, dir, sequential, firstLast, backupLinks, trackers, paused);
    }

    /// <param name="selectOnly0">0-based file indices to download; null = all.</param>
    public async Task<string> AddTorrentAsync(byte[] torrent, string? dir = null,
        IReadOnlyCollection<int>? selectOnly0 = null, IEnumerable<string>? trackers = null,
        bool paused = false)
    {
        EnsureRqbit();
        int id = await Rq.AddTorrentAsync(torrent, dir, selectOnly0);
        if (paused) await Rq.PauseAsync(id);
        return "rqbit:" + id;
    }

    public async Task<string> AddMetalinkAsync(byte[] metalink, string? dir = null) =>
        "aria2:" + await Aria.AddMetalinkAsync(metalink, dir);

    private void EnsureRqbit()
    {
        if (!Rq.Running)
            throw new InvalidOperationException("BT 内核 rqbit 未运行，看 logs/rqbit.log。直链下载不受影响。");
    }

    public async Task PauseAsync(TaskInfo t)
    {
        if (t.Engine == "rqbit") await Rq.PauseAsync(int.Parse(t.Gid));
        else if (t.Engine == "aria2") await Aria.PauseAsync(t.Gid);
    }
    public async Task ResumeAsync(TaskInfo t)
    {
        if (t.Engine == "rqbit") await Rq.ResumeAsync(int.Parse(t.Gid));
        else if (t.Engine == "aria2") await Aria.ResumeAsync(t.Gid);
    }
    public async Task RemoveAsync(TaskInfo t, bool deleteFiles)
    {
        if (t.Engine == "rqbit") await Rq.RemoveAsync(int.Parse(t.Gid), deleteFiles);
        else if (t.Engine == "aria2") await Aria.RemoveAsync(t.Gid, deleteFiles);
        else if (t.Engine == "pending") RemovePending(t.Gid);
    }
    public async Task AccelerateAsync(TaskInfo t)
    {
        if (t.Engine == "rqbit") await Rq.AccelerateAsync(t);
        else if (t.Engine == "aria2") await Aria.AccelerateAsync(t);
    }
    /// <summary>Indices use each task's own Files[i].index (aria2 1-based, rqbit 0-based).</summary>
    public async Task SelectFilesAsync(TaskInfo t, IReadOnlyCollection<int> indices)
    {
        if (t.Engine == "rqbit") await Rq.SelectFilesAsync(int.Parse(t.Gid), indices);
        else await Aria.ChangeOptionAsync(t.Gid, new() { ["select-file"] = string.Join(",", indices) });
    }
    public Task AddBackupUrisAsync(TaskInfo t, IEnumerable<string> uris) =>
        Aria.AddBackupUrisAsync(t.Gid, uris);

    public async Task PauseAllAsync()
    {
        try { await Aria.PauseAllAsync(); } catch { }
        if (Rq.Running)
            foreach (var t in await Rq.ListAsync())
                try { await Rq.PauseAsync(int.Parse(t.Gid)); } catch { }
    }
    public async Task ResumeAllAsync()
    {
        try { await Aria.ResumeAllAsync(); } catch { }
        if (Rq.Running)
            foreach (var t in await Rq.ListAsync())
                try { await Rq.ResumeAsync(int.Parse(t.Gid)); } catch { }
    }

    public async Task ApplyGlobalAsync()
    {
        await Aria.ApplyGlobalAsync();
        Log.Write("global options applied (rqbit peer/rate limits take effect on engine restart)");
    }

    /// <summary>
    /// Move incomplete v1 aria2 BT tasks to rqbit, reusing partial files on disk
    /// (rqbit hash-checks existing pieces and continues). On any failure the aria2
    /// task is resumed and kept — tasks never vanish on upgrade.
    /// </summary>
    public async Task<(int migrated, int kept)> MigrateLegacyBtAsync(int timeoutSec = 90, IEnumerable<string>? trackers = null)
    {
        int migrated = 0, kept = 0;
        if (!Rq.Running) return (0, 0);
        List<TaskInfo> ariaTasks;
        try { ariaTasks = await Aria.ListAsync(); } catch { return (0, 0); }
        var rqHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var t in await Rq.ListAsync())
                if (t.InfoHash != "") rqHashes.Add(t.InfoHash);
        }
        catch { }

        foreach (var t in ariaTasks.Where(t => t.IsBt && t.Status is "active" or "waiting" or "paused"))
        {
            bool complete = t.Total > 0 && t.Completed >= t.Total;
            if (complete) continue; // seeding/completed stays in aria2
            var hash = Links.MagnetHash(t.Link);
            if (hash == null) { kept++; continue; }
            if (rqHashes.Contains(hash))
            {
                Log.Write($"migration skip (already in rqbit): {t.Name}");
                continue;
            }
            string output = MigrationOutputFolder(t);
            string magnet = $"magnet:?xt=urn:btih:{hash}&dn={Uri.EscapeDataString(t.Name)}";
            Log.Write($"migration start: {t.Name} aria2 gid={t.Gid} progress={t.Completed}/{t.Total} output={output}");
            bool wasPaused = t.Status == "paused";
            try { await Aria.PauseAsync(t.Gid); } catch { }
            await Task.Delay(500);
            try
            {
                int id;
                // aria2 saves magnet metadata as <infohash>.torrent in the task dir;
                // using it avoids a metadata re-fetch during migration.
                var metaFile = Path.Combine(t.Dir, hash.ToLowerInvariant() + ".torrent");
                if (File.Exists(metaFile))
                {
                    Log.Write($"migration using saved metadata {metaFile}");
                    id = await Rq.AddTorrentAsync(File.ReadAllBytes(metaFile), t.Dir,
                        outputFolderOverride: output);
                }
                else
                {
                    id = await Rq.AddMagnetAsync(magnet, t.Dir, trackers: trackers,
                        outputFolderOverride: output, timeoutSec: timeoutSec);
                }
                if (wasPaused) await Rq.PauseAsync(id);
                await Aria.RemoveAsync(t.Gid, deleteFiles: false);
                migrated++;
                Log.Write($"migration done: {t.Name} -> rqbit id={id} (partial files reused, pieces re-checked)");
            }
            catch (Exception ex)
            {
                kept++;
                Log.Write($"migration failed, keeping aria2 task {t.Name}: {ex.Message}");
                if (!wasPaused) try { await Aria.ResumeAsync(t.Gid); } catch { }
            }
        }
        if (migrated + kept > 0)
            Log.Write($"migration summary migrated={migrated} keptInAria2={kept}");
        return (migrated, kept);
    }

    private static string MigrationOutputFolder(TaskInfo t)
    {
        // aria2: Dir/<root>/<files...>; rqbit writes files directly into output_folder.
        var first = t.Files.FirstOrDefault(f => f.path != "");
        if (first.path != "" && t.Dir != "")
        {
            var rel = Path.GetRelativePath(t.Dir, first.path);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length > 1) return Path.Combine(t.Dir, parts[0]);
        }
        return t.Dir != "" ? t.Dir : "";
    }

    public async Task ShutdownAsync()
    {
        try { await Aria.ShutdownAsync(); } catch { }
        try { await Rq.ShutdownAsync(); } catch { }
    }

    public void Dispose()
    {
        try { ShutdownAsync().GetAwaiter().GetResult(); } catch { }
        Aria.Dispose();
        Rq.Dispose();
    }
}
