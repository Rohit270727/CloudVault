using Microsoft.AspNetCore.Identity;
using System.ComponentModel.DataAnnotations;
 
namespace CloudVault.Models;
 
public static class Roles
{
    public const string Student = "Student", Faculty = "Faculty", Admin = "Admin";
    public static readonly string[] All = { Student, Faculty, Admin };
}
 
public enum DocumentStatus { Ready = 0, Processing = 1, Failed = 2 }
public enum SharePermission { View = 0, Download = 1 }
public enum SubmissionStatus { Pending = 0, Reviewed = 1, Approved = 2, NeedsChanges = 3 }
 
public class ApplicationUser : IdentityUser
{
    [MaxLength(100)] public string FullName { get; set; } = "";
    public long StorageQuotaBytes { get; set; } = 100L * 1024 * 1024; // 100 MB per user
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [MaxLength(100)] public string? Department { get; set; }
    public bool IsActive { get; set; } = true;          // admin can deactivate: blocks login and ends open sessions
    public DateTime? DeactivatedAt { get; set; }
}
 
public class Document
{
    public int DocumentId { get; set; }
    public string UserId { get; set; } = "";
    public ApplicationUser? Owner { get; set; }
    [MaxLength(260)] public string FileName { get; set; } = "";
    [MaxLength(80)] public string StoredName { get; set; } = "";   // blob / file key (GUID)
    [MaxLength(100)] public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    [MaxLength(40)] public string Category { get; set; } = "Notes";
    [MaxLength(200)] public string Tags { get; set; } = "";        // stored as ",lab,exam," (see TagRules), so one LIKE finds a whole tag
    public DateTime UploadDate { get; set; } = DateTime.UtcNow;
    public bool IsFavorite { get; set; }
    public bool IsDeleted { get; set; }          // recycle bin
    public DateTime? DeletedAt { get; set; }
    public DateTime? LastViewedAt { get; set; }   // recently viewed
    public DocumentStatus Status { get; set; } = DocumentStatus.Ready;   // Processing while the background worker scans and stores the file
    [MaxLength(200)] public string? FailureReason { get; set; }
    [MaxLength(64)] public string? ContentHash { get; set; }          // SHA-256 (hex) of the current file; null for files uploaded before hashing existed
    public DateTime? IntegrityCheckedAt { get; set; }
    public bool? IntegrityOk { get; set; }                            // null = never verified
    public List<SharedDocument> Shares { get; set; } = new();
    public List<DocumentVersion> Versions { get; set; } = new();
}
 
public class SharedDocument
{
    [Key] public int ShareId { get; set; }
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    public string SharedWithUserId { get; set; } = "";
    public ApplicationUser? SharedWithUser { get; set; }
    public SharePermission Permission { get; set; }
    public DateTime SharedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; set; }      // document expiry
}
 
public class Submission
{
    public int SubmissionId { get; set; }
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    public string StudentId { get; set; } = "";
    public ApplicationUser? Student { get; set; }
    public string FacultyId { get; set; } = "";
    public ApplicationUser? Faculty { get; set; }
    [MaxLength(150)] public string Title { get; set; } = "";
    public DateTime? Deadline { get; set; }                  // copied from the assignment (UTC)
    public bool IsLate { get; set; }                         // submitted after the deadline; fixed at submit time, recomputed if the deadline is edited
    public int? AssignmentId { get; set; }
    public Assignment? Assignment { get; set; }
    public SubmissionStatus Status { get; set; }
    [MaxLength(1000)] public string? Feedback { get; set; }
    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAt { get; set; }
    public List<Comment> Comments { get; set; } = new();
}
 
public class ActivityLog
{
    [Key] public int LogId { get; set; }
    public string? UserId { get; set; }
    public ApplicationUser? User { get; set; }
    [MaxLength(300)] public string Action { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class DocumentVersion
{
    [Key] public int VersionId { get; set; }
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    public int VersionNo { get; set; }
    [MaxLength(80)] public string StoredName { get; set; } = "";
    [MaxLength(260)] public string FileName { get; set; } = "";
    public long SizeBytes { get; set; }
    [MaxLength(64)] public string? ContentHash { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;   // when this version was replaced
}

public class Notification
{
    public int NotificationId { get; set; }
    public string UserId { get; set; } = "";
    [MaxLength(300)] public string Message { get; set; } = "";
    [MaxLength(200)] public string? Url { get; set; }
    public bool IsRead { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Comment
{
    public int CommentId { get; set; }
    public int SubmissionId { get; set; }
    public Submission? Submission { get; set; }
    public string UserId { get; set; } = "";
    public ApplicationUser? User { get; set; }
    [MaxLength(1000)] public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum AccessType { Preview = 0, Download = 1, DownloadVersion = 2, ShareGranted = 3, ShareUpdated = 4, ShareRevoked = 5 }

/// <summary>One row per view/download of a document and per change to its sharing.
/// Actor and target emails are copied in so the record stays readable even if an account changes.</summary>
public class DocumentAccessLog
{
    public int Id { get; set; }
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    public string? ActorId { get; set; }
    [MaxLength(200)] public string ActorEmail { get; set; } = "";
    public AccessType Type { get; set; }
    [MaxLength(200)] public string? TargetEmail { get; set; }     // the person a share was granted to / revoked from
    [MaxLength(200)] public string? Detail { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>Created by faculty; students submit documents against it.</summary>
public class Assignment
{
    public int AssignmentId { get; set; }
    public string FacultyId { get; set; } = "";
    public ApplicationUser? Faculty { get; set; }
    [MaxLength(150)] public string Title { get; set; } = "";
    [MaxLength(1000)] public string? Description { get; set; }
    public DateTime Deadline { get; set; }                   // UTC
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One row per (assignment, student) once a deadline reminder was sent. The unique index makes reminders idempotent.</summary>
public class AssignmentReminder
{
    public int Id { get; set; }
    public int AssignmentId { get; set; }
    public Assignment? Assignment { get; set; }
    public string StudentId { get; set; } = "";
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
}

// ================= Phase 6: distributed processing =================

public enum JobType { ProcessUpload = 0 }
public enum JobStatus { Queued = 0, Running = 1, Succeeded = 2, Failed = 3, Cancelled = 4 }
public enum WorkerStatus { Active = 0, Stopped = 1, Dead = 2 }
public enum JobEventType { Enqueued = 0, Claimed = 1, Succeeded = 2, Retrying = 3, Failed = 4, Recovered = 5, Released = 6, Duplicate = 7, Cancelled = 8, ManualRetry = 9, Reprioritised = 10, Skipped = 11, LockLost = 12 }

/// <summary>One unit of background work, stored in the database so any worker process can claim it.
/// A worker claims a row with a conditional UPDATE (Status Queued -> Running), so two workers can never run the same job at once.</summary>
public class ProcessingJob
{
    public int Id { get; set; }
    public JobType Type { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public int Priority { get; set; } = 5;       // higher runs first; ties run oldest first
    [MaxLength(120)] public string IdempotencyKey { get; set; } = "";  // unique: enqueueing the same work twice returns the existing job
    public int? DocumentId { get; set; }                              // set to null by the database if the document is removed
    public Document? Document { get; set; }
    [MaxLength(450)] public string? UserId { get; set; }              // owner, kept for notifications
    [MaxLength(260)] public string? Label { get; set; }               // file name snapshot, so history stays readable after the document is gone
    [MaxLength(200)] public string Payload { get; set; } = "";       // for ProcessUpload: the staged file key
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTime RunAfter { get; set; } = DateTime.UtcNow;         // backoff: not claimable before this time
    [MaxLength(120)] public string? LockedBy { get; set; }            // worker id while Running
    public DateTime? LockedAt { get; set; }
    public DateTime? LastHeartbeat { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    [MaxLength(500)] public string? LastError { get; set; }
    public List<JobHistory> History { get; set; } = new();
}

/// <summary>Append-only history of everything that happens to a job (who claimed it, retries, recoveries, ...).</summary>
public class JobHistory
{
    public int Id { get; set; }
    public int JobId { get; set; }
    public ProcessingJob? Job { get; set; }
    public JobEventType Event { get; set; }
    [MaxLength(120)] public string? WorkerId { get; set; }
    [MaxLength(500)] public string? Message { get; set; }
    public int Attempt { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>One row per worker (a worker is one processing loop inside a process). Updated by heartbeat.</summary>
public class WorkerNode
{
    [MaxLength(120)] public string Id { get; set; } = "";            // host:pid:n
    [MaxLength(100)] public string Host { get; set; } = "";
    public int ProcessId { get; set; }
    public WorkerStatus Status { get; set; } = WorkerStatus.Active;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;
    public int? CurrentJobId { get; set; }
    public int JobsSucceeded { get; set; }
    public int JobsFailed { get; set; }
}
