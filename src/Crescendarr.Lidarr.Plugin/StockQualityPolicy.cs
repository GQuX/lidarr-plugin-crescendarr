// Stock quality comparison for the shared planner. Split out of HostAdapter.cs (M29) unchanged except for the Unknown
// rule, so the native Lidarr suite can test this exact source against stock's real QualityModelComparer.
using System.Collections.Generic;
using System.Linq;
using Crescendarr.Core.Policies;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>Quality comparison supplied by the artist's ACTUAL stock quality profile, never by format or size.</summary>
    public sealed class StockQualityPolicy : IHostQualityPolicy
    {
        private readonly QualityProfile _profile;
        private readonly Dictionary<string, QualityModel> _tokens;

        public StockQualityPolicy(QualityProfile profile, Dictionary<string, QualityModel> tokens)
        {
            _profile = profile;
            _tokens = tokens;
        }

        public static string Token(QualityModel quality) =>
            $"{quality.Quality.Id}:{quality.Quality.Name}:v{quality.Revision.Version}:r{quality.Revision.Real}";

        public IncomingQuality Compare(long albumId, string incomingHostQualityToken, string existingHostQualityToken)
        {
            if (!_tokens.TryGetValue(incomingHostQualityToken, out var incoming) || !_tokens.TryGetValue(existingHostQualityToken, out var existing))
                return IncomingQuality.Incomparable;
            var allowed = _profile.Items.Any(i => (i.Allowed && i.Quality?.Id == incoming.Quality.Id) ||
                (i.Allowed && i.Items != null && i.Items.Any(n => n.Allowed && n.Quality?.Id == incoming.Quality.Id)));
            if (!allowed) return IncomingQuality.Incomparable;

            // M29: an Unknown quality (stock Quality.Unknown, ID 0) carries no ranking evidence. Never infer Upgrade or Keep from it.
            if (incoming.Quality.Id == Quality.Unknown.Id || existing.Quality.Id == Quality.Unknown.Id) return IncomingQuality.Incomparable;
            if (!_profile.UpgradeAllowed) return IncomingQuality.Inferior;
            var compare = new QualityModelComparer(_profile).Compare(incoming, existing);
            return compare > 0 ? IncomingQuality.StrictlyPreferred : compare == 0 ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }
    }
}
