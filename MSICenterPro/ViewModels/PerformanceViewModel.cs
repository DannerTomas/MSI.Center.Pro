using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using MSICenterPro.Core;
using MSICenterPro.Services;

namespace MSICenterPro.ViewModels;

public class PerformanceViewModel : ObservableObject
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly MsiWmiService _wmi = MsiWmiService.Instance;
    private ScenarioItem _selected;
    private bool _firstLoad = true;
    private bool _coolerBoost;
    private bool _coolerBoostSyncing;
    private bool? _gpuDiscrete;
    private bool? _gpuSupported;
    private bool _gpuPending;
    private bool _gpuBusy;
    private string _gpuStatusText = "正在检测...";

    public PerformanceViewModel()
    {
        Scenarios = new[]
        {
            new ScenarioItem { Key = "Game", Title = "狂暴模式", Subtitle = "释放全部性能", Icon = PackIconKind.GamepadVariant },
            new ScenarioItem { Key = "Balance", Title = "均衡模式", Subtitle = "性能与功耗平衡", Icon = PackIconKind.ScaleBalance },
            new ScenarioItem { Key = "Silent", Title = "静音模式", Subtitle = "更低噪音与功耗", Icon = PackIconKind.Leaf }
        };

        _selected = Scenarios[1];
        _selected.IsSelected = true;

        SelectScenarioCommand = new RelayCommand(p =>
        {
            if (p is ScenarioItem item) Select(item);
        });

        // reflect the real EC state on startup
        _ = Task.Run(() =>
        {
            var kind = _wmi.ReadCurrentScenario();
            bool? boost = _wmi.ReadCoolerBoost();
            bool? gpuDiscrete = _wmi.ReadGpuDiscrete();
            bool? gpuSupported = _wmi.ReadGpuSwitchSupported();
            _dispatcher.BeginInvoke(() =>
            {
                if (kind is { } k) ApplySelected(k);
                if (boost is { } b) SetCoolerBoostSilently(b);
                ApplyGpuState(gpuDiscrete, gpuSupported);
            });
        });
    }

    public ScenarioItem[] Scenarios { get; }

    public ScenarioItem Selected
    {
        get => _selected;
        private set => Set(ref _selected, value);
    }

    public RelayCommand SelectScenarioCommand { get; }

    // ---------- cooler boost ----------

    /// <summary>Cooler Boost switch, driven by the real EC state (EC 0x98 bit7).</summary>
    public bool CoolerBoost
    {
        get => _coolerBoost;
        set
        {
            if (!Set(ref _coolerBoost, value)) return;
            if (_coolerBoostSyncing) return;
            ApplyCoolerBoost(value);
        }
    }

    private void SetCoolerBoostSilently(bool value)
    {
        _coolerBoostSyncing = true;
        CoolerBoost = value;
        _coolerBoostSyncing = false;
    }

    private void ApplyCoolerBoost(bool target)
    {
        _ = Task.Run(() =>
        {
            bool writeOk = _wmi.SetCoolerBoost(target);
            string err = _wmi.LastError ?? "未知错误";
            bool? actual = writeOk ? _wmi.ReadCoolerBoost() : null;

            _dispatcher.BeginInvoke(() =>
            {
                if (writeOk && actual is { } a)
                {
                    SetCoolerBoostSilently(a);
                    ToastRequested?.Invoke("酷寒散热",
                        a == target
                            ? (target ? "已开启，风扇将全速运转" : "已关闭，风扇恢复自动策略")
                            : $"EC 回报状态为{(a ? "开启" : "关闭")}，与目标不一致");
                }
                else if (writeOk)
                {
                    SetCoolerBoostSilently(target);
                    ToastRequested?.Invoke("酷寒散热",
                        (target ? "已开启" : "已关闭") + $"（EC 状态回读失败：{err}）");
                }
                else
                {
                    SetCoolerBoostSilently(!target);
                    ToastRequested?.Invoke("酷寒散热切换失败", $"无法写入 EC：{err}");
                }
            });
        });
    }

    // ---------- GPU mode switch ----------

    /// <summary>Direct-select chip: 混合输出 (MSHybrid).</summary>
    public bool GpuHybridSelected
    {
        get => _gpuDiscrete == false;
        set { if (value) SelectGpuMode(discrete: false); }
    }

    /// <summary>Direct-select chip: 独显直连 (Discrete/MUX).</summary>
    public bool GpuDiscreteSelected
    {
        get => _gpuDiscrete == true;
        set { if (value) SelectGpuMode(discrete: true); }
    }

    public bool GpuSwitchEnabled => _gpuSupported == true && !_gpuBusy;

    public string GpuStatusText
    {
        get => _gpuStatusText;
        private set => Set(ref _gpuStatusText, value);
    }

    private void SelectGpuMode(bool discrete)
    {
        if (_gpuBusy || _gpuSupported != true) return;
        if ((_gpuDiscrete == true) == discrete) return;
        _ = ConfirmAndSwitchAsync(discrete);
    }

    private async Task ConfirmAndSwitchAsync(bool discrete)
    {
        if (_gpuBusy) return;
        _gpuBusy = true;
        NotifyGpuChanged();
        try
        {
            if (ConfirmGpuSwitch is { } confirm)
            {
                bool ok = await confirm(
                    "切换显卡模式",
                    $"确认切换到「{(discrete ? "独显直连" : "混合输出")}」？该切换需要重启系统后才能生效。");
                if (!ok) return;
            }

            _gpuDiscrete = discrete;
            _gpuPending = false;
            NotifyGpuChanged();

            bool written = await Task.Run(() => _wmi.RequestGpuModeToggle());
            if (written)
            {
                _gpuPending = true;
                UpdateGpuStatus();
            }
            else
            {
                _gpuDiscrete = !discrete;
                GpuStatusText = $"切换请求失败：{_wmi.LastError ?? "未知错误"}";
            }
        }
        finally
        {
            _gpuBusy = false;
            NotifyGpuChanged();
        }
    }

    /// <summary>Set by the shell: asks the user to confirm a GPU mode switch.</summary>
    public Func<string, string, Task<bool>>? ConfirmGpuSwitch { get; set; }

    private void ApplyGpuState(bool? discrete, bool? supported)
    {
        _gpuSupported = supported;
        if (discrete is { } d)
            _gpuDiscrete = d;
        NotifyGpuChanged();
        UpdateGpuStatus();
    }

    private void UpdateGpuStatus()
    {
        if (_gpuSupported is not true)
        {
            GpuStatusText = _gpuSupported == false
                ? "当前机型不支持显卡模式切换"
                : "无法确认显卡模式支持状态";
            return;
        }
        if (_gpuDiscrete is not { } d)
        {
            GpuStatusText = "无法读取显卡模式（EC 无响应）";
            return;
        }
        string mode = d ? "独显直连" : "混合输出";
        GpuStatusText = _gpuPending
            ? $"{mode} · 已请求切换，重启后生效"
            : $"当前：{mode}";
    }

    private void NotifyGpuChanged()
    {
        OnPropertyChanged(nameof(GpuHybridSelected));
        OnPropertyChanged(nameof(GpuDiscreteSelected));
        OnPropertyChanged(nameof(GpuSwitchEnabled));
    }

    // ---------- scenario selection ----------

    private void Select(ScenarioItem item)
    {
        if (ReferenceEquals(item, Selected) && !_firstLoad) return;
        _firstLoad = false;

        var previous = Selected;
        previous.IsSelected = false;
        item.IsSelected = true;
        Selected = item;

        ScenarioKind? kind = item.Key switch
        {
            "Game" => ScenarioKind.Game,
            "Balance" => ScenarioKind.Balance,
            "Silent" => ScenarioKind.Silent,
            _ => null
        };
        if (kind is not { } k) return;

        _ = Task.Run(() =>
        {
            bool ok = _wmi.ApplyScenario(k);
            if (ok) return; // no toast on success - the card state is the feedback

            string err = _wmi.LastError ?? "未知错误";
            _dispatcher.BeginInvoke(() =>
            {
                // revert the optimistic switch and report the real reason
                if (ReferenceEquals(Selected, item))
                {
                    item.IsSelected = false;
                    previous.IsSelected = true;
                    Selected = previous;
                }
                ToastRequested?.Invoke("性能模式切换失败", $"无法写入 EC：{err}");
            });
        });
    }

    /// <summary>Selects the card matching the real EC state without triggering a write.</summary>
    private void ApplySelected(ScenarioKind kind)
    {
        ScenarioItem item = kind switch
        {
            ScenarioKind.Game => Scenarios[0],
            ScenarioKind.Silent => Scenarios[2],
            _ => Scenarios[1]
        };
        if (ReferenceEquals(item, Selected)) return;
        _firstLoad = false;
        Selected.IsSelected = false;
        item.IsSelected = true;
        Selected = item;
    }

    public event Action<string, string>? ToastRequested;
}
