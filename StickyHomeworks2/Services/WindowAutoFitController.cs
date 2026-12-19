using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using StickyHomeworks.Models;
using Screen = System.Windows.Forms.Screen;

namespace StickyHomeworks.Services;

/// <summary>
/// 展开模式下的「自动适应屏幕」控制器。
/// <para>
/// 内容超出窗口/屏幕可用高度时，保持窗口贴边一侧不动、向屏幕内侧加宽；
/// 内容变少后自动复原到用户基准；窗口越界时任何时候都夹回工作区。
/// 手动调整后暂停内容驱动的扩宽与复原，下一次内容变化（或重启）后恢复。
/// </para>
/// </summary>
public sealed class WindowAutoFitController : IDisposable
{
    private const double DebounceMilliseconds = 200;
    private const double MaxWidthRatio = AutoFitCalculator.DefaultMaxWidthRatio;
    private const double ExpectedRectTolerance = 1.5;

    private readonly Window _window;
    private readonly ListView _list;
    private readonly SettingsService _settingsService;
    private readonly ProfileService _profileService;
    private readonly Func<bool> _isExpanded;
    private readonly Func<bool> _isUnlocked;
    private readonly ILogger _logger;
    private readonly DispatcherTimer _timer;
    private readonly AutoFitState _state = new();
    private readonly Dictionary<Homework, ObservableCollection<string>> _tagSubscriptions = new();

    private readonly PropertyChangedEventHandler _homeworkHandler;
    private readonly NotifyCollectionChangedEventHandler _tagsHandler;

    private PropertyChangedEventHandler? _settingsHandler;
    private PropertyChangedEventHandler? _settingsServiceHandler;
    private PropertyChangedEventHandler? _profileHandler;
    private NotifyCollectionChangedEventHandler? _homeworksHandler;

    private AutoFitRect? _expectedRect;
    private bool _applying;
    private bool _userDragging;
    private bool _disposed;

    public WindowAutoFitController(
        Window window,
        ListView list,
        SettingsService settingsService,
        ProfileService profileService,
        Func<bool> isExpanded,
        Func<bool> isUnlocked,
        ILogger logger)
    {
        _window = window;
        _list = list;
        _settingsService = settingsService;
        _profileService = profileService;
        _isExpanded = isExpanded;
        _isUnlocked = isUnlocked;
        _logger = logger;

        _homeworkHandler = OnHomeworkPropertyChanged;
        _tagsHandler = OnTagsCollectionChanged;

        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(DebounceMilliseconds),
            DispatcherPriority.Background,
            OnTimerTick,
            window.Dispatcher);

        _window.LocationChanged += OnWindowLocationChanged;
        _window.SizeChanged += OnWindowSizeChanged;

        _settingsServiceHandler = OnSettingsServicePropertyChanged;
        _settingsService.PropertyChanged += _settingsServiceHandler;
        SubscribeSettings();

        _profileHandler = OnProfileServicePropertyChanged;
        _profileService.PropertyChanged += _profileHandler;
        AttachProfile();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>用户基准窗口矩形（不含自动扩宽产生的临时偏移）。</summary>
    public AutoFitRect? Baseline => _state.Baseline;

    /// <summary>是否因手动调整而暂停了内容驱动的扩宽/复原。</summary>
    public bool IsPaused => _state.IsPaused;

    /// <summary>
    /// 以程序方式应用窗口矩形（启动、展开切换、从设置恢复位置），并把它记为新的用户基准。
    /// </summary>
    public void ApplyProgrammaticRect(AutoFitRect rect)
    {
        if (_disposed)
            return;

        _applying = true;
        try
        {
            ApplyRect(rect);
            _window.UpdateLayout();
            var actual = CurrentRect();
            _state.ResetBaseline(actual);
            _expectedRect = actual;
        }
        finally
        {
            _applying = false;
        }

        RequestApply();
    }

    /// <summary>把窗口复原到用户基准（不做内容驱动的扩宽），用于折叠前或关闭自动适配时。</summary>
    public void RestoreBaseline()
    {
        if (_disposed || _state.Baseline is not { } baseline)
            return;

        _applying = true;
        try
        {
            var workArea = GetWorkArea(baseline);
            var target = AutoFitCalculator.ClampToWorkArea(baseline, workArea);
            ApplyRect(target);
            SetVerticalScrollFallback(false);
            _window.UpdateLayout();
            _expectedRect = CurrentRect();
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>内容或布局相关设置发生变化：恢复自动适配并重新计算。</summary>
    public void NotifyContentChanged()
    {
        if (_disposed)
            return;

        _state.NotifyContentChanged();
        RequestApply();
    }

    /// <summary>展开/折叠状态变化后重新计算（不会解除手动暂停）。</summary>
    public void NotifyExpandedChanged() => RequestApply();

    /// <summary>用户开始拖动窗口。</summary>
    public void BeginUserDrag() => _userDragging = true;

    /// <summary>用户结束拖动窗口：当前矩形成为新基准并暂停自动适配。</summary>
    public void EndUserDrag()
    {
        _userDragging = false;
        if (_disposed)
            return;

        var current = CurrentRect();
        var workArea = GetWorkArea(current);
        _state.NotifyManualAdjust(current, workArea);
        _logger.LogInformation("自动适配: 用户手动调整窗口，暂停内容驱动的扩宽/复原 Left={Left:F1} Top={Top:F1} Width={Width:F1} Height={Height:F1}",
            current.Left, current.Top, current.Width, current.Height);
        RequestApply();
    }

    /// <summary>请求一次（防抖后的）自动适配。</summary>
    public void RequestApply()
    {
        if (_disposed)
            return;

        _timer.Stop();
        _timer.Start();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _timer.Stop();

        _window.LocationChanged -= OnWindowLocationChanged;
        _window.SizeChanged -= OnWindowSizeChanged;

        if (_settingsServiceHandler != null)
            _settingsService.PropertyChanged -= _settingsServiceHandler;
        UnsubscribeSettings();

        if (_profileHandler != null)
            _profileService.PropertyChanged -= _profileHandler;
        DetachProfile();

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    // ------------------------------------------------------------------
    // 计算与应用
    // ------------------------------------------------------------------

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_disposed)
            return;

        if (IsUserInteracting())
        {
            // 拖动/缩放过程中不干预，等松手后再校正。
            RequestApply();
            return;
        }

        Apply();
    }

    private void Apply()
    {
        if (_disposed)
            return;

        if (!_isExpanded())
        {
            // 折叠贴纸模式保持原有行为，只确保不残留纵向滚动兜底。
            SetVerticalScrollFallback(false);
            return;
        }

        if (_window.WindowState != WindowState.Normal)
            return;

        var current = CurrentRect();
        if (_state.Baseline == null)
            _state.ResetBaseline(current);

        var workArea = GetWorkArea(current);
        var baselineBefore = _state.Baseline!.Value;

        _applying = true;
        try
        {
            // 窗口横向固定开销（边框、左右边距等）每次按已稳定布局实测：候选宽度要按它对齐到真正的整列门槛，
            // 否则「基准 + 一列」会漏掉门槛（如 489.5 + 490 = 979.5 仍差 16 才够两列）而过度扩到 70% 上限。
            var horizontalChrome = GetHorizontalChrome();
            var result = _state.Resolve(
                workArea,
                _settingsService.Settings.IsAutoFitEnabled,
                GetColumnStep(),
                MaxWidthRatio,
                ContentFitsAtWidth,
                horizontalChrome);

            // 结果与现状一致（矩形和纵向滚动都没变）→ 直接短路：不设值、不强制布局。
            // 否则每次无意义的 Apply 都会触发重排（也是闪的另一种来源）。
            var currentRect = CurrentRect();
            if (result.Window.ApproximatelyEquals(currentRect) && result.NeedsVerticalScroll == IsVerticalScrollFallbackEnabled())
            {
                _expectedRect = currentRect;
                return;
            }

            ApplyRect(result.Window);
            SetVerticalScrollFallback(result.NeedsVerticalScroll);
            _window.UpdateLayout();
            _expectedRect = CurrentRect();

            if (!result.IsRestored || result.NeedsVerticalScroll || result.WasClamped)
            {
                _logger.LogInformation(
                    "自动适配: 基准 {BaseWidth:F1}x{BaseHeight:F1}@({BaseLeft:F1},{BaseTop:F1}) -> 目标 {Width:F1}x{Height:F1}@({Left:F1},{Top:F1}) 复原={Restored} 纵向滚动={Scroll} 夹回工作区={Clamped} 暂停={Paused}",
                    baselineBefore.Width, baselineBefore.Height, baselineBefore.Left, baselineBefore.Top,
                    result.Window.Width, result.Window.Height, result.Window.Left, result.Window.Top,
                    result.IsRestored, result.NeedsVerticalScroll, result.WasClamped, _state.IsPaused);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "自动适应屏幕失败");
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// 判断候选窗口宽度下作业内容是否全部可见。
    /// 只临时改列表宽度做纯测量（不改 Window.Width/Left）：把候选窗口宽换算为列表宽后，
    /// 在当前窗口里量一次，结束后还原 —— 桌面合成器不会看到窗口尺寸的中间态（不会闪）。
    /// </summary>
    private bool ContentFitsAtWidth(double windowWidth)
    {
        var scale = _settingsService.Settings.Scale > 0 ? _settingsService.Settings.Scale : 1d;
        var chrome = GetHorizontalChrome();

        var candidateListWidth = Math.Max(1d, (windowWidth - chrome) / scale);
        var previousWidth = _list.Width;
        try
        {
            _list.Width = candidateListWidth;
            _window.UpdateLayout();
            _list.UpdateLayout();
            _window.UpdateLayout();

            var scrollViewer = FindListScrollViewer();
            if (scrollViewer == null)
                return true;

            var viewportWidth = scrollViewer.ViewportWidth;
            var viewportHeight = scrollViewer.ViewportHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0)
                return true;

            var fits = scrollViewer.ExtentWidth <= viewportWidth + AutoFitCalculator.Tolerance
                       && scrollViewer.ExtentHeight <= viewportHeight + AutoFitCalculator.Tolerance;

            // 再用内容宿主自身的期望尺寸交叉验证一次：
            // 无论 ScrollViewer 用有限还是无限高度测量子元素，面板返回的期望尺寸都能反映真实溢出。
            if (fits && scrollViewer.Content is UIElement host)
            {
                var desired = host.DesiredSize;
                if (!double.IsInfinity(desired.Width) && !double.IsInfinity(desired.Height)
                    && (desired.Width > viewportWidth + AutoFitCalculator.Tolerance
                        || desired.Height > viewportHeight + AutoFitCalculator.Tolerance))
                {
                    fits = false;
                }
            }

            _logger.LogDebug(
                "自动适配: 候选宽度 {Width:F1}（列表宽 {ListWidth:F1}）视口 {VW:F1}x{VH:F1} 内容 {EW:F1}x{EH:F1} 放得下={Fits}",
                windowWidth, candidateListWidth, viewportWidth, viewportHeight, scrollViewer.ExtentWidth, scrollViewer.ExtentHeight, fits);

            return fits;
        }
        finally
        {
            if (double.IsNaN(previousWidth))
                _list.ClearValue(FrameworkElement.WidthProperty);
            else
                _list.Width = previousWidth;
            _window.UpdateLayout();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>
    /// 一次性把窗口移动到目标矩形。
    /// 不能分别给 Width / Left 赋值：那会让窗口先以旧位置变大、再挪过去（或反过来），
    /// 中间那一帧就是用户看到的「闪一下」。改为单次 SetWindowPos，位置和尺寸同时生效；
    /// WPF 收到 WM_MOVE / WM_SIZE 后会自动把 Left/Top/Width/Height 同步成新值。
    /// </summary>
    private void ApplyRect(AutoFitRect rect)
    {
        if (CurrentRect().ApproximatelyEquals(rect, 0.01))
            return;

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var source = PresentationSource.FromVisual(_window);
            var m11 = source?.CompositionTarget?.TransformToDevice.M11 ?? 1d;
            var m22 = source?.CompositionTarget?.TransformToDevice.M22 ?? 1d;
            SetWindowPos(hwnd, IntPtr.Zero,
                (int)Math.Round(rect.Left * m11), (int)Math.Round(rect.Top * m22),
                (int)Math.Round(rect.Width * m11), (int)Math.Round(rect.Height * m22),
                SwpNoZOrder | SwpNoActivate);
            return;
        }

        // 还没有 HWND（窗口尚未显示）时退回属性赋值。
        if (!double.IsNaN(rect.Width) && Math.Abs(_window.Width - rect.Width) > 0.01)
            _window.Width = rect.Width;
        if (!double.IsNaN(rect.Height) && Math.Abs(_window.Height - rect.Height) > 0.01)
            _window.Height = rect.Height;
        if (!double.IsNaN(rect.Left) && Math.Abs(_window.Left - rect.Left) > 0.01)
            _window.Left = rect.Left;
        if (!double.IsNaN(rect.Top) && Math.Abs(_window.Top - rect.Top) > 0.01)
            _window.Top = rect.Top;
    }

    private bool IsVerticalScrollFallbackEnabled()
        => _list.GetValue(ScrollViewer.VerticalScrollBarVisibilityProperty) is ScrollBarVisibility visibility
           && visibility == ScrollBarVisibility.Auto;

    private void SetVerticalScrollFallback(bool needs)
    {
        var target = needs ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (_list.GetValue(ScrollViewer.VerticalScrollBarVisibilityProperty) is ScrollBarVisibility current && current == target)
            return;

        _list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, target);
    }

    private AutoFitRect CurrentRect()
    {
        var width = double.IsNaN(_window.Width) ? _window.ActualWidth : _window.Width;
        var height = double.IsNaN(_window.Height) ? _window.ActualHeight : _window.Height;
        var left = double.IsNaN(_window.Left) ? 0d : _window.Left;
        var top = double.IsNaN(_window.Top) ? 0d : _window.Top;
        return new AutoFitRect(left, top, width, height);
    }

    /// <summary>
    /// 窗口横向固定开销（DIP）：窗口实际宽度减去列表缩放后的实际宽度。
    /// 只在布局已稳定时调用（候选测量开始前）；返回无效值时按 0 处理。
    /// </summary>
    private double GetHorizontalChrome()
    {
        var scale = _settingsService.Settings.Scale > 0 ? _settingsService.Settings.Scale : 1d;
        var chrome = _window.ActualWidth - _list.ActualWidth * scale;
        return double.IsNaN(chrome) || double.IsInfinity(chrome) || chrome < 0 ? 0d : chrome;
    }

    private double GetColumnStep()
    {
        var settings = _settingsService.Settings;
        var itemWidth = settings.MaxPanelWidth > 0 ? settings.MaxPanelWidth : 350d;
        var scale = settings.Scale > 0 ? settings.Scale : 1d;
        var step = itemWidth * scale;
        return step > 1d ? step : 100d;
    }

    private AutoFitRect GetWorkArea(AutoFitRect reference)
    {
        var dpi = GetDpiScale();
        var areas = Screen.AllScreens
            .Select(screen =>
            {
                var area = screen.WorkingArea;
                return new AutoFitRect(area.Left / dpi, area.Top / dpi, area.Width / dpi, area.Height / dpi);
            })
            .ToList();

        var fallback = areas.Count > 0
            ? areas[0]
            : new AutoFitRect(0d, 0d, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);

        return AutoFitCalculator.SelectWorkArea(reference, areas, fallback);
    }

    private double GetDpiScale()
    {
        var source = PresentationSource.FromVisual(_window);
        var scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1d;
        return scale > 0 && !double.IsNaN(scale) && !double.IsInfinity(scale) ? scale : 1d;
    }

    /// <summary>
    /// 广度优先找到作业列表自身的 ScrollViewer（模板里的那个，而不是作业条目内部的）。
    /// </summary>
    private ScrollViewer? FindListScrollViewer()
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(_list);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is ScrollViewer scrollViewer)
                    return scrollViewer;
                queue.Enqueue(child);
            }
        }

        return null;
    }

    private bool IsUserInteracting()
        => _userDragging || Mouse.LeftButton == MouseButtonState.Pressed;

    // ------------------------------------------------------------------
    // 事件接线
    // ------------------------------------------------------------------

    private void OnWindowLocationChanged(object? sender, EventArgs e) => HandleWindowRectChanged();

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => HandleWindowRectChanged();

    private void HandleWindowRectChanged()
    {
        if (_disposed || _applying)
            return;

        var current = CurrentRect();
        if (_expectedRect.HasValue && current.ApproximatelyEquals(_expectedRect.Value, ExpectedRectTolerance))
            return;

        if (IsUserInteracting())
        {
            // 拖动/缩放过程中先不处理，松手后再校正。
            RequestApply();
            return;
        }

        var workArea = GetWorkArea(current);

        if (_isUnlocked())
        {
            // 用户手动移动或缩放：当前矩形成为新基准，并暂停内容驱动的扩宽/复原。
            _state.NotifyManualAdjust(current, workArea);
            _logger.LogDebug("自动适配: 检测到手动调整，暂停内容驱动的扩宽/复原");
        }
        else if (_state.Baseline is { } baseline)
        {
            // 外部变化（例如显示设置变化）：保留用户基准，只把它夹回新的工作区。
            _state.ResetBaseline(AutoFitCalculator.ClampToWorkArea(baseline, workArea));
        }

        RequestApply();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => NotifyContentChanged();

    private void OnSettingsServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsService.Settings))
            return;

        UnsubscribeSettings();
        SubscribeSettings();
        NotifyContentChanged();
    }

    private void SubscribeSettings()
    {
        _settingsHandler = OnSettingsPropertyChanged;
        _settingsService.Settings.PropertyChanged += _settingsHandler;
    }

    private void UnsubscribeSettings()
    {
        if (_settingsHandler == null)
            return;

        _settingsService.Settings.PropertyChanged -= _settingsHandler;
        _settingsHandler = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Settings.MaxPanelWidth):
            case nameof(Settings.Scale):
            case nameof(Settings.IsAutoFitEnabled):
                NotifyContentChanged();
                break;
        }
    }

    private void OnProfileServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProfileService.Profile))
            return;

        AttachProfile();
        NotifyContentChanged();
    }

    private void AttachProfile()
    {
        DetachProfile();

        _homeworksHandler = OnHomeworksCollectionChanged;
        _profileService.Profile.Homeworks.CollectionChanged += _homeworksHandler;

        foreach (var homework in _profileService.Profile.Homeworks)
            AttachHomework(homework);
    }

    private void DetachProfile()
    {
        if (_homeworksHandler != null)
        {
            _profileService.Profile.Homeworks.CollectionChanged -= _homeworksHandler;
            _homeworksHandler = null;
        }

        foreach (var homework in _tagSubscriptions.Keys.ToList())
            DetachHomework(homework);
    }

    private void AttachHomework(Homework homework)
    {
        if (_tagSubscriptions.ContainsKey(homework))
            return;

        homework.PropertyChanged += _homeworkHandler;
        homework.Tags.CollectionChanged += _tagsHandler;
        _tagSubscriptions[homework] = homework.Tags;
    }

    private void DetachHomework(Homework homework)
    {
        if (!_tagSubscriptions.TryGetValue(homework, out var tags))
            return;

        homework.PropertyChanged -= _homeworkHandler;
        tags.CollectionChanged -= _tagsHandler;
        _tagSubscriptions.Remove(homework);
    }

    private void OnHomeworksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (var homework in e.OldItems.OfType<Homework>())
                DetachHomework(homework);
        }

        if (e.NewItems != null)
        {
            foreach (var homework in e.NewItems.OfType<Homework>())
                AttachHomework(homework);
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var homework in _tagSubscriptions.Keys.ToList())
                DetachHomework(homework);
            foreach (var homework in _profileService.Profile.Homeworks)
                AttachHomework(homework);
        }

        NotifyContentChanged();
    }

    private void OnHomeworkPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is Homework homework && e.PropertyName == nameof(Homework.Tags)
            && _tagSubscriptions.TryGetValue(homework, out var oldTags)
            && !ReferenceEquals(oldTags, homework.Tags))
        {
            oldTags.CollectionChanged -= _tagsHandler;
            homework.Tags.CollectionChanged += _tagsHandler;
            _tagSubscriptions[homework] = homework.Tags;
        }

        NotifyContentChanged();
    }

    private void OnTagsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => NotifyContentChanged();
}