using System.Net;
using FleetBench.Api;
using FleetBench.Data;
using FleetBench.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;

if (args.Length == 2 && args[0] == "hash-password")
{
    Console.WriteLine(BCrypt.Net.BCrypt.HashPassword(args[1]));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["FLEET_BENCH_BIND_URL"] ?? "http://127.0.0.1:5100");

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("127.0.0.1/32"));
    options.KnownProxies.Add(IPAddress.Loopback);
});

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-XSRF-TOKEN";
    options.Cookie.Name = ".fleetbench.xsrf";
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = ".fleetbench.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.LoginPath = "/pages/bench.html";
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddSingleton<BenchDbContext>();
builder.Services.AddSingleton<AgentTokenValidator>();
builder.Services.AddSingleton<OperatorAuth>();
builder.Services.AddSingleton<HardwareIdentityService>();
builder.Services.AddSingleton<ThermalMathService>();
builder.Services.AddSingleton<AmbientSensorService>();
builder.Services.AddSingleton<AgentSocketHub>();
builder.Services.AddSingleton<UiEventHub>();
builder.Services.AddSingleton<FileStore>();
builder.Services.AddSingleton<LoginRateLimiter>();
builder.Services.AddSingleton<DiscoveryStatus>();
builder.Services.AddSingleton<MachineRepository>();
builder.Services.AddHostedService<HeartbeatMonitorService>();
builder.Services.AddHostedService<DiscoveryListenerService>();

var app = builder.Build();

app.Services.GetRequiredService<BenchDbContext>().Initialize();

app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (ConflictException exception)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { error = exception.Message });
    }
    catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { error = "The operation conflicts with another change." });
    }
    catch (KeyNotFoundException exception)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = exception.Message });
    }
    catch (ArgumentOutOfRangeException exception)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = exception.Message });
    }
    catch (AntiforgeryValidationException)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = "Invalid antiforgery token." });
    }
});

app.UseStaticFiles();
app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();

app.MapAuthEndpoints();
app.MapMachineEndpoints();
app.MapTelemetryEndpoints();
app.MapPolicyEndpoints();
app.MapFileEndpoints();
app.MapShellEndpoints();

app.Map("/ws/agent", async (HttpContext context, AgentTokenValidator validator, AgentSocketHub hub) =>
{
    if (!validator.TryGetMachineId(context, out var machineId))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    await hub.HandleAsync(context, machineId);
});

app.MapGet("/ws/fleet/events", (HttpContext context, UiEventHub hub) => hub.HandleAsync(context))
    .RequireAuthorization();

app.MapGet("/api/servers/status", (IConfiguration configuration, AgentSocketHub hub, DiscoveryStatus discovery) =>
{
    var bindUrl = configuration["FLEET_BENCH_BIND_URL"] ?? "http://127.0.0.1:5100";
    var dbPath = Path.GetFullPath(configuration["FLEET_BENCH_DB_PATH"]
        ?? Path.Combine(AppContext.BaseDirectory, "fleet-bench.db"));
    return Results.Ok(new
    {
        controlPlane = new
        {
            bindUrl,
            dbPath,
            activeAgents = hub.ActiveSessionCount,
        },
        discovery = discovery.Snapshot(),
    });
}).RequireAuthorization();

app.MapGet("/", () => Results.Redirect("/pages/bench.html"));

app.Run();
