using OnnxTextEmbeddings;

namespace SemanticKnowledge;

public interface ISemanticKnowledgeStore
{
    Task<KnowledgeProviderCapabilities> InitializeAsync(CancellationToken cancellationToken = default);
    Task<KnowledgeBaseRecord> GetOrCreateKnowledgeBaseAsync(string title, string? externalId = null, CancellationToken cancellationToken = default);
    Task<KnowledgeCollectionRecord> GetOrCreateCollectionAsync(Guid knowledgeBaseId, string title, Guid? parentCollectionId = null, Guid? defaultSchemaId = null, string? externalId = null, CancellationToken cancellationToken = default);
    Task<KnowledgeSchemaDefinition> EnsureSchemaAsync(KnowledgeSchemaDefinition schema, CancellationToken cancellationToken = default);
    Task<Guid> UpsertDocumentAsync(KnowledgeDocumentInput document, CancellationToken cancellationToken = default);
    Task<KnowledgeDocumentRecord?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(QueryEmbedding query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchQuery query, CancellationToken cancellationToken = default);
    Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);
    Task ResetAsync(CancellationToken cancellationToken = default);
}

internal sealed class SemanticKnowledgeStore(
    SemanticKnowledgeOptions options,
    IKnowledgeEmbeddingProvider embeddings,
    KnowledgeEmbeddingReuse embeddingReuse,
    IKnowledgeStorageProvider storage,
    IKnowledgeLogicalVersionAccessor logicalVersion,
    IEnumerable<KnowledgeMigrationStep> migrations,
    IEnumerable<IKnowledgeAdvancedSearchProvider> advancedSearchProviders,
    IEnumerable<IKnowledgeCollectionSnapshotResetter> snapshotResetters) : ISemanticKnowledgeStore
{
    private static readonly Guid CollectionTitleFieldId = new("b6a961c4-71a2-41e8-9ab4-8cb51e223201");
    private static readonly Guid CollectionDescriptionFieldId = new("b6a961c4-71a2-41e8-9ab4-8cb51e223202");
    private static readonly Guid CollectionTagsFieldId = new("b6a961c4-71a2-41e8-9ab4-8cb51e223203");
    private readonly KnowledgeMigrationStep[] _migrations = migrations.ToArray();
    private readonly IKnowledgeAdvancedSearchProvider? _advancedSearch = advancedSearchProviders.SingleOrDefault();
    private readonly IKnowledgeCollectionSnapshotResetter[] _snapshotResetters = snapshotResetters.ToArray();
    private KnowledgeProviderCapabilities? _capabilities;
    private KnowledgeEmbeddingProviderInfo? _embeddingInfo;
    private readonly SemaphoreSlim _initialization = new(1, 1);

    public async Task<KnowledgeProviderCapabilities> InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_capabilities is not null) return _capabilities;
        await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_capabilities is not null) return _capabilities;
            options.Validate();
            _embeddingInfo = options.LexicalOnly ? null : await embeddings.GetInfoAsync(cancellationToken).ConfigureAwait(false);

            var storedVersion = await logicalVersion.GetStoredVersionAsync(cancellationToken).ConfigureAwait(false);
            KnowledgeProviderCapabilities capabilities;
            if (storedVersion is null || storedVersion == options.DatabaseVersion)
            {
                capabilities = await InitializeStorageAsync(options.DatabaseVersion, cancellationToken).ConfigureAwait(false);
            }
            else if (storedVersion > options.DatabaseVersion)
            {
                throw new InvalidOperationException($"Stored SemanticKnowledge database version is {storedVersion}, but configured version is {options.DatabaseVersion}. Downgrades are not supported.");
            }
            else if (options.PersistenceMode == KnowledgePersistenceMode.Rebuildable)
            {
                _ = await InitializeStorageAsync(storedVersion.Value, cancellationToken).ConfigureAwait(false);
                await ResetStorageAsync(cancellationToken).ConfigureAwait(false);
                capabilities = await InitializeStorageAsync(options.DatabaseVersion, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                capabilities = await InitializeStorageAsync(storedVersion.Value, cancellationToken).ConfigureAwait(false);
                capabilities = await EnsureEmbeddingGenerationAsync(capabilities, cancellationToken).ConfigureAwait(false);
                capabilities = await EnsureAdvancedSearchIndexAsync(capabilities, cancellationToken).ConfigureAwait(false);
                await ApplyLogicalMigrationsAsync(storedVersion.Value, options.DatabaseVersion, cancellationToken).ConfigureAwait(false);
                capabilities = await InitializeStorageAsync(options.DatabaseVersion, cancellationToken).ConfigureAwait(false);
            }

            capabilities = await EnsureEmbeddingGenerationAsync(capabilities, cancellationToken).ConfigureAwait(false);
            capabilities = await EnsureAdvancedSearchIndexAsync(capabilities, cancellationToken).ConfigureAwait(false);
            _capabilities = capabilities;
            return capabilities;
        }
        finally { _initialization.Release(); }
    }

    public async Task<KnowledgeBaseRecord> GetOrCreateKnowledgeBaseAsync(string title, string? externalId = null, CancellationToken cancellationToken = default) { await InitializeAsync(cancellationToken).ConfigureAwait(false); return await storage.GetOrCreateKnowledgeBaseAsync(title, externalId, cancellationToken).ConfigureAwait(false); }

    public async Task<KnowledgeCollectionRecord> GetOrCreateCollectionAsync(Guid knowledgeBaseId, string title, Guid? parentCollectionId = null, Guid? defaultSchemaId = null, string? externalId = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var collection = await storage.GetOrCreateCollectionAsync(knowledgeBaseId, title, parentCollectionId, defaultSchemaId, externalId, cancellationToken).ConfigureAwait(false);
        await storage.UpsertCollectionSemanticSourcesAsync(collection, await BuildCollectionSourcesAsync(collection, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (_advancedSearch is not null) await _advancedSearch.UpsertSourcesAsync(collection.Id, SemanticEntityKind.Collection, BuildCollectionLexicalSources(collection), cancellationToken).ConfigureAwait(false);
        return collection;
    }

    public async Task<KnowledgeSchemaDefinition> EnsureSchemaAsync(KnowledgeSchemaDefinition schema, CancellationToken cancellationToken = default) { await InitializeAsync(cancellationToken).ConfigureAwait(false); schema.Validate(); await storage.UpsertSchemaAsync(schema, cancellationToken).ConfigureAwait(false); return schema; }

    public async Task<Guid> UpsertDocumentAsync(KnowledgeDocumentInput input, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        input = KnowledgeDocumentCanonicalization.Normalize(input);
        var schema = await storage.GetSchemaAsync(input.SchemaId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Schema {input.SchemaId} is not registered.");
        ValidateDocument(input, schema);
        var record = KnowledgeDocumentCanonicalization.CreateRecord(input, input.Id ?? Guid.NewGuid(), schema);
        await PersistDocumentAsync(record, schema, cancellationToken).ConfigureAwait(false);
        return record.Id;
    }

    public async Task<KnowledgeDocumentRecord?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) { await InitializeAsync(cancellationToken).ConfigureAwait(false); return await storage.GetDocumentAsync(documentId, cancellationToken).ConfigureAwait(false); }
    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default)
    {
        if (options.LexicalOnly) throw new NotSupportedException("Use a lexical KnowledgeSearchQuery in lexical-only mode.");
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await SearchAsync(await embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false), request, cancellationToken).ConfigureAwait(false);
    }
    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(QueryEmbedding query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (request.Top <= 0) throw new ArgumentOutOfRangeException(nameof(request), "Top must be greater than zero.");
        ValidateQueryEmbedding(query);
        var hits = await storage.SearchAsync(query, request, cancellationToken).ConfigureAwait(false);
        return hits.Where(hit => hit.Score > 0f).Take(request.Top).ToArray();
    }

    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        query.Validate();
        var advanced = _advancedSearch ?? throw new NotSupportedException("The configured SemanticKnowledge storage provider does not expose advanced lexical/hybrid search.");

        QueryEmbedding? semanticQuery = null;
        if (query.Retrievals.Any(stage => stage.Kind == KnowledgeRetrievalKind.Semantic && stage.Weight > 0))
        {
            if (options.LexicalOnly) throw new NotSupportedException("Semantic retrieval is unavailable in lexical-only mode.");
            semanticQuery = await embeddings.EmbedQueryAsync(query.Text, cancellationToken).ConfigureAwait(false);
            ValidateQueryEmbedding(semanticQuery);
        }

        var candidates = await advanced.SearchAsync(query, semanticQuery, cancellationToken).ConfigureAwait(false);
        var hits = new List<KnowledgeSearchHit>(query.Top);
        foreach (var candidate in candidates)
        {
            var document = query.PostFilter is null
                ? await storage.GetDocumentMetadataAsync(candidate.DocumentId, cancellationToken).ConfigureAwait(false)
                : await storage.GetDocumentAsync(candidate.DocumentId, cancellationToken).ConfigureAwait(false);
            if (document is null || document.KnowledgeBaseId != query.KnowledgeBaseId) continue;
            if (query.Mode == KnowledgeSearchMode.Scoped && !query.IncludeDescendants && !query.CollectionIds.Contains(document.CollectionId)) continue;
            if (!KnowledgeFilterEvaluator.Matches(query.PostFilter, document)) continue;
            hits.Add(new KnowledgeSearchHit
            {
                DocumentId = document.Id,
                CollectionId = document.CollectionId,
                SchemaId = document.SchemaId,
                Score = candidate.Score,
                Title = document.Title,
                Description = document.Description,
                Tags = document.Tags,
                Matches = candidate.Matches,
                Contributions = candidate.Contributions
            });
            if (hits.Count >= query.Top) break;
        }
        return hits;
    }

    public async Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (storage is IKnowledgeAtomicDocumentStorage atomic && _advancedSearch is IKnowledgeTransactionalLexicalProvider && _advancedSearch.LexicalSearchAvailable)
            await atomic.DeleteDocumentWithLexicalAsync(documentId, cancellationToken).ConfigureAwait(false);
        else
        {
            // Removing canonical data first keeps failed cleanup from removing searchability of a live record.
            await storage.DeleteDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
            if (_advancedSearch is not null) await _advancedSearch.DeleteSourcesAsync(documentId, SemanticEntityKind.Document, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        try { await ResetStorageAsync(cancellationToken).ConfigureAwait(false); }
        finally { _capabilities = null; _embeddingInfo = null; embeddingReuse.Clear(); }
    }

    private async Task ResetStorageAsync(CancellationToken cancellationToken)
    {
        var ownsBuiltInState = storage is IKnowledgeAtomicResetStorage;
        foreach (var resetter in _snapshotResetters)
            if (!ownsBuiltInState || resetter is not IKnowledgeTransactionalSnapshotResetter)
                await resetter.ResetAsync(cancellationToken).ConfigureAwait(false);
        if (_advancedSearch is not null && (!ownsBuiltInState || _advancedSearch is not IKnowledgeTransactionalLexicalProvider))
            await _advancedSearch.ResetAsync(cancellationToken).ConfigureAwait(false);
        await storage.ResetAsync(cancellationToken).ConfigureAwait(false);
        embeddingReuse.Clear();
    }

    private async Task PersistDocumentAsync(KnowledgeDocumentRecord record, KnowledgeSchemaDefinition schema, CancellationToken cancellationToken)
    {
        // All potentially expensive/failing model work completes before acquiring the database transaction.
        var semantic = await BuildSemanticSourcesAsync(record, schema, cancellationToken).ConfigureAwait(false);
        var lexical = BuildDocumentLexicalSources(record, schema);
        if (storage is IKnowledgeAtomicDocumentStorage atomic && _advancedSearch is IKnowledgeTransactionalLexicalProvider && _advancedSearch.LexicalSearchAvailable)
            await atomic.UpsertDocumentWithLexicalAsync(record, semantic, lexical, cancellationToken).ConfigureAwait(false);
        else
        {
            await storage.UpsertDocumentAsync(record, semantic, cancellationToken).ConfigureAwait(false);
            if (_advancedSearch is not null)
                await _advancedSearch.UpsertSourcesAsync(record.Id, SemanticEntityKind.Document, lexical, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task RepairDocumentLexicalIndexAsync(KnowledgeDocumentRecord document, CancellationToken cancellationToken)
    {
        if (_advancedSearch is null || !_advancedSearch.LexicalSearchAvailable) return;
        // Built-in mutations publish both parts atomically, and initialization replays legacy/incomplete indexes.
        if (storage is IKnowledgeAtomicDocumentStorage && _advancedSearch is IKnowledgeTransactionalLexicalProvider) return;
        var current = await storage.GetDocumentAsync(document.Id, cancellationToken).ConfigureAwait(false);
        if (current is null) return;
        var schema = await storage.GetSchemaAsync(current.SchemaId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Stored document {current.Id} references missing schema {current.SchemaId}.");
        // Third-party/decorated providers keep the original SPI; an unchanged sync must still repair a prior failed index write.
        await _advancedSearch.UpsertSourcesAsync(current.Id, SemanticEntityKind.Document, BuildDocumentLexicalSources(current, schema), cancellationToken).ConfigureAwait(false);
    }

    private void ValidateQueryEmbedding(QueryEmbedding query)
    {
        if (options.LexicalOnly) throw new NotSupportedException("Semantic retrieval is unavailable in lexical-only mode.");
        var info = _embeddingInfo ?? throw new InvalidOperationException("Store not initialized.");
        if (query.Vector.Dimensions != info.OutputDimensions) throw new InvalidOperationException($"Query dimensions {query.Vector.Dimensions} do not match store output dimensions {info.OutputDimensions}.");
        if (!string.Equals(query.Identity.EmbeddingSpaceFingerprint, info.EmbeddingSpaceFingerprint, StringComparison.Ordinal)) throw new InvalidOperationException("The query embedding space does not match this store's active embedding profile.");
    }

    private async Task<KnowledgeProviderCapabilities> InitializeStorageAsync(int databaseVersion, CancellationToken cancellationToken)
    {
        var info = _embeddingInfo;
        if (info is null && !options.LexicalOnly) throw new InvalidOperationException("Embedding provider information is unavailable during store initialization.");
        var capabilities = await storage.InitializeAsync(new KnowledgeStorageInitialization
        {
            DatabaseVersion = databaseVersion,
            PersistenceMode = options.PersistenceMode,
            Embedding = info,
            StoragePreference = options.Embeddings.Storage
        }, cancellationToken).ConfigureAwait(false);
        if (info is not null && info.OutputDimensions > capabilities.MaxDimensions)
            throw new InvalidOperationException($"The configured embedding space is {info.OutputDimensions}-dimensional, but {capabilities.Provider} supports at most {capabilities.MaxDimensions}. Configure Embeddings.OutputDimensions explicitly. Dimension reduction is lossy and is never applied implicitly.");
        return capabilities;
    }

    private async Task<KnowledgeProviderCapabilities> EnsureAdvancedSearchIndexAsync(KnowledgeProviderCapabilities capabilities, CancellationToken cancellationToken)
    {
        if (_advancedSearch is null) return capabilities;
        var requiresRebuild = await _advancedSearch.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_advancedSearch.LexicalSearchAvailable && requiresRebuild)
        {
            foreach (var collection in await storage.GetCollectionsAsync(null, cancellationToken).ConfigureAwait(false))
                await ReplayCollectionLexicalAsync(collection, cancellationToken).ConfigureAwait(false);
            foreach (var document in await storage.GetDocumentsAsync(null, cancellationToken).ConfigureAwait(false))
                await ReplayDocumentLexicalAsync(document, cancellationToken).ConfigureAwait(false);
        }
        if (_advancedSearch.LexicalSearchAvailable && requiresRebuild && _advancedSearch is IKnowledgeLexicalIndexLifecycle lifecycle)
            await lifecycle.CompleteRebuildAsync(cancellationToken).ConfigureAwait(false);
        return capabilities with
        {
            LexicalSearchSupported = _advancedSearch.LexicalSearchAvailable,
            LexicalSearchProvider = _advancedSearch.LexicalSearchAvailable ? _advancedSearch.ProviderName : null
        };
    }

    private async Task ReplayDocumentLexicalAsync(KnowledgeDocumentRecord original, CancellationToken cancellationToken)
    {
        KnowledgeDocumentRecord? current = original;
        for (var attempt = 0; current is not null && attempt < 5; attempt++)
        {
            var schema = await storage.GetSchemaAsync(current.SchemaId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Stored document {current.Id} references missing schema {current.SchemaId}.");
            var sources = BuildDocumentLexicalSources(current, schema);
            if (storage is IKnowledgeAtomicLexicalRebuildStorage atomic && _advancedSearch is IKnowledgeTransactionalLexicalProvider)
            {
                if (await atomic.TryReplaceDocumentLexicalAsync(current, sources, cancellationToken).ConfigureAwait(false)) return;
                current = await storage.GetDocumentAsync(original.Id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _advancedSearch!.UpsertSourcesAsync(current.Id, SemanticEntityKind.Document, sources, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        if (current is not null) throw new InvalidOperationException("A document kept changing during lexical replay. Retry initialization after writes settle.");
    }

    private async Task ReplayCollectionLexicalAsync(KnowledgeCollectionRecord original, CancellationToken cancellationToken)
    {
        KnowledgeCollectionRecord? current = original;
        for (var attempt = 0; current is not null && attempt < 5; attempt++)
        {
            var sources = BuildCollectionLexicalSources(current);
            if (storage is IKnowledgeAtomicLexicalRebuildStorage atomic && _advancedSearch is IKnowledgeTransactionalLexicalProvider)
            {
                if (await atomic.TryReplaceCollectionLexicalAsync(current, sources, cancellationToken).ConfigureAwait(false)) return;
                current = (await storage.GetCollectionsAsync(original.KnowledgeBaseId, cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(collection => collection.Id == original.Id);
            }
            else
            {
                await _advancedSearch!.UpsertSourcesAsync(current.Id, SemanticEntityKind.Collection, sources, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        if (current is not null) throw new InvalidOperationException("A collection kept changing during lexical replay. Retry initialization after writes settle.");
    }

    private async Task<KnowledgeProviderCapabilities> EnsureEmbeddingGenerationAsync(KnowledgeProviderCapabilities capabilities, CancellationToken cancellationToken)
    {
        if (!capabilities.RequiresEmbeddingRebuild) return capabilities;
        await RebuildEmbeddingGenerationAsync(cancellationToken).ConfigureAwait(false);
        await storage.CompleteEmbeddingRebuildAsync(cancellationToken).ConfigureAwait(false);
        return capabilities with { RequiresEmbeddingRebuild = false };
    }

    private async Task ApplyLogicalMigrationsAsync(int storedVersion, int targetVersion, CancellationToken cancellationToken)
    {
        var currentVersion = storedVersion;
        while (currentVersion < targetVersion)
        {
            var candidates = _migrations.Where(step => step.FromVersion == currentVersion && step.ToVersion <= targetVersion).ToArray();
            if (candidates.Length == 0) throw new InvalidOperationException($"SemanticKnowledge database version {currentVersion} must migrate to {targetVersion}, but no migration starting at version {currentVersion} is registered.");
            if (candidates.Length > 1) throw new InvalidOperationException($"SemanticKnowledge database version {currentVersion} has multiple registered migration paths. Register exactly one unambiguous next step toward version {targetVersion}.");
            var step = candidates[0];
            var context = new KnowledgeMigrationContext(storage, UpsertMigratedDocumentAsync);
            await step.ApplyAsync(context, cancellationToken).ConfigureAwait(false);
            await logicalVersion.SetStoredVersionAsync(step.ToVersion, cancellationToken).ConfigureAwait(false);
            currentVersion = step.ToVersion;
        }
        if (currentVersion != targetVersion) throw new InvalidOperationException($"Registered SemanticKnowledge migrations ended at version {currentVersion}, but configured version is {targetVersion}.");
    }

    private async Task UpsertMigratedDocumentAsync(KnowledgeDocumentRecord document, CancellationToken cancellationToken)
    {
        var schema = await storage.GetSchemaAsync(document.SchemaId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Migrated document {document.Id} references missing schema {document.SchemaId}.");
        var input = new KnowledgeDocumentInput { Id = document.Id, ExternalId = document.ExternalId, KnowledgeBaseId = document.KnowledgeBaseId, CollectionId = document.CollectionId, SchemaId = document.SchemaId, Title = document.Title, Description = document.Description, Tags = document.Tags, Values = document.Values };
        var normalizedInput = KnowledgeDocumentCanonicalization.Normalize(input);
        ValidateDocument(normalizedInput, schema);
        var normalized = KnowledgeDocumentCanonicalization.CreateRecord(normalizedInput, document.Id, schema);
        await PersistDocumentAsync(normalized, schema, cancellationToken).ConfigureAwait(false);
    }

    private async Task RebuildEmbeddingGenerationAsync(CancellationToken cancellationToken)
    {
        foreach (var collection in await storage.GetCollectionsAsync(null, cancellationToken).ConfigureAwait(false))
            await storage.UpsertCollectionSemanticSourcesAsync(collection, await BuildCollectionSourcesAsync(collection, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        foreach (var document in await storage.GetDocumentsAsync(null, cancellationToken).ConfigureAwait(false))
        {
            var schema = await storage.GetSchemaAsync(document.SchemaId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Stored document {document.Id} references missing schema {document.SchemaId}.");
            await storage.UpsertDocumentAsync(document, await BuildSemanticSourcesAsync(document, schema, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<SemanticSourceRecord>> BuildCollectionSourcesAsync(KnowledgeCollectionRecord collection, CancellationToken cancellationToken)
    {
        if (options.LexicalOnly) return [];
        var sources = new List<SemanticSourceRecord>();
        await AddCollectionSourceAsync(collection, CollectionTitleFieldId, KnowledgeSystemFields.Title, collection.Title, 1.35f, sources, cancellationToken).ConfigureAwait(false);
        await AddCollectionSourceAsync(collection, CollectionDescriptionFieldId, KnowledgeSystemFields.Description, collection.Description, 1f, sources, cancellationToken).ConfigureAwait(false);
        await AddCollectionSourceAsync(collection, CollectionTagsFieldId, KnowledgeSystemFields.Tags, string.Join("\n", collection.Tags), 1.15f, sources, cancellationToken).ConfigureAwait(false);
        return sources;
    }

    private async Task AddCollectionSourceAsync(KnowledgeCollectionRecord collection, Guid fieldId, string fieldKey, string? text, float weight, List<SemanticSourceRecord> destination, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var embedding in await embeddingReuse.EmbedDocumentAsync(text, cancellationToken).ConfigureAwait(false)) destination.Add(new SemanticSourceRecord { Id = Guid.NewGuid(), KnowledgeBaseId = collection.KnowledgeBaseId, CollectionId = collection.Id, ItemId = collection.Id, EntityKind = SemanticEntityKind.Collection, FieldId = fieldId, FieldKey = fieldKey, ScorerWeight = weight, Embedding = embedding });
    }

    private async Task<IReadOnlyList<SemanticSourceRecord>> BuildSemanticSourcesAsync(KnowledgeDocumentRecord document, KnowledgeSchemaDefinition schema, CancellationToken cancellationToken)
    {
        if (options.LexicalOnly) return [];
        var semanticFields = schema.Fields.Where(x => x.SemanticMode != SemanticMode.None && x.SemanticWeightPercent > 0).ToArray();
        var sources = new List<SemanticSourceRecord>();
        foreach (var field in semanticFields)
        {
            var text = GetText(document, field); if (string.IsNullOrWhiteSpace(text)) continue;
            var records = await embeddingReuse.EmbedDocumentAsync(text, cancellationToken).ConfigureAwait(false);
            if (field.SemanticMode == SemanticMode.Whole && records.Count > 1) throw new InvalidOperationException($"Semantic field '{field.Key}' is configured as Whole but the embedding provider chunked it. Reduce the field size or configure it as Chunked.");
            var weight = SemanticWeightProfileV1.ToScorerWeight(field.SemanticWeightPercent, semanticFields.Length);
            foreach (var embedding in records) sources.Add(new SemanticSourceRecord { Id = Guid.NewGuid(), KnowledgeBaseId = document.KnowledgeBaseId, CollectionId = document.CollectionId, ItemId = document.Id, EntityKind = SemanticEntityKind.Document, DocumentId = document.Id, FieldId = field.Id, FieldKey = field.Key, ScorerWeight = weight, Embedding = embedding });
        }
        return sources;
    }

    internal static IReadOnlyList<LexicalSourceRecord> BuildCollectionLexicalSources(KnowledgeCollectionRecord collection)
    {
        var sources = new List<LexicalSourceRecord>(3);
        AddLexical(collection.Id, collection.KnowledgeBaseId, collection.Id, SemanticEntityKind.Collection, null, CollectionTitleFieldId, KnowledgeSystemFields.Title, collection.Title, sources);
        AddLexical(collection.Id, collection.KnowledgeBaseId, collection.Id, SemanticEntityKind.Collection, null, CollectionDescriptionFieldId, KnowledgeSystemFields.Description, collection.Description, sources);
        AddLexical(collection.Id, collection.KnowledgeBaseId, collection.Id, SemanticEntityKind.Collection, null, CollectionTagsFieldId, KnowledgeSystemFields.Tags, string.Join("\n", collection.Tags), sources);
        return sources;
    }

    internal static IReadOnlyList<LexicalSourceRecord> BuildDocumentLexicalSources(KnowledgeDocumentRecord document, KnowledgeSchemaDefinition schema)
    {
        var sources = new List<LexicalSourceRecord>();
        foreach (var field in schema.Fields.Where(field => field.Type == KnowledgeFieldType.Text))
        {
            var text = GetText(document, field);
            AddLexical(document.Id, document.KnowledgeBaseId, document.CollectionId, SemanticEntityKind.Document, document.Id, field.Id, field.Key, text, sources);
        }
        return sources;
    }

    private static void AddLexical(Guid itemId, Guid knowledgeBaseId, Guid collectionId, SemanticEntityKind kind, Guid? documentId, Guid fieldId, string fieldKey, string? text, List<LexicalSourceRecord> destination)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        destination.Add(new LexicalSourceRecord { Id = Guid.NewGuid(), KnowledgeBaseId = knowledgeBaseId, CollectionId = collectionId, ItemId = itemId, EntityKind = kind, DocumentId = documentId, FieldId = fieldId, FieldKey = fieldKey, Text = text });
    }

    private static string? GetText(KnowledgeDocumentRecord document, KnowledgeSchemaField field) => field.Key switch { KnowledgeSystemFields.Title => document.Title, KnowledgeSystemFields.Description => document.Description, KnowledgeSystemFields.Tags => string.Join("\n", document.Tags), _ => document.Values.TryGetValue(field.Key, out var value) ? value.ToSemanticText() : null };
    private static void ValidateDocument(KnowledgeDocumentInput document, KnowledgeSchemaDefinition schema)
    {
        if (document.KnowledgeBaseId == Guid.Empty || document.CollectionId == Guid.Empty || document.SchemaId == Guid.Empty) throw new InvalidOperationException("KnowledgeBaseId, CollectionId and SchemaId are required.");
        if (string.IsNullOrWhiteSpace(document.Title)) throw new InvalidOperationException("Title is required.");
        foreach (var field in schema.Fields.Where(x => !x.System)) { var present = document.Values.TryGetValue(field.Key, out var value); if (field.Required && !present) throw new InvalidOperationException($"Required field '{field.Key}' is missing."); if (present && value.Type != field.Type) throw new InvalidOperationException($"Field '{field.Key}' expects {field.Type} but received {value.Type}."); }
        foreach (var key in document.Values.Keys) _ = schema.GetField(key);
    }
}
