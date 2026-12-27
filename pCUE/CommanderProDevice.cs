using System;
using System.Linq;
using System.Threading;

namespace pCUE
{
    /// <summary>
    /// Thrown by <see cref="CommanderProDevice.Connect"/>. <see cref="DeviceFound"/> separates
    /// "a USB device answered but it is not a Commander PRO" from "nothing usable there", so the
    /// UI can show the same two outcomes it always has.
    /// </summary>
    public sealed class CommanderProOpenException : Exception
    {
        public bool DeviceFound { get; }
        public CommanderProOpenException(string message, bool deviceFound) : base(message)
        {
            DeviceFound = deviceFound;
        }
    }

    /// <summary>
    /// Owns the single USB-HID session to the Corsair Commander PRO: connect/disconnect, the
    /// serialized read/write primitives, and the device's response status byte.
    ///
    /// Extracted from MainWindow.xaml.cs so the protocol is testable without WPF. Behavior is
    /// preserved from the code that lived there, with one deliberate upgrade: every WRITE now
    /// checks the reply's status byte (0x00 OK / 0x01 error) and returns false when the device
    /// rejected the command. pCUE historically discarded that byte, so an unsupported command -
    /// e.g. a fixed-RPM target on a 3-pin/DC channel - looked exactly like success.
    ///
    /// Threading: every device transaction takes <see cref="_ioLock"/>, so the background poll
    /// loop, UI-thread commands and remote-API worker threads can never overlap on the stream.
    /// A null <see cref="_stream"/> makes any in-flight call bail out; closing the stream
    /// interrupts a blocking transfer (timeouts are set at open).
    /// </summary>
    public sealed class CommanderProDevice : IPwmAcquisitionHardware, IDisposable
    {
        public const int FanChannels = 6;
        private const int VendorId = 0x1b1c;   // Corsair
        private const int ProductId = 0x0c10;  // Commander PRO

        private readonly HidSharp.HidDeviceLoader _loader = new HidSharp.HidDeviceLoader();
        private readonly object _ioLock = new object();
        private readonly byte[] _out = new byte[CorsairLightingProtocolConstants.COMMAND_SIZE];
        private readonly byte[] _in = new byte[CorsairLightingProtocolConstants.RESPONSE_SIZE];

        private HidSharp.HidDevice _device;
        private HidSharp.HidStream _stream;
        private object _acquisitionOwner;
        private volatile bool _isConnected;
        private string _acquisitionSampleSession = Guid.NewGuid().ToString("D");
        private readonly long[] _acquisitionSampleSequences = new long[FanChannels];

        // Duty pCUE last commanded per channel this session, -1 when none. The RPM hold starts
        // from this rather than a fixed kick percentage. It is only updated on a write the device
        // ACCEPTED, so it always reflects what the hardware is actually doing.
        private readonly int[] _lastCommandedDuty = new int[FanChannels] { -1, -1, -1, -1, -1, -1 };

        public bool IsConnected { get { return _isConnected; } private set { _isConnected = value; } }
        public string FirmwareVersion { get; private set; } = "";

        public int LastCommandedDuty(int channel)
        {
            return (channel >= 0 && channel < FanChannels) ? Volatile.Read(ref _lastCommandedDuty[channel]) : -1;
        }

        // ---------------------------------------------------------------- connection

        /// <summary>
        /// Opens the device, reads its firmware version and leaves the session ready.
        /// Throws InvalidOperationException with an operator-readable reason on failure.
        /// </summary>
        public void Connect()
        {
            lock (_ioLock)
            {
                if (_acquisitionOwner != null) throw new InvalidOperationException("Commander is owned by an acoustic acquisition.");
                if (IsConnected) return;

                HidSharp.HidDevice device;
                try { device = _loader.GetDevices(VendorId, ProductId, null, null).First(); }
                catch (Exception)
                {
                    throw new CommanderProOpenException("Cannot open Commander Pro! Is it connected?", false);
                }

                string product;
                HidSharp.HidStream stream;
                try
                {
                    product = device.GetProductName();
                    if (product != "Commander PRO")
                        throw new CommanderProOpenException("Cannot open Commander Pro!", true);
                    if (!device.TryOpen(out stream))
                        throw new CommanderProOpenException("Cannot open Commander Pro! It may be in use by another app.", true);
                }
                catch (CommanderProOpenException) { throw; }
                catch (Exception ex)
                {
                    throw new CommanderProOpenException("Cannot open Commander Pro! Is it connected? (" + ex.Message + ")", false);
                }

                // Bound any blocking HID transfer so a stalled device cannot hang the poll loop
                // (or a UI command waiting on the lock) indefinitely.
                stream.ReadTimeout = 1000;
                stream.WriteTimeout = 1000;

                _device = device;
                _stream = stream;
                _acquisitionSampleSession = Guid.NewGuid().ToString("D");
                Array.Clear(_acquisitionSampleSequences, 0, _acquisitionSampleSequences.Length);
                IsConnected = true;

                FirmwareVersion = ReadFirmwareVersionNoLock();
            }
        }

        /// <summary>Closes the session. Idempotent and safe from any thread.</summary>
        public void Disconnect()
        {
            HidSharp.HidStream local;
            lock (_ioLock)
            {
                if (_acquisitionOwner != null) throw new InvalidOperationException("Release acoustic acquisition before disconnecting the Commander.");
                IsConnected = false;
                local = _stream;
                _stream = null;
                _acquisitionSampleSession = Guid.NewGuid().ToString("D");
                Array.Clear(_acquisitionSampleSequences, 0, _acquisitionSampleSequences.Length);
                for (int i = 0; i < FanChannels; i++) Volatile.Write(ref _lastCommandedDuty[i], -1);
                FirmwareVersion = "";
                _device = null;
            }
            if (local == null) return;
            try { local.Close(); } catch (Exception ex) { AppLog.Warn("HID stream close failed: " + ex.Message); }
            try { local.Dispose(); } catch { }
        }

        public void Dispose() { try { Disconnect(); } catch { } }

        // ---------------------------------------------------------------- reads

        /// <summary>Which channels are populated, as the device's six detection digits ("011000").</summary>
        public string ReadFanMask()
        {
            lock (_ioLock)
            {
                if (_stream == null) return "000000";

                try
                {
                    ClearOut(); Array.Clear(_in, 0, _in.Length);
                    _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_MASK;
                    _stream.Write(_out);
                    int read = _stream.Read(_in);
                    if (read < 8 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK) return "000000";

                    string fan_mask = "";
                    for (int k = 2; k < 8; k++) fan_mask += _in[k].ToString();
                    return (fan_mask.Length == 6) ? fan_mask : "000000";
                }
                catch { return "000000"; }
            }
        }

        /// <summary>The channel's tachometer reading in RPM (0 when unpopulated or unreadable).</summary>
        public int ReadFanRpm(int channel)
        {
            lock (_ioLock)
            {
                if (_stream == null || channel < 0 || channel >= FanChannels) return 0;

                try
                {
                    ClearOut(); Array.Clear(_in, 0, _in.Length);
                    _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_SPEED;
                    _out[2] = (byte)channel;
                    _stream.Write(_out);
                    int read = _stream.Read(_in);
                    if (read < 4 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK) return 0;

                    return (_in[2] << 8) + _in[3];
                }
                catch { return 0; }
            }
        }

        /// <summary>
        /// The duty percent the device is currently applying to the channel.
        /// Returns 0 when the read fails - callers must treat 0 as "unknown", not "stopped".
        /// Prefer <see cref="TryReadFanPower"/> when you need to tell "off" apart from "unknown".
        /// </summary>
        public int ReadFanPower(int channel)
        {
            int? v = TryReadFanPower(channel);
            return v ?? 0;
        }

        /// <summary>
        /// Validated duty read: null means the read failed (transport, short reply or
        /// device status != OK). 0 is a genuine "off" reading, distinct from failure.
        /// </summary>
        public int? TryReadFanPower(int channel)
        {
            lock (_ioLock)
            {
                if (_stream == null || channel < 0 || channel >= FanChannels) return null;

                try
                {
                    ClearOut(); Array.Clear(_in, 0, _in.Length);
                    _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_POWER;
                    _out[2] = (byte)channel;
                    _stream.Write(_out);
                    int read = _stream.Read(_in);
                    if (read < 3 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK) return null;

                    // Payload data starts at _in[2], same convention as READ_FAN_SPEED's
                    // _in[2]<<8|_in[3]. Verified against ground truth on the bench (2026-08-08):
                    // a fan left at 33% reported 33 after an app restart.
                    return _in[2] <= 100 ? (int?)_in[2] : null;
                }
                catch { return null; }
            }
        }

        /// <summary>Firmware "major.minor.patch", or "" before connect / on failure.</summary>
        private string ReadFirmwareVersionNoLock()
        {
            try
            {
                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.READ_FIRMWARE_VERSION;
                _stream.Write(_out);
                int read = _stream.Read(_in);
                if (read < 5 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK) return "";
                return _in[2] + "." + _in[3] + "." + _in[4];
            }
            catch (Exception ex)
            {
                AppLog.Warn("Firmware version read failed: " + ex.Message);
                return "";
            }
        }

        // ---------------------------------------------------------------- writes
        // Every write returns false when the DEVICE rejected the command (status byte 0x01).
        // A false means "the hardware said no" - not a transport error, which throws instead.

        public bool WriteFanPower(int channel, int percent)
        {
            lock (_ioLock)
            {
                if (_acquisitionOwner != null) return false;
                return WriteFanPowerNoLock(channel, percent);
            }
        }

        private bool WriteFanPowerNoLock(int channel, int percent)
        {
                if (channel < 0 || channel >= FanChannels || percent < 0 || percent > 100) return false;
                if (_stream == null) return false;

                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.WRITE_FAN_POWER;
                _out[2] = (byte)channel;
                _out[3] = (byte)percent;
                _stream.Write(_out);
                int read = _stream.Read(_in);

                bool ok = LogExchange("WRITE_FAN_POWER fan=" + (channel + 1) + " duty=" + percent + "%", 4, read);
                if (ok) Volatile.Write(ref _lastCommandedDuty[channel], percent);
                return ok;
        }

        public bool WriteFanSpeed(int channel, int rpm)
        {
            lock (_ioLock)
            {
                if (_acquisitionOwner != null) return false;
                if (_stream == null) return false;
                if (channel < 0 || channel >= FanChannels) return false;
                if (rpm < 0 || rpm > 0xFFFF) return false;

                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.WRITE_FAN_SPEED;
                _out[2] = (byte)channel;
                _out[3] = (byte)(rpm >> 8);   // big endian, per the protocol
                _out[4] = (byte)(rpm & 0xff);
                _stream.Write(_out);
                int read = _stream.Read(_in);

                bool ok = LogExchange("WRITE_FAN_SPEED fan=" + (channel + 1) + " rpm=" + rpm, 5, read);
                if (ok) Volatile.Write(ref _lastCommandedDuty[channel], -1); // Duty now belongs to the Commander firmware.
                return ok;
            }
        }

        public bool WriteFanDetectionType(int channel, FanDetectionType type)
        {
            lock (_ioLock)
            {
                if (_acquisitionOwner != null) return false;
                if (_stream == null) return false;
                if (channel < 0 || channel >= FanChannels) return false;

                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.WRITE_FAN_DETECTION_TYPE;
                _out[2] = 0x02;   // per-protocol prefix: 0x28 = [0x02, fan, mode]
                _out[3] = (byte)channel;
                _out[4] = (byte)type;
                _stream.Write(_out);
                int read = _stream.Read(_in);

                return LogExchange("WRITE_FAN_DETECTION_TYPE fan=" + (channel + 1) +
                                   " mode=" + (int)type, 5, read);
            }
        }

        // ---------------------------------------------------------------- internals

        public bool TryAcquireAcquisition(object owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            lock (_ioLock)
            {
                if (!IsConnected || _stream == null || (_acquisitionOwner != null && !ReferenceEquals(_acquisitionOwner, owner))) return false;
                _acquisitionOwner = owner; return true;
            }
        }
        public void ReleaseAcquisition(object owner)
        {
            lock (_ioLock) { if (ReferenceEquals(_acquisitionOwner, owner)) _acquisitionOwner = null; }
        }
        /// <summary>
        /// Acquisition-gated duty write. <paramref name="writeAllowed"/> runs while
        /// <see cref="_ioLock"/> is held, so it MUST NOT block, wait on the worker queue,
        /// or take another lock - it is a synchronous freshness/ownership snapshot only.
        /// </summary>
        public bool WriteAcquisitionPower(object owner, int channel, int duty, string expectedDriveMode, Func<bool> writeAllowed)
        {
            lock (_ioLock)
            {
                if (!ReferenceEquals(_acquisitionOwner, owner) || owner == null) return false;
                // Serialize mode verification and the write; ordinary mode changes are fenced by ownership.
                // Zero cleanup must remain possible after mode loss or lease expiry.
                if (duty != 0 && (expectedDriveMode == null || ReadAcquisitionDriveMode(channel) != expectedDriveMode ||
                    writeAllowed == null || !writeAllowed())) return false;
                return WriteFanPowerNoLock(channel, duty);
            }
        }
        // A protected fixed-RPM command uses the Commander's own closed-loop PWM control.
        // A missing or malformed acknowledgement is never treated as acceptance here.
        public bool WriteAcquisitionRpm(object owner, int channel, int rpm, Func<bool> writeAllowed)
        {
            lock (_ioLock)
            {
                if (owner == null || !ReferenceEquals(_acquisitionOwner, owner) || _stream == null ||
                    channel < 0 || channel >= FanChannels || rpm <= 0 || rpm > 0xFFFF ||
                    writeAllowed == null || !writeAllowed() || ReadAcquisitionDriveMode(channel) != "pwm" ||
                    !writeAllowed()) return false;
                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.WRITE_FAN_SPEED;
                _out[2] = (byte)channel;
                _out[3] = (byte)(rpm >> 8);
                _out[4] = (byte)(rpm & 0xff);
                _stream.Write(_out);
                int read = _stream.Read(_in);
                if (read < 2 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK) return false;
                Volatile.Write(ref _lastCommandedDuty[channel], -1); // Duty now belongs to the Commander firmware.
                return true;
            }
        }
        public int? ReadAcquisitionPower(int channel)
        {
            lock (_ioLock)
            {
                if (_stream == null || channel < 0 || channel >= FanChannels) return null;
                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_POWER; _out[2] = (byte)channel;
                _stream.Write(_out);
                int read = _stream.Read(_in);
                if (read < 3 || _in[1] != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK || _in[2] > 100) return null;
                return _in[2];
            }
        }

        public string ReadAcquisitionDriveMode(int channel)
        {
            lock (_ioLock)
            {
                if (_stream == null || channel < 0 || channel >= FanChannels) return null;
                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_MASK;
                _stream.Write(_out);
                int read = _stream.Read(_in);
                return CommanderAcquisitionFrames.ReadDriveMode(_in, read, channel);
            }
        }

        public AcquisitionRpm ReadAcquisitionRpm(int channel)
        {
            lock (_ioLock)
            {
                var sample = new AcquisitionRpm { source = "commander-internal", batteryLow = null,
                    sampleSessionId = _acquisitionSampleSession + ":" + channel,
                    sampleSequence = channel >= 0 && channel < FanChannels ? _acquisitionSampleSequences[channel] : 0 };
                if (_stream == null || channel < 0 || channel >= FanChannels) return sample;
                ClearOut(); Array.Clear(_in, 0, _in.Length);
                _out[1] = (byte)CorsairLightingProtocolConstants.READ_FAN_SPEED;
                _out[2] = (byte)channel;
                _stream.Write(_out);
                int read = _stream.Read(_in);
                int rpm;
                if (!CommanderAcquisitionFrames.TryReadRpm(_in, read, out rpm)) return sample;
                sample.value = rpm;
                sample.sampleSequence = ++_acquisitionSampleSequences[channel];
                sample.sampleUtc = DateTime.UtcNow.ToString("O");
                sample.sampleAgeMs = 0;
                return sample;
            }
        }

        private void ClearOut()
        {
            Array.Clear(_out, 0, _out.Length);
        }

        /// <summary>
        /// Traces an HID command and the device's reply, and reports the status byte. Returns
        /// true when the device accepted the command (0x00). The Commander answers every write
        /// with 0x00 OK / 0x01 error; pCUE discarded that byte for years, which made a rejected
        /// command look identical to a successful one.
        /// </summary>
        private bool LogExchange(string what, int outBytes, int inBytes)
        {
            if (inBytes < 2)
            {
                AppLog.Warn(what + "  ->  " + AppLog.Hex(_out, outBytes) +
                            "  <-  " + AppLog.Hex(_in, Math.Max(0, inBytes)) +
                            "  [SHORT/MISSING REPLY " + inBytes + "B]");
                return false;
            }

            // _in[0] is the HID REPORT ID, not the status. HidSharp carries the report id in byte 0
            // of both directions - which is exactly why every command here is written to _out[1] -
            // so the device's payload starts at _in[1], and the status byte is the first byte of
            // that payload. The reads corroborate it: they all take their first DATA byte from
            // _in[2], one past the status. (liquidctl, working from a buffer with no report id,
            // reads fan RPM at res[1:3] with res[0] as the status; every index here is one higher.)
            //
            // Reading _in[0] compared the report id - always 0x00, always equal to
            // PROTOCOL_RESPONSE_OK - so the check could never fail and every write was reported as
            // accepted no matter what the Commander said.
            byte status = _in[1];

            // Only an explicit 0x01 is a refusal. Anything else unexpected means the framing is not
            // what is assumed here, and announcing "rejected" at a fan that is running perfectly
            // would be worse than missing a rejection - it is logged loudly and treated as OK, so a
            // wrong assumption degrades to the old behaviour instead of breaking every write.
            bool rejected = status == CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_ERROR;
            bool unexpected = !rejected && status != CorsairLightingProtocolConstants.PROTOCOL_RESPONSE_OK;
            bool ok = !rejected;

            string verdict;
            if (rejected) verdict = "  [DEVICE REJECTED 0x" + status.ToString("x2") + "]";
            else if (unexpected) verdict = "  [UNEXPECTED STATUS 0x" + status.ToString("x2") + " - treated as OK]";
            else verdict = "  [OK]";

            string text = what
                        + "  ->  " + AppLog.Hex(_out, outBytes)
                        + "  <-  " + AppLog.Hex(_in, Math.Min(6, inBytes))
                        + verdict;
            if (ok && !unexpected) AppLog.Debug(text); else AppLog.Warn(text);
            return ok;
        }
    }
}
