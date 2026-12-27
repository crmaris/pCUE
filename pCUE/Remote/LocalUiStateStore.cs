namespace pCUE
{
    /// <summary>
    /// Captures the local MainWindow UI selections before switching the window to Remote mode,
    /// so returning to "This PC" restores every local control cleanly without carrying remote state.
    /// </summary>
    internal sealed class LocalUiSnapshot
    {
        public readonly int[] Modes = new int[6];
        public readonly uint[] Setpoints = new uint[6];
        public bool Sync;
        public bool Average;
        public bool AutoStart;
        public bool AutoConnect;
        public bool TachoAdjust;
        public bool CommanderConnected;
        public bool CpuMonitoring;
        public bool TachConnected;
        public bool RemoteEnabled;
        public string CommanderFirmware = "";
        public string HoldDisplay = "";
        public int TachAssignment;
        public bool Saved;
    }
}
