using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

// Self-extracting installer packer.
//
// Produces: [host exe][payload zip][trailer]
// trailer (fixed width, little endian):
//   int64 payloadOffset
//   int64 payloadLength
//   int32 versionLength
//   char[len] version (UTF-8, padded to a fixed 32 bytes)
//   "NTKPAYLOAD03"
internal static class Program
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NTKPAYLOAD03");
    private const int VersionFieldSize = 32;

    private static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: PackInstaller <version> <portableZip> <installerScript> <outputExe>");
            return 2;
        }
        string version = args[0];
        string portableZip = args[1];
        string installScript = args[2];
        string outputExe = args[3];

        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "build.ps1")) && Path.GetDirectoryName(root) != null)
        {
            root = Path.GetDirectoryName(root)!;
        }

        string project = Path.Combine(root, "installer", "Bootstrapper", "Bootstrapper.csproj");
        string tempOut = Path.Combine(Path.GetTempPath(), "nettoolkits-host-" + Guid.NewGuid().ToString("N"));
        if (!Publish(project, tempOut, out string publishLog))
        {
            Console.Error.WriteLine(publishLog);
            return 3;
        }

        string host = Path.Combine(tempOut, "NetToolkitsSetup.exe");
        if (!File.Exists(host))
        {
            Console.Error.WriteLine("host not produced: " + host);
            return 3;
        }

        string payloadZip = Path.Combine(Path.GetTempPath(), "nettoolkits-payload-" + Guid.NewGuid().ToString("N") + ".zip");
        using (var archive = ZipFile.Open(payloadZip, ZipArchiveMode.Create))
        {
            // Store the package uncompressed: zip-in-zip would waste time and the outer file is
            // written once at build time anyway.
            archive.CreateEntryFromFile(installScript, "install.ps1", CompressionLevel.Optimal);
            archive.CreateEntryFromFile(portableZip, Path.GetFileName(portableZip), CompressionLevel.NoCompression);
        }

        long hostLength = new FileInfo(host).Length;
        byte[] versionBytes = Encoding.UTF8.GetBytes(version);
        if (versionBytes.Length > VersionFieldSize)
        {
            Console.Error.WriteLine("version string too long");
            return 4;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputExe))!);
        using (var output = new FileStream(outputExe, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var hostStream = new FileStream(host, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                hostStream.CopyTo(output);
            }
            long payloadOffset = output.Position;
            using (var payloadStream = new FileStream(payloadZip, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                payloadStream.CopyTo(output);
            }
            long payloadLength = output.Position - payloadOffset;

            using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
            writer.Write(payloadOffset);
            writer.Write(payloadLength);
            writer.Write(VersionFieldSize);
            var padded = new byte[VersionFieldSize];
            Array.Copy(versionBytes, padded, versionBytes.Length);
            writer.Write(padded);
            writer.Write(Magic);
            writer.Flush();
            output.Flush(flushToDisk: true);
        }

        try { File.Delete(payloadZip); } catch { }
        try { Directory.Delete(tempOut, recursive: true); } catch { }

        VerifyTrailer(outputExe);
        long size = new FileInfo(outputExe).Length;
        Console.WriteLine($"installer: {outputExe} ({size / 1024} KB, host {hostLength / 1024} KB, payload {(size - hostLength) / 1024} KB)");
        return 0;
    }

    /// <summary>Re-reads the produced file the same way the host does, failing the build on mismatch.</summary>
    private static void VerifyTrailer(string path)
    {
        int trailerSize = 8 + 8 + 4 + VersionFieldSize + Magic.Length;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < trailerSize) throw new InvalidOperationException("installer shorter than its trailer");
        file.Position = file.Length - trailerSize;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        long offset = reader.ReadInt64();
        long length = reader.ReadInt64();
        int versionLength = reader.ReadInt32();
        var versionField = reader.ReadBytes(VersionFieldSize);
        var magic = reader.ReadBytes(Magic.Length);
        string version = Encoding.UTF8.GetString(versionField, 0, Math.Min(versionLength, VersionFieldSize)).TrimEnd('\0');
        bool magicOk = magic.Length == Magic.Length;
        for (int i = 0; magicOk && i < Magic.Length; i++) magicOk &= magic[i] == Magic[i];
        bool rangeOk = offset > 0 && length > 0 && offset + length <= file.Length - trailerSize;
        Console.WriteLine($"   trailer check: offset={offset} length={length} version={version} magic={magicOk} range={rangeOk}");
        if (!magicOk || !rangeOk || version.Length == 0)
        {
            throw new InvalidOperationException("installer trailer verification failed");
        }
    }

    private static bool Publish(string project, string output, out string log)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
                 {
                     "publish", project, "-c", "Release", "-r", "win-x64",
                     "--self-contained", "true",
                     "-p:PublishSingleFile=true",
                     "-p:EnableCompressionInSingleFile=true",
                     "-p:DebugType=none",
                     "-o", output,
                 })
        {
            info.ArgumentList.Add(argument);
        }
        using var process = Process.Start(info)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        log = stdout + stderr;
        return process.ExitCode == 0;
    }
}
