// Read-only identity evaluation over plans/*.facts.json (schema 2 or 3). For every candidate file it prints:
//   strict   which of the four embedded MusicBrainz IDs fail the current rule (absent / malformed / mismatch / old-id)
//   m29      the unchanged audit-only provisional assessment (tier + uncertainty codes)
//   policy   the PROPOSED Add-only identity policy (docs/architecture/addonly-identity-policy.md) as a SHADOW verdict
// Nothing here can authorise a write: it is a separate tool that reads JSON files and prints text.
// Usage: identity-eval <facts-folder> [--lines] [--margin 0.10] [--report report.md]
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Crescendarr.Core.Preview;

var folder = args.Length > 0 ? args[0] : throw new ArgumentException("usage: identity-eval <facts-folder> [--lines] [--margin 0.10] [--report report.md]");
var lines = args.Contains("--lines");
string? Arg(string name) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
var margin = double.Parse(Arg("--margin") ?? Policy.ReferenceMargin.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
var reportPath = Arg("--report");
var files = Directory.GetFiles(folder, "*.facts.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
var totals = new Dictionary<string, int>(StringComparer.Ordinal);
void Count(string key, int n = 1) => totals[key] = totals.GetValueOrDefault(key) + n;
var report = new StringBuilder($"# Identity evaluation (shadow policy, margin {margin.ToString("0.00", CultureInfo.InvariantCulture)})\n\n");

foreach (var path in files)
{
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var root = document.RootElement;
    DownloadVerdicts verdicts;
    try
    {
        verdicts = Policy.Evaluate(root, margin);
    }
    catch (Exception error)
    {
        // An evaluator failure never becomes a verdict: the download is reported as not evaluated.
        verdicts = Policy.NotEvaluated(root, error.GetType().Name + ": " + error.Message);
    }

    Count("downloads");
    Count("download:" + verdicts.DownloadVerdict);
    // Schema 4: the WRITER's own selective proposal (identity-qualified vs executable), as computed on the host.
    if (root.TryGetProperty("selective", out var sel) && sel.ValueKind == JsonValueKind.Object)
    {
        var selFiles = sel.GetProperty("files").EnumerateArray().ToList();
        var qualified = selFiles.Count(f => f.GetProperty("outcome").GetString() == "Qualified");
        var executable = sel.GetProperty("executable").GetBoolean();
        var completeness = sel.GetProperty("completenessBlocked").GetBoolean();
        var contested = sel.TryGetProperty("contested", out var ct) && ct.ValueKind == JsonValueKind.Array ? ct.GetArrayLength() : 0;
        Count("writer:identityQualified", qualified);
        Count("writer:executableAdditions", executable ? qualified : 0);
        Count("writer:completenessBlockedAdditions", completeness ? qualified : 0);
        Count("writer:excludedFiles", selFiles.Count(f => f.GetProperty("outcome").GetString() == "Excluded"));
        Count("writer:contestedTargets", contested);
        Console.WriteLine($"SELECTIVE folder=\"{Str(root, "folder")}\" executable={executable} completenessBlocked={completeness} qualified={qualified} " +
                          $"excluded={selFiles.Count(f => f.GetProperty("outcome").GetString() == "Excluded")} contested={contested} blocked=\"{Str(sel, "blocked")}\"");
        report.Append($"### Writer selective proposal: {(executable ? "EXECUTABLE" : completeness ? "COMPLETENESS-BLOCKED" : "not executable")}\n\n" +
                      $"- Identity-qualified additions: {qualified}; executable additions: {(executable ? qualified : 0)}; completeness-blocked additions: {(completeness ? qualified : 0)}\n" +
                      $"- Individually excluded files: {selFiles.Count(f => f.GetProperty("outcome").GetString() == "Excluded")}; contested target tracks: {contested}\n" +
                      (Str(sel, "blocked").Length > 0 ? $"- Not executable because: {Str(sel, "blocked")}\n" : string.Empty) + "\n");

    }
    var title = $"{Str(root, "folder")}";
    Console.WriteLine($"DOWNLOAD folder=\"{title}\" disposition={Str(root, "disposition")} edition={(root.GetProperty("editionMatches").GetBoolean() ? "monitored" : "other")} " +
                      $"source={verdicts.Source} verdict={verdicts.DownloadVerdict} reason=\"{verdicts.DownloadReason}\"");
    report.Append($"## {title}\n\n- Verdict: **{verdicts.DownloadVerdict}** (judged on: {verdicts.Source}){(verdicts.DownloadReason.Length > 0 ? " - " + verdicts.DownloadReason : string.Empty)}\n\n")
          .Append("| File | Target | Strict IDs | Stock approved | M29 | Margin | Verdict | Reasons |\n|---|---|---|---|---|---|---|---|\n");
    foreach (var c in verdicts.Candidates)
    {
        Count("files");
        Count("strict:" + (c.Strict == "ids-match" ? "pass" : "fail"));
        Count("m29:" + c.M29Tier);
        Count("policy:" + c.Verdict);
        foreach (var r in c.Reasons) Count("reason:" + r.Split(':')[0]);
        var m = c.Margin?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-";
        if (lines)
            Console.WriteLine($"CANDIDATE folder=\"{title}\" key=\"{c.Key}\" target={c.Target ?? "-"} targetId={c.TargetId?.ToString(CultureInfo.InvariantCulture) ?? "-"} strict={c.Strict} " +
                              $"stockApproved={c.StockApproved} m29={c.M29Tier}[{string.Join(",", c.M29Codes)}] margin={m} verdict={c.Verdict} reasons=[{string.Join(",", c.Reasons)}]");
        report.Append($"| {Cell(c.Key)} | {Cell(c.Target ?? "-")} | {Cell(c.Strict)} | {c.StockApproved} | {Cell(c.M29Tier)} | {m} | {c.Verdict} | {Cell(string.Join(", ", c.Reasons))} |\n");
    }

    report.Append('\n');
}

Console.WriteLine("IDENTITY_EVAL_SUMMARY margin=" + margin.ToString("0.00", CultureInfo.InvariantCulture) + " " +
                  string.Join(" ", totals.Where(t => !t.Key.StartsWith("reason:", StringComparison.Ordinal)).OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}")));
Console.WriteLine("IDENTITY_EVAL_REASONS " + string.Join(" ", totals.Where(t => t.Key.StartsWith("reason:", StringComparison.Ordinal)).OrderByDescending(t => t.Value).Select(t => $"{t.Key[7..]}={t.Value}")));
if (reportPath != null) File.WriteAllText(reportPath, report.ToString());
return 0;

static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
static string Cell(string value) => value.Replace("|", "\\|");

public sealed record CandidateVerdict(string Key, string? Target, int? TargetId, string Strict, bool StockApproved, string M29Tier, ImmutableArray<string> M29Codes,
    double? Margin, string Verdict, ImmutableArray<string> Reasons);

public sealed record DownloadVerdicts(string Source, string DownloadVerdict, string DownloadReason, ImmutableArray<CandidateVerdict> Candidates);

/// <summary>
/// The PROPOSED Add-only identity policy, evaluated on facts only (shadow). Layers on the unchanged M29 assessment:
///   P1 identification source: the monitored release only. A download that matches it without album-wide rejection is
///      judged on stock's own decisions; otherwise on stock's EXISTING-FILE identification (NewDownload=false) FORCED onto the
///      monitored release (schema 2/3 diagnostics only; the writer's selective path uses NewDownload=true, see schema 4);
///   P2 any album-wide rejection stock still raises in the judged mode blocks the download;
///   I1 an addition needs POSITIVE stock approval of the judged decision (no rejection is ever classified away);
///   I2/I3 M29 Provisional checks on EMBEDDED values for every file (matching IDs never skip them); M29's album-level doubts
///      (album / artist tags, edition, files vs tracks) apply to the whole download (E3);
///   X2 sibling-edition IDs are not conflicts only for the exact catalog relationship;
///   I4 uniqueness: BOTH stock's distance and the distance without embedded IDs single out the target TRACK ID by the
///      margin; missing evidence fails closed;
///   P5 Add-only: the target track (by track ID) has no file;
///   E2 a track is CONTESTED when any excluded file plausibly is it (within stock's per-track acceptance distance, with or
///      without IDs); when the plausible set is unknown (schema 2), every track of the download is contested.
/// </summary>
public static class Policy
{
    public const double ReferenceMargin = 0.10;
    public const double StockTrackThreshold = 0.40;

    private static readonly HashSet<string> AlbumLevelDoubts = new(StringComparer.Ordinal)
    {
        UncertaintyCodes.EditionDisagreement, UncertaintyCodes.HostMatchRejected, UncertaintyCodes.MoreFilesThanTracks,
        UncertaintyCodes.AlbumTagMissing, UncertaintyCodes.AlbumTagMismatch, UncertaintyCodes.AlbumTagInconsistent,
        UncertaintyCodes.ArtistTagMissing, UncertaintyCodes.ArtistTagMismatch, UncertaintyCodes.CollaborativeCredit,
    };

    public static DownloadVerdicts NotEvaluated(JsonElement root, string why) =>
        Blocked("none", "NOT EVALUATED (evaluator error, never a verdict): " + why, root.GetProperty("candidates").EnumerateArray().ToList(), "NOT_EVALUATED");

    public static DownloadVerdicts Evaluate(JsonElement root, double minimumMargin = ReferenceMargin)
    {
        var editionMatches = root.GetProperty("editionMatches").GetBoolean();
        var blocked = root.TryGetProperty("blocked", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
        var originals = root.GetProperty("candidates").EnumerateArray().ToList();
        if (blocked != null || !root.TryGetProperty("monitoredTracks", out var mt) || mt.GetArrayLength() == 0)
            return Blocked("host", "blocked: " + (blocked ?? "no monitored release"), originals);

        // P1: the decisions that will be judged.
        List<JsonElement> chosen;
        string source;
        var albumRejected = originals.Any(c => c.GetProperty("rejections").EnumerateArray().Any(r => r.GetProperty("scope").GetString() == "album"));
        if (editionMatches && !albumRejected)
        {
            chosen = originals;
            source = "monitored";
        }
        else if ((root.TryGetProperty("existingFileIdentification", out var x) || root.TryGetProperty("manualImport", out x)) &&
                 x.ValueKind == JsonValueKind.Object && x.TryGetProperty("candidates", out var forced))
        {
            // Schema 2/3 "manualImport" is EXISTING-FILE identification (NewDownload=false), not stock Manual Import.
            chosen = forced.EnumerateArray().ToList();
            source = "existing-file-monitored";
        }
        else
        {
            return Blocked("none", "no forced re-identification on the monitored release", originals);
        }

        // P2.
        var albumRejections = chosen.SelectMany(c => c.GetProperty("rejections").EnumerateArray())
            .Where(r => r.GetProperty("scope").GetString() == "album").Select(r => r.GetProperty("text").GetString() ?? string.Empty).Distinct().ToList();
        if (albumRejections.Count > 0) return Blocked(source, "album-wide stock rejection in the judged mode: " + string.Join(" | ", albumRejections), originals);

        var tracks = mt.EnumerateArray().ToList();
        var monitored = tracks.Select(t => new CatalogTrack(
            t.GetProperty("recordingId").GetString()!, Ids(t, "oldRecordingIds"), t.GetProperty("releaseTrackId").GetString()!, Ids(t, "oldReleaseTrackIds"),
            t.GetProperty("title").GetString() ?? string.Empty, t.GetProperty("medium").GetInt32(), t.GetProperty("position").GetInt32(), t.GetProperty("durationMs").GetInt32())).ToImmutableArray();
        // Exact TRACK identities (a recording may appear on the release more than once; never resolve that arbitrarily).
        var trackHasFile = tracks.ToDictionary(t => t.GetProperty("id").GetInt32(), t => t.GetProperty("hasFile").GetBoolean());
        var monitoredRelease = root.GetProperty("monitoredRelease");
        var candidateRelease = root.TryGetProperty("candidateRelease", out var cr) && cr.ValueKind == JsonValueKind.Object ? cr : (JsonElement?)null;
        var album = root.GetProperty("album");
        var release = new CatalogRelease(monitoredRelease.GetProperty("mbid").GetString()!, ImmutableArray<string>.Empty,
            album.GetProperty("title").GetString() ?? string.Empty, monitoredRelease.GetProperty("title").GetString() ?? string.Empty,
            root.GetProperty("artistMbid").GetString() ?? string.Empty, album.GetProperty("artist").GetString() ?? string.Empty,
            Math.Max(1, monitoredRelease.GetProperty("media").GetInt32()), monitored);

        var originalByKey = originals.ToDictionary(o => o.GetProperty("key").GetString()!, StringComparer.Ordinal);
        var chosenByKey = chosen.ToDictionary(c => c.GetProperty("key").GetString()!, StringComparer.Ordinal);
        var evidence = new List<CandidateEvidence>();
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        var strictIds = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var c in chosen)
        {
            var key = c.GetProperty("key").GetString()!;
            var original = originalByKey[key];
            var mappedTrack = Track(c, source == "monitored" ? "matchedTrack" : "monitoredTrack");
            var mapped = mappedTrack is { } m ? ImmutableArray.Create(m.GetProperty("recordingId").GetString()!) : ImmutableArray<string>.Empty;
            var trackRejections = c.GetProperty("rejections").EnumerateArray().Where(r => r.GetProperty("scope").GetString() != "album")
                .Select(r => r.GetProperty("text").GetString() ?? string.Empty).ToImmutableArray();
            var distance = c.TryGetProperty("distance", out var d) && d.ValueKind == JsonValueKind.Object ? d.GetProperty("normalized").GetDouble() : (double?)null;
            // I1: positive stock approval of the JUDGED decision, nothing else.
            var accepted = c.GetProperty("stockApproved").GetBoolean() && distance != null;

            var tags = original.GetProperty("tags");
            var readable = original.TryGetProperty("embedded", out var em) && em.ValueKind == JsonValueKind.Object && em.TryGetProperty("readable", out var rd) && rd.GetBoolean();
            var embedded = new EmbeddedTags(Opt(tags, "recordingId"), Opt(tags, "releaseTrackId"), Opt(tags, "releaseId"), Opt(tags, "artistId"),
                readable ? Opt(em, "title") : null, readable ? em.GetProperty("trackNumber").GetInt32() : 0, readable ? em.GetProperty("discNumber").GetInt32() : 0,
                tags.GetProperty("durationMs").GetInt32(), readable ? Opt(em, "album") : null, readable ? (Opt(em, "albumArtist") ?? Opt(em, "artist")) : null);

            if (!editionMatches && source == "existing-file-monitored" && candidateRelease is { } edition &&
                ProvisionalIdentity.NormalizeTitle(embedded.AlbumTitle) == ProvisionalIdentity.NormalizeTitle(edition.GetProperty("title").GetString()))
            {
                embedded = embedded with { AlbumTitle = release.AlbumTitle };
                notes[key] = "SIBLING_EDITION_ALBUM_TAG";
            }

            // X2: exact catalog relationship only.
            if (!editionMatches && source == "existing-file-monitored" && candidateRelease is { } sibling && mappedTrack is { } target &&
                SameId(embedded.RecordingId, target.GetProperty("recordingId").GetString()) &&
                SameId(embedded.ReleaseId, sibling.GetProperty("mbid").GetString()) &&
                root.TryGetProperty("candidateReleaseAlbumId", out var siblingAlbum) && siblingAlbum.ValueKind == JsonValueKind.Number &&
                siblingAlbum.GetInt32() == album.GetProperty("id").GetInt32())
            {
                var siblingTracks = root.TryGetProperty("candidateReleaseTracks", out var st) && st.ValueKind == JsonValueKind.Array ? st.EnumerateArray().ToList() : new List<JsonElement>();
                var releaseTrackOk = siblingTracks.Any(s => SameId(embedded.ReleaseTrackId, s.GetProperty("releaseTrackId").GetString()) &&
                                                            SameId(s.GetProperty("recordingId").GetString(), target.GetProperty("recordingId").GetString()));
                embedded = embedded with { ReleaseId = null, ReleaseTrackId = releaseTrackOk ? null : embedded.ReleaseTrackId };
                notes[key] = "SIBLING_EDITION_IDS";
            }

            strictIds[key] = source == "monitored" && original.GetProperty("idChecks").EnumerateObject().All(p => p.Value.GetString() == "match");
            evidence.Add(new CandidateEvidence(key, false, new HostMatch(accepted, trackRejections, distance), mapped, embedded));
        }

        var judged = evidence.Where(e => e.Host.Accepted && !e.MappedRecordingIds.IsEmpty).ToImmutableArray();
        var assessed = ProvisionalIdentity.Assess(new DownloadEvidence(true, release, judged)).ToDictionary(a => a.CandidateKey, StringComparer.Ordinal);
        var albumDoubts = assessed.Values.SelectMany(a => a.Uncertainty).Where(AlbumLevelDoubts.Contains).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();

        var results = new List<CandidateVerdict>();
        var plausibleSets = new Dictionary<string, HashSet<int>?>(StringComparer.Ordinal);
        foreach (var e in evidence)
        {
            var original = originalByKey[e.CandidateKey];
            var c = chosenByKey[e.CandidateKey];
            var mappedTrack = Track(c, source == "monitored" ? "matchedTrack" : "monitoredTrack");
            int? targetId = mappedTrack is { } t ? t.GetProperty("id").GetInt32() : null;
            var target = mappedTrack is { } tt ? $"{tt.GetProperty("medium").GetInt32()}-{tt.GetProperty("position").GetInt32()}" : null;
            var reasons = new List<string>();
            if (notes.TryGetValue(e.CandidateKey, out var note)) reasons.Add(note);
            string tier;
            ImmutableArray<string> codes;
            if (assessed.TryGetValue(e.CandidateKey, out var a))
            {
                tier = a.Tier == IdentityTier.Provisional && strictIds.GetValueOrDefault(e.CandidateKey) ? "Verified" : a.Tier.ToString();
                codes = a.Uncertainty;
            }
            else { tier = "NotJudged"; codes = ImmutableArray<string>.Empty; }

            // I4: both measures, exact target track ID, fail closed.
            double? margin = null;
            var uniqueOk = targetId != null;
            foreach (var name in new[] { "uniqueness", "uniquenessWithoutIds" })
            {
                if (!original.TryGetProperty(name, out var u) || u.ValueKind != JsonValueKind.Object || !u.TryGetProperty("bestTrackId", out var best))
                {
                    uniqueOk = false;
                    reasons.Add("UNIQUENESS_EVIDENCE_MISSING:" + name);
                    continue;
                }

                var second = u.GetProperty("secondBest");
                var m = second.ValueKind == JsonValueKind.Number ? second.GetDouble() - u.GetProperty("best").GetDouble() : 1.0;
                margin = margin is { } previous ? Math.Min(previous, m) : m;
                uniqueOk &= targetId == best.GetInt32() && m >= minimumMargin;
            }

            plausibleSets[e.CandidateKey] = Plausible(original, tracks);
            string verdict;
            if (e.MappedRecordingIds.IsEmpty) { verdict = "EXCLUDED"; reasons.Add("NOT_ON_MONITORED_RELEASE"); }
            else if (!e.Host.Accepted)
            {
                verdict = "EXCLUDED";
                reasons.Add("NO_POSITIVE_STOCK_APPROVAL");
                reasons.AddRange(e.Host.Rejections.Select(r => "stock:" + r.Split(':')[0]));
            }
            else if (tier is not ("Verified" or "Provisional"))
            {
                verdict = "EXCLUDED";
                reasons.AddRange(codes.Select(code => AlbumLevelDoubts.Contains(code) ? "ALBUM_LEVEL:" + code : code));
            }
            else if (!uniqueOk)
            {
                verdict = "EXCLUDED";
                if (!reasons.Any(r => r.StartsWith("UNIQUENESS_EVIDENCE_MISSING", StringComparison.Ordinal))) reasons.Add("NOT_UNIQUE_ON_MONITORED_RELEASE");
            }
            else if (targetId is { } id && trackHasFile.TryGetValue(id, out var owned) && owned) { verdict = "NOT_MISSING"; reasons.Add(tier == "Verified" ? "VERIFIED" : "CORROBORATED"); }
            else { verdict = tier == "Verified" ? "ADD_VERIFIED" : "ADD_CORROBORATED"; }
            results.Add(new CandidateVerdict(e.CandidateKey, target, targetId, Strict(original), c.GetProperty("stockApproved").GetBoolean(), tier, codes, margin, verdict, reasons.ToImmutableArray()));
        }

        // E2: every track an excluded file maps to or plausibly is; an unknown plausible set contests the whole download.
        var contested = new HashSet<int>();
        var unknown = new List<string>();
        foreach (var r in results.Where(r => r.Verdict == "EXCLUDED"))
        {
            if (r.TargetId is { } id) contested.Add(id);
            if (plausibleSets[r.Key] is { } set) contested.UnionWith(set);
            else unknown.Add(r.Key);
        }

        var final = results.Select(r =>
            !r.Verdict.StartsWith("ADD_", StringComparison.Ordinal) ? r
            : unknown.Count > 0 ? r with { Verdict = "EXCLUDED", Reasons = r.Reasons.Add("CONTESTED_UNKNOWN_PLAUSIBLE_SET:" + unknown.Count) }
            : r.TargetId is { } id && contested.Contains(id) ? r with { Verdict = "EXCLUDED", Reasons = r.Reasons.Add("CONTESTED_TRACK") } : r).ToImmutableArray();
        var adds = final.Count(r => r.Verdict.StartsWith("ADD_", StringComparison.Ordinal));
        var reason = new List<string>();
        if (albumDoubts.Count > 0) reason.Add("album-level identity doubts: " + string.Join(",", albumDoubts));
        if (unknown.Count > 0) reason.Add($"{unknown.Count} excluded file(s) with an unknown plausible-track set (schema 2): every track contested");
        var newDownloadRejections = originals.SelectMany(c => c.GetProperty("rejections").EnumerateArray()).Where(r => r.GetProperty("scope").GetString() == "album")
            .Select(r => r.GetProperty("text").GetString()).Distinct().ToList();
        if (newDownloadRejections.Count > 0) reason.Add("new-download album rejection not raised in existing-file identification: " + string.Join(" | ", newDownloadRejections));
        return new DownloadVerdicts(source, adds > 0 ? "ADDS_POSSIBLE" : "NOTHING_TO_ADD", string.Join("; ", reason), final);
    }

    /// <summary>
    /// Track IDs the file plausibly IS (stock per-track distance within the acceptance threshold, with AND without embedded
    /// IDs). Schema 3 lists them explicitly; schema 2 knows only the best and second-best distances, so a plausible second
    /// track of unknown identity makes the set unknown (null).
    /// </summary>
    private static HashSet<int>? Plausible(JsonElement original, List<JsonElement> tracks)
    {
        var set = new HashSet<int>();
        foreach (var (uniqueness, list) in new[] { ("uniqueness", "plausible"), ("uniquenessWithoutIds", "plausibleWithoutIds") })
        {
            if (original.TryGetProperty(list, out var p) && p.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in p.EnumerateArray()) set.Add(entry.GetProperty("trackId").GetInt32());
                continue;
            }

            if (!original.TryGetProperty(uniqueness, out var u) || u.ValueKind != JsonValueKind.Object) return null;
            if (u.GetProperty("best").GetDouble() <= StockTrackThreshold) set.Add(u.GetProperty("bestTrackId").GetInt32());
            var second = u.GetProperty("secondBest");
            if (second.ValueKind == JsonValueKind.Number && second.GetDouble() <= StockTrackThreshold) return null;
        }

        return set;
    }

    private static DownloadVerdicts Blocked(string source, string reason, List<JsonElement> originals, string verdict = "BLOCKED") =>
        new(source, verdict, reason, originals.Select(o => new CandidateVerdict(o.GetProperty("key").GetString()!, null, null, Strict(o),
            o.GetProperty("stockApproved").GetBoolean(), "NotJudged", ImmutableArray<string>.Empty, null, verdict, ImmutableArray.Create("DOWNLOAD_" + verdict))).ToImmutableArray());

    private static string Strict(JsonElement original)
    {
        var failing = original.GetProperty("idChecks").EnumerateObject().Where(p => p.Value.GetString() != "match").Select(p => p.Name + ":" + p.Value.GetString()).ToList();
        return failing.Count == 0 ? "ids-match" : string.Join("|", failing);
    }

    private static JsonElement? Track(JsonElement e, string name) => e.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.Object ? t : null;
    private static string? Opt(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static ImmutableArray<string> Ids(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToImmutableArray() : ImmutableArray<string>.Empty;
    private static bool SameId(string? a, string? b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y && x != Guid.Empty;
}
