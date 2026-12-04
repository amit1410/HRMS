using HRMS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HRMS.Infrastructure.Persistence.Configurations;

public sealed class LeaveApprovalWorkflowConfiguration :
    IEntityTypeConfiguration<LeaveWorkflowVersion>, IEntityTypeConfiguration<LeaveWorkflowAssignment>,
    IEntityTypeConfiguration<LeaveRequestApprovalStep>, IEntityTypeConfiguration<LeaveWorkflowAudit>
{
    public void Configure(EntityTypeBuilder<LeaveWorkflowVersion> b)
    {
        b.ToTable("LeaveWorkflowVersions");
        b.HasAlternateKey(x => new { x.TenantId, x.Id });
        b.HasIndex(x => new { x.TenantId, x.Code, x.VersionNumber }).IsUnique();
        b.Property(x => x.Code).HasMaxLength(40);
        b.Property(x => x.Name).HasMaxLength(120);
        b.Property(x => x.Sequence);
    }

    public void Configure(EntityTypeBuilder<LeaveWorkflowAssignment> b)
    {
        b.ToTable("LeaveWorkflowAssignments");
        b.Property(x => x.Slot).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.Target, x.TargetId, x.Slot }).IsUnique();
        b.HasOne(x => x.Version).WithMany().HasForeignKey(x => new { x.TenantId, x.VersionId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<LeaveRequestApprovalStep> b)
    {
        b.ToTable("LeaveRequestApprovalSteps");
        b.HasAlternateKey(x => new { x.TenantId, x.Id });
        b.OwnsMany(x => x.EligibleApprovers, approver =>
        {
            approver.ToTable("LeaveStepApprovers");
            approver.WithOwner().HasForeignKey(x => new { x.TenantId, x.StepId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id });
            approver.HasKey(x => new { x.TenantId, x.StepId, x.UserId });
            approver.HasIndex(x => new { x.TenantId, x.UserId, x.StepId });
        });
        b.HasIndex(x => new { x.TenantId, x.RequestId, x.Position }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ApproverUserId, x.Status, x.RequestId });
        b.HasOne(x => x.Request).WithMany(x => x.ApprovalSteps).HasForeignKey(x => new { x.TenantId, x.RequestId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Version).WithMany().HasForeignKey(x => new { x.TenantId, x.VersionId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Issue).HasMaxLength(500);
        b.Property(x => x.Reason).HasMaxLength(500);
    }

    public void Configure(EntityTypeBuilder<LeaveWorkflowAudit> b)
    {
        b.ToTable("LeaveWorkflowAudits");
        b.HasIndex(x => new { x.TenantId, x.RequestId, x.OccurredAtUtc });
        b.HasOne<LeaveRequest>().WithMany().HasForeignKey(x => new { x.TenantId, x.RequestId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Action).HasMaxLength(30);
        b.Property(x => x.Reason).HasMaxLength(500);
    }
}
