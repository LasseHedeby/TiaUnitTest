using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using TiaUt.Agent.Core.Abstractions;
using TiaUt.Agent.Core.Services;
using TiaUt.Agent.Driver.Mock;
using TiaUt.Agent.Driver.PlcSimAdv;
using TiaUt.Agent.Host.Auth;
using TiaUt.Agent.Host.Services;

var options = AgentHostOptions.Parse(args);

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(options.ListenAddress, options.ListenPort, listen =>
    {
        listen.Protocols = HttpProtocols.Http2;
        if (!string.IsNullOrWhiteSpace(options.TlsPfxPath))
        {
            listen.UseHttps(options.TlsPfxPath, options.TlsPfxPassword);
        }
    });
});

if (!IPAddress.IsLoopback(options.ListenAddress) && string.IsNullOrWhiteSpace(options.AuthToken))
{
    Console.Error.WriteLine(
        "ERROR: Refusing to bind to non-loopback address without --auth-token (or TIAUT_AUTH_TOKEN).");
    return 2;
}

builder.Services.AddGrpc(grpc =>
{
    grpc.EnableDetailedErrors = true;
    grpc.MaxReceiveMessageSize = 64 * 1024 * 1024;
    grpc.Interceptors.Add<BearerAuthInterceptor>();
});

builder.Services.AddSingleton(new BearerAuthInterceptor(options.AuthToken));
builder.Services.AddSingleton(sp => new VsmcArtifactStore(
    Path.Combine(options.DataDir, "artifacts"),
    sp.GetRequiredService<ILogger<VsmcArtifactStore>>()));

builder.Services.AddSingleton(sp => new BuildCacheStore(
    options.DataDir,
    sp.GetRequiredService<VsmcArtifactStore>()));

builder.Services.AddSingleton(new TemplateRegistry(options.TemplateDir));

builder.Services.AddSingleton<IPlcDriver>(sp =>
{
    if (string.Equals(options.Driver, "mock", StringComparison.OrdinalIgnoreCase))
    {
        return new MockPlcDriver();
    }

    if (!OperatingSystem.IsWindows())
    {
        throw new PlatformNotSupportedException(
            "Driver 'plcsim' requires Windows x64. Run with '--driver mock' on Linux/macOS.");
    }

    return new PlcSimAdvDriver(
        options.PlcsimApiPath,
        sp.GetRequiredService<ILogger<PlcSimAdvDriver>>());
});

builder.Services.AddSingleton(sp => new SessionManager(
    sp.GetRequiredService<IPlcDriver>(),
    sp.GetRequiredService<VsmcArtifactStore>(),
    Path.Combine(options.DataDir, "sessions"),
    options.MaxInstances,
    sp.GetRequiredService<ILogger<SessionManager>>()));

builder.Services.AddSingleton<IPlcBuilder>(sp =>
{
    if (!options.EnableOpenness)
    {
        return new DisabledPlcBuilder();
    }

    if (string.Equals(options.Driver, "mock", StringComparison.OrdinalIgnoreCase))
    {
        return new MockPlcBuilder(
            sp.GetRequiredService<VsmcArtifactStore>(),
            sp.GetRequiredService<BuildCacheStore>());
    }

    var workerPath = options.OpennessWorkerPath
        ?? Path.Combine(AppContext.BaseDirectory, "TiaUt.Builder.Openness.exe");

    return new OpennessProcessBuilder(
        sp.GetRequiredService<IPlcDriver>(),
        sp.GetRequiredService<VsmcArtifactStore>(),
        sp.GetRequiredService<BuildCacheStore>(),
        sp.GetRequiredService<TemplateRegistry>(),
        workerPath,
        Path.Combine(options.DataDir, "builds"),
        sp.GetRequiredService<ILogger<OpennessProcessBuilder>>(),
        options.PlcsimInterface,
        options.PlcsimIp,
        options.PlcsimSubnetMask,
        options.TiaWithUi);
});

var app = builder.Build();
// Eagerly initialize the configured driver so PLCSIM Advanced API loading is verified at startup.
_ = app.Services.GetRequiredService<IPlcDriver>();
app.MapGrpcService<ArtifactGrpcService>();
app.MapGrpcService<SessionGrpcService>();
app.MapGrpcService<SimulationGrpcService>();
app.MapGrpcService<BuildGrpcService>();

Console.WriteLine(
    $"TiaUnitTest Agent listening on {options.ListenAddress}:{options.ListenPort} " +
    $"(driver={options.Driver}, maxInstances={options.MaxInstances}, openness={options.EnableOpenness}, dataDir={options.DataDir})");

await app.RunAsync();
return 0;

internal sealed record AgentHostOptions(
    IPAddress ListenAddress,
    int ListenPort,
    string Driver,
    int MaxInstances,
    string DataDir,
    string? AuthToken,
    string? PlcsimApiPath,
    string? TlsPfxPath,
    string? TlsPfxPassword,
    bool EnableOpenness,
    string? TemplateDir,
    string? OpennessWorkerPath,
    string PlcsimInterface,
    string PlcsimIp,
    string PlcsimSubnetMask,
    bool TiaWithUi)
{
    public static AgentHostOptions Parse(string[] args)
    {
        var listen = "127.0.0.1:50051";
        var driver = OperatingSystem.IsWindows() ? "plcsim" : "mock";
        var maxInstances = 4;
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TiaUnitTest");
        var authToken = Environment.GetEnvironmentVariable("TIAUT_AUTH_TOKEN");
        var plcsimApiPath = Environment.GetEnvironmentVariable("TIAUT_PLCSIM_API_PATH");
        string? tlsPfx = null;
        string? tlsPass = null;
        var enableOpenness = false;
        var templateDir = Environment.GetEnvironmentVariable("TIAUT_TEMPLATE_DIR");
        var opennessWorker = Environment.GetEnvironmentVariable("TIAUT_OPENNESS_WORKER");
        var plcsimInterface = Environment.GetEnvironmentVariable("TIAUT_PLCSIM_INTERFACE") ?? "tcpip";
        var plcsimIp = Environment.GetEnvironmentVariable("TIAUT_PLCSIM_IP") ?? "192.168.0.1";
        var plcsimMask = Environment.GetEnvironmentVariable("TIAUT_PLCSIM_MASK") ?? "255.255.255.0";
        var tiaWithUi = false;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {args[i]}");
            switch (args[i])
            {
                case "--listen": listen = Next(); break;
                case "--driver": driver = Next(); break;
                case "--max-instances": maxInstances = int.Parse(Next()); break;
                case "--data-dir": dataDir = Next(); break;
                case "--auth-token": authToken = Next(); break;
                case "--plcsim-api-path": plcsimApiPath = Next(); break;
                case "--tls-pfx": tlsPfx = Next(); break;
                case "--tls-pfx-password": tlsPass = Next(); break;
                case "--enable-openness": enableOpenness = true; break;
                case "--template-dir": templateDir = Next(); break;
                case "--openness-worker": opennessWorker = Next(); break;
                case "--plcsim-interface": plcsimInterface = Next(); break;
                case "--plcsim-ip": plcsimIp = Next(); break;
                case "--plcsim-mask": plcsimMask = Next(); break;
                case "--tia-ui": tiaWithUi = true; break;
            }
        }

        var parts = listen.Split(':');
        var ip = IPAddress.Parse(parts[0]);
        var port = parts.Length > 1 ? int.Parse(parts[1]) : 50051;

        return new AgentHostOptions(
            ip, port, driver, maxInstances, dataDir, authToken, plcsimApiPath,
            tlsPfx, tlsPass, enableOpenness, templateDir, opennessWorker,
            plcsimInterface, plcsimIp, plcsimMask, tiaWithUi);
    }
}
