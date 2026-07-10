using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.VisualBasic.FileIO;

namespace Axon.Actions;

// ── Action result DTOs (plain, serializable) ─────────────────────────────────

/// <summary>The outcome of a filesystem action: the affected path(s) and a short human-readable note.</summary>
public sealed record FileActionResult(string Action, string Path, string? SecondaryPath, string Detail);

/// <summary>
/// W5 receipts: a record of the most recent <see cref="SystemActions.WriteTextFile"/> call, kept so an
/// approved overwrite is reversible via <c>undo_last_file_write</c>. <see cref="PreviousExisted"/> is false
/// for a brand-new file (nothing existed to back up); <see cref="BackupPath"/> is the sibling backup file
/// (same directory as <see cref="Path"/> — never widens the granted write scope) when a backup was taken.
/// </summary>
public sealed record FileWriteReceipt(string Path, bool PreviousExisted, string? BackupPath, DateTime TimestampUtc);

/// <summary>The outcome of launching an application: the spawned process id (when known) and what was run.</summary>
public sealed record LaunchResult(int? ProcessId, string Target, string Detail);

/// <summary>The outcome of closing an application: how many processes matched and how they were closed.</summary>
public sealed record CloseAppResult(int Matched, int ClosedGracefully, int Killed, string Detail);

/// <summary>The outcome of a window action.</summary>
public sealed record WindowActionResult(string Action, long Hwnd, string Detail);

/// <summary>
/// The Tier-3 system <em>action</em> backing service (AXON_PRD.md §8 tier 3): the action plane's
/// "it acts" capability. Every method performs a real, often irreversible, OS side effect — writing or
/// deleting files, launching or killing processes, moving windows, writing the clipboard — and either
/// returns a small result describing what happened or throws a clear exception on failure.
///
/// <para><b>This service does NO safety gating itself.</b> Confinement (the user-profile-only write
/// scope), human confirmation, the spend cap, and the audit trail are all enforced ONE layer up by the
/// <see cref="Axon.Core.ICapabilityEnforcer"/> + the <c>ReasoningOrchestrator</c> gate pipeline before
/// any <c>ITool</c> here is ever invoked. Keeping the service gate-free keeps the dangerous primitives in
/// exactly one place and lets the §12 substrate own the policy.</para>
///
/// <para>Deletes go to the Recycle Bin (<see cref="DeleteToRecycleBin"/>), never a permanent erase, so
/// an agent mistake is recoverable.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SystemActions
{
    /// <summary>How long to wait for a process to exit gracefully after CloseMainWindow before killing it.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromMilliseconds(1500);

    /// <summary>Catalog used to resolve a spoken app name (e.g. "camera") to a launchable AppId; null = name/path only.</summary>
    private readonly Axon.Perception.StartAppsCatalog? _startApps;

    // W5 receipts: the single most-recent WriteTextFile call, so undo_last_file_write can reverse it. A
    // SINGLE slot (not a history/stack) on purpose — it backs exactly the narrow "undo the last write" tool,
    // never a general version history. Guarded by its own lock since ITool.ExecuteAsync calls can run
    // concurrently (parallel tool_use blocks); a write clears any PRIOR unread receipt, matching "the last one".
    private readonly object _lastWriteLock = new();
    private FileWriteReceipt? _lastWrite;

    /// <summary>The receipt for the most recent <see cref="WriteTextFile"/> call, or null if none has run yet
    /// this process (or the last one was already undone). Read by <c>undo_last_file_write</c>.</summary>
    public FileWriteReceipt? LastWriteReceipt { get { lock (_lastWriteLock) return _lastWrite; } }

    /// <param name="startApps">
    /// Optional shared <see cref="Axon.Perception.StartAppsCatalog"/> so <see cref="LaunchApp"/> can open
    /// UWP/Store apps (Camera, Photos, Notion, …) by friendly name — which a plain ShellExecute cannot resolve.
    /// </param>
    public SystemActions(Axon.Perception.StartAppsCatalog? startApps = null) => _startApps = startApps;

    // ── FILE ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes <paramref name="content"/> as UTF-8 (no BOM) to <paramref name="path"/>, creating parent
    /// directories as needed. When <paramref name="overwrite"/> is false and the file already exists, the
    /// write is refused with an <see cref="IOException"/> rather than clobbering it.
    /// </summary>
    public FileActionResult WriteTextFile(string path, string content, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));
        content ??= string.Empty;

        bool previousExisted = File.Exists(path);
        if (!overwrite && previousExisted)
            throw new IOException($"File already exists and overwrite was not requested: '{path}'.");

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // W5 receipts: back up the PREVIOUS bytes before an approved overwrite, as a sibling file in the SAME
        // directory as the target — never widens the granted write scope (the enforcer already confined
        // `path` to a granted root; a sibling path resolves to that same root). A brand-new file needs no
        // backup — nothing existed to lose. Best-effort: if the backup copy itself fails (e.g. the source is
        // locked), the write is refused rather than proceeding un-backed-up — an approved "this file will be
        // backed up" confirmation must not silently become unreversible.
        string? backupPath = null;
        if (previousExisted)
        {
            backupPath = BackupSiblingPath(path);
            File.Copy(path, backupPath, overwrite: true);
        }

        File.WriteAllText(path, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        lock (_lastWriteLock)
            _lastWrite = new FileWriteReceipt(path, previousExisted, backupPath, DateTime.UtcNow);

        string detail = previousExisted
            ? $"Wrote {content.Length} chars (overwrote an existing file; a backup was kept — undo_last_file_write can restore it)."
            : $"Wrote {content.Length} chars (new file).";
        return new FileActionResult("write_file", path, backupPath, detail);
    }

    /// <summary>A sibling backup path for <paramref name="path"/> inside the SAME directory (never widens the
    /// granted write scope): "name.ext" → "name.ext.axon-bak-yyyyMMddHHmmssfff", collision-proofed with a
    /// numeric suffix in the (exceedingly unlikely) event two backups land in the same millisecond.</summary>
    private static string BackupSiblingPath(string path)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        string candidate = $"{path}.axon-bak-{stamp}";
        int suffix = 1;
        while (File.Exists(candidate))
            candidate = $"{path}.axon-bak-{stamp}-{++suffix}";
        return candidate;
    }

    /// <summary>
    /// Restores the most recent <see cref="WriteTextFile"/> overwrite from its backup (see
    /// <see cref="LastWriteReceipt"/>), then clears the receipt so a second call has nothing left to undo.
    /// When the last write CREATED a brand-new file (nothing existed before it), "undo" means removing what
    /// didn't exist before — sent to the Recycle Bin (recoverable), exactly like <see cref="DeleteToRecycleBin"/>.
    /// Throws if there is no pending receipt, or (for an overwrite) the backup file is missing (e.g. the user
    /// manually deleted it from disk).
    /// </summary>
    public FileActionResult UndoLastFileWrite()
    {
        FileWriteReceipt? receipt;
        lock (_lastWriteLock) { receipt = _lastWrite; _lastWrite = null; }

        if (receipt is null)
            throw new InvalidOperationException("There is no recent file write to undo.");

        if (!receipt.PreviousExisted)
        {
            DeleteToRecycleBin(receipt.Path);
            return new FileActionResult("undo_last_file_write", receipt.Path, null,
                "Undid the write by sending the new file to the Recycle Bin (it did not exist before that write).");
        }

        if (receipt.BackupPath is null || !File.Exists(receipt.BackupPath))
            throw new FileNotFoundException(
                $"The backup for the last write to '{receipt.Path}' is missing; cannot undo.", receipt.BackupPath);

        File.Copy(receipt.BackupPath, receipt.Path, overwrite: true);
        File.Delete(receipt.BackupPath);
        return new FileActionResult("undo_last_file_write", receipt.Path, null,
            "Restored the file to its content from before the last approved overwrite.");
    }

    /// <summary>Creates the directory <paramref name="path"/> (and any missing parents). Idempotent.</summary>
    public FileActionResult CreateDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        DirectoryInfo info = Directory.CreateDirectory(path);
        return new FileActionResult("create_directory", info.FullName, null,
            info.Exists ? "Directory ready." : "Directory created.");
    }

    /// <summary>
    /// Copies <paramref name="src"/> to <paramref name="dest"/>, creating the destination's parent
    /// directory as needed. Refuses to clobber an existing destination unless <paramref name="overwrite"/>.
    /// </summary>
    public FileActionResult CopyFile(string src, string dest, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(src))
            throw new ArgumentException("Source is required.", nameof(src));
        if (string.IsNullOrWhiteSpace(dest))
            throw new ArgumentException("Destination is required.", nameof(dest));
        if (!File.Exists(src))
            throw new FileNotFoundException($"Source file not found: '{src}'.", src);
        if (!overwrite && File.Exists(dest))
            throw new IOException($"Destination already exists and overwrite was not requested: '{dest}'.");

        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.Copy(src, dest, overwrite);
        return new FileActionResult("copy_file", src, dest, "Copied.");
    }

    /// <summary>
    /// Moves <paramref name="src"/> to <paramref name="dest"/>, creating the destination's parent
    /// directory as needed. Refuses to overwrite an existing destination.
    /// </summary>
    public FileActionResult MoveFile(string src, string dest)
    {
        if (string.IsNullOrWhiteSpace(src))
            throw new ArgumentException("Source is required.", nameof(src));
        if (string.IsNullOrWhiteSpace(dest))
            throw new ArgumentException("Destination is required.", nameof(dest));
        if (!File.Exists(src))
            throw new FileNotFoundException($"Source file not found: '{src}'.", src);
        if (File.Exists(dest))
            throw new IOException($"Destination already exists: '{dest}'. Move refused to avoid overwrite.");

        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.Move(src, dest, overwrite: false);
        return new FileActionResult("move_file", src, dest, "Moved.");
    }

    /// <summary>
    /// Renames the file at <paramref name="path"/> to <paramref name="newName"/> (a bare file name, not a
    /// path) in the same directory. Refuses a name containing a directory separator, and refuses to
    /// overwrite an existing sibling.
    /// </summary>
    public FileActionResult RenameFile(string path, string newName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("New name is required.", nameof(newName));
        if (newName.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0)
            throw new ArgumentException("New name must be a bare file name, not a path.", nameof(newName));
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("New name contains invalid file-name characters.", nameof(newName));
        if (!File.Exists(path))
            throw new FileNotFoundException($"File to rename not found: '{path}'.", path);

        string? dir = Path.GetDirectoryName(path);
        string dest = string.IsNullOrEmpty(dir) ? newName : Path.Combine(dir, newName);
        if (File.Exists(dest))
            throw new IOException($"A file named '{newName}' already exists. Rename refused to avoid overwrite.");

        File.Move(path, dest, overwrite: false);
        return new FileActionResult("rename_file", path, dest, $"Renamed to '{newName}'.");
    }

    /// <summary>
    /// Sends <paramref name="path"/> (a file or directory) to the Windows Recycle Bin — NEVER a permanent
    /// delete — so the action is recoverable. Prefers the managed
    /// <see cref="FileSystem.DeleteFile(string, UIOption, RecycleOption)"/> /
    /// <see cref="FileSystem.DeleteDirectory(string, UIOption, RecycleOption)"/> API; if those are
    /// unavailable at runtime, falls back to the shell <c>SHFileOperation</c> (FOF_ALLOWUNDO) P/Invoke.
    /// </summary>
    public FileActionResult DeleteToRecycleBin(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        bool isDir = Directory.Exists(path);
        bool isFile = File.Exists(path);
        if (!isDir && !isFile)
            throw new FileNotFoundException($"Nothing to delete at '{path}'.", path);

        try
        {
            // Managed recycle-bin delete (Microsoft.VisualBasic, part of the net8.0-windows shared
            // framework). OnlyErrorDialogs + SendToRecycleBin: no confirmation prompt, recoverable delete.
            if (isDir)
                FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
        catch (Exception ex) when (ex is TypeLoadException or TypeInitializationException
                                   or DllNotFoundException or MissingMethodException or PlatformNotSupportedException)
        {
            // The managed API is not present in this runtime: fall back to the shell P/Invoke, which is
            // also recoverable (FOF_ALLOWUNDO routes to the Recycle Bin).
            Win32Action.DeleteToRecycleBin(path);
        }

        return new FileActionResult("delete_file", path, null,
            $"Sent {(isDir ? "directory" : "file")} to the Recycle Bin (recoverable).");
    }

    // ── APP ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Launches an application by path or name, using the shell so PATH lookup, registered app names, and
    /// document associations all work. Optional <paramref name="args"/> are passed through.
    ///
    /// <para><b>Idempotent.</b> Before starting anything, it derives a process name from
    /// <paramref name="pathOrName"/> (strips any directory and the <c>.exe</c> extension) and checks whether
    /// a process of that name is already running. If one is, it does NOT start a second instance — it brings
    /// that process's main window to the foreground (best-effort, never throwing) and returns an
    /// "already running" result. Otherwise it launches the app and returns the spawned pid when the OS
    /// reports one. Passing <paramref name="args"/> always launches (the caller wants a fresh invocation
    /// with those arguments), since an already-running instance cannot adopt new command-line arguments.</para>
    /// </summary>
    public LaunchResult LaunchApp(string pathOrName, string? args = null)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
            throw new ArgumentException("App path or name is required.", nameof(pathOrName));

        // Only treat this as a "maybe already running" request when no args were supplied; with args the
        // caller wants a fresh invocation that an existing instance cannot satisfy.
        if (string.IsNullOrWhiteSpace(args))
        {
            string procName = DeriveProcessName(pathOrName);
            Process[] running = Array.Empty<Process>();
            try { running = Process.GetProcessesByName(procName); }
            catch { /* GetProcessesByName can throw on transient enumeration races; treat as none running */ }

            if (running.Length > 0)
            {
                int existingPid = running[0].Id;
                bool focused = false;
                try
                {
                    // Bring the first match that has a main window to the front; never throw on the attempt.
                    foreach (Process rp in running)
                    {
                        IntPtr h = IntPtr.Zero;
                        try { h = rp.MainWindowHandle; } catch { /* exited/protected: skip */ }
                        if (h != IntPtr.Zero && Win32Action.TryFocusWindow(h))
                        {
                            focused = true;
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (Process rp in running) rp.Dispose();
                }

                return new LaunchResult(existingPid, pathOrName,
                    focused
                        ? $"'{procName}' is already running (pid {existingPid}) — brought it to the front."
                        : $"'{procName}' is already running (pid {existingPid}); it has no foreground window to surface.");
            }
        }

        // Friendly-name → Start/UWP app resolution. A BARE name (no path / URL / ".exe") that matches an
        // installed Start-menu app launches via the apps folder — this is how UWP/Store apps (Camera, Photos,
        // Notion, …) open, which a plain ShellExecute on the name cannot do. Only when no explicit args were
        // given (args ⇒ a specific invocation, e.g. PowerShell with a command, which must ShellExecute directly).
        if (string.IsNullOrWhiteSpace(args) && !LooksLikePathOrUrl(pathOrName))
        {
            string? appId = _startApps?.ResolveAppId(pathOrName);
            if (!string.IsNullOrEmpty(appId))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"shell:AppsFolder\\{appId}",
                        UseShellExecute = true,
                    });
                    return new LaunchResult(null, pathOrName, $"Launched '{pathOrName}'.");
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Failed to launch '{pathOrName}': {ex.Message}", ex);
                }
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = pathOrName,
            Arguments = args ?? string.Empty,
            UseShellExecute = true, // shell launch: resolves names/associations, no console window
        };

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to launch '{pathOrName}': {ex.Message}", ex);
        }

        int? pid = null;
        try { pid = proc?.Id; } catch { /* the process may exit immediately (e.g. a doc opened in an existing app) */ }
        return new LaunchResult(pid, pathOrName,
            pid is { } p ? $"Launched (pid {p})." : "Launched (no process id reported; opened in an existing app).");
    }

    /// <summary>
    /// Derives a <see cref="Process.GetProcessesByName(string)"/>-style name (no directory, no extension)
    /// from a requested app path-or-name. "C:\\Program Files\\app.exe" → "app"; "Spotify" → "spotify";
    /// "notepad.exe" → "notepad". The result is lower-cased; GetProcessesByName is case-insensitive but a
    /// normalized form keeps the result text predictable.
    /// </summary>
    /// <summary>
    /// True if the launch target looks like a concrete path, URL/URI, or explicit executable (so it should
    /// ShellExecute as-is) rather than a bare friendly app name to resolve against the Start-apps catalog.
    /// A ':' covers drive paths ("C:\…"), URLs ("https://…"), and app URIs ("microsoft.windows.camera:").
    /// </summary>
    private static bool LooksLikePathOrUrl(string s) =>
        s.IndexOfAny(new[] { '\\', '/' }) >= 0 ||
        s.Contains(':') ||
        s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static string DeriveProcessName(string pathOrName)
    {
        string trimmed = pathOrName.Trim().Trim('"');
        string withoutDir;
        try { withoutDir = Path.GetFileName(trimmed); }
        catch { withoutDir = trimmed; } // invalid path chars in a bare name: use it as-is
        if (string.IsNullOrEmpty(withoutDir))
            withoutDir = trimmed;

        if (withoutDir.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            withoutDir = withoutDir[..^4];

        return withoutDir.ToLowerInvariant();
    }

    /// <summary>
    /// Closes an application identified by either a numeric pid or a process name (case-insensitive, with
    /// or without the .exe). Tries a graceful <see cref="Process.CloseMainWindow"/> first, then, after a
    /// short grace period, <see cref="Process.Kill(bool)"/> on the whole process tree. Access-denied on a
    /// protected process is swallowed per-process so one stubborn match never aborts the rest.
    /// </summary>
    public CloseAppResult CloseApp(string pidOrName)
    {
        if (string.IsNullOrWhiteSpace(pidOrName))
            throw new ArgumentException("Process id or name is required.", nameof(pidOrName));

        Process[] matches = ResolveProcesses(pidOrName);
        if (matches.Length == 0)
            throw new InvalidOperationException($"No running process matched '{pidOrName}'.");

        int gracefully = 0;
        int killed = 0;
        try
        {
            // First pass: ask each process to close its main window (lets it run save prompts).
            foreach (Process p in matches)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && p.CloseMainWindow())
                        gracefully++;
                }
                catch (Exception) { /* access denied / already exited: handled in the kill pass */ }
            }

            // Give the graceful closers a moment, then force-kill anything still alive.
            foreach (Process p in matches)
            {
                try
                {
                    if (!p.HasExited && !p.WaitForExit((int)CloseGrace.TotalMilliseconds))
                    {
                        p.Kill(entireProcessTree: true);
                        killed++;
                    }
                }
                catch (Exception)
                {
                    // Win32Exception (access denied / protected) or InvalidOperationException (already
                    // exited): never let a single stubborn process abort closing the rest.
                }
            }
        }
        finally
        {
            foreach (Process p in matches)
                p.Dispose();
        }

        return new CloseAppResult(matches.Length, gracefully, killed,
            $"Matched {matches.Length}; {gracefully} asked to close, {killed} force-killed.");
    }

    // ── WINDOW ──────────────────────────────────────────────────────────────────

    /// <summary>Brings the window with handle <paramref name="hwnd"/> to the foreground.</summary>
    public WindowActionResult FocusWindow(long hwnd)
    {
        Win32Action.FocusWindow(new IntPtr(hwnd));
        return new WindowActionResult("focus_window", hwnd, "Brought to foreground.");
    }

    /// <summary>Minimizes the window with handle <paramref name="hwnd"/>.</summary>
    public WindowActionResult MinimizeWindow(long hwnd)
    {
        Win32Action.MinimizeWindow(new IntPtr(hwnd));
        return new WindowActionResult("minimize_window", hwnd, "Minimized.");
    }

    /// <summary>Maximizes the window with handle <paramref name="hwnd"/>.</summary>
    public WindowActionResult MaximizeWindow(long hwnd)
    {
        Win32Action.MaximizeWindow(new IntPtr(hwnd));
        return new WindowActionResult("maximize_window", hwnd, "Maximized.");
    }

    /// <summary>Asks the window with handle <paramref name="hwnd"/> to close (WM_CLOSE, the title-bar X path).</summary>
    public WindowActionResult CloseWindow(long hwnd)
    {
        Win32Action.CloseWindow(new IntPtr(hwnd));
        return new WindowActionResult("close_window", hwnd, "Close requested (WM_CLOSE).");
    }

    // ── CLIPBOARD (STA) ──────────────────────────────────────────────────────────

    /// <summary>
    /// Places <paramref name="text"/> on the system clipboard. Clipboard access requires an STA thread, so
    /// the write is marshalled onto a dedicated single-threaded-apartment thread which is joined before
    /// returning (mirrors <c>PerceptionReads.ReadClipboard</c>). Throws if the write could not be completed.
    /// </summary>
    public void WriteClipboard(string text)
    {
        text ??= string.Empty;
        Exception? captured = null;
        bool completed = false;

        var staThread = new Thread(() =>
        {
            try
            {
                // SetText throws on an empty/null string, so clear instead when there is nothing to set.
                if (text.Length == 0)
                    System.Windows.Forms.Clipboard.Clear();
                else
                    // NOT SetText: that is a single OpenClipboard attempt and throws CLIPBRD_E_CANT_OPEN
                    // whenever another process (clipboard history, RDP, a paste in flight) briefly holds
                    // the clipboard lock — seen as an intermittent live failure. The retrying overload
                    // (10 tries x 50ms) is the documented cure; copy:true keeps data after Axon exits.
                    System.Windows.Forms.Clipboard.SetDataObject(text, true, 10, 50);
                completed = true;
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();

        if (!staThread.Join(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Writing the clipboard timed out (the clipboard owner did not release it).");
        if (!completed)
            throw new InvalidOperationException(
                $"Failed to write the clipboard: {captured?.Message ?? "unknown error"}", captured);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves a pid-or-name selector to the matching live processes. A purely numeric selector is taken
    /// as a pid; anything else is matched against process names (case-insensitive, trailing .exe stripped).
    /// </summary>
    private static Process[] ResolveProcesses(string pidOrName)
    {
        if (int.TryParse(pidOrName, out int pid))
        {
            try { return new[] { Process.GetProcessById(pid) }; }
            catch (ArgumentException) { return Array.Empty<Process>(); } // no such pid
        }

        string name = pidOrName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? pidOrName[..^4]
            : pidOrName;

        try { return Process.GetProcessesByName(name); }
        catch (Exception) { return Array.Empty<Process>(); }
    }
}
