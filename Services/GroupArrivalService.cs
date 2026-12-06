using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

// ============================================================
// GROUP ARRIVAL SERVICE
// ------------------------------------------------------------
// The single place that decides whether a member has arrived and
// whether the group is complete.
//
// WHY THIS IS SERVER-SIDE
// The client sends its GPS fix and nothing else. It cannot send
// "I have arrived", and it certainly cannot send "everyone has
// arrived". Everything below is computed from coordinates the
// server received, against a destination the server stored, using
// a radius the server validated. A modified app cannot fake the
// AllArrived state; the worst it can do is lie about its own
// position, which is outside the threat model of any geofencing
// feature.
//
// CONCURRENCY
// Two members can cross the fence within the same millisecond.
// Both requests would then read "all arrived = true" and both
// would try to notify. The guard is a CONDITIONAL UPDATE
// (ExecuteUpdateAsync ... WHERE ArrivalNotified = 0) whose
// affected-row count is checked. SQL Server serialises those
// updates on the row, so exactly one request sees 1 row affected
// and owns the notification. The other sees 0 and stays silent.
// ============================================================

public static class GroupArrival
{
    /// <summary>Status values stored in Tasks.GroupArrivalStatus.</summary>
    public const string Waiting = "WaitingForMembers";
    public const string AllArrived = "AllArrived";
    public const string Cancelled = "Cancelled";

    /// <summary>Notification.Type written for the final alert.</summary>
    public const string NotificationType = "GroupArrived";

    public const int DefaultRadiusMeters = 200;

    public const int MinRadiusMeters = 10;
    public const int MaxRadiusMeters = 100_000;
}

/// <summary>
/// Result of a location update, so the endpoint can return the same
/// shape the arrival screen already shows without a second query.
/// </summary>
public sealed record ArrivalUpdateResult(
    bool MemberArrived,
    double DistanceMeters,
    int ArrivedCount,
    int RequiredCount,
    bool AllArrived,
    bool NotificationSent,
    string GroupArrivalStatus);

public sealed class GroupArrivalService(TodoSmartAlertsContext db, ILogger<GroupArrivalService> logger)
{
    // ------------------------------------------------------------
    // HAVERSINE
    // ------------------------------------------------------------
    // Great-circle distance on a spherical Earth. Sufficient accuracy
    // for a 200 m fence: the spherical model is off by under 0.5%
    // anywhere on land, i.e. ~1 m at this scale, which is well inside
    // consumer GPS error (5–20 m). Vincenty's formulae would be more
    // precise and entirely pointless here.
    //
    // 6371000 is the MEAN Earth radius in metres. Using 6378 km
    // (equatorial) would inflate distances by ~0.3%.
    // ------------------------------------------------------------
    private const double EarthRadiusMeters = 6_371_000d;

    public static double HaversineMeters(
        double lat1, double lon1, double lat2, double lon2)
    {
        const double toRad = Math.PI / 180d;

        double dLat = (lat2 - lat1) * toRad;
        double dLon = (lon2 - lon1) * toRad;

        double a =
            Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
            Math.Cos(lat1 * toRad) * Math.Cos(lat2 * toRad) *
            Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

        return EarthRadiusMeters * c;
    }

    // ------------------------------------------------------------
    // LOAD + AUTHORISE
    // ------------------------------------------------------------
    /// <summary>
    /// Loads a task that has group-arrival enabled. Returns null when the
    /// task is not a group-arrival task, so the caller can 400/404 without
    /// leaking whether the id exists.
    /// </summary>
    public Task<Models.Task?> FindArrivalTaskAsync(int taskId, CancellationToken ct = default) =>
        db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

    /// <summary>Is this user on the required list for the task?</summary>
    public Task<bool> IsRequiredMemberAsync(int taskId, int userId, CancellationToken ct = default) =>
        db.TaskRequiredMembers
            .AsNoTracking()
            .AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

    /// <summary>
    /// The creator, or a live member of the task's group, may reset arrival
    /// tracking. Mirrors the permission model used by the rest of the API.
    /// </summary>
    public async Task<bool> CanManageTaskAsync(int taskId, int userId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.CreatedBy, t.GroupId })
            .FirstOrDefaultAsync(ct);

        if (task == null)
        {
            return false;
        }

        if (task.CreatedBy == userId)
        {
            return true;
        }

        if (task.GroupId == null)
        {
            return false;
        }

        var utcNow = DateTime.UtcNow;

        return await db.GroupMembers
            .Where(m => m.GroupId == task.GroupId.Value && m.UserId == userId)
            .WhereLive(utcNow)
            .AnyAsync(ct);
    }

    // ------------------------------------------------------------
    // RECORD A LOCATION
    // ------------------------------------------------------------
    /// <summary>
    /// Applies one GPS fix from a required member and reports the new
    /// group state. This is the ONLY method that can move a task to
    /// AllArrived.
    ///
    /// Returns null when the task is not active (cancelled / completed),
    /// so the client can stop its watcher instead of polling forever.
    /// </summary>
    public async Task<ArrivalUpdateResult?> RecordLocationAsync(
        int taskId,
        int userId,
        double latitude,
        double longitude,
        double? accuracyMeters,
        CancellationToken ct = default)
    {
        var task = await db.Tasks
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);

        if (task == null || !task.IsGroupArrival)
        {
            return null;
        }

        // A task that is done, cancelled or ignored is no longer tracked.
        // This is where "stop tracking when completed/cancelled" is
        // enforced server-side, whatever the app does.
        if (!IsTrackingActive(task))
        {
            return null;
        }

        if (task.Latitude == null || task.Longitude == null)
        {
            return null;
        }

        var member = await db.TaskRequiredMembers
            .FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

        // Not a required member -> the endpoint turns this into a 403.
        if (member == null)
        {
            return null;
        }

        double distance = HaversineMeters(
            (double)latitude, (double)longitude,
            (double)task.Latitude.Value, (double)task.Longitude.Value);

        bool inside = distance <= task.GeofenceRadiusMeters;

        var utcNow = DateTime.UtcNow;

        member.LastLatitude = (decimal)latitude;
        member.LastLongitude = (decimal)longitude;
        member.LastAccuracyMeters = accuracyMeters.HasValue ? (decimal)accuracyMeters.Value : null;
        member.LastLocationAt = utcNow;
        member.LastDistanceMeters = distance;

        // Once the final alert has gone out the statuses are frozen.
        // Re-entering or leaving must not rewrite history (rule: no
        // repeated notification, and the screen keeps saying AllArrived).
        if (!task.ArrivalNotified)
        {
            if (inside && !member.HasArrived)
            {
                member.HasArrived = true;
                member.ArrivedAt = utcNow;
            }
            else if (!inside && member.HasArrived)
            {
                // Left before the alert: required by scenario 7.
                member.HasArrived = false;
                member.ArrivedAt = null;
            }
        }

        await db.SaveChangesAsync(ct);

        int requiredCount = await db.TaskRequiredMembers
            .CountAsync(m => m.TaskId == taskId, ct);

        int arrivedCount = await db.TaskRequiredMembers
            .CountAsync(m => m.TaskId == taskId && m.HasArrived, ct);

        bool allArrived = requiredCount > 0 && arrivedCount == requiredCount;

        bool notificationSent = false;

        // ------------------------------------------------
        // THE ONLY PLACE A GROUP CAN BE MARKED COMPLETE
        // ------------------------------------------------
        // Guarded by a conditional UPDATE. If a second member arrived at
        // the same instant, its UPDATE matches 0 rows and it stays quiet.
        if (allArrived && !task.ArrivalNotified)
        {
            int claimed = await db.Tasks
                .Where(t => t.Id == taskId && !t.ArrivalNotified)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ArrivalNotified, true)
                    .SetProperty(t => t.ArrivalNotifiedAt, utcNow)
                    .SetProperty(t => t.GroupArrivalStatus, GroupArrival.AllArrived)
                    .SetProperty(t => t.UpdatedAt, DateTime.Now), ct);

            if (claimed == 1)
            {
                var destination = string.IsNullOrWhiteSpace(task.DestinationName)
                    ? "the destination"
                    : task.DestinationName!.Trim();

                db.Notifications.Add(new Notification
                {
                    TaskId = taskId,
                    UserId = task.CreatedBy,
                    SenderId = null,
                    Type = GroupArrival.NotificationType,
                    Message =
                        $"All {requiredCount} members have arrived at {destination}. " +
                        "You can come now.",
                    IsRead = false,
                    SentAt = DateTime.Now
                });

                await db.SaveChangesAsync(ct);

                notificationSent = true;

                logger.LogInformation(
                    "Group arrival complete for task {TaskId} ({Count} members). " +
                    "Notified creator {CreatorId}.",
                    taskId, requiredCount, task.CreatedBy);
            }
        }

        string status = notificationSent || task.ArrivalNotified
            ? GroupArrival.AllArrived
            : GroupArrival.Waiting;

        return new ArrivalUpdateResult(
            MemberArrived: inside && (member.HasArrived || task.ArrivalNotified),
            DistanceMeters: Math.Round(distance, 1),
            ArrivedCount: arrivedCount,
            RequiredCount: requiredCount,
            AllArrived: allArrived,
            NotificationSent: notificationSent,
            GroupArrivalStatus: status);
    }

    // ------------------------------------------------------------
    // RESET
    // ------------------------------------------------------------
    /// <summary>
    /// Clears every arrival status and re-arms the notification so the
    /// group can go through the motions again. Creator/group-member only.
    /// Returns false when the task is not a group-arrival task.
    /// </summary>
    public async Task<bool> ResetArrivalAsync(int taskId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

        if (task == null)
        {
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await db.TaskRequiredMembers
            .Where(m => m.TaskId == taskId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.HasArrived, false)
                .SetProperty(m => m.ArrivedAt, (DateTime?)null)
                .SetProperty(m => m.LastDistanceMeters, (double?)null), ct);

        task.ArrivalNotified = false;
        task.ArrivalNotifiedAt = null;
        task.GroupArrivalStatus = GroupArrival.Waiting;
        task.UpdatedAt = DateTime.Now;

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        logger.LogInformation("Arrival tracking reset for task {TaskId}.", taskId);

        return true;
    }

    // ------------------------------------------------------------
    // STATUS SNAPSHOT
    // ------------------------------------------------------------
    /// <summary>
    /// Everything the arrival screen needs, in one query.
    ///
    /// PRIVACY: raw coordinates are returned ONLY to the task creator.
    /// Other group members get each person's arrived flag, timestamp and
    /// distance — enough to see the group's progress — but not a map of
    /// where their colleagues are standing. This is the "do not expose
    /// precise member locations to unauthorized group members" rule.
    /// </summary>
    public async Task<object?> GetStatusAsync(int taskId, int viewerId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

        if (task == null)
        {
            return null;
        }

        bool isCreator = task.CreatedBy == viewerId;

        var rows = await db.TaskRequiredMembers
            .AsNoTracking()
            .Where(m => m.TaskId == taskId)
            .OrderBy(m => m.HasArrived)          // arrived first
            .ThenBy(m => m.UserId)
            .Select(m => new
            {
                m.Id,
                m.UserId,
                Name = m.User.FirstName + " " + m.User.LastName,
                m.HasArrived,
                m.ArrivedAt,
                m.LastDistanceMeters,
                m.LastAccuracyMeters,
                m.LastLocationAt,
                m.LastLatitude,
                m.LastLongitude
            })
            .ToListAsync(ct);

        var members = rows.Select(m => new
        {
            id = m.Id,
            userId = m.UserId,
            name = (m.Name ?? "").Trim(),
            hasArrived = m.HasArrived,
            arrivedAt = m.ArrivedAt,
            distanceMeters = m.LastDistanceMeters,
            lastSeenAt = m.LastLocationAt,
            // Coordinates are omitted entirely for non-creators rather than
            // zeroed, so a client cannot mistake 0,0 for a real position.
            lastLatitude = isCreator ? m.LastLatitude : null,
            lastLongitude = isCreator ? m.LastLongitude : null
        }).ToList();

        int requiredCount = members.Count;
        int arrivedCount = members.Count(m => m.hasArrived);

        return new
        {
            taskId = task.Id,
            title = task.Title,
            description = task.Description,

            isTimeBased = task.IsTimeBased,
            dueDate = task.DueDate,
            dueTime = task.DueTime,

            groupId = task.GroupId,

            destinationName = task.DestinationName,
            destinationAddress = task.DestinationAddress,
            latitude = task.Latitude,
            longitude = task.Longitude,
            geofenceRadiusMeters = task.GeofenceRadiusMeters,

            status = task.Status,
            groupArrivalStatus = task.GroupArrivalStatus ?? GroupArrival.Waiting,
            arrivalNotified = task.ArrivalNotified,
            arrivalNotifiedAt = task.ArrivalNotifiedAt,

            requiredCount,
            arrivedCount,
            remainingCount = requiredCount - arrivedCount,

            // The single fact the UI keys its banner off. Computed here, never
            // taken from the client.
            isComplete = requiredCount > 0 && arrivedCount == requiredCount,

            canReset = isCreator,
            canSeeLocations = isCreator,

            // The client needs to know whether THIS viewer must stream their
            // position. Reported by the server so the app never has to guess
            // (and never starts a watcher for a bystander).
            viewerUserId = viewerId,
            isViewerRequired = rows.Any(m => m.UserId == viewerId),

            members
        };
    }

    // ------------------------------------------------------------
    // HELPERS
    // ------------------------------------------------------------
    /// <summary>
    /// Is this task still worth tracking? Done/Cancelled/Ignored tasks are
    /// not, and neither is an explicitly cancelled arrival session.
    /// </summary>
    public static bool IsTrackingActive(Models.Task task)
    {
        if (string.Equals(task.GroupArrivalStatus, GroupArrival.Cancelled,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Completed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Ignored", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A time-based task stops tracking once it is a long way past due
        // (24 h grace) so a forgotten task cannot collect locations forever.
        if (task.IsTimeBased && task.DueDate.HasValue && task.DueTime.HasValue)
        {
            var due = task.DueDate.Value.ToDateTime(task.DueTime.Value);

            if (DateTime.Now > due.AddHours(24))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Distance in metres between the last fix and the destination.</summary>
    public static double DistanceToTask(double lat, double lon, Models.Task task)
    {
        if (task.Latitude == null || task.Longitude == null)
        {
            return double.MaxValue;
        }

        return HaversineMeters(
            lat, lon,
            (double)task.Latitude.Value, (double)task.Longitude.Value);
    }
}
