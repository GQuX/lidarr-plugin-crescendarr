// M31b: the one place the audit build reads audio tags: stock Lidarr's AudioTag (TagLib). Its constructor only READS
// (tag regions and stream header); an unparseable file comes back with IsValid=false. Only getters are used (audit-scan).
using System;
using System.Linq;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.MediaFiles;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public static class StockTagReader
    {
        /// <summary>Stock Lidarr's own tag reader (TagLib). Read access only; an unparseable file comes back as IsValid=false.</summary>
        public static TagReading Read(string path)
        {
            var tag = new AudioTag(path);
            if (!tag.IsValid) return new TagReading(InspectionStatus.Unreadable, null, null, null, null, 0, false, "stock tag reader could not parse the file");
            var artist = tag.AlbumArtists?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? tag.Performers?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
            return new TagReading(InspectionStatus.Read, Blank(tag.MusicBrainzTrackId), Blank(tag.MusicBrainzReleaseArtistId), Blank(tag.Title), Blank(artist),
                (int)Math.Round(tag.Duration.TotalMilliseconds), false, null);
        }

        private static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
