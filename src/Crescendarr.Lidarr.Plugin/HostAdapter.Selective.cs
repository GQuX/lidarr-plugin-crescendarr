// Completeness-preserving SELECTIVE Add-only: READ-ONLY qualification and executability (every writer build, for diagnostics);
// the IMPORT wiring (command flag, operation mode, recovery) exists only in disposable builds (DISPOSABLE_HOST_BUILD, Executors.cs).
//
// One mode for identification AND execution: stock NEW-DOWNLOAD decisions forced onto the album's MONITORED release with
// the album's existing library files included (IncludeExisting), so a partial set of missing tracks can map to a complete
// release. Identity qualification (Core.Identity.AddOnlyIdentity) selects only independently qualified missing tracks; a
// qualified set is EXECUTABLE only when stock positively approves exactly that set, decided on exactly those files.
// Existing rows count toward completeness only when their physical files are present, unchanged and unambiguous.
#if !CRESCENDARR_AUDIT_BUILD
using System.Collections.Immutable;
using Crescendarr.Core.Identity;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed partial class HostAdapter
    {
        /// <summary>Stock new-download decisions for exactly these files, forced onto <paramref name="release"/> (existing files included by default).</summary>
        public List<ImportDecision<LocalTrack>> DecideSubset(string folder, ICollection<string> keys, DownloadClientItem item, Artist artist, Album album, AlbumRelease release,
            bool includeExisting = true)
        {
            var files = _diskScan.GetAudioFiles(folder).Where(f => keys.Contains(Path.GetFileName(f.FullName))).ToList();
            return _decisions.GetImportDecisions(files, new IdentificationOverrides { Artist = artist, Album = album, AlbumRelease = release },
                new ImportDecisionMakerInfo { DownloadClientItem = item },
                new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = includeExisting, AddNewArtists = false });
        }

        /// <summary>
        /// Typed per-track evidence for identity qualification: EVERY stock per-track import specification, evaluated one by one on
        /// the file's stock identification, accepts. Album-level specifications (completeness, album distance) are deliberately
        /// not part of IDENTITY: they decide EXECUTABILITY, where stock's positive overall approval is required.
        /// </summary>
        private bool TrackSpecificationsAccept(LocalTrack local) => _trackSpecifications.All(s => s.IsSatisfiedBy(local, null).Accepted);

        /// <summary>
        /// The selective observation. With <paramref name="qualify"/> (the completed download): identity qualification over all
        /// of its files, then executability of the qualified missing tracks. Without (the operation's staging copies, which hold
        /// exactly the qualified files): executability only. The returned observation holds ONLY the executable decisions, and
        /// its plan marks exactly them as identity-verified; anything else is Blocked with the reason.
        /// </summary>
        public Observation ObserveSelective(DownloadClientItem item, int clientId, string watchFolder, string decisionFolder, Album operationAlbum = null)
        {
            // The completed download: stock's own identification names the album (it must be exactly one). The staging copies
            // (a partial set): the album is the OPERATION's album, never re-identified from a subset of files.
            var qualify = operationAlbum == null;
            var o = qualify ? Observe(item, clientId, watchFolder, decisionFolder) : ObserveStaged(item, clientId, watchFolder, decisionFolder, operationAlbum);
            o.Selective = true;
            if (o.Album == null || o.MonitoredRelease == null) return o;   // stock found no single album/edition: stays blocked
            var folder = decisionFolder ?? o.Folder;
            if (o.Blocked != null && !o.Blocked.StartsWith("stock import decision rejected", StringComparison.Ordinal)) return o;
            o.Blocked = null;

            if (ExistingIntegrityProblem(o) is { } existing) { o.Blocked = "EXISTING_FILES_UNVERIFIED: " + existing; return o; }

            var allKeys = o.ByCandidate.Keys.ToHashSet(StringComparer.Ordinal);
            HashSet<string> qualified;
            if (qualify)
            {
                // Identity is judged on the DOWNLOAD's own files forced onto the monitored release (existing files are not part
                // of identity: a download's copy of an owned track would otherwise compete with the library file).
                var judged = DecideSubset(folder, allKeys, item, o.Artist, o.Album, o.MonitoredRelease, includeExisting: false);
                o.Identity = Qualify(o, judged);
                qualified = o.Identity.Qualified.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                if (qualified.Count == 0) { o.Blocked = "NO_QUALIFIED_MISSING_TRACK"; return o; }
            }
            else
            {
                qualified = allKeys;
            }

            // Executability: stock must POSITIVELY approve exactly the qualified set, decided on exactly those files.
            var exec = DecideSubset(folder, qualified, item, o.Artist, o.Album, o.MonitoredRelease);
            if (ExistingDecisionProblem(o, exec) is { } ambiguousExec) { o.Blocked = "EXISTING_FILES_UNVERIFIED: " + ambiguousExec; return o; }
            var staged = exec.Where(d => !d.Item.ExistingFile && qualified.Contains(Path.GetFileName(d.Item.Path))).ToList();
            var refused = staged.Where(d => !d.Approved || d.Item.Tracks?.Count != 1 || d.Item.Release?.Id != o.MonitoredRelease.Id ||
                                            (o.Identity != null && o.Identity.Files.Single(f => f.Key == Path.GetFileName(d.Item.Path)).TargetTrackId != d.Item.Tracks[0].Id)).ToList();
            if (staged.Count != qualified.Count || refused.Count > 0)
            {
                o.Blocked = "COMPLETENESS_BLOCKED: stock does not positively approve exactly the qualified set (" +
                            string.Join("; ", refused.Select(d => Path.GetFileName(d.Item.Path) + ": " + string.Join("|", d.Rejections.Select(r => r.Reason))).Distinct().Take(4)) + ")";
                o.SelectiveQualified = qualified;
                return o;
            }

            // The observation now holds ONLY the executable decisions; the unchanged planner marks exactly them verified.
            o.Decisions = staged;
            o.ByCandidate.Clear();
            var shas = new Dictionary<string, string>(o.IncomingSha, StringComparer.Ordinal);
            o.IncomingSha.Clear();
            foreach (var d in staged)
            {
                var key = Path.GetFileName(d.Item.Path);
                o.ByCandidate[key] = d;
                o.IncomingSha[key] = shas.TryGetValue(key, out var sha) ? sha : Disk.Sha(d.Item.Path);
            }

            o.CandidateRelease = o.MonitoredRelease;
            o.SelectiveQualified = qualified;
            o.Plan = BuildPlan(o);
            return o;
        }

        /// <summary>The staging copies of an operation, observed for a KNOWN album (catalog state read fresh).</summary>
        private Observation ObserveStaged(DownloadClientItem item, int clientId, string watchFolder, string folder, Album operationAlbum)
        {
            var o = new Observation { Item = item, ClientDefinitionId = clientId, WatchFolder = watchFolder, Folder = Path.GetFullPath(folder).TrimEnd('/') };
            o.Album = _albums.GetAlbum(operationAlbum.Id);
            o.Artist = _artists.GetArtist(o.Album.ArtistId);
            var albumReleases = _releases.GetReleasesByAlbum(o.Album.Id);
            var monitored = albumReleases.Where(r => r.Monitored).ToList();
            if (monitored.Count != 1) { o.Blocked = $"album has {monitored.Count} monitored releases"; return o; }
            o.MonitoredRelease = monitored[0];
            o.CandidateRelease = monitored[0];
            o.AlbumTracks = _tracks.GetTracksByRelease(o.MonitoredRelease.Id);
            o.CandidateTracks = o.AlbumTracks;
            foreach (var file in _mediaFiles.GetFilesByAlbum(o.Album.Id)) o.TrackFiles[file.Id] = file;
            o.AlbumLyrics = _lyrics.GetFilesByArtist(o.Artist.Id).Where(l => l.AlbumId == o.Album.Id).ToList();
            o.ArtistTrackFileCount = _mediaFiles.GetFilesByArtist(o.Artist.Id).Count;
            foreach (var path in Directory.GetFiles(o.Folder)) o.ByCandidate[Path.GetFileName(path)] = null;
            return o;
        }

        /// <summary>Every owned track of the monitored release: one row, its file present at that path with the row's size, unshared.</summary>
        private string ExistingIntegrityProblem(Observation o)
        {
            foreach (var track in o.AlbumTracks.Where(t => t.TrackFileId > 0))
            {
                if (!o.TrackFiles.TryGetValue(track.TrackFileId, out var file)) return $"track {track.Id}: its file row is not an album row";
                var state = Disk.Probe(file.Path);
                if (state != Disk.PathState.File) return $"track {track.Id}: {file.Path} is {state}";
                if (Disk.HasLinkInChain(file.Path, o.Artist.Path)) return $"track {track.Id}: {file.Path} is reached through a link";
                if (new FileInfo(file.Path).Length != file.Size) return $"track {track.Id}: {file.Path} changed size";
                if (o.AlbumTracks.Count(t => t.TrackFileId == track.TrackFileId) != 1 || _trackRepository.GetTracksByFileId(new List<int> { track.TrackFileId }).Count != 1)
                    return $"track {track.Id}: its file row is shared";
            }

            return null;
        }

        /// <summary>Stock's EXISTING decisions must be exactly the verified owned files, one each (no extra, missing or doubled).</summary>
        private static string ExistingDecisionProblem(Observation o, List<ImportDecision<LocalTrack>> decisions)
        {
            var owned = o.AlbumTracks.Where(t => t.TrackFileId > 0).Select(t => Path.GetFullPath(o.TrackFiles[t.TrackFileId].Path)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var existing = decisions.Where(d => d.Item.ExistingFile).Select(d => Path.GetFullPath(d.Item.Path)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            return owned.SequenceEqual(existing, StringComparer.Ordinal) ? null : $"stock's existing files ({existing.Count}) are not exactly the {owned.Count} verified owned files";
        }

        private IdentityVerdict Qualify(Observation o, List<ImportDecision<LocalTrack>> judged)
        {
            var medium = o.AlbumTracks.GroupBy(t => t.MediumNumber).SelectMany(g => g.OrderBy(t => t.AbsoluteTrackNumber).ThenBy(t => t.Id).Select((t, i) => (t, rank: i + 1)))
                .ToDictionary(x => x.t.Id, x => x.rank);
            var sibling = o.CandidateRelease != null && o.CandidateRelease.Id != o.MonitoredRelease.Id ? o.CandidateRelease : null;
            var release = new ReleaseFact(o.MonitoredRelease.ForeignReleaseId, o.Album.Title, o.MonitoredRelease.Title, o.Artist.Metadata.Value.ForeignArtistId,
                o.Artist.Metadata.Value.Name, Math.Max(1, o.MonitoredRelease.Media?.Count ?? 1),
                o.AlbumTracks.Select(t => new TrackFact(t.Id, t.ForeignRecordingId, (t.OldForeignRecordingIds ?? new List<string>()).ToImmutableArray(), t.ForeignTrackId,
                    (t.OldForeignTrackIds ?? new List<string>()).ToImmutableArray(), t.Title ?? string.Empty, t.MediumNumber, medium[t.Id], t.Duration, t.TrackFileId > 0)).ToImmutableArray(),
                sibling?.ForeignReleaseId, sibling?.Title,
                sibling == null ? default : o.CandidateTracks.Select(t => (t.ForeignTrackId, t.ForeignRecordingId)).ToImmutableArray());
            var facts = judged.Where(d => !d.Item.ExistingFile).Select(d =>
            {
                var local = d.Item;
                var info = local.FileTrackInfo ?? new ParsedTrackInfo();
                AudioTag tag = null;
                try { tag = new AudioTag(local.Path); } catch (Exception) { }
                var readable = tag?.IsValid == true;
                return new FileFact(Path.GetFileName(local.Path), local.Tracks?.Count == 1 && TrackSpecificationsAccept(local), local.Tracks?.Count == 1 ? local.Tracks[0].Id : null,
                    readable ? tag.Title : null, readable ? (int)tag.Track : 0, readable ? (int)tag.Disc : 0, readable ? (int)Math.Round(tag.Duration.TotalMilliseconds) : 0,
                    readable ? tag.Album : null, readable ? (tag.AlbumArtists?.FirstOrDefault() ?? tag.Performers?.FirstOrDefault()) : null,
                    info.RecordingMBId, info.TrackMBId, info.ReleaseMBId, info.ArtistMBId,
                    Uniqueness(local, o.AlbumTracks), Uniqueness(WithoutIds(local, info), o.AlbumTracks));
            }).ToImmutableArray();
            return AddOnlyIdentity.Evaluate(release, facts);
        }

        private static LocalTrack WithoutIds(LocalTrack local, ParsedTrackInfo info) => new LocalTrack
        {
            Path = local.Path,
            FileTrackInfo = new ParsedTrackInfo
            {
                Title = info.Title, CleanTitle = info.CleanTitle, ArtistTitle = info.ArtistTitle, TrackNumbers = info.TrackNumbers, DiscNumber = info.DiscNumber, Duration = info.Duration,
            },
        };

        private static UniquenessFact Uniqueness(LocalTrack local, List<Track> tracks)
        {
            if (local.FileTrackInfo == null || tracks.Count == 0) return null;
            var ranked = tracks.Select(t => (t, dist: DistanceCalculator.TrackDistance(local, t, DistanceCalculator.GetTotalTrackNumber(t, tracks)).NormalizedDistance()))
                .OrderBy(x => x.dist).ThenBy(x => x.t.MediumNumber).ThenBy(x => x.t.AbsoluteTrackNumber).ToList();
            return new UniquenessFact(ranked[0].t.Id, ranked[0].dist, ranked.Count > 1 ? ranked[1].dist : null,
                ranked.Where(x => x.dist <= AddOnlyIdentity.PlausibleDistance).Select(x => x.t.Id).ToImmutableArray());
        }

        public string DescribeSelective(Observation o)
        {
            var files = o.Identity?.Files ?? ImmutableArray<FileVerdict>.Empty;
            return $"download=\"{o.Item.DownloadId}\" planId={(o.Blocked == null ? o.Plan?.PlanId : "none")} executable={o.Blocked == null} blocked=\"{o.Blocked}\" " +
                   $"qualified=[{string.Join(",", files.Where(f => f.Outcome == IdentityOutcome.Qualified).Select(f => f.Key))}] " +
                   $"notMissing={files.Count(f => f.Outcome == IdentityOutcome.NotMissing)} contested=[{string.Join(",", o.Identity?.Contested ?? ImmutableArray<int>.Empty)}] " +
                   $"excluded=[{string.Join(";", files.Where(f => f.Outcome == IdentityOutcome.Excluded).Select(f => f.Key + ":" + string.Join("|", f.Reasons)))}]";
        }
    }
}
#endif
