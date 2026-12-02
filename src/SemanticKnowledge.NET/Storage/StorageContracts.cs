using OnnxTextEmbeddings;

namespace SemanticKnowledge;

public enum SemanticEntityKind { Document = 1, Collection = 2 }

public sealed record SemanticSourceRecord
{
    public required Guid Id { get; init; }
    public required Guid KnowledgeBaseId { get; init; }
    public required Guid CollectionId { get; init; }
    public required Guid ItemId { get; init; }
    public required SemanticEntityKind EntityKind { get; init; }
    public Guid? DocumentId { get; init; }
    public required Guid FieldId { get; init; }
    public required string FieldKey { get; init; }
    public required float ScorerWeight { get; init; }
    public required TextEmbedding Embedding { get; init; }
}

public sealed record KnowledgeStorageInitialization
{
    public required int DatabaseVersion { get; init; }
    public required KnowledgePersistenceMode PersistenceMode { get; init; }
    /// <summary>Null explicitly requests lexical-only storage, without vector generations.</summary>
    public required KnowledgeEmbeddingProviderInfo? Embedding { get; init; }
    public required VectorStoragePreference StoragePreference { get; init; }
}

public sealed record KnowledgeProviderCapabilities
{
    public required string Provider { get; init; }
    public required int MaxDimensions { get; init; }
    public required string PhysicalVectorStorage { get; init; }
    public required bool ExactVectorSearch { get; init; }
    public bool ApproximateVectorSearch { get; init; }
    public bool NativeAotSupported { get; init; }
    public bool RequiresEmbeddingRebuild { get; init; }
    public bool LexicalSearchSupported { get; init; }
    public string? LexicalSearchProvider { get; init; }
}

public interface IKnowledgeStorageProvider
{
    Task<KnowledgeProviderCapabilities> InitializeAsync(KnowledgeStorageInitialization initialization, CancellationToken cancellationToken = default);
    Task CompleteEmbeddingRebuildAsync(CancellationToken cancellationToken = default);
    Task<KnowledgeBaseRecord> GetOrCreateKnowledgeBaseAsync(string title, string? externalId = null, CancellationToken cancellationToken = default);
    Task<KnowledgeCollectionRecord> GetOrCreateCollectionAsync(Guid knowledgeBaseId, string title, Guid? parentCollectionId = null, Guid? defaultSchemaId = null, string? externalId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeCollectionRecord>> GetCollectionsAsync(Guid? knowledgeBaseId = null, CancellationToken cancellationToken = default);
    Task UpsertCollectionSemanticSourcesAsync(KnowledgeCollectionRecord collection, IReadOnlyList<SemanticSourceRecord> semanticSources, CancellationToken cancellationToken = default);
    Task UpsertSchemaAsync(KnowledgeSchemaDefinition schema, CancellationToken cancellationToken = default);
    Task<KnowledgeSchemaDefinition?> GetSchemaAsync(Guid schemaId, CancellationToken cancellationToken = default);
    Task UpsertDocumentAsync(KnowledgeDocumentRecord document, IReadOnlyList<SemanticSourceRecord> semanticSources, CancellationToken cancellationToken = default);
    Task<KnowledgeDocumentRecord?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeDocumentRecord>> GetDocumentsAsync(Guid? knowledgeBaseId = null, CancellationToken cancellationToken = default);
    /// <summary>Coherent header/tags read that may omit custom values for metadata-only search results.</summary>
    Task<KnowledgeDocumentRecord?> GetDocumentMetadataAsync(Guid documentId, CancellationToken cancellationToken = default)
        => GetDocumentAsync(documentId, cancellationToken);
    /// <summary>Collection-scoped canonical read; providers should avoid hydrating the rest of a knowledge base.</summary>
    async Task<IReadOnlyList<KnowledgeDocumentRecord>> GetDocumentsInCollectionAsync(Guid knowledgeBaseId, Guid collectionId, CancellationToken cancellationToken = default)
        => (await GetDocumentsAsync(knowledgeBaseId, cancellationToken).ConfigureAwait(false))
            .Where(document => document.CollectionId == collectionId).ToArray();
    /// <summary>Header/source-hash projection for synchronization; Tags and Values may be omitted.</summary>
    Task<IReadOnlyList<KnowledgeDocumentRecord>> GetSynchronizationDocumentsAsync(Guid knowledgeBaseId, Guid collectionId, CancellationToken cancellationToken = default)
        => GetDocumentsInCollectionAsync(knowledgeBaseId, collectionId, cancellationToken);
    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(QueryEmbedding query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default);
    Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);
    Task ResetAsync(CancellationToken cancellationToken = default);
}

/// <summary>Optional built-in provider capability: canonical, semantic, and lexical rows commit together.</summary>
public interface IKnowledgeAtomicDocumentStorage
{
    Task UpsertDocumentWithLexicalAsync(KnowledgeDocumentRecord document,
        IReadOnlyList<SemanticSourceRecord> semanticSources, IReadOnlyList<LexicalSourceRecord> lexicalSources,
        CancellationToken cancellationToken = default);
    Task DeleteDocumentWithLexicalAsync(Guid documentId, CancellationToken cancellationToken = default);
}

/// <summary>Marks a lexical provider whose physical tables participate in its matching storage provider's transaction.</summary>
public interface IKnowledgeTransactionalLexicalProvider
{
}

/// <summary>Durable readiness barrier for an index replay; table existence alone does not establish completeness.</summary>
public interface IKnowledgeLexicalIndexLifecycle
{
    Task CompleteRebuildAsync(CancellationToken cancellationToken = default);
}

/// <summary>Reset removes the provider's complete owned state in one database transaction, retaining unrelated objects.</summary>
public interface IKnowledgeAtomicResetStorage
{
}

/// <summary>Conditional index replay that cannot overwrite derived rows for a concurrently changed canonical record.</summary>
public interface IKnowledgeAtomicLexicalRebuildStorage
{
    Task<bool> TryReplaceDocumentLexicalAsync(KnowledgeDocumentRecord expected,
        IReadOnlyList<LexicalSourceRecord> sources, CancellationToken cancellationToken = default);
    Task<bool> TryReplaceCollectionLexicalAsync(KnowledgeCollectionRecord expected,
        IReadOnlyList<LexicalSourceRecord> sources, CancellationToken cancellationToken = default);
}

/// <summary>Snapshot reset hook whose physical state belongs to the matching built-in atomic-reset storage provider.</summary>
public interface IKnowledgeTransactionalSnapshotResetter
{
}
