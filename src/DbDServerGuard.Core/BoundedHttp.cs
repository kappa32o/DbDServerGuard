using System.Text;

namespace DbDServerGuard.Core;

/// <summary>
/// 外部 HTTP レスポンスをサイズ上限付きで安全に読み取るヘルパー（メモリ枯渇 DoS 対策）。
/// HttpClient.Timeout はヘッダ受信までしか効かないため、本文読み取りにも
/// 実効的な全体タイムアウトを課して無限ハングを防ぐ。
/// </summary>
public static class BoundedHttp
{
    /// <summary>送受信全体の既定上限。呼び出し側がより短いトークンを渡した場合はそちらが優先される。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    public static async Task<string> GetStringAsync(
        HttpClient httpClient,
        string url,
        int maxBytes,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        using var cts = CreateLinkedTimeoutSource(cancellationToken, timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        return await ReadBodyAsync(response, maxBytes, cts.Token);
    }

    public static async Task<string> ReadStringAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        using var cts = CreateLinkedTimeoutSource(cancellationToken, timeout);
        return await ReadBodyAsync(response, maxBytes, cts.Token);
    }

    private static CancellationTokenSource CreateLinkedTimeoutSource(CancellationToken cancellationToken, TimeSpan? timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        return cts;
    }

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maxBytes)
        {
            throw new InvalidDataException(L.F("HTTP レスポンスがサイズ上限（{0} バイト）を超えています。", maxBytes));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(8192, maxBytes)];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException(L.F("HTTP レスポンスがサイズ上限（{0} バイト）を超えました。", maxBytes));
            }

            ms.Write(buffer, 0, read);
        }

        var encoding = ResolveEncoding(response.Content.Headers.ContentType?.CharSet);
        return encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static Encoding ResolveEncoding(string? charSet)
    {
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }
        try
        {
            return Encoding.GetEncoding(charSet.Trim('"'));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }
}
