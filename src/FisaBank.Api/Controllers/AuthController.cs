// ============================================================
// AuthController — con GlobalExceptionHandler
//
// CAMBIO CLAVE vs versión anterior:
//   ❌ Antes: catch(Exception ex) → devolvía StackTrace al cliente
//   ✅ Ahora: sin try/catch. GlobalExceptionHandler captura todo,
//             loguea en Seq, devuelve ProblemDetails sin internos.
// ============================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FisaBank.Api.Data;
using FisaBank.Api.Models;
using FisaBank.Api.Services;
using FisaBank.Api.Telemetry;

namespace FisaBank.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly FisaBankDbContext        _db;
    private readonly JwtService              _jwt;
    private readonly ILogger<AuthController> _logger;
    private readonly IAuditLogger            _audit;
    private readonly FisaBankMetrics         _metrics;

    public AuthController(
        FisaBankDbContext db, JwtService jwt,
        ILogger<AuthController> logger,
        IAuditLogger audit, FisaBankMetrics metrics)
    {
        _db = db; _jwt = jwt; _logger = logger;
        _audit = audit; _metrics = metrics;
    }

    [HttpPost("login")]
    public IActionResult Login([FromBody] LoginRequest request)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";

        // Sin try/catch. Si DB falla → GlobalExceptionHandler captura,
        // loguea en Seq, devuelve { title, status:500, traceId } al cliente.
        var user = _db.Users.FirstOrDefault(u => u.Email == request.Email);

        if (user == null)
        {
            _audit.LoginFailed(request.Email, ip, "user_not_found");
            _metrics.LoginAttempts.WithLabels("user_not_found").Inc();
            return Unauthorized(new ErrorResponse { Message = "Credenciales inválidas." });
        }

        if (!BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            _audit.LoginFailed(request.Email, ip, "invalid_password");
            _metrics.LoginAttempts.WithLabels("invalid_password").Inc();
            return Unauthorized(new ErrorResponse { Message = "Credenciales inválidas." });
        }

        user.LastLoginAt = DateTime.UtcNow;
        var (plain, hashed) = _jwt.GenerateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id, Token = hashed,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        _db.SaveChanges();

        _audit.LoginSuccess(user.Id, user.Email, ip);
        _metrics.LoginAttempts.WithLabels("success").Inc();
        _metrics.ActiveSessions.Inc();

        return Ok(new LoginResponse
        {
            Token = _jwt.GenerateAccessToken(user),
            RefreshToken = plain,
            User = MapToProfile(user),
        });
    }

    [HttpPost("register")]
    public IActionResult Register([FromBody] RegisterRequest request)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";

        if (_db.Users.Any(u => u.Email == request.Email))
            return Conflict(new ErrorResponse { Message = "Ya existe una cuenta con ese email." });

        var user = new User
        {
            Email = request.Email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
            FullName = request.FullName, PhoneNumber = request.PhoneNumber,
            Address = request.Address, IsAdmin = false, AccountBalance = 0m,
        };
        _db.Users.Add(user);
        _db.SaveChanges();

        _audit.RegisterSuccess(user.Id, user.Email, ip);

        return Created($"/api/users/{user.Id}", new LoginResponse
        {
            Token = _jwt.GenerateAccessToken(user),
            User  = MapToProfile(user),
        });
    }

    [HttpPost("refresh")]
    public IActionResult Refresh([FromBody] RefreshRequest request)
    {
        var stored = _db.RefreshTokens
            .Include(rt => rt.User)
            .FirstOrDefault(rt =>
                rt.Token     == request.RefreshToken &&
                !rt.IsRevoked &&
                rt.ExpiresAt  > DateTime.UtcNow);

        if (stored == null)
            return Unauthorized(new ErrorResponse { Message = "Refresh token inválido o expirado." });

        stored.IsRevoked = true;
        var (plain, hashed) = _jwt.GenerateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = stored.UserId, Token = hashed,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        _db.SaveChanges();

        return Ok(new LoginResponse
        {
            Token = _jwt.GenerateAccessToken(stored.User),
            RefreshToken = plain, User = MapToProfile(stored.User),
        });
    }

    [HttpPost("logout")]
    [Authorize]
    public IActionResult Logout([FromBody] RefreshRequest request)
    {
        var ip     = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";
        var userId = GetCurrentUserId();

        var token = _db.RefreshTokens
            .FirstOrDefault(rt => rt.Token == request.RefreshToken && !rt.IsRevoked);

        if (token != null) { token.IsRevoked = true; _db.SaveChanges(); }

        _audit.Logout(userId, ip);
        _metrics.ActiveSessions.Dec();
        return NoContent();
    }

    private int GetCurrentUserId()
    {
        var sub = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
               ?? User.FindFirst("sub")?.Value;
        return int.TryParse(sub, out var id) ? id : 0;
    }

    private static UserProfileResponse MapToProfile(User u) => new()
    {
        Id = u.Id, Email = u.Email, FullName = u.FullName, SSN = u.SSN,
        AccountBalance = u.AccountBalance, PhoneNumber = u.PhoneNumber,
        Address = u.Address, IsAdmin = u.IsAdmin, LastLoginAt = u.LastLoginAt,
    };
}
