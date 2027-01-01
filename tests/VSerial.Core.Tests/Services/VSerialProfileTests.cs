using System;
using System.IO;
using System.Text.Json;
using VSerial.Core.Models;
using Xunit;

namespace VSerial.Core.Tests.Services;

/// <summary>
/// 虚拟串口配置方案 JSON 模型序列化与反序列化单元测试
/// </summary>
public class VSerialProfileTests
{
    [Fact]
    public void Profile_JsonRoundTrip_ShouldPreserveAllFields()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"vserial_profile_{Guid.NewGuid():N}.json");
        try
        {
            var original = new PortPairProfile
            {
                Version = "2.2.0",
                ExportedAtUtc = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc),
                Pairs =
                [
                    new PortPairProfileEntry { PairId = 1, PortA = "COM10", PortB = "COM11", EmulateBaudRate = true },
                    new PortPairProfileEntry { PairId = 2, PortA = "COM12", PortB = "COM13", EmulateBaudRate = false }
                ]
            };

            string json = JsonSerializer.Serialize(original, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tempFile, json);

            var loaded = JsonSerializer.Deserialize<PortPairProfile>(File.ReadAllText(tempFile));

            Assert.NotNull(loaded);
            Assert.Equal("2.2.0", loaded.Version);
            Assert.Equal(2, loaded.Pairs.Count);
            Assert.Equal("COM10", loaded.Pairs[0].PortA);
            Assert.True(loaded.Pairs[0].EmulateBaudRate);
            Assert.Equal("COM13", loaded.Pairs[1].PortB);
            Assert.False(loaded.Pairs[1].EmulateBaudRate);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
