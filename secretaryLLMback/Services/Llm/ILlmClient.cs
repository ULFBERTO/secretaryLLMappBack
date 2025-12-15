using System.Text.Json.Serialization;

namespace secretaryLLMback.Services.Llm;

public class LlmParseResult
{
    public string? Reply { get; set; }
    public string? Title { get; set; }
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public string? Raw { get; set; }
}

public class LlmMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
}

// Event data for create/update
public class EventData
{
    public string? Title { get; set; }
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public string? Location { get; set; }
}

// Full assistant response with action
public class AssistantAction
{
    public string Action { get; set; } = "none"; // none, list, create, update, delete
    public string Reply { get; set; } = "";
    public int? EventId { get; set; } // For update/delete
    public string? Title { get; set; }
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public string? Location { get; set; }
    public DateTime? QueryDate { get; set; } // For list queries
    public DateTime? QueryDateEnd { get; set; } // For range queries
    public List<EventData>? Events { get; set; } // For multiple events creation
}

public interface ILlmClient
{
    Task<LlmParseResult?> ParseScheduleAsync(string message, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default);
    Task<LlmParseResult?> ChatScheduleAsync(IEnumerable<LlmMessage> history, int defaultDurationMinutes = 60, string? timeZone = null, CancellationToken ct = default);
    Task<AssistantAction?> ProcessMessageAsync(string message, string eventsContext, IEnumerable<LlmMessage> history, string? timeZone = null, CancellationToken ct = default);
}
