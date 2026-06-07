using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Axon.Core;

/// <summary>
/// Win32 P/Invoke surface for the Tier-1 restricted-token sandbox (AXON_PRD.md §12 layer 2).
///
/// <para>Kept deliberately separate from <see cref="Win32"/> (overlay window styles + global
/// hotkeys): nothing here touches user32, and these declarations are only ever loaded when the
/// sandbox actually runs. The split keeps the two concerns — UI chrome vs. process confinement —
/// from sharing a 200-line P/Invoke blob.</para>
///
/// <para>The headline call sequence the sandbox drives is the no-admin "restricted token" pattern
/// used by Chromium / the Codex CLI: open the current process token, derive a
/// <c>WRITE_RESTRICTED</c> primary token with <see cref="CreateRestrictedToken"/> whose restricting
/// SID set is the <em>only</em> set of SIDs that satisfies the second access check on a write, then
/// launch the child with <see cref="CreateProcessAsUser"/>. Because the workspace directory's ACL is
/// the only place those restricting SIDs are granted write access, the second check fails everywhere
/// else and writes outside the workspace are denied — with no elevation, no separate user, and no
/// driver.</para>
///
/// <para>Every handle type produced here (process/thread/token/pipe) is a raw <see cref="IntPtr"/>;
/// callers own closing them via <see cref="CloseHandle"/>. The managed wrappers in
/// <c>Axon.Safety.RestrictedTokenSandbox</c> do exactly that in <c>finally</c> blocks.</para>
/// </summary>
public static class Win32Sandbox
{
    // ── Token access rights (winnt.h) ────────────────────────────────────────
    public const uint TOKEN_DUPLICATE        = 0x0002;
    public const uint TOKEN_QUERY            = 0x0008;
    public const uint TOKEN_ADJUST_DEFAULT   = 0x0080;
    public const uint TOKEN_ASSIGN_PRIMARY   = 0x0001;
    public const uint TOKEN_ADJUST_GROUPS    = 0x0040;
    public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;

    /// <summary>The union the sandbox needs to open, duplicate, and assign a primary token.</summary>
    public const uint TOKEN_SANDBOX_ACCESS =
        TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT;

    // ── CreateRestrictedToken flags (winnt.h) ────────────────────────────────
    public const uint DISABLE_MAX_PRIVILEGE = 0x1; // strip all privileges from the new token
    public const uint SANDBOX_INERT         = 0x2;
    public const uint LUA_TOKEN             = 0x4;
    public const uint WRITE_RESTRICTED      = 0x8; // restricting SIDs only checked on write access

    // ── TOKEN_INFORMATION_CLASS (winnt.h) ────────────────────────────────────
    public const int TokenGroups       = 2;
    public const int TokenLogonSid      = 28;

    // ── SECURITY_IMPERSONATION_LEVEL / TOKEN_TYPE ────────────────────────────
    public const int SecurityImpersonation = 2;
    public const int TokenPrimary           = 1;

    // ── CreateProcess flags ──────────────────────────────────────────────────
    public const uint CREATE_NO_WINDOW         = 0x08000000;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint CREATE_SUSPENDED          = 0x00000004;

    // ── STARTUPINFO flags ────────────────────────────────────────────────────
    public const uint STARTF_USESTDHANDLES = 0x00000100;
    public const uint STARTF_USESHOWWINDOW  = 0x00000001;
    public const short SW_HIDE              = 0;

    // ── Std handle ids ───────────────────────────────────────────────────────
    public const int STD_INPUT_HANDLE  = -10;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE  = -12;

    // ── Handle-flag constants (for SetHandleInformation) ─────────────────────
    public const uint HANDLE_FLAG_INHERIT = 0x00000001;

    // ── Wait results ─────────────────────────────────────────────────────────
    public const uint WAIT_OBJECT_0 = 0x00000000;
    public const uint WAIT_TIMEOUT  = 0x00000102;
    public const uint WAIT_FAILED   = 0xFFFFFFFF;
    public const uint INFINITE      = 0xFFFFFFFF;

    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    // ── Structs ──────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle; // BOOL
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    // ── Token / process ──────────────────────────────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    /// <summary>
    /// Derives a restricted copy of <paramref name="existingTokenHandle"/>. With
    /// <see cref="WRITE_RESTRICTED"/>, the <paramref name="sidsToRestrict"/> become "restricting SIDs":
    /// on a write-access check the SACL/DACL must grant access to a restricting SID <em>and</em> to the
    /// token's normal SIDs, so writes succeed only where a restricting SID is explicitly granted.
    /// </summary>
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateRestrictedToken(
        IntPtr existingTokenHandle,
        uint flags,
        uint disableSidCount,
        SID_AND_ATTRIBUTES[]? sidsToDisable,
        uint deletePrivilegeCount,
        IntPtr privilegesToDelete,
        uint restrictedSidCount,
        SID_AND_ATTRIBUTES[]? sidsToRestrict,
        out IntPtr newTokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        string? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength);

    /// <summary>TOKEN_DEFAULT_DACL: a single pointer to an ACL applied to objects the token creates.</summary>
    public const int TokenDefaultDacl = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_DEFAULT_DACL { public IntPtr DefaultDacl; }

    /// <summary>GENERIC_ALL access right (winnt.h) — used in the synthetic SID's default-DACL ACE.</summary>
    public const uint GENERIC_ALL = 0x10000000;

    // ── SID helpers ──────────────────────────────────────────────────────────

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr stringSid);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsValidSid(IntPtr sid);

    [DllImport("advapi32.dll")]
    public static extern int GetLengthSid(IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CopySid(int destinationLength, IntPtr destination, IntPtr source);

    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr handle);

    // ── Pipes / handles ──────────────────────────────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    // ── Wait / exit / kill ───────────────────────────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    // ── Window station / desktop (so a restricted child can reach winsta0\default) ────────────
    //
    // A WRITE_RESTRICTED token must still pass the restricting-SID access check on the interactive
    // window station and desktop, or the child dies during user32/CSRSS init with STATUS_DLL_INIT_FAILED
    // (0xC0000142). We add the per-run synthetic SID to both DACLs before launch.

    public const uint UOI_FLAGS = 1;

    // GetSecurityInfo / SetSecurityInfo object type + info constants.
    public const int SE_WINDOW_OBJECT = 7;
    public const uint DACL_SECURITY_INFORMATION = 0x00000004;

    // Window station / desktop access rights (winuser.h).
    public const uint WINSTA_ALL_ACCESS = 0x0000037F;
    public const uint DESKTOP_ALL_ACCESS = 0x000001FF;

    // ACE / ACL constants (winnt.h).
    public const byte ACL_REVISION = 2;
    public const byte ACCESS_ALLOWED_ACE_TYPE = 0x0;
    public const byte CONTAINER_INHERIT_ACE = 0x2;
    public const byte INHERIT_ONLY_ACE = 0x8;
    public const byte OBJECT_INHERIT_ACE = 0x1;
    public const byte NO_PROPAGATE_INHERIT_ACE = 0x4;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetThreadDesktop(int dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int GetCurrentThreadId();

    // GetSecurityInfo/SetSecurityInfo work on USER objects (winsta/desktop) given the HANDLE directly.
    [DllImport("advapi32.dll")]
    public static extern uint GetSecurityInfo(
        IntPtr handle, int objectType, uint securityInfo,
        IntPtr ppsidOwner, IntPtr ppsidGroup, out IntPtr ppDacl, IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll")]
    public static extern uint SetSecurityInfo(
        IntPtr handle, int objectType, uint securityInfo,
        IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);

    // ACL builder APIs.
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool InitializeAcl(IntPtr pAcl, uint nAclLength, uint dwAclRevision);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetAclInformation(IntPtr pAcl, IntPtr pAclInformation, uint nAclInformationLength, uint dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetAce(IntPtr pAcl, uint dwAceIndex, out IntPtr pAce);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AddAce(IntPtr pAcl, uint dwAceRevision, uint dwStartingAceIndex, IntPtr pAceList, uint nAceListLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AddAccessAllowedAce(IntPtr pAcl, uint dwAceRevision, uint accessMask, IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AddAccessAllowedAceEx(IntPtr pAcl, uint dwAceRevision, uint aceFlags, uint accessMask, IntPtr pSid);

    [StructLayout(LayoutKind.Sequential)]
    public struct ACL_SIZE_INFORMATION
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ACE_HEADER
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    // ── Job objects (kill the whole child tree on teardown) ───────────────────
    //
    // CreateProcessAsUser only gives us a handle to the immediate child; a shell like cmd.exe spawns
    // grandchildren (ping, etc.). TerminateProcess on the child orphans those, and they keep the stdout
    // pipe's write end open — so CloseHandle on our read end blocks until they exit naturally. Putting the
    // child in a Job with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE means terminating the job (or just closing
    // the job handle) atomically kills the entire tree, which both enforces prompt cancellation and lets
    // our pipe reads reach EOF.

    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint ResumeThread(IntPtr hThread);

    /// <summary>Throws a <see cref="Win32Exception"/> carrying the last error and a context message.</summary>
    public static void ThrowLastError(string context)
    {
        int err = Marshal.GetLastWin32Error();
        throw new Win32Exception(err, $"{context} (Win32 error {err}: {new Win32Exception(err).Message})");
    }
}
