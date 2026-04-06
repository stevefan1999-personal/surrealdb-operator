using System.Net;
using Cronos;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Controllers;

[EntityRbac(typeof(BackupSchedule), Verbs = RbacVerb.All)]
[EntityRbac(typeof(Backup), Verbs = RbacVerb.All)]
public class BackupScheduleController(
  IKubernetesClient client,
  ILogger<BackupScheduleController> logger
) : IEntityController<BackupSchedule>
{
  // Label placed on auto-created Backup CRs so they can be listed by schedule name.
  private const string ScheduleLabel = "surrealdb.io/schedule";

  private static readonly TimeSpan ShortRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan MaxRequeue = TimeSpan.FromMinutes(10);

  public async Task<ReconciliationResult<BackupSchedule>> ReconcileAsync(
    BackupSchedule entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    logger.LogInformation("Reconciling BackupSchedule {Namespace}/{Name}",
      ns, entity.Metadata.Name);

    // ── 1. Parse cron and determine next occurrence ───────────────────────
    DateTimeOffset? nextOccurrence;
    try
    {
      var expr = CronExpression.Parse(entity.Spec.Schedule);
      var from = entity.Status.LastBackupTime != null
        ? DateTimeOffset.Parse(entity.Status.LastBackupTime)
        : DateTimeOffset.UtcNow;
      nextOccurrence = expr.GetNextOccurrence(from, TimeZoneInfo.Utc);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        "Invalid cron expression '{Schedule}' in BackupSchedule {Name}: {Error}",
        entity.Spec.Schedule, entity.Metadata.Name, ex.Message);
      SetCondition(entity, "Ready", "False", "InvalidSchedule",
        $"Invalid cron expression: {ex.Message}");
      await client.UpdateStatusAsync(entity, ct);
      return ReconciliationResult<BackupSchedule>.Success(entity, MaxRequeue);
    }

    // ── 2. Create Backup CR if due ────────────────────────────────────────
    if (nextOccurrence == null || DateTimeOffset.UtcNow >= nextOccurrence.Value)
    {
      await CreateScheduledBackupAsync(entity, ns, ct);
      entity.Status.LastBackupTime = DateTime.UtcNow.ToString("O");

      // Recompute next occurrence from now.
      var expr2 = CronExpression.Parse(entity.Spec.Schedule);
      nextOccurrence = expr2.GetNextOccurrence(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
    }

    entity.Status.NextBackupTime = nextOccurrence?.ToString("O");

    // ── 3. GFS retention pass ─────────────────────────────────────────────
    await RunRetentionPassAsync(entity, ns, ct);

    // ── 4. Update status counts and conditions ────────────────────────────
    var all = await client.ListAsync<Backup>(
      ns,
      labelSelector: $"{ScheduleLabel}={entity.Metadata.Name}",
      cancellationToken: ct);

    entity.Status.ActiveBackups = all.Count(b =>
      HasCondition(b, Backup.ConditionType.Complete, "True") &&
      !HasCondition(b, Backup.ConditionType.Expired, "True"));
    entity.Status.ExpiredBackups = all.Count(b =>
      HasCondition(b, Backup.ConditionType.Expired, "True"));

    SetCondition(entity, "Ready", "True", "ScheduleActive",
      $"Schedule is active; next backup at {entity.Status.NextBackupTime ?? "unknown"}");

    await client.UpdateStatusAsync(entity, ct);

    // Requeue at next occurrence, clamped to [30s, 10min].
    var delay = nextOccurrence.HasValue
      ? nextOccurrence.Value - DateTimeOffset.UtcNow
      : MaxRequeue;
    return ReconciliationResult<BackupSchedule>.Success(entity,
      TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, ShortRequeue.TotalSeconds, MaxRequeue.TotalSeconds)));
  }

  public Task<ReconciliationResult<BackupSchedule>> DeletedAsync(
    BackupSchedule entity, CancellationToken ct)
  {
    logger.LogInformation("BackupSchedule {Namespace}/{Name} deleted",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    // Owner references on created Backup CRs handle cascading delete.
    return Task.FromResult(ReconciliationResult<BackupSchedule>.Success(entity));
  }

  // ─── Backup creation ──────────────────────────────────────────────────────

  private async Task CreateScheduledBackupAsync(
    BackupSchedule entity, string? ns, CancellationToken ct)
  {
    var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
    // Name pattern: {cluster}-{schedule}-{timestamp}, truncated to 63 chars
    // keeping the 15-char "-{timestamp}" suffix intact.
    var suffix = $"-{timestamp}";
    var prefix = $"{entity.Spec.ClusterRef.Name}-{entity.Metadata.Name}";
    var maxPrefix = 63 - suffix.Length;
    if (prefix.Length > maxPrefix)
      prefix = prefix[..maxPrefix];
    var name = prefix + suffix;

    var retentionPolicy = entity.Spec.BackupTemplate?.Spec.RetentionPolicy ?? RetentionPolicy.Soft;
    var expiresAt = ComputeExpiresAt(entity.Spec.Retain);

    var backup = new Backup
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [ScheduleLabel] = entity.Metadata.Name,
        },
        OwnerReferences = [CreateOwnerReference(entity)],
      },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = entity.Spec.ClusterRef.Name },
        DestinationRef = new Backup.ResourceRef { Name = entity.Spec.DestinationRef.Name },
        ScheduleRef = new Backup.ResourceRef { Name = entity.Metadata.Name },
        ExpiresAt = expiresAt,
        RetentionPolicy = retentionPolicy,
      },
    };

    try
    {
      await client.CreateAsync(backup, ct);
      logger.LogInformation("Created scheduled Backup {Namespace}/{Name}", ns, name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      // Timestamp collision is astronomically unlikely but handled for safety.
      logger.LogWarning("Backup {Name} already exists, skipping creation", name);
    }
  }

  // ─── Retention / GC ───────────────────────────────────────────────────────

  private async Task RunRetentionPassAsync(
    BackupSchedule entity, string? ns, CancellationToken ct)
  {
    var backups = await client.ListAsync<Backup>(
      ns,
      labelSelector: $"{ScheduleLabel}={entity.Metadata.Name}",
      cancellationToken: ct);

    var now = DateTime.UtcNow;

    // Mark Complete (non-Expired) backups whose expiresAt has passed.
    foreach (var b in backups.Where(b =>
      HasCondition(b, Backup.ConditionType.Complete, "True") &&
      !HasCondition(b, Backup.ConditionType.Expired, "True") &&
      b.Spec.ExpiresAt.HasValue &&
      b.Spec.ExpiresAt.Value < now))
    {
      SetCondition(b, Backup.ConditionType.Expired, "True", "BackupExpired", "Backup has expired");
      b.Status.Message = "Backup has expired";
      await client.UpdateStatusAsync(b, ct);
    }

    // GFS algorithm: mark Complete backups outside all retention windows as Expired.
    var active = backups.Where(b =>
      HasCondition(b, Backup.ConditionType.Complete, "True") &&
      !HasCondition(b, Backup.ConditionType.Expired, "True")).ToList();
    var keepSet = ComputeKeepSet(active, entity.Spec.Retain);
    foreach (var b in active.Where(b => !keepSet.Contains(b.Metadata.Name)))
    {
      SetCondition(b, Backup.ConditionType.Expired, "True", "GFSRetention",
        "Marked expired by GFS retention policy");
      b.Status.Message = "Marked expired by GFS retention policy";
      await client.UpdateStatusAsync(b, ct);
    }

    // Delete backups whose data is missing (DataVerified=False) — stale CR references.
    foreach (var b in backups.Where(b => HasCondition(b, Backup.ConditionType.DataVerified, "False")))
    {
      await client.DeleteAsync(b, ct);
      logger.LogInformation("Deleted data-missing Backup {Namespace}/{Name}",
        ns, b.Metadata.Name);
    }

    // Enforce hardRetentionLimit: delete oldest Expired first, then oldest Active.
    var counted = backups
      .Where(b => HasCondition(b, Backup.ConditionType.Complete, "True") ||
                  HasCondition(b, Backup.ConditionType.Expired, "True"))
      .OrderBy(b => b.Metadata.CreationTimestamp ?? DateTime.MinValue)
      .ToList();

    var limit = entity.Spec.HardRetentionLimit;
    while (counted.Count > limit)
    {
      var victim = counted.FirstOrDefault(b => HasCondition(b, Backup.ConditionType.Expired, "True"))
        ?? counted.First();
      await client.DeleteAsync(victim, ct);
      if (!HasCondition(victim, Backup.ConditionType.Expired, "True"))
        logger.LogWarning(
          "Hard retention limit exceeded: force-deleting Active Backup {Name}", victim.Metadata.Name);
      else
        logger.LogInformation("Hard retention: deleted Expired Backup {Name}", victim.Metadata.Name);
      counted.Remove(victim);
    }
  }

  /// <summary>
  /// GFS keep-set: returns the names of Backup CRs that should NOT be marked Expired.
  /// Applies last-N, hourly, daily, weekly, monthly, and yearly windows.
  /// </summary>
  private static HashSet<string> ComputeKeepSet(
    IList<Backup> active, BackupSchedule.RetainSpec retain)
  {
    var sorted = active
      .OrderByDescending(b => b.Metadata.CreationTimestamp ?? DateTime.MinValue)
      .ToList();

    var keep = new HashSet<string>();
    var now = DateTime.UtcNow;

    // Always keep the N most recent regardless of age.
    foreach (var b in sorted.Take(retain.Last ?? 0))
      keep.Add(b.Metadata.Name);

    if (retain.Hourly.HasValue)
      KeepBestPerWindow(sorted, keep, retain.Hourly.Value,
        h => (now.AddHours(-(h + 1)), now.AddHours(-h)));

    if (retain.Daily.HasValue)
      KeepBestPerWindow(sorted, keep, retain.Daily.Value,
        d => (now.Date.AddDays(-d), now.Date.AddDays(-d + 1)));

    if (retain.Weekly.HasValue)
    {
      // Align to Monday (ISO week start).
      var weekStart = now.Date.AddDays(-(int)now.DayOfWeek == 0 ? 6 : (int)now.DayOfWeek - 1);
      KeepBestPerWindow(sorted, keep, retain.Weekly.Value,
        w => (weekStart.AddDays(-w * 7), weekStart.AddDays((-w + 1) * 7)));
    }

    if (retain.Monthly.HasValue)
      KeepBestPerWindow(sorted, keep, retain.Monthly.Value, m =>
      {
        var start = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-m);
        return (start, start.AddMonths(1));
      });

    if (retain.Yearly.HasValue)
      KeepBestPerWindow(sorted, keep, retain.Yearly.Value, y =>
      {
        var start = new DateTime(now.Year - y, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return (start, start.AddYears(1));
      });

    return keep;
  }

  /// <summary>
  /// For each of <paramref name="count"/> windows produced by <paramref name="windowFor"/>,
  /// adds the most recent backup within that window to <paramref name="keep"/>.
  /// </summary>
  private static void KeepBestPerWindow(
    List<Backup> sorted,
    HashSet<string> keep,
    int count,
    Func<int, (DateTime Start, DateTime End)> windowFor)
  {
    for (var i = 0; i < count; i++)
    {
      var (start, end) = windowFor(i);
      var best = sorted.FirstOrDefault(b =>
      {
        var created = b.Metadata.CreationTimestamp ?? DateTime.MinValue;
        return created >= start && created < end;
      });
      if (best != null)
        keep.Add(best.Metadata.Name);
    }
  }

  /// <summary>
  /// Returns the farthest expiry time implied by the retention spec.
  /// Returns null when only <see cref="BackupSchedule.RetainSpec.Last"/> is configured
  /// (count-based retention has no fixed time horizon).
  /// </summary>
  private static DateTime? ComputeExpiresAt(BackupSchedule.RetainSpec retain)
  {
    var now = DateTime.UtcNow;
    var candidates = new List<DateTime>();

    if (retain.Yearly.HasValue)  candidates.Add(now.AddYears(retain.Yearly.Value));
    if (retain.Monthly.HasValue) candidates.Add(now.AddMonths(retain.Monthly.Value));
    if (retain.Weekly.HasValue)  candidates.Add(now.AddDays(retain.Weekly.Value * 7));
    if (retain.Daily.HasValue)   candidates.Add(now.AddDays(retain.Daily.Value));
    if (retain.Hourly.HasValue)  candidates.Add(now.AddHours(retain.Hourly.Value));

    return candidates.Count > 0 ? candidates.Max() : null;
  }

  // ─── Helpers ──────────────────────────────────────────────────────────────

  private static bool HasCondition(Backup entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(
    Backup entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    // Only update LastTransitionTime when the Status value actually changes.
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status
      ? existing.LastTransitionTime
      : DateTime.UtcNow;
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = transitionTime,
    };
    if (idx >= 0)
      entity.Status.Conditions[idx] = condition;
    else
      entity.Status.Conditions.Add(condition);
  }

  private static void SetCondition(
    BackupSchedule entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    // Only update LastTransitionTime when the Status value actually changes.
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status
      ? existing.LastTransitionTime
      : DateTime.UtcNow;
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = transitionTime,
    };
    if (idx >= 0)
      entity.Status.Conditions[idx] = condition;
    else
      entity.Status.Conditions.Add(condition);
  }

  private static V1OwnerReference CreateOwnerReference(BackupSchedule entity) =>
    new()
    {
      ApiVersion = entity.ApiVersion,
      Kind = entity.Kind,
      Name = entity.Metadata.Name,
      Uid = entity.Metadata.Uid,
      Controller = true,
      BlockOwnerDeletion = true,
    };
}
