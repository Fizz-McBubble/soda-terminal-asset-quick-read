using System.Text.Json;
using System.Text.RegularExpressions;

namespace Soda.AssetQuickRead.Setup;
internal sealed record DownloadBudget(TimeSpan Headers, TimeSpan Idle, TimeSpan Attempt, TimeSpan RetryDelay)
{
    internal static readonly DownloadBudget Production = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));
}
internal static class ProtocolDownload
{
    private static readonly ProtocolOrigin Origin;
    internal static string ArchiveUrl => $"https://codeload.github.com/{Origin.Repository}/zip/{Origin.Commit}";
    internal static string ArchiveSha256 => Origin.ArchiveHash;
    internal static long ArchiveSize => Origin.ArchiveSize;
    private static string ArchiveName => Origin.Repository.Split('/')[1] + "-" + Origin.Commit;
    internal static string ArchiveFileName => ArchiveName + ".zip";
    internal static string ArchiveZipPrefix => ArchiveName + "/assets/";

    // Optional offline recovery. Never enumerate Downloads or extract arbitrary files.
    internal static byte[]? ReadLocalArchive(string? directory, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            directory.Length < 3 || !char.IsAsciiLetter(directory[0]) || directory[1] != ':') return null;
        try
        {
            if (new DriveInfo(directory[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable)) return null;
            var path = Path.Combine(directory, ArchiveFileName);
            InstallEngine.NoLinks(path);
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != ArchiveSize) return null;
            var bytes = new byte[checked((int)ArchiveSize)];
            file.ReadExactly(bytes);
            cancellation.ThrowIfCancellationRequested();
            return string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                ArchiveSha256, StringComparison.OrdinalIgnoreCase) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null; // A missing or unusable optional archive never disables online recovery.
        }
    }
    static ProtocolDownload()
    {
        using var source = typeof(ProtocolDownload).Assembly.GetManifestResourceStream("protocol-source.json")
            ?? throw new IOException("protocol_source_rejected");
        Origin = ReadOrigin(source);
    }
    internal sealed record ProtocolOrigin(string Repository, string Commit, string ArchiveHash, long ArchiveSize,
        Dictionary<string, (long Size, string Hash)> Files);
    internal static ProtocolOrigin ReadOrigin(Stream source)
    {
        using var document = JsonDocument.Parse(source);
        var entry = document.RootElement;
        var repository = Regex.Match(entry.GetProperty("repository").GetString() ?? "",
            @"\Ahttps://github\.com/([A-Za-z0-9_-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*)\z");
        var commit = entry.GetProperty("commit").GetString() ?? "";
        var hash = entry.GetProperty("archiveSha256").GetString() ?? "";
        var size = entry.GetProperty("archiveSize").GetInt64();
        if (!repository.Success || !Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z") ||
            !Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z") || size <= 0) throw new IOException("protocol_source_rejected");
        var files = new Dictionary<string, (long Size, string Hash)>(StringComparer.Ordinal);
        foreach (var file in entry.GetProperty("files").EnumerateObject())
        {
            var fileSize = file.Value.GetProperty("size").GetInt64();
            var fileHash = file.Value.GetProperty("sha256").GetString() ?? "";
            if (file.Name is not ("manifest.json" or "datamine.json" or "nap.json") || fileSize <= 0 ||
                !Regex.IsMatch(fileHash, @"\A[0-9a-f]{64}\z") ||
                !files.TryAdd("runtime/assets/" + file.Name, (fileSize, fileHash.ToUpperInvariant())))
                throw new IOException("protocol_source_rejected");
        }
        if (files.Count != 3) throw new IOException("protocol_source_rejected");
        return new(repository.Groups[1].Value, commit, hash.ToUpperInvariant(), size, files);
    }
    internal static CatalogFile PinnedFile(string name)
    {
        var path = "runtime/assets/" + name;
        if (!Origin.Files.TryGetValue(path, out var expected)) throw new IOException("protocol_source_rejected");
        return new CatalogFile(path, expected.Size, expected.Hash, true);
    }
    internal static string Url(CatalogFile pin)
    {
        if (!pin.Download || !Origin.Files.TryGetValue(pin.Path, out var expected) ||
            expected.Hash != pin.Sha256 || expected.Size != pin.Size) throw new IOException("protocol_source_rejected");
        return $"https://raw.githubusercontent.com/{Origin.Repository}/{Origin.Commit}/assets/" + pin.Path.Split('/').Last();
    }
    internal static Stream Open(CatalogFile pin, CancellationToken cancellation) => Open(pin, cancellation, null);
    internal static Stream Open(CatalogFile pin, CancellationToken cancellation, Action<string, string>? status,
        Func<HttpClient>? clientFactory = null, DownloadBudget? testBudget = null, ProtocolFallbackScope? fallbackScope = null)
    {
        var raw = Url(pin);
        if (testBudget is not null && clientFactory is null) throw new ArgumentException("test_budget_requires_fake_client");
        var budget = testBudget ?? DownloadBudget.Production;
        // Once any file has needed the verified archive, reuse it for the
        // other entries instead of starting another round of blocked requests.
        var contents = $"https://api.github.com/repos/{Origin.Repository}/contents/assets/" +
            pin.Path.Split('/').Last() + "?ref=" + Origin.Commit;
        var failure = "protocol_download_failed";
        // Try both official sources before one bounded retry round. Never follow redirects.
        for (var round = 0; round < 2; round++)
        foreach (var source in new[] { (Url: raw, Id: "github_raw"), (Url: contents, Id: "github_contents") })
        {
            cancellation.ThrowIfCancellationRequested();
            if (fallbackScope?.HasVerifiedArchive == true)
                return fallbackScope.OpenEntry(pin, cancellation, status, clientFactory, budget);
            if (round > 0) Task.Delay(budget.RetryDelay, cancellation).GetAwaiter().GetResult();
            status?.Invoke(source.Id, "request_started");
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(budget.Attempt);
            using var client = clientFactory?.Invoke() ?? new HttpClient(new HttpClientHandler
                { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
            client.Timeout = Timeout.InfiniteTimeSpan;
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            request.Headers.UserAgent.ParseAdd("SodaTerminal-AssetQuickRead-Installer/" + InstallEngine.Version);
            if (source.Id == "github_contents") request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
            try
            {
                using var headers = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                // Try the second origin promptly on a cold connection. Keep the
                // full retry and body budgets for slow but progressing transfers.
                headers.CancelAfter(round == 0 && budget.Headers > TimeSpan.FromSeconds(8)
                    ? TimeSpan.FromSeconds(8) : budget.Headers);
                using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).GetAwaiter().GetResult();
                if (response.StatusCode != System.Net.HttpStatusCode.OK) throw new IOException("protocol_download_failed_http_" + (int)response.StatusCode);
                if (response.Content.Headers.ContentLength is long size && size != pin.Size) throw new IOException("protocol_download_size_mismatch");
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                idle.CancelAfter(budget.Idle);
                using var input = response.Content.ReadAsStreamAsync(idle.Token).GetAwaiter().GetResult();
                using var bytes = new MemoryStream(); var buffer = new byte[65536]; int count;
                while (true)
                {
                    // Reset only on a completed read: a healthy slow body has no 20-second total cap.
                    idle.CancelAfter(budget.Idle);
                    count = input.ReadAsync(buffer.AsMemory(), idle.Token).AsTask().GetAwaiter().GetResult();
                    cancellation.ThrowIfCancellationRequested();
                    if (count == 0) break;
                    if (bytes.Length + count > pin.Size) throw new IOException("protocol_download_size_mismatch");
                    bytes.Write(buffer, 0, count);
                }
                if (bytes.Length != pin.Size) throw new IOException("protocol_download_incomplete");
                var content = bytes.ToArray();
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)) != pin.Sha256) throw new IOException("protocol_download_hash_mismatch");
                cancellation.ThrowIfCancellationRequested(); status?.Invoke(source.Id, "verified");
                return new MemoryStream(content, writable: false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { failure = "protocol_download_timeout"; }
            catch (HttpRequestException) { failure = "protocol_download_connection_failed"; }
            catch (IOException error)
            {
                failure = error.Message is "protocol_download_size_mismatch" or "protocol_download_incomplete" or "protocol_download_hash_mismatch" or "protocol_source_rejected"
                    || System.Text.RegularExpressions.Regex.IsMatch(error.Message, "^protocol_download_failed_http_[0-9]{3}$")
                    ? error.Message : "protocol_download_connection_failed";
            }
            cancellation.ThrowIfCancellationRequested(); status?.Invoke(source.Id, failure);
        }

        cancellation.ThrowIfCancellationRequested();
        if (fallbackScope is not null)
        {
            return fallbackScope.OpenEntry(pin, cancellation, status, clientFactory, budget);
        }
        using var localScope = new ProtocolFallbackScope();
        return localScope.OpenEntry(pin, cancellation, status, clientFactory, budget);
    }
}

internal sealed class ProtocolFallbackScope : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile byte[]? _archive;
    internal bool HasVerifiedArchive => _archive is not null;
    private string? _fatalError;
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _archive = null;
        _gate.Dispose();
    }

    internal Stream OpenEntry(
        CatalogFile pin,
        CancellationToken cancellation,
        Action<string, string>? status,
        Func<HttpClient>? clientFactory,
        DownloadBudget budget)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ProtocolDownload.Url(pin);
        status?.Invoke("github_archive", "request_started");
        try
        {
            var archive = GetOrDownloadArchive(cancellation, clientFactory, budget);
            var stream = ExtractAndVerifyEntry(archive, pin, cancellation);
            status?.Invoke("github_archive", "verified");
            return stream;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            status?.Invoke("github_archive", "protocol_download_timeout");
            throw new IOException("protocol_download_timeout");
        }
        catch (HttpRequestException)
        {
            status?.Invoke("github_archive", "protocol_download_connection_failed");
            throw new IOException("protocol_download_connection_failed");
        }
        catch (IOException error)
        {
            var failure = InstallerFeedback.WhitelistedCodes.Contains(error.Message)
                || System.Text.RegularExpressions.Regex.IsMatch(error.Message, "^protocol_download_failed_http_[0-9]{3}$")
                ? error.Message : "protocol_download_connection_failed";
            status?.Invoke("github_archive", failure);
            throw new IOException(failure);
        }
    }

    private byte[] GetOrDownloadArchive(CancellationToken cancellation, Func<HttpClient>? clientFactory, DownloadBudget budget)
    {
        cancellation.ThrowIfCancellationRequested();
        _gate.Wait(cancellation);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_archive is not null) return _archive;
            if (_fatalError is not null) throw new IOException(_fatalError);

            var failure = "protocol_download_failed";
            for (var round = 0; round < 2; round++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (round > 0) Task.Delay(budget.RetryDelay, cancellation).GetAwaiter().GetResult();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                attempt.CancelAfter(budget.Attempt);
                using var client = clientFactory?.Invoke() ?? new HttpClient(new HttpClientHandler
                    { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
                client.Timeout = Timeout.InfiniteTimeSpan;
                using var request = new HttpRequestMessage(HttpMethod.Get, ProtocolDownload.ArchiveUrl);
                request.Headers.UserAgent.ParseAdd("SodaTerminal-AssetQuickRead-Installer/" + InstallEngine.Version);
                try
                {
                    using var headers = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                    headers.CancelAfter(budget.Headers);
                    using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).GetAwaiter().GetResult();
                    if (response.StatusCode != System.Net.HttpStatusCode.OK) throw new IOException("protocol_download_failed_http_" + (int)response.StatusCode);
                    if (response.Content.Headers.ContentLength is long size && size != ProtocolDownload.ArchiveSize) throw new IOException("protocol_download_size_mismatch");
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                    idle.CancelAfter(budget.Idle);
                    using var input = response.Content.ReadAsStreamAsync(idle.Token).GetAwaiter().GetResult();
                    using var bytes = new MemoryStream(); var buffer = new byte[65536]; int count;
                    while (true)
                    {
                        idle.CancelAfter(budget.Idle);
                        count = input.ReadAsync(buffer.AsMemory(), idle.Token).AsTask().GetAwaiter().GetResult();
                        cancellation.ThrowIfCancellationRequested();
                        if (count == 0) break;
                        if (bytes.Length + count > ProtocolDownload.ArchiveSize) throw new IOException("protocol_download_size_mismatch");
                        bytes.Write(buffer, 0, count);
                    }
                    if (bytes.Length != ProtocolDownload.ArchiveSize) throw new IOException("protocol_download_incomplete");
                    var content = bytes.ToArray();
                    if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), ProtocolDownload.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("protocol_download_hash_mismatch");
                    cancellation.ThrowIfCancellationRequested();
                    _archive = content;
                    return _archive;
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { failure = "protocol_download_timeout"; }
                catch (HttpRequestException) { failure = "protocol_download_connection_failed"; }
                catch (IOException error)
                {
                    failure = error.Message is "protocol_download_size_mismatch" or "protocol_download_incomplete" or "protocol_download_hash_mismatch" or "protocol_source_rejected"
                        || System.Text.RegularExpressions.Regex.IsMatch(error.Message, "^protocol_download_failed_http_[0-9]{3}$")
                        ? error.Message : "protocol_download_connection_failed";
                }
            }
            _fatalError = failure;
            cancellation.ThrowIfCancellationRequested();
            throw new IOException(failure);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static MemoryStream ExtractAndVerifyEntry(byte[] archiveBytes, CatalogFile pin, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (archiveBytes.Length != ProtocolDownload.ArchiveSize ||
            !string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archiveBytes)), ProtocolDownload.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("protocol_download_hash_mismatch");

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(archiveBytes, writable: false), System.IO.Compression.ZipArchiveMode.Read, leaveOpen: false);
        return VerifyAndExtractZipEntry(zip, pin, cancellation);
    }

    internal static MemoryStream VerifyAndExtractZipEntry(System.IO.Compression.ZipArchive zip, CatalogFile pin, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var targetEntry = ProtocolDownload.ArchiveZipPrefix + pin.Path.Split('/').Last();
        var matches = zip.Entries.Where(x => string.Equals(x.FullName, targetEntry, StringComparison.Ordinal)).ToList();
        if (matches.Count != 1) throw new IOException("protocol_source_rejected");
        var entry = matches[0];
        int unixMode = entry.ExternalAttributes >> 16;
        if ((unixMode & 0xF000) == 0xA000) throw new IOException("protocol_source_rejected");
        if (entry.Length != pin.Size) throw new IOException("protocol_download_size_mismatch");
        using var stream = entry.Open();
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (output.Length + count > pin.Size) throw new IOException("protocol_download_size_mismatch");
            output.Write(buffer, 0, count);
        }
        if (output.Length != pin.Size) throw new IOException("protocol_download_incomplete");
        var content = output.ToArray();
        if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), pin.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("protocol_download_hash_mismatch");
        cancellation.ThrowIfCancellationRequested();
        return new MemoryStream(content, writable: false);
    }
}
