// EXPERIMENTAL M17 vertical slice (issue #46). Loaded by an UNMODIFIED stock Lidarr v3.1.6.5079 daemon in a
// disposable CI host only. Every entry point is inert unless the disposable opt-in, CI markers and a marked
// root are present, and every write is confined to that root. Production write-enabled is NO-GO.
using System.Text;
using NLog;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients.Blackhole;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class CrescendarrPlugin : Plugin
    {
#if ADDONLY_BUILD
        // The published plugin identity, exactly as the audit build declares it: stock Lidarr lists the installed plugin in
        // System > Plugins and offers its updates only when Name/Owner/GithubUrl match the repository (beta 1 defect).
        public override string Name => "lidarr-plugin-crescendarr";
        public override string Owner => "GQuX";
        public override string GithubUrl => "https://github.com/GQuX/lidarr-plugin-crescendarr";
#else
        public override string Name => "Crescendarr (EXPERIMENTAL disposable-host vertical slice)";
        public override string Owner => "Crescendarr project";
        public override string GithubUrl => string.Empty;
#endif
    }

    /// <summary>Read-only: observe completed items of the configured synthetic blackhole and plan each one.</summary>
    public sealed class CrescendarrPlanCommand : Command
    {
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>The ONLY writer. Re-plans inside the disk-access command and executes only the approved plan.</summary>
    public sealed class CrescendarrImportCommand : Command
    {
        public string DownloadId { get; set; } = string.Empty;
        public string PlanId { get; set; } = string.Empty;

        /// <summary>The approval code that queued this import (empty for a direct command); its outcome is recorded.</summary>
        public string ApprovalCode { get; set; } = string.Empty;

#if !ADDONLY_BUILD
        /// <summary>
        /// Guarded manual Add-only (design docs/architecture/writer-guarded-manual-addonly.md): import ONLY the missing tracks
        /// of the explicitly approved plan; never replace, never recycle. Requires the stock settings pre-flight to pass.
        /// In the Add-only build this parameter does not exist: Add-only is the only behaviour.
        /// </summary>
        public bool AddOnly { get; set; }
#endif
#if SELECTIVE_IMPORT

        /// <summary>Disposable hosts only: completeness-preserving SELECTIVE Add-only (identity-qualified missing tracks only).</summary>
        public bool Selective { get; set; }
#endif
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>Restart recovery: drives every Active journal through the M13 reconciler. Never trusts the Commands table.</summary>
    public sealed class CrescendarrRecoverCommand : Command
    {

        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>M19 operator: read-only status of every operation (writes crescendarr/status.json and logs it).</summary>
    public sealed class CrescendarrOperatorStatusCommand : Command
    {
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>
    /// M19 operator dry run: compute whether an action is allowed against a FRESH host snapshot and, if so, a token bound
    /// to the operation ID, journal generation, action and snapshot digest. Changes nothing.
    /// Actions: register-placed, link-placed-row, salvage-lyrics, resolve.
    /// </summary>
    public sealed class CrescendarrProposeCommand : Command
    {
        public string OperationId { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>M19 operator approval: re-proposes from a fresh snapshot; applies only when the typed token still matches.</summary>
    public sealed class CrescendarrApproveCommand : Command
    {
        public string OperationId { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>W1: explicit operator re-initialization of a lost or unreadable journal store (phrase plus attestation).</summary>
    public sealed class CrescendarrReinitializeJournalCommand : Command
    {
        public string Confirmation { get; set; } = string.Empty;
        public string Attestation { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    /// <summary>All guard conditions, enforced at startup AND at the start of every command.</summary>
    public static class CrescendarrGuard
    {
        public const string OptInVariable = "CRESCENDARR_M17_OPT_IN";
        public const string RootVariable = "CRESCENDARR_M17_ROOT";
        public const string OptInValue = "DISPOSABLE_SYNTHETIC_ONLY";
        public const string ClientName = "Crescendarr Synthetic Blackhole";

        /// <summary>M21: only stock download clients whose name starts with this prefix are ever observed.</summary>
        public const string ClientNamePrefix = "Crescendarr Synthetic";
        private const string MarkerName = ".crescendarr-disposable-host";
        private const string MarkerText = "CRESCENDARR_DISPOSABLE_HOST_V1";

        /// <summary>True only on a marked disposable CI host (synthetic opt-in): enables test-only fault points.</summary>
        public static bool DisposableHost =>
            Environment.GetEnvironmentVariable(OptInVariable) == OptInValue && Environment.GetEnvironmentVariable("CI") == "true" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

#if ADDONLY_BUILD
        // RELEASE GUARD of the guarded manual Add-only flavor (docs/release-gates/addonly-beta.md section 2). The full writer
        // keeps the disposable-only guard below. Nothing runs unless ALL hold: the Crescendarr Connect entry exists and is
        // valid, Mode is not Disabled (the default), Add-only is explicitly enabled, the host is Linux with Lidarr 3.1.6.5079,
        // AppData is persistent local storage, the library root is exactly one Lidarr root folder reached without links, and
        // at least one download client and one absolute allowed download folder are approved.
        public const string SupportedLidarr = "3.1.6.5079";
        private static Func<CrescendarrSettings> _settings;
        private static Func<IEnumerable<string>> _rootFolders;
        private static string _appData;

        public static void Configure(NzbDrone.Core.Notifications.INotificationFactory notifications, NzbDrone.Common.EnvironmentInfo.IAppFolderInfo appFolder, IRootFolderService rootFolders)
        {
            _settings = () => CrescendarrConfiguration.Read(notifications, out _);
            _rootFolders = () => rootFolders.All().Select(r => Path.GetFullPath(r.Path).TrimEnd('/'));
            _appData = appFolder.AppDataFolder;
        }

        public static CrescendarrSettings ReleaseSettings => _settings?.Invoke();

        public static bool TryRoot(out string root, out string why) => TryRelease(_settings?.Invoke(), out root, out why);

        public static bool TryRelease(CrescendarrSettings s, out string root, out string why)
        {
            root = string.Empty;
            if (s == null) { why = "not configured (Settings > Connect > Crescendarr)"; return false; }
            if (s.Mode == (int)CrescendarrMode.Disabled) { why = "disabled (default)"; return false; }
            if (!s.EnableAddOnly) { why = "Add-only is not enabled (explicit operator opt-in required)"; return false; }
            if (!OperatingSystem.IsLinux()) { why = "only Linux hosts are supported"; return false; }
            if (NzbDrone.Common.EnvironmentInfo.BuildInfo.Version.ToString() != SupportedLidarr) { why = $"unsupported Lidarr version {NzbDrone.Common.EnvironmentInfo.BuildInfo.Version} (supported: {SupportedLidarr})"; return false; }
            if (string.IsNullOrEmpty(_appData) || !WriterReservation.IsSupportedLocalFileSystem(Disk.MountIdentity(_appData)?.Split('|')[0]))
            { why = "Lidarr's AppData must be on a supported persistent local filesystem (ext4, xfs, btrfs, zfs, ...)"; return false; }
            var library = s.LibraryRoot ?? string.Empty;
            if (!Path.IsPathFullyQualified(library)) { why = "the library root is not an absolute path"; return false; }
            var libraryFull = Path.GetFullPath(library).TrimEnd('/');
            if (Disk.Probe(libraryFull) != Disk.PathState.Directory || Disk.HasLinkInChain(libraryFull, "/")) { why = "the library root is not a reachable directory without links"; return false; }
            if (!(_rootFolders?.Invoke() ?? Enumerable.Empty<string>()).Contains(libraryFull, StringComparer.Ordinal)) { why = "the library root must be exactly one of Lidarr's root folders"; return false; }
            // Crescendarr's journal and staging live in <data root>/crescendarr: the data root CONTAINS the library root folder
            // (strict subfolder), so its own data is never inside a Lidarr root folder (stock scans never see staged copies).
            var data = s.DataRoot ?? string.Empty;
            if (!Path.IsPathFullyQualified(data)) { why = "the Crescendarr data root is not an absolute path"; return false; }
            var full = Path.GetFullPath(data).TrimEnd('/');
            if (Disk.Probe(full) != Disk.PathState.Directory || Disk.HasLinkInChain(full, "/")) { why = "the Crescendarr data root is not a reachable directory without links"; return false; }
            if (!Disk.IsUnder(full, libraryFull)) { why = "the library root must be a subfolder of the Crescendarr data root"; return false; }
            if ((_rootFolders?.Invoke() ?? Enumerable.Empty<string>()).Any(r => r == full || Disk.IsUnder(r, full) || Disk.IsUnder(r, Path.Combine(full, "crescendarr"))))
            { why = "Crescendarr's data folder (<data root>/crescendarr) must not be inside a Lidarr root folder"; return false; }
            if (!(s.ObservedClients ?? Array.Empty<int>()).Any()) { why = "no download client is approved"; return false; }
            var folders = CrescendarrSettings.ParseFolders(s.AllowedDownloadFolders);
            if (folders.Count == 0 || !folders.All(Path.IsPathFullyQualified)) { why = "no absolute allowed download folder is configured"; return false; }
            root = full;
            why = string.Empty;
            return true;
        }
#else
        public static bool TryRoot(out string root, out string why)
        {
            root = string.Empty;
            why = string.Empty;
            if (Environment.GetEnvironmentVariable(OptInVariable) != OptInValue) { why = "no disposable opt-in"; return false; }
            if (Environment.GetEnvironmentVariable("CI") != "true" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") { why = "not an ephemeral CI runner"; return false; }
            if (!OperatingSystem.IsLinux()) { why = "only the Linux disposable host is supported"; return false; }
            var raw = Environment.GetEnvironmentVariable(RootVariable) ?? string.Empty;
            if (!Path.IsPathFullyQualified(raw)) { why = "root is not absolute"; return false; }
            var full = Path.GetFullPath(raw).TrimEnd('/');
            var marker = Path.Combine(full, MarkerName);
            if (full.Length < 8 || !File.Exists(marker) || File.ReadAllText(marker).Trim() != MarkerText) { why = "marked disposable root missing"; return false; }
            if (Disk.HasLinkInChain(full, "/")) { why = "root traverses a symbolic link"; return false; }
            root = full;
            return true;
        }
#endif

        public static string RequireRoot()
        {
            if (!TryRoot(out var root, out var why)) throw new CrescendarrGuardException("Crescendarr is inert: " + why);
            return root;
        }

        /// <summary>Execution-time host checks: every configured location must live in the disposable root.</summary>
        public static void RequireHostConfined(string root, IRootFolderService rootFolders, IConfigService config)
        {
#if ADDONLY_BUILD
            // Release: the library root is one of Lidarr's root folders INSIDE the data root; the recycle bin is set; CDH off.
            var library = Path.GetFullPath(ReleaseSettings?.LibraryRoot ?? "/").TrimEnd('/');
            if (!rootFolders.All().Any(f => string.Equals(Path.GetFullPath(f.Path).TrimEnd('/'), library, StringComparison.Ordinal)) || !Disk.IsUnder(root, library))
                throw new CrescendarrGuardException("The configured library root is not one of Lidarr's root folders inside the Crescendarr data root.");
            if (string.IsNullOrWhiteSpace(config.RecycleBin)) throw new CrescendarrGuardException("The stock recycle bin must be set.");
            if (config.EnableCompletedDownloadHandling)
                throw new CrescendarrGuardException("Completed download handling must be OFF so stock never races Crescendarr.");
            return;
#endif
            foreach (var folder in rootFolders.All())
            {
                if (!Disk.IsUnder(root, Path.GetFullPath(folder.Path))) throw new CrescendarrGuardException("A root folder is outside the disposable root.");
            }

            if (!string.IsNullOrEmpty(config.RecycleBin) && !Disk.IsUnder(root, Path.GetFullPath(config.RecycleBin)))
                throw new CrescendarrGuardException("Recycle bin is outside the disposable root.");
            if (config.EnableCompletedDownloadHandling)
                throw new CrescendarrGuardException("Completed download handling must be OFF so stock never races Crescendarr.");
        }

        public static void Emit(Logger logger, string message)
        {
            var line = "CRESCENDARR " + message;
            Console.WriteLine(line);
            logger.Info(line);
        }
    }

    /// <summary>Observe-only at startup. It never writes, never pushes commands.</summary>
    public sealed class CrescendarrStartup : IHandle<ApplicationStartedEvent>
    {
        private readonly IDownloadClientFactory _clients;
        private readonly IConfigService _config;
        private readonly Logger _logger;

        public CrescendarrStartup(IDownloadClientFactory clients, IConfigService config, NzbDrone.Core.Notifications.INotificationFactory notifications,
            NzbDrone.Common.EnvironmentInfo.IAppFolderInfo appFolder, IRootFolderService rootFolders, Logger logger)
        {
#if ADDONLY_BUILD
            CrescendarrGuard.Configure(notifications, appFolder, rootFolders);
#endif
            _clients = clients;
            _config = config;
            _logger = logger;
        }

        public void Handle(ApplicationStartedEvent message)
        {
#if ADDONLY_BUILD
            CrescendarrGuard.Emit(_logger, "WRITER_BUILD_READY flavor=\"guarded manual Add-only\" replace=impossible recycle=impossible automatic=impossible");
            if (!CrescendarrGuard.TryRoot(out var configuredRoot, out var inert))
            {
                // Safe default: loaded, but no writer action until the operator configures and enables Add-only.
                CrescendarrGuard.Emit(_logger, $"READY configured=false reason=\"{inert}\"");
                return;
            }

            CrescendarrGuard.Emit(_logger, $"READY configured=true root={configuredRoot} cdh={_config.EnableCompletedDownloadHandling}");
            return;
#endif
            if (!CrescendarrGuard.TryRoot(out var root, out var why))
            {
                CrescendarrGuard.Emit(_logger, $"INERT reason=\"{why}\"");
                return;
            }

            var clients = _clients.DownloadHandlingEnabled().Count(c => c is UsenetBlackhole && c.Definition.Name == CrescendarrGuard.ClientName);
            CrescendarrGuard.Emit(_logger, $"READY root={root} cdh={_config.EnableCompletedDownloadHandling} syntheticClients={clients} " +
                $"assembly={typeof(CrescendarrStartup).Assembly.GetName().Name}");
        }
    }
}
