using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using secretaryLLMback.Data;
using secretaryLLMback.Models;
using secretaryLLMback.Services;
using secretaryLLMback.Services.Llm;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AssistantController(AppDbContext db, IScheduleService schedule, ILlmClient llm) : ControllerBase
{
    public record AssistantRequest(
        string Message,
        bool AutoCommit = false,
        int DefaultDurationMinutes = 60,
        string? TimeZone = null
    );

    public record AssistantResponse(
        string Summary,
        string? Title,
        bool Executed,
        EventDto? Created,
        IEnumerable<EventDto>? Conflicts,
        DateTime? ProposedStart,
        DateTime? ProposedEnd
    );

    public record EventDto(int Id, string Title, string? Description, DateTime Start, DateTime End, string? Location);

    [HttpPost]
    public async Task<ActionResult<AssistantResponse>> Post([FromBody] AssistantRequest req, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        // Try LLM first
        string? title = null;
        DateTime? start = null;
        DateTime? end = null;
        string? location = null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var llmResult = await llm.ParseScheduleAsync(req.Message, req.DefaultDurationMinutes, req.TimeZone, timeoutCts.Token);
            if (llmResult != null)
            {
                title = llmResult.Title;
                start = llmResult.Start;
                end = llmResult.End;
            }
        }
        catch (OperationCanceledException)
        {
            // timeout -> fallback
        }
        catch
        {
            // other LLM errors -> fallback
        }

        if (start == null || end == null || string.IsNullOrWhiteSpace(title))
        {
            (title, start, end) = TryParseSpanish(req.Message, req.DefaultDurationMinutes);
        }

        // Prefer a specific title from 'con <nombre>' if present
        var name = ExtractNameAfterCon(req.Message);
        if (!string.IsNullOrWhiteSpace(name))
        {
            title = $"Reunión {name}";
        }

        // Extract location (e.g., "en la calera")
        location = ExtractLocation(req.Message);

        if (start == null || end == null || string.IsNullOrWhiteSpace(title))
        {
            return Ok(new AssistantResponse(
                Summary: "No pude interpretar fecha/hora o título. Por favor indica: fecha (YYYY-MM-DD) y hora (HH:mm) y título.",
                Title: title,
                Executed: false,
                Created: null,
                Conflicts: null,
                ProposedStart: null,
                ProposedEnd: null));
        }

        // Conflict check
        var conflicts = await schedule.GetConflictsAsync(start.Value, end.Value, null, uid, ct);
        if (conflicts.Count > 0)
        {
            // Proponer mover al final del primer conflicto
            var first = conflicts.OrderBy(c => c.Start).First();
            var proposedStart = first.End;
            var proposedEnd = first.End.Add(end.Value - start.Value);
            return Conflict(new AssistantResponse(
                Summary: $"Conflicto detectado. Propuesto mover a {proposedStart:yyyy-MM-dd HH:mm}",
                Title: title,
                Executed: false,
                Created: null,
                Conflicts: conflicts.Select(e => new EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location)),
                ProposedStart: proposedStart,
                ProposedEnd: proposedEnd));
        }

        if (!req.AutoCommit)
        {
            return Ok(new AssistantResponse(
                Summary: $"Se puede crear el evento '{title}' de {start:yyyy-MM-dd HH:mm} a {end:yyyy-MM-dd HH:mm}.",
                Title: title,
                Executed: false,
                Created: null,
                Conflicts: null,
                ProposedStart: start,
                ProposedEnd: end));
        }

        var entity = new EventItem
        {
            Title = title!,
            Description = req.Message,
            Start = start.Value,
            End = end.Value,
            Location = string.IsNullOrWhiteSpace(location) ? null : location,
            UserId = uid
        };
        db.Events.Add(entity);
        await db.SaveChangesAsync(ct);
        return Ok(new AssistantResponse(
            Summary: $"Evento '{title}' creado.",
            Title: title,
            Executed: true,
            Created: new EventDto(entity.Id, entity.Title, entity.Description, entity.Start, entity.End, entity.Location),
            Conflicts: null,
            ProposedStart: entity.Start,
            ProposedEnd: entity.End));
    }

    private static (string? title, DateTime? start, DateTime? end) TryParseSpanish(string text, int defaultDurationMinutes)
    {
        string? title = null;
        DateTime? start = null;
        DateTime? end = null;
        DateTime? day = null;

        // Look for quoted title
        var quoted = Regex.Match(text, "\"([^\"]+)\"");
        if (quoted.Success) title = quoted.Groups[1].Value.Trim();

        // Title after 'titulo:' or 'título:'
        var titleMatch = Regex.Match(text, @"tit[uú]lo\s*:\s*([^,;]+)", RegexOptions.IgnoreCase);
        if (titleMatch.Success) title = titleMatch.Groups[1].Value.Trim();

        // Try direct ISO datetime
        var isoMatch = Regex.Match(text, @"(\d{4}-\d{2}-\d{2})[ T](\d{2}:\d{2})");
        if (isoMatch.Success)
        {
            if (DateTime.TryParseExact(isoMatch.Groups[1].Value + " " + isoMatch.Groups[2].Value,
                "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            {
                start = dt;
            }
        }
        else
        {
            // Relative day: hoy / mañana / pasado mañana
            var lower = text.ToLowerInvariant();
            if (lower.Contains("pasado mañana") || lower.Contains("pasado manana")) day = DateTime.Today.AddDays(2);
            else if (lower.Contains("mañana") || lower.Contains("manana")) day = DateTime.Today.AddDays(1);
            else if (lower.Contains("hoy")) day = DateTime.Today;

            // Próximo <día de semana>
            var prox = Regex.Match(lower, @"pr[óo]ximo\s+(lunes|martes|mi[eé]rcoles|jueves|viernes|s[áa]bado|domingo)");
            if (prox.Success)
            {
                var dowTxt = prox.Groups[1].Value;
                DayOfWeek target = dowTxt switch
                {
                    "lunes" => DayOfWeek.Monday,
                    "martes" => DayOfWeek.Tuesday,
                    "miércoles" => DayOfWeek.Wednesday,
                    "miercoles" => DayOfWeek.Wednesday,
                    "jueves" => DayOfWeek.Thursday,
                    "viernes" => DayOfWeek.Friday,
                    "sábado" => DayOfWeek.Saturday,
                    "sabado" => DayOfWeek.Saturday,
                    _ => DayOfWeek.Sunday
                };
                var d = DateTime.Today;
                int daysToAdd = ((int)target - (int)d.DayOfWeek + 7) % 7;
                if (daysToAdd == 0) daysToAdd = 7; // next week
                day = d.AddDays(daysToAdd);
            }

            // Try date yyyy-MM-dd and time "a las HH:mm" or HH:mm
            var dateMatch = Regex.Match(text, @"(\d{4}-\d{2}-\d{2})");
            var timeMatch = Regex.Match(text, @"a las\s*(\d{1,2}:\d{2})", RegexOptions.IgnoreCase);
            if (!timeMatch.Success)
            {
                timeMatch = Regex.Match(text, @"\b(\d{1,2}:\d{2})\b");
            }
            if (dateMatch.Success && timeMatch.Success)
            {
                if (DateTime.TryParseExact(dateMatch.Groups[1].Value + " " + timeMatch.Groups[1].Value,
                    "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                {
                    start = dt;
                }
            }
            else
            {
                // Try 12h format with am/pm (with or without minutes)
                var ampm = Regex.Match(lower, @"\b(\d{1,2})(?::(\d{2}))?\s*(a\.?m\.?|p\.?m\.?)\b");
                if (ampm.Success && day.HasValue)
                {
                    int hh = int.Parse(ampm.Groups[1].Value);
                    int mm = string.IsNullOrEmpty(ampm.Groups[2].Value) ? 0 : int.Parse(ampm.Groups[2].Value);
                    var isPm = ampm.Groups[3].Value.Contains("p");
                    if (hh == 12) hh = 0; // 12am => 00:xx, 12pm => 12:xx after +12 below
                    if (isPm) hh += 12;
                    start = new DateTime(day.Value.Year, day.Value.Month, day.Value.Day, hh, mm, 0);
                }
                else if (day.HasValue && timeMatch.Success)
                {
                    if (TimeSpan.TryParse(timeMatch.Groups[1].Value, out var ts))
                    {
                        start = new DateTime(day.Value.Year, day.Value.Month, day.Value.Day) + ts;
                    }
                }

                // Time range with am/pm: e.g., 11am a 3pm
                var range12 = Regex.Match(lower, @"(?:\b(?:de|desde)\s+)?(?:a las\s+)?(\d{1,2})(?::(\d{2}))?\s*(a\.?m\.?|p\.?m\.?)\s*(?:a|hasta|\-|–)\s*(?:a las\s+)?(\d{1,2})(?::(\d{2}))?\s*(a\.?m\.?|p\.?m\.?)\b");
                if (range12.Success)
                {
                    int sh = int.Parse(range12.Groups[1].Value);
                    int sm = string.IsNullOrEmpty(range12.Groups[2].Value) ? 0 : int.Parse(range12.Groups[2].Value);
                    bool spm = range12.Groups[3].Value.Contains("p");
                    int eh = int.Parse(range12.Groups[4].Value);
                    int em = string.IsNullOrEmpty(range12.Groups[5].Value) ? 0 : int.Parse(range12.Groups[5].Value);
                    bool epm = range12.Groups[6].Value.Contains("p");
                    if (sh == 12) sh = 0; if (spm) sh += 12;
                    if (eh == 12) eh = 0; if (epm) eh += 12;
                    DateTime baseDay;
                    if (dateMatch.Success && DateTime.TryParseExact(dateMatch.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtmp))
                        baseDay = dtmp.Date;
                    else if (day.HasValue) baseDay = day.Value.Date;
                    else baseDay = DateTime.Today;
                    start = new DateTime(baseDay.Year, baseDay.Month, baseDay.Day, sh, sm, 0);
                    end = new DateTime(baseDay.Year, baseDay.Month, baseDay.Day, eh, em, 0);
                }
                else
                {
                    // Time range 24h: e.g., 11:00 a 15:00
                    var range24 = Regex.Match(lower, @"(?:\b(?:de|desde)\s+)?(?:a las\s+)?(\d{1,2}):(\d{2})\s*(?:a|hasta|\-|–)\s*(?:a las\s+)?(\d{1,2}):(\d{2})\b");
                    if (range24.Success)
                    {
                        int sh = int.Parse(range24.Groups[1].Value);
                        int sm = int.Parse(range24.Groups[2].Value);
                        int eh = int.Parse(range24.Groups[3].Value);
                        int em = int.Parse(range24.Groups[4].Value);
                        DateTime baseDay;
                        if (dateMatch.Success && DateTime.TryParseExact(dateMatch.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtmp))
                            baseDay = dtmp.Date;
                        else if (day.HasValue) baseDay = day.Value.Date;
                        else baseDay = DateTime.Today;
                        start = new DateTime(baseDay.Year, baseDay.Month, baseDay.Day, sh, sm, 0);
                        end = new DateTime(baseDay.Year, baseDay.Month, baseDay.Day, eh, em, 0);
                    }
                }
            }
        }

        // Duration from text like "por 90 minutos" or "por 1 hora"
        TimeSpan duration = TimeSpan.FromMinutes(defaultDurationMinutes);
        var mins = Regex.Match(text, @"por\s*(\d{1,3})\s*min", RegexOptions.IgnoreCase);
        if (mins.Success)
        {
            duration = TimeSpan.FromMinutes(int.Parse(mins.Groups[1].Value));
        }
        else
        {
            var horas = Regex.Match(text, @"por\s*(\d{1,2})\s*hora", RegexOptions.IgnoreCase);
            if (horas.Success)
            {
                duration = TimeSpan.FromHours(int.Parse(horas.Groups[1].Value));
            }
        }

        if (start.HasValue)
        {
            if (!end.HasValue)
            {
                end = start.Value.Add(duration);
            }
        }

        // Fallback simple title extraction if none
        if (string.IsNullOrWhiteSpace(title))
        {
            // Heuristic: try to extract after verbs like agenda/programa/crea and before time keywords
            var m = Regex.Match(text, @"(?:agenda|agendame|agéndame|programa|crea)\s*""?([^""\n]+?)""?(?:\s+el|\s+para|\s+a las|\s+mañana|\s+hoy|\s+pasado mañana|\s+pr[óo]ximo)",
                RegexOptions.IgnoreCase);
            if (m.Success)
            {
                title = m.Groups[1].Value.Trim();
            }
            else
            {
                // Or take the fragment after "con" (e.g., con Carlos) stopping before time keywords
                var con = Regex.Match(text, @"\bcon\s+(.+?)(?=\s+(?:a las|mañana|manana|hoy|pasado mañana|pasado manana|pr[óo]ximo|el)\b|[,.\n]|$)", RegexOptions.IgnoreCase);
                if (con.Success)
                    title = $"Reunión {con.Groups[1].Value.Trim()}";
                else
                    title = text;
            }
        }

        return (title, start, end);
    }

    private static string? ExtractNameAfterCon(string text)
    {
        var m = Regex.Match(text, @"\bcon\s+(.+?)(?=\s+(?:a las|mañana|manana|hoy|pasado mañana|pasado manana|pr[óo]ximo|el)\b|[,\.\n]|$)", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value.Trim();
        return null;
    }

    private static string? ExtractLocation(string text)
    {
        var m = Regex.Match(text, @"\ben\s+(.+?)(?=\s+(?:a las|mañana|manana|hoy|pasado mañana|pasado manana|pr[óo]ximo|el|de|por)\b|[,\.\n]|$)", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value.Trim();
        return null;
    }
}
