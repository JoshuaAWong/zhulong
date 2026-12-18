using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Zhulong.Core;

namespace Zhulong.Runtime.Actions;

// 测试方在原有退出流程失败后主动交回。没有通用 PID 操作入口，也不读取目录里的历史结束记录。
internal sealed class TestBrowserCleanup(Func<bool> eligible, Action<RuntimeEvent> record, Action<RuntimeEvent> notify)
{
    internal const string Pipe = "Zhulong.CompletedTest.v1";
    readonly HashSet<long> attempted = [];
    long? lastRequest;

    internal async Task ListenAsync(CancellationToken stop)
    {
        using var pipe = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 128, 128);
        while (!stop.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                byte status = await HandleAsync(pipe, deadline.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new[] { status }, deadline.Token).ConfigureAwait(false);
                // Windows 管道立即断开会丢弃未读回执，等客户端确认读取或自行断开。
                deadline.CancelAfter(TimeSpan.FromSeconds(1));
                await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ArgumentException or
                InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { /* 客户端消失、身份不可读或超时，不能重试关闭。 */ }
            finally { pipe.Disconnect(); }
            // 单通道，拒绝洪峰，不排队等待其他会话。
            await Task.Delay(1000, stop).ConfigureAwait(false);
        }
    }

    async Task<byte> HandleAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var request = new byte[40];
        await pipe.ReadExactlyAsync(request, token).ConfigureAwait(false);
        if (!request.AsSpan(0, 4).SequenceEqual("ZTC1"u8) || !eligible() ||
            !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int parent)) return 0;
        var pid = BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(4));
        if (pid <= 0 || parent <= 0 || pid == parent || pid == Environment.ProcessId || parent == Environment.ProcessId) return 0;
        using var runner = Process.GetProcessById(parent);
        using var browser = Process.GetProcessById(pid);
        var proof = request[8..];
        if (lastRequest is { } last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMinutes(2) ||
            attempted.Count >= 128 || TestBrowserOwner.Verify(runner, browser, proof) is not { } original ||
            attempted.Contains(original.BrowserCreated)) return 0;

        // 交回之后留出自然退出时间，必须由仍在场的原启动方再次确认，断线、暂停等均放弃。
        await Task.Delay(5000, token).ConfigureAwait(false);
        if (Exited(browser)) return 2;
        var challenge = RandomNumberGenerator.GetBytes(16);
        challenge[0] = 255;
        await pipe.WriteAsync(challenge, token).ConfigureAwait(false);
        var answer = new byte[16];
        await pipe.ReadExactlyAsync(answer, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(challenge, answer) || !eligible()) return 0;
        var name = Path.GetFileName(original.Path);
        var target = $"{name} (PID {pid})";
        // 写入失败则不动窗口。发消息前再查身份，绝不升级成强制结束。
        record(new(DateTimeOffset.UtcNow, "专用测试浏览器 · 已交回", $"{target} 已确认测试结束，准备复核并请求正常退出。", "info", "action"));
        token.ThrowIfCancellationRequested();
        if (TestBrowserOwner.Verify(runner, browser, proof) != original || !eligible() || token.IsCancellationRequested ||
            !TestBrowserOwner.RequestClose(runner, browser, original))
        {
            record(new(DateTimeOffset.UtcNow, "专用测试浏览器 · 已保留", target + " 最终复核未通过，未请求退出。", "info", "action"));
            return 0;
        }
        lastRequest = Stopwatch.GetTimestamp();
        attempted.Add(original.BrowserCreated);
        for (int i = 0; i < 20 && !Exited(browser); i++) await Task.Delay(200, token).ConfigureAwait(false);
        var exited = Exited(browser);
        var result = new RuntimeEvent(DateTimeOffset.UtcNow, exited ? "专用测试浏览器 · 已退出" : "专用测试浏览器 · 待确认",
            target + (exited ? " 已正常关闭。可对照同期全机 Ussm 变化。" : " 已请求正常关闭，仍在运行。请核查现场，不再重试。"),
            exited ? "info" : "warning", "action");
        record(result);
        if (!exited) notify(result);
        return exited ? (byte)3 : (byte)4;
    }

    // 退出码可能先于系统清理完成可见。以最初持有的进程句柄变为有信号为准。
    static bool Exited(Process browser) => WaitForSingleObject(browser.SafeHandle, 0) == 0;
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
}
