using NzbDrone.Core.Plugins.Crescendarr;

// #72: the storage gate's local behaviour (a reachable folder answers; a missing folder or a file is refused; no latch is
// left behind). The frozen-share latch itself is exercised on a real kernel CIFS mount by the #93 daemon lanes.
internal static class StorageGateSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("#72 storage gate: a reachable folder answers; missing folders and files are refused without latching", Local),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Local()
    {
        var folder = Path.Combine(Path.GetTempPath(), "crescendarr-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Check(StorageGate.Responsive(folder, TimeSpan.FromSeconds(10), out var why) && why.Length == 0, "an empty reachable folder answers: " + why);
            File.WriteAllText(Path.Combine(folder, "a.flac"), "x");
            Check(StorageGate.Responsive(folder, TimeSpan.FromSeconds(10), out _), "a folder with entries answers");
            Check(!StorageGate.Responsive(Path.Combine(folder, "missing"), TimeSpan.FromSeconds(10), out var missing) && (missing.Contains("FileNotFound", StringComparison.Ordinal) || missing.Contains("DirectoryNotFound", StringComparison.Ordinal)),
                "a missing folder is refused with its error: " + missing);
            Check(!StorageGate.Responsive(Path.Combine(folder, "a.flac"), TimeSpan.FromSeconds(10), out var file) && file.Contains("not a directory", StringComparison.Ordinal), "a file is refused: " + file);
            Check(StorageGate.Latched == null, "no latch after probes that answered (even with errors)");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
