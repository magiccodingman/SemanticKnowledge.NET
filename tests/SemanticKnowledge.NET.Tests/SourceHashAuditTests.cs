using System.Globalization;

namespace SemanticKnowledge.Tests;

public sealed class SourceHashAuditTests
{
    [Fact]
    public void Field_boundaries_and_nulls_are_unambiguous()
    {
        var input = Input() with { Title = "Alpha", Description = "Beta\nGamma" };
        Assert.NotEqual(KnowledgeSourceHash.Compute(input),
            KnowledgeSourceHash.Compute(input with { Title = "Alpha\nBeta", Description = "Gamma" }));
        Assert.NotEqual(Hash(KnowledgeValue.From((string?)null)), Hash(KnowledgeValue.From("")));
    }

    [Fact]
    public void Types_and_timestamp_fraction_are_part_of_identity()
    {
        Assert.NotEqual(Hash(KnowledgeValue.From(1L)), Hash(KnowledgeValue.From("1")));
        var time = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        Assert.NotEqual(Hash(KnowledgeValue.From(time.AddMilliseconds(100))),
            Hash(KnowledgeValue.From(time.AddMilliseconds(900))));
        Assert.Equal(Hash(KnowledgeValue.From(time)), Hash(KnowledgeValue.From(time.ToOffset(TimeSpan.FromHours(-5)))));
    }

    [Fact]
    public void Culture_does_not_change_identity()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var english = Hash(KnowledgeValue.From(1234.56m));
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(english, Hash(KnowledgeValue.From(1234.56m)));
            Assert.Equal(Hash(KnowledgeValue.From(1.000m)), Hash(KnowledgeValue.From(1m)));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void Normalization_matches_write_semantics()
    {
        var normalized = Input() with
        {
            Tags = ["backup"],
            Values = new Dictionary<string, KnowledgeValue> { ["body"] = KnowledgeValue.From("example") }
        };
        var incoming = normalized with
        {
            Tags = [" backup ", "backup", " "],
            Values = new Dictionary<string, KnowledgeValue> { [" BODY "] = KnowledgeValue.From("example") }
        };
        Assert.Equal(KnowledgeSourceHash.Compute(normalized), KnowledgeSourceHash.Compute(incoming));
        Assert.Equal(KnowledgeSourceHash.Compute(normalized), KnowledgeSourceHash.Compute(normalized with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public void Schema_identity_revision_and_index_configuration_are_part_of_identity()
    {
        var schema = KnowledgeSchemaBuilder.CreateDefaultDocument();
        var input = Input() with { SchemaId = schema.Id };
        var original = KnowledgeSourceHash.Compute(input, schema);
        Assert.StartsWith("v2:", original);
        Assert.NotEqual(original, KnowledgeSourceHash.Compute(input with { SchemaId = Guid.NewGuid() }));
        Assert.NotEqual(original, KnowledgeSourceHash.Compute(input, schema with { Revision = schema.Revision + 1 }));
        var changed = schema with { Fields = schema.Fields.Select(field => field with { Filterable = !field.Filterable }).ToArray() };
        Assert.NotEqual(original, KnowledgeSourceHash.Compute(input, changed));
    }

    private static string Hash(KnowledgeValue value) =>
        KnowledgeSourceHash.Compute(Input() with { Values = new Dictionary<string, KnowledgeValue> { ["value"] = value } });

    private static KnowledgeDocumentInput Input() => new()
    {
        KnowledgeBaseId = new Guid("d43e55c5-b5e4-473d-afbe-97c1025b5066"),
        CollectionId = new Guid("2954a2ef-72d6-4da1-b693-4969439876fb"),
        SchemaId = new Guid("e6959b82-8b7f-48f6-86f4-442f41f561cf"),
        ExternalId = "source-1", Title = "Example"
    };
}
