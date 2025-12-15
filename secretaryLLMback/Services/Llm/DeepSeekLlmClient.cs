using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using secretaryLLMback.Options;
using Microsoft.Extensions.Logging;

namespace secretaryLLMback.Services.Llm;

public class DeepSeekLlmClient : ILlmClient
{
    public Task<LlmParseResult?> ChatScheduleAsync(IEnumerable<LlmMessage> history, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default)
    {
        return Task.FromResult<LlmParseResult?>(null);
    }
    private readonly HttpClient _http;
    private readonly LlmOptions _options;
    private readonly ILogger<DeepSeekLlmClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public DeepSeekLlmClient(HttpClient http, IOptions<LlmOptions> options, ILogger<DeepSeekLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;

        if (Uri.TryCreate(_options.BaseUrl?.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            _http.BaseAddress = baseUri;
        }
    }

    public async Task<LlmParseResult?> ParseScheduleAsync(string message, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("LLM is disabled via configuration. Skipping ParseScheduleAsync.");
            return null;
        }

        var apiKey = await ResolveApiKeyAsync(ct);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("LLM is enabled but no API key could be resolved (ApiKey/ApiKeyFile).");
            return null;
        }

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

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

        var req = new ChatCompletionsRequest
        {
            Model = _options.Model,
            Temperature = _options.Temperature,
            Messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = systemPrompt },
                new() { Role = "user", Content = message }
            }
        };

        var content = new StringContent(JsonSerializer.Serialize(req, JsonOpts), Encoding.UTF8, "application/json");
        var preview = message?.Length > 120 ? message.Substring(0, 120) + "…" : message;
        _logger.LogInformation("Sending LLM request to {Base}/{Path} (model={Model}, temp={Temp}). msgPreview=\"{Preview}\"", _http.BaseAddress, "chat/completions", _options.Model, _options.Temperature, preview);
        using var resp = await _http.PostAsync("chat/completions", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string errorBody = string.Empty;
            try { errorBody = await resp.Content.ReadAsStringAsync(ct); } catch { /* ignore */ }
            _logger.LogWarning("LLM upstream failure: StatusCode={StatusCode}. Body={Body}", (int)resp.StatusCode, errorBody);
            return null;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        var parsed = JsonSerializer.Deserialize<ChatCompletionsResponse>(body, JsonOpts);
        var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // Try to extract JSON object from content, stripping code fences if present
        var json = ExtractFirstJsonObject(text!);
        if (json == null)
            return null;

        try
        {
            var dto = JsonSerializer.Deserialize<ParsedJson>(json, JsonOpts);
            if (dto == null) return null;

            DateTime? start = TryParse("yyyy-MM-dd HH:mm", dto.Start)
                               ?? TryParseIso(dto.Start);
            DateTime? end = TryParse("yyyy-MM-dd HH:mm", dto.End)
                             ?? TryParseIso(dto.End);

            return new LlmParseResult
            {
                Title = dto.Title,
                Start = start,
                End = end,
                Raw = text
            };
        }
        catch
        {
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
        // Remove code fences if present
        var cleaned = Regex.Replace(text, "^```[a-zA-Z]*\\s*|\\s*```$", string.Empty, RegexOptions.Multiline);
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            return cleaned.Substring(start, end - start + 1);
        }
        return null;
    }

    private async Task<string?> ResolveApiKeyAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            return _options.ApiKey!.Trim();

        if (!string.IsNullOrWhiteSpace(_options.ApiKeyFile) && File.Exists(_options.ApiKeyFile))
        {
            try
            {
                var text = await File.ReadAllTextAsync(_options.ApiKeyFile!, ct);
                // Try to find token starting with sk-
                var m = Regex.Match(text, @"sk-[A-Za-z0-9]+");
                if (m.Success) return m.Value.Trim();
                // Or accept a plain key if file only contains the key
                var line = text.Trim();
                if (!string.IsNullOrWhiteSpace(line)) return line;
            }
            catch
            {
                // ignore
            }
        }
        return null;
    }

    private sealed class ChatMessage
    {
        public string Role { get; set; } = string.Empty; // system, user, assistant
        public string Content { get; set; } = string.Empty;
    }

    private sealed class ChatCompletionsRequest
    {
        public string Model { get; set; } = string.Empty;
        public double Temperature { get; set; }
        public List<ChatMessage> Messages { get; set; } = new();
    }

    private sealed class ChatCompletionsResponse
    {
        public List<Choice> Choices { get; set; } = new();
    }

    private sealed class Choice
    {
        public ChatMessage Message { get; set; } = new();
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
