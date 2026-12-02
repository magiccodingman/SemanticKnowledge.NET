using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OnnxTextEmbeddings;
using SemanticKnowledge.SqlServer;

namespace SemanticKnowledge.SqlServer.Tests;

public sealed class StorageAuditRegressionTests
{
    [Fact]
    public async Task Independent_lexical_initializers_share_the_database_catalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_SQLSERVER");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var firstSchema = $"SKFullText_{Guid.NewGuid():N}";
        var secondSchema = $"SKFullText_{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand($"CREATE SCHEMA [{firstSchema}];", connection);
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = $"CREATE SCHEMA [{secondSchema}];";
        await command.ExecuteNonQueryAsync(ct);

        try
        {
            await using var first = Build(firstSchema);
            await using var second = Build(secondSchema);
            await using var sameSchema = Build(firstSchema);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initializers = new[] { first, second, sameSchema }.Select(InitializeAsync).ToArray();
            start.SetResult();
            await Task.WhenAll(initializers);

            command.CommandText = """
                SELECT COUNT(*) FROM sys.fulltext_indexes AS i
                JOIN sys.tables AS t ON t.object_id=i.object_id
                JOIN sys.fulltext_catalogs AS c ON c.fulltext_catalog_id=i.fulltext_catalog_id
                WHERE t.schema_id IN (SCHEMA_ID(@first), SCHEMA_ID(@second))
                    AND t.name=N'sk_lexical_sources' AND c.name=N'SemanticKnowledgeSearch';
                """;
            command.Parameters.AddWithValue("@first", firstSchema);
            command.Parameters.AddWithValue("@second", secondSchema);
            Assert.Equal(2, await command.ExecuteScalarAsync(ct));

            async Task InitializeAsync(ServiceProvider services)
            {
                await start.Task.WaitAsync(ct);
                var provider = services.GetRequiredService<IKnowledgeAdvancedSearchProvider>();
                Assert.True(await provider.InitializeAsync(ct));
                Assert.True(provider.LexicalSearchAvailable);
            }
        }
        finally
        {
            command.CommandText = $"""
                DROP TABLE IF EXISTS [{firstSchema}].[sk_lexical_sources], [{firstSchema}].[sk_lexical_index_state],
                    [{secondSchema}].[sk_lexical_sources], [{secondSchema}].[sk_lexical_index_state];
                DROP SCHEMA [{firstSchema}];
                DROP SCHEMA [{secondSchema}];
                """;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        ServiceProvider Build(string schema)
        {
            var services = new ServiceCollection();
            services.AddSemanticKnowledge(options => options.LexicalOnly = true)
                .UseSqlServer(options => { options.ConnectionString = connectionString!; options.Schema = schema; });
            return services.BuildServiceProvider();
        }
    }

    [Fact]
    public async Task Existing_schema_migrates_long_text_exact_decimals_hashes_and_reset_ownership()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_SQLSERVER");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var schemaName = $"SKStorageAudit_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => { options.Embeddings.OutputDimensions = 4; options.Embeddings.Storage = VectorStoragePreference.MaximumPrecision; })
            .UseSqlServer(options => { options.ConnectionString = connectionString!; options.Schema = schemaName; });
        services.AddSingleton<IKnowledgeEmbeddingProvider, StorageEmbeddingProvider>();
        Guid documentId; KnowledgeDocumentInput input; Guid kbId;
        await using (var initial = services.BuildServiceProvider())
        {
            var store = initial.GetRequiredService<ISemanticKnowledgeStore>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("audit", cancellationToken: ct); kbId = kb.Id;
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "documents", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("audit").SetSemanticWeight("title", 100).SetSemanticWeight("description", 0).SetSemanticWeight("tags", 0).Text("body").Decimal("amount").Build();
            await store.EnsureSchemaAsync(schema, ct);
            input = new KnowledgeDocumentInput { KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = "audit entry",
                Values = new Dictionary<string, KnowledgeValue> { ["body"] = KnowledgeValue.From("short"), ["amount"] = KnowledgeValue.From(0.125m) } };
            documentId = await store.UpsertDocumentAsync(input, ct);
            await initial.GetRequiredService<IKnowledgeCatalog>().UpsertKnowledgeBaseAsync(kb with { Tags = ["tagged"] }, ct);
        }
        await using (var legacy = new SqlConnection(connectionString))
        {
            await legacy.OpenAsync(ct);
            await using var downgrade = new SqlCommand($"""
                UPDATE [{schemaName}].[sk_document_values] SET decimal_value=0.125 WHERE field_key=N'amount';
                DROP INDEX ix_sk_mssql_values_decimal_exact ON [{schemaName}].[sk_document_values];
                ALTER TABLE [{schemaName}].[sk_document_values] DROP COLUMN decimal_text,decimal_key;
                ALTER TABLE [{schemaName}].[sk_document_values] ALTER COLUMN text_value nvarchar(4000) NULL;
                UPDATE [{schemaName}].[sk_documents] SET source_hash=REPLICATE('a',64);
                ALTER TABLE [{schemaName}].[sk_documents] ALTER COLUMN source_hash varchar(64) NULL;
                CREATE TABLE [{schemaName}].[user_sentinel](value nvarchar(16)); INSERT INTO [{schemaName}].[user_sentinel] VALUES(N'keep');
                """, legacy);
            await downgrade.ExecuteNonQueryAsync(ct);
        }
        await using var restarted = services.BuildServiceProvider();
        var active = restarted.GetRequiredService<ISemanticKnowledgeStore>();
        Assert.Equal(0.125m, (await active.GetDocumentAsync(documentId, ct))!.Values["amount"].Decimal!.Value);
        var body = new string('x', 100_000);
        foreach (var amount in new[] { decimal.MinValue, 0.0000000000000000000000000001m, 1234567890.123456789m, decimal.MaxValue })
        {
            await active.UpsertDocumentAsync(input with { Id = documentId, Values = new Dictionary<string, KnowledgeValue> { ["body"] = KnowledgeValue.From(body), ["amount"] = KnowledgeValue.From(amount) } }, ct);
            var document = (await active.GetDocumentAsync(documentId, ct))!;
            Assert.Equal(body, document.Values["body"].Text);
            Assert.Equal(amount, document.Values["amount"].Decimal!.Value);
            Assert.True(document.SourceHash!.Length > 64);
            var hits = await active.SearchAsync("audit entry", new KnowledgeSearchRequest { KnowledgeBaseId = kbId, Filter = KnowledgeFilters.Eq("amount", KnowledgeValue.From(amount)) }, ct);
            Assert.Equal(documentId, Assert.Single(hits).DocumentId);
        }
        Assert.Empty(await active.SearchAsync("audit entry", new KnowledgeSearchRequest { KnowledgeBaseId = kbId, Mode = KnowledgeSearchMode.Scoped, CollectionIds = [Guid.NewGuid()], IncludeDescendants = true }, ct));
        await active.ResetAsync(ct);
        await using var inspect = new SqlConnection(connectionString); await inspect.OpenAsync(ct);
        await using var verify = new SqlCommand($"SELECT value FROM [{schemaName}].[user_sentinel]", inspect);
        Assert.Equal("keep", await verify.ExecuteScalarAsync(ct));
        verify.CommandText = "SELECT count(*) FROM sys.tables WHERE schema_id=SCHEMA_ID(@schema) AND name IN ('sk_store_metadata','sk_knowledge_base_tags','sk_lexical_index_state','sk_collection_snapshot_baseline')";
        verify.Parameters.AddWithValue("@schema", schemaName);
        Assert.Equal(0, await verify.ExecuteScalarAsync(ct));
        verify.CommandText = $"DROP TABLE [{schemaName}].[user_sentinel]; DROP SCHEMA [{schemaName}]";
        await verify.ExecuteNonQueryAsync(ct);
    }


    [Fact]
    public async Task External_identity_migration_preserves_duplicate_and_overlong_legacy_rows_until_explicit_repair()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_SQLSERVER");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var schemaName = $"SKIdentityAudit_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => { options.Embeddings.OutputDimensions = 4; options.Embeddings.Storage = VectorStoragePreference.MaximumPrecision; })
            .UseSqlServer(options => { options.ConnectionString = connectionString!; options.Schema = schemaName; });
        services.AddSingleton<IKnowledgeEmbeddingProvider, StorageEmbeddingProvider>();
        var duplicateCollectionId = Guid.NewGuid(); var duplicateDocumentId = Guid.NewGuid();
        KnowledgeBaseRecord kb = null!; KnowledgeCollectionRecord collection = null!; KnowledgeDocumentInput input = null!;
        Guid documentId = default;
        try
        {
            await using (var initial = services.BuildServiceProvider())
            {
                var store = initial.GetRequiredService<ISemanticKnowledgeStore>();
                kb = await store.GetOrCreateKnowledgeBaseAsync("identity audit", externalId: "kb-key", cancellationToken: ct);
                collection = await store.GetOrCreateCollectionAsync(kb.Id, "documents", externalId: "collection-key", cancellationToken: ct);
                var schema = new KnowledgeSchemaBuilder("identity").SetSemanticWeight("title", 100).SetSemanticWeight("description", 0).SetSemanticWeight("tags", 0).Build();
                await store.EnsureSchemaAsync(schema, ct);
                input = new KnowledgeDocumentInput { KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = "identity document", ExternalId = "document-key" };
                documentId = await store.UpsertDocumentAsync(input, ct);
            }
            await using (var legacy = new SqlConnection(connectionString))
            {
                await legacy.OpenAsync(ct);
                await using var duplicate = new SqlCommand($"""
                    DROP INDEX ux_sk_mssql_collections_external ON [{schemaName}].[sk_collections];
                    DROP INDEX ux_sk_mssql_documents_external ON [{schemaName}].[sk_documents];
                    INSERT INTO [{schemaName}].[sk_collections](id,knowledge_base_id,parent_collection_id,default_schema_id,external_id,title,description)
                        SELECT @collection,knowledge_base_id,parent_collection_id,default_schema_id,external_id,title,description FROM [{schemaName}].[sk_collections] WHERE id=@originalCollection;
                    INSERT INTO [{schemaName}].[sk_documents](id,external_id,knowledge_base_id,collection_id,schema_id,title,description,source_hash)
                        SELECT @document,external_id,knowledge_base_id,collection_id,schema_id,title,description,source_hash FROM [{schemaName}].[sk_documents] WHERE id=@originalDocument;
                    """, legacy);
                duplicate.Parameters.AddWithValue("@collection", duplicateCollectionId); duplicate.Parameters.AddWithValue("@document", duplicateDocumentId);
                duplicate.Parameters.AddWithValue("@originalCollection", collection.Id); duplicate.Parameters.AddWithValue("@originalDocument", documentId);
                await duplicate.ExecuteNonQueryAsync(ct);
            }
            await using (var rejected = services.BuildServiceProvider())
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => rejected.GetRequiredService<ISemanticKnowledgeStore>().InitializeAsync(ct));
                Assert.Contains("duplicate", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            await using (var verify = new SqlConnection(connectionString))
            {
                await verify.OpenAsync(ct);
                await using var command = new SqlCommand($"SELECT COUNT(*) FROM [{schemaName}].[sk_collections]", verify);
                Assert.Equal(2, await command.ExecuteScalarAsync(ct));
                command.CommandText = $"SELECT COUNT(*) FROM [{schemaName}].[sk_documents]";
                Assert.Equal(2, await command.ExecuteScalarAsync(ct));
                // Repair is an explicit caller operation; initialization never chooses a record to discard.
                command.CommandText = $"""
                    DELETE FROM [{schemaName}].[sk_collections] WHERE id=@collection;
                    DELETE FROM [{schemaName}].[sk_documents] WHERE id=@document;
                    UPDATE [{schemaName}].[sk_documents] SET external_id=REPLICATE(N'x',843) WHERE id=@original;
                    """;
                command.Parameters.AddWithValue("@collection", duplicateCollectionId); command.Parameters.AddWithValue("@document", duplicateDocumentId); command.Parameters.AddWithValue("@original", documentId);
                await command.ExecuteNonQueryAsync(ct);
            }
            await using (var rejected = services.BuildServiceProvider())
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => rejected.GetRequiredService<ISemanticKnowledgeStore>().InitializeAsync(ct));
                Assert.Contains("842", error.Message, StringComparison.Ordinal);
            }
            await using (var repair = new SqlConnection(connectionString))
            {
                await repair.OpenAsync(ct); await using var command = new SqlCommand($"SELECT DATALENGTH(external_id) FROM [{schemaName}].[sk_documents] WHERE id=@id", repair);
                command.Parameters.AddWithValue("@id", documentId);
                Assert.Equal(1686, await command.ExecuteScalarAsync(ct));
                command.CommandText = $"UPDATE [{schemaName}].[sk_documents] SET external_id=N'document-key' WHERE id=@id";
                await command.ExecuteNonQueryAsync(ct);
            }
            await using var repaired = services.BuildServiceProvider();
            var active = repaired.GetRequiredService<ISemanticKnowledgeStore>();
            await active.InitializeAsync(ct);
            var catalog = repaired.GetRequiredService<IKnowledgeCatalog>();
            await Assert.ThrowsAsync<SqlException>(() => active.UpsertDocumentAsync(input with { Id = Guid.NewGuid() }, ct));
            await Assert.ThrowsAsync<SqlException>(() => catalog.UpsertCollectionAsync(collection with { Id = Guid.NewGuid() }, ct));
            var tooLong = new string('x', 843);
            await Assert.ThrowsAsync<ArgumentException>(() => active.GetOrCreateKnowledgeBaseAsync("too long", externalId: tooLong, cancellationToken: ct));
            await Assert.ThrowsAsync<ArgumentException>(() => active.GetOrCreateCollectionAsync(kb.Id, "too long", externalId: tooLong, cancellationToken: ct));
            await Assert.ThrowsAsync<ArgumentException>(() => active.UpsertDocumentAsync(input with { Id = Guid.NewGuid(), ExternalId = tooLong }, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.UpsertCollectionAsync(collection with { Id = Guid.NewGuid(), ExternalId = tooLong }, ct));
            Assert.Equal(documentId, Assert.Single(await repaired.GetRequiredService<IKnowledgeStorageProvider>().GetDocumentsInCollectionAsync(kb.Id, collection.Id, ct)).Id);
        }
        finally
        {
            await using var cleanup = services.BuildServiceProvider();
            await cleanup.GetRequiredService<IKnowledgeStorageProvider>().ResetAsync(ct);
            await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(ct);
            await using var command = new SqlCommand($"DROP SCHEMA [{schemaName}]", connection);
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed class StorageEmbeddingProvider : IKnowledgeEmbeddingProvider
    {
        private static readonly EmbeddingIdentity Identity = new()
        {
            ModelId = "provider-test",
            SourceRevision = "v1",
            EmbeddingSpaceFingerprint = "provider-test-space-v1",
            IsNormalized = true
        };

        public Task<KnowledgeEmbeddingProviderInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new KnowledgeEmbeddingProviderInfo
        {
            Provider = "test",
            ModelId = Identity.ModelId,
            SourceRevision = Identity.SourceRevision,
            EmbeddingSpaceFingerprint = Identity.EmbeddingSpaceFingerprint,
            NativeDimensions = 4,
            OutputDimensions = 4,
            SupportsTokenCounting = true,
            SupportsChunkedDocuments = true
        });

        public Task<QueryEmbedding> EmbedQueryAsync(string text, CancellationToken cancellationToken = default)
        {
            var tokens = Count(text);
            return Task.FromResult(new QueryEmbedding
            {
                Vector = EmbeddingVector.FromFloat32(VectorFor(text), EmbeddingVectorFormat.Float32),
                Identity = Identity,
                SourceTokenCount = tokens,
                InputTokenCount = tokens
            });
        }

        public Task<IReadOnlyList<TextEmbedding>> EmbedDocumentAsync(string text, CancellationToken cancellationToken = default)
        {
            var tokens = Count(text);
            IReadOnlyList<TextEmbedding> result = [new TextEmbedding
            {
                Vector = EmbeddingVector.FromFloat32(VectorFor(text), EmbeddingVectorFormat.Int8),
                Identity = Identity,
                Source = new EmbeddingSource
                {
                    DocumentTokenCount = tokens,
                    CharacterRange = new Utf16TextRange(0, text.Length),
                    TokenRange = new TokenRange(0, tokens),
                    TokenCount = tokens,
                    TokenCapacity = Math.Max(tokens, 1)
                },
                Chunk = new EmbeddingChunkInfo
                {
                    Index = 0,
                    Count = 1,
                    BoundaryKind = ChunkBoundaryKind.WholeDocument,
                    InputTokenCount = tokens
                },
                Text = text
            }];
            return Task.FromResult(result);
        }

        public Task<int?> TryCountTokensAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult<int?>(Count(text));
        private static int Count(string text) => Math.Max(1, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        private static float[] VectorFor(string text)
        {
            if (text.Contains("sql", StringComparison.OrdinalIgnoreCase) || text.Contains("backup", StringComparison.OrdinalIgnoreCase) || text.Contains("database", StringComparison.OrdinalIgnoreCase)) return [1f, 0f, 0f, 0f];
            if (text.Contains("dragon", StringComparison.OrdinalIgnoreCase) || text.Contains("mountain", StringComparison.OrdinalIgnoreCase)) return [0f, 1f, 0f, 0f];
            return [0f, 0f, 1f, 0f];
        }
    }

}
