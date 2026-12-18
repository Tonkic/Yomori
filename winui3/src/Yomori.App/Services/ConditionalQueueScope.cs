using System.Text.Json;

namespace Yomori.Services;

internal static class ConditionalQueueScope
{
    internal static bool IsValid(string? requested, IEnumerable<string> configured)
        => requested is null || (ConditionalQueueJournal.Token(requested)
            && configured.Where(id => string.Equals(id, requested, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray() is [var single] && Includes(requested, single));

    internal static bool Includes(string? requested, string? channel)
        => requested is null || string.Equals(requested, channel, StringComparison.Ordinal);

    // Explicit null is different from a missing field in the conditional queue wire contract.
    internal static JsonElement WireValue(object value) => JsonSerializer.SerializeToElement(value);
}
