using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace secretaryLLMback.Models;

[Index(nameof(Email), IsUnique = true)]
public class User
{
    public int Id { get; set; }

    [Required]
    [MaxLength(200)]
    public string Email { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? Name { get; set; }

    // For email/password users; null for Google-only accounts
    [MaxLength(500)]
    public string? PasswordHash { get; set; }

    // For Google federated login
    [MaxLength(200)]
    public string? GoogleId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
}
