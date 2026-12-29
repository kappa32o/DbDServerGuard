using System.Net;
using DbDServerGuard.Core;

var passed = 0;
var failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

var regionsPath = Path.Combine(AppContext.BaseDirectory, "regions.json");
var catalog = RegionCatalog.LoadFromFile(regionsPath);

Test("RegionCatalog: regions.json の構成（香港EC2・大阪常時ブロック）", () =>
{
    Assert(catalog.Regions.Count == 15, $"リージョン数が想定外: {catalog.Regions.Count}");
    var hk = catalog.Regions.First(r => r.Code == "ap-east-1");
    Assert(hk.Hosts.Contains("ec2.ap-east-1.amazonaws.com"), "香港に ec2 エンドポイントが必要");
    Assert(catalog.AlwaysBlocked.Any(r => r.Code == "ap-northeast-3"), "大阪(ap-northeast-3)が常時ブロックに含まれること");
});

Test("HostsBlockEngine: 適用→解除で元のファイルとバイト単位で完全一致", () =>
{
    var managed = catalog.GetManagedHosts();
    var samples = new[]
    {
        "# sample\r\n127.0.0.1 localhost\r\n",
        "a\n",
        "a\n\n",
        "",
        "x\r\ny\r\n\r\n# end\r\n",
    };

    var plan = BlockPlan.Create(new[] { "ap-northeast-1" }, catalog)!;
    var block = plan.RenderHostsBlock(catalog);

    foreach (var original in samples)
    {
        var applied = HostsBlockEngine.WriteBlock(original, block, managed, "\r\n");
        Assert(applied != original, "適用後に変化していない");
        var restored = HostsBlockEngine.WriteBlock(applied, null, managed, "\r\n");
        Assert(restored == original, $"復元不一致: original={original.Length}, restored={restored.Length}");
    }
});

Test("HostsBlockEngine: 2回適用しても冪等かつ許可リージョンを正確に読める", () =>
{
    var original = "# test\r\n127.0.0.1 localhost\r\n";
    var managed = catalog.GetManagedHosts();
    var plan = BlockPlan.Create(new[] { "ap-northeast-1", "ap-northeast-2" }, catalog)!;
    var block = plan.RenderHostsBlock(catalog);

    var once = HostsBlockEngine.WriteBlock(original, block, managed, "\r\n");
    var twice = HostsBlockEngine.WriteBlock(once, block, managed, "\r\n");
    Assert(once == twice, "2回適用で結果が変わった");
    Assert(!once.Replace("\r\n", "").Contains('\n'), "改行コードが混在している");

    var state = HostsBlockEngine.ReadBlock(once)!;
    var allowed = state.GetAllowedRegions(catalog);
    Assert(allowed.SetEquals(new[] { "ap-northeast-1", "ap-northeast-2" }), "許可リージョンの読み戻し不一致");
    Assert(state.BlockedHosts.Contains("ec2.ap-east-1.amazonaws.com"), "香港がブロックされていない");
    Assert(state.BlockedHosts.Contains("gamelift-ping.ap-northeast-3.api.aws"), "大阪が常時ブロックされていない");
});

Test("HostsBlockEngine: 管理外の競合行を適用時に一時退避し解除時に復元", () =>
{
    var original = "127.0.0.1 localhost\n1.2.3.4 gamelift.ap-northeast-1.amazonaws.com\n";
    var managed = catalog.GetManagedHosts();
    Assert(HostsBlockEngine.FindConflicts(original, managed).Count == 1, "競合検出失敗");

    var plan = BlockPlan.Create(new[] { "ap-northeast-1" }, catalog)!;
    var applied = HostsBlockEngine.WriteBlock(original, plan.RenderHostsBlock(catalog), managed, "\n");
    Assert(HostsBlockEngine.FindConflicts(applied, managed).Count == 0, "適用後に競合が残っている");
    Assert(applied.Contains("#[dsg-disabled] 1.2.3.4 gamelift.ap-northeast-1.amazonaws.com"), "退避タグが付いていない");

    var restored = HostsBlockEngine.WriteBlock(applied, null, managed, "\n");
    Assert(restored == original, "競合行の復元失敗");
});

Test("BlockPlan & ProtectionEvaluator: hosts の整合性と旧形式検知", () =>
{
    var plan = BlockPlan.Create(new[] { "ap-northeast-1" }, catalog)!;
    var hostsState = HostsBlockEngine.ReadBlock(
        HostsBlockEngine.WriteBlock("", plan.RenderHostsBlock(catalog), catalog.GetManagedHosts(), "\n"));

    var active = ProtectionEvaluator.Evaluate(new ObservedSystemState(hostsState), catalog);
    Assert(active.Health == ProtectionHealth.Active && active.AllowedRegions!.SetEquals(new[] { "ap-northeast-1" }), "hosts 有効判定失敗");

    var disabled = ProtectionEvaluator.Evaluate(new ObservedSystemState(null), catalog);
    Assert(disabled.Health == ProtectionHealth.Disabled && disabled.AllowedRegions is null, "無効判定失敗");

    var unknown = ProtectionEvaluator.Evaluate(new ObservedSystemState(null, HostsReadFailed: true), catalog);
    Assert(unknown.Health == ProtectionHealth.Unknown, "読取失敗時の不明判定失敗");

    var outdatedState = new HostsBlockState { HasRedirectedEntries = true };
    var outdated = ProtectionEvaluator.Evaluate(new ObservedSystemState(outdatedState), catalog);
    Assert(outdated.Health == ProtectionHealth.Warning && outdated.WarnReason == ProtectionWarnReason.HostsOutdated, "旧形式警告判定失敗");
});

Test("AwsIpRanges: 最長一致・Global Accelerator判定・逆引き抽出", () =>
{
    const string sampleJson = """
    {
      "createDate": "2026-12-26-00-00-00",
      "prefixes": [
        {"ip_prefix": "3.120.0.0/14", "region": "eu-central-1", "service": "AMAZON"},
        {"ip_prefix": "3.121.0.0/16", "region": "eu-central-1", "service": "EC2"},
        {"ip_prefix": "3.0.0.0/8", "region": "GLOBAL", "service": "AMAZON"},
        {"ip_prefix": "75.2.0.0/16", "region": "GLOBAL", "service": "GLOBALACCELERATOR"},
        {"ip_prefix": "18.130.0.0/16", "region": "ap-northeast-1", "service": "EC2"},
        {"ip_prefix": "52.94.0.0/22", "region": "us-east-1", "service": "AMAZON"}
      ]
    }
    """;

    var ranges = AwsIpRanges.Parse(sampleJson);
    Assert(ranges.FindRegion(IPAddress.Parse("3.121.4.5")) == "eu-central-1", "最長一致失敗");
    Assert(ranges.FindRegion(IPAddress.Parse("3.5.0.1")) is null, "GLOBALはnullになるべき");
    Assert(ranges.IsGlobalAcceleratorIp(IPAddress.Parse("75.2.10.20")), "GA判定失敗");
    Assert(AwsIpRanges.ExtractRegionFromReverseDns("ec2-15-177-49-211.ap-southeast-1.compute.amazonaws.com.") == "ap-southeast-1", "逆引き抽出失敗");
    Assert(AwsIpRanges.ExtractRegionFromReverseDns("ec2-54-1-2-3.compute-1.amazonaws.com") == "us-east-1", "compute-1抽出失敗");
});

Test("DeadByQueueClient: 稼働状況マージと待ち時間テキスト解析", () =>
{
    var q = DeadByQueueClient.ParseQueueText("Killer: 10m24s | Survivor: 12s")!;
    Assert(q.KillerSeconds == 624 && q.SurvivorSeconds == 12, "待ち時間パース失敗");
    Assert(DeadByQueueClient.FormatSecondsJa(624) == "10分24秒", "日本語表記失敗");

    var r = DeadByQueueClient.ParseRegionsJson("""{"regions":{"ap-northeast-1":true,"ap-east-1":true,"us-west-1":false},"lastupdated2":1000}""")!;
    var qs = DeadByQueueClient.ParseQueuesJson("""{"lastupdated2":2000,"queues":{"live":{"ap-northeast-1":{},"us-west-1":{}}}}""")!;
    var merged = DeadByQueueClient.MergeStatus(r, qs)!;
    Assert(merged.OnlineByRegion["ap-northeast-1"] && merged.OnlineByRegion["us-west-1"] && !merged.OnlineByRegion["ap-east-1"], "マージ失敗");
});

Test("UdpPacketParser: UDP試合通信の抽出とポート7770/LAN/TCP除外", () =>
{
    static byte[] BuildUdp(byte[] src, byte[] dst, ushort sp, ushort dp, byte proto = 17, byte ihlByte = 0x45)
    {
        var list = new List<byte> { ihlByte, 0, 0, 28, 0, 0, 0x40, 0, 64, proto, 0, 0 };
        list.AddRange(src);
        list.AddRange(dst);
        if (ihlByte == 0x46) list.AddRange(new byte[] { 1, 1, 1, 1 });
        list.Add((byte)(sp >> 8)); list.Add((byte)sp);
        list.Add((byte)(dp >> 8)); list.Add((byte)dp);
        list.AddRange(new byte[] { 0, 8, 0, 0 });
        return list.ToArray();
    }

    var local = new[] { IPAddress.Parse("192.168.1.20") };
    var pOut = UdpPacketParser.ParseIpv4Udp(BuildUdp(new byte[] { 192, 168, 1, 20 }, new byte[] { 18, 130, 1, 2 }, 50000, 7779))!.Value;
    var ep = UdpPacketParser.IdentifyGameServer(pOut, local)!.Value;
    Assert(ep.RemoteAddress.ToString() == "18.130.1.2" && ep.RemotePort == 7779 && ep.Direction == PacketDirection.Sent, "送信UDP解析失敗");

    var beacon = UdpPacketParser.ParseIpv4Udp(BuildUdp(new byte[] { 192, 168, 1, 20 }, new byte[] { 18, 130, 1, 2 }, 50000, 7770))!.Value;
    Assert(UdpPacketParser.IdentifyGameServer(beacon, local) is null, "7770ビーコンが除外されていない");

    var lan = UdpPacketParser.ParseIpv4Udp(BuildUdp(new byte[] { 192, 168, 1, 30 }, new byte[] { 192, 168, 1, 20 }, 7779, 50000))!.Value;
    Assert(UdpPacketParser.IdentifyGameServer(lan, local) is null, "LAN通信が除外されていない");

    var tcp = UdpPacketParser.ParseIpv4Udp(BuildUdp(new byte[] { 18, 130, 1, 2 }, new byte[] { 192, 168, 1, 20 }, 7779, 50000, proto: 6));
    Assert(tcp is null, "TCPが除外されていない");

    var withOpt = UdpPacketParser.ParseIpv4Udp(BuildUdp(new byte[] { 18, 130, 1, 2 }, new byte[] { 192, 168, 1, 20 }, 7779, 50000, ihlByte: 0x46))!.Value;
    Assert(withOpt.SourcePort == 7779, "IPオプション付きヘッダ解析失敗");
});

Test("MatchTracker: ロビー抜け除外・ロード無通信継続・一方通行除外", () =>
{
    var tracker = new MatchTracker();
    var srv = IPAddress.Parse("18.130.1.2");

    // 90秒でロビー抜け
    for (long t = 1000; t < 1090; t++)
    {
        tracker.Tick(t, new[] { new ServerTrafficSample(srv, 7779, 20, 20) });
    }
    Assert(tracker.GetCurrent(1089) is not null, "ロビー中に現在接続が見えない");
    LiveServerConnection? endedLobby = null;
    for (long t = 1090; t < 1130; t++)
    {
        endedLobby ??= tracker.Tick(t, Array.Empty<ServerTrafficSample>()).FirstOrDefault();
    }
    Assert(endedLobby is not null && endedLobby.IsConnected && !endedLobby.IsMatch, "90秒ロビー抜けが試合扱いになった");

    // ロード20秒無通信を挟む試合
    var tracker2 = new MatchTracker();
    for (long t = 2000; t < 2070; t++) tracker2.Tick(t, new[] { new ServerTrafficSample(srv, 7779, 20, 20) });
    for (long t = 2070; t < 2090; t++) Assert(tracker2.Tick(t, Array.Empty<ServerTrafficSample>()).Count == 0, "ロード中無通信で切断された");
    for (long t = 2090; t < 2600; t++) tracker2.Tick(t, new[] { new ServerTrafficSample(srv, 7779, 20, 20) });
    var finished = tracker2.FinishAll().Single();
    Assert(finished.IsMatch, "正常な試合がIsMatch=falseになった");

    // 送信のみで応答なし（ブロック中通信）
    var tracker3 = new MatchTracker();
    for (long t = 3000; t < 3300; t++) tracker3.Tick(t, new[] { new ServerTrafficSample(srv, 7779, 10, 0) });
    Assert(tracker3.GetCurrent(3299) is null, "応答なしが接続扱いになった");
});

Test("GameLifecycleTracker: 起動立ち上がり検知・既存起動無視・5秒猶予後の終了検知", () =>
{
    var lc = new GameLifecycleTracker(exitGraceTicks: 5);
    lc.Initialize(isRunningNow: false);

    // 未起動継続
    Assert(lc.Update(false) == GameLifecycleEvent.None, "未起動でイベント発火");
    // 起動した瞬間に1回だけ Started
    Assert(lc.Update(true) == GameLifecycleEvent.Started, "起動検知失敗");
    Assert(lc.Update(true) == GameLifecycleEvent.None, "起動継続中に二重発火");

    // 4秒不在で復帰したら Exited にならない
    for (var i = 0; i < 4; i++) Assert(lc.Update(false) == GameLifecycleEvent.None, "猶予前に終了発火");
    Assert(lc.Update(true) == GameLifecycleEvent.None, "復帰時にStarted誤発火");

    // 5秒連続不在で Exited が1回だけ発火
    for (var i = 0; i < 4; i++) Assert(lc.Update(false) == GameLifecycleEvent.None, "猶予前に終了発火(2)");
    Assert(lc.Update(false) == GameLifecycleEvent.Exited, "5秒連続不在で終了検知失敗");
    Assert(lc.Update(false) == GameLifecycleEvent.None, "終了後に二重発火");

    // 再度起動したら再び Started
    Assert(lc.Update(true) == GameLifecycleEvent.Started, "再起動時の検知失敗");

    // アプリ起動時点で既にDbDが動いていた場合は Started を誤発火しない
    var already = new GameLifecycleTracker(exitGraceTicks: 5);
    already.Initialize(isRunningNow: true);
    Assert(already.Update(true) == GameLifecycleEvent.None, "既存起動に対してStarted誤発火");
});

Test("StartupTaskXmlBuilder: 最上位特権・--minimized・無期限・XMLエスケープ", () =>
{
    var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(
        @"C:\Apps\My & Tools\DbDServerGuard.exe",
        @"C:\Apps\My & Tools",
        @"PC\User");
    Assert(xml.Contains("<RunLevel>HighestAvailable</RunLevel>"), "最上位特権指定がない");
    Assert(xml.Contains("<Arguments>--minimized</Arguments>"), "--minimized引数がない");
    Assert(xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"), "実行時間無制限指定がない");
    Assert(xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"), "バッテリー起動許可がない");
    Assert(xml.Contains(@"C:\Apps\My &amp; Tools\DbDServerGuard.exe"), "XMLエスケープされていない");
});

Test("GeoIpRegionMapper: 54.115.x.x(東京)や香港・米国州のAWSリージョン変換", () =>
{
    var jp = GeoIpRegionMapper.ParseIpApiJson("""{"status":"success","country":"Japan","countryCode":"JP","regionName":"Tokyo","city":"Chiyoda City"}""")!;
    Assert(jp.MappedAwsRegion == "ap-northeast-1", "東京マッピング失敗");

    var hk = GeoIpRegionMapper.ParseIpApiJson("""{"status":"success","country":"Hong Kong","countryCode":"HK","regionName":"Central and Western","city":"Hong Kong"}""")!;
    Assert(hk.MappedAwsRegion == "ap-east-1", "香港マッピング失敗");

    var usVa = GeoIpRegionMapper.ParseIpApiJson("""{"status":"success","country":"United States","countryCode":"US","regionName":"Virginia","city":"Ashburn"}""")!;
    Assert(usVa.MappedAwsRegion == "us-east-1", "バージニアマッピング失敗");

    Assert(GeoIpRegionMapper.ParseIpApiJson("""{"status":"fail","message":"reserved range"}""") is null, "failをnullにできなかった");

    // freeipapi.com 形式（countryCode / countryName / regionName / cityName）の HTTPS 応答解析
    var freeJp = GeoIpRegionMapper.ParseHttpsGeoJson("""{"countryCode":"JP","countryName":"Japan","regionName":"Tokyo","cityName":"Chiyoda City"}""")!;
    Assert(freeJp.MappedAwsRegion == "ap-northeast-1" && freeJp.Country == "Japan" && freeJp.City == "Chiyoda City", "freeipapi 東京解析失敗");

    var freeKr = GeoIpRegionMapper.ParseHttpsGeoJson("""{"countryCode":"KR","countryName":"South Korea","regionName":"Seoul","cityName":"Yongsan-dong"}""")!;
    Assert(freeKr.MappedAwsRegion == "ap-northeast-2" && freeKr.Country == "South Korea", "freeipapi ソウル解析失敗");
});

Test("AppSettings: 旧基準（計測値・超）の閾値を新基準（ゲーム上のPing・以上）へ 1 回だけ引き継ぐ", () =>
{
    var tmp = Path.GetTempFileName();
    try
    {
        File.WriteAllText(tmp, """{"AutoPingThreshold":true,"HighPingThresholdMs":28}""");
        Assert(AppSettings.Load(tmp).HighPingThresholdMs == 35, "自動調整の旧閾値が基準の 35ms に上がらない");

        // 手動の「50ms 超」は、計測値 51ms 以上 = ゲーム上の 56ms 以上と同じ意味
        File.WriteAllText(tmp, """{"AutoPingThreshold":false,"HighPingThresholdMs":50}""");
        var manual = AppSettings.Load(tmp);
        Assert(manual.HighPingThresholdMs == 56, $"手動の旧閾値の換算が不正: {manual.HighPingThresholdMs}");
        manual.Save(tmp);
        Assert(AppSettings.Load(tmp).HighPingThresholdMs == 56, "保存後の再読み込みで二重に換算された");

        // 新規の設定は換算されない
        File.Delete(tmp);
        var fresh = AppSettings.Load(tmp);
        Assert(fresh.HighPingThresholdMs == 35, $"既定の閾値が 35ms ではない: {fresh.HighPingThresholdMs}");
        fresh.AutoPingThreshold = false;
        fresh.HighPingThresholdMs = 20;
        fresh.Save(tmp);
        Assert(AppSettings.Load(tmp).HighPingThresholdMs == 20, "新規設定の手動閾値が書き換わった");
    }
    finally
    {
        File.Delete(tmp);
    }
});

Test("AppSettings: 初回デフォルト値とJSON保存・読込の往復", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"dsg-settings-test-{Environment.ProcessId}.json");
    try
    {
        var def = new AppSettings();
        Assert(!def.StartupPromptShown, "初回は StartupPromptShown=false のはず");
        Assert(def.PromptOnGameLaunch && def.AutoDisableOnGameExit, "起動確認・終了自動解除は既定ONのはず");

        def.StartupPromptShown = true;
        def.AutoDisableOnAppExit = true;
        def.Save(tmp);

        var loaded = AppSettings.Load(tmp);
        Assert(loaded.StartupPromptShown && loaded.AutoDisableOnAppExit, "保存値の読込不一致");
    }
    finally
    {
        try { File.Delete(tmp); } catch { }
    }
});

DbDServerGuard.Tests.RegressionTests.RunAll(Test, catalog);
DbDServerGuard.Tests.NearestRegionTests.RunAll(Test, catalog);
DbDServerGuard.Tests.SecurityTests.RunAll(Test);
DbDServerGuard.Tests.PrivilegeSeparationTests.RunAll(Test, catalog);
DbDServerGuard.Tests.LocalizationTests.RunAll(Test);
DbDServerGuard.Tests.UpdateTests.RunAll(Test);
DbDServerGuard.Tests.FeedbackTests.RunAll(Test);
DbDServerGuard.Tests.SecurityFixTests.RunAll(Test);
DbDServerGuard.Tests.TrustedPathTests.RunAll(Test);

Test("HandshakeRttEstimator: ハンドシェイク往復から中央値RTTを算出し重複受信を除外", () =>
{
    var est = new HandshakeRttEstimator();
    // 1往復目: 46ms（韓国相当）、2発目の応答は無視されること
    est.OnPacket(PacketDirection.Sent, 1000.0);
    est.OnPacket(PacketDirection.Received, 1046.0);
    est.OnPacket(PacketDirection.Received, 1052.0);
    // 2往復目: 44ms
    est.OnPacket(PacketDirection.Sent, 1100.0);
    est.OnPacket(PacketDirection.Received, 1144.0);
    // 3往復目: 48ms
    est.OnPacket(PacketDirection.Sent, 1200.0);
    est.OnPacket(PacketDirection.Received, 1248.0);

    Assert(est.SampleCount == 3, $"サンプル数が不正: {est.SampleCount}");
    Assert(est.EstimatedPingMs == 46, $"推定Pingが不正: {est.EstimatedPingMs}");

    // 1ms 未満の極端なノイズは除外されること
    var noise = new HandshakeRttEstimator();
    noise.OnPacket(PacketDirection.Sent, 1000.0);
    noise.OnPacket(PacketDirection.Received, 1000.5);
    Assert(noise.EstimatedPingMs is null, "極短ノイズが採用された");

    // 送信バースト＋近接受信が混ざっても正しく元の送信とペアリングできること
    var burst = new HandshakeRttEstimator();
    burst.OnPacket(PacketDirection.Sent, 1000.0);
    burst.OnPacket(PacketDirection.Sent, 1020.0);
    burst.OnPacket(PacketDirection.Sent, 1044.0);
    // 1046ms の受信は 1000ms の送信に対する 46ms 応答であり、1044ms の送信（2ms差）は温存される
    burst.OnPacket(PacketDirection.Received, 1046.0);
    burst.OnPacket(PacketDirection.Received, 1090.0);
    Assert(burst.EstimatedPingMs == 46, $"バースト時の推定Pingが不正: {burst.EstimatedPingMs}");
});

Test("LiveServerConnection: ロビー判定とロード無通信明けの自動解除", () =>
{
    var tracker = new MatchTracker();
    var srv = IPAddress.Parse("54.115.72.101");

    // 15秒ロビー滞在（46ms計測）
    for (long t = 1000; t < 1015; t++)
    {
        tracker.Tick(t, new[] { new ServerTrafficSample(srv, 7779, 10, 10, EstimatedPingMs: 46) });
    }
    var lobby = tracker.GetCurrent(1014)!;
    Assert(lobby.IsLikelyLobby && lobby.EstimatedPingMs == 46, "ロビー判定またはPing保持に失敗");

    // マップロードで 5 秒間無通信を挟んだあと再開 → 試合移行（IsLikelyLobby == false）
    for (long t = 1015; t < 1020; t++)
    {
        tracker.Tick(t, Array.Empty<ServerTrafficSample>());
    }
    tracker.Tick(1020, new[] { new ServerTrafficSample(srv, 7779, 25, 25, EstimatedPingMs: 46) });
    var inMatch = tracker.GetCurrent(1020)!;
    Assert(!inMatch.IsLikelyLobby && inMatch.PassedLoadingPause, "ロード明けでロビーオーバーレイ解除に失敗");
});

Test("EtwUdpPayloadParser: ETW Event 42(Send) / 43(Recv) ペイロード解析とポート7770除外", () =>
{
    static byte[] BuildEtwPayload(byte[] daddr, byte[] saddr, ushort dport, ushort sport)
    {
        var buf = new byte[20];
        Array.Copy(daddr, 0, buf, 8, 4);
        Array.Copy(saddr, 0, buf, 12, 4);
        buf[16] = (byte)(dport >> 8);
        buf[17] = (byte)dport;
        buf[18] = (byte)(sport >> 8);
        buf[19] = (byte)sport;
        return buf;
    }

    // Event 42 (Send): 自分(192.168.132.199:55000) -> サーバー(54.115.162.158:7796)
    var send = EtwUdpPayloadParser.Parse(42, BuildEtwPayload(
        new byte[] { 54, 115, 162, 158 }, new byte[] { 192, 168, 132, 199 }, 7796, 55000))!.Value;
    Assert(send.RemoteAddress.ToString() == "54.115.162.158" && send.RemotePort == 7796 && send.Direction == PacketDirection.Sent, "ETW Send解析失敗");

    // Event 43 (Recv): サーバー(54.115.162.158:7796) -> 自分(192.168.132.199:55000)
    var recv = EtwUdpPayloadParser.Parse(43, BuildEtwPayload(
        new byte[] { 192, 168, 132, 199 }, new byte[] { 54, 115, 162, 158 }, 55000, 7796))!.Value;
    Assert(recv.RemoteAddress.ToString() == "54.115.162.158" && recv.RemotePort == 7796 && recv.Direction == PacketDirection.Received, "ETW Recv解析失敗");

    // 7770 ビーコンは除外されること
    var beacon = EtwUdpPayloadParser.Parse(42, BuildEtwPayload(
        new byte[] { 18, 181, 166, 168 }, new byte[] { 192, 168, 132, 199 }, 7770, 55000));
    Assert(beacon is null, "ETW 7770ビーコンが除外されていない");
});

Test("EtwUdpSniffer: x64 Win32 ETW 構造体サイズが仕様と1バイト単位で一致", () =>
{
    var (propsSize, logfileSize, recordSize) = DbDServerGuard.Service.Services.EtwUdpSniffer.GetStructSizes();
    Assert(propsSize == 120, $"EVENT_TRACE_PROPERTIES サイズ不一致: {propsSize}");
    Assert(logfileSize == 448, $"EVENT_TRACE_LOGFILEW サイズ不一致: {logfileSize}");
    Assert(recordSize == 112, $"EVENT_RECORD サイズ不一致: {recordSize}");
});

Test("GeoIpRegionMapper: 閾値(35ms)以上の東京・不明サーバーを韓国(ap-northeast-2)へ補正", () =>
{
    var (krFromJp, corr1) = GeoIpRegionMapper.ApplyPingRegionCorrection("ap-northeast-1", 40, 35);
    Assert(krFromJp == "ap-northeast-2" && corr1, "40msの東京誤判定が韓国へ補正されない");

    var (krFromNull, corr2) = GeoIpRegionMapper.ApplyPingRegionCorrection(null, 35, 35);
    Assert(krFromNull == "ap-northeast-2" && corr2, "35msちょうどの不明サーバーが韓国へ補正されない");

    var (jpStay, corr3) = GeoIpRegionMapper.ApplyPingRegionCorrection("ap-northeast-1", 34, 35);
    Assert(jpStay == "ap-northeast-1" && !corr3, "34msは東京のままのはず");

    var (hkStay, corr4) = GeoIpRegionMapper.ApplyPingRegionCorrection("ap-east-1", 56, 35);
    Assert(hkStay == "ap-east-1" && !corr4, "香港確定サーバーまで韓国に上書きされた");

    // Amazon本社（United States / Seattle）の WHOIS 誤判定は物理的に不可能な低Ping（20ms等）で採用しないこと
    Assert(GeoIpRegionMapper.IsLikelyWhoisHqArtifact("United States / Seattle", 20), "20msのシアトル誤判定を検知できなかった");
    Assert(!GeoIpRegionMapper.IsLikelyWhoisHqArtifact("United States / Seattle", 110), "110msの実シアトルまで誤除外した");
    Assert(!GeoIpRegionMapper.IsLikelyWhoisHqArtifact("Japan / Tokyo", 12), "東京を誤除外した");
});

Test("GamePing: 計測値に 5ms を足し、未計測は未計測のままにする", () =>
{
    Assert(GamePing.FromMeasured(17) == 22, "17ms が 22ms にならない");
    Assert(GamePing.FromMeasured(null) is null, "未計測に値が付いた");

    // この基準の回線では、東京（計測 17ms）は東京のまま、ソウル（計測 33ms）は韓国と判定されること
    var threshold = PingThresholdCalibrator.Calculate(17, 35).ThresholdMs;
    Assert(!GeoIpRegionMapper.ApplyPingRegionCorrection("ap-northeast-1", GamePing.FromMeasured(17), threshold).CorrectedByPing, "東京が韓国と判定された");
    Assert(GeoIpRegionMapper.ApplyPingRegionCorrection("ap-northeast-1", GamePing.FromMeasured(33), threshold).CorrectedByPing, "ソウルを見逃した");
});

Test("PingThresholdCalibrator: 高速回線・遅い家・九州逆転・DNS Aクエリ解析", () =>
{
    // 良い回線（東京の計測値 20ms 以下）は基準の 35ms のまま
    foreach (var (tokyo, seoul) in new[] { (8, 33), (17, 35), (20, 40) })
    {
        var fast = PingThresholdCalibrator.Calculate(tokyo, seoul);
        Assert(fast.CanDistinguishBackup && fast.ThresholdMs == 35, $"東京{tokyo}ms/ソウル{seoul}msの閾値が不正: {fast.ThresholdMs}");
    }

    // 遅い回線は、東京が 20ms を超えた分だけ基準に上乗せする（東京38ms -> 35+18=53ms）
    var slow = PingThresholdCalibrator.Calculate(38, 64);
    Assert(slow.CanDistinguishBackup && slow.ThresholdMs == 53, $"遅い回線の閾値が不正: {slow.ThresholdMs}");
    Assert(PingThresholdCalibrator.Calculate(21, null).ThresholdMs == 36, "ソウル未計測時に上乗せされない");

    // 九州などソウルの方が近い特殊な家（東京28ms / ソウル22ms）-> 判別不可と分かること
    var inverted = PingThresholdCalibrator.Calculate(28, 22);
    Assert(!inverted.CanDistinguishBackup && inverted.ThresholdMs == 43, $"逆転回線の安全閾値が不正: {inverted.ThresholdMs}");

    // オフライン（計測不可）-> フォールバック値を維持
    var offline = PingThresholdCalibrator.Calculate(null, null, fallbackThresholdMs: 30);
    Assert(offline.ThresholdMs == 30, $"オフライン維持失敗: {offline.ThresholdMs}");

    // DNS A クエリ生成＆CNAME混在応答パース
    var q = PingThresholdCalibrator.BuildDnsAQuery(0xABCD, "gamelift-ping.ap-northeast-2.api.aws");
    Assert(q[0] == 0xAB && q[1] == 0xCD, "Transaction ID 不一致");

    var resp = new List<byte>(q);
    resp[2] = 0x81; resp[3] = 0x80; // Response, NoError
    resp[7] = 1; // ANCOUNT = 1
    // 圧縮名ポインタ(0xC0 0x0C), Type A(1), Class IN(1), TTL(60), RDLENGTH(4), IP 3.34.42.183
    resp.AddRange(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 3, 34, 42, 183 });
    var ips = PingThresholdCalibrator.ParseDnsAResponse(0xABCD, resp.ToArray());
    Assert(ips.Count == 1 && ips[0].ToString() == "3.34.42.183", "DNS A 応答パース失敗");
});

Test("NetworkDashboardBuilder: 保護状態と接続状況に応じたノード状態・配色を正しく組み立てる", () =>
{
    var offline = NetworkDashboardBuilder.Build(
        serviceConnected: false, snifferRunning: false, snifferBackend: "ETW",
        isGameRunning: false,
        new ProtectionStatus(ProtectionHealth.Disabled, ProtectionWarnReason.None, null),
        catalog);
    Assert(offline.ServerNode.Tone == DashboardTone.Warning && offline.ServiceBadgeTone == DashboardTone.Warning, "未接続時の警告配色不一致");

    var tokyoLobby = NetworkDashboardBuilder.Build(
        serviceConnected: true, snifferRunning: true, snifferBackend: "ETW",
        isGameRunning: true,
        new ProtectionStatus(ProtectionHealth.Active, ProtectionWarnReason.None, new SortedSet<string> { "ap-northeast-1" }),
        catalog,
        connectionPhaseLabel: "ロビー", connectionRegionLabel: "東京", estimatedPingMs: 11);
    Assert(tokyoLobby.GameNode.Tone == DashboardTone.Success, "DbD起動中の配色が緑ではない");
    Assert(tokyoLobby.HostsNode.Subtitle == "ON · 東京のみ" && tokyoLobby.HostsNode.Tone == DashboardTone.Success, $"hosts表記不一致: {tokyoLobby.HostsNode.Subtitle}");
    Assert(tokyoLobby.ServerNode.Subtitle == "ロビー · 東京 11ms" && tokyoLobby.ServerNode.Tone == DashboardTone.Success, $"サーバー表記不一致: {tokyoLobby.ServerNode.Subtitle}");

    var foreign = NetworkDashboardBuilder.Build(
        serviceConnected: true, snifferRunning: true, snifferBackend: "ETW",
        isGameRunning: true,
        new ProtectionStatus(ProtectionHealth.Active, ProtectionWarnReason.None, new SortedSet<string> { "ap-northeast-1" }),
        catalog,
        connectionPhaseLabel: "ロビー", connectionRegionLabel: "ソウル", estimatedPingMs: 42, isOutsideAllowed: true);
    Assert(foreign.ServerNode.Tone == DashboardTone.Danger && foreign.Arrow2Tone == DashboardTone.Danger, "海外鯖接続時の赤警告不一致");
});

Console.WriteLine($"\nテスト結果: {passed} 件成功 / {failed} 件失敗");
return failed == 0 ? 0 : 1;
