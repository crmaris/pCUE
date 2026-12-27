using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using pCUE;

namespace pCUE.RemoteProtocolTests
{
    internal static class Program
    {
        private const string Token = "integration-test-token";

        private static int Main()
        {
            try
            {
                RunAsync().GetAwaiter().GetResult();
                Console.WriteLine("Remote protocol integration tests passed.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Remote protocol integration tests FAILED: " + ex);
                return 1;
            }
        }

        private static async Task RunAsync()
        {
            int port = GetFreeTcpPort();
            var target = new FakeTarget();
            CheckOfflineHardwareGuards();
            CheckRunStatSetAndFreshness();
            await CheckDiscoveryResponderAsync();
            using var server = new RemoteControlServer(target, "http://127.0.0.1:" + port + "/", Token);
            server.Start();
            await CheckLegacySecurityAsync(port, target);
            target.ResetTestCounts();
            await CheckAcquisitionProtocolAsync(port, target);
            await CheckStalledStreamDetectionAsync();

            using (var invalid = new PcueRemoteClient())
            {
                await ThrowsAsync<InvalidOperationException>(
                    () => invalid.ConnectAsync("127.0.0.1", port, "wrong-token"),
                    "Authentication failed");
            }

            using (var client = new PcueRemoteClient())
            {
                int snapshots = 0;
                using var streamed = new ManualResetEventSlim(false);
                using var connectionLost = new ManualResetEventSlim(false);
                using var reconnected = new ManualResetEventSlim(false);
                bool connectedOnce = false;
                client.SnapshotReceived += delegate
                {
                    if (Interlocked.Increment(ref snapshots) >= 2) streamed.Set();
                };
                client.ConnectionChanged += delegate(object sender, PcueRemoteConnectionEventArgs e)
                {
                    if (e.Connected)
                    {
                        if (connectionLost.IsSet) reconnected.Set();
                        connectedOnce = true;
                    }
                    else if (connectedOnce) connectionLost.Set();
                };

                PcueStatusSnapshot status = await client.ConnectAsync("127.0.0.1", port, Token);
                Assert(client.IsConnected, "client should be connected");
                Assert(status.machine == "REMOTE-TEST", "machine name should round-trip");
                Assert(status.protocolVersion == PcueRemoteClient.MinimumProtocolVersion,
                       "protocol version should round-trip");
                Assert(streamed.Wait(TimeSpan.FromSeconds(3)), "SSE should deliver a live snapshot");

                await Ok(client.SetFanModeAsync(2, "3pin"));
                Assert(target.FanMode == "2:3pin", "fan mode route");

                int[] setpoints = { 11, 22, 33, 44, 55, 66 };
                PcueApiActionResponse applied = await client.ApplyFanSetpointsAsync(setpoints);
                Assert(applied.ok, "batch setpoints should succeed");
                Assert(target.Setpoints.SequenceEqual(setpoints), "batch setpoints body");
                Assert(applied.status != null && applied.status.fans.Count == 6,
                       "actions should return a typed status snapshot");

                await Ok(client.SetCommanderOpenAsync(true));
                await Ok(client.SetCpuMonitoringAsync(true));
                await Ok(client.SetTachConnectedAsync(true));
                await Ok(client.SetTachAssignmentAsync(4));
                PcueApiActionResponse sourced = await client.SetTachSourceAsync(PcueTachSources.Optical);
                Assert(sourced.ok && sourced.status?.tachometer?.source == PcueTachSources.Optical, "tach source route and status");
                await Ok(client.SetAverageValuesAsync(true));
                await Ok(client.SetAutoStartAsync(true));
                await Ok(client.SetAutoConnectAsync(true));
                await Ok(client.SetTachoAdjustAsync(true));
                await Ok(client.ResetStatsAsync());
                await Ok(client.KillIcueAsync());

                Assert(target.CommanderOpen, "Commander route");
                Assert(target.CpuMonitoring, "CPU route");
                Assert(target.TachConnected && target.TachAssignment == 4 && target.TachSource == PcueTachSources.Optical, "tach routes");
                Assert(target.AverageValues && target.AutoStart && target.AutoConnect && target.TachoAdjust,
                       "remote settings routes");
                Assert(target.ResetCount == 1 && target.KillCount == 1, "reset and kill routes");

                server.Stop();
                Assert(connectionLost.Wait(TimeSpan.FromSeconds(4)), "stream loss should be detected");
                server.Start();
                Assert(reconnected.Wait(TimeSpan.FromSeconds(8)), "client should reconnect automatically");
                Assert(client.IsConnected, "reconnect should restore connection state");

                client.Disconnect();
                Assert(!client.IsConnected, "disconnect should clear connection state");
            }

            target.ProtocolVersion = 1;
            using (var oldClient = new PcueRemoteClient())
            {
                await ThrowsAsync<InvalidOperationException>(
                    () => oldClient.ConnectAsync("127.0.0.1", port, Token),
                    "too old");
            }
        }

        private static async Task CheckLegacySecurityAsync(int port, FakeTarget target)
        {
            using (var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port), Timeout = TimeSpan.FromSeconds(5) })
            {
                // Mutating legacy routes require POST: a plain GET must not spin hardware (loopback CSRF).
                var getMutation = new HttpRequestMessage(HttpMethod.Get, "/fan/duty?fan=1&value=50");
                getMutation.Headers.Add("X-pCUE-Token", Token);
                Assert((await http.SendAsync(getMutation)).StatusCode == HttpStatusCode.MethodNotAllowed,
                    "legacy GET mutation refused");
                // Cross-origin browser POSTs are refused.
                var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/fan/duty?fan=1&value=50");
                crossOrigin.Headers.Add("X-pCUE-Token", Token);
                crossOrigin.Headers.Add("Origin", "https://evil.invalid");
                Assert((await http.SendAsync(crossOrigin)).StatusCode == HttpStatusCode.Forbidden,
                    "legacy cross-origin mutation refused");
                // Malformed JSON fails closed with 400, never silent empty parameters.
                var bad = new HttpRequestMessage(HttpMethod.Post, "/fans/apply");
                bad.Headers.Add("X-pCUE-Token", Token);
                bad.Content = new StringContent("{not-json", Encoding.UTF8, "application/json");
                Assert((await bad.Content.ReadAsStringAsync()).Length > 0, "test body sanity");
                Assert((await http.SendAsync(bad)).StatusCode == HttpStatusCode.BadRequest,
                    "malformed legacy body refused");
                // Deprecated ?token= still works for legacy routes (header preferred).
                Assert((await http.PostAsync("/reset?token=" + Token, new StringContent(""))).IsSuccessStatusCode,
                    "legacy ?token= compat");
                // GET /hold/config?token= must read config, not treat ?token= as a config mutation (405).
                Assert((await http.GetAsync("/hold/config?token=" + Token)).IsSuccessStatusCode,
                    "GET /hold/config?token= reads cleanly");
                // POST /hold/config decimal JSON body must parse culture-invariantly (never 20.5 -> 205).
                var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
                try
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
                    var cfgReq = new HttpRequestMessage(HttpMethod.Post, "/hold/config");
                    cfgReq.Headers.Add("X-pCUE-Token", Token);
                    cfgReq.Content = new StringContent("{\"tolerance\":20.5}", Encoding.UTF8, "application/json");
                    Assert((await http.SendAsync(cfgReq)).IsSuccessStatusCode, "POST /hold/config decimal JSON");
                    Assert(target.LastTolerance.HasValue && Math.Abs(target.LastTolerance.Value - 20.5) < 0.001,
                        "decimal /hold/config preserved under comma-decimal culture");
                }
                finally { System.Globalization.CultureInfo.CurrentCulture = prevCulture; }
                // POST /log/level accepts JSON body as well as query string.
                var lvlReq = new HttpRequestMessage(HttpMethod.Post, "/log/level");
                lvlReq.Headers.Add("X-pCUE-Token", Token);
                lvlReq.Content = new StringContent("{\"value\":\"info\"}", Encoding.UTF8, "application/json");
                Assert((await http.SendAsync(lvlReq)).IsSuccessStatusCode, "POST /log/level accepts JSON body");
                // Read-only routes stay GET-able.
                var status = new HttpRequestMessage(HttpMethod.Get, "/status");
                status.Headers.Add("X-pCUE-Token", Token);
                Assert((await http.SendAsync(status)).IsSuccessStatusCode, "status stays GET");
            }
        }

        private static async Task CheckStalledStreamDetectionAsync()
        {
            int port = GetFreeTcpPort();
            using var listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
            listener.Start();
            using var stopServer = new CancellationTokenSource();
            Task serverLoop = Task.Run(async () =>
            {
                while (!stopServer.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            string path = ctx.Request.Url.AbsolutePath;
                            if (path == "/status")
                            {
                                string json = "{\"app\":\"pCUE\",\"protocolVersion\":2,\"version\":\"9.9.9\",\"machine\":\"STALL-TEST\"," +
                                    "\"commander\":{\"connected\":false,\"firmware\":\"\"}," +
                                    "\"cpu\":{\"temperature\":\"0\",\"mhz\":\"0\",\"load\":\"0\",\"monitoring\":false}," +
                                    "\"fans\":[{\"fan\":1,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0},{\"fan\":2,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0}," +
                                    "{\"fan\":3,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0},{\"fan\":4,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0}," +
                                    "{\"fan\":5,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0},{\"fan\":6,\"rpm\":0,\"mode\":\"auto\",\"setpoint\":0}]," +
                                    "\"tachometer\":{\"connected\":false,\"rpm\":null,\"batteryLow\":false,\"assignedFan\":null}," +
                                    "\"hold\":{\"running\":false,\"status\":\"Idle\",\"target\":0,\"tachoAdjust\":false}," +
                                    "\"settings\":{\"averageValues\":false,\"autoStart\":false,\"autoConnect\":false}}";
                                byte[] bytes = Encoding.UTF8.GetBytes(json);
                                ctx.Response.StatusCode = 200;
                                ctx.Response.ContentType = "application/json";
                                ctx.Response.ContentLength64 = bytes.Length;
                                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                                ctx.Response.Close();
                            }
                            else if (path == "/stream")
                            {
                                ctx.Response.StatusCode = 200;
                                ctx.Response.ContentType = "text/event-stream";
                                byte[] comment = Encoding.UTF8.GetBytes(": stalled stream\n\n");
                                await ctx.Response.OutputStream.WriteAsync(comment, 0, comment.Length).ConfigureAwait(false);
                                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                                try { await Task.Delay(30000, stopServer.Token).ConfigureAwait(false); } catch { }
                                try { ctx.Response.Close(); } catch { }
                            }
                        }
                        catch { }
                    });
                }
            });

            try
            {
                using var client = new PcueRemoteClient { StreamInactivityTimeoutMs = 1200 };
                using var lost = new ManualResetEventSlim(false);
                client.ConnectionChanged += (_, e) => { if (!e.Connected) lost.Set(); };
                await client.ConnectAsync("127.0.0.1", port, Token);
                Assert(lost.Wait(TimeSpan.FromSeconds(5)), "stalled SSE stream must trip inactivity timeout");
                Assert(!client.IsConnected, "stalled stream clears IsConnected");
                client.Disconnect();
            }
            finally
            {
                stopServer.Cancel();
                try { listener.Stop(); } catch { }
                try { await serverLoop.ConfigureAwait(false); } catch { }
            }
        }

        private static async Task CheckAcquisitionProtocolAsync(int port, FakeTarget target)
        {
            using (var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port), Timeout = TimeSpan.FromSeconds(5) })
            {
                Assert((await http.GetAsync("/acquisition/status?token=" + Token)).StatusCode == HttpStatusCode.Unauthorized, "acquisition rejects URL token");
                http.DefaultRequestHeaders.Add("X-pCUE-Token", Token);
                var status = await http.GetAsync("/acquisition/status");
                Assert(status.IsSuccessStatusCode && (await status.Content.ReadAsStringAsync()).Contains("\"backend\":\"pCUE\""), "acquisition status round trip");
                var channelStatus = await http.GetAsync("/acquisition/status?channel=4");
                Assert(channelStatus.IsSuccessStatusCode && (await channelStatus.Content.ReadAsStringAsync()).Contains("\"channel\":4"), "channel-scoped acquisition preflight");
                Assert((await http.GetAsync("/acquisition/status?channel=7")).StatusCode == HttpStatusCode.BadRequest, "invalid preflight channel refused");
                Assert((await http.GetAsync("/acquisition/status?channel=1&channel=2")).StatusCode == HttpStatusCode.BadRequest, "duplicate preflight channels refused");
                Assert((await http.GetAsync("/acquisition/status?mode=pwm")).StatusCode == HttpStatusCode.BadRequest, "unknown preflight parameters refused");
                Assert((await http.GetAsync("/acquisition/target")).StatusCode == HttpStatusCode.MethodNotAllowed, "acquisition target requires POST");
                Assert((await http.PostAsync("/acquisition/target", new StringContent("{}"))).StatusCode == HttpStatusCode.BadRequest, "acquisition requires JSON");
                Assert((await http.PostAsync("/acquisition/target", new StringContent("{", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.BadRequest, "acquisition rejects malformed JSON");
                Assert((await http.PostAsync("/acquisition/target?setpoint=99", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.BadRequest, "acquisition rejects query mutations");
                http.DefaultRequestHeaders.Add("Origin", "https://unrelated.invalid");
                Assert((await http.PostAsync("/acquisition/target", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.Forbidden, "acquisition refuses cross-origin mutation");
                http.DefaultRequestHeaders.Remove("Origin");
                Assert(target.AcquisitionCalls == 0, "invalid requests must not reach fixture");
                var response = await http.PostAsync("/acquisition/target", new StringContent("{\"operationId\":\"offline-test\",\"leaseToken\":\"private-lease\",\"setpoint\":25}", Encoding.UTF8, "application/json"));
                string body = await response.Content.ReadAsStringAsync();
                Assert(response.IsSuccessStatusCode && body.Contains("\"ok\":false") && !body.Contains("private-lease"), "typed fixture refusal keeps token out of response");
                Assert(target.AcquisitionCalls == 1 && target.AcquisitionRequest.setpoint == 25 && target.AcquisitionAction == "target", "typed acquisition body round trip");
                await http.PostAsync("/acquisition/lease", new StringContent("{\"operationId\":\"offline-test\",\"driveMode\":\"dc-percent\",\"channel\":2}", Encoding.UTF8, "application/json"));
                Assert(target.AcquisitionCalls == 2 && target.AcquisitionRequest.driveMode == "dc-percent" &&
                    target.AcquisitionAction == "lease", "three-pin drive mode survives the HTTP boundary");
                await http.PostAsync("/acquisition/confirm-ambient", new StringContent("{\"operationId\":\"offline-test\",\"basis\":\"stopped-pwm-energized\",\"operatorName\":\"Bench operator\",\"reason\":\"Owner approved\"}", Encoding.UTF8, "application/json"));
                Assert(target.AcquisitionCalls == 3 && target.AcquisitionRequest.basis == "stopped-pwm-energized" &&
                    target.AcquisitionAction == "confirm-ambient", "stopped PWM basis survives the HTTP boundary");
            }
        }

        private static async Task Ok(Task<PcueApiActionResponse> task)
        {
            PcueApiActionResponse result = await task;
            Assert(result != null && result.ok, result?.error ?? "remote action returned no result");
        }

        private static async Task ThrowsAsync<T>(Func<Task> action, string messagePart) where T : Exception
        {
            try { await action(); }
            catch (T ex)
            {
                Assert(ex.Message.IndexOf(messagePart, StringComparison.OrdinalIgnoreCase) >= 0,
                       "exception should contain '" + messagePart + "' but was '" + ex.Message + "'");
                return;
            }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static int GetFreeUdpPort()
        {
            using (var udp = new UdpClient(0))
                return ((IPEndPoint)udp.Client.LocalEndPoint).Port;
        }

        // No hardware is touched: the Commander is absent, so every guard must fail safe.
        private static void CheckOfflineHardwareGuards()
        {
            var commander = new CommanderProDevice();
            Assert(commander.ReadFanMask() == "000000", "absent Commander reports empty fan mask");
            Assert(commander.ReadFanRpm(0) == 0, "absent Commander reads 0 RPM");
            Assert(commander.TryReadFanPower(0) == null, "absent Commander power is unknown, not off");
            Assert(!commander.WriteFanSpeed(-1, 100), "negative channel refused without hardware");
            Assert(!commander.WriteFanSpeed(6, 100), "out-of-range channel refused without hardware");
            Assert(!commander.WriteFanSpeed(0, -5), "negative RPM refused without hardware");
            Assert(!commander.WriteFanSpeed(0, 70000), "oversize RPM refused without hardware");
            Assert(!commander.WriteFanPower(0, 50), "duty write refused without hardware");
            Assert(!commander.WriteFanDetectionType(-1, FanDetectionType.FourPin), "negative channel mode write refused");
            Assert(!commander.WriteFanDetectionType(6, FanDetectionType.FourPin), "out-of-range channel mode write refused");
            commander.Dispose();

            // Local test builds are unsigned: the signer helper must report that honestly.
            string self = typeof(RemoteControlServer).Assembly.Location;
            Assert(AppUpdateService.GetAuthenticodeThumbprint(self) == null, "unsigned test binary has no signer");
            Assert(AppUpdateService.GetAuthenticodeThumbprint("Z:\\no\\such\\file.exe") == null,
                "missing file has no signer");
            CheckAuthenticodeTampering();
            Assert(AppUpdateService.AutomaticUpdateEligible(false, false, false, false, false, false), "idle application may auto-update");
            for (int busy = 0; busy < 6; busy++)
            {
                var flags = new bool[6]; flags[busy] = true;
                Assert(!AppUpdateService.AutomaticUpdateEligible(flags[0], flags[1], flags[2], flags[3], flags[4], flags[5]), "active ownership/recovery blocks unattended update");
            }
            Assert(!AppUpdateService.IsInstalledCopy(), "development test copy cannot replace a registered installation");
        }

        private static void CheckRunStatSetAndFreshness()
        {
            var stats = new RunStatSet(2);
            stats.Add(0, 0);
            stats.Add(0, -10);
            stats.Add(0, double.NaN);
            stats.Add(0, double.PositiveInfinity);
            Assert(stats.Min(0) == 0 && stats.Max(0) == 0 && stats.Average(0) == 0, "non-positive/non-finite samples ignored");

            stats.Add(0, 1000);
            stats.Add(0, 1500);
            stats.Add(0, 500);
            stats.Add(0, 0);
            Assert(stats.Min(0) == 500 && stats.Max(0) == 1500 && Math.Abs(stats.Average(0) - 1000.0) < 0.001,
                "positive samples track Min/Max/Avg without zero regression");
            Assert(stats.Min(-1) == 0 && stats.Max(99) == 0 && stats.Average(99) == 0,
                "out-of-range series indices fail safe");

            stats.Reset();
            Assert(stats.Min(0) == 0 && stats.Max(0) == 0 && stats.Average(0) == 0, "reset clears stats");

            // Rollover boundary: after 4 positive samples, the 5th resets prior history.
            var small = new RunStatSet(2, rolloverSamples: 4);
            small.Add(0, 100); small.Add(0, 200); small.Add(1, 300); small.Add(1, 400);
            small.Add(0, 900);
            Assert(small.Min(0) == 900 && small.Max(0) == 900 && small.Min(1) == 0,
                "rollover resets all series once sample budget is reached");

            // Concurrent thread-safety smoke test.
            var concurrent = new RunStatSet(3);
            Parallel.For(0, 4, worker =>
            {
                for (int i = 1; i <= 250; i++)
                {
                    concurrent.Add(worker % 3, 500 + i);
                    _ = concurrent.Min(worker % 3);
                    _ = concurrent.Max(worker % 3);
                    _ = concurrent.Average(worker % 3);
                }
            });
            Assert(concurrent.Min(0) == 501 && concurrent.Max(0) == 750, "concurrent RunStatSet remains consistent");

            // RemoteTelemetryFreshness checks across cultures.
            DateTime now = new DateTime(2026, 12, 27, 12, 0, 10, DateTimeKind.Utc);
            Assert(RemoteTelemetryFreshness.AgeSeconds(DateTime.MinValue, now) == null, "MinValue has no age");
            Assert(RemoteTelemetryFreshness.FormatStaleSuffix(DateTime.MinValue, now) == null, "MinValue not stale");
            Assert(RemoteTelemetryFreshness.AgeSeconds(now.AddSeconds(2), now) == 0, "clock skew clamps to 0");
            Assert(RemoteTelemetryFreshness.FormatStaleSuffix(now.AddSeconds(-2.9), now) == null, "<3s stays fresh");
            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
                Assert(RemoteTelemetryFreshness.FormatStaleSuffix(now.AddSeconds(-3.0), now) == " · stale (3s ago)", "3.0s formats stale suffix");
                Assert(RemoteTelemetryFreshness.FormatStaleSuffix(now.AddSeconds(-9.8), now) == " · stale (9s ago)", "9.8s floors stale seconds");
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = prevCulture; }
        }

        private static void CheckAuthenticodeTampering()
        {
            // PowerShell 7 is a local-CI dependency with an embedded signature. Windows
            // PowerShell may be catalog-only signed, unlike the installers being verified.
            string programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string original = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
            if (!File.Exists(original)) original = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Select(p => Path.Combine(p.Trim('"'), "pwsh.exe")).FirstOrDefault(File.Exists);
            string signer = AppUpdateService.GetAuthenticodeThumbprint(original);
            Assert(!string.IsNullOrEmpty(signer), "trusted embedded-signed PowerShell executable retains its verified signer");
            var root = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "pCUE.sln"))) root = root.Parent;
            Assert(root != null, "signature tests run within the repository");
            string scratch = Path.Combine(root.FullName, ".codex-tmp", "signature-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            try
            {
                byte[] bytes = File.ReadAllBytes(original);
                int pe = BitConverter.ToInt32(bytes, 0x3c);
                int section = pe + 24 + BitConverter.ToUInt16(bytes, pe + 20);
                int code = BitConverter.ToInt32(bytes, section + 20);
                bytes[code + 32] ^= 1;
                string copy = Path.Combine(scratch, "modified-signed-copy.exe"); File.WriteAllBytes(copy, bytes);
                // Preserve the certificate to reproduce the old pin bypass. Never execute the copy.
                using (var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(copy))
                    Assert(cert.GetCertHashString() == signer, "tampered fixture still embeds the expected certificate");
                Assert(AppUpdateService.GetAuthenticodeThumbprint(copy) == null, "modified signed executable is rejected despite its matching embedded certificate");
                Console.WriteLine("Authenticode checks: trusted signer accepted; modified signature rejected (copied executable never run).");
            }
            finally { Directory.Delete(scratch, true); }
        }

        private static async Task CheckDiscoveryResponderAsync()
        {
            int beaconPort = GetFreeUdpPort();
            using (var beacon = new DiscoveryBeacon(5056, true, beaconPort))
            {
                beacon.Start();
                Assert(beacon.IsRunning, "discovery beacon starts on loopback");
                using (var probe = new UdpClient(0))
                {
                    probe.Client.ReceiveTimeout = 3000;
                    byte[] datagram = Encoding.UTF8.GetBytes("PCUE_DISCOVER");
                    await probe.SendAsync(datagram, datagram.Length, new IPEndPoint(IPAddress.Loopback, beaconPort));
                    IPEndPoint from = null;
                    byte[] reply = probe.Receive(ref from);
                    string text = Encoding.UTF8.GetString(reply);
                    Assert(text.Contains("\"app\":\"pCUE\""), "discovery reply identifies pCUE");
                    Assert(text.Contains("\"requiresToken\":true"), "discovery reply reports token requirement");
                    Assert(!text.Contains("integration-test-token"), "discovery reply never leaks the token");
                }
            }
        }

        private sealed class FakeTarget : IRemoteControlTarget, IPwmAcquisitionTarget
        {
            public int AcquisitionCalls;
            public string AcquisitionAction;
            public PwmAcquisitionRequest AcquisitionRequest;
            public PwmAcquisitionStatus GetAcquisitionStatus() { return new PwmAcquisitionStatus { phase = "Idle" }; }
            public Task<PwmAcquisitionStatus> ReadAcquisitionStatusAsync(int channel) { return Task.FromResult(new PwmAcquisitionStatus { phase = "Idle", channel = channel, driveMode = "pwm" }); }
            public Task<PwmAcquisitionResponse> ExecuteAcquisitionAsync(string action, PwmAcquisitionRequest request)
            {
                AcquisitionCalls++; AcquisitionAction = action; AcquisitionRequest = request;
                return Task.FromResult(new PwmAcquisitionResponse { ok = false, status = GetAcquisitionStatus(), error = "Offline fixture refusal." });
            }
            public int ProtocolVersion { get; set; } = PcueRemoteClient.MinimumProtocolVersion;
            public string FanMode { get; private set; }
            public int[] Setpoints { get; private set; } = new int[6];
            public bool CommanderOpen { get; private set; }
            public bool CpuMonitoring { get; private set; }
            public bool TachConnected { get; private set; }
            public int TachAssignment { get; private set; }
            public string TachSource { get; private set; } = PcueTachSources.Hid;
            public bool AverageValues { get; private set; }
            public bool AutoStart { get; private set; }
            public bool AutoConnect { get; private set; }
            public bool TachoAdjust { get; private set; }
            public int ResetCount { get; private set; }
            public int KillCount { get; private set; }
            public void ResetTestCounts() { ResetCount = 0; KillCount = 0; }

            public PcueStatusSnapshot GetStatus()
            {
                return new PcueStatusSnapshot
                {
                    app = "pCUE",
                    protocolVersion = ProtocolVersion,
                    version = "9.9.9",
                    machine = "REMOTE-TEST",
                    updatedUtc = DateTime.UtcNow.ToString("o"),
                    commander = new PcueCommanderStatus { connected = CommanderOpen, firmware = "0.9.212" },
                    cpu = new PcueCpuStatus
                    {
                        temperature = "42.0",
                        mhz = "5000",
                        load = "12.0",
                        monitoring = CpuMonitoring,
                        temperatureStats = Metric(42),
                        mhzStats = Metric(5000),
                        loadStats = Metric(12),
                    },
                    fans = Enumerable.Range(1, 6).Select(i => new PcueFanStatus
                    {
                        fan = i,
                        rpm = i * 100,
                        mode = i == 2 ? "3pin" : "4pin",
                        setpoint = Setpoints[i - 1],
                        min = i * 90,
                        max = i * 110,
                        average = i * 100,
                    }).ToList(),
                    tachometer = new PcueTachometerStatus
                    {
                        connected = TachConnected,
                        rpm = TachConnected ? (double?)1234 : null,
                        batteryLow = false,
                        assignedFan = TachAssignment == 0 ? (int?)null : TachAssignment,
                        source = TachSource,
                    },
                    hold = new PcueHoldStatus
                    {
                        running = false,
                        status = "Idle",
                        display = "",
                        target = 0,
                        tachoAdjust = TachoAdjust,
                    },
                    settings = new PcueUiSettingsStatus
                    {
                        averageValues = AverageValues,
                        autoStart = AutoStart,
                        autoConnect = AutoConnect,
                    },
                };
            }

            private static PcueMetricStatus Metric(double value) => new PcueMetricStatus
            {
                current = value,
                min = value - 1,
                max = value + 1,
                average = value,
            };

            public string SetFanDuty(int fan, int duty) => null;
            public string SetFanRpm(int fan, int rpm) => null;
            public string SetFanMode(int fan, string mode) { FanMode = fan + ":" + mode; return null; }
            public string ApplyFanSetpoints(int[] values) { Setpoints = values; return null; }
            public string StartHold(int fan, int rpm) => null;
            public string StopHold() => null;
            public string SetCommanderOpen(bool open) { CommanderOpen = open; return null; }
            public string SetCpuMonitoring(bool on) { CpuMonitoring = on; return null; }
            public string SetTachConnected(bool connected) { TachConnected = connected; return null; }
            public string SetTachAssignment(int fan) { TachAssignment = fan; return null; }
            public string SetTachSource(string source) { TachSource = source; return null; }
            public string ResetStats() { ResetCount++; return null; }
            public string SetAverageValues(bool on) { AverageValues = on; return null; }
            public string SetAutoStart(bool on) { AutoStart = on; return null; }
            public string SetAutoConnect(bool on) { AutoConnect = on; return null; }
            public string SetTachoAdjust(bool on) { TachoAdjust = on; return null; }
            public string KillIcue() { KillCount++; return null; }
            public double? LastTolerance { get; private set; }
            public object GetHoldConfig() => new { };
            public string SetHoldConfig(Func<string, double?> get) { LastTolerance = get("tolerance"); return null; }
            public byte[] CaptureScreenshot(string window) => null;
        }
    }
}
