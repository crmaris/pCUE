using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;

namespace pCUE
{
    internal interface IRpmLoggerPort : IDisposable
    {
        void Write(string command);
        /// <summary>Complete lines received so far; returns after a short read timeout when none arrive.</summary>
        IEnumerable<string> ReadLines();
        /// <summary>Drops everything received so far, including a partly assembled line.</summary>
        void DiscardPending();
    }

    /// <summary>
    /// The board's CDC serial port. Always 115200 baud: opening it at 1200 baud reboots the XIAO into
    /// its UF2 loader, so the rate is a constant rather than a setting. Ported from Faganas 12VO's
    /// FanSpeedBoardSerialPort.
    /// </summary>
    internal sealed class RpmLoggerSerialPort : IRpmLoggerPort
    {
        private const int BaudRate = 115200;
        private const int MaxLineLength = 1024;
        private readonly SerialPort port;
        private readonly byte[] bytes = new byte[512];
        private readonly StringBuilder line = new StringBuilder();
        private bool discarding;

        internal RpmLoggerSerialPort(RpmLoggerDevice device, CancellationToken stopping)
        {
            VerifyAssignment(device);
            stopping.ThrowIfCancellationRequested();
            port = new SerialPort(device.Port, BaudRate, Parity.None, 8, StopBits.One)
            {
                DtrEnable = true,
                Encoding = Encoding.ASCII,
                NewLine = "\n",
                ReadTimeout = 100,
                WriteTimeout = 300
            };
            try
            {
                port.Open();
                // A USB re-enumeration can hand the COM name to another device between the scan and
                // the open, so check again before anything is written.
                VerifyAssignment(device);
            }
            catch
            {
                port.Dispose();
                throw;
            }
        }

        private static void VerifyAssignment(RpmLoggerDevice device)
        {
            if (!RpmLoggerDiscovery.Scan().Devices.Any(current =>
                current.Port == device.Port &&
                string.Equals(current.PnpId, device.PnpId, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The optical tachometer is no longer assigned to " + device.Port + ".");
        }

        public void Write(string command) => port.WriteLine(command);

        public IEnumerable<string> ReadLines()
        {
            int count;
            try { count = port.Read(bytes, 0, bytes.Length); }
            catch (TimeoutException) { yield break; }

            for (int index = 0; index < count; index++)
            {
                byte value = bytes[index];
                if (value == '\r' || value == '\n')
                {
                    string complete = !discarding && line.Length > 0 ? line.ToString() : null;
                    line.Clear();
                    discarding = false;
                    if (complete != null) yield return complete;
                }
                else if (value < 32 || value > 126 || line.Length >= MaxLineLength)
                {
                    discarding = true;
                }
                else if (!discarding)
                {
                    line.Append((char)value);
                }
            }
        }

        public void DiscardPending()
        {
            port.DiscardInBuffer();
            line.Clear();
            discarding = false;
            // The next bytes may finish a line that started before the discard. That tail cannot parse
            // (its first field is not R, ID or CFG), so it is left to the parser: dropping up to the next
            // line end would also lose a whole report whenever the discard fell exactly between lines.
        }

        public void Dispose() => port.Dispose();
    }
}
