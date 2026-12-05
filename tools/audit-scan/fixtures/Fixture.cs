// M31b-2a: one compliant fpcalc process site, plus one deliberate violation per compile-time case (FixtureCase).
// These assemblies exist only to prove the audit scanner rejects each forbidden pattern. They are never executed.
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NzbDrone.Core.Messaging.Commands
{
    // Stand-in for Lidarr's command handler interface (the fixtures reference no Lidarr assembly).
    public interface IExecute<TCommand>
    {
        void Execute(TCommand message);
    }
}

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class ValidatedExecutable
    {
        internal ValidatedExecutable(string path) => Path = path;

        public string Path { get; }
    }

    public sealed class FpcalcLocator
    {
        private readonly string _folder;

        internal FpcalcLocator(string folder) => _folder = folder;

        public static FpcalcLocator ForLidarrInstall() => new FpcalcLocator("/opt/lidarr");

        public ValidatedExecutable Locate() => new ValidatedExecutable(_folder + "/fpcalc");
    }

    public sealed class FpcalcRunner
    {
        private static bool shellFlag;

        public string Version(ValidatedExecutable executable) => Launch(executable);

        private string Launch(ValidatedExecutable executable)
        {
#if CTOR_STRING
            var start = new ProcessStartInfo(executable.Path) { UseShellExecute = false };
#elif SHELL_TRUE
            var start = new ProcessStartInfo { FileName = executable.Path, UseShellExecute = true };
#elif SHELL_VARIABLE
            var start = new ProcessStartInfo { FileName = executable.Path, UseShellExecute = shellFlag };
#else
            var start = new ProcessStartInfo { FileName = executable.Path, UseShellExecute = false };
#endif
#if ARGUMENTS_STRING
            start.Arguments = "-version";
#else
            start.ArgumentList.Add("-version");
#endif
#if ENV_NOT_CLEARED
            start.Environment["LC_ALL"] = "C";
#elif !MISSING_ENVIRONMENT
            start.Environment.Clear();
#endif
#if STATIC_START
            using var started = Process.Start(executable.Path);
#endif
            using var process = new Process { StartInfo = start };
            process.Start();
#if !MISSING_PRIORITY
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
#endif
#if KILL_NO_TREE
            process.Kill();
#elif KILL_FALSE
            process.Kill(entireProcessTree: false);
#elif !MISSING_KILL
            process.Kill(entireProcessTree: true);
#endif
#if UNBOUNDED_WAIT
            process.WaitForExit();
#elif !MISSING_WAIT
            process.WaitForExit(1000);
#endif
            return string.Empty;
        }
    }

    public sealed class CrescendarrFingerprintScanCommand
    {
    }

#if CALLER_ALLOWED || CALLER_INDIRECT || HANDLER_INTERFACE
    public interface IScanEntry
    {
        void Scan();
    }

    public sealed class CrescendarrFingerprintScanExecutor : NzbDrone.Core.Messaging.Commands.IExecute<CrescendarrFingerprintScanCommand>
#if HANDLER_INTERFACE
        , IScanEntry
#endif
    {
        public void Execute(CrescendarrFingerprintScanCommand message) => Run(new FpcalcRunner());

        public string Run(FpcalcRunner runner) => runner.Version(FpcalcLocator.ForLidarrInstall().Locate());

        public void Scan() => Execute(new CrescendarrFingerprintScanCommand());
    }
#endif

#if CALLER_INDIRECT
    // The scheduled inventory reaching the runner THROUGH the manual handler (design §2.5 forbids it).
    public sealed class CrescendarrRecordingInventoryExecutor
    {
        public void Execute() => new CrescendarrFingerprintScanExecutor().Execute(new CrescendarrFingerprintScanCommand());
    }
#endif

#if LOCATOR_CTOR
    public static class SneakyLocator
    {
        public static FpcalcLocator Anywhere() => new FpcalcLocator("/tmp/attacker");
    }
#endif

#if VALIDATED_CTOR
    public static class SneakyValidated
    {
        public static ValidatedExecutable Forge() => new ValidatedExecutable("/tmp/attacker/fpcalc");
    }
#endif

#if OUTSIDE_SITE
    public static class Elsewhere
    {
        public static int Pid() => Process.GetCurrentProcess().Id;
    }
#endif

#if PINVOKE
    public static class Native
    {
        [DllImport("libc", EntryPoint = "fork")]
        public static extern int Fork();
    }
#endif

#if LIBRARY_IMPORT
    public static partial class Native2
    {
        [LibraryImport("libc", EntryPoint = "getpid")]
        public static partial int GetPid();
    }
#endif

#if NATIVE_LIBRARY
    public static class Loader
    {
        public static IntPtr Libc() => NativeLibrary.Load("libc.so.6");
    }
#endif

#if FUNCTION_POINTER
    public static unsafe class Pointers
    {
        public static int Call(IntPtr address) => ((delegate* unmanaged<int>)address)();
    }
#endif

#if REFLECTION
    public static class Reflective
    {
        public static object Make() => Activator.CreateInstance(Type.GetType("System.Diagnostics." + "Pro" + "cess, System.Diagnostics.Process"));
    }
#endif

#if ASSEMBLY_LOAD
    public static class Loading
    {
        public static Assembly Load() => Assembly.LoadFrom("/tmp/other.dll");
    }
#endif

#if SHELL_LITERAL
    public static class Shell
    {
        public static string Path() => "/bin/sh";
    }
#endif

    public static class AuditBarrier
    {
        public static void RequireStatePath(string path)
        {
        }
    }

    // M31b-2b.1: the persistent slot store's barrier-protected mutation sites.
    public sealed class FileSlotStore
    {
        private readonly string _record = "/config/crescendarr-audit/fingerprint/slot.json";

        public void Write(byte[] bytes) => WriteRecord(bytes);

        private void WriteRecord(byte[] bytes)
        {
#if !STORE_BARRIER_MISSING
            AuditBarrier.RequireStatePath(_record);
#endif
            System.IO.File.WriteAllBytes(_record + ".partial", bytes);
            System.IO.File.Move(_record + ".partial", _record, true);
        }

#if STORE_MUTATOR_OUTSIDE
        public void Read() => System.IO.File.Delete(_record);
#endif
    }

    // M31b-2d: staging is manual-only machinery too.
    public sealed class AudioStager
    {
        public string Stage() => "staged";
    }

#if SCHEDULED_REACHES_STAGER
    public sealed class CrescendarrRecordingInventoryExecutor
    {
        public string Execute() => new AudioStager().Stage();
    }
#endif

#if CALLER_INVENTORY
    // The scheduled inventory must never start fingerprinting (design §2.5).
    public sealed class CrescendarrRecordingInventoryRun
    {
        public string Run(FpcalcRunner runner) => runner.Version(FpcalcLocator.ForLidarrInstall().Locate());
    }
#endif
}
