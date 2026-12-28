using System.Net;

namespace DbDServerGuard.Core;

public enum PacketDirection
{
    Sent,
    Received,
}

public readonly record struct ParsedUdpPacket(
    IPAddress SourceAddress,
    IPAddress DestinationAddress,
    ushort SourcePort,
    ushort DestinationPort);

public readonly record struct DetectedGameEndpoint(
    IPAddress RemoteAddress,
    ushort RemotePort,
    PacketDirection Direction);

/// <summary>
/// IPv4 UDPパケットヘッダを解析し、DbD試合サーバー（UDP 7777-7820）との通信を抽出する。
/// ポート 7770 はメニューからの Ping 計測用ビーコンなので意図的に除外する。
/// </summary>
public static class UdpPacketParser
{
    public const ushort MinGamePort = 7777;
    public const ushort MaxGamePort = 7820;

    public static bool IsGamePort(ushort port) => port >= MinGamePort && port <= MaxGamePort;

    /// <summary>
    /// Raw IPv4パケットからUDPの送受信元・宛先を抽出する。UDP以外や後続フラグメントは null。
    /// </summary>
    public static ParsedUdpPacket? ParseIpv4Udp(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 28)
        {
            return null;
        }

        var version = buffer[0] >> 4;
        if (version != 4)
        {
            return null;
        }

        var headerLen = (buffer[0] & 0x0F) * 4;
        if (headerLen < 20 || buffer.Length < headerLen + 8)
        {
            return null;
        }

        // プロトコル番号 17 = UDP
        if (buffer[9] != 17)
        {
            return null;
        }

        // フラグメントオフセットが 0 以外（後続フラグメント）は UDP ヘッダを持たない
        var fragOffset = ((buffer[6] << 8) | buffer[7]) & 0x1FFF;
        if (fragOffset != 0)
        {
            return null;
        }

        var srcIp = new IPAddress(buffer.Slice(12, 4));
        var dstIp = new IPAddress(buffer.Slice(16, 4));
        var srcPort = (ushort)((buffer[headerLen] << 8) | buffer[headerLen + 1]);
        var dstPort = (ushort)((buffer[headerLen + 2] << 8) | buffer[headerLen + 3]);

        return new ParsedUdpPacket(srcIp, dstIp, srcPort, dstPort);
    }

    /// <summary>
    /// 解析済みUDPパケットから、DbDゲームサーバーのIP・ポートと通信方向を特定する。
    /// </summary>
    public static DetectedGameEndpoint? IdentifyGameServer(
        ParsedUdpPacket packet,
        IReadOnlyCollection<IPAddress> localAddresses)
    {
        IPAddress remoteIp;
        ushort remotePort;
        PacketDirection dir;

        if (localAddresses.Contains(packet.SourceAddress))
        {
            remoteIp = packet.DestinationAddress;
            remotePort = packet.DestinationPort;
            dir = PacketDirection.Sent;
        }
        else if (localAddresses.Contains(packet.DestinationAddress) || IsGamePort(packet.SourcePort))
        {
            remoteIp = packet.SourceAddress;
            remotePort = packet.SourcePort;
            dir = PacketDirection.Received;
        }
        else
        {
            remoteIp = packet.DestinationAddress;
            remotePort = packet.DestinationPort;
            dir = PacketDirection.Sent;
        }

        if (!IsPublicIpv4(remoteIp) || !IsGamePort(remotePort))
        {
            return null;
        }

        return new DetectedGameEndpoint(remoteIp, remotePort, dir);
    }

    /// <summary>
    /// パブリックIPv4アドレス（プライベート・ループバック・CGNAT等を除外）かどうかを判定する。
    /// </summary>
    public static bool IsPublicIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        var o = ip.GetAddressBytes();
        if (o[0] == 0 || o[0] == 10 || o[0] == 127 || o[0] >= 224)
        {
            return false;
        }
        if (o[0] == 100 && (o[1] & 0xC0) == 64) return false; // 100.64.0.0/10 (CGNAT)
        if (o[0] == 169 && o[1] == 254) return false;         // 169.254.0.0/16 (Link-local)
        if (o[0] == 172 && o[1] >= 16 && o[1] <= 31) return false; // 172.16.0.0/12
        if (o[0] == 192 && o[1] == 168) return false;         // 192.168.0.0/16
        if (o[0] == 192 && o[1] == 0 && o[2] == 2) return false;
        if (o[0] == 198 && (o[1] == 18 || o[1] == 19)) return false;
        if (o[0] == 198 && o[1] == 51 && o[2] == 100) return false;
        if (o[0] == 203 && o[1] == 0 && o[2] == 113) return false;

        return true;
    }
}
