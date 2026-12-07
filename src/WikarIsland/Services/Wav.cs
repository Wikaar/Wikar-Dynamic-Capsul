using System;
using System.Buffers.Binary;
using System.Text;

namespace WikarIsland.Services;

/// <summary>
/// Фразы своего голоса хранятся в кэше как WAV: заголовок 44 байта и сырой PCM 24 кГц, 16 бит, моно —
/// ровно то, что играет <see cref="PcmVoicePlayer"/>, без декодирования.
/// </summary>
public static class Wav
{
    private const int HeaderSize = 44;

    /// <summary>Обернуть PCM в WAV.</summary>
    public static byte[] Wrap(byte[] pcm, int length)
    {
        var wav = new byte[HeaderSize + length];
        Span<byte> h = wav;
        Encoding.ASCII.GetBytes("RIFF", h[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..8], 36 + length);
        Encoding.ASCII.GetBytes("WAVE", h[8..12]);
        Encoding.ASCII.GetBytes("fmt ", h[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(h[16..20], 16);            // размер блока fmt
        BinaryPrimitives.WriteInt16LittleEndian(h[20..22], 1);             // PCM
        BinaryPrimitives.WriteInt16LittleEndian(h[22..24], 1);             // моно
        BinaryPrimitives.WriteInt32LittleEndian(h[24..28], PcmVoicePlayer.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h[28..32], PcmVoicePlayer.SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h[32..34], 2);             // байт на сэмпл
        BinaryPrimitives.WriteInt16LittleEndian(h[34..36], 16);            // бит на сэмпл
        Encoding.ASCII.GetBytes("data", h[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(h[40..44], length);
        Buffer.BlockCopy(pcm, 0, wav, HeaderSize, length);
        return wav;
    }

    /// <summary>Это наш WAV (24 кГц, 16 бит, моно)? Тогда где в нём звук. Старые mp3 из кэша сюда не подходят.</summary>
    public static bool TryGetPcm(byte[] data, out int offset, out int length)
    {
        offset = length = 0;
        if (data.Length <= HeaderSize) return false;
        ReadOnlySpan<byte> h = data;
        if (!h[0..4].SequenceEqual("RIFF"u8) || !h[8..12].SequenceEqual("WAVE"u8) || !h[36..40].SequenceEqual("data"u8)) return false;
        if (BinaryPrimitives.ReadInt16LittleEndian(h[22..24]) != 1
            || BinaryPrimitives.ReadInt32LittleEndian(h[24..28]) != PcmVoicePlayer.SampleRate
            || BinaryPrimitives.ReadInt16LittleEndian(h[34..36]) != 16) return false;
        offset = HeaderSize;
        length = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(h[40..44]), data.Length - HeaderSize) & ~1;
        return length > 0;
    }
}
