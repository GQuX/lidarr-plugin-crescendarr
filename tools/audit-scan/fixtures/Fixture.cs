// M31b-2a: one compliant fpcalc process site, plus one deliberate violation per compile-time case (FixtureCase).
// These assemblies exist only to prove the audit scanner rejects each forbidden pattern. They are never executed.
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed partial class FpcalcRunner
    {
        private static bool shellFlag;

        public string Version() => Launch();

        private string Launch()
        {
#if CTOR_STRING
            var start = new ProcessStartInfo("/opt/lidarr/fpcalc") { UseShellExecute = false };
#elif SHELL_TRUE
            var start = new ProcessStartInfo { FileName = "/opt/lidarr/fpcalc", UseShellExecute = true };
#elif SHELL_VARIABLE
            var start = new ProcessStartInfo { FileName = "/opt/lidarr/fpcalc", UseShellExecute = shellFlag };
#else
            var start = new ProcessStartInfo { FileName = "/opt/lidarr/fpcalc", UseShellExecute = false };
#endif
#if ARGUMENTS_STRING
            start.Arguments = "-version";
#else
            start.ArgumentList.Add("-version");
#endif
#if !MISSING_ENVIRONMENT
            start.Environment.Clear();
#endif
#if STATIC_START
            using var started = Process.Start("/opt/lidarr/fpcalc");
#endif
            using var process = new Process { StartInfo = start };
            process.Start();
#if !MISSING_KILL
            process.Kill(entireProcessTree: true);
#endif
            return string.Empty;
        }
    }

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

#if CALLER_INVENTORY
    // The scheduled inventory must never start fingerprinting (design §2.5).
    public sealed class CrescendarrRecordingInventoryRun
    {
        public string Run(FpcalcRunner runner) => runner.Version();
    }
#endif

#if CALLER_ALLOWED
    public sealed class CrescendarrFingerprintScanExecutor
    {
        public string Run(FpcalcRunner runner) => runner.Version();
    }
#endif
}
