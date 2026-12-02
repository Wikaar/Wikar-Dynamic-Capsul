using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WikarIsland.Services;

namespace WikarIsland.Views;

/// <summary>Настройки: за чем Капсулка следит и какие задания выполняет по расписанию (добавляются голосом).</summary>
public partial class PanelWindow
{
    private bool _autoTasksHooked;

    private void LoadAutoTasks()
    {
        if (!_autoTasksHooked)
        {
            _autoTasksHooked = true;
            AutoTasks.Changed += () => Dispatcher.BeginInvoke(LoadAutoTasks);
        }
        AutoTasksList.Children.Clear();
        foreach (WatchItem w in AutoTasks.Watches)
            AddAutoTaskRow(w.Id, Cap(AutoTasks.Describe(w)));
        foreach (ScheduleItem t in AutoTasks.Schedule)
            AddAutoTaskRow(t.Id, Cap(AutoTasks.Describe(t)));
        if (AutoTasksList.Children.Count == 0)
            AutoTasksList.Children.Add(new TextBlock { Text = "Пока ничего.", Style = (Style)FindResource("SetHint") });
    }

    private static string Cap(string s) => s.Length > 0 ? char.ToUpper(s[0]) + s[1..] : s;

    private void AddAutoTaskRow(string id, string text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var remove = new Button { Content = "✕", Style = (Style)FindResource("SetButton"), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Убрать" };
        remove.Click += (_, _) => AutoTasks.RemoveById(id);
        DockPanel.SetDock(remove, Dock.Right);
        row.Children.Add(remove);
        row.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
            Foreground = TryFindResource("TextMain") as Brush ?? Brushes.White,
        });
        AutoTasksList.Children.Add(row);
    }
}
