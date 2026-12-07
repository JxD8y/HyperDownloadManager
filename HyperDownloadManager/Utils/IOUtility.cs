using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.ViewModels.Download.DownloadIO;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows;

namespace HyperDownloadManager.Utils
{
    public static class IOUtility
    {
        private static readonly object StreamsLock = new object();
        private static int nextStreamId = 0;
        public static Dictionary<int, ThrottledStream> Streams = new Dictionary<int, ThrottledStream>();
        public const int MaxStreamCount = 10000;
        public const string TempExtension = "hdmTemp";
        public static ThrottledStream? CreateStream(string filePath, long maxBytePreSecond, long maxFileSize, FileMode fileMode)
        {
            return CreateStreamInternal(filePath, maxBytePreSecond, null, maxFileSize, fileMode);
        }

        public static ThrottledStream? CreateStream(string filePath, SharedRateLimiter rateLimiter, long maxFileSize, FileMode fileMode)
        {
            return CreateStreamInternal(filePath, 0, rateLimiter, maxFileSize, fileMode);
        }

        private static ThrottledStream? CreateStreamInternal(
            string filePath,
            long maxBytePreSecond,
            SharedRateLimiter? rateLimiter,
            long maxFileSize,
            FileMode fileMode)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            Stream stream = new FileStream(
                filePath,
                fileMode,
                System.IO.FileAccess.ReadWrite,
                FileShare.Read,
                bufferSize: 65536,
                options: FileOptions.SequentialScan | FileOptions.Asynchronous);
            ThrottledStream throttledStream = rateLimiter != null
                ? new ThrottledStream(stream, rateLimiter, maxFileSize, filePath)
                : new ThrottledStream(stream, maxBytePreSecond, maxFileSize, filePath);
            lock (StreamsLock)
            {
                int id;
                do
                {
                    nextStreamId = (nextStreamId + 1) % MaxStreamCount;
                    id = nextStreamId;
                } while (Streams.ContainsKey(id));
                Streams.Add(id, throttledStream);
            }
            return throttledStream;
        }
        public static void CloseStream(int streamId)
        {
            ThrottledStream? throttledStream = null;
            lock (StreamsLock)
            {
                if (Streams.TryGetValue(streamId, out throttledStream))
                {
                    Streams.Remove(streamId);
                }
            }
            throttledStream?.Close();
        }
        public static bool StreamExist(int streamId)
        {
            lock (StreamsLock)
            {
                return Streams.ContainsKey(streamId);
            }
        }
        public static bool StreamExist(ThrottledStream? throttledStream)
        {
            if (throttledStream == null)
                return false;
            lock (StreamsLock)
            {
                return Streams.ContainsValue(throttledStream);
            }
        }
        public static bool CheckFileOpen(string filePath)
        {
            lock (StreamsLock)
            {
                foreach (ThrottledStream throttledStream in Streams.Values)
                {
                    if (string.Equals(throttledStream.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        public static ThrottledStream? GetThrottledStream(string filePath)
        {
            lock (StreamsLock)
            {
                foreach (ThrottledStream throttledStream in Streams.Values)
                {
                    if (string.Equals(throttledStream.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return throttledStream;
                    }
                }
            }
            return null;
        }
        public static int GetStreamID(ThrottledStream? throttledStream)
        {
            if (throttledStream == null)
                throw new ArgumentNullException(nameof(throttledStream), "Stream is null");
            lock (StreamsLock)
            {
                return Streams.First(k => ReferenceEquals(k.Value, throttledStream)).Key;
            }
        }
        public static ThrottledStream? GetThrottledStream(int id)
        {
            lock (StreamsLock)
            {
                return Streams.TryGetValue(id, out ThrottledStream? value) ? value : null;
            }
        }
        private static readonly ConcurrentDictionary<string, BitmapSource?> FileIconCache =
            new ConcurrentDictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);

        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_SMALLICON = 0x000000001;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(
            string pszPath,
            uint dwFileAttributes,
            ref SHFILEINFO psfi,
            uint cbFileInfo,
            uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static BitmapSource? GetFileIcon(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return null;

            string ext = Path.GetExtension(fileName);
            string cacheKey = string.IsNullOrEmpty(ext) ? "__no_ext__" : ext;

            if (FileIconCache.TryGetValue(cacheKey, out BitmapSource? cached))
                return cached;

            BitmapSource? bitmap = ExtractIconForExtension(ext);
            if (FileIconCache.Count < 512)
            {
                FileIconCache.TryAdd(cacheKey, bitmap);
            }
            return bitmap;
        }

        private static BitmapSource? ExtractIconForExtension(string ext)
        {
            string probeName = string.IsNullOrEmpty(ext) ? "file" : "file" + ext;
            var shinfo = new SHFILEINFO();
            IntPtr result = IntPtr.Zero;
            try
            {
                result = SHGetFileInfo(
                    probeName,
                    FILE_ATTRIBUTE_NORMAL,
                    ref shinfo,
                    (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES);

                if (result == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
                    return null;

                BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
                    shinfo.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (shinfo.hIcon != IntPtr.Zero)
                {
                    try { DestroyIcon(shinfo.hIcon); } catch { }
                }
            }
        }
        public static void OpenExplorer(string? fileSavePath)
        {
            ShowInFolder(fileSavePath);
        }

        public static bool ShowInFolder(string? filePath, string? fallbackFolder = null)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"")
                    {
                        UseShellExecute = true
                    });
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(filePath) && Directory.Exists(filePath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{filePath}\"")
                    {
                        UseShellExecute = true
                    });
                    return true;
                }

                string? folder = !string.IsNullOrWhiteSpace(fallbackFolder) && Directory.Exists(fallbackFolder)
                    ? fallbackFolder
                    : (!string.IsNullOrWhiteSpace(filePath) ? Path.GetDirectoryName(filePath) : null);

                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
                    {
                        UseShellExecute = true
                    });
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Failed to open folder: {ex.Message}");
            }
            return false;
        }

        public static bool OpenFile(string? filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    return false;

                Process.Start(new ProcessStartInfo(filePath)
                {
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Failed to open file: {ex.Message}");
                return false;
            }
        }

        internal static float CalculatePercent(long part, long all)
        {
            return (float)(((float)part / (float)all) * 100);
        }

        public static string AdjustFileNameString(string path)
        {
            if (path.Length <= 30)
                return path;
            else
            {
                string ext = Path.GetExtension(path);
                string AdjustedPath = "";
                Match m1 = Regex.Match(path, "(.{1,20})");
                if (m1.Success)
                {
                    string shortedFileName = m1.Groups[1].Value;
                    string Part = "";
                    Match m2 = Regex.Match(path, "\\.part(.*)\\.");
                    if (m2.Success)
                    {
                        Part = m2.Groups[1].Value;
                    }
                    if (!string.IsNullOrEmpty(Part))
                    {
                        AdjustedPath = $"{shortedFileName}(...)part{Part}{ext}";
                    }
                    else
                        AdjustedPath = $"{shortedFileName}(...){ext}";

                }
                else
                    AdjustedPath = path;
                return AdjustedPath;
            }
        }
        public static string? GetSystemDownloadFolder()
        {
            try
            {
                return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", "{374DE290-123F-4565-9164-39C4925E467B}", string.Empty)?.ToString();
            }
            catch (Exception ex) { LogManager.Log(MessageLevel.Error, LogSection.Download, $"fail to find default download folder: {ex.Message}"); return ""; }
        }
    }
}
