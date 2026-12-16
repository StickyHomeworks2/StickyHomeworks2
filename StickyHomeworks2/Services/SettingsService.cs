using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StickyHomeworks.Core;
using StickyHomeworks.Models;

namespace StickyHomeworks.Services;

public class SettingsService : ObservableRecipient, IHostedService
{
    private const int SaveDebounceMilliseconds = 300;

    private Settings _settings = new();
    private PropertyChangedEventHandler? _settingsHandler;
    private string? _lastChangedProperty;
    private readonly ILogger<SettingsService> _logger;
    private readonly DispatcherTimer? _saveTimer;
    private bool _isSavePending;

    public SettingsService(IHostApplicationLifetime applicationLifetime, ILogger<SettingsService> logger)
    {
        _logger = logger;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(SaveDebounceMilliseconds)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_isSavePending)
                    SaveSettingsCore();
            };
            _saveTimer = timer;
        }

        PropertyChanged += OnPropertyChanged;
        SubscribeSettings();
        LoadSettings();
        OnSettingsChanged += OnOnSettingsChanged;
        Settings.EnsureGlycoproteinNodeId();
    }

    private void OnOnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        _lastChangedProperty = e.PropertyName;
        SaveSettings();
    }

    private void SubscribeSettings()
    {
        if (_settingsHandler != null)
            Settings.PropertyChanged -= _settingsHandler;
        _settingsHandler = (o, args) => OnSettingsChanged?.Invoke(o, args);
        Settings.PropertyChanged += _settingsHandler;
    }

    public void LoadSettings()
    {
        if (!File.Exists(AppPaths.SettingsFile))
        {
            _logger.LogInformation("配置文件不存在，跳过加载: {Path}", AppPaths.SettingsFile);
            return;
        }
        try
        {
            var json = File.ReadAllText(AppPaths.SettingsFile);
            var r = JsonSerializer.Deserialize<Settings>(json);
            if (r != null)
            {
                if (r.HomeworkTemplate == null)
                    r.HomeworkTemplate = new HomeworkTemplateConfig();
                HomeworkTemplateConfig.Normalize(r.HomeworkTemplate);
                Settings = r;
                _logger.LogInformation("加载配置文件: {Path}", AppPaths.SettingsFile);
            }
            else
            {
                _logger.LogWarning("配置文件反序列化失败，使用默认设置");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取配置文件失败，保留原文件并使用默认设置: {Path}", AppPaths.SettingsFile);
        }
    }

    /// <summary>
    /// 请求保存 Settings.json。写入会做 300ms 防抖；每次属性变更只重置计时器，静默后落盘一次。
    /// </summary>
    public void SaveSettings()
    {
        if (_saveTimer == null)
        {
            SaveSettingsCore();
            return;
        }

        _isSavePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>立即取消待执行的防抖并同步写入 Settings.json。</summary>
    public void FlushSettingsSave()
    {
        _saveTimer?.Stop();
        if (!_isSavePending)
            return;
        SaveSettingsCore();
    }

    private void SaveSettingsCore()
    {
        _isSavePending = false;
        try
        {
            AtomicFile.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize<Settings>(Settings));
            _logger.LogInformation("写入配置文件: {Path} 变更属性: {Property}", AppPaths.SettingsFile, _lastChangedProperty ?? nameof(Settings));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存配置文件失败: {Path}", AppPaths.SettingsFile);
        }
    }

    public event PropertyChangedEventHandler? OnSettingsChanged;

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings))
            SubscribeSettings();
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        FlushSettingsSave();
        return Task.CompletedTask;
    }

    public Settings Settings
    {
        get => _settings;
        set
        {
            if (Equals(value, _settings)) return;
            _settings = value;
            OnPropertyChanged();
        }
    }
}
