using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using HidSharp;

namespace pCUE
{
    /// <summary>A single tachometer measurement.</summary>
    public struct TachoReading
    {
        public TachoReading(double rpm, bool batteryLow, DateTime timestampUtc)
        {
            Rpm = rpm;
            BatteryLow = batteryLow;
            TimestampUtc = timestampUtc;
        }

        public double Rpm { get; }
        public bool BatteryLow { get; }
        public DateTime TimestampUtc { get; }
    }

    public sealed class TachoReadingEventArgs : EventArgs
    {
        public TachoReadingEventArgs(TachoReading reading) { Reading = reading; }
        public TachoReading Reading { get; }
    }

    /// <summary>
    /// USB-HID bench tachometer driver. Ported into pCUE from the Fan Control Application
    /// (FanRpmControl), which itself adapted it from the Faganas ATX12V project. Transport is
    /// <b>HidSharp</b> (the same library pCUE already uses for the Commander PRO): a blocking
    /// <see cref="HidStream"/> read on a dedicated background thread, with auto-reconnect via
    /// <see cref="DeviceList"/>.Changed.
    ///
    /// Hardware: CH340-class HID bridge, VID 0x1A86 / PID 0xE008. The RPM decode (7-segment byte
    /// stream, 0d 0a sentinel, 24 half-byte tokens, digit table, battery flag) is preserved
    /// byte-for-byte from the original - only the transport and the logging changed.
    ///
    /// Measurement only: it never drives a fan. pCUE overlays the decoded RPM onto the assigned
    /// fan's readout and falls back to the Commander PRO's own reading when the tach signal is stale.
    /// </summary>
    public sealed class HidTachometer : IBenchTachometer
    {
        private const int VendorId = 0x1A86;
        private const int ProductId = 0xE008;

        // The handheld tachometer will not display RPM above this; treat higher as noise.
        private const int MaxRpm = 5000;

        private const int FeatureReportLength = 8;

        // Index of the device's significant byte within a full HID input report. Windows prepends a
        // report-ID byte at index 0; HidLibrary exposed it as report.Data[1] (= raw index 2). HidSharp
        // returns the full raw report, so the equivalent index is 2.
        private const int SignificantByteIndex = 2;

        // A decoded RPM older than this is considered stale (no fresh signal).
        // Clamped to 100..10000 ms: 0 would make every reading stale, negative would throw in comparisons.
        private int _stalenessMs = 1500;
        public int StalenessMs
        {
            get { return _stalenessMs; }
            set { _stalenessMs = Math.Max(100, Math.Min(10000, value)); }
        }

        // Read timeout so the loop periodically wakes to observe shutdown/removal.
        private int _readTimeoutMs = 2000;
        public int ReadTimeoutMs
        {
            get { return _readTimeoutMs; }
            set { _readTimeoutMs = Math.Max(250, Math.Min(10000, value)); }
        }

        private readonly object _stateLock = new object();
        private readonly object _rxLock = new object();
        private readonly List<string> _hexList = new List<string>(64);

        private HidDevice _device;
        private HidStream _stream;
        private Thread _readThread;
        private BenchTachometerOwnership _ownership;
        private int _readFailures;       // consecutive non-timeout read failures (3 = device lost)
        private int _reportsSinceFrame;  // reports without a CRLF-terminated frame (desync guard)
        private string _sampleSessionId = Guid.NewGuid().ToString("D");
        private long _sampleSequence;
        private long _sampleTimestamp;

        private volatile bool _connected;
        private volatile bool _disposing;
        private volatile bool _autoReconnectEnabled;
        private volatile bool _running;
        private int _reconnectScanRunning;

        private double _latestRpm;
        private DateTime _latestRpmUtc = DateTime.MinValue;
        private volatile bool _batteryLow;
        private volatile bool _changedSubscribed;

        public string Name { get { return "HID Tachometer (VID 1A86 / PID E008)"; } }
        public string FeedbackSource { get { return ExternalFeedbackSources.HidTachometer; } }
        public string Detail { get { return null; } }
        public bool IsConnected { get { return _connected; } }
        // It re-arms on USB arrival but has no identity to hold on to (it takes the first meter it
        // finds), so it reports a dropped link as disconnected, as it always has.
        public bool IsReconnecting { get { return false; } }
        public bool BatteryLow { get { return _batteryLow; } }
        public bool HasExclusiveOwnership { get { return _connected && _ownership != null; } }

        public AcquisitionRpm ReadAcquisitionSample()
        {
            lock (_rxLock)
            {
                double? age = _latestRpmUtc == DateTime.MinValue ? (double?)null :
                    (Stopwatch.GetTimestamp() - _sampleTimestamp) * 1000.0 / Stopwatch.Frequency;
                return new AcquisitionRpm {
                    value = _connected && age.HasValue && age >= 0 && age <= StalenessMs ? (double?)_latestRpm : null,
                    source = ExternalFeedbackSources.HidTachometer, sampleSessionId = _sampleSessionId, sampleSequence = _sampleSequence,
                    sampleUtc = _latestRpmUtc == DateTime.MinValue ? null : _latestRpmUtc.ToString("O"),
                    sampleAgeMs = age, batteryLow = _batteryLow
                };
            }
        }

        public event EventHandler<TachoReadingEventArgs> ReadingChanged;
        public event EventHandler<bool> ConnectionChanged;

        private static class Digit
        {
            public const int C0 = 123, C0a = 251;
            public const int C1 = 96, C1a = 224;
            public const int C2 = 94, C2a = 222;
            public const int C3 = 124, C3a = 252;
            public const int C4 = 101, C4a = 229;
            public const int C5 = 61, C5a = 189;
            public const int C6 = 63, C6a = 191;
            public const int C7 = 112, C7a = 240;
            public const int C8 = 127, C8a = 255;
            public const int C9 = 125, C9a = 253;
            public const int L = 11, La = 139;
        }

        // ============================ Public API ============================
        public void Connect()
        {
            bool notifyConnected = false;
            lock (_stateLock)
            {
                if (_disposing) throw new ObjectDisposedException(nameof(HidTachometer));
                _autoReconnectEnabled = false;
                LogEnvironmentAndHidInventory();
                EnsureChangedSubscribed();
                notifyConnected = ConnectNoLock(true);
            }
            if (notifyConnected) RaiseConnection(_connected);
        }

        public void Disconnect()
        {
            bool notifyDisconnected;
            lock (_stateLock)
            {
                _autoReconnectEnabled = false;
                notifyDisconnected = DisconnectNoLock();
            }
            if (notifyDisconnected) RaiseConnection(_connected);
        }

        // Returns the most recent valid and fresh RPM value, or null when no trustworthy reading is
        // currently available (device lost, stale, or out of range).
        // Freshness uses the monotonic Stopwatch age (same as ReadAcquisitionSample), so an NTP
        // step can never make one path fresh and the other stale.
        public double? ReadRpm()
        {
            if (!_connected) return null;
            lock (_rxLock)
            {
                if (_latestRpmUtc == DateTime.MinValue) return null;
                double ageMs = (Stopwatch.GetTimestamp() - _sampleTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (ageMs < 0 || ageMs > StalenessMs) return null;
                return _latestRpm;
            }
        }

        public void Dispose()
        {
            _disposing = true;
            if (_changedSubscribed)
            {
                try { DeviceList.Local.Changed -= OnDeviceListChanged; } catch { }
                _changedSubscribed = false;
            }
            Disconnect();
        }

        // ============================ Internals ============================
        private void EnsureChangedSubscribed()
        {
            if (_changedSubscribed) return;
            try { DeviceList.Local.Changed += OnDeviceListChanged; _changedSubscribed = true; }
            catch (Exception ex) { Debug.WriteLine("pCUE: tach device-change subscription failed: " + ex.Message); }
        }

        private bool ConnectNoLock(bool throwIfMissing)
        {
            if (_disposing) return false;
            if (_connected && _stream != null) return false;

            DisconnectNoLock();

            _ownership = BenchTachometerOwnership.Acquire();
            try
            {

            HidDevice device = DeviceList.Local.GetHidDevices(VendorId, ProductId, null, null).FirstOrDefault();
            if (device == null)
            {
                _connected = false;
                if (throwIfMissing)
                    throw new InvalidOperationException("Tachometer not found (VID 0x1A86 / PID 0xE008). Is it connected and powered on?");
                Debug.WriteLine("pCUE: tach reconnect skipped; device not found.");
                return false;
            }

            HidStream stream;
            if (!device.TryOpen(out stream))
            {
                _connected = false;
                if (throwIfMissing)
                    throw new InvalidOperationException("Tachometer was found but could not be opened (in use by another app?).");
                Debug.WriteLine("pCUE: tach reconnect skipped; device could not be opened.");
                return false;
            }

            stream.ReadTimeout = ReadTimeoutMs;
            _device = device;
            _stream = stream;
            _connected = true;
            _autoReconnectEnabled = true;

            // Best-effort feature reset (original behaviour); harmless if the device ignores it.
            try { _stream.SetFeature(new byte[FeatureReportLength]); }
            catch (Exception ex) { Debug.WriteLine("pCUE: tach feature reset failed: " + ex.Message); }

            AppLog.Info("HID tachometer connected.");
            StartReadThread();
            return true;
            }
            catch { DisconnectNoLock(); throw; }
            finally
            {
                if (!_connected) { _ownership?.Dispose(); _ownership = null; }
            }
        }

        private bool DisconnectNoLock()
        {
            bool wasConnected = _connected;
            _connected = false;
            _running = false;
            _readFailures = 0;

            Thread thread = _readThread;
            _readThread = null;

            lock (_rxLock)
            {
                _hexList.Clear();
                _reportsSinceFrame = 0;
                _latestRpmUtc = DateTime.MinValue;
                _latestRpm = 0;
                _sampleTimestamp = 0;
                _sampleSequence = 0;
                _sampleSessionId = Guid.NewGuid().ToString("D");
            }
            _batteryLow = false;

            // Closing the stream unblocks any in-progress blocking Read on the loop thread.
            try { if (_stream != null) _stream.Close(); } catch { }
            try { if (_stream != null) _stream.Dispose(); } catch { }
            _stream = null;
            _device = null;

            if (thread != null && thread.IsAlive &&
                thread.ManagedThreadId != Environment.CurrentManagedThreadId)
            {
                try { thread.Join(1000); } catch { }
            }
            _ownership?.Dispose();
            _ownership = null;

            if (wasConnected)
                AppLog.Info("HID tachometer disconnected.");
            return wasConnected;
        }

        private void StartReadThread()
        {
            _running = true;
            _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "HidTachRead" };
            _readThread.Start();
        }

        private void ReadLoop()
        {
            HidStream stream = _stream;
            HidDevice device = _device;
            if (stream == null || device == null) return;

            int len;
            try { len = device.GetMaxInputReportLength(); } catch { len = 64; }
            if (len <= 0) len = 64;

            byte[] buffer = new byte[len];
            bool firstReportLogged = false;

            while (_running && _connected)
            {
                int n;
                try
                {
                    n = stream.Read(buffer, 0, buffer.Length);
                }
                catch (TimeoutException)
                {
                    continue; // no report this interval; loop and re-check _running
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        // Debounced removal: a single failed read (USB glitch, suspend/resume) must
                        // not drop the session; three consecutive failures mean the device is gone.
                        _readFailures++;
                        AppLog.Warn("Tachometer HID read failed (" + _readFailures + "/3): " + ex.Message);
                        Debug.WriteLine("pCUE: tach HID read failed: " + ex.Message);
                        if (_readFailures >= 3)
                        {
                            HandleDeviceLost(stream);
                            break;
                        }
                    }
                    else break;
                    continue;
                }

                if (n <= 0) continue;
                _readFailures = 0;
                if (!firstReportLogged) { firstReportLogged = true; LogFirstReport(buffer, n); }
                // ReadLoop holds _rxLock only while decoding into shared fields; ReadingChanged
                // fires outside _rxLock so a subscriber calling ReadRpm() or marshalling to UI cannot deadlock.
                TachoReading? reading = null;
                lock (_rxLock)
                {
                    // A closed reader must not publish into the replacement connection's session.
                    if (!ReferenceEquals(stream, _stream) || !_connected) break;
                    reading = ProcessReportNoLock(buffer, n);
                }
                if (reading.HasValue)
                {
                    EventHandler<TachoReadingEventArgs> handler = ReadingChanged;
                    if (handler != null)
                    {
                        try { handler(this, new TachoReadingEventArgs(reading.Value)); }
                        catch { }
                    }
                }
            }
        }

        private void HandleDeviceLost(HidStream failedStream)
        {
            // Keep auto-reconnect armed; the DeviceList.Changed handler re-opens on re-insertion.
            bool notifyDisconnected;
            lock (_stateLock)
            {
                if (_disposing || !ReferenceEquals(failedStream, _stream)) return;
                notifyDisconnected = DisconnectNoLock();
            }
            if (notifyDisconnected) RaiseConnection(_connected);
        }

        private TachoReading? ProcessReportNoLock(byte[] buffer, int count)
        {
            if (!_connected) return null;

            try
            {
                if (count <= SignificantByteIndex) return null;

                string hex = buffer[SignificantByteIndex].ToString("x2");
                List<string> rpmDigits = null;

                {
                    _hexList.Add(hex);
                    if (_hexList.Count > 64)
                        _hexList.RemoveRange(0, _hexList.Count - 64);

                    // Desync recovery: hundreds of reports without a CRLF terminator means the
                    // stream is garbage or the device speaks a different framing - drop the buffer
                    // and start over rather than sliding a dead window forever.
                    if (++_reportsSinceFrame > 500)
                    {
                        _hexList.Clear();
                        _reportsSinceFrame = 0;
                        AppLog.Warn("Tachometer frame desync; resynchronizing.");
                        return null;
                    }

                    if (_hexList.Count >= 50)
                    {
                        int oaIndex = -1;
                        for (int idx = 27; idx < _hexList.Count; idx++)
                        {
                            if (_hexList[idx] == "0a" && _hexList[idx - 1] == "0d")
                            {
                                oaIndex = idx;
                                break;
                            }
                        }

                        if (oaIndex >= 27)
                        {
                            List<string> digits = new List<string>(24);
                            for (int i = 1; i <= 24; i++)
                            {
                                string token = _hexList[oaIndex - 26 + i];
                                int lowNibble = Convert.ToInt32(token.Substring(1, 1), 16);
                                digits.Add(lowNibble.ToString("X"));
                            }
                            rpmDigits = digits;
                            _hexList.Clear();
                            _reportsSinceFrame = 0;
                        }
                    }
                }

                if (rpmDigits != null)
                    return DecodeRpm(rpmDigits);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: tach report decode error: " + ex.Message);
            }
            return null;
        }

        // Decodes the 24 half-byte tokens into an RPM value (original algorithm, verbatim).
        // Signature kept for offline decoder reflection test; updates fields directly (caller holds _rxLock).
        private TachoReading? DecodeRpm(List<string> tachoData)
        {
            List<string> bytesHex = new List<string>(12);
            List<int> bytesVal = new List<int>(12);

            try
            {
                for (int i = 0; i <= 11; i++)
                {
                    bytesHex.Add(tachoData[i * 2] + tachoData[(i * 2) + 1]);
                    bytesVal.Add(Convert.ToInt32(bytesHex[i], 16));
                }
            }
            catch { return null; }

            string result = "";
            for (int i = 0; i <= bytesHex.Count - 2; i++)
            {
                switch (bytesVal[i])
                {
                    case Digit.C0: result += "0"; break; case Digit.C0a: result += ".0"; break;
                    case Digit.C1: result += "1"; break; case Digit.C1a: result += ".1"; break;
                    case Digit.C2: result += "2"; break; case Digit.C2a: result += ".2"; break;
                    case Digit.C3: result += "3"; break; case Digit.C3a: result += ".3"; break;
                    case Digit.C4: result += "4"; break; case Digit.C4a: result += ".4"; break;
                    case Digit.C5: result += "5"; break; case Digit.C5a: result += ".5"; break;
                    case Digit.C6: result += "6"; break; case Digit.C6a: result += ".6"; break;
                    case Digit.C7: result += "7"; break; case Digit.C7a: result += ".7"; break;
                    case Digit.C8: result += "8"; break; case Digit.C8a: result += ".8"; break;
                    case Digit.C9: result += "9"; break; case Digit.C9a: result += ".9"; break;
                    case Digit.L: result += "L"; break;
                }
            }

            // A frame only yields a reading if its digits actually form a number.
            //
            // This driver was ported from the Fan Control Application, which inherited the decode
            // from Faganas ATX12V. In the Faganas apps the tachometer is a MEASUREMENT input and
            // publishing 0 for an unreadable frame is correct - "nothing measured" is zero, and
            // their DataCheck layer already reads 0 as "designed zero-rpm mode or no tacho signal".
            // pCUE is different: this feeds a CLOSED-LOOP RPM hold. A phantom zero there is not a
            // harmless display value, it is a large fake error that drives the duty UP, and because
            // the frame refreshed _latestRpmUtc it also looked fresh, so the staleness window and
            // the lost-signal handling never fired. Publish nothing instead and let ReadRpm() go
            // stale, which is what the hold loop already knows how to handle.
            //
            // InvariantCulture: the table above emits '.' as the display's decimal point, and on a
            // culture where '.' is the GROUP separator (de-DE, fr-FR, el-GR) the old parse read
            // "123.4" as 1234 - a silent 10x error.
            double realRpm = 0;
            bool decoded = false;
            try
            {
                string rpmText = result.Length >= 6 ? result.Substring(0, 6) : "";
                if (double.TryParse(rpmText, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    rpmText = Reverse(rpmText);
                    decoded = double.TryParse(rpmText, NumberStyles.Float, CultureInfo.InvariantCulture,
                                              out realRpm);
                }
            }
            catch { decoded = false; }

            bool batteryLow = false;
            try
            {
                string b = Convert.ToString(bytesVal[10], 2).PadLeft(8, '0');
                batteryLow = b.Substring(6, 1) == "1";
            }
            catch { }
            _batteryLow = batteryLow;

            if (decoded && realRpm >= 0 && realRpm < MaxRpm)
            {
                double rounded = RoundI(realRpm, 1);
                DateTime nowUtc = DateTime.UtcNow;
                _latestRpm = rounded;
                _latestRpmUtc = nowUtc;
                _sampleTimestamp = Stopwatch.GetTimestamp();
                _sampleSequence++;
                return new TachoReading(rounded, batteryLow, nowUtc);
            }
            return null;
        }

        // ============================ Device events ============================
        private void OnDeviceListChanged(object sender, DeviceListChangedEventArgs e)
        {
            if (_disposing || !_autoReconnectEnabled) return;

            if (Interlocked.CompareExchange(ref _reconnectScanRunning, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool? notify = null;
                try
                {
                    lock (_stateLock)
                    {
                        if (_disposing || !_autoReconnectEnabled) return;

                        bool present = DeviceList.Local.GetHidDevices(VendorId, ProductId, null, null).Any();
                        if (_connected && !present)
                        {
                            if (DisconnectNoLock()) notify = false; // physically removed; stay armed for re-insertion
                        }
                        else if (!_connected && present)
                        {
                            try { if (ConnectNoLock(false)) notify = true; }
                            catch (Exception ex) { _connected = false; Debug.WriteLine("pCUE: tach reconnect failed: " + ex.Message); }
                        }
                    }
                }
                finally { Interlocked.Exchange(ref _reconnectScanRunning, 0); }
                if (notify.HasValue) RaiseConnection(_connected);
            });
        }

        private void RaiseConnection(bool connected)
        {
            EventHandler<bool> handler = ConnectionChanged;
            if (handler != null)
            {
                try { handler(this, connected); } catch { }
            }
        }

        // ============================ Diagnostics ============================
        // Logs a HID inventory before connecting so the target VID/PID can be confirmed present.
        // Uses AppLog.Debug so turning on Debug log in Release builds actually records the inventory.
        private void LogEnvironmentAndHidInventory()
        {
            try
            {
                AppLog.Debug("tach HID diagnostics --------------------------------------");
                AppLog.Debug("  OS: " + Environment.OSVersion + " (64-bit process: " + Environment.Is64BitProcess + ")");

                Version hidVer = null;
                try { hidVer = typeof(HidDevice).Assembly.GetName().Version; } catch { }
                AppLog.Debug("  HidSharp version: " + (hidVer != null ? hidVer.ToString() : "(unknown)"));
                AppLog.Debug(string.Format("  Expected tachometer: VID 0x{0:X4} / PID 0x{1:X4}", VendorId, ProductId));

                int count = 0;
                bool targetFound = false;
                foreach (HidDevice d in DeviceList.Local.GetHidDevices())
                {
                    count++;
                    int vid = 0, pid = 0;
                    try { vid = d.VendorID; pid = d.ProductID; } catch { }
                    string product = SafeHid(delegate { return d.GetProductName(); });
                    bool isTarget = vid == VendorId && pid == ProductId;
                    targetFound |= isTarget;
                    AppLog.Debug(string.Format("  HID[{0}] VID=0x{1:X4} PID=0x{2:X4} product='{3}'{4}",
                        count, vid, pid, product, isTarget ? "   <-- TARGET" : ""));
                }
                AppLog.Debug("  HID devices found: " + count + ". Expected VID/PID present: " + targetFound + ".");
                AppLog.Debug("----------------------------------------------------------------");
            }
            catch (Exception ex)
            {
                AppLog.Debug("tach HID diagnostics enumeration failed: " + ex.Message);
            }
        }

        // Logs the first raw input report so the significant-byte offset can be verified on real hardware.
        private void LogFirstReport(byte[] buffer, int count)
        {
            try
            {
                int show = Math.Min(count, 12);
                string hex = string.Join(" ", buffer.Take(show).Select(b => b.ToString("x2")));
                AppLog.Debug(string.Format("tach first report ({0} bytes): {1}{2} (significant byte index {3} = 0x{4:x2})",
                    count, hex, count > show ? " ..." : "", SignificantByteIndex, buffer[Math.Min(SignificantByteIndex, count - 1)]));
            }
            catch { }
        }

        private static string SafeHid(Func<string> read)
        {
            try { string s = read(); return (s ?? string.Empty).Trim(); }
            catch { return ""; }
        }

        private static double RoundI(double number, double roundingInterval)
        {
            return (double)((decimal)roundingInterval *
                Math.Round((decimal)number / (decimal)roundingInterval, MidpointRounding.AwayFromZero));
        }

        private static string Reverse(string s)
        {
            char[] c = s.ToCharArray();
            Array.Reverse(c);
            return new string(c);
        }
    }
}
