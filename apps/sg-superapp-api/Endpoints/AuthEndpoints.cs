using Sg.SuperApp.Api.Contracts.Auth;
using Sg.SuperApp.Api.Services;

namespace Sg.SuperApp.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/login", async (LoginRequest request, PostgresPortalRepository repository, LoginAttemptLimiter limiter, ILogger<Program> logger, HttpContext httpContext, CancellationToken cancellationToken) =>
        {
            var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "desconocida";
            if (limiter.IsBlocked(request.Username, clientIp))
            {
                logger.LogWarning("Login bloqueado por demasiados intentos de {Username} desde {RemoteIp}.", request.Username, clientIp);
                httpContext.Response.Headers["Retry-After"] = ((int)LoginAttemptLimiter.Window.TotalSeconds).ToString();
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            // Sin base de datos no hay autenticacion posible: nunca se cae a un usuario de prueba.
            if (!await repository.CanConnectAsync(cancellationToken))
            {
                logger.LogError("Login rechazado: la base de datos no responde.");
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var response = await repository.AuthenticateAsync(request, cancellationToken)
                ?? new LoginResponse(false, "Usuario o contrasena incorrectos.", null, null);

            if (response.Authenticated)
            {
                limiter.RegisterSuccess(request.Username);
                logger.LogInformation("Login correcto de {Username} desde {RemoteIp}.", request.Username, clientIp);
            }
            else
            {
                limiter.RegisterFailure(request.Username, clientIp);
                logger.LogWarning("Login fallido de {Username} desde {RemoteIp}.", request.Username, clientIp);
            }

            if (!response.Authenticated)
            {
                return Results.BadRequest(response);
            }

            // El navegador pide modo cookie: el token solo viaja en la cookie HttpOnly, no en el cuerpo.
            if (SessionCookie.WantsCookieMode(httpContext.Request) && response.SessionToken is not null)
            {
                SessionCookie.Write(httpContext, response.SessionToken);
                response = response with { SessionToken = null };
            }

            return Results.Ok(response);
        });

        app.MapPost("/api/auth/logout", async (HttpContext httpContext, RequestUserContext userContext, PostgresPortalRepository repository, ILogger<Program> logger, CancellationToken cancellationToken) =>
        {
            if (userContext.User is null)
            {
                return Results.Unauthorized();
            }

            var token = SessionCookie.ResolveToken(httpContext.Request)!;
            await repository.RevokeSessionAsync(token, cancellationToken);
            SessionCookie.Delete(httpContext);
            logger.LogInformation("Cierre de sesion de {Username}.", userContext.User.Username);
            return Results.NoContent();
        });

        app.MapGet("/api/auth/me", (RequestUserContext userContext) =>
        {
            return userContext.User is null ? Results.Unauthorized() : Results.Ok(userContext.User);
        });

        return app;
    }
}
