using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using HyperDownloadManager.ViewModels.Settings;

namespace HyperDownloadManager.Utils
{
    /// <summary>
    /// Applies Windows Desktop Window Manager (DWM) attributes to native WPF windows
    /// so the OS title bar, caption color, text color, and borders match the active app theme.
    /// </summary>
    public static class DwmHelper
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_CAPTION_COLOR = 35;
        private const int DWMWA_TEXT_COLOR = 36;

        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        /// <summary>
        /// Attaches DWM theme synchronization to a window, applying immediately if its HWND exists
        /// or upon SourceInitialized otherwise.
        /// </summary>
        public static void Attach(Window window)
        {
            if (window == null) return;

            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                ApplyTheme(window);
            }
            else
            {
                window.SourceInitialized += (_, _) => ApplyTheme(window);
            }
        }

        /// <summary>
        /// Re-applies the active theme's DWM title bar styling to every open window.
        /// </summary>
        public static void ApplyToAllWindows()
        {
            if (Application.Current == null) return;

            foreach (Window window in Application.Current.Windows)
            {
                ApplyTheme(window);
            }
        }

        /// <summary>
        /// Applies dark/light mode, caption color, text color, and border color to the given window.
        /// </summary>
        public static void ApplyTheme(Window window)
        {
            if (window == null) return;

            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                bool isDark = GlobalSupervisor.ThemeSettingsViewModel?.ThemeMode != HDMTheme.Light;
                int useDark = isDark ? 1 : 0;

                // Immersive dark mode for native title bar & caption buttons (Win10 1809+ / Win11)
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
                }

                // Windows 11 (Build 22000+) supports exact caption, text, border colors & rounded corners
                if (Environment.OSVersion.Version.Build >= 22000)
                {
                    int cornerPref = DWMWCP_ROUND;
                    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                    Color captionColor = GetThemeColor("ThemeTitleBarColor", isDark ? Color.FromRgb(15, 17, 23) : Color.FromRgb(248, 250, 252));
                    Color textColor = GetThemeColor("ThemeForegroundColor", isDark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(15, 23, 42));
                    Color borderColor = GetThemeColor("ThemeBorderColor", isDark ? Color.FromRgb(46, 52, 70) : Color.FromRgb(203, 213, 225));

                    int captionRef = ToColorRef(captionColor);
                    int textRef = ToColorRef(textColor);
                    int borderRef = ToColorRef(borderColor);

                    DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionRef, sizeof(int));
                    DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textRef, sizeof(int));
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderRef, sizeof(int));
                }
            }
            catch
            {
                // Safely ignore on unsupported Windows versions or headless environments
            }
        }

        private static Color GetThemeColor(string resourceKey, Color fallback)
        {
            if (Application.Current?.TryFindResource(resourceKey) is Color color)
            {
                return color;
            }
            return fallback;
        }

        private static int ToColorRef(Color color)
        {
            return (color.B << 16) | (color.G << 8) | color.R;
        }
    }
}
