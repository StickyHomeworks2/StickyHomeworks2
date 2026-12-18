namespace StickyHomeworks.Core;

/// <summary>
/// 崩溃安全的原子文本写入：先写临时文件，再原子替换目标文件，避免写入中途崩溃导致文件损坏。
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = path + ".tmp";
        try
        {
            File.WriteAllText(tempPath, contents);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // 忽略清理临时文件的失败
            }
            throw;
        }
    }
}
