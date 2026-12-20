using System.Windows;
using System.Windows.Input;
using L4D2Mods.Desktop.Behaviors;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 缩略图预览模式管理服务（ADR D8 / §6.1）：
/// 管理当前 <see cref="PreviewDisplayMode"/>、同步写入已挂载窗口的 <see cref="PreviewMode.ModeProperty"/>
/// 与 <see cref="PreviewMode.IsRevealActiveProperty"/>（按住 Alt 临时揭示隐私缩略图），
/// 并通过 <see cref="UiPreferencesStore"/> 持久化至 <c>ui_preferences.json</c>（自动兼容便携模式）。
/// </summary>
public sealed class PreviewModeService
{
    public const string ColorModeName = "Color";
    public const string SoftModeName = "Soft";
    public const string PrivacyModeName = "Privacy";

    private readonly UiPreferencesStore _preferencesStore;
    private readonly List<WeakReference<Window>> _attachedWindows = new();

    public PreviewModeService(UiPreferencesStore? preferencesStore = null)
    {
        _preferencesStore = preferencesStore ?? new UiPreferencesStore();
        CurrentMode = ParseMode(_preferencesStore.Load().PreviewMode);
    }

    public PreviewDisplayMode CurrentMode { get; private set; } = PreviewDisplayMode.Soft;

    public string CurrentModeName => FormatMode(CurrentMode);

    public bool IsRevealActive { get; private set; }

    public event Action<PreviewDisplayMode>? ModeChanged;

    public event Action<bool>? RevealStateChanged;

    public static PreviewDisplayMode ParseMode(string? modeName)
    {
        return modeName?.Trim().ToLowerInvariant() switch
        {
            "color" => PreviewDisplayMode.Color,
            "privacy" => PreviewDisplayMode.Privacy,
            _ => PreviewDisplayMode.Soft,
        };
    }

    public static string FormatMode(PreviewDisplayMode mode) =>
        mode switch
        {
            PreviewDisplayMode.Color => ColorModeName,
            PreviewDisplayMode.Privacy => PrivacyModeName,
            _ => SoftModeName,
        };

    /// <summary>
    /// 从 <see cref="UiPreferencesStore"/> 读取已保存模式并应用到所有已挂载窗口。
    /// </summary>
    public PreviewDisplayMode ApplySavedMode(Window? targetWindow = null)
    {
        if (targetWindow is not null)
        {
            AttachWindow(targetWindow);
        }

        var mode = ParseMode(_preferencesStore.Load().PreviewMode);

        Apply(mode, persist: false);
        return mode;
    }

    /// <summary>
    /// 将窗口挂载到预览模式服务：立即同步 <see cref="PreviewMode.ModeProperty"/>，
    /// 并监听 Alt 键按下/松开与窗口失焦以自动驱动隐私模式临时揭示。
    /// </summary>
    public void AttachWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        PruneDeadWindows();
        var alreadyAttached = false;
        foreach (var weak in _attachedWindows)
        {
            if (weak.TryGetTarget(out var existing) && ReferenceEquals(existing, window))
            {
                alreadyAttached = true;
                break;
            }
        }

        if (!alreadyAttached)
        {
            _attachedWindows.Add(new WeakReference<Window>(window));
            window.PreviewKeyDown += OnWindowPreviewKeyDown;
            window.PreviewKeyUp += OnWindowPreviewKeyUp;
            window.Deactivated += OnWindowDeactivated;
            window.Closed += OnWindowClosed;
        }

        PreviewMode.SetMode(window, CurrentMode);
        PreviewMode.SetIsRevealActive(window, IsRevealActive);
    }

    /// <summary>
    /// 解除窗口挂载并清理事件订阅。
    /// </summary>
    public void DetachWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.PreviewKeyDown -= OnWindowPreviewKeyDown;
        window.PreviewKeyUp -= OnWindowPreviewKeyUp;
        window.Deactivated -= OnWindowDeactivated;
        window.Closed -= OnWindowClosed;

        for (var i = _attachedWindows.Count - 1; i >= 0; i--)
        {
            if (!_attachedWindows[i].TryGetTarget(out var existing) || ReferenceEquals(existing, window))
            {
                _attachedWindows.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// 按字符串名称切换预览模式（<c>"Color"</c> | <c>"Soft"</c> | <c>"Privacy"</c>）。
    /// </summary>
    public void Apply(string? modeName, bool persist = true) =>
        Apply(ParseMode(modeName), persist);

    /// <summary>
    /// 切换预览模式、同步所有已挂载窗口根属性，并按需持久化到 <see cref="UiPreferencesStore"/>。
    /// </summary>
    public void Apply(PreviewDisplayMode mode, bool persist = true)
    {
        var previousMode = CurrentMode;
        CurrentMode = mode;

        if (mode != PreviewDisplayMode.Privacy && IsRevealActive)
        {
            SetRevealActive(false);
        }

        SyncAllWindows();

        if (persist)
        {
            try
            {
                var current = _preferencesStore.Load();
                var formatted = FormatMode(mode);
                if (!string.Equals(current.PreviewMode, formatted, StringComparison.Ordinal))
                {
                    _preferencesStore.Save(current with { PreviewMode = formatted });
                }
            }
            catch
            {
                // 偏好持久化失败时静默降级，不中断交互。
            }
        }

        if (previousMode != mode)
        {
            ModeChanged?.Invoke(mode);
        }
    }

    /// <summary>
    /// 设置隐私模式临时揭示状态（仅在 <see cref="PreviewDisplayMode.Privacy"/> 下生效）。
    /// </summary>
    public void SetRevealActive(bool active)
    {
        var effective = active && CurrentMode == PreviewDisplayMode.Privacy;
        if (IsRevealActive == effective)
        {
            return;
        }

        IsRevealActive = effective;
        SyncAllWindows();
        RevealStateChanged?.Invoke(IsRevealActive);
    }

    private void SyncAllWindows()
    {
        for (var i = _attachedWindows.Count - 1; i >= 0; i--)
        {
            if (!_attachedWindows[i].TryGetTarget(out var window))
            {
                _attachedWindows.RemoveAt(i);
                continue;
            }

            PreviewMode.SetMode(window, CurrentMode);
            PreviewMode.SetIsRevealActive(window, IsRevealActive);
        }
    }

    private void PruneDeadWindows()
    {
        for (var i = _attachedWindows.Count - 1; i >= 0; i--)
        {
            if (!_attachedWindows[i].TryGetTarget(out _))
            {
                _attachedWindows.RemoveAt(i);
            }
        }
    }

    private void OnWindowPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (CurrentMode != PreviewDisplayMode.Privacy)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt)
        {
            SetRevealActive(true);
        }
    }

    private void OnWindowPreviewKeyUp(object sender, WpfKeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt
            && !Keyboard.IsKeyDown(Key.LeftAlt)
            && !Keyboard.IsKeyDown(Key.RightAlt))
        {
            SetRevealActive(false);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (IsRevealActive)
        {
            SetRevealActive(false);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            DetachWindow(window);
        }
    }
}
