using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Crescendarr.Core.Recordings;

// Beta 2 (decision D7): rotating availability coverage for the recording inventory.
//
// The inventory may stat at most a fixed number of files per run (the bounded probe's budget). Before rotation it always
// probed the SAME first files (sorted by file id), so in a large library most duplicate candidates were never probed and
// stayed undecided forever. Rotation walks every eligible recording group in key order across successive runs:
//   - a run's WINDOW is whole groups from a persisted cursor, as many as fit the budget; a group never gets split, except
//     one with more copies than the whole budget, which is walked in budget-sized slices on consecutive runs;
//   - the cursor advances only past groups whose every copy was ANSWERED this run. Copies the probe never reached (time
//     budget, stuck worker) keep the cursor at their group, so an interrupted run resumes conservatively. An "Unavailable"
//     answer IS an answer (the copy stays undecided and is re-checked on the next cycle), so one bad file cannot pin the
//     cursor and starve everything behind it;
//   - each answer is kept as an OBSERVATION with the file's path, Lidarr's size and the time. An observation counts for a
//     later run only while the file's path and size are unchanged and it is younger than MaxObservationAge; otherwise the
//     copy is NotProbed again (never "available", never "redundant"). Files that left the eligible set are forgotten.
// Decisions remain recommendations only: action-eligible space stays 0, and the inventory labels every decision that
// relies on an earlier run's observation with that observation's date.
public sealed record RotationCopy(int TrackFileId, string Path, long Size);

public sealed record RotationGroup(string Key, ImmutableArray<RotationCopy> Copies);

/// <summary>One stored answer. <see cref="Answer"/> is the probe's answer for <see cref="Path"/> at <see cref="Size"/>.</summary>
public sealed class AvailabilityObservation
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public Availability Answer { get; set; }
    public DateTime ObservedUtc { get; set; }
}

/// <summary>The persisted rotation state (recordings/availability-observations.json).</summary>
public sealed class AvailabilityRotationState
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;

    /// <summary>The group the next run starts at (null: the first group).</summary>
    public string? CursorKey { get; set; }

    /// <summary>For a group larger than the budget: the next copy (in file-id order) to probe.</summary>
    public int CursorOffset { get; set; }

    /// <summary>Full passes over the eligible groups completed so far.</summary>
    public int CompletedCycles { get; set; }

    public Dictionary<int, AvailabilityObservation> Observations { get; set; } = new();
}

/// <summary>The copies to probe this run (whole groups, or one slice of an oversized group).</summary>
public sealed record RotationPlan(ImmutableArray<RotationGroup> Window, bool PartialGroup, int PartialOffset, int EligibleGroups, int EligibleFiles, int StartIndex)
{
    public IEnumerable<RotationCopy> Requests => Window.SelectMany(g => g.Copies);
}

public sealed record RotationOutcome(
    AvailabilityRotationState State,
    IReadOnlyDictionary<int, Availability> Availability,
    IReadOnlyDictionary<int, DateTime> ObservedUtc,
    IReadOnlyDictionary<string, int> Counters);

public static class AvailabilityRotation
{
    /// <summary>
    /// How long an earlier run's observation may support a decision. It must exceed one full rotation cycle (a 250,000-track
    /// synthetic library needs about 24 daily runs at a 2,000-file budget); older observations are treated as not probed.
    /// </summary>
    public static readonly TimeSpan MaxObservationAge = TimeSpan.FromDays(35);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Converters = { new JsonStringEnumConverter() } };

    /// <summary>The groups (in key order) whose availability a verdict depends on, each with its copies in file-id order.</summary>
    public static ImmutableArray<RotationGroup> Normalize(IEnumerable<RotationGroup> groups) =>
        groups.Where(g => !g.Copies.IsDefaultOrEmpty)
            .Select(g => g with { Copies = g.Copies.OrderBy(c => c.TrackFileId).ToImmutableArray() })
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToImmutableArray();

    public static RotationPlan Plan(ImmutableArray<RotationGroup> eligible, AvailabilityRotationState state, int budget)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (budget < 1) throw new ArgumentOutOfRangeException(nameof(budget));
        var files = eligible.Sum(g => g.Copies.Length);
        if (eligible.IsEmpty) return new RotationPlan(ImmutableArray<RotationGroup>.Empty, false, 0, 0, 0, 0);

        var start = StartIndex(eligible, state.CursorKey);
        var window = ImmutableArray.CreateBuilder<RotationGroup>();
        var remaining = budget;
        for (var step = 0; step < eligible.Length; step++)
        {
            var group = eligible[(start + step) % eligible.Length];
            if (group.Copies.Length > budget)
            {
                if (window.Count > 0) break;   // the oversized group gets the whole budget on the next run
                var offset = string.Equals(group.Key, state.CursorKey, StringComparison.Ordinal) ? Math.Clamp(state.CursorOffset, 0, group.Copies.Length - 1) : 0;
                window.Add(group with { Copies = group.Copies.Skip(offset).Take(budget).ToImmutableArray() });
                return new RotationPlan(window.ToImmutable(), true, offset, eligible.Length, files, start);
            }

            if (group.Copies.Length > remaining) break;
            window.Add(group);
            remaining -= group.Copies.Length;
        }

        return new RotationPlan(window.ToImmutable(), false, 0, eligible.Length, files, start);
    }

    /// <summary>
    /// Record this run's answers and derive the availability the inventory may use. <paramref name="answers"/> holds the
    /// probe's answer per requested file; a requested file without an answer, or answered NotProbed, was never reached.
    /// <paramref name="historyUnusable"/>: files whose storage is KNOWN to be unavailable (or unknown) in this run, for
    /// example because their root folder did not answer. An earlier run's observation of such a file never supports a
    /// current availability claim: the file is Unavailable for this run, whatever was observed before (its stored history
    /// is kept for later runs). A file answered in this run is judged by that answer.
    /// </summary>
    public static RotationOutcome Apply(RotationPlan plan, ImmutableArray<RotationGroup> eligible, AvailabilityRotationState previous,
        IReadOnlyDictionary<int, Availability> answers, DateTime nowUtc, IReadOnlySet<int>? historyUnusable = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(answers);
        var copies = eligible.SelectMany(g => g.Copies).GroupBy(c => c.TrackFileId).ToDictionary(g => g.Key, g => g.First());
        var state = new AvailabilityRotationState
        {
            CursorKey = previous.CursorKey, CursorOffset = previous.CursorOffset, CompletedCycles = previous.CompletedCycles,
            // Keep only observations of files still eligible, at the same path and size (added, deleted and changed files).
            Observations = previous.Observations
                .Where(o => copies.TryGetValue(o.Key, out var c) && o.Value != null && o.Value.Path == c.Path && o.Value.Size == c.Size)
                .ToDictionary(o => o.Key, o => o.Value),
        };

        // Answered = the probe returned something for the copy this run. CONFIRMED = a definite storage answer (available,
        // missing, size mismatch, reached through a link). An Unavailable answer means the copy could NOT be checked: it is
        // recorded (so nothing older is believed instead) but it is never counted as checked.
        int confirmedNow = 0, uncheckable = 0, unreached = 0;
        bool Reached(RotationCopy c) => answers.TryGetValue(c.TrackFileId, out var a) && a != Availability.NotProbed;
        foreach (var copy in plan.Requests)
        {
            if (!Reached(copy)) { unreached++; continue; }
            var answer = answers[copy.TrackFileId];
            state.Observations[copy.TrackFileId] = new AvailabilityObservation { Path = copy.Path, Size = copy.Size, Answer = answer, ObservedUtc = nowUtc };
            if (answer == Availability.Unavailable) uncheckable++;
            else confirmedNow++;
        }

        // Advance the cursor past the fully answered prefix of the window only.
        if (!plan.Window.IsEmpty)
        {
            var firstIncomplete = plan.Window.Select((g, i) => (g, i)).FirstOrDefault(x => !x.g.Copies.All(Reached));
            if (firstIncomplete.g != null)
            {
                state.CursorKey = firstIncomplete.g.Key;
                state.CursorOffset = plan.PartialGroup ? plan.PartialOffset : 0;
            }
            else if (plan.PartialGroup)
            {
                var whole = eligible.First(g => g.Key == plan.Window[0].Key);
                var next = plan.PartialOffset + plan.Window[0].Copies.Length;
                if (next < whole.Copies.Length) { state.CursorKey = whole.Key; state.CursorOffset = next; }
                else Advance(state, eligible, plan.StartIndex, 1);
            }
            else
            {
                Advance(state, eligible, plan.StartIndex, plan.Window.Length);
            }
        }

        var availability = new Dictionary<int, Availability>();
        var observedUtc = new Dictionary<int, DateTime>();
        int earlier = 0, expired = 0, never = 0, suppressed = 0;
        foreach (var copy in copies.Values)
        {
            var hasCurrent = state.Observations.TryGetValue(copy.TrackFileId, out var o) && o.ObservedUtc >= nowUtc;
            if (!hasCurrent && historyUnusable != null && historyUnusable.Contains(copy.TrackFileId))
            {
                // Storage known unavailable now: no older observation may claim availability for this run.
                availability[copy.TrackFileId] = Availability.Unavailable;
                observedUtc[copy.TrackFileId] = nowUtc;
                suppressed++;
                continue;
            }

            if (o == null) { never++; continue; }
            if (nowUtc - o.ObservedUtc > MaxObservationAge) { expired++; continue; }
            availability[copy.TrackFileId] = o.Answer;
            observedUtc[copy.TrackFileId] = o.ObservedUtc;
            if (o.ObservedUtc < nowUtc) earlier++;
        }

        var counters = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["eligibleGroups"] = plan.EligibleGroups,
            ["eligibleFiles"] = plan.EligibleFiles,
            ["windowGroups"] = plan.Window.Length,
            ["windowFiles"] = plan.Requests.Count(),
            ["observedThisRun"] = confirmedNow + uncheckable,
            ["confirmedThisRun"] = confirmedNow,
            ["uncheckableThisRun"] = uncheckable,
            ["unreachedThisRun"] = unreached,
            ["usableFromEarlierRuns"] = earlier,
            ["historySuppressedStorageUnavailable"] = suppressed,
            ["expiredObservations"] = expired,
            ["neverObserved"] = never,
            ["completedCycles"] = state.CompletedCycles,
        };
        return new RotationOutcome(state, availability, observedUtc, counters);
    }

    /// <summary>
    /// Record observations made LATER in the same run (for example by embedded-tag inspection, which stats each file it
    /// reads): a file found changed, missing or unreachable replaces its stored observation, so the earlier answer cannot
    /// reappear on the next run. Files that are not eligible are ignored. Returns the same state object, updated.
    /// </summary>
    public static AvailabilityRotationState RecordLater(AvailabilityRotationState state, ImmutableArray<RotationGroup> eligible,
        IReadOnlyDictionary<int, Availability> observed, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(observed);
        var copies = eligible.SelectMany(g => g.Copies).GroupBy(c => c.TrackFileId).ToDictionary(g => g.Key, g => g.First());
        foreach (var (id, answer) in observed)
            if (copies.TryGetValue(id, out var copy) && answer != Availability.NotProbed)
                state.Observations[id] = new AvailabilityObservation { Path = copy.Path, Size = copy.Size, Answer = answer, ObservedUtc = nowUtc };
        return state;
    }

    private static void Advance(AvailabilityRotationState state, ImmutableArray<RotationGroup> eligible, int start, int taken)
    {
        var next = start + taken;
        if (next >= eligible.Length) state.CompletedCycles++;
        state.CursorKey = eligible[next % eligible.Length].Key;
        state.CursorOffset = 0;
    }

    /// <summary>The first group whose key is at or after the cursor (wrapping to the first group).</summary>
    private static int StartIndex(ImmutableArray<RotationGroup> eligible, string? cursor)
    {
        if (cursor == null) return 0;
        for (var i = 0; i < eligible.Length; i++)
            if (string.CompareOrdinal(eligible[i].Key, cursor) >= 0) return i;
        return 0;
    }

    public static string Serialize(AvailabilityRotationState state) => JsonSerializer.Serialize(state, Json);

    /// <summary>The stored state, or a fresh one (with the reason) if it is missing, unreadable or from another schema.</summary>
    public static (AvailabilityRotationState State, string? Reset) Deserialize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (new AvailabilityRotationState(), null);
        try
        {
            var state = JsonSerializer.Deserialize<AvailabilityRotationState>(text, Json);
            if (state == null || state.Schema != AvailabilityRotationState.CurrentSchema || state.Observations == null)
                return (new AvailabilityRotationState(), "availability observations had an unsupported schema; rotation restarts");
            return (state, null);
        }
        catch (JsonException)
        {
            return (new AvailabilityRotationState(), "availability observations were unreadable; rotation restarts (nothing is assumed available)");
        }
    }
}
