using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace CryptoBotWeb.Infrastructure.Data;

/// <summary>
/// Compares JSON text by content. Postgres jsonb reorders keys and whitespace, so the text read back
/// never matches the serializer's output, and a plain string comparison makes EF issue an UPDATE on
/// every save even when nothing changed (for StateJson: every bot, every tick).
/// </summary>
public sealed class JsonValueComparer : ValueComparer<string>
{
    // Constant hash: equal documents may differ as text, and the property is never used as a key.
    public JsonValueComparer() : base((a, b) => JsonEquals(a, b), _ => 0, v => v) { }

    public static bool JsonEquals(string? a, string? b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a is null || b is null) return false;

        try
        {
            using var docA = JsonDocument.Parse(a);
            using var docB = JsonDocument.Parse(b);
            return ElementEquals(docA.RootElement, docB.RootElement);
        }
        catch (JsonException)
        {
            return false; // unparsable → treat as changed, the database has the final say
        }
    }

    private static bool ElementEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;

        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var count = 0;
                foreach (var prop in a.EnumerateObject())
                {
                    if (!b.TryGetProperty(prop.Name, out var other) || !ElementEquals(prop.Value, other))
                        return false;
                    count++;
                }
                return count == b.EnumerateObject().Count();

            case JsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength()) return false;
                return a.EnumerateArray().Zip(b.EnumerateArray()).All(p => ElementEquals(p.First, p.Second));

            case JsonValueKind.String:
                return a.GetString() == b.GetString();

            case JsonValueKind.Number:
                // jsonb expands exponents (1E-05 → 0.00001), so fall back to the numeric value.
                return a.GetRawText() == b.GetRawText()
                    || (a.TryGetDecimal(out var x) && b.TryGetDecimal(out var y) && x == y);

            default:
                return true; // true / false / null: the kind is the value
        }
    }
}
