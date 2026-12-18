using System.Management;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using MSICenterPro.Views;

namespace MSICenterPro.Services;

/// <summary>
/// OS-level General Settings features that do not live in the EC:
/// Win-key blocking, the crosshair overlay, Windows HDR, screen power saving
/// (brightness) and power/lid button actions. EC-backed switches are in
/// <see cref="MsiWmiService"/>.
/// </summary>
public sealed class SystemFeaturesService
{
    public static SystemFeaturesService Instance { get; } = new();

    private const string AppRegistryKey = @"Software\MSICenterPro";
    private const string ExplorerPolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    private readonly MsiWmiService _wmi = MsiWmiService.Instance;

    private CrosshairWindow? _crosshair;
    private int _brightnessBaseline = -1;
    private bool _powerSavingActive;

    private IntPtr _keyboardHook;
    private LowLevelKeyboardProc? _hookProc;
    private bool _winKeyBlocked;

    private SystemFeaturesService() { }

    // ---------- Win key block (low-level hook + policy registry) ----------

    /// <summary>Win key enabled state persisted by this app (falling back to NoWinKeys).</summary>
    public bool GetWinKeyEnabled()
    {
        if (ReadAppDword("WinKeyEnabled") is int saved) return saved != 0;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ExplorerPolicyKey);
            return key?.GetValue("NoWinKeys") is not int v || v == 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Enables/disables the Windows key. Must be called on the UI thread:
    /// disabling installs a WH_KEYBOARD_LL hook, which needs a message loop on
    /// the thread that installs it. The setting is persisted in our own HKCU key;
    /// the NoWinKeys policy is a best-effort system-wide fallback when writable.
    /// </summary>
    public (bool Ok, string? Error) SetWinKeyEnabled(bool enabled)
    {
        if (enabled)
        {
            RemoveKeyboardHook();
            _winKeyBlocked = false;
        }
        else
        {
            if (!InstallKeyboardHook(out string? error))
                return (false, error ?? "无法安装键盘钩子");
            _winKeyBlocked = true;
        }

        WriteAppBool("WinKeyEnabled", enabled);

        // Writing the policy key can be denied by policy ACLs on some systems;
        // the keyboard hook still provides immediate enforcement while running.
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ExplorerPolicyKey);
            key?.SetValue("NoWinKeys", enabled ? 0 : 1, RegistryValueKind.DWord);
        }
        catch
        {
            // best effort
        }

        return (true, null);
    }

    private bool InstallKeyboardHook(out string? error)
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            error = null;
            return true;
        }

        _hookProc ??= KeyboardHookCallback;
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _hookProc, GetModuleHandle(null), 0);
        if (_keyboardHook == IntPtr.Zero)
        {
            error = $"无法安装键盘钩子（错误 {Marshal.GetLastWin32Error()}）";
            return false;
        }

        error = null;
        return true;
    }

    private void RemoveKeyboardHook()
    {
        if (_keyboardHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_keyboardHook);
        _keyboardHook = IntPtr.Zero;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _winKeyBlocked)
        {
            int msg = wParam.ToInt32();
            if (msg is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
            {
                var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                if (info.vkCode is VkLWin or VkRWin) return (IntPtr)1;
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    // ---------- crosshair overlay ----------

    public bool ReadSavedCrosshair() => ReadAppBool("Crosshair");

    /// <summary>Shows/hides the click-through crosshair centered on the primary screen.</summary>
    public (bool Ok, string? Error) SetCrosshair(bool on)
    {
        if (on)
        {
            try
            {
                _crosshair ??= new CrosshairWindow();
                if (!_crosshair.IsVisible) _crosshair.Show();
            }
            catch (Exception ex)
            {
                return (false, "无法显示屏幕准星：" + ex.Message);
            }
        }
        else
        {
            try { _crosshair?.Hide(); } catch { /* window already gone */ }
        }

        WriteAppBool("Crosshair", on);
        return (true, null);
    }

    // ---------- HDR ----------

    /// <summary>Windows HDR state for the primary display, gated by the MSI EC flag.</summary>
    public (bool Supported, bool Enabled) QueryHdr()
    {
        if (!TryQueryHdrWindows(out bool supported, out bool enabled))
            return (false, false);
        if (!supported) return (false, false);

        bool? ecSupport = _wmi.ReadHdrSupport();
        if (ecSupport == false) return (false, enabled);
        return (true, enabled);
    }

    public (bool Ok, string? Error) SetHdr(bool on)
    {
        var state = QueryHdr();
        if (!state.Supported)
            return (false, "当前显示器或系统不支持 HDR");

        if (!TrySetHdrWindows(on, out int rc))
            return (false, $"系统 HDR 切换失败（错误码 {rc}）");

        // MSI firmware exposes the panel HDR pin at EC 0xD0 bit2; keep it in
        // sync with Windows HDR when the firmware reports HDR support.
        bool? ecSupport = _wmi.ReadHdrSupport();
        if (ecSupport == true && !_wmi.SetHdrPin(on))
        {
            TrySetHdrWindows(!on, out _);
            return (false, "写入 EC 0xD0 HDR 引脚失败：" + (_wmi.LastError ?? "未知错误"));
        }

        return (true, null);
    }

    // ---------- screen power saving (brightness) ----------

    public bool QueryBrightnessSupported()
    {
        if (QueryBrightness() is null) return false;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo) { return true; }
            }
        }
        catch
        {
            // unsupported panel / WMI provider
        }
        return false;
    }

    public bool ReadSavedPowerSaving() => ReadAppBool("PowerSaving");

    /// <summary>Applies the persisted power-saving state on app start.</summary>
    public bool ApplyStartupPowerSaving()
    {
        if (!ReadSavedPowerSaving()) return false;
        if (!QueryBrightnessSupported()) return false;

        int current = QueryBrightness() ?? 50;
        int baseline = ReadAppDword("BrightnessBaseline") ?? current;
        _brightnessBaseline = baseline;
        if (!TrySetBrightness(DimTarget(baseline)))
        {
            _brightnessBaseline = -1;
            return false;
        }
        _powerSavingActive = true;
        return true;
    }

    public (bool Ok, string? Error) SetPowerSaving(bool on)
    {
        if (!QueryBrightnessSupported())
            return (false, "当前屏幕不支持亮度调节");

        if (on)
        {
            if (_brightnessBaseline < 0)
            {
                int current = QueryBrightness() ?? 50;
                _brightnessBaseline = ReadAppDword("BrightnessBaseline") is int saved && saved > 0
                    ? saved
                    : current;
            }

            if (!TrySetBrightness(DimTarget(_brightnessBaseline)))
                return (false, "调整屏幕亮度失败");

            _powerSavingActive = true;
            WriteAppBool("PowerSaving", true);
            WriteAppDword("BrightnessBaseline", _brightnessBaseline);
            return (true, null);
        }

        if (_brightnessBaseline >= 0 && !TrySetBrightness(_brightnessBaseline))
            return (false, "恢复屏幕亮度失败");

        _powerSavingActive = false;
        WriteAppBool("PowerSaving", false);
        return (true, null);
    }

    private static int DimTarget(int baseline)
    {
        int dim = baseline * 40 / 100;
        return Math.Min(baseline, Math.Max(10, dim));
    }

    private static int? QueryBrightness()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    object? value = mo["CurrentBrightness"];
                    if (value is not null) return Convert.ToInt32(value);
                }
            }
        }
        catch
        {
            // panel without brightness control
        }
        return null;
    }

    private static bool TrySetBrightness(int value)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            bool any = false;
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    using var inParams = mo.GetMethodParameters("WmiSetBrightness");
                    inParams["Brightness"] = (byte)Math.Clamp(value, 0, 100);
                    inParams["Timeout"] = 0;
                    mo.InvokeMethod("WmiSetBrightness", inParams, null);
                    any = true;
                }
            }
            return any;
        }
        catch
        {
            return false;
        }
    }

    // ---------- power button / lid actions ----------

    public readonly record struct PowerButtonState(int LidActionIndex, int SleepModeIndex);

    /// <summary>Reads the active scheme's lid and power-button actions.</summary>
    public PowerButtonState? ReadPowerActions()
    {
        Guid? active = GetActiveScheme();
        if (active is not Guid schemeGuid) return null;

        Guid scheme = schemeGuid;
        Guid sub = SubButtonsGuid;
        Guid lid = LidActionGuid;
        Guid pb = PowerButtonActionGuid;

        if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref lid, out uint lidValue) != 0)
            return null;

        scheme = schemeGuid;
        sub = SubButtonsGuid;
        pb = PowerButtonActionGuid;
        if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref pb, out uint pbValue) != 0)
            return null;

        int lidIndex = lidValue switch
        {
            0 => 4,   // 不采取任何操作
            2 => 2,   // 休眠
            3 => 3,   // 关机
            _ => 0    // 1 = 睡眠 / 预设
        };
        int sleepModeIndex = pbValue switch
        {
            2 => 1,   // 休眠
            _ => 0    // 睡眠
        };
        return new PowerButtonState(lidIndex, sleepModeIndex);
    }

    public (bool Ok, string? Error) SetLidAction(int index)
    {
        Guid? active = GetActiveScheme();
        if (active is not Guid scheme) return (false, "无法读取当前电源方案");

        uint value = index switch
        {
            1 => 1,   // 睡眠
            2 => 2,   // 休眠
            3 => 3,   // 关机
            4 => 0,   // 不采取任何操作
            _ => 1    // 预设（系统默认：睡眠）
        };
        return WritePowerSetting(scheme, SubButtonsGuid, LidActionGuid, value);
    }

    public (bool Ok, string? Error) SetSleepModeIndex(int index)
    {
        Guid? active = GetActiveScheme();
        if (active is not Guid scheme) return (false, "无法读取当前电源方案");

        uint value = index == 1 ? 2u : 1u; // 1=睡眠, 2=休眠 (电源键动作)
        return WritePowerSetting(scheme, SubButtonsGuid, PowerButtonActionGuid, value);
    }

    private static (bool Ok, string? Error) WritePowerSetting(
        Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value)
    {
        Guid scheme = schemeGuid;
        Guid sub = subGroupGuid;
        Guid setting = settingGuid;

        uint rc = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value);
        if (rc != 0) return (false, $"写入电源方案失败（错误码 {rc}）");

        scheme = schemeGuid;
        sub = subGroupGuid;
        setting = settingGuid;
        rc = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value);
        if (rc != 0) return (false, $"写入电源方案失败（错误码 {rc}）");

        scheme = schemeGuid;
        rc = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        if (rc != 0) return (false, $"激活电源方案失败（错误码 {rc}）");
        return (true, null);
    }

    private static Guid? GetActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStructure<Guid>(ptr);
        }
        finally
        {
            LocalFree(ptr);
        }
    }

    // ---------- shutdown cleanup ----------

    /// <summary>Restores brightness, closes the overlay and removes the keyboard hook.</summary>
    public void Shutdown()
    {
        if (_powerSavingActive && _brightnessBaseline >= 0)
        {
            _powerSavingActive = false;
            try { TrySetBrightness(_brightnessBaseline); } catch { /* best effort */ }
        }

        RemoveKeyboardHook();
        _winKeyBlocked = false;

        try { _crosshair?.Close(); } catch { /* already closed */ }
        _crosshair = null;
    }

    // ---------- registry helpers ----------

    private static bool ReadAppBool(string name) => (ReadAppDword(name) ?? 0) != 0;

    private static int? ReadAppDword(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppRegistryKey);
            return key?.GetValue(name) is int v ? v : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAppBool(string name, bool value) =>
        WriteAppDword(name, value ? 1 : 0);

    private static void WriteAppDword(string name, int value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppRegistryKey);
            key?.SetValue(name, value, RegistryValueKind.DWord);
        }
        catch
        {
            // preference persistence is best effort
        }
    }

    // ---------- HDR via DisplayConfig ----------

    private const int QdcOnlyActivePaths = 2;
    private const uint DisplayConfigDeviceInfoGetSourceName = 1;
    private const uint DisplayConfigDeviceInfoGetAdvancedColorInfo = 9;
    private const uint DisplayConfigDeviceInfoSetAdvancedColorState = 10;
    private const uint DisplayConfigDeviceInfoGetAdvancedColorInfo2 = 15;
    private const uint DisplayConfigDeviceInfoSetHdrState = 16;

    private static bool TryGetPrimaryTarget(out Luid adapterId, out uint targetId)
    {
        adapterId = default;
        targetId = 0;

        int rc = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount);
        if (rc != 0 || pathCount == 0) return false;

        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];
        rc = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (rc != 0 || pathCount == 0) return false;

        int chosen = 0;
        for (int i = 0; i < pathCount; i++)
        {
            var source = new DisplayConfigSourceDeviceName
            {
                header = new DisplayConfigDeviceInfoHeader
                {
                    type = DisplayConfigDeviceInfoGetSourceName,
                    size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                    adapterId = paths[i].sourceInfo.adapterId,
                    id = paths[i].sourceInfo.id
                }
            };
            if (DisplayConfigGetDeviceInfo_SourceName(ref source) == 0 &&
                string.Equals(source.viewGdiDeviceName?.TrimEnd('\0'), @"\\.\DISPLAY1",
                    StringComparison.OrdinalIgnoreCase))
            {
                chosen = i;
                break;
            }
        }

        adapterId = paths[chosen].targetInfo.adapterId;
        targetId = paths[chosen].targetInfo.id;
        return true;
    }

    private static bool TryQueryHdrWindows(out bool supported, out bool enabled)
    {
        supported = false;
        enabled = false;
        if (!TryGetPrimaryTarget(out Luid adapter, out uint target)) return false;

        var info2 = new DisplayConfigGetAdvancedColorInfo2
        {
            header = new DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigDeviceInfoGetAdvancedColorInfo2,
                size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo2>(),
                adapterId = adapter,
                id = target
            }
        };
        if (DisplayConfigGetDeviceInfo_ColorInfo2(ref info2) == 0)
        {
            supported = (info2.value & 0x10) != 0;
            enabled = info2.activeColorMode == 2;
            return true;
        }

        var info = new DisplayConfigGetAdvancedColorInfo
        {
            header = new DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigDeviceInfoGetAdvancedColorInfo,
                size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                adapterId = adapter,
                id = target
            }
        };
        if (DisplayConfigGetDeviceInfo_ColorInfo(ref info) == 0)
        {
            supported = (info.value & 0x1) != 0;
            enabled = (info.value & 0x2) != 0;
            return true;
        }
        return false;
    }

    private static bool TrySetHdrWindows(bool on, out int errorCode)
    {
        errorCode = -1;
        if (!TryGetPrimaryTarget(out Luid adapter, out uint target)) return false;

        var hdr = new DisplayConfigSetHdrState
        {
            header = new DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigDeviceInfoSetHdrState,
                size = (uint)Marshal.SizeOf<DisplayConfigSetHdrState>(),
                adapterId = adapter,
                id = target
            },
            value = on ? 1u : 0u
        };
        int rc = DisplayConfigSetDeviceInfo_Hdr(ref hdr);
        if (rc == 0) return true;
        errorCode = rc;

        var color = new DisplayConfigSetAdvancedColorState
        {
            header = new DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigDeviceInfoSetAdvancedColorState,
                size = (uint)Marshal.SizeOf<DisplayConfigSetAdvancedColorState>(),
                adapterId = adapter,
                id = target
            },
            value = on ? 1u : 0u
        };
        rc = DisplayConfigSetDeviceInfo_Color(ref color);
        errorCode = rc;
        return rc == 0;
    }

    // ---------- native ----------

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint VkLWin = 0x5B;
    private const uint VkRWin = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static readonly Guid SubButtonsGuid = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static readonly Guid LidActionGuid = new("5ca83367-6e45-459f-a27b-476b1d01c936");
    private static readonly Guid PowerButtonActionGuid = new("7648efa3-dd9c-4e3e-b566-50f929386280");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, uint dcValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint type;
        public uint size;
        public Luid adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint numerator;
        public uint denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DisplayConfigRational refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo sourceInfo;
        public DisplayConfigPathTargetInfo targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct DisplayConfigModeInfoUnion
    {
        [FieldOffset(0)]
        public long Dummy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint infoType;
        public uint id;
        public Luid adapterId;
        public DisplayConfigModeInfoUnion modeInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo
    {
        public DisplayConfigDeviceInfoHeader header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo2
    {
        public DisplayConfigDeviceInfoHeader header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
        public uint activeColorMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigSetAdvancedColorState
    {
        public DisplayConfigDeviceInfoHeader header;
        public uint value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigSetHdrState
    {
        public DisplayConfigDeviceInfoHeader header;
        public uint value;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        int flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        int flags, ref uint numPathArrayElements, [Out] DisplayConfigPathInfo[] pathInfoArray,
        ref uint numModeInfoArrayElements, [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo_SourceName(ref DisplayConfigSourceDeviceName packet);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo_ColorInfo(ref DisplayConfigGetAdvancedColorInfo packet);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo_ColorInfo2(ref DisplayConfigGetAdvancedColorInfo2 packet);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
    private static extern int DisplayConfigSetDeviceInfo_Hdr(ref DisplayConfigSetHdrState packet);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
    private static extern int DisplayConfigSetDeviceInfo_Color(ref DisplayConfigSetAdvancedColorState packet);
}
