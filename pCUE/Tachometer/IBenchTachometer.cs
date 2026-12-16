using System;

namespace pCUE
{
    /// <summary>
    /// An external RPM meter that can feed one fan channel: the display override, the closed-loop
    /// RPM hold and the protected acquisition actor all read it through this contract, so they never
    /// need to know which physical meter is attached.
    ///
    /// Implementations must never report a missing reading as 0: <see cref="ReadRpm"/> returns null
    /// unless the meter has a fresh, trustworthy value, and 0 only for a genuinely stopped fan.
    /// </summary>
    public interface IBenchTachometer : IDisposable
    {
        string Name { get; }

        /// <summary>
        /// The <see cref="AcquisitionRpm.source"/> tag on every sample, e.g. "external-hid". The
        /// acquisition actor accepts only samples whose tag matches the meter in use, so one kind
        /// of meter can never pass for another.
        /// </summary>
        string FeedbackSource { get; }

        /// <summary>One line for the panel - identity and live status - or null when there is nothing to add.</summary>
        string Detail { get; }

        bool IsConnected { get; }

        /// <summary>
        /// True while the link is down but the meter is still waiting for the same device to come back.
        /// <see cref="Connect"/> then changes nothing - it must not pick a different device - and only
        /// <see cref="Disconnect"/> gives up on it.
        /// </summary>
        bool IsReconnecting { get; }

        bool BatteryLow { get; }

        /// <summary>True while this process holds the meter so no other application can read it.</summary>
        bool HasExclusiveOwnership { get; }

        event EventHandler<bool> ConnectionChanged;

        /// <summary>Attaches to the meter or throws with a message fit to show the operator.</summary>
        void Connect();
        void Disconnect();

        /// <summary>The latest fresh RPM, or null when there is no trustworthy reading.</summary>
        double? ReadRpm();

        AcquisitionRpm ReadAcquisitionSample();
    }
}
