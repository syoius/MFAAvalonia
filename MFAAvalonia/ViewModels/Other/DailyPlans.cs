using Avalonia.Threading;
using MaaFramework.Binding;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Result = MFAAvalonia.Helper.ValueType.MFATask.MFATaskStatus;

namespace MFAAvalonia.ViewModels.Other;

internal sealed class PlanSettings
{
    public string Instance { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Follow { get; set; }
    public int Minutes { get; set; }
    public string Schedule { get; set; } = "0||";
    public string Before { get; set; } = "StartupSoftwareAndScript";
    public string After { get; set; } = "CloseEmulator";
}

public sealed class DailyPlan : ViewModelBase
{
    private readonly DailyPlans _owner;
    internal readonly PlanSettings Data;
    private TimerScheduleConfig _schedule;

    internal DailyPlan(DailyPlans owner, PlanSettings data, bool second)
    {
        _owner = owner;
        Data = data;
        Second = second;
        _schedule = new TimerScheduleConfig(data.Schedule);
    }

    public bool Second { get; }
    public string Title => Second ? "定时任务 2" : "定时任务 1";
    public string Heading
    {
        get
        {
            var tab = Target;
            if (tab == null) return $"{Title}  ·  未关联实例";
            var heading = $"{Title}  ·  {tab.Name}";
            if (tab.Processor.InstanceConfiguration.TryGetValue(ConfigurationKeys.AdbDevice, out AdbDeviceInfo saved,
                new UniversalEnumConverter<AdbInputMethods>(), new UniversalEnumConverter<AdbScreencapMethods>()))
            {
                var index = DeviceDisplayConverter.GetFirstEmulatorIndex(saved.Config);
                if (index >= 0) return $"{heading}  ·  MuMu #{index}";
            }
            return heading;
        }
    }
    public ObservableCollection<InstanceTabViewModel> Targets => Instances.InstanceTabBarViewModel.Tabs;
    public InstanceTabViewModel? Target
    {
        get => Targets.FirstOrDefault(t => t.InstanceId == Data.Instance && !t.Processor.IsClosed);
        set
        {
            if (value == null || value.InstanceId == Data.Instance) return;
            Data.Instance = value.InstanceId;
            Changed();
        }
    }

    public bool Enabled
    {
        get => Data.Enabled;
        set { if (value != Data.Enabled) { Data.Enabled = value; Changed(); } }
    }

    public int Mode
    {
        get => Second && Data.Follow ? 1 : 0;
        set
        {
            if (!Second || value is not (0 or 1) || value == Mode) return;
            Data.Follow = value == 1;
            Changed();
        }
    }

    public bool Timed => Mode == 0;
    public TimeSpan Time
    {
        get => TimeSpan.FromMinutes(Data.Minutes);
        set
        {
            if (value.TotalMinutes is < 0 or >= 1440 || value == Time) return;
            Data.Minutes = (int)value.TotalMinutes;
            Changed();
        }
    }

    public TimerScheduleConfig Schedule
    {
        get => _schedule;
        set
        {
            if (value == null || value.Serialize() == Data.Schedule) return;
            _schedule = value;
            Data.Schedule = value.Serialize();
            Changed();
        }
    }

    public LocalizationViewModel[] BeforeOptions { get; } =
        [new("StartupSoftwareAndScript"), new("StartupSoftware"), new("StartupScriptOnly"), new("None")];
    public LocalizationViewModel[] AfterOptions { get; } = Instances.StartSettingsUserControlModel.AfterTaskList.ToArray();
    public string Before
    {
        get => Data.Before;
        set
        {
            if (value == Before || !BeforeOptions.Any(o => o.ResourceKey == value)) return;
            Data.Before = value;
            Changed();
        }
    }
    public string After
    {
        get => Data.After;
        set
        {
            if (value == After || !AfterOptions.Any(o => o.ResourceKey == value)) return;
            Data.After = value;
            Changed();
        }
    }

    public bool Ready => Enabled && Target != null && (Timed
        ? TimerModel.GetNextOccurrence(DateTime.Now, Schedule, Time).HasValue
        : _owner.Slots[0].Ready && _owner.Slots[0].Before != "StartupSoftware"
          && _owner.Slots[0].After is "None" or "CloseEmulator");

    public string Hint => Target == null ? "请关联有效实例，任务已暂停。"
        : !Timed && !Ready ? "请启用任务 1，设置执行脚本，结束后选择关闭模拟器或无。"
        : !Ready ? "请选择有效的执行日期。"
        : !Timed ? "跟随任务 1 的重复周期，结束动作完成后自动接续。"
        : "";
    public bool ShowHint => Hint.Length > 0;
    internal int Revision { get; private set; }

    private void Changed()
    {
        Revision++;
        _owner.Save();
    }

    internal void Refresh()
    {
        OnPropertyChanged(string.Empty);
    }
}

public sealed class DailyPlans : ViewModelBase
{
    private const string Key = "MaaYuan.DailyPlans";
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly Queue<(DailyPlan Plan, int Revision)> _pending = new();
    private readonly HashSet<string> _running = new();
    private readonly DateTime[] _last = new DateTime[2];
    private bool _serial = true;
    private string _status = "";
    public static DailyPlans Current { get; } = new();
    public DailyPlan[] Slots { get; private set; } = [];
    public bool CanChangeOrder => Slots.Length == 2 && (!Slots[1].Enabled || Slots[1].Timed);
    public bool Sequential
    {
        get => !CanChangeOrder || _serial;
        set
        {
            if (!CanChangeOrder || _serial == value) return;
            _serial = value;
            Save();
        }
    }
    public string OrderHint => !CanChangeOrder ? "任务 2 跟随任务 1，自动按顺序执行。"
        : Sequential ? "到点时若另一条任务仍在运行，等待其完成后再执行。同一时间优先任务 1。"
        : "不同实例可同时执行，同一实例始终排队。";
    public string Status
    {
        get => _status;
        private set { SetProperty(ref _status, value); OnPropertyChanged(nameof(HasStatus)); }
    }
    public bool HasStatus => Status.Length > 0;

    private sealed class SavedPlans
    {
        public bool Serial { get; set; } = true;
        public PlanSettings[] Slots { get; set; } = [];
    }

    public void Start()
    {
        if (_timer.IsEnabled) return;
        var tabs = Instances.InstanceTabBarViewModel.Tabs;
        if (tabs.Count == 0) return;
        var raw = GlobalConfiguration.GetValue(Key);
        SavedPlans settings;
        try
        {
            settings = raw.Length == 0 ? Import(tabs) : JsonConvert.DeserializeObject<SavedPlans>(raw)!;
            if (settings?.Slots?.Length != 2 || settings.Slots.Any(x => x == null || x.Minutes is < 0 or >= 1440))
                throw new InvalidDataException("定时计划无效");
        }
        catch (Exception error)
        {
            LoggerHelper.Error(error);
            settings = new SavedPlans { Slots = [new(), new() { Follow = true }] };
            Status = "定时设置读取失败，已暂停两条任务。请重新设置。";
        }
        _serial = settings.Serial;
        Slots = [new(this, settings.Slots[0], false), new(this, settings.Slots[1], true)];
        tabs.CollectionChanged += (_, _) => Refresh();
        _timer.Tick += (_, _) => Tick(DateTime.Now);
        _timer.Start();
        Refresh();
        Tick(DateTime.Now);
    }

    private static SavedPlans Import(ObservableCollection<InstanceTabViewModel> tabs)
    {
        var active = tabs.SelectMany(t => t.TaskQueueViewModel.TimerModel.Timers
            .Where(timer => timer.IsOn).Select(timer => (Tab: t, Timer: timer)))
            .OrderBy(pair => pair.Timer.TimerId).ToList();
        var settings = new SavedPlans { Slots = new PlanSettings[2] };
        for (int i = 0; i < 2; i++)
        {
            var (tab, timer) = active.ElementAtOrDefault(i);
            tab ??= tabs[Math.Min(i, tabs.Count - 1)];
            var config = tab.Processor.InstanceConfiguration;
            if (timer == null && i == 1)
                tab = tabs.FirstOrDefault(t => t.InstanceId != settings.Slots[0].Instance) ?? tab;
            var plan = new PlanSettings
            {
                Instance = tab.InstanceId,
                Enabled = timer != null,
                Minutes = timer == null ? (8 + i) * 60 : (int)timer.Time.TotalMinutes,
                Schedule = timer?.ScheduleConfig.Serialize() ?? "0||",
                Follow = i == 1 && timer == null
            };
            if (timer != null)
            {
                plan.Before = config.GetValue(ConfigurationKeys.BeforeTask, "StartupSoftwareAndScript");
                plan.After = config.GetValue(ConfigurationKeys.AfterTask, "None");
            }
            settings.Slots[i] = plan;
        }
        return settings;
    }

    internal void Save()
    {
        if (Slots.Length != 2) return;
        var data = new SavedPlans { Serial = _serial, Slots = Slots.Select(s => s.Data).ToArray() };
        GlobalConfiguration.SetValue(Key, JsonConvert.SerializeObject(data));
        Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        foreach (var slot in Slots) slot.Refresh();
    }

    private void Tick(DateTime now)
    {
        var minute = now.Date.AddHours(now.Hour).AddMinutes(now.Minute);
        for (int i = 0; i < Slots.Length; i++)
        {
            var plan = Slots[i];
            if (!plan.Timed || !plan.Ready || plan.Time != minute.TimeOfDay
                || !plan.Schedule.ShouldTrigger(now) || _last[i] == minute) continue;
            _last[i] = minute;
            _pending.Enqueue((plan, plan.Revision));
        }
        Dispatch();
    }

    private void Dispatch()
    {
        while (_pending.TryPeek(out var entry))
        {
            var plan = entry.Plan;
            if (!plan.Ready || plan.Revision != entry.Revision)
            {
                _pending.Dequeue();
                continue;
            }
            var tab = plan.Target!;
            if ((_running.Count > 0 && Sequential) || _running.Contains(tab.InstanceId)
                || tab.TaskQueueViewModel.IsRunning)
            {
                Status = $"{plan.Heading} 正在等待上一条任务结束";
                return;
            }
            _pending.Dequeue();
            _running.Add(tab.InstanceId);
            _ = Run(plan, tab);
        }
    }

    private async Task Run(DailyPlan plan, InstanceTabViewModel tab)
    {
        var next = Slots[1];
        var follow = !plan.Second && next.Ready && !next.Timed;
        var revision = next.Revision;
        var firstRevision = plan.Revision;
        var before = plan.Before;
        var after = plan.After;
        var vm = tab.TaskQueueViewModel;
        var processor = tab.Processor;
        var completion = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Status = $"{plan.Heading} 正在执行";
            vm.TryReadAdbDeviceFromConfig(false, false, allowAutoDetect: false);
            var boundDevice = processor.Config.AdbDevice.Config;
            if (!processor.StartConfiguredMuMu(before, completion))
                throw new InvalidOperationException("请检查该实例的 MuMu 路径、设备和连接状态。");
            if (before == "StartupSoftware")
            {
                Status = $"{plan.Heading} 已启动模拟器";
                return;
            }
            Result result;
            try
            {
                result = await completion.Task.WaitAsync(TimeSpan.FromHours(2));
            }
            catch (TimeoutException)
            {
                processor.TimeoutPlan(completion);
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
                result = Result.FAILED;
            }
            if (result == Result.STOPPED || processor.IsClosed)
            {
                _pending.Clear();
                Status = "已停止本次执行，后续排队任务已取消。";
                return;
            }
            if (after == "CloseEmulator")
            {
                Status = $"正在关闭 {tab.Name} 的模拟器";
                if (vm.IsRunning || processor.Config.AdbDevice.Config != boundDevice || !await CloseAndVerify(boundDevice))
                    throw new InvalidOperationException("无法确认模拟器已关闭，已暂停后续任务。");
            }
            else if (result == Result.SUCCEEDED)
                processor.HandleAfterTaskOperation(after);

            Status = plan.Heading + (result == Result.SUCCEEDED ? " 已完成" : " 执行失败");
            if (follow && revision == next.Revision && firstRevision == plan.Revision && next.Ready)
                _pending.Enqueue((next, revision));
        }
        catch (Exception error)
        {
            _pending.Clear();
            LoggerHelper.Error(error);
            Status = $"{plan.Heading} 已暂停。{error.Message}";
            ToastHelper.Info(Status);
        }
        finally
        {
            _running.Remove(tab.InstanceId);
            Dispatch();
        }
    }

    private static async Task<bool> CloseAndVerify(string boundDevice)
    {
        var mumu = JObject.Parse(boundDevice)["extras"]?["mumu"];
        if (mumu?["index"]?.Type != JTokenType.Integer || (int)mumu["index"] < 0
            || (string?)mumu["path"] is not string root || !Path.IsPathFullyQualified(root)) return false;
        var manager = Path.Combine(root, "nx_main", "MuMuManager.exe");
        var index = (int)mumu["index"];
        if (!File.Exists(manager)) return false;
        async Task<string> Query(string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(manager, arguments)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })
                ?? throw new IOException("无法运行 MuMuManager");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException("MuMuManager 返回错误。");
            return await output;
        }
        await Query($"api -v {index} shutdown_player");
        for (int i = 0; i < 15; i++)
        {
            await Task.Delay(1000);
            var info = JObject.Parse(await Query($"info -v {index}"));
            if ((string?)info["index"] != index.ToString() || (int?)info["error_code"] != 0) return false;
            if ((bool?)info["is_process_started"] == false && (bool?)info["is_android_started"] == false)
                return true;
        }
        return false;
    }
}

