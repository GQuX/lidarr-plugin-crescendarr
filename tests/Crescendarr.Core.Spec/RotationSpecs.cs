using System.Collections.Immutable;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;

// Beta 2 (D7): rotating availability coverage. Deterministic: no clock, no I/O; "probe answers" are supplied per run.
internal static class RotationSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("V01 rotation: every eligible copy is observed within ceil(files/(budget-largest+1))+1 runs; windows are whole groups within the budget", EventualCoverage),
        ("V02 rotation: a group larger than the budget is walked in slices and does not starve the groups after it", OversizedGroup),
        ("V03 rotation: a run interrupted before its state is saved repeats the same window; a saved run continues after it", Restart),
        ("V04 rotation: copies the probe never reached (budget or stuck worker) keep the cursor; Unavailable answers advance it but stay undecided", StorageFailures),
        ("V05 rotation: added, deleted, moved and resized files: observations are dropped, never reused for another file", ChangingLibrary),
        ("V06 rotation: observations older than the maximum age are treated as never probed", Expiry),
        ("V07 rotation + inventory: earlier-run evidence is labelled with its date; an unobserved copy keeps the group undecided; action-eligible stays 0", FreshnessInInventory),
        ("V08 rotation: state round-trips; corrupt or foreign-schema state restarts from nothing (nothing assumed available)", StateFile),
        ("V09 rotation: a change found later in the run (tag inspection) replaces the stored observation; the old answer never reappears", LaterObservations),
        ("V10 rotation: storage unavailable now suppresses earlier observations for every file on it, including outside the window; history is kept for later runs", UnavailableStorage),
        ("V11 rotation: a copy that could not be checked is never counted as checked and keeps its earlier date; only definite answers count as confirmed", HonestCounters),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static readonly DateTime T0 = new(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);

    private static ImmutableArray<RotationGroup> Groups(params int[] sizes)
    {
        var id = 0;
        return AvailabilityRotation.Normalize(sizes.Select((n, g) => new RotationGroup($"k{g:D4}",
            Enumerable.Range(0, n).Select(_ => { id++; return new RotationCopy(id, $"/music/{id}.flac", 1000 + id); }).ToImmutableArray())));
    }

    private static Dictionary<int, Availability> AllAvailable(RotationPlan plan) => plan.Requests.ToDictionary(c => c.TrackFileId, _ => Availability.Available);

    private static (AvailabilityRotationState State, RotationOutcome Outcome, RotationPlan Plan) Run(ImmutableArray<RotationGroup> groups, AvailabilityRotationState state, int budget, DateTime now,
        Func<RotationPlan, Dictionary<int, Availability>>? answer = null)
    {
        var plan = AvailabilityRotation.Plan(groups, state, budget);
        var outcome = AvailabilityRotation.Apply(plan, groups, state, (answer ?? AllAvailable)(plan), now);
        return (outcome.State, outcome, plan);
    }

    private static void EventualCoverage()
    {
        var sizes = Enumerable.Range(0, 40).Select(i => 1 + (i * 7 % 5)).ToArray();   // 1..5 copies per group
        var groups = Groups(sizes);
        var files = groups.Sum(g => g.Copies.Length);
        const int budget = 10;
        var state = new AvailabilityRotationState();
        var seen = new HashSet<int>();
        var runs = 0;
        while (seen.Count < files && runs < 100)
        {
            var (next, outcome, plan) = Run(groups, state, budget, T0.AddDays(runs));
            Check(plan.Requests.Count() <= budget, $"run {runs}: a window never exceeds the budget ({plan.Requests.Count()})");
            foreach (var g in plan.Window) Check(g.Copies.Length == groups.Single(x => x.Key == g.Key).Copies.Length, $"run {runs}: group {g.Key} is probed whole");
            Check(plan.Window.Select(g => g.Key).Distinct().Count() == plan.Window.Length, "a window never repeats a group");
            foreach (var c in plan.Requests) seen.Add(c.TrackFileId);
            state = next;
            runs++;
        }

        Check(seen.Count == files, $"every eligible copy was observed ({seen.Count}/{files})");
        // Whole groups only: a window may leave up to (largest group - 1) slots unused, never more.
        var largest = groups.Max(g => g.Copies.Length);
        Check(runs <= (int)Math.Ceiling(files / (double)(budget - largest + 1)) + 1, $"within ceil(files/(budget-largest+1))+1 runs ({runs} for {files} files, largest group {largest})");
        var after = Run(groups, state, budget, T0.AddDays(runs)).Outcome;
        Check(after.Availability.Count == files, "after one full pass every copy has a usable observation");
        Check(after.State.CompletedCycles >= 1, "a completed pass is counted");
        // The old behaviour (always the first files) would never pass the first window: rotation must have moved on.
        Check(after.State.CursorKey != null, "the cursor moves through the groups");
    }

    private static void OversizedGroup()
    {
        var groups = Groups(3, 25, 2, 2);   // k0001 has 25 copies; budget 10
        var state = new AvailabilityRotationState();
        var windows = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var (next, _, plan) = Run(groups, state, 10, T0.AddDays(i));
            windows.Add(string.Join("+", plan.Window.Select(g => $"{g.Key}x{g.Copies.Length}")) + (plan.PartialGroup ? $"@{plan.PartialOffset}" : string.Empty));
            state = next;
        }

        Check(windows.Take(5).SequenceEqual(new[] { "k0000x3", "k0001x10@0", "k0001x10@10", "k0001x5@20", "k0002x2+k0003x2+k0000x3" }),
            "the oversized group gets the whole budget in slices, then rotation continues: " + string.Join(" | ", windows));
        var outcome = Run(groups, state, 10, T0.AddDays(6)).Outcome;
        Check(groups.Single(g => g.Key == "k0001").Copies.All(c => outcome.Availability.ContainsKey(c.TrackFileId)),
            "all 25 copies of the oversized group end up observed (assembled across consecutive runs, each labelled with its date)");
    }

    private static void Restart()
    {
        var groups = Groups(4, 4, 4, 4, 4);
        var saved = new AvailabilityRotationState();
        var first = AvailabilityRotation.Plan(groups, saved, 8);
        // Crash after probing, before the state is written: the persisted state is unchanged.
        var again = AvailabilityRotation.Plan(groups, saved, 8);
        Check(first.Window.Select(g => g.Key).SequenceEqual(again.Window.Select(g => g.Key)), "an interrupted run repeats exactly the same window");
        var outcome = AvailabilityRotation.Apply(first, groups, saved, AllAvailable(first), T0);
        var text = AvailabilityRotation.Serialize(outcome.State);
        var (restored, reset) = AvailabilityRotation.Deserialize(text);
        Check(reset == null, "a saved state reloads");
        var next = AvailabilityRotation.Plan(groups, restored, 8);
        Check(next.Window.Select(g => g.Key).SequenceEqual(new[] { "k0002", "k0003" }), "after a restart the next window continues where the saved run stopped");
        var resumed = AvailabilityRotation.Apply(next, groups, restored, AllAvailable(next), T0.AddDays(1));
        Check(resumed.Availability.Count == 16, "earlier observations survive the restart (k0000, k0001 from day 0, k0002, k0003 from day 1)");
    }

    private static void StorageFailures()
    {
        var groups = Groups(3, 3, 3);
        // The probe ran out of time (or the worker got stuck) after the first group and one copy of the second.
        var (state, outcome, plan) = Run(groups, new AvailabilityRotationState(), 9, T0, p =>
        {
            var answers = new Dictionary<int, Availability>();
            var all = p.Requests.ToList();
            for (var i = 0; i < 4; i++) answers[all[i].TrackFileId] = Availability.Available;
            for (var i = 4; i < all.Count; i++) answers[all[i].TrackFileId] = Availability.NotProbed;
            return answers;
        });
        Check(plan.Window.Length == 3, "the window held all three groups");
        Check(state.CursorKey == "k0001" && state.CursorOffset == 0, $"the cursor stops at the first group with an unreached copy ({state.CursorKey})");
        Check(outcome.Counters["observedThisRun"] == 4 && outcome.Counters["unreachedThisRun"] == 5, "reached copies are recorded, unreached ones are not");
        Check(!groups[1].Copies.All(c => outcome.Availability.ContainsKey(c.TrackFileId)), "a partly reached group has no complete availability");

        // A copy that keeps timing out (Unavailable) is an answer: the cursor moves on; the copy stays undecided.
        var (after, unavailable, _) = Run(groups, state, 6, T0.AddDays(1), p => p.Requests.ToDictionary(c => c.TrackFileId,
            c => c.TrackFileId == groups[1].Copies[0].TrackFileId ? Availability.Unavailable : Availability.Available));
        Check(after.CursorKey == "k0000", $"Unavailable answers do not pin the cursor (next: {after.CursorKey})");
        Check(unavailable.Availability[groups[1].Copies[0].TrackFileId] == Availability.Unavailable, "and the copy is recorded as Unavailable, never Available");
    }

    private static void ChangingLibrary()
    {
        var groups = Groups(2, 2, 2);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 6, T0);
        Check(state.Observations.Count == 6, "first pass observes all six copies");
        var moved = groups[0].Copies[0];
        var resized = groups[1].Copies[0];
        var deleted = groups[2].Copies[1];
        var changed = AvailabilityRotation.Normalize(new[]
        {
            groups[0] with { Copies = ImmutableArray.Create(moved with { Path = "/music/elsewhere.flac" }, groups[0].Copies[1]) },
            groups[1] with { Copies = ImmutableArray.Create(resized with { Size = resized.Size + 1 }, groups[1].Copies[1]) },
            groups[2] with { Copies = ImmutableArray.Create(groups[2].Copies[0]) },
            new RotationGroup("k0000a", ImmutableArray.Create(new RotationCopy(500, "/music/new.flac", 5))),
        });
        var plan = AvailabilityRotation.Plan(changed, state, 1);
        var outcome = AvailabilityRotation.Apply(plan, changed, state, new Dictionary<int, Availability>(), T0.AddDays(1));
        Check(!outcome.Availability.ContainsKey(moved.TrackFileId), "a moved file's old observation is not reused");
        Check(!outcome.Availability.ContainsKey(resized.TrackFileId), "a resized file's old observation is not reused");
        Check(!outcome.State.Observations.ContainsKey(deleted.TrackFileId), "a deleted file's observation is forgotten");
        Check(!outcome.Availability.ContainsKey(500), "a newly added file has no availability until it is probed");
        Check(outcome.Availability.ContainsKey(groups[0].Copies[1].TrackFileId), "unchanged files keep their observation");
        var seen = new HashSet<int>();
        var s = outcome.State;
        for (var i = 0; i < 10 && !(seen.Contains(500) && seen.Contains(moved.TrackFileId) && seen.Contains(resized.TrackFileId)); i++)
        {
            var (next, _, p) = Run(changed, s, 2, T0.AddDays(2 + i));
            foreach (var c in p.Requests) seen.Add(c.TrackFileId);
            s = next;
        }

        Check(seen.Contains(500) && seen.Contains(moved.TrackFileId) && seen.Contains(resized.TrackFileId), "added, moved and resized files are probed within the next pass");
    }

    private static void Expiry()
    {
        var groups = Groups(2, 2);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 4, T0);
        var later = AvailabilityRotation.Plan(groups, state, 1);   // budget too small for any group: nothing new is probed
        var old = AvailabilityRotation.Apply(later, groups, state, new Dictionary<int, Availability>(), T0 + AvailabilityRotation.MaxObservationAge + TimeSpan.FromHours(1));
        Check(old.Availability.Count == 0 && old.Counters["expiredObservations"] == 4, "observations past the maximum age count as not probed");
        var fresh = AvailabilityRotation.Apply(later, groups, state, new Dictionary<int, Availability>(), T0 + AvailabilityRotation.MaxObservationAge - TimeSpan.FromHours(1));
        Check(fresh.Availability.Count == 4 && fresh.Counters["usableFromEarlierRuns"] == 4, "younger observations remain usable and are counted as earlier-run evidence");
    }

    private sealed class Ranks : IRecordingQualityComparer
    {
        public IncomingQuality Compare(string profileKey, string a, string b) =>
            a == b ? IncomingQuality.Equal : a == "FLAC" ? IncomingQuality.StrictlyPreferred : IncomingQuality.Inferior;
    }

    private static void FreshnessInInventory()
    {
        // One recording on an album (FLAC) and a single (MP3): two copies, a deduplication candidate.
        const string rec = "0000abcd-0000-4000-8000-000000000000";
        var albums = ImmutableArray.Create(
            new CatalogAlbum(1, 1, "A", "Album", "a1", "Album", ImmutableArray<string>.Empty, true, 10, "r1", "p"),
            new CatalogAlbum(2, 1, "A", "Single", "a2", "Single", ImmutableArray<string>.Empty, true, 20, "r2", "p"));
        var tracks = ImmutableArray.Create(
            new CatalogTrack(1, 1, 10, true, rec, ImmutableArray<string>.Empty, "Song", 1, 1, 200_000, 101),
            new CatalogTrack(2, 2, 20, true, rec, ImmutableArray<string>.Empty, "Song", 1, 1, 200_000, 102));
        var files = ImmutableArray.Create(
            new CatalogFile(101, 1, "/music/a/1.flac", 30_000_000, "FLAC", "FLAC", T0, false),
            new CatalogFile(102, 2, "/music/s/1.mp3", 8_000_000, "MP3", "MP3", T0, false));
        var run = T0.AddDays(10);
        var input = new InventoryInput(albums, tracks, files, new Dictionary<int, Availability> { [101] = Availability.Available, [102] = Availability.Available },
            AvailabilityObservedUtc: new Dictionary<int, DateTime> { [101] = T0.AddDays(3), [102] = run }, ObservationRunUtc: run);
        var result = RecordingInventory.Build(input, new Ranks());
        var group = result.Groups.Single();
        Check(group.Decision == GroupDecision.Decided && group.Reasons.Any(r => r.Contains("observed in an earlier run (oldest 2026-12-04)", StringComparison.Ordinal)),
            "a decision relying on an earlier run's observation says so, with its date: " + string.Join(" | ", group.Reasons));
        Check(group.Copies.Single(c => c.TrackFileId == 101).AvailabilityObservedUtc == T0.AddDays(3), "each copy carries when its availability was observed");
        Check(result.Counters["copiesAvailabilityFromEarlierRuns"] == 1 && result.Counters["actionEligible"] == 0 && result.Space.ActionEligibleBytes == 0,
            "earlier-run evidence is counted, and nothing is ever action-eligible");

        // The same library with one copy never observed: undecided, nothing redundant, nothing reclaimable.
        var partial = RecordingInventory.Build(input with { FileAvailability = new Dictionary<int, Availability> { [101] = Availability.Available } }, new Ranks());
        var undecided = partial.Groups.Single();
        Check(undecided.Decision == GroupDecision.Undecided && undecided.Copies.All(c => c.Role == "Undecided"), "an unobserved copy keeps the whole group undecided");
        Check(partial.Space.TheoreticalCopies == 0 && partial.Space.ActionEligibleCopies == 0, "no space is claimed for it");
    }

    private static void LaterObservations()
    {
        var groups = Groups(2, 2);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 4, T0);
        var resized = groups[0].Copies[0].TrackFileId;
        var vanished = groups[1].Copies[1].TrackFileId;
        // Tag inspection (later in the same run) found one copy resized and one gone.
        AvailabilityRotation.RecordLater(state, groups, new Dictionary<int, Availability> { [resized] = Availability.SizeMismatch, [vanished] = Availability.Missing, [999] = Availability.Missing }, T0);
        var (saved, _) = AvailabilityRotation.Deserialize(AvailabilityRotation.Serialize(state));
        Check(!saved.Observations.ContainsKey(999), "a file that is not eligible is not recorded");
        // Next run: nothing new is probed for those groups (budget too small for any group).
        var plan = AvailabilityRotation.Plan(groups, saved, 1);
        var next = AvailabilityRotation.Apply(plan, groups, saved, new Dictionary<int, Availability>(), T0.AddDays(1));
        Check(next.Availability[resized] == Availability.SizeMismatch && next.Availability[vanished] == Availability.Missing,
            "after saving and reloading, the later finding stands; the run's earlier Available does not reappear");
        Check(next.Availability[groups[0].Copies[1].TrackFileId] == Availability.Available, "untouched copies keep their observation");
    }

    private static void UnavailableStorage()
    {
        var groups = Groups(2, 2, 2);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 6, T0);   // day 0: everything Available
        var down = groups[1].Copies.Concat(groups[2].Copies).Select(c => c.TrackFileId).ToHashSet();   // their root is down today
        var plan = AvailabilityRotation.Plan(groups, state, 2);   // window: the first group only (on the healthy root)
        Check(plan.Window.Single().Key == groups[0].Key, "today's window covers only the healthy root's group");
        var today = AvailabilityRotation.Apply(plan, groups, state, AllAvailable(plan), T0.AddDays(1), down);
        Check(down.All(id => today.Availability[id] == Availability.Unavailable && today.ObservedUtc[id] == T0.AddDays(1)),
            "files on unavailable storage, OUTSIDE the window, are Unavailable today: day-0 history does not claim availability");
        Check(today.Counters["historySuppressedStorageUnavailable"] == 4 && today.Counters["usableFromEarlierRuns"] == 0, "the suppression is counted");
        Check(groups[0].Copies.All(c => today.Availability[c.TrackFileId] == Availability.Available), "the healthy root's files are judged by today's answers");
        Check(down.All(id => today.State.Observations[id].Answer == Availability.Available && today.State.Observations[id].ObservedUtc == T0),
            "the stored history itself is kept (dated day 0) for when the storage answers again");
        var recovered = AvailabilityRotation.Apply(AvailabilityRotation.Plan(groups, today.State, 1), groups, today.State, new Dictionary<int, Availability>(), T0.AddDays(2));
        Check(down.All(id => recovered.Availability[id] == Availability.Available && recovered.ObservedUtc[id] == T0),
            "once the storage answers, the dated history may support decisions again (labelled as earlier-run evidence)");
        // A file answered in THIS run on a root marked unusable keeps its own answer.
        var mixed = AvailabilityRotation.Apply(plan, groups, state, AllAvailable(plan), T0.AddDays(1), groups[0].Copies.Select(c => c.TrackFileId).ToHashSet());
        Check(groups[0].Copies.All(c => mixed.Availability[c.TrackFileId] == Availability.Available), "a copy answered in this run is judged by that answer");
    }

    private static void HonestCounters()
    {
        var groups = Groups(3);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 3, T0);   // day 0: all three Available
        var plan = AvailabilityRotation.Plan(groups, state, 3);
        var ids = groups[0].Copies.Select(c => c.TrackFileId).ToArray();
        // Day 1: one confirmed, one could not be checked (timed out), one never reached (time budget).
        var outcome = AvailabilityRotation.Apply(plan, groups, state,
            new Dictionary<int, Availability> { [ids[0]] = Availability.Available, [ids[1]] = Availability.Unavailable, [ids[2]] = Availability.NotProbed }, T0.AddDays(1));
        Check(outcome.Counters["confirmedThisRun"] == 1 && outcome.Counters["uncheckableThisRun"] == 1 && outcome.Counters["unreachedThisRun"] == 1,
            $"only the definite answer counts as confirmed ({string.Join(",", outcome.Counters.Select(c => c.Key + "=" + c.Value))})");
        Check(outcome.Availability[ids[1]] == Availability.Unavailable, "the copy that could not be checked is Unavailable now, not its earlier Available");
        Check(outcome.Availability[ids[2]] == Availability.Available && outcome.ObservedUtc[ids[2]] == T0,
            "the copy that was not reached keeps its day-0 evidence WITH its day-0 date: never shown as freshly checked");
        Check(outcome.ObservedUtc[ids[0]] == T0.AddDays(1), "the confirmed copy carries today's date");
        Check(outcome.State.CursorKey == groups[0].Key, "the cursor stays at a group with an unreached copy");
    }

    private static void StateFile()
    {
        var groups = Groups(2, 3);
        var (state, _, _) = Run(groups, new AvailabilityRotationState(), 5, T0);
        var (back, reset) = AvailabilityRotation.Deserialize(AvailabilityRotation.Serialize(state));
        Check(reset == null && back.Observations.Count == 5 && back.CursorKey == state.CursorKey && back.CompletedCycles == state.CompletedCycles, "state round-trips");
        var (corrupt, why) = AvailabilityRotation.Deserialize("{ not json");
        Check(corrupt.Observations.Count == 0 && corrupt.CursorKey == null && why != null, "a corrupt file restarts rotation with nothing assumed available");
        var (foreign, why2) = AvailabilityRotation.Deserialize("{\"Schema\":9,\"Observations\":{}}");
        Check(foreign.Observations.Count == 0 && why2 != null, "another schema restarts rotation");
        var (missing, why3) = AvailabilityRotation.Deserialize(null);
        Check(missing.Observations.Count == 0 && why3 == null, "no file yet: a fresh state, no warning");
    }
}
