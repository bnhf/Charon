using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Charon.Config;
using Charon.Diagnostics;
using Charon.Providers;

namespace Charon.Tuner;

public sealed class ChromeTuner
{
    private readonly CharonConfig _config;
    private static readonly HttpClient Http = new();
    private static readonly object ProfileSyncLock = new();

    private int WindowWidth => _config.Enable1080p ? 1920 : 1280;
    private int WindowHeight => _config.Enable1080p ? 1112 : 752;
    private int ViewportWidth => _config.Enable1080p ? 1920 : 1280;
    private int ViewportHeight => _config.Enable1080p ? 1080 : 720;
    private int VideoBitrate => _config.Enable1080p ? 12000000 : 8000000;

    public ChromeTuner(CharonConfig config)
    {
        _config = config;
    }

    public string GetTunerProfilePath(int tunerId)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Profiles", $"Tuner_{tunerId}");
        Directory.CreateDirectory(path);
        return path;
    }

    public Process? LaunchInteractiveLogin(string loginUrl, Action<string>? logCallback = null)
    {
        string primaryTunerProfile = GetTunerProfilePath(1);
        KillChromeProcessesForPortOrProfile(48601, primaryTunerProfile);
        TryDeleteFile(Path.Combine(primaryTunerProfile, "SingletonLock"));

        var psi = new ProcessStartInfo
        {
            FileName = _config.ResolvedChromePath,
            Arguments = string.Join(" ",
            [
                $"--user-data-dir=\"{primaryTunerProfile}\"",
				"--remote-debugging-port=48601",
                "--no-first-run",
                "--no-default-browser-check",
                "--autoplay-policy=no-user-gesture-required",
                "--disable-features=HardwareMediaKeyHandling,MediaSessionService,Translate",
                "--window-position=50,50",     
                "--window-size=1280,800",       
                $"\"{loginUrl}\""
            ]),
            UseShellExecute = false
        };

        var proc = Process.Start(psi);
        if (proc != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await proc.WaitForExitAsync();
                    await Task.Delay(500);
                    SyncMasterAuthToAllTuners(logCallback);
                }
                catch { }
            });
        }

        return proc;
    }

    public void SyncMasterAuthToAllTuners(Action<string>? logCallback = null)
    {
        for (int id = 2; id <= 4; id++)
        {
            try
            {
                KillChromeProcessesForPortOrProfile(48600 + id, GetTunerProfilePath(id));
                SyncAuthFromTuner1(id, forceFullSync: true, logCallback);
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"[Auth] Failed syncing profile to Tuner {id}: {ex.Message}");
            }
        }
        logCallback?.Invoke("[Auth] Single Sign-In session synced from Tuner 1 to Tuners 2, 3, and 4.");
    }

    public async Task StreamChannelAsync(
        int tunerId,
        LoadedProvider provider,
        ProviderChannel channel,
        Stream outputStream,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        var tuneTimer = Stopwatch.StartNew();
        int debugPort = 48600 + tunerId;
        int wsPort = 48700 + tunerId;
        (string extDir, string extensionId, string extVersion) = EnsureTabCaptureExtension(tunerId, wsPort, provider);
        string tunerProfile = PrepareTunerProfile(tunerId, debugPort, extVersion, logCallback);

        using var httpListener = new HttpListener();
        httpListener.Prefixes.Add($"http://127.0.0.1:{wsPort}/");
        httpListener.Start();
		
		int offset = (tunerId - 1) * 24;
        int initX = _config.WindowPlacement switch
        {
            WindowPlacementMode.VisibleDebug => 50 + (tunerId * 30),
            WindowPlacementMode.CustomCoordinates => _config.CustomX + offset,
            _ => -3200 + offset
        };
        int initY = _config.WindowPlacement switch
        {
            WindowPlacementMode.VisibleDebug => 50 + (tunerId * 30),
            WindowPlacementMode.CustomCoordinates => _config.CustomY + offset,
            _ => 0
        };

        string chromeArgs = string.Join(" ",
        [
            $"--user-data-dir=\"{tunerProfile}\"",
            $"--remote-debugging-port={debugPort}",
            "--remote-allow-origins=*",
            "--enable-unsafe-extension-debugging",
            $"--whitelisted-extension-id={extensionId}",
            $"--allowlisted-extension-id={extensionId}",
            $"--app=\"{channel.Url}\"",
            $"--window-size={WindowWidth},{WindowHeight}",
            $"--window-position={initX},{initY}",
            "--force-device-scale-factor=1",
            "--force-color-profile=srgb",
            "--autoplay-policy=no-user-gesture-required",
            "--enable-gpu-rasterization",
            "--enable-zero-copy",
            "--ignore-gpu-blocklist",
            "--enable-accelerated-video-decode",
            "--enable-accelerated-video-encode",
            "--disable-background-media-suspend",
            "--disable-background-timer-throttling",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-ipc-flooding-protection",
            "--disable-features=HardwareMediaKeyHandling,MediaSessionService,Translate,CalculateNativeWinOcclusion,WindowOcclusion,IntensiveWakeUpThrottling,ThrottleDisplayNoneAndVisibilityHiddenCrossOriginIframes,UseEcoQoSForBackgroundProcess,PreloadMediaEngagementData,MediaEngagementBypassAutoplayPolicies",
            "--disable-session-crashed-bubble",
            "--disable-infobars",
            "--disable-notifications",
            "--hide-crash-restore-bubble",
            "--hide-scrollbars",
            "--no-first-run",
            "--no-default-browser-check"
        ]);

        // Let pages from trusted origins (e.g. a FastChannels server on the LAN) use EME/Widevine over http.
        var trustedOrigins = _config.ResolvedTrustedOrigins;
        if (trustedOrigins.Count > 0)
            chromeArgs += $" --unsafely-treat-insecure-origin-as-secure=\"{string.Join(",", trustedOrigins)}\"";

        // The extension version is on every "BG_v..." line from the extension, so it isn't repeated here.
        logCallback?.Invoke($"[Tuner {tunerId}] Launching Chrome for {provider.Manifest.Name} -> {channel.Name} ({ViewportHeight}p, {VideoBitrate / 1_000_000} Mbps)...");

        using var chromeProcess = Process.Start(new ProcessStartInfo
        {
            FileName = _config.ResolvedChromePath,
            Arguments = chromeArgs,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Failed to start Chrome process.");

        try { chromeProcess.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
		
		int cleaningUp = 0;
        chromeProcess.EnableRaisingEvents = true;
        chromeProcess.Exited += (_, _) =>
        {
            if (Volatile.Read(ref cleaningUp) == 0 && !ct.IsCancellationRequested)
            {
                int? code = null;
                try { code = chromeProcess.ExitCode; } catch { }
                logCallback?.Invoke($"[Tuner {tunerId}] Chrome exited unexpectedly (code {code?.ToString() ?? "?"}) at +{tuneTimer.Elapsed.TotalSeconds:F1}s.");
            }
        };

       Process? ffmpegProcess = null;
        int webmStreamActive = 0;
		long bytesDelivered = 0;
        bool endLogged = false;
        string SessionStats()
        {
            double mb = bytesDelivered / (1024d * 1024);
            string size = mb >= 1024 ? $"{mb / 1024:F2} GB" : $"{mb:F1} MB";
            return $"after {SystemDiagnostics.FormatDuration(tuneTimer.Elapsed)}, {size} delivered";
        }

        try
        {
            // 1. Load extension and place window off-screen (with C#-side capture watchdog)
            _ = Task.Run(() => LoadExtensionAndPlaceWindowAsync(
                chromeProcess.Id,
                debugPort,
                extDir,
				extensionId,
                provider,
                logCallback,
                tunerId,
                () => Volatile.Read(ref webmStreamActive) == 1,
                ct), ct);

            // 2. Launch FFmpeg with smooth 60fps frame pacing
            string ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            string ffmpegArgs = BuildFfmpegArguments();

            ffmpegProcess = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = ffmpegArgs,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Failed to start FFmpeg.");

            try { ffmpegProcess.PriorityClass = ProcessPriorityClass.High; } catch { }

            _ = Task.Run(async () =>
            {
				 var stderrLog = logCallback is null ? null : new RepeatLineCollapser(logCallback, $"[FFmpeg {tunerId}] ");
                try
                {
                    while (!ct.IsCancellationRequested &&
                           await ffmpegProcess.StandardError.ReadLineAsync(ct) is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            stderrLog?.Add(line);
                    }
                }
                catch { }
				 finally { try { stderrLog?.Flush(); } catch { } }
            }, ct);

            // 3. Create bounded memory queue & dedicated FFmpeg stdin writer pump
            var pipeChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = true
            });

            var ffmpegWriterTask = Task.Run(async () =>
            {
                try
                {
                    Stream ffmpegIn = ffmpegProcess.StandardInput.BaseStream;
                    await foreach (var chunk in pipeChannel.Reader.ReadAllAsync(ct))
                    {
                        await ffmpegIn.WriteAsync(chunk.AsMemory(0, chunk.Length), ct);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                }
                finally
                {
					Volatile.Write(ref cleaningUp, 1);
                    try { ffmpegProcess.StandardInput.Close(); } catch { }
                }
            }, ct);

             // 4. Accept requests from the extension. /log is answered immediately; WebSocket upgrades are
            //    queued for the stream receiver below. (When both ran on one loop, /log requests waited
            //    behind an open WebSocket and only appeared after it closed.)
            var wsRequests = Channel.CreateUnbounded<HttpListenerContext>();

            _ = Task.Run(async () =>
            {
				using var reg = ct.Register(() => { try { httpListener.Stop(); } catch { } });
                try
                {
                    
                    while (!ct.IsCancellationRequested)
                    {
                        var ctx = await httpListener.GetContextAsync();
                        ctx.Response.AddHeader("Access-Control-Allow-Origin", "*");

                        if (ctx.Request.Url?.AbsolutePath == "/log")
                        {
                            string msg = ctx.Request.QueryString["msg"] ?? "";
                            logCallback?.Invoke($"[Ext {tunerId}] {msg}");
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            continue;
                        }

                        if (ctx.Request.IsWebSocketRequest && wsRequests.Writer.TryWrite(ctx))
                            continue;

                        ctx.Response.StatusCode = 400;
                        ctx.Response.Close();
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                }
                catch (Exception ex)
                {
                    logCallback?.Invoke($"[Tuner {tunerId}] Listener error: {ex.Message}");
                }
                finally
                {
                    wsRequests.Writer.TryComplete();
                }
            }, ct);

            // Receive the WebM stream from offscreen.js, one WebSocket at a time.
            var streamReceiverTask = Task.Run(async () =>
            {
                try
                {
                    long totalBytesWritten = 0;

                    await foreach (var ctx in wsRequests.Reader.ReadAllAsync(ct))
                    {
                        var wsWrapper = await ctx.AcceptWebSocketAsync(null, receiveBufferSize: 65536, keepAliveInterval: TimeSpan.FromSeconds(30));
                        using var ws = wsWrapper.WebSocket;
                        byte[] buffer = new byte[65536];
                        bool loggedStart = false;

                        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                        {
                             var result = await ws.ReceiveAsync(buffer, ct);
                            if (result.MessageType == WebSocketMessageType.Close)
                                break;

                             if (result.Count > 0)
                            {
                                if (!loggedStart)
                                {
                                    loggedStart = true;
                                    Volatile.Write(ref webmStreamActive, 1);
                                    logCallback?.Invoke($"[Tuner {tunerId}] WebM stream active at +{tuneTimer.Elapsed.TotalSeconds:F1}s -> piping to FFmpeg...");
                                }

                                byte[] chunk = new byte[result.Count];
                                Buffer.BlockCopy(buffer, 0, chunk, 0, result.Count);

                                await pipeChannel.Writer.WriteAsync(chunk, ct);
                                totalBytesWritten += result.Count;
                            }
                        }
						if (totalBytesWritten > 0)
                            break;

                        if (!ct.IsCancellationRequested)
                            logCallback?.Invoke($"[Tuner {tunerId}] Capture WebSocket closed at +{tuneTimer.Elapsed.TotalSeconds:F1}s without sending any data.");
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException or WebSocketException)
                {
                }
                catch (Exception ex)
                {
                    logCallback?.Invoke($"[Tuner {tunerId}] Listener error: {ex.Message}");
                }
                finally
                {
					wsRequests.Writer.TryComplete();
                    pipeChannel.Writer.TryComplete();
                }
            }, ct);

            // 5. Read FFmpeg's MPEG-TS stdout and flush immediately on first packet
            Stream ffmpegOut = ffmpegProcess.StandardOutput.BaseStream;
            byte[] outBuf = new byte[32768];
            bool firstTsPacketLogged = false;

            while (!ct.IsCancellationRequested)
            {
                int read = await ffmpegOut.ReadAsync(outBuf, ct);
                if (read <= 0)
                {
                    string exit = ffmpegProcess.WaitForExit(1000) ? $"FFmpeg exited (code {ffmpegProcess.ExitCode})" : "FFmpeg output ended";
                    string cause = Volatile.Read(ref webmStreamActive) == 1 ? "Chrome capture ended" : "no capture data received";
                    logCallback?.Invoke($"[Tuner {tunerId}] {exit}: {cause} ({channel.Name}) {SessionStats()}.");
                    endLogged = true;
                    break;
                }

                await outputStream.WriteAsync(outBuf.AsMemory(0, read), ct);

                bytesDelivered += read;
				
				if (!firstTsPacketLogged)
                {
                    firstTsPacketLogged = true;
                    await outputStream.FlushAsync(ct);
                    logCallback?.Invoke($"[Tuner {tunerId}] First MPEG-TS packet delivered to Client at +{tuneTimer.Elapsed.TotalSeconds:F1}s!");
                }
            }

            await streamReceiverTask;
            await ffmpegWriterTask;
        }
        catch (OperationCanceledException)
        {
            logCallback?.Invoke($"[Tuner {tunerId}] Stream closed by client ({channel.Name}) {SessionStats()}.");
            endLogged = true;
        }
        finally
        {
			// Any other way out (an unexpected exception) still gets one end-of-stream line.
            if (!endLogged)
                logCallback?.Invoke($"[Tuner {tunerId}] Stream ended ({channel.Name}) {SessionStats()}.");
            try { httpListener.Stop(); } catch { }

            try
            {
                if (ffmpegProcess is { HasExited: false })
                    ffmpegProcess.Kill(entireProcessTree: true);
            }
            catch { }

            KillChromeProcessesForPortOrProfile(debugPort, tunerProfile);

            try
            {
                chromeProcess.Kill(entireProcessTree: true);
            }
            catch { }

            TryDeleteFile(Path.Combine(tunerProfile, "SingletonLock"));
        }
    }

    private static string BuildFfmpegArguments()
    {
        return string.Join(" ",
        [
            "-hide_banner -loglevel warning",
            "-fflags +genpts+igndts+discardcorrupt",
            "-probesize 524288 -analyzeduration 1000000",
            "-f webm -i pipe:0",
            "-map 0:v:0 -map 0:a:0?",
            "-fps_mode passthrough -c:v copy -bsf:v h264_mp4toannexb,dump_extra",
            "-c:a aac -b:a 192k -ar 48000 -ac 2",
            "-af \"aresample=async=1:min_hard_comp=0.100000:first_pts=0\"",
            "-avoid_negative_ts make_zero -flush_packets 1",
            "-pat_period 0.25 -sdt_period 0.25 -mpegts_flags +initial_discontinuity+resend_headers -f mpegts pipe:1"
        ]);
    }

    private async Task LoadExtensionAndPlaceWindowAsync(
        int chromeProcessId,
        int debugPort,
        string extDir,
		string extensionId,
        LoadedProvider provider,
        Action<string>? logCallback,
        int tunerId,
        Func<bool> isStreamActive,
        CancellationToken ct)
    {
        var startupWatch = Stopwatch.StartNew();

        _ = Task.Run(async () =>
        {
            IntPtr hwnd = await WaitForChromeWindowAsync(chromeProcessId, ct);
            if (hwnd != IntPtr.Zero)
            {
                ApplyWindowPlacement(hwnd, tunerId);
            }
        }, ct);

        try
        {
            string? browserWsUrl = null;
            for (int attempt = 0; attempt < 200; attempt++) // Up to 10 seconds for slower PCs
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string verJson = await Http.GetStringAsync($"http://127.0.0.1:{debugPort}/json/version", ct);
                    using var verDoc = JsonDocument.Parse(verJson);
                    if (verDoc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var browserWsProp))
                    {
                        browserWsUrl = browserWsProp.GetString();
                        if (!string.IsNullOrWhiteSpace(browserWsUrl)) break;
                    }
                }
                catch { }
                await Task.Delay(50, ct);
            }

            async Task TryLoadUnpackedExtensionAsync(int cmdId, bool unloadFirst = false)
{
    if (string.IsNullOrWhiteSpace(browserWsUrl)) return;
    using var bws = new ClientWebSocket();
    await bws.ConnectAsync(new Uri(browserWsUrl), ct);

    if (unloadFirst)
    {
        try { await SendCdpCommandAndWaitAsync(bws, cmdId + 50, "Extensions.unload", new { id = extensionId }, ct); } catch { }
        await Task.Delay(150, ct);
    }

    string? extResp = await SendCdpCommandAndWaitAsync(bws, cmdId, "Extensions.loadUnpacked", new { path = extDir }, ct);
    if (string.IsNullOrWhiteSpace(extResp) || extResp.Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
    {
        logCallback?.Invoke($"[Tuner {tunerId}] Extensions.loadUnpacked response: {extResp ?? "null/timeout"}");
    }
}

            if (!string.IsNullOrWhiteSpace(browserWsUrl))
            {
                await TryLoadUnpackedExtensionAsync(1);
            }
            else
            {
                logCallback?.Invoke($"[Tuner {tunerId}] ERROR: Timed out waiting for Chrome debug port {debugPort} (is another Chrome window open in Profile Tuner_{tunerId}?).");
            }

            string? pageWsUrl = null;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string json = await Http.GetStringAsync($"http://127.0.0.1:{debugPort}/json", ct);
                    using var doc = JsonDocument.Parse(json);
                    foreach (var elem in doc.RootElement.EnumerateArray())
                    {
                        if (elem.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "page" &&
                            elem.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
                        {
                            pageWsUrl = wsProp.GetString();
                            break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(pageWsUrl)) break;
                }
                catch { }
                await Task.Delay(15, ct);
            }

            if (!string.IsNullOrWhiteSpace(pageWsUrl))
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(pageWsUrl), ct);
                await SendCdpCommandAsync(ws, 1, "Page.enable", new { }, ct);
                await SendCdpCommandAsync(ws, 2, "Emulation.setFocusEmulationEnabled", new { enabled = true }, ct);

                // Lock the viewport to exact dimensions with zero border!
                await SendCdpCommandAsync(ws, 3, "Emulation.setDeviceMetricsOverride", new
                {
                    width = ViewportWidth,
                    height = ViewportHeight,
                    deviceScaleFactor = 1,
                    mobile = false
                }, ct);

                var cdpScriptBuilder = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(provider.StyleCss))
                {
                    string escapedCss = JsonEncodedText.Encode(provider.StyleCss).ToString();
                    cdpScriptBuilder.AppendLine($"(function(){{ let s = document.getElementById('charon-css'); if (!s && (document.head || document.documentElement)) {{ s = document.createElement('style'); s.id = 'charon-css'; (document.head || document.documentElement).appendChild(s); }} if (s && s.textContent !== \"{escapedCss}\") s.textContent = \"{escapedCss}\"; }})();");
                }
                if (!string.IsNullOrWhiteSpace(provider.TuneJs))
                {
                    cdpScriptBuilder.AppendLine(provider.TuneJs);
                }
                string combinedCdpScript = cdpScriptBuilder.ToString();

                if (!string.IsNullOrWhiteSpace(combinedCdpScript))
                {
                    await SendCdpCommandAsync(ws, 4, "Page.addScriptToEvaluateOnNewDocument", new { source = combinedCdpScript }, ct);
                }

                int msgId = 10;
                int recoveryAttempts = 0;
				
				 // Logs a Chrome update since the last tune, and Chrome's GPU/encoder status the first time
                // this Chrome version is seen in this run (no connection is made after that).
                void ProbeChromeInBackground() => _ = Task.Run(() =>
                {
                    string chromeVersion = SystemDiagnostics.CheckChromeVersion(_config.ResolvedChromePath, logCallback);
                    return CdpDiagnostics.LogChromeCapabilitiesOnceAsync(browserWsUrl, chromeVersion, logCallback, ct);
                }, ct);

                async Task TriggerCaptureRecoveryAsync()
                {
                    recoveryAttempts++;
                    logCallback?.Invoke($"[Tuner {tunerId}] No WebM stream after +{startupWatch.Elapsed.TotalSeconds:F1}s — reloading tab & extension (retry {recoveryAttempts}/2)...");
                     // Quick look at the page before the reload wipes it. Hard 1s budget, no screenshot,
                    // so a frozen page can't hold up the retry.
                    await CdpDiagnostics.LogPageStateAsync(pageWsUrl, tunerId, $"before retry {recoveryAttempts}", screenshot: false, TimeSpan.FromSeconds(1), logCallback, ct);
                    if (recoveryAttempts == 1)
                        ProbeChromeInBackground();
                    if (ws.State != WebSocketState.Open)
                        logCallback?.Invoke($"[Tuner {tunerId}] CDP control connection is {ws.State}; the tab reload command cannot be sent.");
					await SendCdpCommandAsync(ws, msgId++, "Page.reload", new { ignoreCache = false }, ct);
					await Task.Delay(300, ct);
                    try { await TryLoadUnpackedExtensionAsync(100 + recoveryAttempts, unloadFirst: true); } catch { }
                }

                for (int i = 0; i < 18; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(350, ct);

                    if (!isStreamActive() && recoveryAttempts == 0 && startupWatch.Elapsed.TotalSeconds >= 5.0)
                    {
                        await TriggerCaptureRecoveryAsync();
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(combinedCdpScript))
                    {
                        await SendCdpCommandAsync(ws, msgId++, "Runtime.evaluate", new
                        {
                            expression = combinedCdpScript,
                            userGesture = true
                        }, ct);
                    }

                    if (i is 4 or 8)
                    {
                        bool isPaused = await CheckIfVideoPausedAsync(ws, msgId++, ct);
                        if (isPaused)
                        {
                            logCallback?.Invoke($"[Tuner {tunerId}] Sending trusted CDP hardware click to unpause player...");
                            await SendCdpCommandAsync(ws, msgId++, "Input.dispatchMouseEvent", new
                            {
                                type = "mousePressed",
                                x = 640,
                                y = 360,
                                button = "left",
                                clickCount = 1
                            }, ct);
                            await Task.Delay(30, ct);
                            await SendCdpCommandAsync(ws, msgId++, "Input.dispatchMouseEvent", new
                            {
                                type = "mouseReleased",
                                x = 640,
                                y = 360,
                                button = "left",
                                clickCount = 1
                            }, ct);
                        }
                    }
                }

                // Second recovery pass (~10.5s) if the first retry still hasn't produced WebM bytes
                if (!isStreamActive() && recoveryAttempts < 2)
                {
                    while (!isStreamActive() && startupWatch.Elapsed.TotalSeconds < 10.5)
                    {
                        await Task.Delay(250, ct);
                    }

                    if (!isStreamActive())
                    {
                        await TriggerCaptureRecoveryAsync();
                    }
                }

                 // Give the last retry a few seconds, then record the final state if capture never started.
                if (!isStreamActive() && recoveryAttempts > 0)
                {
                    while (!isStreamActive() && startupWatch.Elapsed.TotalSeconds < 16)
                        await Task.Delay(250, ct);

                    if (!isStreamActive())
                    {
                        logCallback?.Invoke($"[Tuner {tunerId}] Capture failed: still no WebM stream at +{startupWatch.Elapsed.TotalSeconds:F1}s after {recoveryAttempts} retries.");
                        // Nothing is waiting on recovery any more, so allow time for a screenshot.
                        await CdpDiagnostics.LogPageStateAsync(pageWsUrl, tunerId, "after retries", screenshot: true, TimeSpan.FromSeconds(8), logCallback, ct);
                    }
                }

                // After the startup window, so it never competes with the tune itself.
                if (recoveryAttempts == 0)
                    ProbeChromeInBackground();
				
				await Task.Delay(Timeout.Infinite, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logCallback?.Invoke($"[Tuner {tunerId}] CDP setup warning: {ex.Message}");
        }
    }

    private static async Task<bool> CheckIfVideoPausedAsync(ClientWebSocket ws, int id, CancellationToken ct)
    {
        try
        {
            const string expr = """
            (function() {
              if (typeof window.__charonIsPaused === 'function') {
                return Boolean(window.__charonIsPaused());
              }
              const player = document.getElementById('movie_player') || document.querySelector('.html5-video-player');
              if (player && typeof player.getPlayerState === 'function') {
                const st = player.getPlayerState();
                if (st === 1) return false;
                if (st === 2 || st === -1 || st === 5) {
                  try { player.unMute(); player.setVolume(100); player.playVideo(); } catch {}
                }
              }
              const v = Array.from(document.querySelectorAll('video')).find(x => !x.closest('ytu-epg-row, ytu-guide, .tenx-thumb'));
              if (!v) return false;
              return v.paused;
            })()
            """;

            await SendCdpCommandAsync(ws, id, "Runtime.evaluate", new { expression = expr, returnByValue = true, userGesture = true }, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(200);
            byte[] buf = new byte[8192];
            while (ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(buf, timeoutCts.Token);
                string json = Encoding.UTF8.GetString(buf, 0, res.Count);
                if (json.Contains($"\"id\":{id}", StringComparison.Ordinal))
                {
                    return json.Contains("\"value\":true", StringComparison.Ordinal);
                }
            }
        }
        catch { }
        return false;
    }

    private static async Task SendCdpCommandAsync(ClientWebSocket ws, int id, string method, object parameters, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        string payload = JsonSerializer.Serialize(new
        {
            id,
            method,
            @params = parameters
        });
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private static async Task<string?> SendCdpCommandAndWaitAsync(ClientWebSocket ws, int id, string method, object parameters, CancellationToken ct)
    {
        await SendCdpCommandAsync(ws, id, method, parameters, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3000);
        byte[] buf = new byte[8192];

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(buf, timeoutCts.Token);
                if (res.MessageType == WebSocketMessageType.Close) break;
                string json = Encoding.UTF8.GetString(buf, 0, res.Count);
                if (json.Contains($"\"id\":{id}", StringComparison.Ordinal))
                    return json;
            }
        }
        catch { }
        return null;
    }

    private (string ExtDir, string ExtensionId, string ExtVersion) EnsureTabCaptureExtension(int tunerId, int wsPort, LoadedProvider provider)
    {
        string baseExtDir = Path.Combine(AppContext.BaseDirectory, "TabCaptureExt");
        Directory.CreateDirectory(baseExtDir);

        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Charon.exe");
        DateTime buildUtc = File.Exists(exePath) ? File.GetLastWriteTimeUtc(exePath) : DateTime.UtcNow;
        string extVersion = $"46.{buildUtc.Month * 100 + buildUtc.Day}.{buildUtc.Hour * 100 + buildUtc.Minute}.{buildUtc.Second}";

        string keyFile = Path.Combine(baseExtDir, "rsa_spki_v20.b64");
        byte[] spkiBytes;
        if (File.Exists(keyFile))
        {
            spkiBytes = Convert.FromBase64String(File.ReadAllText(keyFile).Trim());
        }
        else
        {
            using var rsa = RSA.Create(2048);
            spkiBytes = rsa.ExportSubjectPublicKeyInfo();
            File.WriteAllText(keyFile, Convert.ToBase64String(spkiBytes));
        }

        string publicKeyBase64 = Convert.ToBase64String(spkiBytes);
        byte[] hash = SHA256.HashData(spkiBytes);
        var extIdChars = new char[32];
        for (int i = 0; i < 16; i++)
        {
            extIdChars[i * 2] = (char)('a' + (hash[i] >> 4));
            extIdChars[i * 2 + 1] = (char)('a' + (hash[i] & 0x0F));
        }
        string extensionId = new(extIdChars);

        string extDir = Path.Combine(baseExtDir, $"Tuner_{tunerId}");
        Directory.CreateDirectory(extDir);

        string manifestJson = $$"""
        {
          "manifest_version": 3,
          "name": "Charon TabCapture Bridge",
          "version": "{{extVersion}}",
          "key": "{{publicKeyBase64}}",
          "permissions": [
            "tabCapture",
            "offscreen",
            "tabs",
            "scripting"
          ],
          "host_permissions": [
            "<all_urls>"
          ],
          "background": {
            "service_worker": "background.js"
          },
          "content_scripts": [
            {
              "matches": ["<all_urls>"],
              "js": ["main_world.js"],
              "run_at": "document_start",
              "world": "MAIN",
              "all_frames": false
            },
            {
              "matches": ["<all_urls>"],
              "js": ["content.js"],
              "run_at": "document_start",
              "all_frames": false
            }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(extDir, "manifest.json"), manifestJson);

        var mainWorldBuilder = new StringBuilder();
        mainWorldBuilder.AppendLine("(function(){ try { Object.defineProperty(document, 'hidden', { get: () => false }); Object.defineProperty(document, 'visibilityState', { get: () => 'visible' }); Object.defineProperty(document, 'hasFocus', { value: () => true }); } catch {} })();");
        if (!string.IsNullOrWhiteSpace(provider.StyleCss))
        {
            string escapedCss = JsonEncodedText.Encode(provider.StyleCss).ToString();
            mainWorldBuilder.AppendLine($"(function(){{ const inject = () => {{ if (!document.getElementById('charon-css') && (document.head || document.documentElement)) {{ const s = document.createElement('style'); s.id = 'charon-css'; s.textContent = \"{escapedCss}\"; (document.head || document.documentElement).appendChild(s); }} }}; inject(); document.addEventListener('DOMContentLoaded', inject); }})();");
        }
        if (!string.IsNullOrWhiteSpace(provider.TuneJs))
        {
            mainWorldBuilder.AppendLine(provider.TuneJs);
        }
        File.WriteAllText(Path.Combine(extDir, "main_world.js"), mainWorldBuilder.ToString());

        const string notifyLifecycleJs = """
        (function() {
          if (window.__charonLifecycleNotifier) return;
          window.__charonLifecycleNotifier = true;
          if (location.protocol.startsWith('http')) {
            try { chrome.runtime.sendMessage({ type: 'PAGE_COMMITTED' }); } catch {}
          }
        })();
        """;
        File.WriteAllText(Path.Combine(extDir, "content.js"), notifyLifecycleJs);

        string backgroundJs = $$"""
        const log = (msg) => fetch('http://127.0.0.1:{{wsPort}}/log?msg=' + encodeURIComponent('BG_v{{extVersion}}: ' + msg)).catch(() => {});
        log('Service worker started');

        let streamLocked = false;
        let busyMinting = false;
        let knownTabId = null;
        let pendingRetryTimer = null;
        const swStart = Date.now();

        const offscreenReady = (async () => {
          const existingContexts = await chrome.runtime.getContexts({
            contextTypes: ['OFFSCREEN_DOCUMENT']
          });
          if (existingContexts.length === 0) {
            await chrome.offscreen.createDocument({
              url: 'offscreen.html',
              reasons: ['USER_MEDIA'],
              justification: 'Tab capture streaming to Charon'
            });
          }
        })();

        function scheduleStreamIdRetry(delayMs = 3500) {
          if (pendingRetryTimer) {
            clearTimeout(pendingRetryTimer);
            pendingRetryTimer = null;
          }
          pendingRetryTimer = setTimeout(() => {
            pendingRetryTimer = null;
            if (streamLocked) return;
            log('No streamId/lock after ' + delayMs + 'ms — retrying capture...');
            busyMinting = false;
            if (knownTabId) {
              mintAndSendStreamId(knownTabId);
            } else {
              pollForCommittedTab();
            }
          }, delayMs);
        }

        async function mintAndSendStreamId(tabId) {
          if (streamLocked || busyMinting || !tabId) return;
          busyMinting = true;
          scheduleStreamIdRetry(3500);

          try {
            await offscreenReady;
            const streamId = await Promise.race([
              chrome.tabCapture.getMediaStreamId({ targetTabId: tabId }),
              new Promise((_, reject) => setTimeout(() => reject(new Error('getMediaStreamId timeout')), 3000))
            ]);
            if (streamLocked) return;

            streamLocked = true;
            if (pendingRetryTimer) {
              clearTimeout(pendingRetryTimer);
              pendingRetryTimer = null;
            }
            log('Got streamId for tab ' + tabId);

            chrome.runtime.sendMessage({
              type: 'START_IMMEDIATE_STREAM',
              streamId: streamId,
              wsPort: {{wsPort}}
            }).catch(() => {});

            // Safety check: if offscreen does not confirm lock within 2s, unlock and retry once
            setTimeout(() => {
              if (!streamLocked) {
                log('Offscreen did not confirm stream lock — retrying...');
                mintAndSendStreamId(tabId);
              }
            }, 2000);
          } catch (err) {
            streamLocked = false;
            log('getMediaStreamId retry queued: ' + (err && err.message ? err.message : String(err)));
            scheduleStreamIdRetry(800);
          } finally {
            busyMinting = false;
          }
        }

        chrome.runtime.onMessage.addListener((msg, sender) => {
          if (msg.type === 'STREAM_LOCKED_OK') {
            streamLocked = true;
            if (pendingRetryTimer) {
              clearTimeout(pendingRetryTimer);
              pendingRetryTimer = null;
            }
            return;
          }
          if (msg.type === 'PAGE_COMMITTED' && sender && sender.tab && sender.tab.id) {
            knownTabId = sender.tab.id;
            mintAndSendStreamId(knownTabId);
          } else if (msg.type === 'RETRY_CAPTURE') {
            streamLocked = false;
            busyMinting = false;
            if (knownTabId) {
              setTimeout(() => mintAndSendStreamId(knownTabId), 250);
            } else {
              setTimeout(pollForCommittedTab, 250);
            }
          } else if (msg.type === 'OFFSCREEN_READY') {
            if (!streamLocked && knownTabId) {
              mintAndSendStreamId(knownTabId);
            }
          }
        });

        function pollForCommittedTab() {
          if (streamLocked || busyMinting) return;
          chrome.tabs.query({}, (tabs) => {
            if (streamLocked || busyMinting) return;
            const elapsed = Date.now() - swStart;
            const t = (tabs || []).find(x =>
              x.id &&
              (!x.url || !x.url.startsWith('chrome-extension://')) &&
              ((x.url && x.url.startsWith('http')) || elapsed >= 350)
            );
            if (t && t.id) {
              knownTabId = t.id;
              mintAndSendStreamId(t.id);
            }
          });
        }

        const timer = setInterval(() => {
          if (streamLocked) {
            clearInterval(timer);
            return;
          }
          if (!knownTabId) {
            pollForCommittedTab();
          }
        }, 50);
        """;
        File.WriteAllText(Path.Combine(extDir, "background.js"), backgroundJs);

        const string offscreenHtml = """
        <!DOCTYPE html>
        <html>
        <head><meta charset="utf-8"><script src="offscreen.js"></script></head>
        <body></body>
        </html>
        """;
        File.WriteAllText(Path.Combine(extDir, "offscreen.html"), offscreenHtml);

        string offscreenJs = $$"""
        let activeRecorder = null;
        let isStarting = false;

        chrome.runtime.onMessage.addListener(async (msg) => {
          if (msg.type !== 'START_IMMEDIATE_STREAM' || activeRecorder || isStarting) return;
          isStarting = true;
          const wsPort = msg.wsPort;
          const log = (m) => fetch('http://127.0.0.1:' + wsPort + '/log?msg=' + encodeURIComponent('OFFSCREEN: ' + m)).catch(() => {});
          const t0 = performance.now();
          const since = () => '+' + Math.round(performance.now() - t0) + 'ms';
          const trackState = (t) => t ? t.readyState + (t.muted ? '/muted' : '') : 'none';
          
          try {
            const stream = await navigator.mediaDevices.getUserMedia({
              audio: {
                mandatory: {
                  chromeMediaSource: 'tab',
                  chromeMediaSourceId: msg.streamId
                }
              },
              video: {
                mandatory: {
                  chromeMediaSource: 'tab',
                  chromeMediaSourceId: msg.streamId,
                  minWidth: {{ViewportWidth}},
                  maxWidth: {{ViewportWidth}},
                  minHeight: {{ViewportHeight}},
                  maxHeight: {{ViewportHeight}},
                  maxFrameRate: 60
                }
              }
            });

            chrome.runtime.sendMessage({ type: 'STREAM_LOCKED_OK' }).catch(() => {});

            const videoTrack = stream.getVideoTracks()[0];
            const audioTrack = stream.getAudioTracks()[0];
            if (videoTrack && 'contentHint' in videoTrack) {
              videoTrack.contentHint = 'motion';
            }
            
            const vs = videoTrack ? videoTrack.getSettings() : {};
            log('Tab capture ready ' + since() + ': video ' + (vs.width || '?') + 'x' + (vs.height || '?') +
                '@' + (vs.frameRate ? Math.round(vs.frameRate) : '?') + ' (' + trackState(videoTrack) + '), audio ' + trackState(audioTrack));

            // A muted video track means the tab stopped producing frames (nothing is repainting).
            let trackEvents = 0;
            const trackLog = (m) => { if (trackEvents++ < 10) log(m + ' ' + since()); };
            if (videoTrack) {
              videoTrack.onmute = () => trackLog('Video track muted (tab is not producing frames)');
              videoTrack.onunmute = () => trackLog('Video track unmuted');
              videoTrack.onended = () => trackLog('Video track ended');
            }
            if (audioTrack) {
              audioTrack.onended = () => trackLog('Audio track ended');
            }

            const ws = new WebSocket('ws://127.0.0.1:' + wsPort + '/');
            ws.binaryType = 'arraybuffer';
            ws.onerror = () => log('Stream WebSocket error ' + since());

            ws.onopen = () => {
              const mimeTypes = [
                'video/webm;codecs=avc1.4D4020,opus',
                'video/webm;codecs=avc1.64002A,opus',
                'video/webm;codecs=h264,opus',
                'video/webm'
              ];
              const mimeType = mimeTypes.find((t) => MediaRecorder.isTypeSupported(t)) || 'video/webm';
              log('Selected MediaRecorder codec profile: ' + mimeType);

              activeRecorder = new MediaRecorder(stream, {
                mimeType: mimeType,
                videoBitsPerSecond: {{VideoBitrate}},
                audioBitsPerSecond: 256000,
                videoKeyFrameIntervalDuration: 2000
              });
              
              let gotData = false;
              activeRecorder.ondataavailable = (e) => {
                 if (e.data && e.data.size > 0) {
                  gotData = true; // Charon logs "WebM stream active" when this data arrives
                  if (ws.readyState === WebSocket.OPEN) {
                    ws.send(e.data);
                  }
                }
              };
              activeRecorder.onerror = (e) => {
                const er = e && e.error;
                log('MediaRecorder error ' + since() + ': ' + (er ? (er.name + ' ' + er.message) : 'unknown'));
              };
              activeRecorder.onstop = () => log('MediaRecorder stopped ' + since() + ' (video ' + trackState(videoTrack) + ', audio ' + trackState(audioTrack) + ')');

              activeRecorder.start(100);
              
               // Only if nothing is flowing after 3s: report why, and whether this machine can encode
              // the H.264 profile we picked (hardware and software). A healthy tune does no extra work.
              setTimeout(() => {
                if (gotData) return;
                log('No recorder data ' + since() + ': recorder=' + (activeRecorder ? activeRecorder.state : 'none') +
                    ', video=' + trackState(videoTrack) + ', audio=' + trackState(audioTrack));
                log('Codec support: ' + mimeTypes.map((t) => (MediaRecorder.isTypeSupported(t) ? '+' : '-') + t.replace('video/webm;codecs=', '')).join(' '));

                const codecMatch = /avc1\.[0-9A-Fa-f]{6}/.exec(mimeType);
                if (codecMatch && typeof VideoEncoder !== 'undefined' && VideoEncoder.isConfigSupported) {
                  const base = { codec: codecMatch[0], width: {{ViewportWidth}}, height: {{ViewportHeight}}, framerate: 60, bitrate: {{VideoBitrate}} };
                  Promise.all(['prefer-hardware', 'prefer-software'].map((hw) =>
                    Promise.race([
                      VideoEncoder.isConfigSupported(Object.assign({ hardwareAcceleration: hw }, base))
                        .then((r) => hw.replace('prefer-', '') + '=' + (r.supported ? 'yes' : 'no'))
                        .catch((err) => hw.replace('prefer-', '') + '=error(' + (err && err.name) + ')'),
                    new Promise((resolve) => setTimeout(() => resolve(hw.replace('prefer-', '') + '=timeout'), 2000))
                   ])))
                   .then((results) => log('H.264 encode ' + base.codec + ' ' + base.width + 'x' + base.height + '@60: ' + results.join(', ')));
                }
              }, 3000);
            };
          } catch (err) {
            activeRecorder = null;
            isStarting = false;
            log('Retrying getUserMedia ' + since() + ': ' + (err && err.name ? err.name + ' ' : '') + (err && err.message ? err.message : String(err)));
            chrome.runtime.sendMessage({ type: 'RETRY_CAPTURE' }).catch(() => {});
          }
        });

        chrome.runtime.sendMessage({ type: 'OFFSCREEN_READY' }).catch(() => {});
        """;
        File.WriteAllText(Path.Combine(extDir, "offscreen.js"), offscreenJs);

        return (extDir, extensionId, extVersion);
    }
            
    private string PrepareTunerProfile(int tunerId, int debugPort, string extVersion, Action<string>? logCallback = null)
{
    string tunerDir = GetTunerProfilePath(tunerId);
    KillChromeProcessesForPortOrProfile(debugPort, tunerDir);
    TryDeleteFile(Path.Combine(tunerDir, "SingletonLock"));

    try
    {
        string verFile = Path.Combine(tunerDir, "charon_ext_version.txt");
        string lastVer = File.Exists(verFile) ? File.ReadAllText(verFile).Trim() : string.Empty;
        if (!string.Equals(lastVer, extVersion, StringComparison.Ordinal))
        {
            string swCache = Path.Combine(tunerDir, "Default", "Service Worker");
            if (Directory.Exists(swCache))
                Directory.Delete(swCache, recursive: true);
            File.WriteAllText(verFile, extVersion);
        }
    }
    catch { }

    if (tunerId == 1)
        return tunerDir;

    SyncAuthFromTuner1(tunerId, forceFullSync: false, logCallback);
    return tunerDir;
}

    private void SyncAuthFromTuner1(int targetTunerId, bool forceFullSync, Action<string>? logCallback = null)
    {
        if (targetTunerId == 1) return;

        lock (ProfileSyncLock)
        {
            string tuner1Dir = GetTunerProfilePath(1);
            string tuner1Default = Path.Combine(tuner1Dir, "Default");
            if (!Directory.Exists(tuner1Default))
                return;

            string targetDir = GetTunerProfilePath(targetTunerId);
            string targetDefault = Path.Combine(targetDir, "Default");

            string localStateSrc = Path.Combine(tuner1Dir, "Local State");
            string localStateDst = Path.Combine(targetDir, "Local State");
            if (File.Exists(localStateSrc))
            {
                CopyFileUnlocked(localStateSrc, localStateDst, logCallback);
            }

            string tuner1Cookies = Path.Combine(tuner1Default, "Network", "Cookies");
            string targetCookies = Path.Combine(targetDefault, "Network", "Cookies");

            // Only do a heavy full directory copy if explicitly requested via Sync button or if the target profile doesn't exist yet!
            // Never copy the entire profile directory during a live channel tune when Tuner 1 is running!
            bool needsFullSync = forceFullSync ||
                                 !Directory.Exists(targetDefault) ||
                                 !File.Exists(targetCookies);

            if (needsFullSync)
            {
                CopyDirectorySafe(tuner1Default, targetDefault, logCallback);
            }
            else
            {
                if (File.Exists(tuner1Cookies))
                {
                    Directory.CreateDirectory(Path.Combine(targetDefault, "Network"));
                    CopyFileUnlocked(tuner1Cookies, targetCookies, logCallback);
                }
            }
        }
    }

    private static void CopyFileUnlocked(string sourcePath, string destPath, Action<string>? logCallback = null)
    {
        try
        {
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            src.CopyTo(dst);
        }
        catch (Exception ex)
        {
            logCallback?.Invoke($"[Auth] Could not copy {Path.GetFileName(sourcePath)} to {Path.GetFileName(Path.GetDirectoryName(destPath))}: {ex.Message}");
        }
    }

    private static void KillChromeProcessesForPortOrProfile(int debugPort, string profileDir)
    {
        bool closedViaCdp = false;
        try
        {
            using var cts = new CancellationTokenSource(200);
            string verJson = Http.GetStringAsync($"http://127.0.0.1:{debugPort}/json/version", cts.Token).GetAwaiter().GetResult();
            using var verDoc = JsonDocument.Parse(verJson);
            if (verDoc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
            {
                string? wsUrl = wsProp.GetString();
                if (!string.IsNullOrWhiteSpace(wsUrl))
                {
                    using var ws = new ClientWebSocket();
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    SendCdpCommandAsync(ws, 1, "Browser.close", new { }, cts.Token).GetAwaiter().GetResult();
                    Thread.Sleep(120);
                    closedViaCdp = true;
                }
            }
        }
        catch { }

        if (closedViaCdp || string.IsNullOrWhiteSpace(profileDir))
            return;

        // Fallback: if CDP wasn't reachable (e.g. canceled mid-startup or single-instance handoff),
        // terminate only chrome.exe processes tied to this specific tuner profile.
        try
        {
            string escaped = profileDir.Replace("'", "''");
            using var killer = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='chrome.exe'\\\" | Where-Object {{ $_.CommandLine -like '*{escaped}*' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            killer?.WaitForExit(2000);
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void CopyDirectorySafe(string sourceDir, string targetDir, Action<string>? logCallback = null)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.StartsWith("LOCK", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Singleton", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            CopyFileUnlocked(file, Path.Combine(targetDir, fileName), logCallback);
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            string dirName = Path.GetFileName(subDir);
            if (dirName is "Cache" or "Code Cache" or "GPUCache" or "Service Worker"
    or "Sessions" or "Session Storage" or "DawnCache" or "GrShaderCache" or "ShaderCache"
    or "Extensions" or "Extension State" or "Extension Rules" or "Extension Scripts"
    or "Local Extension Settings" or "Sync Extension Settings")
    continue;
            CopyDirectorySafe(subDir, Path.Combine(targetDir, dirName), logCallback);
        }
    }

    private static async Task<IntPtr> WaitForChromeWindowAsync(int processId, CancellationToken ct)
    {
        for (int i = 0; i < 60; i++)
        {
            ct.ThrowIfCancellationRequested();
            IntPtr foundHwnd = IntPtr.Zero;

            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint winPid);
                if (winPid == (uint)processId)
                {
                    foundHwnd = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (foundHwnd != IntPtr.Zero)
                return foundHwnd;

            await Task.Delay(25, ct);
        }

        return IntPtr.Zero;
    }

    private void ApplyWindowPlacement(IntPtr hwnd, int tunerId = 1)
    {
        ShowWindow(hwnd, SW_RESTORE);

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        exStyle &= ~(WS_EX_LAYERED | WS_EX_TRANSPARENT);

        if (_config.WindowPlacement == WindowPlacementMode.VisibleDebug)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle & ~WS_EX_TOOLWINDOW);
            SetWindowPos(hwnd, IntPtr.Zero, 50 + (tunerId * 30), 50 + (tunerId * 30), WindowWidth, WindowHeight, SWP_NOACTIVATE | SWP_NOZORDER);
            return;
        }

        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        int offset = (tunerId - 1) * 24;
        int targetX, targetY;
        if (_config.WindowPlacement == WindowPlacementMode.CustomCoordinates)
        {
            targetX = _config.CustomX + offset;
            targetY = _config.CustomY + offset;
        }
        else
        {
            int virtualLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int virtualTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int virtualWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int virtualHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);

            targetX = (virtualLeft + virtualWidth) - 16 + offset;
            targetY = (virtualTop + virtualHeight) - 16 + offset;
        }

        SetWindowPos(hwnd, HWND_BOTTOM, targetX, targetY, WindowWidth, WindowHeight, SWP_NOACTIVATE);
    }

    #region Win32 Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int SW_RESTORE = 9;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;

    #endregion
}