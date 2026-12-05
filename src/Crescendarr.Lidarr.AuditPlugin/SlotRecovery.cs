#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

// M31b-2b.1: the approved two-phase manual recovery for a fingerprint reservation that cannot clear automatically
// (design §2.4, §10). Phase 1 is read-only inspection. Phase 2 is an explicit OFFLINE recovery (Lidarr stopped), bound
// to the exact reservation token AND store version AND the recorded identities, so a stale confirmation can never clear
// a newer reservation. It never kills a process, never deletes staging files and offers no "force clear".
//
// Corrective review (2026-12-05):
//  - Every recorded identity is probed ONLY in the context it was recorded in: same boot id, same PID namespace, and a
//    procfs whose visibility is known. A different boot proves it gone; anything else (another or unknown namespace, an
//    unknown boot, unknown visibility, an invalid record) makes it UNVERIFIABLE. A raw PID is never probed across
//    namespaces, where it could name an unrelated process (or none).
//  - Whenever the assessment is not Gone, recovery needs the operator's written HOST ATTESTATION, whether the lifecycle
//    was interrupted or finalized. "No recorded process is visibly alive" is never enough on its own.
//  - "Lidarr is stopped" cannot be established by this code (Lidarr may run in another container or namespace); the
//    operator must attest it explicitly. Both attestations are OPERATOR STATEMENTS, not machine-verified proof: the
//    tool records and requires them, it cannot check them. A verified reboot is the only machine-verified recovery.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed record RecoveryIdentity(string Role, int Pid, long StartTicks, Liveness Liveness, string Why);

    public sealed record RecoveryInspection(
        StoreReadStatus Status, string? Version, string? Token, string? State, string? InvalidReason, Liveness Assessment, string AssessmentWhy,
        IReadOnlyList<RecoveryIdentity> Identities, bool RequiresHostAttestation, string? ConfirmationPhrase);

    public static class SlotRecovery
    {
        public const int MinimumAttestationLength = 20;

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
                var context = Context(record, invalid, view);
                void Add(string role, ProcessId? id)
                {
                    if (id == null) return;
                    var (liveness, probeWhy) = context.Fixed ?? ProcessIdentity.Probe(id, view, context.AbsenceTrusted);
                    identities.Add(new RecoveryIdentity(role, id.Pid, id.StartTicks, liveness, probeWhy));
                }

                Add("owner", record.Owner);
                Add("fpcalc", record.Fpcalc);
                foreach (var d in record.Descendants ?? new List<ProcessId>()) Add("descendant", d);
            }

            return new RecoveryInspection(read.Status, read.Version, record?.Reservation, record?.State, invalid, assessment, why, identities,
                assessment != Liveness.Gone, Phrase(record?.Reservation, read.Version!, identities));
        }

        /// <summary>
        /// The context every identity of <paramref name="record"/> is probed in: a fixed answer when PIDs cannot (or need
        /// not) be probed from here, otherwise whether a confirmed absence can be trusted.
        /// </summary>
        private static ((Liveness, string)? Fixed, bool AbsenceTrusted) Context(SlotRecord record, string? invalid, IProcView view)
        {
            if (invalid != null) return ((Liveness.Unverifiable, "the record is invalid (" + invalid + "); its PIDs are not probed"), false);
            var boot = view.BootId();
            if (boot.Presence != ProcPresence.Present) return ((Liveness.Unverifiable, "the current boot cannot be identified: " + boot.Why), false);
            if (!string.Equals(boot.Value, record.BootId, StringComparison.Ordinal)) return ((Liveness.Gone, "recorded in an earlier boot (the host has rebooted since)"), false);
            var ns = view.PidNamespace();
            if (ns.Presence != ProcPresence.Present) return ((Liveness.Unverifiable, "the current PID namespace cannot be identified: " + ns.Why), false);
            if (!string.Equals(ns.Value, record.PidNamespace, StringComparison.Ordinal))
                return ((Liveness.Unverifiable, $"recorded in PID namespace {record.PidNamespace}, this is {ns.Value}: the PID is not probed from here"), false);
            var visibility = view.Visibility();
            if (visibility.Presence != ProcPresence.Present) return ((Liveness.Unverifiable, "procfs visibility cannot be established: " + visibility.Why), false);
            return (null, !visibility.Value.Restricted);
        }

        /// <summary>
        /// Phase 2: explicit offline recovery. Clears ONLY the record with exactly <paramref name="token"/> and
        /// <paramref name="version"/>, and only if: the operator attests that Lidarr is stopped; nothing recorded is alive
        /// and the assessment is not Alive; the operator supplies the exact confirmation phrase from inspection (which
        /// lists every recorded identity); and, whenever the assessment is not Gone (interrupted OR finalized), a written
        /// host attestation that every potentially relevant process has ended (a verified reboot is preferred and clears
        /// automatically). Otherwise the reservation is kept. The attestations are operator statements, not proof.
        /// </summary>
        public static (bool Cleared, string Why) RecoverOffline(ISlotStore store, IProcView view, string token, string version, string confirmation,
            string? hostAttestation, bool lidarrStoppedAttested)
        {
            if (!lidarrStoppedAttested)
                return (false, "recovery is offline only: attest that Lidarr is stopped (this tool cannot verify it)");
            var inspection = Inspect(store, view);
            if (inspection.Status == StoreReadStatus.Empty) return (false, "there is no reservation to recover");
            if (inspection.Status != StoreReadStatus.Present)
                return (false, "the store is unreadable; recovery cannot be bound to a version (repair or reboot first)");
            if (!string.Equals(inspection.Version, version, StringComparison.Ordinal) || !string.Equals(inspection.Token ?? "unreadable", token, StringComparison.Ordinal))
                return (false, "stale confirmation: the reservation's token or version has changed since inspection");
            var alive = inspection.Identities.Where(i => i.Liveness == Liveness.Alive).ToList();
            if (alive.Count > 0) return (false, "still running: " + string.Join(", ", alive.Select(i => $"{i.Role} pid {i.Pid}")));
            if (inspection.Assessment == Liveness.Alive) return (false, "still running: " + inspection.AssessmentWhy);
            if (!string.Equals(inspection.ConfirmationPhrase, confirmation, StringComparison.Ordinal))
                return (false, "the confirmation phrase does not match the inspected reservation exactly");
            if (inspection.RequiresHostAttestation && (hostAttestation == null || hostAttestation.Trim().Length < MinimumAttestationLength))
                return (false, "ownership cannot be verified from here (" + inspection.AssessmentWhy + "): a written host attestation that every potentially relevant process has ended is required (or reboot the host)");

            // M31b-2b.2: the record is also the ONLY durable ledger of retained staging files. Clearing the process latch must
            // not forget them, and does not authorize deleting them: the record is rewritten as Recovered with every
            // attempt kept, and a later run deletes each file only where its ownership can be verified.
            var record = FingerprintSlot.Deserialize(store.Read().Text ?? string.Empty);
            if (record != null && record.Attempts != null && record.Attempts.Count > 0)
            {
                if (inspection.InvalidReason != null)
                    return (false, "the record is invalid but lists staging files; clearing it would lose their only ledger (repair it, or reboot and inspect again)");
                record.State = "Recovered";
                record.Reason = $"offline recovery at {DateTime.UtcNow:O} of reservation {token}" + (inspection.RequiresHostAttestation ? "; host attestation: " + Truncate(hostAttestation!.Trim(), 300) : "");
                var kept = store.TryReplace(version, FingerprintSlot.Serialize(record));
                return kept.Outcome == StoreOutcome.Ok
                    ? (true, $"cleared the process latch of reservation {version}; {record.Attempts.Count} retained staging file(s) stay recorded (new version {kept.Version}) and are deleted only once their ownership is verified")
                    : (false, $"the reservation could not be updated ({kept.Outcome}); it changed or the store failed");
            }

            var deleted = store.TryDelete(version);
            return deleted == StoreOutcome.Ok ? (true, "cleared reservation " + version) : (false, $"the reservation could not be cleared ({deleted}); it changed or the store failed");
        }

        private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

        private static string Phrase(string? token, string version, IReadOnlyList<RecoveryIdentity> identities) =>
            $"terminated:{token ?? "unreadable"}:{version}:" + string.Join(",", identities.Select(i => $"{i.Role}={i.Pid}@{i.StartTicks}"));
    }
}
