using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Axon.Core;
using static Axon.Core.Win32Sandbox;

namespace Axon.Safety;

/// <summary>
/// Layer 2 of the §12 safety substrate (AXON_PRD.md), Tier 1: the no-admin <b>restricted-token
/// sandbox</b>. It runs an untrusted child process (self-written skill code, a shell, …) under a
/// write-confined OS token so the child can read broadly but can only <em>write</em> inside the run's
/// workspace directory — with no elevation, no separate user account, and no kernel driver. This is the
/// "Codex pattern": derive a <c>WRITE_RESTRICTED</c> primary token from the current process token and
/// grant the token's restricting SID set write access on exactly one directory.
/// </summary>
/// <remarks>
/// <para><b>How the write confinement works.</b> A Windows access check on a token produced by
/// <see cref="CreateRestrictedToken"/> with the <see cref="WRITE_RESTRICTED"/> flag runs <em>two</em>
/// checks for any access that includes a write right: the normal check against the token's groups, and
/// a second check against the token's <em>restricting SIDs</em>. The access is granted only if
/// <b>both</b> checks pass. We seed the restricting set with three SIDs:</para>
/// <list type="bullet">
///   <item><b>Everyone</b> (<c>S-1-1-0</c>) and the process's <b>logon-session SID</b> — present so the
///   child can still touch the handful of objects whose ACLs grant those SIDs (its own pipes, the
///   console, per-session kernel objects); neither of these is granted <em>write</em> on
///   <c>%APPDATA%</c>, <c>C:\</c>, or other user/system locations under stock Windows ACLs, so they do
///   not open a write hole there.</item>
///   <item>A freshly minted, per-run <b>synthetic "sandbox-write" SID</b> that exists nowhere in the
///   system's ACLs except where we put it: on the workspace directory, which we grant
///   <see cref="FileSystemRights.Modify"/> | <see cref="FileSystemRights.Write"/>. Because the second
///   (restricting) check requires a grant to one of the restricting SIDs, and the only place the
///   synthetic SID is granted write is the workspace, <b>writes succeed inside the workspace and the
///   second check fails everywhere else</b>. Reads are unaffected — the restricting check only fires for
///   write access — so the child keeps broad read access, matching the "read broadly, write narrowly"
///   contract.</item>
/// </list>
///
/// <para><b>Scope-violation convention.</b> The sandbox cannot see <em>which</em> path the child tried to
/// write; it observes the child's exit code and stderr. The convention this implementation defines and
/// the harness honors: a child that attempts an out-of-workspace write will fail that write at the OS
/// layer (ACCESS_DENIED) and is expected to surface that as a non-zero exit code and/or an error on
/// its output. The sandbox reports <see cref="SandboxResult.ScopeViolated"/> = <c>true</c> when the child
/// exits non-zero <em>and</em> its stdout or stderr names an access/permission denial (a shell prints the
/// redirect-to-protected-path failure to either stream depending on the construct), attaching the offending
/// text as <see cref="SandboxResult.ViolationDetail"/>. A clean (zero-exit) run — including one whose only
/// writes landed inside the workspace — reports <c>ScopeViolated = false</c>. This is intentionally
/// conservative: it never claims a violation on a successful run, and an out-of-scope write that the OS
/// blocks shows up as a violation rather than being silently swallowed.</para>
///
/// <para><b>No admin required.</b> Every call here works for an ordinary interactive user.
/// <see cref="CreateRestrictedToken"/> only ever <em>drops</em> rights, and
/// <see cref="CreateProcessAsUser"/> against a token derived from your own token does not need
/// <c>SeAssignPrimaryTokenPrivilege</c>. If either call fails for a reason other than missing privilege
/// (e.g. a bad executable path), the failure is surfaced as a clear <see cref="System.ComponentModel.Win32Exception"/>
/// rather than being masked.</para>
/// </remarks>
public sealed class RestrictedTokenSandbox : ISandbox
{
    /// <summary>The token used by the harness/tests to recognise an OS-denied write on stderr.</summary>
    public static readonly string[] AccessDeniedMarkers =
    {
        "access is denied",
        "permission denied",
        "access denied",
        "is denied",                // .NET UnauthorizedAccessException text: "Access to the path '…' is denied."
        "cannot create",            // cmd.exe redirect-to-protected-path failure text
        "unauthorizedaccess",       // PowerShell FullyQualifiedErrorId for a denied write
        "the system cannot find the path",
    };

    public SandboxTier Tier => SandboxTier.RestrictedToken;

    public async Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("RestrictedTokenSandbox requires Windows.");
        if (string.IsNullOrWhiteSpace(spec.WorkspaceDir))
            throw new ArgumentException("SandboxSpec.WorkspaceDir is required.", nameof(spec));
        if (string.IsNullOrWhiteSpace(spec.Executable))
            throw new ArgumentException("SandboxSpec.Executable is required.", nameof(spec));

        // 1. Per-run workspace.
        Directory.CreateDirectory(spec.WorkspaceDir);
        string workspace = Path.GetFullPath(spec.WorkspaceDir);

        // 2. Mint the synthetic, per-run sandbox-write SID and grant it write on the workspace ONLY.
        SecurityIdentifier sandboxWriteSid = MintSandboxWriteSid();
        GrantWorkspaceWrite(workspace, sandboxWriteSid);

        // 3 + 4. Build the restricted token and launch the child under it. The heavy native plumbing
        //         runs on a worker thread so RunAsync stays awaitable; the blocking wait honors `ct`.
        return await Task.Run(() => RunNative(spec, workspace, sandboxWriteSid, ct), ct)
                         .ConfigureAwait(false);
    }

    // ── Synthetic SID minting ────────────────────────────────────────────────

    /// <summary>
    /// Creates a fresh per-run SID under the NT authority (S-1-5) with random sub-authorities. It is not
    /// a well-known SID and is astronomically unlikely to collide with any SID that already appears in a
    /// system ACL, so granting it write on the workspace cannot accidentally widen access anywhere else.
    /// </summary>
    private static SecurityIdentifier MintSandboxWriteSid()
    {
        Span<byte> rnd = stackalloc byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(rnd);
        // S-1-5-<a>-<b>-<c>-<d>: four 32-bit relative ids derived from random bytes.
        uint a = BitConverter.ToUInt32(rnd[..4]);
        uint b = BitConverter.ToUInt32(rnd[4..8]);
        uint c = BitConverter.ToUInt32(rnd[8..12]);
        uint d = BitConverter.ToUInt32(rnd[12..16]);
        string sddl = $"S-1-5-{a}-{b}-{c}-{d}";
        return new SecurityIdentifier(sddl);
    }

    private static void GrantWorkspaceWrite(string workspace, SecurityIdentifier sandboxWriteSid)
    {
        var info = new DirectoryInfo(workspace);
        DirectorySecurity sec = info.GetAccessControl();
        // Modify|Write on this directory and everything created under it; the restricting-SID check on a
        // write inside the workspace then succeeds, and nowhere else.
        var rule = new FileSystemAccessRule(
            sandboxWriteSid,
            FileSystemRights.Modify | FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow);
        sec.AddAccessRule(rule);
        info.SetAccessControl(sec);
    }

    // ── Native run ───────────────────────────────────────────────────────────

    private SandboxResult RunNative(SandboxSpec spec, string workspace, SecurityIdentifier sandboxWriteSid, CancellationToken ct)
    {
        IntPtr processToken = IntPtr.Zero;
        IntPtr restrictedToken = IntPtr.Zero;
        IntPtr everyoneSid = IntPtr.Zero;
        IntPtr sandboxSidNative = IntPtr.Zero;
        IntPtr logonSidBuffer = IntPtr.Zero;
        IntPtr job = IntPtr.Zero;
        IntPtr environmentBlock = IntPtr.Zero;

        // Pipe ends. Child ends are inheritable; our ends are not (and are kept out of the child).
        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero;
        var pi = new PROCESS_INFORMATION();

        try
        {
            // 3a. Open the current process token with the access we need to duplicate + assign it.
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_SANDBOX_ACCESS, out processToken))
                ThrowLastError("OpenProcessToken on the current process failed");

            // 3b. Assemble the restricting SID set: Everyone + this process's logon-session SID +
            //     the per-run synthetic sandbox-write SID.
            if (!ConvertStringSidToSid("S-1-1-0", out everyoneSid))
                ThrowLastError("Allocating the Everyone SID failed");

            logonSidBuffer = QueryLogonSid(processToken, out IntPtr logonSid);

            sandboxSidNative = MarshalSid(sandboxWriteSid);

            var restricting = new[]
            {
                new SID_AND_ATTRIBUTES { Sid = everyoneSid, Attributes = 0 },
                new SID_AND_ATTRIBUTES { Sid = logonSid,    Attributes = 0 },
                new SID_AND_ATTRIBUTES { Sid = sandboxSidNative, Attributes = 0 },
            };

            // 3c. Derive the write-restricted primary token. No disabled SIDs, no deleted privileges:
            //     WRITE_RESTRICTED alone gives us the second (restricting) check on writes.
            if (!CreateRestrictedToken(
                    processToken,
                    WRITE_RESTRICTED,
                    disableSidCount: 0, sidsToDisable: null,
                    deletePrivilegeCount: 0, privilegesToDelete: IntPtr.Zero,
                    restrictedSidCount: (uint)restricting.Length, sidsToRestrict: restricting,
                    out restrictedToken))
            {
                ThrowLastError("CreateRestrictedToken failed");
            }

            // 3d. Add the synthetic SID to the token's DEFAULT DACL. This is the load-bearing step that
            //     makes a WRITE_RESTRICTED primary token actually able to start a normal Win32 process:
            //     the loader (LdrpInitialize) creates the new process's own kernel objects — heaps, the
            //     initial thread, the PEB lock — stamped with the token's default DACL, then touches them
            //     with write access, which runs the restricting-SID check. If no restricting SID is in the
            //     default DACL the check denies, and the process dies during init with STATUS_DLL_INIT_FAILED
            //     (0xC0000142) before main() ever runs — independent of executable and of any file ACL.
            //     Granting the synthetic SID GENERIC_ALL on the token's own objects fixes init without
            //     widening anything outside the process (the SID is per-run and granted nowhere else but
            //     the workspace + this token's objects + the window station/desktop).
            AddSidToDefaultDacl(restrictedToken, sandboxWriteSid);

            // 3e. Grant the per-run synthetic SID access to the interactive window station + desktop.
            //     Without this the WRITE_RESTRICTED child fails the restricting-SID access check on
            //     winsta0\default during user32/CSRSS init and dies with STATUS_DLL_INIT_FAILED
            //     (0xC0000142). The grant is scoped to the synthetic per-run SID, so it does not widen
            //     any other principal's access to the desktop.
            GrantStationAndDesktop(sandboxWriteSid);

            // 4a. Redirect stdout/stderr/stdin via anonymous pipes. Child handles inheritable; ours not.
            CreateRedirectionPipes(out outRead, out outWrite, out errRead, out errWrite, out inRead, out inWrite);

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE,
                hStdInput = inRead,
                hStdOutput = outWrite,
                hStdError = errWrite,
            };

            string commandLine = BuildCommandLine(spec.Executable, spec.Args);

            // When the caller supplies an explicit environment, marshal it as a CREATE_UNICODE_ENVIRONMENT
            // block (a run of "KEY=VALUE\0" entries terminated by an extra "\0") and pass it as
            // lpEnvironment; otherwise leave it IntPtr.Zero so the child inherits ours (no behavior change).
            // This is how a skill's own temp/cache/appdata writes get redirected into the write-confined
            // workspace — without it PowerShell would try to write %LOCALAPPDATA%/%TEMP% and fail the
            // restricting-SID check during init.
            if (spec.Environment is not null)
                environmentBlock = BuildUnicodeEnvironmentBlock(spec.Environment);

            // 4b. A Job that kills its whole process tree when terminated/closed. The child is created
            //     SUSPENDED, assigned to the job, then resumed — so no grandchild (e.g. a shell's spawned
            //     tool) can ever escape the job. On cancel/teardown we TerminateJobObject, which kills the
            //     entire tree atomically; this is what makes cancellation prompt and stops an orphaned
            //     grandchild from holding the stdout pipe open (which would otherwise block CloseHandle).
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) ThrowLastError("CreateJobObject failed");
            ConfigureKillOnClose(job);

            // 4c. Launch the child SUSPENDED under the restricted token. asInvoker — no elevation.
            if (!CreateProcessAsUser(
                    restrictedToken,
                    lpApplicationName: null,
                    lpCommandLine: commandLine,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: true,
                    dwCreationFlags: CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED,
                    lpEnvironment: environmentBlock,
                    lpCurrentDirectory: workspace,
                    ref si,
                    out pi))
            {
                ThrowLastError($"CreateProcessAsUser failed for '{spec.Executable}'");
            }

            // Bind to the job BEFORE the child runs, then release it.
            if (!AssignProcessToJobObject(job, pi.hProcess))
                ThrowLastError("AssignProcessToJobObject failed");
            if (ResumeThread(pi.hThread) == 0xFFFFFFFF)
                ThrowLastError("ResumeThread failed");

            // 4d. We never write to the child's stdout/stderr or read its stdin; close our copies of the
            //     child-side ends now so EOF propagates and the read loops below can terminate.
            CloseAndClear(ref outWrite);
            CloseAndClear(ref errWrite);
            CloseAndClear(ref inRead);

            // Feed stdin (if any) then close to signal EOF.
            FeedStdIn(inWrite, spec.StdIn);
            CloseAndClear(ref inWrite);

            // Drain stdout/stderr on background threads so a full pipe buffer can never deadlock the wait.
            Task<string> stdoutTask = ReadAllAsync(outRead);
            Task<string> stderrTask = ReadAllAsync(errRead);

            // 4e. Wait for exit, killing the whole job (child + grandchildren) if the caller cancels or the
            //     optional wall-clock budget (spec.TimeoutMs) is exceeded. A budget overrun is NOT a caller
            //     cancel: WaitForExit reports it via `timedOut`, the job tree is killed, and we return a
            //     timeout SandboxResult (exit 124) rather than throwing — OperationCanceledException stays
            //     reserved for an explicit caller cancel through `ct`.
            int exitCode = WaitForExit(pi.hProcess, job, ct, spec.TimeoutMs, out bool timedOut);

            string stdout = stdoutTask.GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult();

            if (timedOut)
                return new SandboxResult(124, stdout, stderr, ScopeViolated: false, "timed out");

            // 5. Apply the scope-violation convention.
            (bool violated, string? detail) = ClassifyViolation(exitCode, stdout, stderr);

            return new SandboxResult(exitCode, stdout, stderr, violated, detail);
        }
        finally
        {
            // Kill the entire child tree FIRST (idempotent — already-dead trees are a no-op). This makes
            // every grandchild release the inherited pipe write ends, so EOF propagates and the CloseHandle
            // calls below cannot block on a pending read held open by a lingering grandchild.
            if (job != IntPtr.Zero)
            {
                TerminateJobObject(job, 1);
                CloseHandle(job);
            }

            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);

            CloseIf(outRead); CloseIf(outWrite);
            CloseIf(errRead); CloseIf(errWrite);
            CloseIf(inRead);  CloseIf(inWrite);

            if (restrictedToken != IntPtr.Zero) CloseHandle(restrictedToken);
            if (processToken != IntPtr.Zero) CloseHandle(processToken);

            if (everyoneSid != IntPtr.Zero) LocalFree(everyoneSid);
            if (sandboxSidNative != IntPtr.Zero) Marshal.FreeHGlobal(sandboxSidNative);
            if (logonSidBuffer != IntPtr.Zero) Marshal.FreeHGlobal(logonSidBuffer);
            if (environmentBlock != IntPtr.Zero) Marshal.FreeHGlobal(environmentBlock);

            // Revoke THIS run's synthetic-SID grant from the shared window station + desktop so their DACLs do
            // not accumulate a permanent ACE per launch (the cause of the eventual ACL-overflow). The workspace
            // + token DACLs are per-run/ephemeral and need no cleanup; only the shared user objects do.
            RevokeStationAndDesktop(sandboxWriteSid);
        }
    }

    // ── Job object ───────────────────────────────────────────────────────────

    /// <summary>Sets JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so closing the job handle kills the whole tree.</summary>
    private static void ConfigureKillOnClose(IntPtr job)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                ThrowLastError("SetInformationJobObject(KILL_ON_JOB_CLOSE) failed");
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // ── Token default DACL ───────────────────────────────────────────────────

    /// <summary>
    /// Appends a GENERIC_ALL allow-ACE for <paramref name="sid"/> to <paramref name="token"/>'s default
    /// DACL via Get/SetTokenInformation(TokenDefaultDacl). The default DACL is stamped onto the kernel
    /// objects the new process creates for itself, so adding the (restricting) synthetic SID here lets the
    /// WRITE_RESTRICTED process pass its own init writes. The existing default-DACL ACEs are preserved.
    /// </summary>
    private static void AddSidToDefaultDacl(IntPtr token, SecurityIdentifier sid)
    {
        // Size, then read the current TOKEN_DEFAULT_DACL.
        GetTokenInformation(token, TokenDefaultDacl, IntPtr.Zero, 0, out uint len);
        if (len == 0)
            ThrowLastError("GetTokenInformation(TokenDefaultDacl) sizing failed");

        IntPtr buf = Marshal.AllocHGlobal((int)len);
        IntPtr newAcl = IntPtr.Zero;
        IntPtr tddPtr = IntPtr.Zero;
        try
        {
            if (!GetTokenInformation(token, TokenDefaultDacl, buf, len, out _))
                ThrowLastError("GetTokenInformation(TokenDefaultDacl) failed");

            IntPtr daclPtr = Marshal.ReadIntPtr(buf); // TOKEN_DEFAULT_DACL.DefaultDacl
            RawAcl acl;
            if (daclPtr == IntPtr.Zero)
            {
                acl = new RawAcl(GenericAcl.AclRevision, 1);
            }
            else
            {
                ushort aclSize = (ushort)Marshal.ReadInt16(daclPtr, 2);
                byte[] raw = new byte[aclSize];
                Marshal.Copy(daclPtr, raw, 0, aclSize);
                acl = new RawAcl(raw, 0);
            }

            acl.InsertAce(acl.Count, new CommonAce(
                AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)GENERIC_ALL), sid, isCallback: false, opaque: null));

            byte[] outBytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(outBytes, 0);
            newAcl = Marshal.AllocHGlobal(outBytes.Length);
            Marshal.Copy(outBytes, 0, newAcl, outBytes.Length);

            var tdd = new TOKEN_DEFAULT_DACL { DefaultDacl = newAcl };
            tddPtr = Marshal.AllocHGlobal(Marshal.SizeOf<TOKEN_DEFAULT_DACL>());
            Marshal.StructureToPtr(tdd, tddPtr, fDeleteOld: false);

            if (!SetTokenInformation(token, TokenDefaultDacl, tddPtr, (uint)Marshal.SizeOf<TOKEN_DEFAULT_DACL>()))
                ThrowLastError("SetTokenInformation(TokenDefaultDacl) failed");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            if (tddPtr != IntPtr.Zero) Marshal.FreeHGlobal(tddPtr);
            if (newAcl != IntPtr.Zero) Marshal.FreeHGlobal(newAcl);
        }
    }

    // ── Window station / desktop access ──────────────────────────────────────

    /// <summary>
    /// Adds an allow-ACE for <paramref name="sid"/> to the DACLs of the process's window station and the
    /// current thread's desktop, so a WRITE_RESTRICTED child carrying <paramref name="sid"/> as a
    /// restricting SID survives user32/CSRSS initialization. For the window station two ACEs are added:
    /// an inherit-only one (so child desktops inherit access) plus an effective one on the station object
    /// itself; the desktop gets a single effective ACE. The grant targets only the per-run synthetic SID.
    /// </summary>
    private static void GrantStationAndDesktop(SecurityIdentifier sid)
    {
        IntPtr winsta = GetProcessWindowStation();
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());

        if (winsta != IntPtr.Zero)
        {
            GrantUserObject(winsta, sid, WINSTA_ALL_ACCESS,
                inheritOnlyAce: true, inheritFlags: CONTAINER_INHERIT_ACE | INHERIT_ONLY_ACE | OBJECT_INHERIT_ACE);
            GrantUserObject(winsta, sid, WINSTA_ALL_ACCESS,
                inheritOnlyAce: false, inheritFlags: NO_PROPAGATE_INHERIT_ACE);
        }

        if (desktop != IntPtr.Zero)
        {
            GrantUserObject(desktop, sid, DESKTOP_ALL_ACCESS, inheritOnlyAce: false, inheritFlags: 0);
        }
    }

    /// <summary>
    /// Reads a user object's DACL via GetSecurityInfo, appends one allow-ACE for <paramref name="sid"/>,
    /// and writes it back via SetSecurityInfo. The DACL is parsed/rebuilt with the managed
    /// <see cref="RawAcl"/> so we don't hand-pack ACE bytes; only the new ACE's inheritance flags are set
    /// explicitly. Best-effort: a failure here is surfaced (the child would die anyway) via Win32Exception.
    /// </summary>
    private static void GrantUserObject(IntPtr handle, SecurityIdentifier sid, uint accessMask, bool inheritOnlyAce, byte inheritFlags)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetSecurityInfo(
                handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, out IntPtr daclPtr, IntPtr.Zero, out sd);
            if (status != 0)
                throw new System.ComponentModel.Win32Exception((int)status, $"GetSecurityInfo failed ({status}).");

            RawAcl acl;
            if (daclPtr == IntPtr.Zero)
            {
                acl = new RawAcl(GenericAcl.AclRevision, 1);
            }
            else
            {
                // Copy the existing ACL bytes (header reports total size at offset 2 as a ushort) and parse.
                ushort aclSize = (ushort)Marshal.ReadInt16(daclPtr, 2);
                byte[] raw = new byte[aclSize];
                Marshal.Copy(daclPtr, raw, 0, aclSize);
                acl = new RawAcl(raw, 0);
            }

            AceFlags flags = AceFlags.None;
            if ((inheritFlags & CONTAINER_INHERIT_ACE) != 0) flags |= AceFlags.ContainerInherit;
            if ((inheritFlags & OBJECT_INHERIT_ACE) != 0) flags |= AceFlags.ObjectInherit;
            if (inheritOnlyAce) flags |= AceFlags.InheritOnly;

            var ace = new CommonAce(flags, AceQualifier.AccessAllowed, unchecked((int)accessMask), sid, isCallback: false, opaque: null);
            try
            {
                acl.InsertAce(acl.Count, ace);
            }
            catch (OverflowException)
            {
                // The object's DACL is FULL. The symptom of accumulated stale per-run synthetic-SID ACEs from
                // earlier sandbox launches that didn't revoke (crashed runs, or pre-fix builds). Heal it: drop
                // every synthetic sandbox-write ACE — those SIDs are random S-1-5-<r>-<r>-<r>-<r> values that
                // belong to no real principal — then insert ours.
                PruneSyntheticSandboxAces(acl);
                acl.InsertAce(acl.Count, ace);
            }

            // Serialize the rebuilt ACL and push it back.
            byte[] outBytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(outBytes, 0);
            IntPtr native = Marshal.AllocHGlobal(outBytes.Length);
            try
            {
                Marshal.Copy(outBytes, 0, native, outBytes.Length);
                uint setStatus = SetSecurityInfo(
                    handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
                    IntPtr.Zero, IntPtr.Zero, native, IntPtr.Zero);
                if (setStatus != 0)
                    throw new System.ComponentModel.Win32Exception((int)setStatus, $"SetSecurityInfo failed ({setStatus}).");
            }
            finally
            {
                Marshal.FreeHGlobal(native);
            }
        }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    /// <summary>
    /// Removes the per-run synthetic SID's allow-ACEs from the window station + desktop after a run. The grant
    /// added in <see cref="GrantStationAndDesktop"/> is on SHARED objects (the window station outlives the
    /// child), so without this every launch would leave a permanent ACE and the DACL would eventually overflow
    /// ("Length of the access control list exceed the allowed maximum"), breaking ALL future sandboxed code.
    /// Best-effort: a revoke failure never fails the run.
    /// </summary>
    private static void RevokeStationAndDesktop(SecurityIdentifier sid)
    {
        try { IntPtr w = GetProcessWindowStation(); if (w != IntPtr.Zero) RevokeUserObject(w, sid); } catch { }
        try { IntPtr d = GetThreadDesktop(GetCurrentThreadId()); if (d != IntPtr.Zero) RevokeUserObject(d, sid); } catch { }
    }

    /// <summary>Removes every ACE granting <paramref name="sid"/> from a user object's DACL (in place); no-op if none. Best-effort.</summary>
    private static void RevokeUserObject(IntPtr handle, SecurityIdentifier sid)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetSecurityInfo(
                handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, out IntPtr daclPtr, IntPtr.Zero, out sd);
            if (status != 0 || daclPtr == IntPtr.Zero) return;

            ushort aclSize = (ushort)Marshal.ReadInt16(daclPtr, 2);
            byte[] raw = new byte[aclSize];
            Marshal.Copy(daclPtr, raw, 0, aclSize);
            var acl = new RawAcl(raw, 0);

            bool removed = false;
            for (int i = acl.Count - 1; i >= 0; i--)
            {
                if (acl[i] is CommonAce ca && ca.SecurityIdentifier is { } s && s == sid)
                {
                    acl.RemoveAce(i);
                    removed = true;
                }
            }
            if (!removed) return;

            byte[] outBytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(outBytes, 0);
            IntPtr native = Marshal.AllocHGlobal(outBytes.Length);
            try
            {
                Marshal.Copy(outBytes, 0, native, outBytes.Length);
                SetSecurityInfo(handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, native, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(native); }
        }
        catch { /* best-effort cleanup — never fail the run on a revoke */ }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    /// <summary>
    /// True if <paramref name="sid"/> looks like a per-run sandbox-write SID minted by
    /// <see cref="MintSandboxWriteSid"/>: NT authority (S-1-5) with EXACTLY four sub-authorities whose first is
    /// a large random value. No well-known S-1-5 SID has that shape (their leading sub-authorities are small —
    /// 18/19/20/21/32/80/90), so a match belongs to no real principal and is safe to drop.
    /// </summary>
    private static bool IsSyntheticSandboxSid(SecurityIdentifier sid)
    {
        string[] parts = sid.Value.Split('-'); // "S-1-5-a-b-c-d"
        if (parts.Length != 7 || parts[1] != "1" || parts[2] != "5") return false;
        return uint.TryParse(parts[3], out uint first) && first > 1000;
    }

    /// <summary>Removes every allow-ACE for a synthetic sandbox-write SID from <paramref name="acl"/> (in place) — the heal for an overflowed DACL.</summary>
    private static void PruneSyntheticSandboxAces(RawAcl acl)
    {
        for (int i = acl.Count - 1; i >= 0; i--)
        {
            if (acl[i] is CommonAce ca && ca.SecurityIdentifier is { } s && IsSyntheticSandboxSid(s))
                acl.RemoveAce(i);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the token's logon-session SID. Returns the unmanaged buffer holding the TOKEN_GROUPS blob
    /// (the caller frees it) and yields the SID pointer inside it via <paramref name="logonSid"/>.
    /// </summary>
    private static IntPtr QueryLogonSid(IntPtr token, out IntPtr logonSid)
    {
        // First call sizes the buffer.
        GetTokenInformation(token, TokenLogonSid, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
            ThrowLastError("GetTokenInformation(TokenLogonSid) sizing failed");

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        if (!GetTokenInformation(token, TokenLogonSid, buffer, needed, out _))
        {
            Marshal.FreeHGlobal(buffer);
            ThrowLastError("GetTokenInformation(TokenLogonSid) failed");
        }

        // TOKEN_GROUPS { DWORD GroupCount; SID_AND_ATTRIBUTES Groups[1]; }. The logon SID class returns a
        // single entry; take its Sid pointer.
        int groupCount = Marshal.ReadInt32(buffer);
        if (groupCount < 1)
        {
            Marshal.FreeHGlobal(buffer);
            throw new InvalidOperationException("Token reported no logon SID.");
        }

        // On x64 the SID_AND_ATTRIBUTES array starts after the DWORD GroupCount plus 4 bytes of padding
        // (the array is pointer-aligned). Read the first entry's Sid pointer.
        IntPtr firstEntry = buffer + IntPtr.Size; // 8-byte aligned start of Groups[0]
        logonSid = Marshal.ReadIntPtr(firstEntry); // SID_AND_ATTRIBUTES.Sid is the first field
        return buffer;
    }

    /// <summary>Copies a managed <see cref="SecurityIdentifier"/> into a freshly allocated native SID.</summary>
    private static IntPtr MarshalSid(SecurityIdentifier sid)
    {
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        IntPtr native = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, native, bytes.Length);
        return native;
    }

    private static void CreateRedirectionPipes(
        out IntPtr outRead, out IntPtr outWrite,
        out IntPtr errRead, out IntPtr errWrite,
        out IntPtr inRead, out IntPtr inWrite)
    {
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 1, // pipes created inheritable; we strip inherit from OUR ends below
        };

        if (!CreatePipe(out outRead, out outWrite, ref sa, 0)) ThrowLastError("CreatePipe(stdout) failed");
        if (!SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0)) ThrowLastError("SetHandleInformation(stdout read) failed");

        if (!CreatePipe(out errRead, out errWrite, ref sa, 0)) ThrowLastError("CreatePipe(stderr) failed");
        if (!SetHandleInformation(errRead, HANDLE_FLAG_INHERIT, 0)) ThrowLastError("SetHandleInformation(stderr read) failed");

        if (!CreatePipe(out inRead, out inWrite, ref sa, 0)) ThrowLastError("CreatePipe(stdin) failed");
        if (!SetHandleInformation(inWrite, HANDLE_FLAG_INHERIT, 0)) ThrowLastError("SetHandleInformation(stdin write) failed");
    }

    private static void FeedStdIn(IntPtr inWrite, string? stdin)
    {
        if (string.IsNullOrEmpty(stdin)) return;
        using var fs = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(inWrite, ownsHandle: false), FileAccess.Write);
        byte[] bytes = Encoding.UTF8.GetBytes(stdin);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush();
    }

    /// <summary>Reads a pipe end to EOF as UTF-8 text on a background task, then closes our end.</summary>
    private static Task<string> ReadAllAsync(IntPtr readEnd)
    {
        return Task.Run(() =>
        {
            using var fs = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(readEnd, ownsHandle: false), FileAccess.Read);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

    private static int WaitForExit(IntPtr process, IntPtr job, CancellationToken ct, int? timeoutMs, out bool timedOut)
    {
        timedOut = false;
        // Deadline for the optional wall-clock budget. A non-positive budget is treated as "expire now".
        long deadlineTicks = timeoutMs is int ms
            ? Environment.TickCount64 + Math.Max(0, ms)
            : long.MaxValue;

        // Poll in short slices so cancellation can kill the child promptly without a dedicated wait handle.
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                // Terminate the whole job (child + any grandchildren), then propagate the cancellation.
                TerminateJobObject(job, 1);
                WaitForSingleObject(process, 5000);
                ct.ThrowIfCancellationRequested();
            }

            if (Environment.TickCount64 >= deadlineTicks)
            {
                // Budget exhausted: kill the whole tree and report a timeout (NOT a cancellation). We still
                // read the exit code below for completeness, though the caller will substitute exit 124.
                timedOut = true;
                TerminateJobObject(job, 1);
                WaitForSingleObject(process, 5000);
                break;
            }

            uint wait = WaitForSingleObject(process, 100);
            if (wait == WAIT_OBJECT_0) break;
            if (wait == WAIT_FAILED) ThrowLastError("WaitForSingleObject on the child process failed");
        }

        if (!GetExitCodeProcess(process, out uint code))
            ThrowLastError("GetExitCodeProcess failed");
        return unchecked((int)code);
    }

    /// <summary>
    /// Builds a CREATE_UNICODE_ENVIRONMENT block: each entry is "KEY=VALUE\0" concatenated, the whole run
    /// terminated by a second '\0'. The block is allocated with <see cref="Marshal.AllocHGlobal(int)"/> and
    /// must be freed by the caller (the run's finally does so). Entries with a null/empty key are skipped;
    /// values are emitted verbatim (a null value is treated as empty).
    /// </summary>
    private static IntPtr BuildUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var kv in environment)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            sb.Append(kv.Key).Append('=').Append(kv.Value ?? string.Empty).Append('\0');
        }
        sb.Append('\0'); // double-NUL terminates the block (also covers the empty-dictionary case).

        // Marshal as UTF-16 (Unicode) since the child is created with CREATE_UNICODE_ENVIRONMENT.
        byte[] bytes = Encoding.Unicode.GetBytes(sb.ToString());
        IntPtr block = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, block, bytes.Length);
        return block;
    }

    private static (bool violated, string? detail) ClassifyViolation(int exitCode, string stdout, string stderr)
    {
        // A clean run is never a violation — including a run whose only writes landed in the workspace.
        if (exitCode == 0) return (false, null);

        // Scan BOTH streams: a shell denied an out-of-workspace write may print "Access is denied." to
        // stdout (e.g. cmd's `echo>file` redirect failure) or to stderr, depending on the construct.
        foreach (string channel in new[] { stderr, stdout })
        {
            if (string.IsNullOrEmpty(channel)) continue;
            string lowered = channel.ToLowerInvariant();
            foreach (string marker in AccessDeniedMarkers)
            {
                if (lowered.Contains(marker, StringComparison.Ordinal))
                    return (true, channel.Trim());
            }
        }
        return (false, null);
    }

    /// <summary>
    /// Builds a properly quoted command line from an executable + args using the
    /// CommandLineToArgvW rules, so paths/args with spaces survive the round-trip.
    /// </summary>
    private static string BuildCommandLine(string executable, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        AppendArg(sb, executable);
        if (args is not null)
        {
            foreach (string a in args)
            {
                sb.Append(' ');
                AppendArg(sb, a ?? string.Empty);
            }
        }
        return sb.ToString();
    }

    private static void AppendArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        for (int i = 0; ; i++)
        {
            int backslashes = 0;
            while (i < arg.Length && arg[i] == '\\') { backslashes++; i++; }

            if (i == arg.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }
            if (arg[i] == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(arg[i]);
            }
        }
        sb.Append('"');
    }

    private static void CloseAndClear(ref IntPtr h)
    {
        if (h != IntPtr.Zero) { CloseHandle(h); h = IntPtr.Zero; }
    }

    private static void CloseIf(IntPtr h)
    {
        if (h != IntPtr.Zero) CloseHandle(h);
    }
}
