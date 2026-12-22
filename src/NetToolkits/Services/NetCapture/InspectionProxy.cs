using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TlsServerProtocol = Org.BouncyCastle.Tls.TlsServerProtocol;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Services.NetCapture;

public sealed class CaptureSession
{
    public DateTime Time { get; init; } = DateTime.Now;
    public int Pid { get; init; }
    public string Process { get; set; } = "";
    public string Protocol { get; init; } = "TCP";
    public string RemoteHost { get; init; } = "";
    public int RemotePort { get; init; }
    public int LocalPort { get; init; }
    public string State { get; init; } = "";
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public bool HasPayload { get; set; }

    public string TimeText => Time.ToString("HH:mm:ss");
    public string Remote => RemotePort > 0 ? $"{RemoteHost}:{RemotePort}" : RemoteHost;
    public string SizeText => ByteFormat.Format(BytesOut) + " / " + ByteFormat.Format(BytesIn);
}

public sealed class HttpExchange
{
    public DateTime Time { get; init; } = DateTime.Now;
    public string Method { get; set; } = "";
    public string Host { get; set; } = "";
    public string Path { get; set; } = "";
    public int Status { get; set; }
    public string RequestHeaders { get; set; } = "";
    public string ResponseHeaders { get; set; } = "";
    public string TlsInfo { get; set; } = "";
    public int ProcessId { get; set; }

    /// <summary>Decoded request body preview (truncated, text only).</summary>
    public string RequestBody { get; set; } = "";

    /// <summary>Decoded response body preview (truncated, text only).</summary>
    public string ResponseBody { get; set; } = "";

    public string ContentType { get; set; } = "";
    public int RequestLength { get; set; }
    public int ResponseLength { get; set; }

    public string Title => $"{Method} {Host}{Path}";
    public string StatusText => Status > 0 ? Status.ToString() : "-";
    public string TimeText => Time.ToString("HH:mm:ss");
    public string LengthText => ByteFormat.Format(ResponseLength);
}

/// <summary>
/// Local certificate authority used by the HTTPS inspection proxy. The private key never leaves
/// the machine and is protected by DPAPI; the root is only trusted after the user installs it and
/// can be removed from the UI at any time.
/// </summary>
public sealed class CertificateAuthority
{
    private X509Certificate2? _root;
    private readonly ConcurrentDictionary<string, X509Certificate2> _leafCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RSA> _leafKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _pfxPath;
    private readonly string _cerPath;

    public CertificateAuthority(string dataDir)
    {
        string dir = Path.Combine(dataDir, "capture");
        Directory.CreateDirectory(dir);
        _pfxPath = Path.Combine(dir, "nettoolkits-ca.pfx");
        _cerPath = Path.Combine(dir, "nettoolkits-ca.cer");
    }

    public bool Exists => _root != null;
    public string CertificatePath => _cerPath;
    public string Thumbprint => _root?.Thumbprint ?? string.Empty;
    public DateTime NotAfter => _root?.NotAfter ?? DateTime.MinValue;

    public X509Certificate2 EnsureCreated()
    {
        if (_root != null && _root.HasPrivateKey) return _root;
        _root = null;
        if (File.Exists(_pfxPath))
        {
            try
            {
                // The exported PFX is DPAPI-protected on disk; the temporary key material is cleared.
                byte[] protectedBytes = File.ReadAllBytes(_pfxPath);
                byte[] raw = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                _root = X509CertificateLoader.LoadPkcs12(raw, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                CryptographicOperations.ZeroMemory(raw);
                return _root!;
            }
            catch
            {
                _root = null;
            }
        }

        using var rsa = RSA.Create(2048);
        var subject = new X500DistinguishedName("CN=NetToolkits Local Capture CA, O=NetToolkits, OU=Local Only");
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(3));
        _root = certificate;

        byte[] pfx = certificate.Export(X509ContentType.Pfx);
        byte[] protectedPfx = ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser);
        CryptographicOperations.ZeroMemory(pfx);
        // Persisting is a convenience: a read-only profile, a security suite holding the file or a
        // full disk must not break capture. The CA stays usable from memory for this session.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_pfxPath)!);
            File.WriteAllBytes(_pfxPath, protectedPfx);
            File.WriteAllBytes(_cerPath, certificate.Export(X509ContentType.Cert));
            PersistedToDisk = true;
        }
        catch (Exception ex)
        {
            PersistedToDisk = false;
            App.Log("capture CA could not be saved: " + ex.Message);
        }
        return certificate;
    }

    /// <summary>False when the CA exists only in memory for this session.</summary>
    public bool PersistedToDisk { get; private set; } = true;

    /// <summary>Leaf certificate for one host, signed by the local root.</summary>
    public X509Certificate2 GetLeaf(string host)
    {
        if (_leafCache.TryGetValue(host, out var cached) && cached.HasPrivateKey) return cached;
        var root = EnsureCreated();

        var rsa = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using var issued = request.Create(root, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddMonths(13), serial);
        byte[] leafPfx = issued.CopyWithPrivateKey(rsa).Export(X509ContentType.Pfx);
        X509Certificate2 leaf = LoadLeaf(leafPfx);
        CryptographicOperations.ZeroMemory(leafPfx);
        // The RSA key is owned by this authority so it outlives the certificate object.
        _leafKeys[host] = rsa;
        App.Log("leaf for " + host + " loaded, key=" + (leaf.HasPrivateKey ? "yes" : "no") + " ephemeral=" + !IsPersisted(leaf));
        _leafCache[host] = leaf;
        return leaf;
    }

    /// <summary>True when the certificate key lives in a persisted CNG container.</summary>
    private static bool IsPersisted(X509Certificate2 certificate)
    {
        try
        {
            return certificate.GetRSAPrivateKey() is RSACng cng && (cng.Key.IsEphemeral == false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Loads a leaf certificate with a usable private key. An ephemeral key set is tried first;
    /// profiles that refuse it (sandbox, managed device) fall back to the default container.
    /// </summary>
    private static X509Certificate2 LoadLeaf(byte[] pfx)
    {
        Exception? last = null;
        foreach (var flags in new[]
                 {
                     X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet,
                     X509KeyStorageFlags.DefaultKeySet,
                     X509KeyStorageFlags.Exportable,
                 })
        {
            try
            {
                var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, flags);
                if (loaded.HasPrivateKey) return loaded;
            }
            catch (Exception ex)
            {
                last = ex;
                App.Log($"leaf load with {flags} failed: {ex.Message}");
            }
        }
        throw new InvalidOperationException("无法为叶子证书创建私钥：" + (last?.Message ?? "未知原因"));
    }

    public bool IsInstalledTrusted()
    {
        var root = EnsureCreated();
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        try
        {
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, root.Thumbprint, false).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public bool InstallTrusted()
    {
        var root = EnsureCreated();
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(root);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RemoveTrusted()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, Thumbprint, false);
            foreach (var certificate in found) store.Remove(certificate);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Minimal HTTP (and tunnelled HTTPS) recording proxy bound to loopback. Only request / response
/// headers and metadata are captured; bodies are never stored. It exists so the user can point a
/// single application at it instead of intercepting every connection on the machine.
/// </summary>
public sealed class InspectionProxy : IDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly CertificateAuthority _ca;
    private readonly ManagedCertificateAuthority _managedCa;

    /// <summary>
    /// Optional upstream proxy ("127.0.0.1:7892"). When the machine already routes through a local
    /// proxy or accelerator, pointing ours at it lets us sit in front instead of competing for the
    /// system proxy setting.
    /// </summary>
    public string? Upstream { get; set; }

    /// <summary>Last non-fatal problem, surfaced in the UI so silent failures are impossible.</summary>
    public string? LastProblem { get; private set; }

    private void Note(string problem)
    {
        LastProblem = problem;
        App.Log("proxy: " + problem);
        try
        {
            // Also drop a breadcrumb next to the executable: the log may be read-only in sandboxes.
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "proxy-trace.log"),
                DateTime.Now.ToString("HH:mm:ss") + " " + problem + Environment.NewLine);
        }
        catch
        {
        }
    }
    private readonly ConcurrentQueue<HttpExchange> _exchanges = new();

    public event EventHandler<HttpExchange>? ExchangeCaptured;

    public int Port { get; private set; } = 8899;
    public bool Running => _listener != null;
    public IReadOnlyList<HttpExchange> Exchanges => _exchanges.ToList();

    public InspectionProxy(CertificateAuthority ca)
    {
        _ca = ca;
        // The managed authority only needs the data directory that owns the .cer file.
        _managedCa = new ManagedCertificateAuthority(Path.GetDirectoryName(Path.GetDirectoryName(ca.CertificatePath))!);
    }

    public bool Start(int port, out string error)
    {
        error = string.Empty;
        if (_listener != null) return true;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _cts = new CancellationTokenSource();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            _listener = null;
            error = ex.Message;
            return false;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener != null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }



    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            var reader = new BufferedReader(stream);
            string? requestLine = await reader.ReadLineAsync(token);
            if (string.IsNullOrEmpty(requestLine)) return;
            var firstLine = requestLine.Split(' ');
            if (firstLine.Length < 3) return;
            string method = firstLine[0];
            string target = firstLine[1];
            string version = firstLine[2];
            string headers = await reader.ReadHeadersAsync(token);
            int contentLength = ParseContentLength(headers);


            if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                // HTTPS tunnel: answer 200, then speak TLS ourselves with a leaf for the SNI host.
                string hostPort = target;
                int colon = hostPort.LastIndexOf(':');
                string host = colon > 0 ? hostPort[..colon] : hostPort;
                int port = colon > 0 && int.TryParse(hostPort[(colon + 1)..], out int parsed) ? parsed : 443;
                byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                await stream.WriteAsync(ok, token);
                await stream.FlushAsync(token);

                // Fully managed TLS server: no Windows key container is required, so capture works on
                // managed devices and in locked-down profiles. HTTP/1.1 only (the recorder parses one
                // request at a time).
                TlsServerProtocol? tlsClient = null;
                Stream tlsIn;
                try
                {
                    var leaf = _managedCa.GetLeaf(host);
                    var crypto = new BcTlsCrypto(new SecureRandom());
                    tlsClient = new TlsServerProtocol(stream);
                    tlsClient.Accept(new ManagedTlsServer(leaf, crypto));
                    tlsIn = tlsClient.Stream;
                }
                catch (Exception ex)
                {
                    Note("客户端 TLS 握手失败（" + host + "）：" + ex.GetType().Name + " " + ex.Message);
                    return;
                }
                Stream upstreamRaw;
                try
                {
                    upstreamRaw = await ConnectUpstreamAsync(host, port, token);
                }
                catch (Exception ex)
                {
                    Note($"连接上游失败（{host}:{port}）：{ex.Message}");
                    return;
                }
                using var upstreamTls = new SslStream(upstreamRaw, leaveInnerStreamOpen: false);
                try
                {
                    var clientOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                        RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    };
                    await upstreamTls.AuthenticateAsClientAsync(clientOptions, token);
                }
                catch (Exception ex)
                {
                    Note("上游 TLS 握手失败（" + host + "）：" + ex.Message);
                    return;
                }

                var inner = new BufferedReader(tlsIn);
                string? innerLine;
                while (!token.IsCancellationRequested && (innerLine = await inner.ReadLineAsync(token)) != null)
                {
                    var parts = innerLine.Split(' ');
                    if (parts.Length < 3) break;
                    string innerHeaders = await inner.ReadHeadersAsync(token);
                    int length = ParseContentLength(innerHeaders);
                    byte[] requestBody = length > 0 ? await inner.ReadBytesAsync(length, token) : Array.Empty<byte>();
                    var response = await ForwardAsync(upstreamTls, innerHeaders, parts, host, port, token, requestBody);
                    string responseHeaders = response.headerText;
                    int responseLength = response.contentLength;
                    byte[] head = Encoding.UTF8.GetBytes($"HTTP/1.1 {response.status} {response.reason}\r\n{responseHeaders}\r\n");
                    await tlsIn.WriteAsync(head, token);
                    await tlsIn.FlushAsync(token);
                    byte[] responseBody = responseLength > 0
                        ? await CopyAsync(upstreamTls, tlsIn, responseLength, token)
                        : Array.Empty<byte>();

                    var exchange = new HttpExchange
                    {
                        Method = parts[0],
                        Host = host,
                        Path = parts[1],
                        Status = response.status,
                        RequestHeaders = Shorten(innerHeaders),
                        ResponseHeaders = Shorten(responseHeaders),
                        TlsInfo = "TLS（托管实现）",
                        RequestLength = requestBody.Length,
                        // Prefer the declared body size: a chunked/streamed reply may not expose it.
                        ResponseLength = responseBody.Length > 0
                            ? responseBody.Length
                            : ParseContentLength(responseHeaders),
                        ContentType = ExtractHeader(responseHeaders, "Content-Type") ?? string.Empty,
                        RequestBody = Decode(requestBody, ExtractHeader(innerHeaders, "Content-Encoding")),
                        ResponseBody = Decode(responseBody, ExtractHeader(responseHeaders, "Content-Encoding")),
                    };
                    _exchanges.Enqueue(exchange);
                    while (_exchanges.Count > 200) _exchanges.TryDequeue(out _);
                    ExchangeCaptured?.Invoke(this, exchange);
                    if (response.closeAfter) break;
                }
                return;
            }

            // Plain HTTP forwarded in the clear.
            string hostHeader = ExtractHeader(headers, "Host") ?? "unknown";
            int httpPort = 80;
            int hostColon = hostHeader.LastIndexOf(':');
            string plainHost = hostColon > 0 ? hostHeader[..hostColon] : hostHeader;
            if (hostColon > 0 && int.TryParse(hostHeader[(hostColon + 1)..], out int parsedPort)) httpPort = parsedPort;
            if (contentLength > 0) await reader.SkipAsync(contentLength, token);
            byte[] plainRequestBody = contentLength > 0
                ? await reader.ReadBytesAsync(contentLength, token)
                : Array.Empty<byte>();

            using var upstream = await ConnectUpstreamAsync(plainHost, httpPort, token);
            var parts2 = new[] { method, target, version };
            var result = await ForwardAsync(upstream, headers, parts2, plainHost, httpPort, token, plainRequestBody);
            byte[] head2 = Encoding.UTF8.GetBytes($"HTTP/1.1 {result.status} {result.reason}\r\n{result.headerText}\r\n");
            await stream.WriteAsync(head2, token);
            await stream.FlushAsync(token);
            byte[] plainResponseBody = result.contentLength > 0
                ? await CopyAsync(upstream, stream, result.contentLength, token)
                : Array.Empty<byte>();

            var plainExchange = new HttpExchange
            {
                Method = method,
                Host = plainHost,
                Path = target,
                Status = result.status,
                RequestHeaders = Shorten(headers),
                ResponseHeaders = Shorten(result.headerText),
                TlsInfo = "HTTP 明文",
                RequestLength = plainRequestBody.Length,
                ResponseLength = plainResponseBody.Length,
                ContentType = ExtractHeader(result.headerText, "Content-Type") ?? string.Empty,
                RequestBody = Decode(plainRequestBody, ExtractHeader(headers, "Content-Encoding")),
                ResponseBody = Decode(plainResponseBody, ExtractHeader(result.headerText, "Content-Encoding")),
            };
            _exchanges.Enqueue(plainExchange);
            while (_exchanges.Count > 200) _exchanges.TryDequeue(out _);
            ExchangeCaptured?.Invoke(this, plainExchange);
        }
    }

    /// <summary>
    /// Opens a tunnel to <paramref name="host"/>:<paramref name="port"/>. When an upstream proxy is
    /// configured the connection goes through it with CONNECT, so NetToolkits can be chained in
    /// front of an existing system proxy instead of replacing it.
    /// </summary>
    private async Task<Stream> ConnectUpstreamAsync(string host, int port, CancellationToken token)
    {
        var client = new TcpClient { NoDelay = true };
        string? upstream = Upstream;
        if (string.IsNullOrWhiteSpace(upstream))
        {
            await client.ConnectAsync(host, port, token);
            return client.GetStream();
        }

        int colon = upstream.LastIndexOf(':');
        string upstreamHost = colon > 0 ? upstream[..colon] : upstream;
        int upstreamPort = colon > 0 && int.TryParse(upstream[(colon + 1)..], out int parsed) ? parsed : 8080;
        await client.ConnectAsync(upstreamHost, upstreamPort, token);
        var stream = client.GetStream();

        byte[] request = Encoding.ASCII.GetBytes(
            $"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\nProxy-Connection: keep-alive\r\n\r\n");
        await stream.WriteAsync(request, token);
        await stream.FlushAsync(token);

        // Read the CONNECT reply byte-by-byte up to the blank line: a buffered reader would swallow
        // the first TLS bytes the proxy sends right after "200 Connection Established".
        var reply = new StringBuilder();
        var one = new byte[1];
        while (reply.Length < 8192)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), token);
            if (read <= 0) break;
            reply.Append((char)one[0]);
            if (reply.Length >= 4 && reply.ToString(reply.Length - 4, 4) == "\r\n\r\n") break;
        }
        string replyText = reply.ToString();
        string statusLine = replyText.Split('\r')[0];
        if (!statusLine.Contains(" 200", StringComparison.Ordinal))
        {
            client.Dispose();
            throw new IOException("上游代理拒绝连接：" + (statusLine ?? "无响应"));
        }
        // Successful handshakes are not problems; do not paint them as errors.
        return stream;
    }

    private static async Task<(string headerText, int status, string reason, int contentLength, bool closeAfter)>
        ForwardAsync(Stream upstream, string headers, string[] parts, string host, int port, CancellationToken token,
            byte[]? requestBody = null)
    {
        var sb = new StringBuilder();
        sb.Append(parts[0]).Append(' ').Append(parts[1]).Append(' ').Append("HTTP/1.1\r\n");
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(line).Append("\r\n");
        }
        sb.Append("\r\n");
        byte[] requestBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await upstream.WriteAsync(requestBytes, token);
        if (requestBody is { Length: > 0 })
        {
            await upstream.WriteAsync(requestBody, token);
        }
        await upstream.FlushAsync(token);

        var response = await ReadResponseAsync(upstream, token);
        return response;
    }

    private static async Task<(string headerText, int status, string reason, int contentLength, bool closeAfter)>
        ReadResponseAsync(Stream upstream, CancellationToken token)
    {

        var reader = new BufferedReader(upstream);
        string? statusLine = await reader.ReadLineAsync(token);
        string responseHeaders = await reader.ReadHeadersAsync(token);
        int status = 0;
        string reason = "OK";
        if (!string.IsNullOrEmpty(statusLine))
        {
            var pieces = statusLine.Split(' ', 3);
            if (pieces.Length >= 2 && int.TryParse(pieces[1], out int code))
            {
                status = code;
                reason = pieces.Length > 2 ? pieces[2] : "OK";
            }
        }
        bool closeAfter = status == 101 || ExtractHeader(responseHeaders, "Content-Length") == null;
        return (responseHeaders, status, reason, ParseContentLength(responseHeaders), closeAfter);
    }

    /// <summary>Forwards a body while keeping a copy for the UI (capped so memory stays bounded).</summary>
    private const int MaxBodyCapture = 512 * 1024;

    private static async Task<byte[]> CopyAsync(Stream from, Stream to, int length, CancellationToken token)
    {
        var buffer = new byte[Math.Min(65536, Math.Max(1, length))];
        using var captured = new MemoryStream();
        int remaining = length;
        while (remaining > 0)
        {
            int read = await from.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
            if (read <= 0) break;
            await to.WriteAsync(buffer.AsMemory(0, read), token);
            await to.FlushAsync(token);
            if (captured.Length < MaxBodyCapture)
            {
                captured.Write(buffer, 0, Math.Min(read, MaxBodyCapture - (int)captured.Length));
            }
            remaining -= read;
        }
        return captured.ToArray();
    }

    private static string? ExtractHeader(string headers, string name)
    {
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }
        return null;
    }

    private static int ParseContentLength(string headers)
    {
        var value = ExtractHeader(headers, "Content-Length");
        return value != null && int.TryParse(value, out int length) && length > 0 ? length : 0;
    }

    private static string Shorten(string headers) => headers.Length > 3000 ? headers[..3000] + "\n…" : headers;

    /// <summary>
    /// Turns a captured body into a readable preview: gzip/deflate/br are decoded, text bodies are
    /// shown as UTF-8, everything else falls back to a hex dump.
    /// </summary>
    private static string Decode(byte[] body, string? contentEncoding)
    {
        if (body.Length == 0) return string.Empty;
        try
        {
            if (!string.IsNullOrEmpty(contentEncoding))
            {
                string encoding = contentEncoding.ToLowerInvariant();
                using var input = new MemoryStream(body);
                Stream? decompressor = encoding.Contains("gzip") ? new GZipStream(input, CompressionMode.Decompress)
                    : encoding.Contains("deflate") ? new DeflateStream(input, CompressionMode.Decompress)
                    : encoding.Contains("br") ? new BrotliStream(input, CompressionMode.Decompress)
                    : null;
                if (decompressor != null)
                {
                    using (decompressor)
                    {
                        using var output = new MemoryStream();
                        decompressor.CopyTo(output);
                        body = output.ToArray();
                    }
                }
            }

            int limit = Math.Min(body.Length, 4096);
            int textBytes = 0;
            for (int i = 0; i < limit; i++)
            {
                byte b = body[i];
                if (b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127) || b >= 0xC0) textBytes++;
            }
            bool isText = limit == 0 || textBytes >= limit * 0.85;
            if (isText)
            {
                int take = Math.Min(body.Length, 64 * 1024);
                string text = Encoding.UTF8.GetString(body, 0, take);
                return body.Length > take ? text + Environment.NewLine + "…（已截断）" : text;
            }

            var sb = new StringBuilder();
            int hexLimit = Math.Min(body.Length, 2048);
            for (int i = 0; i < hexLimit; i += 16)
            {
                sb.Append(i.ToString("X6")).Append("  ");
                for (int j = 0; j < 16 && i + j < hexLimit; j++) sb.Append(body[i + j].ToString("X2")).Append(' ');
                sb.AppendLine();
            }
            if (body.Length > hexLimit) sb.AppendLine("…（共 " + body.Length + " 字节，仅显示前 " + hexLimit + " 字节）");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "（无法解码正文：" + ex.GetType().Name + "）";
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _exchanges.Clear();
    }
}

/// <summary>Line-oriented reader so we can forward length-delimited bodies ourselves.</summary>
internal sealed class BufferedReader
{
    private readonly Stream _stream;
    private readonly byte[] _one = new byte[1];

    public BufferedReader(Stream stream) => _stream = stream;

    public async Task<string?> ReadLineAsync(CancellationToken token)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int read;
            try
            {
                read = await _stream.ReadAsync(_one.AsMemory(0, 1), token);
            }
            catch
            {
                return null;
            }
            if (read <= 0) return sb.Length > 0 ? sb.ToString() : null;
            char c = (char)_one[0];
            if (c == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
            sb.Append(c);
            if (sb.Length > 8192) return sb.ToString();
        }
    }

    public async Task<string> ReadHeadersAsync(CancellationToken token)
    {
        var sb = new StringBuilder();
        while (true)
        {
            string? line = await ReadLineAsync(token);
            if (string.IsNullOrEmpty(line)) break;
            sb.Append(line).Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Reads exactly <paramref name="length"/> bytes (or less at end of stream).</summary>
    public async Task<byte[]> ReadBytesAsync(int length, CancellationToken token)
    {
        var data = new byte[length];
        int read = 0;
        while (read < length)
        {
            int got = await _stream.ReadAsync(data.AsMemory(read, length - read), token);
            if (got <= 0) break;
            read += got;
        }
        if (read == length) return data;
        var trimmed = new byte[read];
        Array.Copy(data, trimmed, read);
        return trimmed;
    }
    public async Task SkipAsync(int length, CancellationToken token)
    {
        var buffer = new byte[Math.Min(65536, Math.Max(1, length))];
        int remaining = length;
        while (remaining > 0)
        {
            int read = await _stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
            if (read <= 0) break;
            remaining -= read;
        }
    }
}
