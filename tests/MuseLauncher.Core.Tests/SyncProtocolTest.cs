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
                     "\"hasBackground\"", "\"bgSha256\"", "\"bgUpdatedAt\"", "\"ck\"", "\"ckUpdatedAt\"", "\"deleted\"",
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
        Assert.Equal(expected.Ck, actual.Ck);
        Assert.Equal(expected.CkUpdatedAt, actual.CkUpdatedAt);
        Assert.Equal(expected.UpdatedAt, actual.UpdatedAt);
        Assert.Equal(expected.Deleted, actual.Deleted);
    }
}
