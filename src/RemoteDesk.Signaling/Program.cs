using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Npgsql;
using RemoteDesk.Core;
using RemoteDesk.Protocol;
using RemoteDesk.Security;
using RemoteDesk.Signaling;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services
    .AddOptions<RemoteDeskServerOptions>()
    .Bind(builder.Configuration.GetSection(RemoteDeskServerOptions.SectionName))
    .PostConfigure(options =>
    {
        var envBootstrap = Environment.GetEnvironmentVariable("REMOTEDESK_BOOTSTRAP_TOKEN")
            ?? Environment.GetEnvironmentVariable("RemoteDesk__BootstrapToken");
        if (!string.IsNullOrWhiteSpace(envBootstrap))
        {
            options.BootstrapToken = envBootstrap;
        }

        var envOperator = Environment.GetEnvironmentVariable("REMOTEDESK_OPERATOR_KEY")
            ?? Environment.GetEnvironmentVariable("RemoteDesk__OperatorKey");
        if (!string.IsNullOrWhiteSpace(envOperator))
        {
            options.OperatorKey = envOperator;
        }

        var envSigning = Environment.GetEnvironmentVariable("REMOTEDESK_SIGNING_KEY")
            ?? Environment.GetEnvironmentVariable("RemoteDesk__SigningKey");
        if (!string.IsNullOrWhiteSpace(envSigning))
        {
            options.SigningKey = envSigning;
        }
    })
    .Validate(options => options.SigningKey.Length >= 32, "SigningKey must contain at least 32 characters.")
    .Validate(options => options.RequestLifetimeMinutes is > 0 and <= 30, "Request lifetime must be 1-30 minutes.")
    .Validate(options => options.TicketLifetimeMinutes is > 0 and <= 60, "Ticket lifetime must be 1-60 minutes.")
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<IOptions<RemoteDeskServerOptions>>().Value;
    return options;
});
builder.Services.AddSingleton(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<RemoteDeskServerOptions>();
    return new SessionTokenService(options.SigningKey, serviceProvider.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton<IOperatorAuthService>(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<RemoteDeskServerOptions>();
    var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
    var oidcOptions = new OidcOperatorOptions
    {
        Issuer = options.OidcIssuer,
        Audience = options.OidcAudience,
        RequireMfa = options.RequireMfa,
        SymmetricKey = options.OidcSymmetricKey,
        RsaPublicKeyPems = options.OidcRsaPublicKeyPems,
        AllowedRoles = options.AllowedOperatorRoles,
        AllowLegacyKeyInDevelopment = options.AllowLegacyOperatorKey
            && (builder.Environment.IsDevelopment() || string.IsNullOrWhiteSpace(options.OidcIssuer)),
        LegacyOperatorKey = options.OperatorKey,
    };
    return new OperatorAuthService(oidcOptions, timeProvider);
});

builder.Services.AddRateLimiter(rateLimiterOptions =>
{
    rateLimiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rateLimiterOptions.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: remoteIp,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 180,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
            });
    });
});

var postgresConn = builder.Configuration.GetConnectionString("Postgres")
    ?? builder.Configuration[$"{RemoteDeskServerOptions.SectionName}:PostgresConnection"];

if (!string.IsNullOrWhiteSpace(postgresConn))
{
    var dataSource = NpgsqlDataSource.Create(postgresConn);
    builder.Services.AddSingleton(dataSource);
    builder.Services.AddSingleton<IDeviceStore, PostgresDeviceStore>();
    builder.Services.AddSingleton<ISessionStore, PostgresSessionStore>();
    builder.Services.AddSingleton<IAuditStore, PostgresAuditStore>();
}
else
{
    builder.Services.AddSingleton<DeviceRegistry>();
    builder.Services.AddSingleton<IDeviceStore>(sp => sp.GetRequiredService<DeviceRegistry>());
    builder.Services.AddSingleton<SessionRegistry>();
    builder.Services.AddSingleton<ISessionStore>(sp => sp.GetRequiredService<SessionRegistry>());
    builder.Services.AddSingleton<IAuditStore, InMemoryAuditStore>();
}

var redisConn = builder.Configuration.GetConnectionString("Redis")
    ?? builder.Configuration[$"{RemoteDeskServerOptions.SectionName}:RedisConnection"];

if (!string.IsNullOrWhiteSpace(redisConn))
{
    builder.Services.AddSingleton<IRelayBackplane>(_ => new RedisRelayBackplane(redisConn));
}
else
{
    builder.Services.AddSingleton<IRelayBackplane, InMemoryRelayBackplane>();
}

builder.Services.AddSingleton<SessionRelayHub>();

var app = builder.Build();
var serverOptions = app.Services.GetRequiredService<RemoteDeskServerOptions>();

if (!string.IsNullOrWhiteSpace(postgresConn))
{
    var ds = app.Services.GetRequiredService<NpgsqlDataSource>();
    await PostgresSchemaInitializer.InitializeAsync(ds);
}

if (!app.Environment.IsDevelopment()
    && (string.IsNullOrWhiteSpace(serverOptions.BootstrapToken)
        || serverOptions.BootstrapToken.Length < 16
        || string.IsNullOrWhiteSpace(serverOptions.SigningKey)
        || (serverOptions.AllowLegacyOperatorKey && string.IsNullOrWhiteSpace(serverOptions.OidcIssuer) && (string.IsNullOrWhiteSpace(serverOptions.OperatorKey) || serverOptions.OperatorKey.Length < 16))
        || serverOptions.BootstrapToken.StartsWith("local-", StringComparison.Ordinal)
        || serverOptions.OperatorKey.StartsWith("local-", StringComparison.Ordinal)
        || serverOptions.SigningKey.StartsWith("local-", StringComparison.Ordinal)))
{
    throw new InvalidOperationException("Production credentials must be configured via environment variables and cannot use development defaults.");
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});
app.UseRateLimiter();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20),
    AllowedOrigins = { },
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/devices/enroll", async (
    HttpContext context,
    DeviceEnrollmentRequest request,
    IDeviceStore devices,
    IAuditStore audit) =>
{
    if (!MatchesSecret(context.Request.Headers["X-Bootstrap-Token"], serverOptions.BootstrapToken))
    {
        return Results.Unauthorized();
    }

    try
    {
        ProtocolValidation.RequireText(request.Name, ProtocolValidation.MaxDeviceNameLength, nameof(request.Name));
        ProtocolValidation.RequireText(request.Platform, 80, nameof(request.Platform));
        var enrolled = await devices.EnrollAsync(request.Name.Trim(), request.Platform.Trim(), context.RequestAborted);
        await audit.RecordEventAsync("DeviceEnrolled", enrolled.DeviceId, null, null, request.Name.Trim(), context.RequestAborted);
        return Results.Ok(new DeviceEnrollmentResponse(enrolled.DeviceId, enrolled.DeviceSecret));
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new ErrorResponse("invalid_request", exception.Message));
    }
});

app.MapPost("/api/devices/{deviceId}/heartbeat", async (
    HttpContext context,
    string deviceId,
    HeartbeatRequest request,
    IDeviceStore devices) =>
{
    if (!await devices.AuthenticateAsync(deviceId, context.Request.Headers["X-Device-Secret"], context.RequestAborted))
    {
        Console.WriteLine($"[Heartbeat REJECTED] Device {deviceId} unauthorized (secret mismatch or missing).");
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(request.AgentVersion) || request.AgentVersion.Length > 40)
    {
        return Results.BadRequest(new ErrorResponse("invalid_request", "Agent version is invalid."));
    }

    if (request.Capabilities is null)
    {
        return Results.BadRequest(new ErrorResponse("invalid_request", "Capabilities are required."));
    }

    await devices.UpdateHeartbeatAsync(deviceId, request.AgentVersion, request.Capabilities, context.RequestAborted);
    Console.WriteLine($"[Heartbeat OK] Device {deviceId} ({request.Capabilities.Platform}, v{request.AgentVersion}) active.");
    return Results.NoContent();
});

app.MapGet("/api/devices/{deviceId}/requests", async (
    HttpContext context,
    string deviceId,
    IDeviceStore devices,
    ISessionStore sessions) =>
{
    if (!await devices.AuthenticateAsync(deviceId, context.Request.Headers["X-Device-Secret"], context.RequestAborted))
    {
        return Results.Unauthorized();
    }

    var pending = await sessions.GetPendingForDeviceAsync(deviceId, context.RequestAborted);
    if (pending.Count > 0)
    {
        Console.WriteLine($"[Device Poll] Device {deviceId} received {pending.Count} pending session request(s).");
    }
    return Results.Ok(pending);
});

app.MapPost("/api/devices/{deviceId}/requests/{sessionId}", async (
    HttpContext context,
    string deviceId,
    string sessionId,
    ApproveSessionRequest request,
    IDeviceStore devices,
    ISessionStore sessions,
    IAuditStore audit) =>
{
    if (!await devices.AuthenticateAsync(deviceId, context.Request.Headers["X-Device-Secret"], context.RequestAborted))
    {
        return Results.Unauthorized();
    }

    try
    {
        var decision = await sessions.DecideAsync(deviceId, sessionId, request, context.RequestAborted);
        var eventType = request.Approved ? "SessionApproved" : "SessionDeclined";
        Console.WriteLine($"[Session Decision] Device {deviceId} for session {sessionId}: Approved={request.Approved}, Granted={request.GrantedPermissions}");
        await audit.RecordEventAsync(eventType, deviceId, sessionId, null, $"Permissions: {request.GrantedPermissions}", context.RequestAborted);
        return Results.Ok(decision);
    }
    catch (KeyNotFoundException exception)
    {
        return Results.NotFound(new ErrorResponse("not_found", exception.Message));
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Unauthorized();
    }
    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new ErrorResponse("invalid_decision", exception.Message));
    }
});

app.MapPost("/api/sessions", async (
    HttpContext context,
    CreateSessionRequest request,
    IOperatorAuthService operatorAuth,
    ISessionStore sessions,
    IAuditStore audit) =>
{
    var auth = operatorAuth.Authenticate(
        context.Request.Headers.Authorization,
        context.Request.Headers["X-Operator-Key"]);
    if (!auth.IsSuccess || auth.Identity is null)
    {
        var statusCode = auth.FailureReason is "mfa_required" or "insufficient_role"
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;
        return Results.Json(new ErrorResponse(auth.FailureReason ?? "unauthorized", auth.Description ?? "Operator authentication failed."), statusCode: statusCode);
    }

    try
    {
        var verifiedOperator = auth.Identity.Subject;
        var verifiedRequest = request with { OperatorName = verifiedOperator };
        var session = await sessions.CreateAsync(verifiedRequest, context.RequestAborted);
        Console.WriteLine($"[Session Created] Operator '{verifiedOperator}' requested session with device {request.DeviceId} (Session: {session.SessionId})");
        await audit.RecordEventAsync(
            "SessionCreated",
            request.DeviceId,
            session.SessionId,
            auth.Identity.Subject,
            $"Requested: {request.RequestedPermissions} | MFA: {auth.Identity.IsMfaAuthenticated} | Roles: {string.Join(',', auth.Identity.Roles)}",
            context.RequestAborted);
        return Results.Ok(new CreateSessionResponse(session.SessionId, session.State, session.ExpiresAt));
    }
    catch (KeyNotFoundException exception)
    {
        return Results.NotFound(new ErrorResponse("device_not_found", exception.Message));
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new ErrorResponse("invalid_request", exception.Message));
    }
});

app.MapGet("/api/sessions", async (
    HttpContext context,
    IOperatorAuthService operatorAuth,
    ISessionStore sessions,
    [FromQuery] int limit = 10) =>
{
    var auth = operatorAuth.Authenticate(
        context.Request.Headers.Authorization,
        context.Request.Headers["X-Operator-Key"]);
    if (!auth.IsSuccess || auth.Identity is null)
    {
        var statusCode = auth.FailureReason is "mfa_required" or "insufficient_role"
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;
        return Results.Json(
            new ErrorResponse(auth.FailureReason ?? "unauthorized", auth.Description ?? "Operator authentication failed."),
            statusCode: statusCode);
    }

    var recent = await sessions.GetRecentAsync(
        auth.Identity.Subject,
        Math.Clamp(limit, 1, 50),
        context.RequestAborted);
    return Results.Ok(recent);
});

app.MapGet("/api/sessions/{sessionId}", async (
    HttpContext context,
    string sessionId,
    IOperatorAuthService operatorAuth,
    ISessionStore sessions) =>
{
    var auth = operatorAuth.Authenticate(
        context.Request.Headers.Authorization,
        context.Request.Headers["X-Operator-Key"]);
    if (!auth.IsSuccess || auth.Identity is null)
    {
        var statusCode = auth.FailureReason is "mfa_required" or "insufficient_role"
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;
        return Results.Json(new ErrorResponse(auth.FailureReason ?? "unauthorized", auth.Description ?? "Operator authentication failed."), statusCode: statusCode);
    }

    try
    {
        var owner = await sessions.GetOperatorNameAsync(sessionId, context.RequestAborted);
        var caller = auth.Identity.Subject;
        var isAdmin = auth.Identity.Roles.Contains("Administrator", StringComparer.OrdinalIgnoreCase);
        if (owner is not null && !isAdmin && !string.Equals(owner, caller, StringComparison.Ordinal))
        {
            return Results.Json(
                new ErrorResponse("forbidden", "You do not have permission to access this session."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var status = await sessions.GetStatusAsync(sessionId, context.RequestAborted);
        return Results.Ok(status);
    }
    catch (KeyNotFoundException exception)
    {
        return Results.NotFound(new ErrorResponse("not_found", exception.Message));
    }
});

app.MapGet("/api/audit", async (
    HttpContext context,
    IOperatorAuthService operatorAuth,
    IAuditStore audit,
    [FromQuery] string? deviceId,
    [FromQuery] string? sessionId,
    [FromQuery] int limit = 50) =>
{
    var auth = operatorAuth.Authenticate(
        context.Request.Headers.Authorization,
        context.Request.Headers["X-Operator-Key"]);
    if (!auth.IsSuccess || auth.Identity is null)
    {
        var statusCode = auth.FailureReason is "mfa_required" or "insufficient_role"
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;
        return Results.Json(new ErrorResponse(auth.FailureReason ?? "unauthorized", auth.Description ?? "Operator authentication failed."), statusCode: statusCode);
    }

    if (!auth.Identity.Roles.Contains("Administrator", StringComparer.OrdinalIgnoreCase))
    {
        return Results.Json(
            new ErrorResponse("insufficient_role", "Administrator role is required to query audit logs."),
            statusCode: StatusCodes.Status403Forbidden);
    }

    var events = await audit.GetEventsAsync(deviceId, sessionId, limit, context.RequestAborted);
    return Results.Ok(events);
});

app.Map("/ws/sessions/{sessionId}", async (
    HttpContext context,
    string sessionId,
    ISessionStore sessions,
    SessionTokenService tokenService,
    SessionRelayHub relay,
    IAuditStore audit) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var authorization = context.Request.Headers.Authorization.ToString();
    var ticket = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? authorization["Bearer ".Length..].Trim()
        : string.Empty;

    var validation = tokenService.Validate(ticket, null, sessionId);
    if (!validation.IsValid || validation.Claims is null
        || !await sessions.IsTicketValidForSessionAsync(
            sessionId,
            validation.Claims.DeviceId,
            validation.Claims.Permissions,
            context.RequestAborted))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var duplicateRejected = false;
    try
    {
        await sessions.SetStateAsync(sessionId, SessionState.Active, context.RequestAborted);
        await audit.RecordEventAsync("SessionConnected", validation.Claims.DeviceId, sessionId, null, $"Role: {validation.Claims.Role}");
        Console.WriteLine($"[Relay Connected] Role: {validation.Claims.Role} joined session {sessionId} for device {validation.Claims.DeviceId}");
        await relay.JoinAsync(sessionId, validation.Claims.Role, socket, context.RequestAborted);
    }
    catch (InvalidOperationException)
    {
        duplicateRejected = true;
        socket.Abort();
    }
    finally
    {
        if (!duplicateRejected)
        {
            await sessions.SetStateAsync(sessionId, SessionState.Disconnected);
            await audit.RecordEventAsync("SessionDisconnected", validation.Claims.DeviceId, sessionId, null, $"Role: {validation.Claims.Role}");
            Console.WriteLine($"[Relay Disconnected] Role: {validation.Claims.Role} left session {sessionId}");
        }
    }
});

app.Run();

static bool MatchesSecret(string? supplied, string expected)
{
    if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(expected))
    {
        return false;
    }

    var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    return suppliedBytes.Length == expectedBytes.Length
        && CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
}

public partial class Program;
