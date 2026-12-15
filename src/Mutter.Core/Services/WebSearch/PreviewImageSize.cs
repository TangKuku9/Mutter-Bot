using static System.Buffers.Binary.BinaryPrimitives;

namespace Mutter.Core.Services.WebSearch;

/// <summary>仅从文件头估算 Markdown 显示尺寸，不解码图片，也不据此判定图片有效。</summary>
internal static class PreviewImageSize
{
    internal const int MaxBytes = 64 * 1024;

    internal static async Task<WebSearchImage> ReadAsync(WebSearchImage image, HttpContent content, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxBytes];
            // PNG、GIF、WebP 只需前 30 字节。JPEG 的帧头可能在较长的元数据之后。
            var count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, 30), 30, false, ct);
            var (width, height) = ReadSize(buffer.AsSpan(0, count));
            if (count == 30 && buffer[0] == 0xff && buffer[1] == 0xd8)
            {
                for (var end = 1024; width == 0 && end <= MaxBytes; end *= 4)
                {
                    count += await stream.ReadAtLeastAsync(buffer.AsMemory(count, end - count), end - count, false, ct);
                    (width, height) = ReadJpeg(buffer.AsSpan(0, count));
                    if (count < end) break;
                }
            }
            if (width > 0 && height > 0) return image with { Width = width, Height = height };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
        {
            // 读不到尺寸仍保留已选中的图片，由 QQ 做转存校验。
        }
        return image;
    }

    private static (int Width, int Height) ReadSize(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[0] == 137 && data[1..].StartsWith("PNG\r\n\x1a\n"u8)
            && data[12..].StartsWith("IHDR"u8))
            return (ReadInt32BigEndian(data[16..]), ReadInt32BigEndian(data[20..]));
        if (data.Length >= 10 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
            return (ReadUInt16LittleEndian(data[6..]), ReadUInt16LittleEndian(data[8..]));
        if (data.Length >= 2 && data[0] == 0xff && data[1] == 0xd8) return ReadJpeg(data);
        if (data.Length < 25 || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WEBP"u8)) return default;
        if (data[12..].StartsWith("VP8L"u8) && data[20] == 0x2f)
        {
            var bits = ReadUInt32LittleEndian(data[21..]);
            return ((int)(bits & 0x3fff) + 1, (int)((bits >> 14) & 0x3fff) + 1);
        }
        if (data.Length < 30) return default;
        if (data[12..].StartsWith("VP8X"u8))
            return (1 + UInt24(data[24..]), 1 + UInt24(data[27..]));
        if (data[12..].StartsWith("VP8 "u8) && data[23..26] is [0x9d, 0x01, 0x2a])
            return (ReadUInt16LittleEndian(data[26..]) & 0x3fff, ReadUInt16LittleEndian(data[28..]) & 0x3fff);
        return default;
    }

    private static int UInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;

    private static (int Width, int Height) ReadJpeg(ReadOnlySpan<byte> data)
    {
        for (var index = 2; index < data.Length && data[index] == 0xff;)
        {
            while (index < data.Length && data[index] == 0xff) index++;
            if (index + 3 > data.Length) break;
            var marker = data[index++];
            var length = ReadUInt16BigEndian(data[index..]);
            if (marker is 0xda or 0xd9 || length < 2 || index + length > data.Length) break;
            if (marker is 0xc0 or 0xc1 or 0xc2 && length >= 8)
                return (ReadUInt16BigEndian(data[(index + 5)..]), ReadUInt16BigEndian(data[(index + 3)..]));
            index += length;
        }
        return default;
    }
}
