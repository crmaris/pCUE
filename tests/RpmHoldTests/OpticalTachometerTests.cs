using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using pCUE;

// The RPM Logger optical tachometer, driven through its real parser, discovery filter and
// connection logic against scripted boards. No COM port, WMI query or USB device is touched.
internal static class OpticalTachometerTests
{
    private const string BoardId = "381BF8CF412B39BD";
    private const string Identity = "ID,3," + BoardId + ",1.3.3,XIAO-RP2350";
    private const string FastConfig = "CFG,station=3,ppr=1,edge=F,rate_ms=100,window_ms=1000,stop_ms=3000,coast_rpm=300,dropped=0,pmbus=0,sda=D8";
    private const string SlowConfig = "CFG,station=3,ppr=1,edge=F,rate_ms=1000,window_ms=1000,stop_ms=3000,coast_rpm=300,dropped=0,pmbus=0,sda=D8";
    private const string TenSecondConfig = "CFG,station=3,ppr=1,edge=F,rate_ms=10000,window_ms=1000,stop_ms=3000,coast_rpm=300,dropped=0,pmbus=0,sda=D8";

    private sealed class FakeBoard : IRpmLoggerPort
    {
        private readonly BlockingCollection<string> incoming = new BlockingCollection<string>();
        private readonly List<string> written = new List<string>();
        internal string IdentityReply = Identity;
        internal string ConfigReply = SlowConfig;
        // Sent right behind the CFG reply, as a board keeps reporting while the others are asked.
        internal string AfterConfig;
        // Opening it fails as a port held by another application does.
        internal bool Busy;
        // Its buffer cannot be flushed, as when it is unplugged right after answering.
        internal bool FailDiscard;
        internal volatile bool Disposed;

        internal string[] Written { get { lock (written) return written.ToArray(); } }
        internal void Send(string line) => incoming.Add(line);

        public void Write(string command)
        {
            lock (written) written.Add(command);
            if (command == RpmLoggerProtocol.IdentityQuery && IdentityReply != null) incoming.Add(IdentityReply);
            if (command != RpmLoggerProtocol.ConfigQuery || ConfigReply == null) return;
            incoming.Add(ConfigReply);
            if (AfterConfig != null) incoming.Add(AfterConfig);
        }

        public IEnumerable<string> ReadLines()
        {
            if (Disposed) throw new InvalidOperationException("The port is closed.");
            if (!incoming.TryTake(out string line, 20)) yield break;
            yield return line;
            while (incoming.TryTake(out line)) yield return line;
        }

        public void DiscardPending()
        {
            if (FailDiscard) throw new System.IO.IOException("The device is not connected.");
            while (incoming.TryTake(out _)) { }
        }

        public void Dispose() => Disposed = true;
    }

    internal static void ProtocolReadings()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "en-US", "de-DE", "el-GR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                RpmLoggerReading ok = Reading("R,3,1287,1287004,1374.2,OK,22,0,3");
                Program.Assert(ok != null && ok.Rpm == 1374.2 && ok.Station == 3 && ok.Sequence == 1287 && ok.UptimeMs == 1287004,
                    "OK reading in " + culture);
            }
        }
        finally { CultureInfo.CurrentCulture = original; }

        Program.Assert(Reading("R,3,1,1000,0.0,STOP,0,0,0").Rpm == 0, "STOP is a real zero");
        foreach (string status in new[] { "NOSIG", "WAIT", "LATE", "NOISY", "IRREG" })
        {
            RpmLoggerReading missing = Reading("R,3,1,1000,," + status + ",0,0,0");
            Program.Assert(missing != null && missing.Rpm == null && missing.Status == status, status + " must be missing, not zero");
        }
    }

    internal static void ProtocolRejects()
    {
        foreach (string line in new[]
        {
            "R,3,1,1000,500.0,STOP,0,0,0",                 // STOP carries only a zero
            "R,3,1,1000,,STOP,0,0,0",                      // STOP without its zero
            "R,3,1,1000,0.0,OK,22,0,3",                    // a zero is never a measured speed
            "R,3,1,1000,,OK,22,0,3",                       // OK without a value
            "R,3,1,1000,512.0,NOSIG,0,0,0",                // a value under a missing status
            "R,3,1,1000,1374.2,OK,22,0",                   // eight fields
            "R,3,1,1000,-5,OK,22,0,3",                     // signed
            "R,3,1,1000,1e3,OK,22,0,3",                    // exponent
            "R,3,1,1000,NaN,OK,22,0,3",
            "R,300,1,1000,1374.2,OK,22,0,3",               // station out of range
            "R,3,1,1000,1374.2,,22,0,3",                   // no status
            "P,3,42,42000,0x58,0.0,OK,0x0000,2000.0,OK,0x0BE8,0x00,862.0,800.0",
            "# RPM Logger 1.3.3",
            "ERR unknown",                                 // an unflashed board's reply
            "ID,0," + BoardId + ",1.3.3",                  // four fields
            "CFG,station=0,ppr=1,edge=F,rate_ms=1000",     // no pmbus key
            "CFG,station=0,rate_ms=50,pmbus=0",            // rate below 100 ms
        })
            Program.Assert(Parse(line) == null, "accepted: " + line);

        var identity = Parse("ID,0," + BoardId + ",1.3.3,XIAO-RP2350") as RpmLoggerIdentity;
        Program.Assert(identity != null && identity.UniqueId == BoardId && identity.Station == 0 && identity.Firmware == "1.3.3", "ID line");
        var config = Parse("CFG,station=0,ppr=2,edge=F,rate_ms=1000,window_ms=1000,stop_ms=3000,coast_rpm=300,dropped=0,pmbus=0,sda=D8") as RpmLoggerConfig;
        Program.Assert(config != null && config.IntervalMs == 1000 && !config.PmbusEnabled && config.PulsesPerRevolution == 2, "CFG line");
    }

    internal static void Discovery()
    {
        var discovery = new RpmLoggerDiscovery(new[]
        {
            (@"USB\VID_2886&PID_0058&MI_00\7&1B0F2A71&0&0000", "USB Serial Device (COM17)"),
            (@"USB\VID_2886&PID_C158\5&ABC&0&1", "USB Serial Device (COM18)"),
            (@"USB\VID_1A86&PID_7523\5&2C0E0D2B&0&2", "USB-SERIAL CH340 (COM3)"),  // a lab instrument
            (@"USB\VID_2886&PID_1234\5&DEF&0&3", "USB Serial Device (COM4)"),      // another Seeed board
            (@"USB\VID_2886&PID_0058\5&AAA&0&4", "USB Serial Device (COM9)"),
            (@"FTDIBUS\VID_0403+PID_6001+A50285BIA\0000", "USB Serial Port (COM9)"), // COM9 claimed twice
            (@"USB\VID_2886&PID_0058\5&BBB&0&5", "USB Serial Device"),             // no COM name
        });
        string[] ports = discovery.Devices.Select(device => device.Port).OrderBy(port => port).ToArray();
        Program.Assert(ports.SequenceEqual(new[] { "COM17", "COM18" }), "discovered " + string.Join(",", ports));
    }

    internal static void ReadsAndOnlyQueries()
    {
        var board = new FakeBoard();
        using (OpticalTachometer tach = Tachometer(board))
        {
            bool raised = false;
            tach.ConnectionChanged += (sender, up) => { if (up) raised = true; };
            tach.Connect();
            Program.Assert(tach.IsConnected && !tach.IsReconnecting && raised && tach.HasExclusiveOwnership && !tach.BatteryLow,
                "connected");
            tach.Connect();   // already connected: must not ask the board again

            board.Send(Line(1, 1000, "1374.2", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 1374.2), "reading published");
            AcquisitionRpm sample = tach.ReadAcquisitionSample();
            Program.Assert(sample.source == ExternalFeedbackSources.OpticalTachometer && sample.batteryLow == null &&
                sample.value == 1374.2 && sample.sampleSequence == 1, "acquisition sample");
            Program.Assert(tach.Detail.Contains(BoardId) && tach.Detail.Contains("COM17") && tach.Detail.Contains("OK"),
                "detail: " + tach.Detail);

            board.Send(Line(2, 2000, "", "NOSIG"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == null && tach.Detail.Contains("NOSIG")), "NOSIG must be missing, not zero");
            Program.Assert(tach.ReadAcquisitionSample().value == null, "NOSIG reached the acquisition sample");
            board.Send(Line(3, 3000, "0.0", "STOP"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 0), "STOP is a real zero");

            tach.Disconnect();
            Program.Assert(!tach.IsConnected && !tach.IsReconnecting && board.Disposed, "disconnect releases the port");
        }
        // Literal on purpose: the board's flash-writing commands must never appear here.
        Program.Assert(board.Written.SequenceEqual(new[] { "ID?", "CFG?" }), "wrote " + string.Join("|", board.Written));
    }

    internal static void StrictReadings()
    {
        var board = new FakeBoard();
        using (OpticalTachometer tach = Tachometer(board))
        {
            tach.Connect();
            board.Send(Line(1, 1000, "0.0", "STOP"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 0), "STOP reading");
            // The fan started: the old zero is no longer true, however recent.
            board.Send(Line(2, 2000, "", "WAIT"));
            Program.Assert(WaitFor(() => tach.Detail.Contains("WAIT")) && tach.ReadRpm() == null, "WAIT kept the old zero");
            AcquisitionRpm spinningUp = tach.ReadAcquisitionSample();
            Program.Assert(spinningUp.value == null && spinningUp.transitional == true && spinningUp.sampleSequence == 2,
                "WAIT must be a transitional sample without a value");

            board.Send(Line(3, 3000, "900.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 900) && tach.ReadAcquisitionSample().transitional == false, "OK reading");
            board.Send(Line(4, 4000, "", "LATE"));
            Program.Assert(WaitFor(() => tach.Detail.Contains("LATE")) && tach.ReadRpm() == null, "LATE kept the old speed");
            Program.Assert(tach.ReadAcquisitionSample().transitional == true, "LATE must be a transitional sample");

            uint sequence = 5;
            foreach (string status in new[] { "NOISY", "IRREG", "NOSIG", "SPARKS" })
            {
                board.Send(Line(sequence, sequence * 1000, "", status));
                sequence++;
                Program.Assert(WaitFor(() => tach.Detail.Contains(status)), status + " not seen");
                AcquisitionRpm sample = tach.ReadAcquisitionSample();
                Program.Assert(sample.value == null && sample.transitional == false, status + " must not pass as a spin-up gap");
                board.Send(Line(sequence, sequence * 1000, "950.0", "OK"));
                sequence++;
                Program.Assert(WaitFor(() => tach.ReadRpm() == 950), "OK after " + status);
            }
        }
    }

    internal static void StaleAndRepeated()
    {
        var board = new FakeBoard();
        using (OpticalTachometer tach = Tachometer(board))
        {
            tach.Connect();
            board.Send(Line(5, 5000, "900.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 900), "fresh reading");
            board.Send(Line(5, 5100, "950.0", "OK"));
            Thread.Sleep(200);
            Program.Assert(tach.ReadRpm() == 900, "a repeated sequence number was taken as a new reading");
        }

        var fast = new FakeBoard { ConfigReply = FastConfig };
        using (OpticalTachometer tach = Tachometer(fast))
        {
            tach.Connect();
            fast.Send(Line(1, 1000, "900.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 900), "fresh reading at 100 ms");
            Program.Assert(WaitFor(() => tach.ReadRpm() == null), "a silent board's reading did not expire");
            AcquisitionRpm stale = tach.ReadAcquisitionSample();
            Program.Assert(stale.value == null && stale.sampleAgeMs >= 300, "a stale reading reached the acquisition sample");
            Program.Assert(tach.IsConnected, "an expired reading must not drop the link before its own timeout");
        }

        var slow = new FakeBoard { ConfigReply = TenSecondConfig };
        using (OpticalTachometer tach = Tachometer(slow))
        {
            tach.Connect();
            slow.Send(Line(1, 1000, "900.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 900), "fresh reading at 10 s");
            var clock = Stopwatch.StartNew();
            Program.Assert(WaitFor(() => tach.ReadRpm() == null, 5000) && clock.ElapsedMilliseconds < 3500,
                "a reading at a 10 s rate must still expire after 3 s");
        }
    }

    internal static void DiscardsBufferedLines()
    {
        // A report that waited in the buffer through the handshake was measured before the session.
        var board = new FakeBoard { AfterConfig = Line(1, 1000, "1200.0", "OK") };
        using (OpticalTachometer tach = Tachometer(board))
        {
            tach.Connect();
            Thread.Sleep(200);
            Program.Assert(tach.ReadRpm() == null, "a buffered report passed as fresh");
            board.Send(Line(2, 2000, "1250.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 1250), "the first report after the handshake");
        }
    }

    internal static void RefusesUnflashedBoard()
    {
        // An unflashed XIAO answers ERR and keeps printing a fake zero.
        var board = new FakeBoard { IdentityReply = "ERR unknown", ConfigReply = null };
        board.Send("R,3,1,1000,0.0,STOP,0,0,0");
        using (OpticalTachometer tach = Tachometer(board))
        {
            string error = null;
            try { tach.Connect(); }
            catch (InvalidOperationException ex) { error = ex.Message; }
            Program.Assert(error != null && error.Contains("rpm_logger"), "unflashed board: " + error);
            Program.Assert(!tach.IsConnected && !tach.IsReconnecting && tach.ReadRpm() == null && board.Disposed,
                "port kept after a failed handshake");
        }
        Program.Assert(board.Written.SequenceEqual(new[] { "ID?" }), "wrote " + string.Join("|", board.Written));

        var silent = new FakeBoard { IdentityReply = null, ConfigReply = null };
        using (OpticalTachometer tach = Tachometer(silent))
        {
            string error = Refusal(tach);
            Program.Assert(error != null && error.Contains("did not identify itself") && !error.Contains("flash"),
                "a silent board was blamed on its firmware: " + error);
        }
    }

    internal static void DiscardFailureReleasesBoard()
    {
        var board = new FakeBoard { FailDiscard = true };
        using (OpticalTachometer tach = Tachometer(board))
        {
            bool failed = false;
            try { tach.Connect(); }
            catch (System.IO.IOException) { failed = true; }
            Program.Assert(failed && board.Disposed && !tach.IsConnected && !tach.IsReconnecting,
                "a board that failed its flush was kept open");
        }
    }

    internal static void ChoosesAmongBoards()
    {
        var pmbus = Board("AAAA000000000001", pmbus: true);
        var optical = Board("BBBB000000000002", pmbus: false);
        using (OpticalTachometer tach = Tachometer(pmbus, optical))
        {
            tach.Connect();
            Program.Assert(tach.Detail.Contains("BBBB000000000002") && pmbus.Disposed && !optical.Disposed,
                "chose " + tach.Detail);
        }

        var first = Board("AAAA000000000001", pmbus: false);
        var second = Board("BBBB000000000002", pmbus: false);
        using (OpticalTachometer tach = Tachometer(first, second))
        {
            string error = Refusal(tach);
            Program.Assert(error != null && error.Contains("Unplug") && first.Disposed && second.Disposed, "two optical boards: " + error);
        }

        // The busy board could be the optical one: the PMBus-off board that answered is no proof.
        var busy = Board("AAAA000000000001", pmbus: false);
        busy.Busy = true;
        var answering = Board("BBBB000000000002", pmbus: false);
        using (OpticalTachometer tach = Tachometer(busy, answering))
        {
            string error = Refusal(tach);
            Program.Assert(error != null && error.Contains("in use") && answering.Disposed && !tach.IsConnected,
                "busy board ignored: " + error);
        }

        // The same with the answering board reading a PSU: the busy one is still not proven absent.
        var busyBeside = Board("AAAA000000000001", pmbus: false);
        busyBeside.Busy = true;
        var psuReader = Board("BBBB000000000002", pmbus: true);
        using (OpticalTachometer tach = Tachometer(busyBeside, psuReader))
        {
            string error = Refusal(tach);
            Program.Assert(error != null && error.Contains("in use") && psuReader.Disposed, "busy board beside a PMBus one: " + error);
        }

        var alone = Board("AAAA000000000001", pmbus: false);
        alone.Busy = true;
        using (OpticalTachometer tach = Tachometer(alone))
        {
            string error = Refusal(tach);
            Program.Assert(error != null && error.Contains("COM17 is in use"), "busy board: " + error);
        }
    }

    internal static void RestartReattachesSameBoard()
    {
        var first = new FakeBoard();
        var stranger = Board("CCCC000000000003", pmbus: false);
        var second = new FakeBoard();
        var original = new RpmLoggerDevice("COM17", @"USB\VID_2886&PID_0058\1");
        var discovered = new List<RpmLoggerDevice> { original };
        var boards = new Dictionary<string, FakeBoard> { ["COM17"] = first, ["COM20"] = stranger, ["COM18"] = second };
        var tach = new OpticalTachometer(() => { lock (discovered) return discovered.ToList(); },
            (device, stopping) => boards[device.Port]);
        using (tach)
        {
            var transitions = new List<bool>();
            tach.ConnectionChanged += (sender, up) => { lock (transitions) transitions.Add(up); };
            tach.Connect();
            first.Send(Line(10, 10000, "800.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 800), "first session reading");
            string firstSession = tach.ReadAcquisitionSample().sampleSessionId;

            // It comes back on another port, behind a different board offered first.
            lock (discovered)
            {
                discovered.Clear();
                discovered.Add(new RpmLoggerDevice("COM20", @"USB\VID_2886&PID_0058\3"));
                discovered.Add(new RpmLoggerDevice("COM18", @"USB\VID_2886&PID_0058\2"));
            }
            first.Send(Line(1, 500, "805.0", "OK"));   // both counters went backwards: the board restarted
            Program.Assert(WaitFor(() => tach.IsReconnecting && !tach.IsConnected), "a restart must end the session");
            tach.Connect();   // waiting for its own board: must not pick another one
            Program.Assert(WaitFor(() => tach.IsConnected, 6000), "did not reattach");
            Program.Assert(tach.Detail.Contains("COM18") && stranger.Disposed, "reattached to " + tach.Detail);
            second.Send(Line(2, 1500, "810.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 810), "second session reading");
            Program.Assert(tach.ReadAcquisitionSample().sampleSessionId != firstSession && first.Disposed,
                "a restart must start a new sample session");
            lock (transitions)
                Program.Assert(transitions.SequenceEqual(new[] { true, false, true }), "transitions " + string.Join(",", transitions));
        }
    }

    internal static void SequenceRestartAndGivingUp()
    {
        var board = new FakeBoard();
        var opened = new ConcurrentQueue<FakeBoard>(new[] { board });
        var device = new RpmLoggerDevice("COM17", @"USB\VID_2886&PID_0058\1");
        var tach = new OpticalTachometer(() => new List<RpmLoggerDevice> { device },
            (requested, stopping) => opened.TryDequeue(out FakeBoard next) ? next : throw new System.IO.IOException("unplugged"));
        using (tach)
        {
            var transitions = new List<bool>();
            tach.ConnectionChanged += (sender, up) => { lock (transitions) transitions.Add(up); };
            tach.Connect();
            board.Send(Line(10, 10000, "800.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 800), "reading");
            // A later uptime does not hide a restart: the sequence number started again.
            board.Send(Line(3, 12000, "805.0", "OK"));
            Program.Assert(WaitFor(() => tach.IsReconnecting), "a sequence restart must end the session");
            Program.Assert(tach.ReadRpm() == null, "a reading survived its session");

            tach.Disconnect();
            Program.Assert(!tach.IsReconnecting && !tach.IsConnected, "Disconnect must end the wait");
            lock (transitions)
                Program.Assert(transitions.SequenceEqual(new[] { true, false, false }), "transitions " + string.Join(",", transitions));
        }
    }

    internal static void RestartRepeatingASequence()
    {
        var board = new FakeBoard();
        var device = new RpmLoggerDevice("COM17", @"USB\VID_2886&PID_0058\1");
        var opened = new ConcurrentQueue<FakeBoard>(new[] { board });
        var tach = new OpticalTachometer(() => new List<RpmLoggerDevice> { device },
            (requested, stopping) => opened.TryDequeue(out FakeBoard next) ? next : throw new System.IO.IOException("unplugged"));
        using (tach)
        {
            tach.Connect();
            board.Send(Line(10, 10000, "800.0", "OK"));
            Program.Assert(WaitFor(() => tach.ReadRpm() == 800), "reading");
            // The same sequence number with an earlier uptime is a restart, not a duplicate.
            board.Send(Line(10, 400, "805.0", "OK"));
            Program.Assert(WaitFor(() => tach.IsReconnecting), "a restart repeating a sequence number was taken as a duplicate");
        }
    }

    private static OpticalTachometer Tachometer(params FakeBoard[] boards)
    {
        List<RpmLoggerDevice> devices = boards
            .Select((board, index) => new RpmLoggerDevice("COM" + (17 + index), @"USB\VID_2886&PID_0058\" + index)).ToList();
        return new OpticalTachometer(() => devices, (device, stopping) =>
        {
            FakeBoard board = boards[devices.IndexOf(device)];
            if (board.Busy) throw new UnauthorizedAccessException("Access to the port '" + device.Port + "' is denied.");
            return board;
        });
    }

    private static FakeBoard Board(string uniqueId, bool pmbus) => new FakeBoard
    {
        IdentityReply = "ID,1," + uniqueId + ",1.3.3,XIAO-RP2350",
        ConfigReply = "CFG,station=1,ppr=1,edge=F,rate_ms=1000,pmbus=" + (pmbus ? "1" : "0") + ",sda=D8",
    };

    private static string Refusal(OpticalTachometer tach)
    {
        try { tach.Connect(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        return null;
    }

    private static string Line(uint sequence, uint uptimeMs, string rpm, string status) =>
        "R,3," + sequence + "," + uptimeMs + "," + rpm + "," + status + ",10,0,0";

    private static RpmLoggerFrame Parse(string line) => RpmLoggerProtocol.Parse(line, Stopwatch.GetTimestamp(), DateTime.UtcNow);
    private static RpmLoggerReading Reading(string line) => Parse(line) as RpmLoggerReading;

    private static bool WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }
}
