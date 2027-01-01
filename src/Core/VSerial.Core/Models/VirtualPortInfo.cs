namespace VSerial.Core.Models;

/// <summary>
/// 单个虚拟串口设备节点详细信息模型
/// </summary>
public class VirtualPortInfo
{
    /// <summary>
    /// 端口名称 (例如 COM10)
    /// </summary>
    public string PortName { get; set; } = string.Empty;

    /// <summary>
    /// 所属配对组 ID
    /// </summary>
    public int PairId { get; set; }

    /// <summary>
    /// 端口角色 (RoleA 或 RoleB)
    /// </summary>
    public PortRole Role { get; set; } = PortRole.RoleA;

    /// <summary>
    /// 所属通道拓扑类型
    /// </summary>
    public ChannelType ChannelType { get; set; } = ChannelType.Pair;

    /// <summary>
    /// Windows PnP 设备实例 ID (Device Instance ID)
    /// </summary>
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>
    /// 设备是否已经处于正常运行启动状态 (DN_STARTED)
    /// </summary>
    public bool IsStarted { get; set; }

    /// <summary>
    /// Windows 设备管理器主动禁用问题码 (CM_PROB_DISABLED)
    /// </summary>
    public const uint ProblemCodeDisabled = 22;

    /// <summary>
    /// Windows 设备管理器问题代码 (若正常运行则为 0)
    /// </summary>
    public uint ProblemCode { get; set; }

    /// <summary>
    /// 设备是否被用户主动禁用 (CM_PROB_DISABLED = 22)
    /// </summary>
    public bool IsDisabled => !IsStarted && ProblemCode == ProblemCodeDisabled;

    /// <summary>
    /// 是否开启严格波特率仿真限速
    /// </summary>
    public bool EmulateBaudRate { get; set; }

    /// <summary>
    /// 若当前虚拟端口作为 Split/Join 的内部桥接端，记录其绑定的真实物理串口名称（如 COM3）
    /// </summary>
    public string? PhysicalPortName { get; set; }

    /// <summary>
    /// 是否为内部物理串口桥接节点
    /// </summary>
    public bool IsPhysicalBridge => !string.IsNullOrWhiteSpace(PhysicalPortName);

    /// <summary>
    /// 拓扑卡片中展示的端口名称（物理桥接节点直接显示真实物理端口名，隐藏内部 COM250 等编号）
    /// </summary>
    public string TopologyDisplayName => IsPhysicalBridge ? PhysicalPortName! : PortName;

    /// <summary>
    /// 人性化的端口运行状态中文描述
    /// </summary>
    public string StatusDescription
    {
        get
        {
            if (IsStarted && ProblemCode == 0)
            {
                return "正常运行";
            }

            return ProblemCode switch
            {
                1 => "设备未正确配置 (Code 1)",
                10 => "设备无法启动 (Code 10: 驱动可能未签名或加载失败)",
                18 => "请为此设备重新安装驱动程序 (Code 18)",
                ProblemCodeDisabled => "已禁用",
                28 => "未安装驱动程序 (Code 28)",
                31 => "驱动程序无法正常工作 (Code 31)",
                39 => "Windows 无法加载驱动程序 (Code 39: 驱动文件可能丢失或签名无效)",
                52 => "驱动程序数字签名无效或未受信任 (Code 52)",
                _ => $"设备异常 (代码 {ProblemCode})"
            };
        }
    }

    public override string ToString()
    {
        return $"{PortName} (Pair {PairId}, Role {Role}) - {StatusDescription}";
    }
}
