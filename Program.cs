using Microsoft.Extensions.Configuration;
using Serilog;
using SvchostMonitor;

var logPath = Path.Combine(AppContext.BaseDirectory, "logs", "monitor-.log");

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(
        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        path: logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

// --test mode: send a test Telegram notification and exit
if (args.Length > 0 && args[0].Equals("--test", StringComparison.OrdinalIgnoreCase))
{
    var cfg = new ConfigurationBuilder()
        .AddIniFile(Path.Combine(AppContext.BaseDirectory, "sys.ini"), optional: false)
        .AddEnvironmentVariables()
        .AddCommandLine(args.Skip(1).ToArray())
        .Build();

    var monitor  = cfg.GetSection(MonitorOptions.SectionName).Get<MonitorOptions>()  ?? new MonitorOptions();
    var telegram = cfg.GetSection(TelegramOptions.SectionName).Get<TelegramOptions>() ?? new TelegramOptions();

    var dummy = new List<KilledProcessInfo> { new(9999, 2.55) };

    using var loggerFactory = LoggerFactory.Create(b => b.AddSerilog());
    var testLogger = loggerFactory.CreateLogger("Test");

    Log.Information("Sending test Telegram notification …");
    await TelegramNotifier.SendAsync(telegram, monitor, dummy, testLogger);
    Log.CloseAndFlush();
    return 0;
}

try
{
    Log.Information("========== Process Memory Monitor starting ==========");

    var host = Host.CreateDefaultBuilder(args)
        .UseWindowsService(o => o.ServiceName = "ProcessMemMonitor")
        .UseSerilog()
        .ConfigureAppConfiguration((_, config) =>
        {
            // Priority chain (low → high): sys.ini < env vars < CLI args
            config.Sources.Clear();
            config.AddIniFile(
                Path.Combine(AppContext.BaseDirectory, "sys.ini"),
                optional: false,
                reloadOnChange: true);
            config.AddEnvironmentVariables();
            config.AddCommandLine(args);
        })
        .ConfigureServices((ctx, services) =>
        {
            // Validated on start: a bad value must stop the host before the first pass runs
            services.AddOptions<MonitorOptions>()
                .Bind(ctx.Configuration.GetSection(MonitorOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.ProcessName),
                    "Monitor:ProcessName must not be empty")
                .Validate(o => double.IsFinite(o.MemThresholdGb) && o.MemThresholdGb > 0,
                    "Monitor:MemThresholdGb must be a finite number greater than 0")
                // Upper bound: Task.Delay's limit of int.MaxValue milliseconds, in whole seconds
                .Validate(o => o.CheckIntervalSeconds is >= 1 and <= 2_147_483,
                    "Monitor:CheckIntervalSeconds must be between 1 and 2147483")
                .ValidateOnStart();
            services.Configure<TelegramOptions>(
                ctx.Configuration.GetSection(TelegramOptions.SectionName));
            services.AddHostedService<Worker>();
        })
        .Build();

    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;
