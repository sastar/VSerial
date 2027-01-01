using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.Interop;
using Xunit;

namespace VSerial.Core.Tests.Services;

/// <summary>
/// 物理串口异步桥接引擎单元测试（基于内存双工流模拟真实串口双向转发）
/// </summary>
public class HardwarePortBridgeServiceTests
{
    [Fact]
    public void Win32StructSizes_ShouldMatchAbi()
    {
        Assert.Equal(28, Marshal.SizeOf<NativeMethods.DCB>());
        Assert.Equal(20, Marshal.SizeOf<NativeMethods.COMMTIMEOUTS>());
    }

    [Fact]
    public async Task Bridge_ShouldRelayDataBidirectionallyAndStopCleanly()
    {
        // 物理端收/发队列与虚拟端收/发队列
        var physToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToPhys = Channel.CreateUnbounded<byte[]>();
        var virtToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToVirt = Channel.CreateUnbounded<byte[]>();

        var stateChanges = new List<(int id, bool running)>();

        using var bridge = new HardwarePortBridgeService(
            monitorService: new NoOpMonitorService(),
            streamFactory: portName =>
            {
                if (portName == "COM3")
                {
                    return new PortStreamHandle(new DuplexChannelStream(physToBridge.Reader, bridgeToPhys.Writer));
                }
                return new PortStreamHandle(new DuplexChannelStream(virtToBridge.Reader, bridgeToVirt.Writer));
            });

        bridge.BridgeStateChanged += (id, running, _) => stateChanges.Add((id, running));

        await bridge.StartBridgeAsync(7, "COM3", "COM250", new[] { "COM10", "COM11" });
        Assert.True(bridge.IsBridgeRunning(7));

        // 1. 物理 -> 虚拟
        byte[] msg1 = Encoding.ASCII.GetBytes("HELLO_FROM_HW");
        await physToBridge.Writer.WriteAsync(msg1);
        byte[] recvVirt = await bridgeToVirt.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("HELLO_FROM_HW", Encoding.ASCII.GetString(recvVirt));

        // 2. 虚拟 -> 物理
        byte[] msg2 = Encoding.ASCII.GetBytes("REPLY_FROM_APP");
        await virtToBridge.Writer.WriteAsync(msg2);
        byte[] recvPhys = await bridgeToPhys.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("REPLY_FROM_APP", Encoding.ASCII.GetString(recvPhys));

        await bridge.StopBridgeAsync(7);
        Assert.False(bridge.IsBridgeRunning(7));
        Assert.Contains((7, true), stateChanges);
        Assert.Contains((7, false), stateChanges);
    }

    [Fact]
    public async Task BridgeGroup_ShouldRelayMultiplePhysicalPortsConcurrently()
    {
        var p3ToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToP3 = Channel.CreateUnbounded<byte[]>();
        var v250ToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToV250 = Channel.CreateUnbounded<byte[]>();

        var p4ToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToP4 = Channel.CreateUnbounded<byte[]>();
        var v249ToBridge = Channel.CreateUnbounded<byte[]>();
        var bridgeToV249 = Channel.CreateUnbounded<byte[]>();

        using var bridge = new HardwarePortBridgeService(
            monitorService: new NoOpMonitorService(),
            streamFactory: portName => portName switch
            {
                "COM3" => new PortStreamHandle(new DuplexChannelStream(p3ToBridge.Reader, bridgeToP3.Writer)),
                "COM250" => new PortStreamHandle(new DuplexChannelStream(v250ToBridge.Reader, bridgeToV250.Writer)),
                "COM4" => new PortStreamHandle(new DuplexChannelStream(p4ToBridge.Reader, bridgeToP4.Writer)),
                _ => new PortStreamHandle(new DuplexChannelStream(v249ToBridge.Reader, bridgeToV249.Writer))
            });

        await bridge.StartBridgesAsync(
            8,
            new[] { ("COM3", "COM250"), ("COM4", "COM249") },
            new[] { "COM10" });

        await p3ToBridge.Writer.WriteAsync(Encoding.ASCII.GetBytes("SENSOR_A"));
        await p4ToBridge.Writer.WriteAsync(Encoding.ASCII.GetBytes("SENSOR_B"));

        var recvA = await bridgeToV250.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var recvB = await bridgeToV249.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("SENSOR_A", Encoding.ASCII.GetString(recvA));
        Assert.Equal("SENSOR_B", Encoding.ASCII.GetString(recvB));

        await bridge.StopBridgeAsync(8);
        Assert.False(bridge.IsBridgeRunning(8));
    }

    private sealed class NoOpMonitorService : IPortMonitorService
    {
        public Task<PortMetricsSnapshot> GetMetricsAsync(string portName, CancellationToken cancellationToken = default)
            => Task.FromResult(new PortMetricsSnapshot { PortName = portName, IsAvailable = false });

        public Task<bool> SetEmulateBaudRateAsync(string portName, bool enabled, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class DuplexChannelStream : Stream
    {
        private readonly ChannelReader<byte[]> _reader;
        private readonly ChannelWriter<byte[]> _writer;

        public DuplexChannelStream(ChannelReader<byte[]> reader, ChannelWriter<byte[]> writer)
        {
            _reader = reader;
            _writer = writer;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var chunk = await _reader.ReadAsync(cancellationToken);
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _writer.WriteAsync(buffer.ToArray(), cancellationToken);
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
