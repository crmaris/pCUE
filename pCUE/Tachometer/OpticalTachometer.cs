using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace pCUE
{
    /// <summary>
    /// The RPM Logger optical tachometer (Seeed XIAO RP2350 with an RPR-220 reflective sensor, firmware
    /// 1.3.x) as an <see cref="IBenchTachometer"/>.
    ///
    /// Strictly read-only towards the board: it sends only the ID? and CFG? queries. SETID, PPR, EDGE,
    /// RATE and PMBUS write the board's flash, which other lab applications rely on, so they are never
    /// sent from here - the board is configured with its own tools.
    ///
    /// <see cref="Connect"/> attaches synchronously, so a missing, busy or unflashed board is reported
    /// at once, exactly like the HID meter. A background thread then reads the board and, if the link
    /// drops, waits for the SAME board (by its unique id) to come back until <see cref="Disconnect"/>.
    /// </summary>
    public sealed class OpticalTachometer : IBenchTachometer
    {
        private const int HandshakeTimeoutMs = 2000;
        private const int ReattachIntervalMs = 2000;
        // A report stays fresh for three report intervals (Faganas 12VO's rule) but never longer than
        // 3 s. At the default 1000 ms rate both give 3 s; a board slowed to report every 10 s would
        // otherwise let the RPM hold steer for 30 s on one reading taken before its last duty change.
        private const double FreshIntervals = 3.0;
        private const double MaximumFreshMs = 3000;
        // A link silent for six intervals, and never less than 6 s, counts as lost.
        private const double SilentIntervals = 6.0;
        private const double MinimumSilentMs = 6000;

        private sealed class Session : IDisposable
        {
            internal readonly IRpmLoggerPort Port;
            internal readonly string PortName;
            internal readonly RpmLoggerIdentity Identity;
            internal readonly string SampleSessionId = Guid.NewGuid().ToString("D");
            internal volatile RpmLoggerConfig Config;
            internal volatile RpmLoggerReading Latest;

            internal Session(IRpmLoggerPort port, string portName, RpmLoggerIdentity identity, RpmLoggerConfig config)
            {
                Port = port;
                PortName = portName;
                Identity = identity;
                Config = config;
            }

            public void Dispose()
            {
                try { Port.Dispose(); }
                catch (Exception ex) { AppLog.Warn("Optical tachometer port close failed: " + ex.Message); }
            }
        }

        private readonly Func<IList<RpmLoggerDevice>> discover;
        private readonly Func<RpmLoggerDevice, CancellationToken, IRpmLoggerPort> open;
        private readonly object stateLock = new object();
        private readonly string idleSessionId = Guid.NewGuid().ToString("D");
        // One per connection, from the start of Connect() until it is stopped; deliberately never
        // disposed, because a worker that outlives a bounded Join must still be able to observe it.
        private CancellationTokenSource running;
        private Thread worker;
        private volatile Session current;
        // The board whose link dropped and which is being waited for; null otherwise.
        private string lostBoard;
        private volatile bool disposed;

        public OpticalTachometer()
            : this(() => RpmLoggerDiscovery.Scan().Devices,
                   (device, stopping) => new RpmLoggerSerialPort(device, stopping)) { }

        internal OpticalTachometer(Func<IList<RpmLoggerDevice>> discover,
            Func<RpmLoggerDevice, CancellationToken, IRpmLoggerPort> open)
        {
            this.discover = discover;
            this.open = open;
        }

        public string Name => "Optical tachometer (RPM Logger, USB VID 2886)";
        public string FeedbackSource => ExternalFeedbackSources.OpticalTachometer;
        public bool IsConnected => current != null;
        public bool IsReconnecting { get { lock (stateLock) return lostBoard != null; } }
        // USB-powered: there is no cell to run flat.
        public bool BatteryLow => false;
        // A Windows COM handle is exclusive: while it is open no other application can read the board.
        public bool HasExclusiveOwnership => IsConnected;
        public event EventHandler<bool> ConnectionChanged;

        public string Detail
        {
            get
            {
                Session session = current;
                if (session == null) return null;
                RpmLoggerReading latest = session.Latest;
                string status = latest == null ? "waiting" : IsFresh(latest, session.Config) ? latest.Status : "silent";
                // Station 0 means the station number was never set, which is also what a board whose
                // settings were lost reports - and its PPR then decides every reading.
                string station = session.Identity.Station == 0 ? " | station not set: check PPR" : "";
                return Describe(session) + " | " + status + station;
            }
        }

        public void Connect()
        {
            CancellationTokenSource stopping;
            lock (stateLock)
            {
                if (disposed) throw new ObjectDisposedException(nameof(OpticalTachometer));
                // Connected, or waiting for the board it had: picking another one here could put a
                // different fan's speed on the assigned channel.
                if (running != null) return;
                // Reserved before the handshake, so a Disconnect() during it cancels this attempt.
                stopping = running = new CancellationTokenSource();
            }

            Session session = null;
            try { session = Attach(null, stopping.Token); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally
            {
                if (session == null) lock (stateLock) { if (running == stopping) running = null; }
            }
            if (session == null) return;

            try
            {
                var thread = new Thread(() => Run(session, stopping.Token)) { IsBackground = true, Name = "RPM Logger " + session.PortName };
                lock (stateLock)
                {
                    if (running != stopping)
                    {
                        // Disconnect() or Dispose() ran during the handshake.
                        session.Dispose();
                        return;
                    }
                    current = session;
                    worker = thread;
                }
                AppLog.Info("Optical tachometer connected: " + Describe(session) + ".");
                // Announced before the reader starts, so a link that fails at once is reported after this.
                RaiseConnectionChanged();
                thread.Start();
            }
            catch
            {
                // Only this connection: a newer one may already have replaced it.
                Stop(stopping);
                session.Dispose();
                throw;
            }
        }

        public void Disconnect() => Stop(null);

        public double? ReadRpm() => CurrentReading()?.Rpm;

        public AcquisitionRpm ReadAcquisitionSample()
        {
            Session session = current;
            RpmLoggerReading latest = session?.Latest;
            bool fresh = latest != null && IsFresh(latest, session.Config);
            return new AcquisitionRpm
            {
                value = fresh ? latest.Rpm : null,
                // The board is live and the fan is spinning up (WAIT) or coasting down (LATE): no value
                // yet, which the acquisition actor tolerates for a bounded time outside capture.
                transitional = fresh && (latest.Status == "WAIT" || latest.Status == "LATE"),
                source = ExternalFeedbackSources.OpticalTachometer,
                sampleSessionId = session?.SampleSessionId ?? idleSessionId,
                sampleSequence = latest?.Sequence,
                sampleUtc = latest?.ReceivedUtc.ToString("O"),
                sampleAgeMs = latest == null ? (double?)null : ElapsedMs(latest.ReceivedAt),
                // No cell, so "not low" would be a claim the board cannot make: null says there is none.
                batteryLow = null
            };
        }

        public void Dispose()
        {
            disposed = true;
            Disconnect();
        }

        /// <summary>
        /// The newest report, when it is fresh and carries a value. A missing value is never replaced by
        /// an older one: after WAIT or LATE the fan is no longer turning at the last reported speed.
        /// </summary>
        private RpmLoggerReading CurrentReading()
        {
            Session session = current;
            RpmLoggerReading latest = session?.Latest;
            return latest != null && latest.Rpm.HasValue && IsFresh(latest, session.Config) ? latest : null;
        }

        /// <summary>Ends a connection: the current one, or only <paramref name="generation"/> when given.</summary>
        private void Stop(CancellationTokenSource generation)
        {
            CancellationTokenSource stopping;
            Thread thread;
            Session session;
            lock (stateLock)
            {
                if (running == null || (generation != null && running != generation)) return;
                stopping = running;
                running = null;
                thread = worker;
                worker = null;
                session = current;
                current = null;
                lostBoard = null;
            }
            stopping.Cancel();
            // The worker owns the open port and releases it on exit; its reads time out every 100 ms.
            if (thread != null && thread.IsAlive && thread != Thread.CurrentThread) thread.Join(2000);
            if (session != null) AppLog.Info("Optical tachometer disconnected.");
            // Also when it was only waiting for the board to come back: that wait has ended too.
            RaiseConnectionChanged();
        }

        // ---------------------------------------------------------------- background link

        private void Run(Session session, CancellationToken stopping)
        {
            string uniqueId = session.Identity.UniqueId;
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    if (session != null)
                    {
                        Retire(session, ReadUntilLost(session, stopping));
                        session.Dispose();
                        session = null;
                    }
                    if (stopping.WaitHandle.WaitOne(ReattachIntervalMs)) return;
                    session = TryReattach(uniqueId, stopping);
                }
            }
            finally { session?.Dispose(); }
        }

        /// <summary>Reads until the link fails; returns why, or null when stopped.</summary>
        private static string ReadUntilLost(Session session, CancellationToken stopping)
        {
            long lastReport = Stopwatch.GetTimestamp();
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    double silentLimitMs = Math.Max(MinimumSilentMs, SilentIntervals * session.Config.IntervalMs);
                    if (ElapsedMs(lastReport) >= silentLimitMs) return "no report for " + (silentLimitMs / 1000) + " s";

                    foreach (string line in session.Port.ReadLines())
                    {
                        RpmLoggerFrame frame = RpmLoggerProtocol.Parse(line, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                        if (frame is RpmLoggerConfig config)
                        {
                            session.Config = config;
                        }
                        else if (frame is RpmLoggerIdentity identity && !SameBoard(identity.UniqueId, session.Identity.UniqueId))
                        {
                            return "a different board answered";
                        }
                        else if (frame is RpmLoggerReading reading && reading.Station == session.Identity.Station)
                        {
                            RpmLoggerReading previous = session.Latest;
                            if (previous != null)
                            {
                                // A restart resets both counters and starts a new measurement: a new
                                // session id, so no consumer joins the two runs. Checked before duplicates,
                                // because an early restart can repeat a sequence number. The sequence
                                // cannot wrap in practice (136 years at 1 Hz); uptime wraps after 49.7
                                // days, which then also starts a new session - harmless, unlike missing
                                // a real restart.
                                if (reading.Sequence < previous.Sequence || reading.UptimeMs < previous.UptimeMs)
                                    return "the board restarted";
                                if (reading.Sequence == previous.Sequence) continue;
                            }
                            session.Latest = reading;
                            lastReport = reading.ReceivedAt;
                        }
                    }
                }
                return null;
            }
            catch (Exception ex) when (IsLinkFailure(ex))
            {
                return ex.Message;
            }
        }

        private void Retire(Session session, string reason)
        {
            bool lost;
            lock (stateLock)
            {
                lost = current == session;
                if (lost)
                {
                    current = null;
                    lostBoard = session.Identity.UniqueId;
                }
            }
            // Not lost: Disconnect() already took the session and reports it.
            if (!lost) return;
            AppLog.Warn("Optical tachometer link lost (" + (reason ?? "stopped") + "); waiting for " +
                        session.Identity.UniqueId + " to come back.");
            RaiseConnectionChanged();
        }

        private Session TryReattach(string uniqueId, CancellationToken stopping)
        {
            Session session;
            try { session = Attach(uniqueId, stopping); }
            catch (Exception ex) when (IsLinkFailure(ex) || ex is OperationCanceledException) { return null; }

            lock (stateLock)
            {
                // Disconnect() may have run while the board was answering.
                if (running == null || running.Token != stopping)
                {
                    session.Dispose();
                    return null;
                }
                current = session;
                lostBoard = null;
            }
            AppLog.Info("Optical tachometer reattached: " + Describe(session) + ".");
            RaiseConnectionChanged();
            return session;
        }

        // ---------------------------------------------------------------- attaching

        /// <summary>
        /// Opens the board to read - the one with <paramref name="uniqueId"/> when given - and throws
        /// with a message fit for the operator when it cannot be told apart from the others.
        /// </summary>
        private Session Attach(string uniqueId, CancellationToken stopping)
        {
            IList<RpmLoggerDevice> devices = discover();
            if (devices.Count == 0)
                throw new InvalidOperationException("No optical tachometer found (RPM Logger, USB VID 2886). Is it plugged in?");

            var answered = new List<Session>();
            var unanswered = new List<string>();
            try
            {
                foreach (RpmLoggerDevice device in devices)
                {
                    stopping.ThrowIfCancellationRequested();
                    IRpmLoggerPort port;
                    try { port = open(device, stopping); }
                    catch (Exception ex) when (IsLinkFailure(ex))
                    {
                        unanswered.Add(ex is UnauthorizedAccessException
                            ? device.Port + " is in use by another application (RPM Logger Monitor or a Faganas app?)"
                            : device.Port + " could not be opened: " + ex.Message);
                        continue;
                    }

                    Session session;
                    bool refused = false;
                    try { session = Handshake(port, device.Port, stopping, out refused); }
                    catch (Exception ex) when (IsLinkFailure(ex))
                    {
                        port.Dispose();
                        unanswered.Add(device.Port + " stopped answering: " + ex.Message);
                        continue;
                    }
                    catch
                    {
                        port.Dispose();
                        throw;
                    }

                    if (session == null)
                    {
                        port.Dispose();
                        unanswered.Add(refused
                            ? device.Port + " answered ERR, so it is not running the RPM Logger firmware: flash rpm_logger 1.3.x onto it"
                            : device.Port + " did not identify itself within 2 s: replug the board");
                    }
                    else if (uniqueId != null && !SameBoard(session.Identity.UniqueId, uniqueId))
                        session.Dispose();
                    else
                        answered.Add(session);
                }

                Session chosen = Choose(uniqueId, answered, unanswered.Count);
                if (chosen == null) throw new InvalidOperationException(Explain(uniqueId, answered.Count, unanswered));
                // Whatever the board sent while the other candidates were being asked is old by now: the
                // session measures from the next report, so no buffered reading can pass as fresh. Until
                // this succeeds the session stays in the list the finally block disposes.
                chosen.Port.DiscardPending();
                answered.Remove(chosen);
                return chosen;
            }
            finally
            {
                foreach (Session other in answered) other.Dispose();
            }
        }

        /// <summary>
        /// The board to read, or null when it cannot be told apart. A lone board is that board. With
        /// several, every one must have answered - a busy or silent one could be the optical board - and
        /// exactly one may have PMBus off: the others are reading CRPS PSUs for the Faganas apps.
        /// </summary>
        private static Session Choose(string uniqueId, List<Session> answered, int unanswered)
        {
            if (uniqueId != null || answered.Count + unanswered == 1) return answered.Count == 1 ? answered[0] : null;
            if (unanswered > 0) return null;
            List<Session> optical = answered.FindAll(session => !session.Config.PmbusEnabled);
            return optical.Count == 1 ? optical[0] : null;
        }

        private static string Explain(string uniqueId, int answered, List<string> unanswered)
        {
            if (uniqueId != null) return "Optical tachometer " + uniqueId + " is not answering.";
            if (answered + unanswered.Count == 1) return "Optical tachometer on " + unanswered[0] + ".";
            if (unanswered.Count > 0)
                return (answered + unanswered.Count) + " optical tachometers are connected and pCUE cannot tell which " +
                       "one to read: " + string.Join("; ", unanswered) + ". Unplug the ones not in use.";
            return answered + " optical tachometers are connected and none can be chosen: exactly one must have PMBus " +
                   "off. Unplug the ones not in use.";
        }

        /// <summary>
        /// Requires an ID line and then a CFG line within two seconds. An unflashed board on the same
        /// VID/PID answers ERR and reports a fake 0.0, so nothing is trusted without this handshake.
        /// </summary>
        private static Session Handshake(IRpmLoggerPort port, string portName, CancellationToken stopping, out bool refused)
        {
            refused = false;
            // A Disconnect() during the native open must not be followed by a write to the board.
            stopping.ThrowIfCancellationRequested();
            RpmLoggerIdentity identity = null;
            long started = Stopwatch.GetTimestamp();
            port.Write(RpmLoggerProtocol.IdentityQuery);
            while (ElapsedMs(started) < HandshakeTimeoutMs)
            {
                foreach (string line in port.ReadLines())
                {
                    if (line.StartsWith("ERR", StringComparison.Ordinal)) refused = true;
                    RpmLoggerFrame frame = RpmLoggerProtocol.Parse(line, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                    if (identity == null && frame is RpmLoggerIdentity reply)
                    {
                        identity = reply;
                        port.Write(RpmLoggerProtocol.ConfigQuery);
                    }
                    else if (identity != null && frame is RpmLoggerConfig config)
                    {
                        return new Session(port, portName, identity, config);
                    }
                }
                stopping.ThrowIfCancellationRequested();
            }
            return null;
        }

        // ---------------------------------------------------------------- helpers

        private static bool IsLinkFailure(Exception ex) =>
            RpmLoggerDiscovery.IsDiscoveryFailure(ex) || ex is InvalidOperationException ||
            ex is TimeoutException || ex is ArgumentException;

        private static bool SameBoard(string uniqueId, string other) =>
            string.Equals(uniqueId, other, StringComparison.OrdinalIgnoreCase);

        private static bool IsFresh(RpmLoggerReading reading, RpmLoggerConfig config)
        {
            double ageMs = ElapsedMs(reading.ReceivedAt);
            return ageMs >= 0 && ageMs < Math.Min(FreshIntervals * config.IntervalMs, MaximumFreshMs);
        }

        private static string Describe(Session session)
        {
            int? ppr = session.Config.PulsesPerRevolution;
            return session.Identity.UniqueId + " on " + session.PortName + " | PPR " +
                   (ppr.HasValue ? ppr.Value.ToString(CultureInfo.InvariantCulture) : "?") +
                   " | fw " + session.Identity.Firmware;
        }

        private static double ElapsedMs(long since) =>
            (Stopwatch.GetTimestamp() - since) * 1000.0 / Stopwatch.Frequency;

        // Always the state at the moment of raising, never the one a caller intended: transitions from
        // Connect(), Disconnect() and the worker can interleave, and the last event must be the truth.
        private void RaiseConnectionChanged()
        {
            try { ConnectionChanged?.Invoke(this, IsConnected); }
            catch (Exception ex) { AppLog.Warn("Optical tachometer connection handler failed: " + ex.Message); }
        }
    }
}
