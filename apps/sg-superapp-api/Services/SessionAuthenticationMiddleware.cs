namespace Sg.SuperApp.Api.Services;

public sealed class SessionAuthenticationMiddleware
{
    private readonly RequestDelegate _next;

    public SessionAuthenticationMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        RequestUserContext userContext,
        PostgresPortalRepository repository)
    {
        var token = SessionCookie.ResolveToken(context.Request);
        if (token is not null)
        {
            userContext.User = await repository.GetSessionUserAsync(token, context.RequestAborted);
        }

        await _next(context);
    }
}
