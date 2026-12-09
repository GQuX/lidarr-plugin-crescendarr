using System.Collections.Immutable;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Inventory;
using Crescendarr.Core.Journal;

// M32: metadata-aware verification of a newly ADDED file, and the operator re-verification of a reviewed Add-only operation.
// Production shape (synthetic values only): an Add-only operation with two kept FLAC tracks, each with a registered lyric, and
// one missing MP3 track added. Stock Lidarr with "Write Audio Tags" enabled rewrites the added file's tags after the move, so
// its whole-file hash differs from the incoming copy while its audio payload is identical.
// Payload identities here are synthetic values: the byte-level payload rules are specified in Crescendarr.Core.Spec (P specs)
// and characterized on stock's real tag writer in the native fixture CrescendarrAddOnlyTagWritingFixture.
internal static class M32Specs
{
    private const string Op = "11111111-2222-4333-8444-555555555532";
    private const string Artist = "/m32/library/artist";
    private const string Dest = Artist + "/02.mp3";
    private const string Incoming = "/m32/staging/02.mp3";
    private const string Legacy = "addition 3: interrupted add left an unexplained state (conflicting destination, partial transfer or changed rows)";

    private static string Ops(params string[] parts) => "/m32/ops/" + Op + "/" + string.Join("/", parts);

    private static ContentId C(char c, long n) => new(new string(c, 64), n);

    private static AudioPayloadId P(char c, long n, AudioContainer k = AudioContainer.Mp3) => new(k, new string(c, 64), n);

    private static string Rec(int n) => $"00000001-0000-4000-8000-{n:000000000000}";

    private static readonly ContentId IncomingBytes = C('e', 4341675);
    private static readonly ContentId TaggedBytes = C('9', 4431971);
    private static readonly AudioPayloadId Audio = P('7', 4339373);

    private static void True(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    private static void Throws(Action action, string what)
    {
        try { action(); }
        catch (JournalTransitionException) { return; }
        throw new InvalidOperationException("no exception: " + what);
    }

    /// <summary>Kept tracks 1 and 2 (FLAC, registered lyrics), missing track 3 added from an MP3. No replacement.</summary>
    private static OperationBinding Binding(bool secondAddition = false)
    {
        var b = new OperationBinding(Op, null, 7, "11111111-2222-4333-8444-555555555500", 70, "11111111-2222-4333-8444-555555555501", PathStyle.Posix,
            "/m32/library", "/m32/staging", "/m32/ops/" + Op, ImmutableArray<TrackBinding>.Empty, Artist)
        {
            Additions = ImmutableArray.Create(new AdditionBinding(3, Rec(3), Dest, Incoming, IncomingBytes)),
            Kept = ImmutableArray.Create(new KeptTrackBinding(1, Rec(1), 11, Artist + "/01.flac", C('a', 400)), new KeptTrackBinding(2, Rec(2), 12, Artist + "/03.flac", C('b', 410))),
            AlbumLyrics = ImmutableArray.Create(
                new AlbumLyricBinding(21, 1, "01.lrc", Artist + "/01.lrc", C('c', 10), Ops("album-lyrics", "21.lrc")),
                new AlbumLyricBinding(22, 2, "03.lrc", Artist + "/03.lrc", C('d', 11), Ops("album-lyrics", "22.lrc"))),
        };
        return secondAddition ? b with { Additions = b.Additions.Add(new AdditionBinding(4, Rec(4), Artist + "/04.mp3", "/m32/staging/04.mp3", C('5', 300))) } : b;
    }

    private sealed class World
    {
        public readonly Dictionary<int, int> Links = new() { [1] = 11, [2] = 12, [3] = 0, [4] = 0 };
        public readonly Dictionary<int, string> Rows = new() { [11] = Artist + "/01.flac", [12] = Artist + "/03.flac" };
        public readonly List<HostLyric> Lyrics = new() { new(21, 11, "01.lrc"), new(22, 12, "03.lrc") };
        public readonly Dictionary<string, (ContentId Content, AudioPayloadId? Payload)> Files = new()
        {
            [Artist + "/01.flac"] = (C('a', 400), null), [Artist + "/03.flac"] = (C('b', 410), null),
            [Artist + "/01.lrc"] = (C('c', 10), null), [Artist + "/03.lrc"] = (C('d', 11), null),
            // An unregistered physical lyric of the missing track exists before the add (it is not an album lyric binding).
            [Artist + "/02.lrc"] = (C('l', 12), null),
            [Incoming] = (IncomingBytes, Audio), ["/m32/staging/04.mp3"] = (C('5', 300), P('6', 290)),
            [Ops("album-lyrics", "21.lrc")] = (C('c', 10), null), [Ops("album-lyrics", "22.lrc")] = (C('d', 11), null),
        };

        public List<HostRelease> Releases = new() { new(70, "11111111-2222-4333-8444-555555555501", true), new(71, "11111111-2222-4333-8444-555555555502", false) };

        /// <summary>Incoming payload evidence per addition (a present key with a null value: evidence without a payload).</summary>
        public Dictionary<int, AudioPayloadId?> Payloads = new() { [3] = Audio, [4] = P('6', 290) };

        /// <summary>The post-move boundary record (every build since M18 writes it on the importing thread).</summary>
        public readonly Dictionary<int, string> Boundary = new();

        /// <summary>A checkpoint that EXISTS but is invalid (unreadable, malformed, contradictory): the executor's reason.</summary>
        public readonly Dictionary<int, string> CheckpointProblem = new();

        private int _nextRow = 424;

        public HostSnapshot Host() => new(true, 7, Releases.ToImmutableArray(), Links.Select(l => new HostTrack(l.Key, Rec(l.Key), l.Value)).ToImmutableArray(),
            Rows.Select(r => new HostTrackFile(r.Key, r.Value)).ToImmutableArray(), Lyrics.ToImmutableArray(), Artist);

        /// <summary>As the executor observes: whole-file identity for every bound path; a payload only for an addition destination that differs.</summary>
        public FilesystemSnapshot Fs(OperationBinding b) => new(true, Reconciler.AllBoundPaths(b).ToImmutableDictionary(p => p, p =>
        {
            if (!Files.TryGetValue(p, out var f)) return FileObservation.Absent;
            var addition = b.Additions.FirstOrDefault(a => a.DestinationPath == p);
            return new FileObservation(true, f.Content.Length, f.Content.Sha256, false) { Payload = addition is not null && f.Content != addition.Incoming ? f.Payload : null };
        }, StringComparer.Ordinal))
        {
            Additions = Payloads.ToImmutableDictionary(e => e.Key, e => new AdditionEvidence(e.Value, Boundary.TryGetValue(e.Key, out var native) ? native : null, "spec")
            {
                NativeResultProblem = CheckpointProblem.TryGetValue(e.Key, out var problem) ? problem : null,
            }),
        };

        /// <summary>
        /// Stock ImportApprovedTracks for one new download: UpgradeTrackFile MOVES the file and then (tag writing enabled) rewrites its
        /// tags; CreateAfterTrackImport (Crescendarr's post-move boundary) records the bytes; then AddMany inserts the row and SetFileIds
        /// links it. <paramref name="stop"/> ends the call early: "moved" (before tags), "tagged" (before the boundary record),
        /// "boundary" (before the row), "row" (before the link).
        /// </summary>
        public int NativeAdd(int track, string incoming, string destination, (ContentId, AudioPayloadId?)? tagged, string? stop = null)
        {
            Files[destination] = Files[incoming];
            Files.Remove(incoming);
            if (stop == "moved") return 0;
            if (tagged is { } t) Files[destination] = t;
            if (stop == "tagged") return 0;
            Boundary[track] = Files[destination].Content.Sha256;
            if (stop == "boundary") return 0;
            var row = _nextRow++;
            Rows[row] = destination;
            if (stop == "row") return row;
            Links[track] = row;
            return row;
        }
    }

    private static OperationManifest Begun(OperationBinding b) => JournalEngine.Begin(b);

    /// <summary>Runs the journal against the model until a terminal verdict, like the executor (tag writing optional).</summary>
    private static (OperationManifest, Reconciliation) Drive(OperationManifest m, World w, (ContentId, AudioPayloadId?)? tagged, string? stop = null)
    {
        for (var i = 0; i < 40; i++)
        {
            var r = Reconciler.Reconcile(m, w.Host(), w.Fs(m.Binding));
            if (r.Verdict is Verdict.Completed or Verdict.OperatorApprovalRequired) return (m, r);
            if (r.Verdict == Verdict.RequiresReview)
            {
                if (r.Next?.Action == RecoveryAction.MarkReview && m.Status == OperationStatus.Active) m = JournalEngine.MarkReview(m, r.Next.Reason);
                return (m, r);
            }

            var next = r.Next!;
            var id = next.TrackId ?? 0;
            switch (next.Action)
            {
                case RecoveryAction.InvokeNativeAdd:
                    var a = m.AdditionBindingFor(id);
                    m = JournalEngine.MarkAdditionInFlight(m, id);
                    w.NativeAdd(id, a.IncomingPath, a.DestinationPath, id == 3 ? tagged : null, stop);
                    if (stop is not null) return (m, r);
                    break;
                case RecoveryAction.RecordStepDone:
                    m = JournalEngine.MarkAdditionDone(m, id, next.NewTrackFileId);
                    break;
                case RecoveryAction.AbandonStep:
                    m = JournalEngine.AbandonAddition(m, id);
                    break;
                case RecoveryAction.CompleteOperation:
                    m = JournalEngine.Complete(m);
                    break;
                default:
                    throw new InvalidOperationException("unexpected action " + next.Action);
            }
        }

        throw new InvalidOperationException("no terminal verdict");
    }

    private static readonly (ContentId, AudioPayloadId?) Tagged = (TaggedBytes, Audio);

    private static void Untouched(World w, string when)
    {
        True(w.Files[Artist + "/01.flac"].Content == C('a', 400) && w.Files[Artist + "/03.flac"].Content == C('b', 410), $"{when}: kept FLAC bytes unchanged");
        True(w.Files[Artist + "/01.lrc"].Content == C('c', 10) && w.Files[Artist + "/03.lrc"].Content == C('d', 11) && w.Files[Artist + "/02.lrc"].Content == C('l', 12),
            $"{when}: every lyric unchanged, including the missing track's pre-existing physical lyric");
        True(w.Links[1] == 11 && w.Links[2] == 12 && w.Rows[11] == Artist + "/01.flac" && w.Rows[12] == Artist + "/03.flac", $"{when}: kept rows and links unchanged");
        True(w.Lyrics.Count == 2 && w.Lyrics.Any(l => l.LyricFileId == 21 && l.TrackFileId == 11) && w.Lyrics.Any(l => l.LyricFileId == 22 && l.TrackFileId == 12), $"{when}: lyric rows unchanged");
        True(w.Releases.Count(r => r.Monitored) == 1 && w.Releases.Single(r => r.Monitored).ReleaseId == 70, $"{when}: monitored edition unchanged");
    }

    // ---------- verification contract ----------

    public static void UntaggedAndTagged()
    {
        var w = new World();
        var (m, r) = Drive(Begun(Binding()), w, tagged: null);
        True(r.Verdict == Verdict.Completed && m.Status == OperationStatus.Completed, "no tag writing: the exact incoming bytes complete the add (unchanged behaviour)");
        Untouched(w, "untagged");

        w = new World();
        (m, r) = Drive(Begun(Binding()), w, Tagged);
        True(r.Verdict == Verdict.Completed && m.Status == OperationStatus.Completed && m.AdditionFor(3).NewTrackFileId == w.Links[3],
            "tag writing: a metadata-only change (same payload, exactly what stock left) completes the add");
        True(Reconciler.AdditionContent(m.AdditionBindingFor(3), w.Fs(m.Binding).Files[Dest], w.Fs(m.Binding)) == AdditionContentState.MetadataOnlyChange, "classified as a metadata-only change");
        Untouched(w, "tagged");
        True(w.Files[Artist + "/02.lrc"].Content == C('l', 12), "the pre-existing physical lyric of the added track is unchanged");
    }

    public static void LegacyReproduced()
    {
        // beta.3: no payload evidence existed, so a correct, tagged add was unexplainable.
        var w = new World { Payloads = new() };
        var (m, r) = Drive(Begun(Binding()), w, Tagged);
        True(r.Verdict == Verdict.RequiresReview && m.Status == OperationStatus.RequiresReview, "without payload evidence the tagged add is reviewed");
        True(m.ReviewReasons.Single() == Legacy, "with exactly the production reason: " + string.Join("; ", m.ReviewReasons));
        True(m.AdditionFor(3).Phase == AdditionPhase.Planned && m.AdditionFor(3).InFlight && m.Generation == 3, "journal generation 3, addition Planned and in flight (as observed)");
    }

    public static void NegativesStayReviewed()
    {
        var cases = new (string Name, (ContentId, AudioPayloadId?) Placed, Func<World, World>? Setup)[]
        {
            ("changed audio payload (one audio byte differs)", (C('8', 4431971), P('6', 4339373)), null),
            ("truncated transfer (no valid frame chain: no payload identity)", (C('8', 4000000), null), null),
            ("truncated payload with tags rewritten (shorter payload)", (C('8', 4100000), P('7', 4000000)), null),
            ("an unrelated file of another container", (C('8', 5000000), P('7', 4339373, AudioContainer.Flac)), null),
            ("missing incoming payload evidence", Tagged, x => { x.Payloads.Remove(3); return x; }),
            ("evidence with no payload (unsupported container)", Tagged, x => { x.Payloads[3] = null; return x; }),
        };
        foreach (var (name, placed, setup) in cases)
        {
            var w = new World();
            setup?.Invoke(w);
            var (m, r) = Drive(Begun(Binding()), w, placed);
            True(r.Verdict == Verdict.RequiresReview && m.Status == OperationStatus.RequiresReview, $"{name}: must stay reviewed, got {r.Verdict}");
            Untouched(w, name);
        }

        // The file changed AFTER the native import (payload still equal): the boundary record is exact, so it is reviewed.
        var changed = new World();
        var (mm, rr) = Drive(Begun(Binding()), changed, Tagged, stop: "row");
        changed.Links[3] = changed.Rows.Keys.Max();
        changed.Files[Dest] = (C('4', 4431000), Audio);
        (mm, rr) = Drive(mm, changed, Tagged);
        True(rr.Verdict == Verdict.RequiresReview, "bytes changed after the recorded native result: reviewed");

        // Destination conflict: something occupies the destination before the add.
        var conflict = new World();
        conflict.Files[Dest] = Tagged;
        var (mc, rc) = Drive(Begun(Binding()), conflict, Tagged);
        True(rc.Verdict == Verdict.RequiresReview && mc.Generation == 2, "an occupied destination before the add is reviewed and nothing is added");
        True(conflict.Files.ContainsKey(Incoming) && conflict.Links[3] == 0, "nothing moved, nothing linked");

        // Kept audio retagged by stock (e.g. Sync mode): existing library audio keeps its exact whole-file check.
        var kept = new World();
        kept.Files[Artist + "/01.flac"] = (C('k', 401), null);
        var (_, rk) = Drive(Begun(Binding()), kept, Tagged);
        True(rk.Verdict == Verdict.RequiresReview, "any change to existing library audio is reviewed, metadata or not");
    }

    public static void Interruptions()
    {
        // Before the move: nothing placed, the add is abandoned and retried.
        var w = new World();
        var m = Begun(Binding());
        m = JournalEngine.MarkAdditionInFlight(m, 3);
        var r = Reconciler.Reconcile(m, w.Host(), w.Fs(m.Binding));
        True(r.Next?.Action == RecoveryAction.AbandonStep, "crash before the move: observably not started, abandoned");

        // After the move, before the tag write: the exact incoming bytes are placed without a row.
        foreach (var stop in new[] { "moved", "tagged", "boundary" })
        {
            w = new World();
            var (mid, _) = Drive(Begun(Binding()), w, Tagged, stop);
            r = Reconciler.Reconcile(mid, w.Host(), w.Fs(mid.Binding));
            True(r.Verdict == Verdict.OperatorApprovalRequired && r.Next?.Action == RecoveryAction.InsertFreshTrackFileForIncoming,
                $"crash {stop}: the placed file (incoming bytes or verified metadata-only change) is offered for register-placed, got {r.Verdict} {r.Next?.Action}");
            Untouched(w, "crash " + stop);
        }

        // After the row insert, before the link.
        w = new World();
        var (afterRow, _) = Drive(Begun(Binding()), w, Tagged, "row");
        r = Reconciler.Reconcile(afterRow, w.Host(), w.Fs(afterRow.Binding));
        True(r.Verdict == Verdict.OperatorApprovalRequired && r.Next?.Action == RecoveryAction.LinkPlacedRow, "crash between row insert and link: link-placed-row");
        w.Links[3] = r.Next!.NewTrackFileId!.Value;
        var (done, end) = Drive(afterRow, w, Tagged);
        True(end.Verdict == Verdict.Completed && done.Status == OperationStatus.Completed, "after the approved link the operation completes");
    }

    // ---------- operator re-verification (M32) ----------

    private static (OperationManifest Reviewed, World World) Production()
    {
        var w = new World { Payloads = new() };
        var (m, _) = Drive(Begun(Binding()), w, Tagged);
        // The fixed build then supplies the evidence: the payload derived from a whole-file-verified copy of the incoming bytes, and
        // the boundary record the beta.3 importer already wrote after stock's tag write.
        True(w.Boundary[3] == TaggedBytes.Sha256, "beta.3 recorded the post-tag bytes at its boundary");
        w.Payloads[3] = Audio;
        return (m, w);
    }

    public static void ReverifyProduction()
    {
        var (m, w) = Production();
        var plan = Reconciler.Reverify(m, w.Host(), w.Fs(m.Binding), null);
        True(plan.Allowed, "the production operation can be re-verified: " + string.Join("; ", plan.Problems));
        var c = plan.Completed!;
        True(c.Status == OperationStatus.Completed && c.Generation == m.Generation + 1 && c.AdditionFor(3).Phase == AdditionPhase.Added && !c.AdditionFor(3).InFlight &&
             c.AdditionFor(3).NewTrackFileId == w.Links[3] && c.ReviewReasons.SequenceEqual(m.ReviewReasons), "completed in one generation at the observed row; reasons kept as history");
        var decoded = JournalCodec.Decode(JournalCodec.Encode(c), Op, c.BindingDigest);
        True(decoded.Succeeded && decoded.Manifest!.Status == OperationStatus.Completed, "the completed journal encodes and decodes: " + decoded.Error);
        True(Reconciler.Reconcile(c, w.Host(), w.Fs(c.Binding)).Verdict == Verdict.Completed, "and reconciles as Completed");
        Untouched(w, "re-verified");

        // A crash after the journal was saved but before its record: the same re-verification is allowed again, unchanged.
        var again = Reconciler.Reverify(c, w.Host(), w.Fs(c.Binding), null);
        True(again.Allowed && again.Completed == c, "idempotent on the completed journal: " + string.Join("; ", again.Problems));
        // The journal completed but Finish's final proof refused the outcome: allowed on the same evidence, journal unchanged.
        var fw = new World();
        var finished = Drive(Begun(Binding()), fw, Tagged).Item1;
        var completedPlan = Reconciler.Reverify(finished, fw.Host(), fw.Fs(finished.Binding), "additions not proven by path and bytes: [3]");
        True(finished.Status == OperationStatus.Completed && completedPlan.Allowed && completedPlan.Completed == finished, "completed journal, refused outcome: re-verifiable as is");
        True(!Reconciler.Reverify(finished, new World().Host(), new World().Fs(finished.Binding), "additions not proven by path and bytes: [3]").Allowed,
            "but not when the file is not at its destination");
    }

    public static void ReverifyRefusals()
    {
        void Refused(string name, OperationManifest m, World w, string? detail = null)
        {
            var plan = Reconciler.Reverify(m, w.Host(), w.Fs(m.Binding), detail);
            True(!plan.Allowed && plan.Completed is null && !plan.Problems.IsEmpty, $"{name}: must be refused");
        }

        var (m, w) = Production();
        Refused("another review cause (refresh overlap) recorded", JournalEngine.MarkReview(m, "add-only: a stock metadata refresh overlapped the add; the edition cannot be proven unchanged during the add"), w);
        Refused("another cause in the outcome detail", m, w, "track 3 would be REPLACED");

        (m, w) = Production();
        w.Payloads.Remove(3);
        Refused("no payload evidence", m, w);
        (m, w) = Production();
        w.Files[Dest] = (C('8', 4431971), P('6', 4339373));
        Refused("audio payload differs", m, w);
        (m, w) = Production();
        w.Boundary[3] = new string('1', 64);
        Refused("file differs from the recorded native result", m, w);
        (m, w) = Production();
        w.Files[Artist + "/03.flac"] = (C('k', 411), null);
        Refused("kept audio changed", m, w);
        (m, w) = Production();
        w.Files[Artist + "/01.lrc"] = (C('k', 10), null);
        Refused("album lyric changed", m, w);
        (m, w) = Production();
        w.Lyrics.RemoveAll(l => l.LyricFileId == 22);
        Refused("album lyric row missing (re-verification never writes rows)", m, w);
        (m, w) = Production();
        w.Releases = new() { new(70, "11111111-2222-4333-8444-555555555501", false), new(71, "11111111-2222-4333-8444-555555555502", true) };
        Refused("monitored edition changed", m, w);
        (m, w) = Production();
        w.Links[3] = 0;
        Refused("added row not linked (link-placed-row, not re-verification)", m, w);
        (m, w) = Production();
        Refused("an active journal", m with { Status = OperationStatus.Active, ReviewReasons = ImmutableArray<string>.Empty }, w);

        // A second addition that never started: re-verification never imports.
        var two = new World { Payloads = new() };
        var (twoM, _) = Drive(Begun(Binding(secondAddition: true)), two, Tagged);
        two.Payloads[3] = Audio;
        two.Payloads[4] = P('6', 290);
        True(twoM.AdditionFor(4).Phase == AdditionPhase.Planned && !twoM.AdditionFor(4).InFlight, "the second addition never started");
        Refused("a planned addition never started", twoM, two);
        Untouched(two, "refusals");
    }

    /// <summary>
    /// Review finding: only a genuinely ABSENT native checkpoint allows payload-only verification. A VALID checkpoint must equal the
    /// file; one that exists but is malformed, unreadable or names another track or path is never treated as absent.
    /// </summary>
    public static void CheckpointStates()
    {
        AdditionContentState State(World w, OperationManifest m) => Reconciler.AdditionContent(m.AdditionBindingFor(3), w.Fs(m.Binding).Files[Dest], w.Fs(m.Binding));

        // Absent: the supported crash window between stock's tag write and the record.
        var absent = new World();
        var (m, _) = Drive(Begun(Binding()), absent, Tagged, stop: "tagged");
        True(!absent.Boundary.ContainsKey(3) && State(absent, m) == AdditionContentState.MetadataOnlyChange, "absent checkpoint: payload-only verification");
        True(Reconciler.Reconcile(m, absent.Host(), absent.Fs(m.Binding)).Next?.Action == RecoveryAction.InsertFreshTrackFileForIncoming, "absent: register-placed offered");

        // Valid and equal.
        var valid = new World();
        (m, var r) = Drive(Begun(Binding()), valid, Tagged);
        True(r.Verdict == Verdict.Completed && valid.Boundary[3] == TaggedBytes.Sha256, "valid checkpoint equal to the file: completed");

        // Valid but contradictory (the file is not what the native import left).
        var contradictory = new World();
        (m, _) = Drive(Begun(Binding()), contradictory, Tagged, stop: "row");
        contradictory.Boundary[3] = new string('1', 64);
        True(State(contradictory, m) == AdditionContentState.Unverified, "contradictory checkpoint: unverified");
        True(Reconciler.Reconcile(m, contradictory.Host(), contradictory.Fs(m.Binding)).Verdict == Verdict.RequiresReview, "contradictory: review");

        // Present but invalid: never downgraded to payload-only, at any point and also for re-verification.
        foreach (var problem in new[] { "the native checkpoint is malformed or truncated", "the native checkpoint is unreadable: I/O error",
                                        "the native checkpoint names another destination", "the native checkpoint exists but cannot be examined as a regular file" })
        {
            foreach (var stop in new[] { "boundary", "row", null })
            {
                var w = new World();
                (m, r) = Drive(Begun(Binding()), w, Tagged, stop: stop ?? "row");
                if (stop is null) w.Links[3] = w.Rows.Keys.Max();
                w.Boundary.Remove(3);
                w.CheckpointProblem[3] = problem;
                True(State(w, m) == AdditionContentState.Unverified, $"{problem} ({stop ?? "linked"}): unverified despite an equal payload");
                True(Reconciler.Reconcile(m, w.Host(), w.Fs(m.Binding)).Verdict == Verdict.RequiresReview, $"{problem} ({stop ?? "linked"}): review, never a register or link proposal");
                Untouched(w, problem);
            }

            var (reviewed, rw) = Production();
            rw.Boundary.Remove(3);
            rw.CheckpointProblem[3] = problem;
            True(!Reconciler.Reverify(reviewed, rw.Host(), rw.Fs(reviewed.Binding), null).Allowed, $"{problem}: re-verification refused");
        }

        // Exact incoming bytes never depend on a checkpoint (no tag write happened): accepted whatever the checkpoint says.
        var exact = new World();
        exact.CheckpointProblem[3] = "the native checkpoint is malformed or truncated";
        (m, r) = Drive(Begun(Binding()), exact, tagged: null);
        True(r.Verdict == Verdict.Completed, "exact incoming bytes are proven without the checkpoint");
    }

    public static void EngineGuards()
    {
        var (m, w) = Production();
        var row = w.Links[3];
        Throws(() => JournalEngine.CompleteReverified(m with { Status = OperationStatus.Active, ReviewReasons = ImmutableArray<string>.Empty }, new Dictionary<int, int> { [3] = row }), "an active journal");
        Throws(() => JournalEngine.CompleteReverified(m, new Dictionary<int, int>()), "no observed row");
        Throws(() => JournalEngine.CompleteReverified(m, new Dictionary<int, int> { [3] = 11 }), "a kept track's row is not fresh");
        Throws(() => JournalEngine.CompleteReverified(m, new Dictionary<int, int> { [3] = row, [9] = 500 }), "a row for an unbound addition");
        var c = JournalEngine.CompleteReverified(m, new Dictionary<int, int> { [3] = row });
        Throws(() => JournalEngine.CompleteReverified(c, new Dictionary<int, int> { [3] = row }), "a completed journal");
        Throws(() => JournalEngine.MarkReview(c, "x"), "a completed journal is never reopened");
        True(Reconciler.IsAdditionBytesReason(Legacy) && Reconciler.IsAdditionBytesReason("addition 12: added destination bytes differ from the bound incoming content") &&
             !Reconciler.IsAdditionBytesReason("addition 3: dangling track-file link 5 (stale nonzero ID)") && !Reconciler.IsAdditionBytesReason(Legacy + " ") &&
             !Reconciler.IsAdditionBytesReason(null), "the review-reason whitelist is exact");
    }
}
