using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Services;
using VSerial.Core.Services.BridgeIpc;
using Xunit;

namespace VSerial.Core.Tests.Services;

/// <summary>
/// 后台桥接服务 Named Pipe IPC 协议与平滑降级代理单元测试
/// </summary>
public class BridgeIpcTests
{
    [Fact]
    public async Task IpcServerAndClient_ShouldRoundTripStartStatusStop()
    {
        string pipeName = $"VSerialBridgeTest_{Guid.NewGuid():N}";
        var backingBridge = new FakeBridgeService();
        using var server = new BridgeIpcServer(backingBridge, pipeName);
        server.Start();

        try
        {
            var client = new BridgeIpcClient(pipeName, connectTimeoutMs: 1000);

            Assert.True(await client.PingAsync());

            var startResp = await client.StartBridgeAsync(
                7,
                new[] { ("COM8", "VSERIAL_BR_7_0"), ("COM9", "VSERIAL_BR_7_1") },
                new[] { "COM1" });
            Assert.True(startResp.Success);
            Assert.Contains(7, startResp.RunningChannels);
            Assert.True(backingBridge.IsBridgeRunning(7));

            var statusResp = await client.GetStatusAsync();
            Assert.True(statusResp.Success);
            Assert.Contains(7, statusResp.RunningChannels);

            var stopResp = await client.StopBridgeAsync(7);
            Assert.True(stopResp.Success);
            Assert.DoesNotContain(7, stopResp.RunningChannels);
            Assert.False(backingBridge.IsBridgeRunning(7));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task RemoteOrLocalBridgeService_ShouldFallbackToLocalWhenServiceOffline()
    {
        string missingPipe = $"VSerialBridgeMissing_{Guid.NewGuid():N}";
        var offlineClient = new BridgeIpcClient(missingPipe, connectTimeoutMs: 150);
        var localBridge = new FakeBridgeService();
        using var proxy = new RemoteOrLocalBridgeService(ipcClient: offlineClient, localBridge: localBridge);

        await proxy.SyncRemoteStatusAsync();
        Assert.False(proxy.IsUsingRemoteService);

        await proxy.StartBridgeAsync(3, "COM8", "VSERIAL_BR_3_0", new[] { "COM15" });
        Assert.False(proxy.IsUsingRemoteService);
        Assert.True(localBridge.IsBridgeRunning(3));
        Assert.True(proxy.IsBridgeRunning(3));

        // 本地降级模式下 StopAllAsync 应停止进程内桥接
        await proxy.StopAllAsync();
        Assert.False(localBridge.IsBridgeRunning(3));
    }

    [Fact]
    public async Task RemoteOrLocalBridgeService_ShouldKeepRemoteBridgeAliveOnStopAll()
    {
        string pipeName = $"VSerialBridgeKeepAlive_{Guid.NewGuid():N}";
        var remoteBacking = new FakeBridgeService();
        using var server = new BridgeIpcServer(remoteBacking, pipeName);
        server.Start();

        try
        {
            var client = new BridgeIpcClient(pipeName, connectTimeoutMs: 1000);
            var localBridge = new FakeBridgeService();
            using var proxy = new RemoteOrLocalBridgeService(ipcClient: client, localBridge: localBridge);

            await proxy.StartBridgeAsync(5, "COM8", "VSERIAL_BR_5_0", new[] { "COM12" });
            Assert.True(proxy.IsUsingRemoteService);
            Assert.True(proxy.IsBridgeRunning(5));
            Assert.True(remoteBacking.IsBridgeRunning(5));
            Assert.False(localBridge.IsBridgeRunning(5));

            // 模拟关闭 GUI：调用 StopAllAsync 不应停掉后台服务托管的桥接
            await proxy.StopAllAsync();
            Assert.True(remoteBacking.IsBridgeRunning(5));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private sealed class FakeBridgeService : IHardwarePortBridgeService
    {
        private readonly ConcurrentDictionary<int, bool> _running = new();
        private readonly ConcurrentDictionary<int, string?> _errors = new();

        public event Action<int, bool, string?>? BridgeStateChanged;

        public Task StartBridgeAsync(
            int channelId,
            string physicalPort,
            string virtualBridgePort,
            IReadOnlyList<string> peerVirtualPorts,
            CancellationToken cancellationToken = default)
        {
            return StartBridgesAsync(channelId, new[] { (physicalPort, virtualBridgePort) }, peerVirtualPorts, cancellationToken);
        }

        public Task StartBridgesAsync(
            int channelId,
            IReadOnlyList<(string PhysicalPort, string VirtualBridgePort)> bindings,
            IReadOnlyList<string> peerVirtualPorts,
            CancellationToken cancellationToken = default)
        {
            _running[channelId] = true;
            _errors[channelId] = null;
            BridgeStateChanged?.Invoke(channelId, true, null);
            return Task.CompletedTask;
        }

        public Task StopBridgeAsync(int channelId)
        {
            _running.TryRemove(channelId, out _);
            BridgeStateChanged?.Invoke(channelId, false, null);
            return Task.CompletedTask;
        }

        public Task StopAllAsync()
        {
            foreach (var key in _running.Keys.ToList())
            {
                _running.TryRemove(key, out _);
                BridgeStateChanged?.Invoke(key, false, null);
            }
            return Task.CompletedTask;
        }

        public bool IsBridgeRunning(int channelId) => _running.ContainsKey(channelId);
        public string? GetBridgeError(int channelId) => _errors.GetValueOrDefault(channelId);
        public void Dispose() { }
    }
}
