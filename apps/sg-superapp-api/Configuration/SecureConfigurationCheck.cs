using Sg.SuperApp.Api.Services;

namespace Sg.SuperApp.Api.Configuration;

/// <summary>
/// Revision de arranque para despliegues reales. Se activa con la variable de entorno
/// <c>Security__RequireSecureConfig=true</c> (en desarrollo local queda apagada para no
/// romper los scripts). Si esta activa y algo es inseguro, la API no arranca.
/// </summary>
public static class SecureConfigurationCheck
{
    private const string DefaultAdminUsername = "admin.sg";
    private static readonly string[] KnownDefaultPasswords = { "Admin123" };

    public static async Task RunAsync(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SecureConfiguration");
        var required = app.Configuration.GetValue<bool>("Security:RequireSecureConfig");
        var problems = new List<string>();

        var connectionString = app.Configuration.GetConnectionString("Postgres") ?? string.Empty;
        if (connectionString.Contains("change_me", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("La cadena de conexion a PostgreSQL usa la clave de ejemplo (change_me).");
        }

        var origins = app.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
        if (origins.Length == 0)
        {
            problems.Add("CORS no esta configurado (Cors:AllowedOrigins) y usaria los origenes locales por defecto.");
        }

        if (origins.Any(origin => origin.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || origin.Contains("127.0.0.1", StringComparison.Ordinal)))
        {
            problems.Add("CORS permite origenes locales (localhost).");
        }

        var repository = app.Services.GetRequiredService<PostgresPortalRepository>();
        if (await repository.CanConnectAsync())
        {
            foreach (var candidate in KnownDefaultPasswords)
            {
                if (await repository.UserHasPasswordAsync(DefaultAdminUsername, candidate))
                {
                    problems.Add($"El usuario {DefaultAdminUsername} conserva su clave por defecto.");
                    break;
                }
            }
        }

        foreach (var problem in problems)
        {
            logger.LogWarning("Configuracion insegura: {Problem}", problem);
        }

        if (required && problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Arranque cancelado (Security:RequireSecureConfig=true): " + string.Join(" ", problems));
        }
    }
}
