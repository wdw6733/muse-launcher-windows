using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>自定义背景图与完成铃声（2026-12 新增）：编解码往返、页面脚本契约、WAV 合成与账号音高派生。</summary>
public class BackgroundAndSoundTest
{
    [Fact]
    public void RoundTrip_PreservesBackgroundImage()
    {
        var accounts = new List<Account>
        {
            new(3, "有背景") { BackgroundImage = "bg_3_123.jpg" },
            new(4, "无背景"),
        };
        var json = AccountJsonCodec.ToJson(accounts);
        var back = AccountJsonCodec.FromJsonOrNull(json)!;
        Assert.Equal(2, back.Count);
        Assert.Equal("bg_3_123.jpg", back[0].BackgroundImage);
        Assert.Equal("", back[1].BackgroundImage);
    }

    [Fact]
    public void LegacyJson_BackgroundDefaultsToEmpty()
    {
        var back = AccountJsonCodec.FromJsonOrNull("[{\"id\":1,\"name\":\"a\"}]")!;
        Assert.Single(back);
        Assert.Equal("", back[0].BackgroundImage);
    }

    [Fact]
    public void Clone_CopiesBackgroundImage()
    {
        var account = new Account(7, "克隆") { BackgroundImage = "bg_7_9.jpg" };
        var clone = account.Clone();
        Assert.Equal("bg_7_9.jpg", clone.BackgroundImage);
    }

    [Fact]
    public void BackgroundScript_ApplyInstallsTransparentStyle()
    {
        var js = BackgroundHelper.BuildSyncScript(true);
        Assert.Contains(BackgroundHelper.StyleElementId, js);
        Assert.Contains("createElement('style')", js);
        Assert.Contains("html,body{background:transparent !important;}", js);
    }

    [Fact]
    public void BackgroundScript_RemoveDeletesSameElement()
    {
        var js = BackgroundHelper.BuildSyncScript(false);
        Assert.Contains(BackgroundHelper.StyleElementId, js);
        Assert.Contains("removeChild", js);
        Assert.DoesNotContain("createElement", js);
    }

    [Fact]
    public void ChimeWav_HasValidRiffHeaderAndExpectedLength()
    {
        var wav = CompletionChime.BuildWav();
        Assert.True(wav.Length > 44);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        var dataLength = BitConverter.ToInt32(wav, 40);
        Assert.Equal(wav.Length - 44, dataLength);
        // 0.55 秒 * 22050 Hz * 2 字节（16-bit 单声道）
        Assert.Equal((int)(CompletionChime.SampleRate * 0.55) * 2, dataLength);
    }

    [Fact]
    public void ChimeWav_IsNotSilentAndSemitoneShiftsPitch()
    {
        var plain = CompletionChime.BuildWav(0);
        var shifted = CompletionChime.BuildWav(3);
        Assert.NotEqual(plain, shifted);
        var peak = 0;
        for (var i = 44; i + 1 < plain.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(plain, i)));
        Assert.True(peak > 1000, "合成铃声不应是静音");
    }

    /// <summary>最小 Dictionary 键值实现（与 AccountsStoreTest 同款假 KV）</summary>
    private sealed class FakeKv : IKeyValueStore
    {
        public readonly Dictionary<string, object?> M = new();

        public string? GetString(string key, string? defValue)
            => M.TryGetValue(key, out var v) && v is string s ? s : defValue;

        public long GetLong(string key, long defValue)
            => M.TryGetValue(key, out var v) && v is long l ? l : defValue;

        public bool GetBoolean(string key, bool defValue)
            => M.TryGetValue(key, out var v) && v is bool b ? b : defValue;

        public void PutAll(IReadOnlyDictionary<string, object?> values)
        {
            foreach (var (k, v) in values) M[k] = v;
        }

        public void PutString(string key, string? value) => M[key] = value;
        public void PutLong(string key, long value) => M[key] = value;
        public void PutBoolean(string key, bool value) => M[key] = value;
    }

    [Fact]
    public void CompletionSound_DefaultsOnAndPersists()
    {
        var kv = new FakeKv();
        var store = new AccountsStore(kv);
        Assert.True(store.IsCompletionSoundEnabled());
        store.SetCompletionSoundEnabled(false);
        Assert.False(store.IsCompletionSoundEnabled());
        Assert.False(new AccountsStore(kv).IsCompletionSoundEnabled());
        store.SetCompletionSoundEnabled(true);
        Assert.True(new AccountsStore(kv).IsCompletionSoundEnabled());
    }

    [Fact]
    public void SemitoneOffset_IsStablePerAccountAndBounded()
    {
        for (long id = 1; id <= 20; id++)
        {
            var offset = CompletionChime.SemitoneOffsetForAccount(id);
            Assert.InRange(offset, -2, 2);
            Assert.Equal(offset, CompletionChime.SemitoneOffsetForAccount(id));
        }
        Assert.Equal(0, CompletionChime.SemitoneOffsetForAccount(0));
    }
}
