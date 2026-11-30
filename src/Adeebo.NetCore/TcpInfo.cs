using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Adeebo.NetCore
{
    /// <summary>
    /// Per-socket TCP statistics read with WSAIoctl(SIO_TCP_INFO).
    /// Works without admin rights on Windows 10 1703+ for sockets this process owns.
    /// </summary>
    public sealed class TcpInfoSnapshot
    {
        public uint RttMicroseconds { get; set; }
        public uint MinRttMicroseconds { get; set; }
        public uint CongestionWindow { get; set; }
        public uint Mss { get; set; }
        public ulong BytesIn { get; set; }
        public ulong BytesOut { get; set; }
        public ulong BytesRetransmitted { get; set; }
        public uint TimeoutEpisodes { get; set; }
        public DateTime TakenUtc { get; set; } = DateTime.UtcNow;
    }

    public static class TcpInfo
    {
        // SIO_TCP_INFO = _WSAIORW(IOC_VENDOR, 39)
        private const int SioTcpInfo = unchecked((int)0xD8000027);

        // TCP_INFO_v0 layout (Windows SDK, mstcpip.h). 8-byte alignment on 64-bit.
        [StructLayout(LayoutKind.Sequential)]
        private struct TcpInfoV0
        {
            public int State;
            public uint Mss;
            public ulong ConnectionTimeMs;
            [MarshalAs(UnmanagedType.U1)] public bool TimestampsEnabled;
            public uint RttUs;
            public uint MinRttUs;
            public uint BytesInFlight;
            public uint Cwnd;
            public uint SndWnd;
            public uint RcvWnd;
            public uint RcvBuf;
            public ulong BytesOut;
            public ulong BytesIn;
            public uint BytesReordered;
            public uint BytesRetrans;
            public uint FastRetrans;
            public uint DupAcksIn;
            public uint TimeoutEpisodes;
            public byte SynRetrans;
        }

        /// <summary>Returns null when the platform or socket does not support SIO_TCP_INFO.</summary>
        public static TcpInfoSnapshot? TryRead(Socket socket)
        {
            if (socket == null || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
            /* TCP_INFO_v0 is 88 bytes on 64-bit Windows: a layout that does not match gives no
               reading rather than wrong RTT and congestion figures. */
            if (Environment.Is64BitProcess && Marshal.SizeOf<TcpInfoV0>() != 88) return null;
            try
            {
                var input = BitConverter.GetBytes(0); /* request version 0 */
                var output = new byte[Marshal.SizeOf<TcpInfoV0>()];
                socket.IOControl(SioTcpInfo, input, output);
                var handle = GCHandle.Alloc(output, GCHandleType.Pinned);
                try
                {
                    var v0 = Marshal.PtrToStructure<TcpInfoV0>(handle.AddrOfPinnedObject());
                    return new TcpInfoSnapshot
                    {
                        RttMicroseconds = v0.RttUs,
                        MinRttMicroseconds = v0.MinRttUs,
                        CongestionWindow = v0.Cwnd,
                        Mss = v0.Mss,
                        BytesIn = v0.BytesIn,
                        BytesOut = v0.BytesOut,
                        BytesRetransmitted = v0.BytesRetrans,
                        TimeoutEpisodes = v0.TimeoutEpisodes,
                    };
                }
                finally { handle.Free(); }
            }
            catch (ObjectDisposedException) { return null; }
            catch (SocketException) { return null; }
            catch (PlatformNotSupportedException) { return null; }
        }
    }
}
