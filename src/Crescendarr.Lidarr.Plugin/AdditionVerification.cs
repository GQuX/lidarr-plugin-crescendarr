// M32: metadata-aware verification of a newly ADDED file (docs/architecture/addonly-metadata-verification.md).
// Stock v3.1.6.5079 ImportApprovedTracks -> UpgradeMediaFileService.UpgradeTrackFile MOVES the new file and then calls
// AudioTagService.WriteTags(trackFile, newDownload: true), which rewrites its tags when "Write Audio Tags" is NewFiles, AllFiles
// or Sync (default No; EmbedCoverArt and ScrubAudioTags act inside it). Only then does CreateAfterTrackImport run (Crescendarr's
// post-move boundary, ImportBoundary.cs), followed by the row insert and the link. So the added file's whole-file hash
// legitimately differs from the verified incoming copy. Two pieces of evidence make it provable again, without weakening any
// other check:
//   1. addition-evidence.json, written BEFORE the journal is published: the exact audio payload identity of every staged
//      incoming file (AudioPayload, MP3 and FLAC only), bound to that file's whole-file hash.
//   2. boundary-<track>.json (since M18): the whole-file hash the stock importer left at the destination, recorded on the
//      importing thread after the tag write and before the row insert.
// An operation recorded before (1) existed derives the payload identity from a file whose whole-file hash equals the bound
// incoming content (the staged copy, or the untouched completed download named in operation.json). Nothing here writes to the
// library, the download or Lidarr's database.
#if !CRESCENDARR_AUDIT_BUILD
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Journal;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    internal static class AdditionEvidenceRecord
    {
        public const string FileName = "addition-evidence.json";
        public const int Schema = 1;
        private const long MaxBytes = 1024 * 1024;
        private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        public sealed record Entry(int TrackId, string IncomingSha256, long IncomingLength, string Container, string PayloadSha256, long PayloadLength, string Problem);

        private sealed record Document(string OperationId, int Schema, List<Entry> Additions);

        /// <summary>The payload identity of a file on disk; a problem (never an identity) for unsupported or malformed files.</summary>
        public static AudioPayloadResult MeasureFile(string path)
        {
            if (AudioPayload.ContainerFor(path) is not { } container)
                return new AudioPayloadResult(null, $"{Path.GetExtension(path)} has no metadata-independent audio identity (supported: .mp3, .flac)");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            return AudioPayload.Measure(stream, container);
        }

        public static void Write(string opRoot, string operationId, IEnumerable<(AdditionBinding Binding, AudioPayloadResult Payload)> additions)
        {
            var entries = additions.Select(x => new Entry(x.Binding.TrackId, x.Binding.Incoming.Sha256, x.Binding.Incoming.Length,
                x.Payload.Payload?.Container.ToString(), x.Payload.Payload?.Sha256, x.Payload.Payload?.Length ?? 0, x.Payload.Problem)).ToList();
            Disk.WriteDurable(Path.Combine(opRoot, FileName), JsonSerializer.Serialize(new Document(operationId, Schema, entries), new JsonSerializerOptions { WriteIndented = true }), replace: false);
        }

        /// <summary>
        /// The recorded payload identity per addition. Strict: the record must name this operation, and an entry counts only when it
        /// is bound to EXACTLY the addition's incoming content and names the container of its destination. Anything else is ignored
        /// (the addition then has no recorded evidence), never trusted.
        /// </summary>
        public static Dictionary<int, AudioPayloadId> Read(string opRoot, string operationId, OperationManifest manifest)
        {
            var result = new Dictionary<int, AudioPayloadId>();
            var path = Path.Combine(opRoot, FileName);
            if (Disk.Probe(path) != Disk.PathState.File || !JournalRoot.TryReadBounded(path, MaxBytes, out var text, out _)) return result;
            Document document;
            try
            {
                document = JsonSerializer.Deserialize<Document>(text!);
            }
            catch (JsonException)
            {
                return result;
            }

            if (document == null || document.OperationId != operationId || document.Schema != Schema || document.Additions == null) return result;
            foreach (var a in manifest.Binding.Additions)
            {
                var matches = document.Additions.Where(e => e != null && e.TrackId == a.TrackId).ToList();
                if (matches.Count != 1) continue;
                var e = matches[0];
                if (e.IncomingSha256 != a.Incoming.Sha256 || e.IncomingLength != a.Incoming.Length) continue;
                if (e.PayloadSha256 == null || !Hex64.IsMatch(e.PayloadSha256) || e.PayloadLength <= 0) continue;
                if (!Enum.TryParse<AudioContainer>(e.Container, out var container) || AudioPayload.ContainerFor(a.DestinationPath) != container) continue;
                result[a.TrackId] = new AudioPayloadId(container, e.PayloadSha256, e.PayloadLength);
            }

            return result;
        }

        /// <summary>The whole-file hash the stock importer left at the destination (post-move boundary record), or null.</summary>
        public static string NativeResult(string opRoot, AdditionBinding a)
        {
            var path = Path.Combine(opRoot, $"boundary-{a.TrackId}.json");
            if (Disk.Probe(path) != Disk.PathState.File || !JournalRoot.TryReadBounded(path, 64 * 1024, out var text, out _)) return null;
            try
            {
                using var document = JsonDocument.Parse(text!);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                bool Is(string name, string value) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == value;
                if (!Is("kind", "add") || !Is("path", a.DestinationPath)) return null;
                if (!root.TryGetProperty("trackId", out var track) || track.ValueKind != JsonValueKind.Number || track.GetInt32() != a.TrackId) return null;
                if (!root.TryGetProperty("placed", out var placed) || placed.ValueKind != JsonValueKind.True) return null;
                return root.TryGetProperty("placedSha", out var sha) && sha.ValueKind == JsonValueKind.String && Hex64.IsMatch(sha.GetString() ?? string.Empty) ? sha.GetString() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    internal sealed partial class OperationContext
    {
        /// <summary>operation.json: the completed download folder and its candidate hashes (key = staged file name).</summary>
        public string DownloadFolder;
        public Dictionary<string, string> Candidates;

        /// <summary>Per addition: the incoming payload identity (null when none can be given) and where it came from. Computed once.</summary>
        public Dictionary<int, (AudioPayloadId Payload, string Source)> IncomingPayloads;
    }

    public sealed partial class CrescendarrImportExecutor
    {
        /// <summary>
        /// The evidence every reconciliation of this operation uses for its additions: the incoming payload identity (recorded, else
        /// derived once from a whole-file-verified copy of the incoming bytes) and the post-move boundary's native result (re-read
        /// each time: it is written during the native add).
        /// </summary>
        private static ImmutableDictionary<int, AdditionEvidence> AdditionEvidenceFor(OperationContext context, OperationManifest manifest, Func<AdditionBinding, bool> needed = null)
        {
            if (context.IncomingPayloads == null)
            {
                context.IncomingPayloads = new Dictionary<int, (AudioPayloadId, string)>();
                foreach (var (trackId, payload) in AdditionEvidenceRecord.Read(context.OperationRoot, context.OperationId, manifest))
                    context.IncomingPayloads[trackId] = (payload, "recorded before the operation was published");
            }

            var evidence = ImmutableDictionary.CreateBuilder<int, AdditionEvidence>();
            foreach (var a in manifest.Binding.Additions)
            {
                // A derived identity costs a full read of the incoming copy: only when a destination differs from the incoming bytes.
                if (!context.IncomingPayloads.ContainsKey(a.TrackId) && (needed == null || needed(a))) context.IncomingPayloads[a.TrackId] = DerivedPayload(context, a);
                var (payload, source) = context.IncomingPayloads.TryGetValue(a.TrackId, out var known) ? known : (null, "none");
                var native = AdditionEvidenceRecord.NativeResult(context.OperationRoot, a);
                if (payload != null || native != null) evidence[a.TrackId] = new AdditionEvidence(payload, native, source);
            }

            return evidence.ToImmutable();
        }

        /// <summary>
        /// Operations recorded before addition-evidence.json existed: the payload identity of a file whose WHOLE-FILE hash and length
        /// equal the bound incoming content right now, so its payload IS the incoming payload. The staged copy (if still present), else
        /// the completed download's own file named in operation.json. Read-only.
        /// </summary>
        private static (AudioPayloadId, string) DerivedPayload(OperationContext context, AdditionBinding a)
        {
            var key = Path.GetFileName(a.IncomingPath);
            var copies = new List<(string Path, string Source)> { (a.IncomingPath, "derived from the whole-file-verified staged copy") };
            if (context.DownloadFolder != null && context.Candidates != null && context.Candidates.TryGetValue(key, out var sha) && sha == a.Incoming.Sha256)
                copies.Add((Path.Combine(context.DownloadFolder, key), "derived from the whole-file-verified completed download"));
            foreach (var (path, source) in copies)
            {
                try
                {
                    if (!Disk.IsRegularFile(context.Root, path) || new FileInfo(path).Length != a.Incoming.Length || Disk.Sha(path) != a.Incoming.Sha256) continue;
                    var measured = AdditionEvidenceRecord.MeasureFile(path);
                    // The file must still be exactly the incoming bytes after it was measured.
                    if (measured.Payload != null && Disk.Sha(path) == a.Incoming.Sha256) return (measured.Payload, source);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // An unreadable copy proves nothing; try the next one.
                }
            }

            return (null, "no whole-file-verified copy of the incoming bytes is available");
        }

        /// <summary>
        /// Adds the measured payload identity to an addition destination whose whole-file hash differs from the incoming content.
        /// The file must hash the same before and after the measurement (the identity describes exactly the observed bytes).
        /// </summary>
        private static FileObservation WithPayload(string path, FileObservation observed, AdditionBinding a, AdditionEvidence evidence)
        {
            if (!observed.Exists || observed.Escapes || observed.Sha256 == null || observed.Is(a.Incoming) || evidence?.IncomingPayload == null) return observed;
            var measured = AdditionEvidenceRecord.MeasureFile(path);
            return measured.Payload != null && Disk.Sha(path) == observed.Sha256 ? observed with { Payload = measured.Payload } : observed;
        }

        /// <summary>How one addition's destination relates to its incoming content right now (reporting and postconditions).</summary>
        private static (AdditionContentState State, AdditionEvidence Evidence) AdditionContentNow(OperationContext context, OperationManifest manifest, AdditionBinding a)
        {
            var evidence = AdditionEvidenceFor(context, manifest, x => x.TrackId == a.TrackId);
            evidence.TryGetValue(a.TrackId, out var mine);
            var path = a.DestinationPath;
            FileObservation observed;
            if (!Disk.IsRegularFile(context.Root, path)) observed = File.Exists(path) ? new FileObservation(true, null, null, true) : FileObservation.Absent;
            else observed = WithPayload(path, new FileObservation(true, new FileInfo(path).Length, Disk.Sha(path), false), a, mine);
            var fs = new FilesystemSnapshot(true, ImmutableDictionary<string, FileObservation>.Empty.Add(path, observed)) { Additions = evidence };
            return (Reconciler.AdditionContent(a, observed, fs), mine);
        }

        /// <summary>True when the destination holds the incoming audio: exact bytes, or a verified metadata-only change.</summary>
        private static bool AdditionContentVerified(OperationContext context, AdditionBinding a) =>
            AdditionContentNow(context, context.Manifest, a).State is AdditionContentState.IncomingBytes or AdditionContentState.MetadataOnlyChange;

        /// <summary>register-placed / link-placed-row: an addition's placed file by the M32 contract, a replacement's by exact bytes.</summary>
        private static bool PlacedContentVerified(OperationContext context, OperationManifest manifest, int trackId, string destination, ContentId incoming) =>
            manifest.IsAddition(trackId)
                ? AdditionContentNow(context, manifest, manifest.AdditionBindingFor(trackId)).State is AdditionContentState.IncomingBytes or AdditionContentState.MetadataOnlyChange
                : Disk.Sha(destination) == incoming.Sha256;

        /// <summary>The staged incoming copy's payload identity, only if the copy is still exactly the bound bytes afterwards.</summary>
        private static AudioPayloadResult MeasureIncoming(AdditionBinding a)
        {
            var measured = AdditionEvidenceRecord.MeasureFile(a.IncomingPath);
            return measured.Payload == null || Disk.Sha(a.IncomingPath) == a.Incoming.Sha256
                ? measured
                : new AudioPayloadResult(null, "the staged copy changed while it was measured");
        }

        /// <summary>
        /// Operator-approved register-placed: stock's ExistingFile import rewrites the tags of the placed file when "Write Audio Tags"
        /// is AllFiles or Sync. When it did, and the audio payload is still EXACTLY the incoming one, the new bytes become the recorded
        /// native result for this addition (the same record the post-move boundary writes); otherwise nothing is recorded and the
        /// postcondition fails.
        /// </summary>
        private void RecordRetaggedPlacement(OperationContext context, AdditionBinding a, string placedSha)
        {
            try
            {
                if (!Disk.IsRegularFile(context.Root, a.DestinationPath)) return;
                var now = Disk.Sha(a.DestinationPath);
                if (now == placedSha) return;
                var incoming = AdditionEvidenceFor(context, context.Manifest).TryGetValue(a.TrackId, out var e) ? e.IncomingPayload : null;
                var measured = AdditionEvidenceRecord.MeasureFile(a.DestinationPath);
                if (incoming == null || measured.Payload != incoming || Disk.Sha(a.DestinationPath) != now) return;
                Disk.WriteDurable(Path.Combine(context.OperationRoot, $"boundary-{a.TrackId}.json"), JsonSerializer.Serialize(new
                {
                    boundary = "register-placed (stock rewrote the tags of the existing file)", kind = "add", trackId = a.TrackId, rowId = 0, path = a.DestinationPath,
                    placed = true, placedSha = now, previousSha = placedSha
                }), replace: true);
                CrescendarrGuard.Emit(_logger, $"REGISTER_PLACED_RETAGGED track={a.TrackId} payloadUnchanged=true previous={placedSha[..12]} now={now[..12]}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                CrescendarrGuard.Emit(_logger, "REGISTER_PLACED_RETAG_UNREADABLE " + error.GetType().Name);
            }
        }

        /// <summary>A file was placed or linked for this addition (whatever its content): never "nothing added".</summary>
        private bool AdditionPlaced(OperationContext context, AdditionBinding a)
        {
            try
            {
                return File.Exists(a.DestinationPath) || _tracks.GetTrack(a.TrackId).TrackFileId > 0 ||
                       _mediaFiles.GetFileWithPath(new List<string> { a.DestinationPath }).Count > 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return true;   // unknown is never reported as "nothing added"
            }
        }

        /// <summary>Review summary: what is known about an added file's content, and on which evidence.</summary>
        private static object ContentSummary(OperationContext context, AdditionBinding a)
        {
            try
            {
                var (state, evidence) = AdditionContentNow(context, context.Manifest, a);
                return new
                {
                    state = state.ToString(),
                    meaning = state switch
                    {
                        AdditionContentState.IncomingBytes => "exactly the verified incoming bytes",
                        AdditionContentState.MetadataOnlyChange => "the same audio payload as the verified incoming bytes; only metadata (tags) differ, as written by Lidarr",
                        AdditionContentState.Absent => "no file at the destination",
                        _ => "a file is present, but it is NOT proven to hold the incoming audio",
                    },
                    incomingPayload = evidence?.IncomingPayload, evidenceSource = evidence?.Source, nativeResultSha = evidence?.NativeResultSha256,
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new { state = "Unreadable", meaning = error.GetType().Name };
            }
        }

        /// <summary>M32 dry run of "reverify" against the FRESH snapshot the proposal digests (changes nothing).</summary>
        private void ProposeReverify(OperationContext context, string state, HostSnapshot host, FilesystemSnapshot fs, Proposal p)
        {
            if (state != RequiresReview)
            {
                p.Reasons.Add($"operation is {state}; only a RequiresReview operation can be re-verified");
                return;
            }

            if (!context.AddOnly)
            {
                p.Reasons.Add("only an Add-only operation can be re-verified");
                return;
            }

            var plan = Reconciler.Reverify(context.Manifest, host, fs, OperationRecords.OutcomeDetail(context.OperationRoot));
            p.Reasons.AddRange(plan.Problems);
            if (plan.Allowed && AlbumPreferenceProblem(context) is { } preference) p.Reasons.Add("add-only: " + preference);
            if (!plan.Allowed || p.Reasons.Count > 0) return;
            p.Allowed = true;
            p.Reverify = plan;
            foreach (var a in context.Manifest.Binding.Additions)
            {
                fs.Additions.TryGetValue(a.TrackId, out var evidence);
                p.Plan.Add($"record addition {a.TrackId} at row {plan.Rows[a.TrackId]}: {Reconciler.AdditionContent(a, fs.Files[a.DestinationPath], fs)}" +
                           $" (incoming payload evidence: {evidence?.Source ?? "not needed"}; native result recorded: {evidence?.NativeResultSha256 != null})");
            }

            p.Plan.Add($"complete the journal (generation {plan.Completed!.Generation}) and write {OperationRecords.ReverifiedFile}; " +
                       "change NO file, row, lyric, edition, download or setting; the download is not settled");
        }

        /// <summary>M32 "reverify", applied only with a token that matches the fresh proposal.</summary>
        private void ApplyReverify(OperationContext context, Proposal fresh)
        {
            var plan = fresh.Reverify;
            if (plan?.Completed == null) return;
            // The added file and every protected file must be on the server before the operation is recorded complete (M23).
            if (DurabilityBarrier(context, plan.Completed) is { } unsynced)
            {
                Audit(context, "REJECTED action=reverify reason=" + unsynced);
                CrescendarrGuard.Emit(_logger, $"APPROVAL_REJECTED op={context.OperationId} action=reverify reason=\"{unsynced}\"");
                return;
            }

            if (context.Manifest.Status != OperationStatus.Completed)
            {
                Save(context.OperationRoot, plan.Completed);
                context.Manifest = plan.Completed;
            }

            var additions = plan.Completed.Binding.Additions
                .Select(a => new { a.TrackId, trackFileId = plan.Rows[a.TrackId], path = a.DestinationPath, content = ContentSummary(context, a) }).ToList();
            Disk.WriteDurable(Path.Combine(context.OperationRoot, OperationRecords.ReverifiedFile), JsonSerializer.Serialize(new
            {
                operationId = context.OperationId, verifiedBy = "operator", action = "reverify", journalGeneration = plan.Completed.Generation,
                snapshotDigest = fresh.Digest, previousOutcome = "RequiresReview", reviewReasons = plan.Completed.ReviewReasons, importCompleted = true,
                downloadSettled = false,
                meaning = "The operation was reviewed only because an added file's bytes differed from the incoming copy. Re-verified: every added file " +
                          "holds the incoming audio (exact bytes, or the same audio payload with only metadata written by Lidarr), every protected file, " +
                          "lyric, row and the edition are unchanged. Nothing was changed by this re-verification. The download is NOT settled.",
                additions, utc = DateTime.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }), replace: false);
            RecordReverifiedApprovals(context);
            var added = string.Join(",", plan.Rows.Keys);
            CrescendarrGuard.Emit(_logger, $"APPROVAL_APPLIED op={context.OperationId} action=reverify journalGeneration={plan.Completed.Generation} additions=[{added}] mutations=journal-only");
            CrescendarrGuard.Emit(_logger, $"ADD_ONLY_RESULT op={context.OperationId} outcome={Completed} added=[{added}] addedUnverified=[] notAdded=[] replaced=0 state=Completed verifiedAfterReview=true");
            Audit(context, $"APPLIED action=reverify generation={plan.Completed.Generation}");
        }

        /// <summary>An approval whose import created this operation now ended Completed: recorded, so System > Status says so.</summary>
        private void RecordReverifiedApprovals(OperationContext context)
        {
            try
            {
                using var operation = JsonDocument.Parse(File.ReadAllText(Path.Combine(context.OperationRoot, "operation.json")));
                var planId = operation.RootElement.GetProperty("planId").GetString();
                var appData = _appFolder.AppDataFolder;
                foreach (var latest in ReadApprovalOutcomes(appData).Where(o => o.PlanId == planId).GroupBy(o => o.Code).Select(g => g.Last())
                             .Where(o => o.Outcome == ApprovalOutcomes.OperationCreated).ToList())
                {
                    AppendApprovalOutcome(appData, new ApprovalOutcome(latest.Code, planId, ApprovalOutcomes.Completed,
                        "re-verified after review: the added file holds the incoming audio", DateTime.UtcNow));
                    CrescendarrGuard.Emit(_logger, $"APPROVAL_OUTCOME code={latest.Code} outcome={ApprovalOutcomes.Completed} reason=\"re-verified after review\"");
                }
            }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                CrescendarrGuard.Emit(_logger, "APPROVAL_OUTCOME_UNRECORDED " + error.GetType().Name);
            }
        }

        /// <summary>
        /// Before any change: when stock will rewrite tags of newly imported files, an addition is provable afterwards only if its
        /// container has a payload identity. Null when every addition can be verified.
        /// </summary>
        internal static string TagWritingProblem(NzbDrone.Core.Configuration.IConfigService config, IEnumerable<(string Name, AudioPayloadResult Payload)> additions)
        {
            if (config.WriteAudioTags == NzbDrone.Core.Configuration.WriteAudioTagsType.No) return null;
            var unverifiable = additions.Where(a => a.Payload.Payload == null).Select(a => $"{a.Name} ({a.Payload.Problem})").ToList();
            return unverifiable.Count == 0 ? null
                : $"TAGS_UNVERIFIABLE: Lidarr's \"Write Audio Tags\" is {config.WriteAudioTags}, so Lidarr rewrites the tags of a newly imported file, and " +
                  $"{string.Join("; ", unverifiable)} has no metadata-independent audio identity; the import could not be proven afterwards, so it is not offered " +
                  "(supported: MP3, FLAC; or set Write Audio Tags to No)";
        }
    }
}
#endif
