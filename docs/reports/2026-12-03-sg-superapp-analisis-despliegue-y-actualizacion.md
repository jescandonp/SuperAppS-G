# S&G Super App — Análisis de despliegue (VPS y alternativas) y actualización de versiones

**Fecha:** 2026-12-03
**Tipo:** informe de análisis para decisión. No es una SPEC ni un plan aprobado.
**Método:** un borrador inicial se sometió a tres revisiones adversariales independientes:
- seguridad y cumplimiento;
- costos y operación;
- técnica de migración.

Las críticas se integraron aquí. Los hallazgos de código citados con `archivo:línea` se verificaron contra el repositorio en el commit `01adcbd`.

> **Advertencia de distribución:** este informe describe vulnerabilidades explotables
> que todavía no se han corregido (sección 4). Compártalo solo con quien decide y con quien
> implementa, hasta cerrar la Fase 1.

---

## 1. Resumen ejecutivo

0. **Estado real del piloto:** todavía **no se ha desplegado**. Corre en una máquina local de desarrollo con Docker y ya tiene datos reales cargados. Por eso:
   - no existe un ambiente productivo;
   - los usuarios de S&G dependen de que ese equipo esté encendido;
   - la seguridad y los respaldos de esos datos dependen de un portátil.

   El "servidor actual" del que habla este informe es el **destino planeado** (`SERVIDORGESTION`), no dónde corre hoy la app.
1. **Ya no hay "status quo" posible.**
   - Windows Server 2012 R2 dejó de recibir parches el **13-oct-2026**, cuando terminó el último año de ESU.
   - .NET 6, el runtime de la API, no tiene soporte desde el **12-nov-2024**.
   - .NET 8 y 9 también vencieron el 10-nov-2026.
   - Por eso la pregunta no es *si* migrar, sino *a dónde* y *en qué orden*.
2. **La app tiene bloqueantes de seguridad que aplican a cualquier escenario**, incluso en la red local:
   - un endpoint que no pide sesión ni permisos;
   - la contraseña por defecto sembrada en la BD;
   - el login cae a un usuario de prueba si la BD no responde;
   - no hay ningún log de auditoría técnico.

   Esto se corrige **antes** de mover nada.
3. **Recomendación:** escenario **E5**, es decir:
   - VPS Linux para la app;
   - PostgreSQL administrado por el proveedor;
   - acceso restringido por Zero Trust o VPN, no publicada abiertamente;
   - .NET 10 LTS, construido y probado **dentro de la imagen Linux destino**.

   Costo estimado: **USD 25–45/mes**. Alternativas:
   - **E4** (PaaS) si S&G prefiere el mínimo esfuerzo operativo o ya tiene relación con Microsoft.
   - **E1-Ubuntu** (servidor propio en sede) si la dirección o el área legal exigen que los datos no salgan de la sede.
4. **Decisiones que necesita S&G** (sección 8):
   - autorizar la nube, que hoy está fuera de alcance según `docs/TECNOLOGIA.md` §10;
   - definir la residencia de los datos (exterior con contrato de transmisión, o Colombia);
   - aprobar el presupuesto mensual;
   - elegir el modelo de acceso.

---

## 2. Punto de partida (verificado)

| Capa | Hoy | Estado de soporte al 2026-12-03 |
|---|---|---|
| Servidor S&G | `SERVIDORGESTION`, WS2012 R2, 8 GB RAM, 4 vCPU, PowerShell 4, sin IIS. Comparte host con XAMPP (Apache 80/443, MariaDB 10.1, PHP 5.6). WMI roto; IP por DHCP | **Sin parches** desde oct-2026 |
| API | .NET 6 minimal API sobre Kestrel; Npgsql 6.0.10; PdfSharpCore 1.3.65; OpenXml 3.0.2 | .NET 6 sin soporte. PdfSharpCore sin mantenimiento real; su última versión, 1.3.67, es de abr-2025 |
| Datos | PostgreSQL 18 (en dev); 12 migraciones SQL **sin tabla de control** | PG 18 vigente |
| Frontend | React 18.3.1, react-router-dom 6.30, Vite 5.4, TypeScript 5.9 (lockfile). SPA estática | React 18 todavía funciona, pero lo vigente es React 19.x, Router 7/8, Vite 8 y TS 7 |
| Build | Node 22 local, sin CI | Node 22 en mantenimiento hasta abr-2027; Node 26 es el LTS activo |
| Regresión | 110 verificadores PowerShell 5.1 | 67 dependen de `psql.exe` local con ruta de Windows; 63 son clientes HTTP con `$ApiBaseUrl` parametrizable |

El stack se diseñó para la restricción WS2012 (`docs/TECNOLOGIA.md` §1–7). Esa restricción ya no protege nada, porque el servidor dejó de estar soportado.

**Corrección al análisis anterior:** .NET 8 y .NET 10 sí listan WS2012 R2 como soportado, pero solo **mientras tenga ESU**. Ese ESU terminó, así que en la práctica no hay ninguna combinación soportada sobre ese servidor.

---

## 3. Escenarios

| Id | Escenario | Resumen |
|---|---|---|
| **E0** | Plan original | Desplegar en el WS2012 R2 de la sede con .NET 6, como se planeó en I0 |
| **E1** | Servidor propio renovado | Servidor o VM en la sede S&G con Ubuntu 24.04 (o Windows Server 2025), .NET 10, acceso LAN/VPN |
| **E2** | VPS Linux autogestionado | Ubuntu 24.04 + Docker Compose: Caddy + API .NET 10 + PostgreSQL 18 en contenedor |
| **E3** | VPS Windows | Windows Server 2022/2025 + IIS o servicio Windows + .NET 10 + PostgreSQL para Windows |
| **E4** | PaaS administrado | Por ejemplo, Azure App Service (Linux) + Azure Database for PostgreSQL Flexible + Static Web Apps |
| **E5** | Híbrido (recomendado) | VPS Linux con la app en contenedor + PostgreSQL administrado del proveedor + acceso Zero Trust (Cloudflare Access o Tailscale) |
| E5-CO | Variante de E5 con residencia en Colombia | Oracle Cloud región Colombia Central (Bogotá) o AWS Local Zone Bogotá (solo EC2/EBS, **sin RDS**: la BD iría autogestionada) |

### 3.1 Pros y contras

**E0 — Status quo: descartado.**
- ➕ Costo directo cero; nada que migrar.
- ➖ SO y runtime sin parches de seguridad.
- ➖ Comparte host con PHP 5.6 y MariaDB 10.1, ambos obsoletos.
- ➖ Con datos salariales bajo la Ley 1581, un incidente cuesta más que años de hosting.
- ➖ Es un riesgo no cuantificado, no un ahorro.

**E1 — Servidor propio renovado.**
- ➕ Los datos no salen de la sede, así que no hay transmisión internacional.
- ➕ Ubuntu cuesta USD 0 en licencias.
- ➕ Encaja con la regla actual de "no cloud sin aprobación".
- ➖ Depende de que el hardware esté sano: hay que confirmar edad, RAID y garantía.
- ➖ Depende de la energía y del internet de la oficina.
- ➖ Requiere IP fija; hoy el servidor usa DHCP.
- ➖ La VPN para acceso remoto la mantiene alguien de S&G.
- ➖ El backup offsite sigue siendo obligatorio.
- ➖ El esfuerzo operativo es similar a E2, más la parte física.

**E2 — VPS Linux autogestionado.**
- ➕ Es el más barato: USD 8–25/mes.
- ➕ Control total y reproducible con Compose.
- ➕ Portable entre proveedores.
- ➖ Una sola persona carga con todo:
  - parches del host;
  - actualización de imágenes;
  - backups de la BD y **prueba de restauración**;
  - alertas de disco, TLS, secretos e incidentes.
- ➖ Estimado: 4–8 h/mes en régimen normal, más fines de semana cuando algo falla.
- ➖ Trampa conocida: Docker publica puertos saltándose UFW, lo que puede dejar PostgreSQL expuesto.
- ➖ El riesgo número uno es un backup que nunca se restauró.

**E3 — VPS Windows.**
- ➕ Conserva Arial, las rutas de Windows y los verificadores PowerShell tal cual.
- ➕ Es familiar para quien ya opera Windows.
- ➖ La licencia sube el costo a USD 30–70/mes.
- ➖ Patch Tuesday trae reinicios.
- ➖ PostgreSQL sobre Windows es una combinación poco común.
- ➖ **Paga licencia para evitar arreglar una fuente**, y ese arreglo hay que hacerlo igual para cualquier escenario Linux.

**E4 — PaaS administrado.**
- ➕ La plataforma parchea el SO y el runtime.
- ➕ La BD queda con backups y PITR administrados.
- ➕ Menor esfuerzo operativo: 1–3 h/mes.
- ➕ TLS y dominio incluidos.
- ➖ Cuesta USD 30–50/mes y la factura es variable.
- ➖ Curva de aprendizaje de Azure: IAM y networking.
- ➖ No hay región Azure en Colombia; las cercanas son Brasil, Chile o US East. Eso implica transmisión internacional.
- ➖ El disco local de la app no sirve como almacén de certificados. Para los PDF y las firmas conviene usar Blob Storage o el `/home` persistente de App Service.
- ➖ Mayor dependencia del proveedor.

**E5 — Híbrido (recomendado).**
- ➕ Delega al proveedor lo más peligroso para un equipo de una persona: backups, PITR y parches de la BD.
- ➕ La app sigue siendo portable: un contenedor que corre en cualquier VPS.
- ➕ No queda expuesta a internet abierto.
- ➕ Cuesta USD 25–45/mes.
- ➖ Dos proveedores, y a veces tres si se suma el de Zero Trust. Cada uno es un encargado del tratamiento que necesita contrato.
- ➖ El VPS se sigue parcheando, aunque con menos superficie.
- ➖ El PG administrado arranca en UTC y hay que fijar la zona por BD.
- ➖ Zero Trust implica gestionar altas y bajas de usuarios y dispositivos.
- ➖ **No reemplaza la seguridad de la app**: es solo una capa más.

**E5-CO — Residencia en Colombia.**
- ➕ Evita la transmisión internacional de datos.
- ➖ Mayor complejidad y menos servicios administrados: en Bogotá AWS no ofrece RDS.
- ➖ Costo no verificado.

### 3.2 Costos estimados (USD/mes)

| Esc. | Rango | Base | Confianza |
|---|---|---|---|
| E0 | 0 directo | Riesgo no cuantificado | — |
| E1 | 5–20 + inversión inicial | Ubuntu USD 0 (WS2025 por cores, precio no verificado) + backup offsite + UPS | Media |
| E2 | 8–25 | VPS pequeño (Hetzner CX23 ≈ €6 tras las alzas de 2026) + snapshots + almacenamiento offsite (S3/B2) + correo transaccional | Media |
| E3 | 30–70 | VPS de 2–4 vCPU + licencia Windows (Vultr ≈ USD 16 por vCPU al mes; Contabo más barato) | Baja: fuentes de terceros que no coinciden |
| E4 | 30–50 | App Service B1 ≈ 13 + PG Flexible B1ms ≈ 12 + almacenamiento y backup | Media: las cifras oficiales no se pudieron leer |
| E5 | 25–45 | VPS 8–20 + PG administrado desde 15 (DigitalOcean) + Zero Trust en plan gratuito (límites no verificados) | Media |

Costos ocultos comunes a todos los escenarios en la nube:
- **Dominio propio** más SPF, DKIM y DMARC.
- **Correo transaccional:** DigitalOcean bloquea los puertos 25, 465 y 587 por defecto, así que el SMTP directo no es opción.
- IPv4 de pago.
- Egreso al restaurar backups.
- Crecimiento de los PDF sin cuota.
- **Volatilidad de precios:** Hetzner subió hasta un 176 % en algunas líneas durante 2026. Conviene presupuestar un colchón del 50 %.

Las cifras son de fuentes públicas de 2026 y hay que confirmarlas al contratar.

### 3.3 Ranking

| # | Escenario | Por qué |
|---|---|---|
| 1 | **E5** | El mejor equilibrio entre riesgo operativo y costo para un equipo de una persona |
| 2 | **E4** | Si se prioriza el mínimo esfuerzo o ya hay relación con Microsoft; unos USD 15/mes más que E5 a cambio de menos parches |
| 3 | **E2** | El más barato, solo con restauración probada y alertas automatizadas desde el día 1 |
| 4 | **E1-Ubuntu** | Solo si el área legal o la dirección exigen que los datos se queden en la sede y el hardware está sano |
| 5 | E3 | Paga licencia para no portar una fuente |
| — | E0 | Descartado |

---

## 4. Bloqueantes de seguridad (aplican a todos los escenarios)

Todos fueron verificados en el código. Ninguno depende del hosting: se corrigen en la Fase 1.

| # | Hallazgo | Ubicación | Acción |
|---|---|---|---|
| S1 | `GET /api/portal/notifications/{username}` no exige sesión ni permiso: cualquiera lee las notificaciones de cualquier usuario | `apps/sg-superapp-api/Endpoints/PortalEndpoints.cs:627` | Exigir autorización y usar el usuario de la sesión, no el de la URL. Auditar el resto de endpoints |
| S2 | La contraseña `Admin123` está sembrada en la BD real y escrita en scripts | `db/seeds/001_roles_and_permissions.sql:22`; `scripts/dev/Verify-SgSuperAppI1.ps1:33` | Rotarla, forzar el cambio en el primer acceso y sacarla de los seeds de producción |
| S3 | Si la BD no responde, el login con usuario mock devuelve éxito. Algunos endpoints sirven datos mock y el modo de autenticación cambia según `CanConnectAsync` | `Endpoints/AuthEndpoints.cs:13-21`; `Program.cs:8-9` | Quitar los servicios mock en producción y responder 503 si la BD no está disponible |
| S4 | Sin rate limiting, sin bloqueo por intentos fallidos, sin HTTPS/HSTS, sin CSP ni cabeceras de seguridad | `Program.cs` | `AddRateLimiter` en el login, bloqueo progresivo y cabeceras en el proxy (Caddy) |
| S5 | No hay logout ni revocación. `revoked_at` existe en la tabla pero nunca se escribe | `Services/PostgresPortalRepository.cs:212` | Crear un endpoint de logout que escriba `revoked_at` |
| S6 | Token en `sessionStorage` y sin CSP, así que cualquier XSS lo puede robar | `apps/sg-superapp-web/src/hooks/usePortalShell.ts:28-54` | CSP estricta; evaluar cookie `HttpOnly` + `SameSite` |
| S7 | La firma escaneada acepta rutas absolutas sin validarlas: quien edite firmantes puede apuntar a cualquier archivo del servidor | `Certificates/CertificateSignatureStamp.cs:54-56` | Confinar todas las rutas al directorio de firmas |
| S8 | La cadena de conexión con contraseña está en el repo | `appsettings.json:8` | Variables de entorno o gestor de secretos |
| S9 | CORS fijo a `localhost:3000`; la URL de la API en el frontend cae a `localhost:5080` | `Program.cs:23-32`; `apps/sg-superapp-web/src/config.ts:1` | Configuración por entorno. Con el mismo dominio detrás del proxy, CORS no hace falta |
| S10 | **Ningún `ILogger` en el backend**: sin rastro técnico de accesos, errores ni incidentes. La auditoría funcional por módulo existe en BD, pero no cubre accesos de lectura ni fallos de login | todo `apps/sg-superapp-api` | Logging estructurado más una auditoría de accesos a datos personales (responsabilidad demostrada ante la SIC) |
| S11 | Los PDF de certificados con salario quedan en disco sin cifrar, por defecto dentro del directorio de publish, y fuera del backup de la BD | `Services/PostgresPortalRepository.cs:5345-5351` | Volumen o blob persistente, cifrado en reposo e incluido en backup y restauración |

---

## 5. Cumplimiento: Ley 1581 de 2012

Resumen de la revisión. **Debe validarlo un abogado de S&G**; no es concepto jurídico.

- Alojar los datos en un VPS o PaaS fuera de Colombia, con el proveedor como encargado, es una **transmisión internacional**. Requiere:
  - un **contrato de transmisión o DPA** con cada proveedor (hosting, BD administrada, Zero Trust, correo transaccional);
  - medidas demostrables de seguridad.

  La Circular Externa SIC 003 del 19-dic-2025 publicó **cláusulas contractuales modelo**. Son de uso voluntario, pero sirven de referencia de cumplimiento.
- La Circular SIC 005/2017 incluyó a EE.UU. y la UE entre los países con nivel adecuado. Aun así, la guía de responsabilidad demostrada exige medidas apropiadas. *La lista vigente en 2026 no se verificó.*
- Alojar en Colombia (E1 o E5-CO) evita la transmisión internacional, pero **no exime** de:
  - la política de tratamiento;
  - la autorización de los empleados;
  - el reporte de incidentes;
  - verificar si aplica el registro en el RNBD. *El umbral no se verificó.*
- `docs/TECNOLOGIA.md` §10 excluye "despliegue cloud si no es aprobado por S&G". Cualquier escenario E2–E5 requiere **decisión ejecutiva escrita**.

---

## 6. Hallazgos técnicos de la migración

### 6.1 Versiones objetivo (consultadas el 2026-12-03)

| Componente | Actual | Objetivo | Nota |
|---|---|---|---|
| .NET | 6 | **10 LTS** (hasta 14-nov-2028) | .NET 11 es STS. Para un equipo pequeño se prefiere LTS |
| Npgsql | 6.0.10 | 10.x (o 11.0) | Npgsql 10 ya no soporta .NET 6, así que **se actualiza junto con .NET** |
| PDF | PdfSharpCore 1.3.65 | PDFsharp (empira) 6.x | Sin mantenimiento frente a mantenido. Hay que validar la paridad visual con `CertificateRenderCheck` |
| OpenXml | 3.0.2 | 3.x más reciente | Bajo riesgo |
| PostgreSQL | 18 | 18 | Vigente |
| Node (solo build) | 22 | 24 o 26 LTS | Vite 8 y React Router 8 exigen Node ≥ 22.12 / 22.22 |
| React | 18.3 | 19.x | Uso mínimo de APIs, bajo riesgo |
| Router | react-router-dom 6.30 | `react-router` 7 (o 8) | El paquete `react-router-dom` quedó en 7.x. Solo se usan los imports básicos |
| Vite | 5.4 | 8.x | Revalidar el hack `preserveSymlinks` (`vite.config.ts`) por el `&` de la ruta |
| TypeScript | 5.9 | 5.9 → 7 en un paso aparte | TS 7 es el compilador nativo. Es un cambio mayor que conviene aislar |

### 6.2 Riesgos del salto .NET 6 → 10 y Npgsql 6 → 10

- **Bajo:** timestamptz. El cambio a UTC ya ocurrió en Npgsql 6 y el código ya usa `.UtcDateTime` y `DateTimeOffset`.
- **Bajo:** JSON. Se serializa a mano y se castea con `::jsonb`, así que no le afecta `EnableDynamicJson`.
- **Medio:** en Npgsql 10, `date` y `time` mapean por defecto a `DateOnly` y `TimeOnly`.
  - Hay muchas lecturas `reader.GetDateTime(...)` sobre columnas `date`, por ejemplo en `PostgresPortalRepository.cs:860, 1662, 1733, 2009` y `SchedulingRuleProfileRepository.cs:65`.
  - También unos 65 `ExecuteScalarAsync` con cast directo.
  - Hay que **probar cada lectura de fecha**; que compile no alcanza.
- **Mejora, no bloqueante:** 95 usos de `new NpgsqlConnection(...)` → `NpgsqlDataSource`.

### 6.3 Portabilidad a Linux (lo que se rompe)

| Riesgo | Ubicación | Efecto en Linux | Corrección |
|---|---|---|---|
| Fuente Arial hardcodeada | `Certificates/CertificateFontResolver.cs:14-15` | FileNotFound: **no se genera ningún certificado** | Empaquetar una fuente libre con métricas equivalentes (Liberation Sans) y validar la paridad visual. Arial no se puede redistribuir |
| Cultura `es-CO` en un campo estático | `Certificates/StandardCertificateTemplate.cs:12`; `Services/EmployeeCsvPrevalidationService.cs:244-269` | En imágenes sin ICU (Alpine, chiseled sin `-extra`) lanza TypeInitializationException: se caen todos los certificados y la importación CSV | Imagen Debian/Ubuntu con ICU, sin `InvariantGlobalization` |
| Zona horaria | `DateTime.Today` en `PostgresPortalRepository.cs:861, 1663, 1734, 5074` y unos 35 `now()`/`current_date` en SQL | Un contenedor o PG en UTC cambia de día a las 19:00 de Bogotá, y las capacitaciones se marcan vencidas 5 h antes | `TZ=America/Bogota` + tzdata en la imagen; `ALTER DATABASE … SET timezone='America/Bogota'` |
| Ruta absoluta del PDF guardada en BD | `PostgresPortalRepository.cs:2227`; descarga en `PortalEndpoints.cs:1168` | Las filas existentes apuntan a `C:\…`: no se descargan los certificados ya emitidos | Guardar la ruta relativa a un directorio base y migrar las filas existentes |
| PDF dentro del directorio de publish | `PostgresPortalRepository.cs:5350` | En contenedor sin volumen, cada redeploy **borra los certificados emitidos** | `SG_CERTIFICATES_PDF_DIR` en un volumen persistente |
| CSV leído siempre como UTF-8 | `EmployeeCsvPrevalidationService.cs:131` | Un CSV de Excel en Windows-1252 corrompe ñ y tildes (en cualquier SO) | Detectar la codificación o exigir UTF-8. Es un riesgo previo, no causado por Linux |

### 6.4 Red de regresión

- Los 63 verificadores HTTP (`$ApiBaseUrl`) **sí sirven** como caja negra: se corren desde Windows contra la API en Linux.
- Los 67 que dependen de `psql.exe` local con ruta de Windows **no sirven** tal cual.
- Falta un **smoke multiplataforma mínimo** que corra en el contenedor:
  - emitir un certificado y comparar con el render de referencia;
  - importar un CSV con ñ y tildes;
  - comprobar un vencimiento calculado a las 20:00 hora Colombia;
  - descargar un PDF ya emitido.
- **El CI es un prerrequisito, no un extra:** .NET publica un parche mensual, y sin CI cada parche es un despliegue manual.

---

## 7. Hoja de ruta propuesta

**Cambio de orden frente al borrador inicial.** La actualización de versiones **no** se valida en Windows para mover después: los riesgos de Linux solo aparecen en la imagen destino. Se construye y se prueba en el contenedor Linux desde el primer día. Lo que no depende del hosting va antes.

| Fase | Contenido | Depende de |
|---|---|---|
| **F0. Gate documental y legal** | Decisión ejecutiva (sección 8); ADR + actualización de `docs/ARCHITECTURE.md` y `docs/TECNOLOGIA.md` (§11 *Regla de evolución*); contratos de transmisión/DPA; política de tratamiento; verificar RNBD | — |
| **F1. Hardening de la app** | S1–S11 de la sección 4. Aplica sobre el stack actual, sea cual sea el escenario | — (puede ir en paralelo con F0) |
| **F2. Portabilidad + .NET 10** | Dockerfile (imagen con ICU y tzdata, `TZ=America/Bogota`); .NET 10 + Npgsql 10; fuente libre + PDFsharp 6; rutas relativas de PDF y migración de filas; tabla de control de migraciones; smoke multiplataforma; CI mínimo (build + imagen + smoke) | F1 |
| **F3. Infraestructura y despliegue** | Aprovisionar el escenario elegido; proxy con TLS; Zero Trust; backups con **prueba de restauración**; alertas de disco y uptime; correo transaccional con SPF/DKIM/DMARC; runbook de operación e incidentes | F0, F2 |
| **F4. Frontend** | React 19, `react-router` 7/8, Vite 8 y Node 24/26 para el build. TypeScript 7 en un paso aparte. Recorrido visual completo | F2 (puede ir después del go-live) |
| **F5. Deuda posterior** | Partir `PostgresPortalRepository.cs` (5.375 líneas) por módulo; `NpgsqlDataSource`; portar los verificadores a `pwsh` 7 | — |

---

## 8. Decisiones que necesita S&G

1. **¿Se autoriza alojar fuera de la sede (nube o VPS)?** Si es *no*, el camino es E1-Ubuntu.
2. **Residencia de los datos:**
   - (a) exterior con contrato de transmisión: E4/E5;
   - (b) Colombia: E5-CO o E1.
3. **Presupuesto mensual:** USD 25–45 para E5, 30–50 para E4, más dominio y correo.
4. **Modelo de acceso:**
   - (a) solo usuarios autorizados vía Zero Trust o VPN (recomendado para el piloto);
   - (b) publicado en internet.
5. **Quién opera:** si nadie en S&G puede atender incidentes, se refuerza la elección de PaaS o BD administrada.

---

## 9. Lo que no se verificó

- Precios oficiales de Azure, de la licencia de Windows Server 2025 y de Oracle Bogotá.
- Límites de los planes gratuitos de Cloudflare Access y Tailscale.
- Lista SIC de países adecuados vigente en 2026 y umbral del RNBD.
- Si `GetDateTime()` sobre `date` sigue funcionando en Npgsql 10/11 sin el switch legacy.
- La API no se compiló contra `net10.0`.
- Ausencia de ICU y tzdata en las imágenes Alpine o chiseled actuales.
- Fin de soporte exacto de PostgreSQL 18.

## Fuentes principales

- .NET support policy — https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core
- .NET 10 supported OS — https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md
- Windows Server ESU — https://learn.microsoft.com/en-us/windows-server/get-started/extended-security-updates-overview
- Fin de WS2012/2012 R2 — https://techcommunity.microsoft.com/blog/azurearcblog/end-of-lifecycle-for-windows-server-2012-and-2012-r2/4564611
- Node release schedule — https://raw.githubusercontent.com/nodejs/Release/main/schedule.json
- Npgsql 10 release notes — https://www.npgsql.org/doc/release-notes/10.0.html
- Culture creation in invariant mode — https://learn.microsoft.com/en-us/dotnet/core/compatibility/globalization/6.0/culture-creation-invariant-mode
- DigitalOcean: bloqueo SMTP — https://docs.digitalocean.com/support/why-is-smtp-blocked/
- DigitalOcean Managed Databases pricing — https://www.digitalocean.com/pricing/managed-databases
- AWS Local Zone Bogotá — https://aws.amazon.com/blogs/infrastructure-sustainability/now-open-aws-local-zones-in-bogota-colombia/
- Oracle región Colombia — https://www.oracle.com/news/announcement/oracle-partners-with-claro-to-open-colombias-first-hyperscale-cloud-region-2023-12-06/
- SIC Circular Externa 003/2025 — https://sedeelectronica.sic.gov.co/sites/default/files/normativa/Circular%20Externa%20003%20de%202025.pdf
- SIC Circular 005/2017 — https://cancilleria.gov.co/normograma/compilacion/docs/circular_superindustria_0005_2017.htm

## Anexo: avance de la Fase 1 (2026-12-26)

Corregido en la rama `claude/vps-deployment-version-update-1190a8` y probado contra una API local (compila sin advertencias; 4 de 5 verificadores de seguridad/notificaciones pasan, el de bandeja falla por datos de la base compartida):

| Bloqueante | Estado |
|---|---|
| S1 notificaciones sin sesión | Corregido: exige sesión y permiso, y solo devuelve las del propio usuario (401 sin sesión, 403 a otro usuario) |
| S3 login de prueba sin base de datos | Corregido: sin base de datos el login responde 503; se eliminaron los servicios de prueba |
| S4 sin límite de intentos | Corregido: 5 fallos por usuario en 15 minutos bloquean con 429 (en memoria; se reinicia con la API) |
| S5 sin cierre de sesión | Corregido: `POST /api/auth/logout` revoca la sesión en el servidor y el frontend lo llama |
| S6 sin cabeceras de seguridad ni CSP, token en `sessionStorage` | Corregido: cabeceras `nosniff`, `X-Frame-Options`, `Referrer-Policy`, `Cache-Control: no-store` y HSTS fuera de desarrollo; CSP en el build del frontend; el token viaja en una cookie `HttpOnly` + `SameSite=Strict` con defensa CSRF por cabecera. Probado en navegador |
| S7 firmas con ruta absoluta | Corregido: toda ruta debe quedar dentro del directorio de firmas |
| S8/S2 clave de base de datos y `Admin123` | Mitigado, no resuelto: con `Security__RequireSecureConfig=true` la API no arranca si queda la clave de ejemplo, la clave por defecto de `admin.sg` o CORS local. La siembra de desarrollo sigue usando `Admin123` |
| S9 CORS fijo | Corregido: `Cors:AllowedOrigins` por configuración |
| S10 sin registro de eventos | Parcial: login correcto, fallido, bloqueado y logout quedan en el log |

**Auditoría de endpoints (S1, 2026-12-26).** Se revisaron los 106 endpoints. Análisis estático: todos los que modifican datos exigen sesión y permiso, directamente o mediante los helpers `RequireSchedulingConfigurationAsync` y `ExportScheduleAsync`. Prueba dinámica: las 49 rutas GET, llamadas sin sesión, responden 401, salvo `/api/health` y `/` (públicas a propósito) y dos rutas de reglas que devuelven 400 por parámetros de consulta obligatorios ausentes (el handler autentica primero). No se probaron los métodos que modifican datos en ejecución, para no alterar la base compartida.

Pendiente: S11 (PDF de certificados sin cifrar y dentro del directorio de publish; se resuelve en F2/F3), auditoría de accesos de lectura a datos personales (S10), cambiar la clave de `admin.sg` y pasar la clave de la base por variable de entorno al desplegar, quitar los valores por defecto del formulario de login, y revisar `Verify-SgSuperAppI1.ps1` (llama a rutas que ya exigen sesión). La verificación de tipos del frontend ya pasa.
