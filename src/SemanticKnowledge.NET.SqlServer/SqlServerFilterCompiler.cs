using Microsoft.Data.SqlClient;

namespace SemanticKnowledge.SqlServer;

internal sealed record SqlServerCompiledFilter(string Sql, IReadOnlyList<SqlParameter> Parameters);

internal static class SqlServerFilterCompiler
{
    public static SqlServerCompiledFilter Compile(KnowledgeFilter? filter, string schema)
    {
        if (filter is null) return new SqlServerCompiledFilter("1=1", Array.Empty<SqlParameter>());
        var parameters = new List<SqlParameter>();
        var state = new ParameterState();
        return new SqlServerCompiledFilter(CompileNode(filter, schema, parameters, state), parameters);
    }

    private static string CompileNode(KnowledgeFilter filter, string schema, List<SqlParameter> parameters, ParameterState state) => filter switch
    {
        KnowledgeAndFilter and => Join(and.Filters, "AND", schema, parameters, state),
        KnowledgeOrFilter or => Join(or.Filters, "OR", schema, parameters, state),
        KnowledgeNotFilter not => $"NOT ({CompileNode(not.Filter, schema, parameters, state)})",
        KnowledgeComparisonFilter comparison => CompileComparison(comparison, schema, parameters, state),
        _ => throw new NotSupportedException($"Unsupported filter type {filter.GetType().Name}.")
    };

    private static string Join(IReadOnlyList<KnowledgeFilter> filters, string op, string schema, List<SqlParameter> parameters, ParameterState state)
    {
        if (filters.Count == 0) return op == "AND" ? "1=1" : "1=0";
        return "(" + string.Join($" {op} ", filters.Select(filter => CompileNode(filter, schema, parameters, state))) + ")";
    }

    private static string CompileComparison(KnowledgeComparisonFilter filter, string schema, List<SqlParameter> parameters, ParameterState state)
    {
        var fieldKey = KnowledgeFilters.NormalizeFieldKey(filter.FieldKey);
        if (filter.Operator == KnowledgeFilterOperator.TagContains)
        {
            var tag = filter.Value ?? throw new InvalidOperationException("TagContains requires a text value.");
            if (tag.Type != KnowledgeFieldType.Text || tag.Text is null) throw new InvalidOperationException("TagContains requires a text value.");
            var predicate = ScalarPredicate("t.tag", KnowledgeFilterOperator.Equal, tag, parameters, state);
            return $"EXISTS (SELECT 1 FROM {Q(schema)}.[sk_document_tags] t WHERE t.document_id=d.id AND ({predicate}))";
        }
        if (fieldKey == KnowledgeSystemFields.Tags) throw new NotSupportedException("Use KnowledgeFilters.HasTag for tag filtering.");
        if (filter.Operator == KnowledgeFilterOperator.In)
        {
            var values = filter.Values ?? throw new InvalidOperationException("IN requires values.");
            if (values.Count == 0) return "1=0";
            // Equality expansion preserves typed null and mixed-type semantics of the in-memory evaluator.
            return "(" + string.Join(" OR ", values.Select(candidate => CompileComparison(filter with { Operator = KnowledgeFilterOperator.Equal, Value = candidate, Values = null }, schema, parameters, state))) + ")";
        }
        if (filter.Operator == KnowledgeFilterOperator.NotEqual)
            return $"NOT ({CompileComparison(filter with { Operator = KnowledgeFilterOperator.Equal }, schema, parameters, state)})";

        if (fieldKey is KnowledgeSystemFields.Title or KnowledgeSystemFields.Description)
        {
            var column = fieldKey == KnowledgeSystemFields.Title ? "d.title" : "d.description";
            if (filter.Operator == KnowledgeFilterOperator.IsNull) return $"{column} IS NULL";
            if (filter.Operator == KnowledgeFilterOperator.IsNotNull) return $"{column} IS NOT NULL";
            var expected = filter.Value ?? throw new InvalidOperationException("Comparison requires a value.");
            if (expected.Type != KnowledgeFieldType.Text) return "1=0";
            var predicate = ScalarPredicate(column, filter.Operator, expected, parameters, state);
            return $"(CASE WHEN {predicate} THEN 1 ELSE 0 END=1)";
        }

        var valuesTable = $"{Q(schema)}.[sk_document_values]";
        var fieldParameter = "@sk_f" + state.Next();
        parameters.Add(new SqlParameter(fieldParameter, fieldKey));
        var scope = $"v.document_id=d.id AND v.field_key={fieldParameter}";
        // IsNull intentionally means absence of a custom field, independently of a present typed-null value.
        if (filter.Operator == KnowledgeFilterOperator.IsNull) return $"NOT EXISTS (SELECT 1 FROM {valuesTable} v WHERE {scope})";
        if (filter.Operator == KnowledgeFilterOperator.IsNotNull) return $"EXISTS (SELECT 1 FROM {valuesTable} v WHERE {scope})";
        var value = filter.Value ?? throw new InvalidOperationException($"Filter {filter.Operator} requires a value.");
        var predicateSql = ScalarPredicate("v." + ValueColumn(value.Type), filter.Operator, value, parameters, state);
        return $"EXISTS (SELECT 1 FROM {valuesTable} v WHERE {scope} AND v.value_type={(int)value.Type} AND ({predicateSql}))";
    }

    private static string ScalarPredicate(string column, KnowledgeFilterOperator op, KnowledgeValue value, List<SqlParameter> parameters, ParameterState state)
    {
        if (value.ToObject() is null) return op == KnowledgeFilterOperator.Equal ? $"{column} IS NULL" : "1=0";
        var parameter = Add(parameters, state, value);
        if (value.Type == KnowledgeFieldType.Text)
        {
            var left = $"UPPER({column} COLLATE Latin1_General_100_BIN2) COLLATE Latin1_General_100_BIN2";
            var right = $"UPPER({parameter} COLLATE Latin1_General_100_BIN2) COLLATE Latin1_General_100_BIN2";
            var equal = $"{left}={right}";
            if (op == KnowledgeFilterOperator.Equal)
                return $"({equal} AND DATALENGTH({left})=DATALENGTH({right}))";
            var direction = op is KnowledgeFilterOperator.LessThan or KnowledgeFilterOperator.LessThanOrEqual ? "<" : ">";
            return $"({left}{direction}{right} OR ({equal} AND DATALENGTH({left}) {Operator(op)} DATALENGTH({right})))";
        }
        if (value.Type == KnowledgeFieldType.Guid && op != KnowledgeFilterOperator.Equal)
            return $"CONVERT(char(36),{column}) COLLATE Latin1_General_100_BIN2 {Operator(op)} CONVERT(char(36),{parameter}) COLLATE Latin1_General_100_BIN2";
        if (value.Type == KnowledgeFieldType.Decimal)
            return $"{column} COLLATE Latin1_General_100_BIN2 {Operator(op)} {parameter} COLLATE Latin1_General_100_BIN2";
        return $"{column} {Operator(op)} {parameter}";
    }

    private static string Add(List<SqlParameter> parameters, ParameterState state, KnowledgeValue value)
    {
        var name = "@sk_p" + state.Next();
        var parameter = new SqlParameter(name, value.ToObject() ?? DBNull.Value);
        if (value.Type == KnowledgeFieldType.Decimal && value.Decimal is { } number) parameter.Value = KnowledgeDecimalEncoding.ToSortKey(number);
        parameters.Add(parameter);
        return name;
    }

    private static string ValueColumn(KnowledgeFieldType type) => type switch
    {
        KnowledgeFieldType.Text => "text_value", KnowledgeFieldType.Int64 => "int_value", KnowledgeFieldType.Decimal => "decimal_key",
        KnowledgeFieldType.Boolean => "bool_value", KnowledgeFieldType.DateTimeOffset => "datetime_value", KnowledgeFieldType.Guid => "guid_value",
        _ => throw new NotSupportedException($"Unsupported field type {type}.")
    };
    private static string Operator(KnowledgeFilterOperator op) => op switch
    {
        KnowledgeFilterOperator.Equal => "=", KnowledgeFilterOperator.LessThan => "<", KnowledgeFilterOperator.LessThanOrEqual => "<=",
        KnowledgeFilterOperator.GreaterThan => ">", KnowledgeFilterOperator.GreaterThanOrEqual => ">=",
        _ => throw new NotSupportedException($"Operator {op} is not valid for a scalar comparison.")
    };
    private static string Q(string id) => $"[{id.Replace("]", "]]", StringComparison.Ordinal)}]";
    private sealed class ParameterState { private int _value; public int Next() => _value++; }
}
