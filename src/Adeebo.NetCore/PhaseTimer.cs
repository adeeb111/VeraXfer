using System;
using System.Diagnostics;

namespace Adeebo.NetCore
{
    /// <summary>
    /// DNS / TCP / TLS / first-byte timings for one connection, the data behind
    /// the Transfer Doctor waterfall. Filled in by whoever opens the connection.
    /// </summary>
    public sealed class PhaseTimings
    {
        public TimeSpan? Dns { get; set; }
        public TimeSpan? TcpConnect { get; set; }
        public TimeSpan? Tls { get; set; }
        public TimeSpan? FirstByte { get; set; }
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
