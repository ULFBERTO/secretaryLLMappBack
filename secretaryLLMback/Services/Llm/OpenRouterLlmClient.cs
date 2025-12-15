using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using secretaryLLMback.Options;

namespace secretaryLLMback.Services.Llm;

public class OpenRouterLlmClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly LlmOptions _options;
    private readonly ILogger<OpenRouterLlmClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public OpenRouterLlmClient(HttpClient http, IOptions<LlmOptions> options, ILogger<OpenRouterLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;

        if (Uri.TryCreate((_options.BaseUrl?.TrimEnd('/') ?? "https://openrouter.ai/api/v1") + "/", UriKind.Absolute, out var baseUri))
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
            _logger.LogWarning("OpenRouter provider requires an API key. None was resolved (ApiKey/ApiKeyFile).");
            return null;
        }

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        // Optional but recommended by OpenRouter; omit or set a generic referrer/title.
        if (_http.DefaultRequestHeaders.Referrer == null)
        {
            try { _http.DefaultRequestHeaders.Referrer = new Uri("http://localhost"); } catch { /* ignore */ }
        }
        if (!_http.DefaultRequestHeaders.Contains("X-Title"))
        {
            _http.DefaultRequestHeaders.Add("X-Title", "secretaryLLM");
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

        var req = new ChatCompletionsRequest
        {
            Model = string.IsNullOrWhiteSpace(_options.Model) ? "openai/gpt-3.5-turbo" : _options.Model,
            Messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = systemPrompt },
                new() { Role = "user", Content = message }
            }
        };

        var content = new StringContent(JsonSerializer.Serialize(req, JsonOpts), Encoding.UTF8, "application/json");
        var preview = message?.Length > 120 ? message.Substring(0, 120) + "…" : message;
        _logger.LogInformation("Sending OpenRouter request to {Base}/{Path} (model={Model}). msgPreview=\"{Preview}\"", _http.BaseAddress, "chat/completions", req.Model, preview);

        using var resp = await _http.PostAsync("chat/completions", content, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("OpenRouter upstream failure: StatusCode={StatusCode}. Body={Body}", (int)resp.StatusCode, respText);
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ChatCompletionsResponse>(respText, JsonOpts);
            var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
            if (string.IsNullOrWhiteSpace(text)) return null;

            var json = ExtractFirstJsonObject(text!);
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
            _logger.LogError(ex, "OpenRouter: exception parsing response. Body={Body}", respText);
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

    private async Task<string?> ResolveApiKeyAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            return _options.ApiKey!.Trim();

        if (!string.IsNullOrWhiteSpace(_options.ApiKeyFile) && File.Exists(_options.ApiKeyFile))
        {
            try
            {
                var text = await File.ReadAllTextAsync(_options.ApiKeyFile!, ct);
                var line = text.Trim();
                if (!string.IsNullOrWhiteSpace(line)) return line;
            }
            catch { }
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
    public async Task<LlmParseResult?> ChatScheduleAsync(IEnumerable<LlmMessage> history, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default)
    {
        if (!_options.Enabled) return null;
        var apiKey = await ResolveApiKeyAsync(ct);
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (!_http.DefaultRequestHeaders.Contains("X-Title")) _http.DefaultRequestHeaders.Add("X-Title", "secretaryLLM");

        var nowLocal = DateTime.Now;
        var tzLabel = string.IsNullOrWhiteSpace(timeZone) ? TimeZoneInfo.Local.Id : timeZone;

        var systemPrompt =
            "Eres un asistente personal amigable y cercano. Hablas de forma natural, cálida y breve como un amigo que te ayuda con tu agenda. " +
            $"Fecha actual: {nowLocal:yyyy-MM-dd HH:mm}. Zona horaria: {tzLabel}. " +
            "IMPORTANTE sobre tu forma de responder:\n" +
            "- Sé breve y directo, no uses frases largas ni formales\n" +
            "- Habla como un amigo, no como un robot\n" +
            "- Usa lenguaje casual y natural en español\n" +
            "- No hagas preguntas innecesarias si ya tienes la información\n" +
            "- Ejemplos de buen tono: 'Listo, agendado', 'Perfecto, te lo anoto', 'Claro, ¿a qué hora?'\n" +
            "Debes responder SIEMPRE en formato JSON con esta estructura:\n" +
            "{ \"reply\": \"tu respuesta breve y amigable\", \"event\": { \"title\": \"...\", \"start\": \"yyyy-MM-dd HH:mm\", \"end\": \"yyyy-MM-dd HH:mm\" } }\n" +
            "Si el usuario solo conversa, 'event' puede ser null. " +
            $"Si falta duración, asume {defaultDurationMinutes} minutos. " +
            "Usa referencias relativas (hoy, mañana) correctamente. " +
            "Solo JSON raw, sin markdown ni ```.";

        var messages = new List<ChatMessage>
        {
            new() { Role = "system", Content = systemPrompt }
        };
        messages.AddRange(history.Select(h => new ChatMessage { Role = h.Role, Content = h.Content }));

        var req = new ChatCompletionsRequest
        {
            Model = string.IsNullOrWhiteSpace(_options.Model) ? "openai/gpt-3.5-turbo" : _options.Model,
            Messages = messages
        };

        var content = new StringContent(JsonSerializer.Serialize(req, JsonOpts), Encoding.UTF8, "application/json");
        _logger.LogInformation("Sending ChatScheduleAsync request. HistoryCount={Count}", history.Count());

        using var resp = await _http.PostAsync("chat/completions", content, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("OpenRouter error: {Code} {Body}", resp.StatusCode, respText);
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ChatCompletionsResponse>(respText, JsonOpts);
            var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
            if (string.IsNullOrWhiteSpace(text)) return null;

            var json = ExtractFirstJsonObject(text!);
            if (json == null)
            {
                return new LlmParseResult { Reply = text, Raw = text };
            }

            var dto = JsonSerializer.Deserialize<ParsedJsonWrapper>(json, JsonOpts);
            if (dto == null) return null;

            DateTime? start = null, end = null;
            string? title = null;

            if (dto.Event != null)
            {
                start = TryParse("yyyy-MM-dd HH:mm", dto.Event.Start) ?? TryParseIso(dto.Event.Start);
                end = TryParse("yyyy-MM-dd HH:mm", dto.Event.End) ?? TryParseIso(dto.Event.End);
                title = dto.Event.Title;
            }

            return new LlmParseResult
            {
                Reply = dto.Reply,
                Title = title,
                Start = start,
                End = end,
                Raw = text
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception parsing chat response");
            return null;
        }
    }

    private sealed class ParsedJsonWrapper
    {
        public string? Reply { get; set; }
        public ParsedJson? Event { get; set; }
    }

    public async Task<AssistantAction?> ProcessMessageAsync(string message, string eventsContext, IEnumerable<LlmMessage> history, string? timeZone = null, CancellationToken ct = default)
    {
        if (!_options.Enabled) return null;
        var apiKey = await ResolveApiKeyAsync(ct);
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var nowLocal = DateTime.Now;
        var tzLabel = string.IsNullOrWhiteSpace(timeZone) ? TimeZoneInfo.Local.Id : timeZone;

        var systemPrompt = $@"Eres un asistente de agenda amigable. Fecha actual: {nowLocal:yyyy-MM-dd HH:mm} ({nowLocal:dddd}, día {nowLocal.Day} de {nowLocal:MMMM} {nowLocal.Year}). Zona: {tzLabel}.

EVENTOS DEL USUARIO:
{eventsContext}

Tu trabajo es interpretar lo que el usuario quiere. Acciones:
- ""list"": consultar eventos
- ""create"": crear evento(s)
- ""update"": modificar evento existente
- ""delete"": eliminar evento
- ""none"": conversación

RESPONDE con este JSON:
{{
  ""action"": ""list|create|update|delete|none"",
  ""reply"": ""respuesta corta y amigable"",
  ""eventId"": ID del evento (para update/delete) o null,
  ""title"": ""título"" o null,
  ""start"": ""yyyy-MM-dd HH:mm"" o null,
  ""end"": ""yyyy-MM-dd HH:mm"" o null,
  ""location"": ""lugar"" o null,
  ""queryDate"": ""yyyy-MM-dd"" o null,
  ""queryDateEnd"": ""yyyy-MM-dd"" o null,
  ""events"": [{{""title"": ""..."", ""start"": ""yyyy-MM-dd HH:mm"", ""end"": ""yyyy-MM-dd HH:mm""}}] o null
}}

REGLAS IMPORTANTES:
- Fecha ""el 15"" o ""día 15"" = {nowLocal.Year}-{nowLocal.Month:D2}-15
- ""mañana"" = {nowLocal.AddDays(1):yyyy-MM-dd}
- ""7am"" = 07:00, ""4pm"" = 16:00, ""6pm"" = 18:00
- Duración default: 60 minutos
- Si piden VARIOS eventos, usa el array ""events"" con TODOS los eventos
- Si es UN solo evento, usa title/start/end directamente (events puede ser null)
- Sé breve, habla como amigo
- Solo JSON, sin markdown";

        var messages = new List<ChatMessage> { new() { Role = "system", Content = systemPrompt } };
        messages.AddRange(history.Select(h => new ChatMessage { Role = h.Role, Content = h.Content }));
        messages.Add(new ChatMessage { Role = "user", Content = message });

        var req = new ChatCompletionsRequest
        {
            Model = string.IsNullOrWhiteSpace(_options.Model) ? "openai/gpt-3.5-turbo" : _options.Model,
            Messages = messages
        };

        var content = new StringContent(JsonSerializer.Serialize(req, JsonOpts), Encoding.UTF8, "application/json");
        _logger.LogInformation("ProcessMessageAsync: {Message}", message.Length > 100 ? message[..100] : message);

        using var resp = await _http.PostAsync("chat/completions", content, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("LLM error: {Code}", resp.StatusCode);
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ChatCompletionsResponse>(respText, JsonOpts);
            var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
            if (string.IsNullOrWhiteSpace(text)) return null;

            var json = ExtractFirstJsonObject(text!);
            if (json == null) return new AssistantAction { Action = "none", Reply = text };

            var action = JsonSerializer.Deserialize<AssistantActionDto>(json, JsonOpts);
            if (action == null) return null;

            // Parse events array if present
            List<EventData>? events = null;
            if (action.Events != null && action.Events.Count > 0)
            {
                events = action.Events.Select(e => new EventData
                {
                    Title = e.Title,
                    Start = TryParse("yyyy-MM-dd HH:mm", e.Start) ?? TryParseIso(e.Start),
                    End = TryParse("yyyy-MM-dd HH:mm", e.End) ?? TryParseIso(e.End),
                    Location = e.Location
                }).ToList();
            }

            return new AssistantAction
            {
                Action = action.Action ?? "none",
                Reply = action.Reply ?? "",
                EventId = action.EventId,
                Title = action.Title,
                Start = TryParse("yyyy-MM-dd HH:mm", action.Start) ?? TryParseIso(action.Start),
                End = TryParse("yyyy-MM-dd HH:mm", action.End) ?? TryParseIso(action.End),
                Location = action.Location,
                QueryDate = TryParse("yyyy-MM-dd", action.QueryDate) ?? TryParseIso(action.QueryDate),
                QueryDateEnd = TryParse("yyyy-MM-dd", action.QueryDateEnd) ?? TryParseIso(action.QueryDateEnd),
                Events = events
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error parsing assistant response");
            return null;
        }
    }

    private sealed class AssistantActionDto
    {
        public string? Action { get; set; }
        public string? Reply { get; set; }
        public int? EventId { get; set; }
        public string? Title { get; set; }
        public string? Start { get; set; }
        public string? End { get; set; }
        public string? Location { get; set; }
        public string? QueryDate { get; set; }
        public string? QueryDateEnd { get; set; }
        public List<EventDataDto>? Events { get; set; }
    }

    private sealed class EventDataDto
    {
        public string? Title { get; set; }
        public string? Start { get; set; }
        public string? End { get; set; }
        public string? Location { get; set; }
    }
}
