using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using ClassIsland.Shared.Enums;
using ElysiaFramework;
using MaterialDesignThemes.Wpf;
using Microsoft.Xaml.Behaviors;
using StickyHomeworks.Behaviors;
using StickyHomeworks.Models;
using StickyHomeworks.Services;
using StickyHomeworks.ViewModels;
using StickyHomeworks.Views;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Threading;
using Stfu.Linq;
using DataFormats = System.Windows.DataFormats;
using DragEventArgs = System.Windows.DragEventArgs;
using H.NotifyIcon;
using Microsoft.Extensions.Logging;

namespace StickyHomeworks;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; set; } = new MainViewModel();

    public ProfileService ProfileService { get; }

    public SettingsService SettingsService { get; }

    public TimeMachineService TimeMachineService { get; }

    public event EventHandler? OnHomeworkEditorUpdated;

    private DispatcherTimer _setBottomTimer;
    private readonly WindowAutoFitController _autoFit;
    private readonly PropertyChangedEventHandler _viewModelAutoFitHandler;
    private readonly WindowFocusObserverService _focusObserverService;
    private readonly ClassIslandIpcService? _classIslandIpcService;
    private readonly PropertyChangedEventHandler _settingsClassIslandIpcPropertyChanged;
    private readonly ILogger<MainWindow> _logger;

    public MainWindow(ProfileService profileService,
                      SettingsService settingsService,
                      WindowFocusObserverService focusObserverService,
                      ILogger<MainWindow> logger)
    {
        _logger = logger;
        ProfileService = profileService;
        SettingsService = settingsService;
        TimeMachineService = AppEx.GetService<TimeMachineService>();
        _focusObserverService = focusObserverService;
        InitializeComponent();
        _autoFit = new WindowAutoFitController(this, MainListView, SettingsService, ProfileService,
            () => ViewModel.IsExpanded, () => ViewModel.IsUnlocked, _logger);
        _viewModelAutoFitHandler = ViewModelOnPropertyChangedForAutoFit;
        ViewModel.PropertyChanged += _viewModelAutoFitHandler;
        _focusObserverService.FocusChanged += FocusObserverServiceOnFocusChanged;
        ViewModel.PropertyChanged += ViewModelOnPropertyChanged;
        ViewModel.PropertyChanging += ViewModelOnPropertyChanging;
        this.StateChanged += OnWindowStateChanged;
        DataContext = this;
        this.TrayIconView.TrayRightMouseUp += TrayIconView_TrayMouseRightClick;

        _classIslandIpcService = AppEx.GetService<ClassIslandIpcService>();
        _settingsClassIslandIpcPropertyChanged = SettingsOnPropertyChangedForClassIslandIpc;
        if (_classIslandIpcService != null)
        {
            _classIslandIpcService.ClassStateChanged += OnClassStateChanged;
            SettingsService.Settings.PropertyChanged += _settingsClassIslandIpcPropertyChanged;
        }
    }

    private void SettingsOnPropertyChangedForClassIslandIpc(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Settings.IsClassIslandIpcEnabled) || _classIslandIpcService == null)
            return;
        _ = SettingsService.Settings.IsClassIslandIpcEnabled
            ? _classIslandIpcService.ConnectAsync()
            : Task.Run(_classIslandIpcService.Disconnect);
    }

    private void OnClassStateChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            var ipcService = AppEx.GetService<ClassIslandIpcService>();
            var settings = SettingsService.Settings;
            if (ipcService == null || !settings.IsClassIslandIpcEnabled) return;
            
            // 使用 TimeState 判断是否在上课
            var isInClass = ipcService.CurrentState == TimeState.OnClass;
            var currentSubjectAction = settings.ClassIslandSubjects.FirstOrDefault(s => s.Name == ipcService.CurrentSubjectName);
            var previousSubjectAction = settings.ClassIslandSubjects.FirstOrDefault(s => s.Name == ipcService.PreviousSubjectName);
            
            bool shouldHide;
            if (isInClass)
            {
                // 上课时：检查当前科目是否被监控
                if (currentSubjectAction == null || !currentSubjectAction.IsMonitored)
                {
                    return;
                }
                
                // 0=隐藏, 1=显示, 2=隐藏&下课显示, 3=显示&下课隐藏
                var mode = currentSubjectAction.ActionMode;
                if (mode == 0 || mode == 2) shouldHide = true;
                else if (mode == 1 || mode == 3) shouldHide = false;
                else return;
            }
            else
            {
                // 下课/放学/课间：检查之前科目是否被监控
                if (previousSubjectAction == null || !previousSubjectAction.IsMonitored)
                {
                    return;
                }
                
                // 0=隐藏→下课显示, 1=显示→下课隐藏, 2=隐藏→下课显示, 3=显示→下课隐藏
                var mode = previousSubjectAction.ActionMode;
                if (mode == 0 || mode == 2) shouldHide = false;
                else if (mode == 1 || mode == 3) shouldHide = true;
                else return;
            }
            
            if (shouldHide && settings.IsMainWindowVisible)
            {
                _logger.LogDebug("课程状态变更: 隐藏窗口 (科目={Subject})", ipcService.CurrentSubjectName);
                settings.IsMainWindowVisible = false;
                Hide();
            }
            else if (!shouldHide && !settings.IsMainWindowVisible)
            {
                _logger.LogDebug("课程状态变更: 显示窗口 (科目={Subject})", ipcService.PreviousSubjectName);
                settings.IsMainWindowVisible = true;
                Show();
                Activate();
            }
        });
    }

    private void FocusObserverServiceOnFocusChanged(object? sender, EventArgs e)
    {
        if (!ViewModel.IsDrawerOpened)
            return;
        try
        {
            var hWnd = NativeWindowHelper.GetForegroundWindow();
            NativeWindowHelper.GetWindowThreadProcessId(hWnd, out var id);
            using var proc = Process.GetProcessById(id);
            if (proc.Id != Environment.ProcessId &&
                !new List<string>(["ctfmon", "textinputhost", "chsime"]).Contains(proc.ProcessName.ToLower()))
            {
                Dispatcher.Invoke(() => ExitEditingMode());
            }
        }
        catch
        {
            // ignored
        }
    }

    private void ViewModelOnPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.SelectedHomework) && !ViewModel.IsUpdatingHomeworkSubject)
        {
            ExitEditingMode(true);
        }
    }

    private void ViewModelOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.SelectedListBoxItem))
        {
            RepositionEditingWindow();
        }
        if (e.PropertyName == nameof(ViewModel.SelectedHomework) && !ViewModel.IsUpdatingHomeworkSubject)
        {
            ExitEditingMode(false);
        }
        if (e.PropertyName == nameof(ViewModel.IsFrozen) && ViewModel.IsFrozen)
        {
            ExitEditingMode(false);
            MainListView.SelectedIndex = -1;
            ViewModel.SelectedHomework = null;
            ViewModel.SelectedListBoxItem = null;
        }
    }
    private void ViewModelOnPropertyChangedForAutoFit(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.IsExpanded))
        {
            _autoFit.NotifyExpandedChanged();
        }
    }
    

    private void ExitEditingMode(bool hard=true)
    {
        if (ViewModel.IsCreatingMode)
        {
            ViewModel.IsCreatingMode = false;
            return;
        }
        if (hard)
            MainListView.SelectedIndex = -1;
        ViewModel.IsDrawerOpened = false;

        // 先把编辑框里的正文写回模型，再落盘。
        // 否则正文还留在 RichTextBox 里，写进 Profile.json 的是旧内容。
        var editWindow = AppEx.GetService<HomeworkEditWindow>();
        if (editWindow.IsOpened)
            editWindow.FlushEditingToModel();
        editWindow.TryClose();

        AppEx.GetService<ProfileService>().SaveProfile();
        // 仅在 hard=true 且不在还原状态时才触发备份
        if (hard && !TimeMachineService.IsRestoring)
        {
            TimeMachineService.CreateBackup(MainListView);
        }
        _logger.LogTrace("退出编辑模式: Hard={Hard}", hard);
    }

    private void SetPos()
    {
        GetCurrentDpi(out var dpi, out _);
        // 通过自动适配控制器应用：它会把这次位置记为用户基准，随后把越界窗口夹回工作区。
        _autoFit.ApplyProgrammaticRect(new AutoFitRect(
            SettingsService.Settings.WindowX / dpi,
            SettingsService.Settings.WindowY / dpi,
            SettingsService.Settings.WindowWidth / dpi,
            SettingsService.Settings.WindowHeight / dpi));
    }

    private void SavePos()
    {
        GetCurrentDpi(out var dpi, out _);
        // 只保存用户基准，避免把自动扩宽产生的临时宽度写进设置。
        var baseline = _autoFit.Baseline ?? new AutoFitRect(Left, Top, Width, Height);
        SettingsService.Settings.WindowX = baseline.Left * dpi;
        SettingsService.Settings.WindowY = baseline.Top * dpi;
        if (ViewModel.IsExpanded)
        {
            SettingsService.Settings.WindowWidth = baseline.Width * dpi;
            SettingsService.Settings.WindowHeight = baseline.Height * dpi;
        }
    }

    protected override void OnInitialized(EventArgs e)
    {
        var expired = SettingsService.Settings.Autooutwork
            ? ProfileService.CleanupOutdated()
            : new List<Homework>();

        ViewModel.ExpiredHomeworks = ProfileService.Profile.ExpiredHomeworks.ToList();
        ViewModel.CanRecoverExpireHomework = ViewModel.ExpiredHomeworks.Count > 0;

        if (expired.Count > 0)
        {
            ViewModel.SnackbarMessageQueue.Enqueue(
                $"清除了{expired.Count}条过期的作业。",
                "恢复",
                (o) => RecoverExpiredHomework(),
                null,
                false,
                false,
                TimeSpan.FromSeconds(30)
            );
        }

        base.OnInitialized(e);
    }

    //全屏或最大化处理
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
      
        if (WindowState != WindowState.Minimized &&
            ViewModel.IsUnlocked) 
        {
            if (WindowState != WindowState.Normal)
            {
                SetPos(); 
                WindowState = WindowState.Normal;
            }
        }
    }

    private void RecoverExpiredHomework()
    {
        if (!ViewModel.CanRecoverExpireHomework)
            return;

        var rm = ProfileService.RecoverExpiredHomeworks();
        ViewModel.ExpiredHomeworks = ProfileService.Profile.ExpiredHomeworks.ToList();
        ViewModel.CanRecoverExpireHomework = ViewModel.ExpiredHomeworks.Count > 0;
        if (rm.Count == 0)
            return;

        var details = string.Join(", ", rm.Select(h => h.Subject ?? "(无科目)"));
        _logger.LogInformation("恢复 {Count} 条过期作业: {Details}", rm.Count, details);
        ViewModel.SnackbarMessageQueue.Enqueue($"已恢复 {rm.Count} 条过期的作业（截止日期已改为今天）。");
    }

    protected override void OnContentRendered(EventArgs e)
    {
        SetBottom();
        SetPos();
        AppEx.GetService<HomeworkEditWindow>().EditingFinished += OnEditingFinished;
        AppEx.GetService<HomeworkEditWindow>().SubjectChanged += OnSubjectChanged;
        base.OnContentRendered(e);
    }

    private void OnSubjectChanged(object? sender, EventArgs e)
    {
        if (ViewModel.IsUpdatingHomeworkSubject)
            return;
        if (ViewModel.SelectedHomework == null)
            return;
        if (!ViewModel.IsDrawerOpened)
            return;
        ViewModel.IsUpdatingHomeworkSubject = true;
        var s = ViewModel.SelectedHomework;
        ProfileService.Profile.Homeworks.Remove(s);
        ProfileService.Profile.Homeworks.Add(s);

        // 保存当前的IsDrawerOpened状态
        bool wasDrawerOpened = ViewModel.IsDrawerOpened;
        // 更新SelectedHomework
        ViewModel.SelectedHomework = s;
        ViewModel.IsUpdatingHomeworkSubject = false;
        // 确保编辑窗口保持打开状态
        if (wasDrawerOpened)
        {
            ViewModel.IsDrawerOpened = true;
            AppEx.GetService<HomeworkEditWindow>().TryOpen();
        }
    }

    private void OnEditingFinished(object? sender, EventArgs e)
    {
        ViewModel.IsCreatingMode = false;
        ExitEditingMode();
    }

    private void ButtonCreateHomework_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsFrozen) return;
        CreateHomework();
    }

    private void CreateHomework()
    {
        ViewModel.IsUpdatingHomeworkSubject = true;
        OnHomeworkEditorUpdated?.Invoke(this ,EventArgs.Empty);
        var lastSubject = ViewModel.EditingHomework.Subject;
        ViewModel.IsCreatingMode = true;
        ViewModel.IsDrawerOpened = true;
        var o = new Homework()
        {
            Subject = lastSubject
        };
        ViewModel.EditingHomework = o;
        ViewModel.SelectedHomework = o;
        ProfileService.Profile.Homeworks.Add(o);
        //ComboBoxSubject.Text = lastSubject;
        SettingsService.SaveSettings();
        ProfileService.SaveProfile();
        _logger.LogInformation("创建作业: Subject={Subject} DueTime={DueTime} Tags=[{Tags}] IsCompleted={IsCompleted}",
            o.Subject ?? "", o.DueTime.ToString("yyyy-MM-dd"),
            o.Tags != null ? string.Join(",", o.Tags) : "",
            o.IsExpired);
        ViewModel.IsUpdatingHomeworkSubject = false;
        RepositionEditingWindow();
        AppEx.GetService<HomeworkEditWindow>().TryOpen();
    }

    private void ButtonAddHomeworkCompleted_OnClick(object sender, RoutedEventArgs e)
    {
        ProfileService.Profile.Homeworks.Add(ViewModel.EditingHomework);
        ViewModel.IsDrawerOpened = false;
    }

    public void GetCurrentDpi(out double dpiX, out double dpiY)
    {
        var source = PresentationSource.FromVisual(this);

        dpiX = 1.0;
        dpiY = 1.0;

        if (source?.CompositionTarget != null)
        {
            dpiX = 1.0 * source.CompositionTarget.TransformToDevice.M11;
            dpiY = 1.0 * source.CompositionTarget.TransformToDevice.M22;
        }
    }

    private void ButtonSettings_OnClick(object sender, RoutedEventArgs e)
    {
        OpenSettingsWindow();
    }

    private void ButtonFreeze_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsFrozen = !ViewModel.IsFrozen;
    }

    private void OpenSettingsWindow()
    {
        var win = AppEx.GetService<SettingsWindow>();
        if (!win.IsOpened)
        {
            //Analytics.TrackEvent("打开设置窗口");
            win.IsOpened = true;
            win.Show();
        }
        else
        {
            if (win.WindowState == WindowState.Minimized)
            {
                win.WindowState = WindowState.Normal;
            }

            win.Activate();
        }
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ViewModel.IsClosing)
        {
            e.Cancel = true;
            return;
        }

        // 关闭前先把编辑框里尚未镜像的正文写回模型（不能只依赖打字镜像是否已触发）。
        var editWindow = AppEx.GetService<HomeworkEditWindow>();
        if (editWindow.IsOpened)
            editWindow.FlushEditingToModel();

        SavePos();
        SettingsService.SaveSettings();

        // 关闭前强制落盘，避免最后一次改动卡在防抖计时器里丢掉。
        ProfileService.FlushPendingSave();
        ProfileService.SaveProfile();
    }

    private void ButtonEditTags_OnClick(object sender, RoutedEventArgs e)
    {
        OnHomeworkEditorUpdated?.Invoke(this, EventArgs.Empty);
        ViewModel.IsTagEditingPopupOpened = true;
    }

    private void ButtonEditHomework_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsFrozen) return;
        OnHomeworkEditorUpdated?.Invoke(this, EventArgs.Empty);
        ViewModel.IsCreatingMode = false;
        _logger.LogDebug("开始编辑作业: Subject={Subject}", ViewModel.SelectedHomework.Subject);
        if (ViewModel.SelectedHomework== null)
            return;
        ViewModel.EditingHomework = ViewModel.SelectedHomework;
        ViewModel.IsDrawerOpened = true;
        RepositionEditingWindow();
        AppEx.GetService<HomeworkEditWindow>().TryOpen();
    }
    
    public void RepositionHomeworkEditWindow() => RepositionEditingWindow();

    private void RepositionEditingWindow()
    {
        if (ViewModel.SelectedListBoxItem == null)
            return;

        try
        {
            GetCurrentDpi(out var dpiX, out var dpiY);


            var itemRect = new Rect(
                ViewModel.SelectedListBoxItem.PointToScreen(new Point(0, 0)), // 左上角
                new Point(
                    ViewModel.SelectedListBoxItem.PointToScreen(new Point(ViewModel.SelectedListBoxItem.ActualWidth, 0)).X,
                    ViewModel.SelectedListBoxItem.PointToScreen(new Point(0, ViewModel.SelectedListBoxItem.ActualHeight)).Y
                )
            );


            var screen = Screen.PrimaryScreen!.WorkingArea;
            var screenRect = new Rect(screen.Left, screen.Top, screen.Width, screen.Height);


            var homeworkEditWindow = AppEx.GetService<HomeworkEditWindow>();


            var windowWidthPx = (int)(homeworkEditWindow.ActualWidth * dpiX);
            var windowHeightPx = (int)(homeworkEditWindow.ActualHeight * dpiY);

            double targetLeftPx = 0;
            double targetTopPx = 0;


      
            double preferredRight = itemRect.Right; 
            if (preferredRight + windowWidthPx <= screenRect.Right)
            {

                targetLeftPx = preferredRight;
            }
            else if (itemRect.Left - windowWidthPx >= screenRect.Left)
            {

                targetLeftPx = itemRect.Left - windowWidthPx;
            }
            else
            {

                targetLeftPx = Math.Max(screenRect.Left, itemRect.Left + (itemRect.Width - windowWidthPx) / 2);

                targetLeftPx = Math.Max(screenRect.Left, targetLeftPx);
            }

            double preferredTop = itemRect.Top;
            if (preferredTop + windowHeightPx <= screenRect.Bottom && preferredTop >= screenRect.Top)
            {
           
                targetTopPx = preferredTop;
            }
            else if (preferredTop + windowHeightPx > screenRect.Bottom && preferredTop - windowHeightPx >= screenRect.Top)
            {
                targetTopPx = preferredTop - windowHeightPx;
            }
            else
            {

                targetTopPx = itemRect.Top + (itemRect.Height - windowHeightPx) / 2;
               
                targetTopPx = Math.Max(screenRect.Top, targetTopPx); 
                targetTopPx = Math.Min(targetTopPx, screenRect.Bottom - windowHeightPx);
            }

            homeworkEditWindow.Left = targetLeftPx / dpiX;
            homeworkEditWindow.Top = targetTopPx / dpiY;


        }
        catch (Exception e)
        {
        }
    }


    private void ButtonRemoveHomework_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsFrozen) return;
        ViewModel.IsUpdatingHomeworkSubject = true;
        if (ViewModel.SelectedHomework == null)
            return;
        var hw = ViewModel.SelectedHomework;
        _logger.LogInformation("删除作业: Subject={Subject} DueTime={DueTime} Tags=[{Tags}] ContentLen={ContentLen}",
            hw.Subject ?? "", hw.DueTime.ToString("yyyy-MM-dd"),
            hw.Tags != null ? string.Join(",", hw.Tags) : "",
            hw.Content?.Length ?? 0);
        ProfileService.Profile.Homeworks.Remove(hw);
        ProfileService.SaveProfile();
        // 仅在不在还原状态时才触发备份
        if (!TimeMachineService.IsRestoring)
        {
            TimeMachineService.CreateBackup(MainListView);
        }
        ViewModel.IsUpdatingHomeworkSubject = false;
    }

    private void ButtonEditDone_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDrawerOpened = false;
    }

    private void DragBorder_OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel.IsUnlocked && e.LeftButton == MouseButtonState.Pressed)
        {
            SetBottom();
            _autoFit.BeginUserDrag();
            try
            {
                DragMove();
            }
            finally
            {
                _autoFit.EndUserDrag();
            }
            SetBottom();
        }
    }

    private void SetBottom()
    {
        if (!SettingsService.Settings.IsBottom) return;

        if (_setBottomTimer == null)
        {
            _setBottomTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (s, e) =>
            {
                _setBottomTimer.Stop();
            }, Dispatcher);
        }

        _setBottomTimer.Stop();
        _setBottomTimer.Start();
        var hWnd = new WindowInteropHelper(this).Handle;
        NativeWindowHelper.SetWindowPos(hWnd, NativeWindowHelper.HWND_BOTTOM, 0, 0, 0, 0, NativeWindowHelper.SWP_NOSIZE | NativeWindowHelper.SWP_NOMOVE | NativeWindowHelper.SWP_NOACTIVATE);
    }

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        SetBottom();
    }

    private void MainWindow_OnActivated(object? sender, EventArgs e)
    {
        SetBottom();
    }

    private void ButtonExit_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsClosing = true;
        Close();
    }

    private void ButtonDateSetToday_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.EditingHomework.DueTime = DateTime.Today;
    }

    private void ButtonDateSetWeekends_OnClick(object sender, RoutedEventArgs e)
    {
        var today = DateTime.Today;
        var delta = DayOfWeek.Saturday - today.DayOfWeek + 1;
        ViewModel.EditingHomework.DueTime = today + TimeSpan.FromDays(delta);
    }

    private void ButtonExpandingSwitcher_OnClick(object sender, RoutedEventArgs e)
    {
        SavePos();
        // 折叠前先复原到用户基准，避免把自动扩宽出来的临时宽度带进折叠模式。
        _autoFit.RestoreBaseline();
        ViewModel.IsExpanded = !ViewModel.IsExpanded;
        if (ViewModel.IsExpanded)
        {
            SizeToContent = SizeToContent.Manual;
            SetPos();
        }
        else
        {
            ViewModel.IsUnlocked = false;
            SizeToContent = SizeToContent.Height;
            Width = Math.Min(ActualWidth, 350);
        }
    }

    private void MainWindow_OnDeactivated(object? sender, EventArgs e)
    {
        //MainListView.SelectedIndex = -1;
    }

    /// <summary>
    /// 导出作业列表为图片。
    /// 会按作业内容的完整尺寸渲染，因此即使内容超出当前窗口（需要滚动查看）也能完整导出。
    /// </summary>
    private async void ButtonExport_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsWorking = true;

        var dialog = new System.Windows.Forms.SaveFileDialog()
        {
            Filter = "图片 (*.png)|*.png"
        };

        // 生成一个默认的文件名，包含时间戳
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        dialog.FileName = $"Export_{timestamp}.png";

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
        {
            goto done;
        }

        ExitEditingMode();

        await Task.Yield();

        var file = dialog.FileName;

        try
        {
            ExportHomeworkListToPng(file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导出作业列表失败");
            ViewModel.SnackbarMessageQueue.Enqueue($"导出失败：{ex.Message}");
        }

    done:
        // 释放保存对话框占用的资源
        dialog.Dispose();

        // false，导出已完成
        ViewModel.IsWorking = false;
    }

    /// <summary>导出图片四周留出的空白。</summary>
    private const double ExportPadding = 50;

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// 导出时使用的缩放倍率：按窗口所在显示器的 DPI 输出，使导出图片的清晰度与屏幕一致。
    /// 例如 200% 缩放（192 DPI）导出为 2 倍分辨率；100% 缩放时保持 1 倍。
    /// </summary>
    private double GetExportScale()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
                return 1.0;

            var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero)
                return 1.0;

            // 0 = MDT_EFFECTIVE_DPI
            if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) != 0 || dpiX == 0)
                return 1.0;

            var scale = dpiX / 96.0;
            return scale > 0 && !double.IsNaN(scale) && !double.IsInfinity(scale)
                ? scale
                : 1.0;
        }
        catch
        {
            // 取不到显示器 DPI 时退回 1 倍，保证导出仍能成功。
            return 1.0;
        }
    }

    /// <summary>
    /// 把主作业列表完整渲染为 PNG 文件。
    /// </summary>
    /// <remarks>
    /// 关键点：作业列表内部的 <see cref="ScrollViewer"/> 只会在可视区域内布局内容，
    /// 超出可视区域的部分根本不会被渲染（ScrollViewer 的模板会对内容做裁剪），
    /// 所以直接渲染列表只能得到「当前能看到的这一屏」。
    /// 这里把列表临时从主界面取下来，放进一个「宽度相同、高度不受限制」的宿主窗口重新布局，
    /// 量出完整内容尺寸后渲染，最后把列表放回主界面。这样需要滚动才能看到的部分也会完整导出。
    /// </remarks>
    private void ExportHomeworkListToPng(string file)
    {
        // 确保列表已完成布局，否则量出来的尺寸可能还是旧值。
        MainListView.UpdateLayout();

        var grid = VisualTreeHelper.GetParent(MainListView) as System.Windows.Controls.Panel;
        if (grid == null)
            throw new InvalidOperationException("找不到作业列表的容器，无法导出。");

        var listIndex = grid.Children.IndexOf(MainListView);
        if (listIndex < 0)
            throw new InvalidOperationException("找不到作业列表在容器中的位置，无法导出。");

        // 保持列表当前的宽度（这样列数与界面上看到的一致），只放开高度限制。
        var exportWidth = MainListView.ActualWidth;
        if (double.IsNaN(exportWidth) || double.IsInfinity(exportWidth) || exportWidth <= 0)
            throw new InvalidOperationException("作业列表没有可导出的内容。");

        var originalWidth = MainListView.Width;
        var originalHeight = MainListView.Height;
        var originalClip = MainListView.Clip;
        var originalClipToBounds = MainListView.ClipToBounds;
        var originalHAlign = MainListView.HorizontalAlignment;
        var originalVAlign = MainListView.VerticalAlignment;

        Window? exportWindow = null;
        try
        {
            // 1. 把列表从主界面取下来，挂到主窗口之外的独立宿主窗口。
            grid.Children.RemoveAt(listIndex);

            MainListView.Clip = null;
            MainListView.ClipToBounds = false;
            MainListView.Width = exportWidth;
            MainListView.Height = double.NaN;
            MainListView.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            MainListView.VerticalAlignment = System.Windows.VerticalAlignment.Top;

            var exportHost = new Border
            {
                Width = exportWidth,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = System.Windows.VerticalAlignment.Top,
                Child = MainListView
            };

            exportWindow = new Window
            {
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -32000,
                Top = -32000,
                Width = exportWidth,
                Height = 1000,
                SizeToContent = SizeToContent.Manual,
                Content = exportHost
            };
            exportWindow.Show();

            // 2. 量出完整内容尺寸（宽度固定，高度不限）。
            exportHost.Measure(new Size(exportWidth, double.PositiveInfinity));
            var contentHeight = exportHost.DesiredSize.Height;
            MainListView.Height = contentHeight;
            exportHost.Arrange(new Rect(0, 0, exportWidth, contentHeight));
            exportHost.UpdateLayout();
            exportWindow.UpdateLayout();

            var contentWidth = exportWidth;
            if (double.IsNaN(contentHeight) || double.IsInfinity(contentHeight) || contentHeight <= 0)
                throw new InvalidOperationException("作业列表没有可导出的内容。");

            // 按显示器 DPI 放大输出，否则在高分屏上导出的图只有屏幕实际清晰度的一部分。
            // 实现方式：把 RenderTargetBitmap 的 dpi 设为 96 * exportScale，并按该倍率放大位图尺寸。
            // 注意**不能**再额外 PushTransform 一个缩放：dpi 参数本身就是一次缩放，
            // 两者叠加会把内容放大 exportScale² 倍然后裁掉，反而丢掉右半边内容。
            var exportScale = GetExportScale();

            var bitmapWidth = (int)Math.Ceiling((contentWidth + ExportPadding * 2) * exportScale);
            var bitmapHeight = (int)Math.Ceiling((contentHeight + ExportPadding * 2) * exportScale);

            // RenderTargetBitmap 的上限保护（约 2.1 亿像素）。
            const long maxPixels = 210_000_000;
            if ((long)bitmapWidth * bitmapHeight > maxPixels)
                throw new InvalidOperationException(
                    $"作业内容过大（{bitmapWidth}×{bitmapHeight}），无法导出为单张图片。");

            // 3. 渲染完整内容（坐标仍用 DIP，由 dpi 参数负责放大）。
            var backgroundBrush = (System.Windows.Media.Brush)FindResource("MaterialDesignPaper");

            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(backgroundBrush, null,
                    new Rect(0, 0, contentWidth + ExportPadding * 2, contentHeight + ExportPadding * 2));

                var contentBrush = new VisualBrush(MainListView)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, contentWidth, contentHeight),
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(ExportPadding, ExportPadding, contentWidth, contentHeight)
                };
                context.DrawRectangle(contentBrush, null,
                    new Rect(ExportPadding, ExportPadding, contentWidth, contentHeight));
            }

            var dpi = 96d * exportScale;
            var bitmap = new RenderTargetBitmap(bitmapWidth, bitmapHeight, dpi, dpi, PixelFormats.Default);
            bitmap.Render(visual);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));

            using (var stream = new FileStream(file, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(stream);
            }

            _logger.LogInformation("导出作业列表到 {FilePath} 作业数={Count} 尺寸={Width}x{Height} 缩放={Scale:F2}",
                file, MainListView.Items.Count, bitmapWidth, bitmapHeight, exportScale);

            ViewModel.SnackbarMessageQueue.Enqueue($"成功地导出到：{file}", "查看", () =>
            {
                // 启动系统默认程序打开导出的文件
                Process.Start(new ProcessStartInfo()
                {
                    FileName = file,
                    UseShellExecute = true
                });
            });
        }
        finally
        {
            // 4. 无论成功与否，都把列表放回主界面并还原布局，恢复正常的滚动显示。
            if (exportWindow != null)
            {
                if (exportWindow.Content is Border host)
                    host.Child = null;
                exportWindow.Content = null;
                exportWindow.Close();
            }

            MainListView.Width = originalWidth;
            MainListView.Height = originalHeight;
            MainListView.Clip = originalClip;
            MainListView.ClipToBounds = originalClipToBounds;
            MainListView.HorizontalAlignment = originalHAlign;
            MainListView.VerticalAlignment = originalVAlign;

            if (!grid.Children.Contains(MainListView))
                grid.Children.Insert(Math.Min(listIndex, grid.Children.Count), MainListView);

            grid.InvalidateMeasure();
            grid.UpdateLayout();
            MainListView.InvalidateMeasure();
            MainListView.UpdateLayout();
        }
    }

    /// <summary>
    /// 找到承载指定元素的内容宿主，例如 <see cref="ScrollViewer"/> 模板中的
    /// <see cref="ScrollContentPresenter"/>。
    /// </summary>
    private static ContentPresenter? FindContentHost(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ContentPresenter { Content: not null } presenter &&
                ReferenceEquals(presenter.Content, element))
                return presenter;
        }
        return null;
    }


    private void DrawerHost_OnDrawerClosing(object? sender, DrawerClosingEventArgs e)
    {
        SettingsService.SaveSettings();
        ProfileService.SaveProfile();
    }

    private void ButtonMore_Click(object sender, RoutedEventArgs e)
    {
        PopupExAdvanced.IsOpen = true;
    }

    private void MainListView_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.IsFrozen)
        {
            var listView = sender as System.Windows.Controls.ListView;
            if (listView != null)
            {
                listView.SelectedIndex = -1;
            }
            return;
        }
        //ExitEditingMode(false);
    }

    public void OnTextBoxEnter()
    {
        // 编辑窗已打开时再按回车：先把当前条目正文写入模型，再继续新建（避免仅用 IsDrawerOpened 拦截而无法切换新建）
        var editWin = AppEx.GetService<HomeworkEditWindow>();
        if (ViewModel.IsDrawerOpened && editWin.IsOpened)
            editWin.FlushEditingToModel();

        CreateHomework();
    }

    private void MenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        PopupExAdvanced.IsOpen = false;
    }

    private void MenuItemRecoverExpiredHomework_OnClick(object sender, RoutedEventArgs e)
    {
        RecoverExpiredHomework();
    }

    private void MenuItemTimeMachine_OnClick(object sender, RoutedEventArgs e)
    {
        PopupExAdvanced.IsOpen = false;
        var win = AppEx.GetService<TimeMachineWindow>();
        if (!win.IsOpened)
        {
            win.IsOpened = true;
            win.Show();
        }
        else
        {
            if (win.WindowState == WindowState.Minimized)
            {
                win.WindowState = WindowState.Normal;
            }
            win.Activate();
        }
    }


    private void MainWindow_OnDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        _autoFit.RestoreBaseline();
        ViewModel.IsExpanded = false;
        ViewModel.IsUnlocked = false;
        SizeToContent = SizeToContent.Height;
        Width = Math.Min(ActualWidth, 350);
    }

    private void Docs(object sender, RoutedEventArgs e)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "https://sh2.xn--fjqu59cvx0aoqi.icu/",
            UseShellExecute = true
        });
    }
    private void OpenTaskbarWindow()
    {
        var taskbarWindow = new SingleInstanceWarning();
        taskbarWindow.ShowDialog();
    }
    private void TrayIconView_TrayMouseRightClick(object sender, RoutedEventArgs e)
    {
        // 弹出 Taskbar.xaml 窗口
        var menu = new Views.Taskbar();
        // 在鼠标位置显示
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _focusObserverService.FocusChanged -= FocusObserverServiceOnFocusChanged;
        ViewModel.PropertyChanged -= ViewModelOnPropertyChanged;
        ViewModel.PropertyChanged -= _viewModelAutoFitHandler;
        ViewModel.PropertyChanging -= ViewModelOnPropertyChanging;
        StateChanged -= OnWindowStateChanged;
        StateChanged -= MainWindow_OnStateChanged;
        Activated -= MainWindow_OnActivated;
        Deactivated -= MainWindow_OnDeactivated;

        if (_classIslandIpcService != null)
        {
            _classIslandIpcService.ClassStateChanged -= OnClassStateChanged;
            SettingsService.Settings.PropertyChanged -= _settingsClassIslandIpcPropertyChanged;
        }

        var homeworkEdit = AppEx.GetService<HomeworkEditWindow>();
        homeworkEdit.EditingFinished -= OnEditingFinished;
        homeworkEdit.SubjectChanged -= OnSubjectChanged;

        _setBottomTimer?.Stop();

        TrayIconView.TrayRightMouseUp -= TrayIconView_TrayMouseRightClick;
        TrayIconView.Dispose();
        _autoFit.Dispose();
        base.OnClosed(e);
    }
}
