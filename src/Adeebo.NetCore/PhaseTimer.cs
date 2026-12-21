using System;
using System.Diagnostics;

namespace Adeebo.NetCore
{
    /// <summary>
    /// DNS and TCP timings for one connection, the data behind the Transfer Doctor waterfall.
    /// Filled in by whoever opens the connection (TLS happens later, inside the HTTP handler, so it is not here).
    /// </summary>
    public sealed class PhaseTimings
    {
        public TimeSpan? Dns { get; set; }
        public TimeSpan? TcpConnect { get; set; }
        public string? RemoteAddress { get; set; }
    }

    /// <summary>Tiny helper to time one phase without allocating a Stopwatch each time.</summary>
    public readonly struct PhaseClock
    {
        private readonly long _start;
        private PhaseClock(long start) { _start = start; }
        public static PhaseClock Start() => new PhaseClock(Stopwatch.GetTimestamp());
        public TimeSpan Elapsed =>
            TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - _start) / (double)Stopwatch.Frequency);
    }
}
