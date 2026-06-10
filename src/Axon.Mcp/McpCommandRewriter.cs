namespace Axon.Mcp;

/// <summary>
/// Pure static Windows hardening for MCP server process launch commands.
///
/// <para><b>Why this exists.</b>  On Windows, package-manager shims like <c>npx</c>, <c>uvx</c>,
/// <c>pnpx</c>, and <c>bunx</c> are NOT real executables — they are <c>.cmd</c> batch scripts
/// installed by npm/uv/pnpm/bun.  When .NET's <c>Process</c> creates a child with
/// <c>UseShellExecute=false</c> (which we need for explicit env + stdio pipes), Windows looks only
/// for <c>.exe</c> files on <c>PATH</c>.  A bare <c>npx</c> → "The system cannot find the file
/// specified" (Win32 ERROR_FILE_NOT_FOUND, surfaced as ENOENT in Node).  The fix is to run through
/// <c>cmd.exe /c &lt;original command&gt; [args...]</c>, which invokes the CMD file-association
/// extension search (.CMD, .BAT, .COM, .EXE) exactly as an interactive shell would.</para>
///
/// <para><b>Absolute .exe paths pass through unchanged</b> — they are real executables and need no
/// wrapping.</para>
///
/// <para>This is a pure static transformation with no I/O, so it is trivially unit-testable without
/// a real process.</para>
/// </summary>
public static class McpCommandRewriter
{
    // The well-known package-manager shim names that are .cmd scripts on Windows.
    private static readonly HashSet<string> CmdShims = new(StringComparer.OrdinalIgnoreCase)
    {
        "npx", "uvx", "pnpx", "bunx",
        // Common variations sometimes used in mcp.json configs:
        "npm", "yarn", "pnpm", "bun",
    };

    /// <summary>
    /// Rewrites <paramref name="command"/> + <paramref name="args"/> so they are safe to launch via
    /// <c>Process</c> with <c>UseShellExecute=false</c> on Windows.
    ///
    /// <para>Rules (applied in order, first match wins):</para>
    /// <list type="number">
    ///   <item>If the command base name (without extension) is a known shim (<c>npx</c>, <c>uvx</c>,
    ///         etc.) → rewrite to <c>cmd.exe /c &lt;command&gt; [args]</c>.</item>
    ///   <item>If the command ends with <c>.cmd</c> or <c>.bat</c> (case-insensitive) → same rewrite.</item>
    ///   <item>Otherwise → pass through unchanged (absolute .exe, python, node, etc.).</item>
    /// </list>
    /// </summary>
    /// <param name="command">The original command string from mcp.json (e.g. "npx", "python", "C:\tools\server.exe").</param>
    /// <param name="args">The original argument list. Must not be null.</param>
    /// <param name="rewrittenCommand">
    ///   On return: either <c>cmd.exe</c> (rewritten) or the original <paramref name="command"/> (pass-through).
    /// </param>
    /// <param name="rewrittenArgs">
    ///   On return: either <c>["/c", command, ...args]</c> (rewritten) or the original <paramref name="args"/>
    ///   (pass-through).
    /// </param>
    public static void Rewrite(
        string command,
        IReadOnlyList<string> args,
        out string rewrittenCommand,
        out IReadOnlyList<string> rewrittenArgs)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(args);

        if (NeedsRewrite(command))
        {
            rewrittenCommand = "cmd.exe";
            var newArgs = new List<string>(args.Count + 2) { "/c", command };
            newArgs.AddRange(args);
            rewrittenArgs = newArgs;
        }
        else
        {
            rewrittenCommand = command;
            rewrittenArgs = args;
        }
    }

    /// <summary>Returns true if this command requires the cmd.exe wrapper on Windows.</summary>
    internal static bool NeedsRewrite(string command)
    {
        // Extract the file name portion (handles both "npx" and "C:\path\to\npx")
        string baseName;
        try { baseName = Path.GetFileNameWithoutExtension(command); }
        catch { baseName = command; }

        // Rule 1: known shim base names
        if (CmdShims.Contains(baseName))
            return true;

        // Rule 2: explicit .cmd / .bat extension
        string? ext = null;
        try { ext = Path.GetExtension(command); }
        catch { /* ignore */ }

        if (!string.IsNullOrEmpty(ext) &&
            (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }
}
