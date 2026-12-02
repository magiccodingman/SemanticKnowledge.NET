using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SemanticKnowledge;

public static class KnowledgeSourceHash
{
    /// <summary>
    /// Versioned identity of canonical content. Supply the schema to include its field/index definition.
    /// IDs assigned to documents are excluded; namespace, schema, typed values and full UTC timestamp precision are included.
    /// Legacy hashes intentionally differ and are refreshed on the next synchronization.
    /// </summary>
    public static string Compute(KnowledgeDocumentInput document) => Compute(document, null);

    /// <summary>Includes the supplied schema definition in canonical source identity.</summary>
    public static string Compute(KnowledgeDocumentInput document, KnowledgeSchemaDefinition? schema)
    {
        var normalized = KnowledgeDocumentCanonicalization.Normalize(document);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("SemanticKnowledge.Source.v2");
        writer.Write(normalized.KnowledgeBaseId.ToByteArray());
        writer.Write(normalized.CollectionId.ToByteArray());
        writer.Write(normalized.SchemaId.ToByteArray());
        WriteString(writer, normalized.ExternalId);
        WriteString(writer, normalized.Title);
        WriteString(writer, normalized.Description);

        var tags = normalized.Tags.Order(StringComparer.OrdinalIgnoreCase).ThenBy(tag => tag, StringComparer.Ordinal).ToArray();
        writer.Write(tags.Length);
        foreach (var tag in tags) WriteString(writer, tag);
        var values = normalized.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        writer.Write(values.Length);
        foreach (var pair in values)
        {
            writer.Write(pair.Key);
            writer.Write((int)pair.Value.Type);
            WriteString(writer, Format(pair.Value));
        }

        writer.Write(schema is not null);
        if (schema is not null)
        {
            if (schema.Id != normalized.SchemaId)
                throw new ArgumentException("The supplied schema does not match the document.", nameof(schema));
            writer.Write(schema.Revision);
            var fields = schema.Fields.OrderBy(field => field.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            writer.Write(fields.Length);
            foreach (var field in fields)
            {
                writer.Write(field.Id.ToByteArray());
                writer.Write(KnowledgeSchemaBuilder.NormalizeKey(field.Key));
                writer.Write((int)field.Type);
                writer.Write(field.Required);
                writer.Write(field.System);
                writer.Write(field.Filterable);
                writer.Write((int)field.SemanticMode);
                writer.Write(field.SemanticWeightPercent);
            }
        }
        writer.Flush();
        return "v2:" + Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    private static string? Format(KnowledgeValue value) => value.Type switch
    {
        KnowledgeFieldType.Text => value.Text,
        KnowledgeFieldType.Int64 => value.Int64?.ToString(CultureInfo.InvariantCulture),
        KnowledgeFieldType.Decimal => value.Decimal?.ToString("G29", CultureInfo.InvariantCulture),
        KnowledgeFieldType.Boolean => value.Boolean is { } boolean ? (boolean ? "1" : "0") : null,
        KnowledgeFieldType.DateTimeOffset => value.DateTimeOffset?.UtcTicks.ToString(CultureInfo.InvariantCulture),
        KnowledgeFieldType.Guid => value.Guid?.ToString("D"),
        _ => throw new InvalidOperationException($"Unsupported knowledge value type {value.Type}.")
    };
}
