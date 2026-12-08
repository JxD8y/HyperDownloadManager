using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.ViewModels.Proxy;
using Xceed.Wpf.Toolkit.PropertyGrid.Attributes;

namespace HyperDownloadManager.Utils
{
    public static class NetworkUtility
    {
        private static bool Observing = false;
        private static CancellationTokenSource ConnectionCheckerCancellationToken = new CancellationTokenSource();
        private static readonly object ConnectivityObserverLock = new object();
        public static string DefaultPingHost1 = "4.2.2.4";
        public static string DefaultPingHost2 = "google.com";
        public const long BUFFERSIZE = 2048;
        public static event EventHandler<bool>? OnNetworkConnectivityChanged;

        #region Info
        static bool lastStateNetwork = true;
        public async static void StartNetworkConnectivityObservation()
        {
            if (!GlobalSupervisor.GeneralSettingsViewModel.NotifyOnState)
                return;

            CancellationToken token;
            lock (ConnectivityObserverLock)
            {
                if (Observing)
                    return;

                Observing = true;
                ConnectionCheckerCancellationToken = new CancellationTokenSource();
                token = ConnectionCheckerCancellationToken.Token;
            }

            try
            {
                await Task.Run(async () =>
                {
                    int consecutiveFailures = 0;
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            bool probeOk = ProbeInternetConnectivity();
                            if (probeOk)
                            {
                                consecutiveFailures = 0;
                                if (OnNetworkConnectivityChanged != null && !lastStateNetwork)
                                {
                                    lastStateNetwork = true;
                                    OnNetworkConnectivityChanged(null, true);
                                }
                            }
                            else
                            {
                                consecutiveFailures++;
                                if (consecutiveFailures >= 2 && OnNetworkConnectivityChanged != null && lastStateNetwork)
                                {
                                    lastStateNetwork = false;
                                    OnNetworkConnectivityChanged(null, false);
                                }
                            }
                        }
                        catch
                        {
                        }

                        await Task.Delay(3000, token).ConfigureAwait(false);
                    }
                }, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private static bool ProbeInternetConnectivity()
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                return false;

            try
            {
                using var ping = new Ping();
                PingReply rp = ping.Send(DefaultPingHost2, 1500);
                if (rp.Status == IPStatus.Success)
                    return true;
            }
            catch { }

            // Fallback to TCP connect in case ICMP is blocked on the network.
            return MeasureTcpConnectMs(DefaultPingHost2, 443, 1500) >= 0 ||
                   MeasureTcpConnectMs("1.1.1.1", 443, 1500) >= 0;
        }
        public static void StopNetworkConnectivityObservation()
        {
            lock (ConnectivityObserverLock)
            {
                try { ConnectionCheckerCancellationToken.Cancel(); } catch { }
                try { ConnectionCheckerCancellationToken.Dispose(); } catch { }
                ConnectionCheckerCancellationToken = new CancellationTokenSource();
                Observing = false;
            }
        }
        #endregion
        #region Utils
        public static bool TryConvertToUri(string url, out Uri? uri)
        {
            bool isUrl = Uri.IsWellFormedUriString(url, UriKind.Absolute);
            if (isUrl)
            {
                Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out uri);
            }
            else
                uri = null;
            return isUrl;
        }
        public static bool isUrl(string url)
        {
            if (Regex.IsMatch(url, @"\b((25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)(\.|$)){4}\b") || Regex.IsMatch(url, @"((([A-Za-z]{3,9}:(?:\/\/)?)(?:[-;:&=\+\$,\w]+@)?[A-Za-z0-9.-]+|(?:www.|[-;:&=\+\$,\w]+@)[A-Za-z0-9.-]+)((?:\/[\+~%\/.\w_]*)?\??(?:[-\+=&;%@.\w_]*)#?(?:[\w]*))?)") || Regex.IsMatch(url, @"^([a-zA-Z0-9](?:(?:[a-zA-Z0-9-]*|(?<!-)\.(?![-.]))*[a-zA-Z0-9]+)?)$"))
            {
                return true;
            }
            return false;
        }
        public static bool isUrl(string url, out Uri? uri)
        {
            uri = null;
            if (Regex.IsMatch(url, @"\b((25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)(\.|$)){4}\b") || Regex.IsMatch(url, @"((([A-Za-z]{3,9}:(?:\/\/)?)(?:[-;:&=\+\$,\w]+@)?[A-Za-z0-9.-]+|(?:www.|[-;:&=\+\$,\w]+@)[A-Za-z0-9.-]+)((?:\/[\+~%\/.\w_]*)?\??(?:[-\+=&;%@.\w_]*)#?(?:[\w]*))?)") || Regex.IsMatch(url, @"^([a-zA-Z0-9](?:(?:[a-zA-Z0-9-]*|(?<!-)\.(?![-.]))*[a-zA-Z0-9]+)?)$"))
            {
                return true && Uri.TryCreate(url, UriKind.Absolute, out uri);
            }
            return false;
        }
        private static readonly ConcurrentDictionary<string, (long PingMs, long TimestampMs)> PingCache =
            new ConcurrentDictionary<string, (long PingMs, long TimestampMs)>(StringComparer.OrdinalIgnoreCase);

        public static long GetCachedServerPing(string server, int port = 443, int cacheTtlMs = 5000)
        {
            if (string.IsNullOrWhiteSpace(server))
                return -1;

            string key = $"{server}:{port}";
            long now = Environment.TickCount64;
            if (PingCache.TryGetValue(key, out var cached) && (now - cached.TimestampMs) < cacheTtlMs)
            {
                return cached.PingMs;
            }

            long measured = GetServerPing(server, port);
            if (PingCache.Count > 256)
                PingCache.Clear();
            PingCache[key] = (measured, Environment.TickCount64);
            return measured;
        }

        public static long GetServerPing(string server, int port = 443)
        {
            if (string.IsNullOrWhiteSpace(server))
                return -1;

            try
            {
                using var ping = new Ping();
                PingReply rp = ping.Send(server, 1000);
                if (rp.Status == IPStatus.Success)
                    return Math.Max(1, rp.RoundtripTime);
            }
            catch
            {
                // Fall back to TCP connect RTT when ICMP is blocked or fails.
            }

            long tcpMs = MeasureTcpConnectMs(server, port, 1500);
            if (tcpMs >= 0)
                return tcpMs;

            if (port != 80)
            {
                tcpMs = MeasureTcpConnectMs(server, 80, 1500);
                if (tcpMs >= 0)
                    return tcpMs;
            }

            return -1;
        }

        private static long MeasureTcpConnectMs(string host, int port, int timeoutMs)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                var sw = Stopwatch.StartNew();
                tcp.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
                if (tcp.Connected)
                {
                    sw.Stop();
                    return Math.Max(1, sw.ElapsedMilliseconds);
                }
            }
            catch { }
            return -1;
        }
        public static string ListToString(List<string> list)
        {
            string merged = "";
            foreach(string item in list)
            {
                merged += item + '\n';
            }
            return merged;
        }
        internal static bool CheckProxy(ProxyViewModel proxyViewModel)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
