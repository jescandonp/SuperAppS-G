namespace Sg.SuperApp.Api.Services;

// El navegador guarda el token de sesion en una cookie HttpOnly: el JavaScript de la pagina (y por
// tanto un XSS) nunca lo ve. Los clientes que no son el navegador (scripts, verificadores) siguen
// usando "Authorization: Bearer", que no es vulnerable a CSRF.
public static class SessionCookie
{
    public const string Name = "sg_session";

    // El frontend envia este encabezado en cada peticion. Al ser personalizado, el navegador exige
    // preflight de CORS, y CORS solo admite los origenes configurados: un sitio ajeno no puede
    // fabricar una peticion con cookie que lo incluya. Es la defensa CSRF junto con SameSite=Strict.
    public const string CsrfHeader = "X-Sg-Requested-With";

    // Opt-in del frontend: pide que el token viaje solo en la cookie y no en el cuerpo de la respuesta.
    public const string CookieModeHeader = "X-Sg-Cookie-Session";

    public static void Write(HttpContext context, string token)
    {
        context.Response.Cookies.Append(Name, token, Options(context));
    }

    public static void Delete(HttpContext context)
    {
        context.Response.Cookies.Delete(Name, Options(context));
    }

    public static bool WantsCookieMode(HttpRequest request) =>
        request.Headers.ContainsKey(CookieModeHeader);

    private static CookieOptions Options(HttpContext context) => new()
    {
        HttpOnly = true,
        Secure = context.Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = "/api",
        IsEssential = true
    };

    // Devuelve el token del encabezado Bearer o, si no hay, el de la cookie. Con cookie, las
    // peticiones que modifican datos deben traer el encabezado anti-CSRF.
    public static string? ResolveToken(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.FirstOrDefault();
        if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
        {
            return authorization["Bearer ".Length..].Trim();
        }

        if (!request.Cookies.TryGetValue(Name, out var cookieToken) || string.IsNullOrWhiteSpace(cookieToken))
        {
            return null;
        }

        var safeMethod = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
        if (!safeMethod && !request.Headers.ContainsKey(CsrfHeader))
        {
            return null;
        }

        return cookieToken;
    }
}
