using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Models;

namespace VSerial.Core.Services;

/// <summary>
/// 虚拟串口实时状态监控与运行期控制服务接口
/// </summary>
public interface IPortMonitorService
{
    /// <summary>
    /// 通过只读监控子路径获取指定端口的实时运行指标快照
    /// </summary>
    Task<PortMetricsSnapshot> GetMetricsAsync(string portName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 动态开启或关闭指定端口的严格波特率仿真限速
    /// </summary>
    Task<bool> SetEmulateBaudRateAsync(string portName, bool enabled, CancellationToken cancellationToken = default);
}
