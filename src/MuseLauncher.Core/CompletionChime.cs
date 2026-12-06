using System.IO;

namespace MuseLauncher.Core;

/// <summary>
/// 任务完成提示音的 WAV 合成（纯逻辑，可单元测试）：双音正弦铃声（高音起、更高音收），
/// 带指数衰减包络避免爆音。按账号派生半音偏移，多号并行时可凭音高分辨是哪个账号完成。
/// 播放由宿主用 SoundPlayer 完成，本类只负责生成 16-bit PCM WAV 字节。
/// </summary>
public static class CompletionChime
{
    public const int SampleRate = 22050;
    private const double BaseFreq = 1318.51; // E6
    private const double SecondRatio = 1.335; // 约大三度上行
    private const double NoteSeconds = 0.16;
    private const double TotalSeconds = 0.55;
    private const double Peak = 0.5;

    /// <summary>账号 → 半音偏移（-2..+2），同一账号恒定、不同账号尽量分散。</summary>
    public static int SemitoneOffsetForAccount(long accountId)
    {
        if (accountId <= 0) return 0;
        return (int)(accountId * 7 % 5) - 2;
    }

    /// <summary>生成完整 WAV（含 44 字节头）。semitoneOffset 会整体平移两个音的音高。</summary>
    public static byte[] BuildWav(int semitoneOffset = 0)
    {
        var shift = Math.Pow(2.0, semitoneOffset / 12.0);
        var f1 = BaseFreq * shift;
        var f2 = BaseFreq * SecondRatio * shift;
        var totalSamples = (int)(SampleRate * TotalSeconds);
        var noteSamples = (int)(SampleRate * NoteSeconds);
        var data = new byte[totalSamples * 2];
        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)SampleRate;
            double sample;
            if (i < noteSamples)
            {
                var env = Math.Min(1.0, i / (SampleRate * 0.01)) * Math.Exp(-2.2 * t / TotalSeconds);
                sample = Math.Sin(2 * Math.PI * f1 * t) * env;
            }
            else
            {
                var t2 = t - NoteSeconds;
                var env = Math.Exp(-3.2 * t2 / (TotalSeconds - NoteSeconds));
                sample = Math.Sin(2 * Math.PI * f2 * t2) * env;
            }
            var v = (short)(Math.Clamp(sample * Peak, -1.0, 1.0) * short.MaxValue);
            data[i * 2] = (byte)(v & 0xFF);
            data[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + data.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1); // PCM
        w.Write((short)1); // mono
        w.Write(SampleRate);
        w.Write(SampleRate * 2); // byte rate
        w.Write((short)2); // block align
        w.Write((short)16); // bits per sample
        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        w.Flush();
        return ms.ToArray();
    }
}
