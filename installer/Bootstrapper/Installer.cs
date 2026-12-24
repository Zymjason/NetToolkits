using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

// Self-extracting installer wrapper.
//
// Layout of the produced exe:
//   [this host exe][zip payload][trailer]
// trailer: int64 offset | int64 length | int32 versionLength | char* version | "NTKPAYLOAD02"
//
// The payload zip contains:
//   install.ps1           the PowerShell installer (run with -Target/-Package)
//   NetToolkits-<v>-portable.zip
internal static class SetupHost
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NTKPAYLOAD03");
    private const int VersionFieldSize = 32;

    /// <summary>Reads exactly <paramref name="count"/> bytes at <paramref name="position"/>.</summary>
    private static byte[] ReadAt(FileStream file, long position, int count)
    {
        file.Position = position;
        var buffer = new byte[count];
        file.ReadExactly(buffer, 0, count);
        return buffer;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool silent = Array.IndexOf(args, "--silent") >= 0;
        bool uninstall = Array.IndexOf(args, "--uninstall") >= 0;
        string log = Path.Combine(Path.GetTempPath(), "nettoolkits-setup.log");
        try
        {
            File.WriteAllText(log, "host start " + DateTime.Now + Environment.NewLine);
            string self = Assembly.LocationOfExecutable();
            File.AppendAllText(log, "self=" + self + Environment.NewLine);

            var install = DetectInstall();
            File.AppendAllText(log,
                $"existing install: found={install.Found} dir={install.Directory} version={install.Version}{Environment.NewLine}");

            if (uninstall)
            {
                return RunUninstall(install, silent, log);
            }

            var (offset, length, version) = ReadTrailer(self);
            File.AppendAllText(log, $"trailer offset={offset} length={length} version={version}{Environment.NewLine}");
            if (length <= 0)
            {
                if (!silent) MessageBox.Show("This launcher has no payload attached.", "NetToolkits setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            string work = Path.Combine(Path.GetTempPath(), "nettoolkits-setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string zipPath = Path.Combine(work, "payload.zip");
            CopyRange(self, offset, length, zipPath);
            File.AppendAllText(log, $"payload copied {new FileInfo(zipPath).Length} bytes{Environment.NewLine}");

            string unpacked = Path.Combine(work, "unpacked");
            ZipFile.ExtractToDirectory(zipPath, unpacked, overwriteFiles: true);
            File.AppendAllText(log, "unpacked:" + Environment.NewLine + string.Join(Environment.NewLine, Directory.GetFiles(unpacked)) + Environment.NewLine);

            string script = Path.Combine(unpacked, "install.ps1");
            string package = Directory.GetFiles(unpacked, "*.zip")[0];
            if (!File.Exists(script)) { File.AppendAllText(log, "install.ps1 missing"); return 3; }

            // Double-clicking the setup package over an existing installation updates it in place:
            // no question, no "installed" popup, no EULA detour. A first-time install still asks once.
            bool isUpdate = install.Found;
            if (!silent && !isUpdate)
            {
                var proceed = MessageBox.Show(
                    "NetToolkits " + version + "\n\n即将安装到 %LOCALAPPDATA%\\Programs\\NetToolkits。\n" +
                    "需要 .NET 11 Desktop Runtime；卸载不会删除流量历史。\n" +
                    "以后双击新的安装包即可静默覆盖更新。\n\n继续安装？",
                    "NetToolkits 安装程序", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (proceed != DialogResult.OK) { Directory.Delete(work, true); return 1; }
            }

            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = silent,
            };
            foreach (var argument in new[]
                     {
                         "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-Package", package,
                     })
            {
                start.ArgumentList.Add(argument);
            }
            if (isUpdate)
            {
                start.ArgumentList.Add("-Update");
                start.ArgumentList.Add("-Quiet");
            }
            if (silent && !isUpdate) start.ArgumentList.Add("-DisableAutoStart");
            using var process = Process.Start(start)!;
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            File.AppendAllText(log, "installer exit=" + process.ExitCode + Environment.NewLine + stdout + stderr);

            try { Directory.Delete(work, recursive: true); } catch { }

            if (!silent && !isUpdate)
            {
                if (process.ExitCode == 0)
                {
                    MessageBox.Show("NetToolkits 安装完成，可直接从开始菜单启动。", "NetToolkits 安装程序",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show("安装失败，日志：" + log, "NetToolkits 安装程序",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(log, "EXCEPTION " + ex + Environment.NewLine); } catch { }
            if (!silent) MessageBox.Show("安装失败：\n" + ex.Message + "\n\n日志：" + log, "NetToolkits 安装程序",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>Finds an existing installation through the uninstall registry key, then the default folder.</summary>
    private static InstallInfo DetectInstall()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InstallLocator.UninstallKey, false);
            if (key != null)
            {
                string? dir = key.GetValue("InstallLocation") as string;
                string? version = key.GetValue("DisplayVersion") as string;
                if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir!, "NetToolkits.exe")))
                    return new InstallInfo(true, dir!, version ?? "");
            }
        }
        catch
        {
            // Fall through to the default location.
        }
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "NetToolkits");
        if (File.Exists(Path.Combine(fallback, "NetToolkits.exe"))) return new InstallInfo(true, fallback, "");
        return new InstallInfo(false, "", "");
    }

    /// <summary>Runs the standalone uninstaller that install.ps1 places next to NetToolkits.exe.</summary>
    private static int RunUninstall(InstallInfo install, bool silent, string log)
    {
        try
        {
            if (!install.Found)
            {
                if (!silent)
                    MessageBox.Show("没有找到已安装的 NetToolkits。", "NetToolkits 卸载",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            string uninstaller = Path.Combine(install.Directory, "uninstall.ps1");
            if (!File.Exists(uninstaller))
            {
                File.AppendAllText(log, "uninstall.ps1 missing in " + install.Directory + Environment.NewLine);
                return 3;
            }
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = silent };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", uninstaller })
                start.ArgumentList.Add(argument);
            if (silent) start.ArgumentList.Add("-Quiet");
            using var process = Process.Start(start)!;
            process.WaitForExit();
            File.AppendAllText(log, "uninstall exit=" + process.ExitCode + Environment.NewLine);
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, "uninstall EXCEPTION " + ex + Environment.NewLine);
            return 1;
        }
    }

    /// <summary>
    /// Fixed-width trailer at the end of the file:
    /// int64 offset, int64 length, int32 versionLength, char[32] version, magic.
    /// </summary>
    private static (long offset, long length, string version) ReadTrailer(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int trailerSize = 8 + 8 + 4 + VersionFieldSize + Magic.Length;
        if (file.Length < trailerSize) return (0, 0, "0.0.0");

        file.Position = file.Length - trailerSize;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        long offset = reader.ReadInt64();
        long length = reader.ReadInt64();
        int versionLength = reader.ReadInt32();
        var versionField = reader.ReadBytes(VersionFieldSize);
        var magic = reader.ReadBytes(Magic.Length);

        for (int i = 0; i < Magic.Length; i++)
        {
            if (magic.Length != Magic.Length || magic[i] != Magic[i]) return (0, 0, "0.0.0");
        }
        if (versionLength < 0 || versionLength > VersionFieldSize) return (0, 0, "0.0.0");
        string version = Encoding.UTF8.GetString(versionField, 0, versionLength).TrimEnd('\0');
        if (offset <= 0 || length <= 0 || offset + length > file.Length - trailerSize) return (0, 0, version);
        return (offset, length, version);
    }

    private static void CopyRange(string source, long offset, long length, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        input.Position = offset;
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write);
        var buffer = new byte[81920];
        long remaining = length;
        while (remaining > 0)
        {
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) break;
            output.Write(buffer, 0, read);
            remaining -= read;
        }
    }
}

internal static class Assembly
{
    public static string LocationOfExecutable() => Environment.ProcessPath ?? string.Empty;
}

internal readonly record struct InstallInfo(bool Found, string Directory, string Version);

internal static class InstallLocator
{
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NetToolkits";
}
