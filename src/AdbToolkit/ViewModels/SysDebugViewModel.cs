using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.Services;

namespace AdbToolkit.ViewModels;

/// <summary>系统调试页：Settings 浏览器、getprop、Intent 构造器、调试预设、SELinux/刷机、终端。</summary>
public partial class SysDebugViewModel : BusyViewModel
{
    public SysDebugViewModel()
    {
        Namespaces = new List<string> { "system", "secure", "global" };
        Status = Strings.More_Ready;

        SearchSettingsCommand = new RelayCommand(async () => await RunBusyAsync(SearchSettingsAsync));
        GetSettingCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
            SettingValue = (await RunShell($"settings get {SelectedNamespace} {AdbService.ShellArg(SettingKey.Trim())}")).StdOut.Trim()));
        PutSettingCommand = new RelayCommand(async () => await RunBusyAsync(PutSettingAsync));
        DeleteSettingCommand = new RelayCommand(async () => await RunBusyAsync(DeleteSettingAsync));

        RefreshPropsCommand = new RelayCommand(async () => await RunBusyAsync(LoadPropsAsync));

        RunIntentCommand = new RelayCommand(async () => await RunBusyAsync(RunIntentAsync));

        OpenSettingsCommand = new RelayCommand(async p =>
        {
            if (p is not string action || action.Length == 0) return;
            await RunBusyAsync(async () =>
            {
                var r = await RunShell($"am start -a {AdbService.ShellArg(action)}");
                if (AdbService.ShellFailed(r))
                    SetErrorFormat(Strings.Common_OpenFailedFormat, r.Combined.Trim());
                else
                    SetStatus(string.Format(Strings.SysDbg_OpenedFormat, action), StatusKind.Success);
            });
        });
        OpenAppDetailsByPackageCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var pkg = SettingsPkgInput.Trim();
            if (pkg.Length == 0) { Status = Strings.SysDbg_EnterPackage; return; }
            var r = await RunShell(
                $"am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:{AdbService.ShellArg(pkg)}");
            if (AdbService.ShellFailed(r))
                SetErrorFormat(Strings.Common_OpenFailedFormat, r.Combined.Trim());
            else
                SetStatus(string.Format(Strings.Main_OpenedAppDetailsFormat, pkg), StatusKind.Success);
        }));

        ApplyPresetCommand = new RelayCommand(async p =>
        {
            if (p is PresetItem item) await RunBusyAsync(ct => ApplyPresetAsync(item, ct));
        });
        UndoPresetCommand = new RelayCommand(async () => await RunBusyAsync(UndoPresetAsync));

        GetEnforceCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await RunShell("getenforce");
            EnforceState = r.StdOut.Trim();
            Status = string.Format(Strings.SysDbg_SelinuxStateFormat, EnforceState);
        }));
        SetEnforceCommand = new RelayCommand(async p =>
        {
            await RunBusyAsync(async () =>
            {
                var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_ConfirmCaption,
                    Strings.SysDbg_SelinuxConfirm, danger: true);
                if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

                var permissive = p as string == "0";
                var r = await RunShell($"setenforce {(permissive ? 0 : 1)}");
                if (AdbService.ShellFailed(r))
                {
                    EnforceState = Strings.SysDbg_UnknownState;
                    SetErrorFormat(Strings.SysDbg_FailedRootFormat, r.Combined.Trim());
                    return;
                }
                EnforceState = permissive ? "Permissive" : "Enforcing";
                SetStatus(string.Format(Strings.SysDbg_SelinuxSwitchedFormat, EnforceState), StatusKind.Success);
            });
        });

        PersistAdbCommand = new RelayCommand(async () => await RunBusyAsync(PersistAdbAsync));
        ListPstoreCommand = new RelayCommand(async () => await RunBusyAsync(ListPstoreAsync));
        PullPstoreCommand = new RelayCommand(async () => await RunBusyAsync(PullPstoreAsync, cancellable: true));
        ReadPropFileCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => ReadPropFileAsync(PropFilePath.Trim(), ct), cancellable: true));
        SavePropFileCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => SavePropFileAsync(ct), cancellable: true));
        RestorePropFileCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => RestorePropFileAsync(ct), cancellable: true));

        RunTerminalCommand = new RelayCommand(async () => await RunBusyAsync(RunTerminalAsync));

        // 换设备后属性 / 设置 / SELinux / 属性文件都是旧设备的，清掉重载
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial) return;
            _allProps = new();
            _loadedSerial = null;
            _propLoadedPath = null;
            Props.Clear();
            SettingsItems.Clear();
            EnforceState = "";
            PropFileContent = "";
            OnPropertyChanged(nameof(PropSearch));
            if (oldSerial is null) return;
            Status = Strings.Common_DeviceChanged;
        };
    }

    /// <summary>确认框（便于 _keepKind 的状态赋值写法统一）。</summary>
    private async Task PutSettingAsync()
    {
        var key = SettingKey.Trim();
        if (key.Length == 0) { Status = Strings.SysDbg_EnterSettingKey; return; }
        var ns = SelectedNamespace;
        var newValue = SettingValue.Trim();

        // 先读当前值，确认框里展示"原值 → 新值"
        var old = (await RunShell($"settings get {ns} {AdbService.ShellArg(key)}")).StdOut.Trim();
        if (old.Length == 0) old = "null";
        var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_SettingPutCaption,
            string.Format(Strings.SysDbg_SettingPutConfirmFormat, $"{ns}/{key}", old,
                newValue.Length == 0 ? "\"\"" : newValue));
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var r = await RunShell($"settings put {ns} {AdbService.ShellArg(key)} {AdbService.ShellArg(newValue)}");
        // 回读确认真的写进去了
        var back = (await RunShell($"settings get {ns} {AdbService.ShellArg(key)}")).StdOut.Trim();
        if (AdbService.ShellFailed(r) || back != newValue)
            SetErrorFormat(Strings.SysDbg_SettingVerifyFailedFormat, key, back);
        else
            SetStatus(string.Format(Strings.SysDbg_SettingWrittenFormat, key, newValue), StatusKind.Success);
    }

    private async Task DeleteSettingAsync()
    {
        var key = SettingKey.Trim();
        if (key.Length == 0) { Status = Strings.SysDbg_EnterSettingKey; return; }
        var ns = SelectedNamespace;

        var old = (await RunShell($"settings get {ns} {AdbService.ShellArg(key)}")).StdOut.Trim();
        if (old.Length == 0 || old == "null")
        {
            Status = string.Format(Strings.SysDbg_SettingAlreadyNullFormat, $"{ns}/{key}");
            return;
        }
        var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_SettingDeleteCaption,
            string.Format(Strings.SysDbg_SettingDeleteConfirmFormat, $"{ns}/{key}", old),
            Strings.Common_Delete, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var r = await RunShell($"settings delete {ns} {AdbService.ShellArg(key)}");
        var back = (await RunShell($"settings get {ns} {AdbService.ShellArg(key)}")).StdOut.Trim();
        if (AdbService.ShellFailed(r) || back == old)
            SetErrorFormat(Strings.SysDbg_SettingVerifyFailedFormat, key, back);
        else
            SetStatus(string.Format(Strings.SysDbg_SettingDeletedFormat, key), StatusKind.Success);
    }

    public record PresetItem(string Label, string Description, string[] Commands);

    /// <summary>系统设置快捷入口（am start -a android.settings.*）。</summary>
    public record SettingsEntry(string Label, string Action);

    public List<string> Namespaces { get; }

    // ---------- Settings 浏览器 ----------
    public ObservableCollection<KeyValuePair<string, string>> SettingsItems { get; } = new();
    private string _selectedNamespace = "global";
    public string SelectedNamespace { get => _selectedNamespace; set => SetProperty(ref _selectedNamespace, value); }
    private string _settingsSearch = "";
    public string SettingsSearch { get => _settingsSearch; set => SetProperty(ref _settingsSearch, value); }
    private string _settingKey = "";
    public string SettingKey { get => _settingKey; set => SetProperty(ref _settingKey, value); }
    private string _settingValue = "";
    public string SettingValue { get => _settingValue; set => SetProperty(ref _settingValue, value); }

    // ---------- getprop ----------
    public ObservableCollection<KeyValuePair<string, string>> Props { get; } = new();
    private List<KeyValuePair<string, string>> _allProps = new();

    /// <summary>搜索建议（属性名补全提示，最多 8 条）。</summary>
    public ObservableCollection<string> PropSuggestions { get; } = new();

    private bool _propSuggestionsOpen;
    public bool PropSuggestionsOpen
    {
        get => _propSuggestionsOpen;
        set => SetProperty(ref _propSuggestionsOpen, value);
    }

    private string _propSearch = "";
    public string PropSearch
    {
        get => _propSearch;
        set
        {
            if (!SetProperty(ref _propSearch, value)) return;
            ApplyPropFilter();
            UpdatePropSuggestions();
        }
    }

    private void ApplyPropFilter()
    {
        Props.Clear();
        foreach (var p in FilterPairs(_allProps, _propSearch)) Props.Add(p);
    }

    /// <summary>根据输入生成属性名提示：前缀匹配优先，其次包含匹配。</summary>
    private void UpdatePropSuggestions()
    {
        PropSuggestions.Clear();
        var kw = _propSearch.Trim();
        if (kw.Length == 0 || _allProps.Count == 0)
        {
            PropSuggestionsOpen = false;
            return;
        }

        var matches = _allProps
            .Where(p => p.Key.StartsWith(kw, StringComparison.OrdinalIgnoreCase))
            .Concat(_allProps.Where(p => !p.Key.StartsWith(kw, StringComparison.OrdinalIgnoreCase)
                                         && p.Key.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Key)
            .Take(8)
            .ToList();

        foreach (var m in matches) PropSuggestions.Add(m);
        PropSuggestionsOpen = matches.Count > 0;
    }

    /// <summary>采纳一条提示：按该属性名精确过滤并关闭弹层。</summary>
    public void PickPropSuggestion(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        _propSearch = key;
        OnPropertyChanged(nameof(PropSearch));
        ApplyPropFilter();
        PropSuggestionsOpen = false;
        Status = string.Format(Strings.SysDbg_FilteredByFormat, key);
    }

    /// <summary>当前在属性列表中选中的条目（右键修改/复制用）。</summary>
    private KeyValuePair<string, string>? _selectedProp;
    public KeyValuePair<string, string>? SelectedProp
    {
        get => _selectedProp;
        set => SetProperty(ref _selectedProp, value);
    }

    /// <summary>右键「修改值...」：弹窗输入新值 → setprop → 回读校验并更新列表。</summary>
    public Task EditSelectedPropAsync() => RunBusyAsync(EditSelectedPropCoreAsync);

    private async Task EditSelectedPropCoreAsync()
    {
        var sel = SelectedProp;
        if (sel is not { } prop || prop.Key.Length == 0)
        {
            Status = Strings.SysDbg_SelectPropFirst;
            return;
        }

        if (prop.Key.StartsWith("ro.", StringComparison.OrdinalIgnoreCase))
        {
            Views.ConfirmWindow.Show(Strings.SysDbg_ReadOnlyPropCaption, Strings.SysDbg_ReadOnlyPropText);
            Status = string.Format(Strings.SysDbg_ReadOnlyStatusFormat, prop.Key);
            return;
        }

        var dlg = new Views.PropEditWindow(prop.Key, prop.Value)
        {
            Owner = Application.Current.MainWindow,
        };
        if (dlg.ShowDialog() != true) return;
        var newVal = dlg.PropValue;

        // 空值需要显式空串参数；值统一转义，防止 & ; 等字符被设备端 shell 解释
        var valueArg = newVal.Length == 0 ? "''" : AdbService.ShellArg(newVal);

        var r = await RunShell($"setprop {AdbService.ShellArg(prop.Key)} {valueArg}");
        if (AdbService.ShellFailed(r))
        {
            SetErrorFormat(Strings.SysDbg_SetpropFailedFormat, r.Combined.Trim());
            return;
        }

        // 回读实际值（setprop 对只读属性可能静默失败）
        var back = await RunShell($"getprop {AdbService.ShellArg(prop.Key)}");
        var actual = back.StdOut.Trim();
        for (var i = 0; i < _allProps.Count; i++)
        {
            if (_allProps[i].Key == prop.Key)
            {
                _allProps[i] = new KeyValuePair<string, string>(prop.Key, actual);
                break;
            }
        }
        ApplyPropFilter();

        if (actual == newVal)
            SetStatus(string.Format(Strings.SysDbg_PropModifiedFormat, prop.Key, actual), StatusKind.Success);
        else
            SetErrorFormat(Strings.SysDbg_PropNotAppliedFormat, prop.Key, actual);
    }

    /// <summary>右键复制属性名或属性值。</summary>
    public void CopyProp(bool copyKey)
    {
        var sel = SelectedProp;
        if (sel is not { } prop || prop.Key.Length == 0)
        {
            Status = Strings.SysDbg_SelectPropFirst;
            return;
        }
        try
        {
            Clipboard.SetText(copyKey ? prop.Key : prop.Value);
            Status = string.Format(Strings.Common_CopiedFormat, copyKey ? prop.Key : prop.Value);
        }
        catch { /* 剪贴板被占用等极端情况 */ }
    }

    // ---------- Intent 构造 ----------
    private string _intentAction = "";
    public string IntentAction { get => _intentAction; set => SetProperty(ref _intentAction, value); }
    private string _intentUri = "";
    public string IntentUri { get => _intentUri; set => SetProperty(ref _intentUri, value); }
    private string _intentComponent = "";
    public string IntentComponent { get => _intentComponent; set => SetProperty(ref _intentComponent, value); }
    private string _intentExtras = "";
    public string IntentExtras { get => _intentExtras; set => SetProperty(ref _intentExtras, value); }
    private string _intentOutput = "";
    public string IntentOutput { get => _intentOutput; private set => SetProperty(ref _intentOutput, value); }

    // ---------- 设置页面快捷入口 ----------
    public List<SettingsEntry> SettingsGeneral { get; } = new()
    {
        new(Strings.SysDbg_Set_SettingsHome, "android.settings.SETTINGS"),
        new(Strings.SysDbg_Set_SystemUpdate, "android.settings.SYSTEM_UPDATE_SETTINGS"),
        new(Strings.SysDbg_Set_AboutPhone, "android.settings.DEVICE_INFO_SETTINGS"),
        new(Strings.SysDbg_Set_DeviceName, "android.settings.DEVICE_NAME"),
        new(Strings.SysDbg_Set_DevOptions, "android.settings.APPLICATION_DEVELOPMENT_SETTINGS"),
        new(Strings.SysDbg_Set_BackupReset, "android.settings.PRIVACY_SETTINGS"),
        new(Strings.SysDbg_Set_MultiUser, "android.settings.USER_SETTINGS"),
        new(Strings.SysDbg_Set_Storage, "android.settings.INTERNAL_STORAGE_SETTINGS"),
        new(Strings.SysDbg_Set_Battery, "android.settings.BATTERY_SAVER_SETTINGS"),
        new(Strings.SysDbg_Set_BatteryOpt, "android.settings.IGNORE_BATTERY_OPTIMIZATION_SETTINGS"),
    };

    public List<SettingsEntry> SettingsApps { get; } = new()
    {
        new(Strings.SysDbg_Set_AppManager, "android.settings.APPLICATION_SETTINGS"),
        new(Strings.SysDbg_Set_AllAppsRunning, "android.settings.MANAGE_ALL_APPLICATIONS_SETTINGS"),
        new(Strings.SysDbg_Set_DefaultApps, "android.settings.MANAGE_DEFAULT_APPS_SETTINGS"),
        new(Strings.SysDbg_Set_PermissionManager, "android.settings.MANAGE_PERMISSIONS"),
        new(Strings.SysDbg_Set_SpecialAccess, "android.settings.SPECIAL_ACCESS_SETTINGS"),
        new(Strings.SysDbg_Set_UsageAccess, "android.settings.USAGE_ACCESS_SETTINGS"),
        new(Strings.SysDbg_Set_NotificationAccess, "android.settings.ACTION_NOTIFICATION_LISTENER_SETTINGS"),
        new(Strings.SysDbg_Set_UnknownSources, "android.settings.MANAGE_UNKNOWN_APP_SOURCES"),
        new(Strings.SysDbg_Set_WebView, "android.settings.WEBVIEW_SETTINGS"),
        new(Strings.SysDbg_Set_Pip, "android.settings.PICTURE_IN_PICTURE_SETTINGS"),
    };

    public List<SettingsEntry> SettingsNetwork { get; } = new()
    {
        new("WLAN", "android.settings.WIFI_SETTINGS"),
        new(Strings.SysDbg_Set_WlanAdvanced, "android.settings.WIFI_IP_SETTINGS"),
        new(Strings.SysDbg_Set_Bluetooth, "android.settings.BLUETOOTH_SETTINGS"),
        new(Strings.SysDbg_Set_Location, "android.settings.LOCATION_SOURCE_SETTINGS"),
        new(Strings.SysDbg_Set_AirplaneMode, "android.settings.AIRPLANE_MODE_SETTINGS"),
        new(Strings.SysDbg_Set_DataUsage, "android.settings.DATA_USAGE_SETTINGS"),
        new(Strings.SysDbg_Set_MobileNetwork, "android.settings.NETWORK_OPERATOR_SETTINGS"),
        new(Strings.SysDbg_Set_DataRoaming, "android.settings.ACTION_DATA_ROAMING_SETTINGS"),
        new(Strings.SysDbg_Set_Apn, "android.settings.APN_SETTINGS"),
        new(Strings.SysDbg_Set_Hotspot, "android.settings.TETHER_SETTINGS"),
        new("VPN", "android.settings.VPN_SETTINGS"),
        new("NFC", "android.settings.NFC_SETTINGS"),
        new(Strings.SysDbg_Set_Cast, "android.settings.CAST_SETTINGS"),
        new(Strings.SysDbg_Set_SimCard, "android.settings.SIM_CARD_SETTINGS"),
    };

    public List<SettingsEntry> SettingsDevice { get; } = new()
    {
        new(Strings.SysDbg_Set_Display, "android.settings.DISPLAY_SETTINGS"),
        new(Strings.SysDbg_Set_NightMode, "android.settings.NIGHT_DISPLAY_SETTINGS"),
        new(Strings.SysDbg_Set_Sound, "android.settings.SOUND_SETTINGS"),
        new(Strings.SysDbg_Set_DoNotDisturb, "android.settings.ZEN_MODE_SETTINGS"),
        new(Strings.SysDbg_Set_DateTime, "android.settings.DATE_SETTINGS"),
        new(Strings.SysDbg_Set_Locale, "android.settings.LOCALE_SETTINGS"),
        new(Strings.SysDbg_Set_LangInput, "android.settings.INPUT_METHOD_SETTINGS"),
        new(Strings.SysDbg_Set_PhysicalKeyboard, "android.settings.HARD_KEYBOARD_SETTINGS"),
        new(Strings.SysDbg_Set_UserDictionary, "android.settings.USER_DICTIONARY_SETTINGS"),
        new(Strings.SysDbg_Set_VoiceInput, "android.settings.VOICE_INPUT_SETTINGS"),
        new(Strings.SysDbg_Set_Security, "android.settings.SECURITY_SETTINGS"),
        new(Strings.SysDbg_Set_TrustedCerts, "android.settings.TRUSTED_CREDENTIALS"),
        new(Strings.SysDbg_Set_Accessibility, "android.settings.ACCESSIBILITY_SETTINGS"),
        new(Strings.SysDbg_Set_Captioning, "android.settings.CAPTIONING_SETTINGS"),
        new(Strings.SysDbg_Set_ScreenSaver, "android.settings.DREAM_SETTINGS"),
        new(Strings.SysDbg_Set_Wallpaper, "android.settings.WALLPAPER_SETTINGS"),
        new(Strings.SysDbg_Set_Dock, "android.settings.DOCK_SETTINGS"),
        new(Strings.SysDbg_Set_Home, "android.settings.HOME_SETTINGS"),
        new(Strings.SysDbg_Set_SearchAssistant, "android.settings.SEARCH_SETTINGS"),
        new(Strings.SysDbg_Set_AccountsSync, "android.settings.SYNC_SETTINGS"),
        new(Strings.SysDbg_Set_AddAccount, "android.settings.ADD_ACCOUNT_SETTINGS"),
        new(Strings.SysDbg_Set_FactoryReset, "android.settings.FACTORY_RESET_SETTINGS"),
    };

    private string _settingsPkgInput = "";
    public string SettingsPkgInput
    {
        get => _settingsPkgInput;
        set => SetProperty(ref _settingsPkgInput, value);
    }

    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenAppDetailsByPackageCommand { get; }

    // ---------- 预设 ----------
    public List<PresetItem> Presets { get; } = new()
    {
        new(Strings.SysDbg_PresetAnimZeroLabel, Strings.SysDbg_PresetAnimZeroDesc, new[]
        {
            "settings put global window_animation_scale 0",
            "settings put global transition_animation_scale 0",
            "settings put global animator_duration_scale 0",
        }),
        new(Strings.SysDbg_PresetAnimRestoreLabel, Strings.SysDbg_PresetAnimRestoreDesc, new[]
        {
            "settings put global window_animation_scale 1",
            "settings put global transition_animation_scale 1",
            "settings put global animator_duration_scale 1",
        }),
        new(Strings.SysDbg_PresetStayAwakeOnLabel, Strings.SysDbg_PresetStayAwakeOnDesc, new[]
            { "settings put global stay_on_while_plugged_in 7" }),
        new(Strings.SysDbg_PresetStayAwakeOffLabel, Strings.SysDbg_PresetStayAwakeOffDesc, new[]
            { "settings put global stay_on_while_plugged_in 0" }),
        new(Strings.SysDbg_PresetFreeformLabel, Strings.SysDbg_PresetFreeformDesc, new[]
        {
            "settings put global enable_freeform_support 1",
            "settings put global force_resizable_activities 1",
        }),
        new(Strings.SysDbg_PresetNtpLabel, Strings.SysDbg_PresetNtpDesc, new[]
            { "settings put global ntp_server cn.ntp.org.cn" }),
        new(Strings.SysDbg_PresetLandscapeLabel, Strings.SysDbg_PresetLandscapeDesc, new[]
            { "content insert --uri content://settings/system --bind name:s:user_rotation --bind value:i:1" }),
        new(Strings.SysDbg_PresetPortraitLabel, Strings.SysDbg_PresetPortraitDesc, new[]
            { "content insert --uri content://settings/system --bind name:s:user_rotation --bind value:i:0" }),
        new(Strings.SysDbg_PresetDozeClockLabel, Strings.SysDbg_PresetDozeClockDesc, new[]
            { "settings put secure doze_always_on 1" }),
    };

    // ---------- SELinux / 刷机 ----------
    private string _enforceState = "";
    public string EnforceState { get => _enforceState; set => SetProperty(ref _enforceState, value); }
    private string _persistPort = "5555";
    public string PersistPort { get => _persistPort; set => SetProperty(ref _persistPort, value); }
    private string _pstoreList = "";
    public string PstoreList { get => _pstoreList; private set => SetProperty(ref _pstoreList, value); }

    // ---------- build.prop ----------
    public List<string> PropFilePaths { get; } = new()
    {
        "/system/build.prop",
        "/vendor/build.prop",
        "/system/etc/prop.default",
    };

    private string _propFilePath = "/system/build.prop";

    /// <summary>切换文件时自动重新读取，避免把 A 文件的内容写进 B 文件；取消切换时回滚路径。</summary>
    public string PropFilePath
    {
        get => _propFilePath;
        set
        {
            var prev = _propFilePath;
            if (!SetProperty(ref _propFilePath, value)) return;
            _ = RunBusyAsync(async ct =>
            {
                // 有未保存的修改（与上次读入的内容不同）时先确认；取消时回滚路径防止跨文件覆写
                if (_propLoadedPath is not null && PropFileContent != _propLoadedContent)
                {
                    var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_PropFileTitle,
                        Strings.SysDbg_PropSwitchDirty);
                    if (confirm is not { Ok: true })
                    {
                        _propFilePath = prev;
                        OnPropertyChanged(nameof(PropFilePath));
                        return;
                    }
                }
                await ReadPropFileAsync(value.Trim(), ct);
            });
        }
    }

    /// <summary>上次读入的内容快照（判断未保存修改用）。</summary>
    private string _propLoadedContent = "";
    private string _propFileContent = "";
    public string PropFileContent { get => _propFileContent; set => SetProperty(ref _propFileContent, value); }

    // ---------- 终端 ----------
    private string _terminalCommand = "";
    public string TerminalCommand { get => _terminalCommand; set => SetProperty(ref _terminalCommand, value); }
    public ObservableCollection<string> TerminalHistory { get; } = new();
    private string _terminalOutput = "";
    public string TerminalOutput { get => _terminalOutput; private set => SetProperty(ref _terminalOutput, value); }

    // IsBusy / Status / CanCancel / CancelCommand 全部继承自 BusyViewModel；
    // 此处若再声明同名属性会遮蔽基类，忙碌置灰与 SetStatus 的着色都会失效。

    public RelayCommand SearchSettingsCommand { get; }
    public RelayCommand GetSettingCommand { get; }
    public RelayCommand PutSettingCommand { get; }
    public RelayCommand DeleteSettingCommand { get; }
    public RelayCommand RefreshPropsCommand { get; }
    public RelayCommand RunIntentCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand GetEnforceCommand { get; }
    public RelayCommand SetEnforceCommand { get; }
    public RelayCommand PersistAdbCommand { get; }
    public RelayCommand ListPstoreCommand { get; }
    public RelayCommand PullPstoreCommand { get; }
    public RelayCommand ReadPropFileCommand { get; }
    public RelayCommand SavePropFileCommand { get; }
    public RelayCommand RestorePropFileCommand { get; }
    public RelayCommand UndoPresetCommand { get; }
    public RelayCommand RunTerminalCommand { get; }

    // 注意：不要再声明本地 RunBusyAsync——它会遮蔽基类带取消支持的版本，
    // 使本页所有操作静默退化为不可取消、不处理"已取消"的实现。

    private async Task<AdbResult> RunShell(string cmd, CancellationToken ct = default)
    {
        var serial = DeviceStore.SelectedSerial ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        return await AppSession.Adb.RunShellAsync(cmd, serial, ct);
    }

    private static List<KeyValuePair<string, string>> FilterPairs(
        List<KeyValuePair<string, string>> source, string keyword)
    {
        if (keyword.Length == 0) return source;
        return source.Where(p =>
            p.Key.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            p.Value.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    // ---------- Settings ----------

    /// <summary>首次加载过哪台设备；换设备后重载。</summary>
    private string? _loadedSerial;

    /// <summary>属性文件内容对应的设备路径（切换文件时检测未保存的修改）。</summary>
    private string? _propLoadedPath;

    /// <summary>上次写回前拉到电脑上的原文件备份（"还原"用）。</summary>
    private string? _lastPropBackupLocal;

    /// <summary>上次预设的原值记录（撤销用）。null 表示该键原本不存在。</summary>
    private List<KeyValuePair<string, string?>>? _lastPresetUndo;

    public Task LoadOnNavigateAsync() => RunBusyAsync(async ct =>
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (_loadedSerial == serial && _allProps.Count > 0) return;

        Status = Strings.Common_Busy;
        _loadedSerial = serial;
        await LoadPropsAsync(ct);
        await SearchSettingsAsync(ct);
        var r = await RunShell("getenforce", ct);
        EnforceState = r.StdOut.Trim();
    });

    private async Task SearchSettingsAsync(CancellationToken ct = default)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        var items = await AppSession.Adb.ListSettingsAsync(serial, SelectedNamespace, ct);
        SettingsItems.Clear();
        foreach (var p in FilterPairs(items, SettingsSearch)) SettingsItems.Add(p);
        Status = string.Format(Strings.SysDbg_SettingsCountFormat, SelectedNamespace, items.Count, SettingsItems.Count);
    }

    // ---------- getprop ----------

    /// <summary>从设备重新拉取全部属性，并清空搜索框显示所有条目。</summary>
    private async Task LoadPropsAsync(CancellationToken ct = default)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        _allProps = await AppSession.Adb.ListPropsAsync(serial, ct);
        _propSearch = "";
        OnPropertyChanged(nameof(PropSearch));
        ApplyPropFilter();
        PropSuggestionsOpen = false;
        Status = string.Format(Strings.SysDbg_PropCountFormat, _allProps.Count);
    }

    // ---------- Intent ----------

    private async Task RunIntentAsync()
    {
        var sb = new StringBuilder("am start");
        if (IntentAction.Trim().Length > 0) sb.Append($" -a {AdbService.ShellArg(IntentAction.Trim())}");
        if (IntentUri.Trim().Length > 0) sb.Append($" -d {AdbService.ShellArg(IntentUri.Trim())}");
        if (IntentComponent.Trim().Length > 0) sb.Append($" -n {AdbService.ShellArg(IntentComponent.Trim())}");
        foreach (var raw in IntentExtras.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            var typeAndKey = line[..idx];
            var value = line[(idx + 1)..];
            var colon = typeAndKey.IndexOf(':');
            if (colon <= 0) continue;
            var type = typeAndKey[..colon].Trim();
            var key = typeAndKey[(colon + 1)..].Trim();
            switch (type)
            {
                case "es": sb.Append($" --es {AdbService.ShellArg(key)} {AdbService.ShellArg(value)}"); break;
                case "ei": sb.Append($" --ei {AdbService.ShellArg(key)} {AdbService.ShellArg(value)}"); break;
                case "ez": sb.Append($" --ez {AdbService.ShellArg(key)} {AdbService.ShellArg(value)}"); break;
                case "eb": sb.Append($" --eb {AdbService.ShellArg(key)} {AdbService.ShellArg(value)}"); break;
                case "el": sb.Append($" --el {AdbService.ShellArg(key)} {AdbService.ShellArg(value)}"); break;
                default: continue;
            }
        }

        // 展示最终执行的完整命令，方便核对转义结果
        var finalCmd = sb.ToString();
        var r = await RunShell(finalCmd);
        IntentOutput = $"$ {finalCmd}" + "\n" + (r.StdOut + r.StdErr).Trim();
        if (AdbService.ShellFailed(r))
            SetError(Strings.SysDbg_IntentFailed);
        else
            SetStatus(Strings.SysDbg_IntentSent, StatusKind.Success);
    }

    // ---------- 预设 ----------

    private async Task ApplyPresetAsync(PresetItem item, CancellationToken ct)
    {
        // 先记录每条 settings put 的原值，用于"撤销上次预设"；content insert 等无法可靠还原，跳过
        var undo = new List<KeyValuePair<string, string?>>();
        var unundoable = 0;
        foreach (var cmd in item.Commands)
        {
            var m = SettingsPutRegex().Match(cmd);
            if (!m.Success) { unundoable++; continue; }
            var old = (await RunShell($"settings get {m.Groups[1].Value} {m.Groups[2].Value}", ct)).StdOut.Trim();
            undo.Add(new KeyValuePair<string, string?>(
                $"{m.Groups[1].Value} {m.Groups[2].Value}",
                old.Length == 0 || old == "null" ? null : old));
        }
        _lastPresetUndo = undo.Count > 0 ? undo : null;

        var results = new StringBuilder();
        if (_lastPresetUndo != null)
            results.AppendLine(string.Format(Strings.SysDbg_PresetUndoHintFormat, _lastPresetUndo.Count));
        foreach (var cmd in item.Commands)
        {
            var r = await RunShell(cmd, ct);
            results.AppendLine(AdbService.ShellFailed(r)
                ? string.Format(Strings.SysDbg_ResultFailFormat, cmd, r.Combined.Trim())
                : string.Format(Strings.SysDbg_ResultOkFormat, cmd));
        }
        if (unundoable > 0)
            results.AppendLine(string.Format(Strings.SysDbg_PresetUnundoableFormat, unundoable));
        TerminalOutput = ClampText(results.ToString());
        if (_lastPresetUndo != null)
            SetStatus(string.Format(Strings.SysDbg_PresetDoneUndoableFormat, item.Label), StatusKind.Success);
        else
            Status = string.Format(Strings.SysDbg_PresetDoneFormat, item.Label);
    }

    /// <summary>撤销上次预设：把 settings 键写回原值（原来没设置的删除）。</summary>
    private async Task UndoPresetAsync()
    {
        var undo = _lastPresetUndo;
        if (undo is null || undo.Count == 0)
        {
            Status = Strings.SysDbg_UndoNothing;
            return;
        }

        var ok = 0;
        var results = new StringBuilder();
        foreach (var (key, old) in undo)
        {
            var r = old is null
                ? await RunShell($"settings delete {key}")
                : await RunShell($"settings put {key} {AdbService.ShellArg(old)}");
            if (AdbService.ShellFailed(r))
                results.AppendLine(string.Format(Strings.SysDbg_ResultFailFormat, key, r.Combined.Trim()));
            else
            {
                ok++;
                results.AppendLine(string.Format(Strings.SysDbg_UndoEntryFormat, key, old ?? "null"));
            }
        }
        _lastPresetUndo = null;
        TerminalOutput = ClampText(results.ToString());
        SetStatus(string.Format(Strings.SysDbg_UndoDoneFormat, ok, undo.Count),
            ok == undo.Count ? StatusKind.Success : StatusKind.Error);
    }

    /// <summary>限制输出长度，避免大输出把界面拖垮。</summary>
    private static string ClampText(string text) =>
        text.Length > 20000 ? text[..20000] + Strings.More_TruncatedSuffix : text;

    [GeneratedRegex(@"^settings put (\w+) (\S+) (\S+)$")]
    private static partial Regex SettingsPutRegex();

    // ---------- SELinux / ADB 持久化 / pstore / build.prop ----------

    private async Task PersistAdbAsync()
    {
        var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_ConfirmCaption,
            Strings.SysDbg_PersistAdbConfirm, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var port = PersistPort.Trim();
        var r1 = await RunShell($"setprop service.adb.tcp.port {AdbService.ShellArg(port)}");
        var r2 = await RunShell("stop adbd");
        var r3 = await RunShell("start adbd");
        if (AdbService.ShellFailed(r1) || AdbService.ShellFailed(r2) || AdbService.ShellFailed(r3))
            SetErrorFormat(Strings.SysDbg_FailedRootFormat, (r1.Combined + r2.Combined + r3.Combined).Trim());
        else
            SetStatus(string.Format(Strings.SysDbg_PersistAdbDoneFormat, port), StatusKind.Success);
    }

    private async Task ListPstoreAsync()
    {
        var r = await RunShell("ls -la /sys/fs/pstore/ 2>/dev/null");
        PstoreList = r.StdOut.Trim().Length == 0
            ? Strings.SysDbg_PstoreEmpty
            : r.Combined.Trim();
        Status = Strings.SysDbg_PstoreRefreshed;
    }

    private async Task PullPstoreAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit_pstore");
        Directory.CreateDirectory(dir);
        var ls = await AppSession.Adb.RunShellAsync("ls /sys/fs/pstore/", serial, ct);
        var names = ls.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        if (names.Count == 0) { Status = Strings.SysDbg_PstoreNothingToPull; return; }

        var ok = 0;
        foreach (var name in names)
        {
            var r = await AppSession.Adb.PullAsync(serial, $"/sys/fs/pstore/{name}", dir, ct);
            if (r.Success) ok++;
        }
        if (ok == 0)
        {
            SetError(Strings.SysDbg_PstorePullZero);
            return;
        }
        PstoreList += string.Format(Strings.SysDbg_PstorePulledFormat, ok, names.Count, dir);
        SetStatus(string.Format(Strings.SysDbg_PstoreSavedFormat, dir), StatusKind.Success);
    }

    private Task ReadPropFileAsync() => ReadPropFileAsync(PropFilePath.Trim());

    private async Task ReadPropFileAsync(string path, CancellationToken ct = default)
    {
        var r = await RunShell($"cat {AdbService.ShellArg(path)}", ct);
        if (AdbService.ShellFailed(r) && r.StdOut.Trim().Length == 0)
        {
            SetErrorFormat(Strings.SysDbg_ReadFailedFormat, r.Combined.Trim());
            return;
        }
        PropFileContent = r.StdOut;
        _propLoadedContent = r.StdOut;
        _propLoadedPath = path;
        SetStatus(string.Format(Strings.SysDbg_PropFileReadFormat, path, PropFileContent.Length), StatusKind.Success);
    }

    private async Task SavePropFileAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial
                     ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        var path = PropFilePath.Trim();

        var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_HighRiskCaption,
            string.Format(Strings.SysDbg_PropFileConfirmPathFormat, path),
            danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        // 写回前把设备上的原文件拉到电脑（时间戳命名，不覆盖）
        var backupDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AdbToolkit", "prop-backup", serial.Replace(':', '_'));
        Directory.CreateDirectory(backupDir);
        var localBackup = Path.Combine(backupDir,
            path.Trim('/').Replace('/', '_') + "." + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bak");
        Status = Strings.SysDbg_PropBackingUp;
        var pcBackup = await AppSession.Adb.PullAsync(serial, path, localBackup, ct);
        if (pcBackup.Success)
        {
            _lastPropBackupLocal = localBackup;
            SetStatus(string.Format(Strings.SysDbg_PropBackupSavedFormat, localBackup));
        }
        else
        {
            SetErrorFormat(Strings.SysDbg_PropBackupFailedFormat, pcBackup.Combined.Trim());
            return; // 备份拿不到就不写回，避免不可恢复
        }

        var tmp = Path.Combine(Path.GetTempPath(), $"adbforge_build_{Guid.NewGuid():N}.prop");
        try
        {
            await File.WriteAllTextAsync(tmp, PropFileContent.ReplaceLineEndings("\n"), ct);

            Status = Strings.SysDbg_PropRemounting;
            var rootRes = await AppSession.Adb.RunArgsAsync(["root"], serial, ct);
            if (!rootRes.Success && rootRes.Combined.Contains("production", StringComparison.OrdinalIgnoreCase))
            {
                SetErrorFormat(Strings.SysDbg_FailedRootFormat, rootRes.Combined.Trim());
                return;
            }
            await Task.Delay(2000, ct);
            var remountRes = await AppSession.Adb.RunArgsAsync(["remount"], serial, ct);
            if (!remountRes.Success && remountRes.Combined.Contains("not running as root", StringComparison.OrdinalIgnoreCase))
            {
                SetErrorFormat(Strings.SysDbg_FailedRootFormat, remountRes.Combined.Trim());
                return;
            }

            var deviceBackup = await AppSession.Adb.RunShellAsync(
                $"cp {AdbService.ShellArg(path)} {AdbService.ShellArg(path + ".bak")} 2>/dev/null", serial, ct);
            var push = await AppSession.Adb.PushAsync(serial, tmp, path, ct);
            if (!push.Success)
            {
                SetErrorFormat(Strings.SysDbg_PropFileWriteFailedFormat, push.Combined.Trim());
                return;
            }

            // 回读字节数确认真的写进去了
            var wc = await AppSession.Adb.RunShellAsync($"wc -c < {AdbService.ShellArg(path)}", serial, ct);
            var expected = new FileInfo(tmp).Length;
            var actualOk = long.TryParse(wc.StdOut.Trim(), out var actual) && actual == expected;
            if (actualOk)
                SetStatus(string.Format(Strings.SysDbg_PropFileSavedFormat, path,
                    $"{path}.bak", deviceBackup.Success ? Strings.SysDbg_BackupOk : Strings.SysDbg_BackupFailed),
                    StatusKind.Success);
            else
                SetErrorFormat(Strings.SysDbg_PropFileVerifyFailedFormat, actual);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>把上次拉到电脑的原文件推回设备（撤销本次写回）。</summary>
    private async Task RestorePropFileAsync(CancellationToken ct)
    {
        if (_lastPropBackupLocal is null || !File.Exists(_lastPropBackupLocal))
        {
            Status = Strings.SysDbg_PropNoBackup;
            return;
        }
        var serial = DeviceStore.SelectedSerial
                     ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        var path = PropFilePath.Trim();

        var confirm = Views.ConfirmWindow.Show(Strings.SysDbg_PropRestoreCaption,
            string.Format(Strings.SysDbg_PropRestoreConfirmFormat, path, _lastPropBackupLocal),
            Strings.SysDbg_PropRestore, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        await AppSession.Adb.RunAsync("root", serial, ct);
        await Task.Delay(2000, ct);
        await AppSession.Adb.RunAsync("remount", serial, ct);

        var push = await AppSession.Adb.PushAsync(serial, _lastPropBackupLocal, path, ct);
        if (push.Success)
        {
            await ReadPropFileAsync(path, ct);
            SetStatus(Strings.SysDbg_PropRestored, StatusKind.Success);
        }
        else
        {
            SetErrorFormat(Strings.SysDbg_PropFileWriteFailedFormat, push.Combined.Trim());
        }
    }

    // ---------- 终端 ----------

    private async Task RunTerminalAsync()
    {
        var cmd = TerminalCommand.Trim();
        if (cmd.Length == 0) return;
        var r = await RunShell(cmd);
        TerminalOutput = ClampText($"$ {cmd}\n{r.Combined.Trim()}\n\n{TerminalOutput}");
        TerminalHistory.Insert(0, cmd);
        while (TerminalHistory.Count > 50) TerminalHistory.RemoveAt(TerminalHistory.Count - 1);
        if (AdbService.ShellFailed(r))
            SetErrorFormat(Strings.SysDbg_CmdExitFormat, r.ExitCode);
        else
            Status = Strings.SysDbg_CmdDone;
    }
}
