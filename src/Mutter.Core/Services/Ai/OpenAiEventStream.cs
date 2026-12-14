using System.Text;
using System.Text.Json;
using Mutter.Core.Models.QQOfficial;

namespace Mutter.Core.Services;

public static class OpenAiEventStream
{
    // 只转发 choices[0].delta.content。还原统一响应以复用原有的计量和解析。
    public static async Task<HttpContent> ReadAsync(HttpContent body, Func<string, CancellationToken, Task> onText,
        CancellationToken ct)
    {
        using var reader = new StreamReader(await body.ReadAsStreamAsync(ct), Encoding.UTF8);
        var buffer = new StringBuilder();
        string? reason = null, model = null;
        JsonElement? usage = null;
        var done = false;
        var next = 16;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") { done = true; break; }
            using var doc = JsonDocument.Parse(data);
            var chunk = doc.RootElement;
            if (chunk.TryGetProperty("error", out _)) throw new InvalidDataException("模型返回流式错误");
            model ??= chunk.Text("model");
            if (chunk.TryGetProperty("usage", out var counters) && counters.ValueKind == JsonValueKind.Object)
                usage = counters.Clone();
            if (!chunk.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("index", out var index) && index.GetInt32() != 0) continue;
            reason ??= choice.Text("finish_reason");
            if (!choice.TryGetProperty("delta", out var delta) || delta.Text("content") is not { } value) continue;
            if (buffer.Length + value.Length > 256_000) throw new InvalidDataException("模型流式输出过长");
            buffer.Append(value);
            if (buffer.Length >= next)
            {
                await onText(buffer.ToString(), ct);
                next = buffer.Length + Math.Max(16, buffer.Length / 64);
            }
        }
        if ((!done && reason == null) || buffer.Length == 0) throw new InvalidDataException("模型流式输出不完整");
        var json = JsonSerializer.Serialize(new
        {
            model, usage, choices = new[] { new { message = new { role = "assistant", content = buffer.ToString() }, finish_reason = reason } }
        });
        return new StringContent(json, Encoding.UTF8, "application/json");
    }
}
