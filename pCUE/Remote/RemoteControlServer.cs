using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace pCUE
{
    /// <summary>
    /// What the remote API is allowed to do to the app. MainWindow implements this and marshals
    /// every call to the UI thread, so the HTTP worker threads never touch WPF objects directly.
    /// </summary>
    public interface IRemoteControlTarget
    {
        /// <summary>Everything a caller might want to read, as a serializable object.</summary>
        PcueStatusSnapshot GetStatus();

        /// <summary>Set fan power (0-100 %). Returns null on success, or an error message.</summary>
        string SetFanDuty(int fan, int duty);

        /// <summary>Set the Commander's own fixed-RPM target. Returns null on success, or an error.</summary>
        string SetFanRpm(int fan, int rpm);

        /// <summary>Set connection mode: auto | 3pin | 4pin | disconnect.</summary>
        string SetFanMode(int fan, string mode);

        /// <summary>Apply the six setpoint boxes exactly as the GUI's Set Speed button does.</summary>
        string ApplyFanSetpoints(int[] values);

        /// <summary>Start the software closed-loop RPM hold on a fan.</summary>
        string StartHold(int fan, int rpm);

        /// <summary>Stop the closed-loop RPM hold.</summary>
        string StopHold();

        /// <summary>Open or close the Commander PRO connection.</summary>
        string SetCommanderOpen(bool open);

        /// <summary>Start or stop CPU monitoring.</summary>
        string SetCpuMonitoring(bool on);

        /// <summary>Connect or disconnect the bench tachometer.</summary>
        string SetTachConnected(bool connected);

        /// <summary>Assign the tachometer to a fan (1-6), or 0 for None.</summary>
        string SetTachAssignment(int fan);

        /// <summary>Choose the meter behind the tachometer panel: a <see cref="PcueTachSources"/> value.</summary>
        string SetTachSource(string source);

        /// <summary>Reset the Min/Max/Avg statistics.</summary>
        string ResetStats();

        /// <summary>Persistent/UI controls needed for a remote pCUE window to mirror the bench.</summary>
        string SetAverageValues(bool on);
        string SetAutoStart(bool on);
        string SetAutoConnect(bool on);
        string SetTachoAdjust(bool on);
        string KillIcue();

        /// <summary>Current closed-loop tunables.</summary>
        object GetHoldConfig();

        /// <summary>Live-tune the loop. The callback returns null for keys the caller omitted.</summary>
        string SetHoldConfig(Func<string, double?> get);

        /// <summary>Renders a window to PNG bytes. window: "main" or "help".</summary>
        byte[] CaptureScreenshot(string window);
    }

    /// <summary>
    /// Built-in HTTP remote-control server, modelled on Powenetics V3's RemoteControlServer so the
    /// two apps behave the same way. Lets pCUE be driven over the network (or scripted locally)
    /// instead of through the GUI - which is also the only practical way to diagnose it on a
    /// headless or remote test bench.
    ///
    /// SECURITY - the defaults are deliberately tight, because this API spins fans on real hardware:
    ///   * The server is OFF unless explicitly enabled.
    ///   * It binds to 127.0.0.1 by default.
    ///   * With NO token configured, requests from anywhere other than loopback are REFUSED, even if
    ///     the prefix was widened. Exposing it on the LAN therefore REQUIRES setting a token.
    ///   * The token is accepted as the X-pCUE-Token header (preferred) or a ?token= query parameter
    ///     (deprecated: query tokens leak into logs/Referer/shell history - a warning is logged when used).
    ///   * Mutating legacy routes require POST and refuse cross-origin browser requests, so a plain
    ///     &lt;img&gt;/link GET from a site visited on the bench PC cannot spin hardware (loopback CSRF).
    /// Note that binding to a non-loopback prefix needs either an admin process (pCUE already runs
    /// elevated) or a netsh urlacl reservation.
    ///
    /// Threading: an accept loop on a background Task; each request handled on the thread pool.
    /// </summary>
    public sealed class RemoteControlServer : IDisposable
    {
        public const string DefaultPrefix = "http://127.0.0.1:5056/";

        private readonly IRemoteControlTarget _target;
        private readonly string _token;
        private readonly HttpListener _listener = new HttpListener();
        private CancellationTokenSource _cts;
        private Task _worker;
        private bool _disposed;
        // Bound concurrent legacy requests: each /stream holds a connection plus a UI-thread
        // GetStatus per interval, so an unbounded burst would starve the UI/HID poll loop.
        private readonly SemaphoreSlim _requestGate = new SemaphoreSlim(20, 20);
        private readonly SemaphoreSlim _streamGate = new SemaphoreSlim(4, 4);

        private volatile bool _isRunning;
        public string Prefix { get; }
        public bool IsRunning { get { return _isRunning; } private set { _isRunning = value; } }

        public RemoteControlServer(IRemoteControlTarget target, string prefix, string token)
        {
            _target = target ?? throw new ArgumentNullException(nameof(target));
            Prefix = string.IsNullOrWhiteSpace(prefix) ? DefaultPrefix : prefix;
            if (!Prefix.EndsWith("/")) Prefix += "/";
            _token = token ?? "";
            _listener.Prefixes.Add(Prefix);
        }

        public void Start()
        {
            if (IsRunning) return;
            _listener.Start();
            IsRunning = true;
            _cts = new CancellationTokenSource();
            _worker = Task.Run(() => AcceptLoopAsync(_cts.Token));
            Debug.WriteLine("pCUE: remote control listening on " + Prefix +
                            (string.IsNullOrEmpty(_token) ? " (loopback only, no token)" : " (token required)"));
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            Debug.WriteLine("pCUE: remote control stopped.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            try { _listener.Close(); } catch { }
            try { _cts?.Dispose(); } catch { }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { break; }
                catch (HttpListenerException) { break; }      // listener stopped
                catch (Exception ex)
                {
                    Debug.WriteLine("pCUE: remote accept failed: " + ex.Message);
                    break;
                }

                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            bool requestGateTaken = false;
            try
            {
                await _requestGate.WaitAsync().ConfigureAwait(false);
                requestGateTaken = true;

                if (!IsAuthorized(context.Request))
                {
                    await WriteJsonAsync(context, HttpStatusCode.Unauthorized, new
                    {
                        error = "Unauthorized. Send X-pCUE-Token header (preferred; ?token= is deprecated). " +
                                "Without a configured token only loopback requests are accepted."
                    }).ConfigureAwait(false);
                    return;
                }

                string path = (context.Request.Url.AbsolutePath ?? "/").TrimEnd('/');
                if (path.Length == 0) path = "/";

                if (path.StartsWith("/acquisition/", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleAcquisitionAsync(context, path.Substring("/acquisition/".Length).ToLowerInvariant()).ConfigureAwait(false);
                    return;
                }

                string lower = path.ToLowerInvariant();
                // /hold/config doubles as a GET read (no params) and a POST write; /log/level
                // likewise reads on GET and writes when ?value= is present. Both enforce the
                // method inside their own case. Every other mutating legacy route requires POST
                // plus same-origin, so a plain <img>/link GET cannot spin hardware (loopback CSRF).
                bool isMutatingLegacy = lower != "/" && lower != "/status" && lower != "/log" &&
                    lower != "/hold/config" && !lower.StartsWith("/log/level") &&
                    lower != "/stream" && lower != "/screenshot";
                if (isMutatingLegacy)
                {
                    if (context.Request.HttpMethod != "POST")
                    {
                        await WriteJsonAsync(context, HttpStatusCode.MethodNotAllowed,
                            new { error = "POST required." }).ConfigureAwait(false);
                        return;
                    }
                    if (!IsSameOrigin(context.Request))
                    {
                        await WriteJsonAsync(context, HttpStatusCode.Forbidden,
                            new { error = "Cross-origin requests are refused." }).ConfigureAwait(false);
                        return;
                    }
                }

                switch (path.ToLowerInvariant())
                {
                    case "/":
                        await WriteJsonAsync(context, HttpStatusCode.OK, Index()).ConfigureAwait(false);
                        return;

                    case "/status":
                        await WriteJsonAsync(context, HttpStatusCode.OK, _target.GetStatus()).ConfigureAwait(false);
                        return;

                    case "/fan/duty":
                        await Act(context, body => _target.SetFanDuty(
                            ReadInt(context, body, "fan", -1), ReadInt(context, body, "value", -1))).ConfigureAwait(false);
                        return;

                    case "/fan/rpm":
                        await Act(context, body => _target.SetFanRpm(
                            ReadInt(context, body, "fan", -1), ReadInt(context, body, "value", -1))).ConfigureAwait(false);
                        return;

                    case "/fan/mode":
                        await Act(context, body => _target.SetFanMode(
                            ReadInt(context, body, "fan", -1), ReadString(context, body, "value"))).ConfigureAwait(false);
                        return;

                    case "/fans/apply":
                        await Act(context, body => _target.ApplyFanSetpoints(ReadIntArray(body, "values"))).ConfigureAwait(false);
                        return;

                    case "/hold/start":
                        await Act(context, body => _target.StartHold(
                            ReadInt(context, body, "fan", -1), ReadInt(context, body, "rpm", -1))).ConfigureAwait(false);
                        return;

                    case "/hold/stop":
                        await Act(context, body => _target.StopHold()).ConfigureAwait(false);
                        return;

                    case "/hold/config":
                        {
                            //No parameters at all = read; otherwise apply what was supplied.
                            Dictionary<string, object> body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                            if (body == null)
                            {
                                await WriteJsonAsync(context, HttpStatusCode.BadRequest,
                                    new { ok = false, error = "Invalid JSON body (or body too large)." }).ConfigureAwait(false);
                                return;
                            }
                            bool hasQueryConfig = context.Request.QueryString.AllKeys.Any(
                                k => !string.Equals(k, "token", StringComparison.OrdinalIgnoreCase));
                            bool any = body.Count > 0 || hasQueryConfig;
                            if (!any)
                            {
                                await WriteJsonAsync(context, HttpStatusCode.OK, _target.GetHoldConfig()).ConfigureAwait(false);
                                return;
                            }
                            if (context.Request.HttpMethod != "POST")
                            {
                                await WriteJsonAsync(context, HttpStatusCode.MethodNotAllowed,
                                    new { ok = false, error = "POST required." }).ConfigureAwait(false);
                                return;
                            }
                            if (!IsSameOrigin(context.Request))
                            {
                                await WriteJsonAsync(context, HttpStatusCode.Forbidden,
                                    new { ok = false, error = "Cross-origin requests are refused." }).ConfigureAwait(false);
                                return;
                            }

                            string err = _target.SetHoldConfig(name =>
                            {
                                if (body != null && body.TryGetValue(name, out object bv) && bv != null &&
                                    double.TryParse(Convert.ToString(bv, CultureInfo.InvariantCulture), NumberStyles.Any,
                                                    CultureInfo.InvariantCulture, out double bd))
                                    return bd;
                                string q = context.Request.QueryString[name];
                                if (!string.IsNullOrWhiteSpace(q) &&
                                    double.TryParse(q, NumberStyles.Any,
                                                    CultureInfo.InvariantCulture, out double qd))
                                    return qd;
                                return null;
                            });

                            if (err == null)
                                await WriteJsonAsync(context, HttpStatusCode.OK,
                                    new { ok = true, config = _target.GetHoldConfig() }).ConfigureAwait(false);
                            else
                                await WriteJsonAsync(context, HttpStatusCode.BadRequest,
                                    new { ok = false, error = err }).ConfigureAwait(false);
                            return;
                        }

                    case "/commander/open":
                        await Act(context, body => _target.SetCommanderOpen(true)).ConfigureAwait(false);
                        return;

                    case "/commander/close":
                        await Act(context, body => _target.SetCommanderOpen(false)).ConfigureAwait(false);
                        return;

                    case "/cpu/start":
                        await Act(context, body => _target.SetCpuMonitoring(true)).ConfigureAwait(false);
                        return;

                    case "/cpu/stop":
                        await Act(context, body => _target.SetCpuMonitoring(false)).ConfigureAwait(false);
                        return;

                    case "/tach/connect":
                        await Act(context, body => _target.SetTachConnected(true)).ConfigureAwait(false);
                        return;

                    case "/tach/disconnect":
                        await Act(context, body => _target.SetTachConnected(false)).ConfigureAwait(false);
                        return;

                    case "/tach/assign":
                        await Act(context, body => _target.SetTachAssignment(
                            ReadInt(context, body, "fan", -1))).ConfigureAwait(false);
                        return;

                    case "/tach/source":
                        await Act(context, body => _target.SetTachSource(
                            ReadString(context, body, "value"))).ConfigureAwait(false);
                        return;

                    case "/reset":
                        await Act(context, body => _target.ResetStats()).ConfigureAwait(false);
                        return;

                    case "/settings/average":
                        await Act(context, body => _target.SetAverageValues(
                            ReadBool(context, body, "value", false))).ConfigureAwait(false);
                        return;

                    case "/settings/auto-start":
                        await Act(context, body => _target.SetAutoStart(
                            ReadBool(context, body, "value", false))).ConfigureAwait(false);
                        return;

                    case "/settings/auto-connect":
                        await Act(context, body => _target.SetAutoConnect(
                            ReadBool(context, body, "value", false))).ConfigureAwait(false);
                        return;

                    case "/settings/tacho-adjust":
                        await Act(context, body => _target.SetTachoAdjust(
                            ReadBool(context, body, "value", false))).ConfigureAwait(false);
                        return;

                    case "/system/kill-icue":
                        await Act(context, body => _target.KillIcue()).ConfigureAwait(false);
                        return;

                    // ---- diagnostics -------------------------------------------------------
                    case "/log":
                        await WriteJsonAsync(context, HttpStatusCode.OK, new
                        {
                            level = AppLog.Level.ToString(),
                            file = AppLog.FileEnabled ? AppLog.FilePath : null,
                            lines = AppLog.Tail(ReadIntQuery(context.Request, "tail", 200)),
                        }).ConfigureAwait(false);
                        return;

                    case "/log/level":
                        {
                            Dictionary<string, object> body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                            if (body == null)
                            {
                                await WriteJsonAsync(context, HttpStatusCode.BadRequest,
                                    new { ok = false, error = "Invalid JSON body (or body too large)." }).ConfigureAwait(false);
                                return;
                            }
                            string want = ReadString(context, body, "value").Trim();
                            if (want.Length == 0)
                            {
                                await WriteJsonAsync(context, HttpStatusCode.OK,
                                    new { level = AppLog.Level.ToString() }).ConfigureAwait(false);
                                return;
                            }
                            if (context.Request.HttpMethod != "POST" || !IsSameOrigin(context.Request))
                            {
                                await WriteJsonAsync(context, context.Request.HttpMethod != "POST" ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.Forbidden,
                                    new { error = context.Request.HttpMethod != "POST" ? "POST required." : "Cross-origin requests are refused." }).ConfigureAwait(false);
                                return;
                            }
                            if (!Enum.TryParse(want, true, out LogLevel parsed))
                            {
                                await WriteJsonAsync(context, HttpStatusCode.BadRequest,
                                    new { error = "value must be debug | info | warn | error." }).ConfigureAwait(false);
                                return;
                            }
                            AppLog.Level = parsed;
                            AppLog.Info("Log level set to " + parsed + " via remote API.");
                            await WriteJsonAsync(context, HttpStatusCode.OK,
                                new { ok = true, level = parsed.ToString() }).ConfigureAwait(false);
                            return;
                        }

                    case "/log/clear":
                        AppLog.Clear();
                        await WriteJsonAsync(context, HttpStatusCode.OK, new { ok = true }).ConfigureAwait(false);
                        return;

                    case "/screenshot":
                        {
                            //Rendered off the live visual tree, so it shows the real UI state -
                            //which is the only way to check layout, the icon or the help text on a
                            //machine you cannot see.
                            string which = context.Request.QueryString["window"] ?? "main";
                            byte[] png = _target.CaptureScreenshot(which);
                            if (png == null || png.Length == 0)
                            {
                                await WriteJsonAsync(context, HttpStatusCode.InternalServerError,
                                    new { error = "Could not render '" + which + "'." }).ConfigureAwait(false);
                                return;
                            }
                            HttpListenerResponse r = context.Response;
                            r.StatusCode = (int)HttpStatusCode.OK;
                            r.ContentType = "image/png";
                            r.ContentLength64 = png.Length;
                            await r.OutputStream.WriteAsync(png, 0, png.Length).ConfigureAwait(false);
                            r.Close();
                            return;
                        }

                    case "/stream":
                        await StreamAsync(context).ConfigureAwait(false);
                        return;

                    default:
                        await WriteJsonAsync(context, HttpStatusCode.NotFound,
                            new { error = "Unknown endpoint: " + path }).ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception ex)
            {
                // Never echo internals (paths, HID details) to the caller: _target methods
                // already return operator-safe error strings via Act(); anything thrown here
                // is an unexpected transport failure.
                AppLog.Warn("Remote request failed: " + ex);
                Debug.WriteLine("pCUE: remote request failed: " + ex.Message);
                try
                {
                    await WriteJsonAsync(context, HttpStatusCode.InternalServerError,
                        new { error = "Internal request failed." }).ConfigureAwait(false);
                }
                catch { }
            }
            finally
            {
                if (requestGateTaken) _requestGate.Release();
            }
        }

        private static bool IsSameOrigin(HttpListenerRequest request)
        {
            string origin = request.Headers["Origin"];
            if (string.IsNullOrEmpty(origin)) return true;
            try
            {
                return string.Equals(origin, request.Url.GetLeftPart(UriPartial.Authority),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private async Task HandleAcquisitionAsync(HttpListenerContext context, string action)
        {
            var target = _target as IPwmAcquisitionTarget;
            if (target == null)
            { await WriteJsonAsync(context, HttpStatusCode.NotFound, new { ok = false, error = "Acquisition extension unavailable." }); return; }
            // New acquisition routes never accept credentials in a URL or implicit loopback authority.
            if (string.IsNullOrWhiteSpace(_token) || !FixedTimeEquals(context.Request.Headers["X-pCUE-Token"], _token))
            { await WriteJsonAsync(context, HttpStatusCode.Unauthorized, new { ok = false, error = "Configure a server token and send X-pCUE-Token." }); return; }
            if (action == "status")
            {
                if (context.Request.HttpMethod != "GET")
                { await WriteJsonAsync(context, HttpStatusCode.MethodNotAllowed, new { ok = false, error = "GET required." }); return; }
                var query = context.Request.QueryString;
                if (query.Count == 0) { await WriteJsonAsync(context, HttpStatusCode.OK, target.GetAcquisitionStatus()); return; }
                int selectedChannel;
                if (query.Count != 1 || query.AllKeys[0] != "channel" || query.GetValues("channel").Length != 1 ||
                    !int.TryParse(query["channel"], out selectedChannel) || selectedChannel < 1 || selectedChannel > 6)
                { await WriteJsonAsync(context, HttpStatusCode.BadRequest, new { ok = false, error = "Only one channel from 1 to 6 is accepted." }); return; }
                await WriteJsonAsync(context, HttpStatusCode.OK, await target.ReadAcquisitionStatusAsync(selectedChannel)); return;
            }
            if (context.Request.HttpMethod != "POST")
            { await WriteJsonAsync(context, HttpStatusCode.MethodNotAllowed, new { ok = false, error = "POST required." }); return; }
            if (action != "lease" && action != "renew" && action != "target" && action != "freeze" && action != "output-off" && action != "release" && action != "confirm-ambient")
            { await WriteJsonAsync(context, HttpStatusCode.NotFound, new { ok = false, error = "Unknown acquisition action." }); return; }
            string origin = context.Request.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, context.Request.Url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            { await WriteJsonAsync(context, HttpStatusCode.Forbidden, new { ok = false, error = "Cross-origin acquisition requests are refused." }); return; }
            PwmAcquisitionRequest request;
            try
            {
                if (!context.Request.HasEntityBody || context.Request.ContentType == null || !context.Request.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
                    context.Request.ContentLength64 > 32768 || context.Request.QueryString.Count != 0)
                    throw new ArgumentException("A bounded JSON body without query parameters is required.");
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                {
                    var body = new StringBuilder(); var chunk = new char[4096]; int count;
                    while ((count = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false)) > 0)
                    { body.Append(chunk, 0, count); if (body.Length > 32768) throw new ArgumentException("Acquisition body is too large."); }
                    request = new JavaScriptSerializer { MaxJsonLength = 32768, RecursionLimit = 8 }.Deserialize<PwmAcquisitionRequest>(body.ToString());
                    if (request == null) throw new ArgumentException("An acquisition request is required.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            { await WriteJsonAsync(context, HttpStatusCode.BadRequest, new { ok = false, error = "Invalid acquisition request body." }); return; }
            var result = await target.ExecuteAcquisitionAsync(action, request).ConfigureAwait(false);
            // A typed rejection remains HTTP 200, so callers distinguish refusal from an uncertain transport failure.
            await WriteJsonAsync(context, HttpStatusCode.OK, result).ConfigureAwait(false);
        }

        /// <summary>Runs an action that returns null on success or an error string, and replies.</summary>
        private async Task Act(HttpListenerContext context, Func<Dictionary<string, object>, string> action)
        {
            Dictionary<string, object> body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
            if (body == null)
            {
                await WriteJsonAsync(context, HttpStatusCode.BadRequest,
                    new { ok = false, error = "Invalid JSON body (or body too large)." }).ConfigureAwait(false);
                return;
            }
            string error = action(body);
            if (error == null)
                await WriteJsonAsync(context, HttpStatusCode.OK, new { ok = true, status = _target.GetStatus() }).ConfigureAwait(false);
            else
                await WriteJsonAsync(context, HttpStatusCode.BadRequest, new { ok = false, error }).ConfigureAwait(false);
        }

        /// <summary>Server-sent events: the full status, repeatedly. ?interval=ms (default 1000, 200..10000).</summary>
        private async Task StreamAsync(HttpListenerContext context)
        {
            int interval = ReadIntQuery(context.Request, "interval", 1000);
            if (interval < 200) interval = 200;
            if (interval > 10000) interval = 10000;

            bool streamGateTaken = false;
            try
            {
                if (!await _streamGate.WaitAsync(0).ConfigureAwait(false))
                {
                    await WriteJsonAsync(context, HttpStatusCode.ServiceUnavailable,
                        new { error = "Too many status streams." }).ConfigureAwait(false);
                    return;
                }
                streamGateTaken = true;

                HttpListenerResponse response = context.Response;
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "text/event-stream";
                response.Headers["Cache-Control"] = "no-cache";

                var serializer = new JavaScriptSerializer();
                try
                {
                    Stream output = response.OutputStream;
                    await WriteChunk(output, ": pCUE status stream\nretry: 2000\n\n").ConfigureAwait(false);

                    CancellationToken ct = _cts != null ? _cts.Token : CancellationToken.None;
                    while (IsRunning && !ct.IsCancellationRequested)
                    {
                        string json = serializer.Serialize(_target.GetStatus());
                        await WriteChunk(output, "data: " + json + "\n\n").ConfigureAwait(false);
                        try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                catch (HttpListenerException) { /* client went away */ }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { Debug.WriteLine("pCUE: remote stream ended: " + ex.Message); }
                finally { try { response.Close(); } catch { } }
            }
            finally { if (streamGateTaken) _streamGate.Release(); }
        }

        private static async Task WriteChunk(Stream output, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await output.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }

        private object Index()
        {
            return new
            {
                app = "pCUE",
                protocolVersion = PcueRemoteClient.MinimumProtocolVersion,
                version = AppUpdateService.InstalledVersion,
                endpoints = new[]
                {
                    "GET  /status                     - full snapshot (connection, fans, CPU, tachometer, hold)",
                    "GET  /stream?interval=1000       - the same snapshot as server-sent events",
                    "POST /fan/duty?fan=1&value=60    - set fan power, 0-100 %",
                    "POST /fan/rpm?fan=1&value=800    - Commander fixed RPM (4-pin/PWM channels only)",
                    "POST /fan/mode?fan=1&value=3pin  - auto | 3pin | 4pin | disconnect",
                    "POST /fans/apply                  - apply all six GUI setpoints in one operation",
                    "POST /hold/start?fan=1&rpm=800   - software closed-loop RPM hold",
                    "POST /hold/stop                  - stop the hold",
                    "POST /commander/open|close       - connect / disconnect the Commander PRO",
                    "POST /cpu/start|stop             - CPU monitoring",
                    "POST /tach/connect|disconnect    - bench tachometer",
                    "POST /tach/assign?fan=2          - feed fan N's RPM from the tachometer (0 = none)",
                    "POST /tach/source?value=optical  - ut372 (USB-HID meter) or optical (RPM Logger)",
                    "POST /reset                      - reset Min/Max/Avg statistics",
                    "POST /settings/*                 - average, auto-start, auto-connect, tacho-adjust",
                    "POST /system/kill-icue           - stop conflicting Corsair services",
                    "GET  /log?tail=200               - recent diagnostic log lines",
                    "GET/POST /log/level[?value=debug] - read (GET) or set (POST) the log level",
                    "POST /log/clear                  - clear the in-memory log",
                    "GET  /acquisition/status          - exclusive acoustic fixture status (header token required)",
                    "POST /acquisition/lease|renew|target|freeze|output-off|release - supervised acoustic control",
                    "POST /acquisition/confirm-ambient - record operator physical-off or explicit stopped-pwm-energized basis after stable zero RPM",
                },
                notes = new[]
                {
                    "fan is 1-6 (as labelled in the UI).",
                    "Parameters may be sent as a query string or a JSON body.",
                    "The Commander PRO only regulates by RPM on 4-pin/PWM channels; use /hold/start for 3-pin fans.",
                },
                auth = string.IsNullOrEmpty(_token)
                    ? "No token configured, so only loopback requests are accepted."
                    : "Send X-pCUE-Token header (?token= is deprecated).",
            };
        }

        /// <summary>
        /// Loopback is always allowed. Anything else requires a matching token - so simply widening
        /// the prefix cannot accidentally expose unauthenticated fan control on the network.
        /// The token comparison is constant-time: this server spins real fans, and a timing side
        /// channel has no business existing even on a bench LAN.
        /// </summary>
        private bool IsAuthorized(HttpListenerRequest request)
        {
            bool loopback = request.IsLocal || IPAddress.IsLoopback(request.RemoteEndPoint.Address);
            if (string.IsNullOrWhiteSpace(_token)) return loopback;

            string header = request.Headers["X-pCUE-Token"] ?? "";
            string query = request.QueryString["token"] ?? "";
            if (query.Length > 0 && FixedTimeEquals(query, _token))
            {
                AppLog.Warn("Remote request used deprecated ?token= query authentication; send X-pCUE-Token header instead.");
                return true;
            }
            return FixedTimeEquals(header, _token);
        }

        /// <summary>Constant-time string equality (byte-wise, length-safe).</summary>
        private static bool FixedTimeEquals(string a, string b)
        {
            // CryptographicOperations.FixedTimeEquals does not exist on .NET Framework; this is
            // the same idea - the loop always runs over the LONGER input, so neither the content
            // nor the length of the expected token leaks through timing.
            if (a == null) a = "";
            if (b == null) b = "";
            uint diff = (uint)a.Length ^ (uint)b.Length;
            int n = Math.Max(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                char ca = i < a.Length ? a[i] : '\0';
                char cb = i < b.Length ? b[i] : '\0';
                diff |= (uint)(ca ^ cb);
            }
            return diff == 0;
        }

        // ------------------------------------------------------------------ parameter helpers
        private const int MaxLegacyBodyBytes = 32768;

        private static async Task<Dictionary<string, object>> ReadBodyAsync(HttpListenerRequest request)
        {
            if (!request.HasEntityBody) return new Dictionary<string, object>();
            try
            {
                if (request.ContentLength64 > MaxLegacyBodyBytes) return null;
                using (var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8))
                {
                    var body = new StringBuilder();
                    var chunk = new char[4096];
                    int count;
                    while ((count = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false)) > 0)
                    {
                        body.Append(chunk, 0, count);
                        if (body.Length > MaxLegacyBodyBytes) return null;
                    }
                    string text = body.ToString();
                    if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
                    var parsed = new JavaScriptSerializer { MaxJsonLength = MaxLegacyBodyBytes, RecursionLimit = 8 }
                        .DeserializeObject(text) as Dictionary<string, object>;
                    // Malformed JSON must fail closed (400), never silently become empty parameters.
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: remote body parse failed: " + ex.Message);
                return null;
            }
        }

        private static int ReadInt(HttpListenerContext context, Dictionary<string, object> body, string name, int fallback)
        {
            if (body != null && body.TryGetValue(name, out object v) && v != null &&
                int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fromBody))
                return fromBody;
            return ReadIntQuery(context.Request, name, fallback);
        }

        private static int ReadIntQuery(HttpListenerRequest request, string name, int fallback)
        {
            return int.TryParse(request.QueryString[name] ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
        }

        private static string ReadString(HttpListenerContext context, Dictionary<string, object> body, string name)
        {
            if (body != null && body.TryGetValue(name, out object v) && v != null)
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            return context.Request.QueryString[name] ?? "";
        }

        private static bool ReadBool(HttpListenerContext context, Dictionary<string, object> body,
                                     string name, bool fallback)
        {
            string value = ReadString(context, body, name);
            if (bool.TryParse(value, out bool parsed)) return parsed;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) return number != 0;
            return fallback;
        }

        private static int[] ReadIntArray(Dictionary<string, object> body, string name)
        {
            if (body == null || !body.TryGetValue(name, out object raw) || raw == null || raw is string)
                return null;

            var values = new List<int>();
            if (raw is IEnumerable sequence)
            {
                foreach (object item in sequence)
                {
                    if (!int.TryParse(Convert.ToString(item, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) return null;
                    values.Add(value);
                }
            }
            return values.ToArray();
        }

        private static async Task WriteJsonAsync(HttpListenerContext context, HttpStatusCode status, object payload)
        {
            string json = new JavaScriptSerializer().Serialize(payload);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            HttpListenerResponse response = context.Response;
            response.StatusCode = (int)status;
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.Close();
        }
    }
}
