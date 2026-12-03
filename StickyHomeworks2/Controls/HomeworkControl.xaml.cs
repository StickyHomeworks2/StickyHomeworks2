using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using ElysiaFramework;
using Stfu.Linq;
using StickyHomeworks.Models;
using StickyHomeworks.Services;
using StickyHomeworks.Views;
using StickyHomeworks2.Helpers;

namespace StickyHomeworks.Controls;

/// <summary>
/// HomeworkControl.xaml 的交互逻辑
/// </summary>
public partial class HomeworkControl : UserControl
{
    public static readonly DependencyProperty HomeworkProperty = DependencyProperty.Register(
        nameof(Homework), typeof(Homework), typeof(HomeworkControl), new PropertyMetadata(default(Homework), (o, args) =>
        {
            var c = o as HomeworkControl;
            c?.OnHomeworkChanged(args.OldValue as Homework, args.NewValue as Homework);
        }));

    public Homework Homework
    {
        get { return (Homework)GetValue(HomeworkProperty); }
        set { SetValue(HomeworkProperty, value); }
    }

    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(
        nameof(IsSelected), typeof(bool), typeof(HomeworkControl), new PropertyMetadata(default(bool), (o, args) =>
        {
            var c = o as HomeworkControl;
            c?.IsSelectedChanged((bool)args.NewValue);
        }));

    public bool IsSelected
    {
        get { return (bool)GetValue(IsSelectedProperty); }
        set { SetValue(IsSelectedProperty, value); }
    }

    public static readonly DependencyProperty IsEditingProperty = DependencyProperty.Register(
        nameof(IsEditing), typeof(bool), typeof(HomeworkControl), new PropertyMetadata(default(bool),
            (o, args) =>
            {
                var c = o as HomeworkControl;
                c?.IsEditingChanged((bool)args.NewValue);
            }));


    public bool IsEditing
    {
        get { return (bool)GetValue(IsEditingProperty); }
        set { SetValue(IsEditingProperty, value); }
    }

    public HomeworkControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            RichTextBoxHyperlinkClickHelper.SetRequireCtrlToOpenHyperlinks(RichTextBox, IsEditing);
            RefreshNumber();
            ApplyMarkerStyle();
            HookSettings();
        };
        LayoutUpdated += (_, _) => RefreshNumber();
        Unloaded += (_, _) => UnhookSettings();
    }

    /// <summary>
    /// 作业在自己的科目分组里的序号（从 1 开始），显示在内容前面。
    /// </summary>
    public static readonly DependencyProperty NumberProperty = DependencyProperty.Register(
        nameof(Number), typeof(int), typeof(HomeworkControl), new PropertyMetadata(0));

    public int Number
    {
        get { return (int)GetValue(NumberProperty); }
        set { SetValue(NumberProperty, value); }
    }

    /// <summary>
    /// 按所在分组面板里的位置算出序号（每个科目从 1 开始）。
    /// </summary>
    private void RefreshNumber()
    {
        try
        {
            var item = FindAncestor<ListBoxItem>(this);
            if (item == null)
            {
                return;
            }

            var panel = item.Parent as Panel ?? VisualTreeHelper.GetParent(item) as Panel;
            if (panel == null)
            {
                return;
            }

            var index = 0;
            foreach (UIElement child in panel.Children)
            {
                if (ReferenceEquals(child, item))
                {
                    break;
                }

                if (child is ListBoxItem)
                {
                    index++;
                }
            }

            var number = index + 1;
            if (Number != number)
            {
                Number = number;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HomeworkControl] 计算序号失败：{ex.Message}");
        }
    }

    private SettingsService? _settingsService;

    private void HookSettings()
    {
        if (_settingsService != null)
        {
            return;
        }

        try
        {
            _settingsService = AppEx.GetService<SettingsService>();
            _settingsService.Settings.PropertyChanged += OnSettingsPropertyChanged;
            ApplyMarkerStyle();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HomeworkControl] 监听设置失败：{ex.Message}");
        }
    }

    private void UnhookSettings()
    {
        if (_settingsService == null)
        {
            return;
        }

        _settingsService.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settingsService = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.IsNumberedList))
        {
            ApplyMarkerStyle();
        }
    }

    /// <summary>
    /// 按设置显示数字序号或圆点。
    /// </summary>
    private void ApplyMarkerStyle()
    {
        var numbered = true;
        try
        {
            numbered = AppEx.GetService<SettingsService>().Settings.IsNumberedList;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HomeworkControl] 读取列表标记设置失败：{ex.Message}");
        }

        NumberText.Visibility = numbered ? Visibility.Visible : Visibility.Collapsed;
        DotMarker.Visibility = numbered ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnHomeworkChanged(Homework? oldValue, Homework? newValue)
    {
        if (oldValue != null)
            oldValue.PropertyChanged -= HomeworkOnPropertyChanged;
        if (newValue != null)
            newValue.PropertyChanged += HomeworkOnPropertyChanged;
        UpdateExpiredMark();
    }

    private void HomeworkOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Homework.DueTime))
            UpdateExpiredMark();
    }

    private void UpdateExpiredMark()
    {
        if (Homework == null || RichTextBox == null) return;
        
        if (Homework.IsExpired && Homework.FirstExpiredShowTime == null)
            Homework.FirstExpiredShowTime = DateTime.Now;
        
        var settings = AppEx.GetService<SettingsService>()?.Settings;
        if (Homework.IsExpired && settings?.IsExpiredMarkEnabled == true)
            RichTextBox.Foreground = new SolidColorBrush(settings.ExpiredMarkColor);
        else
            RichTextBox.ClearValue(ForegroundProperty);
    }

    private void IsEditingChanged(bool value)
    {
        RichTextBoxHyperlinkClickHelper.SetRequireCtrlToOpenHyperlinks(RichTextBox, value);
        Debug.WriteLine($"IsEditing changed! {value} {IsSelected}");
        if (IsSelected && value)
        {
            Debug.WriteLine("RelatedRichTextBox updated because IsEditing changed");
            EnterEdit();
        }
    }

    private async void EnterEdit()
    {
        AppEx.GetService<HomeworkEditWindow>().RelatedRichTextBox = RichTextBox;
        await System.Windows.Threading.Dispatcher.Yield();
        RichTextBox.Focus();
        //RichTextBox.Selection.Select(new TextPointer());
        RichTextBox.CaretPosition = RichTextBox.CaretPosition.DocumentEnd;
    }

    private void IsSelectedChanged(bool value)
    {
        Debug.WriteLine($"IsSelected changed! {value} {IsEditing}");
        if (value && IsEditing)
        {
            Debug.WriteLine("RelatedRichTextBox updated because IsSelected changed");
            EnterEdit();
        }
    }

    private void RichTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            App.GetService<MainWindow>().OnTextBoxEnter();
        }
    }

    private void RichTextBox_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is RichTextBox rtb && RichTextBoxHyperlinkClickHelper.TryHandleHyperlinkMouseLeftButtonDown(rtb, e))
            return;
    }
}