// ============================================================
// FisaBank.Api — Telemetry/FisaBankMetrics.cs
//
// Métricas custom de negocio para Prometheus.
//
// ¿Por qué métricas propias además de las automáticas?
// prometheus-net ya mide HTTP requests, latencia y errores.
// Pero no sabe qué significa un "login fallido" o una
// "comisión creada" en términos de negocio FisaBank.
// Estas métricas custom le dan contexto de dominio a Prometheus.
//
// Cómo funcionan:
//   Counter   → solo sube, nunca baja (total de eventos)
//   Gauge     → sube y baja (valor actual, ej: usuarios activos)
//   Histogram → distribución de valores (ej: montos de comisión)
//
// Dónde se ven:
//   GET http://localhost:5000/metrics → texto Prometheus
//   Prometheus scraping cada 5s → almacena en TSDB
//   Grafana → consulta Prometheus y dibuja gráficos
// ============================================================
using Prometheus;

namespace FisaBank.Api.Telemetry;

/// <summary>
/// Métricas custom de FisaBank expuestas en /metrics para Prometheus.
/// Registradas como Singleton — se reutiliza la misma instancia en toda la app.
/// </summary>
public class FisaBankMetrics
{

    public FisaBankMetrics()
    {
        // Login — todos los resultados posibles
        LoginAttempts.WithLabels("success").IncTo(0);
        LoginAttempts.WithLabels("user_not_found").IncTo(0);
        LoginAttempts.WithLabels("invalid_password").IncTo(0);

        // BOLA — todos los recursos posibles
        BolaAccessAttempts.WithLabels("contract").IncTo(0);
        BolaAccessAttempts.WithLabels("commission").IncTo(0);
        BolaAccessAttempts.WithLabels("payment").IncTo(0);

        // Mass assignment — campos privilegiados posibles
        MassAssignmentAttempts.WithLabels("status").IncTo(0);
        MassAssignmentAttempts.WithLabels("approvedBy").IncTo(0);
        MassAssignmentAttempts.WithLabels("amount").IncTo(0);

        // Negocio
        ContractsAccessed.WithLabels("active").IncTo(0);
        ContractsAccessed.WithLabels("completed").IncTo(0);
        ContractsAccessed.WithLabels("cancelled").IncTo(0);
        ContractsAccessed.WithLabels("defaulted").IncTo(0);

        CommissionsCreated.WithLabels("pending").IncTo(0);
        CommissionsCreated.WithLabels("approved").IncTo(0);   // este sube = mass assign exitoso

        PaymentsCreated.WithLabels("COP").IncTo(0);
        PaymentsCreated.WithLabels("USD").IncTo(0);

        // Excepciones comunes — aparecen antes del primer error
        UnhandledExceptions.WithLabels("NullReferenceException").IncTo(0);
        UnhandledExceptions.WithLabels("ArgumentException").IncTo(0);
        UnhandledExceptions.WithLabels("InvalidOperationException").IncTo(0);
    }
    // ── AUTENTICACIÓN ──────────────────────────────────────

    /// <summary>
    /// Total de intentos de login clasificados por resultado.
    /// Labels: result = "success" | "user_not_found" | "invalid_password"
    ///
    /// En Grafana:
    ///   rate(fisabank_login_attempts_total{result="invalid_password"}[5m])
    ///   → intentos fallidos por segundo en los últimos 5 min
    ///   Si > 1/s → posible brute force → disparar alerta
    /// </summary>
    public readonly Counter LoginAttempts = Metrics.CreateCounter(
        name: "fisabank_login_attempts_total",
        help: "Total de intentos de login por resultado",
        labelNames: ["result"]);   // result: success | user_not_found | invalid_password

    // ── SEGURIDAD ──────────────────────────────────────────

    /// <summary>
    /// Total de accesos BOLA detectados por tipo de recurso.
    /// Un acceso BOLA = usuario accede a recurso de otro usuario.
    ///
    /// En Grafana:
    ///   rate(fisabank_bola_access_total[5m])
    ///   → si > 0 → alerta inmediata (no debería ocurrir en prod)
    /// </summary>
    public readonly Counter BolaAccessAttempts = Metrics.CreateCounter(
        name: "fisabank_bola_access_total",
        help: "Accesos BOLA detectados — usuario accede a recurso ajeno",
        labelNames: ["resource"]);  // resource: contract | commission | payment

    /// <summary>
    /// Total de intentos de Mass Assignment detectados.
    /// Cuando el cliente envía campos privilegiados (status, approvedBy).
    /// </summary>
    public readonly Counter MassAssignmentAttempts = Metrics.CreateCounter(
        name: "fisabank_mass_assignment_total",
        help: "Intentos de mass assignment detectados",
        labelNames: ["field"]);   // field: status | approvedBy | amount

    // ── NEGOCIO ────────────────────────────────────────────

    /// <summary>
    /// Total de contratos accedidos por estado.
    /// Útil para ver qué estados son más consultados.
    /// </summary>
    public readonly Counter ContractsAccessed = Metrics.CreateCounter(
        name: "fisabank_contracts_accessed_total",
        help: "Total de contratos accedidos",
        labelNames: ["status"]);  // status: active | completed | cancelled | defaulted

    /// <summary>
    /// Total de comisiones creadas con su estado inicial.
    /// Si status="approved" sube — alguien está usando mass assignment exitosamente.
    /// </summary>
    public readonly Counter CommissionsCreated = Metrics.CreateCounter(
        name: "fisabank_commissions_created_total",
        help: "Total de comisiones creadas por estado inicial",
        labelNames: ["status"]);  // status: pending | approved (este último = sospechoso)

    /// <summary>
    /// Distribución de montos de comisiones creadas.
    /// Histograma: permite calcular p50, p95, p99 del monto.
    ///
    /// En Grafana:
    ///   histogram_quantile(0.95, fisabank_commission_amount_bucket)
    ///   → el 95% de comisiones tiene un monto menor a X
    /// </summary>
    public readonly Histogram CommissionAmounts = Metrics.CreateHistogram(
        name: "fisabank_commission_amount_cop",
        help: "Distribución de montos de comisiones en COP",
        new HistogramConfiguration
        {
            // Buckets en pesos colombianos
            Buckets = [100_000, 500_000, 1_000_000, 5_000_000, 10_000_000, 50_000_000]
        });

    /// <summary>
    /// Total de pagos por estado.
    /// </summary>
    public readonly Counter PaymentsCreated = Metrics.CreateCounter(
        name: "fisabank_payments_created_total",
        help: "Total de pagos creados",
        labelNames: ["currency"]);  // currency: COP | USD

    /// <summary>
    /// Usuarios activos actualmente (con sesión abierta).
    /// Gauge porque puede subir y bajar.
    /// </summary>
    public readonly Gauge ActiveSessions = Metrics.CreateGauge(
        name: "fisabank_active_sessions",
        help: "Sesiones activas en este momento (tokens de refresh válidos)");

    // ── ERRORES ────────────────────────────────────────────

    /// <summary>
    /// Excepciones no controladas por tipo.
    /// En Grafana: si rate > 0 en prod → alerta crítica
    /// </summary>
    public readonly Counter UnhandledExceptions = Metrics.CreateCounter(
        name: "fisabank_unhandled_exceptions_total",
        help: "Excepciones no controladas por tipo",
        labelNames: ["exception_type"]);
}
