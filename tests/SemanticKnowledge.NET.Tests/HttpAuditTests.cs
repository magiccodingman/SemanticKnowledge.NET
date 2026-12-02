using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SemanticKnowledge.Http;

namespace SemanticKnowledge.Tests;

public sealed class HttpAuditTests
{
    [Theory]
    [InlineData("{\"embedding\":[0.1,0.2]}")]
    [InlineData("{\"data\":[{\"embedding\":[0.1,0.2]}]}")]
    [InlineData("{\"Embedding\":[0.1,0.2]}")]
    public async Task Embeddings_use_lowercase_wire_names_and_accept_both_supported_response_shapes(string json)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new TrackedContent(json) });
        using var provider = Build(handler);
        var query = await provider.GetRequiredService<IKnowledgeEmbeddingProvider>().EmbedQueryAsync("hello", TestContext.Current.CancellationToken);
        Assert.Equal(2, query.Vector.Dimensions);
        using var request = JsonDocument.Parse(Assert.Single(handler.Requests));
        Assert.Equal("audit-model", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("hello", request.RootElement.GetProperty("input").GetString());
        Assert.False(request.RootElement.TryGetProperty("Model", out _));
        Assert.All(handler.Contents, content => Assert.True(content.Disposed));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task Permanent_failures_are_not_retried_and_the_response_is_disposed(int status)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new TrackedContent("bad request") });
        using var provider = Build(handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetRequiredService<IKnowledgeEmbeddingProvider>().EmbedQueryAsync("hello", TestContext.Current.CancellationToken));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Single(handler.Requests);
        Assert.True(Assert.Single(handler.Contents).Disposed);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Transient_status_retries_are_bounded_and_responses_are_disposed(int status)
    {
        var handler = new RecordingHandler(attempt => new HttpResponseMessage(attempt == 1 ? (HttpStatusCode)status : HttpStatusCode.OK)
        { Content = new TrackedContent(attempt == 1 ? "retry" : "{\"embedding\":[0.1,0.2]}") });
        using var provider = Build(handler);
        await provider.GetRequiredService<IKnowledgeEmbeddingProvider>().EmbedQueryAsync("hello", TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Contents, content => Assert.True(content.Disposed));
    }

    [Fact]
    public async Task Token_count_property_is_required_and_lowercase_counts_are_preserved()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new TrackedContent("{\"tokens\":23}") });
        using var provider = Build(handler, tokenizer: true);
        Assert.Equal(23, await provider.GetRequiredService<IKnowledgeEmbeddingProvider>().TryCountTokensAsync("hello", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Missing_token_count_fails_instead_of_silently_returning_zero()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new TrackedContent("{}") });
        using var provider = Build(handler, tokenizer: true);
        await Assert.ThrowsAsync<JsonException>(() => provider.GetRequiredService<IKnowledgeEmbeddingProvider>().TryCountTokensAsync("hello", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Nonempty_input_requires_a_positive_reported_token_count(int count)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new TrackedContent($"{{\"tokens\":{count}}}") });
        using var provider = Build(handler, tokenizer: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IKnowledgeEmbeddingProvider>().TryCountTokensAsync("hello", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_never_starts_a_retry()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new TrackedContent("retry") });
        using var provider = Build(handler);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetRequiredService<IKnowledgeEmbeddingProvider>().EmbedQueryAsync("hello", cancelled.Token));
        Assert.Empty(handler.Requests);
    }

    private static ServiceProvider Build(RecordingHandler handler, bool tokenizer = false)
    {
        var services = new ServiceCollection();
        services.AddSemanticKnowledge().UseHttpEmbeddings(options =>
        {
            options.Endpoint = new Uri("https://unit.invalid/embedding");
            options.ModelId = "audit-model";
            options.SpaceId = "audit-space";
            options.Dimensions = 2;
            options.MaxRetries = 1;
            if (tokenizer) options.TokenCountEndpoint = new Uri("https://unit.invalid/tokens");
        });
        services.AddSingleton<HttpClient>(_ => new HttpClient(handler));
        return services.BuildServiceProvider();
    }

    private sealed class RecordingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<TrackedContent> Contents { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var response = respond(Requests.Count);
            if (response.Content is TrackedContent content) Contents.Add(content);
            return response;
        }
    }

    private sealed class TrackedContent(string value) : StringContent(value, Encoding.UTF8, "application/json")
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
