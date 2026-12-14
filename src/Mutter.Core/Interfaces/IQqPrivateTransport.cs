namespace Mutter.Core.Interfaces;

public interface IQqPrivateTransport
{
    Task TypingAsync(string peer, string message, int sequence, CancellationToken ct);
    Task<QqMessageReceipt> StreamAsync(string peer, string message, int sequence, int index,
        string? streamId, string delta, bool finished, CancellationToken ct);
}
