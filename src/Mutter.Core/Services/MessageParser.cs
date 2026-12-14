using System.Text.Json;
using System.Text.RegularExpressions;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;

namespace Mutter.Core.Services;

public class MessageParser : IMessageParser
{
    /// <summary>
    /// QQ 表情段 &lt;faceType=..,faceId="..",ext="base64"&gt;。ext 解出来是 {"text":"赞"}，
    /// 群表情包（faceType=6）的 text 为空但附件里带图片 URL。
    /// </summary>
    private static readonly Regex FaceSegment =
        new(@"<faceType=(?<type>\d+),faceId=""[^""]*"",ext=""(?<ext>[^""]*)"">", RegexOptions.Compiled);

    public ParsedMessage Parse(string content, List<Attachment>? attachments)
    {
        var result = new ParsedMessage
        {
            HasAtBot = false
        };

        if (attachments != null)
        {
            foreach (var a in attachments)
            {
                if (a?.IsImage == true && !string.IsNullOrEmpty(a.Url))
                {
                    result.ImageUrls.Add(a.Url!);
                }
            }
        }

        result.HasImage = result.ImageUrls.Count > 0;
        if (attachments is [ { IsImage: true, Url: { Length: > 0 } stickerUrl } attachment ])
        {
            var faces = FaceSegment.Matches(content ?? string.Empty);
            if (faces.Count == 1 && faces[0].Groups["type"].Value == "6")
                result.Sticker = new StickerAttachment(stickerUrl, FaceName(faces[0].Groups["ext"].Value), attachment.Size);
        }
        result.RawSegmentsJson = JsonSerializer.Serialize(result.ImageUrls);
        result.PlainText = NormalizeFaceTags(content, result.HasImage);

        return result;
    }

    public static GroupMessageQuote? ParseGroupQuote(GroupMessageEvent message)
    {
        var reference = message.MessageScene?.ReferencedIndex;
        if (reference is null && message.MessageType != 103) return null;

        var roots = message.MessageElements?.OfType<MessageElement>().Take(32).ToArray() ?? [];
        var target = reference is null ? null : QuoteElements(roots)
            .FirstOrDefault(element => element.MessageIndex == reference);
        // QQ 也会把引用正文作为无索引的元素发送。带索引但匹配不到目标的元素不能替用。
        var selected = target is not null ? [target]
            : (message.MessageType == 103 || roots.Length == 1) && roots.All(element => string.IsNullOrEmpty(element.MessageIndex))
                ? roots : [];
        var elements = QuoteElements(selected).ToArray();
        var lines = elements.Select(e => e.Card?.Describe(e.Content) ?? e.Content).OfType<string>()
            .Select(text => NormalizeFaceTags(GroupMessageQuote.Clip(text, GroupMessageQuote.MaxTextLength), false))
            .Where(line => line.Length > 0).Distinct(StringComparer.Ordinal);
        var urls = elements.SelectMany(e => e.Attachments ?? [])
            .Where(a => a is { IsImage: true, Url.Length: > 0 and <= 4096 })
            .Select(a => a.Url!).Distinct(StringComparer.Ordinal).Take(AiConfig.CeilingAttachedImages).ToArray();
        return new(reference, GroupMessageQuote.Clip(string.Join('\n', lines), GroupMessageQuote.MaxTextLength), urls);
    }

    public static IReadOnlyList<string> ReadStoredImageUrls(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? [])
                .Where(url => url is { Length: > 0 and <= 4096 })
                .Distinct(StringComparer.Ordinal).Take(AiConfig.CeilingAttachedImages).ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static IEnumerable<MessageElement> QuoteElements(IEnumerable<MessageElement> roots)
    {
        var pending = new Queue<(MessageElement Element, int Depth)>(roots.Select(e => (e, 0)));
        for (var count = 0; pending.Count > 0 && count < 32; count++)
        {
            var (element, depth) = pending.Dequeue();
            yield return element;
            if (depth >= 4 || element.Children is null) continue;
            foreach (var child in element.Children.OfType<MessageElement>().Take(32))
                pending.Enqueue((child, depth + 1));
        }
    }

    /// <summary>
    /// 表情与纯图片消息换成可读占位，否则原始 faceType 段会一路进库、进面板、进模型上下文。
    /// 占位也保证纯图片消息不会被下游当成空内容丢掉。存量行的回填也用它，保证两边口径一致。
    /// </summary>
    public static string NormalizeFaceTags(string? content, bool hasImage)
    {
        var text = FaceSegment.Replace(
            content?.Trim() ?? string.Empty,
            m =>
            {
            var name = FaceName(m.Groups["ext"].Value);
                return name.Length > 0 ? $"[表情:{name}]" : (hasImage ? "[表情图]" : "[表情]");
            });

        text = text.Trim();
        return text.Length == 0 && hasImage ? "[图片]" : text;
    }

    /// <summary>解 ext 的 base64 JSON 取表情名。取不到就当作无名表情。</summary>
    private static string FaceName(string extBase64)
    {
        if (string.IsNullOrEmpty(extBase64)) return string.Empty;

        try
        {
            var padded = extBase64.Length % 4 == 0 ? extBase64 : extBase64.PadRight(extBase64.Length + (4 - extBase64.Length % 4), '=');
            var json = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(padded));
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                return string.Empty;

            return (textEl.GetString() ?? string.Empty).Trim().TrimStart('[').TrimEnd(']').Trim();
        }
        catch (FormatException)
        {
            return string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
