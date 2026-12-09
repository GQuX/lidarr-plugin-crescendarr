using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

// M32 review: the native post-move checkpoint (boundary-<track>.json) has THREE states on disk. Only a genuinely absent file is
// Absent; anything present that cannot be examined, read, parsed or that contradicts the addition is Invalid, never Absent.
internal static class NativeCheckpointSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M32 native checkpoint: absent / valid / contradictory / malformed / unreadable / unexaminable are distinguished on disk", States),
    };

    private const int Track = 690;
    private const string Destination = "/library/artist/album/02 - Track.mp3";
    private static readonly string Sha = new string('a', 64);

    private static void Check(bool condition, string why)
    {
        if (!condition) throw new Exception(why);
    }

    private static void States()
    {
        var op = Path.Combine(Path.GetTempPath(), "crescendarr-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(op);
        try
        {
            var path = NativeCheckpoint.PathFor(op, Track);
            CheckpointState Read(out string sha, out string why) => NativeCheckpoint.Read(op, Track, Destination, out sha, out why);
            CheckpointState Write(object value)
            {
                File.WriteAllText(path, JsonSerializer.Serialize(value));
                return Read(out _, out _);
            }

            object Good(string kind = "add", int track = Track, string destination = Destination, bool placed = true, string sha = null) =>
                new { boundary = "post-move pre-row", kind, trackId = track, rowId = 0, path = destination, placed, placedSha = sha ?? Sha };

            Check(Read(out var none, out _) == CheckpointState.Absent && none == null, "no file: Absent (the supported crash window)");

            Check(Write(Good()) == CheckpointState.Valid && Read(out var valid, out _) == CheckpointState.Valid && valid == Sha, "a well-formed checkpoint: Valid with its hash");

            // Contradictory: present and parseable, but not a record of THIS addition's placed file.
            Check(Write(Good(kind: "upgrade")) == CheckpointState.Invalid, "another kind: Invalid");
            Check(Write(Good(track: Track + 1)) == CheckpointState.Invalid, "another track: Invalid");
            Check(Write(Good(destination: "/library/elsewhere.mp3")) == CheckpointState.Invalid, "another destination: Invalid");
            Check(Write(Good(placed: false)) == CheckpointState.Invalid, "no placed file recorded: Invalid");
            Check(Write(Good(sha: "XYZ")) == CheckpointState.Invalid, "a malformed hash: Invalid");
            Check(Write(new { kind = "add", trackId = Track, path = Destination, placed = true }) == CheckpointState.Invalid, "no hash: Invalid");

            // Malformed.
            File.WriteAllText(path, "{\"kind\":\"add\",\"trackId\":" + Track + ",\"pla");
            Check(Read(out _, out var truncated) == CheckpointState.Invalid && truncated.Contains("malformed", StringComparison.Ordinal), "truncated JSON: Invalid (malformed)");
            File.WriteAllText(path, "[1,2,3]");
            Check(Read(out _, out _) == CheckpointState.Invalid, "not an object: Invalid");
            File.WriteAllText(path, string.Empty);
            Check(Read(out _, out _) == CheckpointState.Invalid, "empty file: Invalid");

            // Unreadable: larger than the bound.
            File.WriteAllText(path, new string(' ', (int)NativeCheckpoint.MaxBytes + 10) + "{}");
            Check(Read(out _, out var oversized) == CheckpointState.Invalid && oversized.Length > 0, "unreadable (over the size bound): Invalid");

            // Unexaminable: something other than a regular file at the path.
            File.Delete(path);
            Directory.CreateDirectory(path);
            Check(Read(out _, out var directory) == CheckpointState.Invalid && directory.Contains("cannot be examined", StringComparison.Ordinal), "a directory at the path: Invalid");
            Directory.Delete(path);
            Check(Read(out _, out _) == CheckpointState.Absent, "removed again: Absent");
        }
        finally
        {
            Directory.Delete(op, recursive: true);
        }
    }
}
