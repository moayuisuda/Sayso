using System.Diagnostics;
using System.Collections.Concurrent;
using System.Speech.Synthesis;
using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Sayso.Interop;

namespace Sayso.Platform;

internal sealed class WindowsPlatform(DispatcherQueue dispatcher) : IDisposable
{
    private readonly SpeechSynthesizer speech = new();
    private readonly object speechLock = new();
    private AudioRecorder? audio;
    private ClipboardBackup? clipboardBackup;
    public float AudioLevel => audio?.Level ?? 0;
    private readonly ConcurrentDictionary<ulong, CancellationTokenSource> operations = new();
    public event Action<string, JsonNode?>? Changed;
    public CoreClient Core { private get; set; } = null!;

    public JsonNode? Handle(string method, JsonNode? args)
    {
        switch (method)
        {
            case "asyncPlatform": BeginOperation(args!); return null;
            case "cancelPlatform":
                if (operations.TryGetValue(args!.GetValue<ulong>(), out var cancelled)) cancelled.Cancel();
                return null;
            case "startAudio":
                audio ??= new AudioRecorder(Core.PushAudio);
                audio.Start();
                // 与识别、翻译并行准备；译文交付时不再等待剪贴板备份。
                Interlocked.Exchange(ref clipboardBackup, ClipboardBackup.Start())?.Dispose();
                return null;
            case "stopAudio": audio?.Stop(); return null;
            case "frontmostApp":
                var window = NativeMethods.GetForegroundWindow();
                if (window == 0 || NativeMethods.GetWindowThreadProcessId(window, out var process) == 0) return null;
                // 写入目标也可以是 Sayso 设置窗口。应用列表和焦点广播各自排除 Sayso。
                using (var target = Process.GetProcessById((int)process))
                    return new JsonObject { ["id"] = window.ToInt64().ToString(), ["name"] = target.ProcessName };
            case "runningApps":
                return new JsonArray(RunningApplications.Names().Select(name => (JsonNode)CreateAppInfo(name)).ToArray());
            case "copyText": return OnUI(async () => { await ClipboardService.Copy(args!.GetValue<string>()); return null; }).GetAwaiter().GetResult();
            case "openUrl": Open(args!.GetValue<string>()); return null;
            case "speak":
                Speak(args!["text"]!.GetValue<string>(), args["language"]!.GetValue<string>(), args["rate"]!.GetValue<float>());
                return null;
            case "stopSpeaking": lock (speechLock) speech.SpeakAsyncCancelAll(); return null;
            case "sessionChanged": case "settingsChanged": case "extensionsChanged": case "storeChanged": case "updateAvailable":
                if (method == "sessionChanged" && args?["kind"]?.GetValue<string>() == "idle") DiscardClipboardBackup();
                var snapshot = args?.DeepClone();
                dispatcher.TryEnqueue(() => Changed?.Invoke(method, snapshot));
                return null;
            default: throw new InvalidOperationException($"Unknown platform method: {method}");
        }
    }

    private void BeginOperation(JsonNode request)
    {
        var id = request["id"]!.GetValue<ulong>();
        var method = request["method"]!.GetValue<string>();
        var args = request["args"]?.DeepClone();
        var cancellation = new CancellationTokenSource();
        operations[id] = cancellation;
        _ = ExecuteOperation();
        async Task ExecuteOperation()
        {
            if (method == "readSelection") DiscardClipboardBackup();
            using var backup = method == "insertText"
                ? Interlocked.Exchange(ref clipboardBackup, null) ?? ClipboardBackup.Start()
                : method == "readSelection" ? ClipboardBackup.Start() : null;
            JsonObject response;
            try
            {
                var result = await OnUI(async () =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (method == "readSelection") return JsonValue.Create(await ClipboardService.ReadSelection(cancellation.Token, backup));
                    if (method == "insertText")
                    {
                        var destination = args!["destination"]?["id"]?.GetValue<string>();
                        var delivery = await ClipboardService.Insert(args["text"]!.GetValue<string>(), destination is null ? 0 : (nint)long.Parse(destination), cancellation.Token, backup);
                        if (delivery == "copiedToClipboard")
                            App.Log($"Text insertion not performed: destination={destination ?? "none"}, foreground={NativeMethods.GetForegroundWindow()}.");
                        return JsonValue.Create(delivery);
                    }
                    throw new InvalidOperationException($"Unknown asynchronous platform method: {method}");
                });
                response = new() { ["result"] = result };
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException) App.Log(error);
                response = new() { ["error"] = error.Message };
            }
            if (operations.TryRemove(id, out _)) Core.CompletePlatform(id, response);
            cancellation.Dispose();
        }
    }

    /// <summary>窗口所属的应用；Sayso 自身或进程已退出时为 null。窗口句柄每次运行都变，这里用进程名作跨次运行稳定的标识。</summary>
    internal static JsonObject? AppOf(nint window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        if (window == 0 || process == Environment.ProcessId) return null;
        try { return CreateAppInfo(Process.GetProcessById((int)process).ProcessName); }
        catch (ArgumentException) { return null; }
    }

    private static JsonObject CreateAppInfo(string name) => new() { ["id"] = name, ["name"] = name };

    public static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public void Speak(string text, string locale, float rate)
    {
        lock (speechLock)
        {
            speech.SpeakAsyncCancelAll();
            var voice = speech.GetInstalledVoices().FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith(locale.Split('-')[0], StringComparison.OrdinalIgnoreCase));
            if (voice is null) throw new InvalidOperationException($"Windows 未安装 {locale} 朗读语音。请在「设置 → 时间和语言 → 语音 → 添加语音」安装对应语音，完成后重启 Sayso。");
            speech.SelectVoice(voice.VoiceInfo.Name);
            speech.Rate = (int)Math.Clamp((rate - 0.5f) * 20, -10, 10);
            // 合成器已使用默认输出，取消上一段后可能仍处于 Speaking，此时不能重设输出。
            speech.SpeakAsync(text);
        }
    }

    private Task<JsonNode?> OnUI(Func<Task<JsonNode?>> action)
    {
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try { completion.SetResult(await action()); }
            catch (Exception error) { completion.SetException(error); }
        })) completion.SetException(new InvalidOperationException("UI dispatcher has stopped."));
        return completion.Task;
    }

    public void Stop()
    {
        audio?.Stop();
        DiscardClipboardBackup();
        foreach (var operation in operations.Values) operation.Cancel();
    }
    private void DiscardClipboardBackup() => Interlocked.Exchange(ref clipboardBackup, null)?.Dispose();
    public void Dispose() { DiscardClipboardBackup(); audio?.Dispose(); lock (speechLock) speech.Dispose(); }
}
