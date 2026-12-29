using DbDServerGuard.Core;

namespace DbDServerGuard.Tests;

/// <summary>国を仮定せず、計測値だけで優先リージョンを決める処理のテスト。</summary>
internal static class NearestRegionTests
{
    public static void RunAll(Action<string, Action> test, RegionCatalog catalog)
    {
        void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        test("NearestRegion: 計測値の小さい順に優先と予備を選ぶ", () =>
        {
            var r = NearestRegionSelector.Select(new Dictionary<string, int?>
            {
                ["us-east-1"] = 95, ["eu-central-1"] = 14, ["eu-west-2"] = 22, ["ap-northeast-1"] = 230,
            })!;
            Assert(r.Primary.Code == "eu-central-1", r.Primary.Code);
            Assert(r.Backup?.Code == "eu-west-2", r.Backup?.Code ?? "null");
        });

        test("NearestRegion: 計測できなかった地域は選ばず、一覧で知らせる", () =>
        {
            var r = NearestRegionSelector.Select(new Dictionary<string, int?>
            {
                ["eu-west-1"] = null, ["eu-west-2"] = 40, ["us-east-1"] = 0,
            })!;
            Assert(r.Primary.Code == "eu-west-2", r.Primary.Code);
            Assert(r.Backup is null, "1 件だけなら予備は無い");
            Assert(r.Unmeasured.SequenceEqual(new[] { "eu-west-1", "us-east-1" }), string.Join(",", r.Unmeasured));
        });

        test("NearestRegion: 全滅なら推測せず null", () =>
            Assert(NearestRegionSelector.Select(new Dictionary<string, int?> { ["eu-west-1"] = null }) is null, "null であること"));

        test("高 Ping 警告: 地域ごとの正常な Ping を基準にする", () =>
        {
            var regions = new RegionPreference("ap-southeast-2", "ap-southeast-1");
            var s = new AppSettings { HighPingThresholdMs = 35, MeasuredPrimaryPingMs = 15, MeasuredBackupPingMs = 95 };
            Assert(HighPingPolicy.ThresholdFor("ap-southeast-2", regions, s) == 35, "優先地域は基準の閾値");
            Assert(HighPingPolicy.ThresholdFor("ap-southeast-1", regions, s) == 110, "遠い予備への正常な接続を警告しない");
            Assert(HighPingPolicy.ThresholdFor("us-west-2", regions, s) is null, "正常な Ping を知らない地域では判断しない");

            s.MeasuredPrimaryPingMs = null;
            Assert(HighPingPolicy.ThresholdFor(null, regions, s) is null, "未計測なのに既定値で警告した");
            s.AutoPingThreshold = false;
            Assert(HighPingPolicy.ThresholdFor("us-west-2", regions, s) == 35, "手動の閾値が使われない");
            Assert(HighPingPolicy.ThresholdFor("ap-east-1", RegionPreference.JapanFirst, new AppSettings()) == 35, "日本優先の動きが変わった");
        });

        test("閾値の計算: 一番近い地域が遠い場所でも、正常な接続を警告しない", () =>
        {
            Assert(PingThresholdCalibrator.Calculate(240, 260).ThresholdMs == 255, "上限に張り付いた");
            Assert(PingThresholdCalibrator.Calculate(150, null).ThresholdMs == 165, "通常の計算が変わった");
        });

        test("GeoIP: 欧米に住む利用者の近い自国サーバーを誤判定として捨てない", () =>
        {
            Assert(!GeoIpRegionMapper.IsLikelyWhoisHqArtifact("Germany / Frankfurt", 12, isNearJapanOrKorea: false), "近いドイツを捨てた");
            Assert(GeoIpRegionMapper.IsLikelyWhoisHqArtifact("Germany / Frankfurt", 12), "日本からの判定が変わった");
        });

        test("NearestRegion: 同梱の全リージョンに計測先がある", () =>
        {
            foreach (var region in catalog.Regions)
            {
                Assert(NearestRegionSelector.GetBeaconHost(region) is not null, region.Code);
            }
        });
    }
}
