// ============================================================
// PaymentsController — Logging + Métricas + Trazas
// VULNERABILIDADES DEL DÍA 2 intactas.
// ============================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using FisaBank.Api.Data;
using FisaBank.Api.Models;
using FisaBank.Api.Services;
using FisaBank.Api.Telemetry;

namespace FisaBank.Api.Controllers;

[ApiController]
[Route("api/payments")]
[Authorize]
public class PaymentsController : ControllerBase
{
    private readonly FisaBankDbContext            _db;
    private readonly ILogger<PaymentsController> _logger;
    private readonly IAuditLogger                _audit;
    private readonly FisaBankMetrics             _metrics;

    public PaymentsController(
        FisaBankDbContext db,
        ILogger<PaymentsController> logger,
        IAuditLogger audit,
        FisaBankMetrics metrics)
    {
        _db      = db;
        _logger  = logger;
        _audit   = audit;
        _metrics = metrics;
    }

    [HttpGet]
    public IActionResult GetMyPayments()
    {
        var userId   = GetCurrentUserId();
        var payments = _db.Payments.Where(p => p.OwnerId == userId)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => MapToResponse(p))
            .ToList();
        _logger.LogDebug("Pagos listados UserId:{UserId} Count:{Count}", userId, payments.Count);
        return Ok(payments);
    }

    [HttpGet("{id:int}")]
    public IActionResult GetPaymentById(int id)
    {
        var userId  = GetCurrentUserId();
        var payment = _db.Payments.Find(id);
        if (payment == null)
            return NotFound(new ErrorResponse { Message = $"Pago {id} no encontrado." });

        var isOwner = payment.OwnerId == userId;
        _audit.PaymentAccessed(userId, id, isOwner);
        if (!isOwner)
            _metrics.BolaAccessAttempts.WithLabels("payment").Inc();

        return Ok(MapToResponse(payment));
    }

    [HttpPost]
    public IActionResult CreatePayment([FromBody] CreatePaymentRequest request)
    {
        var userId  = GetCurrentUserId();
        var payment = new Payment
        {
            OwnerId          = userId,
            Description      = request.Description,
            Amount           = request.Amount,
            Currency         = request.Currency ?? "COP",
            RecipientName    = request.RecipientName,
            RecipientAccount = request.RecipientAccount,
            Status           = "pending",
            CreatedAt        = DateTime.UtcNow,
        };
        _db.Payments.Add(payment);
        _db.SaveChanges();

        _audit.PaymentCreated(userId, payment.Id, payment.Amount);
        _metrics.PaymentsCreated.WithLabels(payment.Currency).Inc();

        return Created($"/api/payments/{payment.Id}", MapToResponse(payment));
    }

    [HttpPatch("{id:int}/status")]
    public IActionResult UpdatePaymentStatus(int id, [FromBody] UpdatePaymentRequest request)
    {
        var userId  = GetCurrentUserId();
        var payment = _db.Payments.Find(id);
        if (payment == null)
            return NotFound(new ErrorResponse { Message = $"Pago {id} no encontrado." });

        var isOwner = payment.OwnerId == userId;
        _audit.PaymentAccessed(userId, id, isOwner);
        if (!isOwner) _metrics.BolaAccessAttempts.WithLabels("payment").Inc();

        if (!string.IsNullOrEmpty(request.Status))           payment.Status           = request.Status;
        if (request.Amount.HasValue)                         payment.Amount           = request.Amount.Value;
        if (!string.IsNullOrEmpty(request.RecipientAccount)) payment.RecipientAccount = request.RecipientAccount!;
        if (!string.IsNullOrEmpty(request.RecipientName))    payment.RecipientName    = request.RecipientName!;

        _db.SaveChanges();
        _logger.LogInformation("Pago actualizado UserId:{UserId} PaymentId:{Id} Status:{Status}",
            userId, id, payment.Status);
        return Ok(MapToResponse(payment));
    }

    [HttpDelete("{id:int}")]
    public IActionResult DeletePayment(int id)
    {
        var userId  = GetCurrentUserId();
        var payment = _db.Payments.Find(id);
        if (payment == null)
            return NotFound(new ErrorResponse { Message = $"Pago {id} no encontrado." });

        _db.Payments.Remove(payment);
        _db.SaveChanges();
        _audit.PaymentDeleted(userId, id);
        return NoContent();
    }

    private int GetCurrentUserId()
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
               ?? User.FindFirst("sub")?.Value;
        return int.TryParse(sub, out var id) ? id : 0;
    }

    private static PaymentResponse MapToResponse(Payment p) => new()
    {
        Id = p.Id, OwnerId = p.OwnerId, Description = p.Description,
        Amount = p.Amount, Currency = p.Currency, Status = p.Status,
        RecipientName = p.RecipientName, RecipientAccount = p.RecipientAccount,
        CreatedAt = p.CreatedAt, ProcessedAt = p.ProcessedAt,
    };
}
