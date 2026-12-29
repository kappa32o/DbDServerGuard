using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DbDServerGuard.Core;

namespace DbDServerGuard.App.Services;

public sealed record RegionCalibrationResult(
    int? PrimaryMs,
    int? BackupMs,
    CalibrationDecision Decision);

/// <summary>
/// hosts ブロックをバイパスして直接 DNS サーバー（1.1.1.1 / 8.8.8.8）から
/// 優先・予備リージョンの GameLift Ping Beacon IP を引き、UDP 7770 で 3 回実測して最適閾値を算出する。
/// </summary>
public sealed class RegionPingCalibratorService
{
    private const int BeaconPort = 7770;

    private static readonly IPAddress[] DirectDnsServers =
    {
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8"),
    };

    public async Task<RegionCalibrationResult> CalibrateAsync(
        RegionPreference regions,
        int fallbackThresholdMs,
        CancellationToken cancellationToken = default)
    {
        var primaryTask = MeasureRegionAsync(regions.Primary, cancellationToken);
        var backupTask = MeasureRegionAsync(regions.Backup, cancellationToken);
        await Task.WhenAll(primaryTask, backupTask);

        var primaryMs = primaryTask.Result;
        var backupMs = backupTask.Result;
        var decision = PingThresholdCalibrator.Calculate(primaryMs, backupMs, fallbackThresholdMs);
        return new RegionCalibrationResult(primaryMs, backupMs, decision);
    }

    private static Task<int?> MeasureRegionAsync(string? regionCode, CancellationToken cancellationToken) =>
        regionCode is null
            ? Task.FromResult<int?>(null)
            : MeasureHostAsync($"gamelift-ping.{regionCode}.api.aws", cancellationToken);

    private static async Task<int?> MeasureHostAsync(string hostName, CancellationToken cancellationToken)
    {
        var ip = await ResolveDirectlyAsync(hostName, cancellationToken);
        if (ip is null)
        {
            return null;
        }

        var samples = new List<double>(3);
        var payload = Encoding.ASCII.GetBytes("DbDServerGuard-ping");

        for (var i = 0; i < 3; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var udp = new UdpClient();
                udp.Connect(ip, BeaconPort);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromMilliseconds(900));

                var sw = Stopwatch.StartNew();
                await udp.SendAsync(payload, cts.Token);
                var received = await udp.ReceiveAsync(cts.Token);
                sw.Stop();

                if (received.Buffer.Length > 0)
                {
                    samples.Add(sw.Elapsed.TotalMilliseconds);
                }
            }
            catch
            {
                // 個別リトライ失敗は無視して次へ
            }
        }

        if (samples.Count == 0)
        {
            return null;
        }

        samples.Sort();
        var chosen = samples.Count switch
        {
            1 => samples[0],
            2 => samples[0],
            _ => samples[samples.Count / 2], // 3回計測の中央値（初回ウォームアップ跳ねを除外）
        };

        return Math.Max(1, (int)Math.Round(chosen));
    }

    private static async Task<IPAddress?> ResolveDirectlyAsync(string hostName, CancellationToken cancellationToken)
    {
        foreach (var dnsServer in DirectDnsServers)
        {
            try
            {
                var txId = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
                var query = PingThresholdCalibrator.BuildDnsAQuery(txId, hostName);

                using var udp = new UdpClient();
                udp.Connect(dnsServer, 53);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                await udp.SendAsync(query, cts.Token);
                var resp = await udp.ReceiveAsync(cts.Token);
                var ips = PingThresholdCalibrator.ParseDnsAResponse(txId, resp.Buffer);
                if (ips.Count > 0)
                {
                    return ips[0];
                }
            }
            catch
            {
                // 次の DNS サーバーへフォールバック
            }
        }
        return null;
    }
}
