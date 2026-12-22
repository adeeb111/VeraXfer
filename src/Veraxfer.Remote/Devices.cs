using System.Security.Cryptography;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>A PC you allowed. Only the hash of its key is kept, so this list lets nobody in.</summary>
/// <param name="Stopped">You pressed Stop while it was connected: nothing of it is let in until you say so here, also after a restart.</param>
internal sealed record Device(string Id, string Name, string KeyHash, Rights May, DateTime Added, DateTime LastSeen, bool Stopped = false);

internal sealed class Devices
{
    /// <summary>A device not used for this long has to be allowed again.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    private static readonly TimeSpan Often = TimeSpan.FromHours(1);
    private readonly string _path;
    private readonly List<Device> _all = new();
    private readonly object _lock = new();

    public Devices(string path)
    {
        _path = path;
        try { if (File.Exists(path)) _all = JsonSerializer.Deserialize<List<Device>>(File.ReadAllText(path)) ?? new(); }
        /* A damaged list lets nobody in; each device is simply allowed again. */
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { _all = new(); }
        /* A hash that isn't one would stop every comparison, and so everybody. */
        _all.RemoveAll(d => d is not { Id.Length: > 0, KeyHash.Length: 64, Name: not null, May: not null } || !d.KeyHash.All(char.IsAsciiHexDigit));
        for (var i = 0; i < _all.Count; i++) _all[i] = _all[i] with { May = _all[i].May.Strict() };
    }

    public IReadOnlyList<Device> All { get { lock (_lock) return _all.ToList(); } }

    private static byte[] Hash(string key) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));

    /// <summary>Remembers a device and gives the key it keeps.</summary>
    public (Device Device, string Key) Add(string name, Rights may)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        var d = new Device(Convert.ToHexString(RandomNumberGenerator.GetBytes(6)), name, Convert.ToHexString(Hash(key)), may.Strict(), now, now);
        lock (_lock)
        {
            _all.Add(d);
            Save();
        }
        return (d, key);
    }

    /// <summary>The device a key belongs to, or null.</summary>
    public Device? Find(string? key)
    {
        if (key is not { Length: 64 }) return null;
        var hash = Hash(key);
        lock (_lock)
        {
            var i = _all.FindIndex(d => CryptographicOperations.FixedTimeEquals(Convert.FromHexString(d.KeyHash), hash));
            if (i < 0) return null;
            var now = DateTime.UtcNow;
            if (now - _all[i].LastSeen > Keep) { _all.RemoveAt(i); TrySave(); return null; }
            /* Written down once an hour at most: not at every request of a transfer. */
            if (now - _all[i].LastSeen > Often)
            {
                _all[i] = _all[i] with { LastSeen = now };
                TrySave();
            }
            return _all[i];
        }
    }

    public Device? Get(string id) { lock (_lock) return _all.Find(d => d.Id == id); }

    public void Change(string id, Rights may)
    {
        lock (_lock)
        {
            var i = _all.FindIndex(d => d.Id == id);
            if (i < 0) return;
            _all[i] = _all[i] with { May = may.Strict() };
            Save();
        }
    }

    /// <summary>Holds from this moment, also when the list can't be written now.</summary>
    public void Stop(string id, bool stopped)
    {
        lock (_lock)
        {
            var i = _all.FindIndex(d => d.Id == id);
            if (i < 0 || _all[i].Stopped == stopped) return;
            _all[i] = _all[i] with { Stopped = stopped };
            TrySave();
        }
    }

    public void Remove(string id)
    {
        lock (_lock) if (_all.RemoveAll(d => d.Id == id) > 0) Save();
    }

    /// <summary>For what already holds in memory: a list that can't be written now changes nothing about that.</summary>
    private void TrySave()
    {
        try { Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Save()
    {
        var temp = _path + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(_all));
        File.Move(temp, _path, true);
    }
}
