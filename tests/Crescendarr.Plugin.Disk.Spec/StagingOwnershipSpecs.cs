using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

// Stranded staging copies: released only when ownership and state are PROVEN (claim, no operation, journal readable and
// not listing it, every entry a claimed regular file with the claimed hash); otherwise nothing is removed. Idempotent.
// Real filesystem, POSIX paths and symbolic links: Linux only (CI runs these specs on Linux).
internal static class StagingOwnershipSpecs
{
    private const string Op = "a1111111-1111-4111-8111-11111111111a";

    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("Staging release: proven copies of a failed pre-operation attempt are removed (folder and claim); nothing else is touched", Proven),
        ("Staging release: idempotent (repeat, partially removed copies, folder already gone but claim left)", Idempotent),
        ("Staging release: unprovable ownership or state is REFUSED and leaves every byte in place (no blind deletion)", Refusals),
        ("Staging claim: written before copies, never replaced; retired (claim only) once the operation is published", ClaimLifecycle),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Box : IDisposable
    {
        public Box()
        {
            Base = Path.Combine(Path.GetTempPath(), "crescendarr-staging-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(Base, "root");
            Staging = Path.Combine(Root, "crescendarr", "staging", Op);
            OpRoot = Path.Combine(Root, "crescendarr", "ops", Op);
            Directory.CreateDirectory(Staging);
            Directory.CreateDirectory(Path.Combine(Root, "library"));
            File.WriteAllText(Path.Combine(Root, "library", "01 - Kept.flac"), "library audio");
            Files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, body) in new[] { ("06 - Added.flac", "copy six"), ("07 - Added.flac", "copy seven") })
            {
                File.WriteAllText(Path.Combine(Staging, name), body);
                Files[name] = Disk.Sha(Path.Combine(Staging, name));
            }

            StagingOwnership.Write(Root, Staging, new StagingOwnership.Claim(StagingOwnership.Schema, Op, "plan-0123456789abcdef", "download-1", Files));
        }

        public string Base { get; }
        public string Root { get; }
        public string Staging { get; }
        public string OpRoot { get; }
        public Dictionary<string, string> Files { get; }
        public string ClaimPath => StagingOwnership.ClaimPath(Staging);

        public (StagingOwnership.ReleaseOutcome Outcome, string Detail) Release(IReadOnlyCollection<string>? journaled = null) =>
            StagingOwnership.Release(Root, OpRoot, Staging, Op, journaled ?? Array.Empty<string>());

        /// <summary>Every path under the base: file -> SHA-256, link -> target, folder -> "dir".</summary>
        public Dictionary<string, string> Snapshot() => Directory.EnumerateFileSystemEntries(Base, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => new FileInfo(p).LinkTarget is { } target ? "link:" + target : Directory.Exists(p) ? "dir" : Disk.Sha(p), StringComparer.Ordinal);

        public void Dispose() => Directory.Delete(Base, recursive: true);
    }

    private static bool Linux()
    {
        if (OperatingSystem.IsLinux()) return true;
        Console.WriteLine("  (staging specs: skipped here, Linux only)");
        return false;
    }

    private static void Proven()
    {
        if (!Linux()) return;
        using var box = new Box();
        var library = Disk.Sha(Path.Combine(box.Root, "library", "01 - Kept.flac"));
        var (outcome, detail) = box.Release();
        Check(outcome == StagingOwnership.ReleaseOutcome.Released && detail.Contains("2 verified", StringComparison.Ordinal), $"released ({outcome}: {detail})");
        Check(!Directory.Exists(box.Staging) && !File.Exists(box.ClaimPath), "the staging folder and the claim are gone");
        Check(Disk.Sha(Path.Combine(box.Root, "library", "01 - Kept.flac")) == library, "the library is untouched");
        Check(Directory.Exists(Path.GetDirectoryName(box.Staging)!), "the shared staging parent folder is kept");
    }

    private static void Idempotent()
    {
        if (!Linux()) return;
        using (var box = new Box())
        {
            Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.Released, "first release");
            Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.NothingToRelease, "a repeated release finds nothing to do");
        }

        using (var box = new Box())
        {
            File.Delete(Path.Combine(box.Staging, "06 - Added.flac"));   // an earlier release stopped part-way
            Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.Released && !Directory.Exists(box.Staging) && !File.Exists(box.ClaimPath),
                "a partially removed staging folder is completed");
        }

        using (var box = new Box())
        {
            foreach (var f in Directory.GetFiles(box.Staging)) File.Delete(f);
            Directory.Delete(box.Staging);   // stopped just before the claim
            Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.Released && !File.Exists(box.ClaimPath), "a claim left alone is completed");
        }

        using (var box = new Box())
        {
            File.Delete(box.ClaimPath);
            foreach (var f in Directory.GetFiles(box.Staging)) File.Delete(f);
            Directory.Delete(box.Staging);
            Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.NothingToRelease, "nothing at all: nothing to release");
        }
    }

    private static void Refusals()
    {
        if (!Linux()) return;
        var cases = new (string Why, Action<Box> Arrange, IReadOnlyCollection<string>? Journal, bool UseNullJournal)[]
        {
            ("no claim (legacy or foreign folder)", b => File.Delete(b.ClaimPath), null, false),
            ("an unclaimed extra file", b => File.WriteAllText(Path.Combine(b.Staging, "notes.txt"), "x"), null, false),
            ("a claimed copy with other bytes (partial or replaced)", b => File.AppendAllText(Path.Combine(b.Staging, "06 - Added.flac"), "!"), null, false),
            ("a symbolic link inside", b => File.CreateSymbolicLink(Path.Combine(b.Staging, "link.flac"), Path.Combine(b.Root, "library", "01 - Kept.flac")), null, false),
            ("a sub-folder inside", b => Directory.CreateDirectory(Path.Combine(b.Staging, "sub")), null, false),
            ("an operation folder exists (the journal owns it)", b => Directory.CreateDirectory(b.OpRoot), null, false),
            ("the journal store lists the operation", _ => { }, new[] { Op }, false),
            ("the journal store could not be read", _ => { }, null, true),
            ("a claim for another operation", b => Rewrite(b, c => c with { OperationId = "b2222222-2222-4222-8222-22222222222b" }), null, false),
            ("a claim with a path in a file name", b => Rewrite(b, c => c with { Files = new Dictionary<string, string>(c.Files) { ["../escape.flac"] = new string('0', 64) } }), null, false),
            ("a claim with an unsupported schema", b => Rewrite(b, c => c with { Schema = 99 }), null, false),
            ("a malformed claim", b => File.WriteAllText(b.ClaimPath, "{"), null, false),
            ("a claim with an unknown field", b => File.WriteAllText(b.ClaimPath, File.ReadAllText(b.ClaimPath).TrimEnd('}') + ",\"Extra\":1}"), null, false),
            ("the staging folder is a symbolic link", b =>
            {
                var elsewhere = Path.Combine(b.Base, "elsewhere");
                Directory.Move(b.Staging, elsewhere);
                Directory.CreateSymbolicLink(b.Staging, elsewhere);
            }, null, false),
        };
        foreach (var (why, arrange, journal, nullJournal) in cases)
        {
            using var box = new Box();
            arrange(box);
            var before = box.Snapshot();
            var (outcome, detail) = nullJournal ? StagingOwnership.Release(box.Root, box.OpRoot, box.Staging, Op, null) : box.Release(journal);
            Check(outcome == StagingOwnership.ReleaseOutcome.Refused && detail.Length > 0, $"{why}: refused ({outcome}: {detail})");
            var after = box.Snapshot();
            Check(before.Count == after.Count && before.All(kv => after.TryGetValue(kv.Key, out var v) && v == kv.Value), $"{why}: every byte, link and folder is left in place");
        }
    }

    private static void Rewrite(Box b, Func<StagingOwnership.Claim, StagingOwnership.Claim> change)
    {
        var claim = JsonSerializer.Deserialize<StagingOwnership.Claim>(File.ReadAllText(b.ClaimPath))!;
        File.WriteAllText(b.ClaimPath, JsonSerializer.Serialize(change(claim)));
    }

    private static void ClaimLifecycle()
    {
        if (!Linux()) return;
        using var box = new Box();
        var claim = File.ReadAllText(box.ClaimPath);
        var replaced = false;
        try
        {
            StagingOwnership.Write(box.Root, box.Staging, new StagingOwnership.Claim(StagingOwnership.Schema, Op, "other-plan", "download-2", box.Files));
        }
        catch (Exception)
        {
            replaced = true;
        }

        Check(replaced && File.ReadAllText(box.ClaimPath) == claim, "an existing claim is never replaced");
        StagingOwnership.Retire(box.Root, box.Staging);
        Check(!File.Exists(box.ClaimPath) && Directory.GetFiles(box.Staging).Length == 2, "retiring removes the claim only; the published operation owns the copies");
        Check(box.Release().Outcome == StagingOwnership.ReleaseOutcome.Refused, "without a claim the copies are never released by this path");
    }
}
