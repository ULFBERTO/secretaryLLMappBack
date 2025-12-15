using Microsoft.EntityFrameworkCore;
using secretaryLLMback.Data;
using secretaryLLMback.Models;

namespace secretaryLLMback.Services;

public interface IScheduleService
{
    Task<bool> HasConflictAsync(DateTime start, DateTime end, int? ignoreEventId = null, int? userId = null, CancellationToken ct = default);
    Task<List<EventItem>> GetConflictsAsync(DateTime start, DateTime end, int? ignoreEventId = null, int? userId = null, CancellationToken ct = default);
}

public class ScheduleService(AppDbContext db) : IScheduleService
{
    public async Task<bool> HasConflictAsync(DateTime start, DateTime end, int? ignoreEventId = null, int? userId = null, CancellationToken ct = default)
    {
        return await ConflictQuery(start, end, ignoreEventId, userId).AnyAsync(ct);
    }

    public async Task<List<EventItem>> GetConflictsAsync(DateTime start, DateTime end, int? ignoreEventId = null, int? userId = null, CancellationToken ct = default)
    {
        return await ConflictQuery(start, end, ignoreEventId, userId).OrderBy(e => e.Start).ToListAsync(ct);
    }

    private IQueryable<EventItem> ConflictQuery(DateTime start, DateTime end, int? ignoreEventId, int? userId)
    {
        // Overlap if (A.start < B.end) && (A.end > B.start)
        var query = db.Events.AsQueryable();
        if (ignoreEventId.HasValue)
            query = query.Where(e => e.Id != ignoreEventId.Value);
        if (userId.HasValue)
            query = query.Where(e => e.UserId == userId.Value);

        return query.Where(e => e.Start < end && e.End > start);
    }
}

