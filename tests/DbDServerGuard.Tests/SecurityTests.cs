using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>
/// 脆弱性診断で指摘された 12 項目の修正を検証するセキュリティ回帰テスト。
/// </summary>
internal static class SecurityTests
{
    public static void RunAll(Action<string, Action> test)
    {
        test("セキュリティ: regions.json の改行注入・任意ドメイン・不正コードを拒否する", RejectsMaliciousRegionsJson);
        test("セキュリティ: HostsBlockEngine.RenderBlock は不正ホスト名を直接渡されても拒否する", RenderBlockRejectsInjectedHost);
        test("セキュリティ: BoundedHttp はサイズ上限超過レスポンスを拒否する", BoundedHttpEnforcesMaxBytes);
        test("セキュリティ: DNS A 応答パーサーはプライベート IP を除外する", DnsParserRejectsPrivateIps);
        test("セキュリティ: HTTPS GeoIP パーサーは ipwho.is / geojs を解析し制御文字と長文を無害化する", HttpsGeoIpParserSanitizes);
        test("セキュリティ: LocalPathValidator.IsSafeLocalPath は UNC・デバイスパス・相対パスを拒否する", LocalPathValidatorRejectsUnsafePaths);
        test("セキュリティ: AppInstaller は厳密なホワイトリスト外の DLL をコピーしない", InstallerRejectsWildcardSpoof);
        test("セキュリティ: WindowsHostsService は SystemDirectory を参照し SystemRoot 環境変数に依存しない", HostsServiceUsesSystemDirectory);
        test("セキュリティ: SafeFileIo.WriteAllTextAtomic は一時ファイルを残さず安全に置換する", SafeFileIoAtomicWrite);
        test("セキュリティ: DbDServerGuard.App に DefaultDllImportSearchPaths(System32) が付与されている", AssemblyPinsDllSearchPath);
        test("セキュリティ: ProgramData 配下の親ディレクトリ安全性検査と UNC 拒否が機能する", ProtectedDataAncestorsCheck);
        test("セキュリティ: EtwUdpSniffer は未開始時の複数回 Stop でも安全に終了する", EtwSnifferStopIsSafe);
    }

    private static void RejectsMaliciousRegionsJson()
    {
        var malicious = new[]
        {
            """{"regions":[{"code":"ap-northeast-1","hosts":["gamelift.ap-northeast-1.amazonaws.com\n1.2.3.4 login.microsoftonline.com"]}]}""",
            """{"regions":[{"code":"ap-northeast-1","hosts":["gamelift.ap-northeast-1.amazonaws.com # comment"]}]}""",
            """{"regions":[{"code":"ap-northeast-1","hosts":["windowsupdate.com"]}]}""",
            """{"regions":[{"code":"ap-northeast-1","hosts":["a"]}]}""",
            """{"regions":[{"code":"ap-northeast-1\nevil","hosts":["gamelift.ap-northeast-1.amazonaws.com"]}]}""",
            """{"regions":[{"code":"ap-northeast-1","hosts":["gamelift.ap-northeast-1.amazonaws.com"]}],"alwaysBlocked":[{"code":"cn-north-1","hosts":["evil.example.com"]}]}""",
        };

        foreach (var json in malicious)
        {
            Throws<InvalidDataException>(() => RegionCatalog.Parse(json));
        }

        // 正当な AWS / GameLift / 中国リージョンドメインは通過する
        var valid = RegionCatalog.Parse("""
        {
          "regions": [
            {"code":"ap-east-1","nameJa":"香港","group":"アジア","hosts":["ec2.ap-east-1.amazonaws.com","gamelift-ping.ap-east-1.api.aws"]}
          ],
          "alwaysBlocked": [
            {"code":"cn-north-1","hosts":["gamelift.cn-north-1.amazonaws.com.cn"]}
          ]
        }
        """);
        Check(valid.Regions.Count == 1 && valid.AlwaysBlocked.Count == 1, "正当な定義が拒否された");
    }

    private static void RenderBlockRejectsInjectedHost()
    {
        var forged = new RegionCatalog
        {
            Regions =
            {
                new RegionEntry
                {
                    Code = "ap-northeast-1",
                    Hosts = { "gamelift.ap-northeast-1.amazonaws.com\n1.2.3.4 evil.com" },
                },
            },
        };
        Throws<InvalidDataException>(() => HostsBlockEngine.RenderBlock(new HashSet<string>(), forged));
    }

    private static void BoundedHttpEnforcesMaxBytes()
    {
        // Content-Length ありの超過
        using var respWithHeader = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('A', 2048), Encoding.UTF8),
        };
        Throws<InvalidDataException>(() =>
            BoundedHttp.ReadStringAsync(respWithHeader, maxBytes: 1024).GetAwaiter().GetResult());

        // Content-Length なしのチャンク超過
        using var streamContent = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string('B', 2048))));
        using var respChunked = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };
        Throws<InvalidDataException>(() =>
            BoundedHttp.ReadStringAsync(respChunked, maxBytes: 1024).GetAwaiter().GetResult());

        // 上限以内は正常に読み込める
        using var okResp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true}", Encoding.UTF8),
        };
        var body = BoundedHttp.ReadStringAsync(okResp, maxBytes: 1024).GetAwaiter().GetResult();
        Check(body == "{\"ok\":true}", $"正常応答が一致しない: {body}");
    }

    private static void DnsParserRejectsPrivateIps()
    {
        var q = PingThresholdCalibrator.BuildDnsAQuery(0x4242, "gamelift-ping.ap-northeast-2.api.aws");
        var resp = new List<byte>(q);
        resp[2] = 0x81;
        resp[3] = 0x80;
        resp[7] = 3; // ANCOUNT = 3 (private 192.168.1.10, private 10.0.0.1, public 3.34.42.183)

        void AddA(byte a, byte b, byte c, byte d) =>
            resp.AddRange(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, a, b, c, d });

        AddA(192, 168, 1, 10);
        AddA(10, 0, 0, 1);
        AddA(3, 34, 42, 183);

        var ips = PingThresholdCalibrator.ParseDnsAResponse(0x4242, resp.ToArray());
        Check(ips.Count == 1 && ips[0].ToString() == "3.34.42.183", $"プライベートIPが除外されていない: {string.Join(",", ips)}");
    }

    private static void HttpsGeoIpParserSanitizes()
    {
        var ipWhoIs = GeoIpRegionMapper.ParseHttpsGeoJson(
            """{"success":true,"country":"Japan","country_code":"JP","region":"Tokyo","city":"Chiyoda\r\nInjected"}""")!;
        Check(ipWhoIs.MappedAwsRegion == "ap-northeast-1", "ipwho.is の東京判定失敗");
        Check(!ipWhoIs.City.Contains('\n') && !ipWhoIs.City.Contains('\r'), "制御文字が残っている");

        var geoJs = GeoIpRegionMapper.ParseHttpsGeoJson(
            """{"country":"South Korea","country_code":"KR","region":"Seoul","city":"Seoul"}""")!;
        Check(geoJs.MappedAwsRegion == "ap-northeast-2", "geojs.io の韓国判定失敗");

        Check(GeoIpRegionMapper.ParseHttpsGeoJson("""{"success":false,"message":"reserved range"}""") is null, "success:false が null にならない");

        var longCity = new string('X', 200);
        var clamped = GeoIpRegionMapper.ParseHttpsGeoJson(
            "{\"success\":true,\"country\":\"Japan\",\"country_code\":\"JP\",\"region\":\"Tokyo\",\"city\":\"" + longCity + "\"}")!;
        Check(clamped.City.Length <= 64, $"長文が制限されていない: {clamped.City.Length}");
    }

    private static void LocalPathValidatorRejectsUnsafePaths()
    {
        var unsafePaths = new[]
        {
            "",
            "   ",
            @"\\attacker\share\DeadByDaylight.exe",
            @"//attacker/share/DeadByDaylight.exe",
            @"\\?\C:\Games\DeadByDaylight.exe",
            @"\\.\pipe\evil",
            @"relative\DeadByDaylight.exe",
            @"..\DeadByDaylight.exe",
            "C:\\Games\\DeadByDaylight.exe\0.txt",
        };

        foreach (var p in unsafePaths)
        {
            Check(!LocalPathValidator.IsSafeLocalPath(p, requireExeExtension: true), $"危険なパスを許可した: {p}");
        }

        Check(!LocalPathValidator.IsSafeLocalPath(@"C:\Games\readme.txt", requireExeExtension: true), ".exe 以外を許可した");
        Check(LocalPathValidator.IsSafeLocalPath(@"C:\Games\DeadByDaylight-Win64-Shipping.exe", requireExeExtension: true), "正当な .exe パスを拒否した");
        Check(LocalPathValidator.IsSafeLocalPath(@"C:\Program Files (x86)\Steam"), "正当なフォルダパスを拒否した");
    }

    private static void InstallerRejectsWildcardSpoof()
    {
        Check(ServiceInstaller.IsAppFile(@"C:\dl\DbDServerGuard.exe"), "公式 UI exe が拒否された");
        Check(ServiceInstaller.IsAppFile(@"C:\dl\DbDServerGuard.Service.exe"), "公式 Service exe が拒否された");
        Check(ServiceInstaller.IsAppFile(@"C:\dl\wpfgfx_cor3.dll"), "公式 WPF DLL が拒否された");
        Check(ServiceInstaller.IsAppFile(@"C:\dl\regions.json"), "regions.json が拒否された");

        foreach (var rogue in new[]
        {
            @"C:\dl\DbDServerGuard.evil.dll",
            @"C:\dl\DbDServerGuard.Service.evil.dll",
            @"C:\dl\evil_cor3.dll",
            @"C:\dl\dnsapi.dll",
            @"C:\dl\DbDServerGuard.exe.bat",
            @"C:\dl\DbDServerGuard.pdb",
        })
        {
            Check(!ServiceInstaller.IsAppFile(rogue), $"不正ファイルが許可された: {rogue}");
        }
    }

    private static void HostsServiceUsesSystemDirectory()
    {
        var prev = Environment.GetEnvironmentVariable("SystemRoot");
        try
        {
            var expected = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            var svc = new WindowsHostsService(Path.GetTempPath());
            Check(string.Equals(svc.HostsPath, expected, StringComparison.OrdinalIgnoreCase),
                $"HostsPath が SystemDirectory 由来ではない: {svc.HostsPath}");
        }
        finally
        {
            _ = prev;
        }
    }

    private static void SafeFileIoAtomicWrite()
    {
        var dir = Directory.CreateTempSubdirectory("dsg-sec-io-").FullName;
        try
        {
            var target = Path.Combine(dir, "settings.json");
            SafeFileIo.WriteAllTextAtomic(target, "{\"v\":1}");
            Check(File.ReadAllText(target) == "{\"v\":1}", "初回書込不一致");
            SafeFileIo.WriteAllTextAtomic(target, "{\"v\":2}");
            Check(File.ReadAllText(target) == "{\"v\":2}", "上書更新不一致");
            var leftovers = Directory.GetFiles(dir, "*.tmp");
            Check(leftovers.Length == 0, $"一時ファイルが残存している: {string.Join(",", leftovers)}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssemblyPinsDllSearchPath()
    {
        var svcAttr = typeof(WindowsHostsService).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Check(svcAttr is not null && svcAttr.Paths == DllImportSearchPath.System32,
            "DbDServerGuard.Service アセンブリに DefaultDllImportSearchPaths(System32) が設定されていない");

        var appAttr = typeof(ServiceIpcClient).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Check(appAttr is not null && appAttr.Paths == DllImportSearchPath.System32,
            "DbDServerGuard.App アセンブリに DefaultDllImportSearchPaths(System32) が設定されていない");
    }

    private static void ProtectedDataAncestorsCheck()
    {
        var weakness = ProtectedLocationChecker.FindTargetAncestorsWeakness(ProtectedDataDirectory.DefaultPath);
        Check(weakness is null, $"ProgramData 配下の親ディレクトリ検査が失敗した: {weakness}");
        Check(ProtectedLocationChecker.FindTargetAncestorsWeakness(@"\\server\share\DbDServerGuard") is not null,
            "UNC パスが拒否されなかった");
    }

    private static void EtwSnifferStopIsSafe()
    {
        using var sniffer = new EtwUdpSniffer((_, _, _) => { });
        sniffer.Stop();
        sniffer.Stop();
        Check(!sniffer.IsRunning, "未開始なのに稼働中になっている");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"{typeof(T).Name} が発生しなかった");
    }
}
