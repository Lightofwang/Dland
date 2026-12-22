using System.Buffers.Binary;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace Shima.Plugins;

internal static class PluginIconLoader
{
    public static bool IsPngPath(string icon) =>
        Regex.IsMatch(icon, @"\A(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-]+\.png\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        && !Regex.IsMatch(icon, @"(?:\A|/)(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:/|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static BitmapSource? LoadPng(string packageDirectory, string icon)
    {
        if (!IsPngPath(icon)) return null;
        try
        {
            var path = Path.GetFullPath(packageDirectory);
            PluginLocalPath.Check(path);
            foreach (var part in icon.Split('/'))
            {
                path = Path.Combine(path, part);
                if (IsLink(path)) return null;
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 33 or > 16 * 1024) return null;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            if (bytes[0] != 0x89 || !bytes.AsSpan(1, 15).SequenceEqual("PNG\r\n\x1a\n\0\0\0\rIHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 64 ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 64) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var bitmap = decoder.Frames[0];
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException
            or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
