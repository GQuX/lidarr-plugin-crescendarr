// Read-only identity evaluation over plans/*.facts.json (schema 1). For every candidate file it prints:
//   strict   which of the four embedded MusicBrainz IDs fail the current rule (absent / malformed / mismatch / old-id)
//   m29      the unchanged audit-only provisional assessment (tier + uncertainty codes)
//   policy   the PROPOSED Add-only identity policy (docs/architecture/addonly-identity-policy.md) as a SHADOW verdict
// Nothing here can authorise a write: it is a separate tool that reads JSON files and prints text.
// Usage: dotnet run --project tools/identity-eval -- <folder-with-facts.json> [--lines]
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Crescendarr.Core.Preview;

var folder = args.Length > 0 ? args[0] : throw new ArgumentException("usage: identity-eval <facts-folder> [--lines]");
var lines = args.Contains("--lines");
var files = Directory.GetFiles(folder, "*.facts.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
var totals = new Dictionary<string, int>(StringComparer.Ordinal);
void Count(string key, int n = 1) => totals[key] = totals.GetValueOrDefault(key) + n;

foreach (var path in files)
{
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var verdicts = Policy.Evaluate(document.RootElement);
    var root = document.RootElement;
    Count("downloads");
    Count("download:" + verdicts.DownloadVerdict);
    Console.WriteLine($"DOWNLOAD folder=\"{Str(root, "folder")}\" disposition={Str(root, "disposition")} edition={(root.GetProperty("editionMatches").GetBoolean() ? "monitored" : "other")} " +
                      $"source={verdicts.Source} verdict={verdicts.DownloadVerdict} reason=\"{verdicts.DownloadReason}\"");
    foreach (var c in verdicts.Candidates)
    {
        Count("files");
        Count("strict:" + (c.Strict == "ids-match" ? "pass" : "fail"));
        Count("m29:" + c.M29Tier);
        Count("policy:" + c.Verdict);
        if (lines)
            Console.WriteLine($"CANDIDATE folder=\"{Str(root, "folder")}\" key=\"{c.Key}\" target={c.Target ?? "-"} strict={c.Strict} stockApproved={c.StockApproved} " +
                              $"m29={c.M29Tier}[{string.Join(",", c.M29Codes)}] margin={c.Margin?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"} " +
                              $"verdict={c.Verdict} reasons=[{string.Join(",", c.Reasons)}]");
    }
}

Console.WriteLine("IDENTITY_EVAL_SUMMARY " + string.Join(" ", totals.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}")));
return 0;

static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;

public sealed record CandidateVerdict(string Key, string? Target, string Strict, bool StockApproved, string M29Tier, ImmutableArray<string> M29Codes,
    double? Margin, string Verdict, ImmutableArray<string> Reasons);

public sealed record DownloadVerdicts(string Source, string DownloadVerdict, string DownloadReason, ImmutableArray<CandidateVerdict> Candidates);

/// <summary>
/// The PROPOSED Add-only identity policy, evaluated on facts only (shadow). Layers on the unchanged M29 assessment:
///   P1 identification source: the monitored release only. A download that matches it without album-wide rejection is
///      judged on stock's own decisions; otherwise on stock's Manual Import re-identification FORCED onto the monitored
///      release (stock's decision for another edition would switch the monitored release on import);
///   P2 any album-wide rejection stock still raises in the judged mode blocks the download; per-track stock rejections
///      (other than quality) exclude that file;
///   P3 per-file identity: Verified, or M29 Provisional with the release / release-track ID tags of a SIBLING edition of the
///      same album (only when the recording ID agrees) not counted as conflicts;
///   P4 uniqueness: stock's best track for the file is the mapped track, by a margin of at least MinimumMargin;
///   P5 Add-only: the mapped monitored track has no file;
///   P6 exclusion: failing files are excluded; any track an excluded file maps to, or is within stock's per-track
///      acceptance distance of, is CONTESTED and gets nothing.
/// </summary>
public static class Policy
{
    public const double MinimumMargin = 0.10;
    public const double StockTrackThreshold = 0.40;
    public static DownloadVerdicts Evaluate(JsonElement root)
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
        else if (root.TryGetProperty("manualImport", out var x) && x.ValueKind == JsonValueKind.Object && x.TryGetProperty("candidates", out var forced))
        {
            // Stock's Manual Import mode on the monitored release: no new-download completeness checks; per-track checks apply.
            chosen = forced.EnumerateArray().ToList();
            source = "manual-monitored";
        }
        else
        {
            return Blocked("none", "no stock Manual Import re-identification on the monitored release", originals);
        }

        // P2: album-wide stock rejections.
        var albumRejections = chosen.SelectMany(c => c.GetProperty("rejections").EnumerateArray())
            .Where(r => r.GetProperty("scope").GetString() == "album").Select(r => r.GetProperty("text").GetString() ?? string.Empty).Distinct().ToList();
        // P2: any album-wide rejection that stock still raises in the judged mode blocks the whole download.
        if (albumRejections.Count > 0) return Blocked(source, "album-wide stock rejection: " + string.Join(" | ", albumRejections), originals);

        var monitored = mt.EnumerateArray().Select(t => new CatalogTrack(
            t.GetProperty("recordingId").GetString()!, Ids(t, "oldRecordingIds"), t.GetProperty("releaseTrackId").GetString()!, Ids(t, "oldReleaseTrackIds"),
            t.GetProperty("title").GetString() ?? string.Empty, t.GetProperty("medium").GetInt32(), t.GetProperty("position").GetInt32(), t.GetProperty("durationMs").GetInt32())).ToImmutableArray();
        var hasFile = mt.EnumerateArray().ToDictionary(t => t.GetProperty("recordingId").GetString()!, t => t.GetProperty("hasFile").GetBoolean(), StringComparer.OrdinalIgnoreCase);
        var monitoredRelease = root.GetProperty("monitoredRelease");
        var candidateRelease = root.TryGetProperty("candidateRelease", out var cr) && cr.ValueKind == JsonValueKind.Object ? cr : (JsonElement?)null;
        var album = root.GetProperty("album");
        var release = new CatalogRelease(monitoredRelease.GetProperty("mbid").GetString()!, ImmutableArray<string>.Empty,
            album.GetProperty("title").GetString() ?? string.Empty, monitoredRelease.GetProperty("title").GetString() ?? string.Empty,
            root.GetProperty("artistMbid").GetString() ?? string.Empty, album.GetProperty("artist").GetString() ?? string.Empty,
            Math.Max(1, monitoredRelease.GetProperty("media").GetInt32()), monitored);

        var originalByKey = originals.ToDictionary(o => o.GetProperty("key").GetString()!, StringComparer.Ordinal);
        var evidence = new List<CandidateEvidence>();
        var siblingNotes = new Dictionary<string, string>(StringComparer.Ordinal);
        var strictIds = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var c in chosen)
        {
            var key = c.GetProperty("key").GetString()!;
            var original = originalByKey[key];
            var mappedTrack = Track(c, source == "monitored" ? "matchedTrack" : "monitoredTrack");
            var mapped = mappedTrack is { } m ? ImmutableArray.Create(m.GetProperty("recordingId").GetString()!) : ImmutableArray<string>.Empty;
            var trackRejections = c.GetProperty("rejections").EnumerateArray().Where(r => r.GetProperty("scope").GetString() == "track")
                .Select(r => r.GetProperty("text").GetString() ?? string.Empty).ToImmutableArray();
            var distance = c.TryGetProperty("distance", out var d) && d.ValueKind == JsonValueKind.Object ? d.GetProperty("normalized").GetDouble() : (double?)null;
            var accepted = trackRejections.IsEmpty && distance != null;
            // Title / number / disc / album / artist: what the file EMBEDS (schema 2), never stock's file-name fallbacks.
            // IDs only ever come from tags; the length is the decoded length.
            var tags = original.GetProperty("tags");
            var emb = original.TryGetProperty("embedded", out var em) && em.ValueKind == JsonValueKind.Object ? em : tags;
            var readable = !original.TryGetProperty("embedded", out _) || (em.TryGetProperty("readable", out var rd) && rd.GetBoolean());
            var embedded = new EmbeddedTags(Opt(tags, "recordingId"), Opt(tags, "releaseTrackId"), Opt(tags, "releaseId"), Opt(tags, "artistId"),
                readable ? Opt(emb, "title") : null, readable ? emb.GetProperty("trackNumber").GetInt32() : 0, readable ? emb.GetProperty("discNumber").GetInt32() : 0,
                tags.GetProperty("durationMs").GetInt32(), readable ? Opt(emb, "album") : null,
                readable ? (Opt(emb, "albumArtist") ?? Opt(emb, "artist")) : null);

            // P3a: forced cross-edition: an album tag naming the sibling (candidate) edition is consistent with the album.
            if (!editionMatches && source == "manual-monitored" && candidateRelease is { } edition &&
                ProvisionalIdentity.NormalizeTitle(embedded.AlbumTitle) == ProvisionalIdentity.NormalizeTitle(edition.GetProperty("title").GetString()))
            {
                embedded = embedded with { AlbumTitle = release.AlbumTitle };
                siblingNotes[key] = "SIBLING_EDITION_ALBUM_TAG";
            }

            // P3: sibling-edition tags. Only for a forced cross-edition match whose embedded RECORDING agrees with the monitored
            // track: the release / release-track IDs and album title of the candidate edition are then not conflicts.
            // Exact catalog relationship only: the sibling release belongs to THIS album, and the embedded release-track ID is a
            // track OF that release whose recording is the target's recording. Any other sibling ID stays a conflict.
            if (!editionMatches && source == "manual-monitored" && candidateRelease is { } sibling && mappedTrack is { } target &&
                SameId(embedded.RecordingId, target.GetProperty("recordingId").GetString()) &&
                SameId(embedded.ReleaseId, sibling.GetProperty("mbid").GetString()) &&
                root.TryGetProperty("candidateReleaseAlbumId", out var siblingAlbum) && siblingAlbum.ValueKind == JsonValueKind.Number &&
                siblingAlbum.GetInt32() == album.GetProperty("id").GetInt32())
            {
                var siblingTracks = root.TryGetProperty("candidateReleaseTracks", out var st) && st.ValueKind == JsonValueKind.Array ? st.EnumerateArray().ToList() : new List<JsonElement>();
                var releaseTrackOk = siblingTracks.Any(x => SameId(embedded.ReleaseTrackId, x.GetProperty("releaseTrackId").GetString()) &&
                                                             SameId(x.GetProperty("recordingId").GetString(), target.GetProperty("recordingId").GetString()));
                embedded = embedded with
                {
                    ReleaseId = null,
                    ReleaseTrackId = releaseTrackOk ? null : embedded.ReleaseTrackId,
                    AlbumTitle = ProvisionalIdentity.NormalizeTitle(embedded.AlbumTitle) == ProvisionalIdentity.NormalizeTitle(sibling.GetProperty("title").GetString())
                        ? release.AlbumTitle : embedded.AlbumTitle,
                };
                siblingNotes[key] = "SIBLING_EDITION_IDS";
            }

            // P3b: embedded IDs that agree with stock's match are NOT independent proof (stock chose the track using those same
            // IDs: a self-consistently mistagged file "matches" its wrong track). Every file, tagged or not, must also pass the
            // title / position / duration corroboration, so the assessment never takes the strict shortcut.
            strictIds[key] = source == "monitored" && original.GetProperty("idChecks").EnumerateObject().All(p => p.Value.GetString() == "match");
            evidence.Add(new CandidateEvidence(key, false, new HostMatch(accepted, trackRejections, distance), mapped, embedded));
        }

        // M29 is album-wide for "any host rejection": judge the files that PASS stock's per-track checks together, and
        // exclude the rejected ones individually (P2/P6). Files mapped to no monitored track are excluded (bonus tracks).
        var judged = evidence.Where(e => e.Host.Accepted && !e.MappedRecordingIds.IsEmpty).ToImmutableArray();
        var assessed = ProvisionalIdentity.Assess(new DownloadEvidence(true, release, judged)).ToDictionary(a => a.CandidateKey, StringComparer.Ordinal);

        var results = new List<CandidateVerdict>();
        foreach (var e in evidence)
        {
            var original = originalByKey[e.CandidateKey];
            var c = chosen.First(x => x.GetProperty("key").GetString() == e.CandidateKey);
            var mappedTrack = Track(c, source == "monitored" ? "matchedTrack" : "monitoredTrack");
            var target = mappedTrack is { } t ? $"{t.GetProperty("medium").GetInt32()}-{t.GetProperty("position").GetInt32()}" : null;
            var strict = Strict(original);
            var reasons = new List<string>();
            if (siblingNotes.TryGetValue(e.CandidateKey, out var note)) reasons.Add(note);
            string tier;
            ImmutableArray<string> codes;
            if (assessed.TryGetValue(e.CandidateKey, out var a))
            {
                tier = a.Tier == IdentityTier.Provisional && strictIds.GetValueOrDefault(e.CandidateKey) ? "Verified" : a.Tier.ToString();
                codes = a.Uncertainty;
            }
            else { tier = "NotJudged"; codes = ImmutableArray<string>.Empty; }

            // P4: uniqueness on the monitored release (stock's own track distance, best vs second best).
            // Both stock's normal distance AND the distance without embedded IDs must single out the target (the IDs must not be
            // what makes the match look unique).
            double? margin = null;
            var uniqueOk = target != null;
            foreach (var name in new[] { "uniqueness", "uniquenessWithoutIds" })
            {
                if (!original.TryGetProperty(name, out var u) || u.ValueKind != JsonValueKind.Object)
                {
                    if (name == "uniqueness") uniqueOk = false;
                    continue;
                }

                var second = u.GetProperty("secondBest");
                var m = second.ValueKind == JsonValueKind.Number ? second.GetDouble() - u.GetProperty("best").GetDouble() : 1.0;
                margin = margin is { } previous ? Math.Min(previous, m) : m;
                uniqueOk &= u.GetProperty("bestPosition").GetString() == target && m >= MinimumMargin;
            }

            string verdict;
            if (e.MappedRecordingIds.IsEmpty) { verdict = "EXCLUDED"; reasons.Add("NOT_ON_MONITORED_RELEASE"); }
            else if (!e.Host.Accepted) { verdict = "EXCLUDED"; reasons.Add("STOCK_TRACK_REJECTION"); reasons.AddRange(e.Host.Rejections.Select(r => r.Split(':')[0])); }
            else if (tier is not ("Verified" or "Provisional")) { verdict = "EXCLUDED"; reasons.AddRange(codes); }
            else if (!uniqueOk) { verdict = "EXCLUDED"; reasons.Add(margin == null ? "UNIQUENESS_UNKNOWN" : "NOT_UNIQUE_ON_MONITORED_RELEASE"); }
            else if (hasFile.TryGetValue(e.MappedRecordingIds[0], out var owned) && owned) { verdict = "NOT_MISSING"; reasons.Add(tier == "Verified" ? "VERIFIED" : "CORROBORATED"); }
            else { verdict = tier == "Verified" ? "ADD_VERIFIED" : "ADD_CORROBORATED"; }
            results.Add(new CandidateVerdict(e.CandidateKey, target, strict, original.GetProperty("stockApproved").GetBoolean(), tier, codes, margin, verdict, reasons.ToImmutableArray()));
        }

        // P6: a track that any excluded file maps to (or is closest to) is CONTESTED: nothing is added to it.
        var contested = results.Where(r => r.Verdict == "EXCLUDED" && r.Target != null).Select(r => r.Target!).ToHashSet(StringComparer.Ordinal);
        foreach (var r in results.Where(r => r.Verdict == "EXCLUDED"))
        {
            var o = originalByKey[r.Key];
            // Only a track the excluded file plausibly IS: within stock's own per-track acceptance threshold (0.4).
            if (o.TryGetProperty("uniqueness", out var u) && u.ValueKind == JsonValueKind.Object && u.GetProperty("best").GetDouble() <= StockTrackThreshold)
                contested.Add(u.GetProperty("bestPosition").GetString()!);
        }
        var final = results.Select(r => r.Verdict.StartsWith("ADD_", StringComparison.Ordinal) && r.Target != null && contested.Contains(r.Target)
            ? r with { Verdict = "EXCLUDED", Reasons = r.Reasons.Add("CONTESTED_TRACK") } : r).ToImmutableArray();
        var adds = final.Count(r => r.Verdict.StartsWith("ADD_", StringComparison.Ordinal));
        var newDownloadRejections = originals.SelectMany(c => c.GetProperty("rejections").EnumerateArray()).Where(r => r.GetProperty("scope").GetString() == "album")
            .Select(r => r.GetProperty("text").GetString()).Distinct().ToList();
        return new DownloadVerdicts(source, adds > 0 ? "ADDS_POSSIBLE" : "NOTHING_TO_ADD",
            newDownloadRejections.Count > 0 ? "new-download album rejection not raised in Manual Import mode: " + string.Join(" | ", newDownloadRejections) : string.Empty, final);
    }

    private static DownloadVerdicts Blocked(string source, string reason, List<JsonElement> originals) =>
        new(source, "BLOCKED", reason, originals.Select(o => new CandidateVerdict(o.GetProperty("key").GetString()!, null, Strict(o),
            o.GetProperty("stockApproved").GetBoolean(), "NotJudged", ImmutableArray<string>.Empty, null, "BLOCKED", ImmutableArray.Create("DOWNLOAD_BLOCKED"))).ToImmutableArray());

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
