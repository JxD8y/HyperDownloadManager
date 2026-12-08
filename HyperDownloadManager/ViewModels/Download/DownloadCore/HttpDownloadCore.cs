using System;
using System.Buffers;
using System.Collections.Concurrent;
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
    public enum UrlProbeFailureReason
    {
        None,
        UnexpectedHtmlErrorPage,
        AccessDenied,
        NotFoundOrHttpError,
        NetworkOrTimeout
    }

    public sealed record UrlProbeResult(
        DownloadUriInfo? Info,
        UrlProbeFailureReason FailureReason = UrlProbeFailureReason.None,
        HttpStatusCode? StatusCode = null,
        string? ErrorDetail = null);

    internal class HttpDownloadCore : IDownloadCore
    {
        #region Properties
        private HttpClient? httpClient;
        private long receivedBytes = 0;
        private long agoReceivedBytes = 0;
        private bool corePrepared = false;
        private byte[]? buffer;
        private HttpMessageHandler? httpHandler;
        private ProxyViewModel? configuredProxy;
        private List<string>? workingHeaders;
        private CancellationTokenSource? downloadCts;
        private readonly object clientLock = new object();
        private readonly object identityLock = new object();
        private readonly CookieContainer sharedCookieContainer = new CookieContainer();
        private readonly ConcurrentDictionary<int, (HttpClient Client, HttpMessageHandler Handler)> slotClients =
            new ConcurrentDictionary<int, (HttpClient Client, HttpMessageHandler Handler)>();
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

        private static SocketsHttpHandler CreateHandler(
            ProxyViewModel? proxyViewModel,
            uint maxConnections,
            ConfigViewModel? configViewModel = null,
            CookieContainer? sharedCookies = null,
            bool forceSeparateTcp = false)
        {
            var handler = new SocketsHttpHandler
            {
                CookieContainer = sharedCookies ?? new CookieContainer(),
                UseCookies = true,
                AllowAutoRedirect = true,
                MaxConnectionsPerServer = Math.Max(1, (int)maxConnections),
                EnableMultipleHttp2Connections = !forceSeparateTcp,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = forceSeparateTcp ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10),
                UseProxy = false
            };

            if (configViewModel != null && !string.IsNullOrEmpty(configViewModel.AuthUser))
            {
                handler.Credentials = new NetworkCredential(configViewModel.AuthUser, configViewModel.AuthPass ?? string.Empty);
                handler.PreAuthenticate = true;
            }

            if (proxyViewModel is not null)
            {
                switch (proxyViewModel.ProxyType)
                {
                    case ProxyType.None:
                        handler.UseProxy = false;
                        break;
                    case ProxyType.Http:
                    case ProxyType.Socks4:
                    case ProxyType.Socks5:
                        if (string.IsNullOrWhiteSpace(proxyViewModel.ProxyAddress))
                            throw new ArgumentException($"{proxyViewModel.ProxyType} proxy address cannot be empty.");
                        if (proxyViewModel.Port == 0 || proxyViewModel.Port > 65535)
                            throw new ArgumentOutOfRangeException(nameof(proxyViewModel), $"{proxyViewModel.ProxyType} proxy port must be between 1 and 65535.");

                        string scheme = proxyViewModel.ProxyType switch
                        {
                            ProxyType.Socks4 => "socks4",
                            ProxyType.Socks5 => "socks5",
                            _ => "http"
                        };

                        var proxyUri = new UriBuilder(scheme, proxyViewModel.ProxyAddress.Trim(), (int)proxyViewModel.Port).Uri;
                        var webProxy = new WebProxy(proxyUri);
                        if (!string.IsNullOrEmpty(proxyViewModel.User))
                            webProxy.Credentials = new NetworkCredential(proxyViewModel.User, proxyViewModel.Pass ?? string.Empty);

                        handler.Proxy = webProxy;
                        handler.UseProxy = true;
                        break;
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

        private const string ModernChromeUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private static bool HasHtmlExtension(Uri? uri)
        {
            if (uri == null)
                return false;

            string ext = Path.GetExtension(uri.LocalPath);
            return string.Equals(ext, ".html", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".htm", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".xhtml", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".mhtml", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasExplicitNonHtmlFileExtension(Uri? uri)
        {
            if (uri == null)
                return false;

            string ext = Path.GetExtension(uri.LocalPath);
            if (string.IsNullOrWhiteSpace(ext))
                return false;

            return !HasHtmlExtension(uri) &&
                   !string.Equals(ext, ".php", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(ext, ".asp", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(ext, ".aspx", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(ext, ".jsp", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsUnexpectedHtmlResponse(Uri originalUri, Uri? finalUri, HttpResponseMessage response)
        {
            if (response == null)
                return false;

            ContentDispositionHeaderValue? disposition = response.Content.Headers.ContentDisposition;
            if (disposition != null)
            {
                if (string.Equals(disposition.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
                    return false;

                string? dispName = disposition.FileNameStar ?? disposition.FileName;
                if (!string.IsNullOrWhiteSpace(dispName))
                {
                    string dispExt = Path.GetExtension(dispName.Trim().Trim('"'));
                    if (!string.IsNullOrWhiteSpace(dispExt) &&
                        !string.Equals(dispExt, ".html", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(dispExt, ".htm", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(dispExt, ".xhtml", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            if (HasHtmlExtension(originalUri))
                return false;

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            bool isHtmlContentType =
                string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

            if (isHtmlContentType)
                return true;

            if (finalUri != null &&
                finalUri != originalUri &&
                HasExplicitNonHtmlFileExtension(originalUri) &&
                HasHtmlExtension(finalUri))
            {
                return true;
            }

            return false;
        }

        private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.MovedPermanently ||
                   statusCode == HttpStatusCode.Found ||
                   statusCode == HttpStatusCode.SeeOther ||
                   statusCode == HttpStatusCode.TemporaryRedirect ||
                   statusCode == HttpStatusCode.PermanentRedirect;
        }

        private static async Task<(HttpResponseMessage Response, Uri FinalUri, List<Uri> ObservedHops)> SendFollowingRedirectsAsync(
            HttpClient client,
            HttpMethod initialMethod,
            Uri startUri,
            RangeHeaderValue? rangeHeader,
            CancellationToken cancellationToken,
            int maxRedirects = 10)
        {
            Uri currentUri = startUri;
            HttpMethod currentMethod = initialMethod;
            var observedHops = new List<Uri> { currentUri };

            for (int hop = 0; hop <= maxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(currentMethod, currentUri);
                if (rangeHeader != null && currentMethod == HttpMethod.Get)
                    request.Headers.Range = rangeHeader;

                HttpResponseMessage response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (IsRedirectStatusCode(response.StatusCode) && response.Headers.Location != null && hop < maxRedirects)
                {
                    Uri nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);

                    if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    {
                        return (response, currentUri, observedHops);
                    }

                    if (response.StatusCode == HttpStatusCode.SeeOther && currentMethod != HttpMethod.Head)
                        currentMethod = HttpMethod.Get;

                    response.Dispose();
                    currentUri = nextUri;
                    observedHops.Add(currentUri);
                    continue;
                }

                return (response, currentUri, observedHops);
            }

            throw new HttpRequestException($"Too many redirects while requesting '{startUri}'.");
        }

        private static bool HasHeader(IEnumerable<string> headers, string headerName)
        {
            foreach (string raw in headers)
            {
                if (TryParseHeader(raw, out string name, out _) &&
                    string.Equals(name, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static List<string> BuildHeaderVariant(
            IEnumerable<string> baseHeaders,
            string? referer,
            bool fullNavigationHeaders)
        {
            var list = new List<string>(baseHeaders);

            if (fullNavigationHeaders || !HasHeader(list, "User-Agent"))
            {
                list.Add($"User-Agent: {ModernChromeUserAgent}");
            }

            if (fullNavigationHeaders)
            {
                list.Add("Accept: text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8");
                if (!HasHeader(list, "Accept-Language"))
                    list.Add("Accept-Language: en-US,en;q=0.9");
                if (!HasHeader(list, "Upgrade-Insecure-Requests"))
                    list.Add("Upgrade-Insecure-Requests: 1");
                if (!HasHeader(list, "Sec-Fetch-Dest"))
                    list.Add("Sec-Fetch-Dest: document");
                if (!HasHeader(list, "Sec-Fetch-Mode"))
                    list.Add("Sec-Fetch-Mode: navigate");
                if (!HasHeader(list, "Sec-Fetch-Site"))
                    list.Add("Sec-Fetch-Site: same-origin");
            }
            else
            {
                if (!HasHeader(list, "Accept"))
                    list.Add("Accept: */*");
                if (!HasHeader(list, "Accept-Language"))
                    list.Add("Accept-Language: en-US,en;q=0.9");
            }

            if (!string.IsNullOrWhiteSpace(referer))
                list.Add($"Referer: {referer}");

            CoreFactory.RemoveDuplicateHeaders(list);
            return list;
        }

        private static IEnumerable<string> GetCandidateRefererOrigins(Uri uri, IReadOnlyList<Uri>? observedHops)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sourceUris = new List<Uri> { uri };

            if (observedHops != null)
            {
                // Include intermediate redirect targets (excluding a final HTML error page hop).
                int limit = Math.Max(0, observedHops.Count - 1);
                for (int i = 0; i < limit; i++)
                {
                    sourceUris.Add(observedHops[i]);
                }
            }

            foreach (Uri target in sourceUris)
            {
                if (!target.IsAbsoluteUri)
                    continue;

                string sameOrigin = $"{target.Scheme}://{target.Authority}/";
                if (seen.Add(sameOrigin))
                    yield return sameOrigin;

                string host = target.Host;
                if (!IPAddress.TryParse(host, out _) &&
                    !host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                {
                    int firstDot = host.IndexOf('.');
                    if (firstDot > 0 && firstDot < host.Length - 1)
                    {
                        string parentDomain = host[(firstDot + 1)..];
                        if (parentDomain.Contains('.'))
                        {
                            string wwwOrigin = $"{target.Scheme}://www.{parentDomain}/";
                            if (seen.Add(wwwOrigin))
                                yield return wwwOrigin;
                        }
                    }
                }
            }
        }

        private static List<List<string>> BuildFallbackHeaderCandidates(
            Uri uri,
            IReadOnlyList<string> baseHeaders,
            IReadOnlyList<Uri>? observedHops)
        {
            var candidates = new List<List<string>>();
            string baselineSignature = string.Join("\n", baseHeaders);
            var seenSignatures = new HashSet<string>(StringComparer.Ordinal) { baselineSignature };

            void AddCandidate(List<string> candidate)
            {
                string sig = string.Join("\n", candidate);
                if (seenSignatures.Add(sig))
                    candidates.Add(candidate);
            }

            if (!HasHeader(baseHeaders, "Referer"))
            {
                string? primaryReferer = null;
                int originCount = 0;
                foreach (string refererOrigin in GetCandidateRefererOrigins(uri, observedHops))
                {
                    primaryReferer ??= refererOrigin;
                    AddCandidate(BuildHeaderVariant(baseHeaders, refererOrigin, fullNavigationHeaders: false));
                    if (++originCount >= 4)
                        break;
                }

                AddCandidate(BuildHeaderVariant(baseHeaders, primaryReferer, fullNavigationHeaders: true));
            }
            else
            {
                AddCandidate(BuildHeaderVariant(baseHeaders, referer: null, fullNavigationHeaders: true));
            }

            return candidates;
        }

        private static async Task<(UrlProbeResult Result, List<Uri> ObservedHops)> ProbeWithHeadersAsync(
            Uri uri,
            ConfigViewModel configViewModel,
            IReadOnlyList<string> headers,
            CancellationToken cancellationToken)
        {
            using SocketsHttpHandler handler = CreateHandler(ResolveEffectiveProxy(configViewModel), configViewModel.Connections, configViewModel);
            handler.AllowAutoRedirect = false;

            using var infoClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            ApplyHeaders(infoClient.DefaultRequestHeaders, headers);

            bool acceptRange = false;
            bool headSucceeded = false;
            long? resolvedLength = null;
            Uri finalUri = uri;
            string? suggestedFileName = null;
            string? resolvedETag = null;
            DateTimeOffset? resolvedLastModified = null;
            HttpStatusCode? lastFailureStatus = null;
            bool sawNetworkFailure = false;
            var allObservedHops = new List<Uri>();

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
                var (headResp, headFinalUri, headHops) = await SendFollowingRedirectsAsync(
                    infoClient, HttpMethod.Head, uri, null, cancellationToken);
                allObservedHops.AddRange(headHops);

                using (headResp)
                {
                    if (IsUnexpectedHtmlResponse(uri, headFinalUri, headResp))
                    {
                        return (new UrlProbeResult(
                            null,
                            UrlProbeFailureReason.UnexpectedHtmlErrorPage,
                            headResp.StatusCode,
                            "Server redirected to or returned an HTML error page instead of a file."),
                            allObservedHops);
                    }

                    if (headResp.IsSuccessStatusCode)
                    {
                        headSucceeded = true;
                        resolvedLength = headResp.Content.Headers.ContentLength;
                        finalUri = headFinalUri;
                        suggestedFileName ??= ExtractDispositionFileName(headResp);
                        resolvedETag ??= headResp.Headers.ETag?.ToString();
                        resolvedLastModified ??= headResp.Content.Headers.LastModified;

                        bool explicitlyDisabled = headResp.Headers.AcceptRanges.Any(v =>
                            string.Equals(v, "none", StringComparison.OrdinalIgnoreCase));
                        acceptRange = !explicitlyDisabled && headResp.Headers.AcceptRanges.Any(v =>
                            string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        lastFailureStatus = headResp.StatusCode;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                sawNetworkFailure = true;
            }
            catch (TaskCanceledException)
            {
                sawNetworkFailure = true;
            }

            if (!headSucceeded || !acceptRange || resolvedLength == null)
            {
                const int maxRangeAttempts = 2;
                for (int rangeAttempt = 0; rangeAttempt < maxRangeAttempts; rangeAttempt++)
                {
                    bool retryTransient = false;
                    try
                    {
                        var (rangeResp, rangeFinalUri, rangeHops) = await SendFollowingRedirectsAsync(
                            infoClient, HttpMethod.Get, uri, new RangeHeaderValue(0, 99), cancellationToken);
                        allObservedHops.AddRange(rangeHops);

                        using (rangeResp)
                        {
                            if (IsUnexpectedHtmlResponse(uri, rangeFinalUri, rangeResp))
                            {
                                return (new UrlProbeResult(
                                    null,
                                    UrlProbeFailureReason.UnexpectedHtmlErrorPage,
                                    rangeResp.StatusCode,
                                    "Server returned an HTML error page instead of a file."),
                                    allObservedHops);
                            }

                            if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
                            {
                                ContentRangeHeaderValue? cr = rangeResp.Content.Headers.ContentRange;
                                bool validRange = cr != null &&
                                                  string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
                                                  cr.HasRange &&
                                                  cr.From == 0;
                                if (validRange)
                                {
                                    acceptRange = true;
                                    headSucceeded = true;
                                    finalUri = rangeFinalUri;
                                    suggestedFileName ??= ExtractDispositionFileName(rangeResp);
                                    resolvedLength ??= cr!.Length;
                                    resolvedETag ??= rangeResp.Headers.ETag?.ToString();
                                    resolvedLastModified ??= rangeResp.Content.Headers.LastModified;
                                }
                                else
                                {
                                    acceptRange = false;
                                    headSucceeded = true;
                                    finalUri = rangeFinalUri;
                                    suggestedFileName ??= ExtractDispositionFileName(rangeResp);
                                    resolvedETag ??= rangeResp.Headers.ETag?.ToString();
                                    resolvedLastModified ??= rangeResp.Content.Headers.LastModified;
                                }
                            }
                            else if (rangeResp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                            {
                                var (plainResp, plainFinalUri, plainHops) = await SendFollowingRedirectsAsync(
                                    infoClient, HttpMethod.Get, uri, null, cancellationToken);
                                allObservedHops.AddRange(plainHops);

                                using (plainResp)
                                {
                                    if (IsUnexpectedHtmlResponse(uri, plainFinalUri, plainResp))
                                    {
                                        return (new UrlProbeResult(
                                            null,
                                            UrlProbeFailureReason.UnexpectedHtmlErrorPage,
                                            plainResp.StatusCode,
                                            "Server returned an HTML error page instead of a file."),
                                            allObservedHops);
                                    }

                                    if (plainResp.IsSuccessStatusCode)
                                    {
                                        acceptRange = false;
                                        headSucceeded = true;
                                        finalUri = plainFinalUri;
                                        suggestedFileName ??= ExtractDispositionFileName(plainResp);
                                        resolvedLength ??= plainResp.Content.Headers.ContentLength;
                                        resolvedETag ??= plainResp.Headers.ETag?.ToString();
                                        resolvedLastModified ??= plainResp.Content.Headers.LastModified;
                                    }
                                    else
                                    {
                                        lastFailureStatus = plainResp.StatusCode;
                                    }
                                }
                            }
                            else if (rangeResp.IsSuccessStatusCode)
                            {
                                acceptRange = false;
                                headSucceeded = true;
                                finalUri = rangeFinalUri;
                                suggestedFileName ??= ExtractDispositionFileName(rangeResp);
                                resolvedLength ??= rangeResp.Content.Headers.ContentLength;
                                resolvedETag ??= rangeResp.Headers.ETag?.ToString();
                                resolvedLastModified ??= rangeResp.Content.Headers.LastModified;
                            }
                            else
                            {
                                lastFailureStatus = rangeResp.StatusCode;
                                int code = (int)rangeResp.StatusCode;
                                if (headSucceeded && rangeAttempt + 1 < maxRangeAttempts &&
                                    (code == 429 || code == 502 || code == 503 || code == 504))
                                {
                                    retryTransient = true;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        if (!headSucceeded)
                        {
                            return (new UrlProbeResult(
                                null,
                                UrlProbeFailureReason.NetworkOrTimeout,
                                lastFailureStatus,
                                ex.Message),
                                allObservedHops);
                        }
                        if (rangeAttempt + 1 < maxRangeAttempts)
                            retryTransient = true;
                    }
                    catch (TaskCanceledException ex)
                    {
                        if (!headSucceeded)
                        {
                            return (new UrlProbeResult(
                                null,
                                UrlProbeFailureReason.NetworkOrTimeout,
                                lastFailureStatus,
                                ex.Message),
                                allObservedHops);
                        }
                        if (rangeAttempt + 1 < maxRangeAttempts)
                            retryTransient = true;
                    }

                    if (!retryTransient)
                        break;

                    await Task.Delay(250, cancellationToken);
                }
            }

            if (headSucceeded)
            {
                long size = resolvedLength ?? 0;
                var info = new DownloadUriInfo(acceptRange, new UnitValue(size), finalUri, null)
                {
                    ETag = resolvedETag,
                    LastModified = resolvedLastModified,
                    HasKnownSize = resolvedLength.HasValue
                };
                if (!string.IsNullOrWhiteSpace(suggestedFileName))
                    info.FileName = suggestedFileName;
                return (new UrlProbeResult(info), allObservedHops);
            }

            if (lastFailureStatus.HasValue)
            {
                UrlProbeFailureReason reason = (lastFailureStatus == HttpStatusCode.Unauthorized ||
                                                lastFailureStatus == HttpStatusCode.Forbidden)
                    ? UrlProbeFailureReason.AccessDenied
                    : UrlProbeFailureReason.NotFoundOrHttpError;
                return (new UrlProbeResult(
                    null,
                    reason,
                    lastFailureStatus,
                    $"Site returned HTTP {(int)lastFailureStatus} ({lastFailureStatus})."),
                    allObservedHops);
            }

            return (new UrlProbeResult(
                null,
                sawNetworkFailure ? UrlProbeFailureReason.NetworkOrTimeout : UrlProbeFailureReason.NotFoundOrHttpError,
                null,
                "Failed to retrieve file metadata from server."),
                allObservedHops);
        }

        public static async Task<UrlProbeResult> ProbeUrlAsync(
            Uri uri,
            ConfigViewModel? configViewModel,
            CancellationToken cancellationToken = default)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri), "uri was null");

            configViewModel ??= new ConfigViewModel();

            List<string> baseHeaders = (configViewModel.Headers ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            CoreFactory.RemoveDuplicateHeaders(baseHeaders);
            if (baseHeaders.Count == 0)
                baseHeaders = new List<string>(CoreFactory.NecessaryHeaders);

            var (primaryResult, observedHops) = await ProbeWithHeadersAsync(
                uri, configViewModel, baseHeaders, cancellationToken);

            if (primaryResult.Info != null)
                return primaryResult;

            // Only attempt browser/Referer header fallbacks when the server actually responded
            // with an unexpected HTML/error page or denied/rejected the HTTP request.
            bool shouldTryBrowserFallback =
                primaryResult.FailureReason == UrlProbeFailureReason.UnexpectedHtmlErrorPage ||
                primaryResult.FailureReason == UrlProbeFailureReason.AccessDenied ||
                (primaryResult.StatusCode.HasValue && (int)primaryResult.StatusCode.Value >= 400);

            if (!shouldTryBrowserFallback)
                return primaryResult;

            List<List<string>> fallbackCandidates = BuildFallbackHeaderCandidates(uri, baseHeaders, observedHops);
            foreach (List<string> candidateHeaders in fallbackCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (fallbackResult, _) = await ProbeWithHeadersAsync(
                    uri, configViewModel, candidateHeaders, cancellationToken);

                if (fallbackResult.Info != null)
                {
                    fallbackResult.Info.ResolvedHeaders = string.Join("\n", candidateHeaders);
                    return fallbackResult;
                }
            }

            return primaryResult;
        }

        public static async Task<DownloadUriInfo?> GetUrlInfo(Uri uri, ConfigViewModel? configViewModel)
        {
            UrlProbeResult result = await ProbeUrlAsync(uri, configViewModel);
            return result.Info;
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

            lock (clientLock)
            {
                if (httpClient != null && corePrepared)
                {
                    ApplyHeaders(httpClient.DefaultRequestHeaders, workingHeaders);
                }

                foreach (var entry in slotClients.Values)
                {
                    ApplyHeaders(entry.Client.DefaultRequestHeaders, workingHeaders);
                }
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

        private HttpClient GetOrCreateHttpClient()
        {
            uint desiredConnections = Math.Max(1u, ConfigViewModel.Connections);
            lock (clientLock)
            {
                if (!corePrepared || httpClient == null)
                {
                    httpHandler = CreateHandler(configuredProxy, desiredConnections, ConfigViewModel, sharedCookieContainer);
                    httpClient = new HttpClient(httpHandler, disposeHandler: true);
                    ApplyHeaders(httpClient.DefaultRequestHeaders, workingHeaders ?? CoreFactory.NecessaryHeaders);
                    configuredConnections = desiredConnections;
                    corePrepared = true;
                }
                else if (!IsWorking && configuredConnections != desiredConnections)
                {
                    httpClient.Dispose();
                    httpHandler = CreateHandler(configuredProxy, desiredConnections, ConfigViewModel, sharedCookieContainer);
                    httpClient = new HttpClient(httpHandler, disposeHandler: true);
                    ApplyHeaders(httpClient.DefaultRequestHeaders, workingHeaders ?? CoreFactory.NecessaryHeaders);
                    configuredConnections = desiredConnections;
                    corePrepared = true;
                }

                return httpClient;
            }
        }

        private HttpClient GetOrCreateSlotClient(int connectionSlot)
        {
            if (connectionSlot < 0)
                return GetOrCreateHttpClient();

            bool forceSeparate = GlobalSupervisor.NetworkSettingsViewModel?.ForceSeparateTcpConnections ?? true;
            lock (clientLock)
            {
                if (slotClients.TryGetValue(connectionSlot, out var existing))
                    return existing.Client;

                SocketsHttpHandler handler = CreateHandler(
                    configuredProxy,
                    maxConnections: 1,
                    ConfigViewModel,
                    sharedCookieContainer,
                    forceSeparateTcp: forceSeparate);
                var client = new HttpClient(handler, disposeHandler: true);
                ApplyHeaders(client.DefaultRequestHeaders, workingHeaders ?? CoreFactory.NecessaryHeaders);
                slotClients[connectionSlot] = (client, handler);
                return client;
            }
        }

        public void RecycleConnection(int connectionSlot)
        {
            if (connectionSlot < 0)
            {
                lock (clientLock)
                {
                    try { httpClient?.Dispose(); } catch { }
                    httpClient = null;
                    httpHandler = null;
                    corePrepared = false;
                }
                return;
            }

            (HttpClient Client, HttpMessageHandler Handler) removed = default;
            bool hasRemoved = false;
            lock (clientLock)
            {
                hasRemoved = slotClients.TryRemove(connectionSlot, out removed);
            }

            if (hasRemoved)
            {
                try { removed.Client.Dispose(); } catch { }
            }
        }

        public void DisposeClients()
        {
            List<HttpClient> toDispose = new List<HttpClient>();
            lock (clientLock)
            {
                if (httpClient != null)
                {
                    toDispose.Add(httpClient);
                    httpClient = null;
                    httpHandler = null;
                    corePrepared = false;
                }

                foreach (var entry in slotClients.Values)
                {
                    toDispose.Add(entry.Client);
                }
                slotClients.Clear();
            }

            foreach (HttpClient client in toDispose)
            {
                try { client.Dispose(); } catch { }
            }
        }

        private SectionDownloadResult? ValidateResponseAndIdentity(
            HttpResponseMessage responseMessage,
            DownloadSection section,
            long currentOffset,
            long totalFileSize,
            bool expectPartialContent,
            out long? expectedResponseWriteBytes)
        {
            expectedResponseWriteBytes = null;

            if (!responseMessage.IsSuccessStatusCode)
            {
                return new SectionDownloadResult(
                    SectionDownloadStatus.Error,
                    0,
                    $"Site returned HTTP {(int)responseMessage.StatusCode} ({responseMessage.StatusCode})",
                    SectionDownloadFailureKind.HttpStatus,
                    responseMessage.StatusCode);
            }

            bool ensure200 = GlobalSupervisor.NetworkSettingsViewModel?.EnsureSiteReturn200 ?? false;
            if (ensure200 &&
                responseMessage.StatusCode != HttpStatusCode.OK &&
                responseMessage.StatusCode != HttpStatusCode.PartialContent)
            {
                return new SectionDownloadResult(
                    SectionDownloadStatus.Error,
                    0,
                    $"Site did not return HTTP 200/206 (returned {(int)responseMessage.StatusCode})",
                    SectionDownloadFailureKind.HttpStatus,
                    responseMessage.StatusCode);
            }

            Uri targetUri = GetTargetUri();
            Uri? finalUri = responseMessage.RequestMessage?.RequestUri;
            if (IsUnexpectedHtmlResponse(targetUri, finalUri, responseMessage))
            {
                return new SectionDownloadResult(
                    SectionDownloadStatus.Error,
                    0,
                    "Server returned an HTML/error page instead of the requested file.",
                    SectionDownloadFailureKind.HttpStatus,
                    responseMessage.StatusCode,
                    IsUnexpectedHtmlPage: true);
            }

            DownloadViewModel? model = ConfigViewModel?.model;
            string? respETag = responseMessage.Headers.ETag?.ToString();
            DateTimeOffset? respLastModified = responseMessage.Content.Headers.LastModified;

            lock (identityLock)
            {
                if (model != null)
                {
                    if (!string.IsNullOrWhiteSpace(model.ETag) &&
                        !string.IsNullOrWhiteSpace(respETag) &&
                        !string.Equals(model.ETag, respETag, StringComparison.Ordinal))
                    {
                        return new SectionDownloadResult(
                            SectionDownloadStatus.Error,
                            0,
                            "Remote file changed on the server (ETag mismatch).",
                            SectionDownloadFailureKind.RemoteFileChanged,
                            responseMessage.StatusCode);
                    }

                    if (model.LastModified.HasValue &&
                        respLastModified.HasValue &&
                        model.LastModified.Value != respLastModified.Value)
                    {
                        return new SectionDownloadResult(
                            SectionDownloadStatus.Error,
                            0,
                            "Remote file changed on the server (Last-Modified mismatch).",
                            SectionDownloadFailureKind.RemoteFileChanged,
                            responseMessage.StatusCode);
                    }
                }
            }

            if (responseMessage.StatusCode == HttpStatusCode.PartialContent)
            {
                ContentRangeHeaderValue? cr = responseMessage.Content.Headers.ContentRange;
                if (cr == null ||
                    !string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
                    !cr.HasRange ||
                    cr.From != currentOffset ||
                    (cr.To.HasValue && cr.To.Value < currentOffset))
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        0,
                        $"Server returned an unexpected Content-Range ({cr?.ToString() ?? "missing"}) for offset {currentOffset}.",
                        SectionDownloadFailureKind.RangeIgnored,
                        responseMessage.StatusCode);
                }

                if (totalFileSize > 0 && cr.Length.HasValue && cr.Length.Value != totalFileSize)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        0,
                        $"Remote file size changed on the server (expected {totalFileSize} bytes, got {cr.Length.Value}).",
                        SectionDownloadFailureKind.RemoteFileChanged,
                        responseMessage.StatusCode);
                }

                if (section.EndOffset < 0 && responseMessage.Content.Headers.ContentLength is long partLen && partLen >= 0)
                {
                    expectedResponseWriteBytes = partLen;
                }
            }
            else
            {
                if (totalFileSize > 0 &&
                    responseMessage.Content.Headers.ContentLength is long bodyLen &&
                    bodyLen != totalFileSize)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        0,
                        $"Remote file size changed on the server (expected {totalFileSize} bytes, got {bodyLen}).",
                        SectionDownloadFailureKind.RemoteFileChanged,
                        responseMessage.StatusCode);
                }

                if (expectPartialContent || currentOffset > 0)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        0,
                        "Server ignored the Range header and did not return 206 Partial Content.",
                        SectionDownloadFailureKind.RangeIgnored,
                        responseMessage.StatusCode);
                }

                if (section.EndOffset < 0 && responseMessage.Content.Headers.ContentLength is long fullLen && fullLen >= 0)
                {
                    expectedResponseWriteBytes = fullLen;
                }
            }

            lock (identityLock)
            {
                if (model != null)
                {
                    if (string.IsNullOrWhiteSpace(model.ETag) && !string.IsNullOrWhiteSpace(respETag))
                        model.ETag = respETag;
                    if (!model.LastModified.HasValue && respLastModified.HasValue)
                        model.LastModified = respLastModified;
                }
            }

            return null;
        }

        public Task<SectionDownloadResult> DownloadSectionAsync(
            DownloadSection section,
            long totalFileSize,
            Stream outputStream,
            Func<long, bool>? canContinue,
            Action<int>? onBytesWritten,
            CancellationToken cancellationToken)
        {
            return DownloadSectionAsync(
                section,
                totalFileSize,
                outputStream,
                canContinue,
                onBytesWritten,
                cancellationToken,
                connectionSlot: -1);
        }

        public async Task<SectionDownloadResult> DownloadSectionAsync(
            DownloadSection section,
            long totalFileSize,
            Stream outputStream,
            Func<long, bool>? canContinue,
            Action<int>? onBytesWritten,
            CancellationToken cancellationToken,
            int connectionSlot)
        {
            if (section == null)
                throw new ArgumentNullException(nameof(section));
            if (outputStream == null)
                throw new ArgumentNullException(nameof(outputStream));

            long currentOffset = section.CurrentOffset;
            long initialEndOffset = section.EndOffset;
            if (initialEndOffset >= 0 && currentOffset > initialEndOffset)
            {
                return new SectionDownloadResult(SectionDownloadStatus.Completed, 0);
            }

            HttpClient client = GetOrCreateSlotClient(connectionSlot);
            Uri targetUri = GetTargetUri();

            bool useRange = ResumeSupport && (initialEndOffset >= 0 || currentOffset > 0);
            bool expectPartialContent = useRange && (
                currentOffset > 0 ||
                (initialEndOffset >= 0 && totalFileSize > 0 && initialEndOffset < totalFileSize - 1));

            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            bool preferHttp11 = (GlobalSupervisor.NetworkSettingsViewModel?.ForceSeparateTcpConnections ?? true) &&
                                (connectionSlot >= 0 || (ConfigViewModel?.Connections ?? 1) > 1);
            if (preferHttp11)
            {
                request.Version = HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            if (useRange)
            {
                request.Headers.Range = initialEndOffset >= 0
                    ? new RangeHeaderValue(currentOffset, initialEndOffset)
                    : new RangeHeaderValue(currentOffset, null);

                DownloadViewModel? model = ConfigViewModel?.model;
                string? etag = model?.ETag;
                if (!string.IsNullOrWhiteSpace(etag) &&
                    !etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) &&
                    EntityTagHeaderValue.TryParse(etag, out EntityTagHeaderValue? parsedEtag))
                {
                    request.Headers.IfRange = new RangeConditionHeaderValue(parsedEtag);
                }
                else if (model?.LastModified is DateTimeOffset lm)
                {
                    request.Headers.IfRange = new RangeConditionHeaderValue(lm);
                }
            }

            long writtenThisRun = 0;
            section.BeginWriteSession();
            try
            {
                using HttpResponseMessage responseMessage = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                SectionDownloadResult? validationError = ValidateResponseAndIdentity(
                    responseMessage,
                    section,
                    currentOffset,
                    totalFileSize,
                    expectPartialContent,
                    out long? expectedResponseWriteBytes);

                if (validationError != null)
                    return validationError;

                if (outputStream.CanSeek && outputStream.Position != section.DownloadedBytes)
                    outputStream.Position = section.DownloadedBytes;

                int configuredBuffer = (int)Math.Clamp(
                    GlobalSupervisor.NetworkSettingsViewModel?.BufferSize ?? 65536u,
                    16384u,
                    4u * 1024u * 1024u);
                byte[] localBuffer = ArrayPool<byte>.Shared.Rent(configuredBuffer);
                try
                {
                    long ComputeRemaining()
                    {
                        if (section.EndOffset >= 0)
                            return section.GetUnreservedRemainingBytes();
                        return expectedResponseWriteBytes.HasValue
                            ? Math.Max(0L, expectedResponseWriteBytes.Value - writtenThisRun)
                            : long.MaxValue;
                    }

                    long remaining = ComputeRemaining();

                    using Stream siteContentStream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken);
                    while (remaining > 0 && !cancellationToken.IsCancellationRequested)
                    {
                        if (canContinue != null && !canContinue(0))
                            return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);

                        int effectiveChunkCap = configuredBuffer;
                        long dlLimitKb = ConfigViewModel?.SpeedLimit ?? 0;
                        var ownerContainer = ConfigViewModel?.model?.Container;
                        long cnLimitKb = (ownerContainer != null && !ownerContainer.IsMain) ? ownerContainer.SpeedLimit : 0;
                        long activeLimitKb = (dlLimitKb > 0 && cnLimitKb > 0)
                            ? Math.Min(dlLimitKb, cnLimitKb)
                            : Math.Max(dlLimitKb, cnLimitKb);
                        if (activeLimitKb > 0)
                        {
                            long activeLimitBytes = UnitConverter.ConvertToByte(Unit.Kb, activeLimitKb);
                            int workersEstimate = Math.Max(1, (int)(ConfigViewModel?.Connections ?? 1u));
                            int perWorkerSlice = (int)Math.Clamp(activeLimitBytes / (4L * workersEstimate), 1024L, configuredBuffer);
                            effectiveChunkCap = Math.Min(configuredBuffer, perWorkerSlice);
                        }

                        int toRead = (int)Math.Min(effectiveChunkCap, remaining);
                        int readBytes = await siteContentStream.ReadAsync(localBuffer.AsMemory(0, toRead), cancellationToken);
                        if (cancellationToken.IsCancellationRequested)
                            return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);

                        if (readBytes == 0)
                            break;

                        int bytesToWrite = section.ReserveWriteBytes(readBytes);
                        if (bytesToWrite <= 0)
                            break;

                        if (canContinue != null && !canContinue(bytesToWrite))
                            return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);

                        await outputStream.WriteAsync(localBuffer.AsMemory(0, bytesToWrite), cancellationToken);
                        section.CommitWriteBytes(bytesToWrite);
                        writtenThisRun += bytesToWrite;
                        onBytesWritten?.Invoke(bytesToWrite);

                        if (bytesToWrite < readBytes)
                            break;

                        remaining = ComputeRemaining();
                    }

                    await outputStream.FlushAsync(cancellationToken);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(localBuffer);
                }

                if (cancellationToken.IsCancellationRequested)
                    return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);

                long endAfterLoop = section.EndOffset;
                if (endAfterLoop >= 0)
                {
                    long remainingBytes = Math.Max(0L, endAfterLoop - section.CurrentOffset + 1);
                    if (remainingBytes > 0)
                    {
                        return new SectionDownloadResult(
                            SectionDownloadStatus.Error,
                            writtenThisRun,
                            $"Stream ended early with {remainingBytes} bytes remaining in section {section.Index}.",
                            SectionDownloadFailureKind.StreamTruncated);
                    }
                }
                else if (expectedResponseWriteBytes.HasValue && writtenThisRun < expectedResponseWriteBytes.Value)
                {
                    return new SectionDownloadResult(
                        SectionDownloadStatus.Error,
                        writtenThisRun,
                        $"Stream ended early ({writtenThisRun} / {expectedResponseWriteBytes.Value} bytes received).",
                        SectionDownloadFailureKind.StreamTruncated);
                }

                return new SectionDownloadResult(SectionDownloadStatus.Completed, writtenThisRun);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try { outputStream.Flush(); } catch { }
                return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                try { outputStream.Flush(); } catch { }
                return new SectionDownloadResult(SectionDownloadStatus.Cancelled, writtenThisRun, FailureKind: SectionDownloadFailureKind.Cancelled);
            }
            catch (Exception ex)
            {
                try { outputStream.Flush(); } catch { }
                return new SectionDownloadResult(
                    SectionDownloadStatus.Error,
                    writtenThisRun,
                    ex.Message,
                    SectionDownloadFailureKind.NetworkOrIo);
            }
            finally
            {
                section.ResetReservation();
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

            HttpClient client = GetOrCreateHttpClient();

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
                responseMessage = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                if (!responseMessage.IsSuccessStatusCode)
                    throw new HttpRequestException($"Site returned HTTP {(int)responseMessage.StatusCode} ({responseMessage.StatusCode})");

                if (ensure200 &&
                    responseMessage.StatusCode != HttpStatusCode.OK &&
                    responseMessage.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new HttpRequestException($"Site did not return HTTP 200/206 (returned {(int)responseMessage.StatusCode})");
                }

                if (IsUnexpectedHtmlResponse(targetUri, responseMessage.RequestMessage?.RequestUri, responseMessage))
                    throw new HttpRequestException("Server returned an HTML/error page instead of the requested file.");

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

                int bufferSize = (int)Math.Clamp(GlobalSupervisor.NetworkSettingsViewModel?.BufferSize ?? 65536u, 16384u, 4u * 1024u * 1024u);
                if (buffer == null || buffer.Length != bufferSize)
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
                    byte[] readBuffer = buffer ??= new byte[2048];
                    while (IsWorking && !token.IsCancellationRequested)
                    {
                        int readBytes = await siteContentStream.ReadAsync(readBuffer, 0, readBuffer.Length, token);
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
                    try { OnDataReceived?.Invoke(this, new DataReceivedEventArgs(true)); } catch { }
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

            HttpClient client = GetOrCreateHttpClient();

            Uri targetUri = GetTargetUri();
            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            request.Headers.Range = new RangeHeaderValue(offset, (long)offset + length - 1);

            using HttpResponseMessage resp = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, CancellationToken.None);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"Site returned HTTP {(int)resp.StatusCode} ({resp.StatusCode})");

            if (IsUnexpectedHtmlResponse(targetUri, resp.RequestMessage?.RequestUri, resp))
                throw new HttpRequestException("Server returned an HTML/error page instead of the requested file.");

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
            if (IsWorking && OnDataReceived != null && buffer != null)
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
                DisposeClients();
            }
        }
    }
}
