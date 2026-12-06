using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// NAS 账号同步协议（MLSYNC1）：夹具互通（与安卓端同一文件/口令）、加密往返、
/// 合并规则（字段/CK/背景各自独立取新、墓碑）、本地编解码新增字段。
/// </summary>
public class SyncProtocolTest
{
    private const string FixturePassphrase = "test-sync-key-1234";

    private static string FixturePath(string name)
    {
        // 优先用复制到测试输出目录的夹具；否则从程序集位置向上找仓库根（.sln 所在目录）。
        var assemblyDir = Path.GetDirectoryName(typeof(SyncProtocolTest).Assembly.Location)!;
        var copied = Path.Combine(assemblyDir, "fixtures", name);
        if (File.Exists(copied)) return copied;
        var dir = new DirectoryInfo(assemblyDir);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuseLauncher.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "tests", "MuseLauncher.Core.Tests", "fixtures", name);
        Assert.True(File.Exists(path), "fixture not found: " + path);
        return path;
    }

    [Fact]
    public void FixtureDecrypt_MatchesPlainJson()
    {
        var cipher = File.ReadAllBytes(FixturePath("sync-fixture.bin"));
        var plainText = File.ReadAllText(FixturePath("sync-fixture-plain.json"));
        var decrypted = SyncCrypto.Decrypt(FixturePassphrase, cipher);
        var fromFixture = SyncPayloadCodec.FromJson(Encoding.UTF8.GetString(decrypted));
        var expected = SyncPayloadCodec.FromJson(plainText);

        Assert.Equal(expected.Version, fromFixture.Version);
        Assert.Equal(expected.DeviceId, fromFixture.DeviceId);
        Assert.Equal(expected.UpdatedAt, fromFixture.UpdatedAt);
        Assert.Equal(expected.Accounts.Count, fromFixture.Accounts.Count);
        for (var i = 0; i < expected.Accounts.Count; i++)
            AssertRecordsEqual(expected.Accounts[i], fromFixture.Accounts[i]);
    }

    [Fact]
    public void Fixture_HasExpectedShape()
    {
        var payload = SyncPayloadCodec.FromJson(File.ReadAllText(FixturePath("sync-fixture-plain.json")));
        var first = payload.Accounts.Single(record => record.Id == "acc-test-1");
        Assert.Equal("muse01", first.Name);
        Assert.Equal("主力", first.Tags);
        Assert.True(first.HasBackground);
        Assert.Equal("hatch_sess=TESTVALUE123; other_cookie=abc", first.Ck);
        Assert.False(first.Deleted);
        var tombstone = payload.Accounts.Single(record => record.Id == "acc-test-2");
        Assert.True(tombstone.Deleted);
    }

    [Fact]
    public void EncryptDecrypt_RoundTrip()
    {
        var payload = new SyncPayload
        {
            DeviceId = "win-test",
            UpdatedAt = 1796500003000,
            Accounts = new List<SyncAccountRecord>
            {
                new()
                {
                    Id = "acc-a", Name = "主力号", Tags = "电商,主力", Avatar = "m",
                    ProxyHome = "http://192.168.124.250:57881", ProxyOutside = "", ProxyMode = "home",
                    HasBackground = true, BgSha256 = "ab12", BgUpdatedAt = 100,
                    HasAvatar = true, AvatarSha256 = "cd34", AvatarUpdatedAt = 150,
                    Ck = "hatch_sess=xyz", CkUpdatedAt = 200, UpdatedAt = 300,
                },
                new() { Id = "acc-b", Name = "gone", UpdatedAt = 50, Deleted = true },
            },
        };
        var json = SyncPayloadCodec.ToJson(payload);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var encrypted = SyncCrypto.Encrypt("p@ss 口令", plainBytes);

        Assert.Equal(plainBytes.Length + SyncCrypto.OverheadBytes, encrypted.Length);
        Assert.Equal("MLSYNC1", Encoding.ASCII.GetString(encrypted, 0, 7));
        var decrypted = SyncCrypto.Decrypt("p@ss 口令", encrypted);
        Assert.Equal(plainBytes, decrypted);
        var back = SyncPayloadCodec.FromJson(Encoding.UTF8.GetString(decrypted));
        Assert.Equal("win-test", back.DeviceId);
        Assert.Equal(2, back.Accounts.Count);
        AssertRecordsEqual(payload.Accounts[0], back.Accounts[0]);
        Assert.True(back.Accounts[1].Deleted);
    }

    [Fact]
    public void Decrypt_WrongPassphrase_Throws()
    {
        var encrypted = SyncCrypto.Encrypt("right", Encoding.UTF8.GetBytes("{}"));
        Assert.ThrowsAny<Exception>(() => SyncCrypto.Decrypt("wrong", encrypted));
    }

    [Fact]
    public void Decrypt_BadMagic_Throws()
    {
        Assert.Throws<InvalidDataException>(() => SyncCrypto.Decrypt("x", new byte[64]));
    }

    [Fact]
    public void PayloadJson_UsesSpecFieldNames()
    {
        var json = SyncPayloadCodec.ToJson(new SyncPayload
        {
            DeviceId = "d",
            Accounts = new List<SyncAccountRecord> { new() { Id = "a", Name = "n" } },
        });
        foreach (var field in new[]
                 {
                     "\"version\"", "\"deviceId\"", "\"updatedAt\"", "\"accounts\"", "\"id\"", "\"name\"",
                     "\"tags\"", "\"avatar\"", "\"proxyHome\"", "\"proxyOutside\"", "\"proxyMode\"",
                     "\"hasBackground\"", "\"bgSha256\"", "\"bgUpdatedAt\"", "\"hasAvatar\"", "\"avatarSha256\"", "\"avatarUpdatedAt\"",
                    "\"ck\"", "\"ckUpdatedAt\"", "\"deleted\"",
                 })
            Assert.Contains(field, json);
    }

    // ---------- 合并规则 ----------

    private static SyncAccountRecord Rec(string id, long updatedAt, string name = "n") => new()
    {
        Id = id, Name = name, UpdatedAt = updatedAt,
    };

    private static SyncPayload Payload(params SyncAccountRecord[] records) => new()
    {
        DeviceId = "dev", Accounts = records.ToList(),
    };

    [Fact]
    public void Merge_FieldsFromNewerUpdatedAt()
    {
        var local = Payload(Rec("a", 100, "old"));
        var remote = Payload(Rec("a", 200, "new"));
        var merged = SyncMerger.Merge(local, remote, "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.Equal("new", record.Name);
        Assert.Equal(200, record.UpdatedAt);
    }

    [Fact]
    public void Merge_CkIndependentFromFields()
    {
        var localRec = Rec("a", 500, "local-fields");
        localRec.Ck = "hatch_sess=old"; localRec.CkUpdatedAt = 100;
        var remoteRec = Rec("a", 200, "remote-fields");
        remoteRec.Ck = "hatch_sess=new"; remoteRec.CkUpdatedAt = 900;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.Equal("local-fields", record.Name);       // 字段看 updatedAt：本地新
        Assert.Equal("hatch_sess=new", record.Ck);       // CK 看 ckUpdatedAt：远端新
        Assert.Equal(900, record.CkUpdatedAt);
        Assert.Equal(500, record.UpdatedAt);
    }

    [Fact]
    public void Merge_BackgroundIndependentByBgUpdatedAt()
    {
        var localRec = Rec("a", 500);
        localRec.HasBackground = false; localRec.BgUpdatedAt = 100;
        var remoteRec = Rec("a", 400);
        remoteRec.HasBackground = true; remoteRec.BgSha256 = "ff00"; remoteRec.BgUpdatedAt = 800;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.True(record.HasBackground);
        Assert.Equal("ff00", record.BgSha256);
        Assert.Equal(800, record.BgUpdatedAt);
    }

    [Fact]
    public void Merge_AvatarIndependentByAvatarUpdatedAt()
    {
        var localRec = Rec("a", 500, "local-fields");
        localRec.HasAvatar = false; localRec.AvatarUpdatedAt = 100;
        var remoteRec = Rec("a", 400, "remote-fields");
        remoteRec.HasAvatar = true; remoteRec.AvatarSha256 = "aa11"; remoteRec.AvatarUpdatedAt = 800;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.Equal("local-fields", record.Name);          // 字段看 updatedAt：本地新
        Assert.True(record.HasAvatar);                      // 头像看 avatarUpdatedAt：远端新
        Assert.Equal("aa11", record.AvatarSha256);
        Assert.Equal(800, record.AvatarUpdatedAt);
    }

    [Fact]
    public void Merge_AvatarClearWithNewerTimestampWins()
    {
        var localRec = Rec("a", 500);
        localRec.HasAvatar = true; localRec.AvatarSha256 = "aa11"; localRec.AvatarUpdatedAt = 100;
        var remoteRec = Rec("a", 400);
        remoteRec.HasAvatar = false; remoteRec.AvatarSha256 = ""; remoteRec.AvatarUpdatedAt = 900;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.False(record.HasAvatar);                     // 远端清除更新 → 清除传播
        Assert.Equal("", record.AvatarSha256);
        Assert.Equal(900, record.AvatarUpdatedAt);
    }

    [Fact]
    public void Merge_AvatarSetWithNewerTimestampBeatsOlderClear()
    {
        var localRec = Rec("a", 500);
        localRec.HasAvatar = true; localRec.AvatarSha256 = "bb22"; localRec.AvatarUpdatedAt = 900;
        var remoteRec = Rec("a", 400);
        remoteRec.HasAvatar = false; remoteRec.AvatarSha256 = ""; remoteRec.AvatarUpdatedAt = 100;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.True(record.HasAvatar);                      // 旧清除不能盖掉新头像（防复活口径）
        Assert.Equal("bb22", record.AvatarSha256);
        Assert.Equal(900, record.AvatarUpdatedAt);
    }

    [Fact]
    public void Merge_AvatarTieKeepsLocal()
    {
        var localRec = Rec("a", 500);
        localRec.HasAvatar = true; localRec.AvatarSha256 = "local"; localRec.AvatarUpdatedAt = 700;
        var remoteRec = Rec("a", 400);
        remoteRec.HasAvatar = true; remoteRec.AvatarSha256 = "remote"; remoteRec.AvatarUpdatedAt = 700;
        var merged = SyncMerger.Merge(Payload(localRec), Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.Equal("local", record.AvatarSha256);         // 并列本地优先，与其余各路一致
        Assert.Equal(700, record.AvatarUpdatedAt);
    }

    [Fact]
    public void PayloadJson_AvatarFieldsRoundTrip_AndLegacyDefaults()
    {
        var payload = new SyncPayload
        {
            DeviceId = "d",
            Accounts = new List<SyncAccountRecord>
            {
                new() { Id = "a", Name = "n", HasAvatar = true, AvatarSha256 = "ee55", AvatarUpdatedAt = 123 },
            },
        };
        var back = SyncPayloadCodec.FromJson(SyncPayloadCodec.ToJson(payload));
        var record = Assert.Single(back.Accounts);
        Assert.True(record.HasAvatar);
        Assert.Equal("ee55", record.AvatarSha256);
        Assert.Equal(123, record.AvatarUpdatedAt);

        // 老文档无头像字段 → 按无头像处理，不报错。
        var legacy = SyncPayloadCodec.FromJson("{\"version\":1,\"deviceId\":\"d\",\"updatedAt\":1,"
            + "\"accounts\":[{\"id\":\"a\",\"name\":\"n\"}]}");
        var legacyRecord = Assert.Single(legacy.Accounts);
        Assert.False(legacyRecord.HasAvatar);
        Assert.Equal("", legacyRecord.AvatarSha256);
        Assert.Equal(0, legacyRecord.AvatarUpdatedAt);
    }

    [Fact]
    public void Merge_TombstoneNewestWins()
    {
        var local = Payload(Rec("a", 100));
        var remoteRec = Rec("a", 300);
        remoteRec.Deleted = true;
        var merged = SyncMerger.Merge(local, Payload(remoteRec), "dev", 1000);
        Assert.True(Assert.Single(merged.Accounts).Deleted);
    }

    [Fact]
    public void Merge_TombstoneOlderThanLocalUpdate_Loses()
    {
        var local = Payload(Rec("a", 500, "still-here"));
        var remoteRec = Rec("a", 300);
        remoteRec.Deleted = true;
        var merged = SyncMerger.Merge(local, Payload(remoteRec), "dev", 1000);
        var record = Assert.Single(merged.Accounts);
        Assert.False(record.Deleted);
        Assert.Equal("still-here", record.Name);
    }

    [Fact]
    public void Merge_UnionOfDisjointIds()
    {
        var merged = SyncMerger.Merge(Payload(Rec("a", 1)), Payload(Rec("b", 2), Rec("c", 3)), "dev", 1000);
        Assert.Equal(3, merged.Accounts.Count);
        Assert.Equal(new[] { "a", "b", "c" }, merged.Accounts.Select(record => record.Id).ToArray());
        Assert.Equal("dev", merged.DeviceId);
        Assert.Equal(1000, merged.UpdatedAt);
    }

    // ---------- 防重复合并（两端各建一份同一账号） ----------

    private static SyncAccountRecord DupRec(string id, long updatedAt, string name, string home, string outside) => new()
    {
        Id = id, Name = name, UpdatedAt = updatedAt, ProxyHome = home, ProxyOutside = outside,
    };

    [Fact]
    public void Dedupe_SameNameSameProxies_MergesIntoNewerAndTombstonesOther()
    {
        var local = Payload(DupRec("win", 100, "Worker_02", "http://h:1", "http://o:2"));
        var remote = Payload(DupRec("phone", 200, "Worker_02", "http://h:1", "http://o:2"));
        var report = SyncMerger.MergeWithReport(local, remote, "dev", 5000);
        Assert.Equal(new[] { "Worker_02" }, report.MergedDuplicateNames.ToArray());
        Assert.Equal(2, report.Payload.Accounts.Count);
        var survivor = Assert.Single(report.Payload.Accounts, record => !record.Deleted);
        Assert.Equal("phone", survivor.Id); // updatedAt 较新者保留 id
        Assert.Equal(200, survivor.UpdatedAt);
        var tombstone = Assert.Single(report.Payload.Accounts, record => record.Deleted);
        Assert.Equal("win", tombstone.Id);
        Assert.Equal(5000, tombstone.UpdatedAt); // 墓碑时间盖为合并时刻
    }

    [Fact]
    public void Dedupe_SameNameDifferentProxy_NoMerge()
    {
        var local = Payload(DupRec("a", 100, "Same", "http://h:1", ""));
        var remote = Payload(DupRec("b", 200, "Same", "http://h:9", ""));
        var report = SyncMerger.MergeWithReport(local, remote, "dev", 5000);
        Assert.Empty(report.MergedDuplicateNames);
        Assert.Equal(2, report.Payload.Accounts.Count(record => !record.Deleted));
    }

    [Fact]
    public void Dedupe_DifferentNameSameProxy_NoMerge()
    {
        var local = Payload(DupRec("a", 100, "One", "http://h:1", "http://o:2"));
        var remote = Payload(DupRec("b", 200, "Two", "http://h:1", "http://o:2"));
        var report = SyncMerger.MergeWithReport(local, remote, "dev", 5000);
        Assert.Empty(report.MergedDuplicateNames);
        Assert.Equal(2, report.Payload.Accounts.Count(record => !record.Deleted));
    }

    [Fact]
    public void Dedupe_NameCaseSensitive_NoMerge()
    {
        var local = Payload(DupRec("a", 100, "Worker", "http://h:1", ""));
        var remote = Payload(DupRec("b", 200, "worker", "http://h:1", ""));
        var report = SyncMerger.MergeWithReport(local, remote, "dev", 5000);
        Assert.Empty(report.MergedDuplicateNames);
        Assert.Equal(2, report.Payload.Accounts.Count(record => !record.Deleted));
    }

    [Fact]
    public void Dedupe_SurvivorKeepsNewerCkFromLoser()
    {
        var localRec = DupRec("a", 300, "Dup", "http://h:1", "");
        localRec.Ck = "hatch_sess=old"; localRec.CkUpdatedAt = 100;
        var remoteRec = DupRec("b", 200, "Dup", "http://h:1", "");
        remoteRec.Ck = "hatch_sess=new"; remoteRec.CkUpdatedAt = 900;
        var report = SyncMerger.MergeWithReport(Payload(localRec), Payload(remoteRec), "dev", 5000);
        var survivor = Assert.Single(report.Payload.Accounts, record => !record.Deleted);
        Assert.Equal("a", survivor.Id);                    // 字段时间戳新者是幸存者
        Assert.Equal("hatch_sess=new", survivor.Ck);       // CK 仍按 ckUpdatedAt 从组内取新
        Assert.Equal(900, survivor.CkUpdatedAt);
        Assert.Equal(300, survivor.UpdatedAt);
        var tombstone = Assert.Single(report.Payload.Accounts, record => record.Deleted);
        Assert.Equal("b", tombstone.Id);
    }

    [Fact]
    public void Dedupe_SurvivorKeepsNewerAvatarFromLoser()
    {
        var localRec = DupRec("a", 300, "Dup", "http://h:1", "");
        localRec.HasAvatar = false; localRec.AvatarUpdatedAt = 100;
        var remoteRec = DupRec("b", 200, "Dup", "http://h:1", "");
        remoteRec.HasAvatar = true; remoteRec.AvatarSha256 = "cc33"; remoteRec.AvatarUpdatedAt = 900;
        var report = SyncMerger.MergeWithReport(Payload(localRec), Payload(remoteRec), "dev", 5000);
        var survivor = Assert.Single(report.Payload.Accounts, record => !record.Deleted);
        Assert.Equal("a", survivor.Id);
        Assert.True(survivor.HasAvatar);                    // 头像按 avatarUpdatedAt 从组内取新
        Assert.Equal("cc33", survivor.AvatarSha256);
        Assert.Equal(900, survivor.AvatarUpdatedAt);
    }

    [Fact]
    public void Dedupe_ExistingTombstonesUntouched()
    {
        var dead = DupRec("dead", 50, "Worker_02", "http://h:1", "http://o:2");
        dead.Deleted = true;
        var local = Payload(DupRec("win", 100, "Worker_02", "http://h:1", "http://o:2"), dead);
        var remote = Payload(DupRec("phone", 200, "Worker_02", "http://h:1", "http://o:2"));
        var report = SyncMerger.MergeWithReport(local, remote, "dev", 5000);
        // 墓碑不参与分组：存活组仍是 win+phone 两条 → 合并；旧墓碑原样保留。
        Assert.Equal(new[] { "Worker_02" }, report.MergedDuplicateNames.ToArray());
        var oldTombstone = report.Payload.Accounts.Single(record => record.Id == "dead");
        Assert.True(oldTombstone.Deleted);
        Assert.Equal(50, oldTombstone.UpdatedAt);
    }

    // ---------- 账号顺序（accountOrder / orderUpdatedAt） ----------

    private static SyncPayload OrderedPayload(long orderUpdatedAt, params string[] order) => new()
    {
        DeviceId = "dev",
        AccountOrder = order.ToList(),
        OrderUpdatedAt = orderUpdatedAt,
    };

    [Fact]
    public void PayloadJson_OrderFields_RoundTrip()
    {
        var payload = OrderedPayload(4242, "acc-b", "acc-a");
        payload.Accounts.Add(Rec("acc-a", 1));
        var json = SyncPayloadCodec.ToJson(payload);
        Assert.Contains("\"accountOrder\"", json);
        Assert.Contains("\"orderUpdatedAt\"", json);
        var back = SyncPayloadCodec.FromJson(json);
        Assert.Equal(new[] { "acc-b", "acc-a" }, back.AccountOrder!.ToArray());
        Assert.Equal(4242, back.OrderUpdatedAt);
    }

    [Fact]
    public void PayloadJson_NoOrder_OmitsFieldsAndParsesAsAbsent()
    {
        var json = SyncPayloadCodec.ToJson(Payload(Rec("a", 1)));
        Assert.DoesNotContain("accountOrder", json);
        Assert.DoesNotContain("orderUpdatedAt", json);
        var back = SyncPayloadCodec.FromJson(json);
        Assert.Null(back.AccountOrder);
        Assert.Equal(0, back.OrderUpdatedAt);

        // 旧文档（安卓旧版/历史文件）无顺序字段：按未提供处理，不报错。
        var legacy = SyncPayloadCodec.FromJson("{\"version\":1,\"deviceId\":\"x\",\"updatedAt\":5,\"accounts\":[]}");
        Assert.Null(legacy.AccountOrder);
        Assert.Equal(0, legacy.OrderUpdatedAt);
    }

    [Fact]
    public void Merge_OrderFromNewerOrderUpdatedAt()
    {
        var local = OrderedPayload(100, "a", "b");
        var remote = OrderedPayload(200, "b", "a");
        var merged = SyncMerger.Merge(local, remote, "dev", 1000);
        Assert.Equal(new[] { "b", "a" }, merged.AccountOrder!.ToArray());
        Assert.Equal(200, merged.OrderUpdatedAt);
    }

    [Fact]
    public void Merge_OrderLocalNewerWins_AndTieKeepsLocal()
    {
        var local = OrderedPayload(300, "b", "a");
        var remote = OrderedPayload(200, "a", "b");
        var merged = SyncMerger.Merge(local, remote, "dev", 1000);
        Assert.Equal(new[] { "b", "a" }, merged.AccountOrder!.ToArray());
        Assert.Equal(300, merged.OrderUpdatedAt);

        var tie = SyncMerger.Merge(OrderedPayload(200, "a", "b"), OrderedPayload(200, "b", "a"), "dev", 1000);
        Assert.Equal(new[] { "a", "b" }, tie.AccountOrder!.ToArray());
    }

    [Fact]
    public void Merge_OrderOneSideAbsent_TimestampDecides()
    {
        // 本地未提供（旧版），远端提供且时间戳更新 → 采用远端顺序。
        var merged = SyncMerger.Merge(Payload(), OrderedPayload(50, "x", "y"), "dev", 1000);
        Assert.Equal(new[] { "x", "y" }, merged.AccountOrder!.ToArray());
        Assert.Equal(50, merged.OrderUpdatedAt);

        // 双方都未提供 → 保持未提供。
        var none = SyncMerger.Merge(Payload(), Payload(), "dev", 1000);
        Assert.Null(none.AccountOrder);
        Assert.Equal(0, none.OrderUpdatedAt);
    }

    [Fact]
    public void ApplyOrder_MissingAppended_UnknownAndTombstoneIgnored()
    {
        var existing = new[] { "a", "b", "c" };
        // 顺序只提 c、a：b 按原相对顺序追加尾部。
        Assert.Equal(new[] { "c", "a", "b" }, SyncMerger.ApplyAccountOrder(existing, new[] { "c", "a" }).ToArray());
        // 顺序里含已删除 id（gone）与重复 id：忽略未知、重复只取首次。
        Assert.Equal(new[] { "b", "a", "c" }, SyncMerger.ApplyAccountOrder(existing, new[] { "gone", "b", "b", "a" }).ToArray());
        // 未提供顺序 → 原样返回。
        Assert.Equal(existing, SyncMerger.ApplyAccountOrder(existing, null).ToArray());
        // 空顺序 → 原样返回。
        Assert.Equal(existing, SyncMerger.ApplyAccountOrder(existing, Array.Empty<string>()).ToArray());
    }

    private sealed class MemoryKv : IKeyValueStore
    {
        public readonly Dictionary<string, object?> Data = new();
        public string? GetString(string key, string? fallback) => Data.TryGetValue(key, out var value) && value is string s ? s : fallback;
        public long GetLong(string key, long fallback) => Data.TryGetValue(key, out var value) && value is long l ? l : fallback;
        public bool GetBoolean(string key, bool fallback) => Data.TryGetValue(key, out var value) && value is bool b ? b : fallback;
        public void PutAll(IReadOnlyDictionary<string, object?> values)
        {
            foreach (var (key, value) in values) Data[key] = value;
        }
        public void PutString(string key, string? value) => PutAll(new Dictionary<string, object?> { [key] = value });
        public void PutLong(string key, long value) => PutAll(new Dictionary<string, object?> { [key] = value });
        public void PutBoolean(string key, bool value) => PutAll(new Dictionary<string, object?> { [key] = value });
    }

    [Fact]
    public void Store_ReorderBySyncIds_AppliesAppendsAndReportsChange()
    {
        var kv = new MemoryKv();
        var accounts = new List<Account>
        {
            new(1, "one") { SyncId = "s-1" },
            new(2, "two") { SyncId = "s-2" },
            new(3, "three") { SyncId = "s-3" },
        };
        kv.Data["list"] = AccountJsonCodec.ToJson(accounts);
        var store = new AccountsStore(kv);

        // 远端顺序只给了 s-3、s-1 和一个已删除的 s-gone：s-2 追加尾部，s-gone 忽略。
        Assert.True(store.ReorderBySyncIds(new[] { "s-3", "s-gone", "s-1" }));
        Assert.Equal(new[] { "three", "one", "two" }, store.All().Select(account => account.Name).ToArray());

        // 顺序无变化 → 返回 false 且不重复落盘。
        Assert.False(store.ReorderBySyncIds(new[] { "s-3", "s-1", "s-2" }));

        // 顺序时间戳存取。
        store.SetSyncOrderUpdatedAt(777);
        Assert.Equal(777, new AccountsStore(kv).GetSyncOrderUpdatedAt());
    }

    [Fact]
    public void Store_SyncUsername_StoredWinsAndBlankFallsBackToMuse()
    {
        var kv = new MemoryKv();

        // 从未存过（老用户升级场景）→ 回退 muse，连接行为与写死时一致。
        Assert.Equal("muse", new AccountsStore(kv).GetSyncUsername());
        Assert.Equal(AccountsStore.DefaultSyncUsername, new AccountsStore(kv).GetSyncUsername());

        // 存了就用存的，且跨实例持久。
        new AccountsStore(kv).SetSyncUsername("alice");
        Assert.Equal("alice", new AccountsStore(kv).GetSyncUsername());

        // 保存时去空白。
        new AccountsStore(kv).SetSyncUsername("  bob  ");
        Assert.Equal("bob", new AccountsStore(kv).GetSyncUsername());

        // 存空/纯空白/null → 回退 muse。
        new AccountsStore(kv).SetSyncUsername("");
        Assert.Equal("muse", new AccountsStore(kv).GetSyncUsername());
        new AccountsStore(kv).SetSyncUsername("   ");
        Assert.Equal("muse", new AccountsStore(kv).GetSyncUsername());
        new AccountsStore(kv).SetSyncUsername(null);
        Assert.Equal("muse", new AccountsStore(kv).GetSyncUsername());
    }

    // ---------- 本地编解码新增字段 ----------

    [Fact]
    public void AccountCodec_SyncFieldsRoundTrip()
    {
        var accounts = new List<Account>
        {
            new(3, "同步") { SyncId = "acc-xyz", UpdatedAt = 123456789, CkUpdatedAt = 987654 },
        };
        var json = AccountJsonCodec.ToJson(accounts);
        Assert.Contains("\"syncId\"", json!);
        var back = AccountJsonCodec.FromJsonOrNull(json)!;
        Assert.Equal("acc-xyz", back[0].SyncId);
        Assert.Equal(123456789, back[0].UpdatedAt);
        Assert.Equal(987654, back[0].CkUpdatedAt);
        Assert.Equal("acc-xyz", accounts[0].Clone().SyncId);
    }

    [Fact]
    public void AccountCodec_LegacyJson_SyncFieldsDefault()
    {
        var back = AccountJsonCodec.FromJsonOrNull("[{\"id\":1,\"name\":\"a\"}]")!;
        Assert.Equal("", back[0].SyncId);
        Assert.Equal(0, back[0].UpdatedAt);
        Assert.Equal(0, back[0].CkUpdatedAt);
    }

    [Fact]
    public void LocalState_RoundTrip()
    {
        var state = new SyncLocalState();
        state.KnownCk["acc-1"] = "hatch_sess=v";
        state.KnownBgSha["acc-1"] = "beef";
        state.KnownBgUpdatedAt["acc-1"] = 42;
        state.Tombstones.Add(new SyncAccountRecord { Id = "acc-9", Deleted = true, UpdatedAt = 7, Name = "gone" });
        var back = SyncLocalState.FromJson(state.ToJson());
        Assert.Equal("hatch_sess=v", back.KnownCk["acc-1"]);
        Assert.Equal("beef", back.KnownBgSha["acc-1"]);
        Assert.Equal(42, back.KnownBgUpdatedAt["acc-1"]);
        var stone = Assert.Single(back.Tombstones);
        Assert.Equal("acc-9", stone.Id);
        Assert.True(stone.Deleted);
        Assert.Equal(7, stone.UpdatedAt);
    }

    [Fact]
    public void LocalState_AvatarRoundTrip_AndLegacyDefaults()
    {
        var state = new SyncLocalState();
        state.KnownAvatarSha["acc-1"] = "cafe";
        state.KnownAvatarUpdatedAt["acc-1"] = 4242;
        state.Tombstones.Add(new SyncAccountRecord
        {
            Id = "acc-9", Deleted = true, UpdatedAt = 7, Name = "gone",
            AvatarSha256 = "deed", AvatarUpdatedAt = 99,
        });
        var back = SyncLocalState.FromJson(state.ToJson());
        Assert.Equal("cafe", back.KnownAvatarSha["acc-1"]);
        Assert.Equal(4242, back.KnownAvatarUpdatedAt["acc-1"]);
        var stone = Assert.Single(back.Tombstones);
        Assert.Equal("deed", stone.AvatarSha256);           // 墓碑保留头像字段（删远端 av_ 文件的依据）
        Assert.Equal(99, stone.AvatarUpdatedAt);

        // 旧状态 JSON 无头像键 → 空字典，不报错。
        var legacy = SyncLocalState.FromJson("{\"knownCk\":{},\"tombstones\":[]}");
        Assert.Empty(legacy.KnownAvatarSha);
        Assert.Empty(legacy.KnownAvatarUpdatedAt);
    }

    [Fact]
    public void Tags_ConvertBetweenListAndSyncString()
    {
        Assert.Equal("电商,主力", SyncAccountRecord.TagsToSync(new List<string> { "电商", "主力" }));
        Assert.Equal(new List<string> { "电商", "主力" }, SyncAccountRecord.TagsFromSync("电商，主力"));
        Assert.Equal(new List<string> { "主力" }, SyncAccountRecord.TagsFromSync("主力"));
        Assert.Empty(SyncAccountRecord.TagsFromSync(""));
    }

    private static void AssertRecordsEqual(SyncAccountRecord expected, SyncAccountRecord actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Tags, actual.Tags);
        Assert.Equal(expected.Avatar, actual.Avatar);
        Assert.Equal(expected.ProxyHome, actual.ProxyHome);
        Assert.Equal(expected.ProxyOutside, actual.ProxyOutside);
        Assert.Equal(expected.ProxyMode, actual.ProxyMode);
        Assert.Equal(expected.HasBackground, actual.HasBackground);
        Assert.Equal(expected.BgSha256, actual.BgSha256);
        Assert.Equal(expected.BgUpdatedAt, actual.BgUpdatedAt);
        Assert.Equal(expected.HasAvatar, actual.HasAvatar);
        Assert.Equal(expected.AvatarSha256, actual.AvatarSha256);
        Assert.Equal(expected.AvatarUpdatedAt, actual.AvatarUpdatedAt);
        Assert.Equal(expected.Ck, actual.Ck);
        Assert.Equal(expected.CkUpdatedAt, actual.CkUpdatedAt);
        Assert.Equal(expected.UpdatedAt, actual.UpdatedAt);
        Assert.Equal(expected.Deleted, actual.Deleted);
    }
}
