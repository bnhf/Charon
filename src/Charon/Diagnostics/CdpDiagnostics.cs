using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Charon.Diagnostics;

/// <summary>
/// Chrome DevTools probes used for troubleshooting. Each probe opens its own short-lived CDP
/// connection so it never consumes messages from (or aborts) the tuner's main control socket.
/// </summary>
internal static partial class CdpDiagnostics
{
    private static readonly object Gate = new();
    private static string? _capabilitiesLoggedFor;
    private static bool _capabilitiesProbeRunning;

    private const int MaxSavedScreenshots = 20;
    private static string ScreenshotDirectory => Path.Combine(AppContext.BaseDirectory, "Diagnostics");

    /// <summary>
    /// Logs Chrome's GPU, feature status and hardware video encode/decode support. Runs at most once
    /// per Chrome version per Charon run (keyed on chrome.exe's file version, checked before any
    /// connection is made), since the answer only changes when Chrome or drivers change.
    /// </summary>
    public static async Task LogChromeCapabilitiesOnceAsync(string? browserWsUrl, string chromeVersion, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(browserWsUrl) || log is null) return;
        lock (Gate)
        {
            if (_capabilitiesProbeRunning || _capabilitiesLoggedFor == chromeVersion) return;
            _capabilitiesProbeRunning = true;
        }

        try
        {
            using var ws = await ConnectAsync(browserWsUrl, ct);
            if (ws is null)
            {
                log("[Diag] Chrome GPU probe failed: could not connect to browser debug socket.");
                return;
            }

            var info = await CallAsync(ws, 1, "SystemInfo.getInfo", new { }, TimeSpan.FromSeconds(5), ct);
            if (info is not { } root || !root.TryGetProperty("result", out var result) || !result.TryGetProperty("gpu", out var gpu))
            {
                log("[Diag] Chrome GPU probe timed out or returned no GPU info (GPU process may be hung).");
                return;
            }

            var lines = FormatCapabilities(chromeVersion, gpu);
            lock (Gate) _capabilitiesLoggedFor = chromeVersion;
            SystemDiagnostics.RecordChromeCapabilities(lines);
            foreach (string line in lines)
                log($"[Diag] {line}");
        }
        catch
        {
        }
        finally
        {
            lock (Gate) _capabilitiesProbeRunning = false;
        }
    }

    private static List<string> FormatCapabilities(string product, JsonElement gpu)
    {
        var lines = new List<string>();

        string renderer = gpu.TryGetProperty("auxAttributes", out var aux) && aux.TryGetProperty("glRenderer", out var gl) ? gl.GetString() ?? "" : "";
        string driver = "";
        if (gpu.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array && devices.GetArrayLength() > 0)
        {
            var d = devices[0];
            driver = d.TryGetProperty("driverVersion", out var dv) ? dv.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(renderer) && d.TryGetProperty("deviceString", out var ds))
                renderer = ds.GetString() ?? "";
            if (string.IsNullOrEmpty(renderer) && d.TryGetProperty("vendorId", out var vid) && d.TryGetProperty("deviceId", out var did))
                renderer = $"vendor 0x{(long)vid.GetDouble():X4} device 0x{(long)did.GetDouble():X4}";
        }
        // glRenderer looks like "ANGLE (Intel, Intel(R) Arc(TM) A380 Graphics (0x000056A5) Direct3D11 vs_5_0 ps_5_0, D3D11-32.0...)".
        // Keep just the GPU name and API; fall back to the raw string if Chrome changes the format.
        string gpuName = renderer;
        var angle = AngleRendererPattern().Match(renderer);
        if (angle.Success)
            gpuName = $"{angle.Groups["name"].Value.Trim()}, {angle.Groups["api"].Value}";
        lines.Add($"Chrome GPU: {(gpuName.Length > 0 ? gpuName : "unknown")}{(driver.Length > 0 ? $", driver {driver}" : "")}");

        if (renderer.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
        {
            lines.Add("WARNING: Chrome is rendering in software, not on the GPU");
            lines.Add("  Fix: check the GPU driver and chrome://gpu; capture will be slow and CPU heavy");
        }

        string videoEncodeStatus = "";
        if (gpu.TryGetProperty("featureStatus", out var features) && features.ValueKind == JsonValueKind.Object)
        {
            (string Key, string Name)[] keys =
                [("gpu_compositing", "compositing"), ("rasterization", "rasterization"), ("video_decode", "video decode"), ("video_encode", "video encode")];
            var present = keys
                .Where(k => features.TryGetProperty(k.Key, out _))
                .Select(k => (k.Name, Status: features.GetProperty(k.Key).GetString() ?? "?"))
                .ToList();
            if (present.Count > 0)
            {
                lines.Add(present.All(p => p.Status.StartsWith("enabled", StringComparison.Ordinal))
                    ? $"Chrome features: {string.Join(", ", present.Select(p => p.Name))} all enabled"
                    : $"Chrome features: {string.Join(", ", present.Select(p => $"{p.Name}={p.Status}"))}");
            }
            if (features.TryGetProperty("video_encode", out var ve)) videoEncodeStatus = ve.GetString() ?? "";
        }

        var encoders = new List<string>();
        if (gpu.TryGetProperty("videoEncoding", out var enc) && enc.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in enc.EnumerateArray())
            {
                string profile = e.TryGetProperty("profile", out var pr) ? pr.GetString() ?? "?" : "?";
                string res = e.TryGetProperty("maxResolution", out var mr) ? $"{mr.GetProperty("width").GetInt32()}x{mr.GetProperty("height").GetInt32()}" : "?";
                string fps = e.TryGetProperty("maxFramerateNumerator", out var n) && e.TryGetProperty("maxFramerateDenominator", out var den) && den.GetInt32() > 0
                    ? $"@{n.GetInt32() / den.GetInt32()}"
                    : "";
                string entry = $"{profile} {res}{fps}";
                if (!encoders.Contains(entry)) encoders.Add(entry);
            }
        }
        // Recent Chrome versions often leave these lists empty even when hardware video works, so
        // they're informational only. The capture extension's VideoEncoder check is the real answer.
        if (encoders.Count > 0)
            lines.Add($"Chrome HW encode: {string.Join("; ", encoders)}");

        if (gpu.TryGetProperty("videoDecoding", out var dec) && dec.ValueKind == JsonValueKind.Array)
        {
            var codecs = dec.EnumerateArray()
                .Select(x => x.TryGetProperty("profile", out var pr) ? (pr.GetString() ?? "").Split(' ')[0] : "")
                .Where(x => x.Length > 0)
                .Distinct()
                .ToList();
            if (codecs.Count > 0)
                lines.Add($"Chrome HW decode: {string.Join(", ", codecs)}");
        }

        if (videoEncodeStatus.Length > 0 && !videoEncodeStatus.StartsWith("enabled", StringComparison.Ordinal))
        {
            lines.Add($"WARNING: Chrome hardware video encoding is {videoEncodeStatus}");
            lines.Add("  Note: capture encodes in software (CPU heavy, may stall at 1080p)");
        }

        return lines.SelectMany(l => SystemDiagnostics.WrapForLog(l, SystemDiagnostics.MaxDiagMessage)).ToList();
    }

    [GeneratedRegex(@"^ANGLE \([^,]+, (?<name>.+?) \(0x[0-9A-Fa-f]+\) (?<api>[A-Za-z0-9]+)")]
    private static partial Regex AngleRendererPattern();

    private const string PageStateScript = """
        (async () => {
          try {
            const vids = Array.from(document.querySelectorAll('video'));
            const v = vids.slice().sort((a, b) => (b.videoWidth * b.videoHeight) - (a.videoWidth * a.videoHeight))[0];
            const o = { url: location.protocol.startsWith('http') ? location.origin + location.pathname : location.protocol, title: (document.title || '').slice(0, 80), doc: document.readyState, videos: vids.length };
            if (v) {
              const t1 = v.currentTime;
              await new Promise(r => setTimeout(r, 300));
              Object.assign(o, {
                readyState: v.readyState, networkState: v.networkState, paused: v.paused, ended: v.ended,
                muted: v.muted, volume: +v.volume.toFixed(2), currentTime: +v.currentTime.toFixed(1),
                advancing: v.currentTime > t1, size: v.videoWidth + 'x' + v.videoHeight,
                error: v.error ? (v.error.code + ' ' + (v.error.message || '')).trim() : null, drm: !!v.mediaKeys
              });
            }
            const dlg = Array.from(document.querySelectorAll('[role=dialog],[role=alertdialog],[aria-modal=true]'))
              .find(d => d.getClientRects().length > 0);
            if (dlg) o.dialog = (dlg.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 120);
            return JSON.stringify(o);
          } catch (e) {
            return 'script error: ' + e.message;
          }
        })()
        """;

    /// <summary>
    /// Logs what the tuner page is doing (URL, video element state, visible dialogs) and optionally saves a screenshot. Only called on capture failures. The whole probe,
    /// screenshot included, is bounded by <paramref name="budget"/> so callers know the worst case.
    /// </summary>
    public static async Task LogPageStateAsync(string? pageWsUrl, int tunerId, string label, bool screenshot, TimeSpan budget, Action<string>? log, CancellationToken ct)
    {
        if (log is null || string.IsNullOrWhiteSpace(pageWsUrl)) return;

        // "[Tuner 1] " plus the timestamp leaves about 95 chars for the message.
        void Log(string message)
        {
            foreach (string part in SystemDiagnostics.WrapForLog(message, 95))
                log($"[Tuner {tunerId}] {part}");
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);
        var token = budgetCts.Token;

        bool stateLogged = false;
        ClientWebSocket? ws = null;
        try
        {
            ws = await ConnectAsync(pageWsUrl!, token);
            if (ws is null)
            {
                Log($"Page ({label}): could not connect to the tab");
                return;
            }

            // Cap the page script so a slow page still leaves time for the screenshot. A page that
            // doesn't answer is frozen, busy, or blocked by an alert()/confirm() dialog.
            var stepTimeout = budget < TimeSpan.FromSeconds(2) ? budget : TimeSpan.FromSeconds(2);
            var eval = await CallAsync(ws, 1, "Runtime.evaluate",
                new { expression = PageStateScript, returnByValue = true, awaitPromise = true },
                stepTimeout, token);

            string? state = eval is { } e && e.TryGetProperty("result", out var r) && r.TryGetProperty("result", out var rr) &&
                            rr.TryGetProperty("value", out var val)
                ? val.GetString()
                : null;
            foreach (string line in FormatPageState(label, state))
                Log(line);
            stateLogged = true;

            if (screenshot)
            {
                // A timed-out probe aborts its socket; take the screenshot over a fresh one.
                if (ws.State != WebSocketState.Open)
                {
                    ws.Dispose();
                    ws = await ConnectAsync(pageWsUrl!, token);
                    if (ws is null) return;
                }

                var shot = await CallAsync(ws, 2, "Page.captureScreenshot", new { format = "jpeg", quality = 60 }, budget, token);
                if (shot is { } s && s.TryGetProperty("result", out var sr) && sr.TryGetProperty("data", out var data))
                {
                    string path = SaveScreenshot(tunerId, label, data.GetString() ?? "");
                    Log($"Screenshot saved: {path}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            if (!stateLogged)
            {
                Log($"Page ({label}): no response within {budget.TotalSeconds:F1}s");
                Log("  Note: the page is frozen, still loading, or blocked by a dialog");
            }
            else
            {
                Log($"Screenshot ({label}) skipped: no response within {budget.TotalSeconds:F1}s");
            }
        }
        catch (Exception ex)
        {
            Log($"Page ({label}) unavailable: {ex.Message}");
        }
        finally
        {
            ws?.Dispose();
        }
    }

    /// <summary>Turns the page script's JSON into a page line, a video line and an optional dialog line.</summary>
    private static List<string> FormatPageState(string label, string? json)
    {
        if (json is null)
            return [$"Page ({label}): no response", "  Note: the page is frozen, still loading, or blocked by a dialog"];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var o = doc.RootElement;
            string Str(string name) => o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            bool Bool(string name) => o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
            string Num(string name) => o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetRawText() : "?";

            string loading = Str("doc") is "complete" or "" ? "" : $" ({Str("doc")})";
            var lines = new List<string> { $"Page ({label}): {Str("url")} \"{Str("title")}\"{loading}" };

            int videos = o.TryGetProperty("videos", out var vc) && vc.TryGetInt32(out int n) ? n : 0;
            if (videos == 0 || !o.TryGetProperty("readyState", out _))
            {
                lines.Add("  Video: none on the page");
            }
            else
            {
                string error = Str("error") is { Length: > 0 } err ? $"error {err}" : "no error";
                lines.Add($"  Video: {(Bool("ended") ? "ended" : Bool("paused") ? "paused" : "playing")}, {Str("size")}, " +
                          $"readyState {Num("readyState")}, t={Num("currentTime")}s, {(Bool("advancing") ? "advancing" : "not advancing")}, " +
                          $"{error}{(Bool("drm") ? ", DRM" : "")}{(Bool("muted") ? ", muted" : "")}{(videos > 1 ? $" (largest of {videos})" : "")}");
            }

            if (Str("dialog") is { Length: > 0 } dialog)
                lines.Add($"  Dialog: \"{dialog}\"");
            return lines;
        }
        catch (JsonException)
        {
            // The script returns plain text when it fails ("script error: ...").
            return [$"Page ({label}): {json}"];
        }
    }

    private static string SaveScreenshot(int tunerId, string label, string base64)
    {
        Directory.CreateDirectory(ScreenshotDirectory);
        string safeLabel = new(label.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        string path = Path.Combine(ScreenshotDirectory, $"tuner{tunerId}-{DateTime.Now:yyyyMMdd-HHmmss}-{safeLabel}.jpg");
        File.WriteAllBytes(path, Convert.FromBase64String(base64));

        try
        {
            foreach (var old in new DirectoryInfo(ScreenshotDirectory).GetFiles("tuner*.jpg")
                         .OrderByDescending(f => f.LastWriteTimeUtc)
                         .Skip(MaxSavedScreenshots))
            {
                old.Delete();
            }
        }
        catch { }

        return path;
    }

    private static async Task<ClientWebSocket?> ConnectAsync(string url, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await ws.ConnectAsync(new Uri(url), cts.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    /// <summary>
    /// Sends one CDP command and returns its full response, reassembling multi-frame messages.
    /// Events received while waiting are skipped. A timeout aborts this diagnostic socket only,
    /// which is why every probe uses its own connection.
    /// </summary>
    private static async Task<JsonElement?> CallAsync(ClientWebSocket ws, int id, string method, object parameters, TimeSpan timeout, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
            await ws.SendAsync(payload, WebSocketMessageType.Text, true, cts.Token);

            byte[] buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (ws.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult received;
                do
                {
                    received = await ws.ReceiveAsync(buffer, cts.Token);
                    if (received.MessageType == WebSocketMessageType.Close) return null;
                    message.Write(buffer, 0, received.Count);
                }
                while (!received.EndOfMessage);

                try
                {
                    using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int gotId) && gotId == id)
                        return root.Clone();
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
        }

        return null;
    }
}
