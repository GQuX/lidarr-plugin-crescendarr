// M20 (issue #51): unattended operation inside ONE plugin on an unmodified stock Lidarr.
//
// Configuration: a stock "Connect" (notification) provider. Lidarr renders its [FieldDefinition] settings in the normal
// Settings > Connect UI and persists them in its own Notifications table; no UI injection or fork is needed.
// Trigger: stock schedules RefreshMonitoredDownloads every minute and publishes CommandExecutedEvent when it finishes.
// The plugin's handler only PUSHES a queued CrescendarrCycle command (never writes); ApplicationStartedEvent pushes one
// too, so recovery runs first after every restart. The cycle itself is one RequiresDiskAccess command.
// Review: a stock health check (System > Status, /api/v1/health) lists operations that need an operator.
// Download handling: a plugin-local durable registry (crescendarr/downloads) records what Crescendarr did with each
// completed download. It never calls the client's RemoveItem, never deletes sources and never claims stock settlement.
using System.Text;
using Crescendarr.Core.Domain;
using NzbDrone.Core.Music;
using System.Text.Json;
using Crescendarr.Core.Registry;
using FluentValidation;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.HealthCheck;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Localization;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.ThingiProvider;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum CrescendarrMode
    {
        /// <summary>Nothing runs automatically.</summary>
        Disabled = 0,

        /// <summary>Default: observe and plan only; no automatic writes (not even recovery). Imports need an explicit approval.</summary>
        AuditOnly = 1,

#if !ADDONLY_BUILD
        /// <summary>Recovery first, then import ONLY fresh Ready plans; everything else goes to review.</summary>
        GuardedAuto = 2,
#endif
    }

    public enum CrescendarrRetention
    {
        /// <summary>Keep every journal, backup and registry entry (the only tested policy).</summary>
        KeepEverything = 0,
    }

    public enum CrescendarrQualityPolicy
    {
        /// <summary>Upgrade only when the artist's stock quality profile says the incoming file is strictly preferred.</summary>
        ArtistProfileStrictUpgrade = 0,
    }

    public sealed class CrescendarrSettingsValidator : AbstractValidator<CrescendarrSettings>
    {
        public CrescendarrSettingsValidator()
        {
#if ADDONLY_BUILD
            RuleFor(c => c.Mode).InclusiveBetween(0, 1);
#else
            RuleFor(c => c.Mode).InclusiveBetween(0, 2);
#endif
            RuleFor(c => c.ApproveCode).Matches("^([0-9A-Fa-f]{6})?$").WithMessage("Enter the 6-character code shown in the Crescendarr health message, or leave empty.");
            RuleFor(c => c.CycleMinutes).InclusiveBetween(1, 1440);
            RuleFor(c => c.MaxImportsPerCycle).InclusiveBetween(1, 10);
            RuleFor(c => c.Retention).Equal(0).WithMessage("Only 'Keep everything' is implemented and tested.");
            RuleFor(c => c.QualityPolicy).Equal(0);
        }
    }

    public sealed class CrescendarrSettings : IProviderConfig
    {
        private static readonly CrescendarrSettingsValidator Validator = new CrescendarrSettingsValidator();

        public CrescendarrSettings()
        {
#if ADDONLY_BUILD
            Mode = (int)CrescendarrMode.Disabled;   // release default: nothing runs until the operator opts in
            ObservedClients = Array.Empty<int>();
            AllowedDownloadFolders = string.Empty;
            LibraryRoot = string.Empty;
            DataRoot = string.Empty;
#else
            Mode = (int)CrescendarrMode.AuditOnly;
#endif
            CycleMinutes = 5;
            MaxImportsPerCycle = 1;
        }

        [FieldDefinition(0, Label = "Mode", Type = FieldType.Select, SelectOptions = typeof(CrescendarrMode),
            HelpText = "Audit only (default) plans without writing. Guarded auto recovers interrupted operations first, then imports only fresh Ready plans.")]
        public int Mode { get; set; }

        [FieldDefinition(1, Label = "Cycle interval (minutes)", Type = FieldType.Number, HelpText = "Minimum time between automatic cycles (1-1440).")]
        public int CycleMinutes { get; set; }

        [FieldDefinition(2, Label = "Max imports per cycle", Type = FieldType.Number, HelpText = "Upper bound on new operations started by one cycle (1-10).")]
        public int MaxImportsPerCycle { get; set; }

        [FieldDefinition(3, Label = "Quality policy", Type = FieldType.Select, SelectOptions = typeof(CrescendarrQualityPolicy),
            HelpText = "Per-track upgrades follow the artist's stock quality profile; equal or lower quality is never imported.")]
        public int QualityPolicy { get; set; }

        [FieldDefinition(4, Label = "Retention", Type = FieldType.Select, SelectOptions = typeof(CrescendarrRetention),
            HelpText = "Journals, lyric backups and the download registry are kept. No automatic cleanup exists yet.")]
        public int Retention { get; set; }

        [FieldDefinition(5, Label = "Approve Add-only (code)", Type = FieldType.Textbox,
            HelpText = "Type the 6-character code from the Crescendarr health message to approve exactly that proposal: only its missing tracks are added. Each code works once; a changed library or download invalidates it.")]
        public string ApproveCode { get; set; } = string.Empty;

#if ADDONLY_BUILD
        [FieldDefinition(6, Label = "Enable guarded Add-only", Type = FieldType.Checkbox,
            HelpText = "Explicit opt-in. Crescendarr then proposes adding MISSING tracks only; nothing happens until you type an approval code. It never replaces, recycles or settles. Read the release notes first.")]
        public bool EnableAddOnly { get; set; }

        [FieldDefinition(7, Label = "Library root", Type = FieldType.Textbox, HelpText = "Exactly one of Lidarr's root folders (absolute path).")]
        public string LibraryRoot { get; set; }

        [FieldDefinition(10, Label = "Crescendarr data root", Type = FieldType.Textbox,
            HelpText = "An absolute folder that CONTAINS the library root folder (for example /data when the library is /data/music). Crescendarr keeps its journal and staging in <data root>/crescendarr, never inside a Lidarr root folder.")]
        public string DataRoot { get; set; }

        [FieldDefinition(8, Label = "Download clients", Type = FieldType.Select, SelectOptionsProviderAction = "downloadClients",
            HelpText = "Only completed downloads of the clients selected here are considered. Nothing is ever removed from a client.")]
        public IEnumerable<int> ObservedClients { get; set; }

        [FieldDefinition(9, Label = "Allowed download folders", Type = FieldType.Textbox,
            HelpText = "Absolute folder(s), separated by ';', where those clients' completed downloads appear to Lidarr. Anything else is refused.")]
        public string AllowedDownloadFolders { get; set; }
#endif

        public static List<string> ParseFolders(string value) => (value ?? string.Empty)
            .Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        public NzbDroneValidationResult Validate() => new NzbDroneValidationResult(Validator.Validate(this));
    }

    /// <summary>The configuration surface: Settings > Connect > Crescendarr. It never writes music and sends nothing anywhere.</summary>
    public sealed class CrescendarrConnect : NotificationBase<CrescendarrSettings>
    {
#if ADDONLY_BUILD
        private readonly NzbDrone.Core.Download.IDownloadClientFactory _clients;

        public CrescendarrConnect(NzbDrone.Core.Download.IDownloadClientFactory clients) => _clients = clients;

        public override string Name => "Crescendarr (guarded manual Add-only)";
#else
        public override string Name => "Crescendarr (EXPERIMENTAL, disposable hosts only)";
#endif

        public override string Link => "https://github.com/GQuX/lidarr-plugin-crescendarr";

        public override ValidationResult Test()
        {
            var failures = new List<ValidationFailure>();
#if ADDONLY_BUILD
            // Validates the settings being SAVED (stock runs Test on save). Disabled is always valid (the safe default).
            if (Settings.Mode != (int)CrescendarrMode.Disabled && !CrescendarrGuard.TryRelease(Settings, out _, out var why))
                failures.Add(new ValidationFailure("Mode", "Crescendarr cannot run with these settings: " + why));
#else
            if (!CrescendarrGuard.TryRoot(out _, out var why)) failures.Add(new ValidationFailure("Mode", "Crescendarr is inert on this host: " + why));
#endif
            return new ValidationResult(failures);
        }

        /// <summary>No-op: declared so the provider has a trigger; Crescendarr's own health check reports its state.</summary>
        public override void OnHealthIssue(HealthCheck.HealthCheck healthCheck)
        {
        }

        public override object RequestAction(string action, IDictionary<string, string> query)
        {
#if ADDONLY_BUILD
            if (action == "downloadClients")
            {
                var clientOptions = _clients.All().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(d => new { value = d.Id, name = $"{d.Name} ({d.Implementation})" }).ToList();
                return new { options = clientOptions };
            }
#endif
            if (action == "operations" && CrescendarrGuard.TryRoot(out var root, out _))
            {
                var ops = Path.Combine(root, "crescendarr", "ops");
                var options = Directory.Exists(ops)
                    ? Directory.GetDirectories(ops).OrderBy(d => d, StringComparer.Ordinal)
                        .Select(d => new { value = Path.GetFileName(d), name = Path.GetFileName(d) + " (" + CrescendarrImportExecutor.OperationState(d) + ")" }).ToList()
                    : new[] { new { value = string.Empty, name = "none" } }.Take(0).ToList();
                return new { options };
            }

            return base.RequestAction(action, query);
        }
    }

    /// <summary>Reads the single Crescendarr Connect definition. Several definitions are a configuration error (fail closed).</summary>
    public static class CrescendarrConfiguration
    {
        public static CrescendarrSettings Read(INotificationFactory notifications, out string problem)
        {
            problem = null;
            var definitions = notifications.All().Where(d => d.Implementation == nameof(CrescendarrConnect)).ToList();
            if (definitions.Count == 0)
            {
                problem = "not configured (add Settings > Connect > Crescendarr)";
                return null;
            }

            if (definitions.Count > 1)
            {
                problem = "more than one Crescendarr Connect definition; refusing to guess";
                return null;
            }

            var settings = definitions[0].Settings as CrescendarrSettings;
            if (settings == null || !settings.Validate().IsValid)
            {
                problem = "invalid Crescendarr settings";
                return null;
            }

            return settings;
        }
    }

    /// <summary>One automatic cycle. Pushed only by the scheduler or by the operator; it is the ONLY automatic writer.</summary>
    public sealed class CrescendarrCycleCommand : Command
    {
        public string Reason { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>Observe-only trigger: never writes; only pushes a queued CrescendarrCycle when one is due and none is pending.</summary>
    public sealed class CrescendarrScheduler : IHandle<CommandExecutedEvent>, IHandle<ApplicationStartedEvent>
    {
        private static readonly object Gate = new object();
        private readonly IManageCommandQueue _queue;
        private readonly INotificationFactory _notifications;
        private readonly Logger _logger;
        private DateTime _lastPush = DateTime.MinValue;

        public CrescendarrScheduler(IManageCommandQueue queue, INotificationFactory notifications, Logger logger)
        {
            _queue = queue;
            _notifications = notifications;
            _logger = logger;
        }

        public void Handle(ApplicationStartedEvent message) => Consider("startup", force: true);

        public void Handle(CommandExecutedEvent message)
        {
            if (message.Command?.Name == "RefreshMonitoredDownloads") Consider("schedule", force: false);
        }

        private void Consider(string reason, bool force)
        {
            try
            {
                if (!CrescendarrGuard.TryRoot(out _, out _)) return;
                var settings = CrescendarrConfiguration.Read(_notifications, out _);
                if (settings == null || settings.Mode == (int)CrescendarrMode.Disabled) return;
                lock (Gate)
                {
                    if (!force && DateTime.UtcNow - _lastPush < TimeSpan.FromMinutes(settings.CycleMinutes)) return;
                    // Duplicate scheduling: never more than one queued or running cycle (the stock queue state is the source of truth).
                    if (_queue.All().Any(c => c.Name == "CrescendarrCycle" && c.Status is CommandStatus.Queued or CommandStatus.Started)) return;
                    _lastPush = DateTime.UtcNow;
                }

                _queue.Push(new CrescendarrCycleCommand { Reason = reason });
                CrescendarrGuard.Emit(_logger, $"CYCLE_SCHEDULED reason={reason} mode={(CrescendarrMode)settings.Mode}");
            }
            catch (Exception error)
            {
                CrescendarrGuard.Emit(_logger, "CYCLE_SCHEDULE_FAILED " + error.GetType().Name + ": " + error.Message);
            }
        }
    }

    /// <summary>Native review surface: System > Status lists operations that need an operator (read-only).</summary>
    public sealed class CrescendarrHealthCheck : HealthCheckBase
    {
        private readonly IAppFolderInfo _appFolder;

        public CrescendarrHealthCheck(ILocalizationService localizationService, IAppFolderInfo appFolder, INotificationFactory notifications, NzbDrone.Core.RootFolders.IRootFolderService rootFolders)
            : base(localizationService)
        {
#if ADDONLY_BUILD
            CrescendarrGuard.Configure(notifications, appFolder, rootFolders);
#endif
            _appFolder = appFolder;
        }

        private string RecoveryHint()
        {
            var path = CrescendarrImportExecutor.RecoveriesPath(_appFolder.AppDataFolder);
            try
            {
                var codes = File.Exists(path) ? JsonSerializer.Deserialize<List<ShownCode>>(File.ReadAllText(path)) ?? new List<ShownCode>() : new List<ShownCode>();
                return codes.Count == 0 ? string.Empty : "To run recovery, type code " + string.Join(" / ", codes.Select(c => $"{c.Code} ({c.PlanId[..8]})")) +
                    " in Settings > Connect > Crescendarr > \"Approve Add-only (code)\". ";
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                return string.Empty;
            }
        }

        public override NzbDrone.Core.HealthCheck.HealthCheck Check()
        {
            var result = CheckCore();
#if ADDONLY_BUILD
            // An explicit refusal of the typed approval code stays visible until the field is cleared, whatever else is shown:
            // it is prefixed to the message that takes priority (an error stays an error), or shown on its own.
            var approval = CrescendarrImportExecutor.LoadApprovalState(_appFolder.AppDataFolder, CrescendarrGuard.TryRoot(out var approvalRoot, out _) ? approvalRoot : null);
            var refusal = approval.Previous is { Verdict: AddOnlyRules.VerdictRefused } r
                ? $"Crescendarr Add-only: approval code {(r.Code == AddOnlyRules.AnyCode ? "(any)" : r.Code)} was NOT accepted ({r.Reason}); nothing was imported or recovered. " +
                  "A refused code is never acted on later on its own: clear \"Approve Add-only (code)\", wait for the next cycle, then type the code currently shown."
                : null;
            // An ACCEPTED code whose import did not complete: say what its outcome proves (ApprovalOutcomes.StatusMessage), never a
            // silent "Accepted" and never a claim the outcome does not support.
            if (approval.Previous is { Verdict: AddOnlyRules.VerdictAccepted or AddOnlyRules.VerdictAlreadyUsed } accepted &&
                CrescendarrImportExecutor.ReadApprovalOutcomes(_appFolder.AppDataFolder).LastOrDefault(o => o.Code == accepted.Code) is { } ended &&
                ApprovalOutcomes.StatusMessage(ended) is { } endedMessage)
            {
                refusal = endedMessage;
            }

            if (approval.ConsumedProblem != null)
                refusal = (refusal == null ? string.Empty : refusal + " ") + $"Crescendarr Add-only: {approval.ConsumedProblem}; no approval code is accepted. " +
                    $"To re-establish it: clear the field, wait for the next cycle, then type {AddOnlyRules.ResetUsedCodes}.";
            if (refusal != null)
            {
                return result.Type == HealthCheckResult.Ok
                    ? new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Warning, HealthCheckReason.ServerNotification, refusal)
                    : new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), result.Type, result.Reason, refusal + " | " + result.Message);
            }
#endif
            return result;
        }

        private NzbDrone.Core.HealthCheck.HealthCheck CheckCore()
        {
            if (!CrescendarrGuard.TryRoot(out var root, out _))
            {
#if ADDONLY_BUILD
                // Disabled or unconfigured: the rollback warning must still be shown while an operation is unresolved.
                var recorded = JournalRoot.RecordedRoot(_appFolder.AppDataFolder, out var unknown);
                if (unknown)
                    return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Error, HealthCheckReason.ServerNotification,
                        "Crescendarr (disabled): the writer journal marker in AppData is unreadable or corrupt, so unresolved operations cannot be ruled out. DO NOT roll back to the audit-only build or uninstall (unsupported); re-enable Add-only and resolve the journal state first.");
                if (recorded != null)
                {
                    var known = JournalRoot.Read(recorded, _appFolder.AppDataFolder);
                    var open = known.Blocks ? new List<string> { "journal store " + known.Status }
                        : known.Operations.Select(d => (Id: Path.GetFileName(d), State: CrescendarrImportExecutor.OperationState(d)))
                            .Where(o => o.State is "RequiresReview" or "OperatorApprovalRequired" or "Active" or "StorageUnavailable" or "Unreadable")
                            .Select(o => $"{o.Id} ({o.State})").ToList();
                    if (open.Count > 0)
                        return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Error, HealthCheckReason.ServerNotification,
                            $"Crescendarr (disabled): unresolved writer state: {string.Join(", ", open)}. DO NOT roll back to the audit-only build or uninstall while an operation is unresolved (unsupported). Re-enable Add-only and run recovery first.");
                }
#endif
                return new NzbDrone.Core.HealthCheck.HealthCheck(GetType());
            }
            // W1: a lost or unreadable journal store is an error in its own right, never "nothing blocked".
            var store = JournalRoot.Read(root, _appFolder.AppDataFolder);
            if (store.Blocks)
                return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Error, HealthCheckReason.ServerNotification,
                    $"Crescendarr: journal store {store.Status}: {store.Why}. Every writer action is blocked until an operator verifies the library.");
            var blocked = store.Operations
                .Select(d => (Id: Path.GetFileName(d), State: CrescendarrImportExecutor.OperationState(d)))
                .Where(o => o.State is "RequiresReview" or "OperatorApprovalRequired" or "Active" or "StorageUnavailable" or "Unreadable")
                .Select(o => $"{o.Id} ({o.State})").ToList();
            if (blocked.Count > 0)
                return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Error, HealthCheckReason.ServerNotification,
                    $"Crescendarr: {blocked.Count} operation(s) need an operator: {string.Join(", ", blocked)}. " + RecoveryHint() +
#if ADDONLY_BUILD
                    "DO NOT roll back to the audit-only build or uninstall while an operation is unresolved (unsupported: the album may stay inconsistent). " +
#endif
                    "Use CrescendarrOperatorStatus, then CrescendarrPropose/CrescendarrApprove.");
            var status = Path.Combine(root, "crescendarr", "status-cycle.json");
            if (File.Exists(status))
            {
                var counters = JsonDocument.Parse(File.ReadAllText(status)).RootElement.GetProperty("counters");
                int Count(string name) => counters.TryGetProperty(name, out var v) ? v.GetInt32() : 0;
                var registryReview = Count("registryReview");
                if (registryReview > 0)
                    return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Warning, HealthCheckReason.ServerNotification,
                        $"Crescendarr: {registryReview} completed download(s) need review in the download registry (identity conflict, unverified completion, " +
                        "unreadable record or several clients reporting one folder). Nothing is imported for them until an operator removes the record.");
#if ADDONLY_BUILD
                var proposalsPath = CrescendarrImportExecutor.ProposalsPath(_appFolder.AppDataFolder);
                var proposals = File.Exists(proposalsPath) ? JsonSerializer.Deserialize<List<CrescendarrImportExecutor.AddOnlyProposalRecord>>(File.ReadAllText(proposalsPath)) : null;
                if (proposals is { Count: > 0 })
                    return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Warning, HealthCheckReason.ServerNotification,
                        "Crescendarr Add-only: " + string.Join(" | ", proposals.Take(3).Select(p =>
                            $"\"{p.Album}\" can ADD {string.Join(", ", p.Add)}; untouched: {(p.Untouched.Count == 0 ? "none" : string.Join(", ", p.Untouched))}; " +
                            $"upgrades excluded: {(p.UpgradesExcluded.Count == 0 ? "none" : string.Join(", ", p.UpgradesExcluded))}; approve with code {p.Code}")) +
                        (proposals.Count > 3 ? $" (+{proposals.Count - 3} more)" : string.Empty) +
                        $". Approve in Settings > Connect > Crescendarr. Details: {Path.Combine(_appFolder.AppDataFolder, JournalRoot.MarkerFolder, "proposals.md")}");
#endif
                var awaiting = Count("awaitingApproval");
                if (awaiting > 0)
                    return new NzbDrone.Core.HealthCheck.HealthCheck(GetType(), HealthCheckResult.Warning, HealthCheckReason.ServerNotification,
                        $"Crescendarr (audit only): {awaiting} completed download(s) have a Ready plan awaiting approval (CrescendarrImport with the plan ID in the download registry).");
            }

            return new NzbDrone.Core.HealthCheck.HealthCheck(GetType());
        }
    }

    public sealed partial class CrescendarrImportExecutor : IExecute<CrescendarrCycleCommand>
    {
        public void Execute(CrescendarrCycleCommand message)
        {
            // #72 latch: no cycle (no recovery, no new work) while a storage probe is still blocked.
            if (StorageGate.Latched is { } latched)
            {
                CrescendarrGuard.Emit(_logger, "CYCLE_REFUSED " + latched);
                return;
            }

            var root = CrescendarrGuard.RequireRoot();
            CrescendarrGuard.RequireHostConfined(root, _rootFolders, _config);
            // Ownership: the whole cycle (recovery, imports, settlement records) runs under the writer reservation.
            using var reservation = WriterReservation.TryAcquire(_appFolder.AppDataFolder, "cycle", out var unreserved);
            if (reservation == null)
            {
                CrescendarrGuard.Emit(_logger, "CYCLE_REFUSED " + unreserved);
                return;
            }
            var counters = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["observed"] = 0, ["ready"] = 0, ["awaitingApproval"] = 0, ["imported"] = 0, ["noImprovement"] = 0, ["review"] = 0,
                ["alreadyHandled"] = 0, ["blockedAlbum"] = 0, ["recovered"] = 0, ["pendingRecovery"] = 0, ["refused"] = 0, ["errors"] = 0,
                ["reevaluated"] = 0, ["registryReview"] = 0,
            };
            var settings = CrescendarrConfiguration.Read(_notifications, out var problem);
            var mode = settings == null ? CrescendarrMode.Disabled : (CrescendarrMode)settings.Mode;
            CrescendarrGuard.Emit(_logger, $"CYCLE_START reason={message.Reason} mode={mode} config=\"{problem}\"");
            if (settings == null || mode == CrescendarrMode.Disabled)
            {
                WriteCycleStatus(root, mode, problem ?? "disabled", counters);
                return;
            }

            // 1. Recovery first: every journaled, non-terminal operation before any new work (GuardedAuto only).
            // W1: with a lost or unreadable journal store nothing runs in this cycle (no recovery, no new work).
            var store = JournalRoot.Read(root, _appFolder.AppDataFolder);
            if (store.Blocks)
            {
                CrescendarrGuard.Emit(_logger, $"CYCLE_REFUSED journal store {store.Status}: {store.Why}");
                return;
            }

            var recoveries = new List<ShownCode>();
            {
                foreach (var opRoot in store.Operations.Where(d => OperationState(d) is "Active" or "Unpublished" or "StorageUnavailable"))
                {
                    recoveries.Add(new ShownCode(AddOnlyRules.Code("recover:" + Path.GetFileName(opRoot)), Path.GetFileName(opRoot)));
#if ADDONLY_BUILD
                    counters["pendingRecovery"]++;   // recovery is an explicit operator task in this build
                    continue;
#else
                    if (mode != CrescendarrMode.GuardedAuto)
                    {
                        counters["pendingRecovery"]++;
                        continue;
                    }

                    var context = new OperationContext { Root = root, OperationId = Path.GetFileName(opRoot), OperationRoot = opRoot };
                    string outcome;
                    try
                    {
                        outcome = RecoverOne(context);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        outcome = FailClosed(context, error);
                    }

                    var ok = Finish(context, outcome);
                    counters[ok ? "recovered" : "review"]++;
                    CrescendarrGuard.Emit(_logger, $"CYCLE_RECOVERY op={context.OperationId} state={OperationState(opRoot)}");
#endif
                }
            }

            // 2. Observe and plan every completed download; import only fresh Ready plans (GuardedAuto).
            var imports = 0;
            var clients = _adapter.ObserveClients(root);
            foreach (var clientProblem in clients.ClientErrors)
            {
                // Visible, never settlement: an unreachable client leaves every registry entry exactly as it was.
                counters["errors"]++;
                CrescendarrGuard.Emit(_logger, "CYCLE_CLIENT_ERROR " + clientProblem);
            }

            foreach (var (item, clientId, folder, reason) in clients.Refused)
            {
                counters["refused"]++;
                var registryPath = RegistryPath(root, folder);
                var (previousRecord, raw, readable) = ReadRegistry(registryPath);
                if (readable && previousRecord != null && !DownloadRegistryPolicy.PendingStates.Contains(previousRecord.State) &&
                    !DownloadRegistryPolicy.ConclusionStates.Contains(previousRecord.State))
                {
                    counters["registryReview"]++;
                    CrescendarrGuard.Emit(_logger, $"CYCLE_REFUSED_ITEM download=\"{item.DownloadId}\" folder=\"{folder}\" reason=\"{reason}\" kept={previousRecord.State}");
                    continue;
                }

                WriteRegistry(registryPath, readable ? raw : null, new SourceIdentity(clientId, item.DownloadId, folder, null), "RefusedUnsafePath", reason, null, null, null, false);
                if (previousRecord?.State != "RefusedUnsafePath")
                    CrescendarrGuard.Emit(_logger, $"CYCLE_REFUSED_ITEM download=\"{item.DownloadId}\" folder=\"{folder}\" reason=\"{reason}\"");
            }

            // M24: two client items claiming one completed folder (or one download ID) are never told apart by guessing.
            var completed = clients.Completed.Select(c => (c.Item, c.ClientId, c.WatchFolder, Folder: Path.GetFullPath(c.Item.OutputPath.FullPath).TrimEnd('/'))).ToList();
            var ambiguous = completed.GroupBy(c => c.Folder, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g)
                .Concat(completed.GroupBy(c => c.Item.DownloadId, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g))
                .Select(c => c.Folder).ToHashSet(StringComparer.Ordinal);
            foreach (var folder in ambiguous.OrderBy(f => f, StringComparer.Ordinal))
            {
                counters["observed"]++;
                try
                {
                    var ids = completed.Where(c => c.Folder == folder).Select(c => c.Item.DownloadId).ToHashSet(StringComparer.Ordinal);
                    var claimants = completed.Where(c => c.Folder == folder || ids.Contains(c.Item.DownloadId)).ToList();
                    var registryPath = RegistryPath(root, folder);
                    var (previousRecord, raw, readable) = ReadRegistry(registryPath);
                    counters["registryReview"]++;
                    if (readable && previousRecord != null && previousRecord.State != DownloadRegistryPolicy.AmbiguousSource &&
                        !DownloadRegistryPolicy.PendingStates.Contains(previousRecord.State) && !DownloadRegistryPolicy.ConclusionStates.Contains(previousRecord.State))
                    {
                        // Durable, locked or review records are never overwritten by an ambiguity; their evidence stays.
                        counters["alreadyHandled"]++;
                        continue;
                    }

                    var first = claimants[0];
                    var reason = "several download-client items report this completed folder or download ID: " +
                        string.Join("; ", claimants.Select(c => $"client {c.ClientId} download \"{c.Item.DownloadId}\""));
                    if (previousRecord?.State != DownloadRegistryPolicy.AmbiguousSource)
                        CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{first.Item.DownloadId}\" state={DownloadRegistryPolicy.AmbiguousSource} reason=\"{reason}\"");
                    WriteRegistry(registryPath, readable ? raw : null, new SourceIdentity(first.ClientId, first.Item.DownloadId, folder, null), DownloadRegistryPolicy.AmbiguousSource,
                        reason, null, null, null, false,
                        extra: new { claimants = claimants.Select(c => new { clientDefinitionId = c.ClientId, downloadId = c.Item.DownloadId, folder = c.Folder }).ToList() });
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    counters["errors"]++;
                    CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD_ERROR folder=\"{folder}\" {error.GetType().Name}: {error.Message}");
                }
            }

            var proposals = new List<AddOnlyProposalRecord>();
            var ineligible = new List<AddOnlyProposalRecord>();
            // A plan's code depends on its proven pre-change refusals (ApprovalOutcomes.ProposalCode) and never repeats a used code.
            var outcomes = ReadApprovalOutcomes(_appFolder.AppDataFolder);
            var consumed = LoadApprovalState(_appFolder.AppDataFolder, root).Consumed;
            string CodeFor(string planId) => ApprovalOutcomes.ProposalCode(planId, ApprovalOutcomes.RefusedAttempts(outcomes, planId), consumed);
            foreach (var (item, clientId, watch, folder) in completed.Where(c => !ambiguous.Contains(c.Folder)))
            {
                counters["observed"]++;
                try
                {
                    var registryPath = RegistryPath(root, folder);
                    var (previousRecord, raw, readable) = ReadRegistry(registryPath);
                    if (!readable)
                    {
                        // Broken or foreign registry record: preserve it as evidence and stop; never plan or import from it.
                        var preserved = registryPath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture);
                        File.Move(registryPath, preserved);
                        counters["registryReview"]++;
                        counters["review"]++;
                        CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{item.DownloadId}\" state={DownloadRegistryPolicy.RegistryUnreadable} preserved=\"{Path.GetFileName(preserved)}\"");
                        WriteRegistry(registryPath, null, new SourceIdentity(clientId, item.DownloadId, folder, null), DownloadRegistryPolicy.RegistryUnreadable,
                            "the previous registry record could not be read; it was preserved and an operator must review it", null, null, null, false,
                            extra: new { preservedAs = Path.GetFileName(preserved) });
                        continue;
                    }

#if ADDONLY_BUILD
                    // Functional selective Add-only: proposals come from identity-qualified, executable missing tracks only.
                    var observation = _adapter.ObserveSelective(item, clientId, watch, null);
#else
                    var observation = _adapter.Observe(item, clientId, watch);
#endif
                    // The source identity is the download's COMPLETE inventory, never the planner's selection: a changed verdict
                    // on unchanged bytes is a re-evaluation, not "the download source changed".
                    var current = new SourceIdentity(clientId, item.DownloadId, folder, ContentDigest(observation.SourceSha));
                    var disposition = observation.Blocked != null ? "Blocked" : observation.Plan?.Disposition.ToString() ?? "Blocked";
                    var evaluation = DownloadRegistryPolicy.Evaluation(disposition, observation.Plan?.PlanId, observation.Blocked);
                    var (evidence, evidenceOperation) = Evidence(root, raw, current);
                    var decision = DownloadRegistryPolicy.Decide(previousRecord, current, evaluation, evidence);

                    if (decision.Action == RegistryAction.SkipHandled)
                    {
                        counters["alreadyHandled"]++;
                        continue;
                    }

                    if (decision.Action == RegistryAction.SkipUnchanged)
                    {
                        counters["alreadyHandled"]++;
                        if (DownloadRegistryPolicy.ReviewStates.Contains(decision.State)) counters["registryReview"]++;
                        if (decision.State != previousRecord?.State)
                        {
                            CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{item.DownloadId}\" state={decision.State} reason=\"{decision.Reason}\"");
                            WriteRegistry(registryPath, raw, current, decision.State, decision.Reason, observation, disposition, evaluation, false,
                                operationId: evidenceOperation);
                        }

                        continue;
                    }

                    if (decision.Action == RegistryAction.RecordCompletion)
                    {
                        counters["alreadyHandled"]++;
                        CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{item.DownloadId}\" state={DownloadRegistryPolicy.Imported} operation={evidenceOperation} reason=\"{decision.Reason}\"");
                        WriteRegistry(registryPath, raw, current, DownloadRegistryPolicy.Imported, decision.Reason, observation, disposition, evaluation, false,
                            operationId: evidenceOperation, completion: new { operationId = evidenceOperation, outcome = Completed, verifiedUtc = DateTime.UtcNow });
                        continue;
                    }

                    if (decision.Action == RegistryAction.Review)
                    {
                        counters["registryReview"]++;
                        counters["review"]++;
                        if (decision.State == previousRecord?.State) continue;
                        CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{item.DownloadId}\" state={decision.State} reason=\"{decision.Reason}\"");
                        WriteRegistry(registryPath, raw, current, decision.State, decision.Reason, observation, disposition, evaluation, false,
                            operationId: evidenceOperation, keepPrevious: true);
                        continue;
                    }

                    // Evaluate: the FRESH plan decides; any import still goes through RunImport's re-observation and plan gate.
                    var state = disposition switch
                    {
#if ADDONLY_BUILD
                        "Ready" => "AwaitingApproval",
#else
                        "Ready" => mode == CrescendarrMode.GuardedAuto && decision.AutoImportAllowed ? "Ready" : "AwaitingApproval",
#endif
                        "NoImprovement" => "NoImprovement",
                        "NeedsReview" => "NeedsReview",
                        _ => "Blocked",
                    };
                    if (state == "Ready")
                    {
                        counters["ready"]++;
                        if (observation.Album != null && UnfinishedOperations(root, _appFolder.AppDataFolder, observation.Album.Id).Count > 0)
                        {
                            state = "AlbumBlocked";
                            counters["blockedAlbum"]++;
                        }
#if !ADDONLY_BUILD
                        else if (imports < settings.MaxImportsPerCycle)
                        {
                            imports++;
                            var operationOutcome = RunImport(item.DownloadId, observation.Plan.PlanId);
                            state = operationOutcome == Completed ? DownloadRegistryPolicy.Imported : operationOutcome;
                        }
#endif
                        else
                        {
                            state = "Deferred";
                        }
                    }

                    var changed = previousRecord == null || previousRecord.State != state || previousRecord.Evaluation != evaluation;
                    if (previousRecord != null && changed) counters["reevaluated"]++;
                    if (state == "AwaitingApproval")
                    {
                        counters["awaitingApproval"]++;
                        if (AddOnlyProposal(item.DownloadId, observation, CodeFor) is { } proposal) proposals.Add(proposal);
                    }

                    // Identity-verified additions that are NOT eligible (e.g. an edition blocker): shown with the reason, never a code.
                    if (state == "Blocked" && observation.EligibilityBlocker != null && AddOnlyProposal(item.DownloadId, observation, _ => string.Empty) is { } blockedProposal)
                        ineligible.Add(blockedProposal with { Code = string.Empty, Blocker = observation.EligibilityBlocker });
                    if (state == DownloadRegistryPolicy.Imported) counters["imported"]++;
                    if (state == "NoImprovement") counters["noImprovement"]++;
                    if (state is "NeedsReview" or "Blocked" or "RequiresReview" or "OperatorApprovalRequired" or "Refused") counters["review"]++;
                    var operationId = observation.Plan == null ? null : OperationId(observation.Plan.PlanId);
                    WriteRegistry(registryPath, raw, current, state, decision.Reason, observation, disposition, evaluation, !decision.AutoImportAllowed,
                        operationId: operationId,
                        completion: state == DownloadRegistryPolicy.Imported ? new { operationId, outcome = Completed, verifiedUtc = DateTime.UtcNow } : null);
                    if (changed)
                    {
                        CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD download=\"{item.DownloadId}\" disposition={disposition} state={state} plan={observation.Plan?.PlanId} " +
                            $"previous={previousRecord?.State ?? "none"} reason=\"{observation.Blocked ?? decision.Reason}\"" +
                            (observation.StockEvidence == null ? string.Empty : $" stockEvidence=\"{observation.StockEvidence}\"") +
                            (observation.EditionEvidence == null ? string.Empty : $" edition=\"{observation.EditionEvidence}\""));
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    counters["errors"]++;
                    CrescendarrGuard.Emit(_logger, $"CYCLE_DOWNLOAD_ERROR download=\"{item.DownloadId}\" {error.GetType().Name}: {error.Message}");
                }
            }

#if ADDONLY_BUILD
            WriteProposalsAndApprove(proposals, recoveries, settings.ApproveCode, root, ineligible);   // the Add-only operator surface only
#endif
            WriteCycleStatus(root, mode, null, counters);
            CrescendarrGuard.Emit(_logger, "CYCLE_SUMMARY " + string.Join(" ", counters.Select(c => c.Key + "=" + c.Value)));
            if (counters["errors"] > 0) throw new CommandFailedException($"Crescendarr cycle finished with {counters["errors"]} error(s); see the download registry.");
        }

        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };

        private static string RegistryPath(string root, string folder) =>
            Disk.RequireConfined(root, Path.Combine(root, "crescendarr", "downloads", Disk.Sha(Encoding.UTF8.GetBytes(folder))[..16] + ".json"), "download registry");

        private static string ContentDigest(IReadOnlyDictionary<string, string> incoming) =>
            Disk.Sha(Encoding.UTF8.GetBytes(string.Join("\n", incoming.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + ":" + k.Value))));

        /// <summary>The previous record, or (null, null, true) when there is none; (null, null, false) when it cannot be trusted.</summary>
        private static (RegistryRecord? Record, JsonElement? Raw, bool Readable) ReadRegistry(string path)
        {
            if (!File.Exists(path)) return (null, null, true);
            try
            {
                var raw = JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
                if (raw.ValueKind != JsonValueKind.Object) return (null, null, false);
                string Text(string name) => raw.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var schema = raw.TryGetProperty("schema", out var s) ? s.GetInt32() : 1;
                var state = Text("state");
                if (state == null || Text("folder") == null || !raw.TryGetProperty("clientDefinitionId", out var client)) return (null, null, false);
                var manual = raw.TryGetProperty("manualOnly", out var m) && m.ValueKind == JsonValueKind.True;
                return (new RegistryRecord(schema, state, new SourceIdentity(client.GetInt32(), Text("downloadId"), Text("folder"), Text("inventoryDigest")),
                    Text("evaluation"), manual), raw, true);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            {
                return (null, null, false);
            }
        }

        /// <summary>
        /// Completion evidence from the operations' OWN durable files: first the operation the record names, otherwise any
        /// operation whose operation.json binds exactly this client, download ID, folder and content.
        /// </summary>
        private static (OperationEvidence Evidence, string? OperationId) Evidence(string root, JsonElement? raw, SourceIdentity current)
        {
            var ops = Path.Combine(root, "crescendarr", "ops");
            string? Named()
            {
                if (raw is not { } r) return null;
                if (r.TryGetProperty("completion", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("operationId", out var ci) && ci.ValueKind == JsonValueKind.String) return ci.GetString();
                return r.TryGetProperty("operationId", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            }

            (OperationEvidence, string?) Of(string? id)
            {
                if (id == null || !Guid.TryParseExact(id, "D", out _)) return (OperationEvidence.None, null);
                var opRoot = Disk.RequireConfined(root, Path.Combine(ops, id), "operation");
                if (!Directory.Exists(opRoot)) return (OperationEvidence.None, null);
                var state = OperationState(opRoot);
                if (state is "Resolved" or Abandoned) return (OperationEvidence.ResolvedByOperator, id);
                if (state != Completed) return (OperationEvidence.Unfinished, id);
                return (BindsSource(opRoot, current) ? OperationEvidence.CompletedForThisSource : OperationEvidence.CompletedForOtherSource, id);
            }

            var named = Of(Named());
            if (named.Item1 != OperationEvidence.None || !Directory.Exists(ops)) return named;
            foreach (var opRoot in Directory.GetDirectories(ops).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (!BindsSource(opRoot, current)) continue;
                var found = Of(Path.GetFileName(opRoot));
                if (found.Item1 != OperationEvidence.None) return found;
            }

            return (OperationEvidence.None, null);
        }

        private static bool BindsSource(string opRoot, SourceIdentity current)
        {
            var path = Path.Combine(opRoot, "operation.json");
            if (!File.Exists(path)) return false;
            try
            {
                var op = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
                // The operation's recorded source digest (complete download inventory). Operations written before it existed
                // bound only their candidates: identical for full imports; for a selective one it differs and fails closed
                // (CompletedForOtherSource -> IdentityConflict review), never a silent match.
                var digest = op.TryGetProperty("sourceDigest", out var recorded) && recorded.ValueKind == JsonValueKind.String
                    ? recorded.GetString()
                    : ContentDigest(op.GetProperty("candidates").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal));
                return op.GetProperty("clientId").GetInt32() == current.ClientId && op.GetProperty("downloadId").GetString() == current.DownloadId &&
                    Path.GetFullPath(op.GetProperty("downloadFolder").GetString()).TrimEnd('/') == current.Folder && digest == current.ContentDigest;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return false;
            }
        }

        private static void WriteRegistry(string path, JsonElement? previous, SourceIdentity identity, string state, string reason, Observation observation,
            string disposition, string evaluation, bool manualOnly, string operationId = null, object completion = null, bool keepPrevious = false, object extra = null)
        {
            object Carried(string name) => previous is { } p && p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.Clone() : null;
            var record = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["schema"] = DownloadRegistryPolicy.CurrentSchema,
                ["downloadId"] = identity.DownloadId, ["clientDefinitionId"] = identity.ClientId, ["folder"] = identity.Folder, ["inventoryDigest"] = identity.ContentDigest,
                ["state"] = state, ["reason"] = reason, ["evaluation"] = evaluation, ["manualOnly"] = manualOnly,
                ["planId"] = observation?.Plan?.PlanId, ["disposition"] = disposition, ["blocked"] = observation?.Blocked,
                ["operationId"] = operationId,
                // Completion evidence is never dropped: a review record keeps the completion it is disputing.
                ["completion"] = completion ?? Carried("completion"),
                ["pluginHandled"] = state is DownloadRegistryPolicy.Imported or "NoImprovement" or "NeedsReview" or "Blocked" or "RequiresReview" or "Refused",
                ["lidarrImported"] = false, ["downloaderRemoved"] = false, ["sourceRetained"] = Directory.Exists(identity.Folder),
                ["settlement"] = "Plugin-local record only. Crescendarr never calls the client's RemoveItem and never marks the stock queue imported (CDH OFF).",
                ["firstSeen"] = Carried("firstSeen") ?? DateTime.UtcNow, ["lastSeen"] = DateTime.UtcNow,
            };
            if (keepPrevious && previous is { } prior) record["previousRecord"] = prior.Clone();
            if (extra != null) record["details"] = extra;
            Disk.WriteDurable(path, JsonSerializer.Serialize(record, Indented), replace: true);
        }

        // ---------------------------------------------------------------- guarded manual Add-only: the operator surface

        public sealed record AddOnlyProposalRecord(string Code, string DownloadId, string PlanId, string Album, List<string> Add, List<string> Untouched, List<string> UpgradesExcluded,
            List<ProposalFile> Files = null, string Blocker = null);

        /// <summary>One downloaded file in the approval report: what it is (its own embedded title), where it would go, and why.</summary>
        public sealed record ProposalFile(string File, string EmbeddedTitle, string Target, string Tier, string Outcome);

        private static string Cell(string value) => (value ?? string.Empty).Replace("|", "\\|").Replace("\n", " ");

        public static string ProposalsPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "proposals.json");

        public static string ApprovalCode(string planId) => AddOnlyRules.Code(planId);

        public static string ApprovalOutcomesPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "approval-outcomes.json");

        /// <summary>The recorded approval outcomes; an unreadable record reads as none (codes then fall back to the used originals).</summary>
        public static List<ApprovalOutcome> ReadApprovalOutcomes(string appData)
        {
            var path = ApprovalOutcomesPath(appData);
            try
            {
                return Disk.Occupied(path) ? ApprovalOutcomes.Parse(File.ReadAllText(path)) ?? new List<ApprovalOutcome>() : new List<ApprovalOutcome>();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new List<ApprovalOutcome>();
            }
        }

        /// <summary>Appends one outcome; an unreadable existing record is kept aside (evidence), never silently overwritten.</summary>
        public static void AppendApprovalOutcome(string appData, ApprovalOutcome outcome)
        {
            var path = ApprovalOutcomesPath(appData);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var list = new List<ApprovalOutcome>();
            if (Disk.Occupied(path))
            {
                var parsed = ApprovalOutcomes.Parse(File.ReadAllText(path));
                if (parsed == null)
                    File.Move(path, path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture));
                else
                    list = parsed;
            }

            list.Add(outcome);
            Disk.WriteDurable(path, JsonSerializer.Serialize(ApprovalOutcomes.Retain(list)), replace: true);
        }

        public static string RecoveriesPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "recoveries.json");

        /// <summary>What an approval would do, in the operator's words: tracks added, tracks untouched, upgrades excluded.</summary>
        private static AddOnlyProposalRecord AddOnlyProposal(string downloadId, Observation o, Func<string, string> codeFor)
        {
            if (o.Plan == null || o.Album == null) return null;
            string Name(Track t) => (o.MonitoredRelease?.Media?.Count ?? 1) > 1 ? $"{t.MediumNumber}-{t.AbsoluteTrackNumber} {t.Title}" : $"{t.AbsoluteTrackNumber} {t.Title}";
            var adds = o.Plan.Decisions.Where(d => d.Action == MergeAction.AddMissing && o.ByCandidate.ContainsKey(d.CandidateKey))
                .Select(d => (track: o.ByCandidate[d.CandidateKey].Item.Tracks.Single(), file: d.CandidateKey))
                .OrderBy(x => x.track.MediumNumber).ThenBy(x => x.track.AbsoluteTrackNumber).ToList();
            var add = adds.Select(x => x.track).ToList();
            if (add.Count == 0) return null;
            string Embedded(string key)
            {
                try
                {
                    var tag = new NzbDrone.Core.MediaFiles.AudioTag(o.ByCandidate[key].Item.Path);
                    return tag.IsValid ? tag.Title ?? string.Empty : "(unreadable)";
                }
                catch (Exception)
                {
                    return "(unreadable)";
                }
            }

            var files = o.Plan.Decisions.OrderBy(d => d.CandidateKey, StringComparer.Ordinal).Select(d =>
            {
                var target = o.ByCandidate.TryGetValue(d.CandidateKey, out var s) && s.Item.Tracks?.Count == 1 ? Name(s.Item.Tracks[0]) : "(none)";
                var outcome = d.Action switch
                {
                    MergeAction.AddMissing => "WILL ADD (missing track)",
                    MergeAction.Upgrade => "excluded: would replace an existing file (Add-only never replaces)",
                    MergeAction.KeepExisting => "excluded: the existing file is equal or better",
                    _ => "excluded: " + d.ReasonCode,
                };
                var tier = d.Action is MergeAction.AddMissing or MergeAction.Upgrade or MergeAction.KeepExisting
                    ? "verified (embedded IDs + embedded title/number + length)" : "not verified";
                return new ProposalFile(d.CandidateKey, Embedded(d.CandidateKey), target, tier, outcome);
            }).ToList();
#if !CRESCENDARR_AUDIT_BUILD
            // Selective: every OTHER downloaded file, with the identity reason it is not part of this proposal.
            if (o.Identity != null)
            {
                var listed = files.Select(f => f.File).ToHashSet(StringComparer.Ordinal);
                files.AddRange(o.Identity.Files.Where(f => !listed.Contains(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new ProposalFile(f.Key, "-",
                    f.TargetTrackId?.ToString() ?? "(none)", f.Outcome == global::Crescendarr.Core.Identity.IdentityOutcome.Excluded ? "not qualified" : "qualified",
                    f.Outcome == global::Crescendarr.Core.Identity.IdentityOutcome.NotMissing ? "excluded: the target already has a file" : "excluded: " + string.Join(", ", f.Reasons))));
            }
#endif
            var upgrades = o.Plan.Decisions.Where(d => d.Action == MergeAction.Upgrade && o.ByCandidate.ContainsKey(d.CandidateKey))
                .SelectMany(d => o.ByCandidate[d.CandidateKey].Item.Tracks).OrderBy(t => t.AbsoluteTrackNumber).ToList();
            var untouched = o.AlbumTracks.Where(t => t.TrackFileId > 0).OrderBy(t => t.AbsoluteTrackNumber).ToList();
            return new AddOnlyProposalRecord(codeFor(o.Plan.PlanId), downloadId, o.Plan.PlanId, o.Album.Title,
                adds.Select(x => $"{Name(x.track)} <- \"{x.file}\"").ToList(), untouched.Select(Name).ToList(), upgrades.Select(Name).ToList(), files);
        }

        /// <summary>
        /// Writes the proposals (JSON for the health check, Markdown for the operator) to local AppData and, when the operator
        /// typed a CURRENT code that was not used before, queues exactly that plan's Add-only import (it re-validates
        /// everything). Each code is consumed once; a stale code is reported, never acted upon.
        /// </summary>
        private void WriteProposalsAndApprove(List<AddOnlyProposalRecord> proposals, List<ShownCode> recoveries, string approveCode, string root,
            List<AddOnlyProposalRecord> ineligible = null)
        {
            var folder = Path.Combine(_appFolder.AppDataFolder, JournalRoot.MarkerFolder);
            Directory.CreateDirectory(folder);
            // What the operator was SHOWN in the previous cycle: a code approves only a proposal shown under that same code.
            var shownProposals = ReadList<AddOnlyProposalRecord>(ProposalsPath(_appFolder.AppDataFolder)).Select(p => new ShownCode(p.Code, p.PlanId)).ToList();
            var shownRecoveries = ReadList<ShownCode>(RecoveriesPath(_appFolder.AppDataFolder));
            Disk.WriteDurable(ProposalsPath(_appFolder.AppDataFolder), JsonSerializer.Serialize(proposals), replace: true);
            Disk.WriteDurable(RecoveriesPath(_appFolder.AppDataFolder), JsonSerializer.Serialize(recoveries), replace: true);
            var md = new StringBuilder("# Crescendarr Add-only proposals\n\nApprove one by typing its code in Settings > Connect > Crescendarr > \"Approve Add-only (code)\".\n");
            foreach (var p in proposals)
            {
                md.Append($"\n## {p.Album} (code {p.Code})\n\n- Will ADD (missing): {string.Join("; ", p.Add)}\n- Untouched (kept exactly as they are): {(p.Untouched.Count == 0 ? "none" : string.Join("; ", p.Untouched))}\n- Upgrades available but EXCLUDED (Add-only never replaces): {(p.UpgradesExcluded.Count == 0 ? "none" : string.Join("; ", p.UpgradesExcluded))}\n");
                if (p.Files is { Count: > 0 })
                {
                    md.Append("\nCheck that each file's own title matches its target track before approving.\n\n| Source file | Embedded title | Target track | Identity | Outcome |\n|---|---|---|---|---|\n");
                    foreach (var f in p.Files)
                        md.Append($"| {Cell(f.File)} | {Cell(f.EmbeddedTitle)} | {Cell(f.Target)} | {Cell(f.Tier)} | {Cell(f.Outcome)} |\n");
                }
            }
            if (ineligible is { Count: > 0 })
            {
                md.Append("\n# Not importable now (no approval code)\n\nThese downloads hold identity-verified missing tracks, but the import would be refused, so no code is offered. They are re-evaluated every cycle.\n");
                foreach (var p in ineligible)
                    md.Append($"\n## {p.Album}\n\n- Would ADD (missing): {string.Join("; ", p.Add)}\n- Blocker: {p.Blocker}\n");
            }

            Disk.WriteDurable(Path.Combine(folder, "proposals.md"), md.ToString(), replace: true);

            var code = (approveCode ?? string.Empty).Trim().ToUpperInvariant();
#if ADDONLY_BUILD
            // The code was captured when the cycle started. Immediately before acting, the settings are read again: a code the
            // owner cleared, changed or disabled meanwhile never authorizes anything (AddOnlyRules / ApprovalOutcomes.CycleProblem).
            Faults.Point(_logger, root, "before-approval");   // disposable hosts only
            var fresh = CrescendarrGuard.ReleaseSettings;
            var (cycleProblem, refuseCaptured) = ApprovalOutcomes.CycleProblem(fresh != null, fresh != null && fresh.Mode != (int)CrescendarrMode.Disabled,
                fresh?.EnableAddOnly == true, fresh?.ApproveCode, code);
            if (cycleProblem != null)
            {
                if (refuseCaptured)
                    Disk.WriteDurable(ApprovalStatusPath(_appFolder.AppDataFolder),
                        JsonSerializer.Serialize(new ApprovalVerdict(code, AddOnlyRules.VerdictRefused, cycleProblem, null)), replace: true);
                CrescendarrGuard.Emit(_logger, $"APPROVAL_DEFERRED code={(code.Length == 0 ? "(none)" : code)} reason=\"{cycleProblem}\"");
                return;
            }
#endif
            var state = LoadApprovalState(_appFolder.AppDataFolder, root);
            var shownBefore = shownProposals.Select(p => new ShownCode(p.Code, AddOnlyRules.PlanTarget + p.PlanId))
                .Concat(shownRecoveries.Select(r => new ShownCode(r.Code, AddOnlyRules.RecoveryTarget + r.PlanId))).ToList();
            var current = proposals.Select(p => new ShownCode(p.Code, AddOnlyRules.PlanTarget + p.PlanId))
                .Concat(recoveries.Select(r => new ShownCode(r.Code, AddOnlyRules.RecoveryTarget + r.PlanId))).ToList();

            // Proposals and recoveries go through ONE lifecycle (AddOnlyRules.Step): a code approves only what was shown under it in
            // the previous cycle and is current now, once; any refusal is explicit, recorded and sticky; lost approval state after
            // history exists fails closed. Applied in order: ledger, status, used codes, then the action.
            var step = AddOnlyRules.Step(code, state, shownBefore, current);
            if (step.WriteLedger)
            {
                foreach (var ledger in LedgerPaths(_appFolder.AppDataFolder, root).Where(l => !Disk.Occupied(l)))
                    Disk.WriteDurable(ledger, JsonSerializer.Serialize(new { schema = 1, establishedUtc = DateTime.UtcNow }), replace: false);
            }

            if (step.WriteStatus) Disk.WriteDurable(ApprovalStatusPath(_appFolder.AppDataFolder), JsonSerializer.Serialize(step.Verdict), replace: true);
            if (step.WriteConsumed != null) Disk.WriteDurable(ConsumedPath(_appFolder.AppDataFolder), JsonSerializer.Serialize(step.WriteConsumed), replace: true);
            if (code.Length == 0) return;
            if (step.Reset)
            {
                CrescendarrGuard.Emit(_logger, $"APPROVAL_LEDGER_RESET code={code} reason=\"{step.Verdict.Reason}\" (clear the field before typing a code)");
                return;
            }

            var target = step.Target;
            if (target == null)
            {
                var verdict = step.Verdict;
                var reason = step.Sticky
                    ? $"refused in an earlier cycle ({verdict.Reason}); a refused code is never accepted later on its own: clear the code, wait for the next cycle, then type the code currently shown"
                    : verdict.Reason;
                CrescendarrGuard.Emit(_logger, (verdict.Verdict == AddOnlyRules.VerdictAlreadyUsed ? "APPROVAL_CODE_ALREADY_USED" : "APPROVAL_CODE_STALE") + $" code={code} reason=\"{reason}\"");
                return;
            }

            if (target.StartsWith(AddOnlyRules.RecoveryTarget, StringComparison.Ordinal))
            {
                // A recovery code queues the explicit recovery command (an operator task); it never imports anything new.
                _commandQueue.Push(new CrescendarrRecoverCommand());
                CrescendarrGuard.Emit(_logger, $"RECOVERY_APPROVED code={code} op={target[AddOnlyRules.RecoveryTarget.Length..]} recovery=queued");
                return;
            }

            var planId = target[AddOnlyRules.PlanTarget.Length..];
            var match = proposals.Single(p => p.PlanId == planId);
#if ADDONLY_BUILD
            _commandQueue.Push(new CrescendarrImportCommand { DownloadId = match.DownloadId, PlanId = match.PlanId, Selective = true, ApprovalCode = code });
#else
            _commandQueue.Push(new CrescendarrImportCommand { DownloadId = match.DownloadId, PlanId = match.PlanId, AddOnly = true, ApprovalCode = code });
#endif
            CrescendarrGuard.Emit(_logger, $"APPROVAL_ACCEPTED code={code} album=\"{match.Album}\" add=[{string.Join("; ", match.Add)}] import=queued");
        }

        public static string ApprovalStatusPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "approval-status.json");

        public static string ConsumedPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "approvals.json");

        /// <summary>The durable "approval history exists" marker, in AppData AND (when configured) the data root: losing one place
        /// (a reset AppData folder, a replaced data root) never makes the state look like a first installation.</summary>
        public static IEnumerable<string> LedgerPaths(string appData, string root)
        {
            yield return Path.Combine(appData, JournalRoot.MarkerFolder, "approval-ledger.json");
            if (!string.IsNullOrEmpty(root)) yield return Path.Combine(root, "crescendarr", "approval-ledger.json");
        }

        /// <summary>The approval state as on disk (see AddOnlyRules.LoadState); any existing ledger copy, in any form, counts.</summary>
        public static AddOnlyRules.ApprovalState LoadApprovalState(string appData, string root)
        {
            static AddOnlyRules.StateFile Read(string path)
            {
                if (!Disk.Occupied(path)) return new AddOnlyRules.StateFile(false);
                try
                {
                    return new AddOnlyRules.StateFile(true, File.ReadAllText(path));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return new AddOnlyRules.StateFile(true, null, error.GetType().Name);
                }
            }

            return AddOnlyRules.LoadState(LedgerPaths(appData, root).Any(Disk.Occupied), Read(ApprovalStatusPath(appData)), Read(ConsumedPath(appData)));
        }

        private static List<T> ReadList<T>(string path)
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? new List<T>() : new List<T>();
            }
            catch (JsonException)
            {
                return new List<T>();   // an unreadable list approves nothing (everything must be shown again)
            }
        }

        private static void WriteCycleStatus(string root, CrescendarrMode mode, string problem, Dictionary<string, int> counters)
        {
            Disk.WriteDurable(Disk.RequireConfined(root, Path.Combine(root, "crescendarr", "status-cycle.json"), "cycle status"), JsonSerializer.Serialize(new
            {
                utc = DateTime.UtcNow, mode = mode.ToString(), problem, counters
            }, new JsonSerializerOptions { WriteIndented = true }), replace: true);
        }
    }
}
