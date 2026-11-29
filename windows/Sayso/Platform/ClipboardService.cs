using System.ComponentModel;
using System.Diagnostics;

namespace Sayso.Platform;

/// <summary>在 UI STA 线程复制、粘贴文字；剪贴板备份与恢复失败不影响文字交付。</summary>
internal static class ClipboardService
{
    public static Task<NativeClipboard.Version> Copy(string text) => NativeClipboard.WriteText(text);
    internal static Task<NativeClipboard.Snapshot> Snapshot(CancellationToken cancellation = default) => NativeClipboard.Capture(cancellation);

    public static async Task<string> ReadSelection(CancellationToken cancellation, ClipboardBackup? backup = null)
    {
        using var preparation = backup ?? ClipboardBackup.Start();
        using var original = preparation.TakeIfReady();
        cancellation.ThrowIfCancellationRequested();
        original?.ValidateForReplacement();
        var sequence = NativeMethods.GetClipboardSequenceNumber();
        NativeMethods.Chord(0x43);
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(20, cancellation);
            if (NativeMethods.GetClipboardSequenceNumber() == sequence) continue;
            var (text, copiedSequence) = await NativeClipboard.ReadText(cancellation);
            await TryRestore(original, copiedSequence);
            return text;
        }
        return "";
    }

    public static async Task<string> Insert(string text, nint destination, CancellationToken cancellation, ClipboardBackup? backup = null)
    {
        using var preparation = backup ?? ClipboardBackup.Start();
        cancellation.ThrowIfCancellationRequested();
        var canPaste = destination != 0 && (NativeMethods.GetForegroundWindow() == destination || NativeMethods.SetForegroundWindow(destination));
        if (canPaste)
        {
            await Task.Delay(80, cancellation);
            canPaste = NativeMethods.GetForegroundWindow() == destination;
        }
        // 最终交付不等待备份：没完成就取消；成功取得的快照会在写入锁内校验版本。
        using var original = preparation.TakeIfReady();
        var sequence = await NativeClipboard.WriteText(text, cancellation, original);
        if (!canPaste || NativeMethods.GetForegroundWindow() != destination) return "copiedToClipboard";
        if (!await NativeClipboard.IsCurrent(sequence, cancellation)) throw new InvalidOperationException("剪贴板已被其他复制操作更新，本次未粘贴。");
        NativeMethods.Chord(0x56);
        await Task.Delay(300);
        await TryRestore(original, sequence);
        return "inserted";
    }

    private static async Task TryRestore(NativeClipboard.Snapshot? snapshot, NativeClipboard.Version version)
    {
        if (snapshot is null) return;
        try { await snapshot.Restore(version); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            // 文字已交付，恢复原剪贴板失败不能再将本次操作报告为输入失败。
            Trace.TraceWarning("剪贴板恢复失败：{0}", error);
        }
    }
}
