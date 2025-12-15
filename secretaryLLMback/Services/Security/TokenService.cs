using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using secretaryLLMback.Models;
using secretaryLLMback.Options;

namespace secretaryLLMback.Services.Security;

public class TokenService : ITokenService
{
    private readonly JwtOptions _jwt;
    private readonly ILogger<TokenService> _logger;

    public TokenService(IOptions<JwtOptions> jwtOptions, ILogger<TokenService> logger)
    {
        _jwt = jwtOptions.Value;
        _logger = logger;

        // Log JWT configuration at startup
        _logger.LogInformation("TokenService initialized - Secret length: {SecretLen}, Issuer: {Issuer}, Audience: {Audience}, AccessTokenMinutes: {Mins}",
            _jwt.Secret?.Length ?? 0,
            _jwt.Issuer,
            _jwt.Audience,
            _jwt.AccessTokenMinutes);

        if (string.IsNullOrWhiteSpace(_jwt.Secret))
        {
            _logger.LogError("JWT Secret is empty or not configured!");
        }
    }

    public string GenerateAccessToken(User user)
    {
        _logger.LogDebug("Generating access token for user {UserId} ({Email})", user.Id, user.Email);

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwt.Secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var now = DateTime.UtcNow;
        var expires = now.AddMinutes(_jwt.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Name ?? user.Email)
        };

        var token = new JwtSecurityToken(
            issuer: _jwt.Issuer,
            audience: _jwt.Audience,
            claims: claims,
            notBefore: now,
            expires: expires,
            signingCredentials: creds
        );

        var tokenString = new JwtSecurityTokenHandler().WriteToken(token);
        _logger.LogDebug("Generated token - Issuer: {Issuer}, Audience: {Aud}, Expires: {Exp}, TokenLen: {Len}",
            _jwt.Issuer, _jwt.Audience, expires, tokenString.Length);

        return tokenString;
    }

    public RefreshToken GenerateRefreshToken(User user, int daysValid)
    {
        // Random 128-bit token encoded as Base64Url
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Base64UrlEncoder.Encode(bytes);
        return new RefreshToken
        {
            Token = token,
            UserId = user.Id,
            ExpiresAt = DateTime.UtcNow.AddDays(daysValid)
        };
    }
}

