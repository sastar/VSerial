using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VSerial.BridgeService;

bool runAsConsole = args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase));

var builder = Host.CreateApplicationBuilder(args);
if (!runAsConsole)
{
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "VSerialBridge";
    });
}

builder.Services.AddHostedService<BridgeWorker>();

var host = builder.Build();
host.Run();
