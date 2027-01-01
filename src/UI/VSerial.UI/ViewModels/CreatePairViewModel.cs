using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.UI.Common;
using VSerial.UI.Localization;

namespace VSerial.UI.ViewModels;

/// <summary>
/// 多端口列表中的单个可编辑端口项（用于 Split / Join / Bundle 动态增删）
/// </summary>
public class PortSlotItem : ViewModelBase
{
    private string _portName;
    private readonly Action _onChanged;

    public string PortName
    {
        get => _portName;
        set
        {
            if (SetProperty(ref _portName, value))
            {
                _onChanged();
            }
        }
    }

    public PortSlotItem(string portName, Action onChanged)
    {
        _portName = portName;
        _onChanged = onChanged;
    }
}

/// <summary>
/// 创建虚拟串口通道向导视图模型（支持 Pair / Split / Join / Loopback / Bundle）
/// </summary>
public class CreatePairViewModel : ViewModelBase
{
    private const int MaxChannelMembers = 16;

    private readonly IVSerialService _vserialService;

    private int _pairId = 1;
    private ChannelType _selectedChannelType = ChannelType.Pair;
    private string _portA = "COM10";
    private string _portB = "COM11";
    private string _extraPortsText = string.Empty;
    private bool _emulateBaudRate;
    private bool _usePhysicalPort;
    private string _selectedPhysicalPort = string.Empty;
    private string _validationError = string.Empty;
    private bool _isValid = true;
    private bool _isLoading = true;
    private bool _syncingExtraPorts;

    private ISet<string> _occupiedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private HashSet<int> _occupiedPairIds = new();

    public ICommand SelectChannelTypeCommand { get; }
    public ICommand AddExtraPortCommand { get; }
    public ICommand RemoveExtraPortCommand { get; }

    /// <summary>
    /// 动态多端口列表（用于 Split 目标端、Join 源端、Bundle 成员端）
    /// </summary>
    public ObservableCollection<PortSlotItem> ExtraPortItems { get; } = new();

    public int PairId
    {
        get => _pairId;
        set
        {
            if (SetProperty(ref _pairId, value))
            {
                ValidateInputs();
            }
        }
    }

    public ChannelType SelectedChannelType
    {
        get => _selectedChannelType;
        set
        {
            if (SetProperty(ref _selectedChannelType, value))
            {
                OnPropertyChanged(nameof(IsPairMode));
                OnPropertyChanged(nameof(IsLoopbackMode));
                OnPropertyChanged(nameof(IsSplitMode));
                OnPropertyChanged(nameof(IsJoinMode));
                OnPropertyChanged(nameof(IsBundleMode));
                OnPropertyChanged(nameof(ShowSingleSourcePort));
                OnPropertyChanged(nameof(ShowSingleTargetPort));
                OnPropertyChanged(nameof(ShowExtraPorts));
                OnPropertyChanged(nameof(CanUsePhysicalPort));
                OnPropertyChanged(nameof(UsePhysicalSourceList));
                OnPropertyChanged(nameof(JoinSourceCandidates));
                OnPropertyChanged(nameof(ExtraPortsLabel));
                OnPropertyChanged(nameof(AddExtraPortButtonText));
                OnPropertyChanged(nameof(ModeTipText));

                PopulateDefaultExtraPorts();
                NotifyExtraPortCommands();
                ValidateInputs();
            }
        }
    }

    public bool IsPairMode => SelectedChannelType == ChannelType.Pair;
    public bool IsLoopbackMode => SelectedChannelType == ChannelType.Loopback;
    public bool IsSplitMode => SelectedChannelType == ChannelType.Split;
    public bool IsJoinMode => SelectedChannelType == ChannelType.Join;
    public bool IsBundleMode => SelectedChannelType == ChannelType.Bundle;

    public bool ShowSingleSourcePort => SelectedChannelType is ChannelType.Pair or ChannelType.Loopback or ChannelType.Split;
    public bool ShowSingleTargetPort => SelectedChannelType is ChannelType.Pair or ChannelType.Join;
    public bool ShowExtraPorts => SelectedChannelType is ChannelType.Split or ChannelType.Join or ChannelType.Bundle;

    public bool CanRemoveExtraPort => ExtraPortItems.Count > (SelectedChannelType == ChannelType.Bundle ? 2 : 1);
    public bool CanAddExtraPort => GetTotalPortCount() < MaxChannelMembers;

    public string ExtraPortsLabel => SelectedChannelType switch
    {
        ChannelType.Split => LocalizationManager.GetString("Create_SplitTargetsTitle", "Target Ports (1→N)"),
        ChannelType.Join => LocalizationManager.GetString("Create_JoinSourcesTitle", "Source Ports (N→1)"),
        ChannelType.Bundle => LocalizationManager.GetString("Create_BundleMembersTitle", "Bus Member Ports (N↔N)"),
        _ => string.Empty
    };

    public string AddExtraPortButtonText => SelectedChannelType switch
    {
        ChannelType.Split => LocalizationManager.GetString("Btn_AddTargetPort", "Add Target Port"),
        ChannelType.Join => LocalizationManager.GetString("Btn_AddSourcePort", "Add Source Port"),
        ChannelType.Bundle => LocalizationManager.GetString("Btn_AddBusPort", "Add Bus Member"),
        _ => LocalizationManager.GetString("Btn_AddTargetPort", "Add Port")
    };

    public string ModeTipText => SelectedChannelType switch
    {
        ChannelType.Loopback => LocalizationManager.GetString("Create_Tip_Loopback", "Creates a single self-loopback COM port where transmitted data immediately returns to its own receive queue."),
        ChannelType.Split => LocalizationManager.GetString("Create_Tip_Split", "Broadcasts data from 1 source port to multiple target ports; any target can also reply to the source."),
        ChannelType.Join => LocalizationManager.GetString("Create_Tip_Join", "Aggregates multiple source ports into 1 target port; replies from the target are sent to open sources."),
        ChannelType.Bundle => LocalizationManager.GetString("Create_Tip_Bundle", "Creates a shared virtual serial bus where any member broadcasts to all other open members."),
        _ => LocalizationManager.GetString("Create_BannerTip", "The system will configure and activate a pair of full-duplex virtual COM ports.")
    };

    public string PortA
    {
        get => _portA;
        set
        {
            if (SetProperty(ref _portA, value))
            {
                ValidateInputs();
            }
        }
    }

    public string PortB
    {
        get => _portB;
        set
        {
            if (SetProperty(ref _portB, value))
            {
                ValidateInputs();
            }
        }
    }

    /// <summary>
    /// 多端口文本表示（与 ExtraPortItems 双向同步，兼容旧测试与脚本）
    /// </summary>
    public string ExtraPortsText
    {
        get => _extraPortsText;
        set
        {
            if (SetProperty(ref _extraPortsText, value))
            {
                if (!_syncingExtraPorts)
                {
                    SyncItemsFromText(value);
                }
                NotifyExtraPortCommands();
                ValidateInputs();
            }
        }
    }

    /// <summary>
    /// 是否启用严格波特率仿真限速（默认关闭，保持内存高速直通）
    /// </summary>
    public bool EmulateBaudRate
    {
        get => _emulateBaudRate;
        set => SetProperty(ref _emulateBaudRate, value);
    }

    public string ValidationError
    {
        get => _validationError;
        set
        {
            if (SetProperty(ref _validationError, value))
            {
                OnPropertyChanged(nameof(HasValidationError));
            }
        }
    }

    /// <summary>
    /// 是否存在校验错误提示
    /// </summary>
    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    public bool IsValid
    {
        get => _isValid;
        set => SetProperty(ref _isValid, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    /// <summary>
    /// 候选可用物理硬件串口列表
    /// </summary>
    public ObservableCollection<string> PhysicalPorts { get; } = new();

    /// <summary>
    /// 当前模式是否允许绑定物理硬件串口（仅 Split 与 Join 支持）
    /// </summary>
    public bool CanUsePhysicalPort => SelectedChannelType is ChannelType.Split or ChannelType.Join;

    /// <summary>
    /// 是否检测到系统物理硬件串口
    /// </summary>
    public bool HasDetectedPhysicalPorts => PhysicalPorts.Count > 0;

    /// <summary>
    /// 当前模式是否启用多物理源端下拉列表（Join + 物理串口模式）
    /// </summary>
    public bool UsePhysicalSourceList => IsJoinMode && UsePhysicalPort;

    /// <summary>
    /// Join 左侧源端列表的候选端口集合（勾选物理口时切为 PhysicalPorts，否则为 AvailablePorts）
    /// </summary>
    public ObservableCollection<string> JoinSourceCandidates =>
        UsePhysicalSourceList ? PhysicalPorts : AvailablePorts;

    /// <summary>
    /// 是否启用物理硬件串口接入（Split 为单个物理源端，Join 为多个物理源端）
    /// </summary>
    public bool UsePhysicalPort
    {
        get => _usePhysicalPort;
        set
        {
            if (SetProperty(ref _usePhysicalPort, value))
            {
                OnPropertyChanged(nameof(UsePhysicalSourceList));
                OnPropertyChanged(nameof(JoinSourceCandidates));
                if (IsJoinMode && value && PhysicalPorts.Count > 0)
                {
                    PopulateJoinPhysicalSources();
                }
                else if (IsJoinMode && !value)
                {
                    PopulateDefaultExtraPorts();
                }
                ValidateInputs();
            }
        }
    }

    /// <summary>
    /// 选中的物理硬件串口名称（仅 Split 单物理源端模式使用，如 COM3）
    /// </summary>
    public string SelectedPhysicalPort
    {
        get => _selectedPhysicalPort;
        set
        {
            if (SetProperty(ref _selectedPhysicalPort, value))
            {
                ValidateInputs();
            }
        }
    }

    /// <summary>
    /// 返回当前有效的物理端口绑定列表（Split 为 [单物理口]，Join 为 [多物理口]，未启用返回 null）
    /// </summary>
    public IReadOnlyList<string>? ResolvedPhysicalPorts
    {
        get
        {
            if (!CanUsePhysicalPort || !UsePhysicalPort)
            {
                return null;
            }

            if (IsSplitMode)
            {
                return string.IsNullOrWhiteSpace(SelectedPhysicalPort)
                    ? null
                    : new[] { SystemPortDetector.NormalizePortName(SelectedPhysicalPort) };
            }

            var list = ParsePortList(ExtraPortsText)
                .Select(SystemPortDetector.NormalizePortName)
                .ToList();
            return list.Count > 0 ? list : null;
        }
    }

    /// <summary>
    /// 兼容旧属性：返回首个绑定的物理端口名
    /// </summary>
    public string? ResolvedPhysicalPort => ResolvedPhysicalPorts?.FirstOrDefault();

    /// <summary>
    /// 候选可用端口列表
    /// </summary>
    public ObservableCollection<string> AvailablePorts { get; } = new();

    /// <summary>
    /// XAML 标记解析与默认运行无参构造函数
    /// </summary>
    public CreatePairViewModel() : this(null)
    {
    }

    /// <summary>
    /// 支持依赖注入或单元测试模拟服务的构造函数
    /// </summary>
    public CreatePairViewModel(IVSerialService? vserialService)
    {
        _vserialService = vserialService ?? new VSerialService();

        SelectChannelTypeCommand = new RelayCommand(param =>
        {
            if (param is string text && Enum.TryParse<ChannelType>(text, true, out var parsed))
            {
                SelectedChannelType = parsed;
            }
            else if (param is ChannelType direct)
            {
                SelectedChannelType = direct;
            }
        });

        AddExtraPortCommand = new RelayCommand(_ => AddExtraPort(), _ => CanAddExtraPort);
        RemoveExtraPortCommand = new RelayCommand(param =>
        {
            if (param is PortSlotItem item)
            {
                RemoveExtraPort(item);
            }
        }, _ => CanRemoveExtraPort);
    }

    /// <summary>
    /// 初始化加载系统端口与推荐分配方案
    /// </summary>
    public async Task InitializeAsync()
    {
        IsLoading = true;
        try
        {
            var existingPairs = await _vserialService.GetPairsAsync();
            _occupiedPairIds = existingPairs.Select(p => p.PairId).ToHashSet();

            _occupiedPorts = await _vserialService.GetOccupiedPortsAsync();
            var (nextId, suggestedA, suggestedB) = await _vserialService.SuggestNextPairAsync();

            // 收集已被现有物理 Join/Split 通道占用的硬件 COM 口
            var occupiedPhysicalPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in existingPairs)
            {
                foreach (var binding in pair.BridgeBindings)
                {
                    if (!string.IsNullOrWhiteSpace(binding.PhysicalPort))
                    {
                        occupiedPhysicalPorts.Add(SystemPortDetector.NormalizePortName(binding.PhysicalPort));
                    }
                }

                if (!string.IsNullOrWhiteSpace(pair.PhysicalPortName))
                {
                    occupiedPhysicalPorts.Add(SystemPortDetector.NormalizePortName(pair.PhysicalPortName));
                }
            }

            var physical = await _vserialService.GetPhysicalPortsAsync();
            PhysicalPorts.Clear();
            foreach (var p in physical)
            {
                if (!occupiedPhysicalPorts.Contains(SystemPortDetector.NormalizePortName(p)))
                {
                    PhysicalPorts.Add(p);
                }
            }

            if (PhysicalPorts.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(SelectedPhysicalPort) ||
                    !PhysicalPorts.Contains(SelectedPhysicalPort, StringComparer.OrdinalIgnoreCase))
                {
                    SelectedPhysicalPort = PhysicalPorts[0];
                }
            }
            else
            {
                SelectedPhysicalPort = string.Empty;
            }
            OnPropertyChanged(nameof(HasDetectedPhysicalPorts));

            PairId = nextId;
            PortA = suggestedA;
            PortB = suggestedB;

            AvailablePorts.Clear();
            for (int i = 1; i <= 256; i++)
            {
                string portName = $"COM{i}";
                if (!_occupiedPorts.Contains(portName))
                {
                    AvailablePorts.Add(portName);
                }
            }

            PopulateDefaultExtraPorts();
            NotifyExtraPortCommands();
            ValidateInputs();
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// 追加一个不与现有已选端口冲突的可用端口项
    /// </summary>
    public void AddExtraPort()
    {
        if (!CanAddExtraPort)
        {
            return;
        }

        string nextPort = PickNextUnusedPort();
        ExtraPortItems.Add(new PortSlotItem(nextPort, OnExtraPortItemChanged));
        SyncTextFromItems();
        NotifyExtraPortCommands();
        ValidateInputs();
    }

    /// <summary>
    /// 移除指定的端口项（保留当前拓扑最小必需数量）
    /// </summary>
    public void RemoveExtraPort(PortSlotItem item)
    {
        if (!CanRemoveExtraPort)
        {
            return;
        }

        if (ExtraPortItems.Remove(item))
        {
            SyncTextFromItems();
            NotifyExtraPortCommands();
            ValidateInputs();
        }
    }

    /// <summary>
    /// 解析当前拓扑对应的源端与目标端端口集合
    /// </summary>
    public (IReadOnlyList<string> sources, IReadOnlyList<string> targets) GetResolvedPorts()
    {
        var extra = ParsePortList(ExtraPortsText);
        if (CanUsePhysicalPort && UsePhysicalPort)
        {
            // Split 物理源端 -> 多虚拟目标端；Join 多物理源端 -> 单虚拟目标端
            return SelectedChannelType == ChannelType.Split
                ? (Array.Empty<string>(), extra)
                : (Array.Empty<string>(), new[] { PortB.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray());
        }

        return SelectedChannelType switch
        {
            ChannelType.Loopback => (new[] { PortA.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray(), Array.Empty<string>()),
            ChannelType.Split => (new[] { PortA.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray(), extra),
            ChannelType.Join => (extra, new[] { PortB.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray()),
            ChannelType.Bundle => (extra, Array.Empty<string>()),
            _ => (
                new[] { PortA.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray(),
                new[] { PortB.Trim() }.Where(s => !string.IsNullOrEmpty(s)).ToArray())
        };
    }

    /// <summary>
    /// 实时前端输入校验与冲突检测
    /// </summary>
    public void ValidateInputs()
    {
        if (PairId <= 0 || PairId > 255)
        {
            ValidationError = LocalizationManager.GetString("Val_PairIdInvalid", "Pair ID must be a positive integer between 1 and 255.");
            IsValid = false;
            return;
        }

        if (_occupiedPairIds.Contains(PairId))
        {
            ValidationError = LocalizationManager.Format("Val_PairIdOccupied", PairId);
            IsValid = false;
            return;
        }

        if (SelectedChannelType == ChannelType.Pair)
        {
            if (string.IsNullOrWhiteSpace(PortA) || string.IsNullOrWhiteSpace(PortB))
            {
                ValidationError = LocalizationManager.GetString("Val_PortEmpty", "Port A and Port B names cannot be empty.");
                IsValid = false;
                return;
            }

            if (!SystemPortDetector.IsValidPortName(PortA, out _) || !SystemPortDetector.IsValidPortName(PortB, out _))
            {
                ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                IsValid = false;
                return;
            }

            string normA = SystemPortDetector.NormalizePortName(PortA);
            string normB = SystemPortDetector.NormalizePortName(PortB);

            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
            {
                ValidationError = LocalizationManager.GetString("Val_PortSame", "Port A and Port B must have different port names.");
                IsValid = false;
                return;
            }

            if (_occupiedPorts.Contains(normA))
            {
                ValidationError = LocalizationManager.Format("Val_PortOccupied", normA);
                IsValid = false;
                return;
            }

            if (_occupiedPorts.Contains(normB))
            {
                ValidationError = LocalizationManager.Format("Val_PortOccupied", normB);
                IsValid = false;
                return;
            }

            ValidationError = string.Empty;
            IsValid = true;
            return;
        }

        var (sources, targets) = GetResolvedPorts();
        bool usingHw = CanUsePhysicalPort && UsePhysicalPort;

        if (usingHw && IsSplitMode)
        {
            if (string.IsNullOrWhiteSpace(SelectedPhysicalPort) ||
                !SystemPortDetector.IsValidPortName(SelectedPhysicalPort, out _))
            {
                ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                IsValid = false;
                return;
            }

            if (targets.Count < 1)
            {
                ValidationError = LocalizationManager.Format("Val_MultiPortMinCount", 1);
                IsValid = false;
                return;
            }

            string normHw = SystemPortDetector.NormalizePortName(SelectedPhysicalPort);
            var seenHwSplit = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normHw };
            foreach (var rawPort in targets)
            {
                if (!SystemPortDetector.IsValidPortName(rawPort, out _))
                {
                    ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                    IsValid = false;
                    return;
                }
                string norm = SystemPortDetector.NormalizePortName(rawPort);
                if (!seenHwSplit.Add(norm))
                {
                    ValidationError = LocalizationManager.Format("Val_PortDuplicate", norm);
                    IsValid = false;
                    return;
                }
                if (_occupiedPorts.Contains(norm))
                {
                    ValidationError = LocalizationManager.Format("Val_PortOccupied", norm);
                    IsValid = false;
                    return;
                }
            }

            ValidationError = string.Empty;
            IsValid = true;
            return;
        }

        if (usingHw && IsJoinMode)
        {
            var hwSources = ParsePortList(ExtraPortsText);
            if (hwSources.Count < 1 || targets.Count != 1)
            {
                ValidationError = LocalizationManager.Format("Val_MultiPortMinCount", 1);
                IsValid = false;
                return;
            }

            var seenPhys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPhys in hwSources)
            {
                if (!SystemPortDetector.IsValidPortName(rawPhys, out _))
                {
                    ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                    IsValid = false;
                    return;
                }
                string norm = SystemPortDetector.NormalizePortName(rawPhys);
                if (!seenPhys.Add(norm))
                {
                    ValidationError = LocalizationManager.Format("Val_PortDuplicate", norm);
                    IsValid = false;
                    return;
                }
            }

            string rawDst = targets[0];
            if (!SystemPortDetector.IsValidPortName(rawDst, out _))
            {
                ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                IsValid = false;
                return;
            }
            string normDst = SystemPortDetector.NormalizePortName(rawDst);
            if (seenPhys.Contains(normDst))
            {
                ValidationError = LocalizationManager.Format("Val_PortDuplicate", normDst);
                IsValid = false;
                return;
            }
            if (_occupiedPorts.Contains(normDst))
            {
                ValidationError = LocalizationManager.Format("Val_PortOccupied", normDst);
                IsValid = false;
                return;
            }

            ValidationError = string.Empty;
            IsValid = true;
            return;
        }

        bool countOk = SelectedChannelType switch
        {
            ChannelType.Loopback => sources.Count == 1,
            ChannelType.Split => sources.Count == 1 && targets.Count >= 1,
            ChannelType.Join => sources.Count >= 1 && targets.Count == 1,
            ChannelType.Bundle => sources.Count >= 2,
            _ => false
        };

        if (!countOk)
        {
            int minRequired = SelectedChannelType == ChannelType.Loopback ? 1 : 2;
            ValidationError = LocalizationManager.Format("Val_MultiPortMinCount", minRequired);
            IsValid = false;
            return;
        }

        var all = sources.Concat(targets).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPort in all)
        {
            if (!SystemPortDetector.IsValidPortName(rawPort, out _))
            {
                ValidationError = LocalizationManager.GetString("Val_PortInvalid", "Port name must be in COMx format (e.g. COM10).");
                IsValid = false;
                return;
            }

            string norm = SystemPortDetector.NormalizePortName(rawPort);
            if (!seen.Add(norm))
            {
                ValidationError = LocalizationManager.Format("Val_PortDuplicate", norm);
                IsValid = false;
                return;
            }

            if (_occupiedPorts.Contains(norm))
            {
                ValidationError = LocalizationManager.Format("Val_PortOccupied", norm);
                IsValid = false;
                return;
            }
        }

        ValidationError = string.Empty;
        IsValid = true;
    }

    private void PopulateJoinPhysicalSources()
    {
        var defaults = PhysicalPorts.Take(2).ToList();
        if (defaults.Count == 0)
        {
            return;
        }

        _syncingExtraPorts = true;
        try
        {
            ExtraPortItems.Clear();
            foreach (var p in defaults)
            {
                ExtraPortItems.Add(new PortSlotItem(p, OnExtraPortItemChanged));
            }
            _extraPortsText = string.Join(", ", defaults);
            OnPropertyChanged(nameof(ExtraPortsText));
        }
        finally
        {
            _syncingExtraPorts = false;
        }
        NotifyExtraPortCommands();
    }

    private void PopulateDefaultExtraPorts()
    {
        if (!ShowExtraPorts)
        {
            return;
        }

        if (UsePhysicalSourceList && PhysicalPorts.Count > 0)
        {
            PopulateJoinPhysicalSources();
            return;
        }

        var candidates = AvailablePorts
            .Where(p => !string.Equals(p, PortA, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(p, PortB, StringComparison.OrdinalIgnoreCase))
            .Where(p => GetPortNumber(p) >= 10)
            .Take(3)
            .ToList();

        if (candidates.Count < 3)
        {
            candidates = AvailablePorts.Take(3).ToList();
        }

        var defaults = new List<string>();
        switch (SelectedChannelType)
        {
            case ChannelType.Split:
            case ChannelType.Join:
                defaults.AddRange(candidates.Take(2));
                break;

            case ChannelType.Bundle:
                if (!string.IsNullOrWhiteSpace(PortA)) defaults.Add(PortA);
                if (!string.IsNullOrWhiteSpace(PortB)) defaults.Add(PortB);
                foreach (var c in candidates)
                {
                    if (!defaults.Contains(c, StringComparer.OrdinalIgnoreCase))
                    {
                        defaults.Add(c);
                        break;
                    }
                }
                break;
        }

        if (defaults.Count > 0)
        {
            _syncingExtraPorts = true;
            try
            {
                ExtraPortItems.Clear();
                foreach (var p in defaults)
                {
                    ExtraPortItems.Add(new PortSlotItem(p, OnExtraPortItemChanged));
                }
                _extraPortsText = string.Join(", ", defaults);
                OnPropertyChanged(nameof(ExtraPortsText));
            }
            finally
            {
                _syncingExtraPorts = false;
            }
        }
    }

    private void OnExtraPortItemChanged()
    {
        if (_syncingExtraPorts)
        {
            return;
        }

        SyncTextFromItems();
        NotifyExtraPortCommands();
        ValidateInputs();
    }

    private void SyncTextFromItems()
    {
        _syncingExtraPorts = true;
        try
        {
            _extraPortsText = string.Join(", ", ExtraPortItems.Select(x => x.PortName?.Trim() ?? string.Empty).Where(s => s.Length > 0));
            OnPropertyChanged(nameof(ExtraPortsText));
        }
        finally
        {
            _syncingExtraPorts = false;
        }
    }

    private void SyncItemsFromText(string? text)
    {
        _syncingExtraPorts = true;
        try
        {
            ExtraPortItems.Clear();
            foreach (var p in ParsePortList(text))
            {
                ExtraPortItems.Add(new PortSlotItem(p, OnExtraPortItemChanged));
            }
        }
        finally
        {
            _syncingExtraPorts = false;
        }
    }

    private string PickNextUnusedPort()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (SelectedChannelType == ChannelType.Split && !string.IsNullOrWhiteSpace(PortA)) used.Add(PortA.Trim());
        if (SelectedChannelType == ChannelType.Join && !string.IsNullOrWhiteSpace(PortB)) used.Add(PortB.Trim());
        foreach (var item in ExtraPortItems)
        {
            if (!string.IsNullOrWhiteSpace(item.PortName))
            {
                used.Add(item.PortName.Trim());
            }
        }

        if (UsePhysicalSourceList)
        {
            string? nextPhys = PhysicalPorts.FirstOrDefault(p => !used.Contains(p));
            if (nextPhys != null)
            {
                return nextPhys;
            }
        }

        string? preferred = AvailablePorts.FirstOrDefault(p => GetPortNumber(p) >= 10 && !used.Contains(p));
        if (preferred != null)
        {
            return preferred;
        }

        string? fallback = AvailablePorts.FirstOrDefault(p => !used.Contains(p));
        if (fallback != null)
        {
            return fallback;
        }

        for (int i = 10; i <= 255; i++)
        {
            string candidate = $"COM{i}";
            if (!used.Contains(candidate) && !_occupiedPorts.Contains(candidate))
            {
                return candidate;
            }
        }

        return "COM20";
    }

    private int GetTotalPortCount()
    {
        return SelectedChannelType switch
        {
            ChannelType.Split or ChannelType.Join => 1 + ExtraPortItems.Count,
            ChannelType.Bundle => ExtraPortItems.Count,
            ChannelType.Loopback => 1,
            _ => 2
        };
    }

    private void NotifyExtraPortCommands()
    {
        OnPropertyChanged(nameof(CanRemoveExtraPort));
        OnPropertyChanged(nameof(CanAddExtraPort));
    }

    private static IReadOnlyList<string> ParsePortList(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return Array.Empty<string>();
        }

        return input
            .Split(new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
    }

    private static int GetPortNumber(string portName)
    {
        if (portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(portName[3..], out int num))
        {
            return num;
        }
        return 0;
    }
}
