using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>CEO 平台入口地址逻辑：默认值、空值回退、http/https 校验与持久化。</summary>
public sealed class CeoPlatformHelperTest
{
    private sealed class MemoryKvStore : IKeyValueStore
    {
        private readonly Dictionary<string, object?> data = new();
        public string? GetString(string key, string? defaultValue) => data.TryGetValue(key, out var v) && v is string s ? s : defaultValue;
        public long GetLong(string key, long defaultValue) => data.TryGetValue(key, out var v) && v is long l ? l : defaultValue;
        public bool GetBoolean(string key, bool defaultValue) => data.TryGetValue(key, out var v) && v is bool b ? b : defaultValue;
        public void PutString(string key, string? value) => data[key] = value;
        public void PutLong(string key, long value) => data[key] = value;
        public void PutBoolean(string key, bool value) => data[key] = value;
        public void PutAll(IReadOnlyDictionary<string, object?> values)
        {
            foreach (var kv in values) data[kv.Key] = kv.Value;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_EmptyFallsBackToDefault(string? input)
    {
        Assert.Equal("http://192.168.124.251:39290", CeoPlatformHelper.Normalize(input));
        Assert.Equal(CeoPlatformHelper.DefaultUrl, CeoPlatformHelper.Normalize(input));
    }

    [Fact]
    public void Normalize_TrimsButKeepsCustomUrl()
    {
        Assert.Equal("https://ceo.example.com:8443/path",
            CeoPlatformHelper.Normalize("  https://ceo.example.com:8443/path  "));
    }

    [Theory]
    [InlineData("http://192.168.124.251:39290", true)]
    [InlineData("https://ceo.example.com", true)]
    [InlineData("HTTP://192.168.1.10:39290", true)]
    [InlineData("  http://192.168.1.10:39290  ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("192.168.124.251:39290", false)]
    [InlineData("ftp://192.168.1.10", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://", false)]
    [InlineData("https://", false)]
    public void IsValidHttpUrl_OnlyHttpAndHttpsWithHost(string? input, bool expected)
    {
        Assert.Equal(expected, CeoPlatformHelper.IsValidHttpUrl(input));
    }

    [Fact]
    public void Store_DefaultsThenPersistsCustomUrl()
    {
        var kv = new MemoryKvStore();
        var store = new AccountsStore(kv);
        Assert.Equal(CeoPlatformHelper.DefaultUrl, store.GetCeoPlatformUrl());

        store.SetCeoPlatformUrl("  http://10.0.0.8:39290  ");
        Assert.Equal("http://10.0.0.8:39290", new AccountsStore(kv).GetCeoPlatformUrl());

        // 清空恢复默认
        store.SetCeoPlatformUrl("");
        Assert.Equal(CeoPlatformHelper.DefaultUrl, store.GetCeoPlatformUrl());
    }
}
