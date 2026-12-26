namespace Sg.SuperApp.Api.Services;

// La fecha de negocio es la de Colombia, no la del servidor: un contenedor o una VM en UTC cambia de dia
// a las 19:00 de Bogota y marcaria vencidas las capacitaciones 5 horas antes. Se usa TimeZoneInfo en vez
// del TZ del proceso para no depender de como este configurado el host.
public static class BogotaClock
{
    private static readonly TimeZoneInfo Zone = Resolve();

    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);

    public static DateOnly Today => DateOnly.FromDateTime(Now);

    public static DateTime FromUtc(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    private static TimeZoneInfo Resolve()
    {
        foreach (var id in new[] { "America/Bogota", "SA Pacific Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
        }

        // Colombia no usa horario de verano: UTC-5 fijo es exacto si el host no tiene base de zonas.
        return TimeZoneInfo.CreateCustomTimeZone("America/Bogota", TimeSpan.FromHours(-5), "Bogota", "Bogota");
    }
}
