using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LoopDPI.Core;

/// <summary>Minimal RPI-compatible client for LoopDPI on the PS5 (port 12800, PS4 fallback 9090).</summary>
public static class ConsoleClient
{
    private static readonly int[] Ports = { 12800, 9090 };

    internal static ReadOnlySpan<int> DefaultPorts => Ports;

    internal static readonly HttpClient SharedHttp = CreateSharedClient();

    private static HttpClient CreateSharedClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>GET path from the first reachable port (12800, then 9090). Null if none.</summary>
    private static Task<string?> GetAnyAsync(string psIp, string path, int seconds = 15, CancellationToken ct = default)
        => GetAnyAsync(psIp, path, TimeSpan.FromSeconds(seconds), Ports, ct);

    internal static async Task<string?> GetAnyAsync(
        string psIp, string path, TimeSpan timeout, int[] ports, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (int p in ports)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var cts = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : new CancellationTokenSource();
                cts.CancelAfter(timeout);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{psIp}:{p}{path}");
                using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    continue;
                return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                ct.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    /// <summary>POST json to the first port that answers 2xx. Returns body or null.</summary>
    private static Task<string?> PostAnyAsync(string psIp, string path, string json, int seconds = 15, CancellationToken ct = default)
        => PostAnyAsync(psIp, path, json, TimeSpan.FromSeconds(seconds), Ports, ct);

    internal static async Task<string?> PostAnyAsync(
        string psIp, string path, string json, TimeSpan timeout, int[] ports, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (int p in ports)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var cts = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : new CancellationTokenSource();
                cts.CancelAfter(timeout);
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{psIp}:{p}{path}")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                ct.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    public static Task<bool> IsOnlineAsync(string psIp)
        => IsOnlineAsync(psIp, Ports, TimeSpan.FromSeconds(3));

    internal static async Task<bool> IsOnlineAsync(
        string psIp, int[] ports, TimeSpan timeout, CancellationToken ct = default)
    {
        string? body = await GetAnyAsync(psIp, "/api", timeout, ports, ct).ConfigureAwait(false);
        return body != null && body.Contains("Unsupported method") && body.Contains("fail");
    }

    public static async Task<(bool Ok, string Reply)> PushAsync(string psIp, string url, string? name = null, string? iconUrl = null)
    {
        // LoopDPI + RPI both accept this shape; URL travels encoded.
        // Issue #6: icon_url must be encoded exactly like packages, otherwise
        // spaces/special chars fail the install on the console.
        string enc = Ps4Installer.EncodeUrlOnce(url.Replace("https://", "http://"));
        string json = $"{{\"type\":\"direct\",\"packages\":[\"{enc}\"]}}";
        if (!string.IsNullOrWhiteSpace(name))
            json = $"{{\"type\":\"direct\",\"packages\":[\"{enc}\"],\"name\":\"{JsonEscape(name)}\"}}";
        if (!string.IsNullOrWhiteSpace(iconUrl))
        {
            // Insert icon_url before the closing brace.
            json = json[..^1] + $",\"icon_url\":\"{JsonEscape(Ps4Installer.EncodeUrlOnce(iconUrl))}\"}}";
        }
        string? body = await PostAnyAsync(psIp, "/api/install", json).ConfigureAwait(false);
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                    "PkgSender", "push-debug.log"),
                $"{System.DateTime.Now:yyyy-MM-dd HH:mm:ss} [push] ps={psIp} name={name} icon={iconUrl} url={url} reply={body}\n");
        }
        catch { }
        if (body == null)
            return (false, "no reply on 12800/9090");
        return (body.Contains("\"success\""), body);
    }

    /// <summary>
    /// Last AppInstUtil InstallByPackage result from the receiver's /api/version:
    /// -998 while a worker is running, 0 = accepted, other = SCE error code.
    /// Null when the console is offline or runs an old payload without the field.
    /// </summary>
    public static Task<int?> GetInstallRcAsync(string psIp)
        => GetInstallRcAsync(psIp, Ports, TimeSpan.FromSeconds(3));

    internal static async Task<int?> GetInstallRcAsync(
        string psIp, int[] ports, TimeSpan timeout, CancellationToken ct = default)
    {
        string? body = await GetAnyAsync(psIp, "/api/version", timeout, ports, ct).ConfigureAwait(false);
        if (body == null) return null;
        const string key = "\"last_install_rc\":";
        int i = body.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        int j = i;
        if (j < body.Length && body[j] == '-') j++;
        int d = j;
        while (j < body.Length && body[j] >= '0' && body[j] <= '9') j++;
        if (j == d) return null;
        return int.TryParse(body.AsSpan(i, j - i), out int rc) ? rc : (int?)null;
    }

    public static Task<(bool Supported, bool Busy)> GetStatusAsync(string psIp)
        => GetStatusAsync(psIp, Ports, TimeSpan.FromSeconds(10));

    internal static async Task<(bool Supported, bool Busy)> GetStatusAsync(
        string psIp, int[] ports, TimeSpan timeout, CancellationToken ct = default)
    {
        string? body = await GetAnyAsync(psIp, "/api/status", timeout, ports, ct).ConfigureAwait(false);
        if (body == null)
            return (false, false);
        // New payload: {"busy":true,"active":1}. Old ones answer the
        // WebUI HTML here -> no "busy" key -> unsupported.
        if (!body.Contains("busy"))
            return (false, false);
        return (true, body.Contains("\"busy\":true"));
    }

    /// <summary>
    /// Ask the receiver to pull a PC file into /data/homebrew itself
    /// (Images tab copy, now also from the PC app). The PC file server
    /// must serve the URL (/pkg/{id} covers every registered file).
    /// resume = continue a partial file instead of starting over.
    /// </summary>
    public static async Task<(bool Ok, string Reply)> PullAsync(string psIp, string url, string remotePath, bool resume = false)
    {
        string json = $"{{\"url\":\"{JsonEscape(url)}\",\"path\":\"{JsonEscape(remotePath)}\",\"mode\":\"{(resume ? "resume" : "overwrite")}\"}}";
        string? body = await PostAnyAsync(psIp, "/api/files/pull", json).ConfigureAwait(false);
        if (body == null)
            return (false, "no reply on 12800/9090");
        return (body.Contains("started") || body.Contains("\"ok\""), body);
    }

    /// <summary>
    /// Pull-copy progress from GET /api/status: (active, name, got, want, paused).
    /// </summary>
    public static Task<(bool Active, string Name, long Got, long Want, bool Paused)> GetPullAsync(string psIp)
        => GetPullAsync(psIp, Ports, TimeSpan.FromSeconds(10));

    internal static async Task<(bool Active, string Name, long Got, long Want, bool Paused)> GetPullAsync(
        string psIp, int[] ports, TimeSpan timeout, CancellationToken ct = default)
    {
        string? body = await GetAnyAsync(psIp, "/api/status", timeout, ports, ct).ConfigureAwait(false);
        if (body == null)
            return (false, "", 0, -1, false);
        bool active = body.Contains("\"pull\":true");
        string name = StrField(body, "pullName");
        long got = LongField(body, "pullGot");
        long want = LongField(body, "pullWant");
        bool paused = body.Contains("\"pullPaused\":true");
        return (active, name, got, want, paused);
    }

    /// <summary>Stop the receiver's running pull copy (partial stays for resume).</summary>
    public static Task<bool> PullCancelAsync(string psIp)
        => PullCancelAsync(psIp, Ports, TimeSpan.FromSeconds(10));

    internal static async Task<bool> PullCancelAsync(
        string psIp, int[] ports, TimeSpan timeout, CancellationToken ct = default)
    {
        string? body = await PostAnyAsync(psIp, "/api/pull/cancel", "{}", timeout, ports, ct).ConfigureAwait(false);
        return body != null && body.Contains("\"ok\"");
    }
    /// <summary>Pause/unpause the receiver's running pull copy.</summary>
    public static async Task<bool> PullPauseAsync(string psIp, bool paused)
    {
        string json = $"{{\"paused\":{(paused ? 1 : 0)}}}";
        string? body = await PostAnyAsync(psIp, "/api/pull/pause", json, 10).ConfigureAwait(false);
        return body != null && body.Contains("\"ok\"");
    }

    private static string StrField(string body, string key)
    {
        try
        {
            string pat = "\"" + key + "\":\"";
            int i = body.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0)
                return "";
            i += pat.Length;
            int j = body.IndexOf('"', i);
            return j < 0 ? "" : body[i..j];
        }
        catch
        {
            return "";
        }
    }

    private static long LongField(string body, string key)
    {
        try
        {
            string pat = "\"" + key + "\":";
            int i = body.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0)
                return -1;
            i += pat.Length;
            int j = i;
            while (j < body.Length && (char.IsDigit(body[j]) || body[j] == '-'))
                j++;
            return long.TryParse(body[i..j], out long v) ? v : -1;
        }
        catch
        {
            return -1;
        }
    }
    /// <summary>
    /// Remote file size via GET /api/files/stat?path= : (exists, size).
    /// Used to verify a pull copy really landed byte-complete.
    /// </summary>
    public static async Task<(bool Exists, long Size)> StatAsync(string psIp, string remotePath)
    {
        string? body = await GetAnyAsync(psIp,
            "/api/files/stat?path=" + Uri.EscapeDataString(remotePath), 10).ConfigureAwait(false);
        if (body == null)
            return (false, -1);
        return (body.Contains("\"exists\":true"), LongField(body, "size"));
    }
    private static string JsonEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
}
