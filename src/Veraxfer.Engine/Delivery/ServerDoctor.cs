using System.Diagnostics;
using System.Net.Sockets;

namespace Veraxfer.Engine.Delivery;

public enum DoctorState { Ok, Warn, Fail, Info }

public sealed record DoctorLine(string Check, DoctorState State, string Detail);

/// <summary>
/// Server Doctor: everything a transfer needs from a server, checked before one starts. It connects a
/// few times to measure the round trip and how steady it is, then signs in the same way a delivery
/// does (strict server key) and reports the security agreed, the folder and write permission (a tiny
/// test file, removed again), free space, how files will be verified there, and whether replacing a
/// file is atomic. Nothing else is written or changed.
/// </summary>
public static class ServerDoctor
{
    public static async Task<List<DoctorLine>> RunAsync(Func<DestinationProfile, IDeliveryTarget> factory, DestinationProfile p,
        IProgress<DoctorLine>? progress, CancellationToken ct)
    {
        var lines = new List<DoctorLine>();
        void Say(string check, DoctorState state, string detail)
        {
            var line = new DoctorLine(check, state, detail);
            lines.Add(line);
            progress?.Report(line);
        }

        /* 1. Reach and steadiness: five plain TCP connects (to the jump host when one is used). A share has no port to try. */
        if (p.Protocol is not (DeliveryProtocol.Share or DeliveryProtocol.RemotePc) && p.ViaPc == null)
        {
        var (host, port) = string.IsNullOrWhiteSpace(p.JumpHost) ? (p.Host, p.Port) : (p.JumpHost!, p.JumpPort);
        var times = new List<double>();
        string? lastError = null;
        for (var i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var tcp = new TcpClient();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            var clock = Stopwatch.StartNew();
            try
            {
                await tcp.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                lastError = ex is OperationCanceledException ? "no answer within 5 seconds" : ex.Message;
            }
        }
        if (times.Count == 0)
        {
            Say("Reach", DoctorState.Fail, $"{host}:{port} can't be reached ({lastError}). Check the address, the port, a VPN or a firewall.");
            return lines;
        }
        var min = times.Min();
        var steady = times.Count == 5 && times.Max() < Math.Max(min * 3, min + 50);
        Say("Reach", times.Count < 5 ? DoctorState.Warn : DoctorState.Ok,
            $"{host}:{port} · round trip {min:0} ms best, {times.Average():0} ms average · {times.Count} of 5 connects{(times.Count < 5 ? $" (last error: {lastError})" : "")}");
        Say("Steadiness", steady ? DoctorState.Ok : DoctorState.Warn,
            steady ? "Connects took about the same time each try." : $"Connect times jumped between {min:0} and {times.Max():0} ms: a busy or lossy path.");
        }

        /* 2. Sign in and look around, the same way a delivery does. */
        try
        {
            await using var target = factory(p);
            var caps = await target.PreflightAsync(0, ct).ConfigureAwait(false);
            Say("Sign-in and server key", DoctorState.Ok,
                string.IsNullOrEmpty(caps.HostKeyFingerprint) ? "Signed in." : $"Signed in; the server's key matches the one saved ({caps.HostKeyFingerprint}).");
            if (caps.Security is { } security)
                Say("Security", target.Encrypted ? DoctorState.Ok : DoctorState.Warn, security);
            Say("Folder and permission", DoctorState.Ok, $"{p.RemoteFolder} exists and a test file could be written (and was removed).");
            Say("Free space", caps.FreeBytes is { } free && free < 1_000_000_000 ? DoctorState.Warn : caps.FreeBytes == null ? DoctorState.Info : DoctorState.Ok,
                caps.FreeBytes is { } f ? $"{f / 1e9:0.0} GB free in that folder." : "The server doesn't say how much space is free.");
            Say("Verification there", caps.HashMethod == RemoteHashMethod.None ? DoctorState.Warn : DoctorState.Ok, caps.HashMethod switch
            {
                RemoteHashMethod.SshExecSha256 => "The server computes SHA-256 itself (sha256sum): delivered files are checked quickly.",
                RemoteHashMethod.FtpHashCommand => "The server computes SHA-256 itself (HASH command): delivered files are checked quickly.",
                RemoteHashMethod.ReadBackCompare => "No hash command: delivered files are read back and compared (slower, still exact).",
                RemoteHashMethod.RemotePc => "That PC checks the SHA-256 of its own copy: nothing is sent back for it.",
                RemoteHashMethod.StoredChecksum => "The store checks the SHA-256 on arrival and keeps it: delivered files are checked without reading them back.",
                _ => "Delivered files can only be checked by size.",
            });
            Say("Safe replace", caps.AtomicReplace ? DoctorState.Ok : DoctorState.Info, caps.AtomicReplace
                ? "Replacing a file is atomic: nobody ever sees a half-written file."
                : "Replacing is not atomic here: the old file is moved aside first, then the new one put in its place.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say("Sign-in and folder", DoctorState.Fail, ex.Message);
        }
        return lines;
    }
}
