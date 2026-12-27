using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;

namespace OpenCap.App.Shell;

public enum HotkeyState
{
    Unbound,
    Active,
    InvalidFormat,
    ConflictInternal,
    ConflictSystem,
    Unsupported
}

public sealed record HotkeyDiagnostic(string Shortcut, HotkeyState State, string Message)
{
    public bool HasConflictOrError => State is HotkeyState.InvalidFormat or HotkeyState.ConflictInternal or HotkeyState.ConflictSystem;
}

/// <summary>
/// Cross-platform system tray, global hotkey (with real-time conflict &amp; reserved-key detection),
/// and dynamic window icon controller backed by <c>AwAUI.Platform.Tray</c>, <c>AwAUI.Platform.HotKeys</c>,
/// and <c>WindowImpl.SetIcon</c>.
/// </summary>
public sealed class CrossPlatformTrayController : IDisposable
{
    private readonly Action _onToggleRecord;
    private readonly Action _onTogglePause;
    private readonly Action _onShowWindow;
    private readonly Action _onQuit;

    private TrayIcon? _trayIcon;
    private NativeMenu? _trayMenu;
    private NativeMenuItem? _recordItem;
    private NativeMenuItem? _pauseItem;
    private GlobalHotKeyRegistration? _recordReg;
    private GlobalHotKeyRegistration? _pauseReg;

    private string _recordHotkey = "Ctrl+Alt+F9";
    private string _pauseHotkey = "Ctrl+Alt+F10";
    private bool _isRecording;
    private bool _isPaused;
    private string _timerText = "00:00";
    private bool _disposed;

    public string HotkeyStatus { get; private set; } = "待初始化全局快捷键";
    public HotkeyDiagnostic RecordHotkeyDiag { get; private set; } = new("Ctrl+Alt+F9", HotkeyState.Unbound, "待初始化");
    public HotkeyDiagnostic PauseHotkeyDiag { get; private set; } = new("Ctrl+Alt+F10", HotkeyState.Unbound, "待初始化");

    public CrossPlatformTrayController(
        Action onToggleRecord,
        Action onTogglePause,
        Action onShowWindow,
        Action onQuit)
    {
        _onToggleRecord = onToggleRecord;
        _onTogglePause = onTogglePause;
        _onShowWindow = onShowWindow;
        _onQuit = onQuit;
    }

    public void AttachPlatform(UIHost host)
    {
        if (_disposed) return;
        PlatformServices? platform = host.Platform;
        if (platform is null) return;

        InitializeTray(platform);
        ApplyHotkeys(platform);
        UpdateState(_isRecording, _isPaused, _timerText);
    }

    public void UpdateHotkeys(string recordHotkey, string pauseHotkey)
    {
        _recordHotkey = string.IsNullOrWhiteSpace(recordHotkey) ? "" : recordHotkey.Trim();
        _pauseHotkey = string.IsNullOrWhiteSpace(pauseHotkey) ? "" : pauseHotkey.Trim();
        if (AppHost.Platform is { } platform)
            ApplyHotkeys(platform);
        else
            EvaluateStaticDiagnosticsOnly();
    }

    public void UpdateState(bool isRecording, bool isPaused, string timerText)
    {
        _isRecording = isRecording;
        _isPaused = isPaused;
        _timerText = string.IsNullOrWhiteSpace(timerText) ? "00:00" : timerText;

        UiDispatcher.Post(() =>
        {
            if (_disposed) return;

            var icon = isRecording ? AppIconHelper.RecordingBitmap : AppIconHelper.IdleBitmap;
            try
            {
                if (icon is not null)
                    AppHost.Host?.Window?.SetIcon(icon);
            }
            catch { }

            if (_trayIcon is not null)
            {
                try
                {
                    if (icon is not null) _trayIcon.Icon = icon;
                    _trayIcon.ToolTip = isRecording
                        ? (isPaused ? $"OpenCap · 已暂停 ({_timerText})" : $"OpenCap · 正在录制 ({_timerText})")
                        : "OpenCap · 本地会议录制与纪要工作台";
                    if (OperatingSystem.IsMacOS())
                        _trayIcon.Title = isRecording ? (isPaused ? $"❚❚ {_timerText}" : $"● {_timerText}") : "";
                }
                catch { }
            }

            if (_recordItem is not null && _pauseItem is not null)
            {
                _recordItem.Text = isRecording ? $"停止录制 ({_timerText})" : "开始录制";
                _pauseItem.Text = isPaused ? "继续录制" : "暂停录制";
                _pauseItem.IsEnabled = isRecording;
                try { _trayMenu?.NotifyChanged(); } catch { }
            }
        });
    }

    private void InitializeTray(PlatformServices platform)
    {
        if (_trayIcon is not null) return;
        if (platform.Tray is not { IsSupported: true } trayProvider) return;

        try
        {
            var menu = new NativeMenu();
            _recordItem = new NativeMenuItem("开始录制", () => UiDispatcher.Post(_onToggleRecord));
            _pauseItem = new NativeMenuItem("暂停录制", () => UiDispatcher.Post(_onTogglePause)) { IsEnabled = false };
            var showItem = new NativeMenuItem("显示主窗口", () => UiDispatcher.Post(_onShowWindow));
            var quitItem = new NativeMenuItem("退出 OpenCap", () => UiDispatcher.Post(_onQuit));

            menu.Items.Add(_recordItem);
            menu.Items.Add(_pauseItem);
            menu.Items.Add(NativeMenuItem.Separator());
            menu.Items.Add(showItem);
            menu.Items.Add(quitItem);

            TrayIcon icon = trayProvider.Create();
            if (AppIconHelper.IdleBitmap is { } bmp)
                icon.Icon = bmp;
            icon.ToolTip = "OpenCap · 本地会议录制与纪要工作台";
            icon.Menu = menu;
            icon.ClickBehavior = OperatingSystem.IsMacOS()
                ? TrayIconClickBehavior.ClickOpensMenu
                : TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
            icon.Clicked += () => UiDispatcher.Post(_onShowWindow);
            icon.DoubleClicked += () => UiDispatcher.Post(_onShowWindow);
            icon.IsVisible = true;

            _trayMenu = menu;
            _trayIcon = icon;
        }
        catch
        {
            // Tray icon creation is best-effort across desktop window managers.
        }
    }

    private void EvaluateStaticDiagnosticsOnly()
    {
        RecordHotkeyDiag = ValidateStatic(_recordHotkey, _pauseHotkey, "暂停 / 继续录制");
        PauseHotkeyDiag = ValidateStatic(_pauseHotkey, _recordHotkey, "开始 / 停止录制");
        HotkeyStatus = $"{RecordHotkeyDiag.Message} · {PauseHotkeyDiag.Message}";
    }

    private void ApplyHotkeys(PlatformServices platform)
    {
        _recordReg?.Dispose(); _recordReg = null;
        _pauseReg?.Dispose(); _pauseReg = null;

        if (platform.HotKeys is not { IsSupported: true } hotKeys)
        {
            RecordHotkeyDiag = new(_recordHotkey, HotkeyState.Unsupported, "当前桌面环境不支持全局热键");
            PauseHotkeyDiag = new(_pauseHotkey, HotkeyState.Unsupported, "当前桌面环境不支持全局热键");
            HotkeyStatus = "当前平台或桌面环境暂不支持全局快捷键";
            return;
        }

        RecordHotkeyDiag = ValidateAndRegister(hotKeys, _recordHotkey, _pauseHotkey, "暂停 / 继续录制", _onToggleRecord, out _recordReg);
        PauseHotkeyDiag = ValidateAndRegister(hotKeys, _pauseHotkey, _recordHotkey, "开始 / 停止录制", _onTogglePause, out _pauseReg);

        var summary = new List<string>(2);
        if (RecordHotkeyDiag.State != HotkeyState.Unbound) summary.Add($"启停：{RecordHotkeyDiag.Message}");
        if (PauseHotkeyDiag.State != HotkeyState.Unbound) summary.Add($"暂停：{PauseHotkeyDiag.Message}");
        HotkeyStatus = summary.Count > 0 ? string.Join(" · ", summary) : "未设置全局快捷键";
    }

    private static HotkeyDiagnostic ValidateStatic(string raw, string otherRaw, string otherName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new("", HotkeyState.Unbound, "未绑定");
        if (!TryParseGlobalGesture(raw, out GlobalHotKeyGesture g))
            return new(raw, HotkeyState.InvalidFormat, $"格式无法识别（{raw}）");
        if (IsSystemReserved(g, out string reason))
            return new(raw, HotkeyState.ConflictSystem, $"与系统保留快捷键冲突（{reason}）");
        if (!string.IsNullOrWhiteSpace(otherRaw) && TryParseGlobalGesture(otherRaw, out GlobalHotKeyGesture og) && g.Equals(og))
            return new(raw, HotkeyState.ConflictInternal, $"与「{otherName}」快捷键重复");
        return new(raw, HotkeyState.Active, $"{raw} 格式正常");
    }

    private static HotkeyDiagnostic ValidateAndRegister(
        GlobalHotKeyService hotKeys,
        string raw,
        string otherRaw,
        string otherName,
        Action callback,
        out GlobalHotKeyRegistration? registration)
    {
        registration = null;
        if (string.IsNullOrWhiteSpace(raw))
            return new("", HotkeyState.Unbound, "未绑定");

        if (!TryParseGlobalGesture(raw, out GlobalHotKeyGesture gesture))
            return new(raw, HotkeyState.InvalidFormat, $"无法解析「{raw}」，请重新按下组合键");

        if (!string.IsNullOrWhiteSpace(otherRaw)
            && TryParseGlobalGesture(otherRaw, out GlobalHotKeyGesture otherGesture)
            && gesture.Equals(otherGesture))
        {
            return new(raw, HotkeyState.ConflictInternal, $"冲突：与「{otherName}」相同");
        }

        if (IsSystemReserved(gesture, out string reservedReason))
            return new(raw, HotkeyState.ConflictSystem, $"系统保留键冲突（{reservedReason}），建议更换");

        try
        {
            registration = hotKeys.Register(gesture, () => UiDispatcher.Post(callback));
            return new(raw, HotkeyState.Active, $"{raw} 已生效 ✓");
        }
        catch (Exception ex)
        {
            string detail = ex.Message.Contains("register", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase)
                ? "已被系统或其他应用占用"
                : ex.Message;
            return new(raw, HotkeyState.ConflictSystem, $"注册冲突：{detail}");
        }
    }

    public static bool IsSystemReserved(GlobalHotKeyGesture gesture, out string reason)
    {
        KeyModifiers m = gesture.Modifiers;
        PhysicalKey k = gesture.Key;
        if (OperatingSystem.IsMacOS())
        {
            if (m == KeyModifiers.Meta && k is PhysicalKey.KeyQ or PhysicalKey.KeyW or PhysicalKey.KeyH or PhysicalKey.KeyM or PhysicalKey.Space or PhysicalKey.Tab)
            {
                reason = "macOS 系统全局快捷键";
                return true;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            if ((m == KeyModifiers.Alt && k == PhysicalKey.F4)
                || (m == KeyModifiers.Meta && k is PhysicalKey.KeyL or PhysicalKey.KeyD or PhysicalKey.Tab)
                || (m == (KeyModifiers.Control | KeyModifiers.Alt) && k == PhysicalKey.Delete))
            {
                reason = "Windows 系统全局快捷键";
                return true;
            }
        }

        reason = "";
        return false;
    }

    public static bool TryParseGlobalGesture(string text, out GlobalHotKeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        ShortcutPlatform plat = OperatingSystem.IsMacOS() ? ShortcutPlatform.Mac : ShortcutPlatform.Other;
        if (ShortcutFormatter.TryParse(text, plat, out KeyGesture parsed) && parsed.Key != PhysicalKey.Unknown)
        {
            gesture = new GlobalHotKeyGesture(parsed.Key, parsed.Modifiers);
            return true;
        }

        // Manual fallback for common strings like "Ctrl+Alt+F9"
        KeyModifiers mods = KeyModifiers.None;
        PhysicalKey key = PhysicalKey.Unknown;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string tok = raw.ToUpperInvariant();
            switch (tok)
            {
                case "CTRL" or "CONTROL" or "⌃": mods |= KeyModifiers.Control; break;
                case "ALT" or "OPTION" or "OPT" or "⌥": mods |= KeyModifiers.Alt; break;
                case "SHIFT" or "⇧": mods |= KeyModifiers.Shift; break;
                case "CMD" or "META" or "SUPER" or "WIN" or "⌘": mods |= KeyModifiers.Meta; break;
                default:
                    if (tok.Length == 1 && tok[0] is >= 'A' and <= 'Z'
                        && Enum.TryParse("Key" + tok, out PhysicalKey letter))
                        key = letter;
                    else if (tok.Length == 1 && tok[0] is >= '0' and <= '9'
                        && Enum.TryParse("Digit" + tok, out PhysicalKey digit))
                        key = digit;
                    else if (Enum.TryParse(tok, ignoreCase: true, out PhysicalKey parsedKey))
                        key = parsedKey;
                    break;
            }
        }

        if (key == PhysicalKey.Unknown) return false;
        gesture = new GlobalHotKeyGesture(key, mods);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _recordReg?.Dispose(); } catch { }
        try { _pauseReg?.Dispose(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        _recordReg = null;
        _pauseReg = null;
        _trayIcon = null;
    }
}
