using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace pCUE
{
    internal sealed class RpmLoggerDevice
    {
        internal readonly string Port;
        internal readonly string PnpId;

        internal RpmLoggerDevice(string port, string pnpId)
        {
            Port = port;
            PnpId = pnpId;
        }
    }

    /// <summary>
    /// Finds RPM Logger boards by their USB identity alone - never by probing COM ports. A bench PC
    /// has instruments on serial ports too, and writing to one of them is not harmless, so a port is a
    /// candidate only when Windows reports it on VID 2886 with one of the XIAO RP2350 PIDs.
    /// Ported from Faganas 12VO's FanSpeedBoardDiscovery.
    /// </summary>
    internal sealed class RpmLoggerDiscovery
    {
        private static readonly Regex UsbId = new Regex(
            @"\AUSB\\VID_2886&PID_(?:0058|0158|4058|4158|8058|8158|C058|C158)(?:&MI_[0-9A-F]{2})?\\[^\\]+\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex PortSuffix = new Regex(
            @"\((COM[1-9][0-9]*)\)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly Dictionary<string, RpmLoggerDevice> devices =
            new Dictionary<string, RpmLoggerDevice>(StringComparer.OrdinalIgnoreCase);

        internal RpmLoggerDiscovery(IEnumerable<(string PnpId, string Name)> inventory)
        {
            foreach (var item in inventory)
            {
                Match match = PortSuffix.Match(item.Name ?? "");
                if (!match.Success) continue;

                string port = match.Groups[1].Value.ToUpperInvariant();
                bool isBoard = UsbId.IsMatch(item.PnpId ?? "");
                // A COM name claimed by two devices is ambiguous, so it is never opened.
                devices[port] = isBoard && !devices.ContainsKey(port)
                    ? new RpmLoggerDevice(port, item.PnpId) : null;
            }
        }

        internal IList<RpmLoggerDevice> Devices => devices.Values.Where(device => device != null).ToList();

        internal static RpmLoggerDiscovery Scan()
        {
            var inventory = new List<(string, string)>();
            using (var searcher = new ManagementObjectSearcher("root\\CIMV2",
                "SELECT PNPDeviceID, Name FROM Win32_PnPEntity WHERE PNPClass = 'Ports' AND Present = TRUE"))
            {
                searcher.Options.Timeout = TimeSpan.FromSeconds(2);
                using (var results = searcher.Get())
                    foreach (ManagementObject item in results)
                        using (item) inventory.Add((item["PNPDeviceID"] as string, item["Name"] as string));
            }
            return new RpmLoggerDiscovery(inventory);
        }

        internal static bool IsDiscoveryFailure(Exception ex) =>
            ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException ||
            ex is IOException || ex is System.Security.SecurityException;
    }
}
