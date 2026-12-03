using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Baxy.Providers.Windows.External;

/// <summary>The video chosen from a YouTube results page: its id, its title when the page carries it, and whether that title
/// holds every word searched.</summary>
internal sealed record YouTubeSearchResult(string VideoId, string Title, string ErrorCode, bool TitleMatchesQuery = true)
{
    internal bool Found => ErrorCode.Length == 0;

    internal Uri WatchUri => new("https://www.youtube.com/watch?v=" + VideoId);
}

internal static partial class YouTubeSearch
{
    internal static async ValueTask<YouTubeSearchResult> FirstVideoAsync(
        HttpClient http,
        string query,
        CancellationToken cancellationToken,
        TimeSpan? attemptBound = null)
    {
        Uri search = new("https://www.youtube.com/results?search_query="
            + Uri.EscapeDataString(query));
        // Ronda q-web: the client's timeout covers only the headers (ResponseHeadersRead); the body is read under the
        // same bound, and only up to MaximumBodyBytes: the whole page was read into memory before its size was weighed.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (http.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(http.Timeout);
        // Feria 02-12: the one request ran out the client's 20 s and the same request came back later. Each attempt has
        // its own shorter bound, and one that stalls or cannot connect is tried once more, still within the client's
        // bound; an HTTP answer is never asked again.
        for (int attempt = 1; ; attempt++)
        {
            using var attemptDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attemptDeadline.CancelAfter(attemptBound ?? AttemptBound);
            bool last = attempt == Attempts;
            try
            {
                return await ReadAsync(http, search, query, attemptDeadline.Token, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (last || deadline.IsCancellationRequested)
                    return new(string.Empty, string.Empty, "youtube_search_timeout");
            }
            catch (HttpRequestException exception) when (exception.StatusCode is null && !last
                && !deadline.IsCancellationRequested)
            {
                // Not connected: tried once more.
            }
        }
    }

    private const int Attempts = 2;

    private static readonly TimeSpan AttemptBound = TimeSpan.FromSeconds(7);

    private static async ValueTask<YouTubeSearchResult> ReadAsync(
        HttpClient http,
        Uri search,
        string query,
        CancellationToken headersBound,
        CancellationToken deadline)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, search);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 BAXY/1.0");
        // The attempt's short bound covers only the wait for the headers (a connection that hangs); once they are in,
        // a slow body is read under the whole bound instead of being cut and asked again.
        using HttpResponseMessage response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, headersBound).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBodyBytes)
            return new(string.Empty, string.Empty, "youtube_search_response_too_large");
        using Stream body = await response.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
        byte[] buffer = new byte[MaximumBodyBytes + 1];
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await body.ReadAsync(buffer.AsMemory(read), deadline).ConfigureAwait(false);
            if (count == 0)
                break;
            read += count;
        }
        if (read > MaximumBodyBytes)
            return new(string.Empty, string.Empty, "youtube_search_response_too_large");
        return Parse(Encoding.UTF8.GetString(buffer, 0, read), query);
    }

    private const int MaximumBodyBytes = 4_000_000;

    // Uso real 2026-10-21: «Red Ready» played «Rare Earth - Get Ready», YouTube's first result. Of the first videos, the
    // first whose title holds every word searched; with none, YouTube's first, told as not matching (the model then
    // does not tell it as what was asked for).
    private const int ResultsWeighed = 5;

    internal static YouTubeSearchResult Parse(string html, string? query = null)
    {
        if (Encoding.UTF8.GetByteCount(html) > MaximumBodyBytes)
            return new(string.Empty, string.Empty, "youtube_search_response_too_large");
        Match video = VideoRenderer().Match(html);
        if (video.Success)
        {
            string[] words = Words(query);
            if (words.Length == 0)
                return Result(html, video);
            YouTubeSearchResult first = Result(html, video);
            Match next = video;
            for (int weighed = 0; weighed < ResultsWeighed && next.Success; weighed++, next = next.NextMatch())
            {
                YouTubeSearchResult candidate = Result(html, next);
                if (Matches(candidate.Title, words))
                    return candidate;
            }

            return first with { TitleMatchesQuery = false };
        }
        // Ronda final 11 (regla 3): a consent page, a captcha or another markup has no results data: not read, never
        // «no video».
        return html.Contains("ytInitialData", StringComparison.Ordinal)
            ? new(string.Empty, string.Empty, "youtube_result_not_found")
            : new(string.Empty, string.Empty, "youtube_search_page_unreadable");
    }

    private static YouTubeSearchResult Result(string html, Match video)
    {
        // The renderer's own title follows its id within the same object; a
        // bounded window keeps a later result's title from being borrowed.
        int start = video.Index + video.Length;
        string window = html.Substring(start, Math.Min(6_000, html.Length - start));
        Match title = RendererTitle().Match(window);
        string text = string.Empty;
        if (title.Success)
        {
            try
            {
                using JsonDocument literal = JsonDocument.Parse("\"" + title.Groups[1].Value + "\"");
                text = literal.RootElement.GetString() ?? string.Empty;
            }
            catch (JsonException)
            {
                text = string.Empty;
            }
        }
        return new(video.Groups[1].Value, text.Trim(), string.Empty);
    }

    // The words of a search, folded (lower case, no accents), each of two letters or more.
    private static string[] Words(string? text) =>
        Fold(text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim('"', '\'', '«', '»', ',', '.', '-', ':', '¿', '?', '¡', '!'))
            .Where(word => word.Length >= 2)
            .ToArray();

    // Every word searched is a whole word of the title.
    private static bool Matches(string title, string[] words)
    {
        if (title.Length == 0)
            return false;
        var titleWords = new HashSet<string>(Words(title), StringComparer.Ordinal);
        return words.All(titleWords.Contains);
    }

    private static string Fold(string value)
    {
        string form = value.Normalize(NormalizationForm.FormD).ToLowerInvariant();
        var builder = new StringBuilder(form.Length);
        foreach (char character in form)
        {
            System.Globalization.UnicodeCategory category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character);
            if (category != System.Globalization.UnicodeCategory.NonSpacingMark)
                builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
        }

        return builder.ToString();
    }

    [GeneratedRegex("\\\"videoRenderer\\\":\\{\\\"videoId\\\":\\\"([A-Za-z0-9_-]{11})\\\"",
        RegexOptions.CultureInvariant)]
    private static partial Regex VideoRenderer();

    [GeneratedRegex("\\\"title\\\":\\{\\\"runs\\\":\\[\\{\\\"text\\\":\\\"((?:[^\\\"\\\\]|\\\\.){1,400})\\\"",
        RegexOptions.CultureInvariant)]
    private static partial Regex RendererTitle();
}
