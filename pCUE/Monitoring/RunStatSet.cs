using System;

namespace pCUE
{
    /// <summary>One series' running min/max/average over its positive finite samples.</summary>
    public sealed class RunStat
    {
        private double _sum;
        private long _count;
        private double? _min;
        private double? _max;

        public double? Min { get { return _min; } }
        public double? Max { get { return _max; } }
        public double Average { get { return _count > 0 ? _sum / _count : 0.0; } }

        public void Add(double value)
        {
            if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value)) return;
            _sum += value;
            _count++;
            if (_min == null || value < _min.Value) _min = value;
            if (_max == null || value > _max.Value) _max = value;
        }

        public void Reset()
        {
            _sum = 0; _count = 0; _min = null; _max = null;
        }
    }

    /// <summary>
    /// Thread-safe bank of running Min/Max/Avg series with a shared rollover counter: after
    /// <see cref="RolloverSamples"/> counted positive samples (~27.8 h at 500 ms cadence),
    /// every series resets so unbounded runs never overflow or lose responsiveness.
    /// </summary>
    public sealed class RunStatSet
    {
        public const int DefaultRolloverSamples = 100000;
        private readonly int _rolloverSamples;
        private readonly object _gate = new object();
        private readonly RunStat[] _items;
        private int _counted;

        public RunStatSet(int seriesCount, int rolloverSamples = DefaultRolloverSamples)
        {
            if (seriesCount < 1) throw new ArgumentOutOfRangeException(nameof(seriesCount));
            if (rolloverSamples < 1) throw new ArgumentOutOfRangeException(nameof(rolloverSamples));
            _rolloverSamples = rolloverSamples;
            _items = new RunStat[seriesCount];
            for (int i = 0; i < seriesCount; i++) _items[i] = new RunStat();
        }

        public void Add(int series, double value)
        {
            if (series < 0 || series >= _items.Length) return;
            lock (_gate)
            {
                if (_counted >= _rolloverSamples) ResetNoLock();
                if (value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)) _counted++;
                _items[series].Add(value);
            }
        }

        public double Min(int series)
        {
            lock (_gate)
                return InRange(series) && _items[series].Min.HasValue ? _items[series].Min.Value : 0.0;
        }

        public double Max(int series)
        {
            lock (_gate)
                return InRange(series) && _items[series].Max.HasValue ? _items[series].Max.Value : 0.0;
        }

        public double Average(int series)
        {
            lock (_gate)
                return InRange(series) ? _items[series].Average : 0.0;
        }

        public void Reset()
        {
            lock (_gate) ResetNoLock();
        }

        private bool InRange(int series) { return series >= 0 && series < _items.Length; }

        private void ResetNoLock()
        {
            _counted = 0;
            foreach (RunStat s in _items) s.Reset();
        }
    }
}
