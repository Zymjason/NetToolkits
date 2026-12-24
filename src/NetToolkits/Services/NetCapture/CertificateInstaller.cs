using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NetToolkits.Services.NetCapture;

/// <summary>Outcome of one install / uninstall attempt, carrying the tool that did the work.</summary>
public sealed record CertificateInstallResult(bool Success, string Method, string Detail)
{
    public static CertificateInstallResult Ok(string method, string detail) => new(true, method, detail);
    public static CertificateInstallResult Fail(string method, string detail) => new(false, method, detail);
}

/// <summary>
/// Puts the local capture root into the <b>current user's</b> trusted root store, the same way
/// ProxyPin does it: hand the public-only .cer to <c>certutil -addstore -user Root</c>. Writing to
/// the user hive needs no administrator rights and shows no UAC prompt, so the whole flow is a
/// single click; the certificate manager is never opened. The managed <see cref="X509Store"/> API
/// is kept as a fallback for machines where certutil is missing or the certificate store service
/// is unavailable, and is also the fast path when checking the current state.
/// </summary>
public static class CertificateInstaller
{
    private const int ProcessTimeoutMs = 20000;

    /// <summary>Installs the .cer and verifies it afterwards; the caller may report Detail verbatim.</summary>
    public static CertificateInstallResult Install(string cerPath, string thumbprint, string commonName)
    {
        if (!File.Exists(cerPath))
            return CertificateInstallResult.Fail("none", "证书文件不存在：" + cerPath);

        if (IsInstalled(cerPath, thumbprint, commonName))
            return CertificateInstallResult.Ok("现有", "受信任根中已存在该证书，无需重复安装");

        string output = RunCertutil($"-addstore -user Root \"{cerPath}\"", out int exitCode);
        if (exitCode == 0 && IsInstalled(cerPath, thumbprint, commonName))
            return CertificateInstallResult.Ok("certutil -addstore -user Root", "已加入当前用户的「受信任的根证书颁发机构」");

        // certutil is missing, blocked, or refused: write through the managed store API instead.
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(X509CertificateLoader.LoadCertificateFromFile(cerPath));
        }
        catch (Exception ex)
        {
            return CertificateInstallResult.Fail("certutil + X509Store",
                "certutil 返回 " + exitCode + "：" + FirstLine(output) + "；证书存储写入失败：" + ex.Message);
        }

        return IsInstalled(cerPath, thumbprint, commonName)
            ? CertificateInstallResult.Ok("X509Store(CurrentUser\\Root)", "已加入当前用户的「受信任的根证书颁发机构」")
            : CertificateInstallResult.Fail("certutil + X509Store",
                "certutil 返回 " + exitCode + "：" + FirstLine(output) + "；证书存储写入后仍未检测到该证书");
    }

    /// <summary>
    /// True when the CA with this thumbprint sits in the current user's root store. The store API is
    /// queried first (no process spawn); certutil is asked only when that query throws or misses.
    /// </summary>
    public static bool IsInstalled(string cerPath, string thumbprint, string commonName)
    {
        if (!string.IsNullOrEmpty(thumbprint))
        {
            try
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Count > 0) return true;
            }
            catch
            {
                // Restricted machine: fall through to certutil below.
            }
        }

        string thumb = NormalizeThumbprint(thumbprint);
        string output = RunCertutil(string.IsNullOrEmpty(thumb) ? "-user -store Root" : "-user -store Root " + thumb,
            out int exitCode);
        if (exitCode != 0 || string.IsNullOrEmpty(output)) return false;
        return string.IsNullOrEmpty(commonName)
            ? output.Contains(thumb, StringComparison.OrdinalIgnoreCase)
            : output.Contains(commonName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes the certificate from the current user's root store.</summary>
    public static CertificateInstallResult Uninstall(string thumbprint)
    {
        string thumb = NormalizeThumbprint(thumbprint);
        if (string.IsNullOrEmpty(thumb)) return CertificateInstallResult.Fail("none", "没有可用的证书指纹");

        string output = RunCertutil("-delstore -user Root " + thumb, out int exitCode);
        if (exitCode == 0) return CertificateInstallResult.Ok("certutil -delstore -user Root", "已从受信任根中移除");

        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false))
                store.Remove(certificate);
            return CertificateInstallResult.Ok("X509Store(CurrentUser\\Root)", "已从受信任根中移除");
        }
        catch (Exception ex)
        {
            return CertificateInstallResult.Fail("certutil + X509Store",
                "certutil 返回 " + exitCode + "：" + FirstLine(output) + "；证书存储移除失败：" + ex.Message);
        }
    }

    public static string NormalizeThumbprint(string? thumbprint) =>
        string.IsNullOrEmpty(thumbprint) ? string.Empty : thumbprint.Replace(" ", string.Empty).ToUpperInvariant();

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "（无输出）";
        foreach (var line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 200 ? trimmed[..200] + "…" : trimmed;
        }
        return "（无输出）";
    }

    /// <summary>Runs certutil hidden and returns its combined output; never throws.</summary>
    private static string RunCertutil(string arguments, out int exitCode)
    {
        exitCode = -1;
        var info = new ProcessStartInfo("certutil.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        try
        {
            using var process = Process.Start(info);
            if (process == null) return string.Empty;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ProcessTimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                exitCode = -1;
                return "certutil 超时（" + ProcessTimeoutMs + " ms）";
            }
            exitCode = process.ExitCode;
            return stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            App.Log("certutil " + arguments + " failed: " + ex.GetType().Name + " " + ex.Message);
            return ex.Message;
        }
    }
}
