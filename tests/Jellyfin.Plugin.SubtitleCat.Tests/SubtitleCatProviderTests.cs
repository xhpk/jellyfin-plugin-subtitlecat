using System.Net;
using System.Text;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.SubtitleCat.Tests;

public class SubtitleCatProviderTests
{
    private readonly ITestOutputHelper _output;

    public SubtitleCatProviderTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(@"/media/movies/example.com@The.Matrix.1999.1080p.strm", "The Matrix 1999")]
    [InlineData(@"D:\media\ads.example.org@Sample-101.mp4", "Sample 101")]
    [InlineData(@"a.com@b.com@Sample-101.strm", "Sample 101")]
    [InlineData(@"site.com@Power.Ballad.2026.1080p.AMZN.WEB-DL.mkv", "Power Ballad 2026")]
    [InlineData(@"site.com@Show.Name.S01E02.1080p.WEB-DL.mkv", "Show Name S01E02")]
    [InlineData(@"Power.Ballad.2026.1080p.AMZN.WEB-DL.mkv", "Power Ballad 2026")]
    [InlineData(@"Show.Name.S01E02.1080p.mkv", "Show Name S01E02")]
    [InlineData(@"MovieName@.mkv", "MovieName@")]
    [InlineData(@"site.com@   .mkv", "site com@")]
    public void QueryFromFileName_StripsAdPrefixAndNormalizes(string mediaPath, string expected)
    {
        var actual = SubtitleCatProvider.QueryFromFileName(mediaPath);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildQueries_UsesStrippedFileNameFirst_ThenMetadataFallback()
    {
        var request = new SubtitleSearchRequest
        {
            MediaPath = @"/media/movies/example.com@The.Matrix.1999.1080p.strm",
            ContentType = VideoContentType.Movie,
            Name = "黑客帝国",
            ProductionYear = 1999,
        };

        var queries = SubtitleCatProvider.BuildQueries(request);

        Assert.Equal(2, queries.Count);
        Assert.Equal("The Matrix 1999", queries[0]);
        Assert.Equal("黑客帝国 1999", queries[1]);
    }

    [Fact]
    public async Task SearchAndDownload_StripsAdPrefixInRequestUrl_AndReturnsMatchingSubtitles()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);

            if (url.Contains("index.php?search="))
            {
                const string searchHtml = """
                    <html><body>
                    <a href="subs/12345/The-Matrix-1999.html">The Matrix 1999</a>
                    </body></html>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(searchHtml, Encoding.UTF8, "text/html")
                };
            }

            if (url.EndsWith("/subs/12345/The-Matrix-1999.html"))
            {
                const string pageHtml = """
                    <html><body>
                    <a href="/subs/12345/The-Matrix-1999-zh-CN.srt">Chinese (Simplified)</a>
                    <a href="/subs/12345/The-Matrix-1999-en.srt">English</a>
                    </body></html>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pageHtml, Encoding.UTF8, "text/html")
                };
            }

            if (url.EndsWith("/subs/12345/The-Matrix-1999-zh-CN.srt"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("1\n00:00:01,000 --> 00:00:02,000\n测试字幕\n", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = new SubtitleCatProvider(
            NullLogger<SubtitleCatProvider>.Instance,
            new StubHttpClientFactory(handler));

        var request = new SubtitleSearchRequest
        {
            MediaPath = @"/media/movies/example.com@The.Matrix.1999.1080p.strm",
            ContentType = VideoContentType.Movie,
            Name = "黑客帝国",
            ProductionYear = 1999,
            Language = "zho",
        };

        var results = (await provider.Search(request, CancellationToken.None)).ToList();

        Assert.Contains("https://www.subtitlecat.com/index.php?search=The%20Matrix%201999", requestedUrls);
        Assert.Single(results);
        Assert.Equal("The-Matrix-1999-zh-CN", results[0].Name);
        Assert.Equal("zho", results[0].ThreeLetterISOLanguageName);
        Assert.Equal("srt", results[0].Format);

        var downloaded = await provider.GetSubtitles(results[0].Id, CancellationToken.None);
        Assert.Equal("srt", downloaded.Format);
        Assert.Equal("zho", downloaded.Language);
        using var reader = new StreamReader(downloaded.Stream);
        var srtContent = await reader.ReadToEndAsync();
        Assert.Contains("测试字幕", srtContent);
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task LiveSearch_SubtitleCat_ReturnsResultsForPrefixedStrm()
    {
        using var handler = new HttpClientHandler();
        var provider = new SubtitleCatProvider(
            NullLogger<SubtitleCatProvider>.Instance,
            new StubHttpClientFactory(handler, disposeHandler: false));

        var request = new SubtitleSearchRequest
        {
            MediaPath = @"/media/movies/example.com@The.Matrix.1999.1080p.strm",
            ContentType = VideoContentType.Movie,
            Name = "黑客帝国",
            ProductionYear = 1999,
            Language = "zho",
        };

        var results = (await provider.Search(request, CancellationToken.None)).ToList();
        _output.WriteLine($"Live search returned {results.Count} subtitle(s).");
        foreach (var item in results.Take(5))
        {
            _output.WriteLine($"- {item.Name} [{item.ThreeLetterISOLanguageName}]");
        }

        Assert.NotEmpty(results);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        private readonly bool _disposeHandler;

        public StubHttpClientFactory(HttpMessageHandler handler, bool disposeHandler = false)
        {
            _handler = handler;
            _disposeHandler = disposeHandler;
        }

        public HttpClient CreateClient(string name) => new(_handler, _disposeHandler);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
