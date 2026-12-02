using OnnxTextEmbeddings;

namespace SemanticKnowledge;

/// <summary>
/// Keeps optional snapshot persistence outside the base storage contract while ensuring destructive ResetAsync
/// uses the same complete owned-state reset as automatic version changes.
/// </summary>
internal sealed class SnapshotAwareSemanticKnowledgeStore(
    SemanticKnowledgeStore inner) : ISemanticKnowledgeStore
{
    public Task<KnowledgeProviderCapabilities> InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
    public Task<KnowledgeBaseRecord> GetOrCreateKnowledgeBaseAsync(string title, string? externalId = null, CancellationToken cancellationToken = default) => inner.GetOrCreateKnowledgeBaseAsync(title, externalId, cancellationToken);
    public Task<KnowledgeCollectionRecord> GetOrCreateCollectionAsync(Guid knowledgeBaseId, string title, Guid? parentCollectionId = null, Guid? defaultSchemaId = null, string? externalId = null, CancellationToken cancellationToken = default) => inner.GetOrCreateCollectionAsync(knowledgeBaseId, title, parentCollectionId, defaultSchemaId, externalId, cancellationToken);
    public Task<KnowledgeSchemaDefinition> EnsureSchemaAsync(KnowledgeSchemaDefinition schema, CancellationToken cancellationToken = default) => inner.EnsureSchemaAsync(schema, cancellationToken);
    public Task<Guid> UpsertDocumentAsync(KnowledgeDocumentInput document, CancellationToken cancellationToken = default) => inner.UpsertDocumentAsync(document, cancellationToken);
    public Task<KnowledgeDocumentRecord?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) => inner.GetDocumentAsync(documentId, cancellationToken);
    public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default) => inner.SearchAsync(query, request, cancellationToken);
    public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(QueryEmbedding query, KnowledgeSearchRequest request, CancellationToken cancellationToken = default) => inner.SearchAsync(query, request, cancellationToken);
    public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchQuery query, CancellationToken cancellationToken = default) => inner.SearchAsync(query, cancellationToken);
    public Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) => inner.DeleteDocumentAsync(documentId, cancellationToken);

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await inner.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await inner.ResetAsync(cancellationToken).ConfigureAwait(false);
    }
}
