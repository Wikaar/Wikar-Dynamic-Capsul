using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>
/// Свой голос Капсулки через Fish Audio: пользователь сам вставляет ключ API и ID голоса
/// (хвост ссылки fish.audio/…/m/&lt;id&gt;). Никаких голосов в программе не зашито.
/// POST https://api.fish.audio/v1/tts. Модель задаётся заголовком model: s2.1-pro-free доступна на бесплатном аккаунте.
/// Звук идёт потоком (<see cref="StreamAsync(string, Action{byte[], int}, CancellationToken)"/>): сырой PCM приходит
/// кусками по мере синтеза и играет сразу, не дожидаясь конца фразы — как в JARVIS PRO.
/// </summary>
public static class FishAudioTts
{
    public const string DefaultModel = "s2.1-pro-free";
    public const string KeysUrl = "https://fish.audio/app/api-keys";

    // соединение держим открытым подольше: повторный TLS-рукопожатие — лишние 100–300 мс к каждой фразе
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(30),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static DateTime _warmAt = DateTime.MinValue;

    /// <summary>Режим задержки из настроек: normal (качество), balanced (быстрее), low (быстрее всего).</summary>
    public static string Latency => App.Settings.FishLatency is "normal" or "low" ? App.Settings.FishLatency : "balanced";

    /// <summary>
    /// Прогрев: на слово «Капсулка» заранее открываем соединение с Fish Audio (запрос без текста, бесплатно),
    /// чтобы ответ не ждал подключения.
    /// </summary>
    public static void Warmup()
    {
        if (!Configured || (DateTime.Now - _warmAt).TotalSeconds < 45) return;
        _warmAt = DateTime.Now;
        _ = Task.Run(async () =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, "https://api.fish.audio/v1/tts");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using HttpResponseMessage warm = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            }
            catch
            {
                // не прогрелось — подключимся при первой фразе
            }
        });
    }

    public static bool Configured => App.Settings.FishKey.Length > 0 && VoiceId(App.Settings.FishVoiceId).Length > 0;

    /// <summary>Из ссылки на голос — только ID: «https://fish.audio/ru/m/abc123/» → «abc123».</summary>
    public static string VoiceId(string input)
    {
        string s = (input ?? "").Trim().TrimEnd('/');
        // ссылка со страницы синтеза: …/text-to-speech/?modelId=<id>&text=…
        Match model = Regex.Match(s, @"[?&](?:modelId|model_id|reference_id)=([0-9a-zA-Z]+)");
        if (model.Success) return model.Groups[1].Value;
        int q = s.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) s = s[..q].TrimEnd('/');
        int slash = s.LastIndexOf('/');
        return slash >= 0 ? s[(slash + 1)..] : s;
    }

    // ---------- потоковый голос (как в JARVIS PRO) ----------

    /// <summary>Через сколько миллисекунд пришёл первый звук последней фразы (для настроек и журнала).</summary>
    public static int LastFirstAudioMs { get; private set; } = -1;

    /// <summary>
    /// Фраза потоком: Fish Audio отдаёт сырой PCM (24 кГц, 16 бит, моно) по мере генерации, и каждый кусок
    /// сразу уходит в <paramref name="onAudio"/> — голос начинает звучать, пока остаток фразы ещё синтезируется.
    /// Если сеть замолчала дольше 8 секунд, запрос обрывается, а не висит до общего таймаута.
    /// </summary>
    /// <returns>Сколько байт звука пришло.</returns>
    public static async Task<long> StreamAsync(string text, Action<byte[], int> onAudio, CancellationToken token)
    {
        AppSettings s = App.Settings;
        try
        {
            return await StreamAsync(text, s.FishKey, s.FishVoiceId, s.FishModel, s.VoiceRate, Latency, onAudio, token);
        }
        catch (HttpRequestException ex) when (Latency == "low" && ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            // модель не знает режим low — говорим в balanced
            return await StreamAsync(text, s.FishKey, s.FishVoiceId, s.FishModel, s.VoiceRate, "balanced", onAudio, token);
        }
    }

    private static async Task<long> StreamAsync(string text, string key, string voice, string model, int ratePercent, string latency,
        Action<byte[], int> onAudio, CancellationToken token)
    {
        string id = VoiceId(voice);
        if (key.Trim().Length == 0) throw new InvalidOperationException("Нет ключа Fish Audio");
        if (id.Length == 0) throw new InvalidOperationException("Не указан ID голоса Fish Audio");

        var body = new JsonObject
        {
            ["text"] = text,
            ["reference_id"] = id,
            ["format"] = "pcm",
            ["sample_rate"] = PcmVoicePlayer.SampleRate,
            ["latency"] = latency,
            ["normalize"] = true,
            ["prosody"] = new JsonObject { ["speed"] = Math.Clamp(1 + ratePercent / 100.0, 0.5, 2.0) },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.fish.audio/v1/tts")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        request.Headers.TryAddWithoutValidation("model", string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim());

        var clock = System.Diagnostics.Stopwatch.StartNew();
        LastFirstAudioMs = -1;

        // сторож: каждый пришедший кусок откладывает обрыв ещё на 8 секунд
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        stall.CancelAfter(TimeSpan.FromSeconds(10)); // на подключение и первый звук
        try
        {
            using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content.ReadAsStringAsync(stall.Token);
                throw new HttpRequestException(Explain((int)response.StatusCode, error), null, response.StatusCode);
            }

            await using System.IO.Stream stream = await response.Content.ReadAsStreamAsync(stall.Token);
            var buffer = new byte[8192];
            int carry = 0; // нечётный байт с прошлого куска: сэмпл 16 бит не должен разрываться
            long total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(carry, buffer.Length - carry), stall.Token);
                if (read == 0) break;
                stall.CancelAfter(TimeSpan.FromSeconds(8));
                int available = carry + read;
                int whole = available & ~1;
                if (whole > 0)
                {
                    if (LastFirstAudioMs < 0) LastFirstAudioMs = (int)clock.ElapsedMilliseconds;
                    var chunk = new byte[whole];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, whole);
                    onAudio(chunk, whole);
                    total += whole;
                }
                carry = available - whole;
                if (carry > 0) buffer[0] = buffer[whole];
            }
            if (total < 200) throw new InvalidOperationException("Fish Audio вернул пустой звук");
            return total;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Fish Audio перестал присылать звук");
        }
    }

    /// <summary>Понятная причина ошибки для подсказки в настройках.</summary>
    private static string Explain(int status, string body)
    {
        string detail = body.Length > 160 ? body[..160] : body;
        return status switch
        {
            401 or 403 => "Fish Audio не принял ключ",
            402 => "Эта модель Fish Audio платная — оставьте s2.1-pro-free или пополните баланс",
            404 or 400 when body.Contains("reference", StringComparison.OrdinalIgnoreCase) => "Голос с таким ID не найден",
            400 => "Fish Audio отклонил запрос: " + detail,
            429 => "Лимит Fish Audio исчерпан, попробуйте позже",
            _ => $"Fish Audio ответил {status}: {detail}",
        };
    }
}
