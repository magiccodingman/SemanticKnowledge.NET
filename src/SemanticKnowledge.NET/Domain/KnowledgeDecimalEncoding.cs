using System.Globalization;

namespace SemanticKnowledge;

/// <summary>Lossless canonical decimal text and ordinal keys for providers without an exact variable-scale numeric type.</summary>
public static class KnowledgeDecimalEncoding
{
    private const int MagnitudeDigits = 57; // 29 integral positions and 28 fractional positions.

    public static string ToCanonicalText(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    public static decimal Parse(string value) => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);

    /// <summary>Returns a fixed-width ASCII key whose ordinal ordering is the numeric ordering of any .NET decimal.</summary>
    public static string ToSortKey(decimal value)
    {
        var digits = decimal.Abs(value).ToString("F28", CultureInfo.InvariantCulture).Replace(".", string.Empty, StringComparison.Ordinal).PadLeft(MagnitudeDigits, '0');
        if (value >= 0m) return "1" + digits;
        var complemented = digits.ToCharArray();
        for (var index = 0; index < complemented.Length; index++) complemented[index] = (char)('9' - (complemented[index] - '0'));
        return "0" + new string(complemented);
    }
}
