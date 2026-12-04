using System.Text.Json;

namespace Mutter.Core.Models;

public sealed record GroupMessageQuote(string? ReferenceIndex, string Text, IReadOnlyList<string> ImageUrls)
{
    public const int MaxTextLength = 1800;

    public static GroupMessageQuote? Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            var quote = JsonSerializer.Deserialize<GroupMessageQuote>(json);
            return quote is { Text: not null, ImageUrls: not null } ? quote : null;
        }
        catch (JsonException) { return null; }
    }

    public static string Clip(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit <= 0) return string.Empty;
        var count = limit - 1;
        if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
        return text[..count] + "…";
    }
}
