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

        test("NearestRegion: 閾値は許可した一番遠い地域を基準にする", () =>
        {
            var ms = new Dictionary<string, int?> { ["ap-southeast-2"] = 15, ["ap-southeast-1"] = 95, ["us-west-2"] = null };
            Assert(NearestRegionSelector.HighPingThreshold(new[] { "ap-southeast-2" }, ms) == 35, "近い地域だけなら基準値");
            Assert(NearestRegionSelector.HighPingThreshold(new[] { "ap-southeast-2", "ap-southeast-1" }, ms) == 110, "予備への正常な接続を警告しない");
            Assert(NearestRegionSelector.HighPingThreshold(new[] { "us-west-2" }, ms) is null, "未計測なら判断しない");
            Assert(NearestRegionSelector.HighPingThreshold(Array.Empty<string>(), ms) is null, "許可なしなら判断しない");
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
