using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace WikarIsland.Services;

/// <summary>
/// Капсулка сама следит за компьютером и сама сообщает: Claude закончил работу (по уведомлению приложения Claude,
/// по желанию — по нагрузке процесса), докачался файл, Steam установил игру. Новости — только по просьбе.
/// Говорит голосом, но не в полноэкранной игре или видео и не в «Не беспокоить» — тогда остаётся только карточка.
/// </summary>
public sealed class WatchService
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Queue<(string text, DateTime until)> _pending = new();
    private DateTime _claudeSaidAt = DateTime.MinValue;

    // нагрузка приложения Claude
    private TimeSpan _claudeCpu;
    private DateTime _claudeCpuAt;
    private double _busySeconds, _idleSeconds;

    public void Start()
    {
        App.Notifications.Arrived += OnNotification;
        App.Downloads.FileFinished += (name, _, _) =>
        {
            if (App.Settings.WatchDownloads) Say($"Сэр, загрузка завершена: {Speakable(name)}.");
        };
        App.Steam.Finished += (_, name) =>
        {
            if (App.Settings.WatchDownloads) Say($"Сэр, Steam закончил загрузку: {name}.");
        };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    // ---------- Claude ----------

    /// <summary>Уведомление приложения Claude (включите уведомления в его настройках) — самый точный признак.</summary>
    private void OnNotification(NotificationItem item)
    {
        if (!App.Settings.WatchClaude) return;
        string who = item.AppName + " " + item.AppId;
        if (!who.Contains("Claude", StringComparison.OrdinalIgnoreCase) && !who.Contains("Anthropic", StringComparison.OrdinalIgnoreCase)) return;
        string all = (item.Title + " " + item.Body).ToLowerInvariant();
        bool waits = Regex.IsMatch(all, @"permission|approve|needs? your|input|разреш|подтверд|ждёт|ждет|нужен ваш|нужно ваше|ответ");
        string title = item.Title.Trim();
        if (title.Length > 70) title = title[..70];
        _claudeSaidAt = DateTime.Now;
        _busySeconds = 0;
        Say(waits ? "Сэр, Claude ждёт вашего ответа." : "Сэр, Claude закончил работу" + (title.Length > 0 && !title.Equals("Claude", StringComparison.OrdinalIgnoreCase) ? $": {title}." : "."));
    }

    /// <summary>
    /// Запасной признак — нагрузка процессов Claude: долго работал, потом затих, а окно Claude не на переднем плане.
    /// Может ошибаться (затих на паузе внутри задачи), поэтому выключен по умолчанию.
    /// </summary>
    private void WatchClaudeCpu()
    {
        if (!App.Settings.WatchClaudeCpu) return;
        Process[] procs = Process.GetProcessesByName("Claude");
        try
        {
            if (procs.Length == 0)
            {
                _claudeCpuAt = default;
                return;
            }
            TimeSpan cpu = TimeSpan.Zero;
            foreach (Process p in procs)
            {
                try { cpu += p.TotalProcessorTime; } catch { /* процесс закрылся */ }
            }
            DateTime now = DateTime.Now;
            if (_claudeCpuAt != default && cpu >= _claudeCpu)
            {
                double dt = (now - _claudeCpuAt).TotalSeconds;
                double load = (cpu - _claudeCpu).TotalSeconds / Math.Max(0.5, dt) * 100; // % одного ядра
                if (load > 20) { _busySeconds += dt; _idleSeconds = 0; }
                else if (load < 4) _idleSeconds += dt;
                // работал не меньше 20 секунд, затих на 12 — закончил (если человек не смотрит на окно Claude)
                if (_busySeconds >= 20 && _idleSeconds >= 12)
                {
                    _busySeconds = 0;
                    _idleSeconds = 0;
                    if (!ClaudeInFront() && (now - _claudeSaidAt).TotalSeconds > 60)
                    {
                        _claudeSaidAt = now;
                        Card("Claude", "Похоже, Claude закончил", "По нагрузке процесса");
                        Say("Сэр, похоже, Claude закончил работу.");
                    }
                }
            }
            _claudeCpu = cpu;
            _claudeCpuAt = now;
        }
        finally
        {
            foreach (Process p in procs) p.Dispose();
        }
    }

    private static bool ClaudeInFront()
    {
        try
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            GetWindowThreadProcessId(fg, out uint pid);
            using Process p = Process.GetProcessById((int)pid);
            return p.ProcessName.Equals("Claude", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // ---------- как говорить ----------

    private void Tick()
    {
        WatchClaudeCpu();
        Flush();
    }

    /// <summary>Сказать самой (монитор изменений, задания по расписанию) — когда можно, как остальные сообщения.</summary>
    public void Announce(string text, int minutes = 2) => Say(text, minutes);

    /// <summary>Карточка над глазами / в капсуле.</summary>
    public void Notify(string app, string title, string body)
    {
        void Show() => Card(app, title, body);
        if (App.Panel.Dispatcher.CheckAccess()) Show();
        else App.Panel.Dispatcher.BeginInvoke(Show);
    }

    /// <summary>Сказать, когда можно: не перебиваем разговор с Капсулкой, в игре и «Не беспокоить» — молчим.</summary>
    private void Say(string text, int minutes = 2)
    {
        void Enqueue()
        {
            _pending.Enqueue((text, DateTime.Now.AddMinutes(minutes)));
            Flush();
        }
        if (App.Panel.Dispatcher.CheckAccess()) Enqueue();
        else App.Panel.Dispatcher.BeginInvoke(Enqueue);
    }

    private void Flush()
    {
        while (_pending.Count > 0 && _pending.Peek().until < DateTime.Now) _pending.Dequeue(); // устарело
        if (_pending.Count == 0 || !CanSpeak()) return;
        if (App.Speech.IsSpeaking || App.Voice.State is VoiceState.Listening or VoiceState.Thinking or VoiceState.Speaking) return;
        (string text, _) = _pending.Dequeue();
        App.LogVoice("Сама: " + (text.Length > 120 ? text[..120] + "…" : text));
        _ = App.Speech.SpeakAsync(text);
    }

    private static bool CanSpeak() => !FocusService.Active && !FocusService.FullscreenAppActive();

    private static void Card(string app, string title, string body) => App.Pill.ShowNotification(new NotificationItem
    {
        AppId = "wikar.watch",
        AppName = app,
        Title = title,
        Body = body,
        Time = DateTime.Now,
    });

    /// <summary>«Setup_App-v2.3_x64.exe» → «Setup App v2.3 x64».</summary>
    private static string Speakable(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        name = Regex.Replace(name, @"[_\-.]+", " ").Trim();
        return name.Length > 50 ? name[..50] : name.Length > 0 ? name : file;
    }

    // ---------- окно Claude ----------

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
