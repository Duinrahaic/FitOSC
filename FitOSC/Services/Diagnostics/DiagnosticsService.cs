using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using FitOSC.Services.Configuration;

namespace FitOSC.Services.Diagnostics;

/// <summary>A sent bundle: the code the user gives the developer, and when the server deletes the bundle.</summary>
public sealed record DiagnosticsReceipt(string Code, DateTimeOffset ExpiresAt);

public enum DiagnosticsFailure
{
    /// <summary>Too many bundles were sent from this network in the last minute.</summary>
    RateLimited,
    /// <summary>The server or the network could not be reached, or the server rejected the bundle.</summary>
    Failed
}

public sealed class DiagnosticsException(DiagnosticsFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public DiagnosticsFailure Failure { get; } = failure;
}

/// <summary>
/// Zips FitOSC's latest log, settings, walk history and system details with personal details removed, and sends the zip to
/// the developer's diagnostics endpoint, which returns a short code and deletes the bundle after 48 hours.
/// </summary>
public sealed class DiagnosticsService(ILogger<DiagnosticsService> logger, ConfigurationService configService, UpdateService updateService)
{
    /// <summary>Overrides the endpoint's base URL, such as http://127.0.0.1:8787 for a local DuinAPI.</summary>
    public const string BaseUrlVariable = "FITOSC_DIAGNOSTICS_URL";

    private const string DefaultBaseUrl = "https://api.duinrahaic.app";

    /// <summary>The endpoint's upload limit, 10 MiB.</summary>
    private const int MaxBundleBytes = 10 * 1024 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The last bundle sent since FitOSC started, so its code stays on screen after Settings is closed.</summary>
    public DiagnosticsReceipt? LastReceipt { get; private set; }

    private static string DataFolder => Path.GetDirectoryName(ConfigurationService.ConfigFilePath)!;

    public async Task<DiagnosticsReceipt> SendAsync(CancellationToken cancellationToken = default)
    {
        var bundle = await Task.Run(CreateBundle, cancellationToken);
        var endpoint = new Uri(new Uri(BaseUrl), "api/diagnostics");

        using var content = new ByteArrayContent(bundle);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");

        HttpResponseMessage response;
        try
        {
            response = await Http.PostAsync(endpoint, content, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the diagnostics endpoint {Endpoint}", endpoint);
            throw new DiagnosticsException(DiagnosticsFailure.Failed, "The diagnostics endpoint could not be reached.", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new DiagnosticsException(DiagnosticsFailure.RateLimited, "Too many diagnostics bundles were sent in the last minute.");

            if (response.StatusCode != HttpStatusCode.Created)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                logger.LogWarning("The diagnostics endpoint rejected a {Size} byte bundle with {Status}: {Body}",
                    bundle.Length, (int)response.StatusCode, body);
                throw new DiagnosticsException(DiagnosticsFailure.Failed, $"The diagnostics endpoint returned {(int)response.StatusCode}.");
            }

            var receipt = await response.Content.ReadFromJsonAsync<UploadResponse>(cancellationToken);
            if (receipt is not { Code.Length: > 0 })
                throw new DiagnosticsException(DiagnosticsFailure.Failed, "The diagnostics endpoint returned no code.");

            logger.LogInformation("Sent a {Size} byte diagnostics bundle as {Code}, kept until {ExpiresAt:u}",
                bundle.Length, receipt.Code, receipt.ExpiresAt);
            LastReceipt = new DiagnosticsReceipt(receipt.Code, receipt.ExpiresAt);
            return LastReceipt;
        }
    }

    private static string BaseUrl =>
        Environment.GetEnvironmentVariable(BaseUrlVariable) is { Length: > 0 } url ? url.TrimEnd('/') + "/" : DefaultBaseUrl + "/";

    /// <summary>
    /// Builds the zip with the newest log. Its latest lines matter most, so when the bundle is over the upload limit
    /// the log's older half is cut until it fits.
    /// </summary>
    private byte[] CreateBundle()
    {
        var config = configService.GetConfiguration();
        var scrubber = new DiagnosticsScrubber(
            secrets: [config.Pulsoid.ApiKey, config.Treadmill.Connection.EncryptionKey],
            hosts: [config.Treadmill.Connection.Host, config.Osc.IpAddress]);

        var files = new List<(string Name, string Text)> { ("system.txt", SystemReport()) };

        var configPath = ConfigurationService.ConfigFilePath;
        if (File.Exists(configPath))
            files.Add(("config.json", scrubber.ScrubSettings(ReadShared(configPath))));

        var historyPath = Path.Combine(DataFolder, "history.json");
        if (File.Exists(historyPath))
            files.Add(("history.json", scrubber.ScrubText(ReadShared(historyPath))));

        // The log being written today is read while Serilog still holds it open.
        var logFolder = Path.Combine(DataFolder, "logs");
        var logPath = Directory.Exists(logFolder)
            ? Directory.GetFiles(logFolder, "fitosc-*.log").MaxBy(Path.GetFileName, StringComparer.Ordinal)
            : null;
        if (logPath is null)
            return Zip(files);

        var logName = $"logs/{Path.GetFileName(logPath)}";
        var log = scrubber.ScrubText(ReadShared(logPath));
        while (true)
        {
            var zip = Zip([.. files, (logName, log)]);
            if (zip.Length <= MaxBundleBytes)
                return zip;
            if (log.Length == 0)
                throw new DiagnosticsException(DiagnosticsFailure.Failed, $"The diagnostics bundle is {zip.Length} bytes even without the log.");
            logger.LogInformation("Cutting the older half of {Log} to fit the diagnostics upload limit", logName);
            log = log[((log.Length + 1) / 2)..];
        }
    }

    private string SystemReport()
    {
        var config = configService.GetConfiguration();
        return new StringBuilder()
            .AppendLine($"FitOSC {updateService.CurrentVersion} ({updateService.InstalledChannel} channel)")
            .AppendLine($"OS {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}")
            .AppendLine($"Runtime {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture}")
            .AppendLine($"Treadmill driver {config.Treadmill.TreadmillType}, connection {config.Treadmill.Connection.Type}")
            .AppendLine($"VR {(App.DisableVR ? "off (--no-vr)" : "on")}")
            .AppendLine($"Created {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}")
            .ToString();
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static byte[] Zip(IEnumerable<(string Name, string Text)> files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                entry.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    private sealed record UploadResponse(string Code, DateTimeOffset ExpiresAt);
}
