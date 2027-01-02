using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LoopDPI.Core;

/// <summary>
/// Minimal LAN file server with byte-range (206) support, so the PS5
/// downloader can resume/segment. Raw sockets: no admin URL reservation.
/// Serves one file (/pkg) or a set of files (/pkg/{id}).
/// Reports served bytes for progress bars.
/// </summary>
/// <summary>One library row for the console browser catalog (PKG only).</summary>
public sealed class CatalogEntry
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string TitleId { get; init; } = "";
    public string Version { get; init; } = "";
    public long Size { get; init; }
    public string SizeText { get; init; } = "";
    public string Role { get; init; } = "Game"; // Game | Patch | DLC | Image
    public string FamilyKey { get; init; } = "";
    public string Platform { get; init; } = "";
    public string Format { get; init; } = "pkg"; // pkg | exfat | ffpfsc | ffpkg
    public string File { get; init; } = ""; // basename for copy-to-console
    public bool HasIcon { get; init; }
}

/// <summary>
/// Seekable byte source for direct (no-copy) serving, e.g. an Android
/// SAF document served via dup'd fd + lseek. OpenAt must return a
/// stream positioned at offset, independent per call (thread-safe).
/// </summary>
public interface IRangeSource
{
    long Length { get; }
    Stream OpenAt(long offset);
}

public enum StreamPauseMode
{
    None,
    Trickle,
    Hold,
    ServiceUnavailable,
}

public sealed class RangeFileServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly IReadOnlyDictionary<string, string> _files;
    private readonly ConcurrentDictionary<string, IRangeSource> _sources = new();
    private readonly long _singleSize;
    private CancellationTokenSource? _cts;
    private sealed class InFlightRange
    {
        public readonly long Start;
        public long End;

        public InFlightRange(long start)
        {
            Start = start;
            End = start;
        }
    }

    private sealed class IdStats
    {
        public long Served;
        public long MaxEnd = -1;
        public int Active;
        private readonly object _intervalLock = new();
        private readonly List<(long Start, long End)> _intervals = new(); // sorted, disjoint, half-open [Start, End)
        private readonly List<InFlightRange> _inFlight = new();
        private readonly object _reqLock = new();
        private readonly List<CancellationTokenSource> _activeReqs = new();

        public void AddActiveRequest(CancellationTokenSource cts)
        {
            lock (_reqLock)
                _activeReqs.Add(cts);
        }

        public void RemoveActiveRequest(CancellationTokenSource cts)
        {
            lock (_reqLock)
                _activeReqs.Remove(cts);
        }

        public void CancelActiveRequests()
        {
            CancellationTokenSource[] snap;
            lock (_reqLock)
                snap = _activeReqs.ToArray();
            foreach (var cts in snap)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
                catch { }
            }
        }

        public InFlightRange BeginInFlight(long start)
        {
            var r = new InFlightRange(start);
            lock (_intervalLock)
                _inFlight.Add(r);
            return r;
        }

        public void RecordWritten(InFlightRange inFlight, long startOffset, int count)
        {
            if (count <= 0)
                return;
            Interlocked.Add(ref Served, count);
            long endExcl = startOffset + count;
            Volatile.Write(ref inFlight.End, endExcl);
            UpdateMaxEnd(endExcl - 1);
        }

        public void CompleteInFlight(InFlightRange inFlight, long committedEnd)
        {
            long newMaxEnd = -1;
            lock (_intervalLock)
            {
                _inFlight.Remove(inFlight);
                if (committedEnd > inFlight.Start)
                    AddIntervalLocked(inFlight.Start, committedEnd);

                if (_intervals.Count > 0)
                    newMaxEnd = _intervals[^1].End - 1;
                foreach (var inf in _inFlight)
                {
                    long infEnd = Volatile.Read(ref inf.End);
                    if (infEnd > inf.Start && infEnd - 1 > newMaxEnd)
                        newMaxEnd = infEnd - 1;
                }
            }
            Volatile.Write(ref MaxEnd, newMaxEnd);
        }

        private void UpdateMaxEnd(long endIncl)
        {
            long cur = Volatile.Read(ref MaxEnd);
            while (endIncl > cur)
            {
                long prev = Interlocked.CompareExchange(ref MaxEnd, endIncl, cur);
                if (prev == cur)
                    break;
                cur = prev;
            }
        }

        public void AddInterval(long start, long end)
        {
            if (end <= start)
                return;
            lock (_intervalLock)
                AddIntervalLocked(start, end);
        }

        private void AddIntervalLocked(long start, long end)
        {
            int n = _intervals.Count;
            if (n == 0)
            {
                _intervals.Add((start, end));
                return;
            }

            // O(1) fast path for sequential writes extending the final interval.
            var last = _intervals[n - 1];
            if (start >= last.Start && start <= last.End)
            {
                if (end > last.End)
                    _intervals[n - 1] = (last.Start, end);
                return;
            }
            if (start > last.End)
            {
                _intervals.Add((start, end));
                return;
            }

            // General sorted insert + merge.
            int i = 0;
            while (i < n && _intervals[i].End < start)
                i++;
            long mergedStart = start;
            long mergedEnd = end;
            int removeStart = i;
            while (i < n && _intervals[i].Start <= mergedEnd)
            {
                if (_intervals[i].Start < mergedStart)
                    mergedStart = _intervals[i].Start;
                if (_intervals[i].End > mergedEnd)
                    mergedEnd = _intervals[i].End;
                i++;
            }
            if (i == removeStart)
            {
                _intervals.Insert(removeStart, (mergedStart, mergedEnd));
            }
            else
            {
                _intervals[removeStart] = (mergedStart, mergedEnd);
                int extra = i - removeStart - 1;
                if (extra > 0)
                    _intervals.RemoveRange(removeStart + 1, extra);
            }
        }

        public void SnapshotIntervals(long baseOffset, List<(long Start, long End)> dest)
        {
            lock (_intervalLock)
            {
                foreach (var iv in _intervals)
                    dest.Add((baseOffset + iv.Start, baseOffset + iv.End));
                foreach (var inf in _inFlight)
                {
                    long infEnd = Volatile.Read(ref inf.End);
                    if (infEnd > inf.Start)
                        dest.Add((baseOffset + inf.Start, baseOffset + infEnd));
                }
            }
        }

        public void MergeIntervals(IEnumerable<(long Start, long End)> intervals)
        {
            foreach (var (s, e) in intervals)
            {
                if (e <= s)
                    continue;
                AddInterval(s, e);
                UpdateMaxEnd(e - 1);
            }
        }

        public void Reset(bool preserveIntervals = false)
        {
            Interlocked.Exchange(ref Served, 0);
            if (!preserveIntervals)
            {
                Interlocked.Exchange(ref MaxEnd, -1);
                lock (_intervalLock)
                    _intervals.Clear();
            }
        }
    }

    private static List<(long Start, long End)> MergeNormalizedIntervals(List<(long Start, long End)> raw, long? clipMax = null)
    {
        var result = new List<(long Start, long End)>();
        if (raw.Count == 0)
            return result;

        raw.Sort((a, b) =>
        {
            int c = a.Start.CompareTo(b.Start);
            return c != 0 ? c : a.End.CompareTo(b.End);
        });

        foreach (var iv in raw)
        {
            long s = Math.Max(0, iv.Start);
            long e = clipMax.HasValue ? Math.Min(clipMax.Value, iv.End) : iv.End;
            if (e <= s)
                continue;
            if (result.Count == 0 || s > result[^1].End)
                result.Add((s, e));
            else if (e > result[^1].End)
                result[^1] = (result[^1].Start, e);
        }
        return result;
    }

    private List<(long Start, long End)> CollectMergedIntervals(string id, long? clipMax = null)
    {
        var raw = new List<(long Start, long End)>();
        if (_idStats.TryGetValue(id, out var st))
            st.SnapshotIntervals(0, raw);
        if (_pieces.TryGetValue(id, out var list))
        {
            foreach (var p in list)
            {
                if (_idStats.TryGetValue(p.PieceId, out var pst))
                    pst.SnapshotIntervals(p.BaseOffset, raw);
            }
        }
        return MergeNormalizedIntervals(raw, clipMax);
    }

    private sealed class PauseState
    {
        public StreamPauseMode Mode { get; }
        private readonly CancellationTokenSource _wakeCts = new();
        public CancellationToken WakeToken => _wakeCts.Token;

        public PauseState(StreamPauseMode mode) => Mode = mode;

        public void Wake()
        {
            try { _wakeCts.Cancel(); } catch { }
        }
    }

    private enum PauseWaitOutcome
    {
        IntervalElapsed,
        Woken,
        Disconnected,
        Canceled,
    }

    private long _served;
    private readonly ConcurrentDictionary<string, IdStats> _idStats = new();
    private readonly ConcurrentDictionary<string, byte> _revoked = new();
    private readonly object _pauseLock = new();
    private readonly ConcurrentDictionary<string, PauseState> _paused = new();
    private readonly ConcurrentDictionary<string, byte[]> _icons = new();

    public int Port { get; }
    public long Served => Interlocked.Read(ref _served);
    /// <summary>Bytes served for one registered id (per-file progress).</summary>
    public long ServedFor(string id)
    {
        long v = _idStats.TryGetValue(id, out var st) ? Interlocked.Read(ref st.Served) : 0;
        if (_pieces.TryGetValue(id, out var list))
            foreach (var p in list)
                if (_idStats.TryGetValue(p.PieceId, out var pst))
                    v += Interlocked.Read(ref pst.Served);
        return v;
    }
    /// <summary>Highest absolute byte offset successfully written for id (or -1 if none).</summary>
    public long MaxEndOffsetServed(string id)
    {
        long max = _idStats.TryGetValue(id, out var st) ? Volatile.Read(ref st.MaxEnd) : -1;
        if (_pieces.TryGetValue(id, out var list))
        {
            foreach (var p in list)
            {
                if (_idStats.TryGetValue(p.PieceId, out var pst))
                {
                    long pm = Volatile.Read(ref pst.MaxEnd);
                    if (pm >= 0)
                    {
                        long absEnd = p.BaseOffset + pm;
                        if (absEnd > max)
                            max = absEnd;
                    }
                }
            }
        }
        return max;
    }
    /// <summary>Active in-flight GET requests for id (including any registered pieces).</summary>
    public int ActiveRequestsFor(string id)
    {
        int active = _idStats.TryGetValue(id, out var st) ? Volatile.Read(ref st.Active) : 0;
        for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
            if (_idStats.TryGetValue(PieceId(id, i), out var pst))
                active += Volatile.Read(ref pst.Active);
        return active;
    }
    /// <summary>Snapshot of merged half-open [Start, End) byte intervals served for id (including pieces).</summary>
    public IReadOnlyList<(long Start, long End)> GetServedIntervals(string id) =>
        CollectMergedIntervals(id);

    /// <summary>Total unique bytes covered across merged intervals for id (including pieces).</summary>
    public long UniqueBytesServedFor(string id)
    {
        long total = 0;
        foreach (var iv in CollectMergedIntervals(id))
            total += iv.End - iv.Start;
        return total;
    }

    /// <summary>Restore previously recorded byte intervals onto id (e.g. across ResumeRow).</summary>
    public void RestoreServedIntervals(string id, IEnumerable<(long Start, long End)> intervals)
    {
        if (intervals == null)
            return;
        var st = _idStats.GetOrAdd(id, _ => new IdStats());
        st.MergeIntervals(intervals);
    }

    /// <summary>
    /// Safe completion check for async console downloads (incl. live-streamed archives):
    /// requires no active sockets, tail byte covered, and merged [start, end) intervals
    /// covering [0, expectedSize) with at most bounded CNT alignment padding slack.
    /// </summary>
    public bool IsTransferComplete(string id, long expectedSize)
    {
        if (expectedSize <= 0)
            return ActiveRequestsFor(id) == 0;
        if (ActiveRequestsFor(id) != 0)
            return false;

        var merged = CollectMergedIntervals(id, clipMax: expectedSize);
        if (merged.Count == 0)
            return false;

        // Tolerate bounded PS4 CNT header alignment padding (including trailing padding)
        // without allowing large gaps.
        long maxTotalSlack = Math.Min(2L * 1024 * 1024, expectedSize / 20);
        long maxSingleGap = Math.Min(1L * 1024 * 1024, expectedSize / 20);
        long maxTailSlack = Math.Min(64L * 1024, expectedSize / 200);

        long tailGap = expectedSize - merged[^1].End;
        if (tailGap > maxTailSlack || tailGap > maxSingleGap)
            return false;

        long totalUncovered = merged[0].Start;
        if (totalUncovered > maxSingleGap)
            return false;

        for (int i = 1; i < merged.Count; i++)
        {
            long gap = merged[i].Start - merged[i - 1].End;
            if (gap > maxSingleGap)
                return false;
            totalUncovered += gap;
            if (totalUncovered > maxTotalSlack)
                return false;
        }

        totalUncovered += tailGap;
        return totalUncovered <= maxTotalSlack;
    }
    /// <summary>
    /// Stop serving one id (404 from now on, incl. /json/{id}.json), clear any active
    /// pause wait so trickle/hold sockets exit immediately, and cancel in-flight body loops.
    /// Does NOT dispose or remove any registered IRangeSource so pause/resume keeps live streams intact.
    /// </summary>
    public void Revoke(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        _revoked[id] = 0;
        if (_pieces.TryGetValue(id, out var list))
            foreach (var p in list) _revoked[p.PieceId] = 0;

        var keys = new string[1 + Ps4Installer.MaxSplitPieces];
        keys[0] = id;
        for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
            keys[1 + i] = PieceId(id, i);

        var toWake = new HashSet<PauseState>();
        lock (_pauseLock)
        {
            foreach (string key in keys)
            {
                if (_paused.TryRemove(key, out var st))
                    toWake.Add(st);
            }
        }
        foreach (var st in toWake)
            st.Wake();

        foreach (string key in keys)
        {
            if (_idStats.TryGetValue(key, out var ist))
                ist.CancelActiveRequests();
        }

        LogServer($"revoke id={id}");
    }
    /// <summary>Serve the id again (undo Revoke, e.g. for resume).</summary>
    public void Unrevoke(string id)
    {
        _revoked.TryRemove(id, out _);
        if (_pieces.TryGetValue(id, out var list))
            foreach (var p in list) _revoked.TryRemove(p.PieceId, out _);
        for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
            _revoked.TryRemove(PieceId(id, i), out _);
    }
    /// <summary>True when id is currently paused via <see cref="PauseStream"/>.</summary>
    public bool IsStreamPaused(string id) =>
        !string.IsNullOrEmpty(id) && _paused.ContainsKey(id);

    private bool TryGetPauseState(string id, out PauseState state) =>
        _paused.TryGetValue(id, out state!);

    private void LogServer(string message)
    {
        try { RequestLog?.Invoke($"{message} [a={ActiveRequests}]"); } catch { }
    }

    /// <summary>
    /// Pause serving id (and .p0..p31) using the given HTTP pause mode without
    /// touching <c>_revoked</c>. Calling with <see cref="StreamPauseMode.None"/>
    /// resumes the stream.
    /// </summary>
    public void PauseStream(string id, StreamPauseMode mode)
    {
        if (string.IsNullOrEmpty(id))
            return;
        if (mode == StreamPauseMode.None)
        {
            ResumeStream(id);
            return;
        }

        var keys = new string[1 + Ps4Installer.MaxSplitPieces];
        keys[0] = id;
        for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
            keys[1 + i] = PieceId(id, i);

        var toWake = new HashSet<PauseState>();
        lock (_pauseLock)
        {
            PauseState targetState = _paused.TryGetValue(id, out var existing) && existing.Mode == mode
                ? existing
                : new PauseState(mode);
            foreach (string key in keys)
            {
                if (_paused.TryGetValue(key, out var prev) && !ReferenceEquals(prev, targetState))
                    toWake.Add(prev);
                _paused[key] = targetState;
            }
        }

        foreach (var old in toWake)
            old.Wake();

        if (mode == StreamPauseMode.ServiceUnavailable)
        {
            foreach (string key in keys)
                if (_idStats.TryGetValue(key, out var st))
                    st.CancelActiveRequests();
        }

        LogServer($"pause id={id} mode={mode}");
    }

    /// <summary>Resume id (and .p0..p31) and wake all waiting handlers immediately.</summary>
    public void ResumeStream(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;

        var toWake = new HashSet<PauseState>();
        StreamPauseMode prevMode = StreamPauseMode.None;
        lock (_pauseLock)
        {
            if (_paused.TryRemove(id, out var parentState))
            {
                prevMode = parentState.Mode;
                toWake.Add(parentState);
            }
            for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
            {
                if (_paused.TryRemove(PieceId(id, i), out var pieceState))
                {
                    if (prevMode == StreamPauseMode.None)
                        prevMode = pieceState.Mode;
                    toWake.Add(pieceState);
                }
            }
        }

        foreach (var old in toWake)
            old.Wake();

        if (toWake.Count > 0)
            LogServer($"resume id={id} from={prevMode}");
    }
    /// <summary>Zero the per-file served counters (fresh push of the same id).</summary>
    public void ResetServed(string id) => ResetServed(id, preserveCoverage: false);
    /// <summary>Zero per-file raw counters while optionally preserving merged byte-interval coverage.</summary>
    public void ResetServed(string id, bool preserveCoverage)
    {
        if (!preserveCoverage)
        {
            if (_idStats.TryGetValue(id, out var st))
                st.Reset(preserveIntervals: false);
            if (_pieces.TryGetValue(id, out var list))
                foreach (var p in list)
                    if (_idStats.TryGetValue(p.PieceId, out var pst))
                        pst.Reset(preserveIntervals: false);
            for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
                if (_idStats.TryGetValue(PieceId(id, i), out var pst))
                    pst.Reset(preserveIntervals: false);
            return;
        }
        var snapshot = CollectMergedIntervals(id);
        if (_idStats.TryGetValue(id, out var parentSt))
            parentSt.Reset(preserveIntervals: false);
        if (_pieces.TryGetValue(id, out var activeList))
        {
            foreach (var p in activeList)
                if (_idStats.TryGetValue(p.PieceId, out var pst))
                    pst.Reset(preserveIntervals: false);
        }
        else
        {
            for (int i = 0; i < Ps4Installer.MaxSplitPieces; i++)
                if (_idStats.TryGetValue(PieceId(id, i), out var pst))
                    pst.Reset(preserveIntervals: true);
        }
        if (snapshot.Count > 0)
            RestoreServedIntervals(id, snapshot);
    }
    /// <summary>
    /// Per-write copy buffer. 256KB default: 16 parallel receiver segments
    /// share a small heap (4MB buffers OOM phones). Desktop overrides to 1MB.
    /// </summary>
    public int CopyBufferSize { get; set; } = 256 * 1024;
    /// <summary>Per-write stall timeout for console socket sends.</summary>
    public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Interval between 1-byte writes while paused in Trickle mode.</summary>
    public TimeSpan PauseTrickleInterval { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>TCP send buffer size (used for socket tuning and short-body coverage trim).</summary>
    public int SendBufferSize { get; set; } = 4 * 1024 * 1024;
    public event Action<long, long>? Progress;
    public event Action<string>? FileRequested;

    public RangeFileServer(string filePath, int port = 9898)
        : this(new Dictionary<string, string> { ["pkg"] = filePath }, port)
    {
        _singleSize = new FileInfo(filePath).Length;
    }

    public RangeFileServer(IReadOnlyDictionary<string, string> files, int port = 9898)
    {
        _files = files;
        Port = port;
        _listener = new TcpListener(IPAddress.Any, port);
    }

    public long FileSize => _singleSize;
    public string UrlFor(string host) => $"http://{host}:{Port}/pkg";
    public string UrlFor(string host, string id) => $"http://{host}:{Port}/pkg/{Uri.EscapeDataString(id)}";
    /// <summary>Clean .pkg URL for PS4 RPI / nexHEN compatibility.</summary>
    public string UrlForPkg(string host, string id)
    {
        string suffix = id.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? "" : ".pkg";
        return $"http://{host}:{Port}/pkg/{Uri.EscapeDataString(id)}{suffix}";
    }
    /// <summary>Serve one game's in-memory cover PNG to the console installer UI.</summary>
    public void RegisterIcon(string id, byte[] png) => _icons[id] = png;
    public string IconUrlFor(string host, string id) => $"http://{host}:{Port}/icon/{Uri.EscapeDataString(id)}";
    /// <summary>Library rows served at GET /catalog (set by Publish library).</summary>
    public Func<IReadOnlyList<CatalogEntry>>? CatalogProvider { get; set; }
    public string CatalogUrlFor(string host) => $"http://{host}:{Port}/catalog";
    /// <summary>PS4 GoldHEN JSON manifests (/json/{id}.json). Keyed by id.</summary>
    private readonly ConcurrentDictionary<string, byte[]> _manifests = new();
    public void RegisterManifest(string id, string json) =>
        _manifests[id] = Encoding.UTF8.GetBytes(json);
    /// <summary>Serve id from a seekable source instead of a file (direct mode).</summary>
    public void RegisterSource(string id, IRangeSource source) => _sources[id] = source;
    public void UnregisterSource(string id) => _sources.TryRemove(id, out _);
    public bool TryGetSource(string id, out IRangeSource? source) => _sources.TryGetValue(id, out source);
    /// <summary>Piece id for the i-th split of a multi-piece manifest.</summary>
    public static string PieceId(string id, int i) => $"{id}.p{i}";
    public string ManifestUrlFor(string host, string id) =>
        $"http://{host}:{Port}/json/{Uri.EscapeDataString(id)}.json";
    /// <summary>Optional sink for every HTTP request line (diagnostics).</summary>
    public Action<string>? RequestLog { get; set; }

    private readonly ConcurrentDictionary<string, List<(string PieceId, long BaseOffset)>> _pieces = new();

    private void SyncPiecesRevokedState(string id, List<(string PieceId, long BaseOffset)> list)
    {
        if (_revoked.ContainsKey(id))
        {
            foreach (var p in list)
                _revoked[p.PieceId] = 0;
        }
        else
        {
            foreach (var p in list)
                _revoked.TryRemove(p.PieceId, out _);
        }
    }

    /// <summary>
    /// Split one file into count parallel pieces for BGFT (multi-connection
    /// download). Piece i is served at /pkg/{id}.p{i} covering its byte
    /// range; progress/revoke counters follow the parent id automatically.
    /// </summary>
    public void RegisterPieces(string id, string path, int count)
    {
        UnregisterPieces(id);
        count = Math.Clamp(count, 1, Ps4Installer.MaxSplitPieces);
        long size = new FileInfo(path).Length;
        bool parentRevoked = _revoked.ContainsKey(id);
        var list = new List<(string, long)>(count);
        for (int i = 0; i < count; i++)
        {
            long start = size * i / count;
            long end = size * (i + 1) / count;
            string pid = PieceId(id, i);
            if (parentRevoked)
                _revoked[pid] = 0;
            else
                _revoked.TryRemove(pid, out _);
            _sources[pid] = new SliceSource(path, start, end - start);
            list.Add((pid, start));
        }
        _pieces[id] = list;
        SyncPiecesRevokedState(id, list);
    }

    /// <summary>
    /// Split one <see cref="IRangeSource"/> into count parallel pieces for BGFT
    /// without requiring a physical filesystem path (e.g. Store ZIP or opt-in cache).
    /// </summary>
    public void RegisterPieces(string id, IRangeSource source, int count)
    {
        if (source == null)
            throw new ArgumentNullException(nameof(source));
        UnregisterPieces(id);
        count = Math.Clamp(count, 1, Ps4Installer.MaxSplitPieces);
        long size = source.Length;
        bool parentRevoked = _revoked.ContainsKey(id);
        var list = new List<(string, long)>(count);
        for (int i = 0; i < count; i++)
        {
            long start = size * i / count;
            long end = size * (i + 1) / count;
            string pid = PieceId(id, i);
            if (parentRevoked)
                _revoked[pid] = 0;
            else
                _revoked.TryRemove(pid, out _);
            _sources[pid] = new RangeSliceSource(source, start, end - start);
            list.Add((pid, start));
        }
        _pieces[id] = list;
        SyncPiecesRevokedState(id, list);
    }

    /// <summary>Drop all piece slices of an id (re-push registers fresh).</summary>
    public void UnregisterPieces(string id)
    {
        if (_pieces.TryRemove(id, out var list))
        {
            foreach (var p in list)
            {
                _sources.TryRemove(p.PieceId, out _);
                _revoked.TryRemove(p.PieceId, out _);
            }
        }
    }

    private sealed class SliceSource : IRangeSource
    {
        private readonly string _path;
        private readonly long _base;
        public SliceSource(string path, long offset, long length)
        {
            _path = path;
            _base = offset;
            Length = length;
        }
        public long Length { get; }
        public Stream OpenAt(long offset) => new LimitReadStream(OpenFileAt(_path, _base + offset), Math.Max(0, Length - offset));
    }

    private sealed class RangeSliceSource : IRangeSource
    {
        private readonly IRangeSource _inner;
        private readonly long _base;
        public RangeSliceSource(IRangeSource inner, long offset, long length)
        {
            _inner = inner;
            _base = offset;
            Length = length;
        }
        public long Length { get; }
        public Stream OpenAt(long offset) => new LimitReadStream(_inner.OpenAt(_base + offset), Math.Max(0, Length - offset));
    }

    private sealed class LimitReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;
        private bool _disposed;

        public LimitReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _remaining = maxBytes;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_disposed || _remaining <= 0)
                return 0;
            int want = (int)Math.Min(count, _remaining);
            int got = _inner.Read(buffer, offset, want);
            _remaining -= got;
            return got;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_disposed || _remaining <= 0)
                return 0;
            int want = (int)Math.Min(buffer.Length, _remaining);
            int got = await _inner.ReadAsync(buffer[..want], cancellationToken);
            _remaining -= got;
            return got;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    try { _inner.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start(32);
        Task.Run(() => AcceptLoop(_cts.Token));
    }

    /// <summary>Total bytes across all registered files and sources (queue progress),
    /// excluding piece slices whose parent id is already registered.</summary>
    public long TotalBytes()
    {
        var pieceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in _pieces)
        {
            if (_files.ContainsKey(kv.Key) || _sources.ContainsKey(kv.Key))
                foreach (var p in kv.Value)
                    pieceIds.Add(p.PieceId);
        }

        long total = 0;
        foreach (var f in _files.Values)
        {
            try
            {
                total += new FileInfo(f).Length;
            }
            catch
            {
            }
        }
        foreach (var kv in _sources)
        {
            if (pieceIds.Contains(kv.Key))
                continue;
            try
            {
                total += kv.Value.Length;
            }
            catch
            {
            }
        }
        return total;
    }

    private static FileStream OpenFileAt(string path, long start)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.SequentialScan);
        fs.Seek(start, SeekOrigin.Begin);
        return fs;
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient cl;
            try
            {
                cl = await _listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                return;
            }
            _ = Task.Run(() => Handle(cl, ct));
        }
    }

    private const int MaxKeepAliveReuses = 200;
    private int _active;
    /// <summary>Live request count (pile-up detector for the app log).</summary>
    public int ActiveRequests => _active;
    private sealed class ActiveGuard : IDisposable
    {
        private readonly RangeFileServer _s;
        public ActiveGuard(RangeFileServer s) { _s = s; Interlocked.Increment(ref _s._active); }
        public void Dispose() { Interlocked.Decrement(ref _s._active); }
    }

    private async Task Handle(TcpClient cl, CancellationToken ct)
    {
        using var _guard = new ActiveGuard(this);
        // Bulk-send tuning: big kernel send buffer so the PS5 can pull at
        // line rate instead of a few MB/s (same class of fix as zftpd's).
        int effectiveSendBuf = Math.Clamp(SendBufferSize, 4096, 16 * 1024 * 1024);
        try
        {
            cl.SendBufferSize = effectiveSendBuf;
            cl.NoDelay = false;
        }
        catch
        {
        }
        using (cl)
        using (var ns = cl.GetStream())
        {
            var req = new byte[16384];
            var sb = new StringBuilder();
            int handled = 0;
        ReadNext:
            sb.Clear();
            try
            {
                int n;
                while (!sb.ToString().Contains("\r\n\r\n"))
                {
                    n = await ns.ReadAsync(req, ct);
                    if (n == 0)
                        return;
                    sb.Append(Encoding.ASCII.GetString(req, 0, n));
                    if (sb.Length > 32768)
                        return;
                }
            }
            catch
            {
                return;
            }

            string header = sb.ToString();
            string first = header[..header.IndexOf("\r\n")];
            // GET/HEAD /pkg or /pkg/{id} (Sony appends ?product=..&.., ignored)
            var reqParts = first.Split(' ');
            string method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : "";
            string rawTarget = reqParts.Length > 1 ? reqParts[1] : "";
            if (method != "GET" && method != "HEAD")
            {
                await WriteRaw(ns, "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                return;
            }
            bool isHead = method == "HEAD";
            string noQuery = rawTarget.Split('?')[0];
            string clientIp = "unknown";
            try { clientIp = (cl.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown"; } catch { }
            string connHdr = "", httpVer = "";
            try
            {
                var fp = first.Split(' ');
                if (fp.Length > 2) httpVer = fp[2];
                foreach (var line in header.Split("\r\n"))
                    if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
                    { connHdr = line[11..].Trim(); break; }
            }
            catch { }
            void Log(string status) { try { RequestLog?.Invoke($"{clientIp} {method} {noQuery} -> {status} [a={ActiveRequests}]"); } catch { } }
            Log($"in {httpVer} conn={connHdr}");
            // Honor client keep-alive (the console asks for it on every
            // request): the hot /pkg path loops back for the next request
            // instead of forcing a reconnect per 16MB chunk.
            bool wantKeep = !HasConnectionToken(connHdr, "close")
                && (HasConnectionToken(connHdr, "keep-alive")
                    || httpVer.Equals("HTTP/1.1", StringComparison.OrdinalIgnoreCase));
            bool keepAlive = wantKeep && handled < MaxKeepAliveReuses;
            string connTail = "\r\n\r\n";
            string connOut = (keepAlive ? "Connection: keep-alive" : "Connection: close") + connTail;
            // /catalog: JSON library for the console browser (PKG only).
            if (noQuery.Equals("/catalog", StringComparison.OrdinalIgnoreCase))
            {
                string json = "[]";
                try
                {
                    var rows = CatalogProvider?.Invoke();
                    if (rows != null)
                    {
                        var sb2 = new StringBuilder("[");
                        bool firstRow = true;
                        foreach (var r in rows)
                        {
                            if (!firstRow)
                                sb2.Append(',');
                            firstRow = false;
                            sb2.Append("{\"id\":\"").Append(JsonEscape(r.Id)).Append('"');
                            sb2.Append(",\"title\":\"").Append(JsonEscape(r.Title)).Append('"');
                            sb2.Append(",\"titleId\":\"").Append(JsonEscape(r.TitleId)).Append('"');
                            sb2.Append(",\"version\":\"").Append(JsonEscape(r.Version)).Append('"');
                            sb2.Append(",\"size\":").Append(r.Size);
                            sb2.Append(",\"sizeText\":\"").Append(JsonEscape(r.SizeText)).Append('"');
                            sb2.Append(",\"role\":\"").Append(JsonEscape(r.Role)).Append('"');
                            sb2.Append(",\"familyKey\":\"").Append(JsonEscape(r.FamilyKey)).Append('"');
                            sb2.Append(",\"platform\":\"").Append(JsonEscape(r.Platform)).Append('"');
                            sb2.Append(",\"format\":\"").Append(JsonEscape(r.Format)).Append('"');
                            sb2.Append(",\"file\":\"").Append(JsonEscape(r.File)).Append('"');
                            sb2.Append(",\"hasIcon\":").Append(r.HasIcon ? "true" : "false");
                            sb2.Append('}');
                        }
                        sb2.Append(']');
                        json = sb2.ToString();
                    }
                }
                catch
                {
                }
                byte[]? jb = Encoding.UTF8.GetBytes(json);
                bool wrote = await WriteResponseAsync(ns, $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: {jb.Length}\r\n" + connOut, jb, isHead, ct);
                jb = null;
                json = string.Empty;
                if (wrote && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }
            // /icon/{id}: small in-memory cover PNG for the console installer UI.
            if (noQuery.StartsWith("/icon/", StringComparison.OrdinalIgnoreCase))
            {
                string iconId = Uri.UnescapeDataString(noQuery["/icon/".Length..]);
                if (!_icons.TryGetValue(iconId, out var png) || png.Length == 0 ||
                    _revoked.ContainsKey(iconId))
                {
                    png = null;
                    Log($"icon 404 ({iconId})");
                    bool wrote404 = await WriteNotFoundAsync(ns, connOut, isHead, ct);
                    if (wrote404 && keepAlive)
                    {
                        handled++;
                        goto ReadNext;
                    }
                    return;
                }
                Log($"icon 200 ({iconId}, {png.Length} bytes)");
                bool wrote = await WriteResponseAsync(ns, $"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: {png.Length}\r\nAccept-Ranges: bytes\r\n" + connOut, png, isHead, ct);
                png = null;
                if (wrote && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }
            // /json/{id}.json: PS4 GoldHEN PKG manifest (pieces list).
            if (noQuery.StartsWith("/json/", StringComparison.OrdinalIgnoreCase) &&
                noQuery.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                string mid = Uri.UnescapeDataString(noQuery["/json/".Length..^".json".Length]);
                if (!_revoked.ContainsKey(mid) && _manifests.TryGetValue(mid, out var mjson) && mjson.Length > 0)
                {
                    Log("manifest 200");
                    bool wrote = await WriteResponseAsync(ns, $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {mjson.Length}\r\n" + connOut, mjson, isHead, ct);
                    mjson = null;
                    if (wrote && keepAlive)
                    {
                        handled++;
                        goto ReadNext;
                    }
                    return;
                }
                mjson = null;
                Log("manifest 404");
                bool wrote404 = await WriteNotFoundAsync(ns, connOut, isHead, ct);
                if (wrote404 && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }
            string id = "pkg";
            if (noQuery.StartsWith("/pkg/", StringComparison.OrdinalIgnoreCase))
                id = Uri.UnescapeDataString(noQuery["/pkg/".Length..]);
            else if (!noQuery.Equals("/pkg", StringComparison.OrdinalIgnoreCase))
            {
                Log("404");
                bool wrote404 = await WriteNotFoundAsync(ns, connOut, isHead, ct);
                if (wrote404 && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }

            IRangeSource? src = null;
            string? path = null;
            if (!_revoked.ContainsKey(id))
            {
                if (_sources.TryGetValue(id, out var s))
                    src = s;
                else if (_files.TryGetValue(id, out var p) && File.Exists(p))
                    path = p;
                else if (id.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                {
                    string stripped = id[..^4];
                    if (!_revoked.ContainsKey(stripped))
                    {
                        if (_sources.TryGetValue(stripped, out var s2))
                        {
                            src = s2;
                            id = stripped;
                        }
                        else if (_files.TryGetValue(stripped, out var p2) && File.Exists(p2))
                        {
                            path = p2;
                            id = stripped;
                        }
                    }
                }
            }
            if (src == null && path == null)
            {
                Log("pkg 404");
                bool wrote404 = await WriteNotFoundAsync(ns, connOut, isHead, ct);
                if (wrote404 && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }

            if (TryGetPauseState(id, out var initialPause) && initialPause.Mode == StreamPauseMode.ServiceUnavailable)
            {
                Log("pkg 503 pause retry-after=5");
                await WriteRaw(ns, "HTTP/1.1 503 Service Unavailable\r\nRetry-After: 5\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                return;
            }

            long size;
            try
            {
                size = src != null ? src.Length : new FileInfo(path!).Length;
            }
            catch
            {
                return;
            }

            long start = 0, end = size - 1;
            bool partial = false;
            bool unsatisfiable = false;
            foreach (var line in header.Split("\r\n"))
            {
                if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var spec = line[6..].Trim();
                if (!spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    continue;
                string range = spec[6..].Trim();
                if (range.Contains(',')) // multipart ranges not supported
                    continue;
                var parts = range.Split('-');
                if (parts.Length != 2)
                    continue;
                if (size == 0)
                {
                    unsatisfiable = true;
                    break;
                }
                if (parts[0].Length == 0)
                {
                    // Suffix: last N bytes.
                    if (long.TryParse(parts[1], out var suffix) && suffix > 0)
                    {
                        start = Math.Max(0, size - suffix);
                        end = size - 1;
                        partial = true;
                    }
                    else
                    {
                        unsatisfiable = true;
                        break;
                    }
                }
                else if (long.TryParse(parts[0], out var s))
                {
                    if (s >= size)
                    {
                        unsatisfiable = true;
                        break;
                    }
                    start = s;
                    end = size - 1; // open-ended by default
                    if (parts[1].Length > 0 && long.TryParse(parts[1], out var e))
                        end = Math.Min(e, size - 1);
                    if (end < start)
                    {
                        unsatisfiable = true;
                        break;
                    }
                    partial = true;
                }
            }

            if (unsatisfiable)
            {
                bool wrote416 = await WriteRaw(ns, $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{size}\r\nContent-Length: 0\r\nAccept-Ranges: bytes\r\n" + connOut, ct);
                src = null;
                path = null;
                if (wrote416 && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return;
            }

            long length = end - start + 1;
            var h = new StringBuilder();
            h.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            if (partial)
                h.Append($"Content-Range: bytes {start}-{end}/{size}\r\n");
            h.Append("Content-Type: application/octet-stream\r\n");
            h.Append($"Content-Length: {length}\r\n");
            h.Append("Accept-Ranges: bytes\r\n" + connOut);

            if (isHead)
            {
                Log(partial ? $"pkg HEAD 206 {start}-{end}/{size}" : $"pkg HEAD 200 {size}");
                bool wrote = await WriteRaw(ns, h.ToString(), ct);
                src = null;
                path = null;
                if (wrote && keepAlive)
                {
                    handled++;
                    goto ReadNext;
                }
                return; // headers only, no body
            }

            var idStats = _idStats.GetOrAdd(id, _ => new IdStats());
            Interlocked.Increment(ref idStats.Active);
            InFlightRange? inFlight = null;
            long curOffset = start;
            bool bodyComplete = false;
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idStats.AddActiveRequest(reqCts);
                Stream? fs = null;
                try
                {
                    if (_revoked.ContainsKey(id))
                    {
                        Log("pkg 404 (revoked)");
                        await WriteRaw(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\nConnection: close\r\n\r\nnot found", ct);
                        return;
                    }
                    if (TryGetPauseState(id, out var postRegPause) && postRegPause.Mode == StreamPauseMode.ServiceUnavailable)
                    {
                        Log("pkg 503 pause retry-after=5");
                        await WriteRaw(ns, "HTTP/1.1 503 Service Unavailable\r\nRetry-After: 5\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                        return;
                    }

                    try
                    {
                        fs = src != null ? src.OpenAt(start) : OpenFileAt(path!, start);
                    }
                    catch (StreamingBackpressureException ex)
                    {
                        Log($"pkg 503@{start} retry-after={ex.RetryAfterSeconds} {ex.Message}");
                        await WriteRaw(ns, $"HTTP/1.1 503 Service Unavailable\r\nRetry-After: {ex.RetryAfterSeconds}\r\nContent-Length: 19\r\nConnection: close\r\n\r\nservice unavailable", ct);
                        return;
                    }
                    catch (FileNotFoundException)
                    {
                        Log("pkg 404 (open)");
                        await WriteRaw(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\nConnection: close\r\n\r\nnot found", ct);
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log($"pkg OPEN-ERR@{start} {ex.GetType().Name}: {ex.Message}");
                        await WriteRaw(ns, "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 19\r\nConnection: close\r\n\r\nservice unavailable", ct);
                        return;
                    }

                    // Fire FileRequested only after OpenAt succeeds so rejected 503 probes don't spam UI events.
                    FileRequested?.Invoke(id);
                    inFlight = idStats.BeginInFlight(start);

                    TimeSpan writeTimeout = WriteTimeout > TimeSpan.Zero ? WriteTimeout : TimeSpan.FromSeconds(60);
                    TimeSpan trickleInterval = PauseTrickleInterval > TimeSpan.Zero ? PauseTrickleInterval : TimeSpan.FromSeconds(5);
                    bool wasInPauseWait = false;
                    StreamPauseMode lastWaitMode = StreamPauseMode.None;
                    using (fs)
                    {
                        Log(partial ? $"pkg 206 {start}-{end}/{size}" : $"pkg 200 {size}");
                        if (!await WriteRawWithTimeout(ns, h.ToString(), reqCts, writeTimeout))
                            return;

                        int bs = Math.Clamp(CopyBufferSize, 64 * 1024, 4 * 1024 * 1024);
                        var buf = ArrayPool<byte>.Shared.Rent(bs);
                        var bufGuard = new BufferReturnGuard();
                        try
                        {
                            while (length > 0 && !reqCts.IsCancellationRequested)
                            {
                                if (_revoked.ContainsKey(id))
                                {
                                    Log($"pkg revoke-abort@{curOffset}");
                                    break;
                                }
                                if (TryGetPauseState(id, out var pauseState))
                                {
                                    if (pauseState.Mode == StreamPauseMode.ServiceUnavailable)
                                    {
                                        Log($"pkg pause-abort@{curOffset} mode=ServiceUnavailable");
                                        break;
                                    }
                                    if (pauseState.Mode == StreamPauseMode.Hold)
                                    {
                                        if (!wasInPauseWait || lastWaitMode != StreamPauseMode.Hold)
                                        {
                                            Log($"pkg pause-wait@{curOffset} mode=Hold");
                                            wasInPauseWait = true;
                                            lastWaitMode = StreamPauseMode.Hold;
                                        }
                                        var outcome = await WaitWhilePausedAsync(pauseState.WakeToken, cl.Client, reqCts.Token, Timeout.InfiniteTimeSpan);
                                        if (outcome == PauseWaitOutcome.Disconnected)
                                        {
                                            Log($"pkg pause-disconnect@{curOffset} mode=Hold");
                                            break;
                                        }
                                        if (outcome == PauseWaitOutcome.Canceled || reqCts.IsCancellationRequested)
                                            break;
                                        continue;
                                    }
                                    if (pauseState.Mode == StreamPauseMode.Trickle)
                                    {
                                        if (!wasInPauseWait || lastWaitMode != StreamPauseMode.Trickle)
                                        {
                                            Log($"pkg pause-wait@{curOffset} mode=Trickle");
                                            wasInPauseWait = true;
                                            lastWaitMode = StreamPauseMode.Trickle;
                                            try { cl.NoDelay = true; } catch { }
                                        }
                                        var outcome = await WaitWhilePausedAsync(pauseState.WakeToken, cl.Client, reqCts.Token, trickleInterval);
                                        if (outcome == PauseWaitOutcome.Disconnected)
                                        {
                                            Log($"pkg pause-disconnect@{curOffset} mode=Trickle");
                                            break;
                                        }
                                        if (outcome == PauseWaitOutcome.Canceled || reqCts.IsCancellationRequested)
                                            break;
                                        if (outcome == PauseWaitOutcome.Woken)
                                            continue;

                                        int tgot = await ReadWithDisconnectWatchAsync(fs, buf.AsMemory(0, 1), cl.Client, reqCts, bufGuard);
                                        if (tgot == 0)
                                        {
                                            Log($"pkg EOF@{curOffset}");
                                            break;
                                        }
                                        await WriteWithTimeoutAsync(ns, buf.AsMemory(0, tgot), reqCts, writeTimeout, bufGuard);
                                        await ns.FlushAsync(reqCts.Token).ConfigureAwait(false);
                                        idStats.RecordWritten(inFlight, curOffset, tgot);
                                        curOffset += tgot;
                                        length -= tgot;
                                        Progress?.Invoke(Interlocked.Add(ref _served, tgot), size);
                                        continue;
                                    }
                                }
                                else if (wasInPauseWait)
                                {
                                    Log($"pkg pause-wake@{curOffset} mode={lastWaitMode}");
                                    wasInPauseWait = false;
                                    lastWaitMode = StreamPauseMode.None;
                                    try { cl.NoDelay = false; } catch { }
                                }

                                int want = (int)Math.Min(bs, length);
                                int got = await ReadWithDisconnectWatchAsync(fs, buf.AsMemory(0, want), cl.Client, reqCts, bufGuard);
                                if (got == 0)
                                {
                                    Log($"pkg EOF@{curOffset}");
                                    break;
                                }
                                await WriteWithTimeoutAsync(ns, buf.AsMemory(0, got), reqCts, writeTimeout, bufGuard);
                                idStats.RecordWritten(inFlight, curOffset, got);
                                curOffset += got;
                                length -= got;
                                Progress?.Invoke(Interlocked.Add(ref _served, got), size);
                            }
                            bodyComplete = length == 0;
                            Log($"pkg sent@{start} bytes={end - start + 1 - length}");
                            if (length > 0)
                                Log($"pkg short@{start} left={length}");
                        }
                        finally
                        {
                            if (!bufGuard.Abandoned)
                                ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                }
                finally
                {
                    fs = null;
                    idStats.RemoveActiveRequest(reqCts);
                }
            }
            catch (OperationCanceledException) when (_revoked.ContainsKey(id))
            {
                bodyComplete = false;
                Log($"pkg revoke-abort@{curOffset}");
            }
            catch (OperationCanceledException) when (TryGetPauseState(id, out var abortPause) && abortPause.Mode == StreamPauseMode.ServiceUnavailable)
            {
                bodyComplete = false;
                Log($"pkg pause-abort@{curOffset} mode=ServiceUnavailable");
            }
            catch (Exception ex)
            {
                bodyComplete = false;
                Log($"pkg ERR@{start} {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (inFlight != null)
                {
                    // Trim unacknowledged tail back by SendBufferSize on short/aborted bodies so bytes
                    // stuck in the OS TCP send buffer never falsely complete a dropped piece.
                    long committedEnd = bodyComplete
                        ? curOffset
                        : Math.Max(start, curOffset - effectiveSendBuf);
                    idStats.CompleteInFlight(inFlight, committedEnd);
                }
                Interlocked.Decrement(ref idStats.Active);
                src = null;
                path = null;
            }
            // Never keep a framed HTTP/1.1 socket alive after a short EOF or mid-body error.
            if (!bodyComplete)
                return;
            // Same socket, next request: the console pipelines 16MB
            // chunks over keep-alive connections instead of reconnecting.
            if (keepAlive)
            {
                handled++;
                goto ReadNext;
            }
        }
    }

    private static string JsonEscape(string s)
    {
        // Full escaping incl. control chars: titles come from pkg SFO data
        // and must not be able to break the /catalog JSON.
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static async Task<PauseWaitOutcome> WaitWhilePausedAsync(
        CancellationToken wakeToken,
        Socket socket,
        CancellationToken reqToken,
        TimeSpan duration)
    {
        const int DisconnectPollMs = 100;
        bool infinite = duration == Timeout.InfiniteTimeSpan;
        long startTicks = Stopwatch.GetTimestamp();
        double totalMs = infinite ? double.PositiveInfinity : duration.TotalMilliseconds;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(reqToken, wakeToken);
        while (true)
        {
            if (reqToken.IsCancellationRequested)
                return PauseWaitOutcome.Canceled;
            if (wakeToken.IsCancellationRequested)
                return PauseWaitOutcome.Woken;
            if (IsSocketDisconnected(socket))
                return PauseWaitOutcome.Disconnected;

            int stepMs = DisconnectPollMs;
            if (!infinite)
            {
                double elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                double remainingMs = totalMs - elapsedMs;
                if (remainingMs <= 0)
                    return PauseWaitOutcome.IntervalElapsed;
                stepMs = Math.Clamp((int)Math.Ceiling(remainingMs), 1, DisconnectPollMs);
            }

            try
            {
                await Task.Delay(stepMs, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (reqToken.IsCancellationRequested)
                    return PauseWaitOutcome.Canceled;
                return PauseWaitOutcome.Woken;
            }
        }
    }

    private static bool IsSocketDisconnected(Socket sock)
    {
        try
        {
            if (!sock.Connected)
                return true;
            if (sock.Poll(0, SelectMode.SelectError))
                return true;
            return sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0;
        }
        catch
        {
            return true;
        }
    }

    private sealed class BufferReturnGuard
    {
        public bool Abandoned { get; private set; }
        public void Abandon() => Abandoned = true;
    }

    private static void ObserveAbandonedTask(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async ValueTask<int> ReadWithDisconnectWatchAsync(
        Stream fs,
        Memory<byte> buffer,
        Socket socket,
        CancellationTokenSource reqCts,
        BufferReturnGuard? bufGuard = null)
    {
        var readVt = fs.ReadAsync(buffer, reqCts.Token);
        if (readVt.IsCompletedSuccessfully)
            return readVt.Result;

        Task<int> readTask = readVt.AsTask();
        try
        {
            while (true)
            {
                try
                {
                    return await readTask.WaitAsync(TimeSpan.FromSeconds(1), reqCts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (IsSocketDisconnected(socket))
                    {
                        try { reqCts.Cancel(); } catch { }
                        try { await readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
                        throw new IOException("Client disconnected.");
                    }
                }
            }
        }
        catch
        {
            if (!readTask.IsCompleted)
            {
                bufGuard?.Abandon();
                ObserveAbandonedTask(readTask);
            }
            throw;
        }
    }

    private static async Task WriteWithTimeoutAsync(
        NetworkStream ns,
        ReadOnlyMemory<byte> data,
        CancellationTokenSource reqCts,
        TimeSpan timeout,
        BufferReturnGuard? bufGuard = null)
    {
        reqCts.CancelAfter(timeout);
        Task? writeTask = null;
        try
        {
            var vt = ns.WriteAsync(data, reqCts.Token);
            if (!vt.IsCompletedSuccessfully)
            {
                writeTask = vt.AsTask();
                await writeTask.WaitAsync(timeout, reqCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            if (writeTask != null && !writeTask.IsCompleted)
            {
                try { reqCts.Cancel(); } catch { }
                bufGuard?.Abandon();
                ObserveAbandonedTask(writeTask);
            }
            throw;
        }
        finally
        {
            try { reqCts.CancelAfter(Timeout.Infinite); } catch { }
        }
    }

    private static async Task<bool> WriteRawWithTimeout(
        NetworkStream ns,
        string s,
        CancellationTokenSource reqCts,
        TimeSpan timeout)
    {
        try
        {
            var b = Encoding.ASCII.GetBytes(s);
            await WriteWithTimeoutAsync(ns, b, reqCts, timeout).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasConnectionToken(string headerValue, string token)
    {
        ReadOnlySpan<char> rest = headerValue.AsSpan();
        while (!rest.IsEmpty)
        {
            int comma = rest.IndexOf(',');
            ReadOnlySpan<char> part = comma < 0 ? rest : rest[..comma];
            if (part.Trim().Equals(token.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
            if (comma < 0)
                break;
            rest = rest[(comma + 1)..];
        }
        return false;
    }

    private static async Task<bool> WriteResponseAsync(
        NetworkStream ns,
        string headers,
        byte[]? body,
        bool isHead,
        CancellationToken ct)
    {
        if (isHead || body == null || body.Length == 0)
            return await WriteRaw(ns, headers, ct);
        try
        {
            if (body.Length <= 64 * 1024)
            {
                int hdrLen = Encoding.ASCII.GetByteCount(headers);
                var packet = new byte[hdrLen + body.Length];
                Encoding.ASCII.GetBytes(headers, packet.AsSpan(0, hdrLen));
                Buffer.BlockCopy(body, 0, packet, hdrLen, body.Length);
                await ns.WriteAsync(packet, ct);
                return true;
            }
            var hb = Encoding.ASCII.GetBytes(headers);
            await ns.WriteAsync(hb, ct);
            await ns.WriteAsync(body, ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Task<bool> WriteNotFoundAsync(NetworkStream ns, string connOut, bool isHead, CancellationToken ct) =>
        WriteRaw(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\n" + connOut + (isHead ? "" : "not found"), ct);

    private static async Task<bool> WriteRaw(NetworkStream ns, string s, CancellationToken ct)
    {
        try
        {
            var b = Encoding.ASCII.GetBytes(s);
            await ns.WriteAsync(b, ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _listener.Stop();
        foreach (var state in _paused.Values)
            state.Wake();
        _sources.Clear();
        _pieces.Clear();
    }
}
