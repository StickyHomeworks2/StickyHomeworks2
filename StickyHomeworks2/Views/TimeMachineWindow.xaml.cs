using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MaterialDesignThemes.Wpf;
using StickyHomeworks.Models;
using StickyHomeworks.ViewModels;

namespace StickyHomeworks.Views;
public partial class TimeMachineWindow
{
    public TimeMachineViewModel ViewModel { get; }
    public bool IsOpened { get; set; }

    private const double PreviewMinZoom = 0.1;
    private const double PreviewMaxZoom = 4.0;
    private double _previewZoom = 1.0;
    private Point _previewDragStart;
    private double _previewDragStartHorizontalOffset;
    private double _previewDragStartVerticalOffset;
    private bool _previewDragging;
    private System.Windows.Threading.DispatcherTimer? _previewFitTimer;
    private int _previewFitAttempts;

    public TimeMachineWindow(TimeMachineViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
        
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshBackupList(); };
        Closing += OnWindowClosing;
    }
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
        IsOpened = false;
    }
    private void RefreshBackupList()
    {
        foreach (var backup in ViewModel.Backups)
        {
            backup.IsSelected = false;
        }
        ViewModel.SelectedBackup = null;
    }

    #region 备份项交互事件
    private void BackupItem_OnClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: BackupInfo clickedBackup }) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount >= 2)
        {
            OpenPreview(clickedBackup);
            e.Handled = true;
            return;
        }
        if (ViewModel.SelectedBackup != null)
        {
            ViewModel.SelectedBackup.IsSelected = false;
        }
        if (ViewModel.SelectedBackup == clickedBackup)
        {
            ViewModel.SelectedBackup = null;
        }
        else
        {
            clickedBackup.IsSelected = true;
            ViewModel.SelectedBackup = clickedBackup;
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Button) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void ButtonPreviewBackup_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BackupInfo backup })
            OpenPreview(backup);
    }

    private void OpenPreview(BackupInfo backup)
    {
        _previewZoom = 1.0;
        _previewDragging = false;
        ViewModel.OpenPreview(backup);
        PreviewPlaceholder.Visibility = ViewModel.HasPreviewImage ? Visibility.Collapsed : Visibility.Visible;
        PreviewScroller.Visibility = ViewModel.HasPreviewImage ? Visibility.Visible : Visibility.Collapsed;
        StartPreviewFit();
    }

    private void PreviewDialog_OnDialogOpened(object sender, RoutedEventArgs e)
    {
        StartPreviewFit();
    }

    /// <summary>图片源要等对话框内容加载完后才就绪，轮询几次再自动适应窗口。</summary>
    private void StartPreviewFit()
    {
        _previewFitTimer?.Stop();
        _previewFitAttempts = 0;
        _previewFitTimer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(30),
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) =>
            {
                _previewFitAttempts++;
                if (PreviewImage.Source is BitmapSource)
                {
                    _previewFitTimer?.Stop();
                    FitPreviewToWindow();
                }
                else if (_previewFitAttempts > 40)
                {
                    _previewFitTimer?.Stop();
                }
            },
            Dispatcher);
        _previewFitTimer.Start();
    }

    private void PreviewDialog_OnDialogClosed(object? sender, DialogClosedEventArgs e)
    {
        _previewFitTimer?.Stop();
        _previewDragging = false;
        if (ViewModel.IsPreviewDialogOpen)
            ViewModel.ClosePreview();
    }

    private void FitPreviewToWindow()
    {
        if (PreviewImage.Source is not BitmapSource bitmap) return;
        var viewportWidth = PreviewScroller.ViewportWidth;
        var viewportHeight = PreviewScroller.ViewportHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0 || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return;
        var fit = Math.Min(viewportWidth / bitmap.PixelWidth, viewportHeight / bitmap.PixelHeight);
        SetPreviewZoom(fit);
    }

    private void SetPreviewZoom(double zoom)
    {
        _previewZoom = Math.Clamp(zoom, PreviewMinZoom, PreviewMaxZoom);
        if (PreviewImage.Source is BitmapSource bitmap)
        {
            PreviewImage.Width = bitmap.PixelWidth * _previewZoom;
            PreviewImage.Height = bitmap.PixelHeight * _previewZoom;
        }
        PreviewZoomText.Text = $"{_previewZoom * 100:0}%";
    }

    private void ButtonPreviewZoomIn_OnClick(object sender, RoutedEventArgs e) => SetPreviewZoom(_previewZoom * 1.25);
    private void ButtonPreviewZoomOut_OnClick(object sender, RoutedEventArgs e) => SetPreviewZoom(_previewZoom / 1.25);
    private void ButtonPreviewZoomFit_OnClick(object sender, RoutedEventArgs e) => FitPreviewToWindow();
    private void ButtonPreviewZoom100_OnClick(object sender, RoutedEventArgs e) => SetPreviewZoom(1.0);

    private void PreviewScroller_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;
        e.Handled = true;
        SetPreviewZoom(e.Delta > 0 ? _previewZoom * 1.25 : _previewZoom / 1.25);
    }

    private void PreviewScroller_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _previewDragging = true;
        _previewDragStart = e.GetPosition(PreviewScroller);
        _previewDragStartHorizontalOffset = PreviewScroller.HorizontalOffset;
        _previewDragStartVerticalOffset = PreviewScroller.VerticalOffset;
        PreviewScroller.CaptureMouse();
    }

    private void PreviewScroller_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_previewDragging) return;
        var point = e.GetPosition(PreviewScroller);
        PreviewScroller.ScrollToHorizontalOffset(_previewDragStartHorizontalOffset - (point.X - _previewDragStart.X));
        PreviewScroller.ScrollToVerticalOffset(_previewDragStartVerticalOffset - (point.Y - _previewDragStart.Y));
    }

    private void PreviewScroller_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_previewDragging) return;
        _previewDragging = false;
        PreviewScroller.ReleaseMouseCapture();
    }

    private void ButtonPreviewRestore_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PreviewBackup is not { } backup) return;
        ViewModel.ClosePreview();
        ViewModel.SelectedBackup = backup;
        ViewModel.ShowConfirmDialog();
    }

    private void ButtonPreviewClose_OnClick(object sender, RoutedEventArgs e) => ViewModel.ClosePreview();
    private async void ButtonRestore_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupInfo backup }) return;
        
        ViewModel.SelectedBackup = backup;
        await ViewModel.RestoreSelectedBackupAsync();
    }
    private void ButtonDeleteBackup_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupInfo backup }) return;
        
        ViewModel.SelectedBackup = backup;
        ViewModel.ShowDeleteDialog();
    }

    #endregion

    #region 底部操作栏按钮事件
    private void ButtonDeleteSelected_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedBackup == null) return;
        ViewModel.ShowDeleteDialog();
    }
    private void ButtonRestoreSelected_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedBackup != null)
        {
            ViewModel.ShowConfirmDialog();
        }
    }
    private void ButtonCancel_OnClick(object sender, RoutedEventArgs e)
    {
        Hide();
        IsOpened = false;
    }

    /// 清空所有备份按钮
    private void ButtonClearAll_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowClearAllDialog();
    }

    #endregion

    #region 对话框按钮事件
    private void ButtonConfirmCancel_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelConfirmDialog();
    }
    private async void ButtonConfirmRestore_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelConfirmDialog();
        await Task.Delay(100); 
        await ViewModel.RestoreSelectedBackupAsync();
    }
    private void ButtonDeleteCancel_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelDeleteDialog();
    }
    private void ButtonDeleteConfirm_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelDeleteDialog();
        ViewModel.DeleteSelectedBackup();
    }
    private void ButtonClearAllCancel_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelClearAllDialog();
    }
    private void ButtonClearAllConfirm_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelClearAllDialog();
        ViewModel.ClearAllBackups();
    }

    #endregion
}
