using System.Collections.Generic;
using System.Windows;
using VSerial.Core.Models;
using VSerial.UI.ViewModels;
using Wpf.Ui.Controls;

namespace VSerial.UI.Views;

/// <summary>
/// 新建虚拟串口通道向导窗口后台代码（基于 FluentWindow，清晰渲染并支持多拓扑可视化编辑）
/// </summary>
public partial class CreatePairDialog : FluentWindow
{
    private readonly CreatePairViewModel _viewModel;

    public (int pairId, string portA, string portB, bool emulateBaudRate)? Result { get; private set; }

    public (int channelId, ChannelType channelType, IReadOnlyList<string> sourcePorts, IReadOnlyList<string> targetPorts, bool emulateBaudRate, IReadOnlyList<string>? physicalPorts)? ChannelResult { get; private set; }

    public CreatePairDialog()
    {
        InitializeComponent();
        _viewModel = (CreatePairViewModel)DataContext;

        Loaded += async (_, _) =>
        {
            await _viewModel.InitializeAsync();
        };
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ValidateInputs();
        if (!_viewModel.IsValid)
        {
            return;
        }

        var (sources, targets) = _viewModel.GetResolvedPorts();
        ChannelResult = (
            _viewModel.PairId,
            _viewModel.SelectedChannelType,
            sources,
            targets,
            _viewModel.EmulateBaudRate,
            _viewModel.ResolvedPhysicalPorts);

        // 保持旧 Result 属性兼容
        string a = sources.Count > 0 ? sources[0] : _viewModel.PortA;
        string b = targets.Count > 0 ? targets[0] : _viewModel.PortB;
        Result = (_viewModel.PairId, a, b, _viewModel.EmulateBaudRate);

        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Result = null;
        ChannelResult = null;
        DialogResult = false;
        Close();
    }
}
