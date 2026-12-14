using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mutter.Core;
using Mutter.Core.Configuration;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.QQOfficial;

namespace Mutter.Infrastructure.Services;

public class QqBotApiService : IQqBotApiService, IQqPrivateTransport
{
    private readonly HttpClient _httpClient;
    private readonly AccessTokenManager _tokenManager;
    private readonly ILogger<QqBotApiService> _logger;
    private readonly string _apiBaseUrl;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string BotId { get; private set; } = string.Empty;
    public string BotName { get; private set; } = string.Empty;

    public QqBotApiService(HttpClient httpClient, AccessTokenManager tokenManager, IOptions<MutterOptions> options, ILogger<QqBotApiService> logger)
    {
        _httpClient = httpClient;
        _tokenManager = tokenManager;
        _logger = logger;
        _apiBaseUrl = options.Value.ApiBaseUrl;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        using var resp = await SendAsync(HttpMethod.Get, "/users/@me", null, ct);
        await EnsureSuccessAsync(resp, ct);

        var json = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
        BotId = json.GetProperty("id").GetString() ?? string.Empty;
        BotName = json.GetProperty("username").GetString() ?? string.Empty;

        _logger.LogInformation("Mutter 初始化完成: BotId={BotId}, BotName={BotName}", BotId, BotName);
    }

    public async Task<string?> SendGroupMessageAsync(string groupOpenId, string content, string? msgId = null, int? msgSeq = null, CancellationToken ct = default)
    {
        return await SendGroupRichAsync(groupOpenId, OutboundMessage.Text(content, msgId, msgSeq), ct);
    }

    public async Task<string?> SendPrivateMessageAsync(string userOpenId, string content, string? msgId = null, int? msgSeq = null, CancellationToken ct = default)
    {
        return await SendPrivateRichAsync(userOpenId, OutboundMessage.Text(content, msgId, msgSeq), ct);
    }

    public async Task<string?> SendGroupRichAsync(string groupOpenId, OutboundMessage msg, CancellationToken ct = default) =>
        (await SendGroupRichWithReceiptAsync(groupOpenId, msg, ct)).MessageId;

    public Task<QqMessageReceipt> SendGroupMessageWithReceiptAsync(
        string groupOpenId, string content, string? msgId, int? msgSeq, CancellationToken ct = default) =>
        SendGroupRichWithReceiptAsync(groupOpenId, OutboundMessage.Text(content, msgId, msgSeq), ct);

    public async Task<QqMessageReceipt> SendGroupRichWithReceiptAsync(
        string groupOpenId, OutboundMessage msg, CancellationToken ct = default)
    {
        var body = SendMessageRequest.From(msg);
        using var resp = await SendAsync(HttpMethod.Post, $"/v2/groups/{groupOpenId}/messages", body, ct);
        await EnsureSuccessAsync(resp, ct);

        var receipt = (int)resp.StatusCode is 201 or 202 ? default : await ReadSentMessageAsync(resp, ct);
        _logger.LogDebug(
            "已发送群消息: group={GroupOpenId}, msgType={MsgType}, keyboard={HasKeyboard}, sentId={SentId}, msg={Message}",
            groupOpenId, body.MsgType, body.Keyboard is not null, receipt.MessageId ?? "-", Describe(msg));
        return receipt;
    }

    public async Task TypingAsync(string peer, string message, int sequence, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/v2/users/{QqCommunity.Segment(peer)}/messages",
            new { msg_type = 6, msg_id = message, msg_seq = sequence, input_notify = new { input_type = 1, input_second = 10 } }, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<QqMessageReceipt> StreamAsync(string peer, string message, int sequence, int index,
        string? streamId, string delta, bool finished, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["msg_id"] = message, ["msg_seq"] = sequence, ["index"] = index,
            ["input_mode"] = "append", ["input_state"] = finished ? 10 : 1,
            ["content_type"] = "text", ["content_raw"] = delta
        };
        if (streamId != null) body["stream_msg_id"] = streamId;
        using var response = await SendAsync(HttpMethod.Post, $"/v2/users/{QqCommunity.Segment(peer)}/stream_messages", body, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadSentMessageAsync(response, ct);
    }

    public async Task<string?> SendPrivateRichAsync(string userOpenId, OutboundMessage msg, CancellationToken ct = default) =>
        (await SendPrivateWithReceiptAsync(userOpenId, msg, ct)).MessageId;

    public async Task<QqMessageReceipt> SendPrivateWithReceiptAsync(string userOpenId, OutboundMessage msg, CancellationToken ct = default)
    {
        var body = SendMessageRequest.From(msg);
        using var resp = await SendAsync(HttpMethod.Post, $"/v2/users/{userOpenId}/messages", body, ct);
        await EnsureSuccessAsync(resp, ct);

        var receipt = await ReadSentMessageAsync(resp, ct);
        _logger.LogDebug(
            "已发送私聊消息: user={UserOpenId}, msgType={MsgType}, sentId={SentId}, msg={Message}",
            userOpenId, body.MsgType, receipt.MessageId ?? "-", Describe(msg));
        return receipt;
    }

    public async Task<bool> DeleteGroupMessageAsync(string groupOpenId, string messageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(groupOpenId) || string.IsNullOrEmpty(messageId)) return false;

        try
        {
            using var resp = await SendAsync(HttpMethod.Delete, $"/v2/groups/{groupOpenId}/messages/{messageId}", null, ct);
            await EnsureSuccessAsync(resp, ct);
            return true;
        }
        catch (QqApiException ex) when (ex.ErrCode is 40064009 or 40064010)
        {
            _logger.LogDebug("消息已由 {Actor} 撤回 group={GroupOpenId}, messageId={MessageId}",
                ex.ErrCode == 40064010 ? "本机器人" : "其他成员", groupOpenId, messageId);
            return ex.ErrCode == 40064010;
        }
        catch (QqApiException ex) when (ex.ErrCode == 40064004)
        {
            _logger.LogDebug("撤回超时跳过（发送已超 2 分钟）: group={GroupOpenId}, messageId={MessageId}", groupOpenId, messageId);
            return false;
        }
        catch (QqApiException ex)
        {
            _logger.LogWarning("撤回群消息失败 err={ErrCode} group={GroupOpenId}, messageId={MessageId}", ex.ErrCode, groupOpenId, messageId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "撤回群消息异常 group={GroupOpenId}, messageId={MessageId}", groupOpenId, messageId);
            return false;
        }
    }

    private async Task<QqMessageReceipt> ReadSentMessageAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
            if (json.ValueKind != JsonValueKind.Object) return default;
            var id = json.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() : null;
            var reference = json.TryGetProperty("ext_info", out var ext) && ext.ValueKind == JsonValueKind.Object
                && ext.TryGetProperty("ref_idx", out var index) && index.ValueKind == JsonValueKind.String
                ? MessageScene.NormalizeIndex(index.GetString()) : null;
            return new(id, reference);
        }
        catch (Exception)
        {
            return default;
        }
    }

    public async Task ReplyInteractionAsync(string interactionId, InteractionReply reply, CancellationToken ct = default)
    {
        using var resp = await SendAsync(HttpMethod.Put, $"/interactions/{interactionId}", reply.ToWire(), ct);
        await EnsureSuccessAsync(resp, ct);
    }

    /// <summary>日志降噪：只记正文前 80 字预览，避免 markdown 长面板刷屏日志。</summary>
    private static string Describe(OutboundMessage msg)
    {
        var text = msg.ForceVerifyImageResource || !msg.UseMarkdown ? msg.PlainText : msg.MarkdownText;
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length > 80 ? text[..80] + "…" : text;
    }

    public async Task<string?> UploadMediaAsync(string groupOpenId, int fileType, string url, CancellationToken ct = default)
    {
        try
        {
            var body = new
            {
                group_openid = groupOpenId,
                file_type = fileType,
                url = url,
                srv_send_msg = false
            };
            using var resp = await SendAsync(HttpMethod.Post, "/v2/files/upload", body, ct);
            await EnsureSuccessAsync(resp, ct);

            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
            return json.GetProperty("file_info").GetString();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "上传媒体失败: group={GroupOpenId}, fileType={FileType}", groupOpenId, fileType);
            return null;
        }
    }

    internal async Task<(string ImageId, string Reference, int Ttl)> UploadStickerMaterialAsync(
        string hash, StickerFile file, HttpClient storage, CancellationToken ct)
    {
        var extension = file.ContentType switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            _ => throw new InvalidOperationException("不支持的静态表情格式")
        };
        using var prepared = await SendAsync(HttpMethod.Post, "/v2/media-images/prepare", new
        {
            file_name = $"mutter-{hash}.{extension}",
            file_size = file.Bytes.Length,
            content_type = file.ContentType,
            md5 = Convert.ToHexStringLower(MD5.HashData(file.Bytes)),
            sha1 = Convert.ToHexStringLower(SHA1.HashData(file.Bytes))
        }, ct);
        await EnsureSuccessAsync(prepared, ct);
        var ticket = await prepared.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
        var uploadId = ticket.GetProperty("upload_id").GetString();
        if (string.IsNullOrEmpty(uploadId)
            || !Uri.TryCreate(ticket.GetProperty("presigned_url").GetString(), UriKind.Absolute, out var url)
            || !StickerImageDownload.IsPublicHttps(url))
            throw new InvalidOperationException("QQ 素材上传凭证无效");

        // 对象存储请求使用预签名 URL，QQ 通用鉴权只用于 prepare 和 complete。
        using var content = new ByteArrayContent(file.Bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
        using var uploaded = await storage.PutAsync(url, content, ct);
        uploaded.EnsureSuccessStatusCode();
        var md5 = uploaded.Headers.ETag?.Tag.Trim('"');
        if (md5 is not { Length: 32 } || !md5.All(Uri.IsHexDigit))
            throw new InvalidOperationException("QQ 素材上传缺少有效 ETag");

        using var completed = await SendAsync(HttpMethod.Post, "/v2/media-images/complete", new
        {
            upload_id = uploadId,
            md5
        }, ct);
        await EnsureSuccessAsync(completed, ct);
        var image = await completed.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
        var reference = image.GetProperty("url").GetString();
        var imageId = image.GetProperty("image_id").GetString();
        if (string.IsNullOrWhiteSpace(imageId) || !QqStickerMaterialService.IsMaterialReference(reference))
            throw new InvalidOperationException("QQ 返回无效素材");
        var ttl = image.TryGetProperty("ttl", out var ttlValue) && ttlValue.TryGetInt32(out var seconds)
            ? seconds : 3600;
        return (imageId, reference!, Math.Clamp(ttl, 60, 90 * 24 * 3600));
    }

    internal async Task DeleteStickerMaterialAsync(string imageId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            "/v2/media-images/" + Uri.EscapeDataString(imageId) + "/delete", null, ct);
        try { await EnsureSuccessAsync(response, ct); }
        catch (QqApiException ex) when (ex.ErrCode == 40035008) { }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, object? body, CancellationToken ct)
    {
        var token = await _tokenManager.GetTokenAsync(ct);
        using var request = new HttpRequestMessage(method, $"{_apiBaseUrl.TrimEnd('/')}{relativePath}");
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);

        if (body != null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        return await _httpClient.SendAsync(request, ct);
    }

    internal async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, body, ct);
        await EnsureSuccessAsync(response, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(raw) ? default : JsonSerializer.Deserialize<JsonElement>(raw);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        QqApiResult? result = null;
        var content = await resp.Content.ReadAsStringAsync(ct);
        if (!string.IsNullOrEmpty(content))
        {
            try
            {
                result = JsonSerializer.Deserialize<QqApiResult>(content, JsonOptions);
            }
            catch (JsonException)
            {
            }
        }

        if (!resp.IsSuccessStatusCode || (result != null && !result.IsSuccess))
        {
            var errCode = result?.ErrCode is int err and not 0 ? err : result?.Code is int code and not 0 ? code : (int)resp.StatusCode;
            var message = result?.Message ?? resp.ReasonPhrase ?? resp.StatusCode.ToString();
            var traceId = result?.TraceId;
            throw new QqApiException(errCode, message, traceId, (int)resp.StatusCode);
        }
    }
}
