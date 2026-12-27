using System.Diagnostics;
using System.Text.Json;
namespace Soda.AssetQuickRead.Setup;

// Only finite installer phases, item indexes and classified codes are persisted.
// Exception messages, paths, URLs, account data and environment values never enter this record.
internal sealed class InstallerDiagnostics(string directory, Action<string>? phaseChanged = null)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly object gate = new();
    private readonly List<object> events = new();
    private readonly List<InstallerAttemptReport> inMemoryAttempts = new();
    private string currentPhase = "prepare";
    private string currentOperation = "prepare";
    private InstallerFailureEvidence? failureEvidence;
    internal void SetOperation(string operation)
    { if (InstallerFeedback.FailureOperations.Contains(operation)) lock (gate) currentOperation = operation; }
    internal static void AtOperation(string operation, Action action)
    {
        try { action(); }
        catch (Exception error)
        { if (!error.Data.Contains("SodaOperation")) error.Data["SodaOperation"] = operation; throw; }
    }
    internal static UnauthorizedAccessException ReadOnlyFailure()
    { var error = new UnauthorizedAccessException("uninstaller_access_denied"); error.Data["SodaFailureKind"] = "read_only"; return error; }
    internal void CaptureFailure(Exception error)
    {
        int? native = null;
        string? operation = null, explicitKind = null;
        Exception cause = error;
        for (var depth = 0; depth < 8 && cause is not null; depth++)
        {
            if (cause.Data["SodaOperation"] is string op && InstallerFeedback.FailureOperations.Contains(op)) operation ??= op;
            if (cause.Data["SodaFailureKind"] is string kind && InstallerFeedback.FailureKinds.Contains(kind)) explicitKind ??= kind;
            if (native is null && cause is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode is >= 0 and <= 65535) native = win32.NativeErrorCode;
            if (native is null && ((uint)cause.HResult & 0xffff0000u) == 0x80070000u) native = cause.HResult & 0xffff;
            if (cause.InnerException is null) break;
            cause = cause.InnerException;
        }
        var failureKind = explicitKind ?? (native is 32 or 33 ? "sharing_violation" : native == 5 || cause is UnauthorizedAccessException ? "access_denied"
            : cause is InvalidDataException ? "invalid_data" : cause is FileNotFoundException or DirectoryNotFoundException ? "file_missing"
            : cause is PathTooLongException ? "path_too_long" : cause is OperationCanceledException ? "cancelled" : cause is IOException ? "io_error" : "other");
        lock (gate) failureEvidence = new InstallerFailureEvidence(operation ?? currentOperation, failureKind, native);
    }
    private static readonly Lazy<string?> ExecutableHash = new(() =>
    {
        try { return Environment.ProcessPath is { } path ? InstallEngine.Digest(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    });
    internal static string Code(Exception error)
    {
        if (error is UnauthorizedAccessException) return "installer_access_denied";
        if (error is OperationCanceledException) return "installer_cancelled";
        if (error is System.Net.Http.HttpRequestException) return "protocol_download_connection_failed";
        var value = error.Message;
        if (value.Length <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
            new[] { "protocol_download_", "protocol_source_", "payload_", "catalog_", "installed_", "offline_payload_", "uninstaller_", "protocol_registration_", "uninstall_registration_", "start_menu_", "linked_path_", "another_installer_", "local_service_" }.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal))) return value;
        return "installer_local_operation_failed";
    }
    internal static string Message(string code, InstallerFailureEvidence? failure = null) =>
        failure is { Operation: "repair_switch", NativeErrorCode: 5 } ? NativeUi.Text("系统未允许切换现有版本目录，文件占用也可能导致此错误。", "Windows blocked switching the installed version folder. Files in use can also cause this error.")
        : failure is { Operation: "verify", Kind: "sharing_violation" } ? NativeUi.Text("校验时文件仍被占用。稍后点“重试”，无需重新下载安装包。", "A file is still in use during verification. Retry in a moment using this installer.")
        : code == "another_installer_is_running" ? NativeUi.Text("已有安装正在进行，请稍后重试。", "Setup is already running. Try again in a moment.")
        : code == "installed_repair_files_in_use" ? NativeUi.Text("现有程序文件暂不可切换，请查看详情后重试。", "The installed program files cannot be switched. Review the details and retry.")
        : code == "installed_repair_switch_unavailable" ? NativeUi.Text("现有版本暂不可切换，原因未明，请查看详情。", "Could not switch the installed version. Review the installation details.")
        : code == "installed_repair_restore_conflict" ? NativeUi.Text("修复回滚遇到目录变化，原目录备份已保留。", "The folder changed during rollback. Setup kept the original folder backup.")
        : code == "installed_version_path_conflict" ? NativeUi.Text("安装版本路径冲突，原有文件已保留。", "The version folder conflicts with an existing file. Existing files were kept.")
        : code.StartsWith("protocol_download_") ? NativeUi.Text("所需数据下载或校验失败，请查看安装详情后重试。", "Could not download or verify the required data. Try again.")
        : code == "offline_payload_unavailable" ? NativeUi.Text("本机解压未完成。请检查临时磁盘空间，关闭安装窗口后重新打开原安装包。", "Local extraction did not finish. Check free space on the temporary drive, close setup and reopen the installer.")
        : code.StartsWith("payload_") || code.StartsWith("catalog_") || code.StartsWith("offline_payload_") ? NativeUi.Text("安装包准备或校验失败，请重新下载。", "Setup could not prepare or verify the package. Download it again.")
        : code.Contains("registration") || code.Contains("shortcut_conflict") || code.Contains("uninstaller_file_conflict") ? NativeUi.Text("现有安装入口不匹配，请查看详情；已有版本已保留。", "The registered shortcuts or launch links do not match. Review the details. The existing version was kept.")
        : code == "installer_access_denied" ? NativeUi.Text("安装目录访问被拒绝，已有版本和读取结果保留。", "Access to the installation folder was denied. Existing versions and read results were kept.")
        : NativeUi.Text("安装未完成，请查看安装详情后重试。", "Setup could not finish. Review the installation details and retry.");
    internal static string RecoveryAction(string code) => code switch
    {
        "installed_repair_files_in_use" or "installed_repair_switch_unavailable" => NativeUi.Text("请先在网页完成或取消读取，再退出已确认的资产快读后重试；仍失败可保存工作并重启电脑。不要结束未知进程。", "Finish or cancel the read on the website, exit the verified Asset Quick Read service and retry. If needed, save your work and restart Windows. Leave unrecognized processes running."),
        "installed_repair_restore_conflict" => NativeUi.Text("原目录保存在 versions 下本次 .repair- 开头的目录中。请反馈诊断，保留该目录与本次 .install- 目录，不要删除或手动覆盖。", "The original folder was saved under versions in the .repair- folder for this attempt. Send feedback and keep this folder and the matching .install- folder intact."),
        "protocol_download_connection_failed" or "protocol_download_timeout" => NativeUi.Text(
            "可打开安装反馈页下载资料包，原名放在安装包旁，再点重试。",
            "Open Report issue for the data ZIP. Keep its original name beside the installer and retry."),
        "installed_version_path_conflict" => NativeUi.Text("版本目录的位置已有文件，安装器不会覆盖它。请反馈诊断，不要删除该文件或整个安装目录。", "A file already occupies the version folder path. Setup kept it. Send feedback and leave the file and installation folder intact."),
        _ => "",
    };
    internal static string UninstallMessage(string code) => code switch
    {
        "uninstaller_service_stop_failed" => NativeUi.Text("连接服务状态已变化，卸载已中止。", "The connection service changed. Uninstallation stopped."),
        "uninstaller_files_in_use" => NativeUi.Text("仍有程序文件被占用，卸载未完成。", "Program files are still in use. Uninstallation could not finish."),
        "installer_access_denied" => NativeUi.Text("程序文件被拒绝删除，卸载未完成。", "Windows denied removal of program files. Uninstallation could not finish."),
        "installer_cancelled" => NativeUi.Text("卸载已取消，已有文件和结果保留。", "Uninstallation was cancelled. Existing files and results were kept."),
        _ => NativeUi.Text("卸载未完成，已有文件和结果保留。", "Uninstallation could not finish. Existing files and results were kept."),
    };
    internal static string UninstallRecovery(string code) => code switch
    {
        "uninstaller_service_stop_failed" => NativeUi.Text("请先完成或取消读取，再重试卸载；仍失败请反馈诊断。工具不会结束未知进程。", "Finish or cancel the read and retry the uninstall. Send feedback if the issue continues. Unrecognized processes are left running."),
        "uninstaller_files_in_use" => NativeUi.Text("请先完成或取消读取，再重试卸载。仍失败请反馈诊断，不要删除版本目录或结束未知进程。", "Finish or cancel the read and retry the uninstall. Send feedback if the issue continues. Keep the version folder intact and leave unrecognized processes running."),
        "installer_access_denied" => NativeUi.Text("已有文件与读取结果保留；共享驱动不会被停止或删除。请反馈诊断，不要删除版本目录或手动修改权限。", "Existing files, read results and the shared driver were kept. Send feedback. Leave the version folder and its permissions intact."),
        _ => NativeUi.Text("请重试卸载；仍失败请反馈诊断。读取结果与账户数据保留。", "Retry the uninstall and send feedback if the issue continues. Read results and account data were kept."),
    };
    internal void Identity(string stage, bool registrationExists, string previousVersion, bool ownedShape, bool sameVersion, bool upgrading, bool stubExists, string knownPin, bool expectedMatch, bool registrySnapshotChanged, bool stubSnapshotChanged)
    {
        lock (gate)
        {
            if (events.Count < 80) events.Add(new { phase = "registration_identity", stage, registrationExists, previousVersion, ownedShape, sameVersion, upgrading, stubExists, knownPin, expectedMatch, registrySnapshotChanged, stubSnapshotChanged, elapsedMs = clock.ElapsedMilliseconds });
            Persist();
        }
    }
    private void Persist()
    {
        try
        {
            InstallEngine.NoLinks(directory); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "latest.json"); InstallEngine.NoLinks(path);
            File.WriteAllText(path, JsonSerializer.Serialize(new { schema = "soda-asset-installer-diagnostic/v1", version = InstallEngine.Version, processId = Environment.ProcessId, executableSha256 = ExecutableHash.Value, writtenUtc = DateTime.UtcNow, events }));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    internal void Record(string phase, string code = "started", int? item = null, string? source = null)
    {
        if (phase is not ("prepare" or "payload_verify" or "copy" or "protocol" or "verify" or "register" or "service_start" or "uninstall" or "complete" or "failed" or "cancelled")) return;
        if (source is not (null or "github_raw" or "github_contents" or "verified_local" or "github_archive")) return;
        code = code == "started" || code == "request_started" || code == "verified" || code == "completed" || InstallerFeedback.WhitelistedCodes.Contains(code)
            ? code : Code(new IOException(code));
        phaseChanged?.Invoke(phase);
        lock (gate)
        {
            if (phase is not ("failed" or "cancelled" or "complete")) { currentPhase = phase; currentOperation = phase; failureEvidence = null; }
            if (phase == "protocol" && item is >= 0 and <= 2 && source is "github_raw" or "github_contents" or "verified_local" or "github_archive" && InstallerFeedback.WhitelistedAttemptCodes.Contains(code))
            {
                if (inMemoryAttempts.Count == 16) inMemoryAttempts.RemoveAt(0);
                inMemoryAttempts.Add(new InstallerAttemptReport(item.Value, source, code, Math.Clamp(clock.ElapsedMilliseconds, 0, 3600000)));
            }
            if (events.Count < 80) events.Add(new { phase, code, item, source, elapsedMs = clock.ElapsedMilliseconds });
            Persist();
        }
    }
    internal InstallerFeedbackReport BuildSafeReport(string finalCode)
    {
        lock (gate)
        {
            return InstallerFeedback.CreateSafeReport(
                currentPhase,
                finalCode,
                clock.ElapsedMilliseconds,
                inMemoryAttempts, failureEvidence
            );
        }
    }
}
