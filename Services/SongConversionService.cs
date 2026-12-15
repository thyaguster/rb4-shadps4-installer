using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.IO.Compression;

namespace RB4ShadPS4Installer.Services;

internal static class SongConversionService
{
    internal const string Release = "v20261207";
    internal const string DownloadUrl = "https://github.com/Jacxpearce/LibForge/releases/download/v20261207/LibForge-CloneHero-20261207.zip";
    internal const string Sha256 = "89800E5ACAD0B0037B9A452A1B7CBD8148B7F4E427254C882127AB0CCC9649F3";
    internal static string ToolsDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RB4ShadPS4Installer", "tools", "forge-" + Release);
    public static string? FindTool() => Directory.Exists(ToolsDirectory)
        ? Directory.EnumerateFiles(ToolsDirectory, "ForgeTool.exe", SearchOption.AllDirectories).FirstOrDefault() : null;

    public static string NormalizeSource(string source)
    {
        source = Path.GetFullPath(source);
        if (Directory.Exists(source))
        {
            if (File.Exists(Path.Combine(source, "notes.chart")) || File.Exists(Path.Combine(source, "notes.mid"))) return source;
            throw new InvalidDataException("Choose a song folder containing notes.chart or notes.mid and its audio files.");
        }
        if (!File.Exists(source)) throw new FileNotFoundException("Song source was not found.", source);
        var extension = Path.GetExtension(source);
        if (extension.Equals(".chart", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mid", StringComparison.OrdinalIgnoreCase))
            return NormalizeSource(Path.GetDirectoryName(source)!);
        if (extension.Equals(".sng", StringComparison.OrdinalIgnoreCase) || PackageExtractor.IsPackage(source) || IsCon(source)) return source;
        throw new InvalidDataException("Choose an RB4 PKG, Clone Hero song folder/.sng, or RB3 CON package.");
    }

    public static bool IsCon(string path)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        return stream.Read(header) == 4 && (header.SequenceEqual("CON "u8) || header.SequenceEqual("LIVE"u8) || header.SequenceEqual("PIRS"u8));
    }

    public static async Task<string> DownloadAsync(IProgress<string> progress, CancellationToken token)
    {
        if (FindTool() is { } existing) return existing;
        var temporary = Path.Combine(Path.GetTempPath(), "rb4-forge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            progress.Report("Downloading ForgeTool " + Release + "…");
            var zip = Path.Combine(temporary, "converter.zip");
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RB4ShadPS4Installer/0.8.39");
            await using (var response = await client.GetStreamAsync(DownloadUrl, token))
            await using (var output = File.Create(zip)) await response.CopyToAsync(output, token);
            await using (var input = File.OpenRead(zip))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ForgeTool failed SHA-256 verification; it was not installed.");
            var extracted = Path.Combine(temporary, "extracted");
            ZipFile.ExtractToDirectory(zip, extracted);
            if (!Directory.EnumerateFiles(extracted, "ForgeTool.exe", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("The converter archive contains no ForgeTool.exe.");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(ToolsDirectory)!);
            if (Directory.Exists(ToolsDirectory))
                Directory.Move(ToolsDirectory, ToolsDirectory + ".incomplete-" + Guid.NewGuid().ToString("N"));
            Directory.Move(extracted, ToolsDirectory);
            return FindTool() ?? throw new InvalidDataException("The installed converter is incomplete.");
        }
        finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
    }

    public static ProcessStartInfo BuildStartInfo(string tool, string source, string destination, string titleId)
    {
        if (titleId is not ("CUSA02084" or "CUSA02901")) throw new ArgumentException("Unsupported RB4 region.");
        var info = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(tool)! };
        info.ArgumentList.Add(IsCon(source) ? "con2folder" : "ch2folder");
        if (titleId == "CUSA02901") info.ArgumentList.Add("--scee");
        info.ArgumentList.Add(source); info.ArgumentList.Add(destination);
        return info;
    }

    public static async Task<string> ConvertAsync(string tool, string source, string destination, string titleId,
        IProgress<string> progress, CancellationToken token)
    {
        source = NormalizeSource(source);
        if (PackageExtractor.IsPackage(source)) return source;
        if (!File.Exists(tool)) throw new FileNotFoundException("Choose ForgeTool.exe or download the supported converter.", tool);
        if (Directory.Exists(destination)) throw new IOException("Conversion staging directory already exists.");
        Directory.CreateDirectory(destination);
        var lines = new List<string>();
        using var process = new Process { StartInfo = BuildStartInfo(tool, source, destination, titleId) };
        void Report(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (lines) { if (lines.Count < 4000) lines.Add(text); }
            progress.Report(text);
        }
        process.OutputDataReceived += (_, e) => Report(e.Data);
        process.ErrorDataReceived += (_, e) => Report(e.Data);
        process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(token); process.WaitForExit(); }
        catch (OperationCanceledException) { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } throw; }
        finally { lock (lines) File.WriteAllLines(Path.Combine(destination, "conversion.log"), lines); }
        if (process.ExitCode != 0) throw new InvalidDataException("Conversion failed. See " + Path.Combine(destination, "conversion.log"));
        // Some ForgeTool failures return zero; validate actual output rather than trusting its exit code.
        var metadata = AddonMetadataService.ReadExtracted(destination);
        AddonMetadataService.Validate(metadata, titleId);
        if (!Directory.EnumerateFiles(metadata.Root, "*.songdta_ps4", SearchOption.AllDirectories).Any())
            throw new InvalidDataException("Converter output contains no RB4 song metadata.");
        return metadata.Root;
    }
}
