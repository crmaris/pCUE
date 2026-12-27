using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;

namespace pCUE
{
    public struct CpuReading
    {
        public double Temperature { get; }
        public double Clock { get; }
        public double Load { get; }

        public CpuReading(double temperature, double clock, double load)
        {
            Temperature = temperature;
            Clock = clock;
            Load = load;
        }
    }

    /// <summary>
    /// Owns the single process-wide LibreHardwareMonitor <see cref="Computer"/> instance and polls
    /// CPU temperature, nominal core clock and total load off the UI thread. Shared with
    /// <see cref="CoolingControllersWindow"/> so motherboard IControl never opens a second LHM
    /// instance that could close the process-global Ring0 driver underneath CPU monitoring.
    /// </summary>
    public sealed class CpuMonitorService : IDisposable
    {
        private sealed class UpdateVisitor : IVisitor
        {
            public void VisitComputer(IComputer computer) { computer.Traverse(this); }
            public void VisitHardware(IHardware hardware)
            {
                hardware.Update();
                foreach (IHardware sub in hardware.SubHardware) sub.Accept(this);
            }
            public void VisitSensor(ISensor sensor) { }
            public void VisitParameter(IParameter parameter) { }
        }

        private readonly Computer _computer;
        private readonly UpdateVisitor _visitor = new UpdateVisitor();
        private readonly object _latestLock = new object();
        private CpuReading _latest;
        private int _pollRunning;
        private int _disposed;

        public CpuMonitorService()
        {
            _computer = new Computer { IsCpuEnabled = true };
            try { _computer.Open(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: LibreHardwareMonitor open failed: " + ex.Message); }
        }

        /// <summary>Shared LHM host reused by <see cref="CoolingControllersWindow"/> for motherboard controls.</summary>
        public Computer Computer { get { return _computer; } }

        public CpuReading Latest
        {
            get { lock (_latestLock) return _latest; }
        }

        /// <summary>
        /// Triggers a single non-overlapping background CPU sensor sweep. Returns false if a sweep
        /// is already in flight or the service has been disposed.
        /// </summary>
        public bool TryPollAsync(Action<CpuReading> onSample)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (Interlocked.CompareExchange(ref _pollRunning, 1, 0) != 0) return false;

            Task.Run(() =>
            {
                try
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    CpuReading reading = ReadOnce();
                    lock (_latestLock) _latest = reading;
                    onSample?.Invoke(reading);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("pCUE: CPU sensor read failed: " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _pollRunning, 0);
                }
            });
            return true;
        }

        private CpuReading ReadOnce()
        {
            _computer.Accept(_visitor);

            double tempSum = 0; int tempCount = 0;
            double clockSum = 0; int clockCount = 0;
            double? coreAvgClk = null;
            double? coreAvgTemp = null;
            double? packageTemp = null;
            double? totalLoad = null;

            foreach (IHardware hw in _computer.Hardware)
            {
                if (hw.HardwareType != HardwareType.Cpu) continue;

                foreach (ISensor s in hw.Sensors)
                {
                    if (!s.Value.HasValue) continue;
                    double v = s.Value.Value;

                    switch (s.SensorType)
                    {
                        case SensorType.Temperature:
                            if (s.Name == "Core Average") coreAvgTemp = v;
                            else if (s.Name == "CPU Package" || s.Name == "Core (Tctl/Tdie)") packageTemp = v;
                            else if (s.Name.StartsWith("CPU Core #") || s.Name.StartsWith("Core #"))
                            { tempSum += v; tempCount++; }
                            break;

                        case SensorType.Clock:
                            // Prefer the chip's package-level "Cores (Average)"; exclude
                            // "Core #N (Effective)" which reads low at partial load.
                            if (s.Name == "Cores (Average)")
                                coreAvgClk = v;
                            else if ((s.Name.StartsWith("CPU Core #") || s.Name.StartsWith("Core #"))
                                && !s.Name.Contains("Effective"))
                            { clockSum += v; clockCount++; }
                            break;

                        case SensorType.Load:
                            if (s.Name == "CPU Total") totalLoad = v;
                            break;
                    }
                }
            }

            double temperature = coreAvgTemp ?? packageTemp ?? (tempCount > 0 ? tempSum / tempCount : 0.0);
            double clock = coreAvgClk ?? (clockCount > 0 ? clockSum / clockCount : 0.0);
            double load = totalLoad ?? 0.0;
            return new CpuReading(temperature, clock, load);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _computer.Close(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: LibreHardwareMonitor close failed: " + ex.Message); }
        }
    }
}
