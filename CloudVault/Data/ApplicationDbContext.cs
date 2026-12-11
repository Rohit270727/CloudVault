using CloudVault.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
 
namespace CloudVault.Data;
 
public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }
 
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<SharedDocument> SharedDocuments => Set<SharedDocument>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<DocumentAccessLog> DocumentAccessLogs => Set<DocumentAccessLog>();
    public DbSet<Assignment> Assignments => Set<Assignment>();
    public DbSet<AssignmentReminder> AssignmentReminders => Set<AssignmentReminder>();
    public DbSet<ProcessingJob> ProcessingJobs => Set<ProcessingJob>();
    public DbSet<JobHistory> JobHistories => Set<JobHistory>();
    public DbSet<WorkerNode> WorkerNodes => Set<WorkerNode>();
 
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Document>().HasOne(d => d.Owner).WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Document>().HasIndex(d => new { d.UserId, d.IsDeleted });
        b.Entity<SharedDocument>().HasOne(s => s.Document).WithMany(d => d.Shares).HasForeignKey(s => s.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<SharedDocument>().HasOne(s => s.SharedWithUser).WithMany().HasForeignKey(s => s.SharedWithUserId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<Submission>().HasOne(s => s.Document).WithMany().HasForeignKey(s => s.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Submission>().HasOne(s => s.Student).WithMany().HasForeignKey(s => s.StudentId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<Submission>().HasOne(s => s.Faculty).WithMany().HasForeignKey(s => s.FacultyId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<DocumentVersion>().HasOne(v => v.Document).WithMany(d => d.Versions).HasForeignKey(v => v.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Notification>().HasIndex(n => new { n.UserId, n.IsRead });
        b.Entity<Notification>().HasOne<ApplicationUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Comment>().HasOne(c => c.Submission).WithMany(s => s.Comments).HasForeignKey(c => c.SubmissionId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Comment>().HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<DocumentAccessLog>().HasOne(l => l.Document).WithMany().HasForeignKey(l => l.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<DocumentAccessLog>().HasIndex(l => new { l.DocumentId, l.At });
        b.Entity<Assignment>().HasOne(a => a.Faculty).WithMany().HasForeignKey(a => a.FacultyId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<Assignment>().HasIndex(a => a.Deadline);
        b.Entity<Submission>().HasOne(s => s.Assignment).WithMany().HasForeignKey(s => s.AssignmentId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<AssignmentReminder>().HasOne(r => r.Assignment).WithMany().HasForeignKey(r => r.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<AssignmentReminder>().HasIndex(r => new { r.AssignmentId, r.StudentId }).IsUnique();
        // Phase 6: distributed job queue
        b.Entity<ProcessingJob>().HasOne(j => j.Document).WithMany().HasForeignKey(j => j.DocumentId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<ProcessingJob>().HasIndex(j => j.IdempotencyKey).IsUnique();                         // idempotency: the same work cannot be queued twice
        b.Entity<ProcessingJob>().HasIndex(j => new { j.Status, j.Priority, j.CreatedAt });            // the claim query
        b.Entity<JobHistory>().HasOne(h => h.Job).WithMany(j => j.History).HasForeignKey(h => h.JobId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<JobHistory>().HasIndex(h => new { h.JobId, h.At });
        b.Entity<WorkerNode>().HasKey(w => w.Id);
        b.Entity<ActivityLog>().HasOne(l => l.User).WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.SetNull);
    }
}
