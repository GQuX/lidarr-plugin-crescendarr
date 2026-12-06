using System.Diagnostics;
using NzbDrone.Core.Plugins.Crescendarr;

// Writer ownership: the liveness part of the writer reservation (an exclusive OS lock on <root>/crescendarr/writer.lock).
// Proven between SEPARATE PROCESSES on one host (local filesystem). The durable part (unresolved operations block every
// new operation) is exercised by the daemon lanes.
internal static class WriterReservationSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("ownership: one writer reservation per process; a second process is refused while it is held; process exit releases it", Exclusive),
        ("ownership: the reservation is never taken through a link leaving the root", Links),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Child-process entry: hold the reservation until <c>release</c> exists, then exit.</summary>
    public static int ChildMain(string[] args)
    {
        var (root, release) = (args[1], args[2]);
        using var held = WriterReservation.TryAcquire(root, "child", out var why);
        Console.WriteLine(held != null ? "HELD" : "REFUSED " + why);
        Console.Out.Flush();
        if (held == null) return 1;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(release) && DateTime.UtcNow < deadline) Thread.Sleep(20);
        return 0;
    }

    private static void Exclusive()
    {
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("  (reservation case: Linux only; the writer and its path checks are POSIX)");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "crescendarr-own-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var release = Path.Combine(Path.GetTempPath(), "crescendarr-own-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var first = WriterReservation.TryAcquire(root, "first", out var why))
            {
                Check(first != null, "the reservation can be taken: " + why);
                Check(WriterReservation.TryAcquire(root, "second", out var again) == null && again.Contains("already held in this process", StringComparison.Ordinal), "a second reservation in the same process is refused");
            }

            Check(WriterReservation.TryAcquire(root, "after-dispose", out _) is { } reacquired && Release(reacquired), "dispose releases it");

            var host = Environment.ProcessPath!;
            var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(WriterReservationSpecs).Assembly.Location);
            foreach (var a in new[] { "--reservation-child", root, release }) info.ArgumentList.Add(a);
            using var child = Process.Start(info)!;
            var line = child.StandardOutput.ReadLine();
            Check(line == "HELD", "the child process holds the reservation: " + line);

            Check(WriterReservation.TryAcquire(root, "parent", out var refused) == null && refused.Contains("another Lidarr process", StringComparison.Ordinal) && refused.Contains("purpose=child", StringComparison.Ordinal),
                "while another PROCESS holds it, this process is refused and the holder is named: " + refused);

            File.WriteAllText(release, "go");
            Check(child.WaitForExit(30_000) && child.ExitCode == 0, "the child exits");
            Check(WriterReservation.TryAcquire(root, "after-child", out var free) is { } taken && Release(taken), "after the holder's process ended the OS released it: " + free);
        }
        finally
        {
            File.Delete(release);
            Directory.Delete(root, recursive: true);
        }
    }

    private static bool Release(WriterReservation reservation)
    {
        reservation.Dispose();
        return true;
    }

    private static void Links()
    {
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("  (link case: Linux CI only)");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "crescendarr-own-" + Guid.NewGuid().ToString("N"));
        var outside = root + "-outside";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "crescendarr"), outside);
            Check(WriterReservation.TryAcquire(root, "linked", out var why) == null && why.Contains("link", StringComparison.Ordinal), "a crescendarr folder that is a link is refused: " + why);
            Check(!File.Exists(Path.Combine(outside, "writer.lock")), "nothing was created through the link");
        }
        finally
        {
            Directory.Delete(Path.Combine(root, "crescendarr"));
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }
}
