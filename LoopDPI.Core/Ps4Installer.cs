using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LoopDPI.Core;

public enum Ps4InstallMethod
{
    Unknown,
    FlatzRpi,
    NexHen,
    GoldHen,
}

public readonly record struct Ps4RpiPushResult(
    bool Ok,
    string Reply,
    Ps4InstallMethod Method,
    long? TaskId,
    string? TargetUrl)
{
    // Preserves source compatibility for existing 2-tuple deconstructions in droid/, ios/, PushAutoAsync, and tests.
    public void Deconstruct(out bool ok, out string reply)
    {
        ok = Ok;
        reply = Reply;
    }
}

/// <summary>
/// PS4 install paths, ported from marcussacana/DirectPackageInstaller:
/// 1) Remote Package Installer API at 12800 (/api/install)
/// 2) GoldHEN Payload Server at 9090 + bin injection on 9090/9021/9020.
/// Auto-detect order: RPI -> GoldHEN.
/// </summary>
public static class Ps4Installer
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static async Task<(HttpStatusCode StatusCode, string Body)?> GetResponseAsync(string url, int ms = 3000)
    {
        try
        {
            using var cts = new CancellationTokenSource(ms);
            using var resp = await Http.GetAsync(url, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            return (resp.StatusCode, body);
        }
        catch { return null; }
    }

    private static async Task<string?> GetBodyAsync(string url, int ms = 3000)
        => (await GetResponseAsync(url, ms))?.Body;

    public static async Task<bool> IsRpiOnlineAsync(string ip, int port = 12800)
    {
        var res = await GetResponseAsync($"http://{ip}:{port}/api");
        if (res == null) return false;
        var (status, body) = res.Value;
        if (!body.Contains("fail")) return false;
        if (body.Contains("Unsupported method")) return true;
        return status == HttpStatusCode.MethodNotAllowed && body.Contains("must be a POST");
    }

    public static async Task<bool> IsGoldHenOnlineAsync(string ip)
    {
        string? body = await GetBodyAsync($"http://{ip}:9090/status");
        return body != null && body.Replace(" ", "").Contains("\"status\":\"ready\"");
    }

    public static async Task<string> DetectAsync(string ip, bool fresh = false)
    {
        // Detection probes several ports with second-scale timeouts; cache
        // per IP so rapid pushes (queue) don't pay it every time. 60s TTL:
        // long enough to matter, short enough to notice a fresh RPI/HEN.
        // fresh=true skips the cache (Test button) so a stale "offline"
        // from before the receiver started can't mislead.
        if (!fresh && _detectCache.TryGetValue(ip, out var hit) &&
            (DateTime.UtcNow - hit.At).TotalSeconds < 60)
            return hit.Mode;
        string mode = await DetectUncachedAsync(ip);
        _detectCache[ip] = (mode, DateTime.UtcNow);
        return mode;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Mode, DateTime At)> _detectCache = new();

    private static async Task<string> DetectUncachedAsync(string ip)
    {
        if (await IsRpiOnlineAsync(ip)) return "rpi";
        if (await IsGoldHenOnlineAsync(ip)) return "goldhen";
        // raw binloader ports still count as goldhen-capable
        if (await CanConnectPayloadPortAsync(ip)) return "goldhen";
        return "offline";
    }

    /// <summary>
    /// Per-port diagnosis for the on-device Test button: TCP + HTTP per
    /// port so we can tell "wrong IP / isolated" apart from "no service".
    /// </summary>
    public static async Task<string> DiagnoseAsync(string ip)
    {
        var sb = new StringBuilder();
        sb.Append("12800: ").Append(await ProbeAsync(ip, 12800, "/api"));
        sb.Append(" | 9090: ").Append(await ProbeAsync(ip, 9090, "/status"));
        sb.Append(" | 9021: ").Append(await TcpOnlyAsync(ip, 9021));
        sb.Append(" | 9020: ").Append(await TcpOnlyAsync(ip, 9020));
        return sb.ToString();
    }

    private static async Task<string> TcpOnlyAsync(string ip, int port)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(2000);
            await c.ConnectAsync(ip, port, cts.Token);
            return "open";
        }
        catch { return "closed"; }
    }

    private static async Task<string> ProbeAsync(string ip, int port, string path)
    {
        string tcp = await TcpOnlyAsync(ip, port);
        if (tcp != "open") return "closed";
        try
        {
            using var cts = new CancellationTokenSource(3000);
            using var resp = await Http.GetAsync($"http://{ip}:{port}{path}", cts.Token);
            string body = (await resp.Content.ReadAsStringAsync(cts.Token)).Trim();
            if (body.Length > 70) body = body[..70] + "…";
            return $"open HTTP {(int)resp.StatusCode} {body}";
        }
        catch (Exception ex) { return "open, HTTP fail (" + ShortErr(ex.Message) + ")"; }
    }

    private static string ShortErr(string s) => s.Length > 50 ? s[..50] : s;

    public static async Task<(bool Ok, string Method, string Reply)> PushAutoAsync(
        string psIp, string pcIp, string fileUrl, PkgInfo pkg, int fileServerPort = 9898)
    {
        string method = await DetectAsync(psIp);
        switch (method)
        {
            case "rpi":
            {
                var (ok, reply) = await PushRpiAsync(psIp, fileUrl, pkg.Title);
                return (ok, "rpi", reply);
            }
            case "goldhen":
            {
                var (ok, reply) = await PushGoldHenAsync(psIp, pcIp, fileUrl, pkg, fileServerPort);
                return (ok, "goldhen", reply);
            }
            default:
                return (false, "offline", "no reply on 12800/9090/9021/9020 — enable RPI or GoldHEN Payload Server");
        }
    }

    /// <summary>
    /// GoldHEN manifest JSON (DPI RegisterJSON shape). pieces[] are parallel
    /// BGFT connections: 4 for 1GB+, 2 for 256MB+, else single piece.
    /// The PS4-side payload fetches this manifest and feeds pieces[] to
    /// BGFT — the struct URL must be this manifest, never the raw PKG
    /// (raw gives BGFT 0x80990033). packageDigest is the real PKG header
    /// digest (CNT+0xFE0), like DPI's PKGInfo.Digest.
    /// </summary>
    public const long MaxPieceSizeBytes = 4L << 30;
    public const int MaxSplitPieces = 32;

    public static int SplitCount(long fileSize)
    {
        if (fileSize <= 0)
            return 1;
        int baseline = fileSize >= (1L << 30) ? 4 : fileSize >= (256L << 20) ? 2 : 1;
        long minForMaxPiece = (fileSize + MaxPieceSizeBytes - 1) / MaxPieceSizeBytes;
        int needed = minForMaxPiece > MaxSplitPieces ? MaxSplitPieces : (int)minForMaxPiece;
        return Math.Clamp(Math.Max(baseline, needed), 1, MaxSplitPieces);
    }

    public static string BuildManifest(string fileUrl, long fileSize, string digest = "")
        => BuildManifest(_ => fileUrl, fileSize, 1, digest);

    public static string BuildManifest(Func<int, string> urlFor, long fileSize, int pieces, string digest = "")
    {
        pieces = Math.Clamp(pieces, 1, MaxSplitPieces);
        string dg = (digest ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        var sb = new StringBuilder("{\"originalFileSize\":" + fileSize);
        sb.Append(",\"packageDigest\":\"").Append(dg).Append('"');
        sb.Append(",\"numberOfSplitFiles\":").Append(pieces);
        sb.Append(",\"pieces\":[");
        for (int i = 0; i < pieces; i++)
        {
            long off = fileSize * i / pieces;
            long len = fileSize * (i + 1) / pieces - off;
            string eu = urlFor(i).Replace("\\", "\\\\").Replace("\"", "\\\"");
            if (i > 0) sb.Append(',');
            sb.Append("{\"url\":\"").Append(eu).Append('"');
            sb.Append(",\"fileOffset\":").Append(off);
            sb.Append(",\"fileSize\":").Append(len);
            sb.Append(",\"hashValue\":\"0000000000000000000000000000000000000000\"}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private const string NexHenRawUrlError = "Expected an absolute .pkg path or an http(s) link";

    private static async Task<(HttpStatusCode StatusCode, string Body)> PostRpiJsonAsync(
        string url, string json, TimeSpan? requestTimeout, CancellationToken ct)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        CancellationTokenSource? linkedCts = null;
        CancellationToken opToken = ct;
        if (requestTimeout.HasValue)
        {
            TimeSpan effectiveTimeout = requestTimeout.Value < TimeSpan.Zero ? TimeSpan.Zero : requestTimeout.Value;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(effectiveTimeout);
            opToken = linkedCts.Token;
        }
        try
        {
            using var resp = await Http.PostAsync(url, content, opToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(opToken).ConfigureAwait(false);
            return (resp.StatusCode, body);
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    private static string BuildRpiInstallJson(string fileUrl, string? name, string? iconUrl, bool rawScheme)
    {
        string pkgUrl = rawScheme
            ? RpiEscape(fileUrl.Replace(" ", "%20"))
            : EncodeUrlOnce(fileUrl.Replace("https://", "http://"));
        var sb = new StringBuilder("{\"type\":\"direct\",\"packages\":[\"");
        sb.Append(pkgUrl).Append("\"]");
        if (!string.IsNullOrWhiteSpace(name))
            sb.Append(",\"name\":\"").Append(RpiEscape(name)).Append('"');
        if (!string.IsNullOrWhiteSpace(iconUrl))
        {
            string formattedIcon = rawScheme
                ? RpiEscape(iconUrl.Replace(" ", "%20"))
                : RpiEscape(EncodeUrlOnce(iconUrl));
            sb.Append(",\"icon_url\":\"").Append(formattedIcon).Append('"');
        }
        sb.Append('}');
        return sb.ToString();
    }

    public static Action<string>? ControlLog { get; set; }
    private static readonly object _ctrlLogLock = new();

    private static string TruncateForLog(string? s, int max = 160)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        string flat = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length > max ? flat[..max] + "…" : flat;
    }

    private static void LogCtrl(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [rpi-ctrl] {message}";
        try { ControlLog?.Invoke(line); } catch { }
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PkgSender");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "push-debug.log");
            lock (_ctrlLogLock)
                File.AppendAllText(path, line + "\n");
        }
        catch { }
    }

    private static long? TryParseTaskId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (!doc.RootElement.TryGetProperty("task_id", out var el))
                return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long id))
                return id;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long strId))
                return strId;
        }
        catch { }
        return null;
    }

    public static Task<Ps4RpiPushResult> PushRpiAsync(
        string psIp, string fileUrl, string? name = null, string? iconUrl = null, int port = 12800,
        CancellationToken ct = default)
        => PushRpiCoreAsync(psIp, fileUrl, name, iconUrl, port, requestTimeout: null, ct: ct);

    internal static async Task<Ps4RpiPushResult> PushRpiCoreAsync(
        string psIp, string fileUrl, string? name = null, string? iconUrl = null, int port = 12800,
        TimeSpan? requestTimeout = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            string endpoint = $"http://{psIp}:{port}/api/install";
            string rawUrl = fileUrl.Replace(" ", "%20");
            // Issue #6: URLs with spaces/special chars failed on the console.
            // Packages were already percent-encoded; icon_url was not, and the
            // receiver never decoded it. Encode both exactly once so the
            // receiver's url_decode yields a usable URL either way.
            // Same shape as ConsoleClient.PushAsync: our own receiver (which
            // also answers the RPI probe) shows name/cover from these; a real
            // RPI just ignores the extra fields.
            string json = BuildRpiInstallJson(fileUrl, name, iconUrl, rawScheme: false);
            var (status, body) = await PostRpiJsonAsync(endpoint, json, requestTimeout, ct).ConfigureAwait(false);

            // nexHEN's :12800 /api/install validates raw http(s):// prefixes without
            // calling url_decode() and rejects percent-encoded URLs with HTTP 400.
            // Retry once using raw-scheme URLs while keeping attempt 1 untouched
            // for flatz's classic RPI and PS5 pkg-receiver.elf.
            if (status == HttpStatusCode.BadRequest &&
                !body.Contains("\"success\"") &&
                body.Contains(NexHenRawUrlError, StringComparison.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string rawJson = BuildRpiInstallJson(fileUrl, name, iconUrl, rawScheme: true);
                (_, body) = await PostRpiJsonAsync(endpoint, rawJson, requestTimeout, ct).ConfigureAwait(false);
                bool rawOk = body.Contains("\"success\"");
                return new Ps4RpiPushResult(
                    rawOk,
                    body,
                    rawOk ? Ps4InstallMethod.NexHen : Ps4InstallMethod.Unknown,
                    null,
                    rawOk ? rawUrl : null);
            }

            bool ok = body.Contains("\"success\"");
            if (!ok)
                return new Ps4RpiPushResult(false, body, Ps4InstallMethod.Unknown, null, null);

            long? taskId = TryParseTaskId(body);
            if (!taskId.HasValue &&
                (body.Contains("Queued", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("already_queued", StringComparison.OrdinalIgnoreCase)))
            {
                return new Ps4RpiPushResult(true, body, Ps4InstallMethod.NexHen, null, rawUrl);
            }

            return new Ps4RpiPushResult(true, body, Ps4InstallMethod.FlatzRpi, taskId, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            return new Ps4RpiPushResult(false, ex.Message, Ps4InstallMethod.Unknown, null, null);
        }
    }

    public static async Task<long?> FindNexHenTaskIdAsync(
        string ps4Ip, string targetUrl, CancellationToken ct = default, int port = 12800)
    {
        if (string.IsNullOrWhiteSpace(targetUrl))
            return null;
        string trimmed = targetUrl.Trim();
        string encodedSpaces = trimmed.Replace(" ", "%20");
        string url = $"http://{ps4Ip}:{port}/state";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await Http.GetAsync(url, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                LogCtrl($"nexhen /state find target={TruncateForLog(trimmed, 100)} -> HTTP {(int)resp.StatusCode} {TruncateForLog(body)}");
                return null;
            }

            long? bestId = null;
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("items", out var items) &&
                items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!item.TryGetProperty("target", out var targetEl) || targetEl.ValueKind != JsonValueKind.String)
                        continue;
                    string itemTarget = (targetEl.GetString() ?? "").Trim();
                    if (!itemTarget.Equals(trimmed, StringComparison.OrdinalIgnoreCase) &&
                        !itemTarget.Equals(encodedSpaces, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!item.TryGetProperty("id", out var idEl))
                        continue;
                    long parsedId;
                    if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out parsedId)) { }
                    else if (idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out parsedId)) { }
                    else continue;

                    if (!bestId.HasValue || parsedId > bestId.Value)
                        bestId = parsedId;
                }
            }

            LogCtrl($"nexhen /state find target={TruncateForLog(trimmed, 100)} -> {(bestId.HasValue ? $"id={bestId.Value}" : "not-found")}");
            return bestId;
        }
        catch (Exception ex)
        {
            LogCtrl($"nexhen /state find target={TruncateForLog(trimmed, 100)} -> ERR {ex.GetType().Name}: {TruncateForLog(ex.Message)}");
            return null;
        }
    }

    public static async Task<string?> GetNexHenTaskStateAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
    {
        string url = $"http://{ps4Ip}:{port}/state";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await Http.GetAsync(url, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                LogCtrl($"nexhen /state id={taskId} -> HTTP {(int)resp.StatusCode} {TruncateForLog(body)}");
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("items", out var items) &&
                items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!item.TryGetProperty("id", out var idEl))
                        continue;
                    long parsedId;
                    if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out parsedId)) { }
                    else if (idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out parsedId)) { }
                    else continue;

                    if (parsedId != taskId)
                        continue;
                    string? state = item.TryGetProperty("state", out var stateEl) && stateEl.ValueKind == JsonValueKind.String
                        ? stateEl.GetString()
                        : null;
                    LogCtrl($"nexhen /state id={taskId} -> state={state ?? "null"}");
                    return state;
                }
            }

            LogCtrl($"nexhen /state id={taskId} -> not-found");
            return null;
        }
        catch (Exception ex)
        {
            LogCtrl($"nexhen /state id={taskId} -> ERR {ex.GetType().Name}: {TruncateForLog(ex.Message)}");
            return null;
        }
    }

    private static async Task<(bool Ok, string Reply)> PostNexHenActionAsync(
        string ps4Ip, string action, long taskId, TimeSpan timeout, CancellationToken ct, int port)
    {
        string url = $"http://{ps4Ip}:{port}/{action}?id={taskId}";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var content = new ByteArrayContent(Array.Empty<byte>());
            using var resp = await Http.PostAsync(url, content, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            bool ok = resp.StatusCode == HttpStatusCode.OK;
            LogCtrl($"nexhen /{action}?id={taskId} -> HTTP {(int)resp.StatusCode} ok={ok} {TruncateForLog(body)}");
            return (ok, body);
        }
        catch (Exception ex)
        {
            LogCtrl($"nexhen /{action}?id={taskId} -> ERR {ex.GetType().Name}: {TruncateForLog(ex.Message)}");
            return (false, ex.Message);
        }
    }

    public static Task<(bool Ok, string Reply)> PauseNexHenTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostNexHenActionAsync(ps4Ip, "pause", taskId, TimeSpan.FromSeconds(5), ct, port);

    public static Task<(bool Ok, string Reply)> ResumeNexHenTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostNexHenActionAsync(ps4Ip, "resume", taskId, TimeSpan.FromSeconds(5), ct, port);

    public static Task<(bool Ok, string Reply)> RetryNexHenTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostNexHenActionAsync(ps4Ip, "retry", taskId, TimeSpan.FromSeconds(5), ct, port);

    public static Task<(bool Ok, string Reply)> CancelNexHenTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostNexHenActionAsync(ps4Ip, "cancel", taskId, TimeSpan.FromSeconds(3), ct, port);

    private static async Task<(bool Ok, string Reply)> PostFlatzActionAsync(
        string ps4Ip, string path, long taskId, CancellationToken ct, int port)
    {
        string url = $"http://{ps4Ip}:{port}{path}";
        string json = $"{{\"task_id\":{taskId}}}";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            bool ok = resp.IsSuccessStatusCode && body.Contains("\"success\"", StringComparison.Ordinal);
            LogCtrl($"flatz {path} task_id={taskId} -> HTTP {(int)resp.StatusCode} ok={ok} {TruncateForLog(body)}");
            return (ok, body);
        }
        catch (Exception ex)
        {
            LogCtrl($"flatz {path} task_id={taskId} -> ERR {ex.GetType().Name}: {TruncateForLog(ex.Message)}");
            return (false, ex.Message);
        }
    }

    public static Task<(bool Ok, string Reply)> PauseFlatzTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostFlatzActionAsync(ps4Ip, "/api/pause_task", taskId, ct, port);

    public static Task<(bool Ok, string Reply)> ResumeFlatzTaskAsync(
        string ps4Ip, long taskId, CancellationToken ct = default, int port = 12800)
        => PostFlatzActionAsync(ps4Ip, "/api/resume_task", taskId, ct, port);

    private static string RpiEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");

    /// <summary>
    /// Percent-encode a URL exactly once (issue #6). Plain EscapeDataString
    /// would double-encode an already-encoded URL (% -> %25); unescaping
    /// first keeps idempotent behaviour for both raw and encoded input.
    /// </summary>
    internal static string EncodeUrlOnce(string url) =>
        Uri.EscapeDataString(Uri.UnescapeDataString(url));

    // ---- GoldHEN path: inject ps4_dpi_payload.bin, then send PKG info ----

    private static byte[] LoadPayload()
    {
        // embedded resource first, file fallback (dev tree)
        var asm = typeof(Ps4Installer).Assembly;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith("ps4_dpi_payload.bin", StringComparison.OrdinalIgnoreCase))
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ps4_dpi_payload.bin"),
            "/app/pkg-sender/LoopDPI.Core/ps4_dpi_payload.bin",
        };
        if (OperatingSystem.IsWindows())
            candidates.Add("D:\\OpenCode\\pkg-sender\\LoopDPI.Core\\ps4_dpi_payload.bin");
        foreach (var p in candidates)
            if (File.Exists(p)) return File.ReadAllBytes(p);
        return Array.Empty<byte>();
    }

    private static readonly int[] DefaultPayloadPorts = { 9090, 9021, 9020 };
    internal const int DefaultPayloadConnectTimeoutMs = 3000;
    internal const int PayloadSendTimeoutMs = 3000;
    internal const int DefaultRetryDelayBaseMs = 2000;
    internal const int CallbackSendTimeoutMs = 5000;

    private static async Task<Socket?> ConnectPayloadAsync(
        string ip,
        int[]? ports = null,
        int connectTimeoutMs = DefaultPayloadConnectTimeoutMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IPAddress addr;
        try { addr = IPAddress.Parse(ip); }
        catch { return null; }

        int effectiveTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : DefaultPayloadConnectTimeoutMs;
        foreach (int port in ports is { Length: > 0 } ? ports : DefaultPayloadPorts)
        {
            ct.ThrowIfCancellationRequested();
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = PayloadSendTimeoutMs,
                ReceiveTimeout = 3000,
            };
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(effectiveTimeoutMs);
                await sock.ConnectAsync(new IPEndPoint(addr, port), cts.Token).ConfigureAwait(false);
                if (sock.Connected) return sock;
                sock.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sock.Dispose();
                throw;
            }
            catch
            {
                sock.Dispose();
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    private static async Task<bool> CanConnectPayloadPortAsync(string ip)
        => (await ConnectPayloadAsync(ip)) is Socket s ? CloseAnd(s, true) : false;

    private static bool CloseAnd(Socket s, bool v)
    {
        try { s.Shutdown(SocketShutdown.Both); } catch { }
        s.Close();
        return v;
    }

    /// <summary>
    /// GoldHEN install: local callback listener + payload inject + PKG info struct.
    /// fileUrl is the JSON manifest URL (RangeFileServer.ManifestUrlFor) —
    /// DPI protocol: the payload fetches the manifest, BGFT takes pieces[].
    /// DPI rule: ONE inject per push, never more. The binloader drops
    /// connections often, so connecting+sending is retried — but once the
    /// bytes are on the wire we wait for the callback exactly once. A second
    /// inject would start a DUPLICATE install (double console notification).
    /// No callback → honest fail, manual ⟳ Reinstall.
    /// </summary>
    public static Task<(bool Ok, string Reply)> PushGoldHenAsync(
        string psIp, string pcIp, string fileUrl, PkgInfo pkg,
        int fileServerPort = 9898, int timeoutSec = 15, int attempts = 3,
        CancellationToken ct = default)
        => PushGoldHenCoreAsync(
            psIp, pcIp, fileUrl, pkg, fileServerPort,
            TimeSpan.FromSeconds(timeoutSec), attempts,
            payloadPorts: null,
            connectTimeoutMs: DefaultPayloadConnectTimeoutMs,
            retryDelayBaseMs: DefaultRetryDelayBaseMs,
            callbackBindAddress: null,
            ct: ct);

    internal static async Task<(bool Ok, string Reply)> PushGoldHenCoreAsync(
        string psIp, string pcIp, string fileUrl, PkgInfo pkg,
        int fileServerPort = 9898,
        TimeSpan? acceptTimeout = null,
        int attempts = 3,
        int[]? payloadPorts = null,
        int connectTimeoutMs = DefaultPayloadConnectTimeoutMs,
        int retryDelayBaseMs = DefaultRetryDelayBaseMs,
        IPAddress? callbackBindAddress = null,
        Action<int>? onAttempt = null,
        Action<int>? onRetryDelay = null,
        Action<int>? onWaitingForCallback = null,
        Action<Socket>? onCallbackSocketConfigured = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        byte[] payload = LoadPayload();
        if (payload.Length == 0)
            return (false, "ps4_dpi_payload.bin missing");
        int marker = IndexOf(payload, new byte[] { 0xB4, 0xB4, 0xB4, 0xB4, 0xB4, 0xB4 });
        if (marker < 0)
            return (false, "payload marker not found");

        // callback listener (PS4 connects back with PKG info request).
        // Bound once: the port is patched into the payload, so every
        // send-attempt shares it and exactly one callback is ever awaited.
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(callbackBindAddress ?? IPAddress.Any, 0));
            listener.Listen(1);
        }
        catch (Exception ex)
        {
            return (false, "PC listener failed: " + ex.Message);
        }
        int cbPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        // patch PC IP + callback port into payload
        byte[] patched = (byte[])payload.Clone();
        try
        {
            IPAddress.Parse(pcIp).GetAddressBytes().CopyTo(patched, marker);
        }
        catch
        {
            return (false, "bad PC IP for payload patch: " + pcIp);
        }
        byte[] portBytes = BitConverter.GetBytes((ushort)cbPort);
        if (BitConverter.IsLittleEndian) Array.Reverse(portBytes);
        portBytes.CopyTo(patched, marker + 4);

        // Phase 1 (retried): get the bytes into the binloader.
        string lastErr = "";
        bool injected = false;
        for (int a = 1; a <= attempts; a++)
        {
            ct.ThrowIfCancellationRequested();
            onAttempt?.Invoke(a);
            string tag = attempts > 1 ? $" [try {a}/{attempts}]" : "";
            using var ps = await ConnectPayloadAsync(psIp, payloadPorts, connectTimeoutMs, ct).ConfigureAwait(false);
            if (ps == null)
            {
                lastErr = "binloader closed on 9090/9021/9020 — re-enable the GoldHEN Payload Server / BinLoader" + tag;
            }
            else
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    try { ps.SendBufferSize = patched.Length; } catch { }
                    using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sendCts.CancelAfter(PayloadSendTimeoutMs);
                    int sent = 0;
                    while (sent < patched.Length)
                    {
                        int n = await ps.SendAsync(patched.AsMemory(sent), SocketFlags.None, sendCts.Token).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        sent += n;
                    }
                    if (sent != patched.Length)
                        lastErr = "payload short-send" + tag;
                    else
                    {
                        injected = true;
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                        ct.ThrowIfCancellationRequested();
                    lastErr = "payload send failed: " + ex.Message + tag;
                }
                finally
                {
                    try { ps.Shutdown(SocketShutdown.Both); } catch { }
                    ps.Close();
                }
            }
            if (a < attempts)
            {
                ct.ThrowIfCancellationRequested();
                onRetryDelay?.Invoke(a);
                int delayMs = Math.Max(0, retryDelayBaseMs * a);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        if (!injected)
            return (false, lastErr + $" (after {attempts} tries — re-enable the GoldHEN Payload Server / BinLoader on the console and retry)");

        // Phase 2 (once): wait for the single callback, then hand over the PKG.
        ct.ThrowIfCancellationRequested();
        onWaitingForCallback?.Invoke(cbPort);
        TimeSpan effectiveAcceptTimeout = acceptTimeout ?? TimeSpan.FromSeconds(15);
        if (effectiveAcceptTimeout < TimeSpan.Zero)
            effectiveAcceptTimeout = TimeSpan.Zero;
        Socket? cb;
        try
        {
            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acceptCts.CancelAfter(effectiveAcceptTimeout);
            cb = await listener.AcceptAsync(acceptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            return (false, "payload sent but console did not call back (PC IP / firewall?) — use ⟳ Reinstall, never auto-pushed twice");
        }
        if (ct.IsCancellationRequested)
        {
            try { cb.Dispose(); } catch { }
            ct.ThrowIfCancellationRequested();
        }
        return AnswerGoldHenCallback(cb, fileUrl, pkg, onCallbackSocketConfigured);
    }

    /// <summary>Send the PKG info struct over an accepted console callback.</summary>
    internal static (bool Ok, string Reply) AnswerGoldHenCallback(
        Socket cb, string fileUrl, PkgInfo pkg, Action<Socket>? onSocketConfigured = null)
    {
        using (cb)
        {
            cb.NoDelay = true;
            cb.SendTimeout = CallbackSendTimeoutMs;
            onSocketConfigured?.Invoke(cb);
            byte[] urlB = Encoding.UTF8.GetBytes(fileUrl);
            byte[] nameB = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(pkg.Title) ? pkg.TitleId : pkg.Title);
            byte[] idB = Encoding.UTF8.GetBytes(pkg.ContentId ?? "");
            // BGFT wants PS4-prefixed type (PS4GD/PS4AC...), like DPI's BGFTContentType.
            // Raw category ("gd") or empty (PS5 fallback) gives BGFT 0x80990033.
            string cat = (pkg.ContentType ?? "").Trim().ToUpperInvariant();
            if (cat.StartsWith("PS4")) { }
            else if (cat.Length == 0) cat = "PS4GD";
            else cat = "PS4" + cat;
            byte[] typeB = Encoding.UTF8.GetBytes(cat);
            byte[] sizeB = BitConverter.GetBytes(pkg.PackageSize);
            byte[] iconB = pkg.IconData ?? Array.Empty<byte>();

            using var ms = new MemoryStream();
            void U32(uint v) => ms.Write(BitConverter.GetBytes(v));
            void Blob(byte[] b) { U32((uint)b.Length); ms.Write(b, 0, b.Length); }
            U32(1); // new package
            Blob(urlB); Blob(nameB); Blob(idB); Blob(typeB);
            ms.Write(sizeB, 0, sizeB.Length);
            if (iconB.Length == 0) U32(0); else Blob(iconB);

            byte[] buf = ms.ToArray();
            try
            {
                int sent = 0;
                while (sent < buf.Length)
                {
                    int n = cb.Send(buf, sent, buf.Length - sent, SocketFlags.None);
                    if (n <= 0)
                        return (false, "callback short-send");
                    sent += n;
                }
            }
            catch (Exception ex) { return (false, "callback send failed: " + ex.Message); }
        }
        return (true, "Package Sent via GoldHEN");
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++)
                if (hay[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
