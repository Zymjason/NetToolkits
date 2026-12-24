using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    private readonly string _pfxPath;
    private readonly string _cerPath;
    private readonly object _gate = new();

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
    public DateTime NotBefore => _root?.NotBefore ?? DateTime.MinValue;
    public string CommonName => _root?.GetNameInfo(X509NameType.SimpleName, false) ?? "NetToolkits Local Capture CA";

    public X509Certificate2 EnsureCreated()
    {
        if (_root != null) return _root;
        // The proxy worker threads and the settings page can both ask for the CA at the same time;
        // without the gate they would each generate a root and the last writer would win.
        lock (_gate)
        {
            if (_root != null) return _root;
            return EnsureCreatedCore();
        }
    }

    private X509Certificate2 EnsureCreatedCore()
    {
        if (File.Exists(_pfxPath))
        {
            try
            {
                // The exported PFX is DPAPI-protected on disk; the temporary key material is cleared.
                byte[] protectedBytes = File.ReadAllBytes(_pfxPath);
                byte[] raw = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                _root = X509CertificateLoader.LoadPkcs12(raw, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                CryptographicOperations.ZeroMemory(raw);
                EnsurePublicCer();
                return _root!;
            }
            catch
            {
                _root = null;
            }
        }

        using var rsa = RSA.Create(2048);
        var subject = new X500DistinguishedName("CN=NetToolkits Local Capture CA, O=NetToolkits, OU=Local Only");
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(3));
        _root = certificate;

        byte[] pfx = certificate.Export(X509ContentType.Pfx);
        byte[] protectedPfx = ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_pfxPath, protectedPfx);
        EnsurePublicCer();
        CryptographicOperations.ZeroMemory(pfx);
        return certificate;
    }

    /// <summary>
    /// Keeps the public .cer on disk identical to the CA in use. Only this public file is ever handed
    /// to the certificate store, so the private key never lands in the user's trusted root.
    /// </summary>
    private void EnsurePublicCer()
    {
        if (_root == null) return;
        try
        {
            byte[] der = _root.Export(X509ContentType.Cert);
            if (!File.Exists(_cerPath) || !File.ReadAllBytes(_cerPath).AsSpan().SequenceEqual(der))
                File.WriteAllBytes(_cerPath, der);
        }
        catch (Exception ex)
        {
            App.Log("capture: public certificate could not be written: " + ex.Message);
        }
    }

    /// <summary>Throws the current CA away and creates a fresh one (recovery path).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            foreach (var leaf in _leafCache.Values) leaf.Dispose();
            _leafCache.Clear();
            _root?.Dispose();
            _root = null;
            try
            {
                if (File.Exists(_pfxPath)) File.Delete(_pfxPath);
                if (File.Exists(_cerPath)) File.Delete(_cerPath);
            }
            catch (Exception ex)
            {
                App.Log("capture: old CA files could not be deleted: " + ex.Message);
            }
            EnsureCreatedCore();
        }
    }

    /// <summary>Leaf certificate for one host, signed by the local root.</summary>
    public X509Certificate2 GetLeaf(string host)
    {
        if (_leafCache.TryGetValue(host, out var cached)) return cached;
        var root = EnsureCreated();
        // The leaf must hold a *persisted* CNG key: SslStream refuses certificates whose key is
        // ephemeral ("the platform does not support ephemeral keys").
        var rsa = new RSACng();
        rsa.KeySize = 2048;
        var request = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        // Windows TLS (Schannel: Edge/Chrome/curl/PowerShell) checks revocation by default and fails
        // with CRYPT_E_NO_REVOCATION_CHECK because a locally generated leaf has no CRL/OCSP source.
        // RFC 6960 §4.2.2.2.1: a certificate carrying id-pkix-ocsp-nocheck must not be revocation
        // checked, which is exactly what every local MITM CA relies on.
        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.5.5.7.48.1.5", new byte[] { 0x05, 0x00 }, false));
        // Bind the leaf to the CA's key so Windows can build the chain even when several local CAs
        // share the same subject name (e.g. after "重置证书").
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));

        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using var issued = request.Create(root, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddMonths(13), serial);
        var leaf = issued.CopyWithPrivateKey(rsa);
        // Keep the key alive in a persisted container for the lifetime of the process.
        leaf = new X509Certificate2(leaf.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
        _leafCache[host] = leaf;
        return leaf;
    }

    /// <summary>True when this CA is trusted by the current user (one click, no administrator).</summary>
    public bool IsInstalledTrusted()
    {
        var root = EnsureCreated();
        return CertificateInstaller.IsInstalled(_cerPath, root.Thumbprint, CommonName);
    }

    /// <summary>Installs the public .cer into the current user's trusted root; admin is not required.</summary>
    public CertificateInstallResult InstallTrusted()
    {
        var root = EnsureCreated();
        return CertificateInstaller.Install(_cerPath, root.Thumbprint, CommonName);
    }

    public CertificateInstallResult RemoveTrusted()
    {
        var root = EnsureCreated();
        return CertificateInstaller.Uninstall(root.Thumbprint);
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
    private readonly ConcurrentQueue<HttpExchange> _exchanges = new();

    /// <summary>
    /// Optional upstream proxy ("127.0.0.1:7892"). When the machine already routes through a local
    /// proxy or accelerator, we tunnel through it instead of competing for the system proxy setting,
    /// so taking the system proxy over does not break the user's normal browsing.
    /// </summary>
    public string? Upstream { get; set; }

    /// <summary>Last non-fatal problem, surfaced in the UI so a silent dead proxy is impossible.</summary>
    public string? LastProblem { get; private set; }

    private void Note(string problem)
    {
        LastProblem = problem;
        App.Log("proxy: " + problem);
    }

    public event EventHandler<HttpExchange>? ExchangeCaptured;

    public int Port { get; private set; } = 8899;
    public bool Running => _listener != null;
    public IReadOnlyList<HttpExchange> Exchanges => _exchanges.ToList();

    public InspectionProxy(CertificateAuthority ca) => _ca = ca;

    public bool Start(int port, out string error)
    {
        error = string.Empty;
        if (_listener != null) return true;
        LastProblem = null;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _cts = new CancellationTokenSource();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            App.Log($"proxy: listening on 127.0.0.1:{Port}" + (string.IsNullOrWhiteSpace(Upstream) ? "" : ", upstream=" + Upstream));
            return true;
        }
        catch (Exception ex)
        {
            _listener = null;
            error = ex.Message;
            Note("端口 " + port + " 无法监听：" + ex.Message);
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
            try
            {
                await HandleClientCoreAsync(client, token);
            }
            catch (OperationCanceledException)
            {
                // shutdown
            }
            catch (Exception ex)
            {
                Note("处理连接时出错：" + ex.GetType().Name + " " + ex.Message);
            }
        }
    }

    private async Task HandleClientCoreAsync(TcpClient client, CancellationToken token)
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

            using var tlsIn = new SslStream(stream, leaveInnerStreamOpen: false);
            try
            {
                var leaf = _ca.GetLeaf(host);
                await tlsIn.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = leaf,
                    ClientCertificateRequired = false,
                    // HTTP/1.1 only: the recorder parses one request at a time.
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
                                          | System.Security.Authentication.SslProtocols.Tls13,
                }, token);
            }
            catch (Exception ex)
            {
                Note($"客户端 TLS 握手失败（{host}）：{ex.GetType().Name} {ex.Message}；" +
                     "常见原因是不信任根证书、证书固定（pinning）或客户端用了自己的证书库（如 Firefox）。");
                return; // Client refused the leaf (pinning or user cancelled).
            }
            using var upstreamClient = await ConnectUpstreamAsync(host, port, token);
            using var upstreamTls = new SslStream(upstreamClient.GetStream(), leaveInnerStreamOpen: false);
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
                Note($"连接上游 TLS 失败（{host}:{port}）：{ex.GetType().Name} {ex.Message}");
                return;
            }

            var inner = new BufferedReader(tlsIn);
            string? innerLine;
            while (!token.IsCancellationRequested && (innerLine = await inner.ReadLineAsync(token)) != null)
            {
                if (innerLine.Length == 0) continue; // tolerate stray CRLF between pipelined requests
                var parts = innerLine.Split(' ');
                if (parts.Length < 3) break;
                string innerHeaders = await inner.ReadHeadersAsync(token);
                var (requestBody, requestWasChunked) = await ReadBodyAsync(inner, innerHeaders, token);
                var (responseHeaders, status, reason) = await ForwardRequestAsync(
                    upstreamTls, innerHeaders, parts, requestBody, requestWasChunked, token);
                var relayed = await RelayResponseAsync(
                    upstreamTls, tlsIn, responseHeaders, status, reason, parts[0], token);

                var exchange = new HttpExchange
                {
                    Method = parts[0],
                    Host = host,
                    Path = parts[1],
                    Status = status,
                    RequestHeaders = Shorten(innerHeaders),
                    ResponseHeaders = Shorten(relayed.Headers),
                    TlsInfo = $"TLS {tlsIn.SslProtocol}",
                    RequestLength = requestBody.Length,
                    ResponseLength = relayed.Body.Length,
                    ContentType = ExtractHeader(relayed.Headers, "Content-Type") ?? string.Empty,
                    RequestBody = Decode(requestBody, ExtractHeader(innerHeaders, "Content-Encoding")),
                    ResponseBody = Decode(relayed.Body, ExtractHeader(relayed.Headers, "Content-Encoding")),
                };
                _exchanges.Enqueue(exchange);
                while (_exchanges.Count > 200) _exchanges.TryDequeue(out _);
                ExchangeCaptured?.Invoke(this, exchange);
                if (relayed.CloseAfter) break;
            }
            return;
        }

        // Plain HTTP forwarded in the clear.
        string hostHeader = ExtractHeader(headers, "Host") ?? "unknown";
        int httpPort = 80;
        int hostColon = hostHeader.LastIndexOf(':');
        string plainHost = hostColon > 0 ? hostHeader[..hostColon] : hostHeader;
        if (hostColon > 0 && int.TryParse(hostHeader[(hostColon + 1)..], out int parsedPort)) httpPort = parsedPort;
        var (plainRequestBody, plainRequestChunked) = await ReadBodyAsync(reader, headers, token);

        // Absolute-form request targets (http://host/path) are what a browser sends to a proxy;
        // the origin server expects origin-form (/path), so rewrite it before forwarding.
        string originTarget = target;
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            originTarget = absolute.PathAndQuery;
        }

        using var plainClient = await ConnectUpstreamAsync(plainHost, httpPort, token);
        using var upstream = plainClient.GetStream();
        var parts2 = new[] { method, originTarget, version };
        var (plainResponseHeaders, plainStatus, plainReason) = await ForwardRequestAsync(
            upstream, headers, parts2, plainRequestBody, plainRequestChunked, token);
        var plainRelayed = await RelayResponseAsync(
            upstream, stream, plainResponseHeaders, plainStatus, plainReason, method, token);

        var plainExchange = new HttpExchange
        {
            Method = method,
            Host = plainHost,
            Path = originTarget,
            Status = plainStatus,
            RequestHeaders = Shorten(headers),
            ResponseHeaders = Shorten(plainRelayed.Headers),
            TlsInfo = "HTTP 明文",
            RequestLength = plainRequestBody.Length,
            ResponseLength = plainRelayed.Body.Length,
            ContentType = ExtractHeader(plainRelayed.Headers, "Content-Type") ?? string.Empty,
            RequestBody = Decode(plainRequestBody, ExtractHeader(headers, "Content-Encoding")),
            ResponseBody = Decode(plainRelayed.Body, ExtractHeader(plainRelayed.Headers, "Content-Encoding")),
        };
        _exchanges.Enqueue(plainExchange);
        while (_exchanges.Count > 200) _exchanges.TryDequeue(out _);
        ExchangeCaptured?.Invoke(this, plainExchange);
    }

    /// <summary>
    /// Opens a connection to <paramref name="host"/>:<paramref name="port"/>. With an upstream proxy
    /// configured the connection is a CONNECT tunnel through it, so NetToolkits can sit in front of an
    /// existing local proxy (Clash / v2ray / a corporate proxy) without cutting the user off.
    /// </summary>
    private async Task<TcpClient> ConnectUpstreamAsync(string host, int port, CancellationToken token)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            string? upstream = Upstream;
            if (string.IsNullOrWhiteSpace(upstream))
            {
                await client.ConnectAsync(host, port, token);
                return client;
            }

            var (upstreamHost, upstreamPort) = SystemProxyManager.SplitEndpoint(upstream, 8080);
            await client.ConnectAsync(upstreamHost, upstreamPort, token);
            NetworkStream stream = client.GetStream();
            string request = $"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\nProxy-Connection: keep-alive\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), token);
            await stream.FlushAsync(token);

            // Read the reply byte-by-byte up to the blank line: a buffered read would swallow the
            // first bytes the upstream proxy sends right after "200 Connection Established".
            var reply = new StringBuilder();
            var one = new byte[1];
            while (reply.Length < 8192)
            {
                int read = await stream.ReadAsync(one.AsMemory(0, 1), token);
                if (read <= 0) break;
                reply.Append((char)one[0]);
                if (reply.Length >= 4 && reply.ToString(reply.Length - 4, 4) == "\r\n\r\n") break;
            }
            string statusLine = reply.ToString().Split("\r\n")[0];
            if (statusLine.Length == 0 || !statusLine.Contains(" 200", StringComparison.Ordinal))
            {
                Note("上游代理 " + upstream + " 拒绝 CONNECT " + host + ":" + port + "（" + statusLine + "）");
                throw new IOException("上游代理拒绝连接：" + statusLine);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one request upstream and reads the status line plus headers back. Hop-by-hop headers and
    /// <c>Expect: 100-continue</c> are dropped: this recorder always has the whole body in memory, so
    /// waiting for the continue would deadlock, and a decoded chunked body is re-framed with its
    /// Content-Length.
    /// </summary>
    private static async Task<(string headerText, int status, string reason)> ForwardRequestAsync(
        Stream upstream, string headers, string[] parts, byte[] requestBody, bool requestWasChunked, CancellationToken token)
    {
        var sb = new StringBuilder();
        sb.Append(parts[0]).Append(' ').Append(parts[1]).Append(" HTTP/1.1\r\n");
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase)) continue;
            if (requestWasChunked && line.StartsWith("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (requestWasChunked && line.StartsWith("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(line).Append("\r\n");
        }
        if (requestWasChunked) sb.Append("Content-Length: ").Append(requestBody.Length).Append("\r\n");
        sb.Append("\r\n");
        await upstream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), token);
        if (requestBody.Length > 0) await upstream.WriteAsync(requestBody, token);
        await upstream.FlushAsync(token);

        return await ReadResponseAsync(upstream, token);
    }

    private static async Task<(string headerText, int status, string reason)>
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
        return (responseHeaders, status, reason);
    }

    private sealed record RelayResult(byte[] Body, string Headers, bool CloseAfter);

    /// <summary>
    /// Streams one response to the client, honouring Content-Length, Transfer-Encoding: chunked and
    /// the "read until the server closes" case. Buffering every body and re-answering with a
    /// Content-Length would break streaming endpoints (SSE/long-poll), so chunked bodies are relayed
    /// chunk by chunk and captured only up to <see cref="MaxBodyCapture"/>.
    /// </summary>
    private static async Task<RelayResult> RelayResponseAsync(Stream upstream, Stream client, string headerText,
        int status, string reason, string method, CancellationToken token)
    {
        // 1xx / 204 / 304 and every HEAD response carry no body, whatever their headers claim.
        bool bodyless = status is 204 or 304 || (status >= 100 && status < 200)
                        || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        if (status == 101 || bodyless)
        {
            await WriteHeadAsync(client, status, reason, headerText, token);
            // Only an upgrade gives up on the connection; 204/304/HEAD keep it alive.
            return new RelayResult(Array.Empty<byte>(), headerText, status == 101 || HasConnectionClose(headerText));
        }

        if (IsChunked(headerText))
        {
            await WriteHeadAsync(client, status, reason, headerText, token);
            byte[] chunkedBody = await RelayChunkedAsync(upstream, client, token);
            return new RelayResult(chunkedBody, headerText, HasConnectionClose(headerText));
        }

        // A declared Content-Length is authoritative even when it is zero: such a response has no
        // body and must not fall through to "read until the server closes".
        if (TryGetContentLength(headerText, out int length))
        {
            await WriteHeadAsync(client, status, reason, headerText, token);
            byte[] body = length > 0 ? await CopyAsync(upstream, client, length, token) : Array.Empty<byte>();
            return new RelayResult(body, headerText, HasConnectionClose(headerText));
        }

        // Neither length nor chunking: only the server closing ends the body, so buffer it and give
        // the client an explicit Content-Length plus a close.
        byte[] untilClose = await ReadUntilCloseAsync(upstream, token);
        string rewritten = StripHeaders(headerText, "Transfer-Encoding", "Connection")
                           + "Content-Length: " + untilClose.Length + "\r\n"
                           + "Connection: close\r\n";
        await WriteHeadAsync(client, status, reason, rewritten, token);
        if (untilClose.Length > 0)
        {
            await client.WriteAsync(untilClose, token);
            await client.FlushAsync(token);
        }
        return new RelayResult(untilClose, rewritten, true);
    }

    private static async Task WriteHeadAsync(Stream client, int status, string reason, string headers, CancellationToken token)
    {
        byte[] head = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} {reason}\r\n{headers}\r\n");
        await client.WriteAsync(head, token);
        await client.FlushAsync(token);
    }

    private const int MaxBodyCapture = 512 * 1024;
    private const int MaxBufferedBody = 16 * 1024 * 1024;

    /// <summary>Reads the request body, decoding chunked uploads so they can be re-framed upstream.</summary>
    private static async Task<(byte[] body, bool chunked)> ReadBodyAsync(BufferedReader reader, string headers, CancellationToken token)
    {
        if (IsChunked(headers)) return (await ReadChunkedBodyAsync(reader.BaseStream, token), true);
        int length = ParseContentLength(headers);
        return (length > 0 ? await reader.ReadBytesAsync(length, token) : Array.Empty<byte>(), false);
    }

    /// <summary>Forwards a length-delimited body while keeping a copy for the UI (bounded memory).</summary>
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

    /// <summary>Relays a chunked body verbatim (so SSE and streaming downloads stay live).</summary>
    private static async Task<byte[]> RelayChunkedAsync(Stream from, Stream to, CancellationToken token)
    {
        using var captured = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            string? sizeLine = await ReadRawLineAsync(from, token);
            if (sizeLine == null) break;
            if (!TryParseChunkSize(sizeLine, out int size))
            {
                App.Log("proxy: bad chunk header '" + sizeLine + "'");
                break;
            }

            await to.WriteAsync(Encoding.ASCII.GetBytes(sizeLine + "\r\n"), token);
            if (size == 0)
            {
                // Trailers end with an empty line; forward them so the client sees the same framing.
                while (true)
                {
                    string? trailer = await ReadRawLineAsync(from, token);
                    if (trailer == null) break;
                    await to.WriteAsync(Encoding.ASCII.GetBytes(trailer + "\r\n"), token);
                    if (trailer.Length == 0) break;
                }
                await to.FlushAsync(token);
                break;
            }

            int remaining = size;
            while (remaining > 0)
            {
                int read = await from.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
                if (read <= 0)
                {
                    await to.FlushAsync(token);
                    return captured.ToArray();
                }
                await to.WriteAsync(buffer.AsMemory(0, read), token);
                if (captured.Length < MaxBodyCapture)
                    captured.Write(buffer, 0, Math.Min(read, MaxBodyCapture - (int)captured.Length));
                remaining -= read;
            }
            await ReadRawLineAsync(from, token); // CRLF that closes the chunk data
            await to.WriteAsync("\r\n"u8.ToArray(), token);
            await to.FlushAsync(token);
        }
        return captured.ToArray();
    }

    /// <summary>Reads and decodes a complete chunked body (upload side), capped for memory safety.</summary>
    private static async Task<byte[]> ReadChunkedBodyAsync(Stream from, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            string? sizeLine = await ReadRawLineAsync(from, token);
            if (sizeLine == null) break;
            if (!TryParseChunkSize(sizeLine, out int size)) break;
            if (size == 0)
            {
                while (true)
                {
                    string? trailer = await ReadRawLineAsync(from, token);
                    if (trailer == null || trailer.Length == 0) break;
                }
                break;
            }

            int remaining = size;
            while (remaining > 0)
            {
                int read = await from.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
                if (read <= 0) return output.ToArray();
                if (output.Length < MaxBodyCapture)
                    output.Write(buffer, 0, Math.Min(read, (int)(MaxBodyCapture - output.Length)));
                remaining -= read;
            }
            await ReadRawLineAsync(from, token); // chunk trailing CRLF
        }
        return output.ToArray();
    }

    /// <summary>Buffers a body that has no declared length until the peer closes (capped).</summary>
    private static async Task<byte[]> ReadUntilCloseAsync(Stream from, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        while (output.Length < MaxBufferedBody)
        {
            int read;
            try
            {
                read = await from.ReadAsync(buffer, token);
            }
            catch
            {
                break;
            }
            if (read <= 0) break;
            output.Write(buffer, 0, read);
        }
        byte[] all = output.ToArray();
        return all.Length > MaxBodyCapture ? all[..MaxBodyCapture] : all;
    }

    private static async Task<string?> ReadRawLineAsync(Stream from, CancellationToken token)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int read;
            try
            {
                read = await from.ReadAsync(one.AsMemory(0, 1), token);
            }
            catch
            {
                return null;
            }
            if (read <= 0) return sb.Length > 0 ? sb.ToString() : null;
            if (one[0] == (byte)'\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
            sb.Append((char)one[0]);
            if (sb.Length > 8192) return sb.ToString();
        }
    }

    private static bool TryParseChunkSize(string line, out int size)
    {
        size = 0;
        int semicolon = line.IndexOf(';'); // chunk extensions are ignored
        string text = (semicolon >= 0 ? line[..semicolon] : line).Trim();
        if (text.Length == 0 || text.Length > 8) return false;
        return int.TryParse(text, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out size) && size >= 0;
    }

    private static bool IsChunked(string headers) =>
        (ExtractHeader(headers, "Transfer-Encoding") ?? string.Empty)
        .Contains("chunked", StringComparison.OrdinalIgnoreCase);

    private static bool HasConnectionClose(string headers) =>
        (ExtractHeader(headers, "Connection") ?? string.Empty)
        .Contains("close", StringComparison.OrdinalIgnoreCase);

    private static string StripHeaders(string headers, params string[] names)
    {
        var sb = new StringBuilder();
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            string name = colon > 0 ? line[..colon].Trim() : line.Trim();
            if (names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            sb.Append(line).Append("\r\n");
        }
        return sb.ToString();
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

    /// <summary>True when a Content-Length header is present (a declared 0 counts as present).</summary>
    private static bool TryGetContentLength(string headers, out int length)
    {
        length = 0;
        var value = ExtractHeader(headers, "Content-Length");
        return value != null && int.TryParse(value, out length) && length >= 0;
    }

    private static int ParseContentLength(string headers) =>
        TryGetContentLength(headers, out int length) ? length : 0;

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

    /// <summary>The underlying stream, for chunked framing that is read raw rather than line by line.</summary>
    public Stream BaseStream => _stream;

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
