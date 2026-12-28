using System.Net;

namespace DbDServerGuard.Core;

public sealed record CalibrationDecision(
    int ThresholdMs,
    bool CanDistinguishKorea,
    string Summary);

/// <summary>
/// 各家庭の回線実測値（東京 / ソウルの UDP 7770 往復時間）から、韓国サーバーと判定する閾値を決める。
/// 閾値はゲーム上の Ping（<see cref="GamePing"/>）で表し、この値以上を韓国とみなす。
/// </summary>
public static class PingThresholdCalibrator
{
    /// <summary>良い回線での判定基準。回線が悪い場合はここに上乗せする。</summary>
    public const int BaseThresholdMs = 35;

    /// <summary>東京の計測値がここまでなら良い回線とみなす。超えた分を基準に上乗せする。</summary>
    private const int GoodTokyoMeasuredMs = 20;
    private const int MaxThresholdMs = 200;

    /// <summary>
    /// 東京・ソウルの計測値（ms）から閾値を計算する。
    /// </summary>
    public static CalibrationDecision Calculate(int? tokyoMs, int? seoulMs, int fallbackThresholdMs = BaseThresholdMs)
    {
        if (tokyoMs is not int tokyo)
        {
            return new CalibrationDecision(
                fallbackThresholdMs,
                CanDistinguishKorea: false,
                "東京サーバーを計測できなかったため、現在の閾値を維持します");
        }

        var threshold = Math.Min(BaseThresholdMs + Math.Max(0, tokyo - GoodTokyoMeasuredMs), MaxThresholdMs);
        var tokyoText = $"東京 {GamePing.FromMeasured(tokyo)}ms";
        if (seoulMs is not int seoul)
        {
            return new CalibrationDecision(
                threshold,
                CanDistinguishKorea: true,
                $"{tokyoText}（ソウル未計測）→ {threshold}ms 以上を韓国と判定");
        }

        var seoulGamePing = GamePing.FromMeasured(seoul);
        var canDistinguish = seoulGamePing >= threshold;
        var note = canDistinguish ? "" : "（ソウルが近い回線のため、韓国を Ping だけでは見分けられません）";
        return new CalibrationDecision(
            threshold,
            canDistinguish,
            $"{tokyoText} / ソウル {seoulGamePing}ms → {threshold}ms 以上を韓国と判定{note}");
    }

    /// <summary>
    /// hosts ファイルをバイパスして直接 DNS サーバーへ送る最小の IPv4 A レコードクエリを生成する。
    /// </summary>
    public static byte[] BuildDnsAQuery(ushort transactionId, string hostName)
    {
        var labels = hostName.Trim().TrimEnd('.').Split('.');
        if (labels.Length == 0)
        {
            throw new ArgumentException("ホスト名が不正です。", nameof(hostName));
        }

        var bytes = new List<byte>(32)
        {
            (byte)(transactionId >> 8), (byte)transactionId,
            0x01, 0x00, // RD (Recursion Desired)
            0x00, 0x01, // QDCOUNT = 1
            0x00, 0x00, // ANCOUNT = 0
            0x00, 0x00, // NSCOUNT = 0
            0x00, 0x00, // ARCOUNT = 0
        };

        foreach (var label in labels)
        {
            if (string.IsNullOrEmpty(label) || label.Length > 63 || !label.All(char.IsAscii))
            {
                throw new ArgumentException($"ホスト名のラベルが不正です: {hostName}", nameof(hostName));
            }
            bytes.Add((byte)label.Length);
            foreach (var c in label)
            {
                bytes.Add((byte)c);
            }
        }

        bytes.Add(0x00); // 終端
        bytes.Add(0x00); bytes.Add(0x01); // QTYPE = A (1)
        bytes.Add(0x00); bytes.Add(0x01); // QCLASS = IN (1)
        return bytes.ToArray();
    }

    /// <summary>
    /// DNS A レコード応答から有効な IPv4 アドレス一覧を抽出する。
    /// </summary>
    public static List<IPAddress> ParseDnsAResponse(ushort expectedId, ReadOnlySpan<byte> response)
    {
        var result = new List<IPAddress>();
        if (response.Length < 12)
        {
            return result;
        }

        var id = (ushort)((response[0] << 8) | response[1]);
        if (id != expectedId)
        {
            return result;
        }

        var flags = (ushort)((response[2] << 8) | response[3]);
        // QR=1（応答）かつ RCODE=0（エラーなし）のみ採用
        if ((flags & 0x8000) == 0 || (flags & 0x000F) != 0)
        {
            return result;
        }

        var qdCount = (response[4] << 8) | response[5];
        var anCount = (response[6] << 8) | response[7];
        var pos = 12;

        for (var i = 0; i < qdCount; i++)
        {
            pos = SkipDnsName(response, pos);
            if (pos < 0 || pos + 4 > response.Length)
            {
                return result;
            }
            pos += 4;
        }

        for (var i = 0; i < anCount; i++)
        {
            pos = SkipDnsName(response, pos);
            if (pos < 0 || pos + 10 > response.Length)
            {
                return result;
            }

            var type = (response[pos] << 8) | response[pos + 1];
            var cls = (response[pos + 2] << 8) | response[pos + 3];
            var rdLen = (response[pos + 8] << 8) | response[pos + 9];
            pos += 10;

            if (pos + rdLen > response.Length)
            {
                return result;
            }

            if (type == 1 && cls == 1 && rdLen == 4)
            {
                var ip = new IPAddress(response.Slice(pos, 4));
                if (UdpPacketParser.IsPublicIpv4(ip))
                {
                    result.Add(ip);
                }
            }

            pos += rdLen;
        }

        return result;
    }

    private static int SkipDnsName(ReadOnlySpan<byte> buf, int pos)
    {
        var safety = 0;
        while (pos < buf.Length && safety++ < 128)
        {
            var len = buf[pos];
            if (len == 0)
            {
                return pos + 1;
            }
            if ((len & 0xC0) == 0xC0)
            {
                return pos + 2 <= buf.Length ? pos + 2 : -1;
            }
            pos += 1 + len;
        }
        return -1;
    }
}
