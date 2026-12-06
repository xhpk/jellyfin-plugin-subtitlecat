using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleCat;

public class SubtitleCatProvider : ISubtitleProvider, IDisposable
{
    private readonly ILogger<SubtitleCatProvider> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private const string BaseUrl = "https://www.subtitlecat.com";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaxConcurrentRequests = 4;
    private const int MinRequestIntervalMs = 50;
    private const int DetailFetchBatchSize = 3;
    private const int FallbackDetailFetchCount = 2;
    private const long RecentAutomatedDownloadTtlMs = 30_000;
    private const long ResultIndexTtlMs = 300_000;

    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly SemaphoreSlim _paceGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (string MediaKey, long ExpiresAtMs)> _automatedResultIndex = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _recentAutomatedDownloads = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRequestTimestamp;

    private static readonly Regex EpisodeToken =
        new(@"\bS(\d{1,2})E(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex YearToken =
        new(@"\b(?:19|20)\d{2}\b", RegexOptions.Compiled);
    private static readonly Regex MultiSpace =
        new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex BracketTagRegex =
        new(@"\[[^\]]*\]|【[^】]*】", RegexOptions.Compiled);
    private static readonly Regex TrailingCodeSuffixRegex =
        new(@"(\d)(?:[-_\.\s]+(?:uc|ch|chs|cht|cn|sub|uncensored|leak|fhd|uhd|hdr|vr|4k|8k|hd|cd\d+|part\d+|pt\d+|中字|中文字幕|无码|破解|高清|[uc]))+$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QualityToken =
        new(@"\b(?:480p|720p|1080p|2160p|4k|8k|uhd|fhd|hdrip|web[-\s]?dl|webrip|bluray|blu[-\s]?ray|bdrip|dvdrip|remux|x264|x265|h\.?264|h\.?265|hevc|av1|aac|dts|ac3|atmos|proper|repack)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TableRowRegex =
        new(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SearchAnchorRegex =
        new(@"<a\b[^>]*href=""(subs/(\d+)/([^""]+)\.html)""[^>]*>(.*?)</a>(?:\s*(?<source>\(\s*translated\s+from\s+[^)]+\)))?",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DownloadsMetricRegex =
        new(@"([\d,]+)\s*(?:<span[^>]*>)?\s*downloads\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex =
        new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex TranslationSourceRegex =
        new(@"\(\s*translated\s+from\s+([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TransubChineseRegex =
        new(@"\bzh[-_]cn\s*\(\s*by\s+transub\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JavCodeQueryRegex =
        new(@"^(?<prefix>[a-z]{2,10}|fc2(?:[\s._-]*ppv)?)[\s._-]*(?<number>\d{3,9})$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string[]> LangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        {"eng", new[]{"en"}},
        {"spa", new[]{"es", "es-419"}},
        {"por", new[]{"pt", "pt-BR", "pt-br"}},
        {"fra", new[]{"fr"}},
        {"deu", new[]{"de"}},
        {"ita", new[]{"it"}},
        {"jpn", new[]{"ja"}},
        {"kor", new[]{"ko"}},
        {"zho", new[]{"zh-CN", "zh", "zh-TW"}},
        {"chi", new[]{"zh-CN", "zh", "zh-TW"}},
        {"ara", new[]{"ar"}},
        {"rus", new[]{"ru"}},
        {"nld", new[]{"nl"}},
        {"pol", new[]{"pl"}},
        {"swe", new[]{"sv"}},
        {"nor", new[]{"no"}},
        {"dan", new[]{"da"}},
        {"fin", new[]{"fi"}},
        {"hun", new[]{"hu"}},
        {"ces", new[]{"cs"}},
        {"tur", new[]{"tr"}},
        {"ind", new[]{"id"}},
    };

    private static readonly Dictionary<string, string> ReverseLangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        {"en","eng"},{"es","spa"},{"es-419","spa"},{"pt","por"},{"pt-BR","por"},
        {"fr","fra"},{"de","deu"},{"it","ita"},{"ja","jpn"},{"ko","kor"},{"zh","zho"},
        {"zh-CN","zho"},{"zh-TW","zho"},{"ar","ara"},{"ru","rus"},{"nl","nld"},{"pl","pol"},
        {"sv","swe"},{"no","nor"},{"da","dan"},{"fi","fin"},{"hu","hun"},{"cs","ces"},
        {"tr","tur"},{"id","ind"},
    };

    public SubtitleCatProvider(ILogger<SubtitleCatProvider> logger, IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    public string Name => "SubtitleCat";

    public IEnumerable<VideoContentType> SupportedMediaTypes =>
        new[] { VideoContentType.Movie, VideoContentType.Episode };

    private static string EncodeId(string url) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string DecodeId(string id)
    {
        var padded = id.Replace('-', '+').Replace('_', '/');
        var pad = padded.Length % 4;
        if (pad != 0) padded += new string('=', 4 - pad);
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    // SubtitleCat indexes subtitles by release name, not by localized title or IMDB id,
    // so the media file name is the most reliable query. We fall back to the metadata
    // title (which Jellyfin may have localized, e.g. "Letras Robadas" for "Power Ballad").
    internal static List<string> BuildQueries(SubtitleSearchRequest request)
    {
        var queries = new List<string>();

        var fileQuery = QueryFromFileName(request.MediaPath);
        if (!string.IsNullOrWhiteSpace(fileQuery))
            queries.Add(fileQuery);

        if (request.ContentType == VideoContentType.Episode
            && !string.IsNullOrWhiteSpace(request.SeriesName)
            && request.ParentIndexNumber.HasValue
            && request.IndexNumber.HasValue)
        {
            queries.Add($"{request.SeriesName} S{request.ParentIndexNumber:D2}E{request.IndexNumber:D2}");
        }
        else if (!string.IsNullOrWhiteSpace(request.Name))
        {
            queries.Add(request.ProductionYear.HasValue
                ? $"{request.Name} {request.ProductionYear}"
                : request.Name);
        }

        return queries
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Turns "Power.Ballad.2026.1080p.AMZN.WEB-DL...mkv" into "Power Ballad 2026",
    // "Show.Name.S01E02.1080p...mkv" into "Show Name S01E02",
    // strips ad prefixes like "example.com@Show.Name.S01E02.mkv",
    // bracketed tags like "[HD]" / "【中字】", and trailing release suffixes like "-U" / "-UC" / "-C".
    internal static string? QueryFromFileName(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            return null;

        var name = Path.GetFileNameWithoutExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var atIndex = name.LastIndexOf('@');
        if (atIndex >= 0 && atIndex < name.Length - 1)
        {
            var withoutPrefix = name[(atIndex + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(withoutPrefix))
                name = withoutPrefix;
        }

        var withoutBrackets = BracketTagRegex.Replace(name, " ").Trim();
        name = !string.IsNullOrWhiteSpace(withoutBrackets)
            ? withoutBrackets
            : name.Replace('[', ' ').Replace(']', ' ').Replace('【', ' ').Replace('】', ' ');

        name = TrailingCodeSuffixRegex.Replace(name, "$1");

        var cleaned = name.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');
        cleaned = MultiSpace.Replace(cleaned, " ").Trim();
        cleaned = TrailingCodeSuffixRegex.Replace(cleaned, "$1").Trim();

        var ep = EpisodeToken.Match(cleaned);
        if (ep.Success)
            return cleaned[..(ep.Index + ep.Length)].Trim();

        var yr = YearToken.Match(cleaned);
        if (yr.Success)
            return cleaned[..(yr.Index + yr.Length)].Trim();

        var quality = QualityToken.Match(cleaned);
        if (quality.Success && quality.Index > 0)
            return cleaned[..quality.Index].Trim();

        return cleaned;
    }

    private HttpClient CreateHttpClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = RequestTimeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    public async Task<IEnumerable<RemoteSubtitleInfo>> Search(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        var results = new List<RemoteSubtitleInfo>();

        var requestedIso = request.Language ?? "eng";
        var canonicalLang = CanonicalizeLanguage(requestedIso);
        if (!LangMap.TryGetValue(requestedIso, out var targetLangCodes))
            targetLangCodes = new[] { requestedIso.Length == 3 ? requestedIso[..2] : requestedIso };

        var mediaKey = BuildMediaDedupeKey(request, canonicalLang);
        var mediaLabel = !string.IsNullOrWhiteSpace(request.MediaPath)
            ? Path.GetFileName(request.MediaPath)
            : (request.Name ?? request.SeriesName ?? "unknown");

        if (request.IsAutomated && IsRecentlyDownloaded(mediaKey))
        {
            _logger.LogInformation(
                "SubtitleCat skipped duplicate automated search for {Media} ({Lang}) - already downloaded recently",
                mediaLabel,
                canonicalLang);
            return results;
        }

        var queries = BuildQueries(request);
        if (queries.Count == 0)
            return results;

        using var client = CreateHttpClient();

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var query in queries)
        {
            try
            {
                var found = await SearchQuery(client, query, targetLangCodes, requestedIso, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var r in found)
                {
                    if (seenIds.Add(r.Id))
                        results.Add(r);
                }

                // First query that yields matches wins — avoids extra requests.
                if (results.Count > 0)
                    break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SubtitleCat search failed for query: {Query}", query);
            }
        }

        if (request.IsAutomated && results.Count > 0)
        {
            var expiresAtMs = Environment.TickCount64 + ResultIndexTtlMs;
            foreach (var r in results)
            {
                _automatedResultIndex[r.Id] = (mediaKey, expiresAtMs);
            }
            PruneExpiredAutomatedState();
        }

        _logger.LogInformation(
            "SubtitleCat search {Media} [{Query}] ({Lang}, auto={IsAutomated}) -> {Count} match(es), top: {TopName}",
            mediaLabel,
            queries[0],
            canonicalLang,
            request.IsAutomated,
            results.Count,
            results.FirstOrDefault()?.Name ?? "(none)");
        return results;
    }

    private async Task<List<RemoteSubtitleInfo>> SearchQuery(
        HttpClient client,
        string query,
        string[] targetLangCodes,
        string requestedIso,
        CancellationToken cancellationToken)
    {
        var searchUrl = $"{BaseUrl}/index.php?search={Uri.EscapeDataString(query)}";
        _logger.LogDebug("SubtitleCat search: {Url}", searchUrl);

        var searchHtml = await GetStringThrottledAsync(client, searchUrl, cancellationToken).ConfigureAwait(false);

        var preferChineseSources = CanonicalizeLanguage(requestedIso) == "zho";
        var rankedRows = ParseSearchRows(searchHtml, query)
            .OrderByDescending(r => r.MatchedTokenCount)
            .ThenBy(r => preferChineseSources ? r.SourcePriority : 0)
            .ThenBy(r => !preferChineseSources && r.IsBot)
            .ThenByDescending(r => r.HasThumbsUp)
            .ThenByDescending(r => r.Downloads)
            .ThenBy(r => r.IsBot)
            .ThenByDescending(r => r.JaccardSimilarity)
            .ToList();

        if (rankedRows.Count == 0)
            return new List<RemoteSubtitleInfo>();

        var candidates = new List<SubtitleCandidate>();
        if (preferChineseSources)
        {
            // Finish each matching/source tier before considering a lower one. Finding
            // zh-TW in the first batch must not hide zh-CN later in the same tier.
            foreach (var tier in rankedRows.GroupBy(r => (r.MatchedTokenCount, r.SourcePriority)))
            {
                foreach (var batch in tier.Chunk(DetailFetchBatchSize))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    candidates.AddRange(await FetchDetailPagesAsync(client, batch, targetLangCodes, requestedIso, cancellationToken)
                        .ConfigureAwait(false));
                }

                if (candidates.Count > 0)
                    break;
            }
        }
        else
        {
            candidates.AddRange(await FetchDetailPagesAsync(client, rankedRows.Take(DetailFetchBatchSize), targetLangCodes, requestedIso, cancellationToken)
                .ConfigureAwait(false));
            if (candidates.Count == 0)
            {
                candidates.AddRange(await FetchDetailPagesAsync(client, rankedRows.Skip(DetailFetchBatchSize).Take(FallbackDetailFetchCount), targetLangCodes, requestedIso, cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        return candidates
            .OrderByDescending(c => c.Row.MatchedTokenCount)
            .ThenBy(c => preferChineseSources ? c.Row.SourcePriority : 0)
            .ThenBy(c => !preferChineseSources && c.Row.IsBot)
            .ThenBy(c => c.LangPriority)
            .ThenByDescending(c => c.Row.HasThumbsUp)
            .ThenByDescending(c => c.Row.Downloads)
            .ThenBy(c => c.Row.IsBot)
            .ThenByDescending(c => c.Row.JaccardSimilarity)
            .Select(c => c.Info)
            .DistinctBy(info => info.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static int GetSourcePriority(string rowText)
    {
        // The site's explicit source label wins over .ja/.en in the release name.
        var source = TranslationSourceRegex.Match(rowText);
        if (!source.Success)
            return 3;

        return source.Groups[1].Value.Trim().ToLowerInvariant() switch
        {
            "chinese" => TransubChineseRegex.IsMatch(rowText) ? 0 : 1,
            "japanese" => 2,
            _ => 4,
        };
    }

    private static bool MatchesJavCode(string query, string title)
    {
        var code = JavCodeQueryRegex.Match(query);
        if (!code.Success)
            return true;

        var prefix = code.Groups["prefix"].Value;
        var prefixPattern = prefix.StartsWith("fc2", StringComparison.OrdinalIgnoreCase)
            ? @"fc2(?:[\s._-]*ppv)?"
            : Regex.Escape(prefix);
        var number = code.Groups["number"].Value;
        return Regex.IsMatch(title,
            $@"(?<![a-z0-9]){prefixPattern}[\s._-]*{number}(?![a-z0-9])",
            RegexOptions.IgnoreCase);
    }

    private async Task<List<SubtitleCandidate>> FetchDetailPagesAsync(
        HttpClient client,
        IEnumerable<SearchRow> rows,
        string[] targetLangCodes,
        string requestedIso,
        CancellationToken cancellationToken)
    {
        var tasks = rows.Select(async row =>
        {
            try
            {
                var pageUrl = $"{BaseUrl}/{row.RelUrl.TrimStart('/')}";
                var pageHtml = await GetStringThrottledAsync(client, pageUrl, cancellationToken).ConfigureAwait(false);

                var srtLinks = Regex.Matches(pageHtml, @"href=""(/subs/\d+/[^""]+\.srt)""")
                    .Cast<Match>()
                    .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var pageResults = new List<SubtitleCandidate>();
                foreach (var srtUrl in srtLinks)
                {
                    var detectedLang = ExtractLangSuffix(srtUrl);
                    if (detectedLang == null) continue;

                    var langPriority = GetLanguagePriority(detectedLang, targetLangCodes);
                    if (langPriority == int.MaxValue) continue;

                    var isoLang = ReverseLangMap.TryGetValue(detectedLang, out var iso) ? iso : requestedIso;
                    var displayName = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(srtUrl));
                    var fullUrl = BaseUrl + srtUrl;

                    pageResults.Add(new SubtitleCandidate(
                        row,
                        langPriority,
                        new RemoteSubtitleInfo
                        {
                            Id = EncodeId(fullUrl),
                            Name = displayName,
                            ThreeLetterISOLanguageName = isoLang,
                            Format = "srt",
                            ProviderName = Name,
                            Forced = false,
                            HearingImpaired = false,
                        }));
                }
                return pageResults;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SubtitleCat: error fetching {Url}", row.RelUrl);
                return Enumerable.Empty<SubtitleCandidate>();
            }
        });

        var allResults = await Task.WhenAll(tasks).ConfigureAwait(false);
        return allResults.SelectMany(r => r).ToList();
    }

    private static List<SearchRow> ParseSearchRows(string searchHtml, string query)
    {
        var queryTokens = TokenizeNormalized(query);
        var rows = new List<SearchRow>();

        foreach (Match tr in TableRowRegex.Matches(searchHtml))
        {
            var rowHtml = tr.Groups[1].Value;
            var anchor = SearchAnchorRegex.Match(rowHtml);
            if (!anchor.Success)
                continue;

            var relUrl = WebUtility.HtmlDecode(anchor.Groups[1].Value);
            var slug = Uri.UnescapeDataString(WebUtility.HtmlDecode(anchor.Groups[3].Value));
            var rawTitle = StripHtmlTags(WebUtility.HtmlDecode(anchor.Groups[4].Value));
            var title = string.IsNullOrWhiteSpace(rawTitle) ? slug : rawTitle;

            var isBot = rowHtml.Contains("++BOT++", StringComparison.OrdinalIgnoreCase)
                || relUrl.Contains("%2B%2BBOT%2B%2B", StringComparison.OrdinalIgnoreCase);
            var hasThumbsUp = rowHtml.Contains("👍", StringComparison.Ordinal)
                || rowHtml.Contains("Rated good by users", StringComparison.OrdinalIgnoreCase);

            var downloads = 0;
            var dlMatch = DownloadsMetricRegex.Match(rowHtml);
            if (dlMatch.Success)
            {
                var numeric = dlMatch.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal);
                _ = int.TryParse(numeric, out downloads);
            }

            var (matchedCount, jaccard) = ScoreTitleMatch(queryTokens, title);
            var rowText = StripHtmlTags(WebUtility.HtmlDecode(rowHtml));
            rows.Add(new SearchRow(relUrl, title, GetSourcePriority(rowText), isBot, hasThumbsUp, downloads, matchedCount, jaccard));
        }

        if (rows.Count == 0)
        {
            foreach (Match anchor in SearchAnchorRegex.Matches(searchHtml))
            {
                var relUrl = WebUtility.HtmlDecode(anchor.Groups[1].Value);
                var slug = Uri.UnescapeDataString(WebUtility.HtmlDecode(anchor.Groups[3].Value));
                var rawTitle = StripHtmlTags(WebUtility.HtmlDecode(anchor.Groups[4].Value));
                var title = string.IsNullOrWhiteSpace(rawTitle) ? slug : rawTitle;
                var isBot = title.Contains("++BOT++", StringComparison.OrdinalIgnoreCase)
                    || relUrl.Contains("%2B%2BBOT%2B%2B", StringComparison.OrdinalIgnoreCase);
                var (matchedCount, jaccard) = ScoreTitleMatch(queryTokens, title);
                var sourceText = $"{title} {WebUtility.HtmlDecode(anchor.Groups["source"].Value)}";
                rows.Add(new SearchRow(relUrl, title, GetSourcePriority(sourceText), isBot, false, 0, matchedCount, jaccard));
            }
        }

        return rows
            .Where(r => MatchesJavCode(query, r.Title))
            // Equivalent code spellings (ATID683 / ATID-683 / ATID 683) are equally exact.
            .Select(r => JavCodeQueryRegex.IsMatch(query) ? r with { MatchedTokenCount = queryTokens.Count } : r)
            .DistinctBy(r => r.RelUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string StripHtmlTags(string text) =>
        MultiSpace.Replace(HtmlTagRegex.Replace(text, " "), " ").Trim();

    private static HashSet<string> TokenizeNormalized(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var decoded = WebUtility.HtmlDecode(text);
        var normalized = decoded
            .Replace('.', ' ')
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Replace('(', ' ')
            .Replace(')', ' ')
            .Replace('[', ' ')
            .Replace(']', ' ')
            .Replace('【', ' ')
            .Replace('】', ' ');

        return normalized
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
    }

    private static (int MatchedCount, double Jaccard) ScoreTitleMatch(HashSet<string> queryTokens, string title)
    {
        if (queryTokens.Count == 0)
            return (0, 0);

        var titleTokens = TokenizeNormalized(title);
        if (titleTokens.Count == 0)
            return (0, 0);

        var matched = 0;
        foreach (var token in queryTokens)
        {
            if (titleTokens.Contains(token))
                matched++;
        }

        var union = queryTokens.Count + titleTokens.Count - matched;
        var jaccard = union > 0 ? (double)matched / union : 0;
        return (matched, jaccard);
    }

    private static int GetLanguagePriority(string detectedLang, string[] targetLangCodes)
    {
        for (var i = 0; i < targetLangCodes.Length; i++)
        {
            if (string.Equals(detectedLang, targetLangCodes[i], StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return int.MaxValue;
    }

    private async Task<HttpResponseMessage> SendThrottledAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitForRequestSlotAsync(cancellationToken).ConfigureAwait(false);

            var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                _logger.LogWarning("SubtitleCat rate-limited ({StatusCode}) for {Url}", (int)response.StatusCode, url);
            }

            response.EnsureSuccessStatusCode();
            return response;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<string> GetStringThrottledAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        using var response = await SendThrottledAsync(client, url, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForRequestSlotAsync(CancellationToken cancellationToken)
    {
        await _paceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var minIntervalTicks = MinRequestIntervalMs * Stopwatch.Frequency / 1000;
            var now = Stopwatch.GetTimestamp();
            if (_nextRequestTimestamp > now)
            {
                var delayMs = (int)((_nextRequestTimestamp - now) * 1000 / Stopwatch.Frequency);
                if (delayMs > 0)
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                now = Stopwatch.GetTimestamp();
            }

            _nextRequestTimestamp = now + minIntervalTicks;
        }
        finally
        {
            _paceGate.Release();
        }
    }

    private static string? ExtractLangSuffix(string srtUrl)
    {
        var match = Regex.Match(srtUrl, @"-([a-z]{2}(?:-[a-zA-Z0-9]+)?)\.srt$", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        var url = DecodeId(id);
        _logger.LogDebug("SubtitleCat downloading: {Url}", url);

        using var client = CreateHttpClient();

        var langSuffix = ExtractLangSuffix(url);
        var language = langSuffix != null && ReverseLangMap.TryGetValue(langSuffix, out var iso) ? iso : string.Empty;

        using var response = await SendThrottledAsync(client, url, cancellationToken).ConfigureAwait(false);
        var buffer = new MemoryStream();
        await response.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        buffer.Position = 0;

        if (buffer.Length > 0 && _automatedResultIndex.TryRemove(id, out var automatedEntry))
        {
            var nowMs = Environment.TickCount64;
            if (automatedEntry.ExpiresAtMs >= nowMs)
            {
                _recentAutomatedDownloads[automatedEntry.MediaKey] = nowMs + RecentAutomatedDownloadTtlMs;
            }
        }

        _logger.LogInformation(
            "SubtitleCat downloaded {FileName} ({Lang}, {Bytes} bytes)",
            Path.GetFileName(url),
            string.IsNullOrEmpty(language) ? "unknown" : language,
            buffer.Length);

        return new SubtitleResponse
        {
            Format = "srt",
            Language = language,
            Stream = buffer,
        };
    }

    private static string CanonicalizeLanguage(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
            return "eng";

        var trimmed = iso.Trim();
        return trimmed.Equals("chi", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zho", StringComparison.OrdinalIgnoreCase)
            ? "zho"
            : trimmed.ToLowerInvariant();
    }

    private static string BuildMediaDedupeKey(SubtitleSearchRequest request, string canonicalLang)
    {
        var mediaIdentity = !string.IsNullOrWhiteSpace(request.MediaPath)
            ? request.MediaPath
            : $"{request.Name}|{request.SeriesName}|{request.ParentIndexNumber}|{request.IndexNumber}";
        return $"{canonicalLang}|{mediaIdentity}";
    }

    private bool IsRecentlyDownloaded(string mediaKey)
    {
        if (!_recentAutomatedDownloads.TryGetValue(mediaKey, out var expiresAtMs))
            return false;

        if (expiresAtMs >= Environment.TickCount64)
            return true;

        _recentAutomatedDownloads.TryRemove(mediaKey, out _);
        return false;
    }

    private void PruneExpiredAutomatedState()
    {
        if (_automatedResultIndex.Count <= 256 && _recentAutomatedDownloads.Count <= 256)
            return;

        var nowMs = Environment.TickCount64;
        foreach (var pair in _automatedResultIndex)
        {
            if (pair.Value.ExpiresAtMs < nowMs)
                _automatedResultIndex.TryRemove(pair.Key, out _);
        }

        foreach (var pair in _recentAutomatedDownloads)
        {
            if (pair.Value < nowMs)
                _recentAutomatedDownloads.TryRemove(pair.Key, out _);
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
        _paceGate.Dispose();
    }

    private sealed record SearchRow(
        string RelUrl,
        string Title,
        int SourcePriority,
        bool IsBot,
        bool HasThumbsUp,
        int Downloads,
        int MatchedTokenCount,
        double JaccardSimilarity);

    private sealed record SubtitleCandidate(
        SearchRow Row,
        int LangPriority,
        RemoteSubtitleInfo Info);
}
