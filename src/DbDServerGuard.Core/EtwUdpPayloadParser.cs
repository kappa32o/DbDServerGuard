using System.Net;

namespace DbDServerGuard.Core;

/// <summary>
/// Windows カーネル ETW（Microsoft-Windows-Kernel-Network）の UDPv4 イベント（ID 42: Send / ID 43: Recv）の
/// 生ペイロード（20バイト〜）を高速に解析し、DbD 試合サーバー（UDP 7777-7820）を特定する。
/// レイアウト:
///   [0..4)   PID (uint32)
///   [4..8)   size (uint32)
///   [8..12)  daddr (IPv4 4 bytes, network byte order)
///   [12..16) saddr (IPv4 4 bytes, network byte order)
///   [16..18) dport (uint16, big-endian)
///   [18..20) sport (uint16, big-endian)
/// </summary>
public static class EtwUdpPayloadParser
{
    public const int EventIdUdpSendIpv4 = 42;
    public const int EventIdUdpRecvIpv4 = 43;

    public static DetectedGameEndpoint? Parse(int eventId, ReadOnlySpan<byte> payload)
    {
        if (eventId is not (EventIdUdpSendIpv4 or EventIdUdpRecvIpv4) || payload.Length < 20)
        {
            return null;
        }

        var daddr = new IPAddress(payload.Slice(8, 4));
        var saddr = new IPAddress(payload.Slice(12, 4));
        var dport = (ushort)((payload[16] << 8) | payload[17]);
        var sport = (ushort)((payload[18] << 8) | payload[19]);

        // Event 42 (Send): saddr:sport (自分) -> daddr:dport (リモート)
        // Event 43 (Recv): saddr:sport (リモート) -> daddr:dport (自分)
        // 環境によって saddr/daddr が逆に記録される場合にも備え、Public IP + GamePort の側を優先採用する。
        if (eventId == EventIdUdpSendIpv4)
        {
            if (UdpPacketParser.IsPublicIpv4(daddr) && UdpPacketParser.IsGamePort(dport))
            {
                return new DetectedGameEndpoint(daddr, dport, PacketDirection.Sent);
            }
            if (UdpPacketParser.IsPublicIpv4(saddr) && UdpPacketParser.IsGamePort(sport))
            {
                return new DetectedGameEndpoint(saddr, sport, PacketDirection.Sent);
            }
            return null;
        }

        if (UdpPacketParser.IsPublicIpv4(saddr) && UdpPacketParser.IsGamePort(sport))
        {
            return new DetectedGameEndpoint(saddr, sport, PacketDirection.Received);
        }
        if (UdpPacketParser.IsPublicIpv4(daddr) && UdpPacketParser.IsGamePort(dport))
        {
            return new DetectedGameEndpoint(daddr, dport, PacketDirection.Received);
        }
        return null;
    }
}
