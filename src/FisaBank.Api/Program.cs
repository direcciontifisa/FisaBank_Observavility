// ============================================================
// FisaBank.Api — Program.cs
//
// Stack de observabilidad:
//   SEQ        → logs estructurados + trazas  → http://localhost:5341
//   PROMETHEUS → métricas                     → http://localhost:9090
//   GRAFANA    → dashboards                   → http://localhost:3000
//
// En Docker las URLs vienen de variables de entorno:
//   SEQ_URL       = http://seq:5341            (servicio Docker)
//   OTEL_ENDPOINT = http://seq:5341/ingest/otlp
//
// En local (dotnet run) usan los valores por defecto de appsettings.json:
//   SEQ_URL       = http://localhost:5341
//   OTEL_ENDPOINT = http://localhost:5341/ingest/otlp
// ============================================================

using System.Diagnostics;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Prometheus;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text;
using FisaBank.Api.Data;
using FisaBank.Api.Exceptions;
using FisaBank.Api.Services;
using FisaBank.Api.Telemetry;

// ── Leer URLs desde variables de entorno ──────────────────────
// En Docker: vienen del docker-compose.yml (SEQ_URL, OTEL_ENDPOINT)
// En local:  vienen de appsettings.json (http://localhost:5341)
var seqUrl      = Environment.GetEnvironmentVariable("SEQ_URL")
               ?? "http://localhost:5341";
var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_ENDPOINT")
               ?? "http://localhost:5341/ingest/otlp";

// ════════════════════════════════════════════════════════════
// SERILOG — configurar ANTES de builder.Build()
// Los logs del arranque también llegan a Seq
// ════════════════════════════════════════════════════════════
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .MinimumLevel.Override("Microsoft",                     LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime",    LogEventLevel.Information)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System",                        LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithThreadId()
    .Enrich.WithMachineName()
    .Enrich.WithProcessId()
    .Enrich.WithProperty("Application", "FisaBank.Api")
    .Enrich.WithProperty("Environment", Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development")

    // Sink 1: Consola — visible en docker compose logs -f fisabank-api
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
        restrictedToMinimumLevel: LogEventLevel.Debug)

    // Sink 2: Seq — UI web en http://localhost:5341
    // Todos los eventos estructurados llegan aquí en tiempo real
    .WriteTo.Seq(
        serverUrl: seqUrl,
        apiKey:    null,
        restrictedToMinimumLevel: LogEventLevel.Debug)

    // Sink 3: Archivo — backup local dentro del contenedor
    .WriteTo.File(
        formatter:              new CompactJsonFormatter(),
        path:                   "logs/fisabank-.log",
        rollingInterval:        RollingInterval.Day,
        retainedFileCountLimit: 7,
        restrictedToMinimumLevel: LogEventLevel.Information)

    .CreateLogger();

Log.Information("FisaBank.Api arrancando | Seq={SeqUrl} | OTLP={OtlpEndpoint}", seqUrl, otlpEndpoint);

// ════════════════════════════════════════════════════════════
// BUILDER
// ════════════════════════════════════════════════════════════
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog();

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title       = "FisaBank API — Observabilidad",
        Version     = "v1",
        Description = "Seq :5341 | Prometheus :9090 | Grafana :3000",
    });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization", Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer", BearerFormat = "JWT", In = ParameterLocation.Header,
        Description = "Bearer {token}",
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {{
        new OpenApiSecurityScheme { Reference = new OpenApiReference
            { Type = ReferenceType.SecurityScheme, Id = "Bearer" }},
        Array.Empty<string>()
    }});
});

builder.Services.AddDbContext<FisaBankDbContext>(opt =>
    opt.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")
        ?? "Data Source=fisabank.db"));

builder.Services.AddScoped<JwtService>();
builder.Services.AddSingleton<IAuditLogger, AuditLogger>();
builder.Services.AddSingleton<FisaBankMetrics>();

builder.Services
    .AddExceptionHandler<GlobalExceptionHandler>()
    .AddProblemDetails();

// ── OpenTelemetry — Trazas ────────────────────────────────
// Genera un span por HTTP request y un span por query SQL.
// Exporta a Seq vía OTLP — en Seq aparecen como "Traces".
// Puedes correlacionar un log de auditoría con la traza del request.
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("FisaBank.Api", serviceVersion: "1.0.0"))
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation(opts =>
        {
            opts.RecordException = true;
            opts.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/metrics") &&
                !ctx.Request.Path.StartsWithSegments("/health")  &&
                !ctx.Request.Path.StartsWithSegments("/swagger");
        })
        .AddOtlpExporter(opts =>
        {
            opts.Endpoint = new Uri(otlpEndpoint);
        }));

// ── JWT ───────────────────────────────────────────────────
var jwtSecret  = builder.Configuration["Jwt:Secret"] ?? "FisaBankSuperSecretKey2026!@#$%^";
var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opt =>
    {
        opt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,   ValidIssuer   = "fisabank-api",
            ValidateAudience = true, ValidAudience = "fisabank-clients",
            ValidateLifetime = true, IssuerSigningKey = signingKey,
            RequireSignedTokens = false, // VULN-04 intencional
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddCors(opt =>
    opt.AddPolicy("OpenPolicy", p =>
        p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

// ════════════════════════════════════════════════════════════
// APP — PIPELINE DE MIDDLEWARES
// ════════════════════════════════════════════════════════════
var app = builder.Build();

// Seed de base de datos
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<FisaBankDbContext>();
    DatabaseSeeder.Seed(db);
}

// GlobalExceptionHandler — PRIMERO en el pipeline
app.UseExceptionHandler();

// Serilog — loguea cada request HTTP con método, path, status y duración
app.UseSerilogRequestLogging(opts =>
{
    opts.MessageTemplate = "HTTP {RequestMethod} {RequestPath} → {StatusCode} en {Elapsed:0.0}ms";
    opts.EnrichDiagnosticContext = (diagCtx, httpCtx) =>
    {
        diagCtx.Set("RemoteIpAddress", httpCtx.Connection.RemoteIpAddress?.ToString() ?? "?");
        diagCtx.Set("UserAgent",       httpCtx.Request.Headers.UserAgent.ToString());
        var userId = httpCtx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                  ?? httpCtx.User.FindFirst("sub")?.Value;
        if (userId != null) diagCtx.Set("UserId", userId);
    };
});

// Prometheus — intercepta requests y actualiza métricas HTTP automáticas
// Expone:  http_requests_total, http_request_duration_seconds, http_requests_in_progress
app.UseHttpMetrics(options =>
{
    options.AddCustomLabel("app", _ => "fisabank");
});

app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "FisaBank API v1");
    c.RoutePrefix   = "swagger";
    c.DocumentTitle = "FisaBank — Observabilidad";
});

app.UseCors("OpenPolicy");
app.UseAuthentication();
app.UseAuthorization();

// /metrics — Prometheus hace scraping aquí cada 5 segundos
app.MapMetrics("/metrics");

// /health — health check mínimo para docker-compose depends_on
app.MapGet("/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow }))
   .AllowAnonymous();

app.MapControllers();

Log.Information("FisaBank.Api listo | Swagger → http://localhost:5000/swagger | /metrics → http://localhost:5000/metrics");

try   { app.Run(); }
catch (Exception ex) { Log.Fatal(ex, "FisaBank.Api terminó inesperadamente"); }
finally { Log.CloseAndFlush(); }
