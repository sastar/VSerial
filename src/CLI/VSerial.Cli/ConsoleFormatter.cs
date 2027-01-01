using System;
using System.Collections.Generic;
using VSerial.Core.Models;

namespace VSerial.Cli;

/// <summary>
/// Modern console formatting and styled output helper for VSerial CLI
/// </summary>
public static class ConsoleFormatter
{
    private const string Version = "2.3.1";

    public static void PrintBanner()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("========================================================================");
        Console.ForegroundColor = ConsoleColor.White;
        Console.Write("  VSerial CLI ");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write($"v{Version}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(" - Virtual COM Port Architecture for Windows");
        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.WriteLine("  Powered by UMDF 2.0 User-Mode Driver Framework (x64)");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("========================================================================\n");
        Console.ResetColor();
    }

    public static void PrintVersion()
    {
        Console.ForegroundColor = ConsoleColor.White;
        Console.Write("vserial version ");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write(Version);
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(" (win-x64, UMDF 2.0, .NET 8.0)");
        Console.ResetColor();
    }

    public static void PrintHelp()
    {
        PrintBanner();

        WriteSection("USAGE");
        WriteUsage("vserial <command> [subcommand] [arguments] [options]\n");

        WriteSection("PORT PAIR & TOPOLOGY COMMANDS");
        WriteCommand("create <portA> <portB>", "Quickly create a virtual COM port pair (auto ID)");
        WriteCommand("create <id> <portA> <portB>", "Create a pair with specified Pair ID");
        WriteCommand("loopback <port>", "Create a self-loopback port [--id <id>] [--emulate-baud]");
        WriteCommand("split <src> <t1> [t2 ...]", "Create 1->N split broadcast [--physical] [--id <id>]");
        WriteCommand("join <s1> [s2 ...] --to <dst>", "Create N->1 join channel [--physical] [--id <id>]");
        WriteCommand("bundle <p1> <p2> [p3 ...]", "Create N<->N shared bus [--id <id>] [--emulate-baud]");
        WriteCommand("bridge --id <id>", "Run foreground physical COM port bridge for Split/Join");
        WriteCommand("delete <id>", "Safely remove the specified virtual COM port channel");
        WriteCommand("delete all", "Remove all virtual COM port pairs from system");
        WriteCommand("list", "Display all currently installed virtual COM port pairs");
        WriteCommand("pair add", "Add pair: --id <id> -a <portA> -b <portB> [--emulate-baud]");
        WriteCommand("pair enable --id <id>", "Enable a disabled virtual COM port pair");
        WriteCommand("pair disable --id <id>", "Disable a virtual COM port pair without deleting");
        WriteCommand("pair remove", "Remove pair: --id <id> or --all");
        WriteCommand("pair list", "Alias for 'list'");
        WriteCommand("monitor <port>", "Live-monitor port status, rates, and signal lines");
        WriteCommand("export <file.json>", "Export all virtual COM port pairs to a JSON profile");
        WriteCommand("import <file.json>", "Import and create port pairs from a JSON profile\n");

        WriteSection("DRIVER COMMANDS");
        WriteCommand("status", "Show driver installation, service status and active pairs");
        WriteCommand("driver install", "Install driver package (.inf) and trust security certificate");
        WriteCommand("driver uninstall", "Uninstall driver package and clean up all device nodes");
        WriteCommand("driver status", "Alias for 'status'\n");

        WriteSection("GLOBAL OPTIONS");
        WriteCommand("-h, --help", "Show help and usage documentation");
        WriteCommand("-v, --version", "Display application version information\n");

        WriteSection("EXAMPLES");
        WriteExample("vserial create COM10 COM11", "Create COM10 <-> COM11 with auto-assigned ID");
        WriteExample("vserial create 2 COM20 COM21", "Create Pair 2 explicitly with COM20 and COM21");
        WriteExample("vserial loopback COM30", "Create self-loopback virtual port on COM30");
        WriteExample("vserial split COM40 COM41 COM42", "Broadcast COM40 traffic to COM41 and COM42");
        WriteExample("vserial split COM3 COM10 COM11 --physical", "Share hardware COM3 across virtual COM10 and COM11");
        WriteExample("vserial join COM3 COM4 --to COM10 --physical", "Aggregate hardware COM3 and COM4 into virtual COM10");
        WriteExample("vserial join COM50 COM51 --to COM52", "Merge COM50 and COM51 into COM52");
        WriteExample("vserial bundle COM60 COM61 COM62", "Create a 3-port shared bus");
        WriteExample("vserial bridge --id 2", "Start foreground bridge daemon for channel ID 2");
        WriteExample("vserial list", "Inspect status of all virtual port pairs");
        WriteExample("vserial delete 1", "Delete virtual COM port pair ID 1");
        WriteExample("vserial delete all", "Remove all virtual port pairs");
        WriteExample("vserial monitor COM10", "Live-monitor COM10 traffic and modem signals");
        WriteExample("vserial export pairs.json", "Backup current virtual port configuration");
        WriteExample("vserial import pairs.json", "Restore virtual port pairs from JSON profile");
        WriteExample("vserial driver status", "Inspect UMDF kernel driver operational state");
        Console.WriteLine();
    }

    public static void PrintPairsTable(IReadOnlyList<VirtualPortPair> pairs)
    {
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine("Virtual Serial Port Channels:");
        Console.ResetColor();

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("┌──────┬──────────┬──────────────────────────────────┬────────────────────────┐");
        Console.Write("│ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"ID",-4}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write(" │ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"TYPE",-8}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write(" │ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"TOPOLOGY / PORTS",-32}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write(" │ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"STATUS",-22}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(" │");
        Console.WriteLine("├──────┼──────────┼──────────────────────────────────┼────────────────────────┤");

        if (pairs.Count == 0)
        {
            Console.Write("│ ");
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.Write($"{"  No virtual serial port channels found in the system.",-74}");
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine(" │");
        }
        else
        {
            foreach (var p in pairs)
            {
                string typeText = p.ChannelType.ToString().ToUpperInvariant();
                string topoText = p.DisplayName.Length > 32
                    ? p.DisplayName[..29] + "..."
                    : p.DisplayName;

                Console.Write("│ ");
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Write($"{p.PairId,-4}");
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write(" │ ");

                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.Write($"{typeText,-8}");
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write(" │ ");

                Console.ForegroundColor = ConsoleColor.White;
                Console.Write($"{topoText,-32}");
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write(" │ ");

                if (p.Status == PairStatus.Normal)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.Write($"{"● Ready (Normal)",-22}");
                }
                else if (p.Status == PairStatus.Disabled)
                {
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.Write($"{"○ Disabled",-22}");
                }
                else if (p.Status == PairStatus.DeviceProblem)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.Write($"{"✖ Fault (Problem)",-22}");
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Write($"{"▲ Incomplete",-22}");
                }

                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine(" │");
            }
        }

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("└──────┴──────────┴──────────────────────────────────┴────────────────────────┘");
        Console.ResetColor();

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"Total: {pairs.Count} channel(s) loaded.\n");
        Console.ResetColor();
    }

    public static void PrintDriverStatus(DriverStatusInfo info)
    {
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine("VSerial Driver & Hardware Subsystem Status:");
        Console.ResetColor();

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  ├─ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"Driver Package",-16}: ");
        if (info.IsInstalled)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("Installed (Registered in DriverStore)");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("Not Installed (Driver package not found)");
        }

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  ├─ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"Service State",-16}: ");
        if (info.OperationalStatus == DriverOperationalStatus.Running)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("Running (Active)");
        }
        else if (info.OperationalStatus == DriverOperationalStatus.InstalledIdle)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("Idle (Installed, no active devices)");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Not Running");
        }

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  ├─ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"INF Location",-16}: ");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(string.IsNullOrEmpty(info.InfPath) ? "[Not located]" : info.InfPath);

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  ├─ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"Active Pairs",-16}: ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine($"{info.ActivePairsCount} port pair(s) bound");

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  └─ ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{"Diagnostics",-16}: ");
        if (info.OperationalStatus == DriverOperationalStatus.Running)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"Driver loaded and operating normally ({info.ActivePairsCount} active pair(s) loaded)");
        }
        else if (info.OperationalStatus == DriverOperationalStatus.InstalledIdle)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(info.ActivePairsCount > 0
                ? $"Detected {info.ActivePairsCount} configured pair(s), awaiting hardware initialization"
                : "Driver package ready; no virtual port pairs created yet");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Driver package is not installed or not registered in DriverStore");
        }

        Console.ResetColor();
        Console.WriteLine();
    }

    public static void PrintPortMetrics(PortMetricsSnapshot m)
    {
        Console.ForegroundColor = ConsoleColor.White;
        Console.Write($"  Port: ");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"{m.PortName,-8}");

        if (!m.IsAvailable)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("  [Unavailable / Monitor path not supported by loaded driver]");
            Console.ResetColor();
            return;
        }

        Console.ForegroundColor = m.IsOpen ? ConsoleColor.Green : ConsoleColor.DarkGray;
        Console.WriteLine(m.IsOpen ? "  [OPEN]" : "  [IDLE]");

        Console.ForegroundColor = ConsoleColor.Gray;
        Console.WriteLine($"  Params : {m.LineFormat}   BaudEmulation: {(m.EmulateBaudRate ? "ON" : "OFF")}");
        Console.WriteLine($"  Traffic: RX {m.RxBytesTotal} B ({m.RxRateDisplay})   TX {m.TxBytesTotal} B ({m.TxRateDisplay})   RxQueue: {m.RxQueueUsed} B   PendingTx: {m.PendingWrites}");

        Console.Write("  Signals: ");
        WriteSignalFlag("RTS", m.IsRtsOn);
        WriteSignalFlag("CTS", m.IsCtsOn);
        WriteSignalFlag("DTR", m.IsDtrOn);
        WriteSignalFlag("DSR", m.IsDsrOn);
        WriteSignalFlag("DCD", m.IsDcdOn);
        WriteSignalFlag("BRK", m.IsBreakOn, warnColor: ConsoleColor.Red);
        Console.WriteLine();

        if (m.IsTxHeld)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  TxHold : {m.HoldReasonSummary}");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine("  TxHold : None");
        }
        Console.ResetColor();
    }

    private static void WriteSignalFlag(string name, bool active, ConsoleColor warnColor = ConsoleColor.Green)
    {
        Console.ForegroundColor = active ? warnColor : ConsoleColor.DarkGray;
        Console.Write($"{(active ? "●" : "○")}{name}  ");
    }

    public static void Success(string message)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write(" ✔ ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(message);
        Console.ResetColor();
    }

    public static void Info(string message)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write(" ℹ ");
        Console.ForegroundColor = ConsoleColor.Gray;
        Console.WriteLine(message);
        Console.ResetColor();
    }

    public static void Warning(string message)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write(" ▲ ");
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(message);
        Console.ResetColor();
    }

    public static void Error(string message, string? detail = null)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.Write(" ✖ Error: ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(message);
        if (!string.IsNullOrEmpty(detail))
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"   {detail}");
        }
        Console.ResetColor();
    }

    private static void WriteSection(string title)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(title + ":");
        Console.ResetColor();
    }

    private static void WriteUsage(string usage)
    {
        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.Write("  $ ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(usage);
        Console.ResetColor();
    }

    private static void WriteCommand(string cmd, string desc)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write($"  {cmd,-30}");
        Console.ForegroundColor = ConsoleColor.Gray;
        Console.WriteLine(desc);
        Console.ResetColor();
    }

    private static void WriteExample(string ex, string desc)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("  # ");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(desc);

        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.Write("  $ ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(ex);
        Console.ResetColor();
    }
}
