using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronos;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Controllers;

[EntityRbac(typeof(BackupSchedule), Verbs = RbacVerb.All)]
[EntityRbac(typeof(Backup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroSchedule), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroDeleteBackupRequest), Verbs = RbacVerb.All)]
public class BackupScheduleController(
  IKubernetesClient client,
  IKubernetesCustomObjects customObjects,
  ILogger<BackupScheduleController> logger
) : IEntityController<BackupSchedule>
{
  private const string VeleroNamespace = "velero";
  private const string ScheduleLabel = "surrealdb.io/schedule";
  private const string VeleroScheduleLabelKey = "velero.io/schedule-name";

  private static readonly TimeSpan ShortRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan MaxRequeue = TimeSpan.FromMinutes(10);

  private static readonly JsonSerializerOptions StatusJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public async Task<ReconciliationResult<BackupSchedule>> ReconcileAsync(
    BackupSchedule entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    logger.LogInformation("Reconciling BackupSchedule {Namespace}/{Name}", ns, entity.Metadata.Name);

    // ── 1. Validate cron expression (syntax only; Velero executes it) ──────
    CronExpression? cronExpr;
    try
    {
      cronExpr = CronExpression.Parse(entity.Spec.Schedule);
    }
    catch (Exception ex)
    {
      logger.LogWarning("Invalid cron expression '{Schedule}' in BackupSchedule {Name}: {Error}",
        entity.Spec.Schedule, entity.Metadata.Name, ex.Message);
      SetCondition(entity, "Ready", "False", "InvalidSchedule",
        $"Invalid cron expression: {ex.Message}");
      await CommitStatusAsync(entity, ct);
      return ReconciliationResult<BackupSchedule>.Success(entity, MaxRequeue);
    }

    // ── 2. Ensure Velero Schedule exists / is up-to-date ──────────────────
    var veleroScheduleName = GetVeleroScheduleName(ns, entity.Metadata.Name);
    await EnsureVeleroScheduleAsync(entity, veleroScheduleName, ns, ct);
    entity.Status.VeleroScheduleName = veleroScheduleName;

    // ── 3. Mirror Velero-spawned Backups into our namespace ────────────────
    await SyncBackupCRsFromVeleroAsync(entity, veleroScheduleName, ns, ct);

    // ── 4. GFS retention pass ──────────────────────────────────────────────
    await RunRetentionPassAsync(entity, ns, ct);

    // ── 5. Propagate expired Backups to Velero DeleteBackupRequests ────────
    await PropagateExpirationToVeleroAsync(entity, ns, ct);

    // ── 6. Sync schedule status from Velero Schedule ───────────────────────
    await SyncScheduleStatusAsync(entity, veleroScheduleName, ct);

    // ── 7. Update status counts and conditions ────────────────────────────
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
      $"Velero Schedule '{veleroScheduleName}' is active");
    entity.Status.ObservedScheduleVersion = entity.Metadata.Generation;

    await CommitStatusAsync(entity, ct);

    // Requeue based on next cron occurrence, clamped to [30s, 10min].
    var from = entity.Status.LastBackupTime != null
      ? DateTimeOffset.Parse(entity.Status.LastBackupTime)
      : DateTimeOffset.UtcNow;
    var nextOccurrence = cronExpr.GetNextOccurrence(from, TimeZoneInfo.Utc);
    var delay = nextOccurrence.HasValue
      ? nextOccurrence.Value - DateTimeOffset.UtcNow
      : MaxRequeue;
    return ReconciliationResult<BackupSchedule>.Success(entity,
      TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, ShortRequeue.TotalSeconds, MaxRequeue.TotalSeconds)));
  }

  public async Task<ReconciliationResult<BackupSchedule>> DeletedAsync(
    BackupSchedule entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    logger.LogInformation("BackupSchedule {Namespace}/{Name} deleted — cleaning up Velero Schedule",
      ns, entity.Metadata.Name);

    if (!string.IsNullOrEmpty(entity.Status.VeleroScheduleName))
      await DeleteVeleroScheduleAsync(entity.Status.VeleroScheduleName, ct);

    return ReconciliationResult<BackupSchedule>.Success(entity);
  }

  // ─── Velero Schedule provisioning ────────────────────────────────────────

  private async Task EnsureVeleroScheduleAsync(
    BackupSchedule entity, string veleroScheduleName, string ns, CancellationToken ct)
  {
    var retentionPolicy = entity.Spec.BackupTemplate?.Spec.RetentionPolicy ?? RetentionPolicy.Soft;
    var expiresAt = ComputeExpiresAt(entity.Spec.Retain);
    string ttl;
    if (expiresAt.HasValue)
    {
      var remaining = expiresAt.Value - DateTime.UtcNow + TimeSpan.FromDays(7);
      if (remaining < TimeSpan.FromHours(1)) remaining = TimeSpan.FromDays(37);
      ttl = $"{(long)remaining.TotalHours}h0m0s";
    }
    else
    {
      ttl = "888h0m0s";
    }

    // Pre-serialize sub-objects to avoid raw-string interpolation conflicts with literal braces.
    var labelSelectorJson = JsonSerializer.Serialize(new
    {
      matchLabels = new Dictionary<string, string>
      {
        ["app.kubernetes.io/instance"] = entity.Spec.ClusterRef.Name,
      },
    });
    var bslName = BackupDestinationController.GetBslName(ns, entity.Spec.DestinationRef.Name);

    var scheduleJson = $$"""
      {
        "apiVersion": "velero.io/v1",
        "kind": "Schedule",
        "metadata": {
          "name": "{{veleroScheduleName}}",
          "namespace": "{{VeleroNamespace}}",
          "labels": {
            "app.kubernetes.io/managed-by": "surrealdb-operator",
            "surrealdb.io/schedule-namespace": "{{ns}}",
            "surrealdb.io/schedule-name": "{{entity.Metadata.Name}}"
          }
        },
        "spec": {
          "schedule": {{JsonSerializer.Serialize(entity.Spec.Schedule)}},
          "template": {
            "includedNamespaces": [{{JsonSerializer.Serialize(ns)}}],
            "labelSelector": {{labelSelectorJson}},
            "defaultVolumesToFsBackup": true,
            "snapshotVolumes": false,
            "storageLocation": {{JsonSerializer.Serialize(bslName)}},
            "ttl": "{{ttl}}"
          },
          "paused": false,
          "useOwnerReferencesInBackup": false
        }
      }
      """;

    logger.LogInformation("Applying Velero Schedule {Name} in velero namespace", veleroScheduleName);
    try
    {
      await customObjects.PatchAsync(
        new V1Patch(scheduleJson, V1Patch.PatchType.ApplyPatch),
        "velero.io", "v1", VeleroNamespace, "schedules", veleroScheduleName,
        fieldManager: "surrealdb-operator", force: true,
        cancellationToken: ct);
      logger.LogInformation("Successfully applied Velero Schedule {Name}", veleroScheduleName);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to apply Velero Schedule {Name}", veleroScheduleName);
      throw;
    }
  }

  private async Task DeleteVeleroScheduleAsync(string veleroScheduleName, CancellationToken ct)
  {
    try
    {
      await customObjects.DeleteAsync(
        "velero.io", "v1", VeleroNamespace, "schedules", veleroScheduleName,
        cancellationToken: ct);
      logger.LogInformation("Deleted Velero Schedule {Name}", veleroScheduleName);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Velero Schedule {Name} already gone", veleroScheduleName);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Error deleting Velero Schedule {Name}", veleroScheduleName);
    }
  }

  // ─── Mirror Velero Backups → our Backup CRs ───────────────────────────────

  private async Task SyncBackupCRsFromVeleroAsync(
    BackupSchedule entity, string veleroScheduleName, string ns, CancellationToken ct)
  {
    // List Velero Backups spawned by this Schedule.
    IList<VeleroBackup> veleroBackups;
    try
    {
      veleroBackups = await client.ListAsync<VeleroBackup>(
        VeleroNamespace,
        labelSelector: $"{VeleroScheduleLabelKey}={veleroScheduleName}",
        cancellationToken: ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Velero CRDs not installed or no Backups for Schedule {Name}", veleroScheduleName);
      return;
    }

    // List existing our Backup CRs for this schedule.
    var existingBackups = await client.ListAsync<Backup>(
      ns,
      labelSelector: $"{ScheduleLabel}={entity.Metadata.Name}",
      cancellationToken: ct);
    var existingVeleroNames = existingBackups
      .Where(b => b.Status.VeleroBackupName != null)
      .Select(b => b.Status.VeleroBackupName!)
      .ToHashSet();

    // Create mirroring Backup CRs for any Velero Backup not yet mirrored.
    foreach (var vb in veleroBackups.Where(vb => !existingVeleroNames.Contains(vb.Metadata.Name)))
    {
      await CreateMirrorBackupAsync(entity, vb, ns, ct);

      // Track the most recent velero backup name.
      if (entity.Status.LastVeleroBackupName == null ||
          (vb.Metadata.CreationTimestamp ?? DateTime.MinValue) >
          (existingBackups.MaxBy(b => b.Metadata.CreationTimestamp)?.Metadata.CreationTimestamp ?? DateTime.MinValue))
      {
        entity.Status.LastVeleroBackupName = vb.Metadata.Name;
      }
    }
  }

  private async Task CreateMirrorBackupAsync(
    BackupSchedule schedule, VeleroBackup veleroBackup, string ns, CancellationToken ct)
  {
    var timestamp = (veleroBackup.Metadata.CreationTimestamp ?? DateTime.UtcNow).ToString("yyyyMMddHHmmss");
    var suffix = $"-{timestamp}";
    var prefix = $"{schedule.Spec.ClusterRef.Name}-{schedule.Metadata.Name}";
    var maxPrefix = 63 - suffix.Length;
    if (prefix.Length > maxPrefix) prefix = prefix[..maxPrefix];
    var name = (prefix + suffix).ToLowerInvariant();

    // Initial conditions based on current Velero phase.
    var veleroPhase = veleroBackup.Status?.Phase;
    var isSynchronizing = veleroPhase is VeleroBackup.Phases.New
      or VeleroBackup.Phases.InProgress
      or VeleroBackup.Phases.Queued
      or VeleroBackup.Phases.ReadyToStart;
    var isComplete = veleroPhase == VeleroBackup.Phases.Completed;

    var retentionPolicy = schedule.Spec.BackupTemplate?.Spec.RetentionPolicy ?? RetentionPolicy.Soft;
    var expiresAt = ComputeExpiresAt(schedule.Spec.Retain);

    var backup = new Backup
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [ScheduleLabel] = schedule.Metadata.Name,
        },
        OwnerReferences =
        [
          new V1OwnerReference
          {
            ApiVersion = schedule.ApiVersion,
            Kind = schedule.Kind,
            Name = schedule.Metadata.Name,
            Uid = schedule.Metadata.Uid,
            Controller = true,
            BlockOwnerDeletion = true,
          }
        ],
      },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = schedule.Spec.ClusterRef.Name },
        DestinationRef = new Backup.ResourceRef { Name = schedule.Spec.DestinationRef.Name },
        ScheduleRef = new Backup.ResourceRef { Name = schedule.Metadata.Name },
        ExpiresAt = expiresAt,
        RetentionPolicy = retentionPolicy,
      },
    };

    // Pre-populate status with veleroBackupName and initial condition.
    if (isSynchronizing)
    {
      backup.Status.Conditions =
      [
        new V1Condition
        {
          Type = Backup.ConditionType.Synchronizing,
          Status = "True",
          Reason = "VeleroBackupInProgress",
          Message = $"Velero Backup '{veleroBackup.Metadata.Name}' is in progress",
          LastTransitionTime = DateTime.UtcNow,
        }
      ];
    }
    else if (isComplete)
    {
      backup.Status.Conditions =
      [
        new V1Condition
        {
          Type = Backup.ConditionType.Complete,
          Status = "True",
          Reason = "VeleroBackupComplete",
          Message = $"Velero Backup '{veleroBackup.Metadata.Name}' completed",
          LastTransitionTime = DateTime.UtcNow,
        }
      ];
      backup.Status.CompletedAt = veleroBackup.Status?.CompletionTimestamp;
    }

    backup.Status.VeleroBackupName = veleroBackup.Metadata.Name;
    backup.Status.SnapshotId = veleroBackup.Metadata.Name;
    backup.Status.StartedAt = veleroBackup.Status?.StartTimestamp ?? veleroBackup.Metadata.CreationTimestamp;

    try
    {
      await client.CreateAsync(backup, ct);
      logger.LogInformation("Created mirror Backup {Namespace}/{Name} for Velero Backup {VeleroName}",
        ns, name, veleroBackup.Metadata.Name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      logger.LogDebug("Mirror Backup {Name} already exists", name);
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

    // Delete backups whose data is missing (DataVerified=False).
    foreach (var b in backups.Where(b => HasCondition(b, Backup.ConditionType.DataVerified, "False")))
    {
      await client.DeleteAsync(b, ct);
      logger.LogInformation("Deleted data-missing Backup {Namespace}/{Name}", ns, b.Metadata.Name);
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
        logger.LogWarning("Hard retention limit exceeded: force-deleting Active Backup {Name}", victim.Metadata.Name);
      else
        logger.LogInformation("Hard retention: deleted Expired Backup {Name}", victim.Metadata.Name);
      counted.Remove(victim);
    }
  }

  // ─── Propagate expirations to Velero ─────────────────────────────────────

  private async Task PropagateExpirationToVeleroAsync(
    BackupSchedule entity, string ns, CancellationToken ct)
  {
    var expiredBackups = await client.ListAsync<Backup>(
      ns,
      labelSelector: $"{ScheduleLabel}={entity.Metadata.Name}",
      cancellationToken: ct);

    foreach (var b in expiredBackups.Where(b =>
      HasCondition(b, Backup.ConditionType.Expired, "True") &&
      !string.IsNullOrEmpty(b.Status.VeleroBackupName)))
    {
      var dbrName = $"{b.Status.VeleroBackupName}-del";
      var request = VeleroDeleteBackupRequests.Create(
        dbrName,
        b.Status.VeleroBackupName!,
        new Dictionary<string, string>
        {
          ["surrealdb.io/schedule"] = entity.Metadata.Name,
        });

      try
      {
        await customObjects.CreateAsync(
          request,
          "velero.io", "v1", VeleroDeleteBackupRequests.Namespace, VeleroDeleteBackupRequests.Plural,
          cancellationToken: ct);
        logger.LogInformation("Created DeleteBackupRequest {Name} for expired Backup {BackupName}",
          dbrName, b.Metadata.Name);
      }
      catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
      {
        // Already exists — idempotent.
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Failed to create DeleteBackupRequest for {BackupName}", b.Metadata.Name);
      }
    }
  }

  // ─── Schedule status sync ─────────────────────────────────────────────────

  private async Task SyncScheduleStatusAsync(
    BackupSchedule entity, string veleroScheduleName, CancellationToken ct)
  {
    try
    {
      var raw = await customObjects.GetAsync(
        "velero.io", "v1", VeleroNamespace, "schedules", veleroScheduleName,
        cancellationToken: ct);
      var json = raw.ToString() ?? "{}";
      using var doc = JsonDocument.Parse(json);
      if (!doc.RootElement.TryGetProperty("status", out var statusEl)) return;

      if (statusEl.TryGetProperty("lastBackup", out var lb) && lb.ValueKind == JsonValueKind.String)
        entity.Status.LastBackupTime = lb.GetString();
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Velero Schedule {Name} not found during status sync", veleroScheduleName);
    }
  }

  private async Task CommitStatusAsync(BackupSchedule entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    var statusJson = JsonSerializer.Serialize(entity.Status, StatusJsonOptions);
    var patchJson = $"{{\"status\":{statusJson}}}";
    logger.LogInformation("CommitStatus BackupSchedule {Namespace}/{Name}: {Json}", ns, name, patchJson);
    try
    {
      await customObjects.PatchStatusAsync(
        new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
        "surrealdb.io", "v1alpha1", ns, "backupschedules", name,
        cancellationToken: ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex,
        "PatchStatus failed for BackupSchedule {Namespace}/{Name}; retrying with latest resource version",
        ns, name);
      var latest = await client.GetAsync<BackupSchedule>(name, ns, ct);
      if (latest == null)
        throw;
      latest.Status = entity.Status;
      await client.UpdateStatusAsync(latest, ct);
    }
  }

  // ─── Name helpers ─────────────────────────────────────────────────────────

  /// <summary>Returns the Velero Schedule name: "{sourceNs}-{scheduleName}-sch".</summary>
  private static string GetVeleroScheduleName(string sourceNs, string scheduleName) =>
    $"{sourceNs}-{scheduleName}-sch".ToLowerInvariant();

  // ─── GFS keep-set ─────────────────────────────────────────────────────────

  private static HashSet<string> ComputeKeepSet(
    IList<Backup> active, BackupSchedule.RetainSpec retain)
  {
    var sorted = active
      .OrderByDescending(b => b.Metadata.CreationTimestamp ?? DateTime.MinValue)
      .ToList();

    var keep = new HashSet<string>();
    var now = DateTime.UtcNow;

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

  private static void KeepBestPerWindow(
    List<Backup> sorted, HashSet<string> keep, int count,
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

  private static DateTime? ComputeExpiresAt(BackupSchedule.RetainSpec retain)
  {
    var now = DateTime.UtcNow;
    var candidates = new List<DateTime>();
    if (retain.Yearly.HasValue) candidates.Add(now.AddYears(retain.Yearly.Value));
    if (retain.Monthly.HasValue) candidates.Add(now.AddMonths(retain.Monthly.Value));
    if (retain.Weekly.HasValue) candidates.Add(now.AddDays(retain.Weekly.Value * 7));
    if (retain.Daily.HasValue) candidates.Add(now.AddDays(retain.Daily.Value));
    if (retain.Hourly.HasValue) candidates.Add(now.AddHours(retain.Hourly.Value));
    return candidates.Count > 0 ? candidates.Max() : null;
  }

  // ─── Condition helpers ────────────────────────────────────────────────────

  private static bool HasCondition(Backup entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(
    Backup entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status ? existing.LastTransitionTime : DateTime.UtcNow;
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = transitionTime,
    };
    if (idx >= 0) entity.Status.Conditions[idx] = condition;
    else entity.Status.Conditions.Add(condition);
  }

  private static void SetCondition(
    BackupSchedule entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status ? existing.LastTransitionTime : DateTime.UtcNow;
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = transitionTime,
    };
    if (idx >= 0) entity.Status.Conditions[idx] = condition;
    else entity.Status.Conditions.Add(condition);
  }
}
