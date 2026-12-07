using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WikarIsland.Services;

namespace WikarIsland.Views;

/// <summary>Настройки мозга ChatGPT через вход в аккаунт: вход, модель, мышление и доступ к компьютеру.</summary>
public partial class PanelWindow
{
    private CancellationTokenSource? _codexLogin;
    private List<CodexModel> _codexModels = new();

    /// <summary>Уровни мышления по-человечески.</summary>
    private static string EffortName(string effort) => effort switch
    {
        "" => "Авто",
        "none" => "Без размышлений",
        "minimal" => "Минимум",
        "low" => "Быстро",
        "medium" => "Средне",
        "high" => "Глубоко",
        "xhigh" => "Очень глубоко",
        "max" => "Максимум",
        _ => effort,
    };

    /// <summary>У ChatGPT по входу нет адреса и ключа — вместо них вход в аккаунт и выбор модели.</summary>
    private void ShowAiPresetFields(AiPreset preset)
    {
        bool chatGpt = preset.Key == AssistantService.ChatGptPreset;
        AiApiFields.Visibility = chatGpt ? Visibility.Collapsed : Visibility.Visible;
        CodexPanel.Visibility = chatGpt ? Visibility.Visible : Visibility.Collapsed;
        if (!chatGpt) return;
        App.Settings.Save();
        _ = RefreshCodexAsync();
    }

    private async Task RefreshCodexAsync()
    {
        AppSettings s = App.Settings;
        CodexAccessFull.IsChecked = s.CodexFullAccess;
        CodexAccessAnswers.IsChecked = !s.CodexFullAccess;
        if (_codexLogin != null) return; // идёт вход — его кнопки не трогаем

        if (!s.CodexSignedIn || !CodexBrain.Installed)
        {
            ShowCodexSignedOut(CodexBrain.Installed
                ? "Войдите в свой аккаунт ChatGPT — откроется браузер."
                : "Codex от OpenAI скачается при первом входе (около 150 МБ), потом откроется браузер для входа.");
            return;
        }

        CodexLoginButton.Content = "Выйти из аккаунта ChatGPT";
        CodexTestButton.Visibility = Visibility.Visible;
        CodexReinstallButton.Visibility = Visibility.Visible;
        AiStatus.Text = "Проверяю вход…";
        try
        {
            (string email, string plan)? account = await CodexBrain.AccountAsync();
            if (account is not { } a)
            {
                s.CodexSignedIn = false;
                s.Save();
                ShowCodexSignedOut("Вход в ChatGPT больше не действует — войдите заново.");
                return;
            }
            CodexAccountText.Text = "ChatGPT подключён" + (a.email.Length > 0 ? $": {a.email}" : "")
                                    + (a.plan.Length > 0 ? $" · тариф {a.plan}" : "");
            CodexAccountText.Visibility = Visibility.Visible;

            _codexModels = await CodexBrain.ModelsAsync();
            FillCodexModels();
            CodexOptions.Visibility = Visibility.Visible;
            AiStatus.Text = "ИИ-помощник готов. " + CodexSummary();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            AiStatus.Text = "Codex не ответил: " + ex.Message;
        }
    }

    private void ShowCodexSignedOut(string status)
    {
        CodexLoginButton.Content = CodexBrain.Installed ? "Войти через ChatGPT" : "Скачать Codex и войти";
        CodexTestButton.Visibility = Visibility.Collapsed;
        CodexReinstallButton.Visibility = CodexBrain.Installed ? Visibility.Visible : Visibility.Collapsed;
        CodexAccountText.Visibility = Visibility.Collapsed;
        CodexOptions.Visibility = Visibility.Collapsed;
        AiStatus.Text = status;
    }

    private string CodexSummary()
    {
        AppSettings s = App.Settings;
        CodexModel? model = _codexModels.FirstOrDefault(m => m.Id == s.CodexModel) ?? _codexModels.FirstOrDefault(m => m.IsDefault);
        return $"Модель: {model?.Name ?? "по умолчанию"} · мышление: {EffortName(s.CodexEffort).ToLowerInvariant()}";
    }

    private void FillCodexModels()
    {
        AppSettings s = App.Settings;
        CodexModelsPanel.Children.Clear();
        // сохранённой модели больше нет у аккаунта — берём модель по умолчанию
        if (s.CodexModel.Length > 0 && _codexModels.All(m => m.Id != s.CodexModel)) s.CodexModel = "";
        CodexModel? current = _codexModels.FirstOrDefault(m => m.Id == s.CodexModel) ?? _codexModels.FirstOrDefault(m => m.IsDefault);
        foreach (CodexModel model in _codexModels)
        {
            var radio = new RadioButton
            {
                Content = model.Name, GroupName = "CodexModel", IsChecked = model == current,
                Style = (Style)FindResource("SetRadio"), ToolTip = model.Id,
            };
            radio.Checked += (_, _) =>
            {
                App.Settings.CodexModel = model.Id;
                App.Settings.Save();
                FillCodexEfforts(model);
                AiStatus.Text = "ИИ-помощник готов. " + CodexSummary();
            };
            CodexModelsPanel.Children.Add(radio);
        }
        FillCodexEfforts(current);
    }

    private void FillCodexEfforts(CodexModel? model)
    {
        AppSettings s = App.Settings;
        CodexEffortPanel.Children.Clear();
        var efforts = new List<string> { "" };
        if (model != null) efforts.AddRange(model.Efforts);
        if (!efforts.Contains(s.CodexEffort))
        {
            s.CodexEffort = "";
            s.Save();
        }
        foreach (string effort in efforts)
        {
            var radio = new RadioButton
            {
                Content = EffortName(effort), GroupName = "CodexEffort", IsChecked = effort == s.CodexEffort,
                Style = (Style)FindResource("SetRadio"),
                ToolTip = effort.Length == 0
                    ? "Модель сама решает, сколько думать" + (model is { DefaultEffort.Length: > 0 } m ? $" (обычно — {EffortName(m.DefaultEffort).ToLowerInvariant()})" : "")
                    : "Дольше думает — умнее ответ, но голос отвечает позже и лимит тратится быстрее",
            };
            radio.Checked += (_, _) =>
            {
                App.Settings.CodexEffort = effort;
                App.Settings.Save();
                AiStatus.Text = "ИИ-помощник готов. " + CodexSummary();
            };
            CodexEffortPanel.Children.Add(radio);
        }
    }

    private async void CodexLogin_Click(object sender, RoutedEventArgs e)
    {
        // идёт вход — кнопка отменяет его
        if (_codexLogin != null)
        {
            _codexLogin.Cancel();
            return;
        }

        if (App.Settings.CodexSignedIn && CodexBrain.Installed)
        {
            CodexLoginButton.IsEnabled = false;
            try
            {
                await CodexBrain.LogoutAsync();
            }
            catch (Exception ex)
            {
                App.LogError(ex);
            }
            finally
            {
                CodexLoginButton.IsEnabled = true;
            }
            ShowCodexSignedOut("Вы вышли из аккаунта ChatGPT.");
            return;
        }

        var cts = new CancellationTokenSource();
        _codexLogin = cts;
        CodexLoginButton.Content = "Отменить";
        try
        {
            if (!CodexBrain.Installed)
            {
                AiStatus.Text = "Скачиваю Codex…";
                var progress = new Progress<int>(p => AiStatus.Text = p >= 0 ? $"Скачиваю Codex… {p}%" : "Скачиваю Codex…");
                await CodexBrain.InstallAsync(progress, cts.Token);
            }
            // вход мог сохраниться с прошлого раза (переустановка Codex его не стирает) — тогда браузер не нужен
            if (await CodexBrain.AccountAsync() == null)
            {
                AiStatus.Text = "Войдите в свой аккаунт ChatGPT в открывшемся браузере…";
                await CodexBrain.LoginAsync(cts.Token);
            }
            App.Settings.CodexSignedIn = true;
            App.Settings.AiPreset = AssistantService.ChatGptPreset;
            App.Settings.Save();
        }
        catch (OperationCanceledException)
        {
            _codexLogin = null;
            ShowCodexSignedOut(cts.IsCancellationRequested ? "Вход отменён." : "Вход не завершён за 5 минут — попробуйте ещё раз.");
            return;
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            _codexLogin = null;
            ShowCodexSignedOut("Не получилось: " + ex.Message);
            return;
        }
        finally
        {
            cts.Dispose();
        }
        _codexLogin = null;
        await RefreshCodexAsync();
    }

    private async void CodexReinstall_Click(object sender, RoutedEventArgs e)
    {
        if (_codexLogin != null) return;
        CodexReinstallButton.IsEnabled = false;
        CodexLoginButton.IsEnabled = false;
        try
        {
            var progress = new Progress<int>(p => AiStatus.Text = p >= 0 ? $"Скачиваю Codex… {p}%" : "Скачиваю Codex…");
            await CodexBrain.InstallAsync(progress, CancellationToken.None);
            AiStatus.Text = "Codex переустановлен.";
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            AiStatus.Text = "Не получилось: " + ex.Message;
            return;
        }
        finally
        {
            CodexReinstallButton.IsEnabled = true;
            CodexLoginButton.IsEnabled = true;
        }
        await RefreshCodexAsync();
    }

    private void CodexAccess_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.CodexFullAccess = CodexAccessFull.IsChecked == true;
        App.Settings.Save();
        AiStatus.Text = App.Settings.CodexFullAccess
            ? "Полный доступ: кроме инструментов Капсулки, ChatGPT может сам выполнять команды PowerShell."
            : "Только инструменты Капсулки: музыка, радио, слежение, расписание, окна — без команд PowerShell.";
    }

    private async void CodexTest_Click(object sender, RoutedEventArgs e)
    {
        CodexTestButton.IsEnabled = false;
        AiStatus.Text = "Спрашиваю ChatGPT…";
        var clock = Stopwatch.StartNew();
        try
        {
            string answer = await CodexBrain.AskAsync("Скажи одним коротким предложением, что связь установлена.",
                () => "Отвечай по-русски, коротко, без markdown.", null, CancellationToken.None);
            AiStatus.Text = $"Работает, ответ за {clock.Elapsed.TotalSeconds:0.0} с: {answer}";
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            AiStatus.Text = CodexBrain.Explain(ex);
        }
        finally
        {
            CodexTestButton.IsEnabled = true;
        }
    }
}
