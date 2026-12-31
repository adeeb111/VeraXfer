using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Veraxfer.Pi;

/// <summary>JSON lines, one thing said per line. Nothing secret gets through, wherever it came from.</summary>
internal sealed class Out(TextWriter to)
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly List<string> _secrets = new();

    /// <summary>From now on this never appears in a line, also not inside another program's error text.</summary>
    public void Hide(string? secret)
    {
        if (secret is not { Length: >= 4 }) return;
        lock (_secrets) _secrets.Add(secret);
    }

    public void Line(object what)
    {
        var said = JsonSerializer.SerializeToNode(what, Options)!;
        lock (_secrets)
        {
            if (_secrets.Count > 0) Clean(said);
            var line = said.ToJsonString(Options);
            /* Nobody listens any more: the job still ends in order. */
            try { to.WriteLine(line); to.Flush(); }
            catch (IOException) { }
        }
    }

    /// <summary>The program's own words, and numbers and checksums, can't hold a secret. Changing them would break the line, or give away what the secret is.</summary>
    private static readonly HashSet<string> Own = new(StringComparer.Ordinal) { "event", "phase", "state", "code", "step", "sha256", "expected", "expectedFrom", "key", "serverKey", "version" };

    private void Clean(JsonNode at)
    {
        string Without(string s) { foreach (var x in _secrets) s = s.Replace(x, "***", StringComparison.Ordinal); return s; }
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        if (at is JsonObject o)
            foreach (var (k, v) in o.ToList())
            {
                if (Own.Contains(k)) continue;
                if (Text(v) is { } s) o[k] = Without(s); else if (v is JsonObject or JsonArray) Clean(v);
            }
        else if (at is JsonArray a)
            for (var i = 0; i < a.Count; i++)
                if (Text(a[i]) is { } s) a[i] = Without(s); else if (a[i] is JsonObject or JsonArray) Clean(a[i]!);
    }
}

/// <summary>Bytes so far, speed and time left: said once a second, and at each new phase.</summary>
internal sealed class Meter(Out o)
{
    private readonly object _lock = new();
    private readonly Queue<(long At, long Bytes)> _seen = new();
    private string _phase = "", _name = "";
    private long _total, _bytes, _said;

    /// <summary>When something last moved. The watch over the line reads it.</summary>
    public long Moved { get; private set; } = Stopwatch.GetTimestamp();
    public string Phase { get { lock (_lock) return _phase; } }

    /// <summary>A file being read back. A server that sends more than the file has isn't listened to any longer: it might never stop.</summary>
    public void ReadBack(long bytes)
    {
        lock (_lock)
            if (_total >= 0 && bytes > _total) throw new Fail("damaged", "The copy at the other end is longer than the file.");
        At(bytes);
    }

    public void Begin(string phase, string name, long total, long from = 0)
    {
        lock (_lock)
        {
            (_phase, _name, _total, _bytes, _said) = (phase, name, total, from, 0);
            _seen.Clear();
            Moved = Stopwatch.GetTimestamp();
            Say();
        }
    }

    /// <summary>Everything is on its way, and the other side is putting it in place. That can take it minutes with a big file.</summary>
    public bool AllSent { get { lock (_lock) return _phase == "sending" && _total >= 0 && _bytes >= _total; } }

    public void Alive() => Moved = Stopwatch.GetTimestamp();

    public void At(long bytes)
    {
        lock (_lock)
        {
            if (bytes != _bytes) Moved = Stopwatch.GetTimestamp();
            _bytes = bytes;
            if (Stopwatch.GetElapsedTime(_said).TotalSeconds >= 1) Say();
        }
    }

    private void Say()
    {
        var now = Stopwatch.GetTimestamp();
        _said = now;
        _seen.Enqueue((now, _bytes));
        /* The speed of the last ten seconds or so. */
        while (_seen.Count > 11) _seen.Dequeue();
        var (since, was) = _seen.Peek();
        var seconds = Stopwatch.GetElapsedTime(since, now).TotalSeconds;
        long? speed = seconds >= 0.5 ? (long)Math.Max(0, (_bytes - was) / seconds) : null;
        o.Line(new
        {
            @event = "progress", phase = _phase, name = _name, bytes = _bytes, total = _total < 0 ? (long?)null : _total,
            percent = _total > 0 ? (int?)Math.Min(100, _bytes * 100 / _total) : null, bytesPerSecond = speed,
            secondsLeft = speed > 0 && _total >= _bytes ? (long?)Math.Ceiling((_total - _bytes) / (double)speed) : null,
        });
    }
}

/// <summary>Reports where it is called, never later from another thread.</summary>
internal sealed class Told(Action<long> tell) : IProgress<long>
{
    public void Report(long value) => tell(value);
}
