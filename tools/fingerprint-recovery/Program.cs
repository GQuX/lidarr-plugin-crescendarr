// M31b-2b.1: offline two-phase recovery of the fingerprint reservation (design §2.4, §10).
//   inspect <crescendarr-audit state folder>
//   recover <state folder> --token T --version V --confirm "PHRASE" --lidarr-stopped [--attest "host-level attestation"]
// Inspection is genuinely read-only: it never creates the store, takes no lock and removes nothing. Recovery reopens
// an ESTABLISHED store only (never initializes one), clears exactly the inspected token+version, never kills a process
// and never touches staging files. Run it ONLY with Lidarr stopped: the tool cannot verify that (Lidarr may run in
// another container), so the operator attests it with --lidarr-stopped; a Lidarr process visible from here is refused
// as a best-effort extra check. --attest is an operator statement, not machine-verified proof. A verified reboot is
// the preferred recovery for unidentified or unverifiable processes.
using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("inspect" or "recover"))
        {
            Console.Error.WriteLine("usage: inspect <state-folder> | recover <state-folder> --token T --version V --confirm PHRASE --lidarr-stopped [--attest TEXT]");
            return 2;
        }

        var state = Path.GetFullPath(args[1]).TrimEnd('/');
        if (Path.GetFileName(state) != "crescendarr-audit")
        {
            Console.Error.WriteLine("refusing: the state folder must be Crescendarr's 'crescendarr-audit' folder");
            return 2;
        }

        var folder = Path.Combine(state, "fingerprint");
        var view = LinuxProcView.Instance;
        if (args[0] == "inspect")
        {
            var (reader, why) = FileSlotStore.OpenReadOnly(folder);
            if (reader == null)
            {
                Console.Error.WriteLine("refusing: " + why);
                return 3;
            }

            Console.WriteLine(JsonSerializer.Serialize(new { reader.StoreId, Inspection = SlotRecovery.Inspect(reader, view) }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        string? Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var stopped = Array.IndexOf(args, "--lidarr-stopped") >= 0;
        var visible = VisibleLidarr();
        if (stopped && visible != null)
        {
            Console.WriteLine("KEPT a Lidarr process is visible from here (" + visible + "): stop Lidarr first");
            return 1;
        }

        var (store, refusal) = FileSlotStore.Open(folder, expectedStoreId: null);
        if (store == null)
        {
            Console.Error.WriteLine("refusing: " + refusal);
            return 3;
        }

        var (cleared, outcome) = SlotRecovery.RecoverOffline(store, view, Arg("--token") ?? string.Empty, Arg("--version") ?? string.Empty,
            Arg("--confirm") ?? string.Empty, Arg("--attest"), stopped);
        Console.WriteLine((cleared ? "CLEARED " : "KEPT ") + outcome);
        return cleared ? 0 : 1;
    }

    /// <summary>
    /// Best effort only: a process named Lidarr visible in THIS PID namespace. Absence proves nothing (another container,
    /// another namespace, hidepid); presence is a reason to refuse.
    /// </summary>
    private static string? VisibleLidarr()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(dir);
                if (!int.TryParse(name, out var pid) || pid == Environment.ProcessId) continue;
                try
                {
                    var comm = File.ReadAllText(Path.Combine(dir, "comm")).Trim();
                    if (comm.Equals("Lidarr", StringComparison.OrdinalIgnoreCase)) return $"pid {pid}";
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return null;
    }
}
