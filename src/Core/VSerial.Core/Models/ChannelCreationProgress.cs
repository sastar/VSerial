using System;

namespace VSerial.Core.Models;

/// <summary>
/// 虚拟串口通道创建阶段常量定义
/// </summary>
public static class ChannelCreationStage
{
    public const string Validating = "Validating";
    public const string CreatingNode = "CreatingNode";
    public const string FallbackDriverUpdate = "FallbackDriverUpdate";
    public const string ApplyingNames = "ApplyingNames";
    public const string WaitingReady = "WaitingReady";
    public const string Completed = "Completed";
}

/// <summary>
/// 虚拟串口通道创建进度快照（供 UI/CLI 实时展示当前执行步骤与百分比）
/// </summary>
public sealed class ChannelCreationProgress
{
    /// <summary>
    /// 当前步骤序号（从 1 开始）
    /// </summary>
    public int StepIndex { get; init; }

    /// <summary>
    /// 总步骤数
    /// </summary>
    public int TotalSteps { get; init; }

    /// <summary>
    /// 当前阶段标识（参见 <see cref="ChannelCreationStage"/>）
    /// </summary>
    public string Stage { get; init; } = ChannelCreationStage.Validating;

    /// <summary>
    /// 阶段附加详情（如当前正在创建的端口名）
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// 默认中文提示文案（供无本地化层的 CLI 或日志直接使用）
    /// </summary>
    public string DefaultMessage { get; init; } = string.Empty;

    /// <summary>
    /// 当前完成百分比（0~100）
    /// </summary>
    public double Percentage => TotalSteps > 0
        ? Math.Clamp((double)StepIndex / TotalSteps * 100.0, 0.0, 100.0)
        : 0.0;
}
