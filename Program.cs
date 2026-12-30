using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Serilog;
using SvchostMonitor;

// Log messages contain characters such as "—" that a legacy console code page (e.g. cp950)
// prints as garbage. As a Windows service there is no console and the setter can throw.
try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
catch (Exception) { /* cosmetic only — never a reason not to start */ }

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

var iniPath = Path.Combine(AppContext.BaseDirectory, "sys.ini");

// --test mode: send a test Telegram notification and exit.
// Exit code 0 = delivered, 2 = not delivered (no sys.ini, Telegram not configured, send failed).
if (args.Length > 0 && args[0].Equals("--test", StringComparison.OrdinalIgnoreCase))
{
    if (!File.Exists(iniPath))
    {
        Log.Error("{Path} not found — copy sys.ini.example to sys.ini and fill it in first", iniPath);
        Log.CloseAndFlush();
        return 2;
    }

    var cfg = new ConfigurationBuilder()
        .AddIniFile(iniPath, optional: false)
        .AddEnvironmentVariables()
        .AddCommandLine(args.Skip(1).ToArray())
        .Build();

    var monitor  = cfg.GetSection(MonitorOptions.SectionName).Get<MonitorOptions>()  ?? new MonitorOptions();
    var telegram = cfg.GetSection(TelegramOptions.SectionName).Get<TelegramOptions>() ?? new TelegramOptions();

    var dummy = new List<ProcessReport>
    {
        new(9999, 2.55, monitor.DryRun ? ProcessOutcome.WouldKill : ProcessOutcome.Killed, [])
    };

    using var loggerFactory = LoggerFactory.Create(b => b.AddSerilog());
    var testLogger = loggerFactory.CreateLogger("Test");

    Log.Information("Sending test Telegram notification …");
    var delivered = await TelegramNotifier.SendAsync(telegram, monitor, dummy, testLogger);
    Log.CloseAndFlush();
    return delivered ? 0 : 2;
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
            // Worker reads the options once at startup, so watching the file would achieve nothing
            config.AddIniFile(iniPath, optional: false, reloadOnChange: false);
            config.AddEnvironmentVariables();
            config.AddCommandLine(args);
        })
        .ConfigureServices((ctx, services) =>
        {
            // Validated on start: a bad value must stop the host before the first pass runs
            services.AddOptions<MonitorOptions>()
                .Bind(ctx.Configuration.GetSection(MonitorOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<MonitorOptions>, MonitorOptionsValidator>();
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
