// ============================================================
// FisaBank.Api — Services/AuditLogger.cs
//
// Servicio centralizado de auditoría.
// Todos los eventos de seguridad pasan por aquí — un solo
// lugar para decidir qué se loguea, con qué nivel y con
// qué propiedades. Se envía automáticamente a Seq via Serilog.
//
// REGLAS DE AUDITORÍA SEGURA:
//   ✅  Registrar: userId, evento, recurso, resultado, IP
//   ❌  NUNCA registrar: passwords, tokens, SSN completo, datos PII
// ============================================================
using Serilog;

namespace FisaBank.Api.Services;

public interface IAuditLogger
{
    void LoginSuccess(int userId, string email, string ip);
    void LoginFailed(string email, string ip, string reason);
    void Logout(int userId, string ip);
    void RegisterSuccess(int userId, string email, string ip);

    void ContractAccessed(int userId, int contractId, bool isOwner);
    void ContractStatusChanged(int userId, int contractId, string from, string to);

    void CommissionAccessed(int userId, int commissionId, bool isOwner);
    void CommissionCreated(int userId, int commissionId, string status, decimal amount);
    void CommissionMassAssignmentAttempt(int userId, string field, string value);

    void PaymentAccessed(int userId, int paymentId, bool isOwner);
    void PaymentCreated(int userId, int paymentId, decimal amount);
    void PaymentDeleted(int userId, int paymentId);

    void AccessDenied(int userId, string resource, string reason);
    void SuspiciousActivity(string description, string ip, string? email = null);
}

public class AuditLogger : IAuditLogger
{
    // Logger dedicado solo a auditoría — tiene su propia categoría
    // En Seq aparece como SourceContext = "FISABANK.AUDIT"
    private static readonly Serilog.ILogger _audit = Log
        .ForContext("SourceContext", "FISABANK.AUDIT");

    // ── AUTENTICACIÓN ──────────────────────────────────────

    public void LoginSuccess(int userId, string email, string ip)
        => _audit.Information(
            "[AUTH] LOGIN_OK | UserId:{UserId} | Email:{Email} | IP:{IP}",
            userId,
            MaskEmail(email),   // carlos@... → car***@fisabank.com
            ip);

    public void LoginFailed(string email, string ip, string reason)
        => _audit.Warning(
            "[AUTH] LOGIN_FAIL | Email:{Email} | IP:{IP} | Reason:{Reason}",
            MaskEmail(email),
            ip,
            reason);             // "user_not_found" | "invalid_password"

    public void Logout(int userId, string ip)
        => _audit.Information(
            "[AUTH] LOGOUT | UserId:{UserId} | IP:{IP}",
            userId, ip);

    public void RegisterSuccess(int userId, string email, string ip)
        => _audit.Information(
            "[AUTH] REGISTER_OK | UserId:{UserId} | Email:{Email} | IP:{IP}",
            userId,
            MaskEmail(email),
            ip);

    // ── CONTRATOS ──────────────────────────────────────────

    public void ContractAccessed(int userId, int contractId, bool isOwner)
    {
        if (!isOwner)
            // BOLA detectado — acceso a recurso ajeno
            _audit.Warning(
                "[BOLA] CONTRACT_ACCESS | UserId:{UserId} | ContractId:{ContractId} | IsOwner:{IsOwner}",
                userId, contractId, false);
        else
            _audit.Information(
                "[CONTRACT] ACCESS | UserId:{UserId} | ContractId:{ContractId}",
                userId, contractId);
    }

    public void ContractStatusChanged(int userId, int contractId, string from, string to)
        => _audit.Warning(  // Warning porque es un cambio de estado — impacto alto
            "[CONTRACT] STATUS_CHANGE | UserId:{UserId} | ContractId:{ContractId} | From:{From} | To:{To}",
            userId, contractId, from, to);

    // ── COMISIONES ─────────────────────────────────────────

    public void CommissionAccessed(int userId, int commissionId, bool isOwner)
    {
        if (!isOwner)
            _audit.Warning(
                "[BOLA] COMMISSION_ACCESS | UserId:{UserId} | CommissionId:{CommissionId} | IsOwner:{IsOwner}",
                userId, commissionId, false);
        else
            _audit.Information(
                "[COMMISSION] ACCESS | UserId:{UserId} | CommissionId:{CommissionId}",
                userId, commissionId);
    }

    public void CommissionCreated(int userId, int commissionId, string status, decimal amount)
        => _audit.Information(
            "[COMMISSION] CREATED | UserId:{UserId} | CommissionId:{CommissionId} | Status:{Status} | Amount:{Amount}",
            userId, commissionId, status, amount);

    public void CommissionMassAssignmentAttempt(int userId, string field, string value)
        // Campo privilegiado enviado por el cliente — posible mass assignment
        => _audit.Warning(
            "[MASS_ASSIGN] ATTEMPT | UserId:{UserId} | Field:{Field} | Value:{Value}",
            userId, field, value);

    // ── PAGOS ──────────────────────────────────────────────

    public void PaymentAccessed(int userId, int paymentId, bool isOwner)
    {
        if (!isOwner)
            _audit.Warning(
                "[BOLA] PAYMENT_ACCESS | UserId:{UserId} | PaymentId:{PaymentId} | IsOwner:{IsOwner}",
                userId, paymentId, false);
        else
            _audit.Information(
                "[PAYMENT] ACCESS | UserId:{UserId} | PaymentId:{PaymentId}",
                userId, paymentId);
    }

    public void PaymentCreated(int userId, int paymentId, decimal amount)
        => _audit.Information(
            "[PAYMENT] CREATED | UserId:{UserId} | PaymentId:{PaymentId} | Amount:{Amount}",
            userId, paymentId, amount);

    public void PaymentDeleted(int userId, int paymentId)
        => _audit.Warning(  // Warning — eliminación es operación crítica
            "[PAYMENT] DELETED | UserId:{UserId} | PaymentId:{PaymentId}",
            userId, paymentId);

    // ── SEGURIDAD ──────────────────────────────────────────

    public void AccessDenied(int userId, string resource, string reason)
        => _audit.Warning(
            "[SECURITY] ACCESS_DENIED | UserId:{UserId} | Resource:{Resource} | Reason:{Reason}",
            userId, resource, reason);

    public void SuspiciousActivity(string description, string ip, string? email = null)
        => _audit.Error(  // Error — requiere atención inmediata
            "[SECURITY] SUSPICIOUS | Description:{Description} | IP:{IP} | Email:{Email}",
            description, ip, email != null ? MaskEmail(email) : "unknown");

    // ── HELPERS ────────────────────────────────────────────

    private static string MaskEmail(string email)
    {
        // carlos@fisabank.com → car***@fisabank.com
        // Preserva suficiente info para correlacionar sin exponer el email completo
        if (string.IsNullOrEmpty(email) || !email.Contains('@'))
            return "***";

        var parts  = email.Split('@');
        var local  = parts[0];
        var domain = parts[1];
        var masked = local.Length > 3
            ? local[..3] + "***"
            : "***";

        return $"{masked}@{domain}";
    }
}
