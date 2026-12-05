// M31b-2a: the fpcalc isolation foundation compiled and run INSIDE Lidarr's own pinned test project (v3.1.6.5079):
// the same sources the audit plugin ships, against Lidarr's runtime, analyzers and test host. No process is launched
// here except a fake "fpcalc" script in a disposable temp folder; no audio, daemon, NAS or library is touched.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using NUnit.Framework;
using NzbDrone.Core.Plugins.Crescendarr;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrFpcalcIsolationFixture
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "crescendarr-native-fpcalc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "install"));
            Directory.CreateDirectory(Path.Combine(_root, "staging"));
            foreach (var dir in new[] { _root, Path.Combine(_root, "install"), Path.Combine(_root, "staging") })
            {
                File.SetUnixFileMode(dir, (UnixFileMode)Convert.ToInt32("755", 8));
            }
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_root, recursive: true);

        [Test]
        public void production_validation_accepts_only_an_official_pinned_fpcalc_in_lidarrs_test_host()
        {
            var located = new FpcalcLocator(Path.Combine(_root, "install"), FpcalcPins.Official).Locate();
            Assert.That(located.Executable, Is.Null);
            Assert.That(located.Unavailable, Does.Contain("not found"));
            // Lidarr's own build places its official fpcalc next to the test binaries: production validation must accept
            // exactly a pinned official build there, or refuse; it must never accept anything else.
            var production = FpcalcLocator.ForLidarrInstall().Locate();
            TestContext.Progress.WriteLine("production locator in Lidarr's test host: " + (production.Executable?.Build ?? production.Unavailable));
            Assert.That(production.Executable == null || FpcalcPins.Official.ContainsKey(production.Executable.Sha256), Is.True);
        }

        [Test]
        public void this_process_is_present_a_missing_pid_is_absent_and_records_fail_closed()
        {
            var view = LinuxProcView.Instance;
            var self = view.SelfPid();
            Assert.That(self.Presence, Is.EqualTo(ProcPresence.Present));
            var stat = view.Stat(self.Value);
            Assert.That(stat.Presence, Is.EqualTo(ProcPresence.Present));
            Assert.That(view.Stat(int.MaxValue - 7).Presence, Is.EqualTo(ProcPresence.Absent));

            var record = new SlotRecord
            {
                State = "Unresolved", BootId = view.BootId().Value, PidNamespace = view.PidNamespace().Value, Uid = view.Visibility().Value.Uid,
                Owner = new ProcessId { Pid = self.Value, StartTicks = stat.Value.StartTicks },
                Fpcalc = new ProcessId { Pid = self.Value, StartTicks = stat.Value.StartTicks },
                ExecutablePath = "/opt/lidarr/fpcalc", ExecutableSha256 = new string('a', 64), Reservation = "native",
            };
            Assert.That(ProcessIdentity.Assess(record, view).Liveness, Is.EqualTo(Liveness.Alive));
            record.Fpcalc.StartTicks++;
            Assert.That(ProcessIdentity.Assess(record, view).Liveness, Is.EqualTo(Liveness.Gone));
            record.PidNamespace = "pid:[1]";
            Assert.That(ProcessIdentity.Assess(record, view).Liveness, Is.EqualTo(Liveness.Unverifiable));
            record.PidNamespace = "unknown";
            Assert.That(ProcessIdentity.Assess(record, view).Liveness, Is.EqualTo(Liveness.Unverifiable));
        }

        [Test]
        public void the_runner_launches_only_a_pinned_executable_with_a_cleared_environment()
        {
            var fake = Path.Combine(_root, "install", "fpcalc");
            File.WriteAllText(fake, "#!/bin/sh\n/usr/bin/env > \"" + Path.Combine(_root, "staging", "env.txt") + "\"\nprintf '{\"duration\":1,\"fingerprint\":[7]}'\n");
            File.SetUnixFileMode(fake, (UnixFileMode)Convert.ToInt32("755", 8));
            var pins = new Dictionary<string, FpcalcPin> { [Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fake))).ToLowerInvariant()] = new FpcalcPin("native test fake", false) };
            var store = new InMemorySlotStore();
            var locator = new FpcalcLocator(Path.Combine(_root, "install"), pins);
            var slot = new FingerprintSlot(store, LinuxProcView.Instance);
            // The production constructor: the runner reads only from the stager's own validated folder (_root/staging).
            var stager = new AudioStager(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), slot, _root);
            var runner = new FpcalcRunner(locator, stager, slot, LinuxProcView.Instance, FpcalcLimits.Default);
            var staged = Path.Combine(_root, "staging", Guid.NewGuid().ToString("N") + ".flac");
            File.WriteAllBytes(staged, new byte[16]);

            var result = runner.Fingerprint(locator.Locate().Executable!, staged, 120);

            Assert.That(result.Status, Is.EqualTo(FpcalcStatus.Completed), result.Detail);
            Assert.That(result.Fingerprint, Is.EqualTo(new uint[] { 7 }));
            var env = File.ReadAllLines(Path.Combine(_root, "staging", "env.txt"));
            Assert.That(env, Does.Contain("LC_ALL=C"));
            Assert.That(env, Has.None.StartsWith("PATH=").And.None.StartsWith("HOME="));
            Assert.That(store.Read().Status, Is.EqualTo(StoreReadStatus.Empty));
            Assert.That(new FpcalcLocator(Path.Combine(_root, "install"), FpcalcPins.Official).Locate().Unavailable, Does.Contain("not a pinned official build"));
        }
    }
}
