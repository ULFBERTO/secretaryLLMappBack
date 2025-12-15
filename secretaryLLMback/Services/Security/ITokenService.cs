using secretaryLLMback.Models;
using System.Threading.Tasks;

namespace secretaryLLMback.Services.Security;

public interface ITokenService
{
    string GenerateAccessToken(User user);
    RefreshToken GenerateRefreshToken(User user, int daysValid);
}
