using System.Diagnostics;
using NzbDrone.Core.Plugins.Crescendarr;

// Writer ownership: the LIVENESS part of the writer reservation (an exclusive OS lock on local AppData). The durable part
// (unresolved operations block every new operation) is exercised by the daemon lanes. Linux only: the writer and its
// path, mount and descriptor checks are POSIX.
internal static class WriterReservationSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("ownership: one reservation per process; a second PROCESS is refused while it is held; process exit releases it", Exclusive),
        ("ownership: removal or replacement of the lock file while held invalidates the reservation", Replaced),
        ("ownership: disabled .NET file locking, network AppData and links are refused before any write", Refusals),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool LinuxOnly(string what)
    {
        if (OperatingSystem.IsLinux()) return false;
        Console.WriteLine($"  ({what}: Linux only)");
        return true;
    }

    private static string NewAppData()
    {
        var appData = Path.Combine(Path.GetTempPath(), "crescendarr-own-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appData);
        return appData;
    }

    /// <summary>Child-process entry: hold the reservation until <c>release</c> exists (or just report a refusal).</summary>
    public static int ChildMain(string[] args)
    {
        var (appData, release) = (args[1], args[2]);
        using var held = WriterReservation.TryAcquire(appData, "child", out var why);
        Console.WriteLine(held != null ? "HELD" : "REFUSED " + why);
        Console.Out.Flush();
        if (held == null) return 1;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(release) && DateTime.UtcNow < deadline) Thread.Sleep(20);
        return 0;
    }

    private static Process Child(string appData, string release, IDictionary<string, string>? environment = null)
    {
        var host = Environment.ProcessPath!;
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(WriterReservationSpecs).Assembly.Location);
        foreach (var a in new[] { "--reservation-child", appData, release }) info.ArgumentList.Add(a);
        foreach (var (k, v) in environment ?? new Dictionary<string, string>()) info.Environment[k] = v;
        return Process.Start(info)!;
    }

    private static void Exclusive()
    {
        if (LinuxOnly("reservation case")) return;
        var appData = NewAppData();
        var release = appData + "-release";
        try
        {
            using (var first = WriterReservation.TryAcquire(appData, "first", out var why))
            {
                Check(first != null, "the reservation can be taken on local AppData: " + why);
                Check(first!.Valid(out var v) && v.Length == 0, "a fresh reservation is valid: " + v);
                Check(WriterReservation.TryAcquire(appData, "second", out var again) == null && again.Contains("already held in this process", StringComparison.Ordinal), "a second reservation in the same process is refused");
            }

            Check(WriterReservation.Current == null, "dispose releases it");
            using var child = Child(appData, release);
            Check(child.StandardOutput.ReadLine() == "HELD", "the child process holds the reservation");
            Check(WriterReservation.TryAcquire(appData, "parent", out var refused) == null && refused.Contains("another Lidarr process", StringComparison.Ordinal) && refused.Contains("purpose=child", StringComparison.Ordinal),
                "while another PROCESS holds it, this process is refused and the holder is named: " + refused);
            File.WriteAllText(release, "go");
            Check(child.WaitForExit(30_000) && child.ExitCode == 0, "the child exits");
            using var after = WriterReservation.TryAcquire(appData, "after-child", out var free);
            Check(after != null, "after the holder's process ended the OS released it: " + free);
        }
        finally
        {
            File.Delete(release);
            Directory.Delete(appData, recursive: true);
        }
    }

    private static void Replaced()
    {
        if (LinuxOnly("replacement case")) return;
        var appData = NewAppData();
        try
        {
            using (var held = WriterReservation.TryAcquire(appData, "held", out var why))
            {
                Check(held != null, why);
                File.Delete(WriterReservation.LockPath(appData));
                Check(!held!.Valid(out var removed) && removed.Contains("removed or replaced", StringComparison.Ordinal), "a removed lock file invalidates the reservation: " + removed);
            }

            using (var held = WriterReservation.TryAcquire(appData, "held", out var why))
            {
                Check(held != null, why);
                File.Delete(WriterReservation.LockPath(appData));
                File.WriteAllText(WriterReservation.LockPath(appData), "replacement");   // a new file at the same path
                Check(!held!.Valid(out var replaced), "a replaced lock file (new inode at the same path) invalidates the reservation: " + replaced);
            }
        }
        finally
        {
            Directory.Delete(appData, recursive: true);
        }
    }

    private static void Refusals()
    {
        Check(WriterReservation.IsNetworkFileSystem("cifs") && WriterReservation.IsNetworkFileSystem("nfs4") && WriterReservation.IsNetworkFileSystem("fuse.sshfs") && WriterReservation.IsNetworkFileSystem(null),
            "network and unknown filesystems are refused for AppData");
        Check(!WriterReservation.IsNetworkFileSystem("ext4") && !WriterReservation.IsNetworkFileSystem("xfs") && !WriterReservation.IsNetworkFileSystem("btrfs") && !WriterReservation.IsNetworkFileSystem("overlay"),
            "local filesystems are accepted");
        if (LinuxOnly("refusal cases")) return;

        var appData = NewAppData();
        try
        {
            using var child = Child(appData, appData + "-never", new Dictionary<string, string> { ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1" });
            var line = child.StandardOutput.ReadLine();
            child.WaitForExit(30_000);
            Check(line != null && line.StartsWith("REFUSED", StringComparison.Ordinal) && line.Contains("file locking is disabled", StringComparison.Ordinal), "disabled .NET file locking is refused: " + line);
            Check(!File.Exists(WriterReservation.LockPath(appData)), "nothing was written when refused");

            var outside = appData + "-outside";
            Directory.CreateDirectory(outside);
            Directory.CreateSymbolicLink(Path.Combine(appData, JournalRoot.MarkerFolder), outside);
            Check(WriterReservation.TryAcquire(appData, "linked", out var why) == null && why.Contains("link", StringComparison.Ordinal), "a reservation folder reached through a link is refused: " + why);
            Check(!File.Exists(Path.Combine(outside, "writer.lock")), "nothing was created through the link");
            Directory.Delete(Path.Combine(appData, JournalRoot.MarkerFolder));
            Directory.Delete(outside, recursive: true);
        }
        finally
        {
            Directory.Delete(appData, recursive: true);
        }
    }
}
