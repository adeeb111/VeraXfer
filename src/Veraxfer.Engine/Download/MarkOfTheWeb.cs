namespace Veraxfer.Engine.Download;

/// <summary>
/// Writes the Zone.Identifier stream so SmartScreen and Office Protected View still
/// protect files that came from the internet. Query strings (signed URL tokens) are stripped.
/// </summary>
public static class MarkOfTheWeb
{
    public static void Apply(string path, Uri source, Uri? referrer)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var lines = new List<string> { "[ZoneTransfer]", "ZoneId=3" };
            if (referrer != null) lines.Add("ReferrerUrl=" + Store.TransferRecord.Redact(referrer));
            lines.Add("HostUrl=" + Store.TransferRecord.Redact(source));
            File.WriteAllText(path + ":Zone.Identifier", string.Join("\r\n", lines) + "\r\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
