// ContractsController — Logging + Métricas + BOLA tracking
// VULN-C01 y VULN-C02 intactas — pero ahora Prometheus cuenta cada BOLA
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using FisaBank.Api.Data;
using FisaBank.Api.Models;
using FisaBank.Api.Services;
using FisaBank.Api.Telemetry;

namespace FisaBank.Api.Controllers;

[ApiController]
[Route("api/contracts")]
[Authorize]
public class ContractsController : ControllerBase
{
    private readonly FisaBankDbContext             _db;
    private readonly ILogger<ContractsController> _logger;
    private readonly IAuditLogger                 _audit;
    private readonly FisaBankMetrics              _metrics;

    public ContractsController(
        FisaBankDbContext db, ILogger<ContractsController> logger,
        IAuditLogger audit, FisaBankMetrics metrics)
    { _db = db; _logger = logger; _audit = audit; _metrics = metrics; }

    [HttpGet]
    public IActionResult GetMyContracts([FromQuery] string? status, [FromQuery] string? planType)
    {
        var userId = GetCurrentUserId();
        var query  = _db.Contracts.Where(c => c.OwnerId == userId);
        if (!string.IsNullOrEmpty(status))   query = query.Where(c => c.Status   == status);
        if (!string.IsNullOrEmpty(planType)) query = query.Where(c => c.PlanType == planType);
        var contracts = query.OrderByDescending(c => c.CreatedAt).Select(c => MapToResponse(c)).ToList();
        _logger.LogDebug("Contratos listados UserId:{UserId} Count:{Count}", userId, contracts.Count);
        return Ok(contracts);
    }

    [HttpGet("{id:int}")]
    public IActionResult GetContractById(int id)
    {
        var userId   = GetCurrentUserId();
        var contract = _db.Contracts.Find(id);
        if (contract == null)
            return NotFound(new ErrorResponse { Message = $"Contrato {id} no encontrado." });

        var isOwner = contract.OwnerId == userId;
        _audit.ContractAccessed(userId, id, isOwner);

        if (!isOwner)
        {
            // BOLA detectado — Prometheus lo cuenta, Grafana lo alerta
            _metrics.BolaAccessAttempts.WithLabels("contract").Inc();
        }
        // Métrica de negocio: qué estados son más consultados
        _metrics.ContractsAccessed.WithLabels(contract.Status).Inc();

        return Ok(MapToResponse(contract));
    }

    [HttpPatch("{id:int}/status")]
    public IActionResult UpdateContractStatus(int id, [FromBody] UpdateContractStatusRequest request)
    {
        var userId   = GetCurrentUserId();
        var contract = _db.Contracts.Find(id);
        if (contract == null)
            return NotFound(new ErrorResponse { Message = $"Contrato {id} no encontrado." });

        var allowedStatuses = new[] { "active", "completed", "defaulted", "cancelled" };
        if (!allowedStatuses.Contains(request.Status))
            return BadRequest(new ErrorResponse { Message = "Estado de contrato inválido." });

        var isOwner = contract.OwnerId == userId;
        _audit.ContractAccessed(userId, id, isOwner);
        if (!isOwner) _metrics.BolaAccessAttempts.WithLabels("contract").Inc();

        var prev = contract.Status;
        contract.Status = request.Status;
        if (request.Status == "completed") contract.EndDate = DateTime.UtcNow;
        _db.SaveChanges();

        _audit.ContractStatusChanged(userId, id, prev, request.Status);
        return Ok(MapToResponse(contract));
    }

    [HttpGet("{id:int}/summary")]
    public IActionResult GetContractSummary(int id)
    {
        var userId   = GetCurrentUserId();
        var contract = _db.Contracts.Find(id);
        if (contract == null)
            return NotFound(new ErrorResponse { Message = $"Contrato {id} no encontrado." });

        var isOwner = contract.OwnerId == userId;
        _audit.ContractAccessed(userId, id, isOwner);
        if (!isOwner) _metrics.BolaAccessAttempts.WithLabels("contract").Inc();

        var monthsPaid = (int)Math.Floor((DateTime.UtcNow - contract.StartDate).TotalDays / 30);
        var paidAmount = contract.MonthlyQuota * Math.Min(monthsPaid, contract.TermMonths);

        return Ok(new
        {
            ContractNumber  = contract.ContractNumber, PlanType = contract.PlanType,
            VehicleModel    = contract.VehicleModel,   TotalAmount = contract.TotalAmount,
            PaidAmount      = paidAmount, RemainingAmount = contract.TotalAmount - paidAmount,
            MonthsPaid      = monthsPaid, TermMonths = contract.TermMonths,
            MonthlyQuota    = contract.MonthlyQuota, InterestRate = contract.InterestRate,
            Status          = contract.Status,
        });
    }

    private int GetCurrentUserId()
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return int.TryParse(sub, out var id) ? id : 0;
    }

    private static ContractResponse MapToResponse(Contract c) => new()
    {
        Id = c.Id, ContractNumber = c.ContractNumber, PlanType = c.PlanType,
        VehicleModel = c.VehicleModel, VehicleVIN = c.VehicleVIN,
        TotalAmount = c.TotalAmount, MonthlyQuota = c.MonthlyQuota,
        TermMonths = c.TermMonths, InterestRate = c.InterestRate,
        Status = c.Status, StartDate = c.StartDate, EndDate = c.EndDate,
        DealershipId = c.DealershipId, OwnerId = c.OwnerId,
    };
}

public class ContractResponse
{
    public int Id { get; set; } public string ContractNumber { get; set; } = "";
    public string PlanType { get; set; } = ""; public string VehicleModel { get; set; } = "";
    public string VehicleVIN { get; set; } = ""; public decimal TotalAmount { get; set; }
    public decimal MonthlyQuota { get; set; } public int TermMonths { get; set; }
    public decimal InterestRate { get; set; } public string Status { get; set; } = "";
    public DateTime StartDate { get; set; } public DateTime? EndDate { get; set; }
    public int DealershipId { get; set; } public int OwnerId { get; set; }
}
public class UpdateContractStatusRequest { public string Status { get; set; } = ""; }
