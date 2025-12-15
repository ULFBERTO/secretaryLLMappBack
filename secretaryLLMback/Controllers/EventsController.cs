using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using secretaryLLMback.Data;
using secretaryLLMback.Models;
using secretaryLLMback.Services;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class EventsController(AppDbContext db, IScheduleService schedule) : ControllerBase
{
    public record EventDto(int Id, string Title, string? Description, DateTime Start, DateTime End, string? Location);
    public record EventCreateDto(string Title, string? Description, DateTime Start, DateTime End, string? Location);
    public record EventUpdateDto(string Title, string? Description, DateTime Start, DateTime End, string? Location);

    [HttpGet]
    public async Task<ActionResult<IEnumerable<EventDto>>> Get([FromQuery] DateTime? date, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        IQueryable<EventItem> query = db.Events.AsNoTracking().Where(e => e.UserId == uid);
        if (date.HasValue)
        {
            var d = date.Value.Date;
            var next = d.AddDays(1);
            query = query.Where(e => e.Start < next && e.End > d);
        }
        else if (from.HasValue && to.HasValue)
        {
            query = query.Where(e => e.Start < to && e.End > from);
        }
        var list = await query.OrderBy(e => e.Start)
            .Select(e => new EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location))
            .ToListAsync(ct);
        return Ok(list);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<EventDto>> GetById(int id, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        var e = await db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid, ct);
        if (e == null) return NotFound();
        return new EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location);
    }

    [HttpPost]
    public async Task<ActionResult<EventDto>> Create([FromBody] EventCreateDto dto, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        if (dto.Start >= dto.End)
            return BadRequest("Start must be before End");

        if (await schedule.HasConflictAsync(dto.Start, dto.End, null, uid, ct))
        {
            var conflicts = await schedule.GetConflictsAsync(dto.Start, dto.End, null, uid, ct);
            return Conflict(new
            {
                message = "Conflicto de horario. Ya hay eventos en ese rango.",
                conflicts = conflicts.Select(e => new EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location))
            });
        }

        var entity = new EventItem
        {
            Title = dto.Title,
            Description = dto.Description,
            Start = dto.Start,
            End = dto.End,
            Location = dto.Location,
            UserId = uid
        };
        db.Events.Add(entity);
        await db.SaveChangesAsync(ct);

        var result = new EventDto(entity.Id, entity.Title, entity.Description, entity.Start, entity.End, entity.Location);
        return CreatedAtAction(nameof(GetById), new { id = entity.Id }, result);
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<EventDto>> Update(int id, [FromBody] EventUpdateDto dto, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        var entity = await db.Events.FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid, ct);
        if (entity == null) return NotFound();
        if (dto.Start >= dto.End) return BadRequest("Start must be before End");

        if (await schedule.HasConflictAsync(dto.Start, dto.End, id, uid, ct))
        {
            var conflicts = await schedule.GetConflictsAsync(dto.Start, dto.End, id, uid, ct);
            return Conflict(new
            {
                message = "Conflicto de horario. Ya hay eventos en ese rango.",
                conflicts = conflicts.Select(e => new EventDto(e.Id, e.Title, e.Description, e.Start, e.End, e.Location))
            });
        }

        entity.Title = dto.Title;
        entity.Description = dto.Description;
        entity.Start = dto.Start;
        entity.End = dto.End;
        entity.Location = dto.Location;
        await db.SaveChangesAsync(ct);

        return new EventDto(entity.Id, entity.Title, entity.Description, entity.Start, entity.End, entity.Location);
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var uidStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(uidStr, out var uid)) return Unauthorized();
        var entity = await db.Events.FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid, ct);
        if (entity == null) return NotFound();
        db.Events.Remove(entity);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}

