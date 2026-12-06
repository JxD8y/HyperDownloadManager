using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Proxy;

namespace HyperDownloadManager.ViewModels.Download.DownloadCore
{
    internal class HttpDownloadCore : IDownloadCore
    {
        #region Properties
        private HttpClient? httpClient;
        private long receivedBytes = 0;
        private long agoReceivedBytes = 0;
        private bool corePrepared = false;
        private byte[] buffer = new byte[2048];
        private HttpMessageHandler? httpHandler;
        private ProxyViewModel? configuredProxy;
        private List<string>? workingHeaders;
        private CancellationTokenSource? downloadCts;
        private readonly object clientLock = new object();
        private uint configuredConnections = 0;
        public ConfigViewModel ConfigViewModel { get; set; } = new ConfigViewModel();
        public bool IsWorking { get; set; }
        public bool Completed { get; set; }
        public bool ResumeSupport { get; set; }
        public event EventHandler<DataReceivedEventArgs>? OnDataReceived;
        public event EventHandler<EventArgs>? OnCompleted;
        #endregion

        internal static bool TryParseHeader(string? rawHeader, out string name, out string value)
        {
            name = string.Empty;
            value = string.Empty;
            if (string.IsNullOrWhiteSpace(rawHeader))
                return false;

            string trimmed = rawHeader.Trim();
            int colonIndex = trimmed.IndexOf(':');
            if (colonIndex <= 0)
                return false;

            name = trimmed[..colonIndex].Trim();
            value = trimmed[(colonIndex + 1)..].Trim();
            return !string.IsNullOrWhiteSpace(name);
        }

        private static void ApplyHeaders(HttpRequestHeaders targetHeaders, IEnumerable<string>? headers)
        {
            if (headers == null)
                return;

            foreach (string rawHeader in headers)
            {
                if (TryParseHeader(rawHeader, out string name, out string value))
                {
                    targetHeaders.Remove(name);
                    targetHeaders.TryAddWithoutValidation(name, value);
                }
            }
        }

        private static SocketsHttpHandler CreateHandler(ProxyViewModel? proxyViewModel, uint maxConnections)
        {
            var handler = new SocketsHttpHandler
            {
                CookieContainer = new CookieContainer(),
                UseCookies = true,
                AllowAutoRedirect = true,
                MaxConnectionsPerServer = Math.Max(1, (int)maxConnections),
                EnableMultipleHttp2Connections = true,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseProxy = false
            };

            if (proxyViewModel is not null)
            {
                switch (proxyViewModel.ProxyType)
                {
                    case ProxyType.None:
                        handler.UseProxy = false;
                        break;
                    case ProxyType.Http:
                        if (string.IsNullOrWhiteSpace(proxyViewModel.ProxyAddress))
                            throw new ArgumentException("HTTP proxy address cannot be empty.");
                        if (proxyViewModel.Port == 0 || proxyViewModel.Port > 65535)
                            throw new ArgumentOutOfRangeException(nameof(proxyViewModel), "HTTP proxy port must be between 1 and 65535.");

                        var webProxy = new WebProxy(proxyViewModel.ProxyAddress.Trim(), (int)proxyViewModel.Port);
                        if (!string.IsNullOrEmpty(proxyViewModel.User))
                            webProxy.Credentials = new NetworkCredential(proxyViewModel.User, proxyViewModel.Pass ?? string.Empty);

                        handler.Proxy = webProxy;
                        handler.UseProxy = true;
                        break;
                    case ProxyType.Socks4:
                    case ProxyType.Socks5:
                        throw new NotSupportedException($"Proxy type {proxyViewModel.ProxyType} is not currently supported.");
                }
            }

            return handler;
        }

        private static ProxyViewModel? ResolveEffectiveProxy(ConfigViewModel configViewModel)
        {
            if (configViewModel.ProxyViewModel is not null && configViewModel.ProxyViewModel.ContainsProxy())
                return configViewModel.ProxyViewModel;

            ProxyViewModel? globalProxy = GlobalSupervisor.NetworkSettingsViewModel?.ProxyViewModel;
            if (globalProxy is not null && globalProxy.ContainsProxy())
                return globalProxy;

            return configViewModel.ProxyViewModel;
        }

        public static async Task<DownloadUriInfo?> GetUrlInfo(Uri uri, ConfigViewModel? configViewModel)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri), "uri was null");

            configViewModel ??= new ConfigViewModel();

            IEnumerable<string> configuredHeaders = (configViewModel.Headers ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (!configuredHeaders.Any())
                configuredHeaders = CoreFactory.NecessaryHeaders;

            using SocketsHttpHandler handler = CreateHandler(ResolveEffectiveProxy(configViewModel), configViewModel.Connections);
            using var infoClient = new HttpClient(handler, disposeHandler: true);
            ApplyHeaders(infoClient.DefaultRequestHeaders, configuredHeaders);

            bool acceptRange = false;
            bool headSucceeded = false;
            long? resolvedLength = null;
            Uri? finalUri = uri;
            string? suggestedFileName = null;

            static string? ExtractDispositionFileName(HttpResponseMessage resp)
            {
                string? raw = resp.Content.Headers.ContentDisposition?.FileNameStar
                              ?? resp.Content.Headers.ContentDisposition?.FileName;
                if (string.IsNullOrWhiteSpace(raw))
                    return null;
                string cleaned = Path.GetFileName(raw.Trim().Trim('"'));
                return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
            }

            try
            {
                using var headRequest = new HttpRequestMessage(HttpMethod.Head, uri);
                using HttpResponseMessage headResp = await infoClient.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead);
                if (headResp.IsSuccessStatusCode)
                {
                    headSucceeded = true;
                    resolvedLength = headResp.Content.Headers.ContentLength;
                    finalUri = headResp.RequestMessage?.RequestUri ?? uri;
                    suggestedFileName ??= ExtractDispositionFileName(headResp);

                    bool explicitlyDisabled = headResp.Headers.AcceptRanges.Any(v =>
                        string.Equals(v, "none", StringComparison.OrdinalIgnoreCase));
                    acceptRange = !explicitlyDisabled && headResp.Headers.AcceptRanges.Any(v =>
                        string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (HttpRequestException)
            {
                // Some servers reject HEAD requests; fall back to a ranged GET probe below.
            }

            if (!headSucceeded || !acceptRange || resolvedLength == null)
            {
                using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, uri);
                rangeRequest.Headers.Range = new RangeHeaderValue(0, 99);
                using HttpResponseMessage rangeResp = await infoClient.SendAsync(rangeRequest, HttpCompletionOption.ResponseHeadersRead);

                if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
                {
                    acceptRange = true;
                    headSucceeded = true;
                    finalUri = rangeResp.RequestMessage?.RequestUri ?? finalUri;
                    suggestedFileName ??= ExtractDispositionFileName(rangeResp);
                    resolvedLength ??= rangeResp.Content.Headers.ContentRange?.Length;
                }
                else if (rangeResp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    using var plainRequest = new HttpRequestMessage(HttpMethod.Get, uri);
                    using HttpResponseMessage plainResp = await infoClient.SendAsync(plainRequest, HttpCompletionOption.ResponseHeadersRead);
                    if (plainResp.IsSuccessStatusCode)
                    {
                        acceptRange = false;
                        headSucceeded = true;
                        finalUri = plainResp.RequestMessage?.RequestUri ?? finalUri;
                        suggestedFileName ??= ExtractDispositionFileName(plainResp);
                        resolvedLength ??= plainResp.Content.Headers.ContentLength;
                    }
                }
                else if (rangeResp.IsSuccessStatusCode)
                {
                    acceptRange = false;
                    headSucceeded = true;
                    finalUri = rangeResp.RequestMessage?.RequestUri ?? finalUri;
                    suggestedFileName ??= ExtractDispositionFileName(rangeResp);
                    resolvedLength ??= rangeResp.Content.Headers.ContentLength;
                }
            }

            if (headSucceeded)
            {
                long size = resolvedLength ?? 0;
                var info = new DownloadUriInfo(acceptRange, new UnitValue(size), finalUri, null);
                if (!string.IsNullOrWhiteSpace(suggestedFileName))
                    info.FileName = suggestedFileName;
                return info;
            }

            return null;
        }

        public HttpDownloadCore(ConfigViewModel? viewModel)
        {
            this.ConfigViewModel = viewModel ?? new ConfigViewModel();
        }

        public void ImportHeader(List<string>? headers)
        {
            if (IsWorking)
                return;

            List<string> effectiveHeaders = (headers != null && headers.Any(h => TryParseHeader(h, out _, out _)))
                ? headers
                : CoreFactory.NecessaryHeaders;

            workingHeaders = new List<string>(effectiveHeaders);

            if (httpClient != null && corePrepared)
            {
                ApplyHeaders(httpClient.DefaultRequestHeaders, workingHeaders);
            }
        }

        public void TunnelBy(ProxyViewModel? proxyViewModel)
        {
            if (IsWorking)
                return;

            if (proxyViewModel is null)
                throw new ArgumentNullException(nameof(proxyViewModel), "proxyViewModel was null");

            configuredProxy = proxyViewModel;
            resetClient();
        }

        private void CreateHttpClient()
        {
            uint desiredConnections = Math.Max(1u, ConfigViewModel.Connections);
            lock (clientLock)
            {
                if (!corePrepared || httpClient == null || configuredConnections != desiredConnections)
                {
                    httpClient?.Dispose();
                    httpHandler = CreateHandler(configuredProxy, desiredConnections);
                    httpClient = new HttpClient(httpHandler, disposeHandler: true);
                    ApplyHeaders(httpClient.DefaultRequestHeaders, workingHeaders ?? CoreFactory.NecessaryHeaders);
                    configuredConnections = desiredConnections;
                    corePrepared = true;
                }
            }
        }

        public async Task<SectionDownloadResult> DownloadSectionAsync(
            DownloadSection section,
            long totalFileSize,
            Stream outputStream,
            Func<long, bool>? canContinue,
            Action<int>? onBytesWritten,
            CancellationToken cancellationToken)
        {
            if (section == null)
                throw new ArgumentNullException(nameof(section));
            if (outputStream == null)
                throw new ArgumentNullException(nameof(outputStream));

            long currentOffset = section.CurrentOffset;
            if (section.EndOffset >= 0 && currentOffset > section.EndOffset)
            {
                return new SectionDownloadResult(SectionDownloadStatus.Completed, 0);
            }

            CreateHttpClient();
            HttpClient? client = httpClient;
            if (client == null)
                return new SectionDownloadResult(SectionDownloadStatus.Error, 0, "HttpClient was not initialized.");

            Uri targetUri = GetTargetUri();
            bool ensure200 = GlobalSupervisor.NetworkSettingsViewModel?.EnsureSiteReturn200 ?? false;

            bool useRange = ResumeSupport && (section.EndOffset >= 0 || currentOffset > 0);
            bool expectPartialContent = useRange && (
                currentOffset > 0 ||
                (section.EndOffset >= 0 && totalFileSize > 0 && section.EndOffset < totalFileSize - 1));

            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            if (useRange)
            {
                request.Headers.Range = section.EndOffset >= 0
                    ? new RangeHeaderValue(currentOffset, section.EndOffset)
                    : new RangeHeaderValue(currentOffset, null);
            }

            long writtenThisRun = 0;
            try
            {
                using HttpResponseMessage responseMessage = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (!responseMessage.IsSuccessStatusCode)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        writtenThisRun,
                        $"Site returned HTTP {(int)responseMessage.StatusCode} ({responseMessage.StatusCode})");
                }

                if (ensure200 &&
                    responseMessage.StatusCode != HttpStatusCode.OK &&
                    responseMessage.StatusCode != HttpStatusCode.PartialContent)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        writtenThisRun,
                        $"Site did not return HTTP 200/206 (returned {(int)responseMessage.StatusCode})");
                }

                if (expectPartialContent && responseMessage.StatusCode != HttpStatusCode.PartialContent)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        writtenThisRun,
                        "Server ignored the Range header and did not return 206 Partial Content.");
                }

                int bufferSize = (int)Math.Max(65536, GlobalSupervisor.NetworkSettingsViewModel?.BufferSize ?? 65536);
                byte[] localBuffer = new byte[bufferSize];
                long remaining = section.EndOffset >= 0
                    ? (section.EndOffset - currentOffset + 1)
                    : long.MaxValue;

                using Stream siteContentStream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken);
                while (remaining > 0 && !cancellationToken.IsCancellationRequested)
                {
                    if (canContinue != null && !canContinue(0))
                        return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun);

                    int toRead = (int)Math.Min(localBuffer.Length, remaining);
                    int readBytes = await siteContentStream.ReadAsync(localBuffer, 0, toRead, cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                        return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun);

                    if (readBytes == 0)
                        break;

                    if (canContinue != null && !canContinue(readBytes))
                        return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun);

                    outputStream.Write(localBuffer, 0, readBytes);
                    section.DownloadedBytes += readBytes;
                    remaining -= readBytes;
                    writtenThisRun += readBytes;
                    onBytesWritten?.Invoke(readBytes);
                }

                outputStream.Flush();

                if (cancellationToken.IsCancellationRequested)
                    return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun);

                if (section.EndOffset >= 0 && remaining > 0)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        writtenThisRun,
                        $"Stream ended early with {remaining} bytes remaining in section {section.Index}.");
                }

                return new SectionDownloadResult(SectionDownloadStatus.Completed, writtenThisRun);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try { outputStream.Flush(); } catch { }
                return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun);
            }
            catch (Exception ex)
            {
                try { outputStream.Flush(); } catch { }
                return new SectionDownloadResult(SectionDownloadStatus.Error, writtenThisRun, ex.Message);
            }
        }

        private Uri GetTargetUri()
        {
            string? url = ConfigViewModel?.model?.CurrentUrl;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? targetUri))
                throw new InvalidOperationException("Invalid or empty download URL.");

            return targetUri;
        }

        private static RangeHeaderValue? BuildRangeHeader(long from, long totalFileSize)
        {
            if (from < 0)
                throw new ArgumentOutOfRangeException(nameof(from), "Offset cannot be negative.");

            if (totalFileSize > 0)
            {
                if (from >= totalFileSize)
                    return null;

                return new RangeHeaderValue(from, totalFileSize - 1);
            }

            return new RangeHeaderValue(from, null);
        }

        public async Task<bool> GetFrom(long offset, long fileSize)
        {
            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");

            if (IsWorking)
                return false;

            CreateHttpClient();
            if (httpClient == null)
                return false;

            Uri targetUri = GetTargetUri();
            bool ensure200 = GlobalSupervisor.NetworkSettingsViewModel?.EnsureSiteReturn200 ?? false;
            bool requestingRange = ResumeSupport && !Completed && offset > 0;

            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            if (requestingRange)
            {
                RangeHeaderValue? range = BuildRangeHeader(offset, fileSize);
                if (range == null)
                {
                    this.receivedBytes = offset;
                    this.agoReceivedBytes = offset;
                    completed();
                    return true;
                }
                request.Headers.Range = range;
            }

            var cts = new CancellationTokenSource();
            HttpResponseMessage? responseMessage = null;
            try
            {
                responseMessage = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                if (!responseMessage.IsSuccessStatusCode)
                    throw new HttpRequestException($"Site returned HTTP {(int)responseMessage.StatusCode} ({responseMessage.StatusCode})");

                if (ensure200 &&
                    responseMessage.StatusCode != HttpStatusCode.OK &&
                    responseMessage.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new HttpRequestException($"Site did not return HTTP 200/206 (returned {(int)responseMessage.StatusCode})");
                }

                if (requestingRange && responseMessage.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new InvalidOperationException("Server ignored the Range header and did not return 206 Partial Content; cannot safely resume.");
                }

                long expectedTotalBytes = 0;
                if (fileSize > 0)
                    expectedTotalBytes = fileSize;
                else if (responseMessage.Content.Headers.ContentRange?.Length is long contentRangeLength)
                    expectedTotalBytes = contentRangeLength;
                else if (responseMessage.Content.Headers.ContentLength is long contentLength)
                    expectedTotalBytes = offset + contentLength;

                int bufferSize = (int)Math.Max(1024, GlobalSupervisor.NetworkSettingsViewModel?.BufferSize ?? 2048);
                if (buffer.Length != bufferSize)
                    buffer = new byte[bufferSize];

                this.Completed = false;
                this.IsWorking = true;
                this.receivedBytes = offset;
                this.agoReceivedBytes = offset;

                Interlocked.Exchange(ref downloadCts, cts)?.Cancel();
                _ = Task.Run(() => ReadLoopAsync(responseMessage, cts, expectedTotalBytes));
                return true;
            }
            catch
            {
                responseMessage?.Dispose();
                cts.Dispose();
                throw;
            }
        }

        private async Task ReadLoopAsync(HttpResponseMessage responseMessage, CancellationTokenSource cts, long expectedTotalBytes)
        {
            CancellationToken token = cts.Token;
            try
            {
                using (responseMessage)
                using (Stream siteContentStream = await responseMessage.Content.ReadAsStreamAsync(token))
                {
                    while (IsWorking && !token.IsCancellationRequested)
                    {
                        int readBytes = await siteContentStream.ReadAsync(buffer, 0, buffer.Length, token);
                        if (!IsWorking || token.IsCancellationRequested)
                            break;

                        if (readBytes > 0)
                        {
                            agoReceivedBytes = receivedBytes;
                            receivedBytes += readBytes;
                            PerformWrite(readBytes);
                        }
                        else
                        {
                            if (expectedTotalBytes > 0 && receivedBytes < expectedTotalBytes)
                            {
                                IsWorking = false;
                                OnDataReceived?.Invoke(this, new DataReceivedEventArgs(true));
                            }
                            else
                            {
                                completed();
                            }
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!IsWorking || token.IsCancellationRequested)
            {
                // Paused or cancelled cleanly.
            }
            catch
            {
                if (IsWorking && !token.IsCancellationRequested)
                {
                    IsWorking = false;
                    OnDataReceived?.Invoke(this, new DataReceivedEventArgs(true));
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref downloadCts, null, cts);
                cts.Dispose();
            }
        }

        public async Task<byte[]?> GetBytes(int offset, int length)
        {
            if (!this.ResumeSupport)
                throw new InvalidOperationException("This server does not support resume");

            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");

            if (length <= 0)
                throw new ArgumentOutOfRangeException(nameof(length), "Length must be positive.");

            CreateHttpClient();
            if (httpClient == null)
                throw new NullReferenceException("HttpClient was null");

            Uri targetUri = GetTargetUri();
            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            request.Headers.Range = new RangeHeaderValue(offset, (long)offset + length - 1);

            using HttpResponseMessage resp = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, CancellationToken.None);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"Site returned HTTP {(int)resp.StatusCode} ({resp.StatusCode})");

            if (offset > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidOperationException("Server ignored the Range header and did not return 206 Partial Content.");

            byte[] result = new byte[length];
            int totalRead = 0;
            using Stream contentStream = await resp.Content.ReadAsStreamAsync();
            while (totalRead < length)
            {
                int bytesRead = await contentStream.ReadAsync(result, totalRead, length - totalRead);
                if (bytesRead == 0)
                    break;
                totalRead += bytesRead;
            }

            if (totalRead == 0)
                return null;

            if (totalRead < length)
            {
                Array.Resize(ref result, totalRead);
            }
            return result;
        }

        private void PerformWrite(int writeSize)
        {
            if (IsWorking && OnDataReceived != null)
            {
                OnDataReceived(this, new DataReceivedEventArgs(receivedBytes, agoReceivedBytes, writeSize, buffer));
            }
        }

        private void completed()
        {
            this.IsWorking = false;
            this.Completed = true;
            this.OnCompleted?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            IsWorking = false;
            try
            {
                Interlocked.Exchange(ref downloadCts, null)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void resetClient()
        {
            if (!IsWorking)
            {
                this.httpClient?.Dispose();
                this.httpClient = null;
                this.httpHandler = null;
                corePrepared = false;
            }
        }
    }
}
