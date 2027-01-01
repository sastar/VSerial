namespace VSerial.Core.Models;

/// <summary>
/// 虚拟串口通道拓扑类型（与驱动层 CHANNEL_TYPE_* 常量一一对应）
/// </summary>
public enum ChannelType
{
    /// <summary>
    /// 成对直连 (1 ↔ 1 Null-Modem)
    /// </summary>
    Pair = 0,

    /// <summary>
    /// 单端口自环 (TX 直接回环至本端口 RX)
    /// </summary>
    Loopback = 1,

    /// <summary>
    /// 分流广播 (1 个主端口 ↔ N 个副端口)
    /// </summary>
    Split = 2,

    /// <summary>
    /// 汇聚通道 (N 个源端口 ↔ 1 个主端口)
    /// </summary>
    Join = 3,

    /// <summary>
    /// 全互联总线 (N ↔ N，任一端口发送广播至其余所有在线端口)
    /// </summary>
    Bundle = 4
}

/// <summary>
/// 虚拟串口配对端口角色
/// </summary>
public enum PortRole
{
    /// <summary>
    /// 配对的 A 端端口 (角色码 0)
    /// </summary>
    RoleA = 0,

    /// <summary>
    /// 配对的 B 端端口 (角色码 1)
    /// </summary>
    RoleB = 1
}

/// <summary>
/// 虚拟串口对运行状态枚举
/// </summary>
public enum PairStatus
{
    /// <summary>
    /// 正常运行：A、B 两端均已成功启动 (DN_STARTED)
    /// </summary>
    Normal,

    /// <summary>
    /// 已禁用：设备节点被用户主动停用 (CM_PROB_DISABLED = 22)
    /// </summary>
    Disabled,

    /// <summary>
    /// 存在设备故障：某端或两端驱动出现错误代码 (ProblemCode > 0)
    /// </summary>
    DeviceProblem,

    /// <summary>
    /// 配对残缺：仅存在单端设备，另一端缺失
    /// </summary>
    Incomplete
}

/// <summary>
/// 虚拟串口驱动运行状态
/// </summary>
public enum DriverOperationalStatus
{
    /// <summary>
    /// 驱动尚未预安装到系统驱动存储区 (DriverStore)
    /// </summary>
    NotInstalled,

    /// <summary>
    /// 驱动已安装但当前未激活或没有相关设备在运行
    /// </summary>
    InstalledIdle,

    /// <summary>
    /// 驱动已成功加载并正在为虚拟串口对提供数据中继
    /// </summary>
    Running
}

/// <summary>
/// 统一日志等级枚举
/// </summary>
public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}
