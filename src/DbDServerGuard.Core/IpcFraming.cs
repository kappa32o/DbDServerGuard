using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace DbDServerGuard.Core;

/// <summary>
/// 名前付きパイプ上で 4 バイト長プレフィックス＋UTF-8 JSON をサイズ上限とタイムアウト付きで送受信する。
/// </summary>
public static class IpcFraming
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static async Task WriteMessageAsync<T>(
        Stream stream,
        T message,
        int maxBytes = IpcConstants.MaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length == 0 || payload.Length > maxBytes)
        {
            throw new InvalidDataException($"IPC メッセージサイズが上限（{maxBytes} バイト）を超えています: {payload.Length}");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T> ReadMessageAsync<T>(
        Stream stream,
        int maxBytes = IpcConstants.MaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes)
        {
            throw new InvalidDataException($"不正な IPC メッセージ長です: {length}（上限 {maxBytes} バイト）");
        }

        var payload = new byte[length];
        await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false);

        var deserialized = JsonSerializer.Deserialize<T>(payload, JsonOptions);
        if (deserialized is null)
        {
            throw new InvalidDataException("IPC メッセージの JSON デシリアライズ結果が null です。");
        }
        return deserialized;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("IPC ストリームが途中で切断されました。");
            }
            offset += read;
        }
    }
}
