using Microsoft.AspNetCore.HttpOverrides;
using Sg.SuperApp.Api.Configuration;
using Sg.SuperApp.Api.Endpoints;
using Sg.SuperApp.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// Todas las sesiones de PostgreSQL trabajan en hora de Bogota (now(), current_date), sin depender de
// como este configurada la base. Si la cadena ya trae Timezone, se respeta.
var postgresConnection = builder.Configuration.GetConnectionString("Postgres");
if (!string.IsNullOrWhiteSpace(postgresConnection))
{
    var connectionBuilder = new Npgsql.NpgsqlConnectionStringBuilder(postgresConnection);
    if (string.IsNullOrWhiteSpace(connectionBuilder.Timezone))
    {
        connectionBuilder.Timezone = "America/Bogota";
        builder.Configuration["ConnectionStrings:Postgres"] = connectionBuilder.ConnectionString;
    }
}

builder.Services.Configure<ApplicationOptions>(builder.Configuration.GetSection("Application"));
builder.Services.AddSingleton<PostgresPortalRepository>();
builder.Services.AddSingleton<EmployeeCsvPrevalidationService>();
builder.Services.AddSingleton<EmployeeXlsxPrevalidationService>();
builder.Services.AddSingleton<ShiftCycleProjector>();
builder.Services.AddSingleton<SchedulingEligibilityService>();
builder.Services.AddSingleton<SchedulingRecommendationEngine>();
builder.Services.AddSingleton<SchedulingExportService>();
builder.Services.AddSingleton<SchedulingRuleProfileValidator>();
builder.Services.AddSingleton<SchedulingRuleProfileRepository>();
builder.Services.AddSingleton<SchedulingRuleEvaluator>();
builder.Services.AddSingleton<SchedulingRuleHttpRepository>();
builder.Services.AddScoped<RequestUserContext>();
builder.Services.AddScoped<PortalAuthorizationService>();
builder.Services.AddSingleton<LoginAttemptLimiter>();

// Origenes permitidos: por configuracion (Cors:AllowedOrigins), con el frontend local por defecto.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    is { Length: > 0 } configuredOrigins
    ? configuredOrigins
    : new[] { "http://localhost:3000", "http://127.0.0.1:3000" };

builder.Services.AddCors(options =>
{
    options.AddPolicy("LocalFrontend", policy =>
    {
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()
            .WithExposedHeaders("X-Total-Count");
    });
});

// Detras de un proxy (Caddy) la API solo ve conexiones HTTP desde el proxy: sin esto la cookie de sesion no
// se marca Secure y el limite de intentos agrupa a todos los usuarios bajo la IP del proxy. Es opt-in
// (Proxy__TrustForwardedHeaders=true) porque confiar en X-Forwarded-* solo es seguro si la API no es alcanzable
// directamente: en el compose de produccion no publica ningun puerto.
var trustForwardedHeaders = builder.Configuration.GetValue<bool>("Proxy:TrustForwardedHeaders");
if (trustForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });
}

var app = builder.Build();

await SecureConfigurationCheck.RunAsync(app);

if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Cache-Control"] = "no-store";
    await next();
});

app.UseCors("LocalFrontend");
app.UseMiddleware<SessionAuthenticationMiddleware>();

app.MapGet("/", () => Results.Redirect("/api/health"));

app.MapPost("/api/portal/scheduling/recommendations/generate", async (
    Sg.SuperApp.Api.Domain.ScheduleRecommendationRequest request,
    SchedulingRecommendationEngine engine,
    PostgresPortalRepository repository,
    PortalAuthorizationService authorization,
    CancellationToken cancellationToken) =>
{
    var denied = await authorization.RequireAsync("SCHEDULING", "GENERATE", cancellationToken);
    if (denied is not null) return denied;
    try
    {
        var recommendation = engine.Generate(request);
        if (request.ScheduleVersionId is null) return Results.Ok(recommendation);
        var runId = await repository.PersistScheduleRecommendationAsync(request, recommendation, cancellationToken);
        return Results.Ok(recommendation with { RunId = runId });
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { message = exception.Message });
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { message = exception.Message });
    }
});

app.MapHealthEndpoints();
app.MapAuthEndpoints();
app.MapPortalEndpoints();
app.MapSchedulingRuleEndpoints();

app.Run();
