using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    // ============================================================
    // GROUP ARRIVAL ALERT  —  location-based GROUP tasks that only
    // alert the creator once every required member has physically
    // turned up.
    //
    // A separate controller rather than more methods on the 2,200-line
    // ManagmentController: this is a self-contained concern with its own
    // validation and its own permission model. It reuses the SAME
    // GroupsUsers / GroupMembers / Tasks / Notifications tables and the
    // same JWT authentication — no parallel entities.
    //
    // REQUIRES (see Models/Task.GroupArrival.cs):
    //   Task.IsGroupArrival, Task.GroupArrivalStatus, Task.DestinationName,
    //   Task.DestinationAddress, Task.ArrivalNotified, Task.ArrivalNotifiedAt
    // and the dbo.TaskRequiredMembers table used by GroupArrivalService.
    //
    // ROUTES (all under /api/GroupArrival)
    //   POST {taskId}/location-update      a required member reports a GPS fix
    //   GET  {taskId}/arrival-status       the arrival screen's data
    //   POST {taskId}/reset-arrival        creator/group member re-arms tracking
    //   POST {taskId}/cancel-arrival       stop tracking without deleting
    //   GET  active                        tasks this user must arrive at
    //
    // Every one of these refuses to work on a task that is not a
    // group-arrival task, so existing tasks are untouched.
    // ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class GroupArrivalController(
        TodoSmartAlertsContext db,
        GroupArrivalService arrival,
        ILogger<GroupArrivalController> logger) : ControllerBase
    {
        // ------------------------------------------------------------
        // IDENTITY
        // ------------------------------------------------------------
        private bool TryGetCurrentUserId(out int userId)
        {
            userId = 0;

            var claim = User.FindFirstValue(ClaimTypes.NameIdentifier)
                        ?? User.FindFirstValue("UserId");

            return int.TryParse(claim, out userId);
        }

        private IActionResult NotAuthenticated() =>
            Unauthorized(new { success = false, message = "Invalid or expired token." });

        private IActionResult ArrivalTaskNotFound() =>
            NotFound(new
            {
                success = false,
                message = "Location-based group task not found."
            });

        // ============================================================
        // POST: api/GroupArrival/{taskId}/location-update
        //
        // The client sends WHERE IT IS and nothing else. It cannot send
        // "arrived", and it cannot send "everyone arrived" — both are
        // derived by GroupArrivalService from the coordinates and the
        // stored destination.
        // ============================================================
        [HttpPost("{taskId}/location-update")]
        public async Task<IActionResult> SubmitLocation(
            int taskId,
            [FromBody] LocationUpdateDto? model,
            CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            if (model == null)
            {
                return BadRequest(new { success = false, message = "Request body is required." });
            }

            if (model.Latitude is < -90 or > 90 || model.Longitude is < -180 or > 180)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Latitude must be between -90 and 90, longitude between -180 and 180."
                });
            }

            if (model.AccuracyMeters is < 0 or > 100_000)
            {
                return BadRequest(new { success = false, message = "AccuracyMeters is out of range." });
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            // Only a required member may report a position. A group mate who
            // is not on the list cannot move anyone's status, and cannot use
            // this endpoint to learn where the fence is.
            bool isRequired = await arrival.IsRequiredMemberAsync(taskId, userId, cancellationToken);

            if (!isRequired)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "You are not a required member of this task."
                });
            }

            // Tracking stops when the task is done / cancelled. Returning 409
            // rather than silently accepting tells the app to stop watching.
            if (!GroupArrivalService.IsTrackingActive(task))
            {
                return Conflict(new
                {
                    success = false,
                    code = "TRACKING_STOPPED",
                    message = "Arrival tracking has ended for this task.",
                    data = new
                    {
                        groupArrivalStatus = task.GroupArrivalStatus ?? GroupArrival.Waiting
                    }
                });
            }

            var result = await arrival.RecordLocationAsync(
                taskId, userId,
                model.Latitude, model.Longitude,
                model.AccuracyMeters,
                cancellationToken);

            // Null also covers "no longer a required member" and "task has no
            // destination" — from the app's point of view the watcher is done
            // either way, so one stop code is enough.
            if (result == null)
            {
                return Conflict(new
                {
                    success = false,
                    code = "TRACKING_STOPPED",
                    message = "Arrival tracking has ended for this task."
                });
            }

            return Ok(new
            {
                success = true,
                message = result.MemberArrived
                    ? "Arrival recorded."
                    : "Location recorded — not yet inside the destination area.",
                data = new
                {
                    memberArrived = result.MemberArrived,
                    distanceMeters = result.DistanceMeters,
                    arrivedCount = result.ArrivedCount,
                    requiredCount = result.RequiredCount,
                    allArrived = result.AllArrived,
                    notificationSent = result.NotificationSent,
                    groupArrivalStatus = result.GroupArrivalStatus
                }
            });
        }

        // ============================================================
        // GET: api/GroupArrival/{taskId}/arrival-status
        //
        // Polled by the arrival screen. The app does not decide anything
        // from this — it only renders it.
        // ============================================================
        [HttpGet("{taskId}/arrival-status")]
        public async Task<IActionResult> GetArrivalStatus(
            int taskId,
            CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            // Visible to the creator and to the group's live members. An
            // outsider gets the same 404 they would get for a task that does
            // not exist, so ids cannot be probed.
            bool canView = task.CreatedBy == userId ||
                           await arrival.IsRequiredMemberAsync(taskId, userId, cancellationToken);

            if (!canView && task.GroupId != null)
            {
                var utcNow = TemporaryMembers.NowUtc();

                canView = await db.GroupMembers
                    .AsNoTracking()
                    .Where(m => m.GroupId == task.GroupId.Value && m.UserId == userId)
                    .WhereLive(utcNow)
                    .AnyAsync(cancellationToken);
            }

            if (!canView)
            {
                return ArrivalTaskNotFound();
            }

            var status = await arrival.GetStatusAsync(taskId, userId, cancellationToken);

            // Defensive: FindArrivalTaskAsync already filtered on
            // IsGroupArrival, so this should never happen — but returning an
            // empty 200 with data:null would make the app render a blank
            // screen instead of stopping.
            if (status == null)
            {
                return ArrivalTaskNotFound();
            }

            return Ok(new { success = true, data = status });
        }

        // ============================================================
        // POST: api/GroupArrival/{taskId}/reset-arrival
        //
        // Clears every status and re-arms the alert. Creator only, or a
        // live member of the group — matching the rest of the API.
        // ============================================================
        [HttpPost("{taskId}/reset-arrival")]
        public async Task<IActionResult> ResetArrival(int taskId, CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            bool allowed = await arrival.CanManageTaskAsync(taskId, userId, cancellationToken);

            if (!allowed)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "Only the task creator or a group member can reset arrival tracking."
                });
            }

            bool reset = await arrival.ResetArrivalAsync(taskId, cancellationToken);

            if (!reset)
            {
                return ArrivalTaskNotFound();
            }

            logger.LogInformation("User {UserId} reset arrival tracking for task {TaskId}.", userId, taskId);

            return Ok(new
            {
                success = true,
                message = "Arrival tracking has been reset. Waiting for all members again.",
                data = new { groupArrivalStatus = GroupArrival.Waiting }
            });
        }

        // ============================================================
        // POST: api/GroupArrival/{taskId}/cancel-arrival
        //
        // Stops tracking permanently for this task without deleting it or
        // touching its Status. Members' watchers receive TRACKING_STOPPED
        // on their next update and shut down.
        // ============================================================
        [HttpPost("{taskId}/cancel-arrival")]
        public async Task<IActionResult> CancelArrival(int taskId, CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await db.Tasks
                .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            bool allowed = await arrival.CanManageTaskAsync(taskId, userId, cancellationToken);

            if (!allowed)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "Only the task creator or a group member can cancel arrival tracking."
                });
            }

            // Idempotent: cancelling an already-cancelled task is a no-op
            // success, so a double tap on the button is harmless.
            if (!string.Equals(task.GroupArrivalStatus, GroupArrival.Cancelled,
                    StringComparison.OrdinalIgnoreCase))
            {
                task.GroupArrivalStatus = GroupArrival.Cancelled;
                task.UpdatedAt = DateTime.Now;

                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation(
                    "User {UserId} cancelled arrival tracking for task {TaskId}.", userId, taskId);
            }

            return Ok(new
            {
                success = true,
                message = "Arrival tracking stopped.",
                data = new { groupArrivalStatus = GroupArrival.Cancelled }
            });
        }

        // ============================================================
        // GET: api/GroupArrival/active
        //
        // Every active arrival task this user is required at. The app uses
        // this to start a background watcher without the user having to
        // open each task.
        // ============================================================
        [HttpGet("active")]
        public async Task<IActionResult> GetActiveArrivals(CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var rows = await db.TaskRequiredMembers
                .AsNoTracking()
                .Where(m => m.UserId == userId &&
                            m.Task.IsGroupArrival &&
                            // NULL status means "not cancelled" — a task must
                            // not vanish from this list just because the
                            // status column was never filled in.
                            (m.Task.GroupArrivalStatus == null ||
                             m.Task.GroupArrivalStatus != GroupArrival.Cancelled) &&
                            m.Task.Status != "Done" &&
                            m.Task.Status != "Completed" &&
                            m.Task.Status != "Cancelled" &&
                            m.Task.Status != "Ignored")
                .OrderBy(m => m.Task.DueDate)
                .Select(m => new
                {
                    taskId = m.TaskId,
                    title = m.Task.Title,
                    destinationName = m.Task.DestinationName,
                    latitude = m.Task.Latitude,
                    longitude = m.Task.Longitude,
                    geofenceRadiusMeters = m.Task.GeofenceRadiusMeters,
                    isTimeBased = m.Task.IsTimeBased,
                    dueDate = m.Task.DueDate,
                    dueTime = m.Task.DueTime,
                    hasArrived = m.HasArrived,
                    arrivedAt = m.ArrivedAt,
                    groupArrivalStatus = m.Task.GroupArrivalStatus ?? GroupArrival.Waiting,
                    arrivalNotified = m.Task.ArrivalNotified
                })
                .ToListAsync(cancellationToken);

            return Ok(new { success = true, data = rows });
        }
    }

    // ############################################################
    // ##  DTOs                                                   ##
    // ############################################################

    /// <summary>
    /// Body for POST api/GroupArrival/{taskId}/location-update.
    ///
    /// Deliberately minimal: position and accuracy ONLY.
    ///
    /// There is no `hasArrived` field and no `allArrived` field, and that is
    /// the point — a client cannot assert either of those. If one were added
    /// here "for convenience", every rule about server-side verification
    /// would collapse into trust in the app.
    ///
    /// No [Required] attributes: Lat/Long are non-nullable doubles, so a
    /// missing value arrives as 0/0 (a valid coordinate, far from most
    /// destinations). Range validation lives in the action so the error
    /// shape stays consistent with the rest of the API.
    /// </summary>
    public class LocationUpdateDto
    {
        public double Latitude { get; set; }

        public double Longitude { get; set; }

        /// <summary>Horizontal accuracy in metres, as reported by the OS.</summary>
        public double? AccuracyMeters { get; set; }
    }
}
