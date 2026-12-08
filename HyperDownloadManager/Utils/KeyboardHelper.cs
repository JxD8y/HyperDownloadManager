using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HyperDownloadManager.Utils
{
    public static class KeyboardHelper
    {
        public static bool IsTextInputFocused(DependencyObject? focused = null)
        {
            DependencyObject? element = focused ?? Keyboard.FocusedElement as DependencyObject;
            while (element != null)
            {
                if (element is TextBoxBase || element is PasswordBox)
                    return true;

                element = GetParentObject(element);
            }
            return false;
        }

        public static bool HasSelectedTextInFocusedInput(DependencyObject? focused = null)
        {
            DependencyObject? element = focused ?? Keyboard.FocusedElement as DependencyObject;
            while (element != null)
            {
                if (element is TextBox textBox)
                    return textBox.SelectionLength > 0;

                if (element is RichTextBox richTextBox)
                    return !richTextBox.Selection.IsEmpty;

                if (element is PasswordBox)
                    return true;

                element = GetParentObject(element);
            }
            return false;
        }

        public static bool IsInteractiveControlFocused(DependencyObject? focused = null)
        {
            DependencyObject? element = focused ?? Keyboard.FocusedElement as DependencyObject;
            while (element != null)
            {
                if (element is ButtonBase ||
                    element is ComboBox ||
                    element is ComboBoxItem ||
                    element is MenuItem ||
                    element is ContextMenu ||
                    element is Slider)
                {
                    return true;
                }

                element = GetParentObject(element);
            }
            return false;
        }

        public static bool IsOpenDropDownOrMenu(DependencyObject? focused = null)
        {
            DependencyObject? element = focused ?? Keyboard.FocusedElement as DependencyObject;
            while (element != null)
            {
                if (element is ComboBox combo && combo.IsDropDownOpen)
                    return true;

                if (element is ComboBoxItem)
                    return true;

                if (element is ContextMenu || element is MenuItem)
                    return true;

                element = GetParentObject(element);
            }
            return false;
        }

        public static bool IsValidDownloadUrl(string? candidate, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(candidate))
                return false;

            string trimmed = candidate.Trim();
            if (NetworkUtility.isUrl(trimmed, out Uri? parsed) &&
                parsed != null &&
                parsed.IsAbsoluteUri &&
                (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parsed.Scheme, Uri.UriSchemeFtp, StringComparison.OrdinalIgnoreCase)))
            {
                uri = parsed;
                return true;
            }

            return false;
        }

        public static List<string> ExtractUrls(string? rawText)
        {
            var urls = new List<string>();
            if (string.IsNullOrWhiteSpace(rawText))
                return urls;

            string[] lines = rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string line in lines)
            {
                if (IsValidDownloadUrl(line, out _))
                {
                    urls.Add(line);
                }
            }
            return urls;
        }

        public static bool TryExtractUrl(string? rawText, out string? validUrl)
        {
            validUrl = null;
            if (string.IsNullOrWhiteSpace(rawText))
                return false;

            string candidate = rawText.Trim();
            if (candidate.Contains('\n') || candidate.Contains('\r'))
            {
                string[] lines = candidate.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length == 0)
                    return false;
                candidate = lines[0];
            }

            if (IsValidDownloadUrl(candidate, out _))
            {
                validUrl = candidate;
                return true;
            }

            return false;
        }

        public static int GetNextCircularIndex(int currentIndex, int count)
        {
            if (count <= 0)
                return -1;
            if (currentIndex < 0 || currentIndex >= count)
                return 0;
            return (currentIndex + 1) % count;
        }

        public static int GetNextListIndex(int currentIndex, int count, int delta)
        {
            if (count <= 0)
                return -1;
            if (currentIndex < 0 || currentIndex >= count)
                return delta >= 0 ? 0 : count - 1;
            return Math.Clamp(currentIndex + delta, 0, count - 1);
        }

        private static DependencyObject? GetParentObject(DependencyObject child)
        {
            if (child is Visual || child is System.Windows.Media.Media3D.Visual3D)
            {
                DependencyObject? visualParent = VisualTreeHelper.GetParent(child);
                if (visualParent != null)
                    return visualParent;
            }
            return LogicalTreeHelper.GetParent(child);
        }
    }
}
