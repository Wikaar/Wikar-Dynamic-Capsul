using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Threading;
using NAudio.CoreAudioApi;

namespace WikarIsland.Services;

/// <summary>
/// Приглушение музыки, пока Капсулка слушает команду и отвечает — как навигатор в машине.
/// Встроенный плеер (Яндекс Музыка, радио) убавляем в самом проигрывателе: он в одном процессе с голосом.
/// YouTube Music и видео YouTube (встроенный браузер), а по желанию браузеры, Spotify и плееры —
/// через их громкость в микшере Windows. Игры и Discord не трогаем.
/// Если громкость поменяли вручную, пока музыка была приглушена, — не перебиваем.
/// </summary>
public sealed class AudioDucker
{
    private const int DuckMs = 300;     // убавить
    private const int ReleaseMs = 700;  // вернуть
    private const int ReleaseDelayMs = 900; // пауза после ответа, чтобы громкость не прыгала между фразами
    private const float Tolerance = 0.03f;

    private sealed class Entry
    {
        public required SimpleAudioVolume Volume { get; init; }
        public float Original { get; init; }
        public float Ducked { get; init; }
        public bool Lost { get; set; } // громкость поменяли вручную или сессия закрылась
    }

    private readonly Dispatcher _ui = System.Windows.Application.Current.Dispatcher;
    private readonly DispatcherTimer _fade;
    private readonly DispatcherTimer _release;
    private readonly Dictionary<string, Entry> _others = new();
    private double _t;        // 0 — обычная громкость, 1 — полностью приглушено
    private double _target;
    private double _level = 1; // громкость музыки во время ответа (доля от обычной)
    private DateTime _fadeStart;
    private double _fadeFrom;
    private int _fadeMs;

    private static string StateFile => Path.Combine(AppSettings.DataDir, "ducked.json");

    public AudioDucker()
    {
        _fade = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(30) };
        _fade.Tick += (_, _) => FadeStep();
        _release = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(ReleaseDelayMs) };
        _release.Tick += (_, _) =>
        {
            _release.Stop();
            if (!Wanted) Release();
        };
    }

    private DispatcherTimer? _labels;

    public void Start()
    {
        RestoreLeftovers();
        // подписи дорожек в микшере: «… — музыка» и «… — голос», чтобы «громкость музыки на 20» понималась сразу
        _labels = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(2) };
        _labels.Tick += (_, _) =>
        {
            bool voice = App.Speech.IsSpeaking || App.Voice.State is VoiceState.Listening or VoiceState.Thinking or VoiceState.Speaking;
            App.Audio.LabelOwnSessions(LocalPlayer.AnyAudible, voice);
        };
        _labels.Start();
        App.Voice.Changed += Update;
        App.Speech.SpeakingChanged += () => _ui.BeginInvoke(Update);
    }

    private static bool Wanted =>
        App.Settings.DuckMusic
        && (App.Speech.IsSpeaking || App.Voice.State is VoiceState.Listening or VoiceState.Thinking or VoiceState.Speaking);

    /// <summary>Состояние голоса или настройки поменялись — приглушить или (с паузой) вернуть.</summary>
    public void Update()
    {
        if (Wanted)
        {
            _release.Stop();
            if (_target == 0) Duck();
        }
        else if (_target > 0 && !_release.IsEnabled) _release.Start();
    }

    private void Duck()
    {
        _level = Math.Clamp(App.Settings.DuckLevel, 0, 1);
        if (_t == 0) _others.Clear();
        try
        {
            foreach ((string id, SimpleAudioVolume v) in App.Audio.DuckableSessions(App.Settings.DuckOtherApps, activeOnly: true))
            {
                if (_others.ContainsKey(id)) continue;
                float original = v.Volume;
                if (original <= 0.01f || v.Mute) continue; // и так тихо
                _others[id] = new Entry { Volume = v, Original = original, Ducked = (float)(original * _level) };
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        SaveLeftovers();
        FadeTo(1, DuckMs);
    }

    private void Release()
    {
        // громкость, которую мы сами выставили бы сейчас; другая — значит, её поменяли вручную
        foreach (Entry e in _others.Values.Where(e => !e.Lost))
        {
            try
            {
                if (Math.Abs(e.Volume.Volume - Lerp(e, _t)) > Tolerance) e.Lost = true;
            }
            catch
            {
                e.Lost = true;
            }
        }
        FadeTo(0, ReleaseMs);
    }

    /// <summary>Сразу вернуть громкость: выход из программы или приглушение выключили в настройках.</summary>
    public void ReleaseNow()
    {
        _release.Stop();
        _fade.Stop();
        if (_target == 0 && _t == 0) return;
        Release();
        _fade.Stop();
        _target = _t = 0;
        Apply();
        Finish();
    }

    private void FadeTo(double target, int ms)
    {
        _target = target;
        _fadeFrom = _t;
        _fadeStart = DateTime.Now;
        _fadeMs = ms;
        _fade.Start();
        FadeStep();
    }

    private void FadeStep()
    {
        double k = Math.Clamp((DateTime.Now - _fadeStart).TotalMilliseconds / _fadeMs, 0, 1);
        k = k * k * (3 - 2 * k); // плавно в начале и в конце
        _t = _fadeFrom + (_target - _fadeFrom) * k;
        if (k >= 1)
        {
            _t = _target;
            _fade.Stop();
        }
        Apply();
        if (k >= 1 && _target == 0) Finish();
    }

    private void Apply()
    {
        LocalPlayer.SetDuck(1 - (1 - _level) * _t);
        foreach (Entry e in _others.Values)
        {
            if (e.Lost) continue;
            try
            {
                e.Volume.Volume = Lerp(e, _t);
            }
            catch
            {
                e.Lost = true; // программа закрылась
            }
        }
    }

    private static float Lerp(Entry e, double t) => (float)(e.Original + (e.Ducked - e.Original) * t);

    private void Finish()
    {
        _others.Clear();
        try
        {
            if (File.Exists(StateFile)) File.Delete(StateFile);
        }
        catch
        {
            // не страшно: при запуске проверим и не тронем то, что уже вернули
        }
    }

    // ---------- если остров закрылся, пока музыка была приглушена ----------

    internal sealed record Leftover(string Id, float Original, float Ducked);

    private void SaveLeftovers()
    {
        try
        {
            if (_others.Count == 0) return;
            Directory.CreateDirectory(AppSettings.DataDir);
            var list = _others.Select(p => new Leftover(p.Key, p.Value.Original, p.Value.Ducked)).ToList();
            File.WriteAllText(StateFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
    }

    /// <summary>При запуске: остров в прошлый раз закрылся во время ответа — возвращаем громкость тем, кто остался приглушённым.</summary>
    private static void RestoreLeftovers()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            List<Leftover>? list = JsonSerializer.Deserialize<List<Leftover>>(File.ReadAllText(StateFile));
            File.Delete(StateFile);
            if (list == null || list.Count == 0) return;
            foreach ((string id, SimpleAudioVolume v) in App.Audio.DuckableSessions(others: true, activeOnly: false))
            {
                Leftover? l = list.FirstOrDefault(x => x.Id == id);
                if (l != null && Math.Abs(v.Volume - l.Ducked) <= Tolerance) v.Volume = l.Original;
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
    }
}
