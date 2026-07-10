using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// W5 receipts: <see cref="SystemActions.WriteTextFile"/> backs up the previous bytes before an approved
/// overwrite (a sibling file in the SAME directory — never widens the granted write scope) and
/// <see cref="SystemActions.UndoLastFileWrite"/> reverses the SINGLE most-recent write. Also covers the
/// <see cref="UndoLastFileWriteTool"/> wrapper end to end.
///
/// <para><b>Safety discipline</b> (mirrors ActionToolTests): every test operates inside a fresh TEMP directory
/// deleted on dispose; the "undo of a new file" path sends to the Recycle Bin (recoverable) and only asserts
/// the original path is gone — it never inspects or empties the Recycle Bin.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SystemActionsReceiptTests : IDisposable
{
    private readonly SystemActions _actions = new();
    private readonly string _tempRoot;

    public SystemActionsReceiptTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "axon-receipt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private string TempPath(string name) => Path.Combine(_tempRoot, name);

    // ── WriteTextFile receipts ───────────────────────────────────────────────

    [Fact]
    public void NewFile_NoBackupTaken_ReceiptShowsPreviousExistedFalse()
    {
        string path = TempPath("fresh.txt");

        _actions.WriteTextFile(path, "hello", overwrite: false);

        FileWriteReceipt? receipt = _actions.LastWriteReceipt;
        Assert.NotNull(receipt);
        Assert.Equal(path, receipt!.Path);
        Assert.False(receipt.PreviousExisted);
        Assert.Null(receipt.BackupPath);

        // No stray backup file was created anywhere in the directory.
        Assert.Single(Directory.GetFiles(_tempRoot));
    }

    [Fact]
    public void Overwrite_TakesBackup_InTheSameDirectory_WithThePreviousContent()
    {
        string path = TempPath("existing.txt");
        File.WriteAllText(path, "original content");

        _actions.WriteTextFile(path, "replaced content", overwrite: true);

        FileWriteReceipt? receipt = _actions.LastWriteReceipt;
        Assert.NotNull(receipt);
        Assert.True(receipt!.PreviousExisted);
        Assert.NotNull(receipt.BackupPath);
        Assert.Equal(_tempRoot, Path.GetDirectoryName(receipt.BackupPath)); // sibling — same dir, never widens scope
        Assert.True(File.Exists(receipt.BackupPath));
        Assert.Equal("original content", File.ReadAllText(receipt.BackupPath));
        Assert.Equal("replaced content", File.ReadAllText(path)); // the live file already shows the new content
    }

    // ── UndoLastFileWrite ─────────────────────────────────────────────────────

    [Fact]
    public void Undo_AfterOverwrite_RestoresOriginalContent_AndRemovesTheBackup()
    {
        string path = TempPath("doc.txt");
        File.WriteAllText(path, "v1");
        _actions.WriteTextFile(path, "v2", overwrite: true);
        string backupPath = _actions.LastWriteReceipt!.BackupPath!;
        Assert.True(File.Exists(backupPath));

        FileActionResult r = _actions.UndoLastFileWrite();

        Assert.Equal("undo_last_file_write", r.Action);
        Assert.Equal("v1", File.ReadAllText(path));      // restored
        Assert.False(File.Exists(backupPath));            // backup consumed, not left dangling
        Assert.Null(_actions.LastWriteReceipt);            // receipt cleared — nothing left to undo
    }

    [Fact]
    public void Undo_AfterNewFileWrite_SendsTheFileToTheRecycleBin()
    {
        string path = TempPath("brand-new.txt");
        _actions.WriteTextFile(path, "content", overwrite: false);
        Assert.True(File.Exists(path));

        FileActionResult r = _actions.UndoLastFileWrite();

        Assert.Equal("undo_last_file_write", r.Action);
        Assert.False(File.Exists(path)); // gone from its original location (Recycle Bin — never inspected here)
        Assert.Null(_actions.LastWriteReceipt);
    }

    [Fact]
    public void Undo_WithNoPriorWrite_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => _actions.UndoLastFileWrite());
    }

    [Fact]
    public void Undo_CalledTwice_SecondCallThrows_NothingLeftToUndo()
    {
        string path = TempPath("once.txt");
        _actions.WriteTextFile(path, "x", overwrite: false);

        _actions.UndoLastFileWrite();

        Assert.Throws<InvalidOperationException>(() => _actions.UndoLastFileWrite());
    }

    [Fact]
    public void Undo_WhenBackupFileWasManuallyDeleted_ThrowsFileNotFound()
    {
        string path = TempPath("gone-backup.txt");
        File.WriteAllText(path, "v1");
        _actions.WriteTextFile(path, "v2", overwrite: true);
        File.Delete(_actions.LastWriteReceipt!.BackupPath!); // simulate the user manually clearing the backup

        Assert.Throws<FileNotFoundException>(() => _actions.UndoLastFileWrite());
    }

    [Fact]
    public void SecondWrite_ReplacesTheReceipt_OnlyTheMostRecentIsUndoable()
    {
        string first = TempPath("first.txt");
        string second = TempPath("second.txt");
        File.WriteAllText(first, "f1");
        File.WriteAllText(second, "s1");

        _actions.WriteTextFile(first, "f2", overwrite: true);
        _actions.WriteTextFile(second, "s2", overwrite: true); // supersedes the first receipt

        _actions.UndoLastFileWrite();

        Assert.Equal("f2", File.ReadAllText(first));  // untouched — only the LAST write is reversed
        Assert.Equal("s1", File.ReadAllText(second));  // restored
    }

    // ── UndoLastFileWriteTool (the ITool wrapper) ────────────────────────────

    private static JsonElement Input(object obj) => JsonSerializer.SerializeToElement(obj);

    [Fact]
    public async Task UndoLastFileWriteTool_RestoresThroughTheToolLayer()
    {
        string[] roots = { _tempRoot };
        var writeTool = new WriteFileTool(_actions, roots);
        var undoTool = new UndoLastFileWriteTool(_actions, roots);
        string path = TempPath("via-tool.txt");
        File.WriteAllText(path, "before");

        ToolResult write = await writeTool.ExecuteAsync("w1", Input(new { path, content = "after", overwrite = true }));
        Assert.False(write.IsError);

        ToolResult undo = await undoTool.ExecuteAsync("u1", Input(new { }));

        Assert.False(undo.IsError);
        Assert.Equal("before", File.ReadAllText(path));
    }

    [Fact]
    public async Task UndoLastFileWriteTool_NoPriorWrite_ReturnsErrorResult_NeverThrows()
    {
        var undoTool = new UndoLastFileWriteTool(_actions, new[] { _tempRoot });

        ToolResult result = await undoTool.ExecuteAsync("u1", Input(new { }));

        Assert.True(result.IsError);
        Assert.Contains("undo_last_file_write failed", result.Content);
    }

    [Fact]
    public void UndoLastFileWriteTool_IsNotConfirmationGated_AnExplicitUndoRequestIsTheAuthorization()
    {
        var undoTool = new UndoLastFileWriteTool(_actions, new[] { _tempRoot });
        Assert.False(undoTool.Descriptor.Scope.RequiresConfirmation);
    }
}
