// M25: independent, mechanical proof that an AUDIT-ONLY Crescendarr assembly cannot mutate a Lidarr library.
// Reads the compiled DLL's metadata and IL (System.Reflection.Metadata; the assembly is never loaded or executed) and fails when:
//   1. it defines any writer command type (CrescendarrImport/Recover/Approve/Propose/Cycle...) or the writer Connect provider;
//   2. it references a Lidarr type or member that mutates media, lyrics, track links, settings or download clients;
//   3. any method outside the allow-listed, barrier-protected sites calls a filesystem mutator (File.Move/Delete/Copy/Write*,
//      Directory.Delete/Move, FileStream construction, File.Open* for writing, SetLastWriteTime*);
//   4. a barrier-protected site does not call AuditBarrier.RequireStatePath;
//   5. (M31b-2a, deny by default) any method other than the ONE allowed process site (FpcalcRunner::Launch) touches
//      System.Diagnostics.Process/ProcessStartInfo; the site uses a static Process.Start, the Arguments string, a
//      ProcessStartInfo(string...) constructor, UseShellExecute other than a constant false, an unbounded WaitForExit()
//      or a Kill that is not Kill(true); or it omits ArgumentList, an Environment reset (get_Environment immediately
//      followed by Clear), a bounded WaitForExit(timeout), Kill(true) or the below-normal PriorityClass; anything but
//      the manual fingerprint-scan handler can reach FpcalcRunner, directly or through other methods (call graph); the
//      handler implements anything but Lidarr's IExecute<T>; FpcalcLocator or ValidatedExecutable are constructed
//      outside their single factory;
//   These are STRUCTURAL checks of the compiled IL (direct call edges, delegate creation, constants). They are not a
//   sandbox and prove nothing about runtime behaviour: virtual/interface dispatch, reflection beyond the denied APIs and
//   the host's own code are outside what a metadata scan can see (design §9).
//   6. the assembly declares P/Invoke (DllImport/LibraryImport), uses calli or NativeLibrary/function pointers, or
//      reaches process or code loading through reflection (Type.GetType, Activator, Assembly.Load, Invoke, process
//      type names or shell paths in string literals).
// Usage: audit-scan <Lidarr.Plugin.Crescendarr.dll>    Exit code 0 = no violation.
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

internal static class Program
{
    private static readonly string[] ForbiddenTypeDefinitions =
    {
        "CrescendarrImportCommand", "CrescendarrRecoverCommand", "CrescendarrApproveCommand", "CrescendarrProposeCommand",
        "CrescendarrCycleCommand", "CrescendarrPlanCommand", "CrescendarrConnect", "CrescendarrImportExecutor", "ImportBoundary",
    };

    // Lidarr services whose ONLY purpose is changing media, lyrics, links or recycle state: any reference at all fails.
    private static readonly string[] ForbiddenHostTypes =
    {
        "NzbDrone.Core.MediaFiles.TrackImport.IImportApprovedTracks", "NzbDrone.Core.MediaFiles.IUpgradeMediaFiles",
        "NzbDrone.Core.MediaFiles.IRecycleBinProvider", "NzbDrone.Core.MediaFiles.IMoveTrackFiles", "NzbDrone.Core.MediaFiles.IDeleteMediaFiles",
        "NzbDrone.Core.MediaFiles.IMediaFileTableCleanupService", "NzbDrone.Core.Extras.IExtraService", "NzbDrone.Core.MediaFiles.IRenameTrackFileService",
        "NzbDrone.Core.MediaFiles.IAudioTagService", "NzbDrone.Common.Disk.IDiskTransferService", "NzbDrone.Common.Disk.IDiskProvider",
    };

    // Member-name prefixes that mutate state when called on ANY Lidarr type.
    private static readonly string[] MutatingPrefixes =
        { "Add", "Insert", "Update", "Upsert", "Delete", "Remove", "Import", "Move", "Recycle", "Clean", "Rename", "Retag", "Write", "Save", "Purge", "SetFileId", "Set" };

    // Lidarr DTOs the read-only adapter legitimately initialises (object initialisers compile to set_*).
    private static readonly string[] SetterAllowedTypes =
        { "ImportDecisionMakerConfig", "ImportDecisionMakerInfo", "IdentificationOverrides", "ValidationFailure", "NzbDroneValidationResult" };

    // Commands and events: constructing/pushing the audit's own command is the only queue use.
    private static readonly string[] AllowedLidarrMutatorMembers = { "Push" };

    private static readonly (string Type, string Member)[] FileMutators =
    {
        ("System.IO.File", "Move"), ("System.IO.File", "Delete"), ("System.IO.File", "Copy"), ("System.IO.File", "Replace"),
        ("System.IO.File", "WriteAllBytes"), ("System.IO.File", "WriteAllText"), ("System.IO.File", "WriteAllLines"), ("System.IO.File", "AppendAllText"),
        ("System.IO.File", "AppendAllLines"), ("System.IO.File", "Create"), ("System.IO.File", "CreateText"), ("System.IO.File", "OpenWrite"),
        ("System.IO.File", "Open"), ("System.IO.File", "SetLastWriteTime"), ("System.IO.File", "SetLastWriteTimeUtc"), ("System.IO.File", "SetAttributes"),
        ("System.IO.File", "CreateSymbolicLink"), ("System.IO.Directory", "Delete"), ("System.IO.Directory", "Move"), ("System.IO.Directory", "CreateDirectory"),
        ("System.IO.Directory", "CreateSymbolicLink"), ("System.IO.FileInfo", "Delete"), ("System.IO.FileInfo", "MoveTo"), ("System.IO.FileInfo", "CopyTo"),
        ("System.IO.FileInfo", "set_LastWriteTimeUtc"), ("System.IO.DirectoryInfo", "Delete"), ("System.IO.FileStream", ".ctor"),
    };

    // Barrier-protected sites: each must itself call AuditBarrier.RequireStatePath before mutating.
    private static readonly (string Type, string Method)[] BarrierSites =
    {
        ("NzbDrone.Core.Plugins.Crescendarr.Disk", "WriteAtomically"),
        ("NzbDrone.Core.Plugins.Crescendarr.Disk", "WriteProbeProblem"),
        ("NzbDrone.Core.Plugins.Crescendarr.CrescendarrAuditExecutor", "Read"),
    };

    // M31b-2a: process execution is denied everywhere except this one site (its closures and local functions included).
    private static readonly string[] ProcessTypes = { "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo" };
    private const string ProcessSite = "NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner::Launch";
    private const string FpcalcRunnerType = "NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner";

    // Only the manual, operator-started fingerprint scan may call the runner (design §2.5). It does not exist yet, so
    // today the runner must have no caller at all.
    private static readonly string[] AllowedFpcalcCallers = { "NzbDrone.Core.Plugins.Crescendarr.CrescendarrFingerprintScanExecutor" };

    private static readonly (string Type, string Member)[] RequiredInProcessSite =
    {
        ("System.Diagnostics.ProcessStartInfo", "get_ArgumentList"), ("System.Diagnostics.ProcessStartInfo", "set_UseShellExecute"),
        ("System.Diagnostics.Process", "set_PriorityClass"),
    };

    // Constructors that only their factory may call in the shipped DLL (tests compile the sources separately).
    private static readonly (string Type, string AllowedCaller)[] FactoryOnlyConstructors =
    {
        ("NzbDrone.Core.Plugins.Crescendarr.FpcalcLocator", "NzbDrone.Core.Plugins.Crescendarr.FpcalcLocator::ForLidarrInstall"),
        ("NzbDrone.Core.Plugins.Crescendarr.ValidatedExecutable", "NzbDrone.Core.Plugins.Crescendarr.FpcalcLocator::Locate"),
    };

    private const string HandlerInterface = "NzbDrone.Core.Messaging.Commands.IExecute`1";

    private static readonly (string Type, string Member)[] ForbiddenAnywhere =
    {
        ("System.Runtime.InteropServices.NativeLibrary", "*"), ("System.Runtime.InteropServices.Marshal", "GetDelegateForFunctionPointer"),
        ("System.Type", "GetType"), ("System.Type", "InvokeMember"), ("System.Activator", "CreateInstance"), ("System.Reflection.Assembly", "Load"),
        ("System.Reflection.Assembly", "LoadFrom"), ("System.Reflection.Assembly", "LoadFile"), ("System.Reflection.Assembly", "UnsafeLoadFrom"),
        ("System.Reflection.MethodBase", "Invoke"), ("System.Reflection.MethodInfo", "Invoke"), ("System.Reflection.ConstructorInfo", "Invoke"),
        ("System.AppDomain", "ExecuteAssembly"), ("System.AppDomain", "ExecuteAssemblyByName"), ("System.Runtime.Loader.AssemblyLoadContext", "LoadFromAssemblyPath"),
        ("System.Runtime.Loader.AssemblyLoadContext", "LoadFromStream"),
    };

    private static readonly string[] ForbiddenLiterals = { "System.Diagnostics.Process", "ProcessStartInfo", "/bin/sh", "/bin/bash", "/usr/bin/env", "cmd.exe", "powershell" };

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[1] == "--profile=addonly")
        {
            Console.WriteLine("ADDONLY_SCANNED sha256=" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(args[0]))).ToLowerInvariant());
            using var addOnlyStream = File.OpenRead(args[0]);
            using var addOnlyPe = new PEReader(addOnlyStream);
            return ScanAddOnly(addOnlyPe.GetMetadataReader(), addOnlyPe);
        }

        if (args.Length != 1) { Console.Error.WriteLine("usage: audit-scan <dll> [--profile=addonly]"); return 2; }
        using var stream = File.OpenRead(args[0]);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var violations = new List<string>();
        var hostMembers = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var handle in md.TypeDefinitions)
        {
            var name = md.GetString(md.GetTypeDefinition(handle).Name);
            if (ForbiddenTypeDefinitions.Contains(name)) violations.Add($"defines writer type {name}");
        }

        foreach (var handle in md.TypeReferences)
        {
            var full = TypeRefName(md, handle);
            if (ForbiddenHostTypes.Contains(full)) violations.Add($"references library-mutation service {full}");
        }

        foreach (var handle in md.MemberReferences)
        {
            var member = md.GetMemberReference(handle);
            var owner = ParentName(md, member.Parent);
            var name = md.GetString(member.Name);
            if (!owner.StartsWith("NzbDrone.", StringComparison.Ordinal) && !owner.StartsWith("Lidarr.", StringComparison.Ordinal)) continue;
            hostMembers.Add(owner + "::" + name);
            var shortOwner = owner[(owner.LastIndexOf('.') + 1)..];
            if (AllowedLidarrMutatorMembers.Contains(name)) continue;
            if (name.StartsWith("set_", StringComparison.Ordinal) && SetterAllowedTypes.Any(t => shortOwner.StartsWith(t, StringComparison.Ordinal))) continue;
            var bare = name.StartsWith("set_", StringComparison.Ordinal) ? "Set" : name;
            if (MutatingPrefixes.Any(p => bare.StartsWith(p, StringComparison.Ordinal)))
                violations.Add($"calls mutating Lidarr member {owner}::{name}");
        }

        // IL: who calls a filesystem mutator, and do barrier sites call the barrier?
        var barrierCalled = new HashSet<string>(StringComparer.Ordinal);
        var mutatorCallers = new List<(string Caller, string Callee)>();
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            var typeName = OuterTypeName(md, typeHandle);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0) continue;
                var caller = typeName + "::" + LogicalMethodName(md.GetString(method.Name));
                foreach (var callee in Calls(md, pe.GetMethodBody(method.RelativeVirtualAddress)))
                {
                    if (callee == "NzbDrone.Core.Plugins.Crescendarr.AuditBarrier::RequireStatePath") barrierCalled.Add(caller);
                    var split = callee.Split("::");
                    if (FileMutators.Any(m => m.Type == split[0] && (split[1] == m.Member || split[1].StartsWith(m.Member + "`", StringComparison.Ordinal))))
                        mutatorCallers.Add((caller, callee));
                }
            }
        }

        foreach (var (caller, callee) in mutatorCallers.Distinct())
        {
            var site = BarrierSites.FirstOrDefault(s => caller == s.Type + "::" + s.Method);
            Console.WriteLine($"FILE_MUTATOR {caller} -> {callee}{(site.Type == null ? "  (NOT ALLOWED)" : "  (barrier site)")}");
            if (site.Type == null) violations.Add($"{caller} calls filesystem mutator {callee} outside the barrier-protected sites");
        }

        foreach (var (type, method) in BarrierSites)
        {
            var site = type + "::" + method;
            if (mutatorCallers.Any(c => c.Caller == site) && !barrierCalled.Contains(site))
                violations.Add($"{site} mutates the filesystem without calling AuditBarrier.RequireStatePath");
        }

        ScanProcessAndNative(md, pe, violations);

        Console.WriteLine($"HOST_MEMBERS {hostMembers.Count} Lidarr members referenced:");
        foreach (var m in hostMembers) Console.WriteLine("  " + m);
        foreach (var v in violations) Console.WriteLine("VIOLATION " + v);
        Console.WriteLine(violations.Count == 0 ? "AUDIT_SCAN_OK no library-mutation capability found" : $"AUDIT_SCAN_FAILED {violations.Count} violation(s)");
        return violations.Count == 0 ? 0 : 1;
    }

    private sealed record Instruction(OpCode Op, string Callee, bool HasThis, int Parameters, int? PreviousInt);

    // ------------------------------------------------------------------------------------------------------------------
    // Profile "addonly" (docs/architecture/addonly-release-boundary.md): the guarded manual Add-only WRITER build. It is a
    // writer, so the audit rules above do not apply; instead its capability is pinned mechanically. The full experimental
    // writer DLL must FAIL this profile (positive control).
    private const string ImportSite = "NzbDrone.Core.MediaFiles.TrackImport.IImportApprovedTracks::Import";
    private const string Executor = "NzbDrone.Core.Plugins.Crescendarr.CrescendarrImportExecutor";

    private static readonly (string Type, string Member)[] AddOnlyForbiddenHostMembers =
    {
        ("NzbDrone.Core.MediaFiles.IRecycleBinProvider", "*"), ("NzbDrone.Core.MediaFiles.RecycleBinProvider", "*"),
        ("NzbDrone.Core.MediaFiles.IMediaFileService", "Delete"), ("NzbDrone.Core.MediaFiles.IDeleteMediaFiles", "*"),
        ("NzbDrone.Core.MediaFiles.IUpgradeMediaFiles", "*"), ("NzbDrone.Core.MediaFiles.IMediaFileTableCleanupService", "*"),
        ("NzbDrone.Core.Download.IDownloadClient", "RemoveItem"), ("NzbDrone.Core.Download.IDownloadClient", "MarkItemAsImported"),
        ("NzbDrone.Core.Download.ICompletedDownloadService", "*"),
    };

    private static bool IsIntConstant(OpCode op) =>
        op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1 || op == OpCodes.Ldc_I4_2 || op == OpCodes.Ldc_I4_3 || op == OpCodes.Ldc_I4_S || op == OpCodes.Ldc_I4;

    /// <summary>Every IL instruction (opcode, and callee for method operands), for argument-sequence checks.</summary>
    private static IEnumerable<(OpCode Op, string Callee)> AllOps(MetadataReader md, MethodBodyBlock body)
    {
        var reader = body.GetILReader();
        while (reader.RemainingBytes > 0)
        {
            short value = reader.ReadByte();
            if (value == 0xFE) value = unchecked((short)(0xFE00 | reader.ReadByte()));
            if (!OpCodesByValue.TryGetValue(value, out var op)) yield break;
            string callee = null;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineVar:
                case OperandType.ShortInlineI: reader.ReadByte(); break;
                case OperandType.InlineVar: reader.ReadInt16(); break;
                case OperandType.InlineI8:
                case OperandType.InlineR: reader.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    var count = reader.ReadInt32();
                    for (var i = 0; i < count; i++) reader.ReadInt32();
                    break;
                case OperandType.InlineMethod:
                    callee = MethodName(md, MetadataTokens.EntityHandle(reader.ReadInt32()));
                    break;
                default:
                    reader.ReadInt32();
                    break;
            }

            yield return (op, callee);
        }
    }

    private static int ScanAddOnly(MetadataReader md, PEReader pe)
    {
        var violations = new List<string>();
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            var name = md.GetString(type.Name);
            if (name == "CrescendarrImportCommand" && type.GetProperties().Any(h => md.GetString(md.GetPropertyDefinition(h).Name) == "AddOnly"))
                violations.Add("CrescendarrImportCommand defines an AddOnly parameter (the Add-only build has no parameter path)");
            if (name == "CrescendarrMode" && type.GetFields().Any(h => md.GetString(md.GetFieldDefinition(h).Name) == "GuardedAuto"))
                violations.Add("CrescendarrMode defines GuardedAuto (automatic imports)");
        }

        foreach (var handle in md.MemberReferences)
        {
            var member = md.GetMemberReference(handle);
            var owner = ParentName(md, member.Parent);
            var name = md.GetString(member.Name);
            if (AddOnlyForbiddenHostMembers.Any(f => f.Type == owner && (f.Member == "*" || f.Member == name)))
                violations.Add($"references {owner}::{name} (replace, recycle, delete or settle)");
        }

        // The two allowed native import sites: the Add-only addition step and the operator's register-placed recovery of an
        // interrupted ADD (it registers the newly placed file). Both must pass replaceExisting as a constant false.
        var allowedImportCallers = new[] { Executor + "::RunJournal", Executor + "::RegisterPlaced" };
        var importCallers = new List<string>();
        var importSites = 0;
        var runImportSites = 0;
        var recoverSites = 0;
        var salvageSites = 0;
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            var typeName = OuterTypeName(md, typeHandle);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0) continue;
                var caller = typeName + "::" + LogicalMethodName(md.GetString(method.Name));
                var all = AllOps(md, pe.GetMethodBody(method.RelativeVirtualAddress)).ToList();
                for (var i = 0; i < all.Count; i++)
                {
                    var callee = all[i].Callee;
                    if (callee == null) continue;
                    if (callee == ImportSite)
                    {
                        importSites++;
                        importCallers.Add(caller);
                        // Import(decisions, replaceExisting, downloadClientItem, importMode): the three arguments after the list are
                        // pushed immediately before the call: ldc.i4.0 (false), ldnull, then the ImportMode constant.
                        var falseThenNull = i >= 3 && all[i - 3].Op == OpCodes.Ldc_I4_0 && all[i - 2].Op == OpCodes.Ldnull && IsIntConstant(all[i - 1].Op);
                        Console.WriteLine($"IMPORT_SITE {caller} replaceExisting={(falseThenNull ? "false" : "NOT-PROVEN-FALSE")}");
                        if (!falseThenNull) violations.Add($"{caller} calls Import without a constant replaceExisting=false");
                        if (!allowedImportCallers.Contains(caller)) violations.Add($"{caller} calls Import (only the Add-only addition and register-placed may)");
                    }

                    if (callee == Executor + "::RunImport") runImportSites++;
                    if (callee == Executor + "::RecoverOne") recoverSites++;
                    if (callee == Executor + "::RunSalvage") salvageSites++;
                    if (callee == "NzbDrone.Core.Plugins.Crescendarr.CrescendarrImportCommand::.ctor" && !caller.EndsWith("::WriteProposalsAndApprove", StringComparison.Ordinal))
                        violations.Add($"{caller} constructs CrescendarrImportCommand (only the operator approval may queue an import)");
                }
            }
        }

        Console.WriteLine($"ADDONLY_COUNTS importSites={importSites} runImportSites={runImportSites} recoverSites={recoverSites} salvageSites={salvageSites}");
        if (importSites != 2 || importCallers.Distinct().Count() != 2)
            violations.Add($"{importSites} native Import call sites [{string.Join(", ", importCallers)}] (exactly the Add-only addition and register-placed, once each)");
        if (runImportSites != 1) violations.Add($"{runImportSites} RunImport call sites (only the explicit import command; never the cycle)");
        if (recoverSites != 1) violations.Add($"{recoverSites} RecoverOne call sites (only the explicit recovery command; never the cycle)");
        if (salvageSites != 0) violations.Add($"{salvageSites} RunSalvage call sites (lyric salvage rewrites existing lyrics)");
        foreach (var v in violations) Console.WriteLine("VIOLATION " + v);
        Console.WriteLine(violations.Count == 0 ? "ADDONLY_SCAN_OK replace=impossible recycle=impossible automatic=impossible" : $"ADDONLY_SCAN_FAILED {violations.Count} violation(s)");
        return violations.Count == 0 ? 0 : 1;
    }

    private static void ScanProcessAndNative(MetadataReader md, PEReader pe, List<string> violations)
    {
        // P/Invoke declarations (DllImport, and LibraryImport which generates them) are never allowed in the audit DLL.
        foreach (var handle in md.MethodDefinitions)
        {
            var def = md.GetMethodDefinition(handle);
            if ((def.Attributes & MethodAttributes.PinvokeImpl) != 0 || !def.GetImport().Module.IsNil)
                violations.Add($"declares P/Invoke {OuterTypeName(md, def.GetDeclaringType())}::{md.GetString(def.Name)}");
        }

        // String literals that name process types or shells (reflection-based or shell-based execution).
        var us = MetadataTokens.UserStringHandle(1);
        while (!us.IsNil)
        {
            var text = md.GetUserString(us);
            foreach (var literal in ForbiddenLiterals.Where(l => text.Contains(l, StringComparison.Ordinal)))
                violations.Add($"string literal names '{literal}'");
            us = md.GetNextHandle(us);
        }

        var siteCalls = new List<Instruction>();
        var siteBodies = new List<List<Instruction>>();
        var siteSeen = false;
        var fpcalcCallers = new SortedSet<string>(StringComparer.Ordinal);
        var graph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            var typeName = OuterTypeName(md, typeHandle);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0) continue;
                var caller = typeName + "::" + LogicalMethodName(md.GetString(method.Name));
                var isSite = caller == ProcessSite;
                siteSeen |= isSite;
                var body = Instructions(md, pe.GetMethodBody(method.RelativeVirtualAddress)).ToList();
                if (isSite) siteBodies.Add(body);
                if (!graph.TryGetValue(caller, out var edges)) graph[caller] = edges = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ins in body)
                {
                    if (ins.Callee != null) edges.Add(Logical(ins.Callee));
                    if (ins.Callee != null && ins.Callee.EndsWith("::.ctor", StringComparison.Ordinal))
                    {
                        var ctorType = ins.Callee[..^"::.ctor".Length];
                        foreach (var (guarded, allowed) in FactoryOnlyConstructors.Where(f => f.Type == ctorType))
                            if (caller != allowed) violations.Add($"{caller} constructs {guarded} outside its factory {allowed}");
                    }

                    if (ins.Op == OpCodes.Calli) violations.Add($"{caller} uses calli (function-pointer call)");
                    if (ins.Callee == null) continue;
                    var split = ins.Callee.Split("::");
                    if (ForbiddenAnywhere.Any(f => f.Type == split[0] && (f.Member == "*" || split[1] == f.Member || split[1].StartsWith(f.Member + "`", StringComparison.Ordinal))))
                        violations.Add($"{caller} calls {ins.Callee} (native code, code loading or reflective invocation)");
                    if (ProcessTypes.Contains(split[0]))
                    {
                        if (!isSite) violations.Add($"{caller} uses {ins.Callee} outside the single allowed process site {ProcessSite}");
                        else siteCalls.Add(ins);
                    }

                    if (split[0] == FpcalcRunnerType && typeName != FpcalcRunnerType)
                    {
                        fpcalcCallers.Add(caller);
                        if (!AllowedFpcalcCallers.Contains(typeName)) violations.Add($"{caller} calls {ins.Callee}: only the manual fingerprint-scan handler may start fpcalc");
                    }
                }
            }
        }

        foreach (var ins in siteCalls)
        {
            var split = ins.Callee.Split("::");
            if (split[0] == "System.Diagnostics.Process" && split[1] == "Start" && !ins.HasThis)
                violations.Add($"{ProcessSite} calls the static Process.Start (only the instance Start of a configured ProcessStartInfo is allowed)");
            if (split[0] == "System.Diagnostics.ProcessStartInfo" && split[1] == "set_Arguments")
                violations.Add($"{ProcessSite} sets ProcessStartInfo.Arguments (a parsed string); use ArgumentList");
            if (split[0] == "System.Diagnostics.ProcessStartInfo" && split[1] == ".ctor" && ins.Parameters > 0)
                violations.Add($"{ProcessSite} uses a ProcessStartInfo(string...) constructor");
            if (split[0] == "System.Diagnostics.ProcessStartInfo" && split[1] == "set_UseShellExecute" && ins.PreviousInt != 0)
                violations.Add($"{ProcessSite} sets UseShellExecute to something other than a constant false");
            if (split[0] == "System.Diagnostics.ProcessStartInfo" && split[1] is "set_Verb" or "set_UserName" or "set_Password" or "set_Domain")
                violations.Add($"{ProcessSite} sets ProcessStartInfo.{split[1][4..]}");
            if (split[0] == "System.Diagnostics.Process" && split[1] == "WaitForExit" && ins.Parameters == 0)
                violations.Add($"{ProcessSite} calls the unbounded WaitForExit()");
            if (split[0] == "System.Diagnostics.Process" && split[1] == "WaitForExitAsync")
                violations.Add($"{ProcessSite} calls WaitForExitAsync (use a bounded WaitForExit(timeout))");
            if (split[0] == "System.Diagnostics.Process" && split[1] == "Kill" && (ins.Parameters != 1 || ins.PreviousInt != 1))
                violations.Add($"{ProcessSite} calls Kill without entireProcessTree: true");
        }

        if (siteCalls.Count > 0)
        {
            foreach (var (type, member) in RequiredInProcessSite)
                if (!siteCalls.Any(c => c.Callee == type + "::" + member)) violations.Add($"{ProcessSite} never calls {type}::{member} (required)");
            var cleared = siteBodies.Any(b => b.Zip(b.Skip(1)).Any(p => p.First.Callee == "System.Diagnostics.ProcessStartInfo::get_Environment" &&
                p.Second.Callee is "System.Collections.Generic.ICollection`1::Clear" or "System.Collections.Generic.IDictionary`2::Clear"));
            if (!cleared) violations.Add($"{ProcessSite} never clears the child environment (get_Environment immediately followed by Clear)");
            if (!siteCalls.Any(c => c.Callee == "System.Diagnostics.Process::WaitForExit" && c.Parameters == 1))
                violations.Add($"{ProcessSite} never waits for termination with a bound (WaitForExit(timeout) required)");
            if (!siteCalls.Any(c => c.Callee == "System.Diagnostics.Process::Kill" && c.Parameters == 1 && c.PreviousInt == 1))
                violations.Add($"{ProcessSite} never kills the whole process tree (Kill(true) required)");
            Console.WriteLine($"PROCESS_SITE {ProcessSite} (the only allowed process site: fpcalc)");
        }
        else
        {
            Console.WriteLine(siteSeen ? $"PROCESS_SITE {ProcessSite} present but starts nothing" : "PROCESS_SITE none");
        }

        // Transitive reachability: every method that can reach FpcalcRunner through direct call edges must belong to the
        // runner or the manual handler. A scheduled path through the handler is a violation too.
        var reaching = new HashSet<string>(StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var (caller, callees) in graph)
            {
                if (reaching.Contains(caller)) continue;
                if (callees.Any(c => c.StartsWith(FpcalcRunnerType + "::", StringComparison.Ordinal) || reaching.Contains(c)))
                    changed |= reaching.Add(caller);
            }
        }
        while (changed);
        foreach (var method in reaching)
        {
            var owner = method[..method.IndexOf("::", StringComparison.Ordinal)];
            if (owner != FpcalcRunnerType && !AllowedFpcalcCallers.Contains(owner) && !fpcalcCallers.Contains(method))
                violations.Add($"{method} can reach FpcalcRunner indirectly: only the manual fingerprint-scan handler may start fpcalc");
        }

        // The handler must be entered only by Lidarr's command dispatch, never through an interface our code can call.
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            if (!AllowedFpcalcCallers.Contains(OuterTypeName(md, typeHandle))) continue;
            foreach (var impl in type.GetInterfaceImplementations())
            {
                var iface = md.GetInterfaceImplementation(impl).Interface;
                var name = iface.Kind switch
                {
                    HandleKind.TypeReference => TypeRefName(md, (TypeReferenceHandle)iface),
                    HandleKind.TypeDefinition => OuterTypeName(md, (TypeDefinitionHandle)iface),
                    HandleKind.TypeSpecification => SpecName(md, (TypeSpecificationHandle)iface),
                    _ => "?",
                };
                if (name != HandlerInterface) violations.Add($"the manual fingerprint-scan handler implements {name} (only {HandlerInterface})");
            }
        }

        Console.WriteLine($"FPCALC_CALLERS {fpcalcCallers.Count}{(fpcalcCallers.Count == 0 ? string.Empty : ": " + string.Join(", ", fpcalcCallers))}");
        Console.WriteLine($"FPCALC_REACHABLE_FROM {reaching.Count(m => !m.StartsWith(FpcalcRunnerType + "::", StringComparison.Ordinal))}");
    }

    // "Type::<Launch>b__3_0" and "Type::<Launch>g__Local|3_1" are parts of Type::Launch.
    private static string Logical(string callee)
    {
        var at = callee.IndexOf("::", StringComparison.Ordinal);
        return at < 0 ? callee : callee[..(at + 2)] + LogicalMethodName(callee[(at + 2)..]);
    }

    private static IEnumerable<Instruction> Instructions(MetadataReader md, MethodBodyBlock body)
    {
        var reader = body.GetILReader();
        int? previousInt = null;
        while (reader.RemainingBytes > 0)
        {
            short value = reader.ReadByte();
            if (value == 0xFE) value = unchecked((short)(0xFE00 | reader.ReadByte()));
            if (!OpCodesByValue.TryGetValue(value, out var op)) yield break;
            int? thisInt = op.Value switch
            {
                var v when v == OpCodes.Ldc_I4_0.Value => 0,
                var v when v == OpCodes.Ldc_I4_1.Value => 1,
                _ => null,
            };
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineVar: reader.ReadByte(); break;
                case OperandType.ShortInlineI: thisInt = reader.ReadSByte(); break;
                case OperandType.InlineVar: reader.ReadInt16(); break;
                case OperandType.InlineI: thisInt = reader.ReadInt32(); break;
                case OperandType.InlineI8:
                case OperandType.InlineR: reader.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    var count = reader.ReadInt32();
                    for (var i = 0; i < count; i++) reader.ReadInt32();
                    break;
                case OperandType.InlineMethod:
                    var token = reader.ReadInt32();
                    if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
                    {
                        var handle = MetadataTokens.EntityHandle(token);
                        var (hasThis, parameters) = Signature(md, handle);
                        yield return new Instruction(op, MethodName(md, handle), hasThis, parameters, previousInt);
                    }

                    break;
                default:
                    reader.ReadInt32();
                    if (op == OpCodes.Calli) yield return new Instruction(op, null, false, 0, previousInt);
                    break;
            }

            previousInt = thisInt;
        }
    }

    private static (bool HasThis, int Parameters) Signature(MetadataReader md, EntityHandle handle)
    {
        BlobHandle blob;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition: blob = md.GetMethodDefinition((MethodDefinitionHandle)handle).Signature; break;
            case HandleKind.MemberReference: blob = md.GetMemberReference((MemberReferenceHandle)handle).Signature; break;
            case HandleKind.MethodSpecification: return Signature(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            default: return (false, 0);
        }

        var reader = md.GetBlobReader(blob);
        var header = reader.ReadSignatureHeader();
        if (header.IsGeneric) reader.ReadCompressedInteger();
        return (header.IsInstance, reader.ReadCompressedInteger());
    }

    // Lambdas and local functions compile to "<Read>b__3_0" / "<WriteAtomically>g__X|4_0": attribute them to their outer method.
    private static string LogicalMethodName(string name)
    {
        if (name.StartsWith('<'))
        {
            var close = name.IndexOf('>');
            if (close > 1) return name[1..close];
        }

        return name;
    }

    // Closure classes nested in a type ("<>c__DisplayClass4_0") are attributed to the outermost declaring type.
    private static string OuterTypeName(MetadataReader md, TypeDefinitionHandle handle)
    {
        var type = md.GetTypeDefinition(handle);
        while (type.IsNested)
        {
            handle = type.GetDeclaringType();
            type = md.GetTypeDefinition(handle);
        }

        var ns = md.GetString(type.Namespace);
        return (ns.Length > 0 ? ns + "." : string.Empty) + md.GetString(type.Name);
    }

    private static IEnumerable<string> Calls(MetadataReader md, MethodBodyBlock body)
    {
        var reader = body.GetILReader();
        while (reader.RemainingBytes > 0)
        {
            short value = reader.ReadByte();
            if (value == 0xFE) value = unchecked((short)(0xFE00 | reader.ReadByte()));
            if (!OpCodesByValue.TryGetValue(value, out var op)) yield break;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: reader.ReadByte(); break;
                case OperandType.InlineVar: reader.ReadInt16(); break;
                case OperandType.InlineI8:
                case OperandType.InlineR: reader.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    var count = reader.ReadInt32();
                    for (var i = 0; i < count; i++) reader.ReadInt32();
                    break;
                case OperandType.InlineMethod:
                    var token = reader.ReadInt32();
                    if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
                        yield return MethodName(md, MetadataTokens.EntityHandle(token));
                    break;
                default: reader.ReadInt32(); break;
            }
        }
    }

    private static string MethodName(MetadataReader md, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var def = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                return OuterTypeName(md, def.GetDeclaringType()) + "::" + md.GetString(def.Name);
            case HandleKind.MemberReference:
                var member = md.GetMemberReference((MemberReferenceHandle)handle);
                return ParentName(md, member.Parent) + "::" + md.GetString(member.Name);
            case HandleKind.MethodSpecification:
                return MethodName(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            default:
                return "?::?";
        }
    }

    private static string ParentName(MetadataReader md, EntityHandle parent) => parent.Kind switch
    {
        HandleKind.TypeReference => TypeRefName(md, (TypeReferenceHandle)parent),
        HandleKind.TypeDefinition => OuterTypeName(md, (TypeDefinitionHandle)parent),
        HandleKind.TypeSpecification => SpecName(md, (TypeSpecificationHandle)parent),
        HandleKind.MethodDefinition => "method",
        _ => "?",
    };

    // Generic instantiations (e.g. IExtraFileService<LyricFile>): report the generic type's name.
    private static string SpecName(MetadataReader md, TypeSpecificationHandle handle)
    {
        var blob = md.GetBlobReader(md.GetTypeSpecification(handle).Signature);
        var kind = blob.ReadSignatureTypeCode();
        if (kind != SignatureTypeCode.GenericTypeInstance) return "?spec";
        blob.ReadSignatureTypeCode();
        var generic = blob.ReadTypeHandle();
        return generic.Kind == HandleKind.TypeReference ? TypeRefName(md, (TypeReferenceHandle)generic)
            : generic.Kind == HandleKind.TypeDefinition ? OuterTypeName(md, (TypeDefinitionHandle)generic) : "?spec";
    }

    private static string TypeRefName(MetadataReader md, TypeReferenceHandle handle)
    {
        var type = md.GetTypeReference(handle);
        var name = md.GetString(type.Name);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference) return TypeRefName(md, (TypeReferenceHandle)type.ResolutionScope) + "+" + name;
        var ns = md.GetString(type.Namespace);
        return (ns.Length > 0 ? ns + "." : string.Empty) + name;
    }
}
