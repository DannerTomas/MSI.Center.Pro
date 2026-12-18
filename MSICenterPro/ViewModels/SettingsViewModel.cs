using System.ComponentModel;
using System.Windows.Threading;
using MSICenterPro.Core;
using MSICenterPro.Services;

namespace MSICenterPro.ViewModels;

public class SettingsViewModel : ObservableObject
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly MsiWmiService _wmi = MsiWmiService.Instance;
    private readonly SystemFeaturesService _features = SystemFeaturesService.Instance;

    private bool _suppress;
    private int _appliedSleepMode;
    private int _appliedLidAction;

    private bool _winFnSwapSupported;
    private bool _overDriveSupported;
    private bool _hdrSupported;
    private bool _powerSavingSupported;
    private bool _usbPowerShareSupported;
    private bool _powerOptionsSupported;

    public SettingsViewModel()
    {
        Settings = AppSettings.Instance;
        IsDarkMode = ThemeManager.IsDark;

        Settings.PropertyChanged += OnSettingsChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;

        ResetCommand = new RelayCommand(() => _ = ResetAsync());
        _ = InitializeAsync();
    }

    public AppSettings Settings { get; }

    public bool WinFnSwapSupported
    {
        get => _winFnSwapSupported;
        private set => Set(ref _winFnSwapSupported, value);
    }

    public bool OverDriveSupported
    {
        get => _overDriveSupported;
        private set => Set(ref _overDriveSupported, value);
    }

    public bool HdrSupported
    {
        get => _hdrSupported;
        private set => Set(ref _hdrSupported, value);
    }

    public bool PowerSavingSupported
    {
        get => _powerSavingSupported;
        private set => Set(ref _powerSavingSupported, value);
    }

    public bool UsbPowerShareSupported
    {
        get => _usbPowerShareSupported;
        private set => Set(ref _usbPowerShareSupported, value);
    }

    public bool PowerOptionsSupported
    {
        get => _powerOptionsSupported;
        private set => Set(ref _powerOptionsSupported, value);
    }

    public bool IsDarkMode
    {
        get => ThemeManager.IsDark;
        set
        {
            if (ThemeManager.IsDark == value) return;
            ThemeManager.SetTheme(value);
            OnPropertyChanged();
        }
    }

    public RelayCommand ResetCommand { get; }

    public event Action<string, string>? ToastRequested;

    private void OnThemeChanged(bool dark) => OnPropertyChanged(nameof(IsDarkMode));

    // ---------- initial state from hardware / OS ----------

    private sealed class LoadedState
    {
        public bool? FnWinSwap;
        public (bool Supported, bool Enabled)? OverDrive;
        public (bool Supported, bool Enabled)? UsbPowerShare;
        public (bool Supported, bool Enabled) Hdr;
        public bool BrightnessSupported;
        public bool PowerSavingApplied;
        public SystemFeaturesService.PowerButtonState? PowerActions;
        public bool SavedCrosshair;
        public bool WinKeyEnabled;
    }

    private async Task InitializeAsync()
    {
        bool savedPowerSaving = _features.ReadSavedPowerSaving();
        bool savedCrosshair = _features.ReadSavedCrosshair();
        bool winKeyEnabled = _features.GetWinKeyEnabled();

        LoadedState state = await Task.Run(() =>
        {
            bool brightnessSupported = _features.QueryBrightnessSupported();
            bool powerSavingApplied = brightnessSupported && savedPowerSaving &&
                                      _features.ApplyStartupPowerSaving();
            return new LoadedState
            {
                FnWinSwap = _wmi.ReadFnWinSwap(),
                OverDrive = _wmi.ReadOverDrive(),
                UsbPowerShare = _wmi.ReadUsbPowerShare(),
                Hdr = _features.QueryHdr(),
                BrightnessSupported = brightnessSupported,
                PowerSavingApplied = powerSavingApplied,
                PowerActions = _features.ReadPowerActions(),
                SavedCrosshair = savedCrosshair,
                WinKeyEnabled = winKeyEnabled
            };
        }).ConfigureAwait(false);

        // The keyboard hook and overlay window must be touched on the UI thread.
        await _dispatcher.InvokeAsync(() => ApplyLoadedState(state));
    }

    private void ApplyLoadedState(LoadedState state)
    {
        _suppress = true;
        try
        {
            if (state.FnWinSwap is { } swap)
            {
                WinFnSwapSupported = true;
                Settings.WinFnSwap = swap;
            }

            if (state.OverDrive is { } od)
            {
                OverDriveSupported = od.Supported;
                if (od.Supported) Settings.OverDrive = od.Enabled;
            }

            if (state.UsbPowerShare is { } usb)
            {
                UsbPowerShareSupported = usb.Supported;
                if (usb.Supported) Settings.UsbPowerShare = usb.Enabled;
            }

            HdrSupported = state.Hdr.Supported;
            if (state.Hdr.Supported) Settings.Hdr = state.Hdr.Enabled;

            PowerSavingSupported = state.BrightnessSupported;
            Settings.PowerSaving = state.PowerSavingApplied;

            if (state.PowerActions is { } power)
            {
                PowerOptionsSupported = true;
                _appliedSleepMode = power.SleepModeIndex;
                _appliedLidAction = power.LidActionIndex;
                Settings.SleepModeIndex = power.SleepModeIndex;
                Settings.LidActionIndex = power.LidActionIndex;
            }

            Settings.Crosshair = state.SavedCrosshair;
            Settings.WinKey = state.WinKeyEnabled;
        }
        finally
        {
            _suppress = false;
        }

        // Software-only effects are restored on the UI thread after state load.
        _features.SetWinKeyEnabled(state.WinKeyEnabled);
        var crosshair = _features.SetCrosshair(state.SavedCrosshair);
        if (!crosshair.Ok)
        {
            _suppress = true;
            try { Settings.Crosshair = false; } finally { _suppress = false; }
        }
    }

    // ---------- apply on user change ----------

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppress || e.PropertyName is not { } property) return;

        switch (property)
        {
            case nameof(AppSettings.WinKey):
                ApplyWinKey(Settings.WinKey);
                break;

            case nameof(AppSettings.WinFnSwap):
            {
                bool target = Settings.WinFnSwap;
                _ = ApplyAsync(target, !target, v => Settings.WinFnSwap = v,
                    "Win/Fn 按键对调",
                    v => (_wmi.SetFnWinSwap(v), _wmi.LastError),
                    v => v ? "Win 与 Fn 键位置已交换" : "Win 与 Fn 键位置已恢复默认");
                break;
            }

            case nameof(AppSettings.OverDrive):
            {
                bool target = Settings.OverDrive;
                _ = ApplyAsync(target, !target, v => Settings.OverDrive = v,
                    "显示器响应速度",
                    v => (_wmi.SetOverDrive(v), _wmi.LastError),
                    v => v ? "已开启显示器响应速度加速" : "已关闭显示器响应速度加速");
                break;
            }

            case nameof(AppSettings.Crosshair):
                ApplyCrosshair(Settings.Crosshair);
                break;

            case nameof(AppSettings.Hdr):
            {
                bool target = Settings.Hdr;
                _ = ApplyAsync(target, !target, v => Settings.Hdr = v,
                    "HDR",
                    v =>
                    {
                        var r = _features.SetHdr(v);
                        return (r.Ok, r.Error);
                    },
                    v => v ? "HDR 已开启" : "HDR 已关闭");
                break;
            }

            case nameof(AppSettings.PowerSaving):
            {
                bool target = Settings.PowerSaving;
                _ = ApplyAsync(target, !target, v => Settings.PowerSaving = v,
                    "屏幕省电模式",
                    v =>
                    {
                        var r = _features.SetPowerSaving(v);
                        return (r.Ok, r.Error);
                    },
                    v => v ? "已降低屏幕亮度以节省电量" : "已恢复屏幕亮度");
                break;
            }

            case nameof(AppSettings.UsbPowerShare):
            {
                bool target = Settings.UsbPowerShare;
                _ = ApplyAsync(target, !target, v => Settings.UsbPowerShare = v,
                    "USB 电源共享",
                    v => (_wmi.SetUsbPowerShare(v), _wmi.LastError),
                    v => v ? "已开启 USB 关机供电" : "已关闭 USB 关机供电");
                break;
            }

            case nameof(AppSettings.SleepModeIndex):
            {
                int target = Settings.SleepModeIndex;
                int previous = _appliedSleepMode;
                _ = ApplyAsync(target, previous, v => Settings.SleepModeIndex = v,
                    "休眠/睡眠切换",
                    v =>
                    {
                        var r = _features.SetSleepModeIndex(v);
                        return (r.Ok, r.Error);
                    },
                    v =>
                    {
                        _appliedSleepMode = v;
                        return v == 1 ? "电源键触发方式已设为休眠" : "电源键触发方式已设为睡眠";
                    });
                break;
            }

            case nameof(AppSettings.LidActionIndex):
            {
                int target = Settings.LidActionIndex;
                int previous = _appliedLidAction;
                _ = ApplyAsync(target, previous, v => Settings.LidActionIndex = v,
                    "合盖行为",
                    v =>
                    {
                        var r = _features.SetLidAction(v);
                        return (r.Ok, r.Error);
                    },
                    v =>
                    {
                        _appliedLidAction = v;
                        return "合盖行为已更新为「" + v switch
                        {
                            1 => "睡眠",
                            2 => "休眠",
                            3 => "关机",
                            4 => "不采取任何操作",
                            _ => "预设"
                        } + "」";
                    });
                break;
            }
        }
    }

    private async Task ApplyAsync<T>(
        T target, T revertValue, Action<T> set, string errorTitle,
        Func<T, (bool Ok, string? Error)> apply, Func<T, string?>? successMessage = null)
    {
        (bool ok, string? error) = await Task.Run(() => apply(target)).ConfigureAwait(false);

        await _dispatcher.InvokeAsync(() =>
        {
            if (ok)
            {
                string? message = successMessage?.Invoke(target);
                if (!string.IsNullOrWhiteSpace(message))
                    ToastRequested?.Invoke("MSI Center 设置", message);
                return;
            }

            _suppress = true;
            try { set(revertValue); } finally { _suppress = false; }
            ToastRequested?.Invoke(errorTitle + "设置失败", error ?? "未知错误");
        });
    }

    private void ApplyWinKey(bool target)
    {
        // Keyboard hook must be installed on the UI thread.
        var (ok, error) = _features.SetWinKeyEnabled(target);
        if (ok)
        {
            ToastRequested?.Invoke("MSI Center 设置", target ? "已启用 Win 键" : "已禁用 Win 键");
            return;
        }

        _suppress = true;
        try { Settings.WinKey = !target; } finally { _suppress = false; }
        ToastRequested?.Invoke("Win 键设置失败", error ?? "未知错误");
    }

    private void ApplyCrosshair(bool target)
    {
        // Overlay window creation/showing happens on the UI thread.
        var r = _features.SetCrosshair(target);
        if (r.Ok)
        {
            ToastRequested?.Invoke("MSI Center 设置", target ? "屏幕准星已显示" : "屏幕准星已隐藏");
            return;
        }

        _suppress = true;
        try { Settings.Crosshair = !target; } finally { _suppress = false; }
        ToastRequested?.Invoke("屏幕准星设置失败", r.Error ?? "未知错误");
    }

    // ---------- reset ----------

    private async Task ResetAsync()
    {
        _suppress = true;
        try { Settings.ResetToDefaults(); } finally { _suppress = false; }

        var errors = new List<string>();

        // UI-thread effects first
        var winKey = _features.SetWinKeyEnabled(true);
        if (!winKey.Ok) errors.Add("Win 键：" + (winKey.Error ?? "失败"));
        var crosshair = _features.SetCrosshair(false);
        if (!crosshair.Ok) errors.Add("准星：" + (crosshair.Error ?? "失败"));

        var moreErrors = await Task.Run(() =>
        {
            var list = new List<string>();

            if (WinFnSwapSupported && !_wmi.SetFnWinSwap(false))
                list.Add("Win/Fn：" + (_wmi.LastError ?? "失败"));
            if (OverDriveSupported && !_wmi.SetOverDrive(false))
                list.Add("OD：" + (_wmi.LastError ?? "失败"));
            if (UsbPowerShareSupported && !_wmi.SetUsbPowerShare(false))
                list.Add("USB 电源共享：" + (_wmi.LastError ?? "失败"));
            if (HdrSupported)
            {
                var r = _features.SetHdr(false);
                if (!r.Ok) list.Add("HDR：" + (r.Error ?? "失败"));
            }
            if (PowerSavingSupported)
            {
                var r = _features.SetPowerSaving(false);
                if (!r.Ok) list.Add("省电模式：" + (r.Error ?? "失败"));
            }
            if (PowerOptionsSupported)
            {
                var lid = _features.SetLidAction(0);
                if (!lid.Ok) list.Add("合盖行为：" + (lid.Error ?? "失败"));
                var power = _features.SetSleepModeIndex(0);
                if (!power.Ok) list.Add("电源键：" + (power.Error ?? "失败"));
            }
            return list;
        }).ConfigureAwait(false);

        await _dispatcher.InvokeAsync(() =>
        {
            _appliedSleepMode = 0;
            _appliedLidAction = 0;
            errors.AddRange(moreErrors);

            if (errors.Count == 0)
                ToastRequested?.Invoke("MSI Center 设置", "已恢复为默认设置");
            else
                ToastRequested?.Invoke("部分设置未能恢复默认", string.Join("；", errors));
        });
    }

    // ---------- shutdown ----------

    public void Shutdown()
    {
        Settings.PropertyChanged -= OnSettingsChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _features.Shutdown();
    }
}
