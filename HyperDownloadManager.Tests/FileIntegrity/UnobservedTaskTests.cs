using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Download.DownloadIO;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    public sealed class UnobservedTaskTests
    {
        private readonly DownloadTestEnvironment env;

        public UnobservedTaskTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        private static async Task<ConcurrentBag<Exception>> CaptureUnobservedAsync(Func<Task> action)
        {
            var captured = new ConcurrentBag<Exception>();
            EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
            {
                captured.Add(e.Exception);
                e.SetObserved();
            };

            TaskScheduler.UnobservedTaskException += handler;
            try
            {
                await action();
                await Task.Delay(200);
                for (int i = 0; i < 4; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    await Task.Delay(50);
                }
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= handler;
            }

            return captured;
        }

        [Fact]
        public async Task NetworkUtilityPingTimeout_DoesNotEmitUnobservedTaskException()
        {
            var exs = await CaptureUnobservedAsync(async () =>
            {
                await Task.Run(() =>
                {
                    // 192.0.2.1 (TEST-NET-1) drops SYN packets so TcpClient.ConnectAsync times out after 1500ms.
                    long ping = NetworkUtility.GetServerPing("192.0.2.1", 443);
                    Assert.Equal(-1, ping);
                });
            });

            Assert.Empty(exs);
        }

        [Fact]
        public async Task IdleConnectivityAndGetUrlInfo_DoNotEmitUnobservedTaskException()
        {
            using var v6Listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            v6Listener.Start();
            int port = ((IPEndPoint)v6Listener.LocalEndpoint).Port;

            var exs = await CaptureUnobservedAsync(async () =>
            {
                await Task.Run(() =>
                {
                    _ = NetworkUtility.GetServerPing("localhost", 1);
                    _ = NetworkUtility.GetServerPing("localhost", port);
                    _ = NetworkUtility.GetServerPing("192.0.2.1", 443);

                    foreach (int t in new[] { 1, 10, 50, 100, 200 })
                    {
                        try
                        {
                            using var tcp = new TcpClient();
                            using var cts = new CancellationTokenSource(t);
                            tcp.ConnectAsync("192.0.2.1", 443, cts.Token).AsTask().GetAwaiter().GetResult();
                        }
                        catch { }
                    }
                });

                await using var srv = new FaultInjectingHttpServer(2 * 1024 * 1024);
                srv.Mode = ServerFaultMode.IgnoreRangeWithHttp200;
                srv.SupportRangeOnHead = false;
                _ = await HttpDownloadCore.GetUrlInfo(new Uri(srv.FileUrl), new ConfigViewModel());

                GlobalSupervisor.GeneralSettingsViewModel.NotifyOnState = true;
                NetworkUtility.StartNetworkConnectivityObservation();
                await Task.Delay(500);
                NetworkUtility.StopNetworkConnectivityObservation();
            });

            v6Listener.Stop();
            Assert.Empty(exs);
        }

        [Fact]
        public async Task HttpDownloadCore_RecycleAndCancelMidStream_DoesNotEmitUnobservedTaskException()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024);
            server.FaultPolicy = (_, _) => (null, null, 200);

            var exs = await CaptureUnobservedAsync(async () =>
            {
                string dir = env.CreateCaseDirectory(nameof(HttpDownloadCore_RecycleAndCancelMidStream_DoesNotEmitUnobservedTaskException));
                string savePath = Path.Combine(dir, "diag_recycle.bin");
                DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                    server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

                model.Supervisor!.EnableLowSpeedRecoveryOverride = true;
                model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 256 * 1024;
                model.Supervisor.LowSpeedGraceMsOverride = 200;
                model.Supervisor.LowSpeedCheckSecondsOverride = 1;
                model.Supervisor.EnableTailSplittingOverride = true;
                model.Supervisor.MinTailSplitBytesOverride = 65536;

                await model.Supervisor.StartAsync(ignoreCondition: true);
                await Task.Delay(2500);
                await model.Supervisor.StopAsync();
            });

            Assert.Empty(exs);
        }

        [Fact]
        public async Task SocketsHttpHandler_TlsHandshakeCancelAndRstDispose_DoesNotEmitUnobservedTaskException()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource();

            var acceptTask = Task.Run(async () =>
            {
                int seq = 0;
                while (!serverCts.IsCancellationRequested)
                {
                    try
                    {
                        TcpClient client = await listener.AcceptTcpClientAsync(serverCts.Token);
                        int id = Interlocked.Increment(ref seq);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using (client)
                                {
                                    if (id % 3 == 0)
                                    {
                                        // Stall during TLS handshake
                                        await Task.Delay(4000, serverCts.Token);
                                        return;
                                    }

                                    using var ssl = new SslStream(client.GetStream(), false);
                                    await ssl.AuthenticateAsServerAsync(cert, false, false);
                                    byte[] buf = new byte[1024];
                                    _ = await ssl.ReadAsync(buf, serverCts.Token);
                                    byte[] hdr = Encoding.ASCII.GetBytes(
                                        "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-99999/100000\r\nContent-Length: 100000\r\n\r\n");
                                    await ssl.WriteAsync(hdr, serverCts.Token);
                                    await ssl.WriteAsync(new byte[2048], serverCts.Token);
                                    if (id % 3 == 1)
                                    {
                                        // Abrupt RST
                                        client.LingerState = new LingerOption(true, 0);
                                        return;
                                    }
                                    await Task.Delay(4000, serverCts.Token);
                                }
                            }
                            catch { }
                        }, serverCts.Token);
                    }
                    catch { break; }
                }
            });

            var exs = await CaptureUnobservedAsync(async () =>
            {
                var tasks = new Task[6];
                for (int i = 0; i < 6; i++)
                {
                    tasks[i] = Task.Run(async () =>
                    {
                        using var handler = new SocketsHttpHandler
                        {
                            MaxConnectionsPerServer = 1,
                            EnableMultipleHttp2Connections = false,
                            SslOptions = new SslClientAuthenticationOptions
                            {
                                RemoteCertificateValidationCallback = (_, _, _, _) => true
                            }
                        };
                        using var client = new HttpClient(handler, disposeHandler: true);
                        using var cts = new CancellationTokenSource(150);
                        try
                        {
                            using HttpResponseMessage resp = await client.GetAsync($"https://127.0.0.1:{port}/test", HttpCompletionOption.ResponseHeadersRead, cts.Token);
                            using Stream s = await resp.Content.ReadAsStreamAsync(cts.Token);
                            byte[] b = new byte[8192];
                            while (await s.ReadAsync(b, cts.Token) > 0) { }
                        }
                        catch { }
                    });
                }
                await Task.WhenAll(tasks);
            });

            serverCts.Cancel();
            listener.Stop();
            try { await acceptTask; } catch { }

            Assert.Empty(exs);
        }
    }
}
