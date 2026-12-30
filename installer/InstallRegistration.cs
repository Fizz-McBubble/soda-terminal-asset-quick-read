using Microsoft.Win32;
namespace Soda.AssetQuickRead.Setup;

internal sealed record UninstallRecord(string Root, string Command, string Version, bool OwnedShape = true);
internal interface IUninstallStore
{
    UninstallRecord? Read();
    void Write(UninstallRecord value);
    bool Remove(UninstallRecord value);
}
internal sealed class RegistryUninstallStore : IUninstallStore
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SodaTerminalAssetQuickRead";
    internal const string DisplayName = "Soda Terminal · 资产快读";
    public UninstallRecord? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        if (key is null) return null;
        var owned = key.GetSubKeyNames().Length == 0 && key.GetValueNames().Order().SequenceEqual(
            new[] { "DisplayIcon", "DisplayName", "DisplayVersion", "InstallLocation", "NoModify", "NoRepair", "Publisher", "UninstallString" }.Order());
        owned &= key.GetValue("DisplayName") as string == DisplayName && key.GetValue("Publisher") as string == "Soda Terminal";
        var root = key.GetValue("InstallLocation") as string ?? "";
        var command = key.GetValue("UninstallString") as string ?? "";
        owned &= key.GetValue("NoModify") is int modify && modify == 1 && key.GetValue("NoRepair") is int repair && repair == 0;
        owned &= key.GetValue("DisplayIcon") as string == Path.Combine(root, "uninstall.exe");
        return new(root, command, key.GetValue("DisplayVersion") as string ?? "", owned);
    }
    public void Write(UninstallRecord value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue("DisplayName", DisplayName); key.SetValue("DisplayVersion", value.Version);
        key.SetValue("Publisher", "Soda Terminal"); key.SetValue("InstallLocation", value.Root);
        key.SetValue("UninstallString", value.Command); key.SetValue("DisplayIcon", Path.Combine(value.Root, "uninstall.exe"));
        key.SetValue("NoModify", 1); key.SetValue("NoRepair", 0);
    }
    public bool Remove(UninstallRecord value)
    { if (Read() != value) return false; Registry.CurrentUser.DeleteSubKeyTree(Key, false); return true; }
}

internal sealed class InstallRegistration : IRegistration
{
    private readonly string root;
    private readonly UserRegistration protocol;
    private readonly IUninstallStore store;
    private readonly Func<Stream> stub;
    private UninstallRecord? previous, applied;
    private InstallerDiagnostics? diagnostics;
    private UninstallRecord? preflightRecord;
    private string? preflightHash;
    private bool preflightDone;
    private bool fileCreated;
    private byte[]? replacedStub;
    private string? stubHash;
    internal static UninstallRecord Record(string root) => new(root, "\"" + Path.Combine(root, "uninstall.exe") + "\" --uninstall", InstallEngine.Version);
    public string? PreviousRegisteredVersion => previous is { OwnedShape: true } ? previous.Version : null;
    internal InstallRegistration(string root, InstallerDiagnostics? diagnostics = null) : this(root, new UserRegistration(), new RegistryUninstallStore(),
        OpenUninstaller) { this.diagnostics = diagnostics; }
    internal static Stream OpenUninstaller()
    {
        var assembly = typeof(InstallRegistration).Assembly;
        var embedded = assembly.GetManifestResourceStream("uninstaller.exe");
        if (embedded is not null) return embedded;
        using var metadata = assembly.GetManifestResourceStream("uninstall-payload.json") ?? throw new IOException("uninstaller_missing");
        using var identity = System.Text.Json.JsonDocument.Parse(metadata);
        var payload = Path.Combine(AppContext.BaseDirectory, "payload"); InstallEngine.NoLinks(payload);
        PayloadWait.UntilReady(payload, CancellationToken.None).GetAwaiter().GetResult();
        var path = Path.Combine(AppContext.BaseDirectory, "payload", "uninstaller.exe"); InstallEngine.NoLinks(path);
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
            if (input.Length != identity.RootElement.GetProperty("size").GetInt64() ||
                hash != identity.RootElement.GetProperty("sha256").GetString()) throw new IOException("uninstaller_payload_identity_mismatch");
            input.Position = 0; return input;
        }
        catch { input.Dispose(); throw; }
    }
    internal InstallRegistration(string root, UserRegistration protocol, IUninstallStore store, Func<Stream> stub, InstallerDiagnostics? diagnostics = null)
    { this.diagnostics = diagnostics; this.root = Path.GetFullPath(root); this.protocol = protocol; this.store = store; this.stub = stub; }
    internal static IReadOnlyList<string> PublishedVersions { get; } = ["1.0.0", "1.0.1", "1.0.2", "1.0.3", "1.0.4", "1.0.5", "1.0.6", "1.0.7", "1.0.8", "1.0.9", "1.0.10", "1.1.0", "1.1.1", "1.1.2", "1.1.3", "1.1.4", "1.1.5", "1.1.6", "1.1.7", "1.1.8", "1.1.9", "1.2.0", "1.2.1", "1.2.2", "1.2.3", "1.2.4", "1.2.5", "1.2.6", "1.2.7", "1.2.8", "1.2.9", "1.3.0", "1.3.1", "1.3.2"];
    internal static string? OldPin(string? version) => version switch
    {
        "1.0.1" => "B217E640A656FB5B5B6BAF4167DE0BAD2364164847C347F5FF4FEA86C0FECC5B",
        "1.0.2" => "20A3C4D98F79FBC3604ECC8759D914D5968C8B0F5222BCF4E334B328162F371C",
        "1.0.3" => "BC78BF0274F4A9CB7B99F2A6D4E672F96F1C8D71179DA73E05E3157B9002587A",
        "1.0.4" => "AA22B2FD4F585BF622DD080F6A00B817F49C2BFDFDA8D0D50CACE21C51E5871A",
        "1.0.5" => "B611351FBDB5029DCABEC33006E2EDB86A77E3A338E4F026D4F8618B021E40E2",
        // Locally delivered 1.0.6 must also upgrade without a manual uninstall.
        "1.0.6" => "3DE0F301D4AC4E3784494823AA1B35CBC31A5BC9D7E4F90BF2C1106E7D03B1CF",
        "1.0.7" => "EFD73C697FECE39CD1BCF6224E3B19E42D18BD2CC6AFC84298BDB0D5A3FFA08A",
        "1.0.8" => "33B93EFAED51BCAB9112D2546F196DFFFD94D3CF56E62B07726A56F644E74EA7",
        "1.0.9" => "0B260AC2EBD14302D23596AD40A92C011F96697C3DD262C09FB358F3817E813D",
        "1.0.10" => "8DE6B0DECE0F63D7D3F3275971B10AC0525974F009EE3F5A4F0EF9F98F9E3995",
        "1.1.0" => "61BCAFF351961B86F19AAB28DF2554940C831FC132440763B0498FF32D4AF8ED",
        "1.1.1" => "7FF00C0CBA547EB65E48448B67F7DC360B783850CBE5D86FC3726BD3D50D8F81",
        "1.1.2" => "0E01787DB6686C439DE11FBB2E833061AA49EB73DE89FF9CCB93FC2FE8040F3D",
        "1.1.3" => "7A2E02F304B3E08A9A6EBD28213F43C1848A1B9A96B6A4789A5F5FAD9F7E5AA4",
        "1.1.4" => "A27D5E7E9EA0611D8245194033E66FC1C280F44526F2252A6EA7C6CAFA6620B6",
        "1.1.5" => "D55D5ACCEA2AD6A324DFBBEBAB7BBF627ABD7C867BA2B4CB37FD65A5C13A842D",
        "1.1.6" => "4CE5539DDF6B827A9AADCF953F1281CDCCABF9EA56AAAB80AC83508F9B15F9AD",
        "1.1.7" => "3E3069DDBE73A0E4F57856B056FEA0C05955D4683D8474EB84BACE8B1CAAE575",
        "1.1.8" => "683F0A4353AB379555CF732E8D76F074A9174898782F51CD5C2CFAE457D7C6CF",
        "1.1.9" => "EAFF3F8D54B22BB4D202B61390B65978EB7772FC46FB289A38D2109A3857E2DC",
        "1.2.0" => "FDD74BD14ED068BE1E0B4CECAC79F10A1A77309DAB5F92B671BCBAEAF2B2B302",
        "1.2.1" => "2FF3E954A54D62043CE2947B7CBFC4F5168FEF496B298C2E65BE040B684FC214",
        "1.2.2" => "DAA695A970F496C4036F440D4D0B528D5E5EE44594D17FF319E0A44AB897BF50",
        "1.2.3" => "D0F81A6CE993AF47F66A0731F3E7394ED32D59F3302D8E3BB965962B20FFA770",
        "1.2.5" => "B3444A20CE220DE759B88333F8EF63AAC944BB205F7FE85D5666D03601B0BFB9",
        "1.2.9" => "82FA728BACF65EF6C68424906AE645D73854920CCE23DC6EB3229C6D2AD47CBD",
        "1.3.1" => "C157C09B692E15658D98BC5437D29741B34700DD0922D4E588A26E1A18E2BD9E",
        "1.3.2" => "70C4BC91C0A084FCF97BDBB5FE70DDEE557DD33B718EA110BB443498DDE30F43",
        "1.3.0" => "AC0EB52A4017F1A042ABF5F838F7E921531173C0DFF8DD60EAA94DE60C3929C0",
        "1.2.8" => "CAD8985A46ED797495B834E2F8DBDEB66030783DA29135160473EDD56B60C718",
        "1.2.7" => "6B03EB39852F27346A4F159051F6DBEA4F0C0874065F8EAB8C35D9366447C7D2",
        "1.2.6" => "CD625BA9553B341BD8F43604AAD7CEB31B0D437386DBCF533ACB3CCE8BB002C9",
        "1.2.4" => "C814800D091934B9D5494C8E7D602EDE4D206BCB3F0D919742630B5C79DF7C48",
        _ => null
    };
    private string? RecoverableVersion(UninstallRecord? record, string? hash) => record is null && hash is not null
        ? PublishedVersions.FirstOrDefault(version => hash == OldPin(version) && protocol.RecoverableInstalledVersion(root, version))
        : null;
    private bool Stale106Registration(UninstallRecord? record, string? hash) =>
        record is { OwnedShape: true, Version: "1.0.6" } && record == Record(root) with { Version = "1.0.6" } &&
        hash == OldPin("1.0.7") && protocol.TrustedPublished106Payload(root);
    private bool Stale110Registration(UninstallRecord? record, string? hash) =>
        record is { OwnedShape: true, Version: "1.0.6" } && record == Record(root) with { Version = "1.0.6" } &&
        hash == OldPin("1.1.0") && protocol.TrustedStale110Payload(root);
    private (UninstallRecord? Record, string? Hash) Inspect(string stage, string incomingHash)
    {
        var record = store.Read(); var expected = Record(root);
        var path = InstallEngine.Safe(root, "uninstall.exe");
        var hash = File.Exists(path) ? InstallEngine.Digest(path) : null;
        var upgrading = record is { OwnedShape: true } && OldPin(record.Version) is not null && record == expected with { Version = record.Version };
        var recovering = RecoverableVersion(record, hash);
        var stale106 = Stale106Registration(record, hash);
        var stale110 = Stale110Registration(record, hash);
        protocol.TrustStale110ForTransaction(stale110);
        var knownPin = hash is null ? "absent" : hash == incomingHash ? "current" : PublishedVersions.FirstOrDefault(v => hash == OldPin(v)) ?? "unknown";
        diagnostics?.Identity(stage, record is not null, record?.Version is not null && PublishedVersions.Contains(record.Version) ? record.Version : record?.Version == InstallEngine.Version ? "current" : record is null ? "absent" : "unknown",
            record?.OwnedShape == true, record == expected, upgrading || recovering is not null || stale106 || stale110, hash is not null, knownPin, hash == incomingHash || upgrading && hash == OldPin(record?.Version) || recovering is not null || stale106 || stale110,
            preflightDone && record != preflightRecord, preflightDone && hash != preflightHash);
        if (record is not null && record != expected && !upgrading) throw new IOException("uninstall_registration_conflict");
        if (hash is not null && hash != incomingHash && recovering is null && !stale106 && !stale110 && (!upgrading || hash != OldPin(record?.Version))) throw new IOException("uninstaller_file_conflict");
        return (record, hash);
    }
    public void Preflight(string executable)
    {
        using var source = stub();
        var incomingHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source));
        try
        {
            preflightRecord = store.Read();
            var path = InstallEngine.Safe(root, "uninstall.exe");
            preflightHash = File.Exists(path) ? InstallEngine.Digest(path) : null; preflightDone = true;
            Inspect("before_copy", incomingHash);
            protocol.Preflight(executable);
        }
        catch { InspectFailure("preflight_failed", incomingHash); throw; }
    }
    private void InspectFailure(string stage, string incomingHash)
    { try { Inspect(stage, incomingHash); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    public void Apply(string executable)
    {
        try { ApplyStrict(executable); }
        catch { if (stubHash is not null) InspectFailure("apply_failed", stubHash); throw; }
    }
    private void ApplyStrict(string executable)
    {
        var path = InstallEngine.Safe(root, "uninstall.exe");
        using var source = stub(); using var bytes = new MemoryStream(); source.CopyTo(bytes);
        stubHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.ToArray()));
        Inspect("before_apply", stubHash);
        previous = store.Read();
        applied = Record(root);
        var upgrading = previous is { OwnedShape: true } && OldPin(previous.Version) is not null && previous == applied with { Version = previous.Version };
        if (previous is not null && previous != applied && !upgrading) throw new IOException("uninstall_registration_conflict");
        if (preflightDone && store.Read() != preflightRecord) throw new IOException("uninstall_registration_changed");
        if (preflightDone && (File.Exists(path) ? InstallEngine.Digest(path) : null) != preflightHash) throw new IOException("uninstaller_file_changed");
        if (File.Exists(path) && InstallEngine.Digest(path) != stubHash)
        {
            // Missing registry metadata is repairable only when the pinned stub,
            // five published launch-runtime identities agree, and the protocol
            // is either owned by that version or absent.
            var oldHash = InstallEngine.Digest(path);
            var recovering = RecoverableVersion(previous, oldHash);
            var oldStubHash = OldPin(previous?.Version ?? recovering);
            if (((!upgrading && recovering is null) || oldHash != oldStubHash) && !Stale106Registration(previous, oldHash) && !Stale110Registration(previous, oldHash))
                throw new IOException("uninstaller_file_conflict");
            replacedStub = File.ReadAllBytes(path);
        }
        protocol.Apply(executable);
        if (!File.Exists(path))
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            fileCreated = true; bytes.Position = 0; bytes.CopyTo(output);
        }
        else if (replacedStub is not null)
        {
            if (InstallEngine.Digest(path) != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(replacedStub)))
                throw new IOException("uninstaller_file_changed");
            ReplaceStub(path, bytes.ToArray());
        }
        if (store.Read() != previous) throw new IOException("uninstall_registration_changed");
        store.Write(applied);
        if (store.Read() != applied) throw new IOException("uninstall_registration_verify_failed");
        protocol.VerifyApplied(executable);
        if (!File.Exists(path) || InstallEngine.Digest(path) != stubHash) throw new IOException("uninstaller_file_verify_failed");
        diagnostics?.Record("register", "verified");
    }
    public void Rollback()
    {
        if (applied is not null && store.Read() == applied)
        { if (previous is null) store.Remove(applied); else store.Write(previous); }
        var path = InstallEngine.Safe(root, "uninstall.exe");
        if (fileCreated && File.Exists(path) && InstallEngine.Digest(path) == stubHash) File.Delete(path);
        if (replacedStub is not null && File.Exists(path) && InstallEngine.Digest(path) == stubHash) ReplaceStub(path, replacedStub);
        replacedStub = null;
        protocol.Rollback(); fileCreated = false;
    }
    private static void ReplaceStub(string path, byte[] bytes)
    {
        var temporary = path + ".upgrade-" + Guid.NewGuid().ToString("N");
        InstallEngine.NoLinks(temporary);
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
            InstallEngine.NoLinks(path);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) { InstallEngine.NoLinks(temporary); File.Delete(temporary); } }
    }
}

// Once NSIS has signalled failure it only waits for this window to close.
internal sealed class PayloadExtractionFailed() : IOException("offline_payload_unavailable");

// NSIS extracts the uninstaller first, then the archive. Either can show
// progress, but only a final ready marker permits verification.
internal sealed class PayloadWait
{
    private long largestArchive, largestStub;
    private TimeSpan lastProgress;
    internal bool Expired(TimeSpan elapsed, long bytes, long stubBytes = 0)
    {
        if (bytes > largestArchive || stubBytes > largestStub)
        {
            largestArchive = Math.Max(largestArchive, bytes);
            largestStub = Math.Max(largestStub, stubBytes);
            lastProgress = elapsed;
        }
        return elapsed >= TimeSpan.FromMinutes(10) || elapsed - lastProgress >= TimeSpan.FromMinutes(2);
    }

    internal static async Task UntilReady(string directory, CancellationToken token, Action? stillWorking = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var wait = new PayloadWait();
        var file = new FileInfo(Path.Combine(directory, "asset-quick-read.zip"));
        var stub = new FileInfo(Path.Combine(directory, "uninstaller.exe"));
        var ready = Path.Combine(directory, "ready");
        var failed = Path.Combine(directory, "failed");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(failed)) throw new PayloadExtractionFailed();
            if (File.Exists(ready)) return;
            file.Refresh();
            stub.Refresh();
            if (wait.Expired(clock.Elapsed, file.Exists ? file.Length : 0, stub.Exists ? stub.Length : 0))
            {
                if (File.Exists(failed)) throw new PayloadExtractionFailed();
                if (File.Exists(ready)) return;
                throw new IOException("offline_payload_unavailable");
            }
            if (clock.Elapsed >= TimeSpan.FromSeconds(8) && stillWorking is not null)
            {
                stillWorking();
                stillWorking = null;
            }
            await Task.Delay(200, token).ConfigureAwait(false);
        }
    }
}
