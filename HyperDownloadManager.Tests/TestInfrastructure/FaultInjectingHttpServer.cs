using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace HyperDownloadManager.Tests.TestInfrastructure
{
    public enum ServerFaultMode
    {
        Normal,
        WrongContentRangeFromZero,
        IgnoreRangeWithHttp200,
        TruncateWithContentLength,
        UnknownTotalSizeResumable
    }

    public sealed class FaultInjectingHttpServer : IAsyncDisposable
    {
        private readonly HttpListener listener;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly Task acceptLoopTask;
        private int requestCounter = 0;

        public string FileUrl { get; }
        public byte[] Payload { get; private set; }
        public string ExpectedSha256 { get; private set; }
        public string ETag { get; set; } = "\"v1\"";
        public bool SupportRangeOnHead { get; set; } = true;
        public ServerFaultMode Mode { get; set; } = ServerFaultMode.Normal;

        /// <summary>
        /// Optional hook per GET request (after HEAD/probe) to inject transient HTTP errors or TCP aborts.
        /// Return a status code != 200/206 to reject with that HTTP status, or set dropAfterBytes > 0 to abort mid-stream.
        /// </summary>
        public Func<int, string?, (int? StatusCodeOverride, int? DropAfterBytes, int ChunkDelayMs)>? FaultPolicy { get; set; }

        public int GetRequestCount => Volatile.Read(ref requestCounter);

        public FaultInjectingHttpServer(int payloadSizeBytes = 1024 * 1024 + 357)
        {
            Payload = CreateDeterministicPayload(payloadSizeBytes, seed: 42);
            ExpectedSha256 = ComputeSha256(Payload);

            int port = GetFreePort();
            string prefix = $"http://127.0.0.1:{port}/";
            FileUrl = prefix + "payload.bin";

            listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            acceptLoopTask = Task.Run(() => AcceptLoopAsync(cts.Token));
        }

        public void ReplacePayload(int sizeBytes, int seed, string newEtag)
        {
            Payload = CreateDeterministicPayload(sizeBytes, seed);
            ExpectedSha256 = ComputeSha256(Payload);
            ETag = newEtag;
        }

        public static byte[] CreateDeterministicPayload(int sizeBytes, int seed)
        {
            var data = new byte[sizeBytes];
            new Random(seed).NextBytes(data);
            return data;
        }

        public static string ComputeSha256(byte[] data) =>
            Convert.ToHexString(SHA256.HashData(data));

        public static string ComputeFileSha256(string filePath)
        {
            using var fs = File.OpenRead(filePath);
            return Convert.ToHexString(SHA256.HashData(fs));
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(ctx, token), token);
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken token)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse resp = ctx.Response;
            try
            {
                resp.Headers["ETag"] = ETag;
                resp.Headers["Accept-Ranges"] = SupportRangeOnHead ? "bytes" : "none";

                if (string.Equals(req.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    resp.StatusCode = 200;
                    if (Mode != ServerFaultMode.UnknownTotalSizeResumable)
                        resp.ContentLength64 = Payload.Length;
                    resp.Close();
                    return;
                }

                int reqNum = Interlocked.Increment(ref requestCounter);
                string? rangeHeader = req.Headers["Range"];

                int? statusOverride = null;
                int? dropAfterBytes = null;
                int chunkDelayMs = 0;

                if (FaultPolicy != null)
                {
                    (statusOverride, dropAfterBytes, chunkDelayMs) = FaultPolicy(reqNum, rangeHeader);
                }

                if (statusOverride.HasValue)
                {
                    resp.StatusCode = statusOverride.Value;
                    resp.ContentLength64 = 0;
                    resp.Close();
                    return;
                }

                if (Mode == ServerFaultMode.WrongContentRangeFromZero && !string.IsNullOrEmpty(rangeHeader))
                {
                    resp.StatusCode = 206;
                    resp.Headers["Content-Range"] = $"bytes 0-{Payload.Length - 1}/{Payload.Length}";
                    resp.ContentLength64 = Payload.Length;
                    await WriteChunkedAsync(resp.OutputStream, Payload, 0, Payload.Length, dropAfterBytes, chunkDelayMs, token);
                    resp.Close();
                    return;
                }

                if (Mode == ServerFaultMode.IgnoreRangeWithHttp200)
                {
                    resp.StatusCode = 200;
                    resp.ContentLength64 = Payload.Length;
                    await WriteChunkedAsync(resp.OutputStream, Payload, 0, Payload.Length, dropAfterBytes, chunkDelayMs, token);
                    resp.Close();
                    return;
                }

                if (Mode == ServerFaultMode.TruncateWithContentLength)
                {
                    resp.StatusCode = 200;
                    resp.ContentLength64 = Payload.Length;
                    int cut = Math.Max(1, Payload.Length / 2);
                    await WriteChunkedAsync(resp.OutputStream, Payload, 0, cut, null, chunkDelayMs, token);
                    resp.Abort();
                    return;
                }

                if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = rangeHeader["bytes=".Length..].Split('-');
                    long start = long.Parse(parts[0]);
                    long end = (parts.Length > 1 && !string.IsNullOrEmpty(parts[1]))
                        ? long.Parse(parts[1])
                        : Payload.Length - 1;

                    if (start >= Payload.Length)
                    {
                        resp.StatusCode = 416;
                        resp.Headers["Content-Range"] = $"bytes */{Payload.Length}";
                        resp.Close();
                        return;
                    }

                    end = Math.Min(end, Payload.Length - 1);
                    int len = (int)(end - start + 1);

                    resp.StatusCode = 206;
                    resp.Headers["Content-Range"] = Mode == ServerFaultMode.UnknownTotalSizeResumable
                        ? $"bytes {start}-{end}/*"
                        : $"bytes {start}-{end}/{Payload.Length}";
                    resp.ContentLength64 = len;

                    bool aborted = await WriteChunkedAsync(resp.OutputStream, Payload, (int)start, len, dropAfterBytes, chunkDelayMs, token);
                    if (aborted)
                        resp.Abort();
                    else
                        resp.Close();
                    return;
                }

                resp.StatusCode = 200;
                resp.ContentLength64 = Payload.Length;
                bool fullAborted = await WriteChunkedAsync(resp.OutputStream, Payload, 0, Payload.Length, dropAfterBytes, chunkDelayMs, token);
                if (fullAborted)
                    resp.Abort();
                else
                    resp.Close();
            }
            catch
            {
                try { resp.Abort(); } catch { }
            }
        }

        private static async Task<bool> WriteChunkedAsync(
            Stream output,
            byte[] data,
            int offset,
            int totalLength,
            int? dropAfterBytes,
            int chunkDelayMs,
            CancellationToken token)
        {
            const int chunkSize = 16384;
            int sent = 0;
            int maxToSend = dropAfterBytes.HasValue ? Math.Min(totalLength, dropAfterBytes.Value) : totalLength;

            while (sent < maxToSend && !token.IsCancellationRequested)
            {
                int toWrite = Math.Min(chunkSize, maxToSend - sent);
                await output.WriteAsync(data.AsMemory(offset + sent, toWrite), token);
                await output.FlushAsync(token);
                sent += toWrite;

                if (chunkDelayMs > 0 && sent < maxToSend)
                    await Task.Delay(chunkDelayMs, token);
            }

            return dropAfterBytes.HasValue && sent < totalLength;
        }

        private static int GetFreePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
            try { await acceptLoopTask; } catch { }
            cts.Dispose();
        }
    }
}
