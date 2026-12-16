using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace pCUE
{
    // Line protocol of the RPM Logger (Seeed XIAO RP2350 optical tachometer, firmware 1.3.x).
    // The specification is the "Serial protocol" section of E:\All projects\RPM Logger\README.md;
    // this parser is ported from Faganas 12VO's FanSpeedBoardProtocol, without its PMBus readings,
    // which pCUE does not use (P lines are ignored).

    internal abstract class RpmLoggerFrame { }

    internal sealed class RpmLoggerIdentity : RpmLoggerFrame
    {
        internal readonly int Station;
        internal readonly string UniqueId;
        internal readonly string Firmware;

        internal RpmLoggerIdentity(int station, string uniqueId, string firmware)
        {
            Station = station;
            UniqueId = uniqueId;
            Firmware = firmware;
        }
    }

    internal sealed class RpmLoggerConfig : RpmLoggerFrame
    {
        internal readonly int IntervalMs;
        internal readonly bool PmbusEnabled;
        internal readonly int? PulsesPerRevolution;

        internal RpmLoggerConfig(int intervalMs, bool pmbusEnabled, int? pulsesPerRevolution)
        {
            IntervalMs = intervalMs;
            PmbusEnabled = pmbusEnabled;
            PulsesPerRevolution = pulsesPerRevolution;
        }
    }

    internal sealed class RpmLoggerReading : RpmLoggerFrame
    {
        internal readonly int Station;
        internal readonly uint Sequence;
        internal readonly uint UptimeMs;
        internal readonly long ReceivedAt;
        internal readonly DateTime ReceivedUtc;
        /// <summary>Null unless the board measured a value: OK, or STOP (a genuinely stopped fan, 0).</summary>
        internal readonly double? Rpm;
        internal readonly string Status;

        internal RpmLoggerReading(int station, uint sequence, uint uptimeMs, long receivedAt, DateTime receivedUtc,
            double? rpm, string status)
        {
            Station = station;
            Sequence = sequence;
            UptimeMs = uptimeMs;
            ReceivedAt = receivedAt;
            ReceivedUtc = receivedUtc;
            Rpm = rpm;
            Status = status;
        }
    }

    internal static class RpmLoggerProtocol
    {
        internal const string IdentityQuery = "ID?";
        internal const string ConfigQuery = "CFG?";

        /// <summary>The frame a line carries, or null for comments, P lines and anything malformed.</summary>
        internal static RpmLoggerFrame Parse(string text, long receivedAt, DateTime receivedUtc)
        {
            if (string.IsNullOrEmpty(text)) return null;
            text = text.TrimEnd('\r', '\n');
            if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0) return null;
            string[] fields = text.Split(',');
            if (fields[0] == "CFG") return ParseConfig(fields);
            if (fields.Length < 4 || !int.TryParse(fields[1], NumberStyles.None,
                CultureInfo.InvariantCulture, out int station) || station > 254)
                return null;

            if (fields[0] == "ID")
                return fields.Length == 5 && fields.Skip(2).All(field => !string.IsNullOrWhiteSpace(field))
                    ? new RpmLoggerIdentity(station, fields[2], fields[3]) : null;

            if (fields[0] != "R" || fields.Length != 9 || string.IsNullOrWhiteSpace(fields[5]) ||
                !TryUInt(fields[2], out uint sequence) || !TryUInt(fields[3], out uint uptime) ||
                !TryUInt(fields[6], out _) || !TryUInt(fields[7], out _) || !TryUInt(fields[8], out _) ||
                !TryRpm(fields[4], out double? rpm))
                return null;

            // The status and the value must agree, or the line is corrupt: OK always measures a turning
            // fan, STOP is the only status that may carry a zero, and every other status has no value.
            // An "OK,0.0" would otherwise pass for a proven stop and could admit an acquisition lease.
            string status = fields[5];
            bool consistent = status == "OK" ? rpm > 0 : status == "STOP" ? rpm == 0 : !rpm.HasValue;
            return consistent ? new RpmLoggerReading(station, sequence, uptime, receivedAt, receivedUtc, rpm, status) : null;
        }

        private static RpmLoggerConfig ParseConfig(string[] fields)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string field in fields.Skip(1))
            {
                int separator = field.IndexOf('=');
                if (separator <= 0) return null;
                string key = field.Substring(0, separator);
                if (values.ContainsKey(key)) return null;
                values.Add(key, field.Substring(separator + 1));
            }

            if (!values.TryGetValue("rate_ms", out string rate) ||
                !int.TryParse(rate, NumberStyles.None, CultureInfo.InvariantCulture, out int interval) ||
                interval < 100 || interval > 10000 ||
                !values.TryGetValue("pmbus", out string pmbus) || (pmbus != "0" && pmbus != "1"))
                return null;

            // Display only, so an absent or odd value is shown as unknown rather than refusing the board.
            int? ppr = values.TryGetValue("ppr", out string marks) &&
                int.TryParse(marks, NumberStyles.None, CultureInfo.InvariantCulture, out int count) &&
                count >= 1 && count <= 8 ? count : (int?)null;
            return new RpmLoggerConfig(interval, pmbus == "1", ppr);
        }

        private static bool TryUInt(string field, out uint value) =>
            uint.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value);

        // An empty field is a valid "no value"; anything else must be a plain finite number.
        private static bool TryRpm(string field, out double? value)
        {
            value = null;
            if (field.Length == 0) return true;
            if (!double.TryParse(field, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) ||
                double.IsNaN(number) || double.IsInfinity(number)) return false;
            value = number;
            return true;
        }
    }
}
