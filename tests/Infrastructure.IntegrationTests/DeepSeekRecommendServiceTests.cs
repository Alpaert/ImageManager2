using System.Net;
using System.Text;
using System.Text.Json;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Services;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class DeepSeekRecommendServiceTests
{
    private static List<TagMapping> SampleMappings() =>
    [
        new() { EnglishName = "1girl", ChineseName = "女孩" },
        new() { EnglishName = "blue_sky", ChineseName = "蓝天" },
        new() { EnglishName = "sketch", ChineseName = "" }
    ];

    [Fact]
    public async Task RecommendAsync_ValidatesApiKeyAndEmptyTagMappingsWithoutNetworkCall()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("Should not issue HTTP call on invalid input."));
        var service = new DeepSeekRecommendService(handler);

        Assert.False(service.IsAvailable);
        var noKey = await service.RecommendAsync("蓝天下的女孩", SampleMappings());
        Assert.Contains("未设置 API Key", noKey);

        service.SetApiKey("sk-test-key");
        Assert.True(service.IsAvailable);
        var noTags = await service.RecommendAsync("蓝天下的女孩", []);
        Assert.Contains("本地标签库为空", noTags);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task RecommendAsync_SendsBearerHeaderAndPromptsAndTrimsChoiceContent()
    {
        string? capturedAuth = null;
        string? capturedBody = null;
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var payload = """
                {
                  "choices": [
                    { "message": { "content": "  1girl blue_sky -sketch → 女孩 蓝天 排除草图  \n" } }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        var service = new DeepSeekRecommendService(handler);
        service.SetApiKey("sk-secret-123");

        var reply = await service.RecommendAsync("  蓝天下的女孩  ", SampleMappings());

        Assert.Equal("1girl blue_sky -sketch → 女孩 蓝天 排除草图", reply);
        Assert.Equal("https://api.deepseek.com/chat/completions", capturedUri?.ToString());
        Assert.Equal("Bearer sk-secret-123", capturedAuth);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("deepseek-chat", doc.RootElement.GetProperty("model").GetString());
        var userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("蓝天下的女孩", userMsg);
        Assert.Contains("1girl → 女孩", userMsg);
        Assert.Contains("  sketch", userMsg);
        Assert.DoesNotContain("sketch →", userMsg);
    }

    [Fact]
    public async Task RecommendAsync_TruncatesLongHttpErrorBody()
    {
        var longError = new string('E', 500);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(longError, Encoding.UTF8, "text/plain")
            }));

        var service = new DeepSeekRecommendService(handler);
        service.SetApiKey("sk-test");

        var result = await service.RecommendAsync("query", SampleMappings());
        Assert.StartsWith("API 请求失败 (HTTP 429): ", result);
        Assert.EndsWith("...", result);
        Assert.True(result.Length < 340);
    }

    [Fact]
    public async Task RecommendAsync_ReturnsFallbackWhenChoiceContentIsNullOrThrowsOnMalformedJson()
    {
        var nullHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":null}}]}""", Encoding.UTF8, "application/json")
            }));
        var service = new DeepSeekRecommendService(nullHandler);
        service.SetApiKey("sk-test");
        Assert.Equal("（AI 返回为空）", await service.RecommendAsync("query", SampleMappings()));

        var badJsonHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{invalid-json", Encoding.UTF8, "application/json")
            }));
        var service2 = new DeepSeekRecommendService(badJsonHandler);
        service2.SetApiKey("sk-test");
        var err = await service2.RecommendAsync("query", SampleMappings());
        Assert.StartsWith("请求异常:", err);
    }

    [Fact]
    public async Task RecommendAsync_ForwardsCancellationToken()
    {
        var handler = new StubHttpMessageHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var service = new DeepSeekRecommendService(handler);
        service.SetApiKey("sk-test");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RecommendAsync("query", SampleMappings(), cts.Token));
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return responder(request, cancellationToken);
        }
    }
}
