using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media;

namespace WikarIsland.Services;

/// <summary>
/// Голос Капсулки: свой голос Fish Audio (потоком, как в JARVIS PRO: звук играет, пока фраза ещё синтезируется),
/// нейронные голоса Microsoft (как «Читать вслух» в Edge) через WebSocket, при сбое — встроенный синтезатор Windows.
/// Голос Fish Audio играет <see cref="PcmVoicePlayer"/> прямо из сети, голоса Edge — WPF MediaPlayer из временного mp3.
/// </summary>
public sealed class SpeechService
{
    public static readonly (string id, string name)[] Voices =
    {
        ("ru-RU-DmitryNeural", "Дмитрий (мужской)"),
        ("ru-RU-SvetlanaNeural", "Светлана (женский)"),
        ("ru-RU-DariyaNeural", "Дария (женский)"),
        ("en-US-BrianMultilingualNeural", "Брайан (мужской, мультиязычный — чисто читает английские слова)"),
        ("en-US-AndrewMultilingualNeural", "Эндрю (мужской, мультиязычный)"),
        ("en-US-AvaMultilingualNeural", "Ава (женский, мультиязычный)"),
        (FishVoice, "Свой голос (Fish Audio)"),
    };

    /// <summary>Значение VoiceName для своего голоса через Fish Audio.</summary>
    public const string FishVoice = "fish-audio";

    public static bool IsFish(string voice) => voice == FishVoice;

    /// <summary>Если Fish Audio не ответил — этот голос Edge (мультиязычный, как и модели Fish).</summary>
    private const string FishFallbackVoice = "en-US-BrianMultilingualNeural";

    /// <summary>Мультиязычные голоса сами переключаются между русским и английским.</summary>
    public static bool IsMultilingual(string voice) =>
        IsFish(voice) || voice.Contains("Multilingual", StringComparison.OrdinalIgnoreCase);

    private const string WssUrl = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";

    private readonly MediaPlayer _player = new();
    private readonly PcmVoicePlayer _pcm = new();
    private TaskCompletionSource<bool>? _playing;
    private CancellationTokenSource? _cts;
    private int _fileIndex;

    public bool IsSpeaking { get; private set; }
    public string? LastError { get; private set; }

    public event Action? SpeakingChanged;

    /// <summary>
    /// Громкость голоса прямо сейчас (0…1) — по ней глаза и неон капсулы двигаются в такт речи.
    /// null — голос играет MediaPlayer (Edge, Windows), его громкость не измерить.
    /// </summary>
    public float? VoiceLevel => IsSpeaking && _pcm.Queued > 0 ? _pcm.Level : null;

    public SpeechService()
    {
        _player.MediaEnded += (_, _) => _playing?.TrySetResult(true);
        _player.MediaFailed += (_, e) =>
        {
            LastError = e.ErrorException?.Message;
            _playing?.TrySetResult(false);
        };
    }

    /// <summary>
    /// Сказать фразу. Предыдущая обрывается. Возвращается, когда договорили.
    /// Текст режется на предложения: первое озвучивается сразу, следующее синтезируется, пока играет текущее.
    /// </summary>
    public async Task SpeakAsync(string text)
    {
        text = Prepare(text);
        if (text.Length == 0) return;
        Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        CancellationToken token = cts.Token;

        SetSpeaking(true);
        try
        {
            List<string> parts = SplitForSpeech(text);
            int from = 0;
            if (UseFishStream())
            {
                // свой голос потоком: фразы дописываются друг за другом в один буфер, без пауз
                for (; from < parts.Count; from++)
                    if (await FeedFishAsync(parts[from], token) == null) break;
                await _pcm.WaitDrainedAsync(token);
                if (from == parts.Count) return;
                parts = parts.Skip(from).ToList(); // Fish Audio подвёл — остальное голосом Edge
            }
            // Edge недавно не отвечал — не ждём его таймаутов, сразу говорим голосом Windows
            Task<byte[]?>? next = AudioFor(parts[0], token);
            for (int i = 0; i < parts.Count; i++)
            {
                byte[]? mp3 = next != null ? await next : null;
                next = null;
                if (token.IsCancellationRequested) return;

                if (mp3 is not { Length: > 0 })
                {
                    await SpeakWindowsAsync(string.Join(" ", parts.Skip(i)), token);
                    return;
                }
                if (i + 1 < parts.Count) next = TrySynthesizeAsync(parts[i + 1], token);
                await PlayAsync(mp3, token);
                if (token.IsCancellationRequested) return;
            }
        }
        catch (OperationCanceledException)
        {
            // перебили
        }
        finally
        {
            if (_cts == cts) SetSpeaking(false);
        }
    }

    private DateTime _edgeDownUntil = DateTime.MinValue;
    private DateTime _fishDownUntil = DateTime.MinValue;

    /// <summary>Есть ли смысл пробовать нейронный голос (Fish Audio или Edge), или сразу говорить голосом Windows.</summary>
    private bool CanSynthesize() =>
        DateTime.Now >= _edgeDownUntil || (IsFish(App.Settings.VoiceName) && FishAudioTts.Configured && DateTime.Now >= _fishDownUntil);

    private async Task<byte[]?> TrySynthesizeAsync(string text, CancellationToken token)
    {
        string voice = App.Settings.VoiceName;
        if (IsFish(voice))
        {
            if (FishAudioTts.Configured && DateTime.Now >= _fishDownUntil)
            {
                string fishId = FishIdentity();
                if (VoiceCache.Get(fishId, text) is { } cachedFish) return cachedFish;
                try
                {
                    using var pcm = new MemoryStream();
                    await FishAudioTts.StreamAsync(text, (chunk, count) => pcm.Write(chunk, 0, count), token);
                    byte[] fish = Wav.Wrap(pcm.GetBuffer(), (int)pcm.Length);
                    LastError = null;
                    VoiceCache.Put(fishId, text, fish);
                    return fish;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    _fishDownUntil = DateTime.Now.AddSeconds(30);
                    App.LogError(new InvalidOperationException("Fish Audio не ответил, говорю голосом Edge", ex));
                }
            }
            voice = FishFallbackVoice;
        }
        string edgeId = EdgeIdentity(voice);
        if (VoiceCache.Get(edgeId, text) is { } cachedEdge) return cachedEdge;
        if (DateTime.Now < _edgeDownUntil) return null;
        try
        {
            byte[] mp3 = await SynthesizeAsync(text, voice, App.Settings.VoiceRate, token);
            LastError = null;
            VoiceCache.Put(edgeId, text, mp3);
            return mp3;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _edgeDownUntil = DateTime.Now.AddSeconds(20); // не на 2 минуты: следующая фраза снова пробует основной голос
            App.LogError(new InvalidOperationException("Голос Edge не ответил, говорю голосом Windows", ex));
            return null;
        }
    }

    // ---------- кэш коротких фраз ----------

    /// <summary>Чем озвучена фраза: от этого зависит файл в кэше (сменили голос, скорость или модель — новые файлы).</summary>
    private static string FishIdentity()
    {
        AppSettings s = App.Settings;
        return $"fish|{FishAudioTts.VoiceId(s.FishVoiceId)}|{s.FishModel}|{FishAudioTts.Latency}|{s.VoiceRate}|pcm{PcmVoicePlayer.SampleRate}";
    }

    // ---------- свой голос потоком ----------

    /// <summary>Говорить своим голосом Fish Audio потоком: голос выбран, ключ есть и сервис недавно не подводил.</summary>
    private bool UseFishStream() => IsFish(App.Settings.VoiceName) && FishAudioTts.Configured && DateTime.Now >= _fishDownUntil;

    /// <summary>
    /// Отдать фразу в потоковый плеер: из кэша сразу, иначе из Fish Audio кусками по мере синтеза.
    /// Возвращается, когда весь звук фразы уже в буфере (играть он может ещё долго), с меткой её начала в буфере.
    /// null — Fish Audio не дал ни звука: фразу надо сказать другим голосом.
    /// </summary>
    private async Task<long?> FeedFishAsync(string text, CancellationToken token)
    {
        string fishId = FishIdentity();
        long start = _pcm.Written;
        if (VoiceCache.Get(fishId, text) is { } cached && Wav.TryGetPcm(cached, out int offset, out int length))
        {
            _pcm.Write(cached, offset, length);
            return start;
        }

        bool heard = false;
        MemoryStream? keep = VoiceCache.Fits(text) ? new MemoryStream() : null; // короткие фразы — заодно в кэш
        try
        {
            await FishAudioTts.StreamAsync(text, (chunk, count) =>
            {
                if (token.IsCancellationRequested) return;
                if (!heard)
                {
                    heard = true;
                    start = _pcm.Written; // фраза началась тут — пока ждали сеть, предыдущая могла доиграть
                }
                _pcm.Write(chunk, 0, count);
                keep?.Write(chunk, 0, count);
            }, token);
            LastError = null;
            if (keep != null) VoiceCache.Put(fishId, text, Wav.Wrap(keep.GetBuffer(), (int)keep.Length));
            App.LogVoice($"Fish Audio: первый звук через {FishAudioTts.LastFirstAudioMs} мс, {text.Length} симв.");
            return start;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _fishDownUntil = DateTime.Now.AddSeconds(30);
            App.LogError(new InvalidOperationException("Fish Audio не ответил, говорю голосом Edge", ex));
            // фраза уже частично прозвучала — не повторяем её другим голосом, идём дальше
            return heard ? start : null;
        }
        finally
        {
            keep?.Dispose();
        }
    }

    private static string EdgeIdentity(string voice) => $"edge|{voice}|{App.Settings.VoiceRate}|{Pitch(voice)}";

    /// <summary>Готовый звук уже подготовленной фразы — тем голосом, которым она прозвучала бы сейчас.</summary>
    private byte[]? CachedPrepared(string prepared)
    {
        string voice = App.Settings.VoiceName;
        if (IsFish(voice))
        {
            if (FishAudioTts.Configured && DateTime.Now >= _fishDownUntil) return VoiceCache.Get(FishIdentity(), prepared);
            voice = FishFallbackVoice;
        }
        return VoiceCache.Get(EdgeIdentity(voice), prepared);
    }

    /// <summary>Фраза уже озвучена и лежит на диске — сыграет мгновенно. null — ещё не готова.</summary>
    public byte[]? CachedClip(string text) => CachedPrepared(Prepare(text));

    /// <summary>Нейронный голос (или кэш), а если сеть недавно подводила — только кэш, без ожидания таймаутов.</summary>
    private Task<byte[]?>? AudioFor(string prepared, CancellationToken token) =>
        CanSynthesize() ? TrySynthesizeAsync(prepared, token)
        : CachedPrepared(prepared) is { } cached ? Task.FromResult<byte[]?>(cached) : null;

    private bool _precaching;

    /// <summary>
    /// Заранее озвучить фразы дворецкого («Слушаю, сэр», «Готово, сэр»…), которых ещё нет в кэше.
    /// Делается один раз на голос; дальше они звучат мгновенно и бесплатно.
    /// </summary>
    public async void PrecacheButler()
    {
        if (_precaching) return;
        _precaching = true;
        try
        {
            foreach (string phrase in Butler.CachedPhrases)
            {
                string text = Prepare(phrase);
                if (text.Length == 0 || CachedPrepared(text) != null) continue;
                if (!CanSynthesize()) break;
                if (await TrySynthesizeAsync(text, CancellationToken.None) == null) break; // сеть подвела — допишем в другой раз
                await Task.Delay(300);
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        finally
        {
            _precaching = false;
        }
    }

    /// <summary>Первое предложение отдельно (чтобы заговорить как можно раньше), остальное кусками до ~250 символов.</summary>
    private static List<string> SplitForSpeech(string text)
    {
        string[] sentences = System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.!?…;])\s+")
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (string sentence in sentences)
        {
            int limit = parts.Count == 0 ? 40 : 250; // первый кусок короткий
            if (current.Length > 0 && current.Length + sentence.Length + 1 > limit)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0) current.Append(' ');
            current.Append(sentence);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        if (parts.Count == 0) parts.Add(text);
        return parts;
    }

    /// <summary>Подготовить фразу к озвучке: без знаков, которые голос читает вслух, английское — по-русски (для русских голосов).</summary>
    public static string Prepare(string text)
    {
        text = UserAddress.Apply(SpeechText.Clean(text));
        if (!IsMultilingual(App.Settings.VoiceName)) text = SpeechText.EnglishForRussianVoice(text);
        return text;
    }

    /// <summary>
    /// Озвучка ответа, который ещё генерируется: предложения приходят по одному. Пока звучит текущее,
    /// следующее уже синтезируется — между ними почти нет пауз.
    /// </summary>
    public async Task SpeakStreamAsync(ChannelReader<string> sentences, Action<string>? onSentence = null)
    {
        Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        CancellationToken token = cts.Token;
        bool started = false;
        string? leftover = null; // фраза, которую Fish Audio не озвучил, — её скажет голос Edge

        async Task<string?> NextAsync()
        {
            while (await sentences.WaitToReadAsync(token))
            {
                if (!sentences.TryRead(out string? raw)) continue;
                string text = Prepare(raw);
                if (text.Length > 0) return text;
            }
            return null;
        }

        async Task<(string text, Task<byte[]?>? audio)?> TakeAsync()
        {
            string? text = leftover ?? await NextAsync();
            leftover = null;
            return text == null ? null : (text, AudioFor(text, token));
        }

        void Start()
        {
            if (started) return;
            started = true;
            SetSpeaking(true);
        }

        // субтитр появляется, когда фраза правда зазвучала, а не когда ушла в синтез
        async void Announce(string text, long mark)
        {
            try
            {
                await _pcm.WaitPlayedAsync(mark, token);
                if (!token.IsCancellationRequested) onSentence?.Invoke(text);
            }
            catch (OperationCanceledException)
            {
                // перебили
            }
        }

        try
        {
            if (UseFishStream())
            {
                // свой голос потоком: следующая фраза синтезируется и дописывается в буфер, пока звучит эта
                while (await NextAsync() is { } text)
                {
                    Start();
                    if (await FeedFishAsync(text, token) is { } mark)
                    {
                        Announce(text, mark);
                        continue;
                    }
                    leftover = text;
                    break;
                }
                await _pcm.WaitDrainedAsync(token);
                if (leftover == null) return;
            }

            (string text, Task<byte[]?>? audio)? current = await TakeAsync();
            while (current is { } item && !token.IsCancellationRequested)
            {
                Start();
                onSentence?.Invoke(item.text);
                byte[]? mp3 = item.audio != null ? await item.audio : null;
                if (token.IsCancellationRequested) return;
                Task<(string text, Task<byte[]?>? audio)?> next = TakeAsync(); // следующее готовится, пока играет это
                if (mp3 is { Length: > 0 }) await PlayAsync(mp3, token);
                else await SpeakWindowsAsync(item.text, token);
                current = await next;
            }
        }
        catch (OperationCanceledException)
        {
            // перебили
        }
        finally
        {
            if (_cts == cts && started) SetSpeaking(false);
        }
    }

    /// <summary>
    /// Прослушать свой голос в настройках — потоком, ровно как он звучит в разговоре.
    /// Возвращает, через сколько миллисекунд после запроса зазвучал голос.
    /// </summary>
    public async Task<int> PlayFishSampleAsync(string text)
    {
        Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        SetSpeaking(true);
        try
        {
            await FishAudioTts.StreamAsync(text, (chunk, count) =>
            {
                if (!cts.IsCancellationRequested) _pcm.Write(chunk, 0, count);
            }, cts.Token);
            int firstAudioMs = FishAudioTts.LastFirstAudioMs;
            await _pcm.WaitDrainedAsync(cts.Token);
            return firstAudioMs;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return FishAudioTts.LastFirstAudioMs; // перебили
        }
        finally
        {
            if (_cts == cts) SetSpeaking(false);
        }
    }

    /// <summary>Проиграть готовую фразу из кэша (mp3 голоса Edge или WAV своего голоса).</summary>
    public async Task PlayClipAsync(byte[] mp3)
    {
        Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        SetSpeaking(true);
        try
        {
            await PlayAsync(mp3, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // перебили
        }
        finally
        {
            if (_cts == cts) SetSpeaking(false);
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _pcm.Clear();
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch
        {
            // плеер уже закрыт
        }
        _playing?.TrySetResult(false);
        if (IsSpeaking) SetSpeaking(false);
    }

    private void SetSpeaking(bool on)
    {
        IsSpeaking = on;
        SpeakingChanged?.Invoke();
    }

    /// <summary>Без markdown, ссылок и эмодзи — их не произнести.</summary>

    // ---------- Edge ----------

    public static async Task<byte[]> SynthesizeAsync(string text, string voice, int rate, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] mp3 = await SynthesizeOnceAsync(text, voice, rate, token);
                if (mp3.Length > 0 || attempt >= 1) return mp3;
            }
            catch (Exception ex) when (attempt < 1 && !token.IsCancellationRequested
                                       && ex is WebSocketException or IOException or HttpRequestException or OperationCanceledException)
            {
                // сервер иногда рвёт первое соединение; при 403 виноваты часы — сверяемся с сервером
                if (attempt == 0) await AdjustClockAsync(token);
            }
            await Task.Delay(150, token);
        }
    }

    private static async Task AdjustClockAsync(CancellationToken token)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using HttpResponseMessage r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "https://speech.platform.bing.com/"), token);
            if (r.Headers.Date is DateTimeOffset server)
                EdgeTtsDrm.ClockSkewSeconds += (server - DateTimeOffset.UtcNow).TotalSeconds;
        }
        catch
        {
            // без поправки
        }
    }

    /// <summary>На каком шаге остановился последний запрос (для диагностики).</summary>
    public static string LastStage { get; private set; } = "";

    /// <summary>Как подключаться: сжатие permessage-deflate и заголовок Accept-Encoding, как у браузера.</summary>
    public static bool UseDeflate { get; set; }
    public static bool SendAcceptEncoding { get; set; } = true;

    private static async Task<byte[]> SynthesizeOnceAsync(string text, string voice, int rate, CancellationToken token)
    {
        LastStage = "подключение";
        string connectionId = Guid.NewGuid().ToString("N");
        string url = $"{WssUrl}?TrustedClientToken={EdgeTtsDrm.TrustedClientToken}&ConnectionId={connectionId}" +
                     $"&Sec-MS-GEC={EdgeTtsDrm.Generate()}&Sec-MS-GEC-Version={EdgeTtsDrm.SecMsGecVersion}";
        string major = EdgeTtsDrm.ChromiumVersion.Split('.')[0];

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent",
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36 Edg/{major}.0.0.0");
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        if (SendAcceptEncoding) ws.Options.SetRequestHeader("Accept-Encoding", "gzip, deflate, br, zstd");
        if (UseDeflate) ws.Options.DangerousDeflateOptions = new WebSocketDeflateOptions { ClientMaxWindowBits = 15, ServerMaxWindowBits = 15 };
        ws.Options.SetRequestHeader("Cookie", $"muid={Guid.NewGuid().ToString("N").ToUpperInvariant()};");

        // короткие таймауты: если Microsoft тупит, быстрее перейти на голос Windows, чем ждать
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(9)); // 4 секунды было мало: при медленном ответе Microsoft обрывали сами
        CancellationToken ct = timeout.Token;

        await ws.ConnectAsync(new Uri(url), ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(6 + text.Length / 30, 10, 25)));
        LastStage = "отправка";

        string date = DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                      + " GMT+0000 (Coordinated Universal Time)";
        string config =
            $"X-Timestamp:{date}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n" +
            "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"}," +
            "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";
        await SendText(ws, config, ct);

        string ssml =
            "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='ru-RU'>" +
            $"<voice name='{voice}'><prosody pitch='{Pitch(voice)}' rate='{rate:+0;-0}%' volume='+0%'>" +
            EscapeXml(text) +
            "</prosody></voice></speak>";
        string request =
            $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{date}Z\r\nPath:ssml\r\n\r\n{ssml}";
        await SendText(ws, request, ct);
        LastStage = "приём";

        using var audio = new MemoryStream();
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return audio.ToArray();
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            byte[] data = message.ToArray();
            if (r.MessageType == WebSocketMessageType.Text)
            {
                string s = Encoding.UTF8.GetString(data);
                LastStage = "приём: " + (s.Contains("Path:") ? s[(s.IndexOf("Path:", StringComparison.Ordinal) + 5)..].Split('\r')[0] : "текст");
                if (s.Contains("Path:turn.end", StringComparison.Ordinal)) break;
            }
            else if (data.Length >= 2)
            {
                // первые два байта — длина заголовка (big-endian), затем сам заголовок, затем mp3
                int headerLength = (data[0] << 8) | data[1];
                if (headerLength + 2 > data.Length) continue;
                string header = Encoding.ASCII.GetString(data, 2, headerLength);
                if (!header.Contains("Path:audio", StringComparison.Ordinal)) continue;
                int start = headerLength + 2;
                if (start < data.Length) audio.Write(data, start, data.Length - start);
            }
        }

        try
        {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
        catch
        {
            // сервер закрыл сам
        }
        return audio.ToArray();
    }

    /// <summary>
    /// Только &amp;, &lt; и &gt;. SecurityElement.Escape превращал кавычки и апострофы в &amp;quot; и &amp;apos;,
    /// а сервис Edge их не раскодирует и читает вслух «квот», «апос».
    /// </summary>
    private static string EscapeXml(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Мужские голоса чуть ниже — спокойный тон в духе Джарвиса.</summary>
    private static string Pitch(string voice) =>
        voice.Contains("Dmitry", StringComparison.Ordinal) || voice.Contains("Brian", StringComparison.Ordinal)
        || voice.Contains("Andrew", StringComparison.Ordinal) ? "-6Hz" : "+0Hz";

    private static Task SendText(ClientWebSocket ws, string text, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    /// <summary>Проиграть фразу: WAV своего голоса — потоковым плеером, mp3 Edge — MediaPlayer.</summary>
    private async Task PlayAsync(byte[] mp3, CancellationToken token)
    {
        if (Wav.TryGetPcm(mp3, out int offset, out int length))
        {
            _pcm.Write(mp3, offset, length);
            await _pcm.WaitDrainedAsync(token);
            return;
        }
        string dir = Path.Combine(Path.GetTempPath(), "WikarIsland");
        Directory.CreateDirectory(dir);
        // чередуем два файла: MediaPlayer может ещё держать предыдущий
        string file = Path.Combine(dir, $"voice{_fileIndex++ % 2}.mp3");
        await File.WriteAllBytesAsync(file, mp3, token);

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _playing = done;
        _player.Open(new Uri(file));
        _player.Volume = Math.Clamp(App.Settings.VoiceVolume, 0.1, 1.0);
        _player.Play();
        using (token.Register(() => done.TrySetResult(false)))
        {
            // страховка: если MediaEnded не пришёл, отпускаем через длину фразы с запасом
            Task safety = Task.Delay(TimeSpan.FromSeconds(5 + mp3.Length / 6000.0), CancellationToken.None);
            await Task.WhenAny(done.Task, safety);
        }
        _player.Close();
    }

    // ---------- запасной голос Windows ----------

    private static async Task SpeakWindowsAsync(string text, CancellationToken token)
    {
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            // запасной голос того же пола, что основной: вместо мужского Брайана/Дмитрия — Павел, а не Ирина
            string main = App.Settings.VoiceName;
            bool male = !(main.Contains("Svetlana") || main.Contains("Dariya") || main.Contains("Ava") || main.Contains("Emma"));
            var russian = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices
                .Where(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase)).ToList();
            var gender = male ? Windows.Media.SpeechSynthesis.VoiceGender.Male : Windows.Media.SpeechSynthesis.VoiceGender.Female;
            var voice = russian.FirstOrDefault(v => v.Gender == gender) ?? russian.FirstOrDefault();
            if (voice == null) return; // русского голоса в Windows нет — ответ всё равно виден в капсуле
            synth.Voice = voice;
            using var stream = await synth.SynthesizeTextToStreamAsync(text);
            using var player = new Windows.Media.Playback.MediaPlayer();
            var done = new TaskCompletionSource<bool>();
            player.MediaEnded += (_, _) => done.TrySetResult(true);
            player.MediaFailed += (_, _) => done.TrySetResult(false);
            player.Source = Windows.Media.Core.MediaSource.CreateFromStream(stream, stream.ContentType);
            player.Play();
            using (token.Register(() => done.TrySetResult(false)))
                await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(3 + text.Length / 8.0)));
            player.Pause();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
    }
}
