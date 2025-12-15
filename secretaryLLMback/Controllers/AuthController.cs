using Google.Apis.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using secretaryLLMback.Data;
using secretaryLLMback.Models;
using secretaryLLMback.Options;
using secretaryLLMback.Services.Security;
using System.Security.Claims;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController(AppDbContext db, IPasswordHasher<User> hasher, ITokenService tokens, IOptions<JwtOptions> jwt, IOptions<GoogleOptions> google) : ControllerBase
{
    public record RegisterRequest(string Email, string Password, string? Name);
    public record LoginRequest(string Email, string Password);
    public record GoogleLoginRequest(string IdToken);
    public record RefreshRequest(string RefreshToken);
    public record UserDto(int Id, string Email, string? Name);
    public record AuthResponse(string AccessToken, string RefreshToken, UserDto User);

    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Register([FromBody] RegisterRequest req, CancellationToken ct)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
            return Conflict(new { message = "Email ya registrado" });

        var user = new User { Email = email, Name = req.Name?.Trim() };
        user.PasswordHash = hasher.HashPassword(user, req.Password);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        var access = tokens.GenerateAccessToken(user);
        var refresh = tokens.GenerateRefreshToken(user, jwt.Value.RefreshTokenDays);
        db.RefreshTokens.Add(refresh);
        await db.SaveChangesAsync(ct);

        return Ok(new AuthResponse(access, refresh.Token, new UserDto(user.Id, user.Email, user.Name)));
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user == null) return Unauthorized(new { message = "Credenciales inválidas" });
        var result = hasher.VerifyHashedPassword(user, user.PasswordHash ?? string.Empty, req.Password);
        if (result == PasswordVerificationResult.Failed)
            return Unauthorized(new { message = "Credenciales inválidas" });

        var access = tokens.GenerateAccessToken(user);
        var refresh = tokens.GenerateRefreshToken(user, jwt.Value.RefreshTokenDays);
        db.RefreshTokens.Add(refresh);
        await db.SaveChangesAsync(ct);
        return Ok(new AuthResponse(access, refresh.Token, new UserDto(user.Id, user.Email, user.Name)));
    }

    [HttpPost("google")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Google([FromBody] GoogleLoginRequest req, CancellationToken ct)
    {
        var settings = new GoogleJsonWebSignature.ValidationSettings
        {
            Audience = new[] { google.Value.ClientId }
        };
        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(req.IdToken, settings);
        }
        catch (Exception ex)
        {
            return Unauthorized(new { message = $"Token de Google inválido: {ex.Message}" });
        }

        var email = (payload.Email ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email)) return Unauthorized(new { message = "Email no presente en token" });
        var googleId = payload.Subject;

        var user = await db.Users.FirstOrDefaultAsync(u => u.GoogleId == googleId || u.Email == email, ct);
        if (user == null)
        {
            user = new User { Email = email, Name = payload.Name, GoogleId = googleId };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            // Link GoogleId if missing
            if (string.IsNullOrEmpty(user.GoogleId))
            {
                user.GoogleId = googleId;
                await db.SaveChangesAsync(ct);
            }
        }

        var access = tokens.GenerateAccessToken(user);
        var refresh = tokens.GenerateRefreshToken(user, jwt.Value.RefreshTokenDays);
        db.RefreshTokens.Add(refresh);
        await db.SaveChangesAsync(ct);
        return Ok(new AuthResponse(access, refresh.Token, new UserDto(user.Id, user.Email, user.Name)));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Refresh([FromBody] RefreshRequest req, CancellationToken ct)
    {
        var rt = await db.RefreshTokens.Include(r => r.User).FirstOrDefaultAsync(r => r.Token == req.RefreshToken, ct);
        if (rt == null || !rt.IsActive) return Unauthorized(new { message = "Refresh token inválido" });
        // Rotate token (revoke old and issue new)
        rt.RevokedAt = DateTime.UtcNow;
        var user = rt.User;
        var access = tokens.GenerateAccessToken(user);
        var refresh = tokens.GenerateRefreshToken(user, jwt.Value.RefreshTokenDays);
        db.RefreshTokens.Add(refresh);
        await db.SaveChangesAsync(ct);
        return Ok(new AuthResponse(access, refresh.Token, new UserDto(user.Id, user.Email, user.Name)));
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<UserDto>> Me(CancellationToken ct)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, ct);
        if (u == null) return Unauthorized();
        return Ok(new UserDto(u.Id, u.Email, u.Name));
    }

    /// <summary>
    /// Diagnostic endpoint to validate a token without requiring authentication.
    /// Returns details about why a token might be invalid.
    /// </summary>
    [HttpPost("validate-token")]
    [AllowAnonymous]
    public ActionResult ValidateToken([FromBody] ValidateTokenRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Token))
            return BadRequest(new { valid = false, error = "Token is empty" });

        try
        {
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            
            // First, try to read the token without validation
            if (!handler.CanReadToken(req.Token))
                return Ok(new { valid = false, error = "Token format is invalid - cannot be read as JWT" });

            var jwtToken = handler.ReadJwtToken(req.Token);
            
            var tokenInfo = new
            {
                issuer = jwtToken.Issuer,
                audience = jwtToken.Audiences.FirstOrDefault(),
                validFrom = jwtToken.ValidFrom,
                validTo = jwtToken.ValidTo,
                claims = jwtToken.Claims.Select(c => new { c.Type, c.Value }).ToList(),
                serverTimeUtc = DateTime.UtcNow,
                isExpired = jwtToken.ValidTo < DateTime.UtcNow,
                isNotYetValid = jwtToken.ValidFrom > DateTime.UtcNow,
                expectedIssuer = jwt.Value.Issuer,
                expectedAudience = jwt.Value.Audience,
                issuerMatch = jwtToken.Issuer == jwt.Value.Issuer,
                audienceMatch = jwtToken.Audiences.Contains(jwt.Value.Audience)
            };

            // Now try full validation
            var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                System.Text.Encoding.UTF8.GetBytes(jwt.Value.Secret));
            
            var validationParams = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ValidateIssuer = !string.IsNullOrWhiteSpace(jwt.Value.Issuer),
                ValidIssuer = jwt.Value.Issuer,
                ValidateAudience = !string.IsNullOrWhiteSpace(jwt.Value.Audience),
                ValidAudience = jwt.Value.Audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(5)
            };

            try
            {
                handler.ValidateToken(req.Token, validationParams, out _);
                return Ok(new { valid = true, tokenInfo });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException)
            {
                return Ok(new { valid = false, error = "Token has expired", tokenInfo });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenNotYetValidException)
            {
                return Ok(new { valid = false, error = "Token is not yet valid (nbf claim)", tokenInfo });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenInvalidSignatureException)
            {
                return Ok(new { valid = false, error = "Token signature is invalid", tokenInfo });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenInvalidIssuerException)
            {
                return Ok(new { valid = false, error = "Token issuer is invalid", tokenInfo });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenInvalidAudienceException)
            {
                return Ok(new { valid = false, error = "Token audience is invalid", tokenInfo });
            }
            catch (Exception ex)
            {
                return Ok(new { valid = false, error = $"Validation failed: {ex.Message}", tokenInfo });
            }
        }
        catch (Exception ex)
        {
            return Ok(new { valid = false, error = $"Error processing token: {ex.Message}" });
        }
    }

    public record ValidateTokenRequest(string Token);

    /// <summary>
    /// Debug endpoint - shows exactly what headers the server receives
    /// </summary>
    [HttpGet("debug-headers")]
    [AllowAnonymous]
    public ActionResult DebugHeaders()
    {
        var headers = Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString());
        var authHeader = Request.Headers["Authorization"].FirstOrDefault();
        var customAuthHeader = Request.Headers["X-Auth-Token"].FirstOrDefault();
        
        return Ok(new
        {
            serverTimeUtc = DateTime.UtcNow,
            hasAuthHeader = !string.IsNullOrEmpty(authHeader),
            authHeaderLength = authHeader?.Length ?? 0,
            authHeaderPreview = authHeader?.Length > 50 ? authHeader.Substring(0, 50) + "..." : authHeader,
            hasCustomAuthHeader = !string.IsNullOrEmpty(customAuthHeader),
            customAuthHeaderLength = customAuthHeader?.Length ?? 0,
            customAuthHeaderPreview = customAuthHeader?.Length > 50 ? customAuthHeader.Substring(0, 50) + "..." : customAuthHeader,
            totalHeaderCount = headers.Count,
            allHeaderNames = headers.Keys.ToList(),
            allHeaders = headers
        });
    }
}

