namespace SemanticKnowledge;

/// <summary>One normalization contract for writes, synchronization, and source identity.</summary>
internal static class KnowledgeDocumentCanonicalization
{
    internal static KnowledgeDocumentInput Normalize(KnowledgeDocumentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Tags);
        ArgumentNullException.ThrowIfNull(input.Values);
        return input with
        {
            ExternalId = string.IsNullOrWhiteSpace(input.ExternalId) ? null : input.ExternalId,
            Tags = input.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Values = input.Values.ToDictionary(pair => KnowledgeSchemaBuilder.NormalizeKey(pair.Key),
                pair => pair.Value, StringComparer.OrdinalIgnoreCase)
        };
    }

    internal static KnowledgeDocumentRecord CreateRecord(KnowledgeDocumentInput input, Guid id, KnowledgeSchemaDefinition schema)
    {
        var normalized = Normalize(input);
        return new KnowledgeDocumentRecord
        {
            Id = id,
            ExternalId = normalized.ExternalId,
            KnowledgeBaseId = normalized.KnowledgeBaseId,
            CollectionId = normalized.CollectionId,
            SchemaId = normalized.SchemaId,
            Title = normalized.Title,
            Description = normalized.Description,
            Tags = normalized.Tags,
            Values = normalized.Values,
            SourceHash = KnowledgeSourceHash.Compute(normalized, schema)
        };
    }
}
