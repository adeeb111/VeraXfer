namespace Veraxfer.Engine.Download;

/// <summary>
/// Writes the Zone.Identifier stream so SmartScreen and Office Protected View still
/// protect files that came from the internet. Query strings (signed URL tokens) are stripped.
/// </summary>
public static class MarkOfTheWeb
{
    /// <summary>True when the mark was written.</summary>
    public static bool Apply(string path, Uri source, Uri? referrer)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var lines = new List<string> { "[ZoneTransfer]", "ZoneId=3" };
            if (referrer != null) lines.Add("ReferrerUrl=" + Store.TransferRecord.Redact(referrer));
            lines.Add("HostUrl=" + Store.TransferRecord.Redact(source));
            File.WriteAllText(path + ":Zone.Identifier", string.Join("\r\n", lines) + "\r\n");
            return true;
        }
        /* exFAT, FAT32 and many network shares have no place for the mark. */
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
