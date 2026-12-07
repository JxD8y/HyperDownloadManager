using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Download.DownloadIO;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    [Trait("Category", "FileIntegrity")]
    [Trait("Subcategory", "BrowserAndHotlinkProtection")]
    public sealed class BrowserAndHotlinkProtectionTests
    {
        private readonly DownloadTestEnvironment env;

        public BrowserAndHotlinkProtectionTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        private static int GetFreePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        private sealed class CustomHttpServer : IAsyncDisposable
        {
            private readonly HttpListener listener;
            private readonly CancellationTokenSource cts = new CancellationTokenSource();
            private readonly Task acceptTask;

            public string BaseUrl { get; }

            public CustomHttpServer(Func<HttpListenerContext, CancellationToken, Task> handler)
            {
                int port = GetFreePort();
                BaseUrl = $"http://127.0.0.1:{port}/";
                listener = new HttpListener();
                listener.Prefixes.Add(BaseUrl);
                listener.Start();

                acceptTask = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await listener.GetContextAsync(); }
                        catch { break; }

                        _ = Task.Run(async () =>
                        {
                            try { await handler(ctx, cts.Token); }
                            catch { try { ctx.Response.Abort(); } catch { } }
                        }, cts.Token);
                    }
                });
            }

            public async ValueTask DisposeAsync()
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { listener.Close(); } catch { }
                try { await acceptTask; } catch { }
                cts.Dispose();
            }
        }

        private static async Task ServeRangedPayloadAsync(
            HttpListenerContext ctx,
            byte[] payload,
            string etag,
            CancellationToken token)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse resp = ctx.Response;
            resp.Headers["ETag"] = etag;
            resp.Headers["Accept-Ranges"] = "bytes";
            resp.ContentType = "application/octet-stream";

            if (string.Equals(req.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = 200;
                resp.ContentLength64 = payload.Length;
                resp.Close();
                return;
            }

            string? rangeHeader = req.Headers["Range"];
            if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = rangeHeader["bytes=".Length..].Split('-');
                long start = long.Parse(parts[0]);
                long end = (parts.Length > 1 && !string.IsNullOrEmpty(parts[1]))
                    ? long.Parse(parts[1])
                    : payload.Length - 1;
                end = Math.Min(end, payload.Length - 1);
                int len = (int)(end - start + 1);

                resp.StatusCode = 206;
                resp.Headers["Content-Range"] = $"bytes {start}-{end}/{payload.Length}";
                resp.ContentLength64 = len;
                await resp.OutputStream.WriteAsync(payload.AsMemory((int)start, len), token);
                resp.Close();
                return;
            }

            resp.StatusCode = 200;
            resp.ContentLength64 = payload.Length;
            await resp.OutputStream.WriteAsync(payload, token);
            resp.Close();
        }

        [Fact]
        public async Task HotlinkProtectedRedirectToHtmlErrorPage_AutoResolvesRefererAndDownloadsExactSha256()
        {
            byte[] payload = FaultInjectingHttpServer.CreateDeterministicPayload(256 * 1024 + 41, seed: 101);
            string expectedSha = FaultInjectingHttpServer.ComputeSha256(payload);
            byte[] errorHtml = Encoding.UTF8.GetBytes("<html><head><title>Download Not Complete</title></head><body>Incomplete</body></html>");

            await using var server = new CustomHttpServer(async (ctx, token) =>
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (string.Equals(path, "/Download-Incomplete.html", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/html; charset=UTF-8";
                    ctx.Response.ContentLength64 = errorHtml.Length;
                    if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                        await ctx.Response.OutputStream.WriteAsync(errorHtml, token);
                    ctx.Response.Close();
                    return;
                }

                string? referer = ctx.Request.Headers["Referer"];
                if (string.IsNullOrWhiteSpace(referer) || !referer.StartsWith($"http://127.0.0.1:", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/Download-Incomplete.html";
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                    return;
                }

                await ServeRangedPayloadAsync(ctx, payload, "\"amd-sim\"", token);
            });

            Uri fileUri = new Uri(server.BaseUrl + "drivers/installer.exe");
            var probeConfig = new ConfigViewModel
            {
                Headers = "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36"
            };

            UrlProbeResult probe = await HttpDownloadCore.ProbeUrlAsync(fileUri, probeConfig);
            Assert.NotNull(probe.Info);
            Assert.Equal("installer.exe", probe.Info!.FileName);
            Assert.Equal(payload.Length, probe.Info.Size.OriginData);
            Assert.True(probe.Info.Resumable);
            Assert.Contains("Referer:", probe.Info.ResolvedHeaders ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            string dir = env.CreateCaseDirectory(nameof(HotlinkProtectedRedirectToHtmlErrorPage_AutoResolvesRefererAndDownloadsExactSha256));
            string savePath = Path.Combine(dir, "installer.exe");
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                probe.Info.Url!.OriginalString,
                savePath,
                probe.Info.Size.OriginData,
                probe.Info.Resumable,
                connections: 4,
                etag: probe.Info.ETag);
            model.ConfigViewModel!.Headers = CoreFactory.MergeHeaders(model.ConfigViewModel.Headers, probe.Info.ResolvedHeaders);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(expectedSha, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task Supervisor_DownloadCreatedWithoutResolvedHeaders_RecoversFromRedirectToHtmlErrorPage()
        {
            byte[] payload = FaultInjectingHttpServer.CreateDeterministicPayload(192 * 1024 + 17, seed: 202);
            string expectedSha = FaultInjectingHttpServer.ComputeSha256(payload);
            byte[] errorHtml = Encoding.UTF8.GetBytes("<html><body>Download Incomplete</body></html>");

            await using var server = new CustomHttpServer(async (ctx, token) =>
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (string.Equals(path, "/Download-Incomplete.html", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/html; charset=UTF-8";
                    ctx.Response.ContentLength64 = errorHtml.Length;
                    if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                        await ctx.Response.OutputStream.WriteAsync(errorHtml, token);
                    ctx.Response.Close();
                    return;
                }

                string? referer = ctx.Request.Headers["Referer"];
                if (string.IsNullOrWhiteSpace(referer))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/Download-Incomplete.html";
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                    return;
                }

                await ServeRangedPayloadAsync(ctx, payload, "\"legacy-dl\"", token);
            });

            string dir = env.CreateCaseDirectory(nameof(Supervisor_DownloadCreatedWithoutResolvedHeaders_RecoversFromRedirectToHtmlErrorPage));
            string savePath = Path.Combine(dir, "legacy_setup.exe");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.BaseUrl + "legacy_setup.exe",
                savePath,
                payload.Length,
                resumable: true,
                connections: 3);
            model.ConfigViewModel!.Headers = "User-Agent: Mozilla/5.0 Chrome/120.0.0.0";

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Contains("Referer:", model.ConfigViewModel.Headers, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expectedSha, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task Http403WithoutBrowserNavigationHeaders_RecoversAndCompletesExactSha256()
        {
            byte[] payload = FaultInjectingHttpServer.CreateDeterministicPayload(128 * 1024 + 9, seed: 303);
            string expectedSha = FaultInjectingHttpServer.ComputeSha256(payload);

            await using var server = new CustomHttpServer(async (ctx, token) =>
            {
                string? referer = ctx.Request.Headers["Referer"];
                string? secFetchDest = ctx.Request.Headers["Sec-Fetch-Dest"];
                if (string.IsNullOrWhiteSpace(referer) || !string.Equals(secFetchDest, "document", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.ContentType = "text/html";
                    byte[] denied = Encoding.UTF8.GetBytes("<html><body>403 Forbidden</body></html>");
                    ctx.Response.ContentLength64 = denied.Length;
                    if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                        await ctx.Response.OutputStream.WriteAsync(denied, token);
                    ctx.Response.Close();
                    return;
                }

                await ServeRangedPayloadAsync(ctx, payload, "\"sec-fetch\"", token);
            });

            Uri fileUri = new Uri(server.BaseUrl + "package.zip");
            UrlProbeResult probe = await HttpDownloadCore.ProbeUrlAsync(fileUri, new ConfigViewModel { Headers = "User-Agent: CustomBot/1.0" });
            Assert.NotNull(probe.Info);
            Assert.Equal("package.zip", probe.Info!.FileName);
            Assert.Contains("Sec-Fetch-Dest:", probe.Info.ResolvedHeaders ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            string dir = env.CreateCaseDirectory(nameof(Http403WithoutBrowserNavigationHeaders_RecoversAndCompletesExactSha256));
            string savePath = Path.Combine(dir, "package.zip");
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                probe.Info.Url!.OriginalString, savePath, probe.Info.Size.OriginData, probe.Info.Resumable, connections: 2);
            model.ConfigViewModel!.Headers = CoreFactory.MergeHeaders(model.ConfigViewModel.Headers, probe.Info.ResolvedHeaders);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(expectedSha, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MultiHopRedirectToHotlinkProtectedTarget_ResolvesIntermediateOriginReferer()
        {
            byte[] payload = FaultInjectingHttpServer.CreateDeterministicPayload(64 * 1024 + 5, seed: 404);

            await using var targetServer = new CustomHttpServer(async (ctx, token) =>
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (string.Equals(path, "/error.html", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/html";
                    ctx.Response.Close();
                    return;
                }

                string? referer = ctx.Request.Headers["Referer"];
                if (!string.Equals(referer, ctx.Request.Url!.GetLeftPart(UriPartial.Authority) + "/", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/error.html";
                    ctx.Response.Close();
                    return;
                }

                await ServeRangedPayloadAsync(ctx, payload, "\"hop2\"", token);
            });

            await using var shortenerServer = new CustomHttpServer((ctx, _) =>
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers["Location"] = targetServer.BaseUrl + "files/setup.exe";
                ctx.Response.Close();
                return Task.CompletedTask;
            });

            UrlProbeResult probe = await HttpDownloadCore.ProbeUrlAsync(
                new Uri(shortenerServer.BaseUrl + "go"),
                new ConfigViewModel { Headers = "User-Agent: Mozilla/5.0" });

            Assert.NotNull(probe.Info);
            Assert.Equal("setup.exe", probe.Info!.FileName);
            Assert.Equal(payload.Length, probe.Info.Size.OriginData);
            Assert.Contains(targetServer.BaseUrl, probe.Info.ResolvedHeaders ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task AlwaysHtmlErrorPage_NeverReturnsHtmlAsFileAndDoesNotCorruptPartFile()
        {
            byte[] errorHtml = Encoding.UTF8.GetBytes("<html><body>Always Error Page</body></html>");

            await using var server = new CustomHttpServer(async (ctx, token) =>
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (!string.Equals(path, "/Download-Incomplete.html", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/Download-Incomplete.html";
                    ctx.Response.Close();
                    return;
                }

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=UTF-8";
                ctx.Response.ContentLength64 = errorHtml.Length;
                if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                    await ctx.Response.OutputStream.WriteAsync(errorHtml, token);
                ctx.Response.Close();
            });

            Uri fileUri = new Uri(server.BaseUrl + "driver.exe");
            UrlProbeResult probe = await HttpDownloadCore.ProbeUrlAsync(fileUri, new ConfigViewModel());

            Assert.Null(probe.Info);
            Assert.Equal(UrlProbeFailureReason.UnexpectedHtmlErrorPage, probe.FailureReason);

            string dir = env.CreateCaseDirectory(nameof(AlwaysHtmlErrorPage_NeverReturnsHtmlAsFileAndDoesNotCorruptPartFile));
            string savePath = Path.Combine(dir, "driver.exe");
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(fileUri.OriginalString, savePath, 0, resumable: false, connections: 1);
            var io = new IOCore(model);
            io.PrepareOrRepartitionSections(1, out _);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            var stream = io.OpenSectionStream(model.Sections[0], 1);

            SectionDownloadResult result = await core.DownloadSectionAsync(
                model.Sections[0], 0, stream, null, null, CancellationToken.None);
            io.CloseAllSectionStreams();

            Assert.Equal(SectionDownloadStatus.Error, result.Status);
            Assert.True(result.IsUnexpectedHtmlPage);
            Assert.Equal(0, new FileInfo(model.Sections[0].PartFilePath).Length);
        }

        [Fact]
        public async Task ExplicitHtmlAttachmentAndHtmlUrl_AreAllowed()
        {
            byte[] htmlPayload = Encoding.UTF8.GetBytes("<html><body>Report</body></html>");

            await using var server = new CustomHttpServer(async (ctx, token) =>
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=UTF-8";
                ctx.Response.ContentLength64 = htmlPayload.Length;
                if (string.Equals(path, "/export", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"report.html\"";
                }
                if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                    await ctx.Response.OutputStream.WriteAsync(htmlPayload, token);
                ctx.Response.Close();
            });

            UrlProbeResult attachmentProbe = await HttpDownloadCore.ProbeUrlAsync(
                new Uri(server.BaseUrl + "export"),
                new ConfigViewModel());
            Assert.NotNull(attachmentProbe.Info);
            Assert.Equal("report.html", attachmentProbe.Info!.FileName);

            UrlProbeResult htmlFileProbe = await HttpDownloadCore.ProbeUrlAsync(
                new Uri(server.BaseUrl + "manual.html"),
                new ConfigViewModel());
            Assert.NotNull(htmlFileProbe.Info);
            Assert.Equal("manual.html", htmlFileProbe.Info!.FileName);
        }
    }
}
