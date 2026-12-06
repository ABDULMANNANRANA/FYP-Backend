<<<<<<< HEAD
﻿// ============================================================
// FILE: backend/Models/Task.cs  (EXTEND your existing Task model)
// Where: Replace / merge into your existing Models/Task.cs
// Do NOT create a second Task class. Add the new properties below.
// ============================================================
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TODOLISTAPI.Models;

namespace TodoSmartAlerts.API.Models
{
    public enum GroupArrivalStatus
    {
        NotApplicable = 0,   // normal (non-location) task
        WaitingForMembers = 1,
        AllArrived = 2
    }

    public class Task
    {
        [Key]
        public int TaskId { get; set; }

        [Required, MaxLength(200)]
        public string Title { get; set; } = string.Empty;

        public string? Description { get; set; }

        public bool IsTimeBased { get; set; }

        public DateTime? DueDate { get; set; }

        public TimeSpan? DueTime { get; set; }

        public int? GroupId { get; set; }

        public int CreatedBy { get; set; }          // FK -> Users.UserId (change to string if you use Identity string ids)

        public int? AssignedTo { get; set; }

        public string Status { get; set; } = "Pending"; // Pending, Completed, Cancelled, Snoozed, Expired, WaitingForMembers

        // ---------- NEW: Location-based fields ----------
        public bool IsLocationBased { get; set; } = false;

        public double? DestinationLatitude { get; set; }

        public double? DestinationLongitude { get; set; }

        [MaxLength(255)]
        public string? DestinationName { get; set; }

        [MaxLength(500)]
        public string? DestinationAddress { get; set; }

        public int GeofenceRadiusMeters { get; set; } = 200;

        public GroupArrivalStatus GroupArrivalStatus { get; set; } = GroupArrivalStatus.NotApplicable;

        public bool FinalArrivalNotificationSent { get; set; } = false;

        public DateTime? ArrivalNotificationSentAt { get; set; }

        // ---------- Navigation ----------
        [ForeignKey(nameof(GroupId))]
        public virtual Group? Group { get; set; }

        public virtual ICollection<TaskRequiredMember> RequiredMembers { get; set; } = new List<TaskRequiredMember>();
    }
}










































//using System;
//using System.Collections.Generic;

//namespace TODOLISTAPI.Models;

//public partial class Task
//{
//    public int Id { get; set; }

//    public string Title { get; set; } = null!;

//    public string? Description { get; set; }

//    public bool IsTimeBased { get; set; }

//    public DateOnly? DueDate { get; set; }

//    public TimeOnly? DueTime { get; set; }

//    public int? GroupId { get; set; }

//    public int CreatedBy { get; set; }

//    public int? AssignedTo { get; set; }

//    public string Status { get; set; } = null!;

//    public DateTime CreatedAt { get; set; }

//    public DateTime UpdatedAt { get; set; }

//    public decimal? Latitude { get; set; }

//    public decimal? Longitude { get; set; }

//    public int GeofenceRadiusMeters { get; set; }

//    public bool GeofenceEnabled { get; set; }

//    public virtual User? AssignedToNavigation { get; set; }

//    public virtual User CreatedByNavigation { get; set; } = null!;

//    public virtual ICollection<ForwardedTask> ForwardedTasks { get; set; } = new List<ForwardedTask>();

//    public virtual GroupsUser? Group { get; set; }

//    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();

//    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

//    public virtual ICollection<TaskMention> TaskMentions { get; set; } = new List<TaskMention>();

//    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();
//}
=======
﻿using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

public partial class Task
{
    public int Id { get; set; }

    public string Title { get; set; } = null!;

    public string? Description { get; set; }

    public bool IsTimeBased { get; set; }

    public DateOnly? DueDate { get; set; }

    public TimeOnly? DueTime { get; set; }

    public int? GroupId { get; set; }

    public int CreatedBy { get; set; }

    public int? AssignedTo { get; set; }

    public string Status { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public decimal? Latitude { get; set; }

    public decimal? Longitude { get; set; }

    public int GeofenceRadiusMeters { get; set; }

    public bool GeofenceEnabled { get; set; }

    public virtual User? AssignedToNavigation { get; set; }

    public virtual User CreatedByNavigation { get; set; } = null!;

    public virtual ICollection<ForwardedTask> ForwardedTasks { get; set; } = new List<ForwardedTask>();

    public virtual GroupsUser? Group { get; set; }

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();

    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

    public virtual ICollection<TaskMention> TaskMentions { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();
}
>>>>>>> b33a215342458c28bbd01d71ee1413fc82a34541
