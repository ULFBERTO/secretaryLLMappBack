using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using secretaryLLMback.Options;
using secretaryLLMback.Services.Llm;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LlmController : ControllerBase
{
    private readonly ILlmClient _llm;
    private readonly LlmOptions _options;

    public LlmController(ILlmClient llm, IOptions<LlmOptions> options)
    {
        _llm = llm;
        _options = options.Value;
    }

    public record LlmTestRequest(string Message, int DefaultDurationMinutes = 60, string? TimeZone = null);

    public record LlmTestResponse(
        bool Enabled,
        string Provider,
        string BaseUrl,
        string Model,
        bool HasApiKey,
        string Status,
        LlmParseResult? Result
    );

    // Quick config inspection without exposing the key
    [HttpGet("config")]
    public ActionResult<object> Config()
    {
        var hasApiKey = !string.IsNullOrWhiteSpace(_options.ApiKey) ||
                        (!string.IsNullOrWhiteSpace(_options.ApiKeyFile) && System.IO.File.Exists(_options.ApiKeyFile));
        return Ok(new
        {
            _options.Enabled,
            _options.Provider,
            _options.BaseUrl,
            _options.Model,
            _options.Temperature,
            HasApiKey = hasApiKey
        });
    }

    // POST api/Llm/test
    [HttpPost("test")]
    public async Task<ActionResult<LlmTestResponse>> Test([FromBody] LlmTestRequest req, CancellationToken ct)
    {
        var hasApiKey = !string.IsNullOrWhiteSpace(_options.ApiKey) ||
                        (!string.IsNullOrWhiteSpace(_options.ApiKeyFile) && System.IO.File.Exists(_options.ApiKeyFile));

        if (!_options.Enabled)
        {
            return Ok(new LlmTestResponse(
                Enabled: false,
                Provider: _options.Provider,
                BaseUrl: _options.BaseUrl,
                Model: _options.Model,
                HasApiKey: hasApiKey,
                Status: "disabled",
                Result: null));
        }

        try
        {
            var res = await _llm.ParseScheduleAsync(req.Message, req.DefaultDurationMinutes, req.TimeZone, ct);
            if (res == null)
            {
                // Always return 200 with diagnostic status to simplify testing
                return Ok(new LlmTestResponse(
                    Enabled: true,
                    Provider: _options.Provider,
                    BaseUrl: _options.BaseUrl,
                    Model: _options.Model,
                    HasApiKey: hasApiKey,
                    Status: "no_response",
                    Result: null));
            }
            return Ok(new LlmTestResponse(
                Enabled: true,
                Provider: _options.Provider,
                BaseUrl: _options.BaseUrl,
                Model: _options.Model,
                HasApiKey: hasApiKey,
                Status: "ok",
                Result: res));
        }
        catch (Exception ex)
        {
            // Return 200 with error info to avoid 5xx at the edge during testing
            return Ok(new LlmTestResponse(
                Enabled: true,
                Provider: _options.Provider,
                BaseUrl: _options.BaseUrl,
                Model: _options.Model,
                HasApiKey: hasApiKey,
                Status: $"error: {ex.Message}",
                Result: null));
        }
    }
}
