using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using secretaryLLMback.Data;
using secretaryLLMback.Models;
using secretaryLLMback.Services;
using secretaryLLMback.Services.Llm;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AssistantSessionController(AppDbContext db, IScheduleService schedule, ILlmClient llm) : ControllerBase
{
    public record DraftEvent(string? Title, DateTime? Start, DateTime? End, string? Location, string? Description)
    {
        public DraftEvent() : this(null, null, null, null, null) { }
        public DraftEvent With(
            string? title = null,
            DateTime? start = null,
            DateTime? end = null,
            string? location = null,
            string? description = null)
        {
            return new DraftEvent(
                title ?? this.Title,
                start ?? this.Start,
                end ?? this.End,
                location ?? this.Location,
                description ?? this.Description
            );
        }
    }

    public record SessionMessageRequest(string? SessionId, string Message, bool AutoCommit = false, int DefaultDurationMinutes = 60, string? TimeZone = null);

    public record SessionMessageResponse(
        string SessionId,
        string Reply,
        bool Executed,
        AssistantController.EventDto? Created,
        IEnumerable<AssistantController.EventDto>? Conflicts,
        DateTime? ProposedStart,
        DateTime? ProposedEnd,
        DraftEvent Draft
    );

    private static readonly ConcurrentDictionary<string, (DraftEvent Draft, DateTime Updated, List<LlmMessage> History)> Sessions = new();

    [HttpPost("message")]
    public async Task<ActionResult<SessionMessageResponse>> Message([FromBody] SessionMessageRequest req, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        var sessionId = string.IsNullOrWhiteSpace(req.SessionId) ? Guid.NewGuid().ToString("N") : req.SessionId!;
        var state = Sessions.GetOrAdd(sessionId, _ => (new DraftEvent(), DateTime.UtcNow, new List<LlmMessage>()));
        var history = state.History;

        // Get user's events for context (next 30 days + past 7 days)
        var userEvents = await db.Events
            .Where(e => e.UserId == uid && e.Start >= DateTime.Today.AddDays(-7) && e.Start <= DateTime.Today.AddDays(30))
            .OrderBy(e => e.Start)
            .ToListAsync(ct);

        var eventsContext = userEvents.Count == 0 
            ? "No hay eventos programados."
            : string.Join("\n", userEvents.Select(e => $"[ID:{e.Id}] {e.Title} - {e.Start:yyyy-MM-dd HH:mm} a {e.End:HH:mm}" + (string.IsNullOrEmpty(e.Location) ? "" : $" en {e.Location}")));

        // Use LLM to interpret the message
        AssistantAction? action = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            action = await llm.ProcessMessageAsync(req.Message, eventsContext, history, req.TimeZone, timeoutCts.Token);
        }
        catch { /* timeout or error */ }

        if (action == null)
        {
            return Ok(new SessionMessageResponse(sessionId, "Lo siento, no pude procesar tu mensaje. ¿Puedes repetirlo?", false, null, null, null, null, new DraftEvent()));
        }

        // Add to history
        history.Add(new LlmMessage { Role = "user", Content = req.Message });
        history.Add(new LlmMessage { Role = "assistant", Content = action.Reply });
        Sessions[sessionId] = (state.Draft, DateTime.UtcNow, history);

        // Process action
        switch (action.Action.ToLower())
        {
            case "list":
                return await HandleListAction(sessionId, action, uid, ct);

            case "create":
                return await HandleCreateAction(sessionId, action, uid, req.AutoCommit, ct);

            case "update":
                return await HandleUpdateAction(sessionId, action, uid, ct);

            case "delete":
                return await HandleDeleteAction(sessionId, action, uid, ct);

            default:
                return Ok(new SessionMessageResponse(sessionId, action.Reply, false, null, null, null, null, new DraftEvent()));
        }
    }

    private async Task<ActionResult<SessionMessageResponse>> HandleListAction(string sessionId, AssistantAction action, int uid, CancellationToken ct)
    {
        var queryDate = action.QueryDate ?? DateTime.Today;
        var queryEnd = action.QueryDateEnd ?? queryDate;
        
        var events = await db.Events
            .Where(e => e.UserId == uid && e.Start.Date >= queryDate.Date && e.Start.Date <= queryEnd.Date)
            .OrderBy(e => e.Start)
            .ToListAsync(ct);

        string reply;
        if (events.Count == 0)
        {
            reply = action.Reply.Contains("no") ? action.Reply : $"No tienes nada para el {queryDate:d 'de' MMMM}. ¿Agendamos algo?";
        }
        else if (events.Count == 1)
        {
            var e = events[0];
            reply = $"Para el {e.Start:d 'de' MMMM} tienes {e.Title} de {e.Start:H:mm} a {e.End:H:mm}.";
        }
        else
        {
            var items = events.Select(e => $"• {e.Title} ({e.Start:d MMM} {e.Start:H:mm}-{e.End:H:mm})");
            reply = $"Tienes {events.Count} eventos:\n" + string.Join("\n", items);
        }

        return Ok(new SessionMessageResponse(sessionId, reply, false, null, null, null, null, new DraftEvent()));
    }

    private async Task<ActionResult<SessionMessageResponse>> HandleCreateAction(string sessionId, AssistantAction action, int uid, bool autoCommit, CancellationToken ct)
    {
        var history = Sessions.TryGetValue(sessionId, out var state) ? state.History : new List<LlmMessage>();

        // Handle multiple events
        if (action.Events != null && action.Events.Count > 0)
        {
            return await HandleMultipleEventsCreate(sessionId, action, uid, history, ct);
        }

        // Single event creation
        if (string.IsNullOrWhiteSpace(action.Title) || !action.Start.HasValue)
        {
            return Ok(new SessionMessageResponse(sessionId, action.Reply, false, null, null, action.Start, action.End, 
                new DraftEvent(action.Title, action.Start, action.End, action.Location, null)));
        }

        var start = action.Start.Value;
        var end = action.End ?? start.AddHours(1);
        var draft = new DraftEvent(action.Title, start, end, action.Location, null);

        // Always save draft to session (important for commit to work)
        Sessions[sessionId] = (draft, DateTime.UtcNow, history);

        // Check conflicts
        var conflicts = await schedule.GetConflictsAsync(start, end, null, uid, ct);
        if (conflicts.Count > 0 && !autoCommit)
        {
            var first = conflicts.First();
            var suggestedTime = first.End;
            return Ok(new SessionMessageResponse(sessionId, 
                $"A las {start:H:mm} ya tienes '{first.Title}'. ¿Quieres que lo agende de todas formas, o prefieres a las {suggestedTime:H:mm}?",
                false, null, 
                conflicts.Select(e => new AssistantController.EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location)),
                start, end, draft));
        }

        // Create event directly (auto-confirm for better UX)
        var entity = new EventItem
        {
            Title = action.Title,
            Start = start,
            End = end,
            Location = action.Location,
            UserId = uid
        };
        db.Events.Add(entity);
        await db.SaveChangesAsync(ct);
        
        // Clear draft after successful creation
        Sessions[sessionId] = (new DraftEvent(), DateTime.UtcNow, history);

        return Ok(new SessionMessageResponse(sessionId, 
            $"Listo, {entity.Title} agendado para el {start:d 'de' MMMM} a las {start:H:mm}.",
            true, new AssistantController.EventDto(entity.Id, entity.Title, entity.Description, entity.Start, entity.End, entity.Location),
            null, start, end, new DraftEvent()));
    }

    private async Task<ActionResult<SessionMessageResponse>> HandleMultipleEventsCreate(string sessionId, AssistantAction action, int uid, List<LlmMessage> history, CancellationToken ct)
    {
        var created = new List<string>();
        var conflictMessages = new List<string>();
        EventItem? lastCreated = null;

        foreach (var ev in action.Events!)
        {
            if (string.IsNullOrWhiteSpace(ev.Title) || !ev.Start.HasValue) continue;

            var start = ev.Start.Value;
            var end = ev.End ?? start.AddHours(1);

            // Check conflicts
            var conflicts = await schedule.GetConflictsAsync(start, end, null, uid, ct);
            if (conflicts.Count > 0)
            {
                var first = conflicts.First();
                conflictMessages.Add($"{ev.Title} a las {start:H:mm} (conflicto con '{first.Title}')");
                continue;
            }

            // Create event
            var entity = new EventItem
            {
                Title = ev.Title,
                Start = start,
                End = end,
                Location = ev.Location,
                UserId = uid
            };
            db.Events.Add(entity);
            created.Add($"{entity.Title} ({start:H:mm})");
            lastCreated = entity;
        }

        await db.SaveChangesAsync(ct);
        Sessions[sessionId] = (new DraftEvent(), DateTime.UtcNow, history);

        // Build response
        var reply = new StringBuilder();
        if (created.Count > 0)
        {
            reply.Append($"Listo, creé {created.Count} evento(s): {string.Join(", ", created)}.");
        }
        if (conflictMessages.Count > 0)
        {
            if (created.Count > 0) reply.Append(" ");
            reply.Append($"No pude crear: {string.Join(", ", conflictMessages)} por conflictos de horario.");
        }

        return Ok(new SessionMessageResponse(sessionId, 
            reply.ToString(),
            created.Count > 0,
            lastCreated != null ? new AssistantController.EventDto(lastCreated.Id, lastCreated.Title, lastCreated.Description, lastCreated.Start, lastCreated.End, lastCreated.Location) : null,
            null, null, null, new DraftEvent()));
    }

    private async Task<ActionResult<SessionMessageResponse>> HandleUpdateAction(string sessionId, AssistantAction action, int uid, CancellationToken ct)
    {
        EventItem? eventToUpdate = null;

        // Find by ID if provided
        if (action.EventId.HasValue)
        {
            eventToUpdate = await db.Events.FirstOrDefaultAsync(e => e.Id == action.EventId && e.UserId == uid, ct);
        }
        // Find by title
        else if (!string.IsNullOrWhiteSpace(action.Title))
        {
            eventToUpdate = await db.Events
                .Where(e => e.UserId == uid && e.Title.ToLower().Contains(action.Title.ToLower()))
                .OrderByDescending(e => e.Start)
                .FirstOrDefaultAsync(ct);
        }

        if (eventToUpdate == null)
        {
            return Ok(new SessionMessageResponse(sessionId, action.Reply.Contains("No") ? action.Reply : "No encontré ese evento. ¿Cuál quieres modificar?", 
                false, null, null, null, null, new DraftEvent()));
        }

        // Apply updates
        var duration = eventToUpdate.End - eventToUpdate.Start;
        if (action.Start.HasValue)
        {
            eventToUpdate.Start = action.Start.Value;
            eventToUpdate.End = action.End ?? action.Start.Value.Add(duration);
        }
        if (!string.IsNullOrWhiteSpace(action.Location))
        {
            eventToUpdate.Location = action.Location;
        }

        await db.SaveChangesAsync(ct);

        return Ok(new SessionMessageResponse(sessionId, 
            $"Listo, moví {eventToUpdate.Title} al {eventToUpdate.Start:d 'de' MMMM} a las {eventToUpdate.Start:H:mm}.",
            true, new AssistantController.EventDto(eventToUpdate.Id, eventToUpdate.Title, eventToUpdate.Description, eventToUpdate.Start, eventToUpdate.End, eventToUpdate.Location),
            null, eventToUpdate.Start, eventToUpdate.End, new DraftEvent()));
    }

    private async Task<ActionResult<SessionMessageResponse>> HandleDeleteAction(string sessionId, AssistantAction action, int uid, CancellationToken ct)
    {
        EventItem? eventToDelete = null;

        if (action.EventId.HasValue)
        {
            eventToDelete = await db.Events.FirstOrDefaultAsync(e => e.Id == action.EventId && e.UserId == uid, ct);
        }
        else if (!string.IsNullOrWhiteSpace(action.Title))
        {
            eventToDelete = await db.Events
                .Where(e => e.UserId == uid && e.Title.ToLower().Contains(action.Title.ToLower()))
                .OrderByDescending(e => e.Start)
                .FirstOrDefaultAsync(ct);
        }

        if (eventToDelete == null)
        {
            return Ok(new SessionMessageResponse(sessionId, "No encontré ese evento. ¿Cuál quieres eliminar?", 
                false, null, null, null, null, new DraftEvent()));
        }

        var title = eventToDelete.Title;
        db.Events.Remove(eventToDelete);
        await db.SaveChangesAsync(ct);

        return Ok(new SessionMessageResponse(sessionId, $"Listo, eliminé {title}.", true, null, null, null, null, new DraftEvent()));
    }

    [HttpPost("commit")] // optional explicit commit
    public async Task<ActionResult<SessionMessageResponse>> Commit([FromBody] SessionMessageRequest req, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        var sessionId = string.IsNullOrWhiteSpace(req.SessionId) ? Guid.NewGuid().ToString("N") : req.SessionId!;
        
        if (!Sessions.TryGetValue(sessionId, out var state))
        {
            return Ok(new SessionMessageResponse(sessionId, "No hay nada pendiente para confirmar.", false, null, null, null, null, new DraftEvent()));
        }
        
        var d = state.Draft;
        if (string.IsNullOrWhiteSpace(d.Title) || !d.Start.HasValue)
        {
            return Ok(new SessionMessageResponse(sessionId, "No hay evento pendiente. ¿Qué quieres agendar?", false, null, null, null, null, new DraftEvent()));
        }
        
        var start = d.Start.Value;
        var end = d.End ?? start.AddHours(1); // Default 1 hour if end is missing
        
        var entity = new EventItem
        {
            Title = d.Title!,
            Description = d.Description,
            Start = start,
            End = end,
            Location = string.IsNullOrWhiteSpace(d.Location) ? null : d.Location,
            UserId = uid
        };
        db.Events.Add(entity);
        await db.SaveChangesAsync(ct);
        
        // Clear draft but keep session history
        Sessions[sessionId] = (new DraftEvent(), DateTime.UtcNow, state.History);
        
        return Ok(new SessionMessageResponse(
            SessionId: sessionId,
            Reply: $"Listo, {entity.Title} agendado para el {start:d 'de' MMMM} a las {start:H:mm}.",
            Executed: true,
            Created: new AssistantController.EventDto(entity.Id, entity.Title, entity.Description, entity.Start, entity.End, entity.Location),
            Conflicts: null,
            ProposedStart: entity.Start,
            ProposedEnd: entity.End,
            Draft: new DraftEvent()
        ));
    }

}
