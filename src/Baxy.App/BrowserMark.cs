using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// NAVSI3B (FIX19, aparte; identidad, «La red»): the mark <see cref="NetworkEgress"/> puts on the browser when a page
/// opened only by the skipped short labels under a site the person named (somebody else's host, maybe; 1.5.8 opened
/// none unasked) lives as long as that page may be open, and the browser outlives a restart of BAXY: browser.navigate opens the
/// person's default browser, with their profile, which may bring its tabs back even after Windows starts again. So the
/// mark is a file in BAXY's data folder, written when it is set and read when BAXY starts, and nothing clears it but
/// removing BAXY's data. Without a file (tests, a host with no data folder) the mark lives in the run only, as before.
/// </summary>
internal sealed class BrowserMark(string? file)
{
    /// <summary>The mark's file in a data folder.</summary>
    internal const string FileName = "browser-marked.v1.json";

    /// <summary>Whether a run before this one marked the browser: the file is there, whatever it holds.</summary>
    internal bool Marked()
    {
        try
        {
            return file is not null && File.Exists(file);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Writes the mark; false when it could not be (it is tried again the next time the browser is marked).
    /// Never throws.</summary>
    internal bool Write()
    {
        try
        {
            if (file is null || Path.GetDirectoryName(file) is not { Length: > 0 } folder || !Directory.Exists(folder))
            {
                return false;
            }

            File.WriteAllText(file, new JsonObject
            {
                ["utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            }.ToJsonString() + Environment.NewLine);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }
}
