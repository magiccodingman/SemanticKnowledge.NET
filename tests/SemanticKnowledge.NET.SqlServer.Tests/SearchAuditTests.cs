using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OnnxTextEmbeddings;
using SemanticKnowledge.SqlServer;

namespace SemanticKnowledge.SqlServer.Tests;

public sealed class SearchAuditTests
{
    [Fact]
    public async Task Prefilter_and_postfilter_agree_and_stage_budgets_and_explicit_scopes_are_preserved()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_SQLSERVER");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var schemaName = $"sk_audit_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddSemanticKnowledge().UseSqlServer(options => { options.ConnectionString = connectionString!; options.Schema = schemaName; });
        services.AddSingleton<IKnowledgeEmbeddingProvider, AuditEmbeddingProvider>();
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
        await store.InitializeAsync(ct);
        try
        {
            // ASCII filter folding must be independent of the stored text column's locale.
            await using (var localeConnection = new SqlConnection(connectionString))
            {
                await localeConnection.OpenAsync(ct);
                await using var locale = new SqlCommand($"ALTER TABLE [{schemaName}].[sk_document_values] ALTER COLUMN text_value nvarchar(max) COLLATE Turkish_CI_AS NULL", localeConnection);
                await locale.ExecuteNonQueryAsync(ct);
            }
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Audit", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Audit collection", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("audit")
                .Text(KnowledgeSystemFields.Body, 20, SemanticMode.Chunked).Text("status").Int64("version").Decimal("amount").GuidField("identifier").Build();
            await store.EnsureSchemaAsync(schema, ct);
            // SQL uniqueidentifier prioritizes different bytes from Guid.CompareTo.
            // These values reverse their native SQL and canonical Guid order.
            var guidLow = Guid.Parse("00000001-0000-0000-0000-ffffffffffff");
            var guidHigh = Guid.Parse("00000002-0000-0000-0000-000000000000");
            Assert.True(guidLow.CompareTo(guidHigh) < 0);
            Assert.True(new SqlGuid(guidLow).CompareTo(new SqlGuid(guidHigh)) > 0);
            var active = await Put("needle active", "Active", true, 1.0000000000000000000000000001m, 2, identifier: guidLow);
            var inactive = await Put("needle inactive", "Inactive", false, 1m, 1, identifier: guidHigh);
            var missing = await Put("needle missing", null, false, -0.0000000000000000000000000001m, null, omitStatus: true);
            var nullText = await Put("needle null", null, false, 0m, null);
            var trailing = await Put("needle space", "Active ", false, decimal.MaxValue, 3);
            await Eventually(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical().Take(100), 5);
            (KnowledgeFilter Filter, Guid[] Expected)[] cases =
            [
                (KnowledgeFilters.Eq("status", KnowledgeValue.From("active")), [active]),
                (KnowledgeFilters.Ne("status", KnowledgeValue.From("active")), [inactive, missing, nullText, trailing]),
                (KnowledgeFilters.In("status"), []),
                (KnowledgeFilters.In("status", KnowledgeValue.From(1L), KnowledgeValue.From("ACTIVE")), [active]),
                (KnowledgeFilters.IsNull("status"), [missing]),
                (KnowledgeFilters.IsNotNull("status"), [active, inactive, nullText, trailing]),
                (KnowledgeFilters.Eq("status", KnowledgeValue.From((string?)null)), [nullText]),
                (KnowledgeFilters.In("status", KnowledgeValue.From((string?)null), KnowledgeValue.From("active")), [active, nullText]),
                (KnowledgeFilters.Lt("status", KnowledgeValue.From((string?)null)), []),
                (KnowledgeFilters.Gt("status", KnowledgeValue.From("Active")), [inactive, trailing]),
                (KnowledgeFilters.Lt("status", KnowledgeValue.From("_")), [active, inactive, trailing]),
                (KnowledgeFilters.Ne("status", KnowledgeValue.From(1L)), [active, inactive, missing, nullText, trailing]),
                (KnowledgeFilters.Eq(KnowledgeSystemFields.Title, KnowledgeValue.From("NEEDLE ACTIVE")), [active]),
                (KnowledgeFilters.HasTag("approved"), [active]),
                (KnowledgeFilters.Not(KnowledgeFilters.HasTag("approved")), [inactive, missing, nullText, trailing]),
                (KnowledgeFilters.Eq("amount", KnowledgeValue.From(1.0000000000000000000000000001m)), [active]),
                (KnowledgeFilters.Gt("amount", KnowledgeValue.From(1m)), [active, trailing]),
                (KnowledgeFilters.Lt("amount", KnowledgeValue.From(0m)), [missing]),
                (KnowledgeFilters.Ne("version", KnowledgeValue.From(2L)), [inactive, missing, nullText, trailing]),
                (KnowledgeFilters.Eq("identifier", KnowledgeValue.From(guidLow)), [active]),
                (KnowledgeFilters.Lt("identifier", KnowledgeValue.From(guidHigh)), [active]),
                (KnowledgeFilters.Lte("identifier", KnowledgeValue.From(guidLow)), [active]),
                (KnowledgeFilters.Gt("identifier", KnowledgeValue.From(guidLow)), [inactive]),
                (KnowledgeFilters.Gte("identifier", KnowledgeValue.From(guidHigh)), [inactive]),
                (KnowledgeFilters.And(), [active, inactive, missing, nullText, trailing]),
                (KnowledgeFilters.Or(), [])
            ];
            foreach (var item in cases)
            {
                var pre = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical().Where(item.Filter).Take(100), ct);
                var post = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical().PostWhere(item.Filter).Take(100), ct);
                Assert.Equal(item.Expected.Order().ToArray(), pre.Select(hit => hit.DocumentId).Order().ToArray());
                Assert.Equal(item.Expected.Order().ToArray(), post.Select(hit => hit.DocumentId).Order().ToArray());
            }

            var absent = Guid.NewGuid();
            Assert.Empty(await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical().Scoped([absent]), ct));
            Assert.Empty(await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical().Scoped([absent]).Smart(), ct));

            await Put("budgetterm title", "Active", false, 0m, 1, body: "unrelated");
            await Put("different title", "Active", false, 0m, 1, body: "budgetterm body");
            await Eventually(KnowledgeSearchQuery.Create(kb.Id, "budgetterm").Lexical(KnowledgeSearchField.Title(), KnowledgeSearchField.Body()).Take(10), 2);
            var bounded = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "budgetterm")
                .Add(KnowledgeRetrievalStage.Lexical(KnowledgeSearchField.Title(), KnowledgeSearchField.Body()).Candidates(1)).Take(10), ct);
            Assert.Single(bounded);

            async Task<Guid> Put(string title, string? status, bool approved, decimal amount, long? version, bool omitStatus = false, string body = "needle body", Guid? identifier = null)
            {
                var values = new Dictionary<string, KnowledgeValue> { [KnowledgeSystemFields.Body] = KnowledgeValue.From(body), ["amount"] = KnowledgeValue.From(amount) };
                if (!omitStatus) values["status"] = KnowledgeValue.From(status);
                if (version is { } number) values["version"] = KnowledgeValue.From(number);
                if (identifier is { } guid) values["identifier"] = KnowledgeValue.From(guid);
                return await store.UpsertDocumentAsync(new KnowledgeDocumentInput
                { KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = title, Tags = approved ? ["Approved"] : [], Values = values }, ct);
            }
            async Task Eventually(KnowledgeSearchQuery query, int expected)
            {
                IReadOnlyList<KnowledgeSearchHit> hits = [];
                for (var attempt = 0; attempt < 60; attempt++)
                {
                    hits = await store.SearchAsync(query, ct);
                    if (hits.Count == expected) return;
                    await Task.Delay(100, ct);
                }
                Assert.Equal(expected, hits.Count);
            }
        }
        finally
        {
            await store.ResetAsync(ct);
        }
    }

    private sealed class AuditEmbeddingProvider : IKnowledgeEmbeddingProvider
    {
        private static readonly EmbeddingIdentity Identity = new() { ModelId = "audit", SourceRevision = "v1", EmbeddingSpaceFingerprint = "audit-space-v1", IsNormalized = true };
        public Task<KnowledgeEmbeddingProviderInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new KnowledgeEmbeddingProviderInfo
        {
            Provider = "test", ModelId = Identity.ModelId, SourceRevision = Identity.SourceRevision, EmbeddingSpaceFingerprint = Identity.EmbeddingSpaceFingerprint,
            NativeDimensions = 4, OutputDimensions = 4, SupportsTokenCounting = true, SupportsChunkedDocuments = true
        });
        public Task<QueryEmbedding> EmbedQueryAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(new QueryEmbedding
        {
            Vector = EmbeddingVector.FromFloat32([1f, 0f, 0f, 0f]), Identity = Identity, SourceTokenCount = 1, InputTokenCount = 1
        });
        public Task<IReadOnlyList<TextEmbedding>> EmbedDocumentAsync(string text, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<TextEmbedding> result = [new TextEmbedding
            {
                Vector = EmbeddingVector.FromFloat32([1f, 0f, 0f, 0f]), Identity = Identity, Text = text,
                Source = new EmbeddingSource { DocumentTokenCount = 1, CharacterRange = new Utf16TextRange(0, text.Length), TokenRange = new TokenRange(0, 1), TokenCount = 1, TokenCapacity = 1 },
                Chunk = new EmbeddingChunkInfo { Index = 0, Count = 1, BoundaryKind = ChunkBoundaryKind.WholeDocument, InputTokenCount = 1 }
            }];
            return Task.FromResult(result);
        }
        public Task<int?> TryCountTokensAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult<int?>(1);
    }
}
