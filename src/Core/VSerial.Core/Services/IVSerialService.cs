using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Models;

namespace VSerial.Core.Services;

/// <summary>
/// 虚拟串口核心业务管理服务接口
/// </summary>
public interface IVSerialService
{
    /// <summary>
    /// 获取当前系统中所有虚拟串口对列表
    /// </summary>
    Task<IReadOnlyList<VirtualPortPair>> GetPairsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据 PairId 获取指定的虚拟串口对
    /// </summary>
    Task<VirtualPortPair?> GetPairByIdAsync(int pairId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 创建一对互联虚拟串口 (包含端口格式校验、重复防冲突检测、原子回滚机制)
    /// </summary>
    /// <param name="pairId">配对唯一组 ID</param>
    /// <param name="portA">A 端端口名称 (例如 COM10)</param>
    /// <param name="portB">B 端端口名称 (例如 COM11)</param>
    /// <param name="emulateBaudRate">是否启用严格波特率仿真限速</param>
    /// <param name="cancellationToken">取消标记</param>
    /// <param name="progress">可选的创建进度回调（实时汇报当前步骤与百分比）</param>
    /// <returns>创建成功的虚拟串口对模型</returns>
    Task<VirtualPortPair> CreatePairAsync(int pairId, string portA, string portB, bool emulateBaudRate = false, CancellationToken cancellationToken = default, IProgress<ChannelCreationProgress>? progress = null);

    /// <summary>
    /// 创建通用多拓扑虚拟串口通道（支持 Pair / Loopback / Split / Join / Bundle，以及 Split 单物理口与 Join 多物理口汇聚）
    /// </summary>
    Task<VirtualPortPair> CreateChannelAsync(
        int channelId,
        ChannelType channelType,
        IReadOnlyList<string> sourcePorts,
        IReadOnlyList<string> targetPorts,
        bool emulateBaudRate = false,
        string? physicalPortName = null,
        IReadOnlyList<string>? physicalPorts = null,
        CancellationToken cancellationToken = default,
        IProgress<ChannelCreationProgress>? progress = null);

    /// <summary>
    /// 获取系统中当前可用的物理硬件串口列表（已自动排除 VSerial 虚拟串口）
    /// </summary>
    Task<IReadOnlyList<string>> GetPhysicalPortsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 启用或禁用指定 PairId 的虚拟串口对设备节点
    /// </summary>
    Task SetPairEnabledAsync(int pairId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// 将当前所有虚拟串口对配置导出为 JSON 文件
    /// </summary>
    Task ExportProfileAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 从 JSON 配置文件批量导入并创建虚拟串口对（自动跳过冲突项），返回成功创建数量
    /// </summary>
    Task<int> ImportProfileAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除指定 PairId 的虚拟串口对
    /// </summary>
    Task DeletePairAsync(int pairId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 清除系统中所有已安装的虚拟串口对
    /// </summary>
    Task DeleteAllPairsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 智能分析当前系统环境，推荐下一个可用的 PairId 及未被占用的成对端口号
    /// </summary>
    Task<(int nextPairId, string suggestedPortA, string suggestedPortB)> SuggestNextPairAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取当前系统中所有已被占用的 COM 端口号集合 (包括物理串口与所有虚拟串口)
    /// </summary>
    Task<ISet<string>> GetOccupiedPortsAsync(CancellationToken cancellationToken = default);
}
