using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Sayso.Platform;

namespace Sayso;

/// <summary>以真实混合格式、延迟格式和 WinUI 输入框验证剪贴板备份、粘贴与恢复。</summary>
internal static class ClipboardChecks
{
    internal static async Task MixedFormatsAndConcurrentCopy()
    {
        using var original = await ClipboardService.Snapshot();
        using var target = new InputTestWindow();
        var binary = RegisterClipboardFormatW("Sayso.Integration.Binary");
        var dropEffect = RegisterClipboardFormatW("Preferred DropEffect");
        if (binary == 0 || dropEffect == 0) throw new Win32Exception();
        var fileList = new byte[20 + Encoding.Unicode.GetByteCount(Environment.ProcessPath + "\0\0")];
        BitConverter.GetBytes(20).CopyTo(fileList, 0);
        BitConverter.GetBytes(1).CopyTo(fileList, 16);
        Encoding.Unicode.GetBytes(Environment.ProcessPath + "\0\0").CopyTo(fileList, 20);
        try
        {
            await OpenForCheck(target.Handle);
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception();
                SetUnrenderedFormat();
                SetBytes(13, Encoding.Unicode.GetBytes("原始文字 괜찮아\0"));
                SetBytes(15, fileList);
                SetBytes(binary, [0, 255, 128, 0, 17, 254, 1]);
                SetBytes(dropEffect, BitConverter.GetBytes(1u));
            }
            finally { CloseClipboard(); }
            var expected = new Dictionary<uint, byte[]>();
            foreach (var format in new[] { 13u, 15u, binary, dropEffect }) expected[format] = await ReadBytes(target.Handle, format);
            using (var saved = await ClipboardService.Snapshot())
            {
                var sequence = await ClipboardService.Copy("临时粘贴内容");
                if (!await saved.Restore(sequence)) throw new Exception("An owned clipboard snapshot was not restored.");
            }
            foreach (var entry in expected)
                if (!(await ReadBytes(target.Handle, entry.Key)).SequenceEqual(entry.Value)) throw new Exception($"Clipboard format 0x{entry.Key:X} changed during restoration.");

            using var previous = await ClipboardService.Snapshot();
            var ownedSequence = await ClipboardService.Copy("本次写入");
            await ClipboardService.Copy("用户随后复制的内容");
            if (await previous.Restore(ownedSequence) || (await NativeClipboard.ReadText()).Text != "用户随后复制的内容")
                throw new Exception("Restoring a stale snapshot overwrote a newer clipboard copy.");
        }
        finally { await original.Restore(); }
    }

    internal static async Task InsertOverBitmap()
    {
        using var original = await ClipboardService.Snapshot();
        using var target = new InputTestWindow();
        var input = target.Input;
        try
        {
            // 32 位 BI_BITFIELDS 图片与截图工具的剪贴板格式一致，不能依赖 Bitmap 转码。
            var bitmap = new byte[140];
            using (var writer = new BinaryWriter(new MemoryStream(bitmap)))
            {
                writer.Write(124); writer.Write(2); writer.Write(2);
                writer.Write((ushort)1); writer.Write((ushort)32);
                writer.Write(3); writer.Write(16);
                writer.Seek(40, SeekOrigin.Begin);
                writer.Write(0x00FF0000u); writer.Write(0x0000FF00u);
                writer.Write(0x000000FFu); writer.Write(0xFF000000u);
                writer.Write(0x73524742u);
                writer.Seek(124, SeekOrigin.Begin);
                foreach (var pixel in new[] { 0xFFFF0000u, 0xFF00FF00u, 0xFF0000FFu, 0xFFFFFFFFu }) writer.Write(pixel);
            }
            var handle = target.Handle;
            await OpenForCheck(handle);
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception();
                SetUnrenderedFormat();
                var memory = GlobalAlloc(2, (nuint)bitmap.Length);
                if (memory == 0) throw new Win32Exception();
                try
                {
                    var address = GlobalLock(memory);
                    if (address == 0) throw new Win32Exception();
                    try { Marshal.Copy(bitmap, 0, address, bitmap.Length); }
                    finally { GlobalUnlock(memory); }
                    if (SetClipboardData(17, memory) == 0) throw new Win32Exception();
                    memory = 0; // 成功后内存归系统剪贴板所有。
                }
                finally { if (memory != 0) GlobalFree(memory); }
            }
            finally { CloseClipboard(); }
            if (!IsClipboardFormatAvailable(2)) throw new Exception("Expected the system-derived Bitmap format.");

            await target.Show();
            using var backup = await ReadyBackup();
            var delivery = await ClipboardService.Insert("Sayso 输入检查 괜찮아", target.Handle, CancellationToken.None, backup);
            if (delivery != "inserted" || input.Text != "Sayso 输入检查 괜찮아") throw new Exception($"Paste failed: {delivery}, text={input.Text}");

            var actual = await ReadBytes(handle, 17);
            if (!actual.SequenceEqual(bitmap)) throw new Exception("Paste did not restore the original bitmap bytes.");
        }
        finally
        {
            await original.Restore();
        }
    }

    internal static async Task BackupFailureDoesNotBlockDelivery()
    {
        using var original = await ClipboardService.Snapshot();
        using var target = new InputTestWindow();
        try
        {
            await target.Show();
            const string text = "备份未完成仍可输入 🍎";
            await WithoutSnapshot(async backup =>
            {
                var delivery = await ClipboardService.Insert(text, target.Handle, CancellationToken.None, backup);
                if (delivery != "inserted" || target.Input.Text != text || (await NativeClipboard.ReadText()).Text != text)
                    throw new Exception("Snapshot failure blocked insertion or restored an incomplete snapshot.");
            });

            target.Input.SelectAll();
            await WithoutSnapshot(async backup =>
            {
                if (await ClipboardService.ReadSelection(CancellationToken.None, backup) != text)
                    throw new Exception("Snapshot failure blocked selection capture.");
            });

            await WithoutSnapshot(async backup =>
            {
                var delivery = await ClipboardService.Insert(text, 0, CancellationToken.None, backup);
                if (delivery != "copiedToClipboard" || (await NativeClipboard.ReadText()).Text != text)
                    throw new Exception("Snapshot failure blocked clipboard-only delivery.");
            });

            using var failed = new ClipboardBackup(Task.FromException<NativeClipboard.Snapshot?>(new Win32Exception(5)), new());
            if (await ClipboardService.Insert(text, 0, CancellationToken.None, failed) != "copiedToClipboard")
                throw new Exception("A failed backup blocked clipboard delivery.");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await ClipboardService.Insert("不应写入", target.Handle, cancelled.Token);
                throw new Exception("Cancellation was swallowed by clipboard preservation.");
            }
            catch (OperationCanceledException) { }
            if ((await NativeClipboard.ReadText()).Text != text)
                throw new Exception("A cancelled operation changed the clipboard.");
        }
        finally { await original.Restore(); }
    }

    internal static async Task PreparedBackupDoesNotRestoreStaleContents()
    {
        using var original = await ClipboardService.Snapshot();
        using var target = new InputTestWindow();
        try
        {
            await ClipboardService.Copy("录音开始时的剪贴板");
            using var backup = await ReadyBackup();
            await ClipboardService.Copy("翻译期间用户复制的新内容");
            await target.Show();
            const string text = "译文输入";
            var delivery = await ClipboardService.Insert(text, target.Handle, CancellationToken.None, backup);
            if (delivery != "inserted" || target.Input.Text != text || (await NativeClipboard.ReadText()).Text != text)
                throw new Exception("An outdated prepared snapshot overwrote the clipboard after insertion.");
        }
        finally { await original.Restore(); }
    }

    internal static async Task RestoreFailureDoesNotFailInsertion()
    {
        using var original = await ClipboardService.Snapshot();
        using var target = new InputTestWindow();
        using var release = new ManualResetEventSlim();
        Task? blocker = null;
        const string text = "恢复失败仍算输入成功";
        // 粘贴完成后由另一线程占用真实剪贴板，让恢复失败而不影响之前的写入和粘贴。
        target.Input.TextChanged += (_, _) =>
        {
            if (target.Input.Text != text || blocker is not null) return;
            blocker = Task.Run(() => HoldClipboard(release));
        };
        try
        {
            await ClipboardService.Copy("粘贴前的内容");
            using var backup = await ReadyBackup();
            await target.Show();
            var delivery = await ClipboardService.Insert(text, target.Handle, CancellationToken.None, backup);
            release.Set();
            if (blocker is null) throw new Exception("The paste did not reach the input window.");
            await blocker;
            if (delivery != "inserted" || target.Input.Text != text || (await NativeClipboard.ReadText()).Text != text)
                throw new Exception("Clipboard restoration failure changed the successful insertion result.");
        }
        finally
        {
            release.Set();
            if (blocker is not null) await blocker;
            await original.Restore();
        }
    }

    private static async Task<ClipboardBackup> ReadyBackup() =>
        new(Task.FromResult<NativeClipboard.Snapshot?>(await ClipboardService.Snapshot()), new());

    private static async Task WithoutSnapshot(Func<ClipboardBackup, Task> operation)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 阻止备份在交付前完成；交付必须独立完成，不能等待这项后台任务。
        var capture = Task.Run<NativeClipboard.Snapshot?>(async () =>
        {
            await release.Task;
            return await ClipboardService.Snapshot();
        });
        using var backup = new ClipboardBackup(capture, new());
        Task? delivery = null;
        try
        {
            delivery = operation(backup);
            await delivery.WaitAsync(TimeSpan.FromSeconds(3));
            if (capture.IsCompleted) throw new Exception("The clipboard backup finished before delivery.");
            var text = (await NativeClipboard.ReadText()).Text;
            release.SetResult();
            await capture;
            if ((await NativeClipboard.ReadText()).Text != text)
                throw new Exception("A late backup changed the clipboard after delivery.");
        }
        finally
        {
            release.TrySetResult();
            await capture;
            if (delivery is not null) await delivery;
        }
    }

    private static void HoldClipboard(ManualResetEventSlim release)
    {
        for (var attempt = 0; !OpenClipboard(0); attempt++)
        {
            if (attempt == 99) throw new Win32Exception();
            Thread.Sleep(10);
        }
        try
        {
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Clipboard check did not release its lock.");
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32", SetLastError = true)] private static extern bool OpenClipboard(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint memory);
    [DllImport("user32", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint memory);

    private static void SetUnrenderedFormat()
    {
        var format = RegisterClipboardFormatW("FileContents");
        if (format == 0) throw new Win32Exception();
        // 真实发布一个延迟格式，但所有者不提供数据，重现“可枚举却无句柄”的剪贴板。
        SetClipboardData(format, 0);
        if (GetClipboardData(format) != 0 || !IsClipboardFormatAvailable(format))
            throw new Exception("Expected an advertised clipboard format without a readable Win32 handle.");
    }

    private static void SetBytes(uint format, byte[] bytes)
    {
        var memory = GlobalAlloc(0x42, (nuint)bytes.Length);
        if (memory == 0) throw new Win32Exception();
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw new Win32Exception();
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (SetClipboardData(format, memory) == 0) throw new Win32Exception();
            memory = 0;
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    private static async Task<byte[]> ReadBytes(nint owner, uint format)
    {
        await OpenForCheck(owner);
        try
        {
            var memory = GetClipboardData(format);
            if (memory == 0) throw new Win32Exception();
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw new Win32Exception();
            try
            {
                var bytes = new byte[checked((int)GlobalSize(memory))];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    private static async Task OpenForCheck(nint owner)
    {
        // 验证端独立使用 Win32 读写；系统查看器也可能短暂持有这把跨进程锁。
        for (var attempt = 0; ; attempt++)
        {
            if (OpenClipboard(owner)) return;
            var error = Marshal.GetLastPInvokeError();
            if (error != 5 || attempt == 19) throw new Win32Exception(error);
            await Task.Delay(10);
        }
    }
}
