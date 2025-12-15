using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using secretaryLLMback.Options;

namespace secretaryLLMback.Services.Llm;

public class ApiFreeLlmClient : ILlmClient
{
    public Task<LlmParseResult?> ChatScheduleAsync(IEnumerable<LlmMessage> history, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default)
    {
        return Task.FromResult<LlmParseResult?>(null);
    }
    private readonly HttpClient _http;
    private readonly LlmOptions _options;
    private readonly ILogger<ApiFreeLlmClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public ApiFreeLlmClient(HttpClient http, IOptions<LlmOptions> options, ILogger<ApiFreeLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? "https://apifreellm.com/api/"
            : _options.BaseUrl.TrimEnd('/') + "/";
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            _http.BaseAddress = baseUri;
        }

        // Free plan does not require an API key; do not set Authorization header by default.
        // If later you enable premium and place an ApiKey, you can uncomment below to send it.
        // if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        //     _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    public async Task<LlmParseResult?> ParseScheduleAsync(string message, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("LLM is disabled via configuration. Skipping ParseScheduleAsync.");
            return null;
        }

        var nowLocal = DateTime.Now;
        var tzLabel = string.IsNullOrWhiteSpace(timeZone) ? TimeZoneInfo.Local.Id : timeZone;
        var systemPrompt =
            "Eres un asistente que extrae datos de programación a partir de lenguaje natural en español. " +
            "Contexto de fecha/hora: la fecha y hora actuales son '" + nowLocal.ToString("yyyy-MM-dd HH:mm") + "'" +
            " y la zona horaria reportada por el cliente es '" + tzLabel + "'. " +
            "Interpreta correctamente referencias relativas como 'hoy', 'mañana', 'pasado mañana', 'próximo lunes/martes/...', " +
            "y horas con formato de 12 horas (ej. 9am, 3pm). Convierte todo a formato de 24 horas. " +
            "Devuelve exclusivamente JSON plano con las claves: title (string), start (string), end (string). " +
            "El formato de fecha y hora DEBE ser exactamente 'yyyy-MM-dd HH:mm' en la zona indicada. " +
            $"Si no hay duración explícita, calcula end = start + {defaultDurationMinutes} minutos. " +
            "No incluyas texto adicional, ni explicaciones, ni bloques de código; solo el JSON.";

        var combined = systemPrompt + "\n\nUsuario: " + message;

        var payload = new { message = combined };
        var content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json");

        var preview = message?.Length > 120 ? message.Substring(0, 120) + "…" : message;
        _logger.LogInformation("Sending ApiFreeLLM request to {Base}/{Path}. msgPreview=\"{Preview}\"", _http.BaseAddress, "chat", preview);
        using var resp = await _http.PostAsync("chat", content, ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            var api = JsonSerializer.Deserialize<ApiFreeResponse>(body, JsonOpts);
            if (api == null)
            {
                _logger.LogWarning("ApiFreeLLM: empty/invalid JSON response: {Body}", body);
                return null;
            }
            if (!string.Equals(api.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("ApiFreeLLM: status={Status}, error={Error}, retry_after={Retry}", api.Status, api.Error, api.RetryAfter);
                return null;
            }
            var text = api.Response;
            if (string.IsNullOrWhiteSpace(text)) return null;

            var json = ExtractFirstJsonObject(text);
            if (json == null) return null;

            var dto = JsonSerializer.Deserialize<ParsedJson>(json, JsonOpts);
            if (dto == null) return null;

            DateTime? start = TryParse("yyyy-MM-dd HH:mm", dto.Start) ?? TryParseIso(dto.Start);
            DateTime? end = TryParse("yyyy-MM-dd HH:mm", dto.End) ?? TryParseIso(dto.End);

            return new LlmParseResult
            {
                Title = dto.Title,
                Start = start,
                End = end,
                Raw = text
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApiFreeLLM: exception parsing response. Body={Body}", body);
            return null;
        }
    }

    private static DateTime? TryParse(string format, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value, format, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var dt))
        {
            return dt;
        }
        return null;
    }

    private static DateTime? TryParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParse(value, out var dt)) return dt;
        return null;
    }

    private static string? ExtractFirstJsonObject(string text)
    {
        var cleaned = Regex.Replace(text, "^```[a-zA-Z]*\\s*|\\s*```$", string.Empty, RegexOptions.Multiline);
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            return cleaned.Substring(start, end - start + 1);
        }
        return null;
    }

    private sealed class ApiFreeResponse
    {
        public string? Status { get; set; }
        public string? Response { get; set; }
        public string? Error { get; set; }
        public int? RetryAfter { get; set; }
    }

    private sealed class ParsedJson
    {
        public string? Title { get; set; }
        public string? Start { get; set; }
        public string? End { get; set; }
    }

    public Task<AssistantAction?> ProcessMessageAsync(string message, string eventsContext, IEnumerable<LlmMessage> history, string? timeZone = null, CancellationToken ct = default)
    {
        // Not implemented for this client - return null to fallback
        return Task.FromResult<AssistantAction?>(null);
    }
}
