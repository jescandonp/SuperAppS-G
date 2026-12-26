using Npgsql;
using System.Globalization;
using Sg.SuperApp.Api.Services;
var host = Environment.GetEnvironmentVariable("PGHOST") ?? "localhost";
// 2026-12-27 01:00 UTC == 2026-12-26 20:00 en Bogota: el dia de negocio sigue siendo el 26.
var b = BogotaClock.FromUtc(new DateTime(2026,12,27,1,0,0,DateTimeKind.Utc));
Console.WriteLine($"clock: {b:yyyy-MM-dd HH:mm} (esperado 2026-12-26 20:00)  process-local-tz={TimeZoneInfo.Local.Id}");
var cs = new NpgsqlConnectionStringBuilder($"Host={host};Database=sg_superapp_dev;Username=sg_app;Password=sg_app_change_me"){ Timezone="America/Bogota" };
await using var c = new NpgsqlConnection(cs.ConnectionString); await c.OpenAsync();
await using var cmd = new NpgsqlCommand("select current_setting('TimeZone'), (now() at time zone 'utc')::text, current_date::text, now()::text", c);
await using var r = await cmd.ExecuteReaderAsync(); await r.ReadAsync();
Console.WriteLine($"pg: TimeZone={r.GetString(0)} utc={r.GetString(1)} current_date={r.GetString(2)} now={r.GetString(3)}");
var es = new CultureInfo("es-CO"); Console.WriteLine($"cultura es-CO: {new DateTime(2026,12,26).ToString("D", es)} | {1234.5m.ToString("N2", es)}");
