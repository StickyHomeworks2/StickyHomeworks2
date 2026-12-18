using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StickyHomeworks.Core;
using StickyHomeworks.Models;

namespace StickyHomeworks.Services;
public class TimeMachineService : IHostedService, INotifyPropertyChanged
{
    private const string IndexFile = "backup_index.json";
    private const int MaxBackupCount = 20;
    
    private readonly ProfileService _profileService;
    private readonly ILogger<TimeMachineService> _logger;
    private ObservableCollection<BackupInfo> _backups = new();
    private bool _isRestoring;

    public ObservableCollection<BackupInfo> Backups
    {
        get => _backups;
        set
        {
            if (Equals(value, _backups)) return;
            _backups = value;
            OnPropertyChanged();
        }
    }
    public bool IsRestoring
    {
        get => _isRestoring;
        set
        {
            if (value == _isRestoring) return;
            _isRestoring = value;
            OnPropertyChanged();
        }
    }

    public event EventHandler? BackupCreated;
    public event EventHandler? RestoreCompleted;
    public event PropertyChangedEventHandler? PropertyChanged;

    public TimeMachineService(ProfileService profileService, ILogger<TimeMachineService> logger)
    {
        _profileService = profileService;
        _logger = logger;
        LoadBackupIndex();
    }
    public void CreateBackup(ListView? listView)
    {
        try
        {
            EnsureBackupDirExists();

            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var backupId = Guid.NewGuid().ToString("N")[..8];
            var profileFileName = $"profile_{timestamp}_{backupId}.json";
            var previewFileName = $"preview_{timestamp}_{backupId}.png";
            // 直接把内存中最新的 Profile 序列化写入备份，避免依赖尚在防抖、可能尚未落盘的 Profile.json
            File.WriteAllText(
                Path.Combine(AppPaths.BackupDirectory, profileFileName),
                JsonSerializer.Serialize(_profileService.Profile));
            if (listView is { ActualWidth: > 0, ActualHeight: > 0 })
            {
                GeneratePreviewImage(listView, Path.Combine(AppPaths.BackupDirectory, previewFileName));
            }
            Backups.Insert(0, new BackupInfo
            {
                BackupTime = DateTime.Now,
                ProfileFileName = profileFileName,
                PreviewImageFileName = previewFileName
            });
            while (Backups.Count > MaxBackupCount)
            {
                RemoveBackupFiles(Backups[^1]);
                Backups.RemoveAt(Backups.Count - 1);
            }

            SaveBackupIndex();
            _logger.LogInformation("创建备份 {BackupId}，当前共 {Count} 个备份", backupId, Backups.Count);
            BackupCreated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建备份失败");
        }
    }
    private void GeneratePreviewImage(ListView listView, string outputPath)
    {
        try
        {
            const double scale = 1.5;
            var width = (int)(listView.ActualWidth * scale + 100);
            var height = (int)(listView.ActualHeight * scale + 100);

            var finalVisual = new DrawingVisual();
            using (var ctx = finalVisual.RenderOpen())
            {
                var bg = Application.Current.FindResource("MaterialDesignPaper") as Brush ?? Brushes.White;
                ctx.DrawRectangle(bg, null, new Rect(0, 0, width, height));
                var brush = new VisualBrush(listView) { Stretch = Stretch.None };
                ctx.DrawRectangle(brush, null, new Rect(50, 50, listView.ActualWidth * scale, listView.ActualHeight * scale));
            }

            var bitmap = new RenderTargetBitmap(width, height, 96d, 96d, PixelFormats.Default);
            bitmap.Render(finalVisual);
            
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            
            using var stream = new FileStream(outputPath, FileMode.Create);
            encoder.Save(stream);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "生成预览图失败");
        }
    }
    public async Task RestoreBackup(BackupInfo backup)
    {
        try
        {
            IsRestoring = true;
            
            var backupPath = Path.Combine(AppPaths.BackupDirectory, backup.ProfileFileName);
            if (!File.Exists(backupPath))
            {
                throw new FileNotFoundException("备份文件不存在");
            }

            var json = await File.ReadAllTextAsync(backupPath);
            var profile = JsonSerializer.Deserialize<Profile>(json) ?? throw new InvalidDataException("备份数据格式无效");

            _profileService.Profile = profile;
            _profileService.SaveProfile();
            _profileService.FlushProfileSave();
            _logger.LogInformation("恢复备份 {BackupId} (创建于 {BackupTime})", backup.ProfileFileName, backup.BackupTime.ToString("yyyy-MM-dd HH:mm:ss"));

            await Task.Delay(100);
            IsRestoring = false;
            RestoreCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            IsRestoring = false;
            throw;
        }
    }    
    public void RemoveBackup(BackupInfo backup)
    {
        RemoveBackupFiles(backup);
        Backups.Remove(backup);
        SaveBackupIndex();
        _logger.LogInformation("删除备份 {BackupId}", backup.ProfileFileName);
    }
    public void ClearAllBackups()
    {
        var count = Backups.Count;
        foreach (var backup in Backups.ToList())
        {
            RemoveBackup(backup);
        }
        if (count > 0) _logger.LogInformation("清除全部 {Count} 个备份", count);
    }
    public string GetPreviewImagePath(BackupInfo backup) => Path.Combine(AppPaths.BackupDirectory, backup.PreviewImageFileName);

    private void EnsureBackupDirExists()
    {
        if (!Directory.Exists(AppPaths.BackupDirectory))
        {
            Directory.CreateDirectory(AppPaths.BackupDirectory);
        }
    }

    private void RemoveBackupFiles(BackupInfo backup)
    {
        try
        {
            var profilePath = Path.Combine(AppPaths.BackupDirectory, backup.ProfileFileName);
            var previewPath = Path.Combine(AppPaths.BackupDirectory, backup.PreviewImageFileName);
            if (File.Exists(profilePath)) File.Delete(profilePath);
            if (File.Exists(previewPath)) File.Delete(previewPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除备份文件失败 {BackupId}", backup.ProfileFileName);
        }
    }

    private void LoadBackupIndex()
    {
        try
        {
            var indexPath = Path.Combine(AppPaths.BackupDirectory, IndexFile);
            if (!File.Exists(indexPath)) return;

            var json = File.ReadAllText(indexPath);
            var backups = JsonSerializer.Deserialize<ObservableCollection<BackupInfo>>(json);
            if (backups == null) return;

            Backups = backups;
            for (int i = Backups.Count - 1; i >= 0; i--)
            {
                if (!File.Exists(Path.Combine(AppPaths.BackupDirectory, Backups[i].ProfileFileName)))
                {
                    Backups.RemoveAt(i);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载备份索引失败");
        }
    }

    private void SaveBackupIndex()
    {
        try
        {
            EnsureBackupDirExists();
            File.WriteAllText(Path.Combine(AppPaths.BackupDirectory, IndexFile), JsonSerializer.Serialize(Backups));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存备份索引失败");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
