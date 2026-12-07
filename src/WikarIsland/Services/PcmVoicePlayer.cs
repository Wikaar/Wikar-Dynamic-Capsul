using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WikarIsland.Services;

/// <summary>
/// Плеер потокового голоса: куски PCM (16 бит, моно) играют сразу, как пришли из сети, без файлов и без
/// MediaPlayer. Фразы просто дописываются в конец буфера, поэтому между ними нет пауз.
/// Плеер считает, сколько уже прозвучало (так субтитры совпадают с голосом), и меряет громкость
/// голоса, чтобы глаза и неон капсулы двигались в такт речи.
/// Устройство вывода открывается при первой фразе и закрывается после 15 секунд тишины.
/// </summary>
public sealed class PcmVoicePlayer : IDisposable
{
    public const int SampleRate = 24000;
    private const int BytesPerSecond = SampleRate * 2;
    private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private BufferedWaveProvider? _buffer;
    private MeterSampleProvider? _meter;
    private VolumeSampleProvider? _volume;
    private WasapiOut? _out;
    private Timer? _idleTimer;

    /// <summary>Сколько байт PCM отдано плееру с момента открытия.</summary>
    private long _written;

    /// <summary>Формат голоса: 24 кГц, 16 бит, моно — так его отдаёт Fish Audio при format = pcm.</summary>
    public static readonly WaveFormat Format = new(SampleRate, 16, 1);

    /// <summary>Громкость голоса прямо сейчас (0…1), уже сглаженная.</summary>
    public float Level => _meter?.Level ?? 0f;

    /// <summary>Сколько секунд звука ещё не проиграно.</summary>
    public double Queued => _buffer?.BufferedDuration.TotalSeconds ?? 0;

    /// <summary>Сколько байт уже прозвучало.</summary>
    public long Played
    {
        get
        {
            lock (_lock) return _buffer == null ? _written : _written - _buffer.BufferedBytes;
        }
    }

    /// <summary>Сколько байт отдано плееру (метка конца того, что уже записано).</summary>
    public long Written
    {
        get
        {
            lock (_lock) return _written;
        }
    }

    /// <summary>Дописать кусок звука. Открывает устройство, если оно закрыто.</summary>
    public void Write(byte[] pcm, int offset, int count)
    {
        if (count <= 0) return;
        lock (_lock)
        {
            EnsureOpen();
            _volume!.Volume = (float)Math.Clamp(App.Settings.VoiceVolume, 0.1, 1.0);
            _buffer!.AddSamples(pcm, offset, count);
            _written += count;
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>Замолчать сразу: всё, что ещё не прозвучало, выбрасывается.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_buffer == null) return;
            _written -= _buffer.BufferedBytes;
            _buffer.ClearBuffer();
            ScheduleClose();
        }
    }

    /// <summary>Дождаться, пока прозвучит всё до метки <paramref name="mark"/> (в байтах от открытия).</summary>
    public async Task WaitPlayedAsync(long mark, CancellationToken token)
    {
        while (Played < mark)
        {
            if (_buffer == null) return; // плеер закрыли — ждать нечего
            await Task.Delay(15, token);
        }
    }

    /// <summary>Дождаться, пока всё записанное прозвучит, и отпустить устройство по таймеру.</summary>
    public async Task WaitDrainedAsync(CancellationToken token)
    {
        await WaitPlayedAsync(Written, token);
        // хвост в буфере устройства (~60 мс) — чтобы последнее слово не обрезалось
        await Task.Delay(80, token);
        lock (_lock) ScheduleClose();
    }

    private void EnsureOpen()
    {
        if (_out != null) return;
        _buffer = new BufferedWaveProvider(Format)
        {
            BufferDuration = TimeSpan.FromMinutes(3),
            DiscardOnBufferOverflow = true,
            ReadFully = true, // пока сеть не успела — играем тишину, а не останавливаемся
        };
        _written = 0;

        int rate = 48000, channels = 2;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            WaveFormat mix = device.AudioClient.MixFormat;
            rate = mix.SampleRate;
            channels = mix.Channels;
        }
        catch
        {
            // по умолчанию 48 кГц стерео
        }

        _meter = new MeterSampleProvider(_buffer.ToSampleProvider());
        _volume = new VolumeSampleProvider(_meter);
        ISampleProvider sp = _volume;
        if (rate != SampleRate) sp = new WdlResamplingSampleProvider(sp, rate);
        if (channels == 2) sp = new MonoToStereoSampleProvider(sp);
        else if (channels > 2)
        {
            var multi = new MultiplexingSampleProvider(new[] { sp }, channels);
            multi.ConnectInputToOutput(0, 0);
            multi.ConnectInputToOutput(0, 1);
            sp = multi;
        }

        // 60 мс буфера устройства: голос начинается почти сразу и не заикается
        _out = new WasapiOut(AudioClientShareMode.Shared, true, 60);
        _out.Init(sp);
        _out.Play();
        _idleTimer ??= new Timer(_ => CloseIfIdle());
    }

    private void ScheduleClose() => _idleTimer?.Change(IdleClose, Timeout.InfiniteTimeSpan);

    private void CloseIfIdle()
    {
        lock (_lock)
        {
            if (_buffer is { BufferedBytes: > 0 }) return;
            CloseDevice();
        }
    }

    private void CloseDevice()
    {
        try
        {
            _out?.Stop();
            _out?.Dispose();
        }
        catch
        {
            // устройство уже отключили
        }
        _out = null;
        _buffer = null;
        _meter = null;
        _volume = null;
        _written = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            CloseDevice();
        }
    }

    /// <summary>Пропускает звук насквозь и запоминает его громкость (быстро растёт, плавно спадает).</summary>
    private sealed class MeterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private float _level;

        public MeterSampleProvider(ISampleProvider source) => _source = source;

        public WaveFormat WaveFormat => _source.WaveFormat;

        public float Level => _level;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            double sum = 0;
            for (int i = 0; i < read; i++) sum += buffer[offset + i] * buffer[offset + i];
            float rms = read > 0 ? (float)Math.Sqrt(sum / read) : 0f;
            float target = Math.Min(1f, rms * 3.2f); // обычная речь ~0,1–0,3 RMS → 0,3–1
            _level += (target - _level) * (target > _level ? 0.6f : 0.12f);
            return read;
        }
    }
}
