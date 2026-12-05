// M31b-2b.1: offline two-phase recovery of the fingerprint reservation (design §2.4, §10).
//   inspect <crescendarr-audit state folder>
//   recover <state folder> --token T --version V --confirm "PHRASE" [--evidence "host-level evidence"]
// Run ONLY with Lidarr stopped. Inspection is read-only. Recovery clears exactly the inspected token+version, never
// kills a process and never touches staging files. A verified reboot is the preferred recovery for unidentified processes.
using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("inspect" or "recover"))
        {
            Console.Error.WriteLine("usage: inspect <state-folder> | recover <state-folder> --token T --version V --confirm PHRASE [--evidence TEXT]");
            return 2;
        }

        var state = Path.GetFullPath(args[1]).TrimEnd('/');
        if (Path.GetFileName(state) != "crescendarr-audit")
        {
            Console.Error.WriteLine("refusing: the state folder must be Crescendarr's 'crescendarr-audit' folder");
            return 2;
        }

        var (store, refusal) = FileSlotStore.Open(Path.Combine(state, "fingerprint"));
        if (store == null)
        {
            Console.Error.WriteLine("refusing: " + refusal);
            return 3;
        }

        var view = LinuxProcView.Instance;
        if (args[0] == "inspect")
        {
            Console.WriteLine(JsonSerializer.Serialize(SlotRecovery.Inspect(store, view), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        string Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var (cleared, why) = SlotRecovery.RecoverOffline(store, view, Arg("--token") ?? string.Empty, Arg("--version") ?? string.Empty, Arg("--confirm") ?? string.Empty, Arg("--evidence"));
        Console.WriteLine((cleared ? "CLEARED " : "KEPT ") + why);
        return cleared ? 0 : 1;
    }
}
