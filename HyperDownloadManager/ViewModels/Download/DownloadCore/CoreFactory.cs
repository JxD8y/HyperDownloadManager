using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HyperDownloadManager.ViewModels.Download.DownloadCore
{
    public static class CoreFactory
    {
        //N: contains functions that should be inside utils
        private static long LastDownloadBits = 0;
        public static List<string> Headers = new List<string>();
        public static List<string> NecessaryHeaders = new List<string>()
        {
            "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            "Accept: */*",
            "Accept-Language: en-US,en;q=0.9"
        };
        public static event EventHandler<long>? OnDataTransmitted;
        public static IDownloadCore? CreateDownloadCore(ConfigViewModel? viewModel, DownloadType downloadType)
        {
            IDownloadCore? downloadCore = null;
            switch (downloadType)
            {
                case DownloadType.HttpDownload:
                    downloadCore = new HttpDownloadCore(viewModel);
                    ConfigureHttpDownload(viewModel, downloadCore);
                    break;
                default:
                    return null;
            }
            return downloadCore;
        }
        #region HttpCore
        private static void ConfigureHttpDownload(ConfigViewModel? configViewModel, IDownloadCore? downloadCore)
        {
            if (downloadCore is not HttpDownloadCore httpDownloadCore)
                return;

            configViewModel ??= new ConfigViewModel();

            // Performing Header Import:
            List<string> configHeaders = (configViewModel.Headers ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            RemoveDuplicateHeaders(configHeaders);
            if (configHeaders.Count == 0)
                configHeaders.AddRange(NecessaryHeaders);

            httpDownloadCore.ImportHeader(configHeaders);

            // Performing Proxy Add:
            var configProxy = configViewModel.ProxyViewModel;
            var globalProxy = GlobalSupervisor.NetworkSettingsViewModel?.ProxyViewModel;

            Proxy.ProxyViewModel? effectiveProxy = null;
            if (configProxy is not null && configProxy.ContainsProxy())
                effectiveProxy = configProxy;
            else if (globalProxy is not null && globalProxy.ContainsProxy())
                effectiveProxy = globalProxy;

            if (effectiveProxy is not null)
                httpDownloadCore.TunnelBy(effectiveProxy);
            else if (configProxy is not null)
                httpDownloadCore.TunnelBy(configProxy);
        }
        public static Dictionary<string, string>? ParseHeaders(params string[] headers)
        {
            if (headers == null || headers.Length == 0)
                return null;

            Dictionary<string, string> httpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string header in headers)
            {
                if (string.IsNullOrWhiteSpace(header))
                    continue;

                string[] parsed = header.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (string line in parsed)
                {
                    if (HttpDownloadCore.TryParseHeader(line, out string name, out string value))
                    {
                        httpHeaders[name] = value;
                    }
                }
            }

            return httpHeaders.Count > 0 ? httpHeaders : null;
        }
        public static List<string> RemoveDuplicateHeaders(List<string> headers)
        {
            if (headers == null || headers.Count == 0)
                return headers ?? new List<string>();

            var deduped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();

            foreach (string rawHeader in headers)
            {
                if (!HttpDownloadCore.TryParseHeader(rawHeader, out string name, out string value))
                    continue;

                if (!deduped.ContainsKey(name))
                    orderedKeys.Add(name);

                deduped[name] = $"{name}: {value}";
            }

            headers.Clear();
            foreach (string key in orderedKeys)
            {
                headers.Add(deduped[key]);
            }
            return headers;
        }

        public static string MergeHeaders(string? baseHeaders, string? overrideHeaders)
        {
            var combined = new List<string>();
            foreach (string? source in new[] { baseHeaders, overrideHeaders })
            {
                if (string.IsNullOrWhiteSpace(source))
                    continue;

                combined.AddRange(source.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            RemoveDuplicateHeaders(combined);
            return string.Join("\n", combined);
        }
        public static IEnumerable<T> GetIEnumerable<T>(T data)
        {
            yield return data;
        }
        #endregion
    }
}
