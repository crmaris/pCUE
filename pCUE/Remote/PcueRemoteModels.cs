using System;
using System.Collections.Generic;
using System.Globalization;

namespace pCUE
{
    /// <summary>
    /// Stable, typed status contract shared by pCUE's built-in HTTP server and its in-app remote
    /// client. Property names intentionally match the existing lower-case JSON API so old CLI
    /// consumers keep working while newer pCUE clients can deserialize without dynamic objects.
    /// </summary>
    public sealed class PcueStatusSnapshot
    {
        public string app { get; set; }
        public int protocolVersion { get; set; }
        public string version { get; set; }
        public string machine { get; set; }
        public string updatedUtc { get; set; }
        public PcueCommanderStatus commander { get; set; }
        public PcueCpuStatus cpu { get; set; }
        public List<PcueFanStatus> fans { get; set; }
        public PcueTachometerStatus tachometer { get; set; }
        public PcueHoldStatus hold { get; set; }
        public PcueUiSettingsStatus settings { get; set; }
    }

    public sealed class PcueCommanderStatus
    {
        public bool connected { get; set; }
        public string firmware { get; set; }
    }

    public sealed class PcueMetricStatus
    {
        public double current { get; set; }
        public double min { get; set; }
        public double max { get; set; }
        public double average { get; set; }
    }

    public sealed class PcueCpuStatus
    {
        //These three strings are retained for compatibility with the existing CLI.
        public string temperature { get; set; }
        public string mhz { get; set; }
        public string load { get; set; }
        public bool monitoring { get; set; }
        public PcueMetricStatus temperatureStats { get; set; }
        public PcueMetricStatus mhzStats { get; set; }
        public PcueMetricStatus loadStats { get; set; }
    }

    public sealed class PcueFanStatus
    {
        public int fan { get; set; }
        public int rpm { get; set; }
        public string mode { get; set; }
        public int setpoint { get; set; }
        public double min { get; set; }
        public double max { get; set; }
        public double average { get; set; }
    }

    /// <summary>Values of <see cref="PcueTachometerStatus.source"/> and of POST /tach/source.</summary>
    public static class PcueTachSources
    {
        /// <summary>The handheld USB-HID meter (VID 1A86 / PID E008).</summary>
        public const string Hid = "ut372";
        /// <summary>The RPM Logger optical tachometer (Seeed XIAO RP2350, USB VID 2886).</summary>
        public const string Optical = "optical";
    }

    public sealed class PcueTachometerStatus
    {
        public bool connected { get; set; }
        /// <summary>The link is down and the meter is waiting for the same device to come back.</summary>
        public bool reconnecting { get; set; }
        public double? rpm { get; set; }
        public bool batteryLow { get; set; }
        public int? assignedFan { get; set; }
        /// <summary>The meter behind the panel; null from an older pCUE, which only had the HID meter.</summary>
        public string source { get; set; }
        /// <summary>Identity and live status of the meter, or null.</summary>
        public string detail { get; set; }
    }

    public sealed class PcueHoldStatus
    {
        public bool running { get; set; }
        public string status { get; set; }
        public string display { get; set; }
        public int? fan { get; set; }
        public int? duty { get; set; }
        public string dutySource { get; set; }
        public int target { get; set; }
        public bool tachoAdjust { get; set; }
    }

    public sealed class PcueUiSettingsStatus
    {
        public bool averageValues { get; set; }
        public bool autoStart { get; set; }
        public bool autoConnect { get; set; }
    }

    public sealed class PcueApiActionResponse
    {
        public bool ok { get; set; }
        public string error { get; set; }
        public PcueStatusSnapshot status { get; set; }
    }

    public sealed class PcueDiscoveryResult
    {
        public string app { get; set; }
        public int protocolVersion { get; set; }
        public string version { get; set; }
        public string host { get; set; }
        public string url { get; set; }
        public bool requiresToken { get; set; }
    }

    /// <summary>
    /// Shared staleness formatting for remote SSE telemetry on both Windows and Linux desktops.
    /// The server streams every 500 ms; once 3 s pass without a fresh snapshot, the status line
    /// surfaces the age so an operator never mistakes stalled readings for live data before the
    /// hard 15 s inactivity disconnect trips.
    /// </summary>
    public static class RemoteTelemetryFreshness
    {
        public const double StaleThresholdSeconds = 3.0;

        public static double? AgeSeconds(DateTime lastSnapshotUtc, DateTime nowUtc)
        {
            if (lastSnapshotUtc == DateTime.MinValue) return null;
            double age = (nowUtc - lastSnapshotUtc).TotalSeconds;
            return age < 0 ? 0 : age;
        }

        public static string FormatStaleSuffix(DateTime lastSnapshotUtc, DateTime nowUtc)
        {
            double? age = AgeSeconds(lastSnapshotUtc, nowUtc);
            if (!age.HasValue || age.Value < StaleThresholdSeconds) return null;
            int seconds = (int)Math.Floor(age.Value);
            return " · stale (" + seconds.ToString(CultureInfo.InvariantCulture) + "s ago)";
        }
    }
}
