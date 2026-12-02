using System;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Vosk;

namespace WikarIsland.Services;

public enum VoiceState
{
    Off,       // помощник выключен
    Waiting,   // ждём «Капсулка»
    Listening, // услышали слово, слушаем команду
    Thinking,  // выполняем или спрашиваем ИИ
    Speaking,  // отвечаем голосом
}

/// <summary>
/// Слух Капсулки. Микрофон → 16 кГц моно → Vosk (офлайн, русская модель в папке vosk\model).
/// В фоне ищем в речи «капсулка/капсула»; после неё ловим команду и отдаём её AssistantService.
/// В интернет отсюда не уходит ничего.
/// </summary>
public sealed partial class VoiceService : IDisposable
{
    private const int SampleRate = 16000;
    private const int ThinkingFillerMs = 1300; // столько ждём ответа ИИ, прежде чем сказать «Секунду, сэр»

    private readonly Dispatcher _ui = System.Windows.Application.Current.Dispatcher;
    private readonly object _lock = new();
    private Model? _model;
    private VoskRecognizer? _recognizer;
    private VoskRecognizer? _stopRecognizer; // пока Капсулка говорит — слушает только «стоп» / «Капсулка»
    private bool _stopFed;                   // в него уже шёл звук этой реплики
    private DateTime _stopAt;                // когда последний раз перебили (от двойного срабатывания)
    private int _dispatchGen;                // номер текущего ответа: оборванный ответ не трогает новое состояние
    private IWaveIn? _capture;
    private bool _echoCancelled; // микрофон с эхоподавлением: Капсулку можно перебить любой фразой
    private BufferedWaveProvider? _buffer;
    private ISampleProvider? _pipeline;
    private float[] _floats = new float[SampleRate];
    private byte[] _pcm = new byte[SampleRate * 2];
    private bool _command;           // сейчас слушаем команду, а не слово
    private DateTime _commandUntil;
    private bool _heardSomething;    // в режиме команды уже что-то сказали
    private bool _deaf;              // пока думаем и говорим — не слушаем себя
    private bool _greeted;           // на это обращение уже ответили «Слушаю, сэр»
    private volatile bool _greeting; // Капсулка отвечает на имя — микрофон не отправляем в Gemini
    private DateTime _liveLoudAt;    // когда в живом режиме последний раз звучал голос в микрофоне
    private bool _starting;
    private string? _deviceId;       // какой микрофон открыт
    private volatile bool _lost;     // Windows отключила микрофон (0x88890004 и т. п.)
    private int _reconnecting;
    private System.Threading.Timer? _watch;
    private readonly MemoryStream _utterance = new(); // звук текущей фразы (16 кГц моно) — для онлайн-распознавания
    private const int MaxUtteranceBytes = SampleRate * 2 * 20;
    private const int FollowUpSeconds = 10;

    // Gemini Live: после слова «Капсулка» звук идёт в Gemini потоком, ответ звучит сразу
    private GeminiLiveService? _live;
    private volatile bool _liveMode;
    private volatile bool _liveEnding;
    private bool _liveWasSpeaking;
    private DateTime _liveSpokeAt, _liveUserAt;

    // запасной путь: Google молчит — команду выполняем сами (Groq), не прося повторить
    private const int LiveSilentSeconds = 7;    // за столько секунд Gemini не распознал ни слова
    private const int LiveNoAnswerSeconds = 8;  // услышал, но так и не ответил и ничего не сделал
    private readonly MemoryStream _liveAudio = new(); // звук сеанса (16 кГц моно) — чтобы распознать самим
    private DateTime _liveStartedAt;
    private volatile bool _liveAnyUser;       // Gemini хоть раз распознал речь в этом сеансе
    private volatile bool _liveAnswered;      // на последнюю фразу модель ответила или вызвала инструмент
    private volatile string _liveUserText = "";
    private volatile bool _liveFallingBack;
    private volatile bool _liveVoiceAfterWake; // после слова в микрофоне был голос — значит, команду сказали
    private DateTime _liveOffUntil = DateTime.MinValue; // после сбоя — обычный режим на 10 минут
    private string _liveModelText = "";
    private const int LiveIdleSeconds = 12;

    public VoiceState State { get; private set; } = VoiceState.Off;

    /// <summary>Что показать в капсуле: распознанная речь или ответ.</summary>
    public string Text { get; private set; } = "";

    /// <summary>Громкость микрофона 0..1 — капсула «дышит» в такт.</summary>
    public float MicLevel { get; private set; }

    public string? Problem { get; private set; }

    public event Action? Changed;

    public static string ModelPath => Path.Combine(AppContext.BaseDirectory, "vosk", "model");
    public static bool ModelAvailable => Directory.Exists(ModelPath);

    // Капсулка, Капсуль, Капсула, Капс; Whisper иногда пишет по-английски — Capsule, Kapsulka, Kapsel
    [GeneratedRegex(@"к[ао][пб]\s?сул\w*|\bкапс\b|\bcapsul\w*|\bkapsul\w*|\bkapsel\w*", RegexOptions.IgnoreCase)]
    private static partial Regex WakeWord();

    // перебить говорящую Капсулку: имя или «стоп», «хватит», «замолчи»
    [GeneratedRegex(@"\b(?:стоп|хватит|замолчи|замолчите)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StopWord();

    // ---------- включение ----------

    public void Start()
    {
        if (State != VoiceState.Off || _starting) return;
        if (!ModelAvailable)
        {
            Problem = "Нет модели распознавания (папка vosk рядом с программой). Поставь свежую сборку целиком.";
            Changed?.Invoke();
            return;
        }
        _starting = true;
        Problem = null;
        Text = "";
        Changed?.Invoke();

        Task.Run(() =>
        {
            try
            {
                Vosk.Vosk.SetLogLevel(-1);
                _model ??= new Model(ModelPath); // 1–2 секунды
                lock (_lock)
                {
                    _recognizer = new VoskRecognizer(_model, SampleRate);
                    _stopRecognizer = new VoskRecognizer(_model, SampleRate);
                }
                OpenMicrophone();
                Set(VoiceState.Waiting, "");
                // фразы дворецкого озвучиваем заранее — на «Капсулка» ответ из кэша звучит мгновенно
                if (App.Settings.VoiceGreet) _ui.BeginInvoke(() => App.Speech.PrecacheButler());
                _watch?.Dispose();
                _watch = new System.Threading.Timer(_ => WatchMicrophone(), null, 3000, 3000);
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                Problem = ex is DllNotFoundException
                    ? "Не загрузился движок распознавания (libvosk.dll). Поставь свежую сборку целиком."
                    : "Микрофон или распознавание не запустились: " + ex.Message;
                CloseMicrophone();
                Set(VoiceState.Off, "");
            }
            finally
            {
                _starting = false;
            }
        });
    }

    public void Stop()
    {
        EndLive(silent: true);
        _watch?.Dispose();
        _watch = null;
        CloseMicrophone();
        lock (_lock)
        {
            _recognizer?.Dispose();
            _recognizer = null;
            _stopRecognizer?.Dispose();
            _stopRecognizer = null;
        }
        _command = false;
        Set(VoiceState.Off, "");
    }

    public void Dispose()
    {
        Stop();
        _model?.Dispose();
        _model = null;
    }

    /// <summary>Горячая клавиша: слушать команду сразу, без слова.</summary>
    public void ListenNow()
    {
        if (State == VoiceState.Off) return;
        if (_liveMode)
        {
            _live?.StopSpeaking();
            return;
        }
        if (State is VoiceState.Speaking or VoiceState.Thinking) App.Speech.Stop();
        if (TryStartLive(greetNow: true)) return;
        if (State is VoiceState.Speaking or VoiceState.Thinking) App.Speech.Stop();
        BeginCommand(chime: true, seconds: 7);
        Greet(); // по горячей клавише ждут ответа сразу
    }

    /// <summary>
    /// Капсулка сама задаёт вопрос «да/нет» (долгая память: «Сэр, запомнить, что вы …?») и 8 секунд слушает ответ
    /// без слова «Капсулка». Только когда она свободна; ответ разбирает AssistantService как подтверждение.
    /// </summary>
    public void AskYesNo(string question, Func<string> yes, Func<string> no)
    {
        _ui.BeginInvoke(async () =>
        {
            if (State != VoiceState.Waiting || _liveMode || _command || App.Speech.IsSpeaking) return;
            App.Assistant.AskPending(yes, no, seconds: 25);
            int gen = ++_dispatchGen;
            _deaf = true;
            ResetRecognizer();
            Set(VoiceState.Speaking, question);
            await App.Speech.SpeakAsync(question);
            if (State == VoiceState.Off || gen != _dispatchGen) return;
            await Task.Delay(250); // хвост собственного голоса в микрофоне
            if (gen != _dispatchGen) return;
            ResetRecognizer();
            _deaf = false;
            BeginCommand(chime: false, seconds: 8);
            _followUp = false; // ждём именно ответа — слушаем даже при музыке
        });
    }

    /// <summary>Клик по капсуле во время разговора — замолчать и перестать слушать.</summary>
    public void Cancel()
    {
        if (_liveMode)
        {
            _live?.StopSpeaking();
            EndLive();
            return;
        }
        App.Speech.Stop();
        _command = false;
        _deaf = false;
        ResetRecognizer();
        if (State != VoiceState.Off) Set(VoiceState.Waiting, "");
    }

    // ---------- микрофон ----------

    private void OpenMicrophone()
    {
        CloseMicrophone();
        if (App.Settings.EchoCancel && OpenEchoCancelled()) return;
        _echoCancelled = false;
        MMDevice device = WasapiCapture.GetDefaultCaptureDevice(); // микрофон по умолчанию
        var capture = new WasapiCapture(device);
        var buffer = new BufferedWaveProvider(capture.WaveFormat)
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromSeconds(3),
            ReadFully = false,
        };

        ISampleProvider sp = buffer.ToSampleProvider();
        if (sp.WaveFormat.Channels == 2) sp = new StereoToMonoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2)
        {
            var mono = new MultiplexingSampleProvider(new[] { sp }, 1);
            mono.ConnectInputToOutput(0, 0);
            sp = mono;
        }
        if (sp.WaveFormat.SampleRate != SampleRate) sp = new WdlResamplingSampleProvider(sp, SampleRate);

        capture.DataAvailable += (_, e) => OnAudio(e.Buffer, e.BytesRecorded);
        capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception == null || State == VoiceState.Off || !ReferenceEquals(_capture, capture)) return;
            App.LogError(e.Exception);
            _lost = true; // переподключит WatchMicrophone через пару секунд
            Problem = "Микрофон отключился, переподключаюсь…";
            _ui.BeginInvoke(() => Changed?.Invoke());
        };

        _capture = capture;
        _buffer = buffer;
        _pipeline = sp;
        _deviceId = device.ID;
        _lost = false;
        capture.StartRecording();
    }

    /// <summary>Открыть микрофон заново (включили или выключили эхоподавление).</summary>
    public void RestartMicrophone()
    {
        if (State == VoiceState.Off || _starting) return;
        if (Interlocked.Exchange(ref _reconnecting, 1) == 1) return;
        try
        {
            OpenMicrophone();
            ResetRecognizer();
            Problem = null;
        }
        catch (Exception ex)
        {
            _lost = true; // переподключит WatchMicrophone
            Problem = "Микрофон недоступен, пробую снова: " + ex.Message;
        }
        finally
        {
            Interlocked.Exchange(ref _reconnecting, 0);
        }
        _ui.BeginInvoke(() => Changed?.Invoke());
    }

    /// <summary>
    /// Микрофон с эхоподавлением Windows: звук уже 16 кГц моно, а голос Капсулки из колонок из него вычтен.
    /// Не получилось (старый драйвер, занятое устройство) — false, и открываем обычный микрофон.
    /// </summary>
    private bool OpenEchoCancelled()
    {
        var capture = new EchoCancelCapture();
        try
        {
            var buffer = new BufferedWaveProvider(capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(3),
                ReadFully = false,
            };
            capture.DataAvailable += (_, e) => OnAudio(e.Buffer, e.BytesRecorded);
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception == null || State == VoiceState.Off || !ReferenceEquals(_capture, capture)) return;
                App.LogError(e.Exception);
                _lost = true;
                Problem = "Микрофон отключился, переподключаюсь…";
                _ui.BeginInvoke(() => Changed?.Invoke());
            };
            _capture = capture;
            _buffer = buffer;
            _pipeline = buffer.ToSampleProvider();
            _lost = false;
            capture.StartRecording();
            _deviceId = capture.DeviceId;
            _echoCancelled = true;
            App.LogVoice("Микрофон: с эхоподавлением");
            return true;
        }
        catch (Exception ex)
        {
            App.LogError(new InvalidOperationException("Эхоподавление недоступно — обычный микрофон", ex));
            _capture = null;
            try { capture.Dispose(); } catch { /* не открылся */ }
            _echoCancelled = false;
            return false;
        }
    }

    /// <summary>
    /// Раз в 3 секунды: если Windows отключила микрофон (беспроводная гарнитура уснула, другая программа
    /// забрала его) или сменился микрофон по умолчанию — открываем заново. Раньше после такого остров глох навсегда.
    /// </summary>
    private void WatchMicrophone()
    {
        if (State == VoiceState.Off || _starting) return;
        if (Interlocked.Exchange(ref _reconnecting, 1) == 1) return;
        try
        {
            string? current = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                current = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console).ID;
            }
            catch
            {
                // микрофонов нет совсем — ждём, пока появится
            }
            if (current == null)
            {
                if (_lost && Problem == null)
                {
                    Problem = "Микрофон не найден — жду, пока подключится.";
                    _ui.BeginInvoke(() => Changed?.Invoke());
                }
                return;
            }
            if (!_lost && _capture != null && current == _deviceId) return;

            try
            {
                OpenMicrophone();
                ResetRecognizer();
                Problem = null;
            }
            catch (Exception ex)
            {
                _lost = true;
                Problem = "Микрофон недоступен, пробую снова: " + ex.Message;
            }
            _ui.BeginInvoke(() => Changed?.Invoke());
        }
        finally
        {
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    private void CloseMicrophone()
    {
        IWaveIn? c = _capture;
        _capture = null;
        if (c == null) return;
        try
        {
            c.StopRecording();
        }
        catch
        {
            // уже остановлен
        }
        try
        {
            c.Dispose();
        }
        catch
        {
            // устройство уже исчезло
        }
    }

    private void OnAudio(byte[] data, int count)
    {
        BufferedWaveProvider? buffer = _buffer;
        ISampleProvider? pipeline = _pipeline;
        if (buffer == null || pipeline == null) return;
        buffer.AddSamples(data, 0, count);

        int read;
        while ((read = pipeline.Read(_floats, 0, _floats.Length)) > 0)
        {
            float peak = 0;
            for (int i = 0; i < read; i++)
            {
                float f = Math.Clamp(_floats[i], -1f, 1f);
                peak = Math.Max(peak, Math.Abs(f));
                short s = (short)(f * 32767);
                _pcm[2 * i] = (byte)s;
                _pcm[2 * i + 1] = (byte)(s >> 8);
            }
            MicLevel = MicLevel * 0.6f + Math.Min(1f, peak * 2.5f) * 0.4f;
            if (_liveMode)
            {
                LiveAudio(read * 2);
                continue;
            }
            if (_deaf)
            {
                // своё же озвучивание за команду не принимаем — но «стоп» и «Капсулка» слышим
                if (State == VoiceState.Speaking) ListenForStop(read * 2);
                else EndStopListening();
                continue;
            }
            EndStopListening();
            Recognize(read * 2);
        }

        if (_liveMode)
        {
            LiveTick();
            return;
        }

        // команду так и не сказали — возвращаемся к ожиданию слова
        if (_command && !_heardSomething && DateTime.Now > _commandUntil)
        {
            _command = false;
            ResetRecognizer();
            Set(VoiceState.Waiting, "");
        }
    }

    private void Recognize(int bytes)
    {
        string? final = null, partial = null;
        byte[] audio = Array.Empty<byte>();
        lock (_lock)
        {
            if (_recognizer == null) return;
            if (_utterance.Length + bytes > MaxUtteranceBytes)
            {
                // слишком длинная фраза — оставляем последние 10 секунд
                byte[] all = _utterance.ToArray();
                int keep = MaxUtteranceBytes / 2;
                _utterance.SetLength(0);
                _utterance.Write(all, all.Length - keep, keep);
            }
            _utterance.Write(_pcm, 0, bytes);
            if (_recognizer.AcceptWaveform(_pcm, bytes))
            {
                final = TextOf(_recognizer.Result(), "text");
                audio = _utterance.ToArray();
                _utterance.SetLength(0);
            }
            else partial = TextOf(_recognizer.PartialResult(), "partial");
        }

        if (partial != null) OnPartial(partial);
        if (final != null) OnFinal(final, audio);
    }

    private static string TextOf(string json, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(key, out JsonElement v) ? v.GetString() ?? "" : "";
        }
        catch
        {
            return "";
        }
    }

    private void OnPartial(string text)
    {
        if (text.Length == 0) return;
        if (!_command)
        {
            if (!WakeWord().IsMatch(text)) return;
            if (TryStartLive()) return;
            BeginCommand(chime: true, seconds: 8);
        }
        string shown = AfterWake(text);
        _heardSomething = shown.Length > 0;
        Set(VoiceState.Listening, shown);
    }

    private void OnFinal(string text, byte[] audio)
    {
        if (!_command)
        {
            if (!WakeWord().IsMatch(text)) return;
            if (TryStartLive(audio)) return;
            string rest = AfterWake(text);
            if (rest.Length > 0) DispatchHeard(rest, audio);
            else
            {
                BeginCommand(chime: true, seconds: 8);
                Greet();
            }
            return;
        }

        string command = AfterWake(text);
        if (command.Length < 2)
        {
            // сказали только «Капсулка» и замолчали — дворецкий отзывается «Слушаю, сэр»
            if (WakeWord().IsMatch(text)) Greet();
            return; // ждём команду дальше
        }
        // в режиме разговора при играющей музыке без имени не слушаем — это слова песни
        if (_followUp && App.Media.Current?.IsPlaying == true && !WakeWord().IsMatch(text))
        {
            App.LogVoice($"Пропущено (играет музыка, без имени): «{text}»");
            return;
        }
        DispatchHeard(command, audio);
    }

    /// <summary>
    /// Фраза закончилась. Если есть ключ Groq — переспрашиваем её у Whisper (он знает названия программ),
    /// офлайн-текст Vosk остаётся запасным, если сеть подвела.
    /// </summary>
    private void DispatchHeard(string voskCommand, byte[] audio)
    {
        if (!CloudStt.Available)
        {
            Dispatch(voskCommand);
            return;
        }
        _command = false;
        _deaf = true;
        ResetRecognizer();
        Set(VoiceState.Thinking, voskCommand);
        Task.Run(async () =>
        {
            string command = voskCommand;
            string? heard = await CloudStt.TranscribeAsync(audio);
            if (heard != null)
            {
                string fromCloud = AfterWake(heard.ToLowerInvariant());
                if (fromCloud.Length > 0) command = fromCloud;
            }
            if (State == VoiceState.Off) return;
            Dispatch(command);
        });
    }

    /// <summary>Всё, что после слова «Капсулка» (если слова нет — весь текст).</summary>
    /// <summary>Сказали только имя («Капсула.», «Капсулка») — без просьбы.</summary>
    internal static bool OnlyWake(string text)
    {
        string t = text.Trim().Trim('.', ',', '!', '?', '…', ' ');
        if (t.Length == 0) return true;
        if (t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 1) return true; // одно слово — имя, как бы его ни расслышали
        return AfterWake(t).Length < 2;
    }

    private static string AfterWake(string text)
    {
        Match m = WakeWord().Match(text);
        string rest = m.Success ? text[(m.Index + m.Length)..] : text;
        rest = Regex.Replace(rest, @"^\s*ка\b", ""); // «капсул ка»
        return rest.Trim().Trim(',', '.', '!', '?', ':', ';', '—', '-', '…', ' ');
    }

    // ---------- Gemini Live ----------

    /// <summary>Начать живой разговор, если он включён. prefill — уже записанная фраза («Капсулка, открой…»).</summary>
    private bool TryStartLive(byte[]? prefill = null, bool greetNow = false)
    {
        if (!GeminiLiveService.Available || DateTime.Now < _liveOffUntil) return false;
        byte[] head;
        lock (_lock)
        {
            head = prefill ?? _utterance.ToArray();
            _recognizer?.Reset();
            _utterance.SetLength(0);
        }
        _command = false;
        _liveEnding = false;
        if (Problem?.StartsWith("Gemini Live", StringComparison.Ordinal) == true) Problem = null;
        _liveWasSpeaking = false;
        _liveModelText = "";
        // звук сразу после слова не отбрасываем: «Капсуль, открой Discord» на одном дыхании
        _liveSpokeAt = DateTime.MinValue;
        _liveUserAt = _liveStartedAt = DateTime.Now;
        _liveAnyUser = false;
        _liveAnswered = false;
        _liveUserText = "";
        _liveFallingBack = false;
        _liveVoiceAfterWake = false;
        _greeted = !App.Settings.VoiceGreet;
        _greeting = false;
        _liveLoudAt = DateTime.MinValue;
        lock (_lock)
        {
            _liveAudio.SetLength(0);
            if (head.Length > 0) _liveAudio.Write(head, 0, head.Length);
        }

        var live = new GeminiLiveService();
        live.UserSaid += text =>
        {
            _liveUserAt = DateTime.Now;
            if (!_liveAnyUser || _liveAnswered) App.LogVoice("Live: слышу речь");
            _liveAnyUser = true;
            _liveAnswered = false;
            _liveUserText = text;
            if (!live.IsSpeaking) Set(VoiceState.Listening, text);
        };
        live.ModelSaid += text =>
        {
            if (!_liveAnswered) App.LogVoice($"Live: услышал «{_liveUserText}», отвечает");
            _liveAnswered = true;
            _liveModelText = text;
            Set(VoiceState.Speaking, text);
        };
        live.ToolCalled += name =>
        {
            _liveAnswered = true;
            App.LogVoice($"Live: услышал «{_liveUserText}», вызывает {name}");
        };
        live.TurnFinished += (user, model) =>
        {
            if (!OnlyWake(user)) LongMemory.Turn(user, model);
        };
        live.EndRequested += () => _liveEnding = true;
        live.Failed += message => _ui.BeginInvoke(() => OnLiveFailed(live, message));
        try
        {
            live.Open();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            live.Dispose();
            _liveOffUntil = DateTime.Now.AddMinutes(10);
            return false;
        }
        _live = live;
        _liveMode = true;
        App.LogVoice("Live: сеанс начат");
        if (head.Length > 0) live.SendAudio(head, head.Length);
        if (App.Settings.LiveOwnVoice && SpeechService.IsFish(App.Settings.VoiceName)) FishAudioTts.Warmup();
        if (!App.Settings.VoiceGreet) Chime.Play();
        Set(VoiceState.Listening, "");
        if (greetNow && App.Settings.VoiceGreet) LiveGreet();
        return true;
    }

    /// <summary>Звук микрофона в живом режиме. Пока Gemini говорит — без перебивания не отправляем (иначе он услышит себя из колонок).</summary>
    private void LiveAudio(int bytes)
    {
        GeminiLiveService? live = _live;
        if (live == null) return;
        if (MicLevel > 0.2f) _liveLoudAt = DateTime.Now;
        bool speaking = live.IsSpeaking || _greeting;
        if (speaking) _liveSpokeAt = DateTime.Now;
        // пока Капсулка говорит, звук в Gemini не идёт (из колонок он услышал бы себя) — слушаем только «стоп»/«Капсулка»
        if (speaking && !_greeting) ListenForStop(bytes);
        else EndStopListening();
        if (!speaking && (DateTime.Now - _liveSpokeAt).TotalMilliseconds > 500)
        {
            live.SendAudio(_pcm, bytes);
            if (!speaking)
            {
                if (MicLevel > 0.2f && (DateTime.Now - _liveStartedAt).TotalMilliseconds > 1200) _liveVoiceAfterWake = true;
                lock (_lock)
                {
                    if (_liveAudio.Length + bytes > MaxUtteranceBytes)
                    {
                        // храним последние ~10 секунд
                        byte[] all = _liveAudio.ToArray();
                        int keep = MaxUtteranceBytes / 2;
                        _liveAudio.SetLength(0);
                        _liveAudio.Write(all, all.Length - keep, keep);
                    }
                    _liveAudio.Write(_pcm, 0, bytes);
                }
            }
        }
    }

    /// <summary>Состояние капсулы и конец разговора: прощание, молчание 12 секунд или режим «одна команда».</summary>
    private void LiveTick()
    {
        GeminiLiveService? live = _live;
        if (live == null) return;
        bool speaking = live.IsSpeaking;
        if (!_greeted && !speaking && !_liveAnyUser && !_liveAnswered)
        {
            // после имени полсекунды тишины — значит, команду ещё не сказали: «Слушаю, сэр»
            DateTime now0 = DateTime.Now;
            double since = (now0 - _liveStartedAt).TotalSeconds;
            DateTime lastLoud = _liveLoudAt > _liveStartedAt ? _liveLoudAt : _liveStartedAt;
            if (since > 3) _greeted = true; // поздно — уже не к месту
            else if (since >= 0.6 && (now0 - lastLoud).TotalMilliseconds >= 450) LiveGreet();
        }
        if (_greeting) return; // «Слушаю, сэр» ещё звучит — это не ответ модели, разговор не заканчиваем
        if (speaking && !_liveWasSpeaking) Set(VoiceState.Speaking, _liveModelText);
        if (!speaking && _liveWasSpeaking)
        {
            _liveModelText = "";
            if (!App.Settings.VoiceFollowUp) _liveEnding = true;
            else Set(VoiceState.Listening, "");
        }
        _liveWasSpeaking = speaking;
        if (speaking)
        {
            _liveAnswered = true;
            return;
        }

        DateTime now = DateTime.Now;
        if (!_liveFallingBack)
        {
            // Google молчит: соединение открыто, но речь так и не распознана — выполняем сами
            // (молчали после слова — фразы нет, Gemini и не должен отвечать: как раньше, просто ждём и закрываем)
            if (!_liveAnyUser && !_liveAnswered && _liveVoiceAfterWake && (now - _liveStartedAt).TotalSeconds > LiveSilentSeconds)
            {
                _liveFallingBack = true;
                _ui.BeginInvoke(() => FallbackFromLive(live, "Gemini ничего не распознал", null, TimeSpan.FromMinutes(10)));
                return;
            }
            // распознал, но не ответил и ничего не сделал
            if (_liveAnyUser && !_liveAnswered && _liveUserText.Length > 0 && (now - _liveUserAt).TotalSeconds > LiveNoAnswerSeconds)
            {
                _liveFallingBack = true;
                string heard = _liveUserText;
                _ui.BeginInvoke(() => FallbackFromLive(live, "Gemini услышал, но не ответил", heard, TimeSpan.FromMinutes(10)));
                return;
            }
        }
        if (_liveEnding && (now - _liveSpokeAt).TotalMilliseconds > 400)
        {
            EndLive();
            return;
        }
        DateTime last = new[] { live.LastActivity, _liveSpokeAt, _liveUserAt }.Max();
        // в режиме беседы человек дольше думает над ответом — ждём дольше
        if ((now - last).TotalSeconds > (AssistantService.ChatMode ? LiveIdleSeconds * 2 : LiveIdleSeconds)) EndLive();
    }

    private void EndLive(bool silent = false)
    {
        GeminiLiveService? live = Interlocked.Exchange(ref _live, null);
        if (live == null) return;
        App.LogVoice("Live: сеанс закрыт" + (_liveAnyUser ? "" : " (речь не распознана)"));
        _liveMode = false;
        _liveEnding = false;
        live.Close();
        ResetRecognizer();
        if (!silent && State != VoiceState.Off) Set(VoiceState.Waiting, "");
    }

    /// <summary>Gemini Live не открылся или оборвался: 10 минут работаем по-старому, уже сказанную команду выполняем сами.</summary>
    private void OnLiveFailed(GeminiLiveService live, string message)
    {
        if (!ReferenceEquals(_live, live) || _liveFallingBack) return;
        _liveFallingBack = true;
        bool quota = message.Contains("quota", StringComparison.OrdinalIgnoreCase) || message.Contains("billing", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("exhausted", StringComparison.OrdinalIgnoreCase);
        // нет квоты — это не на минуту: не мучаем пользователя каждые 10 минут
        TimeSpan off = quota ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(10);
        Problem = quota
            ? "Gemini Live: Google ответил «нет квоты» (бесплатный лимит на сегодня исчерпан или модель доступна только с оплатой в AI Studio). 30 минут работаю в обычном режиме."
            : "Gemini Live недоступен (" + message + "). 10 минут работаю в обычном режиме.";
        Changed?.Invoke();
        string heard = _liveUserText;
        FallbackFromLive(live, "ошибка: " + message, heard.Length > 0 ? heard : null, off, failed: true);
    }

    /// <summary>
    /// Запасной путь вместо Gemini Live: распознаём сказанное сами (Whisper в Groq, без него — офлайн Vosk)
    /// и выполняем обычным путём, голосом Капсулы. Ничего не сказали — молча ждём слово (или, после ошибки, просим повторить).
    /// </summary>
    private void FallbackFromLive(GeminiLiveService live, string reason, string? heardText, TimeSpan off, bool failed = false)
    {
        if (!ReferenceEquals(_live, live)) return;
        byte[] audio;
        lock (_lock)
        {
            audio = _liveAudio.ToArray();
            _liveAudio.SetLength(0);
        }
        App.LogVoice($"Live → запасной режим: {reason}");
        EndLive(silent: true);
        if (State == VoiceState.Off) return;
        _deaf = true;
        Set(VoiceState.Thinking, heardText ?? "");

        Task.Run(async () =>
        {
            string text = heardText ?? "";
            if (text.Length == 0 && audio.Length > SampleRate) // меньше полсекунды — там только слово «Капсуль»
            {
                if (CloudStt.Available) text = await CloudStt.TranscribeAsync(audio) ?? "";
                if (text.Trim().Length == 0) text = OfflineText(audio);
            }
            string command = AfterWake(text.ToLowerInvariant());
            App.LogVoice($"  распознал сам: «{command}»");
            _ = _ui.BeginInvoke(() =>
            {
                if (State == VoiceState.Off) return;
                if (command.Length < 2)
                {
                    if (failed)
                    {
                        // без объявлений: молча переходим на следующий мозг и слушаем команду
                        _liveOffUntil = DateTime.Now.Add(off);
                        ResetRecognizer();
                        _deaf = false;
                        if (State != VoiceState.Off) BeginCommand(chime: true, seconds: 8);
                        return;
                    }
                    // сказали только «Капсуль» — Gemini и не должен был отвечать
                    ResetRecognizer();
                    _deaf = false;
                    Set(VoiceState.Waiting, "");
                    return;
                }
                // Google подвёл — 10 минут работаем без него, чтобы следующая команда не ждала зря
                _liveOffUntil = DateTime.Now.Add(off);
                if (!failed)
                {
                    Problem = $"Gemini Live не ответил — {(int)off.TotalMinutes} минут работаю в обычном режиме.";
                    Changed?.Invoke();
                }
                // без объявлений: сразу выполняем следующим мозгом (основной / запасной Groq)
                Dispatch(command);
            });
        });
    }

    /// <summary>Офлайн-распознавание записанной фразы (когда нет ключа Groq или он не ответил).</summary>
    private string OfflineText(byte[] audio)
    {
        try
        {
            if (_model == null) return "";
            using var rec = new VoskRecognizer(_model, SampleRate);
            rec.AcceptWaveform(audio, audio.Length);
            return TextOf(rec.FinalResult(), "text");
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return "";
        }
    }

    private bool _followUp;

    private void BeginCommand(bool chime, int seconds)
    {
        _command = true;
        _followUp = !chime; // без звонка — это режим разговора после команды, а не «Капсулка»/горячая клавиша
        _heardSomething = false;
        _commandUntil = DateTime.Now.AddSeconds(seconds);
        _greeted = false;
        if (chime)
        {
            // с ответом на имя звонок не нужен: если после имени помолчать, Капсулка скажет «Слушаю, сэр»
            if (!App.Settings.VoiceGreet) Chime.Play();
            if (SpeechService.IsFish(App.Settings.VoiceName)) FishAudioTts.Warmup();
        }
        Set(VoiceState.Listening, "");
    }

    /// <summary>
    /// Ответ дворецкого на одно имя: «Слушаю, сэр», «Да, сэр?»… Звучит из кэша мгновенно; пока фраз в кэше нет —
    /// звонок, а фразы озвучиваются в фоне на будущее.
    /// </summary>
    private void Greet()
    {
        if (_greeted || _liveMode || !App.Settings.VoiceGreet) return;
        _greeted = true;
        string phrase = Butler.WakeReply();
        byte[]? clip = App.Speech.CachedClip(phrase);
        if (clip == null)
        {
            Chime.Play();
            _ui.BeginInvoke(() => App.Speech.PrecacheButler());
            return;
        }
        _deaf = true; // свой голос не слушаем
        _ui.BeginInvoke(async () =>
        {
            try
            {
                if (State != VoiceState.Off)
                {
                    Set(VoiceState.Speaking, phrase);
                    await App.Speech.PlayClipAsync(clip);
                    await Task.Delay(200); // хвост собственного голоса в микрофоне
                }
            }
            catch (Exception ex)
            {
                App.LogError(new InvalidOperationException("Ответ на имя не проигрался", ex));
            }
            finally
            {
                // что бы ни случилось со звуком — микрофон снова слушает
                ResetRecognizer();
                _deaf = false;
            }
            if (State == VoiceState.Off || !_command) return;
            _followUp = false; // ответили на обращение — слушаем команду даже при музыке
            _commandUntil = DateTime.Now.AddSeconds(8);
            Set(VoiceState.Listening, "");
        });
    }

    /// <summary>То же в живом режиме: имя сказано, дальше тишина — отзываемся, микрофон в Gemini на это время не идёт.</summary>
    private void LiveGreet()
    {
        _greeted = true;
        string phrase = Butler.WakeReply();
        byte[]? clip = App.Speech.CachedClip(phrase);
        if (clip == null)
        {
            Chime.Play();
            _ui.BeginInvoke(() => App.Speech.PrecacheButler());
            return;
        }
        _greeting = true;
        _live?.MuteNameReply(); // Gemini тоже услышала имя — её «Слушаю, сэр» не озвучиваем, хватит одного ответа
        _ui.BeginInvoke(async () =>
        {
            try
            {
                Set(VoiceState.Speaking, phrase);
                await App.Speech.PlayClipAsync(clip);
            }
            catch (Exception ex)
            {
                App.LogError(new InvalidOperationException("Ответ на имя не проигрался", ex));
            }
            finally
            {
                _liveSpokeAt = DateTime.Now;
                _greeting = false;
            }
            if (_live != null && !_live.IsSpeaking) Set(VoiceState.Listening, "");
        });
    }

    // ---------- перебивание словом ----------

    /// <summary>Звук, пока Капсулка говорит: отдельный офлайн-распознаватель ждёт «стоп», «хватит» или имя.</summary>
    private void ListenForStop(int bytes)
    {
        bool anyPhrase = _echoCancelled && App.Settings.EchoCancel; // своего голоса в микрофоне нет — перебивает любая фраза
        if (!App.Settings.WordInterrupt && !anyPhrase) return;
        string text;
        lock (_lock)
        {
            if (_stopRecognizer == null) return;
            _stopFed = true;
            text = _stopRecognizer.AcceptWaveform(_pcm, bytes)
                ? TextOf(_stopRecognizer.Result(), "text")
                : TextOf(_stopRecognizer.PartialResult(), "partial");
        }
        bool words = App.Settings.WordInterrupt && (StopWord().IsMatch(text) || WakeWord().IsMatch(text));
        bool phrase = anyPhrase && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
        if (text.Length == 0 || (!words && !phrase)) return;
        if ((DateTime.Now - _stopAt).TotalSeconds < 1.5) return;
        _stopAt = DateTime.Now;
        lock (_lock) _stopRecognizer?.Reset();
        App.LogVoice($"Перебили словом: «{text}»");
        _ui.BeginInvoke(Interrupt);
    }

    /// <summary>Капсулка замолчала — сбрасываем слушателя «стопа», чтобы хвост прошлой реплики не сработал потом.</summary>
    private void EndStopListening()
    {
        if (!_stopFed) return;
        _stopFed = false;
        lock (_lock) _stopRecognizer?.Reset();
    }

    /// <summary>
    /// Перебили: Капсулка сразу замолкает и слушает новую команду. В живом режиме остаток ответа Gemini выбрасывается,
    /// микрофон снова идёт в Gemini; в обычном — озвучка останавливается и ждём команду без слова «Капсулка».
    /// </summary>
    private void Interrupt()
    {
        if (State == VoiceState.Off) return;
        GeminiLiveService? live = _live;
        if (_liveMode && live != null)
        {
            live.Interrupt();
            _greeting = false;
            _liveSpokeAt = DateTime.MinValue; // микрофон в Gemini — сразу, без паузы на «хвост» голоса
            _liveUserAt = DateTime.Now;       // разговор продолжается — не закрывать сеанс по тишине
            Chime.Play();
            Set(VoiceState.Listening, "");
            return;
        }
        _dispatchGen++; // старый ответ, когда допишется, ничего не скажет и состояние не тронет
        App.Speech.Stop();
        _deaf = false;
        ResetRecognizer();
        BeginCommand(chime: true, seconds: 8);
    }

    private void ResetRecognizer()
    {
        lock (_lock)
        {
            _recognizer?.Reset();
            _utterance.SetLength(0);
        }
    }

    // ---------- команда → ответ ----------

    private void Dispatch(string command)
    {
        _command = false;
        _deaf = true;
        ResetRecognizer();
        Set(VoiceState.Thinking, command);
        int gen = ++_dispatchGen;

        _ui.BeginInvoke(async () =>
        {
            // ответ ИИ приходит по кусочкам: первое предложение начинает звучать, пока пишется остальное
            var sentences = Channel.CreateUnbounded<string>();
            Task? streaming = null;
            Task filler = Task.CompletedTask; // «Секунду, сэр», если ответ задерживается; ответ начнётся после неё
            bool answered = false;
            async Task SpeakAfterFiller()
            {
                await filler;
                if (gen != _dispatchGen) return;
                await App.Speech.SpeakStreamAsync(sentences.Reader, said => Set(VoiceState.Speaking, said));
            }
            void Speak(string sentence)
            {
                if (State == VoiceState.Off || gen != _dispatchGen) return; // перебили — дальше не говорим
                streaming ??= SpeakAfterFiller();
                sentences.Writer.TryWrite(sentence);
            }
            async void ThinkAloud()
            {
                await Task.Delay(ThinkingFillerMs);
                if (answered || streaming != null || gen != _dispatchGen || State != VoiceState.Thinking) return;
                if (!App.Settings.ThinkingFiller || App.Speech.IsSpeaking) return;
                // только из кэша: мгновенно и бесплатно; не озвучена ещё — молчим
                byte[]? clip = App.Speech.CachedClip(Personality.Pick(Personality.Thinking));
                if (clip == null) return;
                filler = App.Speech.PlayClipAsync(clip);
            }
            ThinkAloud();

            AssistantReply reply;
            try
            {
                reply = await App.Assistant.HandleAsync(command, Speak);
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                reply = new AssistantReply("Что-то пошло не так, сэр. Подробности в журнале ошибок.");
            }
            answered = true;
            sentences.Writer.TryComplete();

            if (State == VoiceState.Off || gen != _dispatchGen) return;
            if (streaming != null) await streaming;
            if (gen != _dispatchGen) return;
            await filler; // заминка договаривает, потом ответ
            if (gen != _dispatchGen) return;
            if (!reply.Spoken && reply.Text.Length > 0)
            {
                Set(VoiceState.Speaking, reply.Text);
                await App.Speech.SpeakAsync(reply.Text);
            }
            if (State == VoiceState.Off || gen != _dispatchGen) return;

            await Task.Delay(250); // хвост собственного голоса в микрофоне
            if (gen != _dispatchGen) return;
            ResetRecognizer();
            _deaf = false;

            // ждём ответа («да» на подтверждение) или продолжения разговора — без слова «Капсулка»
            if (reply.ExpectReply)
            {
                BeginCommand(chime: false, seconds: 8);
                _followUp = false; // ждём именно ответа «да/нет» — слушаем даже при музыке
            }
            // режим разговора: после любой команды ещё 10 секунд слушаем следующую без слова «Капсулка»;
            // окно продлевается после каждой команды, «спасибо» или «хватит» его закрывают
            // пока играет музыка — не слушаем без имени: слова песни из колонок иначе становятся «командами»
            else if (App.Settings.VoiceFollowUp && !reply.EndTalk && App.Media.Current?.IsPlaying != true)
                BeginCommand(chime: false, seconds: AssistantService.ChatMode ? FollowUpSeconds * 2 : FollowUpSeconds);
            else Set(VoiceState.Waiting, "");
        });
    }

    private void Set(VoiceState state, string text)
    {
        State = state;
        Text = UserAddress.Apply(text);
        _ui.BeginInvoke(() => Changed?.Invoke());
    }
}

/// <summary>Короткий двухтоновый сигнал «слушаю» (генерируем сами, без файлов).</summary>
internal static class Chime
{
    private static byte[]? _wav;

    public static void Play()
    {
        try
        {
            _wav ??= Build();
            var player = new System.Media.SoundPlayer(new MemoryStream(_wav));
            player.Play();
        }
        catch
        {
            // без звука
        }
    }

    private static byte[] Build()
    {
        const int rate = 22050;
        var samples = new System.Collections.Generic.List<short>();
        void Tone(double freq, double seconds)
        {
            int n = (int)(rate * seconds);
            for (int i = 0; i < n; i++)
            {
                double env = Math.Min(1, Math.Min(i / (rate * 0.01), (n - i) / (rate * 0.04)));
                samples.Add((short)(Math.Sin(2 * Math.PI * freq * i / rate) * 9000 * env));
            }
        }
        Tone(880, 0.08);
        Tone(1320, 0.11);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataBytes = samples.Count * 2;
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataBytes);
        w.Write("WAVEfmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(dataBytes);
        foreach (short s in samples) w.Write(s);
        w.Flush();
        return ms.ToArray();
    }
}
