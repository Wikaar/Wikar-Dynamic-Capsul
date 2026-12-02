using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace WikarIsland.Services;

public sealed class ChipStats
{
    public string Name { get; init; } = "";
    public double? Load { get; init; }        // %
    public double? Temperature { get; init; } // °C
    public double? ClockMHz { get; init; }
    public double? Power { get; init; }       // Вт
    public double? MemoryUsedGb { get; init; }
    public double? MemoryTotalGb { get; init; }
}

public sealed record TempSensor(string Group, string Name, double Celsius);

public sealed class SystemSnapshot
{
    public ChipStats? Cpu { get; init; }
    public ChipStats? Gpu { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public List<TempSensor> Temperatures { get; init; } = new();
    public bool IsAdmin { get; init; }
    public bool ExternalSensors { get; init; } // температура и частота — от помощника CapsulSensors
}

/// <summary>
/// Показатели ПК через LibreHardwareMonitor. Опрос идёт в фоне и только пока открыта вкладка «Система».
/// Температура процессора доступна лишь с правами администратора и драйвером PawnIO.
/// </summary>
public sealed class SystemMonitorService : IDisposable
{
    private readonly object _lock = new();      // кто держит опрос и таймер — берётся из UI, только на мгновение
    private readonly object _pollLock = new();  // сам опрос: первое открытие датчиков — пара секунд, UI его не ждёт
    private Computer? _computer;
    private Timer? _timer;

    /// <summary>
    /// Показания со стороны (в Доке — помощник CapsulSensors с правами администратора): температура, частота и мощность CPU/GPU,
    /// которых без прав не видно. null — помощника нет, берём своё.
    /// </summary>
    public static Func<(ChipStats? cpu, ChipStats? gpu)?>? External;

    public SystemSnapshot? Current { get; private set; }
    public event Action? Updated;

    public static bool IsAdmin
    {
        get
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    private readonly HashSet<string> _holders = new();

    /// <summary>Опрос идёт, пока он нужен хоть кому-то: вкладкам панели («panel») или игровому режиму («game»).</summary>
    public void Start(string who = "panel")
    {
        lock (_lock)
        {
            _holders.Add(who);
            if (_timer != null) return;
            _timer = new Timer(_ => Poll(), null, 0, 1500);
        }
    }

    public void Stop(string who = "panel")
    {
        lock (_lock)
        {
            _holders.Remove(who);
            if (_holders.Count > 0) return;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Poll()
    {
        if (!Monitor.TryEnter(_pollLock)) return; // прошлый опрос ещё идёт
        try
        {
            if (_computer == null)
            {
                var computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = false, // память берём из Windows (физическую), см. Read
                    IsMotherboardEnabled = true,
                    IsStorageEnabled = true,
                };
                computer.Open(); // первый раз — пара секунд; не открылось — попробуем на следующем такте
                _computer = computer;
            }

            foreach (IHardware hw in _computer.Hardware) UpdateDeep(hw);
            Current = WithExternal(Read(_computer));
            Updated?.Invoke();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        finally
        {
            Monitor.Exit(_pollLock);
        }
    }

    /// <summary>Чего нет у себя (температура CPU без прав администратора) — дополняем показаниями помощника.</summary>
    private static SystemSnapshot WithExternal(SystemSnapshot snap)
    {
        (ChipStats? cpu, ChipStats? gpu)? ext;
        try
        {
            ext = External?.Invoke();
        }
        catch
        {
            ext = null;
        }
        if (ext is not { } e) return snap;
        return new SystemSnapshot
        {
            Cpu = Merge(snap.Cpu, e.cpu),
            Gpu = Merge(snap.Gpu, e.gpu),
            RamUsedGb = snap.RamUsedGb,
            RamTotalGb = snap.RamTotalGb,
            Temperatures = snap.Temperatures.Count > 0 || e.cpu?.Temperature is not { } t
                ? snap.Temperatures
                : new List<TempSensor> { new(e.cpu!.Name, "CPU", t) },
            IsAdmin = snap.IsAdmin,
            ExternalSensors = true,
        };
    }

    private static ChipStats? Merge(ChipStats? own, ChipStats? ext)
    {
        if (ext == null) return own;
        if (own == null) return ext;
        return new ChipStats
        {
            Name = own.Name.Length > 0 ? own.Name : ext.Name,
            Load = own.Load ?? ext.Load,
            Temperature = own.Temperature ?? ext.Temperature,
            ClockMHz = own.ClockMHz ?? ext.ClockMHz,
            Power = own.Power ?? ext.Power,
            MemoryUsedGb = own.MemoryUsedGb ?? ext.MemoryUsedGb,
            MemoryTotalGb = own.MemoryTotalGb ?? ext.MemoryTotalGb,
        };
    }

    private static void UpdateDeep(IHardware hw)
    {
        hw.Update();
        foreach (IHardware sub in hw.SubHardware) UpdateDeep(sub);
    }

    private static IEnumerable<ISensor> AllSensors(IHardware hw) =>
        hw.Sensors.Concat(hw.SubHardware.SelectMany(AllSensors));

    private static double? Value(IEnumerable<ISensor> sensors, SensorType type, params string[] names)
    {
        foreach (string name in names)
        {
            ISensor? s = sensors.FirstOrDefault(x => x.SensorType == type && x.Value.HasValue
                                                     && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (s != null) return s.Value;
        }
        return null;
    }

    private static SystemSnapshot Read(Computer computer)
    {
        var temps = new List<TempSensor>();
        ChipStats? cpu = null, gpu = null;
        double ramUsed = 0, ramTotal = 0;

        foreach (IHardware hw in computer.Hardware)
        {
            List<ISensor> sensors = AllSensors(hw).ToList();

            foreach (ISensor t in sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 150))
            {
                // у дисков и процессоров датчиков много — оставляем понятные
                if (hw.HardwareType is HardwareType.Cpu && t.Name.StartsWith("Core #", StringComparison.Ordinal) && t.Name.Contains("Distance")) continue;
                temps.Add(new TempSensor(hw.Name, t.Name, t.Value!.Value));
            }

            switch (hw.HardwareType)
            {
                case HardwareType.Cpu when cpu == null:
                {
                    double? temp = Value(sensors, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core (Tdie)", "Core (Tctl)", "Core Average", "Core Max");
                    temp ??= sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value > 0).Select(s => (double?)s.Value).Max();
                    List<double> clocks = sensors
                        .Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("Core", StringComparison.Ordinal) && s.Value > 0)
                        .Select(s => (double)s.Value!.Value).ToList();
                    cpu = new ChipStats
                    {
                        Name = hw.Name,
                        Load = Value(sensors, SensorType.Load, "CPU Total"),
                        Temperature = temp,
                        ClockMHz = clocks.Count > 0 ? clocks.Max() : null,
                        Power = Value(sensors, SensorType.Power, "Package", "CPU Package"),
                    };
                    break;
                }

                case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel
                    when gpu == null || (gpu.Name.Contains("Intel") && hw.HardwareType != HardwareType.GpuIntel):
                {
                    double? usedMb = Value(sensors, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used");
                    double? totalMb = Value(sensors, SensorType.SmallData, "GPU Memory Total");
                    gpu = new ChipStats
                    {
                        Name = hw.Name,
                        Load = Value(sensors, SensorType.Load, "GPU Core", "D3D 3D"),
                        Temperature = Value(sensors, SensorType.Temperature, "GPU Core", "GPU Hot Spot"),
                        ClockMHz = Value(sensors, SensorType.Clock, "GPU Core"),
                        Power = Value(sensors, SensorType.Power, "GPU Package", "GPU Power", "GPU Core"),
                        MemoryUsedGb = usedMb / 1024,
                        MemoryTotalGb = totalMb / 1024,
                    };
                    break;
                }

            }
        }

        // память — только физическая, из Windows: у LibreHardwareMonitor есть ещё «Virtual Memory»
        // (ОЗУ + файл подкачки), из-за неё при 32 ГБ выходило 42
        (long freeBytes, long totalBytes) = ProcessCleanup.Ram();
        if (totalBytes > 0)
        {
            ramTotal = totalBytes / 1073741824.0;
            ramUsed = (totalBytes - freeBytes) / 1073741824.0;
        }

        return new SystemSnapshot
        {
            Cpu = cpu,
            Gpu = gpu,
            RamUsedGb = ramUsed,
            RamTotalGb = ramTotal,
            Temperatures = temps,
            IsAdmin = IsAdmin,
        };
    }

    /// <summary>Перезапустить остров с правами администратора (Windows спросит разрешение).</summary>
    public static bool RestartAsAdmin()
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return false;
            // новый экземпляр дождётся, пока этот закроется (иначе его остановит защита от двойного запуска)
            Process.Start(new ProcessStartInfo(exe, $"--wait-for {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch
        {
            return false; // отказались в окне UAC
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_pollLock)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
        }
    }
}
