using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using VSerial.Core.Exceptions;
using VSerial.Core.Logging;
using VSerial.Core.Models;
using VSerial.Interop;

namespace VSerial.Core.Services;

/// <summary>
/// 虚拟串口核心业务管理服务实现
/// 负责虚拟串口对的枚举、创建、删除、回滚保护与冲突检测
/// </summary>
public class VSerialService : IVSerialService
{
    private readonly IVSerialLogger _logger;
    private readonly SemaphoreSlim _deviceLock = new(1, 1);

    public VSerialService(IVSerialLogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<VirtualPortPair>> GetPairsAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ListPairsInternal();
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<VirtualPortPair?> GetPairByIdAsync(int pairId, CancellationToken cancellationToken = default)
    {
        var pairs = await GetPairsAsync(cancellationToken);
        return pairs.FirstOrDefault(p => p.PairId == pairId);
    }

    /// <inheritdoc />
    public async Task<VirtualPortPair> CreatePairAsync(
        int pairId,
        string portA,
        string portB,
        bool emulateBaudRate = false,
        CancellationToken cancellationToken = default,
        IProgress<ChannelCreationProgress>? progress = null)
    {
        if (pairId <= 0)
        {
            throw new VSerialException(
                VSerialErrorCode.InvalidPortName,
                "配对组 ID (Pair ID) 必须为大于 0 的正整数。",
                "校验配对 ID"
            );
        }

        if (!SystemPortDetector.IsValidPortName(portA, out _) || !SystemPortDetector.IsValidPortName(portB, out _))
        {
            throw new VSerialException(
                VSerialErrorCode.InvalidPortName,
                $"端口格式不合法。端口必须命名为 COM1 到 COM256 (输入为 PortA: {portA}, PortB: {portB})。",
                "校验端口名称"
            );
        }

        string normA = SystemPortDetector.NormalizePortName(portA);
        string normB = SystemPortDetector.NormalizePortName(portB);

        if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
        {
            throw new VSerialException(
                VSerialErrorCode.PortNamesMustDiffer,
                $"成对的端口名称不能相同 (均为 {normA})，请分别指定两个不同的 COM 端口号。",
                "校验端口配对"
            );
        }

        if (!NativeMethods.IsProcessElevated())
        {
            throw VSerialException.CreateAccessDenied($"创建虚拟串口对 {normA} <-> {normB}");
        }

        await _deviceLock.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return CreatePairInternal(pairId, normA, normB, emulateBaudRate, progress);
            }, cancellationToken);
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<VirtualPortPair> CreateChannelAsync(
        int channelId,
        ChannelType channelType,
        IReadOnlyList<string> sourcePorts,
        IReadOnlyList<string> targetPorts,
        bool emulateBaudRate = false,
        string? physicalPortName = null,
        IReadOnlyList<string>? physicalPorts = null,
        CancellationToken cancellationToken = default,
        IProgress<ChannelCreationProgress>? progress = null)
    {
        if (channelId <= 0)
        {
            throw new VSerialException(
                VSerialErrorCode.InvalidPortName,
                "通道 ID (Channel ID) 必须为大于 0 的正整数。",
                "校验通道 ID"
            );
        }

        // 统一归一化物理端口列表（优先使用 physicalPorts，兼容旧单参数 physicalPortName）
        var rawPhysicalList = (physicalPorts != null && physicalPorts.Count > 0)
            ? physicalPorts
            : (!string.IsNullOrWhiteSpace(physicalPortName) ? new[] { physicalPortName } : Array.Empty<string>());

        var normPhysicalList = new List<string>();
        if (rawPhysicalList.Count > 0)
        {
            if (channelType is not (ChannelType.Split or ChannelType.Join))
            {
                throw new VSerialException(
                    VSerialErrorCode.InvalidPortName,
                    $"仅 Split 或 Join 模式支持接入物理硬件串口（当前模式: {channelType}）。",
                    "校验物理串口桥接模式"
                );
            }

            if (channelType == ChannelType.Split && rawPhysicalList.Count != 1)
            {
                throw new VSerialException(
                    VSerialErrorCode.InvalidPortName,
                    "Split 模式仅支持绑定 1 个物理源端串口。",
                    "校验物理串口数量"
                );
            }

            var seenPhys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPhys in rawPhysicalList)
            {
                if (!SystemPortDetector.IsValidPortName(rawPhys, out _))
                {
                    throw new VSerialException(
                        VSerialErrorCode.InvalidPortName,
                        $"物理串口格式不合法: {rawPhys}。端口必须命名为 COM1 到 COM256。",
                        "校验物理串口名称"
                    );
                }

                string norm = SystemPortDetector.NormalizePortName(rawPhys);
                if (!seenPhys.Add(norm))
                {
                    throw new VSerialException(
                        VSerialErrorCode.PortNamesMustDiffer,
                        $"物理串口列表中存在重复端口: {norm}。",
                        "校验物理串口唯一性"
                    );
                }
                normPhysicalList.Add(norm);
            }
        }

        var normSources = (sourcePorts ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s =>
            {
                if (!SystemPortDetector.IsValidPortName(s, out _))
                {
                    throw new VSerialException(
                        VSerialErrorCode.InvalidPortName,
                        $"端口格式不合法: {s}。端口必须命名为 COM1 到 COM256。",
                        "校验源端端口名称"
                    );
                }
                return SystemPortDetector.NormalizePortName(s);
            })
            .ToList();

        var normTargets = (targetPorts ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s =>
            {
                if (!SystemPortDetector.IsValidPortName(s, out _))
                {
                    throw new VSerialException(
                        VSerialErrorCode.InvalidPortName,
                        $"端口格式不合法: {s}。端口必须命名为 COM1 到 COM256。",
                        "校验目标端端口名称"
                    );
                }
                return SystemPortDetector.NormalizePortName(s);
            })
            .ToList();

        // 若绑定物理硬件串口，校验虚拟端数量并禁止与物理口重名
        if (normPhysicalList.Count > 0)
        {
            bool hwSideOk = channelType switch
            {
                ChannelType.Split => normTargets.Count >= 1,
                ChannelType.Join => normTargets.Count == 1,
                _ => false
            };

            if (!hwSideOk)
            {
                throw new VSerialException(
                    VSerialErrorCode.InvalidPortName,
                    channelType == ChannelType.Split
                        ? "Split 物理桥接模式至少需要 1 个虚拟目标端口。"
                        : "Join 物理汇聚模式需要 1 个虚拟目标端口。",
                    "校验桥接虚拟端口"
                );
            }

            var physSet = new HashSet<string>(normPhysicalList, StringComparer.OrdinalIgnoreCase);
            foreach (var vp in normSources.Concat(normTargets))
            {
                if (physSet.Contains(vp))
                {
                    throw new VSerialException(
                        VSerialErrorCode.PortNamesMustDiffer,
                        $"虚拟端口 {vp} 不能与绑定的物理串口同名。",
                        "校验桥接端口唯一性"
                    );
                }
            }
        }
        else
        {
            // 纯虚拟模式：校验拓扑对应的端口数量约束
            bool countValid = channelType switch
            {
                ChannelType.Pair => normSources.Count == 1 && normTargets.Count == 1,
                ChannelType.Loopback => normSources.Count == 1 && normTargets.Count == 0,
                ChannelType.Split => normSources.Count == 1 && normTargets.Count >= 1,
                ChannelType.Join => normSources.Count >= 1 && normTargets.Count == 1,
                ChannelType.Bundle => (normSources.Count + normTargets.Count) >= 2,
                _ => false
            };

            if (!countValid)
            {
                throw new VSerialException(
                    VSerialErrorCode.InvalidPortName,
                    $"通道类型 {channelType} 的端口数量不符合要求 (源端: {normSources.Count}, 目标端: {normTargets.Count})。",
                    "校验通道拓扑"
                );
            }
        }

        int totalVirtualCount = normSources.Count + normTargets.Count + normPhysicalList.Count;
        if (totalVirtualCount > 16)
        {
            throw new VSerialException(
                VSerialErrorCode.InvalidPortName,
                $"单个通道最多支持 16 个成员端口 (当前: {totalVirtualCount})。",
                "校验通道成员上限"
            );
        }

        var allPorts = normSources.Concat(normTargets).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in allPorts)
        {
            if (!seen.Add(port))
            {
                throw new VSerialException(
                    VSerialErrorCode.PortNamesMustDiffer,
                    $"通道内存在重复的端口名称: {port}。",
                    "校验端口唯一性"
                );
            }
        }

        if (!NativeMethods.IsProcessElevated())
        {
            throw VSerialException.CreateAccessDenied($"创建 {channelType} 虚拟串口通道 ID {channelId}");
        }

        await _deviceLock.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return CreateChannelInternal(channelId, channelType, normSources, normTargets, emulateBaudRate, normPhysicalList, progress);
            }, cancellationToken);
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetPhysicalPortsAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var excludedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ListPairsInternal())
            {
                foreach (var p in pair.AllPorts)
                {
                    if (!string.IsNullOrWhiteSpace(p.PortName))
                    {
                        excludedPorts.Add(SystemPortDetector.NormalizePortName(p.PortName));
                    }
                }

                // 过滤已被现有物理 Join/Split 通道绑定占用的硬件 COM 口
                foreach (var binding in pair.BridgeBindings)
                {
                    if (!string.IsNullOrWhiteSpace(binding.PhysicalPort))
                    {
                        excludedPorts.Add(SystemPortDetector.NormalizePortName(binding.PhysicalPort));
                    }
                }

                if (!string.IsNullOrWhiteSpace(pair.PhysicalPortName))
                {
                    excludedPorts.Add(SystemPortDetector.NormalizePortName(pair.PhysicalPortName));
                }
            }

            return (IReadOnlyList<string>)SystemPortDetector.GetPhysicalPorts(excludedPorts);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SetPairEnabledAsync(int pairId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (!NativeMethods.IsProcessElevated())
        {
            throw VSerialException.CreateAccessDenied($"{(enabled ? "启用" : "禁用")}虚拟串口配对 ID {pairId}");
        }

        await _deviceLock.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SetPairEnabledInternal(pairId, enabled);
            }, cancellationToken);
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task ExportProfileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var pairs = await GetPairsAsync(cancellationToken);
        var profile = new PortPairProfile
        {
            Version = "2.3.1",
            ExportedAtUtc = DateTime.UtcNow,
            Pairs = pairs
                .Where(p => p.AllPorts.Count > 0)
                .Select(p => new PortPairProfileEntry
                {
                    PairId = p.PairId,
                    ChannelType = p.ChannelType,
                    PortA = p.HasPortA ? p.PortA.PortName : string.Empty,
                    PortB = p.HasPortB ? p.PortB.PortName : string.Empty,
                    SourcePorts = p.ChannelType == ChannelType.Pair ? null : p.SourcePorts.Select(x => x.PortName).ToList(),
                    TargetPorts = p.ChannelType == ChannelType.Pair ? null : p.TargetPorts.Select(x => x.PortName).ToList(),
                    PhysicalPortName = p.PhysicalPortName,
                    PhysicalPorts = p.BridgeBindings.Count > 0 ? p.BridgeBindings.Select(b => b.PhysicalPort).ToList() : null,
                    EmulateBaudRate = p.AllPorts.Any(x => x.EmulateBaudRate)
                })
                .OrderBy(e => e.PairId)
                .ToList()
        };

        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(filePath, json, Encoding.UTF8, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> ImportProfileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("未找到指定的配置文件。", filePath);
        }

        string json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
        var profile = JsonSerializer.Deserialize<PortPairProfile>(json)
            ?? throw new InvalidDataException("配置文件格式无效，无法解析。");

        int createdCount = 0;
        var existingPairs = await GetPairsAsync(cancellationToken);
        var occupiedPorts = await GetOccupiedPortsAsync(cancellationToken);
        var existingIds = existingPairs.Select(p => p.PairId).ToHashSet();

        foreach (var entry in profile.Pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.PairId <= 0 || existingIds.Contains(entry.PairId))
            {
                _logger.Warning($"跳过无效或冲突配置项: PairId={entry.PairId}");
                continue;
            }

            if (entry.ChannelType == ChannelType.Pair && (entry.SourcePorts == null || entry.SourcePorts.Count == 0))
            {
                if (!SystemPortDetector.IsValidPortName(entry.PortA, out _) ||
                    !SystemPortDetector.IsValidPortName(entry.PortB, out _))
                {
                    _logger.Warning($"跳过无效配置项: PairId={entry.PairId}, {entry.PortA} <-> {entry.PortB}");
                    continue;
                }

                string normA = SystemPortDetector.NormalizePortName(entry.PortA);
                string normB = SystemPortDetector.NormalizePortName(entry.PortB);

                if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase) ||
                    occupiedPorts.Contains(normA) ||
                    occupiedPorts.Contains(normB))
                {
                    _logger.Warning($"跳过冲突配置项: PairId={entry.PairId}, {normA} <-> {normB}");
                    continue;
                }

                await CreatePairAsync(entry.PairId, normA, normB, entry.EmulateBaudRate, cancellationToken);
                existingIds.Add(entry.PairId);
                occupiedPorts.Add(normA);
                occupiedPorts.Add(normB);
                createdCount++;
            }
            else
            {
                var srcList = entry.SourcePorts ?? new List<string>();
                var dstList = entry.TargetPorts ?? new List<string>();
                var all = srcList.Concat(dstList).ToList();

                if (all.Count == 0 ||
                    all.Any(p => !SystemPortDetector.IsValidPortName(p, out _)))
                {
                    _logger.Warning($"跳过无效多拓扑配置项: PairId={entry.PairId}, Type={entry.ChannelType}");
                    continue;
                }

                var normSrc = srcList.Select(SystemPortDetector.NormalizePortName).ToList();
                var normDst = dstList.Select(SystemPortDetector.NormalizePortName).ToList();
                var normAll = normSrc.Concat(normDst).ToList();

                if (normAll.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normAll.Count ||
                    normAll.Any(occupiedPorts.Contains))
                {
                    _logger.Warning($"跳过冲突多拓扑配置项: PairId={entry.PairId}, Type={entry.ChannelType}");
                    continue;
                }

                await CreateChannelAsync(
                    entry.PairId,
                    entry.ChannelType,
                    normSrc,
                    normDst,
                    entry.EmulateBaudRate,
                    entry.PhysicalPortName,
                    entry.PhysicalPorts,
                    cancellationToken);
                existingIds.Add(entry.PairId);
                foreach (var p in normAll)
                {
                    occupiedPorts.Add(p);
                }
                createdCount++;
            }
        }

        return createdCount;
    }

    /// <inheritdoc />
    public async Task DeletePairAsync(int pairId, CancellationToken cancellationToken = default)
    {
        if (!NativeMethods.IsProcessElevated())
        {
            throw VSerialException.CreateAccessDenied($"删除虚拟串口配对 ID {pairId}");
        }

        await _deviceLock.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                RemovePairInternal(pairId);
            }, cancellationToken);
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAllPairsAsync(CancellationToken cancellationToken = default)
    {
        if (!NativeMethods.IsProcessElevated())
        {
            throw VSerialException.CreateAccessDenied("清除所有虚拟串口配对");
        }

        await _deviceLock.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                RemoveAllPairsInternal();
            }, cancellationToken);
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<(int nextPairId, string suggestedPortA, string suggestedPortB)> SuggestNextPairAsync(CancellationToken cancellationToken = default)
    {
        var existingPairs = await GetPairsAsync(cancellationToken);
        var occupiedPorts = await GetOccupiedPortsAsync(cancellationToken);

        int nextId = existingPairs.Count > 0 ? existingPairs.Max(p => p.PairId) + 1 : 1;

        // 默认从 COM10 开始寻找两个连续未被占用的端口
        int candidateNum = 10;
        string candidateA = string.Empty;
        string candidateB = string.Empty;

        while (candidateNum < 256)
        {
            string portA = $"COM{candidateNum}";
            string portB = $"COM{candidateNum + 1}";

            if (!occupiedPorts.Contains(portA) && !occupiedPorts.Contains(portB))
            {
                candidateA = portA;
                candidateB = portB;
                break;
            }

            candidateNum += 2;
        }

        if (string.IsNullOrEmpty(candidateA))
        {
            candidateA = "COM10";
            candidateB = "COM11";
        }

        return (nextId, candidateA, candidateB);
    }

    /// <inheritdoc />
    public async Task<ISet<string>> GetOccupiedPortsAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var occupied = SystemPortDetector.GetSystemActivePorts();
            var pairs = ListPairsInternal();

            foreach (var pair in pairs)
            {
                foreach (var port in pair.AllPorts)
                {
                    if (!string.IsNullOrWhiteSpace(port.PortName) &&
                        SystemPortDetector.IsValidPortName(port.PortName, out _))
                    {
                        occupied.Add(SystemPortDetector.NormalizePortName(port.PortName));
                    }
                }
            }

            return (ISet<string>)occupied;
        }, cancellationToken);
    }

    #region 底层 Native 设备操作实现

    private List<VirtualPortPair> ListPairsInternal()
    {
        var pairMap = new Dictionary<int, VirtualPortPair>();

        using var devInfo = NativeMethods.SetupDiGetClassDevsW(
            NativeConstants.GUID_DEVCLASS_PORTS,
            null,
            IntPtr.Zero,
            NativeConstants.DIGCF_PRESENT
        );

        if (devInfo.IsInvalid)
        {
            uint err = (uint)Marshal.GetLastWin32Error();
            _logger.Error($"SetupDiGetClassDevsW 获取设备集失败，Win32 错误码: {err}");
            return new List<VirtualPortPair>();
        }

        var devData = SP_DEVINFO_DATA.Create();
        uint index = 0;

        while (NativeMethods.SetupDiEnumDeviceInfo(devInfo, index, ref devData))
        {
            index++;

            // 1. 读取硬件 ID 匹配 UMDF\VirtualSerial2um
            string? hwId = GetDeviceHardwareId(devInfo, ref devData);
            if (!string.Equals(hwId, NativeConstants.VSERIAL_HARDWARE_ID, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 2. 打开设备注册表参数键读取 PortName, PairId, PairRole
            using var hKey = NativeMethods.SetupDiOpenDevRegKey(
                devInfo,
                ref devData,
                NativeConstants.DICS_FLAG_GLOBAL,
                0,
                NativeConstants.DIREG_DEV,
                NativeConstants.KEY_QUERY_VALUE
            );

            if (hKey.IsInvalid)
            {
                continue;
            }

            uint pairId = ReadDwordRegistryValue(hKey, "PairId");
            uint pairRole = ReadDwordRegistryValue(hKey, "PairRole");
            uint channelTypeVal = ReadDwordRegistryValue(hKey, "ChannelType");
            uint emulateBaud = ReadDwordRegistryValue(hKey, "EmulateBaudRate");
            // 内部物理桥接节点优先读取 BridgePortName（防止 Windows Ports 类安装程序自动补写的 PortName 劫持真实符号链接名）
            string bridgePortName = ReadStringRegistryValue(hKey, "BridgePortName");
            string portName = !string.IsNullOrWhiteSpace(bridgePortName)
                ? bridgePortName
                : ReadStringRegistryValue(hKey, "PortName");
            string physicalPort = ReadStringRegistryValue(hKey, "PhysicalPort");
            var channelType = Enum.IsDefined(typeof(ChannelType), (int)channelTypeVal)
                ? (ChannelType)(int)channelTypeVal
                : ChannelType.Pair;

            // 3. 查询设备实例 ID
            var sbInst = new StringBuilder(NativeConstants.MAX_DEVICE_ID_LEN);
            NativeMethods.CM_Get_Device_IDW(devData.DevInst, sbInst, (uint)sbInst.Capacity, 0);
            string instanceId = sbInst.ToString();

            // 4. 查询设备运行状态标志与问题码
            uint status = 0;
            uint problem = 0;
            uint cr = NativeMethods.CM_Get_DevNode_Status(out status, out problem, devData.DevInst, 0);
            bool isStarted = (cr == NativeConstants.CR_SUCCESS && ((status & NativeConstants.DN_STARTED) != 0));

            var devItem = new VirtualPortInfo
            {
                PortName = portName,
                PairId = (int)pairId,
                Role = (PortRole)pairRole,
                ChannelType = channelType,
                InstanceId = instanceId,
                IsStarted = isStarted,
                ProblemCode = problem,
                EmulateBaudRate = emulateBaud != 0,
                PhysicalPortName = string.IsNullOrWhiteSpace(physicalPort) ? null : physicalPort
            };

            int idKey = (int)pairId;
            if (!pairMap.TryGetValue(idKey, out var pair))
            {
                pair = new VirtualPortPair
                {
                    PairId = idKey,
                    ChannelType = channelType,
                    PhysicalPortName = string.IsNullOrWhiteSpace(physicalPort) ? null : physicalPort
                };
                pairMap[idKey] = pair;
            }
            else
            {
                if (pair.ChannelType == ChannelType.Pair && channelType != ChannelType.Pair)
                {
                    pair.ChannelType = channelType;
                }
                if (string.IsNullOrWhiteSpace(pair.PhysicalPortName) && !string.IsNullOrWhiteSpace(physicalPort))
                {
                    pair.PhysicalPortName = physicalPort;
                }
            }

            pair.Ports.Add(devItem);

            // 保持 PortA/PortB/HasPortA/HasPortB 向后兼容填充
            if (pairRole == 0 && !pair.HasPortA)
            {
                pair.PortA = devItem;
                pair.HasPortA = true;
            }
            else if (pairRole != 0 && !pair.HasPortB)
            {
                pair.PortB = devItem;
                pair.HasPortB = true;
            }
        }

        return pairMap.Values.OrderBy(p => p.PairId).ToList();
    }

    private VirtualPortPair CreatePairInternal(
        int pairId,
        string portA,
        string portB,
        bool emulateBaudRate,
        IProgress<ChannelCreationProgress>? progress = null)
    {
        _logger.Info($"开始创建虚拟串口对: Pair {pairId} ({portA} <-> {portB}, EmulateBaud={emulateBaudRate})...");
        const int totalSteps = 5; // 1校验 + 2节点 + 3写显示名 + 4等待就绪（按需触发回退更新）
        ReportProgress(progress, 1, totalSteps, ChannelCreationStage.Validating, null, "正在检查端口与通道冲突...");

        // 1. 业务防重检测
        var existingPairs = ListPairsInternal();
        if (existingPairs.Any(p => p.PairId == pairId))
        {
            throw new VSerialException(
                VSerialErrorCode.PairIdAlreadyExists,
                $"配对组 ID {pairId} 已经存在，请指定另一个 Pair ID 或先删除已有配对。",
                $"创建虚拟串口对 Pair {pairId}"
            );
        }

        var occupied = SystemPortDetector.GetSystemActivePorts();
        foreach (var p in existingPairs)
        {
            foreach (var port in p.AllPorts)
            {
                if (!string.IsNullOrWhiteSpace(port.PortName))
                {
                    occupied.Add(port.PortName);
                }
            }
        }

        if (occupied.Contains(portA))
        {
            throw VSerialException.CreatePortConflict(portA, $"创建虚拟串口对 Pair {pairId}");
        }

        if (occupied.Contains(portB))
        {
            throw VSerialException.CreatePortConflict(portB, $"创建虚拟串口对 Pair {pairId}");
        }

        // 2. 创建 Port A (Role = 0)
        string descA = BuildDeviceDescription(portA, ChannelType.Pair, new[] { portA }, new[] { portB });
        string descB = BuildDeviceDescription(portB, ChannelType.Pair, new[] { portA }, new[] { portB });
        string friendlyA = BuildDeviceFriendlyName(portA, ChannelType.Pair, new[] { portA }, new[] { portB });
        string friendlyB = BuildDeviceFriendlyName(portB, ChannelType.Pair, new[] { portA }, new[] { portB });

        ReportProgress(progress, 2, totalSteps, ChannelCreationStage.CreatingNode, portA, $"正在注册并安装设备节点 {portA}...");
        _logger.Info($"正在生成 Port A ({portA}, Role 0)...");
        bool successA = CreatePortNode(portA, (uint)pairId, 0, (uint)ChannelType.Pair, emulateBaudRate, out string errA, out bool installedA, null, friendlyA, descA);
        if (!successA)
        {
            throw new VSerialException(
                VSerialErrorCode.NativeSetupApiError,
                $"创建端口 A ({portA}) 失败: {errA}",
                $"创建虚拟串口对 Pair {pairId}"
            );
        }

        // 3. 创建 Port B (Role = 1)
        ReportProgress(progress, 3, totalSteps, ChannelCreationStage.CreatingNode, portB, $"正在注册并安装设备节点 {portB}...");
        _logger.Info($"正在生成 Port B ({portB}, Role 1)...");
        bool successB = CreatePortNode(portB, (uint)pairId, 1, (uint)ChannelType.Pair, emulateBaudRate, out string errB, out bool installedB, null, friendlyB, descB);
        if (!successB)
        {
            // 自动原子回滚 Port A
            _logger.Warning($"创建 Port B 失败，正在执行回滚以清理孤立的 Port A ({portA})...");
            try
            {
                RemovePairInternal(pairId);
            }
            catch (Exception ex)
            {
                _logger.Error($"回滚清理 Port A 异常: {ex.Message}", ex);
            }

            throw new VSerialException(
                VSerialErrorCode.DeviceCreationRollback,
                $"创建端口 B ({portB}) 失败，已自动回滚销毁对应的 Port A ({portA})。错误原因: {errB}",
                $"创建虚拟串口对 Pair {pairId}"
            );
        }

        var displayNames = new Dictionary<string, (string FriendlyName, string DeviceDesc)>(StringComparer.OrdinalIgnoreCase)
        {
            [portA] = (friendlyA, descA),
            [portB] = (friendlyB, descB)
        };

        // 4. 先写入友好名称与设备描述；仅在单节点 DiInstallDevice 失败或快速轮询未就绪时回退触发全量驱动更新
        ReportProgress(progress, 4, totalSteps, ChannelCreationStage.ApplyingNames, null, "正在写入设备友好名称并清理端口表...");
        ApplyDisplayNamesForChannelInternal(pairId, displayNames);

        bool allNodesInstalled = installedA && installedB;
        VirtualPortPair? createdPair = null;

        if (allNodesInstalled)
        {
            ReportProgress(progress, 5, totalSteps, ChannelCreationStage.WaitingReady, null, "正在等待 Windows UMDF 驱动就绪...");
            createdPair = WaitForChannelReady(pairId, maxAttempts: 6);
        }

        if (createdPair == null || createdPair.Status != PairStatus.Normal)
        {
            _logger.Info($"Pair {pairId} 尚未通过单节点安装直接就绪 (allInstalled={allNodesInstalled})，正在触发回退全量驱动更新...");
            ReportProgress(progress, 4, totalSteps, ChannelCreationStage.FallbackDriverUpdate, null, "正在触发 PnP 驱动补偿更新...");
            TriggerDriverUpdate();

            // 全量更新可能触发 MsPorts.dll 重写友好名称，此处再次写入并清理
            ReportProgress(progress, 4, totalSteps, ChannelCreationStage.ApplyingNames, null, "正在写入设备友好名称并清理端口表...");
            ApplyDisplayNamesForChannelInternal(pairId, displayNames);

            ReportProgress(progress, 5, totalSteps, ChannelCreationStage.WaitingReady, null, "正在等待 Windows UMDF 驱动就绪...");
            createdPair = WaitForChannelReady(pairId, maxAttempts: 15);
        }

        ReportProgress(progress, totalSteps, totalSteps, ChannelCreationStage.Completed, null, "通道已就绪，正在刷新列表...");
        _logger.Info($"成功创建并启动虚拟串口对: Pair {pairId} ({portA} <-> {portB})");

        return createdPair ?? new VirtualPortPair
        {
            PairId = pairId,
            PortA = new VirtualPortInfo { PortName = portA, PairId = pairId, Role = PortRole.RoleA, IsStarted = true },
            PortB = new VirtualPortInfo { PortName = portB, PairId = pairId, Role = PortRole.RoleB, IsStarted = true },
            HasPortA = true,
            HasPortB = true
        };
    }

    private VirtualPortPair CreateChannelInternal(
        int channelId,
        ChannelType channelType,
        IReadOnlyList<string> sourcePorts,
        IReadOnlyList<string> targetPorts,
        bool emulateBaudRate,
        IReadOnlyList<string>? physicalPorts = null,
        IProgress<ChannelCreationProgress>? progress = null)
    {
        var physList = physicalPorts ?? Array.Empty<string>();
        _logger.Info($"开始创建多拓扑虚拟串口通道: ID {channelId} ({channelType}, Physical=[{string.Join(",", physList)}], EmulateBaud={emulateBaudRate})...");
        ReportProgress(progress, 1, 4, ChannelCreationStage.Validating, null, "正在检查端口与通道冲突...");

        var existingPairs = ListPairsInternal();
        if (existingPairs.Any(p => p.PairId == channelId))
        {
            throw new VSerialException(
                VSerialErrorCode.PairIdAlreadyExists,
                $"通道 ID {channelId} 已经存在，请指定另一个 ID 或先删除已有通道。",
                $"创建虚拟串口通道 ID {channelId}"
            );
        }

        var occupied = SystemPortDetector.GetSystemActivePorts();
        var occupiedPhysicalPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in existingPairs)
        {
            foreach (var port in p.AllPorts)
            {
                if (!string.IsNullOrWhiteSpace(port.PortName))
                {
                    occupied.Add(port.PortName);
                }
            }

            foreach (var binding in p.BridgeBindings)
            {
                if (!string.IsNullOrWhiteSpace(binding.PhysicalPort))
                {
                    occupiedPhysicalPorts.Add(SystemPortDetector.NormalizePortName(binding.PhysicalPort));
                }
            }

            if (!string.IsNullOrWhiteSpace(p.PhysicalPortName))
            {
                occupiedPhysicalPorts.Add(SystemPortDetector.NormalizePortName(p.PhysicalPortName));
            }
        }

        foreach (var port in sourcePorts.Concat(targetPorts))
        {
            if (occupied.Contains(port))
            {
                throw VSerialException.CreatePortConflict(port, $"创建虚拟串口通道 ID {channelId}");
            }
        }

        // 防止重复占用已被其他通道绑定的物理硬件 COM 口
        foreach (var physPort in physList)
        {
            if (occupiedPhysicalPorts.Contains(SystemPortDetector.NormalizePortName(physPort)))
            {
                throw VSerialException.CreatePortConflict(physPort, $"创建虚拟串口通道 ID {channelId}");
            }
        }

        // 按 Role A (源端) -> Role B (目标端) 依次创建设备节点，失败则原子回滚
        var nodesToCreate = new List<(string PortName, uint Role, string? PhysicalTag)>();
        if (physList.Count > 0)
        {
            int bridgeIndex = 0;
            string AllocateBridgeName() => $"VSERIAL_BR_{channelId}_{bridgeIndex++}";

            if (channelType == ChannelType.Split)
            {
                // Split：1 个物理源端 -> N 个虚拟目标端
                nodesToCreate.Add((AllocateBridgeName(), 0, physList[0]));
                foreach (var p in targetPorts)
                {
                    nodesToCreate.Add((p, 1, null));
                }
            }
            else
            {
                // Join：N 个物理源端 -> 1 个虚拟目标端
                foreach (var phys in physList)
                {
                    nodesToCreate.Add((AllocateBridgeName(), 0, phys));
                }
                foreach (var p in targetPorts)
                {
                    nodesToCreate.Add((p, 1, null));
                }
            }
        }
        else
        {
            foreach (var p in sourcePorts)
            {
                nodesToCreate.Add((p, 0, null));
            }
            foreach (var p in targetPorts)
            {
                nodesToCreate.Add((p, 1, null));
            }
        }

        int totalSteps = nodesToCreate.Count + 3; // 1校验 + N节点 + 写显示名 + 等待就绪
        bool allNodesInstalled = true;
        var displayNameMap = new Dictionary<string, (string FriendlyName, string DeviceDesc)>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < nodesToCreate.Count; i++)
        {
            var (portName, role, physicalTag) = nodesToCreate[i];
            string displayNodeLabel = !string.IsNullOrWhiteSpace(physicalTag)
                ? $"{physicalTag} (Bridge)"
                : portName;
            ReportProgress(progress, i + 2, totalSteps, ChannelCreationStage.CreatingNode, displayNodeLabel, $"正在注册并安装设备节点 {displayNodeLabel}...");

            string desc = BuildDeviceDescription(
                portName,
                channelType,
                sourcePorts,
                targetPorts,
                physList,
                physicalTag);
            string friendly = BuildDeviceFriendlyName(
                portName,
                channelType,
                sourcePorts,
                targetPorts,
                physList,
                physicalTag);
            displayNameMap[portName] = (friendly, desc);

            if (!CreatePortNode(portName, (uint)channelId, role, (uint)channelType, emulateBaudRate, out string errMsg, out bool nodeInstalled, physicalTag, friendly, desc))
            {
                _logger.Warning($"创建节点 {portName} 失败，正在回滚通道 ID {channelId}...");
                try
                {
                    RemovePairInternal(channelId);
                }
                catch (Exception ex)
                {
                    _logger.Error($"回滚清理通道 ID {channelId} 异常: {ex.Message}", ex);
                }

                throw new VSerialException(
                    VSerialErrorCode.DeviceCreationRollback,
                    $"创建端口 {portName} 失败，已自动回滚销毁通道 ID {channelId}。错误原因: {errMsg}",
                    $"创建虚拟串口通道 ID {channelId}"
                );
            }

            allNodesInstalled &= nodeInstalled;
        }

        // 先写入友好名称与设备描述并清理 MsPorts.dll 补写的 PortName
        int applyStep = nodesToCreate.Count + 2;
        int waitStep = nodesToCreate.Count + 3;
        ReportProgress(progress, applyStep, totalSteps, ChannelCreationStage.ApplyingNames, null, "正在写入设备友好名称并清理端口表...");
        ApplyDisplayNamesForChannelInternal(channelId, displayNameMap);

        // 仅在单节点 DiInstallDevice 失败或快速轮询未就绪时，才回退触发全量强刷驱动，避免拖慢创建并防止旧通道闪断
        VirtualPortPair? created = null;
        if (allNodesInstalled)
        {
            ReportProgress(progress, waitStep, totalSteps, ChannelCreationStage.WaitingReady, null, "正在等待 Windows UMDF 驱动就绪...");
            created = WaitForChannelReady(channelId, maxAttempts: 6);
        }

        if (created == null || created.Status != PairStatus.Normal)
        {
            _logger.Info($"通道 ID {channelId} 尚未通过单节点安装直接就绪 (allInstalled={allNodesInstalled})，正在触发回退全量驱动更新...");
            ReportProgress(progress, applyStep, totalSteps, ChannelCreationStage.FallbackDriverUpdate, null, "正在触发 PnP 驱动补偿更新...");
            TriggerDriverUpdate();

            // 驱动补偿更新后再次写入友好名称并清理幽灵 PortName
            ReportProgress(progress, applyStep, totalSteps, ChannelCreationStage.ApplyingNames, null, "正在写入设备友好名称并清理端口表...");
            ApplyDisplayNamesForChannelInternal(channelId, displayNameMap);

            ReportProgress(progress, waitStep, totalSteps, ChannelCreationStage.WaitingReady, null, "正在等待 Windows UMDF 驱动就绪...");
            created = WaitForChannelReady(channelId, maxAttempts: 15);
        }

        ReportProgress(progress, totalSteps, totalSteps, ChannelCreationStage.Completed, null, "通道已就绪，正在刷新列表...");

        if (created != null)
        {
            return created;
        }

        var fallback = new VirtualPortPair
        {
            PairId = channelId,
            ChannelType = channelType,
            PhysicalPortName = physList.Count > 0 ? physList[0] : null
        };
        foreach (var (portName, role, physicalTag) in nodesToCreate)
        {
            var info = new VirtualPortInfo
            {
                PortName = portName,
                PairId = channelId,
                Role = (PortRole)role,
                ChannelType = channelType,
                IsStarted = true,
                EmulateBaudRate = emulateBaudRate,
                PhysicalPortName = physicalTag
            };
            fallback.Ports.Add(info);
            if (role == 0 && !fallback.HasPortA)
            {
                fallback.PortA = info;
                fallback.HasPortA = true;
            }
            else if (role != 0 && !fallback.HasPortB)
            {
                fallback.PortB = info;
                fallback.HasPortB = true;
            }
        }
        return fallback;
    }

    /// <summary>
    /// 生成写入 Windows SPDRP_DEVICEDESC 的设备描述（VOFA+ / Qt QSerialPortInfo::description() 读取此字段）
    /// </summary>
    public static string BuildDeviceDescription(
        string portName,
        ChannelType channelType,
        IReadOnlyList<string> sourcePorts,
        IReadOnlyList<string> targetPorts,
        IReadOnlyList<string>? physicalPorts = null,
        string? selfPhysicalPort = null)
    {
        if (!string.IsNullOrWhiteSpace(selfPhysicalPort))
        {
            return $"VSerial Internal Bridge [{selfPhysicalPort}]";
        }

        var physList = physicalPorts ?? Array.Empty<string>();

        switch (channelType)
        {
            case ChannelType.Join:
            {
                var joinSources = physList.Count > 0 ? physList : sourcePorts;
                bool isTarget = targetPorts.Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));
                if (isTarget && joinSources.Count > 0)
                {
                    return $"VSerial Join [{string.Join("+", joinSources)}]";
                }
                return "VSerial Join Source";
            }

            case ChannelType.Split:
            {
                string srcName = physList.Count > 0
                    ? physList[0]
                    : (sourcePorts.Count > 0 ? sourcePorts[0] : string.Empty);
                bool isSource = physList.Count == 0 &&
                                sourcePorts.Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));
                if (!isSource && !string.IsNullOrWhiteSpace(srcName))
                {
                    return $"VSerial Split [{srcName}]";
                }
                return "VSerial Split Source";
            }

            case ChannelType.Loopback:
                return "VSerial Loopback";

            case ChannelType.Bundle:
            {
                var members = sourcePorts.Concat(targetPorts).ToList();
                if (members.Count > 0)
                {
                    string summary = members.Count > 4
                        ? string.Join("+", members.Take(4)) + "+..."
                        : string.Join("+", members);
                    return $"VSerial Bundle [{summary}]";
                }
                return "VSerial Bundle";
            }

            case ChannelType.Pair:
            default:
            {
                if (sourcePorts.Count >= 1 && targetPorts.Count >= 1)
                {
                    return $"VSerial Pair [{sourcePorts[0]}<->{targetPorts[0]}]";
                }
                return "VSerial Virtual Port";
            }
        }
    }

    /// <summary>
    /// 生成写入 Windows 设备管理器 SPDRP_FRIENDLYNAME 的可读端口名称（同时保持 COMx 端口名不变）
    /// </summary>
    public static string BuildDeviceFriendlyName(
        string portName,
        ChannelType channelType,
        IReadOnlyList<string> sourcePorts,
        IReadOnlyList<string> targetPorts,
        IReadOnlyList<string>? physicalPorts = null,
        string? selfPhysicalPort = null)
    {
        string desc = BuildDeviceDescription(portName, channelType, sourcePorts, targetPorts, physicalPorts, selfPhysicalPort);
        return $"{desc} ({portName})";
    }

    private void SetDeviceDisplayNames(SafeDeviceInfoSetHandle devInfo, ref SP_DEVINFO_DATA devData, string friendlyName, string deviceDesc)
    {
        try
        {
            byte[] friendlyBytes = Encoding.Unicode.GetBytes(friendlyName + "\0");
            NativeMethods.SetupDiSetDeviceRegistryPropertyW(
                devInfo,
                ref devData,
                NativeConstants.SPDRP_FRIENDLYNAME,
                friendlyBytes,
                (uint)friendlyBytes.Length);

            byte[] descBytes = Encoding.Unicode.GetBytes(deviceDesc + "\0");
            NativeMethods.SetupDiSetDeviceRegistryPropertyW(
                devInfo,
                ref devData,
                NativeConstants.SPDRP_DEVICEDESC,
                descBytes,
                (uint)descBytes.Length);
        }
        catch (Exception ex)
        {
            _logger.Debug($"设置设备显示名称 '{friendlyName}' / '{deviceDesc}' 失败: {ex.Message}");
        }
    }

    private void ApplyDisplayNamesForChannelInternal(
        int channelId,
        IReadOnlyDictionary<string, (string FriendlyName, string DeviceDesc)> portDisplayNames)
    {
        if (portDisplayNames.Count == 0)
        {
            return;
        }

        using var devInfo = NativeMethods.SetupDiGetClassDevsW(
            NativeConstants.GUID_DEVCLASS_PORTS,
            null,
            IntPtr.Zero,
            NativeConstants.DIGCF_PRESENT
        );

        if (devInfo.IsInvalid)
        {
            return;
        }

        var devData = SP_DEVINFO_DATA.Create();
        uint index = 0;

        while (NativeMethods.SetupDiEnumDeviceInfo(devInfo, index, ref devData))
        {
            index++;
            string? hwId = GetDeviceHardwareId(devInfo, ref devData);
            if (!string.Equals(hwId, NativeConstants.VSERIAL_HARDWARE_ID, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var hKey = NativeMethods.SetupDiOpenDevRegKey(
                devInfo,
                ref devData,
                NativeConstants.DICS_FLAG_GLOBAL,
                0,
                NativeConstants.DIREG_DEV,
                NativeConstants.KEY_QUERY_VALUE | NativeConstants.KEY_SET_VALUE
            );

            if (hKey.IsInvalid)
            {
                continue;
            }

            if (ReadDwordRegistryValue(hKey, "PairId") != (uint)channelId)
            {
                continue;
            }

            // 内部物理桥接节点优先读取 BridgePortName，并清除 MsPorts.dll 自动补写的 PortName
            string bridgePortName = ReadStringRegistryValue(hKey, "BridgePortName");
            string portName;
            if (!string.IsNullOrWhiteSpace(bridgePortName))
            {
                portName = bridgePortName;
                NativeMethods.RegDeleteValueW(hKey, "PortName");
            }
            else
            {
                portName = ReadStringRegistryValue(hKey, "PortName");
            }
            if (!string.IsNullOrWhiteSpace(portName) &&
                portDisplayNames.TryGetValue(portName, out var names))
            {
                SetDeviceDisplayNames(devInfo, ref devData, names.FriendlyName, names.DeviceDesc);
            }
        }
    }

    private bool CreatePortNode(string portName, uint pairId, uint role, uint channelType, bool emulateBaudRate, out string errorMsg, out bool driverInstalled, string? physicalPortName = null, string? friendlyName = null, string? deviceDesc = null)
    {
        errorMsg = string.Empty;
        driverInstalled = false;

        using var devInfo = NativeMethods.SetupDiCreateDeviceInfoList(NativeConstants.GUID_DEVCLASS_PORTS, IntPtr.Zero);
        if (devInfo.IsInvalid)
        {
            errorMsg = $"SetupDiCreateDeviceInfoList 失败，错误码: {Marshal.GetLastWin32Error()}";
            return false;
        }

        var devData = SP_DEVINFO_DATA.Create();
        if (!NativeMethods.SetupDiCreateDeviceInfoW(
                devInfo,
                "Ports",
                NativeConstants.GUID_DEVCLASS_PORTS,
                null,
                IntPtr.Zero,
                NativeConstants.DICD_GENERATE_ID,
                ref devData))
        {
            errorMsg = $"SetupDiCreateDeviceInfoW 失败，错误码: {Marshal.GetLastWin32Error()}";
            return false;
        }

        // 设置硬件 ID: REG_MULTI_SZ 需要以两个 null (\0\0) 结尾
        byte[] hwIdBytes = Encoding.Unicode.GetBytes(NativeConstants.VSERIAL_HARDWARE_ID + "\0\0");
        if (!NativeMethods.SetupDiSetDeviceRegistryPropertyW(
                devInfo,
                ref devData,
                NativeConstants.SPDRP_HARDWAREID,
                hwIdBytes,
                (uint)hwIdBytes.Length))
        {
            errorMsg = $"设置硬件 ID 失败，错误码: {Marshal.GetLastWin32Error()}";
            return false;
        }

        // 注册设备节点
        if (!NativeMethods.SetupDiCallClassInstaller(NativeConstants.DIF_REGISTERDEVICE, devInfo, ref devData))
        {
            errorMsg = $"DIF_REGISTERDEVICE 注册设备失败，错误码: {Marshal.GetLastWin32Error()}";
            return false;
        }

        // 写入设备硬件参数到 Device Parameters 注册表键
        using (var hKey = NativeMethods.SetupDiCreateDevRegKeyW(
                   devInfo,
                   ref devData,
                   NativeConstants.DICS_FLAG_GLOBAL,
                   0,
                   NativeConstants.DIREG_DEV,
                   IntPtr.Zero,
                   null))
        {
            if (hKey.IsInvalid)
            {
                errorMsg = $"SetupDiCreateDevRegKeyW 创建设备注册表键失败，错误码: {Marshal.GetLastWin32Error()}";
                NativeMethods.SetupDiCallClassInstaller(NativeConstants.DIF_REMOVE, devInfo, ref devData);
                return false;
            }

            // 内部物理桥接节点只写 BridgePortName + PhysicalPort，绝不写入 PortName，避免任何第三方工具识别为 COM 口
            if (!string.IsNullOrWhiteSpace(physicalPortName))
            {
                byte[] bridgeBytes = Encoding.Unicode.GetBytes(portName + "\0");
                NativeMethods.RegSetValueExW(hKey, "BridgePortName", 0, NativeConstants.REG_SZ, bridgeBytes, (uint)bridgeBytes.Length);

                byte[] physBytes = Encoding.Unicode.GetBytes(physicalPortName + "\0");
                NativeMethods.RegSetValueExW(hKey, "PhysicalPort", 0, NativeConstants.REG_SZ, physBytes, (uint)physBytes.Length);
            }
            else
            {
                byte[] portBytes = Encoding.Unicode.GetBytes(portName + "\0");
                NativeMethods.RegSetValueExW(hKey, "PortName", 0, NativeConstants.REG_SZ, portBytes, (uint)portBytes.Length);
            }

            // 写入 PairId
            byte[] pairIdBytes = BitConverter.GetBytes(pairId);
            NativeMethods.RegSetValueExW(hKey, "PairId", 0, NativeConstants.REG_DWORD, pairIdBytes, (uint)pairIdBytes.Length);

            // 写入 PairRole
            byte[] roleBytes = BitConverter.GetBytes(role);
            NativeMethods.RegSetValueExW(hKey, "PairRole", 0, NativeConstants.REG_DWORD, roleBytes, (uint)roleBytes.Length);

            // 写入 ChannelType (0=Pair, 1=Loopback, 2=Split, 3=Join, 4=Bundle)
            byte[] channelTypeBytes = BitConverter.GetBytes(channelType);
            NativeMethods.RegSetValueExW(hKey, "ChannelType", 0, NativeConstants.REG_DWORD, channelTypeBytes, (uint)channelTypeBytes.Length);

            // 写入 EmulateBaudRate（0=高速直通, 1=严格波特率仿真限速）
            byte[] emulateBytes = BitConverter.GetBytes(emulateBaudRate ? 1u : 0u);
            NativeMethods.RegSetValueExW(hKey, "EmulateBaudRate", 0, NativeConstants.REG_DWORD, emulateBytes, (uint)emulateBytes.Length);
        }

        // 优先尝试从 Windows DriverStore 中直接为新创建的虚拟设备安装驱动 (无感静默快速启动)
        try
        {
            driverInstalled = NativeMethods.DiInstallDevice(IntPtr.Zero, devInfo, ref devData, IntPtr.Zero, 0, out _);
            if (!driverInstalled)
            {
                _logger.Debug($"单设备 DiInstallDevice 返回 false ({portName})，错误码: {Marshal.GetLastWin32Error()} (将按需回退触发 TriggerDriverUpdate)");
            }
        }
        catch (Exception ex)
        {
            driverInstalled = false;
            _logger.Debug($"单设备 DiInstallDevice 尝试异常: {ex.Message} (将按需回退触发 TriggerDriverUpdate)");
        }

        // 立即清理 DiInstallDevice 期间可能由 MsPorts.dll 自动补写的 PortName，防止幽灵 COM 口暴露
        if (!string.IsNullOrWhiteSpace(physicalPortName))
        {
            using var hCleanupKey = NativeMethods.SetupDiOpenDevRegKey(
                devInfo,
                ref devData,
                NativeConstants.DICS_FLAG_GLOBAL,
                0,
                NativeConstants.DIREG_DEV,
                NativeConstants.KEY_SET_VALUE);
            if (!hCleanupKey.IsInvalid)
            {
                NativeMethods.RegDeleteValueW(hCleanupKey, "PortName");
            }
        }

        if (!string.IsNullOrWhiteSpace(friendlyName) && !string.IsNullOrWhiteSpace(deviceDesc))
        {
            SetDeviceDisplayNames(devInfo, ref devData, friendlyName, deviceDesc);
        }

        return true;
    }

    private void SetPairEnabledInternal(int pairId, bool enabled)
    {
        _logger.Info($"正在{(enabled ? "启用" : "禁用")}虚拟串口对 ID {pairId}...");

        using var devInfo = NativeMethods.SetupDiGetClassDevsW(
            NativeConstants.GUID_DEVCLASS_PORTS,
            null,
            IntPtr.Zero,
            NativeConstants.DIGCF_PRESENT
        );

        if (devInfo.IsInvalid)
        {
            throw new VSerialException(
                VSerialErrorCode.NativeSetupApiError,
                $"无法获取设备列表，错误码: {Marshal.GetLastWin32Error()}",
                $"{(enabled ? "启用" : "禁用")}虚拟串口配对 ID {pairId}"
            );
        }

        var devData = SP_DEVINFO_DATA.Create();
        uint index = 0;
        int matchedCount = 0;

        while (NativeMethods.SetupDiEnumDeviceInfo(devInfo, index, ref devData))
        {
            index++;
            string? hwId = GetDeviceHardwareId(devInfo, ref devData);
            if (!string.Equals(hwId, NativeConstants.VSERIAL_HARDWARE_ID, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var hKey = NativeMethods.SetupDiOpenDevRegKey(
                devInfo,
                ref devData,
                NativeConstants.DICS_FLAG_GLOBAL,
                0,
                NativeConstants.DIREG_DEV,
                NativeConstants.KEY_QUERY_VALUE
            );

            if (hKey.IsInvalid)
            {
                continue;
            }

            uint devPairId = ReadDwordRegistryValue(hKey, "PairId");
            if (devPairId != (uint)pairId)
            {
                continue;
            }

            uint cr = enabled
                ? NativeMethods.CM_Enable_DevNode(devData.DevInst, 0)
                : NativeMethods.CM_Disable_DevNode(devData.DevInst, 0);

            if (cr != NativeConstants.CR_SUCCESS)
            {
                throw new VSerialException(
                    VSerialErrorCode.NativeSetupApiError,
                    $"{(enabled ? "启用" : "禁用")}设备节点失败，CfgMgr 返回码: 0x{cr:X8}",
                    $"{(enabled ? "启用" : "禁用")}虚拟串口配对 ID {pairId}"
                );
            }

            matchedCount++;
        }

        if (matchedCount == 0)
        {
            throw new VSerialException(
                VSerialErrorCode.PairNotFound,
                $"未找到配对组 ID 为 {pairId} 的虚拟串口设备。",
                $"{(enabled ? "启用" : "禁用")}虚拟串口配对 ID {pairId}"
            );
        }

        _logger.Info($"已{(enabled ? "启用" : "禁用")}虚拟串口对 ID {pairId} (共 {matchedCount} 个节点)。");
    }

    private void RemovePairInternal(int pairId)
    {
        _logger.Info($"正在查找并删除虚拟串口对 ID {pairId}...");

        using var devInfo = NativeMethods.SetupDiGetClassDevsW(
            NativeConstants.GUID_DEVCLASS_PORTS,
            null,
            IntPtr.Zero,
            NativeConstants.DIGCF_PRESENT
        );

        if (devInfo.IsInvalid)
        {
            throw new VSerialException(
                VSerialErrorCode.NativeSetupApiError,
                $"无法获取设备列表，错误码: {Marshal.GetLastWin32Error()}",
                $"删除虚拟串口配对 ID {pairId}"
            );
        }

        var devData = SP_DEVINFO_DATA.Create();
        uint index = 0;
        int removeCount = 0;
        var removedPdos = new List<string>();

        while (NativeMethods.SetupDiEnumDeviceInfo(devInfo, index, ref devData))
        {
            string? hwId = GetDeviceHardwareId(devInfo, ref devData);
            if (string.Equals(hwId, NativeConstants.VSERIAL_HARDWARE_ID, StringComparison.OrdinalIgnoreCase))
            {
                using var hKey = NativeMethods.SetupDiOpenDevRegKey(
                    devInfo,
                    ref devData,
                    NativeConstants.DICS_FLAG_GLOBAL,
                    0,
                    NativeConstants.DIREG_DEV,
                    NativeConstants.KEY_QUERY_VALUE
                );

                if (!hKey.IsInvalid)
                {
                    uint devPairId = ReadDwordRegistryValue(hKey, "PairId");
                    if (devPairId == (uint)pairId)
                    {
                        string? pdoName = GetDevicePdoName(devInfo, ref devData);
                        if (NativeMethods.SetupDiCallClassInstaller(NativeConstants.DIF_REMOVE, devInfo, ref devData))
                        {
                            if (!string.IsNullOrWhiteSpace(pdoName))
                            {
                                removedPdos.Add(pdoName);
                            }
                            removeCount++;
                            continue; // 成功移除后下标无需递增
                        }
                    }
                }
            }

            index++;
        }

        if (removeCount == 0)
        {
            throw new VSerialException(
                VSerialErrorCode.PairNotFound,
                $"未找到配对组 ID 为 {pairId} 的虚拟串口设备，可能该端口已被移除。",
                $"删除虚拟串口配对 ID {pairId}"
            );
        }

        // 兜底清理已移除设备或历史遗留的 SERIALCOMM 孤儿 PDO 键值
        CleanupSerialCommEntries(removedPdos, cleanupOrphans: true);

        _logger.Info($"成功删除虚拟串口对 ID {pairId} (共销毁 {removeCount} 个端口节点)。");
    }

    private void RemoveAllPairsInternal()
    {
        _logger.Info("正在清空所有虚拟串口对...");

        using var devInfo = NativeMethods.SetupDiGetClassDevsW(
            NativeConstants.GUID_DEVCLASS_PORTS,
            null,
            IntPtr.Zero,
            NativeConstants.DIGCF_PRESENT
        );

        if (devInfo.IsInvalid)
        {
            throw new VSerialException(
                VSerialErrorCode.NativeSetupApiError,
                $"无法获取设备列表，错误码: {Marshal.GetLastWin32Error()}",
                "清空所有虚拟串口对"
            );
        }

        var devData = SP_DEVINFO_DATA.Create();
        uint index = 0;
        int removeCount = 0;
        var removedPdos = new List<string>();

        while (NativeMethods.SetupDiEnumDeviceInfo(devInfo, index, ref devData))
        {
            string? hwId = GetDeviceHardwareId(devInfo, ref devData);
            if (string.Equals(hwId, NativeConstants.VSERIAL_HARDWARE_ID, StringComparison.OrdinalIgnoreCase))
            {
                string? pdoName = GetDevicePdoName(devInfo, ref devData);
                if (NativeMethods.SetupDiCallClassInstaller(NativeConstants.DIF_REMOVE, devInfo, ref devData))
                {
                    if (!string.IsNullOrWhiteSpace(pdoName))
                    {
                        removedPdos.Add(pdoName);
                    }
                    removeCount++;
                    continue;
                }
            }

            index++;
        }

        // 即使当前已无现存 VSerial 设备节点，也主动清理历史遗留的 SERIALCOMM 孤儿 PDO 残留
        CleanupSerialCommEntries(removedPdos, cleanupOrphans: true);

        _logger.Info($"已完成清空操作，累计移除 {removeCount} 个虚拟串口设备。");
    }

    private static readonly Regex GeneratedPdoNameRegex = new(@"^\\Device\\[0-9a-fA-F]{8}$", RegexOptions.Compiled);

    /// <summary>
    /// 判定某条 DEVICEMAP\SERIALCOMM 键值是否为已失效的 8 位十六进制根枚举/UMDF 孤儿 PDO（如 \Device\00000f7e）
    /// </summary>
    public static bool IsOrphanPdoSerialCommEntry(string valueName, ISet<string> livePdoNames)
    {
        if (string.IsNullOrWhiteSpace(valueName) || !GeneratedPdoNameRegex.IsMatch(valueName))
        {
            return false;
        }

        return !livePdoNames.Contains(valueName);
    }

    private static string? GetDevicePdoName(SafeDeviceInfoSetHandle devInfo, ref SP_DEVINFO_DATA devData)
    {
        byte[] buffer = new byte[512];
        if (NativeMethods.SetupDiGetDeviceRegistryPropertyW(
                devInfo,
                ref devData,
                NativeConstants.SPDRP_PHYSICAL_DEVICE_OBJECT_NAME,
                out _,
                buffer,
                (uint)buffer.Length,
                out _))
        {
            string raw = Encoding.Unicode.GetString(buffer);
            int nullPos = raw.IndexOf('\0');
            return nullPos >= 0 ? raw.Substring(0, nullPos) : raw;
        }

        return null;
    }

    private void CleanupSerialCommEntries(IEnumerable<string> removedPdoNames, bool cleanupOrphans)
    {
        try
        {
            using var serialKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: true);
            if (serialKey == null)
            {
                return;
            }

            // 1. 删除本次明确移除节点可能仍残留的 SERIALCOMM 映射
            foreach (var pdo in removedPdoNames)
            {
                if (!string.IsNullOrWhiteSpace(pdo) && serialKey.GetValue(pdo) != null)
                {
                    string port = serialKey.GetValue(pdo)?.ToString() ?? string.Empty;
                    serialKey.DeleteValue(pdo, throwOnMissingValue: false);
                    _logger.Info($"已清理残留 SERIALCOMM 映射: {pdo} ({port})");
                }
            }

            if (!cleanupOrphans)
            {
                return;
            }

            // 2. 枚举当前全系统存活设备的 PDO，仅安全清理失效的 \Device\<8位十六进制> 孤儿键值
            using var allDevInfo = NativeMethods.SetupDiGetClassDevsW(
                Guid.Empty,
                null,
                IntPtr.Zero,
                NativeConstants.DIGCF_ALLCLASSES | NativeConstants.DIGCF_PRESENT);
            if (allDevInfo.IsInvalid)
            {
                _logger.Debug($"枚举存活设备 PDO 失败 (错误码: {Marshal.GetLastWin32Error()})，跳过孤儿 SERIALCOMM 清理。");
                return;
            }

            var livePdos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var devData = SP_DEVINFO_DATA.Create();
            uint index = 0;
            while (NativeMethods.SetupDiEnumDeviceInfo(allDevInfo, index++, ref devData))
            {
                string? pdo = GetDevicePdoName(allDevInfo, ref devData);
                if (!string.IsNullOrWhiteSpace(pdo))
                {
                    livePdos.Add(pdo);
                }
            }

            foreach (var valueName in serialKey.GetValueNames())
            {
                if (IsOrphanPdoSerialCommEntry(valueName, livePdos))
                {
                    string port = serialKey.GetValue(valueName)?.ToString() ?? string.Empty;
                    serialKey.DeleteValue(valueName, throwOnMissingValue: false);
                    _logger.Info($"已清理历史孤儿 SERIALCOMM 映射: {valueName} ({port})");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"清理 SERIALCOMM 孤儿残留时忽略异常: {ex.Message}");
        }
    }

    private static string? GetDeviceHardwareId(SafeDeviceInfoSetHandle devInfo, ref SP_DEVINFO_DATA devData)
    {
        byte[] buffer = new byte[512];
        if (NativeMethods.SetupDiGetDeviceRegistryPropertyW(
                devInfo,
                ref devData,
                NativeConstants.SPDRP_HARDWAREID,
                out _,
                buffer,
                (uint)buffer.Length,
                out _))
        {
            string raw = Encoding.Unicode.GetString(buffer);
            int nullPos = raw.IndexOf('\0');
            return nullPos >= 0 ? raw.Substring(0, nullPos) : raw;
        }

        return null;
    }

    private static uint ReadDwordRegistryValue(SafeRegistryHandle hKey, string valueName)
    {
        byte[] buffer = new byte[sizeof(uint)];
        uint size = (uint)buffer.Length;
        uint res = NativeMethods.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, buffer, ref size);
        return res == NativeConstants.ERROR_SUCCESS ? BitConverter.ToUInt32(buffer, 0) : 0;
    }

    private static string ReadStringRegistryValue(SafeRegistryHandle hKey, string valueName)
    {
        byte[] buffer = new byte[256];
        uint size = (uint)buffer.Length;
        uint res = NativeMethods.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, buffer, ref size);
        if (res == NativeConstants.ERROR_SUCCESS)
        {
            string str = Encoding.Unicode.GetString(buffer, 0, (int)size);
            int nullPos = str.IndexOf('\0');
            return nullPos >= 0 ? str.Substring(0, nullPos) : str;
        }

        return string.Empty;
    }

    private static void ReportProgress(
        IProgress<ChannelCreationProgress>? progress,
        int stepIndex,
        int totalSteps,
        string stage,
        string? detail,
        string defaultMessage)
    {
        progress?.Report(new ChannelCreationProgress
        {
            StepIndex = stepIndex,
            TotalSteps = totalSteps,
            Stage = stage,
            Detail = detail,
            DefaultMessage = defaultMessage
        });
    }

    private VirtualPortPair? WaitForChannelReady(int channelId, int maxAttempts)
    {
        VirtualPortPair? pair = null;
        for (int i = 0; i < maxAttempts; i++)
        {
            pair = ListPairsInternal().FirstOrDefault(p => p.PairId == channelId);
            if (pair != null && pair.Status == PairStatus.Normal)
            {
                return pair;
            }
            Thread.Sleep(100);
        }

        return pair ?? ListPairsInternal().FirstOrDefault(p => p.PairId == channelId);
    }

    private void TriggerDriverUpdate()
    {
        try
        {
            string[] searchNames =
            {
                Path.Combine("driver", "virtualserial2um.inf"),
                "virtualserial2um.inf",
                Path.Combine("installer", "driver", "virtualserial2um.inf"),
                Path.Combine("VirtualSerial2um", "virtualserial2um.inf"),
                Path.Combine("src", "Driver", "VirtualSerial2um", "x64", "Release", "VirtualSerial2um", "virtualserial2um.inf"),
                Path.Combine("dist", "VSerial", "virtualserial2um.inf")
            };

            string? inf = ProbeFileUpwards(searchNames);
            if (!string.IsNullOrEmpty(inf))
            {
                _logger.Info($"正在触发即插即用驱动更新并重载设备 (INF: {inf})...");
                bool ok = NativeMethods.UpdateDriverForPlugAndPlayDevicesW(
                    IntPtr.Zero,
                    NativeConstants.VSERIAL_HARDWARE_ID,
                    Path.GetFullPath(inf),
                    NativeConstants.INSTALLFLAG_FORCE,
                    out _
                );

                if (!ok)
                {
                    _logger.Warning($"UpdateDriverForPlugAndPlayDevicesW 返回失败，错误码: {Marshal.GetLastWin32Error()}");
                }
                else
                {
                    _logger.Info("UpdateDriverForPlugAndPlayDevicesW 设备驱动触发更新成功！");
                }
            }
            else
            {
                _logger.Warning("未找到 virtualserial2um.inf 驱动描述文件，跳过 UpdateDriverForPlugAndPlayDevicesW 触发。");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"触发即插即用驱动更新异常: {ex.Message}");
        }
    }

    private static string? ProbeFileUpwards(string[] relativeCandidates)
    {
        var rootPaths = new List<string>
        {
            AppDomain.CurrentDomain.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (var startPath in rootPaths)
        {
            var dir = new DirectoryInfo(startPath);
            while (dir != null && dir.Exists)
            {
                foreach (var rel in relativeCandidates)
                {
                    try
                    {
                        string candidate = Path.Combine(dir.FullName, rel);
                        if (File.Exists(candidate))
                        {
                            return Path.GetFullPath(candidate);
                        }
                    }
                    catch
                    {
                        // 忽略格式解析异常
                    }
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    #endregion
}
