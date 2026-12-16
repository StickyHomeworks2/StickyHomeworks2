using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StickyHomeworks.Core;
using StickyHomeworks.Models;

namespace StickyHomeworks.Services;

public class ProfileService : IHostedService, INotifyPropertyChanged
{
    private const int SaveDebounceMilliseconds = 300;

    private Profile _profile = new();
    private readonly SettingsService _settingsService;
    private readonly ILogger<ProfileService> _logger;
    private PropertyChangedEventHandler? _profileHandler;
    private readonly DispatcherTimer? _saveTimer;
    private bool _isSavePending;

    public event EventHandler? ProfileSaved;

    public ProfileService(IHostApplicationLifetime applicationLifetime, SettingsService settingsService, ILogger<ProfileService> logger)
    {
        _settingsService = settingsService;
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
                    SaveProfileCore();
            };
            _saveTimer = timer;
        }

        LoadProfile();
        SubscribeProfile();
    }

    private void SubscribeProfile()
    {
        if (_profileHandler != null)
            Profile.PropertyChanged -= _profileHandler;
        _profileHandler = (sender, args) => SaveProfile();
        Profile.PropertyChanged += _profileHandler;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        FlushProfileSave();
        return Task.CompletedTask;
    }

    public void LoadProfile()
    {
        if (!File.Exists(AppPaths.ProfileFile))
        {
            _logger.LogInformation("未找到 Profile.json，使用默认配置: {Path}", AppPaths.ProfileFile);
            return;
        }
        try
        {
            var json = File.ReadAllText(AppPaths.ProfileFile);
            var r = JsonSerializer.Deserialize<Profile>(json);
            if (r != null)
            {
                r.Homeworks ??= new();
                _logger.LogInformation("已加载 Profile.json: {Path} 共 {HomeworkCount} 条作业", AppPaths.ProfileFile, r.Homeworks.Count);
                Profile = r;
            }
            else
            {
                _logger.LogWarning("Profile.json 反序列化失败，使用默认配置");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 Profile.json 失败，保留原文件并使用默认配置: {Path}", AppPaths.ProfileFile);
        }
    }

    public List<Homework> CleanupOutdated()
    {
        var useDelayed = _settingsService.Settings.DelayedCleanupEnabled && _settingsService.Settings.Autooutwork;
        
        var rm = Profile.Homeworks.Where(i => 
            i.DueTime.Date < DateTime.Today.Date && 
            (!useDelayed || (i.FirstExpiredShowTime.HasValue && i.FirstExpiredShowTime.Value.Date < DateTime.Today.Date))).ToList();
        
        foreach (var i in rm) Profile.Homeworks.Remove(i);
        if (rm.Count > 0)
        {
            var details = string.Join(", ", rm.Select(h => $"{h.Subject ?? "(无科目)"}(截止:{h.DueTime:yyyy-MM-dd})"));
            _logger.LogInformation("清理了 {Count} 条过期作业: {Details}", rm.Count, details);
        }
        return rm;
    }

    public List<Homework> GetExpiredHomeworks() => Profile.Homeworks.Where(i => i.DueTime.Date < DateTime.Today.Date).ToList();

    /// <summary>
    /// 请求保存 Profile.json。写入会做 300ms 防抖；连续多次变更只在静默后落盘一次。
    /// 退出或需要立即落盘时请调用 <see cref="FlushProfileSave"/>。
    /// </summary>
    public void SaveProfile()
    {
        if (_saveTimer == null)
        {
            SaveProfileCore();
            return;
        }

        _isSavePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>立即取消待执行的防抖并同步写入 Profile.json。</summary>
    public void FlushProfileSave()
    {
        _saveTimer?.Stop();
        if (!_isSavePending)
            return;
        SaveProfileCore();
    }

    private void SaveProfileCore()
    {
        _isSavePending = false;
        try
        {
            AtomicFile.WriteAllText(AppPaths.ProfileFile, JsonSerializer.Serialize<Profile>(Profile));
            _logger.LogInformation("写入 Profile.json: {Path} 作业数: {Count}", AppPaths.ProfileFile, Profile.Homeworks.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存 Profile.json 失败: {Path}", AppPaths.ProfileFile);
            return;
        }
        ProfileSaved?.Invoke(this, EventArgs.Empty);
    }

    public Profile Profile
    {
        get => _profile;
        set
        {
            if (Equals(value, _profile)) return;
            _profile = value;
            OnPropertyChanged();
            SubscribeProfile();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
