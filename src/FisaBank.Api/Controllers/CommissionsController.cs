// CommissionsController — Logging + Métricas (mass assignment tracking)
// VULN-M01/M02/M03 intactas
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using FisaBank.Api.Data;
using FisaBank.Api.Models;
using FisaBank.Api.Services;
using FisaBank.Api.Telemetry;

namespace FisaBank.Api.Controllers;

[ApiController]
[Route("api/commissions")]
[Authorize]
public class CommissionsController : ControllerBase
{
    private readonly FisaBankDbContext               _db;
    private readonly ILogger<CommissionsController> _logger;
    private readonly IAuditLogger                   _audit;
    private readonly FisaBankMetrics                _metrics;

    public CommissionsController(
        FisaBankDbContext db, ILogger<CommissionsController> logger,
        IAuditLogger audit, FisaBankMetrics metrics)
    { _db = db; _logger = logger; _audit = audit; _metrics = metrics; }

    [HttpGet]
    public IActionResult GetMyCommissions([FromQuery] string? status)
    {
        var userId = GetCurrentUserId();
        var query  = _db.Commissions.Where(cm => cm.AdvisorId == userId);
        if (!string.IsNullOrEmpty(status)) query = query.Where(cm => cm.Status == status);
        var list = query.OrderByDescending(cm => cm.CreatedAt).Select(cm => MapToResponse(cm)).ToList();
        return Ok(list);
    }

    [HttpGet("{id:int}")]
    public IActionResult GetCommissionById(int id)
    {
        var userId     = GetCurrentUserId();
        var commission = _db.Commissions.Find(id);
        if (commission == null)
            return NotFound(new ErrorResponse { Message = $"Comisión {id} no encontrada." });

        var isOwner = commission.AdvisorId == userId;
        _audit.CommissionAccessed(userId, id, isOwner);
        if (!isOwner) _metrics.BolaAccessAttempts.WithLabels("commission").Inc();

        return Ok(MapToResponse(commission));
    }

    [HttpPost]
    public IActionResult CreateCommission([FromBody] CreateCommissionRequest request)
    {
        var userId = GetCurrentUserId();

        var contract = _db.Contracts.Find(request.ContractId);
        if (contract == null)
            return NotFound(new ErrorResponse { Message = $"Contrato {request.ContractId} no encontrado." });

        // VULN-M01 — mass assignment: status del cliente
        if (request.Status != "pending")
        {
            _audit.CommissionMassAssignmentAttempt(userId, "status", request.Status);
            _metrics.MassAssignmentAttempts.WithLabels("status").Inc();
        }
        if (!string.IsNullOrEmpty(request.ApprovedBy))
        {
            _audit.CommissionMassAssignmentAttempt(userId, "approvedBy", request.ApprovedBy);
            _metrics.MassAssignmentAttempts.WithLabels("approvedBy").Inc();
        }

        var commission = new Commission
        {
            ContractId = request.ContractId, DealershipId = request.DealershipId,
            AdvisorId = userId, Amount = request.Amount, Currency = "COP",
            Status = request.Status, ApprovedBy = request.ApprovedBy,
            Notes = request.Notes, CreatedAt = DateTime.UtcNow,
        };
        _db.Commissions.Add(commission);
        _db.SaveChanges();

        _audit.CommissionCreated(userId, commission.Id, commission.Status, commission.Amount);
        _metrics.CommissionsCreated.WithLabels(commission.Status).Inc();
        // Histograma de montos — permite detectar montos anómalos en Grafana
        _metrics.CommissionAmounts.Observe((double)commission.Amount);

        return Created($"/api/commissions/{commission.Id}", MapToResponse(commission));
    }

    [HttpPatch("{id:int}/notes")]
    public IActionResult UpdateNotes(int id, [FromBody] UpdateCommissionNotesRequest request)
    {
        var userId     = GetCurrentUserId();
        var commission = _db.Commissions.FirstOrDefault(cm => cm.Id == id && cm.AdvisorId == userId);
        if (commission == null)
            return NotFound(new ErrorResponse { Message = $"Comisión {id} no encontrada." });
        commission.Notes = request.Notes;
        _db.SaveChanges();
        return Ok(MapToResponse(commission));
    }

    private int GetCurrentUserId()
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return int.TryParse(sub, out var id) ? id : 0;
    }

    private static CommissionResponse MapToResponse(Commission cm) => new()
    {
        Id = cm.Id, ContractId = cm.ContractId, DealershipId = cm.DealershipId,
        AdvisorId = cm.AdvisorId, Amount = cm.Amount, Currency = cm.Currency,
        Status = cm.Status, ApprovedBy = cm.ApprovedBy, Notes = cm.Notes,
        CreatedAt = cm.CreatedAt, PaidAt = cm.PaidAt,
    };
}

public class CommissionResponse
{
    public int Id { get; set; } public int ContractId { get; set; }
    public int DealershipId { get; set; } public int AdvisorId { get; set; }
    public decimal Amount { get; set; } public string Currency { get; set; } = "";
    public string Status { get; set; } = ""; public string ApprovedBy { get; set; } = "";
    public string Notes { get; set; } = ""; public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
}
public class CreateCommissionRequest
{
    public int ContractId { get; set; } public int DealershipId { get; set; }
    public decimal Amount { get; set; } public string Status { get; set; } = "pending";
    public string ApprovedBy { get; set; } = ""; public string Notes { get; set; } = "";
}
public class UpdateCommissionNotesRequest { public string Notes { get; set; } = ""; }
