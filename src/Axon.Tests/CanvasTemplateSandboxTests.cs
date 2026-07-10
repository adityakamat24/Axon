using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W11 §12 CSP hardening of <see cref="CanvasTemplate.Build"/>: the model-authored fragment (script
/// tags included) no longer executes in the TOP-LEVEL WebView2 document. It renders inside a
/// <c>sandbox="allow-scripts"</c> iframe under a <c>default-src 'none'</c> CSP (the same mechanism
/// <c>CanvasTemplateSpec.BuildAppMode</c> uses for app-mode boards), with the click-to-ask bridge relayed
/// through <c>window.parent.postMessage</c> to a top-level forwarder that alone still calls
/// <c>window.chrome.webview.postMessage</c>.
///
/// <para><b>Note on <c>CanvasTemplateTests.cs</c>:</b> several PRE-EXISTING assertions in that shared file
/// (not touched here, per this wave's file-ownership rules) assert the model fragment appears as LITERAL,
/// unescaped HTML directly in <c>Build</c>'s return value (e.g. <c>Assert.Contains("&lt;article class=\"ax-card\"&gt;hi&lt;/article&gt;", html)</c>)
/// and that <c>BuildShellInner</c>'s raw output is byte-identical to what <c>Build</c> embeds. Both are now
/// FALSE BY DESIGN — the whole point of this change is that the fragment is no longer live, unescaped markup
/// in the top-level document. Those specific assertions are expected to start failing and need updating by
/// whoever owns that file next; this file pins the NEW, intentional contract instead.</para>
/// </summary>
public sealed class CanvasTemplateSandboxTests
{
    [Fact]
    public void Build_WrapsFragmentInSandboxedIframe_WithStrictCsp()
    {
        string html = CanvasTemplate.Build("Board", "<div class=\"ax-card\">hi</div>");

        Assert.Contains("sandbox=\"allow-scripts\"", html, StringComparison.Ordinal);
        Assert.Contains("srcdoc=\"", html, StringComparison.Ordinal);
        Assert.Contains("Content-Security-Policy", html, StringComparison.Ordinal);
        Assert.Contains("default-src &#39;none&#39;", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_FragmentIsNotLiveInTheTopLevelDocument()
    {
        // A distinctive script the fragment carries — if the CSP/sandbox rework regressed to injecting the
        // fragment straight into the top-level document (the pre-fix behavior), this EXACT raw tag would
        // appear verbatim in the output.
        string marker = "AX_CANVAS_SANDBOX_MARKER_" + Guid.NewGuid().ToString("N");
        string fragment = $"<div class=\"ax-card\">hi</div><script>window.{marker}=1;</script>";
        string html = CanvasTemplate.Build("Board", fragment);

        // The raw, unescaped script tag must NOT appear as live top-level markup.
        Assert.DoesNotContain($"<script>window.{marker}=1;</script>", html, StringComparison.Ordinal);
        // But its HTML-entity-encoded form (inside the iframe's srcdoc attribute) is present — the fragment
        // still reaches the page, just confined to the sandboxed iframe rather than executing at top level.
        Assert.Contains(marker, html, StringComparison.Ordinal); // the marker text itself survives encoding
        Assert.Contains("&lt;script&gt;", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_BridgeRelayJs_IsPresent_AndOnlyForwarderTouchesRealWebview()
    {
        string html = CanvasTemplate.Build("Board", "<button data-ask=\"hi\">Ask</button>");

        // The iframe-side relay posts to window.parent (never window.chrome.webview directly).
        Assert.Contains("window.parent.postMessage", html, StringComparison.Ordinal);
        Assert.Contains("axAsk", html, StringComparison.Ordinal);
        // The host-side forwarder is the sole caller of the real bridge.
        Assert.Contains("chrome.webview.postMessage", html, StringComparison.Ordinal);
        Assert.Contains("ax-legacy-frame", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ResizeReporting_IsPresent_ForContentThatOutgrowsTheDefaultHeight()
    {
        string html = CanvasTemplate.Build("Board", "<p>x</p>");
        Assert.Contains("axSize", html, StringComparison.Ordinal);
        Assert.Contains("scrollHeight", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_StillDefaultsToOpsTheme_OnTopLevelBody()
    {
        string html = CanvasTemplate.Build("Board", "<p>x</p>");
        Assert.Contains("<body class=\"ax-theme-ops\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_StillEncodesTitle_InTopLevelHead()
    {
        string html = CanvasTemplate.Build("Tom & Jerry", "<p>x</p>");
        Assert.Contains("<title>Tom &amp; Jerry</title>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildShellInnerSandboxed_ProducesTheSameIframeShapeThatBuildEmbeds()
    {
        string inner = CanvasTemplate.BuildShellInnerSandboxed("Board", "<div class=\"ax-card\">x</div>");
        string full = CanvasTemplate.Build("Board", "<div class=\"ax-card\">x</div>");

        Assert.Contains("<div class=\"ax-shell\">" + inner + "</div>", full, StringComparison.Ordinal);
        Assert.Contains("sandbox=\"allow-scripts\"", inner, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_TopLevelScript_StillDefinesAxUpdate_ForTheMorphPath()
    {
        // The morph path (CanvasWindow.xaml.cs) unconditionally calls axUpdate(...) on the live page for a
        // legacy-board refresh; it must still exist at the top level or that call throws.
        string html = CanvasTemplate.Build("Board", "<p>x</p>");
        Assert.Contains("window.axUpdate", html, StringComparison.Ordinal);
    }
}
