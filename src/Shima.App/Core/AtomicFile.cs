using System.IO;
using System.Text;
using System.Text.Json;

namespace Shima.Core;

/// <summary>
/// 原子文件写入与损坏配置备份辅助类。
/// 写盘一律先写同目录唯一临时文件再原子覆盖，避免中途崩溃或断电留下半截 JSON。
/// </summary>
internal static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void WriteText(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            // WriteThrough + Flush(true)：确保临时文件内容真正落盘后再替换，
            // 否则断电时可能出现"改名已生效、数据还在缓存里"的零字节文件
            var bytes = Utf8NoBom.GetBytes(content);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       bufferSize: 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                // File.Replace 走 ReplaceFile，原子替换并保留目标文件的 ACL 等属性
                try
                {
                    File.Replace(tmp, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when ((ex is IOException or PlatformNotSupportedException) && File.Exists(tmp))
                {
                    // 部分文件系统（FAT / 某些网络盘）不支持 ReplaceFile，退回普通覆盖移动
                    File.Move(tmp, fullPath, overwrite: true);
                }
            }
            else
            {
                File.Move(tmp, fullPath, overwrite: true);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
            }
            throw;
        }
    }

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = JsonSerializer.Serialize(value, options);
        WriteText(path, json);
    }

    public static string? BackupCorrupt(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath)) return null;

            var backupPath = fullPath + ".corrupt";
            if (File.Exists(backupPath))
            {
                var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                var candidate = $"{fullPath}.{stamp}.corrupt";
                backupPath = File.Exists(candidate)
                    ? $"{fullPath}.{stamp}.{Guid.NewGuid():N}.corrupt"
                    : candidate;
            }

            File.Copy(fullPath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }
}
