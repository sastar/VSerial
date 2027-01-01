using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Exceptions;
using VSerial.Core.Logging;
using VSerial.Core.Models;
using VSerial.Core.Services;

namespace VSerial.Cli;

/// <summary>
/// VSerial Command-Line Interface entry point.
/// Responsible for CLI argument parsing and formatted presentation,
/// delegating all underlying domain operations to VSerial.Core.
/// </summary>
public static class Program
{
    private static readonly IVSerialLogger Logger = new ConsoleLogger();
    private static readonly IVSerialService SerialService = new VSerialService(Logger);
    private static readonly IDriverService DriverService = new DriverService(SerialService, Logger);
    private static readonly IPortMonitorService MonitorService = new PortMonitorService(Logger);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 0)
        {
            ConsoleFormatter.PrintHelp();
            return 1;
        }

        string cmd = args[0].ToLowerInvariant();

        if (cmd is "-h" or "--help" or "/?" or "help")
        {
            ConsoleFormatter.PrintHelp();
            return 0;
        }

        if (cmd is "-v" or "--version" or "version")
        {
            ConsoleFormatter.PrintVersion();
            return 0;
        }

        try
        {
            return cmd switch
            {
                "pair" => await HandlePairCommandAsync(args),
                "list" => await HandleListAsync(),
                "status" => await HandleStatusAsync(),
                "create" => await HandleCreateShortcutAsync(args),
                "loopback" => await HandleLoopbackAsync(args),
                "split" => await HandleSplitAsync(args),
                "join" => await HandleJoinAsync(args),
                "bundle" => await HandleBundleAsync(args),
                "bridge" => await HandleBridgeAsync(args),
                "delete" => await HandleDeleteShortcutAsync(args),
                "driver" => await HandleDriverCommandAsync(args),
                "monitor" => await HandleMonitorAsync(args),
                "export" => await HandleExportAsync(args),
                "import" => await HandleImportAsync(args),
                _ => HandleUnknownCommand(cmd)
            };
        }
        catch (VSerialException vex)
        {
            ConsoleFormatter.Error(
                vex.Message,
                vex.ErrorCode == VSerialErrorCode.AccessDenied
                    ? "Administrator privilege is required. Please rerun the terminal as Administrator."
                    : null
            );
            return vex.ErrorCode == VSerialErrorCode.AccessDenied ? 5 : 1;
        }
        catch (Exception ex)
        {
            ConsoleFormatter.Error($"An unexpected internal error occurred: {ex.Message}", ex.StackTrace);
            return 99;
        }
    }

    private static async Task<int> HandlePairCommandAsync(string[] args)
    {
        if (args.Length < 2)
        {
            ConsoleFormatter.Warning("Missing pair subcommand (add, remove, list).");
            ConsoleFormatter.PrintHelp();
            return 1;
        }

        string subCmd = args[1].ToLowerInvariant();
        return subCmd switch
        {
            "add" => await HandlePairAddAsync(args),
            "remove" => await HandlePairRemoveAsync(args),
            "list" => await HandleListAsync(),
            "enable" => await HandlePairSetEnabledAsync(args, true),
            "disable" => await HandlePairSetEnabledAsync(args, false),
            _ => HandleUnknownSubCommand("pair", subCmd)
        };
    }

    private static async Task<int> HandlePairAddAsync(string[] args)
    {
        int pairId = 0;
        string portA = string.Empty;
        string portB = string.Empty;
        bool emulateBaud = false;

        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out pairId);
            }
            else if (arg is "--portA" or "-portA" or "-a" && i + 1 < args.Length)
            {
                portA = args[++i];
            }
            else if (arg is "--portB" or "-portB" or "-b" && i + 1 < args.Length)
            {
                portB = args[++i];
            }
            else if (arg is "--emulate-baud" or "-e")
            {
                emulateBaud = true;
            }
        }

        if (pairId <= 0 || string.IsNullOrEmpty(portA) || string.IsNullOrEmpty(portB))
        {
            ConsoleFormatter.Error("Missing required parameters for adding pair.");
            Console.WriteLine("    Usage:   vserial pair add --id <PairId> --portA <PortA> --portB <PortB> [--emulate-baud]");
            Console.WriteLine("    Example: vserial pair add --id 1 --portA COM10 --portB COM11\n");
            return 1;
        }

        var pair = await SerialService.CreatePairAsync(pairId, portA, portB, emulateBaud);
        ConsoleFormatter.Success($"Virtual COM port pair created and activated successfully!");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"    Pair ID   : {pair.PairId}");
        Console.WriteLine($"    Port A    : {pair.PortA.PortName} (Device Role 0)");
        Console.WriteLine($"    Port B    : {pair.PortB.PortName} (Device Role 1)");
        Console.WriteLine($"    Baud Pace : {(emulateBaud ? "Strict Emulation" : "High-Speed Pass-Through")}");
        Console.WriteLine("    Both ports are ready for full-duplex communication in your applications.\n");
        Console.ResetColor();
        return 0;
    }

    private static async Task<int> HandlePairSetEnabledAsync(string[] args, bool enabled)
    {
        int pairId = 0;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out pairId);
            }
        }

        if (pairId <= 0)
        {
            ConsoleFormatter.Error($"Specify the pair ID to {(enabled ? "enable" : "disable")} (--id <PairId>).\n");
            return 1;
        }

        await SerialService.SetPairEnabledAsync(pairId, enabled);
        ConsoleFormatter.Success($"Virtual COM port pair ID {pairId} has been {(enabled ? "enabled" : "disabled")}.\n");
        return 0;
    }

    private static async Task<int> HandleMonitorAsync(string[] args)
    {
        if (args.Length < 2)
        {
            ConsoleFormatter.Error("Specify the COM port name to monitor.");
            Console.WriteLine("    Usage:   vserial monitor <COMx>");
            Console.WriteLine("    Example: vserial monitor COM10\n");
            return 1;
        }

        string portName = args[1];
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        ConsoleFormatter.PrintBanner();
        ConsoleFormatter.Info($"Monitoring {portName.ToUpperInvariant()} (refresh every 500ms, press Ctrl+C to exit)...\n");

        while (!cts.IsCancellationRequested)
        {
            var metrics = await MonitorService.GetMetricsAsync(portName, cts.Token);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}]");
            ConsoleFormatter.PrintPortMetrics(metrics);
            Console.WriteLine("------------------------------------------------------------------------");

            try
            {
                await Task.Delay(500, cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        ConsoleFormatter.Info("Monitoring stopped.\n");
        return 0;
    }

    private static async Task<int> HandleExportAsync(string[] args)
    {
        if (args.Length < 2)
        {
            ConsoleFormatter.Error("Specify the output JSON file path.");
            Console.WriteLine("    Usage:   vserial export <file.json>\n");
            return 1;
        }

        await SerialService.ExportProfileAsync(args[1]);
        ConsoleFormatter.Success($"Exported virtual COM port profile to '{args[1]}'.\n");
        return 0;
    }

    private static async Task<int> HandleImportAsync(string[] args)
    {
        if (args.Length < 2)
        {
            ConsoleFormatter.Error("Specify the input JSON file path.");
            Console.WriteLine("    Usage:   vserial import <file.json>\n");
            return 1;
        }

        int count = await SerialService.ImportProfileAsync(args[1]);
        ConsoleFormatter.Success($"Imported {count} virtual COM port pair(s) from '{args[1]}'.\n");
        return 0;
    }

    private static async Task<int> HandlePairRemoveAsync(string[] args)
    {
        bool removeAll = false;
        int pairId = 0;

        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--all" or "-all")
            {
                removeAll = true;
            }
            else if (arg is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out pairId);
            }
        }

        if (removeAll)
        {
            await SerialService.DeleteAllPairsAsync();
            ConsoleFormatter.Success("All VSerial virtual port pairs have been removed successfully from the system.\n");
            return 0;
        }

        if (pairId <= 0)
        {
            ConsoleFormatter.Error("Specify the pair ID to remove (--id <PairId>) or use --all.");
            Console.WriteLine("    Example: vserial pair remove --id 1");
            Console.WriteLine("             vserial pair remove --all\n");
            return 1;
        }

        await SerialService.DeletePairAsync(pairId);
        ConsoleFormatter.Success($"Virtual COM port pair ID {pairId} was removed successfully.\n");
        return 0;
    }

    private static async Task<int> HandleListAsync()
    {
        ConsoleFormatter.PrintBanner();
        var pairs = await SerialService.GetPairsAsync();
        ConsoleFormatter.PrintPairsTable(pairs);
        return 0;
    }

    private static async Task<int> HandleStatusAsync()
    {
        ConsoleFormatter.PrintBanner();
        var status = await DriverService.GetDriverStatusAsync();
        ConsoleFormatter.PrintDriverStatus(status);
        return 0;
    }

    private static async Task<int> HandleCreateShortcutAsync(string[] args)
    {
        // Support: vserial create COM10 COM11
        // Support: vserial create 1 COM10 COM11
        if (args.Length == 3)
        {
            var suggestion = await SerialService.SuggestNextPairAsync();
            int pairId = suggestion.nextPairId;
            string portA = args[1];
            string portB = args[2];
            var pair = await SerialService.CreatePairAsync(pairId, portA, portB);
            ConsoleFormatter.Success($"Allocated Pair ID {pair.PairId} and created: {pair.DisplayName}\n");
            return 0;
        }

        if (args.Length >= 4 && int.TryParse(args[1], out int customId))
        {
            string portA = args[2];
            string portB = args[3];
            var pair = await SerialService.CreatePairAsync(customId, portA, portB);
            ConsoleFormatter.Success($"Allocated Pair ID {pair.PairId} and created: {pair.DisplayName}\n");
            return 0;
        }

        ConsoleFormatter.Error("Command argument format does not match expected pattern.");
        Console.WriteLine("    Usage:   vserial create <PortA> <PortB>");
        Console.WriteLine("    Or:      vserial create <PairId> <PortA> <PortB>");
        Console.WriteLine("    Example: vserial create COM10 COM11\n");
        return 1;
    }

    private static async Task<int> HandleLoopbackAsync(string[] args)
    {
        int channelId = 0;
        bool emulateBaud = false;
        var ports = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out channelId);
            }
            else if (args[i] is "--emulate-baud" or "-e")
            {
                emulateBaud = true;
            }
            else
            {
                ports.Add(args[i]);
            }
        }

        if (ports.Count != 1)
        {
            ConsoleFormatter.Error("Invalid arguments for loopback channel.");
            Console.WriteLine("    Usage:   vserial loopback <port> [--id <id>] [--emulate-baud]");
            Console.WriteLine("    Example: vserial loopback COM30\n");
            return 1;
        }

        if (channelId <= 0)
        {
            channelId = (await SerialService.SuggestNextPairAsync()).nextPairId;
        }

        var ch = await SerialService.CreateChannelAsync(channelId, ChannelType.Loopback, ports, Array.Empty<string>(), emulateBaud);
        ConsoleFormatter.Success($"Created Loopback channel [ID {ch.PairId}]: {ch.DisplayName}\n");
        return 0;
    }

    private static async Task<int> HandleSplitAsync(string[] args)
    {
        int channelId = 0;
        bool emulateBaud = false;
        bool usePhysical = false;
        var ports = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out channelId);
            }
            else if (args[i] is "--emulate-baud" or "-e")
            {
                emulateBaud = true;
            }
            else if (args[i] is "--physical" or "--hw")
            {
                usePhysical = true;
            }
            else
            {
                ports.Add(args[i]);
            }
        }

        if (ports.Count < 2)
        {
            ConsoleFormatter.Error("Split channel requires 1 source port and at least 1 target port.");
            Console.WriteLine("    Usage:   vserial split <sourcePort> <target1> [target2 ...] [--id <id>] [--physical] [--emulate-baud]");
            Console.WriteLine("    Example: vserial split COM3 COM10 COM11 --physical\n");
            return 1;
        }

        if (channelId <= 0)
        {
            channelId = (await SerialService.SuggestNextPairAsync()).nextPairId;
        }

        var ch = await SerialService.CreateChannelAsync(
            channelId,
            ChannelType.Split,
            usePhysical ? Array.Empty<string>() : new[] { ports[0] },
            ports.Skip(1).ToList(),
            emulateBaud,
            usePhysical ? ports[0] : null);
        ConsoleFormatter.Success($"Created Split channel [ID {ch.PairId}]: {ch.DisplayName}\n");
        if (usePhysical)
        {
            ConsoleFormatter.Info($"Run 'vserial bridge --id {ch.PairId}' (or keep VSerial GUI open) to bridge {ports[0]}.\n");
        }
        return 0;
    }

    private static async Task<int> HandleJoinAsync(string[] args)
    {
        int channelId = 0;
        bool emulateBaud = false;
        bool usePhysical = false;
        string targetPort = string.Empty;
        var sources = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out channelId);
            }
            else if (args[i] is "--to" or "-t" && i + 1 < args.Length)
            {
                targetPort = args[++i];
            }
            else if (args[i] is "--emulate-baud" or "-e")
            {
                emulateBaud = true;
            }
            else if (args[i] is "--physical" or "--hw")
            {
                usePhysical = true;
            }
            else
            {
                sources.Add(args[i]);
            }
        }

        if (sources.Count < 1 || string.IsNullOrWhiteSpace(targetPort))
        {
            ConsoleFormatter.Error("Join channel requires at least 1 source port and --to <targetPort>.");
            Console.WriteLine("    Usage:   vserial join <source1> [source2 ...] --to <targetPort> [--id <id>] [--physical] [--emulate-baud]");
            Console.WriteLine("    Example: vserial join COM3 COM4 --to COM10 --physical\n");
            return 1;
        }

        if (channelId <= 0)
        {
            channelId = (await SerialService.SuggestNextPairAsync()).nextPairId;
        }

        var ch = await SerialService.CreateChannelAsync(
            channelId,
            ChannelType.Join,
            usePhysical ? Array.Empty<string>() : sources,
            new[] { targetPort },
            emulateBaud,
            null,
            usePhysical ? sources : null);
        ConsoleFormatter.Success($"Created Join channel [ID {ch.PairId}]: {ch.DisplayName}\n");
        if (usePhysical)
        {
            ConsoleFormatter.Info($"Run 'vserial bridge --id {ch.PairId}' (or keep VSerial GUI open) to bridge [{string.Join(", ", sources)}].\n");
        }
        return 0;
    }

    private static async Task<int> HandleBridgeAsync(string[] args)
    {
        int channelId = 0;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out channelId);
            }
        }

        if (channelId <= 0)
        {
            ConsoleFormatter.Error("Specify the channel ID to bridge (--id <ChannelId>).\n");
            return 1;
        }

        var channel = await SerialService.GetPairByIdAsync(channelId);
        if (channel == null || channel.BridgeBindings.Count == 0)
        {
            ConsoleFormatter.Error($"Channel ID {channelId} is not found or does not have any bound physical port.\n");
            return 1;
        }

        var bindings = channel.BridgeBindings
            .Select(b => (b.PhysicalPort, b.VirtualPort))
            .ToList();

        var peerPorts = channel.ChannelType == ChannelType.Split
            ? channel.TargetPorts.Where(p => !p.IsPhysicalBridge).Select(p => p.PortName).ToList()
            : channel.TargetPorts.Where(p => !p.IsPhysicalBridge).Select(p => p.PortName).ToList();

        using var bridge = new HardwarePortBridgeService(MonitorService, Logger);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await bridge.StartBridgesAsync(
            channel.PairId,
            bindings,
            peerPorts,
            cts.Token);

        ConsoleFormatter.Success($"Bridging {bindings.Count} hardware link(s): {string.Join(", ", bindings.Select(b => $"[HW] {b.PhysicalPort}<->{b.VirtualPort}"))} (press Ctrl+C to stop)...");
        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }

        await bridge.StopAllAsync();
        ConsoleFormatter.Info("Bridge stopped cleanly.\n");
        return 0;
    }

    private static async Task<int> HandleBundleAsync(string[] args)
    {
        int channelId = 0;
        bool emulateBaud = false;
        var ports = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--id" or "-id" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out channelId);
            }
            else if (args[i] is "--emulate-baud" or "-e")
            {
                emulateBaud = true;
            }
            else
            {
                ports.Add(args[i]);
            }
        }

        if (ports.Count < 2)
        {
            ConsoleFormatter.Error("Bundle channel requires at least 2 member ports.");
            Console.WriteLine("    Usage:   vserial bundle <port1> <port2> [port3 ...] [--id <id>] [--emulate-baud]");
            Console.WriteLine("    Example: vserial bundle COM60 COM61 COM62\n");
            return 1;
        }

        if (channelId <= 0)
        {
            channelId = (await SerialService.SuggestNextPairAsync()).nextPairId;
        }

        var ch = await SerialService.CreateChannelAsync(
            channelId,
            ChannelType.Bundle,
            ports,
            Array.Empty<string>(),
            emulateBaud);
        ConsoleFormatter.Success($"Created Bundle channel [ID {ch.PairId}]: {ch.DisplayName}\n");
        return 0;
    }

    private static async Task<int> HandleDeleteShortcutAsync(string[] args)
    {
        // Support: vserial delete 1
        // Support: vserial delete all
        if (args.Length < 2)
        {
            ConsoleFormatter.Error("Please specify a Pair ID to delete, or 'all'.");
            Console.WriteLine("    Example: vserial delete 1");
            Console.WriteLine("             vserial delete all\n");
            return 1;
        }

        if (string.Equals(args[1], "all", StringComparison.OrdinalIgnoreCase))
        {
            await SerialService.DeleteAllPairsAsync();
            ConsoleFormatter.Success("All VSerial virtual port pairs have been removed successfully from the system.\n");
            return 0;
        }

        if (int.TryParse(args[1], out int pairId))
        {
            await SerialService.DeletePairAsync(pairId);
            ConsoleFormatter.Success($"Virtual COM port pair ID {pairId} was removed successfully.\n");
            return 0;
        }

        ConsoleFormatter.Error($"Invalid Pair ID: '{args[1]}'. Must be an integer or 'all'.\n");
        return 1;
    }

    private static async Task<int> HandleDriverCommandAsync(string[] args)
    {
        if (args.Length < 2)
        {
            ConsoleFormatter.Error("Please specify a driver subcommand: install, uninstall, or status.");
            Console.WriteLine("    Example: vserial driver status\n");
            return 1;
        }

        string subCmd = args[1].ToLowerInvariant();
        string? infPath = null;

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] is "--inf" or "-inf" && i + 1 < args.Length)
            {
                infPath = args[++i];
            }
        }

        switch (subCmd)
        {
            case "install":
                await DriverService.InstallDriverAsync(infPath);
                ConsoleFormatter.Success("Virtual serial driver package successfully installed and trusted in Windows DriverStore!\n");
                return 0;

            case "uninstall":
                await DriverService.UninstallDriverAsync(infPath);
                ConsoleFormatter.Success("Driver package and all associated virtual serial devices have been completely uninstalled.\n");
                return 0;

            case "status":
                return await HandleStatusAsync();

            default:
                return HandleUnknownSubCommand("driver", subCmd);
        }
    }

    private static int HandleUnknownCommand(string cmd)
    {
        ConsoleFormatter.Error($"Unknown command: '{cmd}'.");
        Console.WriteLine("    Run 'vserial --help' to inspect available commands.\n");
        return 1;
    }

    private static int HandleUnknownSubCommand(string parent, string subCmd)
    {
        ConsoleFormatter.Error($"Unknown '{parent}' subcommand: '{subCmd}'.");
        Console.WriteLine($"    Run 'vserial {parent} --help' or 'vserial --help' for syntax.\n");
        return 1;
    }
}
