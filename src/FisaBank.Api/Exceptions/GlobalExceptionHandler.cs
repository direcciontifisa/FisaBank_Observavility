// ============================================================
// FisaBank.Api — Exceptions/GlobalExceptionHandler.cs
//
// PROPÓSITO
// ─────────
// Capturar TODAS las excepciones no controladas de la API
// en un único lugar, y decidir:
//
//   1. Qué se loguea       → TODO (stack trace, inner, source)
//   2. Qué ve el cliente   → LO MÍNIMO (mensaje genérico + traceId)
//   3. Qué se mide         → métrica de excepción por tipo
//   4. Qué se traza        → span de error en OpenTelemetry
//
// SIN ESTE HANDLER (situación actual — VULN-06):
//   El catch de cada controller devuelve:
//     { "message": "...", "stackTrace": "...", "source": "..." }
//   El atacante ve rutas de archivo, nombres de librerías,
//   versión de .NET, estructura del proyecto. Es un mapa.
//
// CON ESTE HANDLER:
//   El cliente recibe:
//     { "title": "Error inesperado", "status": 500, "traceId": "..." }
//   El equipo ve en Seq:
//     [ERR] Unhandled NullReferenceException | POST /api/auth/login
//     con stack trace COMPLETO, inner exception, y el traceId
//     para correlacionar con el request en Grafana.
//
// CÓMO FUNCIONA EN .NET 8
// ────────────────────────
// IExceptionHandler es una interfaz nueva de .NET 8 (no .NET 7).
// TryHandleAsync() recibe la excepción ANTES de que ASP.NET
// genere la respuesta de error por defecto.
// Retorna true  → "yo la manejé, no hagas nada más"
// Retorna false → "pásala al siguiente handler o al default"
//
// REGISTRO (en Program.cs):
//   builder.Services
//       .AddExceptionHandler<GlobalExceptionHandler>()
//       .AddProblemDetails();
//   app.UseExceptionHandler();
//
// Los controllers YA NO necesitan try/catch para excepciones
// no controladas. Solo necesitan catch para lógica de negocio
// esperada (ej: un recurso no encontrado → 404 explícito).
// ============================================================

using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using FisaBank.Api.Telemetry;

namespace FisaBank.Api.Exceptions;

public sealed class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;
    private readonly IHostEnvironment                _env;
    private readonly FisaBankMetrics                 _metrics;

    public GlobalExceptionHandler(
        ILogger<GlobalExceptionHandler> logger,
        IHostEnvironment env,
        FisaBankMetrics metrics)
    {
        _logger  = logger;
        _env     = env;
        _metrics = metrics;
    }

    /// <summary>
    /// Punto de entrada único para todas las excepciones no controladas.
    /// Llamado automáticamente por el middleware UseExceptionHandler().
    /// </summary>
    public async ValueTask<bool> TryHandleAsync(
        HttpContext      httpContext,
        Exception        exception,
        CancellationToken cancellationToken)
    {
        // ── 1. OBTENER EL TraceId ──────────────────────────────
        // Activity.Current?.Id es el traceId de OpenTelemetry.
        // Si OTel no está activo, usamos el TraceIdentifier de ASP.NET.
        // Este mismo ID aparece en Seq para correlacionar el log con el request.
        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;

        // ── 2. LOGUEAR CON TODOS LOS DETALLES ─────────────────
        // Serilog captura la excepción completa (stack trace, inner, source).
        // Esto SOLO llega a Seq — nunca al cliente.
        // Nivel Error: aparece en rojo en Seq y puede disparar alertas de Grafana.
        _logger.LogError(
            exception,
            "Excepción no controlada | {Method} {Path} | TraceId:{TraceId} | Usuario:{UserId}",
            httpContext.Request.Method,
            httpContext.Request.Path,
            traceId,
            httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anónimo");

        // ── 3. MÉTRICA DE PROMETHEUS ───────────────────────────
        // Incrementa el counter fisabank_unhandled_exceptions_total{exception_type="..."}
        // En Grafana: si rate > 0 en producción → alerta crítica.
        // Ejemplo de tipos que aparecerán:
        //   NullReferenceException, DbUpdateException, UnauthorizedAccessException
        _metrics.UnhandledExceptions
            .WithLabels(exception.GetType().Name)
            .Inc();

        // ── 4. DETERMINAR STATUS HTTP ──────────────────────────
        // La mayoría serán 500, pero algunos tipos de excepción
        // merecen códigos más específicos.
        var statusCode = exception switch
        {
            // Argumento inválido que llegó hasta aquí sin ser validado
            ArgumentException           => StatusCodes.Status400BadRequest,
            //ArgumentNullException       => StatusCodes.Status400BadRequest,

            // Recurso no encontrado (si alguien lanza esta excepción explícitamente)
            KeyNotFoundException        => StatusCodes.Status404NotFound,

            // Operación no permitida por reglas de negocio
            InvalidOperationException   => StatusCodes.Status422UnprocessableEntity,

            // Acceso no autorizado que llegó hasta aquí
            UnauthorizedAccessException => StatusCodes.Status403Forbidden,

            // Todo lo demás → error interno del servidor
            _                           => StatusCodes.Status500InternalServerError
        };

        // ── 5. CONSTRUIR LA RESPUESTA — RFC 7807 ProblemDetails ─
        // ProblemDetails es el estándar para respuestas de error en APIs REST.
        // https://tools.ietf.org/html/rfc7807
        //
        // QUÉ INCLUIMOS:
        //   traceId → para que el cliente pueda reportar el error
        //             y el equipo lo encuentre en Seq con ese ID
        //
        // QUÉ NUNCA INCLUIMOS:
        //   StackTrace      → rutas del servidor + líneas de código
        //   InnerException  → detalles internos del error
        //   Source          → nombre del ensamblado/librería
        //   exception.Message en producción → puede contener internos
        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title  = GetSafeTitle(exception, statusCode),

            // En Development: mostramos el mensaje de la excepción
            // para facilitar el debugging local.
            // En Production: mensaje genérico — nada interno al cliente.
            Detail = _env.IsDevelopment()
                ? exception.Message
                : null,

            // traceId es la única información técnica que llega al cliente.
            // Con este ID, el equipo puede encontrar el log completo en Seq:
            //   Buscar en Seq: TraceId = "00-4bf5122f..."
            Extensions =
            {
                ["traceId"] = traceId
            }
        };

        // ── 6. ENVIAR LA RESPUESTA ─────────────────────────────
        httpContext.Response.StatusCode  = statusCode;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);

        // true = excepción manejada, ASP.NET no hace nada más
        return true;
    }

    // ── Mensajes seguros por tipo de error ────────────────────
    // Genéricos para el cliente — nunca revelan internos.
    // El equipo verá el mensaje real en Seq.
    private static string GetSafeTitle(Exception ex, int statusCode) =>
        statusCode switch
        {
            400 => "La solicitud contiene datos inválidos.",
            403 => "No tiene permiso para realizar esta operación.",
            404 => "El recurso solicitado no existe.",
            422 => "La operación no pudo completarse.",
            _   => "Ocurrió un error inesperado. Contacte al soporte con el traceId."
        };
}
