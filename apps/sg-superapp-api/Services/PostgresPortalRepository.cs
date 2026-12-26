using Npgsql;
using NpgsqlTypes;
using System.Globalization;
using System.Text.Json;
using System.Data;
using Sg.SuperApp.Api.Certificates;
using Sg.SuperApp.Api.Configuration;
using Sg.SuperApp.Api.Contracts.Auth;
using Sg.SuperApp.Api.Contracts.Portal;
using Sg.SuperApp.Api.Domain;

namespace Sg.SuperApp.Api.Services;

public sealed class PostgresPortalRepository
{
    private sealed class TrainingComplianceSummaryAccumulator
    {
        public TrainingComplianceSummaryAccumulator(long employeeId, string identificationNumber, string fullName, string employmentStatus, string jobTitle, string? currentPositionName)
        {
            EmployeeId = employeeId;
            IdentificationNumber = identificationNumber;
            FullName = fullName;
            EmploymentStatus = employmentStatus;
            JobTitle = jobTitle;
            CurrentPositionName = currentPositionName;
        }

        public long EmployeeId { get; }
        public string IdentificationNumber { get; }
        public string FullName { get; }
        public string EmploymentStatus { get; }
        public string JobTitle { get; }
        public string? CurrentPositionName { get; }
        public int BlockingExpiredRequirementsCount { get; set; }
        public string WorstComplianceStatus { get; set; } = "AL_DIA";
        public int ActiveRequirementsCount { get; set; }

        public TrainingComplianceSummaryResponse ToResponse(DateTimeOffset calculatedAt)
        {
            return new TrainingComplianceSummaryResponse(
                EmployeeId,
                IdentificationNumber,
                FullName,
                EmploymentStatus,
                JobTitle,
                CurrentPositionName,
                BlockingExpiredRequirementsCount > 0 ? "NO_HABILITADO" : "HABILITADO",
                BlockingExpiredRequirementsCount,
                WorstComplianceStatus,
                ActiveRequirementsCount,
                calculatedAt);
        }
    }

    private sealed record TrainingAlertCandidate(
        long RecordId,
        long EmployeeId,
        string FullName,
        string IdentificationNumber,
        string RequirementTypeName,
        string Category,
        DateOnly ExpiresAt,
        string ComplianceStatus,
        int DaysUntilExpiry);

    private sealed record ImportAlertCandidate(
        long BatchId,
        string FileName,
        int TotalRecords,
        int IncompleteRecords,
        int DuplicateRecords,
        int InvalidRecords);

    private sealed record CertificateAlertCandidate(
        long CertificateId,
        string CertificateNumber,
        string Status,
        string CertificateType,
        string Purpose);

    private static readonly IReadOnlyDictionary<string, (string Label, string Description, string Status)> ModuleCatalog =
        new Dictionary<string, (string Label, string Description, string Status)>(StringComparer.OrdinalIgnoreCase)
        {
            ["DASHBOARD"] = ("Dashboard", "Indicadores del piloto por rol.", "Disponible"),
            ["EMPLOYEES"] = ("Empleados / Guardas", "Maestro de empleados y guardas I2.", "Disponible"),
            ["POSITIONS"] = ("Puestos de Servicio", "Listado, detalle y asignaciones I3.", "Disponible"),
            ["SCHEDULING"] = ("Programacion de Turnos", "Generacion asistida y aprobacion de programacion I9.", "Disponible"),
            ["CERTIFICATES"] = ("Certificaciones", "Firmantes y certificados laborales I4.", "Disponible"),
            ["COURSES"] = ("Cursos y Acreditaciones", "Tipos de curso, cumplimiento y registros I5.", "Disponible"),
            ["ALERTS"] = ("Alertas", "Generadores, exportacion y fallback de correo I6.", "Disponible"),
            ["IMPORTS"] = ("Cargas de Datos", "Historial y prevalidacion de cargas I2.", "Disponible"),
            ["AUDIT"] = ("Auditoria", "Consulta transversal de eventos I7.", "Disponible"),
            ["SETTINGS"] = ("Configuracion", "Proximamente / En diseno para incrementos futuros.", "Pendiente"),
            ["NOVEDADES"] = ("Novedades", "Proximamente / En diseno para incrementos futuros.", "Pendiente")
        };

    // AUDIT no tiene fila propia en role_permissions: el endpoint /api/portal/audit ya
    // reutiliza el permiso DASHBOARD/VIEW (ver PortalEndpoints), asi que su visibilidad en el
    // menu se deriva de ese mismo permiso en vez de requerir una migracion nueva.
    private const string AuditModuleCode = "AUDIT";
    private const string DashboardModuleCode = "DASHBOARD";

    // Orden de despliegue en el menu lateral, por flujo de trabajo (no alfabetico):
    // vista general -> datos maestros -> operacion -> cumplimiento -> soporte/administracion.
    private static readonly IReadOnlyList<string> ModuleDisplayOrder = new[]
    {
        "DASHBOARD", "EMPLOYEES", "POSITIONS", "SCHEDULING", "CERTIFICATES",
        "COURSES", "ALERTS", "IMPORTS", "AUDIT", "SETTINGS", "NOVEDADES"
    };

    private readonly string _connectionString;
    private readonly SchedulingRuleEvaluator _ruleEvaluator;
    private readonly SchedulingRuleProfileRepository _ruleProfileRepository;
    private readonly SchedulingRuleHttpRepository _ruleHttpRepository;
    private readonly SchedulingEligibilityService _eligibilityService;
    private readonly SchedulingRecommendationEngine _recommendationEngine;

    public PostgresPortalRepository(IConfiguration configuration, SchedulingRuleEvaluator ruleEvaluator,
        SchedulingRuleProfileRepository ruleProfileRepository, SchedulingRuleHttpRepository ruleHttpRepository,
        SchedulingEligibilityService eligibilityService, SchedulingRecommendationEngine recommendationEngine)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Connection string 'Postgres' not configured.");
        _ruleEvaluator = ruleEvaluator;
        _ruleProfileRepository = ruleProfileRepository;
        _ruleHttpRepository = ruleHttpRepository;
        _eligibilityService = eligibilityService;
        _recommendationEngine = recommendationEngine;
    }

    public async Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<LoginResponse?> AuthenticateAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                u.id,
                u.full_name,
                u.username,
                u.is_active,
                u.last_login_at,
                r.code as role_code
            from app_users u
            join user_roles ur on ur.user_id = u.id
            join roles r on r.id = ur.role_id
            where lower(u.username) = lower(@username)
              and u.password_hash = crypt(@password, u.password_hash)
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", request.Username);
        command.Parameters.AddWithValue("password", request.Password);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var profile = new UserProfileResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("full_name")),
            reader.GetString(reader.GetOrdinal("username")),
            reader.GetString(reader.GetOrdinal("role_code")),
            reader.GetBoolean(reader.GetOrdinal("is_active")),
            reader.IsDBNull(reader.GetOrdinal("last_login_at"))
                ? null
                : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("last_login_at"))));

        if (!profile.IsActive)
        {
            return new LoginResponse(false, "El usuario no se encuentra activo. Contacte al administrador.", null, null);
        }

        await reader.CloseAsync();
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        const string sessionSql = @"
            insert into app_sessions (token_hash, user_id, expires_at)
            values (encode(digest(@token, 'sha256'), 'hex'), @userId, NOW() + INTERVAL '30 minutes');";

        await using var sessionCommand = new NpgsqlCommand(sessionSql, connection);
        sessionCommand.Parameters.AddWithValue("token", token);
        sessionCommand.Parameters.AddWithValue("userId", profile.Id);
        await sessionCommand.ExecuteNonQueryAsync(cancellationToken);

        return new LoginResponse(true, "Autenticado.", token, profile);
    }

    public async Task<bool> UserHasPasswordAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select exists (
                select 1 from app_users
                where username = @username and password_hash = crypt(@password, password_hash));";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("password", password);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    public async Task<bool> RevokeSessionAsync(string token, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            update app_sessions
            set revoked_at = NOW()
            where token_hash = encode(digest(@token, 'sha256'), 'hex')
              and revoked_at is null;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("token", token);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<UserProfileResponse?> GetSessionUserAsync(string token, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select u.id, u.full_name, u.username, u.is_active, u.last_login_at, r.code as role_code
            from app_sessions s
            join app_users u on u.id = s.user_id
            join user_roles ur on ur.user_id = u.id
            join roles r on r.id = ur.role_id
            where s.token_hash = encode(digest(@token, 'sha256'), 'hex')
              and s.revoked_at is null
              and s.expires_at > NOW()
              and u.is_active = true
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("token", token);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new UserProfileResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("full_name")),
            reader.GetString(reader.GetOrdinal("username")),
            reader.GetString(reader.GetOrdinal("role_code")),
            reader.GetBoolean(reader.GetOrdinal("is_active")),
            reader.IsDBNull(reader.GetOrdinal("last_login_at"))
                ? null
                : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("last_login_at"))));
    }

    public async Task<bool> HasPermissionAsync(long userId, string moduleCode, string actionCode, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select exists (
                select 1
                from user_roles ur
                join role_permissions rp on rp.role_id = ur.role_id
                where ur.user_id = @userId
                  and upper(rp.module_code) = upper(@moduleCode)
                  and upper(rp.action_code) = upper(@actionCode)
                  and rp.allowed = true
            );";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("moduleCode", moduleCode);
        command.Parameters.AddWithValue("actionCode", actionCode);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    public async Task<UserProfileResponse?> GetCurrentUserAsync(string username, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                u.id,
                u.full_name,
                u.username,
                u.is_active,
                u.last_login_at,
                r.code as role_code
            from app_users u
            join user_roles ur on ur.user_id = u.id
            join roles r on r.id = ur.role_id
            where lower(u.username) = lower(@username)
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", username);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new UserProfileResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("full_name")),
            reader.GetString(reader.GetOrdinal("username")),
            reader.GetString(reader.GetOrdinal("role_code")),
            reader.GetBoolean(reader.GetOrdinal("is_active")),
            reader.IsDBNull(reader.GetOrdinal("last_login_at"))
                ? null
                : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("last_login_at"))));
    }

    public async Task<IReadOnlyList<PortalModuleResponse>> GetModulesAsync(string roleCode, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select distinct rp.module_code
            from role_permissions rp
            join roles r on r.id = rp.role_id
            where upper(r.code) = upper(@roleCode)
              and rp.allowed = true;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("roleCode", roleCode);

        var allowedModuleCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            allowedModuleCodes.Add(reader.GetString(0).ToUpperInvariant());
        }

        if (allowedModuleCodes.Contains(DashboardModuleCode))
        {
            allowedModuleCodes.Add(AuditModuleCode);
        }

        var modules = new List<PortalModuleResponse>();
        foreach (var moduleCode in ModuleDisplayOrder)
        {
            if (allowedModuleCodes.Contains(moduleCode) && ModuleCatalog.TryGetValue(moduleCode, out var metadata))
            {
                modules.Add(new PortalModuleResponse(
                    moduleCode.ToLowerInvariant(),
                    metadata.Label,
                    metadata.Description,
                    true,
                    metadata.Status));
            }
        }

        return modules;
    }

    public async Task<DashboardResponse> GetDashboardAsync(UserProfileResponse user, CancellationToken cancellationToken = default)
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var role = user.Role.ToUpperInvariant();
        var widgets = new List<DashboardWidgetResponse>();

        var activeUsers = await CountScalarAsync("select count(*) from app_users where is_active = true;", cancellationToken);
        var importsWithErrors = await CountScalarAsync("select count(*) from import_batches where status = 'CON_ERRORES' or incomplete_records > 0 or duplicate_records > 0 or invalid_records > 0;", cancellationToken);
        var generatedCertificates = await CountScalarAsync("select count(*) from labor_certificates where status in ('GENERADA', 'APROBADA');", cancellationToken);
        var criticalTraining = await CountScalarAsync("select count(*) from employee_training_records where status = 'ACTIVO' and expires_at <= current_date + interval '15 days';", cancellationToken);
        var expiredTraining = await CountScalarAsync("select count(*) from employee_training_records where status = 'ACTIVO' and expires_at < current_date;", cancellationToken);
        var currentAssignments = await CountScalarAsync("select count(*) from employee_position_assignments where status = 'VIGENTE';", cancellationToken);
        var unreadNotifications = await CountScalarAsync(
            @"select count(*)
              from notification_items
              where status = 'UNREAD'
                and ((target_type = 'USER' and target_key = @username)
                     or (target_type = 'ROLE' and target_key = @role));",
            cancellationToken,
            command =>
            {
                command.Parameters.AddWithValue("username", user.Username);
                command.Parameters.AddWithValue("role", role);
            });

        widgets.Add(new DashboardWidgetResponse(
            "notifications-unread",
            "Notificaciones sin leer",
            "SYSTEM",
            unreadNotifications.ToString(CultureInfo.InvariantCulture),
            "Bandeja personal y de rol",
            unreadNotifications > 0 ? "WARNING" : "SUCCESS",
            null));

        if (role is "ADMIN")
        {
            widgets.Add(new DashboardWidgetResponse(
                "platform-users-active",
                "Usuarios activos",
                "ADMIN",
                activeUsers.ToString(CultureInfo.InvariantCulture),
                "Salud de acceso al piloto",
                "INFO",
                null));
            widgets.Add(new DashboardWidgetResponse(
                "platform-imports-errors",
                "Cargas con errores",
                "ADMIN",
                importsWithErrors.ToString(CultureInfo.InvariantCulture),
                "Calidad de datos iniciales",
                importsWithErrors > 0 ? "WARNING" : "SUCCESS",
                "/portal/imports"));
        }

        if (role is "TH" or "ADMIN")
        {
            widgets.Add(new DashboardWidgetResponse(
                "certificates-generated",
                "Certificaciones generadas",
                role == "TH" ? "TH" : "ADMIN",
                generatedCertificates.ToString(CultureInfo.InvariantCulture),
                "Actividad documental del piloto",
                "INFO",
                "/portal/certificates"));
            widgets.Add(new DashboardWidgetResponse(
                "training-critical",
                "Cursos criticos o vencidos",
                role == "TH" ? "TH" : "ADMIN",
                criticalTraining.ToString(CultureInfo.InvariantCulture),
                "Requisitos con accion prioritaria",
                criticalTraining > 0 ? "CRITICAL" : "SUCCESS",
                "/portal/courses"));
            widgets.Add(new DashboardWidgetResponse(
                "imports-data-quality",
                "Cargas con hallazgos",
                role == "TH" ? "TH" : "ADMIN",
                importsWithErrors.ToString(CultureInfo.InvariantCulture),
                "Incompletos, duplicados o erroneos",
                importsWithErrors > 0 ? "WARNING" : "SUCCESS",
                "/portal/imports"));
        }

        if (role is "GERENCIA")
        {
            widgets.Add(new DashboardWidgetResponse(
                "executive-pilot-value",
                "Capacidades del piloto",
                "EXECUTIVE",
                "I1-I6",
                "Base lista para cierre ejecutivo",
                "SUCCESS",
                null));
            widgets.Add(new DashboardWidgetResponse(
                "certificates-generated",
                "Certificaciones generadas",
                "EXECUTIVE",
                generatedCertificates.ToString(CultureInfo.InvariantCulture),
                "Quick win TH trazable",
                "INFO",
                "/portal/certificates"));
        }

        if (role is "OPERACIONES")
        {
            widgets.Add(new DashboardWidgetResponse(
                "operations-service-enablement",
                "Guardas no habilitados",
                "OPERATIONS",
                expiredTraining.ToString(CultureInfo.InvariantCulture),
                "Indicador visible sin bloqueo automatico",
                expiredTraining > 0 ? "CRITICAL" : "SUCCESS",
                "/portal/courses"));
            widgets.Add(new DashboardWidgetResponse(
                "operations-current-assignments",
                "Asignaciones vigentes",
                "OPERATIONS",
                currentAssignments.ToString(CultureInfo.InvariantCulture),
                "Puestos de servicio activos",
                "INFO",
                "/portal/positions"));
        }

        return new DashboardResponse(role, generatedAt, widgets);
    }

    public async Task<IReadOnlyList<AuditEventResponse>> GetAuditEventsAsync(
        UserProfileResponse user,
        string? module,
        string? actor,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken = default)
    {
        const string sql = @"
            with audit_events as (
                select
                    al.id,
                    al.created_at,
                    coalesce(al.actor_username, 'system') as actor_username,
                    r.code as actor_role,
                    al.event_type,
                    al.entity_type,
                    al.entity_id,
                    coalesce(al.detail, '{}'::jsonb) as detail,
                    coalesce(al.detail ->> 'summary', concat(al.event_type, ' ', al.entity_type)) as summary,
                    case
                        when al.entity_type in ('EMPLOYEE_TRAINING_RECORD', 'TRAINING_TYPE')
                            or al.event_type like 'TRAINING_%' then 'TRAINING'
                        when al.entity_type in ('LABOR_CERTIFICATE', 'CERTIFICATE_SIGNER')
                            or al.event_type like '%CERTIFICATE%' then 'CERTIFICATES'
                        when al.entity_type in ('IMPORT_BATCH', 'IMPORT_ROW')
                            or al.event_type like 'IMPORT_%' then 'IMPORTS'
                        when al.entity_type in ('POSITION_ASSIGNMENT', 'SERVICE_POSITION')
                            or al.event_type like '%POSITION%' then 'POSITIONS'
                        when al.entity_type in ('APP_USER', 'USER', 'ROLE', 'PERMISSION')
                            or al.event_type like 'USER_%' then 'SYSTEM'
                        when al.entity_type in ('NOTIFICATION', 'NOTIFICATION_ITEM')
                            or al.event_type like 'NOTIFICATION_%' then 'NOTIFICATIONS'
                        else 'SYSTEM'
                    end as module
                from audit_log al
                left join app_users u on u.username = al.actor_username
                left join user_roles ur on ur.user_id = u.id
                left join roles r on r.id = ur.role_id
                where (@actor is null or lower(al.actor_username) = lower(@actor))
                    and (@fromDate is null or al.created_at >= @fromDate)
                    and (@toDate is null or al.created_at < @toDate)
            )
            select id, created_at, actor_username, actor_role, module, event_type, entity_type, entity_id, summary, detail::text
            from audit_events
            where (@module is null or module = @module)
                and (
                    @role = 'ADMIN'
                    or (@role = 'TH' and module in ('TRAINING', 'CERTIFICATES', 'IMPORTS', 'NOTIFICATIONS'))
                    or (@role = 'OPERACIONES' and module in ('POSITIONS', 'TRAINING', 'NOTIFICATIONS'))
                    or (@role = 'GERENCIA' and module in ('TRAINING', 'CERTIFICATES', 'IMPORTS', 'POSITIONS', 'NOTIFICATIONS'))
                )
            order by created_at desc, id desc
            limit 200;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("module", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(module) ? DBNull.Value : module.Trim().ToUpperInvariant();
        command.Parameters.Add("actor", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(actor) ? DBNull.Value : actor.Trim();
        command.Parameters.Add("fromDate", NpgsqlDbType.TimestampTz).Value = from.HasValue ? from.Value.UtcDateTime : DBNull.Value;
        command.Parameters.Add("toDate", NpgsqlDbType.TimestampTz).Value = to.HasValue ? to.Value.UtcDateTime : DBNull.Value;
        command.Parameters.Add("role", NpgsqlDbType.Text).Value = user.Role.ToUpperInvariant();

        var events = new List<AuditEventResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var detail = JsonSerializer.Deserialize<Dictionary<string, object?>>(reader.GetString(9))
                ?? new Dictionary<string, object?>();

            events.Add(new AuditEventResponse(
                reader.GetInt64(0),
                new DateTimeOffset(reader.GetFieldValue<DateTime>(1)),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                detail));
        }

        return events;
    }

    private async Task<long> CountScalarAsync(string sql, CancellationToken cancellationToken, Action<NpgsqlCommand>? configure = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        configure?.Invoke(command);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<NotificationResponse>> GetNotificationsAsync(string username, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                id,
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                created_at,
                read_at,
                archived_at,
                managed_at,
                managed_by
            from notification_items
            where lower(target_key) = lower(@username)
               or upper(target_key) = 'ADMIN'
            order by created_at desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", username);

        var items = new List<NotificationResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadNotification(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<NotificationResponse>> GetNotificationsAsync(
        string username,
        string roleCode,
        string? status,
        string? severity,
        string? sourceModule,
        CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                id,
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                created_at,
                read_at,
                archived_at,
                managed_at,
                managed_by
            from notification_items
            where (
                    (target_type = 'USER' and lower(target_key) = lower(@username))
                 or (target_type = 'ROLE' and upper(target_key) = upper(@roleCode))
            )
              and (@status is null or status = @status)
              and (@severity is null or severity = @severity)
              and (@sourceModule is null or source_module = @sourceModule)
            order by created_at desc, id desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("roleCode", roleCode);
        AddNullableTextParameter(command, "status", status);
        AddNullableTextParameter(command, "severity", severity);
        AddNullableTextParameter(command, "sourceModule", sourceModule);

        var items = new List<NotificationResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadNotification(reader));
        }

        return items;
    }

    public async Task<int> GetUnreadNotificationCountAsync(string username, string roleCode, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select count(*)::int
            from notification_items
            where status = 'UNREAD'
              and (
                    (target_type = 'USER' and lower(target_key) = lower(@username))
                 or (target_type = 'ROLE' and upper(target_key) = upper(@roleCode))
              );";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("roleCode", roleCode);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    public async Task<IReadOnlyList<NotificationResponse>> ExportNotificationsAsync(
        string username,
        string roleCode,
        string? status,
        string? severity,
        string? sourceModule,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var notifications = await GetVisibleNotificationsAsync(connection, transaction, username, roleCode, status, severity, sourceModule, cancellationToken);
        foreach (var notification in notifications)
        {
            var detail = JsonSerializer.Serialize(new
            {
                action = "export_notification_summary",
                status,
                severity,
                sourceModule
            });
            await InsertNotificationEventAsync(connection, transaction, notification.Id, username, "EXPORTED", detail, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return notifications;
    }

    public async Task<NotificationEmailSummaryResponse> AttemptNotificationEmailSummaryAsync(
        string username,
        string roleCode,
        string? status,
        string? severity,
        string? sourceModule,
        string? recipient,
        bool smtpAvailable,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var notifications = await GetVisibleNotificationsAsync(connection, transaction, username, roleCode, status, severity, sourceModule, cancellationToken);
        var finalEventType = smtpAvailable ? "EMAIL_SENT" : "EMAIL_FAILED";
        foreach (var notification in notifications)
        {
            var detail = JsonSerializer.Serialize(new
            {
                action = "email_notification_summary",
                recipient = string.IsNullOrWhiteSpace(recipient) ? "talento.humano" : recipient.Trim(),
                status,
                severity,
                sourceModule,
                smtpAvailable
            });
            await InsertNotificationEventAsync(connection, transaction, notification.Id, username, "EMAIL_ATTEMPTED", detail, cancellationToken);
            await InsertNotificationEventAsync(connection, transaction, notification.Id, username, finalEventType, detail, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new NotificationEmailSummaryResponse(
            EmailAttempted: true,
            SmtpAvailable: smtpAvailable,
            FallbackAvailable: true,
            MatchedNotifications: notifications.Count,
            Status: smtpAvailable ? "SENT" : "FALLBACK_AVAILABLE",
            Message: smtpAvailable
                ? "Resumen de notificaciones enviado."
                : "SMTP no disponible; use la exportacion fallback.");
    }

    public Task<NotificationResponse?> MarkNotificationAsReadAsync(long notificationId, string username, string roleCode, CancellationToken cancellationToken = default)
    {
        const string updateSql = @"
            update notification_items
            set status = 'READ',
                read_at = coalesce(read_at, NOW())
            where id = @notificationId
              and (
                    (target_type = 'USER' and lower(target_key) = lower(@username))
                 or (target_type = 'ROLE' and upper(target_key) = upper(@roleCode))
              )
            returning
                id,
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                created_at,
                read_at,
                archived_at,
                managed_at,
                managed_by;";

        return UpdateNotificationWithEventAsync(
            updateSql,
            notificationId,
            username,
            roleCode,
            "READ",
            @"{""action"":""read""}",
            cancellationToken);
    }

    public Task<NotificationResponse?> ArchiveNotificationAsync(long notificationId, string username, string roleCode, CancellationToken cancellationToken = default)
    {
        const string updateSql = @"
            update notification_items
            set status = 'ARCHIVED',
                archived_at = coalesce(archived_at, NOW()),
                managed_at = coalesce(managed_at, NOW()),
                managed_by = @username
            where id = @notificationId
              and (
                    (target_type = 'USER' and lower(target_key) = lower(@username))
                 or (target_type = 'ROLE' and upper(target_key) = upper(@roleCode))
              )
            returning
                id,
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                created_at,
                read_at,
                archived_at,
                managed_at,
                managed_by;";

        return UpdateNotificationWithEventAsync(
            updateSql,
            notificationId,
            username,
            roleCode,
            "ARCHIVED",
            @"{""action"":""archive""}",
            cancellationToken);
    }

    public async Task<TrainingAlertGenerationResponse> GenerateTrainingExpiryAlertsAsync(string actorUsername, CancellationToken cancellationToken = default)
    {
        const string candidatesSql = @"
            select
                etr.id as record_id,
                e.id as employee_id,
                e.full_name,
                e.identification_number,
                trt.name as requirement_type_name,
                trt.category,
                etr.expires_at
            from employee_training_records etr
            join employees e on e.id = etr.employee_id
            join training_requirement_types trt on trt.id = etr.requirement_type_id
            where etr.status = 'ACTIVO'
              and e.employment_status = 'ACTIVO'
              and trt.status = 'ACTIVO'
            order by etr.expires_at, etr.id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var candidatesCommand = new NpgsqlCommand(candidatesSql, connection, transaction);

        var candidates = new List<TrainingAlertCandidate>();
        await using (var reader = await candidatesCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var expiresAt = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("expires_at")));
                var compliance = TrainingComplianceStatusCalculator.Calculate(expiresAt, DateOnly.FromDateTime(DateTime.Today));
                candidates.Add(new TrainingAlertCandidate(
                    reader.GetInt64(reader.GetOrdinal("record_id")),
                    reader.GetInt64(reader.GetOrdinal("employee_id")),
                    reader.GetString(reader.GetOrdinal("full_name")),
                    reader.GetString(reader.GetOrdinal("identification_number")),
                    reader.GetString(reader.GetOrdinal("requirement_type_name")),
                    reader.GetString(reader.GetOrdinal("category")),
                    expiresAt,
                    compliance.Status,
                    compliance.DaysUntilExpiry));
            }
        }

        var generatedCount = 0;
        var activeAlertsCount = 0;
        var skippedCurrentCount = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.ComplianceStatus == "AL_DIA")
            {
                skippedCurrentCount++;
                continue;
            }

            var severity = GetTrainingAlertSeverity(candidate.ComplianceStatus);
            var dedupeKey = $"TRAINING_EXPIRY:{candidate.RecordId}:{candidate.ComplianceStatus}:ROLE:TH";
            var title = $"Vencimiento de {candidate.Category.ToLowerInvariant()} - {candidate.ComplianceStatus}";
            var body = BuildTrainingAlertBody(candidate);
            var actionUrl = $"/portal/courses?employeeId={candidate.EmployeeId}";

            var notificationId = await FindActiveNotificationByDedupeKeyAsync(connection, transaction, dedupeKey, cancellationToken);
            if (notificationId.HasValue)
            {
                await UpdateGeneratedTrainingNotificationAsync(
                    connection,
                    transaction,
                    notificationId.Value,
                    title,
                    body,
                    severity,
                    actionUrl,
                    cancellationToken);
                activeAlertsCount++;
                continue;
            }

            notificationId = await InsertGeneratedTrainingNotificationAsync(
                connection,
                transaction,
                dedupeKey,
                title,
                body,
                severity,
                candidate.RecordId,
                actionUrl,
                cancellationToken);

            var detail = JsonSerializer.Serialize(new
            {
                action = "generate_training_expiry_alert",
                recordId = candidate.RecordId,
                status = candidate.ComplianceStatus,
                severity,
                daysUntilExpiry = candidate.DaysUntilExpiry
            });
            await InsertNotificationEventAsync(connection, transaction, notificationId.Value, actorUsername, "CREATED", detail, cancellationToken);
            generatedCount++;
            activeAlertsCount++;
        }

        await transaction.CommitAsync(cancellationToken);
        return new TrainingAlertGenerationResponse(generatedCount, activeAlertsCount, skippedCurrentCount);
    }

    public async Task<TrainingAlertGenerationResponse> GenerateImportErrorAlertsAsync(string actorUsername, CancellationToken cancellationToken = default)
    {
        const string candidatesSql = @"
            select
                id,
                file_name,
                total_records,
                incomplete_records,
                duplicate_records,
                invalid_records
            from import_batches
            where status = 'CON_ERRORES'
            order by created_at desc, id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var candidatesCommand = new NpgsqlCommand(candidatesSql, connection, transaction);

        var candidates = new List<ImportAlertCandidate>();
        await using (var reader = await candidatesCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new ImportAlertCandidate(
                    reader.GetInt64(reader.GetOrdinal("id")),
                    reader.GetString(reader.GetOrdinal("file_name")),
                    reader.GetInt32(reader.GetOrdinal("total_records")),
                    reader.GetInt32(reader.GetOrdinal("incomplete_records")),
                    reader.GetInt32(reader.GetOrdinal("duplicate_records")),
                    reader.GetInt32(reader.GetOrdinal("invalid_records"))));
            }
        }

        var generatedCount = 0;
        var activeAlertsCount = 0;
        foreach (var candidate in candidates)
        {
            var dedupeKey = $"IMPORT_ALERT:{candidate.BatchId}:ROLE:TH";
            var title = $"Importacion con errores - {candidate.FileName}";
            var body = $"Lote {candidate.FileName} contiene errores INCOMPLETO: {candidate.IncompleteRecords}, DUPLICADO: {candidate.DuplicateRecords}, ERRONEO: {candidate.InvalidRecords}. Total registros: {candidate.TotalRecords}.";
            var actionUrl = $"/portal/imports/{candidate.BatchId}/errors";

            var notificationId = await FindActiveNotificationByDedupeKeyAsync(connection, transaction, dedupeKey, cancellationToken);
            if (notificationId.HasValue)
            {
                await UpdateGeneratedTrainingNotificationAsync(
                    connection,
                    transaction,
                    notificationId.Value,
                    title,
                    body,
                    "CRITICAL",
                    actionUrl,
                    cancellationToken);
                activeAlertsCount++;
                continue;
            }

            notificationId = await InsertGeneratedNotificationAsync(
                connection,
                transaction,
                "ROLE",
                "TH",
                dedupeKey,
                title,
                body,
                "CRITICAL",
                "IMPORTS",
                "IMPORT_BATCH",
                candidate.BatchId.ToString(),
                actionUrl,
                cancellationToken);

            var detail = JsonSerializer.Serialize(new
            {
                action = "generate_import_error_alert",
                batchId = candidate.BatchId,
                incompleteRecords = candidate.IncompleteRecords,
                duplicateRecords = candidate.DuplicateRecords,
                invalidRecords = candidate.InvalidRecords
            });
            await InsertNotificationEventAsync(connection, transaction, notificationId.Value, actorUsername, "CREATED", detail, cancellationToken);
            generatedCount++;
            activeAlertsCount++;
        }

        await transaction.CommitAsync(cancellationToken);
        return new TrainingAlertGenerationResponse(generatedCount, activeAlertsCount, 0);
    }

    public async Task<TrainingAlertGenerationResponse> GenerateCertificateAlertsAsync(string actorUsername, CancellationToken cancellationToken = default)
    {
        const string candidatesSql = @"
            select
                id,
                certificate_number,
                status,
                certificate_type,
                purpose
            from labor_certificates
            where status in ('GENERADA', 'APROBADA', 'ANULADA')
            order by updated_at desc, id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var candidatesCommand = new NpgsqlCommand(candidatesSql, connection, transaction);

        var candidates = new List<CertificateAlertCandidate>();
        await using (var reader = await candidatesCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new CertificateAlertCandidate(
                    reader.GetInt64(reader.GetOrdinal("id")),
                    reader.GetString(reader.GetOrdinal("certificate_number")),
                    reader.GetString(reader.GetOrdinal("status")),
                    reader.GetString(reader.GetOrdinal("certificate_type")),
                    reader.GetString(reader.GetOrdinal("purpose"))));
            }
        }

        var generatedCount = 0;
        var activeAlertsCount = 0;
        foreach (var candidate in candidates)
        {
            var dedupeKey = $"CERTIFICATE_ALERT:{candidate.CertificateId}:{candidate.Status}:ROLE:TH";
            var title = $"Certificado laboral {candidate.Status.ToLowerInvariant()} - {candidate.CertificateNumber}";
            var body = $"Certificado {candidate.CertificateNumber} para {candidate.Purpose} esta en estado {candidate.Status}. Tipo: {candidate.CertificateType}.";
            var actionUrl = $"/portal/certificates/{candidate.CertificateId}";

            var notificationId = await FindActiveNotificationByDedupeKeyAsync(connection, transaction, dedupeKey, cancellationToken);
            if (notificationId.HasValue)
            {
                await UpdateGeneratedTrainingNotificationAsync(
                    connection,
                    transaction,
                    notificationId.Value,
                    title,
                    body,
                    "INFO",
                    actionUrl,
                    cancellationToken);
                activeAlertsCount++;
                continue;
            }

            notificationId = await InsertGeneratedNotificationAsync(
                connection,
                transaction,
                "ROLE",
                "TH",
                dedupeKey,
                title,
                body,
                "INFO",
                "CERTIFICATES",
                "LABOR_CERTIFICATE",
                candidate.CertificateId.ToString(),
                actionUrl,
                cancellationToken);

            var detail = JsonSerializer.Serialize(new
            {
                action = "generate_certificate_alert",
                certificateId = candidate.CertificateId,
                status = candidate.Status
            });
            await InsertNotificationEventAsync(connection, transaction, notificationId.Value, actorUsername, "CREATED", detail, cancellationToken);
            generatedCount++;
            activeAlertsCount++;
        }

        await transaction.CommitAsync(cancellationToken);
        return new TrainingAlertGenerationResponse(generatedCount, activeAlertsCount, 0);
    }

    public async Task<(IReadOnlyList<EmployeeSummaryResponse> Items, int TotalCount)> GetEmployeesAsync(string? search, string? status, string? jobTitle, string? completeness, bool includeSalary, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        const string countSql = @"
            select count(*)
            from employees e
            where (@search is null
                or e.identification_number ilike '%' || @search || '%'
                or e.full_name ilike '%' || @search || '%')
              and (@status is null or upper(e.employment_status) = upper(@status))
              and (@jobTitle is null or e.job_title ilike '%' || @jobTitle || '%')
              and (@completeness is null
                or (upper(@completeness) = 'INCOMPLETO' and e.record_status = 'INCOMPLETO')
                or (upper(@completeness) = 'COMPLETO' and e.record_status <> 'INCOMPLETO'));";

        const string sql = @"
            select
                e.id,
                e.identification_type,
                e.identification_number,
                e.full_name,
                e.employment_status,
                e.job_title,
                e.record_status,
                e.current_service_position_text,
                salary.base_salary_amount
            from employees e
            left join lateral (
                select esh.base_salary_amount
                from employee_salary_history esh
                where esh.employee_id = e.id
                order by esh.effective_from desc
                limit 1
            ) salary on true
            where (@search is null
                or e.identification_number ilike '%' || @search || '%'
                or e.full_name ilike '%' || @search || '%')
              and (@status is null or upper(e.employment_status) = upper(@status))
              and (@jobTitle is null or e.job_title ilike '%' || @jobTitle || '%')
              and (@completeness is null
                or (upper(@completeness) = 'INCOMPLETO' and e.record_status = 'INCOMPLETO')
                or (upper(@completeness) = 'COMPLETO' and e.record_status <> 'INCOMPLETO'))
            order by e.full_name
            limit @pageSize offset @offset;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var countCommand = new NpgsqlCommand(countSql, connection);
        countCommand.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        countCommand.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        countCommand.Parameters.Add("jobTitle", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(jobTitle) ? DBNull.Value : jobTitle.Trim();
        countCommand.Parameters.Add("completeness", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(completeness) ? DBNull.Value : completeness.Trim().ToUpperInvariant();
        var totalCount = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        command.Parameters.Add("jobTitle", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(jobTitle) ? DBNull.Value : jobTitle.Trim();
        command.Parameters.Add("completeness", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(completeness) ? DBNull.Value : completeness.Trim().ToUpperInvariant();
        command.Parameters.Add("pageSize", NpgsqlDbType.Integer).Value = pageSize;
        command.Parameters.Add("offset", NpgsqlDbType.Integer).Value = (page - 1) * pageSize;

        var employees = new List<EmployeeSummaryResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            employees.Add(new EmployeeSummaryResponse(
                reader.GetInt64(reader.GetOrdinal("id")),
                reader.GetString(reader.GetOrdinal("identification_type")),
                reader.GetString(reader.GetOrdinal("identification_number")),
                reader.GetString(reader.GetOrdinal("full_name")),
                reader.GetString(reader.GetOrdinal("employment_status")),
                reader.GetString(reader.GetOrdinal("job_title")),
                reader.GetString(reader.GetOrdinal("record_status")),
                !includeSalary || reader.IsDBNull(reader.GetOrdinal("base_salary_amount"))
                    ? null
                    : reader.GetDecimal(reader.GetOrdinal("base_salary_amount")),
                reader.IsDBNull(reader.GetOrdinal("current_service_position_text"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("current_service_position_text"))));
        }

        return (employees, totalCount);
    }

    public async Task<(IReadOnlyList<ServicePositionResponse> Items, int TotalCount)> GetServicePositionsAsync(string? search, string? status, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        const string countSql = @"
            select count(*)
            from service_positions sp
            where (@search is null
                or sp.name ilike '%' || @search || '%'
                or sp.code ilike '%' || @search || '%'
                or sp.client_text ilike '%' || @search || '%')
              and (@status is null or sp.status = @status);";

        const string sql = @"
            select
                sp.id,
                sp.code,
                sp.name,
                sp.client_text,
                sp.location_text,
                sp.status,
                sp.notes,
                sp.created_at,
                sp.updated_at,
                count(epa.id) filter (where epa.status = 'VIGENTE')::int as active_assignments_count
            from service_positions sp
            left join employee_position_assignments epa on epa.position_id = sp.id
            where (@search is null
                or sp.name ilike '%' || @search || '%'
                or sp.code ilike '%' || @search || '%'
                or sp.client_text ilike '%' || @search || '%')
              and (@status is null or sp.status = @status)
            group by sp.id
            order by sp.name
            limit @pageSize offset @offset;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var countCommand = new NpgsqlCommand(countSql, connection);
        countCommand.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        countCommand.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        var totalCount = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        command.Parameters.Add("pageSize", NpgsqlDbType.Integer).Value = pageSize;
        command.Parameters.Add("offset", NpgsqlDbType.Integer).Value = (page - 1) * pageSize;

        var positions = new List<ServicePositionResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            positions.Add(ReadServicePosition(reader));
        }

        return (positions, totalCount);
    }

    public async Task<ServicePositionResponse?> GetServicePositionByIdAsync(long positionId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                sp.id,
                sp.code,
                sp.name,
                sp.client_text,
                sp.location_text,
                sp.status,
                sp.notes,
                sp.created_at,
                sp.updated_at,
                count(epa.id) filter (where epa.status = 'VIGENTE')::int as active_assignments_count
            from service_positions sp
            left join employee_position_assignments epa on epa.position_id = sp.id
            where sp.id = @positionId
            group by sp.id
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("positionId", positionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadServicePosition(reader) : null;
    }

    public async Task<IReadOnlyList<CertificateSignerResponse>> GetCertificateSignersAsync(string? status, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, full_name, job_title, signature_path, valid_from, valid_to, status, notes, created_at, updated_at
            from certificate_signers
            where (@status is null or status = @status)
            order by status, valid_from desc, full_name;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();

        var signers = new List<CertificateSignerResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            signers.Add(ReadCertificateSigner(reader));
        }

        return signers;
    }

    public async Task<CertificateSignerResponse?> GetCertificateSignerByIdAsync(long signerId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, full_name, job_title, signature_path, valid_from, valid_to, status, notes, created_at, updated_at
            from certificate_signers
            where id = @signerId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("signerId", signerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCertificateSigner(reader) : null;
    }

    public async Task<IReadOnlyList<TrainingRequirementTypeResponse>> GetTrainingRequirementTypesAsync(string? search, string? status, string? category, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, code, name, category, validity_days, is_service_required, status, notes, created_at, updated_at
            from training_requirement_types
            where (@search is null
                or name ilike '%' || @search || '%'
                or code ilike '%' || @search || '%')
              and (@status is null or status = @status)
              and (@category is null or category = @category)
            order by status, category, name;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        command.Parameters.Add("category", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(category) ? DBNull.Value : category.Trim().ToUpperInvariant();

        var types = new List<TrainingRequirementTypeResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            types.Add(ReadTrainingRequirementType(reader));
        }

        return types;
    }

    public async Task<TrainingRequirementTypeResponse?> GetTrainingRequirementTypeByIdAsync(long typeId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, code, name, category, validity_days, is_service_required, status, notes, created_at, updated_at
            from training_requirement_types
            where id = @typeId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("typeId", typeId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTrainingRequirementType(reader) : null;
    }

    public async Task<TrainingRequirementTypeResponse> CreateTrainingRequirementTypeAsync(UpsertTrainingRequirementTypeRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string insertSql = @"
            insert into training_requirement_types (code, name, category, validity_days, is_service_required, notes)
            values (@code, @name, @category, @validityDays, @isServiceRequired, @notes)
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(insertSql, connection, transaction);
        AddTrainingRequirementTypeParameters(command, request);
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible crear el tipo de curso/acreditacion."));
        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "TRAINING_TYPE_CREATED", "TRAINING_TYPE", id.ToString(), "jsonb_build_object('code', @code, 'name', @name, 'category', @category, 'validityDays', @validityDays, 'isServiceRequired', @isServiceRequired)", AddTrainingRequirementTypeAuditParameters(request), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetTrainingRequirementTypeByIdAsync(id, cancellationToken))!;
    }

    public async Task<TrainingRequirementTypeResponse?> UpdateTrainingRequirementTypeAsync(long typeId, UpsertTrainingRequirementTypeRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string updateSql = @"
            update training_requirement_types
            set code = @code,
                name = @name,
                category = @category,
                validity_days = @validityDays,
                is_service_required = @isServiceRequired,
                notes = @notes,
                updated_at = now()
            where id = @typeId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(updateSql, connection, transaction);
        command.Parameters.AddWithValue("typeId", typeId);
        AddTrainingRequirementTypeParameters(command, request);
        var updatedId = await command.ExecuteScalarAsync(cancellationToken);
        if (updatedId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "TRAINING_TYPE_UPDATED", "TRAINING_TYPE", typeId.ToString(), "jsonb_build_object('code', @code, 'name', @name, 'category', @category, 'validityDays', @validityDays, 'isServiceRequired', @isServiceRequired)", AddTrainingRequirementTypeAuditParameters(request), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetTrainingRequirementTypeByIdAsync(typeId, cancellationToken);
    }

    public async Task<TrainingRequirementTypeResponse?> InactivateTrainingRequirementTypeAsync(long typeId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            update training_requirement_types
            set status = 'INACTIVO',
                updated_at = now()
            where id = @typeId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("typeId", typeId);
        var updatedId = await command.ExecuteScalarAsync(cancellationToken);
        if (updatedId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "TRAINING_TYPE_INACTIVATED", "TRAINING_TYPE", typeId.ToString(), "'{}'::jsonb", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetTrainingRequirementTypeByIdAsync(typeId, cancellationToken);
    }

    public async Task<(string Code, TrainingRecordResponse? Record)> CreateEmployeeTrainingRecordAsync(long employeeId, CreateTrainingRecordRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string employeeExistsSql = "select exists (select 1 from employees where id = @employeeId);";
        const string typeSql = @"
            select id, name, category, validity_days, status
            from training_requirement_types
            where id = @typeId
            limit 1;";
        const string insertSql = @"
            insert into employee_training_records (
                employee_id,
                requirement_type_id,
                completed_at,
                expires_at,
                support_path,
                notes,
                created_by
            )
            values (
                @employeeId,
                @typeId,
                @completedAt,
                @expiresAt,
                @supportPath,
                @notes,
                @createdBy
            )
            returning id;";

        var completedAt = DateOnly.Parse(request.CompletedAt);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var employeeCommand = new NpgsqlCommand(employeeExistsSql, connection, transaction))
        {
            employeeCommand.Parameters.AddWithValue("employeeId", employeeId);
            var employeeExists = (bool)(await employeeCommand.ExecuteScalarAsync(cancellationToken) ?? false);
            if (!employeeExists)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ("EMPLOYEE_NOT_FOUND", null);
            }
        }

        string typeName;
        string typeCategory;
        int? validityDays;
        string typeStatus;
        await using (var typeCommand = new NpgsqlCommand(typeSql, connection, transaction))
        {
            typeCommand.Parameters.AddWithValue("typeId", request.RequirementTypeId);
            await using var reader = await typeCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return ("TYPE_NOT_FOUND", null);
            }

            typeName = reader.GetString(reader.GetOrdinal("name"));
            typeCategory = reader.GetString(reader.GetOrdinal("category"));
            validityDays = reader.IsDBNull(reader.GetOrdinal("validity_days")) ? null : reader.GetInt32(reader.GetOrdinal("validity_days"));
            typeStatus = reader.GetString(reader.GetOrdinal("status"));
        }

        if (typeStatus != "ACTIVO")
        {
            await transaction.RollbackAsync(cancellationToken);
            return ("INACTIVE_TYPE", null);
        }

        DateOnly expiresAt;
        if (validityDays.HasValue)
        {
            expiresAt = completedAt.AddDays(validityDays.Value);
        }
        else if (string.IsNullOrWhiteSpace(request.ExpiresAt) || !DateOnly.TryParse(request.ExpiresAt, out expiresAt))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ("MISSING_EXPIRY", null);
        }

        if (expiresAt < completedAt)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ("INVALID_DATE", null);
        }

        await using var insertCommand = new NpgsqlCommand(insertSql, connection, transaction);
        insertCommand.Parameters.AddWithValue("employeeId", employeeId);
        insertCommand.Parameters.AddWithValue("typeId", request.RequirementTypeId);
        insertCommand.Parameters.AddWithValue("completedAt", completedAt.ToDateTime(TimeOnly.MinValue));
        insertCommand.Parameters.AddWithValue("expiresAt", expiresAt.ToDateTime(TimeOnly.MinValue));
        insertCommand.Parameters.Add("supportPath", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.SupportPath) ? DBNull.Value : request.SupportPath.Trim();
        insertCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
        insertCommand.Parameters.AddWithValue("createdBy", actorUsername);
        var recordId = (long)(await insertCommand.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible crear la renovacion."));

        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "TRAINING_RECORD_CREATED",
            "EMPLOYEE_TRAINING_RECORD",
            recordId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('employeeId', @employeeId, 'requirementTypeId', @typeId, 'completedAt', @completedAtText, 'expiresAt', @expiresAtText, 'typeName', @typeName, 'typeCategory', @typeCategory, 'notes', @notes)",
            command =>
            {
                command.Parameters.AddWithValue("employeeId", employeeId);
                command.Parameters.AddWithValue("typeId", request.RequirementTypeId);
                command.Parameters.AddWithValue("completedAtText", completedAt.ToString("yyyy-MM-dd"));
                command.Parameters.AddWithValue("expiresAtText", expiresAt.ToString("yyyy-MM-dd"));
                command.Parameters.AddWithValue("typeName", typeName);
                command.Parameters.AddWithValue("typeCategory", typeCategory);
                command.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
            },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return ("CREATED", await GetEmployeeTrainingRecordByIdAsync(recordId, cancellationToken));
    }

    public async Task<TrainingRecordResponse?> InactivateEmployeeTrainingRecordAsync(long recordId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            update employee_training_records
            set status = 'INACTIVO',
                updated_at = now()
            where id = @recordId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("recordId", recordId);
        var updatedId = await command.ExecuteScalarAsync(cancellationToken);
        if (updatedId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "TRAINING_RECORD_INACTIVATED", "EMPLOYEE_TRAINING_RECORD", recordId.ToString(System.Globalization.CultureInfo.InvariantCulture), "'{}'::jsonb", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetEmployeeTrainingRecordByIdAsync(recordId, cancellationToken);
    }

    public async Task<TrainingRecordResponse?> GetEmployeeTrainingRecordByIdAsync(long recordId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                etr.id,
                etr.employee_id,
                etr.requirement_type_id,
                trt.name as requirement_type_name,
                trt.category as requirement_category,
                etr.completed_at,
                etr.expires_at,
                etr.support_path,
                etr.notes,
                etr.status,
                etr.created_by,
                etr.created_at,
                etr.updated_at
            from employee_training_records etr
            join training_requirement_types trt on trt.id = etr.requirement_type_id
            where etr.id = @recordId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("recordId", recordId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTrainingRecord(reader) : null;
    }

    public async Task<TrainingServiceEnablementResponse?> GetTrainingServiceEnablementAsync(long employeeId, CancellationToken cancellationToken = default)
    {
        const string employeeExistsSql = "select exists (select 1 from employees where id = @employeeId);";
        const string requiredRecordsSql = @"
            select etr.expires_at
            from employee_training_records etr
            join training_requirement_types trt on trt.id = etr.requirement_type_id
            where etr.employee_id = @employeeId
              and etr.status = 'ACTIVO'
              and trt.status = 'ACTIVO'
              and trt.is_service_required = true;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var employeeCommand = new NpgsqlCommand(employeeExistsSql, connection))
        {
            employeeCommand.Parameters.AddWithValue("employeeId", employeeId);
            var employeeExists = (bool)(await employeeCommand.ExecuteScalarAsync(cancellationToken) ?? false);
            if (!employeeExists)
            {
                return null;
            }
        }

        var blockingExpiredRequirementsCount = 0;
        await using (var recordsCommand = new NpgsqlCommand(requiredRecordsSql, connection))
        {
            recordsCommand.Parameters.AddWithValue("employeeId", employeeId);
            await using var reader = await recordsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var expiresAt = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("expires_at")));
                var compliance = TrainingComplianceStatusCalculator.Calculate(expiresAt, DateOnly.FromDateTime(DateTime.Today));
                if (compliance.Status == "VENCIDO")
                {
                    blockingExpiredRequirementsCount++;
                }
            }
        }

        return new TrainingServiceEnablementResponse(
            employeeId,
            blockingExpiredRequirementsCount > 0 ? "NO_HABILITADO" : "HABILITADO",
            blockingExpiredRequirementsCount,
            DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<TrainingComplianceSummaryResponse>> GetTrainingComplianceSummariesAsync(string? search, long? typeId, string? complianceStatus, string? enablementStatus, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                e.id as employee_id,
                e.identification_number,
                e.full_name,
                e.employment_status,
                e.job_title,
                current_position.position_name as current_position_name,
                etr.expires_at,
                trt.is_service_required
            from employees e
            join employee_training_records etr on etr.employee_id = e.id
            join training_requirement_types trt on trt.id = etr.requirement_type_id
            left join lateral (
                select sp.name as position_name
                from employee_position_assignments epa
                join service_positions sp on sp.id = epa.position_id
                where epa.employee_id = e.id
                  and epa.status = 'VIGENTE'
                order by epa.start_date desc, epa.id desc
                limit 1
            ) current_position on true
            where etr.status = 'ACTIVO'
              and trt.status = 'ACTIVO'
              and (@search is null
                or e.identification_number ilike '%' || @search || '%'
                or e.full_name ilike '%' || @search || '%')
              and (@typeId is null or trt.id = @typeId)
            order by e.full_name, e.id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("search", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        command.Parameters.Add("typeId", NpgsqlDbType.Bigint).Value = typeId.HasValue ? typeId.Value : DBNull.Value;

        var summaries = new Dictionary<long, TrainingComplianceSummaryAccumulator>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var employeeId = reader.GetInt64(reader.GetOrdinal("employee_id"));
            if (!summaries.TryGetValue(employeeId, out var summary))
            {
                summary = new TrainingComplianceSummaryAccumulator(
                    employeeId,
                    reader.GetString(reader.GetOrdinal("identification_number")),
                    reader.GetString(reader.GetOrdinal("full_name")),
                    reader.GetString(reader.GetOrdinal("employment_status")),
                    reader.GetString(reader.GetOrdinal("job_title")),
                    reader.IsDBNull(reader.GetOrdinal("current_position_name")) ? null : reader.GetString(reader.GetOrdinal("current_position_name")));
                summaries.Add(employeeId, summary);
            }

            var expiresAt = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("expires_at")));
            var compliance = TrainingComplianceStatusCalculator.Calculate(expiresAt, DateOnly.FromDateTime(DateTime.Today));
            summary.ActiveRequirementsCount++;
            if (GetComplianceSeverity(compliance.Status) > GetComplianceSeverity(summary.WorstComplianceStatus))
            {
                summary.WorstComplianceStatus = compliance.Status;
            }

            if (reader.GetBoolean(reader.GetOrdinal("is_service_required")) && compliance.Status == "VENCIDO")
            {
                summary.BlockingExpiredRequirementsCount++;
            }
        }

        var normalizedComplianceStatus = string.IsNullOrWhiteSpace(complianceStatus) ? null : complianceStatus.Trim().ToUpperInvariant();
        var normalizedEnablementStatus = string.IsNullOrWhiteSpace(enablementStatus) ? null : enablementStatus.Trim().ToUpperInvariant();
        var calculatedAt = DateTimeOffset.UtcNow;

        return summaries.Values
            .Select(summary => summary.ToResponse(calculatedAt))
            .Where(summary => normalizedComplianceStatus is null || summary.WorstComplianceStatus == normalizedComplianceStatus)
            .Where(summary => normalizedEnablementStatus is null || summary.ServiceEnablementStatus == normalizedEnablementStatus)
            .OrderBy(summary => summary.FullName)
            .ToList();
    }

    public async Task<TrainingComplianceDetailResponse?> GetTrainingComplianceDetailAsync(long employeeId, CancellationToken cancellationToken = default)
    {
        const string employeeSql = @"
            select
                e.id,
                e.identification_type,
                e.identification_number,
                e.full_name,
                e.employment_status,
                e.job_title,
                current_position.position_id,
                current_position.position_name,
                current_position.position_code,
                current_position.client_text,
                current_position.start_date
            from employees e
            left join lateral (
                select epa.position_id, sp.name as position_name, sp.code as position_code, sp.client_text, epa.start_date
                from employee_position_assignments epa
                join service_positions sp on sp.id = epa.position_id
                where epa.employee_id = e.id
                  and epa.status = 'VIGENTE'
                order by epa.start_date desc, epa.id desc
                limit 1
            ) current_position on true
            where e.id = @employeeId
            limit 1;";
        const string recordsSql = @"
            select
                etr.id,
                etr.employee_id,
                etr.requirement_type_id,
                trt.name as requirement_type_name,
                trt.category as requirement_category,
                etr.completed_at,
                etr.expires_at,
                etr.support_path,
                etr.notes,
                etr.status,
                etr.created_by,
                etr.created_at,
                etr.updated_at
            from employee_training_records etr
            join training_requirement_types trt on trt.id = etr.requirement_type_id
            where etr.employee_id = @employeeId
            order by
                case when etr.status = 'ACTIVO' then 0 else 1 end,
                etr.expires_at desc,
                etr.id desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        TrainingComplianceEmployeeResponse employee;
        TrainingCurrentPositionResponse? currentPosition = null;
        await using (var employeeCommand = new NpgsqlCommand(employeeSql, connection))
        {
            employeeCommand.Parameters.AddWithValue("employeeId", employeeId);
            await using var employeeReader = await employeeCommand.ExecuteReaderAsync(cancellationToken);
            if (!await employeeReader.ReadAsync(cancellationToken))
            {
                return null;
            }

            employee = new TrainingComplianceEmployeeResponse(
                employeeReader.GetInt64(employeeReader.GetOrdinal("id")),
                employeeReader.GetString(employeeReader.GetOrdinal("identification_type")),
                employeeReader.GetString(employeeReader.GetOrdinal("identification_number")),
                employeeReader.GetString(employeeReader.GetOrdinal("full_name")),
                employeeReader.GetString(employeeReader.GetOrdinal("employment_status")),
                employeeReader.GetString(employeeReader.GetOrdinal("job_title")));

            if (!employeeReader.IsDBNull(employeeReader.GetOrdinal("position_id")))
            {
                currentPosition = new TrainingCurrentPositionResponse(
                    employeeReader.GetInt64(employeeReader.GetOrdinal("position_id")),
                    employeeReader.GetString(employeeReader.GetOrdinal("position_name")),
                    employeeReader.IsDBNull(employeeReader.GetOrdinal("position_code")) ? null : employeeReader.GetString(employeeReader.GetOrdinal("position_code")),
                    employeeReader.IsDBNull(employeeReader.GetOrdinal("client_text")) ? null : employeeReader.GetString(employeeReader.GetOrdinal("client_text")),
                    employeeReader.GetDateTime(employeeReader.GetOrdinal("start_date")).ToString("yyyy-MM-dd"));
            }
        }

        var history = new List<TrainingRecordResponse>();
        await using (var recordsCommand = new NpgsqlCommand(recordsSql, connection))
        {
            recordsCommand.Parameters.AddWithValue("employeeId", employeeId);
            await using var recordsReader = await recordsCommand.ExecuteReaderAsync(cancellationToken);
            while (await recordsReader.ReadAsync(cancellationToken))
            {
                history.Add(ReadTrainingRecord(recordsReader));
            }
        }

        var enablement = await GetTrainingServiceEnablementAsync(employeeId, cancellationToken)
            ?? new TrainingServiceEnablementResponse(employeeId, "HABILITADO", 0, DateTimeOffset.UtcNow);
        return new TrainingComplianceDetailResponse(
            employee,
            currentPosition,
            enablement,
            history.Where(record => record.Status == "ACTIVO").ToList(),
            history);
    }

    public async Task<CertificateSignerResponse> CreateCertificateSignerAsync(UpsertCertificateSignerRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string insertSql = @"
            insert into certificate_signers (full_name, job_title, signature_path, valid_from, valid_to, notes)
            values (@fullName, @jobTitle, @signaturePath, @validFrom, @validTo, @notes)
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(insertSql, connection, transaction);
        AddCertificateSignerParameters(command, request);
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible crear el firmante."));
        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "CERTIFICATE_SIGNER_CREATED", "CERTIFICATE_SIGNER", id.ToString(), "jsonb_build_object('fullName', @fullName, 'jobTitle', @jobTitle)", AddCertificateSignerAuditParameters(request), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetCertificateSignerByIdAsync(id, cancellationToken))!;
    }

    public async Task<CertificateSignerResponse?> UpdateCertificateSignerAsync(long signerId, UpsertCertificateSignerRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string updateSql = @"
            update certificate_signers
            set full_name = @fullName,
                job_title = @jobTitle,
                signature_path = @signaturePath,
                valid_from = @validFrom,
                valid_to = @validTo,
                notes = @notes,
                updated_at = now()
            where id = @signerId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(updateSql, connection, transaction);
        command.Parameters.AddWithValue("signerId", signerId);
        AddCertificateSignerParameters(command, request);
        var updatedId = await command.ExecuteScalarAsync(cancellationToken);
        if (updatedId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "CERTIFICATE_SIGNER_UPDATED", "CERTIFICATE_SIGNER", signerId.ToString(), "jsonb_build_object('fullName', @fullName, 'jobTitle', @jobTitle)", AddCertificateSignerAuditParameters(request), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetCertificateSignerByIdAsync(signerId, cancellationToken);
    }

    public async Task<CertificateSignerResponse?> InactivateCertificateSignerAsync(long signerId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            update certificate_signers
            set status = 'INACTIVO',
                updated_at = now()
            where id = @signerId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("signerId", signerId);
        var updatedId = await command.ExecuteScalarAsync(cancellationToken);
        if (updatedId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, "CERTIFICATE_SIGNER_INACTIVATED", "CERTIFICATE_SIGNER", signerId.ToString(), "'{}'::jsonb", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetCertificateSignerByIdAsync(signerId, cancellationToken);
    }

    public async Task<CertificatePreviewResponse?> BuildCertificatePreviewAsync(CertificatePreviewRequest request, CancellationToken cancellationToken = default)
    {
        var issueDate = DateOnly.Parse(request.IssueDate).ToDateTime(TimeOnly.MinValue);
        const string employeeSql = @"
            select
                e.id,
                e.identification_type,
                e.identification_number,
                e.full_name,
                e.employment_status,
                e.job_title,
                e.hire_date,
                e.termination_date,
                e.termination_reason,
                e.contract_type,
                salary.base_salary_amount
            from employees e
            left join lateral (
                select esh.base_salary_amount
                from employee_salary_history esh
                where esh.employee_id = e.id
                  and esh.effective_from <= @issueDate
                  and (esh.effective_to is null or esh.effective_to >= @issueDate)
                order by esh.effective_from desc
                limit 1
            ) salary on true
            where e.id = @employeeId
            limit 1;";
        const string signerSql = @"
            select id, full_name, job_title, signature_path, valid_from, valid_to, status, notes, created_at, updated_at
            from certificate_signers
            where status = 'ACTIVO'
              and valid_from <= @issueDate
              and (valid_to is null or valid_to >= @issueDate)
            order by valid_from desc, id desc
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var employeeCommand = new NpgsqlCommand(employeeSql, connection);
        employeeCommand.Parameters.AddWithValue("employeeId", request.EmployeeId);
        employeeCommand.Parameters.AddWithValue("issueDate", issueDate);

        long employeeId;
        string identificationType;
        string identificationNumber;
        string fullName;
        string employmentStatus;
        string jobTitle;
        string hireDate;
        string? terminationDate;
        string? terminationReason;
        string? contractType;
        decimal? baseSalary;

        await using (var reader = await employeeCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            employeeId = reader.GetInt64(reader.GetOrdinal("id"));
            identificationType = reader.GetString(reader.GetOrdinal("identification_type"));
            identificationNumber = reader.GetString(reader.GetOrdinal("identification_number"));
            fullName = reader.GetString(reader.GetOrdinal("full_name"));
            employmentStatus = reader.GetString(reader.GetOrdinal("employment_status"));
            jobTitle = reader.GetString(reader.GetOrdinal("job_title"));
            hireDate = reader.GetDateTime(reader.GetOrdinal("hire_date")).ToString("yyyy-MM-dd");
            terminationDate = reader.IsDBNull(reader.GetOrdinal("termination_date")) ? null : reader.GetDateTime(reader.GetOrdinal("termination_date")).ToString("yyyy-MM-dd");
            terminationReason = reader.IsDBNull(reader.GetOrdinal("termination_reason")) ? null : reader.GetString(reader.GetOrdinal("termination_reason"));
            contractType = reader.IsDBNull(reader.GetOrdinal("contract_type")) ? null : reader.GetString(reader.GetOrdinal("contract_type"));
            baseSalary = reader.IsDBNull(reader.GetOrdinal("base_salary_amount")) ? null : reader.GetDecimal(reader.GetOrdinal("base_salary_amount"));
        }

        if (employmentStatus is not ("ACTIVO" or "RETIRADO"))
        {
            return BuildCertificatePreviewError("EMPLOYEE_NOT_ACTIVE");
        }

        if (employmentStatus == "ACTIVO" && !baseSalary.HasValue)
        {
            return BuildCertificatePreviewError("MISSING_BASE_SALARY");
        }

        if (employmentStatus == "RETIRADO" && string.IsNullOrWhiteSpace(terminationDate))
        {
            return BuildCertificatePreviewError("MISSING_TERMINATION_DATE");
        }

        if (employmentStatus == "RETIRADO" && string.IsNullOrWhiteSpace(terminationReason))
        {
            return BuildCertificatePreviewError("MISSING_TERMINATION_REASON");
        }

        CertificateSignerResponse? signer;
        await using (var signerCommand = new NpgsqlCommand(signerSql, connection))
        {
            signerCommand.Parameters.AddWithValue("issueDate", issueDate);
            await using var reader = await signerCommand.ExecuteReaderAsync(cancellationToken);
            signer = await reader.ReadAsync(cancellationToken) ? ReadCertificateSigner(reader) : null;
        }

        if (signer is null)
        {
            return BuildCertificatePreviewError("MISSING_ACTIVE_SIGNER");
        }

        var purpose = request.Purpose.Trim().ToUpperInvariant();
        var variables = request.Variables
            .Select(variable => new CertificateVariableResponse(
                variable.ConceptCode.Trim().ToUpperInvariant(),
                variable.ConceptLabel.Trim(),
                variable.Amount,
                string.IsNullOrWhiteSpace(variable.Notes) ? null : variable.Notes.Trim()))
            .ToList();
        var certificateType = employmentStatus == "RETIRADO" ? "RETIRADO" : "ACTIVO";
        var previewLines = certificateType == "RETIRADO"
            ? new List<string>
            {
                $"Certificacion laboral retirada para {fullName}",
                $"{identificationType} {identificationNumber}",
                $"Ingreso: {hireDate}",
                $"Retiro: {terminationDate}",
                $"Cargo desempenado: {jobTitle}",
                $"Motivo de retiro: {terminationReason}",
                $"Destino/proposito: {purpose}",
                $"Firmante: {signer.FullName} - {signer.JobTitle}"
            }
            : new List<string>
            {
                $"Certificacion laboral para {fullName}",
                $"{identificationType} {identificationNumber}",
                $"Ingreso: {hireDate}",
                $"Cargo: {jobTitle}",
                $"Salario base: {baseSalary!.Value:0.00}",
                $"Destino/proposito: {purpose}",
                $"Firmante: {signer.FullName} - {signer.JobTitle}"
            };

        if (certificateType == "RETIRADO" && purpose == "CESANTIAS")
        {
            previewLines.Add("Incluye referencia para tramite de cesantias.");
        }

        if (certificateType == "RETIRADO" && purpose == "INTERESADO")
        {
            previewLines.Add("Expedida a solicitud del interesado.");
        }

        if (certificateType == "ACTIVO" && variables.Count > 0)
        {
            previewLines.Add("Variables manuales:");
            previewLines.AddRange(variables.Select(variable => $"{variable.ConceptLabel}: {variable.Amount:0.00}"));
        }

        var addressedTo = string.IsNullOrWhiteSpace(request.AddressedTo) ? null : request.AddressedTo.Trim();

        var snapshot = new Dictionary<string, object?>
        {
            ["employeeId"] = employeeId,
            ["employeeFullName"] = fullName,
            ["identificationType"] = identificationType,
            ["identificationNumber"] = identificationNumber,
            ["employmentStatus"] = employmentStatus,
            ["jobTitle"] = jobTitle,
            ["hireDate"] = hireDate,
            ["terminationDate"] = terminationDate,
            ["terminationReason"] = terminationReason,
            ["contractType"] = contractType,
            ["baseSalary"] = baseSalary,
            ["purpose"] = purpose,
            ["issueDate"] = request.IssueDate,
            ["signerId"] = signer.Id,
            ["signerFullName"] = signer.FullName,
            ["signerJobTitle"] = signer.JobTitle,
            ["addressedTo"] = addressedTo,
            ["variables"] = certificateType == "ACTIVO" ? variables : Array.Empty<CertificateVariableResponse>()
        };

        return new CertificatePreviewResponse(
            employeeId,
            certificateType,
            purpose,
            request.IssueDate,
            fullName,
            identificationType,
            identificationNumber,
            hireDate,
            terminationDate,
            terminationReason,
            jobTitle,
            contractType,
            certificateType == "ACTIVO" ? baseSalary : null,
            signer.Id,
            signer.FullName,
            signer.JobTitle,
            certificateType == "ACTIVO" ? variables : Array.Empty<CertificateVariableResponse>(),
            string.Join("\n", previewLines),
            snapshot,
            addressedTo,
            signer.SignaturePath);
    }

    public async Task<LaborCertificateResponse> PersistGeneratedCertificateAsync(CertificatePreviewResponse preview, long actorUserId, string actorUsername, string actorFullName, CancellationToken cancellationToken = default)
    {
        const string nextIdSql = "select nextval(pg_get_serial_sequence('labor_certificates', 'id'));";
        const string insertCertificateSql = @"
            insert into labor_certificates (
                id, certificate_number, employee_id, signer_id, certificate_type, purpose, status,
                snapshot_payload, preview_content, pdf_path, template_version, created_by,
                approved_by, approved_at, generated_at
            )
            values (
                @id, @certificateNumber, @employeeId, @signerId, @certificateType, @purpose, 'GENERADA',
                @snapshotPayload::jsonb, @previewContent, @pdfPath, @templateVersion, @createdBy,
                @approvedBy, now(), now()
            )
            returning created_at, approved_at, generated_at;";
        const string insertVariableSql = @"
            insert into labor_certificate_variables (certificate_id, concept_code, concept_label, amount, notes)
            values (@certificateId, @conceptCode, @conceptLabel, @amount, @notes);";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long id;
        await using (var nextIdCommand = new NpgsqlCommand(nextIdSql, connection, transaction))
        {
            id = (long)(await nextIdCommand.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("No fue posible generar consecutivo de certificado."));
        }

        var templateVersion = "I4-MVP-2";
        var certificateNumber = $"SG-I4-{DateTime.UtcNow:yyyyMMdd}-{id:000000}";
        var snapshot = new Dictionary<string, object?>(preview.Snapshot, StringComparer.OrdinalIgnoreCase)
        {
            ["certificateNumber"] = certificateNumber,
            ["templateVersion"] = templateVersion,
            ["approvedBy"] = actorUsername,
            ["generatedBy"] = actorUsername,
            ["preparedByFullName"] = actorFullName
        };

        var documentData = new CertificateDocumentData(
            certificateNumber,
            preview.CertificateType,
            preview.Purpose,
            DateOnly.Parse(preview.IssueDate),
            preview.EmployeeFullName,
            preview.IdentificationType,
            preview.IdentificationNumber,
            DateOnly.Parse(preview.HireDate),
            preview.TerminationDate is null ? null : DateOnly.Parse(preview.TerminationDate),
            preview.TerminationReason,
            preview.JobTitle,
            preview.ContractType,
            preview.BaseSalary,
            preview.AddressedTo,
            preview.Variables,
            preview.SignerFullName,
            preview.SignerJobTitle,
            preview.SignerSignaturePath,
            actorFullName);

        var pdfFileName = $"{certificateNumber}.pdf";
        var pdfPath = GetCertificatePdfPath(pdfFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(pdfPath)!);
        await File.WriteAllBytesAsync(pdfPath, CertificateDocumentBuilder.Build(documentData), cancellationToken);

        DateTimeOffset createdAt;
        DateTimeOffset approvedAt;
        DateTimeOffset generatedAt;
        try
        {
            await using (var insertCommand = new NpgsqlCommand(insertCertificateSql, connection, transaction))
            {
                insertCommand.Parameters.AddWithValue("id", id);
                insertCommand.Parameters.AddWithValue("certificateNumber", certificateNumber);
                insertCommand.Parameters.AddWithValue("employeeId", preview.EmployeeId);
                insertCommand.Parameters.AddWithValue("signerId", preview.SignerId);
                insertCommand.Parameters.AddWithValue("certificateType", preview.CertificateType);
                insertCommand.Parameters.AddWithValue("purpose", preview.Purpose);
                insertCommand.Parameters.Add("snapshotPayload", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(snapshot);
                insertCommand.Parameters.AddWithValue("previewContent", preview.PreviewContent);
                // Solo el nombre: el directorio sale de SG_CERTIFICATES_PDF_DIR, asi la fila sobrevive a cambiar de servidor o de SO.
                insertCommand.Parameters.AddWithValue("pdfPath", pdfFileName);
                insertCommand.Parameters.AddWithValue("templateVersion", templateVersion);
                insertCommand.Parameters.AddWithValue("createdBy", actorUsername);
                insertCommand.Parameters.AddWithValue("approvedBy", actorUsername);

                await using var reader = await insertCommand.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidOperationException("No fue posible crear el certificado laboral.");
                }

                createdAt = new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at")));
                approvedAt = new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("approved_at")));
                generatedAt = new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("generated_at")));
            }

            foreach (var variable in preview.Variables)
            {
                await using var variableCommand = new NpgsqlCommand(insertVariableSql, connection, transaction);
                variableCommand.Parameters.AddWithValue("certificateId", id);
                variableCommand.Parameters.AddWithValue("conceptCode", variable.ConceptCode);
                variableCommand.Parameters.AddWithValue("conceptLabel", variable.ConceptLabel);
                variableCommand.Parameters.AddWithValue("amount", variable.Amount);
                variableCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(variable.Notes) ? DBNull.Value : variable.Notes;
                await variableCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertAuditLogAsync(
                connection,
                transaction,
                actorUserId,
                actorUsername,
                "LABOR_CERTIFICATE_GENERATED",
                "LABOR_CERTIFICATE",
                id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "jsonb_build_object('certificateNumber', @certificateNumber, 'employeeId', @employeeId, 'certificateType', @certificateType)",
                command =>
                {
                    command.Parameters.AddWithValue("certificateNumber", certificateNumber);
                    command.Parameters.AddWithValue("employeeId", preview.EmployeeId);
                    command.Parameters.AddWithValue("certificateType", preview.CertificateType);
                },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (File.Exists(pdfPath))
            {
                File.Delete(pdfPath);
            }

            throw;
        }

        return new LaborCertificateResponse(
            id,
            certificateNumber,
            preview.EmployeeId,
            preview.SignerId,
            preview.CertificateType,
            preview.Purpose,
            "GENERADA",
            preview.IssueDate,
            preview.EmployeeFullName,
            preview.SignerFullName,
            preview.PreviewContent,
            pdfFileName,
            templateVersion,
            actorUsername,
            actorUsername,
            createdAt,
            approvedAt,
            generatedAt,
            snapshot);
    }

    public async Task<IReadOnlyList<LaborCertificateResponse>> GetCertificatesAsync(long? employeeId, string? type, string? status, string? from, string? to, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, certificate_number, employee_id, signer_id, certificate_type, purpose, status,
                   snapshot_payload::text as snapshot_payload, preview_content, pdf_path, template_version,
                   created_by, approved_by, created_at, approved_at, generated_at
            from labor_certificates
            where (@employeeId::bigint is null or employee_id = @employeeId)
              and (@type::text is null or certificate_type = @type)
              and (@status::text is null or status = @status)
              and (@from::date is null or created_at::date >= @from)
              and (@to::date is null or created_at::date <= @to)
            order by created_at desc, id desc
            limit 200;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add("employeeId", NpgsqlDbType.Bigint).Value = employeeId.HasValue ? employeeId.Value : DBNull.Value;
        command.Parameters.Add("type", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(type) ? DBNull.Value : type;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status;
        command.Parameters.Add("from", NpgsqlDbType.Date).Value = string.IsNullOrWhiteSpace(from) ? DBNull.Value : DateOnly.Parse(from).ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("to", NpgsqlDbType.Date).Value = string.IsNullOrWhiteSpace(to) ? DBNull.Value : DateOnly.Parse(to).ToDateTime(TimeOnly.MinValue);

        var certificates = new List<LaborCertificateResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            certificates.Add(ReadLaborCertificate(reader, reader.GetInt64(reader.GetOrdinal("id")), reader.GetString(reader.GetOrdinal("status"))));
        }

        return certificates;
    }

    public async Task<LaborCertificateResponse?> GetCertificateByIdAsync(long certificateId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select id, certificate_number, employee_id, signer_id, certificate_type, purpose, status,
                   snapshot_payload::text as snapshot_payload, preview_content, pdf_path, template_version,
                   created_by, approved_by, created_at, approved_at, generated_at
            from labor_certificates
            where id = @certificateId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("certificateId", certificateId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadLaborCertificate(reader, reader.GetInt64(reader.GetOrdinal("id")), reader.GetString(reader.GetOrdinal("status")))
            : null;
    }

    public async Task<(string FileName, string FilePath)?> GetCertificateDownloadAsync(long certificateId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select certificate_number, pdf_path
            from labor_certificates
            where id = @certificateId
              and status in ('GENERADA', 'ANULADA')
              and pdf_path is not null
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("certificateId", certificateId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var certificateNumber = reader.GetString(reader.GetOrdinal("certificate_number"));
        var pdfPath = reader.GetString(reader.GetOrdinal("pdf_path"));
        return ($"{certificateNumber}.pdf", ResolveCertificatePdfPath(pdfPath));
    }

    public async Task<LaborCertificateResponse?> AnnulCertificateAsync(long certificateId, string reason, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = @"
            select certificate_number, employee_id, signer_id, certificate_type, purpose, status,
                   snapshot_payload::text as snapshot_payload, preview_content, pdf_path, template_version,
                   created_by, approved_by, created_at, approved_at, generated_at
            from labor_certificates
            where id = @certificateId
              and status = 'GENERADA'
            for update;";
        const string updateSql = @"
            update labor_certificates
            set status = 'ANULADA',
                annulment_reason = @reason,
                annulled_by = @actorUsername,
                annulled_at = now(),
                updated_at = now()
            where id = @certificateId;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        LaborCertificateResponse? certificate;
        await using (var selectCommand = new NpgsqlCommand(selectSql, connection, transaction))
        {
            selectCommand.Parameters.AddWithValue("certificateId", certificateId);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            certificate = ReadLaborCertificate(reader, certificateId, "ANULADA");
        }

        await using (var updateCommand = new NpgsqlCommand(updateSql, connection, transaction))
        {
            updateCommand.Parameters.AddWithValue("certificateId", certificateId);
            updateCommand.Parameters.AddWithValue("reason", reason.Trim());
            updateCommand.Parameters.AddWithValue("actorUsername", actorUsername);
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "LABOR_CERTIFICATE_ANNULLED",
            "LABOR_CERTIFICATE",
            certificateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('previousStatus', 'GENERADA', 'status', 'ANULADA', 'reason', @reason, 'certificateNumber', @certificateNumber)",
            command =>
            {
                command.Parameters.AddWithValue("reason", reason.Trim());
                command.Parameters.AddWithValue("certificateNumber", certificate.CertificateNumber);
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return certificate;
    }

    public async Task<IReadOnlyList<LaborCertificateHistoryResponse>> GetCertificateHistoryAsync(long certificateId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select event_type, actor_username, created_at, detail::text as detail
            from audit_log
            where entity_type = 'LABOR_CERTIFICATE'
              and entity_id = @certificateId
            order by created_at;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("certificateId", certificateId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var history = new List<LaborCertificateHistoryResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(new LaborCertificateHistoryResponse(
                reader.GetString(reader.GetOrdinal("event_type")),
                reader.GetString(reader.GetOrdinal("actor_username")),
                new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
                JsonSerializer.Deserialize<Dictionary<string, object?>>(reader.GetString(reader.GetOrdinal("detail"))) ?? new Dictionary<string, object?>()));
        }

        return history;
    }

    public async Task<ServicePositionResponse> CreateServicePositionAsync(UpsertServicePositionRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string insertSql = @"
            insert into service_positions (code, name, client_text, location_text, notes)
            values (@code, @name, @clientText, @locationText, @notes)
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var insertCommand = new NpgsqlCommand(insertSql, connection, transaction);
        AddServicePositionParameters(insertCommand, request);
        var id = (long)(await insertCommand.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible crear el puesto de servicio."));
        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "SERVICE_POSITION_CREATED",
            "SERVICE_POSITION",
            id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('code', @code, 'name', @name, 'status', 'ACTIVO', 'client_text', @clientText, 'location_text', @locationText)",
            command => AddServicePositionAuditParameters(command, request),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetServicePositionByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("No fue posible leer el puesto de servicio creado.");
    }

    public async Task<ServicePositionResponse?> UpdateServicePositionAsync(long positionId, UpsertServicePositionRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = @"
            select code, name, client_text, location_text, status, notes
            from service_positions
            where id = @positionId
            for update;";
        const string sql = @"
            update service_positions
            set code = @code,
                name = @name,
                client_text = @clientText,
                location_text = @locationText,
                notes = @notes,
                updated_at = now()
            where id = @positionId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        string? previousCode;
        string previousName;
        string? previousClientText;
        string? previousLocationText;
        string previousStatus;
        string? previousNotes;
        await using (var selectCommand = new NpgsqlCommand(selectSql, connection, transaction))
        {
            selectCommand.Parameters.AddWithValue("positionId", positionId);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            previousCode = reader.IsDBNull(reader.GetOrdinal("code")) ? null : reader.GetString(reader.GetOrdinal("code"));
            previousName = reader.GetString(reader.GetOrdinal("name"));
            previousClientText = reader.IsDBNull(reader.GetOrdinal("client_text")) ? null : reader.GetString(reader.GetOrdinal("client_text"));
            previousLocationText = reader.IsDBNull(reader.GetOrdinal("location_text")) ? null : reader.GetString(reader.GetOrdinal("location_text"));
            previousStatus = reader.GetString(reader.GetOrdinal("status"));
            previousNotes = reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes"));
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("positionId", positionId);
        AddServicePositionParameters(command, request);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "SERVICE_POSITION_UPDATED",
            "SERVICE_POSITION",
            positionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('previous_code', @previousCode, 'previous_name', @previousName, 'previous_client_text', @previousClientText, 'previous_location_text', @previousLocationText, 'previous_status', @previousStatus, 'previous_notes', @previousNotes, 'code', @code, 'name', @name, 'client_text', @clientText, 'location_text', @locationText, 'status', @status, 'notes', @notes)",
            auditCommand =>
            {
                auditCommand.Parameters.Add("previousCode", NpgsqlDbType.Text).Value = previousCode is null ? DBNull.Value : previousCode;
                auditCommand.Parameters.AddWithValue("previousName", previousName);
                auditCommand.Parameters.Add("previousClientText", NpgsqlDbType.Text).Value = previousClientText is null ? DBNull.Value : previousClientText;
                auditCommand.Parameters.Add("previousLocationText", NpgsqlDbType.Text).Value = previousLocationText is null ? DBNull.Value : previousLocationText;
                auditCommand.Parameters.AddWithValue("previousStatus", previousStatus);
                auditCommand.Parameters.Add("previousNotes", NpgsqlDbType.Text).Value = previousNotes is null ? DBNull.Value : previousNotes;
                AddServicePositionAuditParameters(auditCommand, request);
                auditCommand.Parameters.AddWithValue("status", previousStatus);
            },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetServicePositionByIdAsync((long)result, cancellationToken);
    }

    public async Task<ServicePositionResponse?> InactivateServicePositionAsync(long positionId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = @"
            select status
            from service_positions
            where id = @positionId
            for update;";
        const string sql = @"
            update service_positions
            set status = 'INACTIVO',
                updated_at = now()
            where id = @positionId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        string previousStatus;
        await using (var selectCommand = new NpgsqlCommand(selectSql, connection, transaction))
        {
            selectCommand.Parameters.AddWithValue("positionId", positionId);
            var currentStatus = await selectCommand.ExecuteScalarAsync(cancellationToken) as string;
            if (currentStatus is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            previousStatus = currentStatus;
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("positionId", positionId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "SERVICE_POSITION_INACTIVATED",
            "SERVICE_POSITION",
            positionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('previous_status', @previousStatus, 'status', 'INACTIVO')",
            auditCommand => auditCommand.Parameters.AddWithValue("previousStatus", previousStatus),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetServicePositionByIdAsync((long)result, cancellationToken);
    }

    public async Task<IReadOnlyList<PositionAssignmentResponse>> GetEmployeePositionAssignmentsAsync(long employeeId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                epa.id,
                epa.employee_id,
                e.full_name as employee_full_name,
                e.identification_number as employee_identification_number,
                epa.position_id,
                sp.name as position_name,
                sp.code as position_code,
                sp.client_text,
                epa.start_date,
                epa.end_date,
                epa.status,
                epa.change_reason,
                epa.notes,
                epa.created_by,
                epa.created_at,
                epa.updated_at
            from employee_position_assignments epa
            join service_positions sp on sp.id = epa.position_id
            join employees e on e.id = epa.employee_id
            where epa.employee_id = @employeeId
            order by epa.start_date desc, epa.id desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("employeeId", employeeId);

        var assignments = new List<PositionAssignmentResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            assignments.Add(ReadPositionAssignment(reader));
        }

        return assignments;
    }

    public async Task<IReadOnlyList<PositionAssignmentResponse>> GetPositionAssignmentsAsync(long positionId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                epa.id,
                epa.employee_id,
                e.full_name as employee_full_name,
                e.identification_number as employee_identification_number,
                epa.position_id,
                sp.name as position_name,
                sp.code as position_code,
                sp.client_text,
                epa.start_date,
                epa.end_date,
                epa.status,
                epa.change_reason,
                epa.notes,
                epa.created_by,
                epa.created_at,
                epa.updated_at
            from employee_position_assignments epa
            join service_positions sp on sp.id = epa.position_id
            join employees e on e.id = epa.employee_id
            where epa.position_id = @positionId
            order by
                case when epa.status = 'VIGENTE' then 0 else 1 end,
                epa.start_date desc,
                epa.id desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("positionId", positionId);

        var assignments = new List<PositionAssignmentResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            assignments.Add(ReadPositionAssignment(reader));
        }

        return assignments;
    }

    public async Task<PositionAssignmentResponse?> GetPositionAssignmentByIdAsync(long assignmentId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                epa.id,
                epa.employee_id,
                e.full_name as employee_full_name,
                e.identification_number as employee_identification_number,
                epa.position_id,
                sp.name as position_name,
                sp.code as position_code,
                sp.client_text,
                epa.start_date,
                epa.end_date,
                epa.status,
                epa.change_reason,
                epa.notes,
                epa.created_by,
                epa.created_at,
                epa.updated_at
            from employee_position_assignments epa
            join service_positions sp on sp.id = epa.position_id
            join employees e on e.id = epa.employee_id
            where epa.id = @assignmentId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("assignmentId", assignmentId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPositionAssignment(reader) : null;
    }

    public async Task<string> CreatePositionAssignmentAsync(long employeeId, CreatePositionAssignmentRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string employeeExistsSql = "select exists(select 1 from employees where id = @employeeId);";
        const string positionStatusSql = "select status from service_positions where id = @positionId;";
        const string insertSql = @"
            insert into employee_position_assignments (
                employee_id, position_id, start_date, status, change_reason, notes, created_by
            )
            values (
                @employeeId, @positionId, @startDate, 'VIGENTE', @changeReason, @notes, @createdBy
            )
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var employeeCommand = new NpgsqlCommand(employeeExistsSql, connection, transaction))
        {
            employeeCommand.Parameters.AddWithValue("employeeId", employeeId);
            if ((bool)(await employeeCommand.ExecuteScalarAsync(cancellationToken) ?? false) is false)
            {
                await transaction.RollbackAsync(cancellationToken);
                return "EMPLOYEE_NOT_FOUND";
            }
        }

        await using (var positionCommand = new NpgsqlCommand(positionStatusSql, connection, transaction))
        {
            positionCommand.Parameters.AddWithValue("positionId", request.PositionId);
            var status = await positionCommand.ExecuteScalarAsync(cancellationToken) as string;
            if (status is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return "POSITION_NOT_FOUND";
            }
            if (status != "ACTIVO")
            {
                await transaction.RollbackAsync(cancellationToken);
                return "INACTIVE_POSITION";
            }
        }

        try
        {
            await using var insertCommand = new NpgsqlCommand(insertSql, connection, transaction);
            insertCommand.Parameters.AddWithValue("employeeId", employeeId);
            insertCommand.Parameters.AddWithValue("positionId", request.PositionId);
            insertCommand.Parameters.AddWithValue("startDate", DateOnly.Parse(request.StartDate).ToDateTime(TimeOnly.MinValue));
            insertCommand.Parameters.Add("changeReason", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ChangeReason) ? DBNull.Value : request.ChangeReason.Trim();
            insertCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
            insertCommand.Parameters.AddWithValue("createdBy", actorUsername);
            var assignmentId = (long)(await insertCommand.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("No fue posible crear la asignacion."));
            await InsertAuditLogAsync(
                connection,
                transaction,
                actorUserId,
                actorUsername,
                "POSITION_ASSIGNMENT_CREATED",
                "POSITION_ASSIGNMENT",
                assignmentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "jsonb_build_object('employee_id', @employeeId, 'position_id', @positionId, 'start_date', @startDateText, 'status', 'VIGENTE', 'change_reason', @changeReason, 'notes', @notes)",
                auditCommand =>
                {
                    auditCommand.Parameters.AddWithValue("employeeId", employeeId);
                    auditCommand.Parameters.AddWithValue("positionId", request.PositionId);
                    auditCommand.Parameters.AddWithValue("startDateText", request.StartDate);
                    auditCommand.Parameters.Add("changeReason", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ChangeReason) ? DBNull.Value : request.ChangeReason.Trim();
                    auditCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return assignmentId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken);
            return "ACTIVE_ASSIGNMENT_EXISTS";
        }
    }

    public async Task<string> FinalizePositionAssignmentAsync(long assignmentId, FinalizePositionAssignmentRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = @"
            select employee_id, position_id, start_date, end_date, status
            from employee_position_assignments
            where id = @assignmentId
            for update;";
        const string updateSql = @"
            update employee_position_assignments
            set end_date = @endDate,
                status = 'FINALIZADA',
                change_reason = coalesce(@changeReason, change_reason),
                notes = coalesce(@notes, notes),
                updated_at = now()
            where id = @assignmentId
            returning id;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long employeeId;
        long positionId;
        DateTime startDate;
        DateTime? previousEndDate;
        string status;
        await using (var selectCommand = new NpgsqlCommand(selectSql, connection, transaction))
        {
            selectCommand.Parameters.AddWithValue("assignmentId", assignmentId);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return "NOT_FOUND";
            }

            employeeId = reader.GetInt64(reader.GetOrdinal("employee_id"));
            positionId = reader.GetInt64(reader.GetOrdinal("position_id"));
            startDate = reader.GetDateTime(reader.GetOrdinal("start_date"));
            previousEndDate = reader.IsDBNull(reader.GetOrdinal("end_date")) ? null : reader.GetDateTime(reader.GetOrdinal("end_date"));
            status = reader.GetString(reader.GetOrdinal("status"));
        }

        if (status != "VIGENTE")
        {
            await transaction.RollbackAsync(cancellationToken);
            return "INVALID_STATE";
        }

        var endDate = DateOnly.Parse(request.EndDate).ToDateTime(TimeOnly.MinValue);
        if (endDate < startDate)
        {
            await transaction.RollbackAsync(cancellationToken);
            return "INVALID_DATE";
        }

        await using var updateCommand = new NpgsqlCommand(updateSql, connection, transaction);
        updateCommand.Parameters.AddWithValue("assignmentId", assignmentId);
        updateCommand.Parameters.AddWithValue("endDate", endDate);
        updateCommand.Parameters.Add("changeReason", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ChangeReason) ? DBNull.Value : request.ChangeReason.Trim();
        updateCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
        await updateCommand.ExecuteScalarAsync(cancellationToken);
        await InsertAuditLogAsync(
            connection,
            transaction,
            actorUserId,
            actorUsername,
            "POSITION_ASSIGNMENT_FINALIZED",
            "POSITION_ASSIGNMENT",
            assignmentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "jsonb_build_object('employee_id', @employeeId, 'position_id', @positionId, 'previous_status', @previousStatus, 'previous_end_date', @previousEndDate, 'end_date', @endDateText, 'status', 'FINALIZADA', 'change_reason', @changeReason, 'notes', @notes)",
            auditCommand =>
            {
                auditCommand.Parameters.AddWithValue("employeeId", employeeId);
                auditCommand.Parameters.AddWithValue("positionId", positionId);
                auditCommand.Parameters.AddWithValue("previousStatus", status);
                auditCommand.Parameters.Add("previousEndDate", NpgsqlDbType.Text).Value = previousEndDate is null ? DBNull.Value : previousEndDate.Value.ToString("yyyy-MM-dd");
                auditCommand.Parameters.AddWithValue("endDateText", request.EndDate);
                auditCommand.Parameters.Add("changeReason", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ChangeReason) ? DBNull.Value : request.ChangeReason.Trim();
                auditCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
            },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return "FINALIZED";
    }

    public async Task<EmployeeDetailResponse?> GetEmployeeByIdAsync(long employeeId, bool includeSalary, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                e.id,
                e.identification_type,
                e.identification_number,
                e.full_name,
                e.employment_status,
                e.job_title,
                e.hire_date,
                e.termination_date,
                e.termination_reason,
                e.contract_type,
                e.current_service_position_text,
                current_assignment.position_id as current_service_position_id,
                current_assignment.position_name as current_service_position_name,
                e.notes,
                e.record_status,
                salary.base_salary_amount,
                salary.effective_from,
                salary.effective_to,
                salary.source as salary_source
            from employees e
            left join lateral (
                select esh.base_salary_amount, esh.effective_from, esh.effective_to, esh.source
                from employee_salary_history esh
                where esh.employee_id = e.id
                order by esh.effective_from desc
                limit 1
            ) salary on true
            left join lateral (
                select epa.position_id, sp.name as position_name
                from employee_position_assignments epa
                join service_positions sp on sp.id = epa.position_id
                where epa.employee_id = e.id
                  and epa.status = 'VIGENTE'
                order by epa.start_date desc, epa.id desc
                limit 1
            ) current_assignment on true
            where e.id = @employeeId
            limit 1;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("employeeId", employeeId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var employee = new EmployeeDetailResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("identification_type")),
            reader.GetString(reader.GetOrdinal("identification_number")),
            reader.GetString(reader.GetOrdinal("full_name")),
            reader.GetString(reader.GetOrdinal("employment_status")),
            reader.GetString(reader.GetOrdinal("job_title")),
            reader.IsDBNull(reader.GetOrdinal("hire_date"))
                ? null
                : reader.GetDateTime(reader.GetOrdinal("hire_date")).ToString("yyyy-MM-dd"),
            reader.IsDBNull(reader.GetOrdinal("termination_date"))
                ? null
                : reader.GetDateTime(reader.GetOrdinal("termination_date")).ToString("yyyy-MM-dd"),
            reader.IsDBNull(reader.GetOrdinal("termination_reason"))
                ? null
                : reader.GetString(reader.GetOrdinal("termination_reason")),
            reader.IsDBNull(reader.GetOrdinal("contract_type"))
                ? null
                : reader.GetString(reader.GetOrdinal("contract_type")),
            reader.IsDBNull(reader.GetOrdinal("current_service_position_text"))
                ? null
                : reader.GetString(reader.GetOrdinal("current_service_position_text")),
            reader.IsDBNull(reader.GetOrdinal("current_service_position_id"))
                ? null
                : reader.GetInt64(reader.GetOrdinal("current_service_position_id")),
            reader.IsDBNull(reader.GetOrdinal("current_service_position_name"))
                ? null
                : reader.GetString(reader.GetOrdinal("current_service_position_name")),
            reader.IsDBNull(reader.GetOrdinal("notes"))
                ? null
                : reader.GetString(reader.GetOrdinal("notes")),
            reader.GetString(reader.GetOrdinal("record_status")),
            !includeSalary || reader.IsDBNull(reader.GetOrdinal("base_salary_amount"))
                ? null
                : reader.GetDecimal(reader.GetOrdinal("base_salary_amount")),
            !includeSalary || reader.IsDBNull(reader.GetOrdinal("effective_from"))
                ? null
                : reader.GetDateTime(reader.GetOrdinal("effective_from")).ToString("yyyy-MM-dd"),
            !includeSalary || reader.IsDBNull(reader.GetOrdinal("effective_to"))
                ? null
                : reader.GetDateTime(reader.GetOrdinal("effective_to")).ToString("yyyy-MM-dd"),
            !includeSalary || reader.IsDBNull(reader.GetOrdinal("salary_source"))
                ? "DESCONOCIDA"
                : reader.GetString(reader.GetOrdinal("salary_source")),
            Array.Empty<EmployeeChangeResponse>());

        await reader.CloseAsync();
        var changeHistory = await GetEmployeeChangeHistoryAsync(connection, employeeId, cancellationToken);
        return employee with { ChangeHistory = changeHistory };
    }

    private static async Task<IReadOnlyList<EmployeeChangeResponse>> GetEmployeeChangeHistoryAsync(NpgsqlConnection connection, long employeeId, CancellationToken cancellationToken)
    {
        const string sql = @"
            select id, actor_username, field_name, previous_value, new_value, changed_at
            from employee_change_log
            where employee_id = @employeeId
            order by changed_at desc, id desc
            limit 50;";

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("employeeId", employeeId);

        var changes = new List<EmployeeChangeResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            changes.Add(new EmployeeChangeResponse(
                reader.GetInt64(reader.GetOrdinal("id")),
                reader.GetString(reader.GetOrdinal("actor_username")),
                reader.GetString(reader.GetOrdinal("field_name")),
                reader.IsDBNull(reader.GetOrdinal("previous_value")) ? null : reader.GetString(reader.GetOrdinal("previous_value")),
                reader.IsDBNull(reader.GetOrdinal("new_value")) ? null : reader.GetString(reader.GetOrdinal("new_value")),
                new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("changed_at")))));
        }

        return changes;
    }

    public async Task<bool> UpdateEmployeeAsync(long employeeId, UpdateEmployeeRequest request, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = @"
            select full_name, employment_status, job_title, hire_date, termination_date, termination_reason, contract_type, notes
            from employees
            where id = @employeeId
            for update;";

        const string updateSql = @"
            update employees
            set full_name = @fullName,
                employment_status = @employmentStatus,
                job_title = @jobTitle,
                hire_date = @hireDate,
                termination_date = @terminationDate,
                termination_reason = @terminationReason,
                contract_type = @contractType,
                notes = @notes,
                source = 'MANUAL',
                updated_at = now()
            where id = @employeeId;";

        const string auditSql = @"
            insert into employee_change_log (employee_id, actor_username, field_name, previous_value, new_value)
            values (@employeeId, @actorUsername, @fieldName, @previousValue, @newValue);";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        string currentFullName;
        string currentEmploymentStatus;
        string currentJobTitle;
        DateOnly currentHireDate;
        DateOnly? currentTerminationDate;
        string? currentTerminationReason;
        string? currentContractType;
        string? currentNotes;
        await using (var selectCommand = new NpgsqlCommand(selectSql, connection, transaction))
        {
            selectCommand.Parameters.AddWithValue("employeeId", employeeId);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            currentFullName = reader.GetString(reader.GetOrdinal("full_name"));
            currentEmploymentStatus = reader.GetString(reader.GetOrdinal("employment_status"));
            currentJobTitle = reader.GetString(reader.GetOrdinal("job_title"));
            currentHireDate = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("hire_date")));
            currentTerminationDate = reader.IsDBNull(reader.GetOrdinal("termination_date")) ? null : DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("termination_date")));
            currentTerminationReason = reader.IsDBNull(reader.GetOrdinal("termination_reason")) ? null : reader.GetString(reader.GetOrdinal("termination_reason"));
            currentContractType = reader.IsDBNull(reader.GetOrdinal("contract_type")) ? null : reader.GetString(reader.GetOrdinal("contract_type"));
            currentNotes = reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes"));
        }

        var fullName = request.FullName.Trim();
        var jobTitle = request.JobTitle.Trim();
        var hireDate = DateOnly.Parse(request.HireDate);
        var terminationDate = string.IsNullOrWhiteSpace(request.TerminationDate) ? (DateOnly?)null : DateOnly.Parse(request.TerminationDate);
        var terminationReason = string.IsNullOrWhiteSpace(request.TerminationReason) ? null : request.TerminationReason.Trim();
        var contractType = string.IsNullOrWhiteSpace(request.ContractType) ? null : request.ContractType.Trim();
        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        if (terminationDate.HasValue && terminationDate < hireDate)
        {
            throw new ArgumentException("Termination date cannot be before hire date.");
        }

        var changes = new (string FieldName, string? PreviousValue, string? NewValue)[]
        {
            ("full_name", currentFullName, fullName),
            ("employment_status", currentEmploymentStatus, request.EmploymentStatus),
            ("job_title", currentJobTitle, jobTitle),
            ("hire_date", currentHireDate.ToString("yyyy-MM-dd"), hireDate.ToString("yyyy-MM-dd")),
            ("termination_date", currentTerminationDate?.ToString("yyyy-MM-dd"), terminationDate?.ToString("yyyy-MM-dd")),
            ("termination_reason", currentTerminationReason, terminationReason),
            ("contract_type", currentContractType, contractType),
            ("notes", currentNotes, notes)
        }.Where(change => !string.Equals(change.PreviousValue, change.NewValue, StringComparison.Ordinal)).ToArray();

        await using (var updateCommand = new NpgsqlCommand(updateSql, connection, transaction))
        {
            updateCommand.Parameters.AddWithValue("employeeId", employeeId);
            updateCommand.Parameters.AddWithValue("fullName", fullName);
            updateCommand.Parameters.AddWithValue("employmentStatus", request.EmploymentStatus);
            updateCommand.Parameters.AddWithValue("jobTitle", jobTitle);
            updateCommand.Parameters.AddWithValue("hireDate", hireDate.ToDateTime(TimeOnly.MinValue));
            updateCommand.Parameters.Add("terminationDate", NpgsqlDbType.Date).Value = terminationDate.HasValue ? terminationDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            updateCommand.Parameters.Add("terminationReason", NpgsqlDbType.Text).Value = terminationReason is null ? DBNull.Value : terminationReason;
            updateCommand.Parameters.Add("contractType", NpgsqlDbType.Text).Value = contractType is null ? DBNull.Value : contractType;
            updateCommand.Parameters.Add("notes", NpgsqlDbType.Text).Value = notes is null ? DBNull.Value : notes;
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var change in changes)
        {
            await using var auditCommand = new NpgsqlCommand(auditSql, connection, transaction);
            auditCommand.Parameters.AddWithValue("employeeId", employeeId);
            auditCommand.Parameters.AddWithValue("actorUsername", actorUsername);
            auditCommand.Parameters.AddWithValue("fieldName", change.FieldName);
            auditCommand.Parameters.Add("previousValue", NpgsqlDbType.Text).Value = change.PreviousValue is null ? DBNull.Value : change.PreviousValue;
            auditCommand.Parameters.Add("newValue", NpgsqlDbType.Text).Value = change.NewValue is null ? DBNull.Value : change.NewValue;
            await auditCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (request.CurrentBaseSalary.HasValue && DateOnly.TryParse(request.SalaryEffectiveFrom, out var salaryEffectiveFrom))
        {
            await VersionEmployeeSalaryAsync(connection, transaction, employeeId, request.CurrentBaseSalary.Value, salaryEffectiveFrom, actorUsername, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task VersionEmployeeSalaryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId, decimal newSalary, DateOnly effectiveFrom, string actorUsername, CancellationToken cancellationToken)
    {
        const string currentSql = @"
            select base_salary_amount, effective_from
            from employee_salary_history
            where employee_id = @employeeId and effective_to is null
            for update;";
        const string closeSql = "update employee_salary_history set effective_to = @effectiveTo where employee_id = @employeeId and effective_to is null;";
        const string insertSql = @"
            insert into employee_salary_history (employee_id, base_salary_amount, effective_from, source)
            values (@employeeId, @newSalary, @effectiveFrom, 'MANUAL');";
        const string auditSql = @"
            insert into employee_change_log (employee_id, actor_username, field_name, previous_value, new_value)
            values (@employeeId, @actorUsername, 'base_salary_amount', @previousValue, @newValue);";

        decimal? currentSalary = null;
        DateOnly? currentEffectiveFrom = null;
        await using (var currentCommand = new NpgsqlCommand(currentSql, connection, transaction))
        {
            currentCommand.Parameters.AddWithValue("employeeId", employeeId);
            await using var reader = await currentCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                currentSalary = reader.GetDecimal(reader.GetOrdinal("base_salary_amount"));
                currentEffectiveFrom = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("effective_from")));
            }
        }

        if (currentSalary == newSalary)
        {
            return;
        }
        if (currentEffectiveFrom.HasValue && effectiveFrom <= currentEffectiveFrom.Value)
        {
            throw new ArgumentException("New salary effective date must be after current salary start.");
        }

        if (currentEffectiveFrom.HasValue)
        {
            await using var closeCommand = new NpgsqlCommand(closeSql, connection, transaction);
            closeCommand.Parameters.AddWithValue("employeeId", employeeId);
            closeCommand.Parameters.AddWithValue("effectiveTo", effectiveFrom.AddDays(-1).ToDateTime(TimeOnly.MinValue));
            await closeCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insertCommand = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insertCommand.Parameters.AddWithValue("employeeId", employeeId);
            insertCommand.Parameters.AddWithValue("newSalary", newSalary);
            insertCommand.Parameters.AddWithValue("effectiveFrom", effectiveFrom.ToDateTime(TimeOnly.MinValue));
            await insertCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var auditCommand = new NpgsqlCommand(auditSql, connection, transaction);
        auditCommand.Parameters.AddWithValue("employeeId", employeeId);
        auditCommand.Parameters.AddWithValue("actorUsername", actorUsername);
        auditCommand.Parameters.Add("previousValue", NpgsqlDbType.Text).Value = currentSalary?.ToString() ?? (object)DBNull.Value;
        auditCommand.Parameters.AddWithValue("newValue", newSalary.ToString());
        await auditCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ImportBatchSummaryResponse>> GetImportBatchesAsync(CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                id,
                load_type,
                file_name,
                uploaded_by,
                status,
                total_records,
                valid_records,
                incomplete_records,
                duplicate_records,
                invalid_records,
                created_at,
                imported_at
            from import_batches
            order by created_at desc;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        var batches = new List<ImportBatchSummaryResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            batches.Add(new ImportBatchSummaryResponse(
                reader.GetInt64(reader.GetOrdinal("id")),
                reader.GetString(reader.GetOrdinal("load_type")),
                reader.GetString(reader.GetOrdinal("file_name")),
                reader.GetString(reader.GetOrdinal("uploaded_by")),
                reader.GetString(reader.GetOrdinal("status")),
                reader.GetInt32(reader.GetOrdinal("total_records")),
                reader.GetInt32(reader.GetOrdinal("valid_records")),
                reader.GetInt32(reader.GetOrdinal("incomplete_records")),
                reader.GetInt32(reader.GetOrdinal("duplicate_records")),
                reader.GetInt32(reader.GetOrdinal("invalid_records")),
                new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
                reader.IsDBNull(reader.GetOrdinal("imported_at"))
                    ? null
                    : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("imported_at")))));
        }

        return batches;
    }

    public async Task<IReadOnlyList<ImportBatchErrorResponse>> GetImportBatchErrorsAsync(long batchId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                id,
                row_number,
                field_name,
                error_type,
                message,
                original_value
            from import_batch_errors
            where import_batch_id = @batchId
            order by row_number, field_name;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("batchId", batchId);

        var errors = new List<ImportBatchErrorResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            errors.Add(new ImportBatchErrorResponse(
                reader.GetInt64(reader.GetOrdinal("id")),
                reader.GetInt32(reader.GetOrdinal("row_number")),
                reader.GetString(reader.GetOrdinal("field_name")),
                reader.GetString(reader.GetOrdinal("error_type")),
                reader.GetString(reader.GetOrdinal("message")),
                reader.IsDBNull(reader.GetOrdinal("original_value"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("original_value"))));
        }

        return errors;
    }

    public async Task<IReadOnlyList<ImportBatchRowResponse>> GetImportBatchRowsAsync(long batchId, string? classification, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select
                id,
                row_number,
                classification,
                identification_type,
                identification_number,
                normalized_payload::text,
                source_payload::text
            from import_batch_rows
            where import_batch_id = @batchId
              and (@classification is null or classification = @classification)
            order by row_number;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("batchId", batchId);
        command.Parameters.Add("classification", NpgsqlDbType.Text).Value = classification is null ? DBNull.Value : classification;

        var rows = new List<ImportBatchRowResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ImportBatchRowResponse(
                reader.GetInt64(reader.GetOrdinal("id")),
                reader.GetInt32(reader.GetOrdinal("row_number")),
                reader.GetString(reader.GetOrdinal("classification")),
                reader.GetString(reader.GetOrdinal("identification_type")),
                reader.IsDBNull(reader.GetOrdinal("identification_number")) ? null : reader.GetString(reader.GetOrdinal("identification_number")),
                JsonSerializer.Deserialize<Dictionary<string, string?>>(reader.GetString(reader.GetOrdinal("normalized_payload"))) ?? new Dictionary<string, string?>(),
                JsonSerializer.Deserialize<Dictionary<string, string?>>(reader.GetString(reader.GetOrdinal("source_payload"))) ?? new Dictionary<string, string?>()));
        }

        return rows;
    }

    public async Task<string> CancelImportBatchAsync(long batchId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectSql = "select status from import_batches where id = @batchId for update;";
        const string updateSql = "update import_batches set status = 'CANCELADA' where id = @batchId;";
        const string auditSql = @"
            insert into audit_log (actor_user_id, actor_username, event_type, entity_type, entity_id, result, detail)
            values (@actorUserId, @actorUsername, 'IMPORT_CANCELLED', 'IMPORT_BATCH', @entityId, 'SUCCESS', jsonb_build_object('previous_status', @previousStatus));";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var selectCommand = new NpgsqlCommand(selectSql, connection, transaction);
        selectCommand.Parameters.AddWithValue("batchId", batchId);
        var status = await selectCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (status is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return "NOT_FOUND";
        }

        if (status is not ("PREVALIDADA" or "CON_ERRORES"))
        {
            await transaction.RollbackAsync(cancellationToken);
            return "INVALID_STATE";
        }

        await using var updateCommand = new NpgsqlCommand(updateSql, connection, transaction);
        updateCommand.Parameters.AddWithValue("batchId", batchId);
        await updateCommand.ExecuteNonQueryAsync(cancellationToken);

        await using var auditCommand = new NpgsqlCommand(auditSql, connection, transaction);
        auditCommand.Parameters.AddWithValue("actorUserId", actorUserId);
        auditCommand.Parameters.AddWithValue("actorUsername", actorUsername);
        auditCommand.Parameters.AddWithValue("entityId", batchId.ToString());
        auditCommand.Parameters.AddWithValue("previousStatus", status);
        await auditCommand.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return "CANCELLED";
    }

    public async Task<string> ConfirmImportBatchAsync(long batchId, long actorUserId, string actorUsername, CancellationToken cancellationToken = default)
    {
        const string selectBatchSql = "select status from import_batches where id = @batchId for update;";
        const string selectRowsSql = @"
            select normalized_payload::text
            from import_batch_rows
            where import_batch_id = @batchId and classification = 'VALIDO'
            order by row_number;";
        const string insertEmployeeSql = @"
            insert into employees (
                identification_type, identification_number, full_name, employment_status,
                job_title, hire_date, termination_date, record_status, source
            )
            values (
                @identificationType, @identificationNumber, @fullName, @employmentStatus,
                @jobTitle, @hireDate, @terminationDate, 'ACTIVO', 'IMPORT'
            )
            returning id;";
        const string insertSalarySql = @"
            insert into employee_salary_history (employee_id, base_salary_amount, effective_from, source)
            values (@employeeId, @baseSalary, @effectiveFrom, 'IMPORT');";
        const string updateBatchSql = "update import_batches set status = 'IMPORTADA', imported_at = now() where id = @batchId;";
        const string auditSql = @"
            insert into audit_log (actor_user_id, actor_username, event_type, entity_type, entity_id, result, detail)
            values (@actorUserId, @actorUsername, 'IMPORT_CONFIRMED', 'IMPORT_BATCH', @entityId, 'SUCCESS', jsonb_build_object('imported_records', @importedRecords));";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var selectBatchCommand = new NpgsqlCommand(selectBatchSql, connection, transaction);
        selectBatchCommand.Parameters.AddWithValue("batchId", batchId);
        var status = await selectBatchCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (status is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return "NOT_FOUND";
        }
        if (status is not ("PREVALIDADA" or "CON_ERRORES"))
        {
            await transaction.RollbackAsync(cancellationToken);
            return "INVALID_STATE";
        }

        var payloads = new List<Dictionary<string, string?>>();
        await using (var rowsCommand = new NpgsqlCommand(selectRowsSql, connection, transaction))
        {
            rowsCommand.Parameters.AddWithValue("batchId", batchId);
            await using var reader = await rowsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                payloads.Add(JsonSerializer.Deserialize<Dictionary<string, string?>>(reader.GetString(0))
                    ?? throw new InvalidOperationException("La fila staging no contiene un payload normalizado valido."));
            }
        }

        foreach (var payload in payloads)
        {
            var hireDate = DateOnly.Parse(payload["hire_date"]!);
            var terminationDate = string.IsNullOrWhiteSpace(payload.GetValueOrDefault("termination_date"))
                ? (DateOnly?)null
                : DateOnly.Parse(payload["termination_date"]!);

            await using var employeeCommand = new NpgsqlCommand(insertEmployeeSql, connection, transaction);
            employeeCommand.Parameters.AddWithValue("identificationType", payload["identification_type"]!);
            employeeCommand.Parameters.AddWithValue("identificationNumber", payload["identification_number"]!);
            employeeCommand.Parameters.AddWithValue("fullName", payload["full_name"]!);
            employeeCommand.Parameters.AddWithValue("employmentStatus", payload["employment_status"]!);
            employeeCommand.Parameters.AddWithValue("jobTitle", payload["job_title"]!);
            employeeCommand.Parameters.AddWithValue("hireDate", hireDate.ToDateTime(TimeOnly.MinValue));
            employeeCommand.Parameters.Add("terminationDate", NpgsqlDbType.Date).Value = terminationDate.HasValue ? terminationDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            var employeeId = (long)(await employeeCommand.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("No fue posible crear el empleado importado."));

            await using var salaryCommand = new NpgsqlCommand(insertSalarySql, connection, transaction);
            salaryCommand.Parameters.AddWithValue("employeeId", employeeId);
            salaryCommand.Parameters.AddWithValue("baseSalary", decimal.Parse(payload["base_salary"]!, System.Globalization.CultureInfo.InvariantCulture));
            salaryCommand.Parameters.AddWithValue("effectiveFrom", hireDate.ToDateTime(TimeOnly.MinValue));
            await salaryCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var updateBatchCommand = new NpgsqlCommand(updateBatchSql, connection, transaction);
        updateBatchCommand.Parameters.AddWithValue("batchId", batchId);
        await updateBatchCommand.ExecuteNonQueryAsync(cancellationToken);

        await using var auditCommand = new NpgsqlCommand(auditSql, connection, transaction);
        auditCommand.Parameters.AddWithValue("actorUserId", actorUserId);
        auditCommand.Parameters.AddWithValue("actorUsername", actorUsername);
        auditCommand.Parameters.AddWithValue("entityId", batchId.ToString());
        auditCommand.Parameters.AddWithValue("importedRecords", payloads.Count);
        await auditCommand.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return "IMPORTED";
    }

    public async Task<IReadOnlySet<string>> GetExistingIdentificationKeysAsync(CancellationToken cancellationToken = default)
    {
        const string sql = "select identification_type, identification_number from employees;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        var identifications = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            identifications.Add(EmployeeCsvPrevalidationService.BuildIdentificationKey(reader.GetString(0), reader.GetString(1)));
        }

        return identifications;
    }

    public async Task<ImportPrevalidationResponse> SaveImportPrevalidationAsync(
        ImportPrevalidationResult result,
        string uploadedBy,
        CancellationToken cancellationToken = default)
    {
        const string insertBatchSql = @"
            insert into import_batches (
                load_type,
                file_name,
                uploaded_by,
                status,
                total_records,
                valid_records,
                incomplete_records,
                duplicate_records,
                invalid_records
            )
            values (
                'EMPLEADOS',
                @fileName,
                @uploadedBy,
                @status,
                @totalRecords,
                @validRecords,
                @incompleteRecords,
                @duplicateRecords,
                @invalidRecords
            )
            returning id;";

        const string insertErrorSql = @"
            insert into import_batch_errors (
                import_batch_id,
                row_number,
                field_name,
                error_type,
                message,
                original_value
            )
            values (
                @batchId,
                @rowNumber,
                @fieldName,
                @errorType,
                @message,
                @originalValue
            );";
        const string insertMappingSql = @"
            insert into import_column_mappings (import_batch_id, source_header, target_field, mapping_status, source_position)
            values (@batchId, @sourceHeader, @targetField, @mappingStatus, @sourcePosition);";
        const string insertRowSql = @"
            insert into import_batch_rows (
                import_batch_id, row_number, classification, identification_type,
                identification_number, normalized_payload, source_payload
            )
            values (
                @batchId, @rowNumber, @classification, @identificationType,
                @identificationNumber, @normalizedPayload::jsonb, @sourcePayload::jsonb
            )
            returning id;";

        var status = result.Errors.Count == 0 ? "PREVALIDADA" : "CON_ERRORES";
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var batchCommand = new NpgsqlCommand(insertBatchSql, connection, transaction);
        batchCommand.Parameters.AddWithValue("fileName", result.FileName);
        batchCommand.Parameters.AddWithValue("uploadedBy", uploadedBy);
        batchCommand.Parameters.AddWithValue("status", status);
        batchCommand.Parameters.AddWithValue("totalRecords", result.TotalRecords);
        batchCommand.Parameters.AddWithValue("validRecords", result.ValidRecords);
        batchCommand.Parameters.AddWithValue("incompleteRecords", result.IncompleteRecords);
        batchCommand.Parameters.AddWithValue("duplicateRecords", result.DuplicateRecords);
        batchCommand.Parameters.AddWithValue("invalidRecords", result.InvalidRecords);
        var batchId = (long)(await batchCommand.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible crear el lote de prevalidacion."));

        var rowIds = new Dictionary<int, long>();
        foreach (var row in result.Rows)
        {
            await using var rowCommand = new NpgsqlCommand(insertRowSql, connection, transaction);
            rowCommand.Parameters.AddWithValue("batchId", batchId);
            rowCommand.Parameters.AddWithValue("rowNumber", row.RowNumber);
            rowCommand.Parameters.AddWithValue("classification", row.Classification);
            rowCommand.Parameters.AddWithValue("identificationType", row.IdentificationType);
            rowCommand.Parameters.Add("identificationNumber", NpgsqlDbType.Text).Value = row.IdentificationNumber is null ? DBNull.Value : row.IdentificationNumber;
            rowCommand.Parameters.AddWithValue("normalizedPayload", JsonSerializer.Serialize(row.NormalizedPayload));
            rowCommand.Parameters.AddWithValue("sourcePayload", JsonSerializer.Serialize(row.SourcePayload));
            rowIds[row.RowNumber] = (long)(await rowCommand.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("No fue posible persistir la fila staging."));
        }

        foreach (var error in result.Errors)
        {
            await using var errorCommand = new NpgsqlCommand(insertErrorSql, connection, transaction);
            errorCommand.Parameters.AddWithValue("batchId", batchId);
            errorCommand.Parameters.AddWithValue("rowNumber", error.RowNumber);
            errorCommand.Parameters.AddWithValue("fieldName", error.FieldName);
            errorCommand.Parameters.AddWithValue("errorType", error.ErrorType);
            errorCommand.Parameters.AddWithValue("message", error.Message);
            errorCommand.Parameters.AddWithValue("originalValue", error.OriginalValue is null ? DBNull.Value : error.OriginalValue);
            errorCommand.CommandText = errorCommand.CommandText.Replace(
                "original_value\n            )",
                "original_value,\n                import_batch_row_id\n            )").Replace(
                "@originalValue\n            );",
                "@originalValue,\n                @rowId\n            );");
            errorCommand.Parameters.AddWithValue("rowId", rowIds[error.RowNumber]);
            await errorCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var mapping in result.Mappings)
        {
            await using var mappingCommand = new NpgsqlCommand(insertMappingSql, connection, transaction);
            mappingCommand.Parameters.AddWithValue("batchId", batchId);
            mappingCommand.Parameters.AddWithValue("sourceHeader", mapping.SourceHeader);
            mappingCommand.Parameters.Add("targetField", NpgsqlDbType.Text).Value = mapping.TargetField is null ? DBNull.Value : mapping.TargetField;
            mappingCommand.Parameters.AddWithValue("mappingStatus", mapping.MappingStatus);
            mappingCommand.Parameters.AddWithValue("sourcePosition", mapping.SourcePosition);
            await mappingCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return new ImportPrevalidationResponse(
            batchId,
            status,
            result.FileName,
            result.TotalRecords,
            result.ValidRecords,
            result.IncompleteRecords,
            result.DuplicateRecords,
            result.InvalidRecords);
    }

    public async Task<IReadOnlyList<ImportColumnMappingResponse>> GetImportColumnMappingsAsync(long batchId, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            select source_header, target_field, mapping_status, source_position
            from import_column_mappings
            where import_batch_id = @batchId
            order by source_position;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("batchId", batchId);

        var mappings = new List<ImportColumnMappingResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            mappings.Add(new ImportColumnMappingResponse(
                reader.GetString(reader.GetOrdinal("source_header")),
                reader.IsDBNull(reader.GetOrdinal("target_field")) ? null : reader.GetString(reader.GetOrdinal("target_field")),
                reader.GetString(reader.GetOrdinal("mapping_status")),
                reader.GetInt32(reader.GetOrdinal("source_position"))));
        }

        return mappings;
    }

    private static void AddServicePositionParameters(NpgsqlCommand command, UpsertServicePositionRequest request)
    {
        command.Parameters.Add("code", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Code) ? DBNull.Value : request.Code.Trim();
        command.Parameters.AddWithValue("name", request.Name.Trim());
        command.Parameters.Add("clientText", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ClientText) ? DBNull.Value : request.ClientText.Trim();
        command.Parameters.Add("locationText", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.LocationText) ? DBNull.Value : request.LocationText.Trim();
        command.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
    }

    private static void AddServicePositionAuditParameters(NpgsqlCommand command, UpsertServicePositionRequest request)
    {
        command.Parameters.Add("code", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Code) ? DBNull.Value : request.Code.Trim();
        command.Parameters.AddWithValue("name", request.Name.Trim());
        command.Parameters.Add("clientText", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.ClientText) ? DBNull.Value : request.ClientText.Trim();
        command.Parameters.Add("locationText", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.LocationText) ? DBNull.Value : request.LocationText.Trim();
        command.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
    }

    private static void AddCertificateSignerParameters(NpgsqlCommand command, UpsertCertificateSignerRequest request)
    {
        command.Parameters.AddWithValue("fullName", request.FullName.Trim());
        command.Parameters.AddWithValue("jobTitle", request.JobTitle.Trim());
        command.Parameters.Add("signaturePath", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.SignaturePath) ? DBNull.Value : request.SignaturePath.Trim();
        command.Parameters.AddWithValue("validFrom", DateOnly.Parse(request.ValidFrom).ToDateTime(TimeOnly.MinValue));
        command.Parameters.Add("validTo", NpgsqlDbType.Date).Value = string.IsNullOrWhiteSpace(request.ValidTo) ? DBNull.Value : DateOnly.Parse(request.ValidTo).ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
    }

    private static Action<NpgsqlCommand> AddCertificateSignerAuditParameters(UpsertCertificateSignerRequest request)
    {
        return command =>
        {
            command.Parameters.AddWithValue("fullName", request.FullName.Trim());
            command.Parameters.AddWithValue("jobTitle", request.JobTitle.Trim());
        };
    }

    public Task<long> CreateSchedulingClientAsync(UpsertSchedulingClientRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        InsertSchedulingConfigurationAsync(
            "insert into clients(code,name,status) values (@code,@name,@status) returning id",
            "SCHEDULING_CLIENT_CREATED", "SCHEDULING_CLIENT",
            command =>
            {
                command.Parameters.AddWithValue("code", request.Code.Trim());
                command.Parameters.AddWithValue("name", request.Name.Trim());
                command.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant());
            }, actorUserId, actorUsername, cancellationToken);

    public Task<long> CreateSchedulingProjectAsync(UpsertSchedulingProjectRequest request, DateOnly effectiveFrom, DateOnly? effectiveTo, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        InsertSchedulingConfigurationAsync(
            "insert into service_projects(client_id,code,name,effective_from,effective_to,status) values (@clientId,@code,@name,@effectiveFrom,@effectiveTo,@status) returning id",
            "SCHEDULING_PROJECT_CREATED", "SCHEDULING_PROJECT",
            command =>
            {
                command.Parameters.AddWithValue("clientId", request.ClientId);
                command.Parameters.AddWithValue("code", request.Code.Trim());
                command.Parameters.AddWithValue("name", request.Name.Trim());
                command.Parameters.AddWithValue("effectiveFrom", effectiveFrom);
                command.Parameters.Add("effectiveTo", NpgsqlDbType.Date).Value = effectiveTo.HasValue ? effectiveTo.Value : DBNull.Value;
                command.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant());
            }, actorUserId, actorUsername, cancellationToken);

    public Task<long> CreateCoverageRuleAsync(UpsertCoverageRuleRequest request, TimeOnly startsAt, TimeOnly endsAt, DateOnly effectiveFrom, DateOnly? effectiveTo, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        InsertSchedulingConfigurationAsync(
            "insert into position_coverage_rules(position_id,template_id,weekday_scope,starts_at,ends_at,required_quantity,effective_from,effective_to,status) values (@positionId,@templateId,@weekdayScope,@startsAt,@endsAt,@quantity,@effectiveFrom,@effectiveTo,@status) returning id",
            "COVERAGE_RULE_CREATED", "POSITION_COVERAGE_RULE",
            command =>
            {
                command.Parameters.AddWithValue("positionId", request.PositionId);
                command.Parameters.AddWithValue("templateId", request.TemplateId);
                command.Parameters.AddWithValue("weekdayScope", request.WeekdayScope.Trim());
                command.Parameters.AddWithValue("startsAt", startsAt);
                command.Parameters.AddWithValue("endsAt", endsAt);
                command.Parameters.AddWithValue("quantity", request.RequiredGuards);
                command.Parameters.AddWithValue("effectiveFrom", effectiveFrom);
                command.Parameters.Add("effectiveTo", NpgsqlDbType.Date).Value = effectiveTo.HasValue ? effectiveTo.Value : DBNull.Value;
                command.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant());
            }, actorUserId, actorUsername, cancellationToken);

    public Task<long> CreateAvailabilityExceptionAsync(UpsertAvailabilityExceptionRequest request, DateTimeOffset startsAt, DateTimeOffset endsAt, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        InsertSchedulingConfigurationAsync(
            "insert into employee_availability_exceptions(employee_id,starts_at,ends_at,kind,blocking,reason,created_by) values (@employeeId,@startsAt,@endsAt,@kind,@blocking,@reason,@createdBy) returning id",
            "AVAILABILITY_CREATED", "EMPLOYEE_AVAILABILITY_EXCEPTION",
            command =>
            {
                command.Parameters.AddWithValue("employeeId", request.EmployeeId);
                command.Parameters.AddWithValue("startsAt", startsAt.ToUniversalTime());
                command.Parameters.AddWithValue("endsAt", endsAt.ToUniversalTime());
                command.Parameters.AddWithValue("kind", request.Kind.Trim());
                command.Parameters.AddWithValue("blocking", request.Blocking);
                command.Parameters.AddWithValue("reason", request.Reason.Trim());
                command.Parameters.AddWithValue("createdBy", actorUsername);
            }, actorUserId, actorUsername, cancellationToken);

    public Task<long> CreatePositionRequirementAsync(UpsertPositionRequirementRequest request, DateOnly? resolutionDueDate, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        InsertSchedulingConfigurationAsync(
            "insert into position_requirements(position_id,requirement_type_id,severity,resolution_due_date) values (@positionId,@requirementTypeId,@severity,@resolutionDueDate) returning id",
            "POSITION_REQUIREMENT_CREATED", "POSITION_REQUIREMENT",
            command =>
            {
                command.Parameters.AddWithValue("positionId", request.PositionId);
                command.Parameters.AddWithValue("requirementTypeId", request.RequirementTypeId);
                command.Parameters.AddWithValue("severity", request.Severity.Trim().ToUpperInvariant());
                command.Parameters.Add("resolutionDueDate", NpgsqlDbType.Date).Value = resolutionDueDate.HasValue ? resolutionDueDate.Value : DBNull.Value;
            }, actorUserId, actorUsername, cancellationToken);

    public async Task<SchedulingClientResponse?> GetSchedulingClientAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select id,code,name,status from clients where id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new SchedulingClientResponse(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
    }

    public async Task<IReadOnlyList<SchedulingClientResponse>> GetSchedulingClientsAsync(string? status, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "select id,code,name,status from clients where (@status is null or status=@status) order by status, name", connection);
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim().ToUpperInvariant();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var clients = new List<SchedulingClientResponse>();
        while (await reader.ReadAsync(cancellationToken))
            clients.Add(new SchedulingClientResponse(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return clients;
    }

    // An assignment is only written when every rule verdict the caller declared for the chosen
    // candidate is one this schedule version actually persisted, with the same outcome, the same
    // scope and the same profile version. Without this the caller could declare its own compliance
    // and have it written: the ranking projection alone only reads what the caller sent.
    private static string VerdictKey(string ruleCode, string scopeHash, string outcome, int profileVersion) =>
        (ruleCode ?? string.Empty).Trim() + "\u001f" + (scopeHash ?? string.Empty).Trim() + "\u001f" +
        (outcome ?? string.Empty).Trim() + "\u001f" +
        profileVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<HashSet<string>> LoadPersistedVerdictsAsync(
        NpgsqlConnection cn, NpgsqlTransaction tx, long versionId, CancellationToken ct)
    {
        var verdicts = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = new NpgsqlCommand(@"select e.rule_code,e.scope_hash,e.outcome,rp.version
from scheduling_rule_evaluations e
join scheduling_rule_profiles rp on rp.id=e.rule_profile_id and rp.origin='SIMULATED' and rp.environment_scope='MVP_TEST'
where e.schedule_version_id=@version", cn, tx);
        cmd.Parameters.AddWithValue("version", versionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            verdicts.Add(VerdictKey(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        return verdicts;
    }

    private static void RequireDeclaredVerdictsArePersisted(
        ScheduleRecommendationRequest request, ScheduleAssignmentRecommendation assignment, HashSet<string> persisted)
    {
        if (assignment.EmployeeId is null) return;
        var candidate = request.Shifts
            .FirstOrDefault(shift => shift.RequiredShiftId == assignment.RequiredShiftId)?.Candidates
            ?.FirstOrDefault(item => item.EmployeeId == assignment.EmployeeId.Value);
        var declared = candidate?.RuleEvaluations ?? Array.Empty<RuleEvaluationReference>();
        if (declared.Count == 0)
            throw new InvalidOperationException(
                "No se puede asignar un guarda sin evaluacion versionada persistida para esta version.");
        foreach (var evaluation in declared)
        {
            if (!persisted.Contains(VerdictKey(
                    evaluation.RuleCode, evaluation.ScopeHash, evaluation.Outcome, evaluation.RuleProfileVersion)))
                throw new InvalidOperationException(
                    "La evaluacion declarada no corresponde a un veredicto persistido de esta version.");
        }
    }

    public async Task<long> PersistScheduleRecommendationAsync(
        ScheduleRecommendationRequest request,
        ScheduleRecommendationResult result,
        CancellationToken cancellationToken = default)
    {
        if (request.ScheduleVersionId is null)
            throw new ArgumentException("La version de programacion es obligatoria para persistir la corrida.");

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var existing = new NpgsqlCommand(
            "select id from schedule_generation_runs where idempotency_key=@key", connection, transaction))
        {
            existing.Parameters.AddWithValue("key", request.IdempotencyKey.Trim());
            var existingId = await existing.ExecuteScalarAsync(cancellationToken);
            if (existingId is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return (long)existingId;
            }
        }

        long runId;
        await using (var createRun = new NpgsqlCommand(@"
            insert into schedule_generation_runs(schedule_version_id,idempotency_key,status,started_at)
            values (@versionId,@key,'EN_COLA',NOW()) returning id", connection, transaction))
        {
            createRun.Parameters.AddWithValue("versionId", request.ScheduleVersionId.Value);
            createRun.Parameters.AddWithValue("key", request.IdempotencyKey.Trim());
            runId = (long)(await createRun.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("No fue posible crear la corrida I9."));
        }

        await using (var processing = new NpgsqlCommand(
            "update schedule_generation_runs set status='PROCESANDO' where id=@id", connection, transaction))
        {
            processing.Parameters.AddWithValue("id", runId);
            await processing.ExecuteNonQueryAsync(cancellationToken);
        }

        var sourceSnapshot = JsonSerializer.Serialize(new { shifts = request.Shifts });
        var parametersSnapshot = JsonSerializer.Serialize(request.Weights);
        await using (var snapshot = new NpgsqlCommand(@"
            update schedule_versions
               set source_snapshot=@source::jsonb,
                   parameters_snapshot=@parameters::jsonb
             where id=@versionId and status = 'PROPUESTA'", connection, transaction))
        {
            snapshot.Parameters.AddWithValue("source", sourceSnapshot);
            snapshot.Parameters.AddWithValue("parameters", parametersSnapshot);
            snapshot.Parameters.AddWithValue("versionId", request.ScheduleVersionId.Value);
            if (await snapshot.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("La generacion solo procede sobre una propuesta; la version no existe o ya fue aprobada o publicada.");
        }

        var persistedVerdicts = await LoadPersistedVerdictsAsync(
            connection, transaction, request.ScheduleVersionId.Value, cancellationToken);

        foreach (var assignment in result.Assignments)
        {
            RequireDeclaredVerdictsArePersisted(request, assignment, persistedVerdicts);
            await using var insertAssignment = new NpgsqlCommand(@"
                insert into schedule_assignments(
                    schedule_version_id,required_shift_id,employee_id,status,score,reasons)
                values (@versionId,@shiftId,@employeeId,@status,@score,@reasons::jsonb)", connection, transaction);
            insertAssignment.Parameters.AddWithValue("versionId", request.ScheduleVersionId.Value);
            insertAssignment.Parameters.AddWithValue("shiftId", assignment.RequiredShiftId);
            insertAssignment.Parameters.Add("employeeId", NpgsqlDbType.Bigint).Value = assignment.EmployeeId.HasValue ? assignment.EmployeeId.Value : DBNull.Value;
            insertAssignment.Parameters.AddWithValue("status", assignment.Status);
            insertAssignment.Parameters.Add("score", NpgsqlDbType.Numeric).Value = assignment.Score.HasValue ? assignment.Score.Value : DBNull.Value;
            insertAssignment.Parameters.AddWithValue("reasons", JsonSerializer.Serialize(assignment.RankingReasons));
            await insertAssignment.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var complete = new NpgsqlCommand(@"
            update schedule_generation_runs
               set status=@status, completed_at=NOW()
             where id=@id", connection, transaction))
        {
            complete.Parameters.AddWithValue("status", result.Status);
            complete.Parameters.AddWithValue("id", runId);
            await complete.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return runId;
    }

    // The scheduling screen cannot open without these two listings, and neither route existed: the
    // client asked for a list of projects and got 405 because only POST was mapped, and asked for
    // the shift templates and got 404. Every verifier asserted the client functions were declared;
    // none asked whether the routes they call are there.
    public async Task<IReadOnlyList<SchedulingProjectResponse>> GetSchedulingProjectsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "select id,client_id,code,name,effective_from,effective_to,status from service_projects where status='ACTIVO' order by name", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var projects = new List<SchedulingProjectResponse>();
        while (await reader.ReadAsync(cancellationToken))
            projects.Add(new SchedulingProjectResponse(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<DateOnly>(4).ToString("yyyy-MM-dd"),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5).ToString("yyyy-MM-dd"), reader.GetString(6)));
        return projects;
    }

    public async Task<IReadOnlyList<ShiftTemplateResponse>> GetShiftTemplatesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(@"select t.id,t.code,t.name,t.version,t.mandatory_by_default,t.status,
coalesce(s.step_order,0),coalesce(s.shift_code,'')
from shift_templates t left join shift_template_steps s on s.template_id=t.id
where t.status='ACTIVO' order by t.code,s.step_order", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var templates = new Dictionary<long, (ShiftTemplateResponse Template, List<ShiftTemplateStepResponse> Steps)>();
        var order = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            if (!templates.ContainsKey(id))
            {
                order.Add(id);
                templates[id] = (new ShiftTemplateResponse(id, reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetBoolean(4), reader.GetString(5), Array.Empty<ShiftTemplateStepResponse>()),
                    new List<ShiftTemplateStepResponse>());
            }

            var stepOrder = reader.GetInt32(6);
            var shiftCode = reader.GetString(7).Trim();
            if (stepOrder > 0 && shiftCode.Length > 0)
                templates[id].Steps.Add(new ShiftTemplateStepResponse(stepOrder, shiftCode));
        }

        return order.Select(id => templates[id].Template with { Steps = templates[id].Steps }).ToArray();
    }

    public async Task<SchedulingProjectResponse?> GetSchedulingProjectAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select id,client_id,code,name,effective_from,effective_to,status from service_projects where id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new SchedulingProjectResponse(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
            reader.GetFieldValue<DateOnly>(4).ToString("yyyy-MM-dd"), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5).ToString("yyyy-MM-dd"), reader.GetString(6));
    }

    public async Task<CoverageRuleResponse?> GetCoverageRuleAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select id,position_id,template_id,weekday_scope,starts_at,ends_at,required_quantity,effective_from,effective_to,status from position_coverage_rules where id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new CoverageRuleResponse(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
            reader.GetFieldValue<TimeOnly>(4).ToString("HH:mm"), reader.GetFieldValue<TimeOnly>(5).ToString("HH:mm"), reader.GetInt32(6),
            reader.GetFieldValue<DateOnly>(7).ToString("yyyy-MM-dd"), reader.IsDBNull(8) ? null : reader.GetFieldValue<DateOnly>(8).ToString("yyyy-MM-dd"), reader.GetString(9));
    }

    public async Task<AvailabilityExceptionResponse?> GetAvailabilityExceptionAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select id,employee_id,starts_at,ends_at,kind,blocking,reason,status from employee_availability_exceptions where id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new AvailabilityExceptionResponse(reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2).ToString("O"),
            reader.GetFieldValue<DateTimeOffset>(3).ToString("O"), reader.GetString(4), reader.GetBoolean(5), reader.GetString(6), reader.GetString(7));
    }

    public async Task<PositionRequirementResponse?> GetPositionRequirementAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select id,position_id,requirement_type_id,severity,resolution_due_date,status from position_requirements where id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new PositionRequirementResponse(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4).ToString("yyyy-MM-dd"), reader.GetString(5));
    }

    public Task<bool> UpdateSchedulingClientAsync(long id, UpsertSchedulingClientRequest request, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        UpdateSchedulingConfigurationAsync("update clients set code=@code,name=@name,status=@status,updated_at=now() where id=@id returning id", "SCHEDULING_CLIENT_UPDATED", "SCHEDULING_CLIENT", id,
            c => { c.Parameters.AddWithValue("code", request.Code.Trim()); c.Parameters.AddWithValue("name", request.Name.Trim()); c.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant()); }, actorUserId, actorUsername, cancellationToken);

    public Task<bool> UpdateSchedulingProjectAsync(long id, UpsertSchedulingProjectRequest request, DateOnly effectiveFrom, DateOnly? effectiveTo, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        UpdateSchedulingConfigurationAsync("update service_projects set client_id=@clientId,code=@code,name=@name,effective_from=@effectiveFrom,effective_to=@effectiveTo,status=@status,updated_at=now() where id=@id returning id", "SCHEDULING_PROJECT_UPDATED", "SCHEDULING_PROJECT", id,
            c => { c.Parameters.AddWithValue("clientId", request.ClientId); c.Parameters.AddWithValue("code", request.Code.Trim()); c.Parameters.AddWithValue("name", request.Name.Trim()); c.Parameters.AddWithValue("effectiveFrom", effectiveFrom); c.Parameters.Add("effectiveTo", NpgsqlDbType.Date).Value=effectiveTo.HasValue?effectiveTo.Value:DBNull.Value; c.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant()); }, actorUserId, actorUsername, cancellationToken);

    public Task<bool> UpdateCoverageRuleAsync(long id, UpsertCoverageRuleRequest request, TimeOnly startsAt, TimeOnly endsAt, DateOnly effectiveFrom, DateOnly? effectiveTo, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        UpdateSchedulingConfigurationAsync("update position_coverage_rules set position_id=@positionId,template_id=@templateId,weekday_scope=@weekdayScope,starts_at=@startsAt,ends_at=@endsAt,required_quantity=@quantity,effective_from=@effectiveFrom,effective_to=@effectiveTo,status=@status,updated_at=now() where id=@id returning id", "COVERAGE_RULE_UPDATED", "POSITION_COVERAGE_RULE", id,
            c => { c.Parameters.AddWithValue("positionId", request.PositionId); c.Parameters.AddWithValue("templateId", request.TemplateId); c.Parameters.AddWithValue("weekdayScope", request.WeekdayScope.Trim()); c.Parameters.AddWithValue("startsAt", startsAt); c.Parameters.AddWithValue("endsAt", endsAt); c.Parameters.AddWithValue("quantity", request.RequiredGuards); c.Parameters.AddWithValue("effectiveFrom", effectiveFrom); c.Parameters.Add("effectiveTo", NpgsqlDbType.Date).Value=effectiveTo.HasValue?effectiveTo.Value:DBNull.Value; c.Parameters.AddWithValue("status", request.Status.Trim().ToUpperInvariant()); }, actorUserId, actorUsername, cancellationToken);

    public Task<bool> UpdateAvailabilityExceptionAsync(long id, UpsertAvailabilityExceptionRequest request, DateTimeOffset from, DateTimeOffset to, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        UpdateSchedulingConfigurationAsync("update employee_availability_exceptions set employee_id=@employeeId,starts_at=@startsAt,ends_at=@endsAt,kind=@kind,blocking=@blocking,reason=@reason,updated_at=now() where id=@id returning id", "AVAILABILITY_UPDATED", "EMPLOYEE_AVAILABILITY_EXCEPTION", id,
            c => { c.Parameters.AddWithValue("employeeId", request.EmployeeId); c.Parameters.AddWithValue("startsAt", from.ToUniversalTime()); c.Parameters.AddWithValue("endsAt", to.ToUniversalTime()); c.Parameters.AddWithValue("kind", request.Kind.Trim()); c.Parameters.AddWithValue("blocking", request.Blocking); c.Parameters.AddWithValue("reason", request.Reason.Trim()); }, actorUserId, actorUsername, cancellationToken);

    public Task<bool> UpdatePositionRequirementAsync(long id, UpsertPositionRequirementRequest request, DateOnly? dueDate, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) =>
        UpdateSchedulingConfigurationAsync("update position_requirements set position_id=@positionId,requirement_type_id=@requirementTypeId,severity=@severity,resolution_due_date=@dueDate,updated_at=now() where id=@id returning id", "POSITION_REQUIREMENT_UPDATED", "POSITION_REQUIREMENT", id,
            c => { c.Parameters.AddWithValue("positionId", request.PositionId); c.Parameters.AddWithValue("requirementTypeId", request.RequirementTypeId); c.Parameters.AddWithValue("severity", request.Severity.Trim().ToUpperInvariant()); c.Parameters.Add("dueDate", NpgsqlDbType.Date).Value=dueDate.HasValue?dueDate.Value:DBNull.Value; }, actorUserId, actorUsername, cancellationToken);

    public Task<bool> InactivateSchedulingClientAsync(long id, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) => InactivateSchedulingConfigurationAsync("clients", "SCHEDULING_CLIENT_INACTIVATED", "SCHEDULING_CLIENT", id, actorUserId, actorUsername, cancellationToken);
    public Task<bool> InactivateSchedulingProjectAsync(long id, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) => InactivateSchedulingConfigurationAsync("service_projects", "SCHEDULING_PROJECT_INACTIVATED", "SCHEDULING_PROJECT", id, actorUserId, actorUsername, cancellationToken);
    public Task<bool> InactivateCoverageRuleAsync(long id, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) => InactivateSchedulingConfigurationAsync("position_coverage_rules", "COVERAGE_RULE_INACTIVATED", "POSITION_COVERAGE_RULE", id, actorUserId, actorUsername, cancellationToken);
    public Task<bool> InactivateAvailabilityExceptionAsync(long id, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) => InactivateSchedulingConfigurationAsync("employee_availability_exceptions", "AVAILABILITY_INACTIVATED", "EMPLOYEE_AVAILABILITY_EXCEPTION", id, actorUserId, actorUsername, cancellationToken);
    public Task<bool> InactivatePositionRequirementAsync(long id, long actorUserId, string actorUsername, CancellationToken cancellationToken = default) => InactivateSchedulingConfigurationAsync("position_requirements", "POSITION_REQUIREMENT_INACTIVATED", "POSITION_REQUIREMENT", id, actorUserId, actorUsername, cancellationToken);

    public async Task<ScheduleWorkflowResponse> CreateScheduleProposalAsync(long projectId, DateOnly from, DateOnly to, bool acceptedVacancy, long actorId, string actor, CancellationToken ct = default)
    {
        await using var cn = new NpgsqlConnection(_connectionString); await cn.OpenAsync(ct); await using var tx = await cn.BeginTransactionAsync(ct);
        long scheduleId;
        await using (var cmd = new NpgsqlCommand("insert into schedules(project_id,period_start,period_end,created_by) values(@p,@f,@t,@a) on conflict(project_id,period_start,period_end) do update set project_id=excluded.project_id returning id", cn, tx))
        { cmd.Parameters.AddWithValue("p", projectId); cmd.Parameters.AddWithValue("f", from); cmd.Parameters.AddWithValue("t", to); cmd.Parameters.AddWithValue("a", actor); scheduleId=(long)(await cmd.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No fue posible crear la programacion.")); }
        long versionId;
        await using (var cmd = new NpgsqlCommand("insert into schedule_versions(schedule_id,version_number,status,source_snapshot,created_by) select @s,coalesce(max(version_number),0)+1,'PROPUESTA',jsonb_build_object('acceptedVacancy',@v),@a from schedule_versions where schedule_id=@s returning id", cn, tx))
        { cmd.Parameters.AddWithValue("s",scheduleId); cmd.Parameters.AddWithValue("v",acceptedVacancy); cmd.Parameters.AddWithValue("a",actor); versionId=(long)(await cmd.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No fue posible crear la propuesta.")); }
        var expanded = await ExpandRequiredShiftsAsync(cn, tx, versionId, projectId, from, to, ct);
        await InsertAuditLogAsync(cn,tx,actorId,actor,"SCHEDULE_PROPOSAL_CREATED","SCHEDULE_VERSION",versionId.ToString(),"jsonb_build_object('acceptedVacancy',@vacancy,'requiredShiftsGenerated',@shifts)",c=>{c.Parameters.AddWithValue("vacancy",acceptedVacancy);c.Parameters.AddWithValue("shifts",expanded);},ct);
        await tx.CommitAsync(ct);
        // M3+M4: se ejecuta despues de comprometer la transaccion, nunca dentro de ella.
        // PersistEvaluationsAsync/PersistScheduleRecommendationAsync abren su propia conexion y exigen
        // encontrar la version ya en estado PROPUESTA; llamarlos con la transaccion de creacion todavia
        // abierta la dejaria invisible (aislamiento de Postgres entre conexiones) y cada intento
        // fallaria con "La propuesta no acepta esta evaluacion o perfil de reglas."
        await EvaluateCandidatesForRequiredShiftsAsync(versionId, projectId, from, to, actor, ct);
        // Las metricas de la version (coverage_percent/vacancy_count) solo tienen sentido despues de
        // que M4 haya escrito las asignaciones reales - antes de este punto no habia ninguna.
        await using (var metricsConnection = new NpgsqlConnection(_connectionString))
        {
            await metricsConnection.OpenAsync(ct);
            await using var metricsTx = await metricsConnection.BeginTransactionAsync(ct);
            await RefreshScheduleMetricsAsync(metricsConnection, metricsTx, versionId, ct);
            await metricsTx.CommitAsync(ct);
        }
        return (await GetScheduleVersionAsync(versionId,ct))!;
    }

    // M2: expande los turnos requeridos desde la cobertura configurada (position_coverage_rules),
    // determinista sobre el periodo pedido. Ya no asigna ni deja un VACANTE placeholder aqui - eso lo
    // decide M4 (EvaluateCandidatesForRequiredShiftsAsync), rankeando candidatos reales o dejando la
    // vacante real con su motivo. Solo se expande la cobertura cuyo weekday_scope sea exactamente
    // 'TODOS' (insensible a mayusculas/espacios); un ambito semanal parcial (solo entre semana, etc.)
    // no tiene una convencion definida en ningun lugar de este codebase (ver
    // UpsertCoverageRuleRequest, solo exige que el texto no este vacio) y esta deliberadamente fuera
    // de este alcance en vez de adivinado.
    private static async Task<int> ExpandRequiredShiftsAsync(
        NpgsqlConnection cn, NpgsqlTransaction tx, long versionId, long projectId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        const string sql = @"
insert into required_shifts(schedule_version_id, position_id, shift_date, starts_at, ends_at, required_quantity, source_snapshot)
select @versionId, pcr.position_id, d::date, pcr.starts_at, pcr.ends_at, pcr.required_quantity,
       jsonb_build_object('fuente', 'position_coverage_rules', 'coverageRuleId', pcr.id, 'templateCode', st.code, 'templateVersion', st.version)
from position_coverage_rules pcr
join service_positions sp on sp.id = pcr.position_id
join shift_templates st on st.id = pcr.template_id
cross join generate_series(@from::date, @to::date, interval '1 day') as d
where sp.project_id = @projectId
  and sp.status = 'ACTIVO'
  and pcr.status = 'ACTIVO'
  and pcr.effective_from <= d::date
  and (pcr.effective_to is null or pcr.effective_to >= d::date)
  and upper(btrim(pcr.weekday_scope)) = 'TODOS'
on conflict (schedule_version_id, position_id, shift_date, starts_at, ends_at) do nothing";
        await using var cmd = new NpgsqlCommand(sql, cn, tx);
        cmd.Parameters.AddWithValue("versionId", versionId);
        cmd.Parameters.AddWithValue("projectId", projectId);
        cmd.Parameters.AddWithValue("from", from);
        cmd.Parameters.AddWithValue("to", to);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // M3: por cada turno requerido que M2 acaba de expandir, evalua a cada candidato vigente del puesto
    // (employee_position_assignments) contra las siete reglas con hechos reales - nunca fabricados - y
    // persiste el veredicto sin atarlo a ninguna asignacion (assignmentId=null). M4: con el mismo batch
    // ya evaluado (nunca se reevalua) arma un EligibleCandidate real por candidato y, al terminar todos
    // los turnos, rankea con SchedulingRecommendationEngine y persiste la asignacion real (o la vacante
    // real con su motivo) via PersistScheduleRecommendationAsync - los mismos metodos ya probados en
    // Verify-SgSuperAppI9MvpGeneration.ps1, aqui solo se les da entrada real. Si no hay perfil de reglas
    // ACTIVE para el proyecto, no evalua ni asigna nada - un estado ya conocido en la interfaz
    // (RuleProfileState "UNCONFIGURED"), no un error que deba tumbar la generacion completa. Costo
    // aceptado: una conexion por evaluacion (mismo patron que PersistEvaluationsAsync ya usa); no es
    // apto para produccion a gran escala, solo MVP_TEST.
    private async Task EvaluateCandidatesForRequiredShiftsAsync(
        long versionId, long projectId, DateOnly from, DateOnly to, string actor, CancellationToken ct)
    {
        await using var cn = new NpgsqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        string projectCode;
        await using (var cmd = new NpgsqlCommand("select code from service_projects where id=@id", cn))
        { cmd.Parameters.AddWithValue("id", projectId); projectCode = (string)(await cmd.ExecuteScalarAsync(ct))!; }

        SchedulingRuleProfile profile;
        try { profile = await _ruleProfileRepository.LoadActiveAsync(projectCode, from, SchedulingEnvironmentScope.MVP_TEST, ct); }
        catch (InvalidOperationException)
        {
            // Sin perfil de reglas ACTIVE no hay nada que evaluar ni rankear - pero M2 ya garantizaba
            // que cada turno requerido queda visible en la propuesta. Sin este insert directo, esa
            // garantia se rompe (los required_shifts existirian sin ninguna fila en schedule_assignments,
            // invisibles para la UI). Se deja una vacante real con un motivo honesto, nunca se inventa
            // un veredicto de reglas que no existe.
            await using var cmd = new NpgsqlCommand(@"
insert into schedule_assignments(schedule_version_id,required_shift_id,employee_id,status,score,reasons)
select @versionId, rs.id, null, 'VACANTE', null, '[""RULE_PROFILE_UNCONFIGURED""]'::jsonb
from required_shifts rs cross join generate_series(1, rs.required_quantity)
where rs.schedule_version_id=@versionId", cn);
            cmd.Parameters.AddWithValue("versionId", versionId);
            await cmd.ExecuteNonQueryAsync(ct);
            return;
        }

        var shifts = new List<(long RequiredShiftId, long PositionId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, string? TemplateCode, int? TemplateVersion, DateOnly? AnchorDate, int RequiredQuantity)>();
        await using (var cmd = new NpgsqlCommand(@"
select rs.id, rs.position_id, rs.shift_date, rs.starts_at, rs.ends_at,
       rs.source_snapshot->>'templateCode', (rs.source_snapshot->>'templateVersion')::int, pcr.effective_from,
       rs.required_quantity
from required_shifts rs
left join position_coverage_rules pcr on pcr.id = (rs.source_snapshot->>'coverageRuleId')::bigint
where rs.schedule_version_id=@id", cn))
        {
            cmd.Parameters.AddWithValue("id", versionId);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                shifts.Add((rd.GetInt64(0), rd.GetInt64(1), rd.GetFieldValue<DateOnly>(2), rd.GetFieldValue<TimeOnly>(3), rd.GetFieldValue<TimeOnly>(4),
                    rd.IsDBNull(5) ? null : rd.GetString(5), rd.IsDBNull(6) ? null : rd.GetInt32(6),
                    rd.IsDBNull(7) ? null : rd.GetFieldValue<DateOnly>(7), rd.GetInt32(8)));
        }

        if (shifts.Count == 0) return;

        var templateSequences = new Dictionary<string, IReadOnlyList<string>>();
        async Task<IReadOnlyList<string>> LoadSequenceAsync(string templateCode, int templateVersion)
        {
            var key = $"{templateCode}|{templateVersion}";
            if (templateSequences.TryGetValue(key, out var cached)) return cached;
            var steps = new List<string>();
            await using var cmd = new NpgsqlCommand(@"select sts.shift_code from shift_template_steps sts
join shift_templates st on st.id=sts.template_id where st.code=@code and st.version=@version order by sts.step_order", cn);
            cmd.Parameters.AddWithValue("code", templateCode); cmd.Parameters.AddWithValue("version", templateVersion);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) steps.Add(rd.GetString(0));
            templateSequences[key] = steps;
            return steps;
        }

        // "Vivo" usa el mismo criterio que R03/R05 ya aplican en BuildCandidateFactsAsync: cualquier
        // version que no este CANCELADA ni REEMPLAZADA cuenta, sin importar si es borrador o publicada.
        async Task<bool> WorkedPreviousCalendarDayAsync(long employeeId, DateOnly date)
        {
            await using var cmd = new NpgsqlCommand(@"
select count(*) from schedule_assignments sa
join required_shifts rs on rs.id = sa.required_shift_id
join schedule_versions sv on sv.id = sa.schedule_version_id
where sa.employee_id=@employeeId and sa.status='ASIGNADA' and sv.status not in ('CANCELADA','REEMPLAZADA')
  and rs.shift_date = @previousDate", cn);
            cmd.Parameters.AddWithValue("employeeId", employeeId);
            cmd.Parameters.AddWithValue("previousDate", date.AddDays(-1));
            return (long)(await cmd.ExecuteScalarAsync(ct))! > 0;
        }

        async Task<int> CountAssignedShiftsInPeriodAsync(long employeeId)
        {
            await using var cmd = new NpgsqlCommand(@"
select count(*) from schedule_assignments sa
join required_shifts rs on rs.id = sa.required_shift_id
join schedule_versions sv on sv.id = sa.schedule_version_id
where sa.employee_id=@employeeId and sa.status='ASIGNADA' and sv.status not in ('CANCELADA','REEMPLAZADA')
  and rs.shift_date >= @from and rs.shift_date <= @to", cn);
            cmd.Parameters.AddWithValue("employeeId", employeeId);
            cmd.Parameters.AddWithValue("from", from);
            cmd.Parameters.AddWithValue("to", to);
            return (int)(long)(await cmd.ExecuteScalarAsync(ct))!;
        }

        var projector = new ShiftCycleProjector();
        // El motor rankea sobre veredictos sin atar a ninguna asignacion (M3: la asignacion real todavia
        // no existe cuando se evalua). Una vez el motor elige un ganador, ese mismo veredicto ya
        // computado (nunca uno recalculado) se vuelve a persistir mas abajo, esta vez atado al id real
        // de schedule_assignments - sin esto, aprobar o publicar la version fallaba con
        // RULE_ASSIGNMENT_UNEVALUATED porque el gate exige un veredicto ligado a la asignacion real, y
        // ninguno lo estaba nunca.
        var batchesByShiftEmployee = new Dictionary<(long RequiredShiftId, long EmployeeId), SchedulingRuleEvaluationBatch>();
        var weights = new SchedulingWeights(1m, 1m, 0.1m, 0.1m, 5m, 0.1m);
        // Generar y persistir un dia a la vez -no todo el periodo en un solo lote al final- es lo que
        // permite que BuildCandidateFactsAsync (dailyHours/weeklyHours/rest) y
        // WorkedPreviousCalendarDayAsync/CountAssignedShiftsInPeriodAsync (continuidad/equidad) vean de
        // verdad lo que esta misma generacion ya decidio en dias anteriores del mismo periodo: esas
        // consultas siempre leyeron schedule_assignments ya persistidas, pero antes de este cambio nada
        // de la corrida en curso se persistia hasta el final (un solo Generate()+Persist para los 30
        // dias), asi que para cualquier periodo nuevo (sin version previa) esos hechos siempre volvian en
        // cero sin importar cuantos dias consecutivos ya se hubieran asignado dentro de la misma corrida.
        // Hallazgo real (2026-09-06): sobre el piloto real de 30 dias, un sitio con exactamente tantos
        // guardas como cupos concurrentes por dia (GRATAMIRA-II, 4 guardas para 2+2 cupos) terminaba con
        // los 4 trabajando el mes completo sin ningun descanso, y I9-R01 nunca escalaba a BLOCKED
        // (ABSOLUTE_MAX_EXCEEDED) porque weeklyHours siempre valia 12 -las horas del propio turno, nunca
        // acumuladas- sin importar cuantos dias seguidos ya llevara trabajados esa misma persona.
        foreach (var shiftsForDate in shifts.GroupBy(s => s.Date).OrderBy(g => g.Key))
        {
            var shiftInputs = new List<RequiredShiftRecommendationInput>();
            foreach (var shift in shiftsForDate)
            {
            var candidates = new List<long>();
            await using (var cmd = new NpgsqlCommand(@"select employee_id from employee_position_assignments
where position_id=@position and status='VIGENTE' and start_date<=@date and (end_date is null or end_date>=@date)", cn))
            {
                cmd.Parameters.AddWithValue("position", shift.PositionId); cmd.Parameters.AddWithValue("date", shift.Date);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) candidates.Add(rd.GetInt64(0));
            }

            // Un turno sin candidatos sigue en la lista con Candidates=[] para que el motor lo marque
            // VACANTE/NO_ELIGIBLE_CANDIDATES en vez de desaparecer silenciosamente del ranking.
            var eligibleCandidates = new List<EligibleCandidate>();
            if (candidates.Count > 0)
            {
                var positionCode = await ResolvePositionCodeAsync(cn, shift.PositionId, ct);
                var proposedStart = shift.Date.ToDateTime(shift.StartsAt);
                var proposedEnd = shift.Date.ToDateTime(shift.EndsAt);
                if (shift.EndsAt <= shift.StartsAt) proposedEnd = proposedEnd.AddDays(1);

                string? expectedShiftCode = null;
                if (shift.TemplateCode is not null && shift.TemplateVersion is not null && shift.AnchorDate is not null)
                {
                    var sequence = await LoadSequenceAsync(shift.TemplateCode, shift.TemplateVersion.Value);
                    if (sequence.Count > 0)
                    {
                        var projected = projector.Project(new ShiftCycleRequest(sequence, shift.AnchorDate.Value, shift.Date, shift.Date, 0));
                        expectedShiftCode = projected.Count > 0 ? projected[0].ShiftCode : null;
                    }
                }
                var proposedShiftCode = DeriveShiftCode(shift.StartsAt, shift.EndsAt);

                foreach (var employeeId in candidates)
                {
                    var facts = await BuildCandidateFactsAsync(cn, employeeId, positionCode, shift.Date, proposedStart, proposedEnd,
                        shift.TemplateCode, shift.TemplateVersion, shift.AnchorDate, expectedShiftCode, proposedShiftCode, ct);
                    var batch = _ruleEvaluator.Evaluate(profile, projectCode, from, facts);
                    await _ruleHttpRepository.PersistEvaluationsAsync(versionId, null, projectCode, batch, actor, ct);
                    batchesByShiftEmployee[(shift.RequiredShiftId, employeeId)] = batch;

                    var references = SchedulingEligibilityService.ToReferences(batch);
                    var eligibility = _eligibilityService.Evaluate(new GuardSchedulingFacts(
                        true, batch.RuleProfileId, batch.ProfileVersion, batch.Simulated, references, null));

                    var continuity = await WorkedPreviousCalendarDayAsync(employeeId, shift.Date) ? 1m : 0m;
                    var assignedInPeriod = await CountAssignedShiftsInPeriodAsync(employeeId);
                    var equity = 1m / (1m + assignedInPeriod);

                    // AdditionalHours/DistancePenalty/PublishedScheduleChange: sin fuente real hoy (no
                    // hay dato de ubicacion ni de publicacion previa en el esquema) - se dejan en 0,
                    // hueco de datos documentado, no un valor inventado que finja precision.
                    eligibleCandidates.Add(new EligibleCandidate(
                        employeeId, eligibility, continuity, equity, 0m, 0m, 0m, references));
                }
            }

            // Un required_shift con required_quantity>1 pide N cupos concurrentes (mismo puesto y
            // horario) - el motor no modela "cupos" como concepto propio, asi que se le pasan N
            // RequiredShiftRecommendationInput independientes con el mismo RequiredShiftId y el mismo
            // pool de candidatos ya evaluado una sola vez. El unico freno contra que un mismo candidato
            // gane dos cupos hermanos es el mismo que ya usa el motor entre turnos distintos
            // (assignedCounts penaliza AdditionalHours por cada asignacion previa, no la prohibe) - una
            // limitacion heredada del motor ya existente y probado (Verify-SgSuperAppI9MvpGeneration.ps1
            // nunca ejercito quantity>1), no algo que M4 podia resolver sin rediseñar el motor.
            for (var slot = 0; slot < shift.RequiredQuantity; slot++)
                shiftInputs.Add(new RequiredShiftRecommendationInput(
                    shift.RequiredShiftId, shift.PositionId,
                    shift.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    shift.StartsAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    eligibleCandidates));
            }

            if (shiftInputs.Count == 0) continue;
            // Idempotency key por dia (no por version): cada dia es su propia corrida de
            // schedule_generation_runs, persistida antes de evaluar el dia siguiente.
            var dayKey = shiftsForDate.Key.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var request = new ScheduleRecommendationRequest(
                versionId, $"generation-{versionId}-{dayKey}", weights, shiftInputs);
            var result = _recommendationEngine.Generate(request);
            await PersistScheduleRecommendationAsync(request, result, ct);
        }

        // Atar el veredicto ya computado del ganador a la asignacion real que se acaba de crear. Solo
        // ASIGNADA lo necesita: una VACANTE no tiene un candidato cuyo cumplimiento haya que certificar,
        // sus motivos reales ya quedan en schedule_assignments.reasons (union de lo que bloqueo a cada
        // candidato juzgado), no en un veredicto atado.
        var asignadas = new List<(long AssignmentId, long RequiredShiftId, long EmployeeId)>();
        await using (var cmd = new NpgsqlCommand(
            "select id, required_shift_id, employee_id from schedule_assignments where schedule_version_id=@v and status='ASIGNADA'", cn))
        {
            cmd.Parameters.AddWithValue("v", versionId);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) asignadas.Add((rd.GetInt64(0), rd.GetInt64(1), rd.GetInt64(2)));
        }
        foreach (var (assignmentId, requiredShiftId, employeeId) in asignadas)
            if (batchesByShiftEmployee.TryGetValue((requiredShiftId, employeeId), out var winningBatch))
                await _ruleHttpRepository.PersistEvaluationsAsync(versionId, assignmentId, projectCode, winningBatch, actor, ct);
    }

    private static async Task<string> ResolvePositionCodeAsync(NpgsqlConnection cn, long positionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("select code from service_positions where id=@id", cn);
        cmd.Parameters.AddWithValue("id", positionId);
        var code = (string?)await cmd.ExecuteScalarAsync(ct);
        return string.IsNullOrWhiteSpace(code) ? $"POS-{positionId}" : code;
    }

    // Hechos de un candidato para un turno requerido. R01/R02/R03/R05/R07 se calculan de datos reales ya
    // persistidos en I9; R04/R06 llegan con arreglos vacios a proposito - no existe hoy una integracion
    // real con las novedades de I2/I6 ni los requisitos de puesto de I5 que produzca el catalogo que esas
    // reglas exigen, y un arreglo vacio produce el veredicto honesto (_UNVERIFIED/_MISSING), nunca uno
    // fabricado. "writtenAgreement" se envia true: Legal confirmo (2026-09-03) que es una clausula
    // estandar del contrato de todo guarda, no un dato pendiente de verificar por candidato.
    private static async Task<JsonElement> BuildCandidateFactsAsync(
        NpgsqlConnection cn, long employeeId, string destinationPositionCode, DateOnly shiftDate,
        DateTime proposedStart, DateTime proposedEnd, string? templateCode, int? templateVersion,
        DateOnly? anchorDate, string? expectedShiftCode, string proposedShiftCode, CancellationToken ct)
    {
        var rows = new List<(string PositionCode, DateOnly Date, TimeOnly Starts, TimeOnly Ends, string VersionStatus)>();
        await using (var cmd = new NpgsqlCommand(@"
select coalesce(sp.code, 'POS-' || sp.id), rs.shift_date, rs.starts_at, rs.ends_at, sv.status
from schedule_assignments sa
join required_shifts rs on rs.id = sa.required_shift_id
join schedule_versions sv on sv.id = sa.schedule_version_id
join service_positions sp on sp.id = rs.position_id
where sa.employee_id = @employeeId and sa.status = 'ASIGNADA' and sv.status not in ('CANCELADA','REEMPLAZADA')", cn))
        {
            cmd.Parameters.AddWithValue("employeeId", employeeId);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                rows.Add((rd.GetString(0), rd.GetFieldValue<DateOnly>(1), rd.GetFieldValue<TimeOnly>(2), rd.GetFieldValue<TimeOnly>(3), rd.GetString(4)));
        }

        DateTime IntervalStart((string PositionCode, DateOnly Date, TimeOnly Starts, TimeOnly Ends, string VersionStatus) r) => r.Date.ToDateTime(r.Starts);
        DateTime IntervalEnd((string PositionCode, DateOnly Date, TimeOnly Starts, TimeOnly Ends, string VersionStatus) r)
        { var end = r.Date.ToDateTime(r.Ends); return r.Ends <= r.Starts ? end.AddDays(1) : end; }

        var intervals = rows.Select(r => new { Row = r, Start = IntervalStart(r), End = IntervalEnd(r) }).ToList();
        var previous = intervals.Where(i => i.End <= proposedStart).OrderByDescending(i => i.End).FirstOrDefault();

        var weekOffset = ((int)shiftDate.DayOfWeek + 6) % 7;
        var weekStart = shiftDate.AddDays(-weekOffset);
        var weekEnd = weekStart.AddDays(7);
        var proposedHours = (decimal)(proposedEnd - proposedStart).TotalHours;
        var dailyHours = proposedHours + (decimal)intervals.Where(i => i.Row.Date == shiftDate).Sum(i => (i.End - i.Start).TotalHours);
        var weeklyHours = proposedHours + (decimal)intervals.Where(i => i.Row.Date >= weekStart && i.Row.Date < weekEnd).Sum(i => (i.End - i.Start).TotalHours);

        var employeeCode = employeeId.ToString(CultureInfo.InvariantCulture);
        var noAgreementAnchor = proposedStart.AddDays(-30);
        // SchedulingTemplateDeviationRule.TryReadCells exige {employeeId,date,cell,shiftCode} por celda
        // - no {cell,expected}/{cell,proposed} como se enviaba antes. Ese desajuste de forma hacia que
        // I9-R07 saliera BLOCKED por INVALID_INPUT siempre que si habia plantilla real, nunca llegaba a
        // comparar de verdad la secuencia esperada contra la propuesta.
        var shiftDateCode = shiftDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedCells = expectedShiftCode is null ? Array.Empty<object>() : new object[]
        { new { employeeId = employeeCode, date = shiftDateCode, cell = "DEFAULT", shiftCode = expectedShiftCode } };
        var proposedCells = expectedShiftCode is null ? Array.Empty<object>() : new object[]
        { new { employeeId = employeeCode, date = shiftDateCode, cell = "DEFAULT", shiftCode = proposedShiftCode } };

        // Los evaluadores de reglas exigen timestamps ISO-8601 con offset explicito (regex
        // ^...(?:Z|[+-]\d{2}:\d{2})$ en cada archivo de regla). Los timestamps calculados aqui son
        // ingenuos (fecha+hora sin zona); se fija -05:00 (Colombia) como convencion, igual que ya usan
        // los fixtures de prueba existentes (scripts/dev/Verify-SgSuperAppI9MvpIntegration.ps1).
        static string FormatTimestamp(DateTime value) =>
            new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.FromHours(-5))
                .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        var facts = new
        {
            assignmentId = $"CAND-{employeeCode}",
            scheduleVersionId = "GENERATION",
            employeeId = employeeCode,
            shiftId = $"REQ-{shiftDate:yyyyMMdd}-{destinationPositionCode}",
            dailyHours,
            weeklyHours,
            // 2026-09-03: Legal confirmo que el acuerdo escrito para superar la jornada ordinaria queda
            // otorgado por defecto al firmar el contrato de todo guarda - no es un dato por verificar
            // caso a caso, es una clausula estandar. Antes se enviaba false por no tener ninguna fuente
            // real; ahora true es la fuente real confirmada, no un valor asumido para desbloquear nada.
            writtenAgreement = true,
            previousShiftEnd = FormatTimestamp(previous?.End ?? noAgreementAnchor),
            proposedShiftStart = FormatTimestamp(proposedStart),
            proposedShiftEnd = FormatTimestamp(proposedEnd),
            positionCode = destinationPositionCode,
            shiftStart = FormatTimestamp(proposedStart),
            shiftEnd = FormatTimestamp(proposedEnd),
            existingIntervals = intervals.Select(i => new
            {
                employeeId = employeeCode,
                status = i.Row.VersionStatus is "APROBADA" or "PUBLICADA" ? "APPROVED" : "DRAFT",
                start = FormatTimestamp(i.Start),
                end = FormatTimestamp(i.End)
            }).ToArray(),
            previousAssignmentId = previous is null ? $"NONE-{employeeCode}" : $"PREV-{employeeCode}",
            originPositionCode = previous?.Row.PositionCode ?? destinationPositionCode,
            destinationPositionCode,
            previousShiftStart = FormatTimestamp(previous is null ? noAgreementAnchor.AddHours(-8) : previous.Start),
            noveltyEvaluations = Array.Empty<object>(),
            requirementEvaluations = Array.Empty<object>(),
            templateCode = templateCode ?? "SIN-PLANTILLA",
            templateVersion = (templateVersion ?? 0).ToString(CultureInfo.InvariantCulture),
            anchorDate = (anchorDate ?? shiftDate).ToString("yyyy-MM-dd"),
            expectedCells,
            proposedCells
        };
        return JsonDocument.Parse(JsonSerializer.Serialize(facts)).RootElement;
    }

    public Task<ScheduleWorkflowResponse?> GetScheduleVersionAsync(long id, CancellationToken ct=default) => QueryScheduleAsync("sv.id=@id",id,null,ct);
    public Task<ScheduleWorkflowResponse?> GetScheduleByProjectPeriodAsync(long projectId, DateOnly period, CancellationToken ct=default) => QueryScheduleAsync("s.project_id=@id and s.period_start=@period order by sv.version_number desc limit 1",projectId,period,ct);

    public async Task<ScheduleWorkflowResponse> UpdateScheduleAssignmentAsync(long versionId,long assignmentId,UpdateScheduleAssignmentRequest request,long actorId,string actor,CancellationToken ct=default)
    {
        var status=request.Status.Trim().ToUpperInvariant();
        await using var cn=new NpgsqlConnection(_connectionString); await cn.OpenAsync(ct); await using var tx=await cn.BeginTransactionAsync(ct);
        await RequireScheduleStateAsync(cn,tx,versionId,request.ExpectedVersion,"PROPUESTA",ct);
        // Counted before the edit lands, because afterwards every one of them is superseded.
        var superseded=await CountStandingAssignmentDecisionsAsync(cn,tx,versionId,assignmentId,ct);
        await using (var cmd=new NpgsqlCommand("update schedule_assignments set employee_id=@e,status=@s,reasons=@r::jsonb,updated_at=now() where id=@id and schedule_version_id=@v",cn,tx))
        { cmd.Parameters.Add("e",NpgsqlDbType.Bigint).Value=request.EmployeeId.HasValue?request.EmployeeId.Value:DBNull.Value; cmd.Parameters.AddWithValue("s",status); cmd.Parameters.AddWithValue("r",JsonSerializer.Serialize(request.Reasons??Array.Empty<string>())); cmd.Parameters.AddWithValue("id",assignmentId); cmd.Parameters.AddWithValue("v",versionId); if(await cmd.ExecuteNonQueryAsync(ct)!=1) throw new KeyNotFoundException("La asignacion no existe."); }
        await RefreshScheduleMetricsAsync(cn,tx,versionId,ct);
        await InsertAuditLogAsync(cn,tx,actorId,actor,"SCHEDULE_ASSIGNMENT_REVALIDATED","SCHEDULE_VERSION",versionId.ToString(),"jsonb_build_object('assignmentId',@id,'status',@status,'supersededDecisions',@superseded)",c=>{c.Parameters.AddWithValue("id",assignmentId);c.Parameters.AddWithValue("status",status);c.Parameters.AddWithValue("superseded",superseded);},ct);
        await tx.CommitAsync(ct); return (await GetScheduleVersionAsync(versionId,ct))!;
    }

    public async Task<ScheduleWorkflowResponse> CreateScheduleExceptionAsync(long versionId,CreateScheduleExceptionRequest request,DateOnly resolutionDate,long actorId,string actor,CancellationToken ct=default)
    {
        await using var cn=new NpgsqlConnection(_connectionString); await cn.OpenAsync(ct); await using var tx=await cn.BeginTransactionAsync(ct);
        await RequireScheduleStateAsync(cn,tx,versionId,request.ExpectedVersion,"PROPUESTA",ct);
        string ruleCode,scopeHash,outcome; bool exceptionAllowed,superseded; long? evaluatedAssignment; string factsJson,catalogJson;
        const string evaluationSql=@"select e.rule_code,e.scope_hash,e.outcome,e.exception_allowed,e.assignment_id,
e.facts_snapshot::text,pe.catalog_snapshot::text,coalesce(a.updated_at>e.evaluated_at,false)
from scheduling_rule_evaluations e
left join schedule_assignments a on a.id=e.assignment_id
join scheduling_rule_profiles rp on rp.id=e.rule_profile_id and rp.origin='SIMULATED' and rp.environment_scope='MVP_TEST'
join scheduling_rule_profile_entries pe on pe.rule_profile_id=e.rule_profile_id and pe.rule_code=e.rule_code
join schedule_versions sv on sv.id=e.schedule_version_id and sv.simulated=true and sv.rule_profile_id=rp.id
where e.id=@evaluation and e.schedule_version_id=@version for share of e";
        await using(var evaluation=new NpgsqlCommand(evaluationSql,cn,tx))
        {
            evaluation.Parameters.AddWithValue("evaluation",request.EvaluationId);evaluation.Parameters.AddWithValue("version",versionId);
            await using var rd=await evaluation.ExecuteReaderAsync(ct);
            if(!await rd.ReadAsync(ct))throw new KeyNotFoundException("La evaluacion MVP_TEST no pertenece a la propuesta simulada.");
            ruleCode=rd.GetString(0);scopeHash=rd.GetString(1);outcome=rd.GetString(2);exceptionAllowed=rd.GetBoolean(3);
            evaluatedAssignment=rd.IsDBNull(4)?null:rd.GetInt64(4);factsJson=rd.GetString(5);catalogJson=rd.GetString(6);superseded=rd.GetBoolean(7);
        }
        if(!string.Equals(scopeHash,(request.ScopeHash??string.Empty).Trim(),StringComparison.Ordinal))
            throw new SchedulingScopeHashMismatchException();
        // The assignment was edited after this evaluation, so it describes facts that no longer
        // hold. Re-evaluating the edited assignment yields a fresh evaluation, and that is what
        // a decision must bind to; this one can no longer receive any.
        if(superseded)
            throw new InvalidOperationException("La evaluacion quedo obsoleta por una edicion posterior; se debe reevaluar la asignacion.");
        if(!string.Equals(ruleCode,request.RuleCode.Trim(),StringComparison.Ordinal) || outcome!="EXCEPTION_REQUIRED" ||
           (ruleCode!="I9-R06" && !exceptionAllowed))
            throw new InvalidOperationException("La evaluacion no admite la excepcion solicitada.");
        if(request.AssignmentId!=evaluatedAssignment)throw new InvalidOperationException("La excepcion no coincide con la asignacion evaluada.");
        if(!CatalogAllowsMotive(catalogJson,request.MotiveCode.Trim()))throw new InvalidOperationException("El motivo no pertenece al catalogo versionado de la regla.");
        if(ruleCode=="I9-R06" && !await HasPersistedHrValidationsAsync(cn,tx,request.EvaluationId,factsJson,ct))throw new InvalidOperationException("R06 exige validacion persistida de Talento Humano ligada a cada evidencia.");
        const string insertSql=@"insert into schedule_exceptions(schedule_version_id,assignment_id,exception_type,reason,responsible,evaluation_id,rule_code,scope_hash,motive_code,decision,decided_by,decided_at,decision_detail)
values(@v,@a,'RULE_EXCEPTION',@r,@p,@evaluation,@rule,@scope,@motive,'APPROVED',@actor,now(),jsonb_build_object('resolutionDate',@date,'source','PERSISTED_MVP_TEST_EVALUATION'))
on conflict on constraint uq_schedule_exceptions_evaluation_rule_scope_motive do nothing";
        try
        {
            await using var cmd=new NpgsqlCommand(insertSql,cn,tx);
            cmd.Parameters.AddWithValue("v",versionId);cmd.Parameters.Add("a",NpgsqlDbType.Bigint).Value=request.AssignmentId.HasValue?request.AssignmentId.Value:DBNull.Value;cmd.Parameters.AddWithValue("r",request.Reason.Trim());cmd.Parameters.AddWithValue("p",request.Responsible.Trim());cmd.Parameters.AddWithValue("evaluation",request.EvaluationId);cmd.Parameters.AddWithValue("rule",ruleCode);cmd.Parameters.AddWithValue("scope",scopeHash);cmd.Parameters.AddWithValue("motive",request.MotiveCode.Trim());cmd.Parameters.AddWithValue("actor",actor);cmd.Parameters.AddWithValue("date",resolutionDate.ToString("yyyy-MM-dd"));
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Ya existe una decision para la misma evaluacion, regla, alcance y motivo.");
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.UniqueViolation && ex.ConstraintName=="uq_schedule_exceptions_evaluation_rule_scope_motive")
        {
            throw new InvalidOperationException("Ya existe una decision para la misma evaluacion, regla, alcance y motivo.",ex);
        }
        await RefreshScheduleMetricsAsync(cn,tx,versionId,ct);
        await InsertAuditLogAsync(cn,tx,actorId,actor,"SCHEDULE_RULE_EXCEPTION_APPROVED","SCHEDULE_VERSION",versionId.ToString(),"jsonb_build_object('evaluationId',@evaluation,'ruleCode',@rule,'scopeHash',@scope,'motiveCode',@motive,'resolutionDate',@date,'environment','MVP_TEST')",c=>{c.Parameters.AddWithValue("evaluation",request.EvaluationId);c.Parameters.AddWithValue("rule",ruleCode);c.Parameters.AddWithValue("scope",scopeHash);c.Parameters.AddWithValue("motive",request.MotiveCode.Trim());c.Parameters.AddWithValue("date",resolutionDate.ToString("yyyy-MM-dd"));},ct);
        await tx.CommitAsync(ct); return (await GetScheduleVersionAsync(versionId,ct))!;
    }

    public async Task<bool> AuditScheduleExceptionDenialAsync(long versionId,long actorId,string actor,CancellationToken ct=default)
    {
        await using var cn=new NpgsqlConnection(_connectionString);await cn.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand(@"insert into audit_log(actor_user_id,actor_username,event_type,entity_type,entity_id,result,detail)
select @actorId,@actor,'SCHEDULE_RULE_EXCEPTION_DENIED','SCHEDULE_VERSION',@entity,'DENIED',jsonb_build_object('action','APPROVE_EXCEPTION','environment','MVP_TEST')
where exists(select 1 from schedule_versions sv join scheduling_rule_profiles rp on rp.id=sv.rule_profile_id where sv.id=@version and sv.simulated=true and rp.origin='SIMULATED' and rp.environment_scope='MVP_TEST')",cn);
        cmd.Parameters.AddWithValue("actorId",actorId);cmd.Parameters.AddWithValue("actor",actor);cmd.Parameters.AddWithValue("entity",versionId.ToString(System.Globalization.CultureInfo.InvariantCulture));cmd.Parameters.AddWithValue("version",versionId);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    private static bool CatalogAllowsMotive(string catalogJson,string motiveCode)
    { using var d=JsonDocument.Parse(catalogJson);return d.RootElement.TryGetProperty("approvedMotiveCodes",out var a)&&a.ValueKind==JsonValueKind.Array&&a.EnumerateArray().Any(x=>x.ValueKind==JsonValueKind.String&&string.Equals(x.GetString(),motiveCode,StringComparison.Ordinal)); }

    private static async Task<bool> HasPersistedHrValidationsAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,long evaluationId,string factsJson,CancellationToken cancellationToken)
    {
        using var document=JsonDocument.Parse(factsJson);if(!document.RootElement.TryGetProperty("requirementEvaluations",out var evaluations)||evaluations.ValueKind!=JsonValueKind.Array||evaluations.GetArrayLength()==0)return false;
        var evidenceIds=evaluations.EnumerateArray().Select(item=>item.TryGetProperty("evidenceId",out var id)&&id.ValueKind==JsonValueKind.String?id.GetString():null).Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if(evidenceIds.Length!=evaluations.GetArrayLength())return false;
        await using var command=new NpgsqlCommand("SELECT count(DISTINCT evidence_id) FROM scheduling_rule_hr_validations WHERE evaluation_id=@evaluation AND rule_code='I9-R06' AND status='VALIDATED' AND evidence_id=ANY(@evidence)",connection,transaction);command.Parameters.AddWithValue("evaluation",evaluationId);command.Parameters.AddWithValue("evidence",evidenceIds!);return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken),System.Globalization.CultureInfo.InvariantCulture)==evidenceIds.Length;
    }

    // What the transition gate actually verified, carried into the audit trail so a reader can tell
    // which versioned profile backed the decision and that it was a simulated MVP_TEST run.
    private sealed record SchedulingTransitionEvidence(
        bool Simulated,long RuleProfileId,long RuleProfileVersion,long Evaluations,long DecidedExceptions);

    // Approving or publishing is the moment a proposal stops being a proposal, so by then every
    // rule must have been decided. This mirrors SchedulingRuleEvaluationSummary.CanApproveOrPublish
    // over what is actually persisted: only COMPLIANT and NOT_APPLICABLE pass on their own, an
    // EXCEPTION_REQUIRED needs an approved decision bound to its exact evaluation, rule and scope,
    // and BLOCKED or WARNING never pass - an unverified rule accredits nothing.
    //
    // Three things this gate learned the hard way. First, it judges only the CURRENT verdict for each
    // subject, not the whole table: scheduling_rule_evaluations is append-only, so re-evaluating a
    // corrected schedule adds a row rather than replacing one, and aggregating the history would
    // leave an old BLOCKED - or an evaluation the edit outran - condemning the version for ever,
    // with the refusal telling the operator to do exactly what they had already done. Second, it
    // counts assignments, not only evaluations: an assignment nothing ever evaluated is invisible to
    // any aggregate over the evaluation rows, and a version-level verdict must not be read as
    // vouching for guards it never looked at. That is the unknown this module refuses to presume on.
    //
    // Third, a BLOCKED is not cleared by re-asserting facts. Every verdict is computed from facts the
    // caller supplies, so if the newest evaluation simply replaced the previous one, whoever wanted
    // the approval could post a clean fact set and walk a recorded hard block out of the way with no
    // second authority involved - which an independent review demonstrated end to end. A block
    // therefore stands until the assignment it was decided on is edited after it; only then does a
    // later evaluation describe something that actually changed. Recovery stays possible, and it
    // costs an edit that is itself permissioned and audited. A version-level block has no assignment
    // to edit and so cannot be cleared this way at all, which is the fail-closed side of the trade.
    //
    // I9-R06 is admitted into `decided` with exception_allowed false because
    // CreateScheduleExceptionAsync deliberately carves it out: its evidence is validated by Talento
    // Humano rather than by the requesting actor, so the flag is never set on that path. Without the
    // carve-out an approved R06 decision could never satisfy the gate.
    //
    // Fourth (2026-09-05, added once real batch generation started producing hundreds of these): an
    // evaluation with no assignment_id is pre-decision scratch data from ranking a shift's candidate
    // pool, not a verdict about anyone's real assignment - EvaluateCandidatesForRequiredShiftsAsync
    // persists one for every candidate considered, win or lose, so the engine can judge eligibility
    // before any assignment exists. `current` (which feeds `pending`/`decided`/`unevaluated`) drops
    // these entirely: grouping them the way bound evaluations are grouped would collapse an entire
    // version's worth of them - every rejected candidate, across every shift - into one arbitrary row
    // per rule, and a pending EXCEPTION_REQUIRED among them would demand a decision for guards nobody
    // assigned. Only a verdict re-persisted bound to the real schedule_assignments.id it belongs to
    // (which the generation flow does immediately after picking a winner) satisfies `current` here.
    // The standalone `blocked` count deliberately keeps reading every row regardless of binding: a
    // version-level BLOCKED with no assignment_id is a real, already-tested case (a block that
    // predates any assignment existing at all) and must still condemn the version - that is the
    // existing fail-closed behavior the third point above describes, unrelated to the scratch rows
    // this point is about. `total` (the RULE_EVALUATION_MISSING check) reads the same unrestricted
    // way, for the identical reason: a version can be blocked before it has a single assignment, and
    // that must not read as "nothing was ever evaluated". VACANTE rows never get a bound verdict
    // either way - there is no selected candidate whose compliance needs certifying - so
    // `unevaluated` only requires one of ASIGNADA rows; a vacancy's real reasons already live in
    // schedule_assignments.reasons, not a bound verdict.
    private static async Task<SchedulingTransitionEvidence> RequireEveryRuleDecidedAsync(
        NpgsqlConnection cn,NpgsqlTransaction tx,long versionId,CancellationToken ct)
    {
        const string sql=@"with current as (
  select distinct on (e.assignment_id,e.rule_code)
         e.id,e.assignment_id,e.rule_code,e.scope_hash,e.outcome,e.exception_allowed,e.evaluated_at
  from scheduling_rule_evaluations e
  where e.schedule_version_id=@version and e.assignment_id is not null
  order by e.assignment_id,e.rule_code,e.evaluated_at desc,e.id desc),
decided as (
  select c.id from current c
  where c.outcome='EXCEPTION_REQUIRED' and (c.exception_allowed or c.rule_code='I9-R06') and exists(
    select 1 from schedule_exceptions x
    where x.evaluation_id=c.id and x.rule_code=c.rule_code and x.scope_hash=c.scope_hash
      and x.decision='APPROVED'))
select sv.simulated,coalesce(sv.rule_profile_id,0),coalesce(sv.rule_profile_version,0),
(select count(*) from scheduling_rule_evaluations e3 where e3.schedule_version_id=sv.id),
(select count(*) from current c join schedule_assignments a on a.id=c.assignment_id
   where a.updated_at>c.evaluated_at),
(select count(*) from scheduling_rule_evaluations b
   left join schedule_assignments ba on ba.id=b.assignment_id
 where b.schedule_version_id=sv.id and b.outcome='BLOCKED'
   and coalesce(ba.updated_at<=b.evaluated_at,true)),
(select count(*) from current c where c.outcome='WARNING'),
(select count(*) from current c where c.outcome='EXCEPTION_REQUIRED' and c.id not in(select id from decided)),
(select count(*) from decided),
(select count(*) from schedule_assignments a where a.schedule_version_id=sv.id and a.status='ASIGNADA'
   and not exists(select 1 from current c where c.assignment_id=a.id))
from schedule_versions sv where sv.id=@version";
        bool simulated; long profileId,profileVersion,total,superseded,blocked,unverified,pending,decided,unevaluated;
        await using(var cmd=new NpgsqlCommand(sql,cn,tx))
        {
            cmd.Parameters.AddWithValue("version",versionId);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            if(!await rd.ReadAsync(ct))throw new KeyNotFoundException("La version de programacion no existe.");
            simulated=rd.GetBoolean(0);profileId=rd.GetInt64(1);profileVersion=rd.GetInt32(2);
            total=rd.GetInt64(3);superseded=rd.GetInt64(4);blocked=rd.GetInt64(5);unverified=rd.GetInt64(6);
            pending=rd.GetInt64(7);decided=rd.GetInt64(8);unevaluated=rd.GetInt64(9);
        }
        // A version that carries no rule profile never entered the versioned-rule regime and is left
        // to the workflow it was built under. The test is the profile, not the simulated mark: the
        // schema admits rule_profile_id with simulated=false, and keying on the mark would let such
        // a version walk past the gate untouched.
        if(profileId==0&&total==0)return new SchedulingTransitionEvidence(false,0,0,0,0);
        if(total==0)
            throw new SchedulingRuleGateException("RULE_EVALUATION_MISSING","La version no tiene evaluacion de reglas persistida; no se presume cumplimiento.");
        if(unevaluated>0)
            throw new SchedulingRuleGateException("RULE_ASSIGNMENT_UNEVALUATED","Hay asignaciones que ninguna regla ha evaluado; no se presume cumplimiento sobre ellas.");
        if(superseded>0)
            throw new SchedulingRuleGateException("RULE_EVALUATION_SUPERSEDED","Hay asignaciones editadas despues de su evaluacion vigente; se deben reevaluar antes de aprobar o publicar.");
        if(blocked>0)
            throw new SchedulingRuleGateException("RULE_BLOCKED","Hay reglas bloqueadas; no se puede aprobar ni publicar.");
        if(unverified>0)
            throw new SchedulingRuleGateException("RULE_UNVERIFIED","Hay reglas sin verificar; una regla sin verificar no acredita nada.");
        if(pending>0)
            throw new SchedulingRuleGateException("RULE_EXCEPTION_REQUIRED","Hay excepciones requeridas sin decision aprobada; no se puede aprobar ni publicar.");
        return new SchedulingTransitionEvidence(simulated,profileId,profileVersion,total,decided);
    }

    public Task<ScheduleWorkflowResponse> ApproveScheduleAsync(long id,int expected,long actorId,string actor,CancellationToken ct=default)=>TransitionScheduleAsync(id,expected,"PROPUESTA","APROBADA","SCHEDULE_APPROVED",actorId,actor,ct);
    public Task<ScheduleWorkflowResponse> PublishScheduleAsync(long id,int expected,long actorId,string actor,CancellationToken ct=default)=>TransitionScheduleAsync(id,expected,"APROBADA","PUBLICADA","SCHEDULE_PUBLISHED",actorId,actor,ct);

    public async Task<IReadOnlyList<ScheduleAuditResponse>> GetScheduleAuditAsync(long id,CancellationToken ct=default)
    { var items=new List<ScheduleAuditResponse>();await using var cn=new NpgsqlConnection(_connectionString);await cn.OpenAsync(ct);await using var cmd=new NpgsqlCommand("select id,event_type,actor_username,created_at,detail::text from audit_log where entity_type='SCHEDULE_VERSION' and entity_id=@id order by id",cn);cmd.Parameters.AddWithValue("id",id.ToString());await using var rd=await cmd.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))items.Add(new(rd.GetInt64(0),rd.GetString(1),rd.GetString(2),rd.GetFieldValue<DateTime>(3).ToString("O"),rd.GetString(4)));return items; }

    public async Task<ScheduleReplanningResponse> ReplanScheduleAsync(long versionId,ScheduleReplanningRequest request,SchedulingRecommendationEngine engine,long actorId,string actor,CancellationToken ct=default)
    {
        var modes=(request.Modes??Array.Empty<string>()).Select(x=>x.Trim().ToUpperInvariant()).Distinct().OrderBy(x=>x).ToArray();
        await using var cn=new NpgsqlConnection(_connectionString);await cn.OpenAsync(ct);await using var tx=await cn.BeginTransactionAsync(ct);
        int assignments,vacancies,exceptions,pendingProposals;
        await using(var cmd=new NpgsqlCommand("select count(*)::int,(count(*) filter(where a.status='VACANTE'))::int,(select count(*)::int from schedule_exceptions x where x.schedule_version_id=@id and not "+SupersededDecisionPredicate+"),(select count(*)::int from schedule_versions p where p.schedule_id=v.schedule_id and p.status='PROPUESTA') from schedule_versions v left join schedule_assignments a on a.schedule_version_id=v.id where v.id=@id and v.status='PUBLICADA' group by v.id",cn,tx))
        {cmd.Parameters.AddWithValue("id",versionId);await using var rd=await cmd.ExecuteReaderAsync(ct);if(!await rd.ReadAsync(ct))throw new InvalidOperationException("La reprogramacion requiere una version publicada.");assignments=rd.GetInt32(0);vacancies=rd.GetInt32(1);exceptions=rd.GetInt32(2);pendingProposals=rd.GetInt32(3);}
        var result=engine.Replan(versionId,request.TriggerType,request.TriggerId,modes,assignments,vacancies,exceptions);var json=JsonSerializer.Serialize(result);var modesJson=JsonSerializer.Serialize(modes);
        await using(var cmd=new NpgsqlCommand("insert into schedule_replanning_runs(schedule_version_id,trigger_type,trigger_id,modes,result_snapshot,created_by) values(@v,@t,@i,@m::jsonb,@r::jsonb,@a) on conflict(schedule_version_id,trigger_type,trigger_id,modes) do nothing",cn,tx)){cmd.Parameters.AddWithValue("v",versionId);cmd.Parameters.AddWithValue("t",result.TriggerType);cmd.Parameters.AddWithValue("i",result.TriggerId);cmd.Parameters.AddWithValue("m",modesJson);cmd.Parameters.AddWithValue("r",json);cmd.Parameters.AddWithValue("a",actor);await cmd.ExecuteNonQueryAsync(ct);}
        var notifications=new List<(string,string)>();if(vacancies>0)notifications.Add(("CRITICAL_VACANCY","Vacante critica en programacion"));if(exceptions>0)notifications.Add(("EXPIRING_EXCEPTION","Excepcion proxima a vencer"));if(pendingProposals>0)notifications.Add(("PENDING_PROPOSAL","Propuesta pendiente de aprobacion"));notifications.Add(("PUBLISHED_CHANGE","Novedad sobre programacion publicada"));
        foreach(var n in notifications){await using var cmd=new NpgsqlCommand("insert into notification_items(target_type,target_key,title,body,status,source_module,deduplication_key) values('ROLE','OPERACIONES',@title,@body,'UNREAD','SCHEDULING',@key) on conflict(deduplication_key) where deduplication_key is not null do nothing",cn,tx);cmd.Parameters.AddWithValue("title",n.Item2);cmd.Parameters.AddWithValue("body",$"Version {versionId}; novedad {result.TriggerType}:{result.TriggerId}.");cmd.Parameters.AddWithValue("key",$"SCHEDULING:{versionId}:{result.TriggerType}:{result.TriggerId}:{n.Item1}");await cmd.ExecuteNonQueryAsync(ct);}
        await InsertAuditLogAsync(cn,tx,actorId,actor,"SCHEDULE_REPLANNED","SCHEDULE_VERSION",versionId.ToString(),"jsonb_build_object('triggerType',@type,'triggerId',@trigger)",c=>{c.Parameters.AddWithValue("type",result.TriggerType);c.Parameters.AddWithValue("trigger",result.TriggerId);},ct);await tx.CommitAsync(ct);return result;
    }

    private async Task<ScheduleWorkflowResponse> TransitionScheduleAsync(long id,int expected,string from,string to,string eventType,long actorId,string actor,CancellationToken ct)
    { await using var cn=new NpgsqlConnection(_connectionString);await cn.OpenAsync(ct);await using var tx=await cn.BeginTransactionAsync(ct);var current=await RequireScheduleStateAsync(cn,tx,id,expected,from,ct);var evidence=await RequireEveryRuleDecidedAsync(cn,tx,id,ct);if(to=="PUBLICADA"){await using var replace=new NpgsqlCommand("update schedule_versions set status='REEMPLAZADA' where schedule_id=@s and status='PUBLICADA'",cn,tx);replace.Parameters.AddWithValue("s",current.ScheduleId);await replace.ExecuteNonQueryAsync(ct);}var sql=to=="APROBADA"?"update schedule_versions set status='APROBADA',approved_by=@a,approved_at=now() where id=@id":"update schedule_versions set status='PUBLICADA',published_by=@a,published_at=now() where id=@id";await using(var cmd=new NpgsqlCommand(sql,cn,tx)){cmd.Parameters.AddWithValue("a",actor);cmd.Parameters.AddWithValue("id",id);await cmd.ExecuteNonQueryAsync(ct);}var self=to=="PUBLICADA"&&current.CreatedBy==actor&&current.ApprovedBy==actor;await InsertAuditLogAsync(cn,tx,actorId,actor,eventType,"SCHEDULE_VERSION",id.ToString(),"jsonb_build_object('from',@from,'to',@to,'selfManaged',@self,'simulated',@simulated,'ruleProfileId',@profile,'ruleProfileVersion',@profileVersion,'evaluations',@evaluations,'decidedExceptions',@decided)",c=>{c.Parameters.AddWithValue("from",from);c.Parameters.AddWithValue("to",to);c.Parameters.AddWithValue("self",self);c.Parameters.AddWithValue("simulated",evidence.Simulated);c.Parameters.AddWithValue("profile",evidence.RuleProfileId);c.Parameters.AddWithValue("profileVersion",evidence.RuleProfileVersion);c.Parameters.AddWithValue("evaluations",evidence.Evaluations);c.Parameters.AddWithValue("decided",evidence.DecidedExceptions);},ct);await tx.CommitAsync(ct);return(await GetScheduleVersionAsync(id,ct))!; }

    private async Task<ScheduleWorkflowResponse> RequireScheduleStateAsync(NpgsqlConnection cn,NpgsqlTransaction tx,long id,int expected,string status,CancellationToken ct)
    { await using var cmd=new NpgsqlCommand("select sv.id,sv.schedule_id,s.project_id,sv.version_number,sv.status,s.period_start,s.period_end,sv.coverage_percent,sv.vacancy_count,sv.exception_count,coalesce((sv.source_snapshot->>'acceptedVacancy')::boolean,false),sv.created_by,sv.approved_by,sv.published_by from schedule_versions sv join schedules s on s.id=sv.schedule_id where sv.id=@id for update of sv",cn,tx);cmd.Parameters.AddWithValue("id",id);await using var rd=await cmd.ExecuteReaderAsync(ct);if(!await rd.ReadAsync(ct))throw new KeyNotFoundException("La propuesta no existe.");var item=ReadScheduleWorkflow(rd);if(item.VersionNumber!=expected)throw new DBConcurrencyException("La version esperada no coincide.");if(item.Status!=status)throw new InvalidOperationException($"La transicion requiere estado {status}.");return item; }

    // Editing an assignment changes the facts the rules were decided on, so a fresh evaluation
    // would derive a different scopeHash and the persisted one no longer describes this shift.
    // Both scheduling_rule_evaluations and rule-bound schedule_exceptions are append-only by
    // trigger: an approval that happened is a historical fact and is never rewritten. Staleness
    // is therefore derived, not stored - an evaluation is superseded exactly when its assignment
    // was touched after it was evaluated. That single predicate is what stops a superseded
    // decision from counting in the summary and from admitting a new one.
    private const string SupersededDecisionPredicate=
        "exists(select 1 from scheduling_rule_evaluations e join schedule_assignments a on a.id=e.assignment_id "+
        "where e.id=x.evaluation_id and a.updated_at>e.evaluated_at)";

    private static async Task<int> CountStandingAssignmentDecisionsAsync(
        NpgsqlConnection cn,NpgsqlTransaction tx,long versionId,long assignmentId,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(@"select count(*) from schedule_exceptions x
join scheduling_rule_evaluations e on e.id=x.evaluation_id
join schedule_assignments a on a.id=e.assignment_id
where x.schedule_version_id=@version and e.assignment_id=@assignment and a.updated_at<=e.evaluated_at",cn,tx);
        cmd.Parameters.AddWithValue("version",versionId);cmd.Parameters.AddWithValue("assignment",assignmentId);
        return (int)(long)(await cmd.ExecuteScalarAsync(ct)??0L);
    }

    private async Task RefreshScheduleMetricsAsync(NpgsqlConnection cn,NpgsqlTransaction tx,long id,CancellationToken ct)
    { await using var cmd=new NpgsqlCommand("update schedule_versions sv set vacancy_count=(select count(*) from schedule_assignments where schedule_version_id=sv.id and status='VACANTE'),exception_count=(select count(*) from schedule_exceptions x where x.schedule_version_id=sv.id and not "+SupersededDecisionPredicate+"),coverage_percent=coalesce((select round(100.0*count(*) filter(where status='ASIGNADA')/nullif(count(*),0),2) from schedule_assignments where schedule_version_id=sv.id),0) where sv.id=@id",cn,tx);cmd.Parameters.AddWithValue("id",id);await cmd.ExecuteNonQueryAsync(ct); }

    private async Task<ScheduleWorkflowResponse?> QueryScheduleAsync(string filter,long id,DateOnly? period,CancellationToken ct)
    {
        await using var cn=new NpgsqlConnection(_connectionString);await cn.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand($"select sv.id,sv.schedule_id,s.project_id,sv.version_number,sv.status,s.period_start,s.period_end,sv.coverage_percent,sv.vacancy_count,sv.exception_count,coalesce((sv.source_snapshot->>'acceptedVacancy')::boolean,false),sv.created_by,sv.approved_by,sv.published_by from schedule_versions sv join schedules s on s.id=sv.schedule_id where {filter}",cn);
        cmd.Parameters.AddWithValue("id",id);if(period.HasValue)cmd.Parameters.AddWithValue("period",period.Value);
        ScheduleWorkflowResponse? workflow;
        await using (var rd=await cmd.ExecuteReaderAsync(ct)) { workflow = await rd.ReadAsync(ct) ? ReadScheduleWorkflow(rd) : null; }
        if (workflow is null) return null;
        var assignments = await LoadScheduleAssignmentsAsync(cn, workflow.VersionId, ct);
        var exceptions = await LoadScheduleExceptionsAsync(cn, workflow.VersionId, ct);
        return workflow with { Assignments = assignments, Exceptions = exceptions };
    }
    private static ScheduleWorkflowResponse ReadScheduleWorkflow(NpgsqlDataReader r){var created=r.GetString(11);var approved=r.IsDBNull(12)?null:r.GetString(12);var published=r.IsDBNull(13)?null:r.GetString(13);return new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetString(4),r.GetFieldValue<DateOnly>(5).ToString("yyyy-MM-dd"),r.GetFieldValue<DateOnly>(6).ToString("yyyy-MM-dd"),r.GetDecimal(7),r.GetInt32(8),r.GetInt32(9),r.GetBoolean(10),created,approved,published,published is not null&&created==approved&&approved==published,Array.Empty<ScheduleAssignmentResponse>(),Array.Empty<ScheduleExceptionResponse>());}

    // A required shift's D/N label is a display convenience, not a legal threshold: it just tells the
    // reader which side of midnight the shift starts on, the same convention the pilot's own fixtures
    // use (08:00-20:00 for D, 20:00-08:00 for N). No rule or export path in this codebase derives it
    // today, so this is the first place that needs to, and it must never be confused with a rule verdict.
    private static string DeriveShiftCode(TimeOnly startsAt, TimeOnly endsAt) => startsAt < endsAt ? "D" : "N";

    private static async Task<IReadOnlyList<ScheduleAssignmentResponse>> LoadScheduleAssignmentsAsync(NpgsqlConnection cn, long versionId, CancellationToken ct)
    {
        const string sql = @"select sa.id, rs.shift_date, rs.starts_at, rs.ends_at, rs.position_id, sa.employee_id, sa.status, sa.score, sa.reasons, e.full_name
from schedule_assignments sa join required_shifts rs on rs.id = sa.required_shift_id
left join employees e on e.id = sa.employee_id
where sa.schedule_version_id = @id order by rs.shift_date, rs.starts_at, sa.employee_id";
        await using var cmd = new NpgsqlCommand(sql, cn); cmd.Parameters.AddWithValue("id", versionId);
        var results = new List<ScheduleAssignmentResponse>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var startsAt = rd.GetFieldValue<TimeOnly>(2); var endsAt = rd.GetFieldValue<TimeOnly>(3);
            results.Add(new ScheduleAssignmentResponse(
                rd.GetInt64(0), rd.GetFieldValue<DateOnly>(1).ToString("yyyy-MM-dd"),
                startsAt.ToString("HH:mm"), endsAt.ToString("HH:mm"), rd.GetInt64(4),
                rd.IsDBNull(5) ? null : rd.GetInt64(5), rd.IsDBNull(9) ? null : rd.GetString(9),
                DeriveShiftCode(startsAt, endsAt), rd.GetString(6),
                rd.IsDBNull(7) ? null : rd.GetDecimal(7), ParseReasons(rd.GetString(8))));
        }
        return results;
    }

    // schedule_assignments.reasons has only ever been written as a JSON array of plain explanation
    // strings (SchedulingRecommendationEngine.Generate() and every seed script agree on that shape).
    // The frontend contract wants {code,severity,message}. Rather than rewrite the write path, this
    // wraps a bare string as an informational reason; an already-structured object passes through.
    private static IReadOnlyList<ScheduleReasonResponse> ParseReasons(string reasonsJson)
    {
        using var document = JsonDocument.Parse(reasonsJson);
        var results = new List<ScheduleReasonResponse>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                results.Add(new ScheduleReasonResponse("", "INFORMATIVA", item.GetString() ?? ""));
            else if (item.ValueKind == JsonValueKind.Object)
                results.Add(new ScheduleReasonResponse(
                    item.TryGetProperty("code", out var code) ? code.GetString() ?? "" : "",
                    item.TryGetProperty("severity", out var severity) ? severity.GetString() ?? "INFORMATIVA" : "INFORMATIVA",
                    item.TryGetProperty("message", out var message) ? message.GetString() ?? "" : ""));
        }
        return results;
    }

    private static async Task<IReadOnlyList<ScheduleExceptionResponse>> LoadScheduleExceptionsAsync(NpgsqlConnection cn, long versionId, CancellationToken ct)
    {
        const string sql = @"select id, assignment_id, exception_type, reason, responsible, decision_detail->>'resolutionDate', status, rule_code, scope_hash, motive_code, decision
from schedule_exceptions where schedule_version_id = @id order by id";
        await using var cmd = new NpgsqlCommand(sql, cn); cmd.Parameters.AddWithValue("id", versionId);
        var results = new List<ScheduleExceptionResponse>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            results.Add(new ScheduleExceptionResponse(
                rd.GetInt64(0), rd.IsDBNull(1) ? null : rd.GetInt64(1), rd.GetString(2), rd.GetString(3),
                rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetString(5), rd.GetString(6),
                rd.IsDBNull(7) ? null : rd.GetString(7), rd.IsDBNull(8) ? null : rd.GetString(8),
                rd.IsDBNull(9) ? null : rd.GetString(9), rd.IsDBNull(10) ? null : rd.GetString(10)));
        }
        return results;
    }

    private async Task<bool> UpdateSchedulingConfigurationAsync(string sql, string eventType, string entityType, long id, Action<NpgsqlCommand> addParameters, long actorUserId, string actorUsername, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        addParameters(command);
        var updated = await command.ExecuteScalarAsync(cancellationToken) is not null;
        if (!updated) { await transaction.RollbackAsync(cancellationToken); return false; }
        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, eventType, entityType, id.ToString(), "'{}'::jsonb", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private Task<bool> InactivateSchedulingConfigurationAsync(string table, string eventType, string entityType, long id, long actorUserId, string actorUsername, CancellationToken cancellationToken) =>
        UpdateSchedulingConfigurationAsync($"update {table} set status='INACTIVO',updated_at=now() where id=@id returning id", eventType, entityType, id, _ => { }, actorUserId, actorUsername, cancellationToken);

    private async Task<long> InsertSchedulingConfigurationAsync(
        string insertSql,
        string eventType,
        string entityType,
        Action<NpgsqlCommand> addParameters,
        long actorUserId,
        string actorUsername,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(insertSql, connection, transaction);
        addParameters(command);
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("No fue posible guardar la configuracion I9."));
        await InsertAuditLogAsync(connection, transaction, actorUserId, actorUsername, eventType, entityType,
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), "'{}'::jsonb", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    private static void AddTrainingRequirementTypeParameters(NpgsqlCommand command, UpsertTrainingRequirementTypeRequest request)
    {
        command.Parameters.Add("code", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Code) ? DBNull.Value : request.Code.Trim();
        command.Parameters.AddWithValue("name", request.Name.Trim());
        command.Parameters.AddWithValue("category", request.Category.Trim().ToUpperInvariant());
        command.Parameters.Add("validityDays", NpgsqlDbType.Integer).Value = request.ValidityDays.HasValue ? request.ValidityDays.Value : DBNull.Value;
        command.Parameters.AddWithValue("isServiceRequired", request.IsServiceRequired);
        command.Parameters.Add("notes", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Notes) ? DBNull.Value : request.Notes.Trim();
    }

    private static Action<NpgsqlCommand> AddTrainingRequirementTypeAuditParameters(UpsertTrainingRequirementTypeRequest request)
    {
        return command =>
        {
            command.Parameters.Add("code", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(request.Code) ? DBNull.Value : request.Code.Trim();
            command.Parameters.AddWithValue("name", request.Name.Trim());
            command.Parameters.AddWithValue("category", request.Category.Trim().ToUpperInvariant());
            command.Parameters.Add("validityDays", NpgsqlDbType.Integer).Value = request.ValidityDays.HasValue ? request.ValidityDays.Value : DBNull.Value;
            command.Parameters.AddWithValue("isServiceRequired", request.IsServiceRequired);
        };
    }

    private static async Task InsertAuditLogAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long actorUserId,
        string actorUsername,
        string eventType,
        string entityType,
        string entityId,
        string detailExpressionSql,
        Action<NpgsqlCommand>? addDetailParameters,
        CancellationToken cancellationToken)
    {
        var sql = $@"
            insert into audit_log (actor_user_id, actor_username, event_type, entity_type, entity_id, result, detail)
            values (@actorUserId, @actorUsername, @eventType, @entityType, @entityId, 'SUCCESS', {detailExpressionSql});";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("actorUserId", actorUserId);
        command.Parameters.AddWithValue("actorUsername", actorUsername);
        command.Parameters.AddWithValue("eventType", eventType);
        command.Parameters.AddWithValue("entityType", entityType);
        command.Parameters.AddWithValue("entityId", entityId);
        addDetailParameters?.Invoke(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ServicePositionResponse ReadServicePosition(NpgsqlDataReader reader)
    {
        return new ServicePositionResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.IsDBNull(reader.GetOrdinal("code")) ? null : reader.GetString(reader.GetOrdinal("code")),
            reader.GetString(reader.GetOrdinal("name")),
            reader.IsDBNull(reader.GetOrdinal("client_text")) ? null : reader.GetString(reader.GetOrdinal("client_text")),
            reader.IsDBNull(reader.GetOrdinal("location_text")) ? null : reader.GetString(reader.GetOrdinal("location_text")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes")),
            reader.GetInt32(reader.GetOrdinal("active_assignments_count")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"))));
    }

    private static CertificateSignerResponse ReadCertificateSigner(NpgsqlDataReader reader)
    {
        return new CertificateSignerResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("full_name")),
            reader.GetString(reader.GetOrdinal("job_title")),
            reader.IsDBNull(reader.GetOrdinal("signature_path")) ? null : reader.GetString(reader.GetOrdinal("signature_path")),
            reader.GetDateTime(reader.GetOrdinal("valid_from")).ToString("yyyy-MM-dd"),
            reader.IsDBNull(reader.GetOrdinal("valid_to")) ? null : reader.GetDateTime(reader.GetOrdinal("valid_to")).ToString("yyyy-MM-dd"),
            reader.GetString(reader.GetOrdinal("status")),
            reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"))));
    }

    private static TrainingRequirementTypeResponse ReadTrainingRequirementType(NpgsqlDataReader reader)
    {
        return new TrainingRequirementTypeResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.IsDBNull(reader.GetOrdinal("code")) ? null : reader.GetString(reader.GetOrdinal("code")),
            reader.GetString(reader.GetOrdinal("name")),
            reader.GetString(reader.GetOrdinal("category")),
            reader.IsDBNull(reader.GetOrdinal("validity_days")) ? null : reader.GetInt32(reader.GetOrdinal("validity_days")),
            reader.GetBoolean(reader.GetOrdinal("is_service_required")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"))));
    }

    private async Task<NotificationResponse?> UpdateNotificationWithEventAsync(
        string updateSql,
        long notificationId,
        string username,
        string roleCode,
        string eventType,
        string detailJson,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var updateCommand = new NpgsqlCommand(updateSql, connection, transaction);
        updateCommand.Parameters.AddWithValue("notificationId", notificationId);
        updateCommand.Parameters.AddWithValue("username", username);
        updateCommand.Parameters.AddWithValue("roleCode", roleCode);

        NotificationResponse? notification = null;
        await using (var reader = await updateCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                notification = ReadNotification(reader);
            }
        }

        if (notification is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        const string eventSql = @"
            insert into notification_events (notification_id, actor_username, event_type, detail)
            values (@notificationId, @username, @eventType, @detail::jsonb);";

        await using var eventCommand = new NpgsqlCommand(eventSql, connection, transaction);
        eventCommand.Parameters.AddWithValue("notificationId", notificationId);
        eventCommand.Parameters.AddWithValue("username", username);
        eventCommand.Parameters.AddWithValue("eventType", eventType);
        eventCommand.Parameters.Add("detail", NpgsqlDbType.Jsonb).Value = detailJson;
        await eventCommand.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return notification;
    }

    private static async Task<IReadOnlyList<NotificationResponse>> GetVisibleNotificationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string username,
        string roleCode,
        string? status,
        string? severity,
        string? sourceModule,
        CancellationToken cancellationToken)
    {
        const string sql = @"
            select
                id,
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                created_at,
                read_at,
                archived_at,
                managed_at,
                managed_by
            from notification_items
            where (
                    (target_type = 'USER' and lower(target_key) = lower(@username))
                 or (target_type = 'ROLE' and upper(target_key) = upper(@roleCode))
              )
              and (@status is null or status = @status)
              and (@severity is null or severity = @severity)
              and (@sourceModule is null or source_module = @sourceModule)
            order by created_at desc, id desc;";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("roleCode", roleCode);
        AddNullableTextParameter(command, "status", status);
        AddNullableTextParameter(command, "severity", severity);
        AddNullableTextParameter(command, "sourceModule", sourceModule);

        var items = new List<NotificationResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadNotification(reader));
        }

        return items;
    }

    private static NotificationResponse ReadNotification(NpgsqlDataReader reader)
    {
        return new NotificationResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("target_type")),
            reader.GetString(reader.GetOrdinal("target_key")),
            reader.GetString(reader.GetOrdinal("title")),
            reader.GetString(reader.GetOrdinal("body")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.GetString(reader.GetOrdinal("source_module")),
            reader.GetString(reader.GetOrdinal("severity")),
            reader.GetString(reader.GetOrdinal("source_type")),
            reader.IsDBNull(reader.GetOrdinal("source_id")) ? null : reader.GetString(reader.GetOrdinal("source_id")),
            reader.IsDBNull(reader.GetOrdinal("action_url")) ? null : reader.GetString(reader.GetOrdinal("action_url")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            reader.IsDBNull(reader.GetOrdinal("read_at")) ? null : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("read_at"))),
            reader.IsDBNull(reader.GetOrdinal("archived_at")) ? null : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("archived_at"))),
            reader.IsDBNull(reader.GetOrdinal("managed_at")) ? null : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("managed_at"))),
            reader.IsDBNull(reader.GetOrdinal("managed_by")) ? null : reader.GetString(reader.GetOrdinal("managed_by")));
    }

    private static void AddNullableTextParameter(NpgsqlCommand command, string name, string? value)
    {
        command.Parameters.Add(name, NpgsqlDbType.Text).Value = value is null ? DBNull.Value : value;
    }

    private static TrainingRecordResponse ReadTrainingRecord(NpgsqlDataReader reader)
    {
        var expiresAt = DateOnly.FromDateTime(reader.GetDateTime(reader.GetOrdinal("expires_at")));
        var compliance = TrainingComplianceStatusCalculator.Calculate(expiresAt, DateOnly.FromDateTime(DateTime.Today));

        return new TrainingRecordResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetInt64(reader.GetOrdinal("employee_id")),
            reader.GetInt64(reader.GetOrdinal("requirement_type_id")),
            reader.GetString(reader.GetOrdinal("requirement_type_name")),
            reader.GetString(reader.GetOrdinal("requirement_category")),
            reader.GetDateTime(reader.GetOrdinal("completed_at")).ToString("yyyy-MM-dd"),
            expiresAt.ToString("yyyy-MM-dd"),
            compliance.Status,
            compliance.DaysUntilExpiry,
            reader.IsDBNull(reader.GetOrdinal("support_path")) ? null : reader.GetString(reader.GetOrdinal("support_path")),
            reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.GetString(reader.GetOrdinal("created_by")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"))));
    }

    private static int GetComplianceSeverity(string status)
    {
        return status switch
        {
            "VENCIDO" => 5,
            "CRITICO" => 4,
            "PREVENTIVO" => 3,
            "INFORMATIVO" => 2,
            "AL_DIA" => 1,
            _ => 0
        };
    }

    private static string GetTrainingAlertSeverity(string status)
    {
        return status switch
        {
            "VENCIDO" or "CRITICO" => "CRITICAL",
            "PREVENTIVO" => "WARNING",
            "INFORMATIVO" => "INFO",
            _ => "INFO"
        };
    }

    private static string BuildTrainingAlertBody(TrainingAlertCandidate candidate)
    {
        return candidate.DaysUntilExpiry < 0
            ? $"{candidate.RequirementTypeName} vencio hace {Math.Abs(candidate.DaysUntilExpiry)} dias para {candidate.FullName} ({candidate.IdentificationNumber})."
            : $"{candidate.RequirementTypeName} vence en {candidate.DaysUntilExpiry} dias para {candidate.FullName} ({candidate.IdentificationNumber}).";
    }

    private static async Task<long?> FindActiveNotificationByDedupeKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string dedupeKey, CancellationToken cancellationToken)
    {
        const string sql = @"
            select id
            from notification_items
            where dedupe_key = @dedupeKey
              and status in ('UNREAD', 'READ')
            limit 1;";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("dedupeKey", dedupeKey);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null ? null : (long)value;
    }

    private static async Task UpdateGeneratedTrainingNotificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long notificationId,
        string title,
        string body,
        string severity,
        string actionUrl,
        CancellationToken cancellationToken)
    {
        const string sql = @"
            update notification_items
            set title = @title,
                body = @body,
                severity = @severity,
                action_url = @actionUrl
            where id = @notificationId;";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("notificationId", notificationId);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("body", body);
        command.Parameters.AddWithValue("severity", severity);
        command.Parameters.AddWithValue("actionUrl", actionUrl);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> InsertGeneratedTrainingNotificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string dedupeKey,
        string title,
        string body,
        string severity,
        long recordId,
        string actionUrl,
        CancellationToken cancellationToken)
    {
        const string sql = @"
            insert into notification_items (
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                dedupe_key
            )
            values (
                'ROLE',
                'TH',
                @title,
                @body,
                'UNREAD',
                'TRAINING',
                @severity,
                'TRAINING_EXPIRY',
                @sourceId,
                @actionUrl,
                @dedupeKey
            )
            returning id;";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("body", body);
        command.Parameters.AddWithValue("severity", severity);
        command.Parameters.AddWithValue("sourceId", recordId.ToString());
        command.Parameters.AddWithValue("actionUrl", actionUrl);
        command.Parameters.AddWithValue("dedupeKey", dedupeKey);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task<long> InsertGeneratedNotificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string targetType,
        string targetKey,
        string dedupeKey,
        string title,
        string body,
        string severity,
        string sourceModule,
        string sourceType,
        string sourceId,
        string actionUrl,
        CancellationToken cancellationToken)
    {
        const string sql = @"
            insert into notification_items (
                target_type,
                target_key,
                title,
                body,
                status,
                source_module,
                severity,
                source_type,
                source_id,
                action_url,
                dedupe_key
            )
            values (
                @targetType,
                @targetKey,
                @title,
                @body,
                'UNREAD',
                @sourceModule,
                @severity,
                @sourceType,
                @sourceId,
                @actionUrl,
                @dedupeKey
            )
            returning id;";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("targetType", targetType);
        command.Parameters.AddWithValue("targetKey", targetKey);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("body", body);
        command.Parameters.AddWithValue("severity", severity);
        command.Parameters.AddWithValue("sourceModule", sourceModule);
        command.Parameters.AddWithValue("sourceType", sourceType);
        command.Parameters.AddWithValue("sourceId", sourceId);
        command.Parameters.AddWithValue("actionUrl", actionUrl);
        command.Parameters.AddWithValue("dedupeKey", dedupeKey);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task InsertNotificationEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long notificationId,
        string username,
        string eventType,
        string detailJson,
        CancellationToken cancellationToken)
    {
        const string sql = @"
            insert into notification_events (notification_id, actor_username, event_type, detail)
            values (@notificationId, @username, @eventType, @detail::jsonb);";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("notificationId", notificationId);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("eventType", eventType);
        command.Parameters.Add("detail", NpgsqlDbType.Jsonb).Value = detailJson;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static CertificatePreviewResponse BuildCertificatePreviewError(string code)
    {
        return new CertificatePreviewResponse(
            0,
            code,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            null,
            null,
            string.Empty,
            null,
            null,
            0,
            string.Empty,
            string.Empty,
            Array.Empty<CertificateVariableResponse>(),
            string.Empty,
            new Dictionary<string, object?>());
    }

    private static LaborCertificateResponse ReadLaborCertificate(NpgsqlDataReader reader, long id, string status)
    {
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, object?>>(reader.GetString(reader.GetOrdinal("snapshot_payload")))
            ?? new Dictionary<string, object?>();
        return new LaborCertificateResponse(
            id,
            reader.GetString(reader.GetOrdinal("certificate_number")),
            reader.GetInt64(reader.GetOrdinal("employee_id")),
            reader.GetInt64(reader.GetOrdinal("signer_id")),
            reader.GetString(reader.GetOrdinal("certificate_type")),
            reader.GetString(reader.GetOrdinal("purpose")),
            status,
            snapshot.TryGetValue("issueDate", out var issueDate) ? issueDate?.ToString() ?? string.Empty : string.Empty,
            snapshot.TryGetValue("employeeFullName", out var employeeFullName) ? employeeFullName?.ToString() ?? string.Empty : string.Empty,
            snapshot.TryGetValue("signerFullName", out var signerFullName) ? signerFullName?.ToString() ?? string.Empty : string.Empty,
            reader.IsDBNull(reader.GetOrdinal("preview_content")) ? string.Empty : reader.GetString(reader.GetOrdinal("preview_content")),
            PdfFileNameOf(reader.IsDBNull(reader.GetOrdinal("pdf_path")) ? string.Empty : reader.GetString(reader.GetOrdinal("pdf_path"))),
            reader.GetString(reader.GetOrdinal("template_version")),
            reader.GetString(reader.GetOrdinal("created_by")),
            reader.IsDBNull(reader.GetOrdinal("approved_by")) ? null : reader.GetString(reader.GetOrdinal("approved_by")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            reader.IsDBNull(reader.GetOrdinal("approved_at")) ? null : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("approved_at"))),
            reader.IsDBNull(reader.GetOrdinal("generated_at")) ? null : new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("generated_at"))),
            snapshot);
    }

    private static string GetCertificatePdfDirectory()
    {
        var configuredDirectory = Environment.GetEnvironmentVariable("SG_CERTIFICATES_PDF_DIR");
        return string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "generated-certificates")
            : configuredDirectory;
    }

    private static string GetCertificatePdfPath(string fileName) => Path.Combine(GetCertificatePdfDirectory(), fileName);

    // Las filas antiguas guardan la ruta absoluta de Windows (C:\...\X.pdf); las nuevas, solo el nombre.
    // Se normalizan los separadores porque en Linux Path.GetFileName no parte por barra invertida.
    private static string PdfFileNameOf(string storedPath) => Path.GetFileName(storedPath.Replace('\\', '/'));

    private static string ResolveCertificatePdfPath(string storedPath)
    {
        if (Path.IsPathRooted(storedPath) && File.Exists(storedPath))
        {
            return storedPath;
        }

        return GetCertificatePdfPath(PdfFileNameOf(storedPath));
    }

    private static PositionAssignmentResponse ReadPositionAssignment(NpgsqlDataReader reader)
    {
        return new PositionAssignmentResponse(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetInt64(reader.GetOrdinal("employee_id")),
            reader.GetString(reader.GetOrdinal("employee_full_name")),
            reader.GetString(reader.GetOrdinal("employee_identification_number")),
            reader.GetInt64(reader.GetOrdinal("position_id")),
            reader.GetString(reader.GetOrdinal("position_name")),
            reader.IsDBNull(reader.GetOrdinal("position_code")) ? null : reader.GetString(reader.GetOrdinal("position_code")),
            reader.IsDBNull(reader.GetOrdinal("client_text")) ? null : reader.GetString(reader.GetOrdinal("client_text")),
            reader.GetDateTime(reader.GetOrdinal("start_date")).ToString("yyyy-MM-dd"),
            reader.IsDBNull(reader.GetOrdinal("end_date")) ? null : reader.GetDateTime(reader.GetOrdinal("end_date")).ToString("yyyy-MM-dd"),
            reader.GetString(reader.GetOrdinal("status")),
            reader.IsDBNull(reader.GetOrdinal("change_reason")) ? null : reader.GetString(reader.GetOrdinal("change_reason")),
            reader.IsDBNull(reader.GetOrdinal("notes")) ? null : reader.GetString(reader.GetOrdinal("notes")),
            reader.IsDBNull(reader.GetOrdinal("created_by")) ? null : reader.GetString(reader.GetOrdinal("created_by")),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("created_at"))),
            new DateTimeOffset(reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"))));
    }
}
