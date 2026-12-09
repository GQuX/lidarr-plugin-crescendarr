using System.Collections.Immutable;

namespace Crescendarr.Core.Journal;

/// <summary>
/// Pure, fail-closed transitions. Every method returns a new manifest with
/// <see cref="OperationManifest.Generation"/> incremented, or throws
/// <see cref="JournalTransitionException"/>. Rules:
/// <list type="bullet">
/// <item>at most one step is in flight across the whole operation (per-album serialization);</item>
/// <item>phases only advance one step, and only by completing the declared in-flight step;</item>
/// <item>no lyric detach or native upgrade may be declared until every track's backup is verified;</item>
/// <item>a RequiresReview or Completed operation accepts no further transitions, except the operator-approved
/// <see cref="CompleteReverified"/> (M32) from RequiresReview to Completed.</item>
/// </list>
/// </summary>
public static class JournalEngine
{
    public const int MaxInterruptedAttempts = 3;
    public const int MaxReviewReasons = 32;
    public const int MaxReasonLength = 256;

    public static OperationManifest Begin(OperationBinding binding)
    {
        var errors = JournalValidation.Validate(binding);
        if (!errors.IsEmpty) throw new JournalTransitionException("Invalid binding: " + string.Join(" ", errors));
        var progress = binding.Tracks
            .Select(t => new TrackProgress(t.TrackId, TrackPhase.Planned, null, 0, null, null))
            .ToImmutableArray();
        var additions = binding.Additions
            .Select(a => new AdditionProgress(a.TrackId, AdditionPhase.Planned, false, 0, null))
            .ToImmutableArray();
        return new OperationManifest(1, OperationStatus.Active, ImmutableArray<string>.Empty, binding, JournalCodec.BindingDigest(binding), progress)
        {
            Additions = additions,
        };
    }

    public static TrackPhase FinalPhase(TrackBinding track) => track.Lyric is null ? TrackPhase.Upgraded : TrackPhase.LyricRelinked;

    public static bool AllBackupsVerified(OperationManifest manifest) =>
        manifest.Progress.All(p => p.Phase >= TrackPhase.BackupVerified);

    public static bool IsFinal(OperationManifest manifest, int trackId) =>
        manifest.ProgressFor(trackId).Phase == FinalPhase(manifest.BindingFor(trackId));

    /// <summary>Every replacement reached its final phase (additions only start after this).</summary>
    public static bool AllUpgradesFinal(OperationManifest manifest) => manifest.Binding.Tracks.All(t => IsFinal(manifest, t.TrackId));

    /// <summary>Every replacement final and every addition observed added: all bound album audio is linked.</summary>
    public static bool AllAudioFinal(OperationManifest manifest) =>
        AllUpgradesFinal(manifest) && manifest.Additions.All(a => a.Phase == AdditionPhase.Added) && !manifest.AnyInFlight;

    /// <summary>The next addition that may be declared, or null. Additions run one at a time after every upgrade is final.</summary>
    public static int? NextAddition(OperationManifest manifest)
    {
        if (manifest.Status != OperationStatus.Active || manifest.AnyInFlight || !AllUpgradesFinal(manifest)) return null;
        return manifest.Additions.FirstOrDefault(a => a.Phase == AdditionPhase.Planned)?.TrackId;
    }

    public static OperationManifest MarkAdditionInFlight(OperationManifest manifest, int trackId)
    {
        RequireActive(manifest);
        var progress = FindAddition(manifest, trackId);
        if (manifest.AnyInFlight) throw new JournalTransitionException("Another step is already in flight.");
        if (!AllUpgradesFinal(manifest)) throw new JournalTransitionException("Additions start only after every replacement is final.");
        if (progress.Phase != AdditionPhase.Planned) throw new JournalTransitionException($"Addition {trackId} is already {progress.Phase}.");
        return ReplaceAddition(manifest, progress with { InFlight = true });
    }

    public static OperationManifest MarkAdditionDone(OperationManifest manifest, int trackId, int? newTrackFileId)
    {
        RequireActive(manifest);
        var progress = FindAddition(manifest, trackId);
        if (!progress.InFlight) throw new JournalTransitionException($"Addition {trackId} was not declared in flight.");
        if (newTrackFileId is not > 0 || manifest.Binding.Tracks.Any(t => t.OriginalTrackFileId == newTrackFileId || manifest.ProgressFor(t.TrackId).ObservedOriginalTrackFileId == newTrackFileId) ||
            manifest.Binding.Kept.Any(k => k.TrackFileId == newTrackFileId))
            throw new JournalTransitionException($"Addition {trackId}: must record a fresh, positive track-file ID.");
        if (manifest.Progress.Any(p => p.NewTrackFileId == newTrackFileId) || manifest.Additions.Any(a => a.TrackId != trackId && a.NewTrackFileId == newTrackFileId))
            throw new JournalTransitionException($"Addition {trackId}: track-file ID {newTrackFileId} is already recorded for another track.");
        return ReplaceAddition(manifest, progress with { Phase = AdditionPhase.Added, InFlight = false, NewTrackFileId = newTrackFileId });
    }

    /// <summary>The current row ID that holds a replacement's ORIGINAL file: the latest rebase evidence, else the bound ID.</summary>
    public static int EffectiveOriginal(OperationManifest manifest, TrackBinding track) =>
        manifest.ProgressFor(track.TrackId).ObservedOriginalTrackFileId ?? track.OriginalTrackFileId;

    /// <summary>
    /// M19: record that a host rescan replaced the original row of a replacement whose native step never started.
    /// Only evidence is added; the binding (and its digest) never changes.
    /// </summary>
    public static OperationManifest RecordOriginalRebase(OperationManifest manifest, int trackId, int observedTrackFileId)
    {
        RequireActive(manifest);
        var progress = Find(manifest, trackId);
        var track = manifest.BindingFor(trackId);
        if (progress.InFlight is not null) throw new JournalTransitionException($"Track {trackId}: cannot rebase while {progress.InFlight} is in flight.");
        if (progress.Phase >= TrackPhase.Upgraded) throw new JournalTransitionException($"Track {trackId}: already upgraded; its original no longer exists.");
        if (observedTrackFileId <= 0 || observedTrackFileId == EffectiveOriginal(manifest, track) || UsedElsewhere(manifest, trackId, observedTrackFileId))
            throw new JournalTransitionException($"Track {trackId}: rebase must record a different, unused, positive track-file ID.");
        return Replace(manifest, progress with { ObservedOriginalTrackFileId = observedTrackFileId });
    }

    private static bool UsedElsewhere(OperationManifest m, int trackId, int id) =>
        m.Binding.Tracks.Any(t => t.TrackId != trackId && (t.OriginalTrackFileId == id || m.ProgressFor(t.TrackId).ObservedOriginalTrackFileId == id)) ||
        m.Binding.Kept.Any(k => k.TrackFileId == id) || m.Progress.Any(p => p.NewTrackFileId == id) || m.Additions.Any(a => a.NewTrackFileId == id);

    public static OperationManifest AbandonAddition(OperationManifest manifest, int trackId)
    {
        RequireActive(manifest);
        var progress = FindAddition(manifest, trackId);
        if (!progress.InFlight) throw new JournalTransitionException($"Addition {trackId} is not in flight.");
        var attempts = progress.InterruptedAttempts + 1;
        var cleared = ReplaceAddition(manifest, progress with { InFlight = false, InterruptedAttempts = attempts });
        return attempts > MaxInterruptedAttempts ? MarkReview(cleared, $"Addition {trackId}: interrupted {attempts} times.") : cleared;
    }

    /// <summary>Which step may be declared next for a track, or null when none.</summary>
    public static JournalStep? NextStep(OperationManifest manifest, int trackId)
    {
        var track = manifest.BindingFor(trackId);
        var progress = manifest.ProgressFor(trackId);
        return progress.Phase switch
        {
            TrackPhase.Planned => JournalStep.CopyBackup,
            TrackPhase.BackupVerified when !AllBackupsVerified(manifest) => null,
            TrackPhase.BackupVerified => track.Lyric is null ? JournalStep.NativeUpgrade : JournalStep.DetachLyric,
            TrackPhase.LyricDetached => JournalStep.NativeUpgrade,
            TrackPhase.Upgraded when track.Lyric is not null => JournalStep.RelinkLyric,
            _ => null,
        };
    }

    public static OperationManifest MarkInFlight(OperationManifest manifest, int trackId, JournalStep step)
    {
        RequireActive(manifest);
        var progress = Find(manifest, trackId);
        if (manifest.InFlightTrack is { } busy)
            throw new JournalTransitionException($"Track {busy.TrackId} already has {busy.InFlight} in flight.");
        if (manifest.InFlightAddition is { } adding)
            throw new JournalTransitionException($"Addition {adding.TrackId} is in flight.");
        if (NextStep(manifest, trackId) != step)
            throw new JournalTransitionException($"Step {step} is not allowed for track {trackId} in phase {progress.Phase}.");
        return Replace(manifest, progress with { InFlight = step });
    }

    public static OperationManifest MarkDone(OperationManifest manifest, int trackId, JournalStep step, int? newTrackFileId = null, int? newLyricFileId = null)
    {
        RequireActive(manifest);
        var progress = Find(manifest, trackId);
        var track = manifest.BindingFor(trackId);
        if (progress.InFlight != step) throw new JournalTransitionException($"Step {step} was not declared in flight for track {trackId}.");

        var next = step switch
        {
            JournalStep.CopyBackup => progress with { Phase = TrackPhase.BackupVerified },
            JournalStep.DetachLyric => progress with { Phase = TrackPhase.LyricDetached },
            JournalStep.NativeUpgrade => progress with { Phase = TrackPhase.Upgraded, NewTrackFileId = RequireFreshTrackFileId(manifest, track, newTrackFileId) },
            JournalStep.RelinkLyric => progress with { Phase = TrackPhase.LyricRelinked, NewLyricFileId = RequireFreshLyricId(track, newLyricFileId) },
            _ => throw new JournalTransitionException("Unknown step."),
        };

        return Replace(manifest, next with { InFlight = null });
    }

    /// <summary>
    /// Clears an in-flight declaration after reconciliation proved by observation that the step
    /// had no effect. Bounded: repeated interruptions escalate to review.
    /// </summary>
    public static OperationManifest AbandonInFlight(OperationManifest manifest, int trackId, JournalStep step)
    {
        RequireActive(manifest);
        var progress = Find(manifest, trackId);
        if (progress.InFlight != step) throw new JournalTransitionException($"Step {step} is not in flight for track {trackId}.");
        var attempts = progress.InterruptedAttempts + 1;
        var cleared = Replace(manifest, progress with { InFlight = null, InterruptedAttempts = attempts });
        return attempts > MaxInterruptedAttempts
            ? MarkReview(cleared, $"Track {trackId}: {step} interrupted {attempts} times.")
            : cleared;
    }

    public static OperationManifest MarkReview(OperationManifest manifest, string reason)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Status == OperationStatus.Completed) throw new JournalTransitionException("A completed operation cannot be reopened for review.");
        var clean = Sanitize(reason);
        var reasons = manifest.ReviewReasons.Contains(clean) || manifest.ReviewReasons.Length >= MaxReviewReasons
            ? manifest.ReviewReasons
            : manifest.ReviewReasons.Add(clean);
        if (manifest.Status == OperationStatus.RequiresReview && reasons == manifest.ReviewReasons) return manifest;
        return manifest with { Generation = manifest.Generation + 1, Status = OperationStatus.RequiresReview, ReviewReasons = reasons };
    }

    public static OperationManifest Complete(OperationManifest manifest)
    {
        RequireActive(manifest);
        if (manifest.AnyInFlight) throw new JournalTransitionException("A step is still in flight.");
        if (!manifest.Binding.Tracks.All(t => IsFinal(manifest, t.TrackId))) throw new JournalTransitionException("Not every track reached its final phase.");
        if (manifest.Additions.Any(a => a.Phase != AdditionPhase.Added)) throw new JournalTransitionException("Not every addition was observed added.");
        return manifest with { Generation = manifest.Generation + 1, Status = OperationStatus.Completed };
    }

    /// <summary>
    /// M32: the ONLY transition out of RequiresReview. An operator-approved re-verification (Reconciler.Reverify) proved that every
    /// started addition of an Add-only operation (no replacements) is complete under the metadata-aware contract. Records each
    /// in-flight addition at its observed row (the same freshness rules as <see cref="MarkAdditionDone"/>) and completes, in ONE
    /// generation. The review reasons stay as history. Every addition must end Added; nothing else changes.
    /// </summary>
    public static OperationManifest CompleteReverified(OperationManifest manifest, IReadOnlyDictionary<int, int> observedRows)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(observedRows);
        if (manifest.Status != OperationStatus.RequiresReview) throw new JournalTransitionException($"Operation is {manifest.Status}; only a reviewed operation can be re-verified.");
        if (!manifest.Binding.Tracks.IsEmpty) throw new JournalTransitionException("Only an Add-only operation (no replacements) can be re-verified.");
        if (manifest.Additions.Any(a => a.Phase != AdditionPhase.Added && !a.InFlight)) throw new JournalTransitionException("An addition never started; re-verification never imports.");
        var active = manifest with { Status = OperationStatus.Active };
        foreach (var a in manifest.Additions.Where(a => a.InFlight))
        {
            if (!observedRows.TryGetValue(a.TrackId, out var row)) throw new JournalTransitionException($"Addition {a.TrackId}: no observed row.");
            active = MarkAdditionDone(active, a.TrackId, row);
        }

        if (observedRows.Keys.Any(id => !manifest.Additions.Any(a => a.TrackId == id && a.InFlight)))
            throw new JournalTransitionException("A row was supplied for an addition that is not in flight.");
        return Complete(active) with { Generation = manifest.Generation + 1, ReviewReasons = manifest.ReviewReasons };
    }

    private static int RequireFreshTrackFileId(OperationManifest manifest, TrackBinding track, int? id)
    {
        // A fresh row is required: never reuse the deleted original row's numeric ID, nor any
        // other bound original ID.
        if (id is not > 0 || manifest.Binding.Tracks.Any(t => t.OriginalTrackFileId == id || manifest.ProgressFor(t.TrackId).ObservedOriginalTrackFileId == id) ||
            manifest.Binding.Kept.Any(k => k.TrackFileId == id))
            throw new JournalTransitionException($"Track {track.TrackId}: upgrade must record a fresh, positive track-file ID.");
        if (manifest.Progress.Any(p => p.TrackId != track.TrackId && p.NewTrackFileId == id) || manifest.Additions.Any(a => a.NewTrackFileId == id))
            throw new JournalTransitionException($"Track {track.TrackId}: track-file ID {id} is already recorded for another track.");
        return id.Value;
    }

    private static int RequireFreshLyricId(TrackBinding track, int? id)
    {
        if (id is not > 0 || id == track.Lyric!.LyricFileId)
            throw new JournalTransitionException($"Track {track.TrackId}: relink must record a fresh, positive lyric-file ID.");
        return id.Value;
    }

    private static void RequireActive(OperationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Status != OperationStatus.Active) throw new JournalTransitionException($"Operation is {manifest.Status}; no transitions allowed.");
    }

    private static TrackProgress Find(OperationManifest manifest, int trackId) =>
        manifest.Progress.SingleOrDefault(p => p.TrackId == trackId) ?? throw new JournalTransitionException($"Track {trackId} is not bound.");

    private static AdditionProgress FindAddition(OperationManifest manifest, int trackId) =>
        manifest.Additions.SingleOrDefault(a => a.TrackId == trackId) ?? throw new JournalTransitionException($"Addition {trackId} is not bound.");

    private static OperationManifest ReplaceAddition(OperationManifest manifest, AdditionProgress progress) => manifest with
    {
        Generation = manifest.Generation + 1,
        Additions = manifest.Additions.Select(a => a.TrackId == progress.TrackId ? progress : a).ToImmutableArray(),
    };

    private static OperationManifest Replace(OperationManifest manifest, TrackProgress progress) => manifest with
    {
        Generation = manifest.Generation + 1,
        Progress = manifest.Progress.Select(p => p.TrackId == progress.TrackId ? progress : p).ToImmutableArray(),
    };

    internal static string Sanitize(string? reason)
    {
        var text = Crescendarr.Core.Inventory.InventoryText.Evidence(reason) ?? "unspecified";
        return text.Length > MaxReasonLength ? text[..MaxReasonLength] : text;
    }
}
