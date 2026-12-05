#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

// M31b-2b.1: the approved two-phase manual recovery for a fingerprint reservation that cannot clear automatically
// (design §2.4, §10). Phase 1 is read-only inspection. Phase 2 is an explicit OFFLINE recovery (Lidarr stopped), bound
// to the exact reservation token AND store version AND the recorded identities, so a stale confirmation can never clear
// a newer reservation. It never kills a process, never deletes staging files and offers no "force clear".
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed record RecoveryIdentity(string Role, int Pid, long StartTicks, Liveness Liveness, string Why);

    public sealed record RecoveryInspection(
        StoreReadStatus Status, string? Version, string? Token, string? State, string? InvalidReason, Liveness Assessment, string AssessmentWhy,
        IReadOnlyList<RecoveryIdentity> Identities, bool RequiresHostEvidence, string? ConfirmationPhrase);

    public static class SlotRecovery
    {
        public const int MinimumEvidenceLength = 20;

        /// <summary>Phase 1: read-only. Reports the exact record, its version and token, every identity and what recovery would need.</summary>
        public static RecoveryInspection Inspect(ISlotStore store, IProcView view)
        {
            var read = store.Read();
            if (read.Status != StoreReadStatus.Present)
                return new RecoveryInspection(read.Status, null, null, null, read.Why, Liveness.Unverifiable, read.Status == StoreReadStatus.Empty ? "no reservation" : "the store is unreadable: " + read.Why,
                    Array.Empty<RecoveryIdentity>(), read.Status == StoreReadStatus.Unreadable, null);

            var record = FingerprintSlot.Deserialize(read.Text!);
            var invalid = ProcessIdentity.Validate(record);
            var (assessment, why) = ProcessIdentity.Assess(record, view);
            var identities = new List<RecoveryIdentity>();
            if (record != null)
            {
                void Add(string role, ProcessId? id)
                {
                    if (id == null) return;
                    var (liveness, probeWhy) = ProcessIdentity.Probe(id, view);
                    identities.Add(new RecoveryIdentity(role, id.Pid, id.StartTicks, liveness, probeWhy));
                }

                Add("owner", record.Owner);
                Add("fpcalc", record.Fpcalc);
                foreach (var d in record.Descendants ?? new List<ProcessId>()) Add("descendant", d);
            }

            var interrupted = record == null || invalid != null || record.Fpcalc == null || record.UnknownDescendant || record.State != "Unresolved";
            return new RecoveryInspection(read.Status, read.Version, record?.Reservation, record?.State, invalid, assessment, why, identities,
                assessment != Liveness.Gone && interrupted, Phrase(record?.Reservation, read.Version!, identities));
        }

        /// <summary>
        /// Phase 2: explicit offline recovery. Clears ONLY the record with exactly <paramref name="token"/> and
        /// <paramref name="version"/>, and only if: nothing recorded is visibly alive; the operator supplies the exact
        /// confirmation phrase from inspection (which lists every recorded identity); and, for interrupted, unidentified,
        /// invalid or unreadable lifecycles, written host-level evidence that every potentially relevant process has ended
        /// (a verified reboot is preferred and clears automatically). Otherwise the reservation is kept.
        /// </summary>
        public static (bool Cleared, string Why) RecoverOffline(ISlotStore store, IProcView view, string token, string version, string confirmation, string? hostEvidence)
        {
            var inspection = Inspect(store, view);
            if (inspection.Status == StoreReadStatus.Empty) return (false, "there is no reservation to recover");
            if (inspection.Status != StoreReadStatus.Present)
                return (false, "the store is unreadable; recovery cannot be bound to a version (repair or reboot first)");
            if (!string.Equals(inspection.Version, version, StringComparison.Ordinal) || !string.Equals(inspection.Token ?? "unreadable", token, StringComparison.Ordinal))
                return (false, "stale confirmation: the reservation's token or version has changed since inspection");
            if (inspection.Assessment != Liveness.Gone)
            {
                var alive = inspection.Identities.Where(i => i.Liveness == Liveness.Alive).ToList();
                if (alive.Count > 0) return (false, "still running: " + string.Join(", ", alive.Select(i => $"{i.Role} pid {i.Pid}")));
                if (!string.Equals(inspection.ConfirmationPhrase, confirmation, StringComparison.Ordinal))
                    return (false, "the confirmation phrase does not match the inspected reservation exactly");
                if (inspection.RequiresHostEvidence && (hostEvidence == null || hostEvidence.Trim().Length < MinimumEvidenceLength))
                    return (false, "this lifecycle was interrupted or never fully identified: written host-level evidence that every potentially relevant process has ended is required (or reboot the host)");
            }

            var deleted = store.TryDelete(version);
            return deleted == StoreOutcome.Ok ? (true, "cleared reservation " + version) : (false, $"the reservation could not be cleared ({deleted}); it changed or the store failed");
        }

        private static string Phrase(string? token, string version, IReadOnlyList<RecoveryIdentity> identities) =>
            $"terminated:{token ?? "unreadable"}:{version}:" + string.Join(",", identities.Select(i => $"{i.Role}={i.Pid}@{i.StartTicks}"));
    }
}
