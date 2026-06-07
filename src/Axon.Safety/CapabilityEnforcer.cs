using System.Text.Json;
using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// Layer 1 of the §12 safety substrate (AXON_PRD.md): least-privilege capability enforcement.
///
/// <para>A tool declares exactly what it may touch via its <see cref="CapabilityScope"/>; this
/// enforcer grants only that, never by trust. It enforces two distinct properties:</para>
///
/// <list type="number">
///   <item><b>Path confinement</b> (<see cref="EnsureWithinScope"/>, call time). Every path-like
///   argument a tool is invoked with must resolve, after normalization, to a location <em>inside</em>
///   one of the tool's declared filesystem roots. A read tool given a path outside its
///   <see cref="CapabilityScope.FsRead"/> roots — or any path at all when it declares no write roots
///   but the argument is a write target — is rejected with <see cref="ScopeViolationException"/>.
///   Read-only tools declare an empty <see cref="CapabilityScope.FsWrite"/>, so any write argument is
///   out of scope by construction.</item>
///
///   <item><b>Least-privilege consistency</b> (<see cref="EnsureScopeConsistent"/>, registration
///   time). A tool's declared scope must be consistent with its tier. A
///   <see cref="ToolTier.ReadOnlyPerception"/> tool that asks for write/network/money capability it
///   has no business holding is rejected on sight — the analog of a music/perception skill that
///   requests an email or network scope being refused at registration rather than at call time.</item>
/// </list>
///
/// <para><b>M1 path-matching model.</b> Containment uses normalized <em>directory-prefix</em> matching,
/// not glob expansion. A declared root is canonicalized with <see cref="Path.GetFullPath(string)"/> and
/// the candidate path must be that root, or lie strictly beneath it on a directory boundary. This is
/// deliberately the safe subset: it cannot be tricked by a sibling whose name merely shares the root's
/// prefix (e.g. <c>C:\data-evil</c> is not inside <c>C:\data</c>), and it resolves <c>..</c> traversal
/// before comparing, so <c>C:\data\..\Windows</c> cannot escape the <c>C:\data</c> root. A trailing
/// <c>**</c> or <c>*</c> on a declared root is tolerated and treated as "this directory and below",
/// which is exactly what directory-prefix matching already provides; no other glob metacharacters are
/// interpreted in M1.</para>
///
/// <para>The enforcer holds no mutable state and is safe to share across threads.</para>
/// </summary>
public sealed class CapabilityEnforcer : ICapabilityEnforcer
{
    /// <summary>
    /// JSON property names treated as a <em>read</em> path argument. Matched case-insensitively. Kept
    /// deliberately small and explicit so we never silently confine an unrelated string field.
    /// </summary>
    private static readonly string[] ReadPathFieldNames =
    {
        "path", "root", "file", "filepath", "filename", "dir", "directory", "folder", "source", "src",
    };

    /// <summary>
    /// JSON property names treated as a <em>write</em> path argument (a place the tool intends to
    /// create/modify). A tool that carries one of these but declares no <see cref="CapabilityScope.FsWrite"/>
    /// root is attempting a write it was never granted, and is rejected.
    /// </summary>
    private static readonly string[] WritePathFieldNames =
    {
        "writepath", "outputpath", "outpath", "output", "destination", "dest", "target", "savepath", "saveto",
    };

    /// <inheritdoc />
    /// <remarks>
    /// Fail-closed: any path-like argument that does not provably resolve inside a declared root throws.
    /// A tool that declares no filesystem roots at all and is handed no path arguments passes trivially
    /// (it touches no files); a tool handed a path argument while declaring no matching roots is denied.
    /// </remarks>
    public void EnsureWithinScope(ToolDescriptor tool, JsonElement input)
    {
        ArgumentNullException.ThrowIfNull(tool);

        CapabilityScope scope = tool.Scope;

        // Walk the (possibly nested) input object once, classifying each string leaf as a read- or
        // write-path argument by its property name. Confinement is checked per argument as we go.
        InspectElement(tool, scope, input, depth: 0);
    }

    /// <summary>
    /// Registration-time least-privilege check. Throws <see cref="ScopeViolationException"/> if a tool's
    /// declared scope claims more authority than its tier permits.
    ///
    /// <para>For M1 the enforced rule is on the perception tier: a
    /// <see cref="ToolTier.ReadOnlyPerception"/> tool must be exactly that — read-only. It may not
    /// declare any <see cref="CapabilityScope.FsWrite"/> root, any <see cref="CapabilityScope.NetHosts"/>
    /// host, set <see cref="CapabilityScope.SpendsMoney"/>, or require a confirmation gate
    /// (<see cref="CapabilityScope.RequiresConfirmation"/>), because a read-only perception tool has no
    /// consequence that could need one. A music/perception-style tool that smuggles in an email/network
    /// or spend scope is therefore refused before it can ever be invoked.</para>
    /// </summary>
    public void EnsureScopeConsistent(ToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        if (tool.Tier != ToolTier.ReadOnlyPerception)
            return; // Higher tiers are permitted to hold dangerous scope; their gates live elsewhere.

        CapabilityScope scope = tool.Scope;
        var offenders = new List<string>(4);

        if (scope.FsWrite.Count > 0)
            offenders.Add($"FsWrite=[{string.Join(", ", scope.FsWrite)}]");
        if (scope.NetHosts.Count > 0)
            offenders.Add($"NetHosts=[{string.Join(", ", scope.NetHosts)}]");
        if (scope.SpendsMoney)
            offenders.Add("SpendsMoney=true");
        if (scope.RequiresConfirmation)
            offenders.Add("RequiresConfirmation=true");

        if (offenders.Count > 0)
        {
            throw new ScopeViolationException(
                $"Tool '{tool.Name}' is declared at tier {nameof(ToolTier.ReadOnlyPerception)} but its scope " +
                $"requests capabilities a read-only perception tool may not hold: {string.Join("; ", offenders)}. " +
                "Least-privilege: re-tier the tool or strip the extra capability.");
        }
    }

    /// <summary>
    /// Recursively classifies string leaves of <paramref name="element"/> by property name and confines
    /// each path-like value to the tool's declared scope. Depth is bounded so a hostile, deeply-nested
    /// or self-referential schema cannot exhaust the stack.
    /// </summary>
    private static void InspectElement(ToolDescriptor tool, CapabilityScope scope, JsonElement element, int depth)
    {
        const int MaxDepth = 32;
        if (depth > MaxDepth)
            return;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                        CheckNamedString(tool, scope, property.Name, property.Value.GetString());
                    else
                        InspectElement(tool, scope, property.Value, depth + 1);
                }
                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    InspectElement(tool, scope, item, depth + 1);
                break;

            // Scalars at the root (or bare strings with no property name) carry no field semantics,
            // so there is nothing to confine — confinement is keyed off the field name.
            default:
                break;
        }
    }

    /// <summary>
    /// Applies the scope rules to a single named string value:
    /// a write-path field requires a matching <see cref="CapabilityScope.FsWrite"/> root;
    /// a read-path field requires a matching <see cref="CapabilityScope.FsRead"/> (or, since reads are
    /// implied by writes, <see cref="CapabilityScope.FsWrite"/>) root.
    /// </summary>
    private static void CheckNamedString(ToolDescriptor tool, CapabilityScope scope, string fieldName, string? value)
    {
        if (IsWritePathField(fieldName))
        {
            // A write target is only legitimate if the tool was granted a write root that contains it.
            // Read-only tools declare an empty FsWrite, so this branch always denies them.
            if (scope.FsWrite.Count == 0)
            {
                throw new ScopeViolationException(
                    $"Tool '{tool.Name}' carries write-target argument '{fieldName}' but declares no FsWrite scope. " +
                    "A tool with no write capability may not carry a write.");
            }

            RequireContained(tool, fieldName, value, scope.FsWrite, "FsWrite");
            return;
        }

        if (IsReadPathField(fieldName))
        {
            if (scope.FsRead.Count == 0 && scope.FsWrite.Count == 0)
            {
                throw new ScopeViolationException(
                    $"Tool '{tool.Name}' carries path argument '{fieldName}' but declares no FsRead scope. " +
                    "A tool with no filesystem capability may not carry a path.");
            }

            // A write root implicitly grants read of the same location, so accept containment in either.
            var allowed = new List<string>(scope.FsRead.Count + scope.FsWrite.Count);
            allowed.AddRange(scope.FsRead);
            allowed.AddRange(scope.FsWrite);
            RequireContained(tool, fieldName, value, allowed, "FsRead");
        }

        // A string field whose name is not a recognized path field is not confined: it is ordinary data
        // (a query, a window title, ...), and silently confining it would be both wrong and surprising.
    }

    /// <summary>
    /// Throws unless <paramref name="value"/> normalizes to a path contained in one of
    /// <paramref name="allowedRoots"/>. A null/empty/whitespace value, or one that cannot be normalized
    /// to an absolute path, is itself a violation (fail-closed — we never silently skip a path argument).
    /// </summary>
    private static void RequireContained(
        ToolDescriptor tool, string fieldName, string? value, IReadOnlyList<string> allowedRoots, string scopeLabel)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ScopeViolationException(
                $"Tool '{tool.Name}' path argument '{fieldName}' is empty; cannot confine an empty path.");
        }

        string candidate;
        try
        {
            candidate = NormalizeFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ScopeViolationException(
                $"Tool '{tool.Name}' path argument '{fieldName}'='{value}' is not a valid path and cannot be confined.");
        }

        foreach (string root in allowedRoots)
        {
            if (IsPathContained(candidate, root))
                return;
        }

        throw new ScopeViolationException(
            $"Tool '{tool.Name}' path argument '{fieldName}'='{value}' (resolved '{candidate}') is outside the " +
            $"declared {scopeLabel} scope [{string.Join(", ", allowedRoots)}].");
    }

    /// <summary>
    /// Normalizes a path to an absolute, canonical form: trailing directory separators are stripped and
    /// <c>..</c>/<c>.</c> segments resolved via <see cref="Path.GetFullPath(string)"/>. Relative paths are
    /// resolved against the current directory, which on the safe side means they will almost never land
    /// inside an absolute declared root and so will be rejected — exactly the conservative behavior we want.
    /// </summary>
    private static string NormalizeFullPath(string path)
    {
        string full = Path.GetFullPath(path);
        return TrimTrailingSeparators(full);
    }

    /// <summary>
    /// Directory-prefix containment with boundary safety. Returns true iff <paramref name="candidate"/>
    /// is the (normalized) root itself or lies strictly beneath it on a directory boundary. A trailing
    /// <c>*</c>/<c>**</c> glob on the declared root is tolerated and stripped before comparison (M1 treats
    /// it as "this directory and below", which prefix matching already enforces).
    /// </summary>
    private static bool IsPathContained(string candidate, string declaredRoot)
    {
        if (string.IsNullOrWhiteSpace(declaredRoot))
            return false;

        string rootSpec = StripTrailingGlob(declaredRoot);
        if (string.IsNullOrWhiteSpace(rootSpec))
            return false;

        string root;
        try
        {
            root = NormalizeFullPath(rootSpec);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed declared root cannot contain anything; fail closed rather than throw here so a
            // single bad root does not mask a legitimate containment in a sibling root.
            return false;
        }

        // Exact match (the candidate IS the root directory/file).
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return true;

        // Strict descendant: candidate must start with root + separator. Anchoring on the separator is
        // what prevents the classic prefix-confusion escape where "C:\data-evil" appears to start with
        // "C:\data". A bare drive root normalizes WITH a trailing separator ("D:\"), so we must not append
        // a second one — otherwise "D:\foo" would be compared against "D:\\" and never match. Append the
        // separator only when the normalized root does not already end with one.
        char sep = Path.DirectorySeparatorChar;
        string rootWithSep = root.EndsWith(sep) ? root : root + sep;
        return candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes a single trailing <c>**</c> or <c>*</c> segment (and its separator) from a root spec.</summary>
    private static string StripTrailingGlob(string root)
    {
        string trimmed = root.Trim();

        // Normalize the separator family so a forward-slash glob on Windows is handled too.
        if (trimmed.EndsWith("**", StringComparison.Ordinal))
            trimmed = trimmed[..^2];
        else if (trimmed.EndsWith("*", StringComparison.Ordinal))
            trimmed = trimmed[..^1];

        return TrimTrailingSeparators(trimmed);
    }

    /// <summary>Strips trailing <c>\</c> and <c>/</c> separators, but preserves a root like <c>C:\</c>.</summary>
    private static string TrimTrailingSeparators(string path)
    {
        // Don't trim a drive root ("C:\") down to "C:", which would change its meaning.
        if (path.Length <= 3 && path.Length >= 2 && path[1] == ':')
            return path;

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsReadPathField(string fieldName) =>
        Array.Exists(ReadPathFieldNames, n => string.Equals(n, fieldName, StringComparison.OrdinalIgnoreCase));

    private static bool IsWritePathField(string fieldName) =>
        Array.Exists(WritePathFieldNames, n => string.Equals(n, fieldName, StringComparison.OrdinalIgnoreCase));
}
