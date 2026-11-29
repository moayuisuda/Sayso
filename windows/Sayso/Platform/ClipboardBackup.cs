using System.Diagnostics;

namespace Sayso.Platform;

/// <summary>提前准备剪贴板快照；交付文字时只取已完成的结果，不等待后台备份。</summary>
internal sealed class ClipboardBackup(Task<NativeClipboard.Snapshot?> capture, CancellationTokenSource cancellation) : IDisposable
{
    private bool transferred;
    private int disposed;

    internal static ClipboardBackup Start()
    {
        var cancellation = new CancellationTokenSource();
        var capture = Task.Run<NativeClipboard.Snapshot?>(async () =>
        {
            try { return await NativeClipboard.Capture(cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        });
        return new(capture, cancellation);
    }

    internal NativeClipboard.Snapshot? TakeIfReady()
    {
        try
        {
            if (!capture.IsCompletedSuccessfully) return null;
            transferred = true;
            return capture.Result;
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        cancellation.Cancel();
        _ = Release();
    }

    private async Task Release()
    {
        try
        {
            var snapshot = await capture.ConfigureAwait(false);
            // 写入开始后才完成的备份只能释放，不能再恢复到剪贴板。
            if (!transferred) snapshot?.Dispose();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("剪贴板备份失败：{0}", error); }
        finally { cancellation.Dispose(); }
    }
}
