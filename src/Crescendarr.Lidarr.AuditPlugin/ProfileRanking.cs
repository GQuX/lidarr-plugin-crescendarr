// M31a: ranks two copies of one recording by the artist's STOCK quality profile. Split into its own file so the native
// Lidarr suite can test this exact source against stock's QualityModelComparer.
#nullable enable
using System.Collections.Generic;
using System.Linq;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>Ranks copies by the artist's stock profile. Unknown or out-of-profile qualities are never comparable.</summary>
    public sealed class ProfileRanking : IRecordingQualityComparer
    {
        private readonly Dictionary<string, QualityProfile> _profiles;
        private readonly Dictionary<string, QualityModel> _tokens;

        public ProfileRanking(Dictionary<string, QualityProfile> profiles, Dictionary<string, QualityModel> tokens)
        {
            _profiles = profiles;
            _tokens = tokens;
        }

        public IncomingQuality Compare(string profileKey, string a, string b)
        {
            if (!_profiles.TryGetValue(profileKey, out var profile) || !_tokens.TryGetValue(a, out var qa) || !_tokens.TryGetValue(b, out var qb))
                return IncomingQuality.Incomparable;
            if (qa.Quality.Id == Quality.Unknown.Id || qb.Quality.Id == Quality.Unknown.Id) return IncomingQuality.Incomparable;
            if (!InProfile(profile, qa.Quality.Id) || !InProfile(profile, qb.Quality.Id)) return IncomingQuality.Incomparable;
            var sign = new QualityModelComparer(profile).Compare(qa, qb);
            return sign > 0 ? IncomingQuality.StrictlyPreferred : sign == 0 ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }

        private static bool InProfile(QualityProfile profile, int qualityId) =>
            profile.Items.Any(i => i.Quality?.Id == qualityId || (i.Items != null && i.Items.Any(n => n.Quality?.Id == qualityId)));
    }
}
