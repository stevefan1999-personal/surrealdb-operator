using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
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

[EntityRbac(typeof(Restore), Verbs = RbacVerb.All)]
[EntityRbac(typeof(Backup), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(VeleroRestore), Verbs = RbacVerb.All)]
public class RestoreController(
  IKubernetesClient client,
  IKubernetesCustomObjects customObjects,
  ILogger<RestoreController> logger
) : IEntityController<Restore>
{
  private const string VeleroNamespace = "velero";

  private static readonly TimeSpan ShortRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan NormalRequeue = TimeSpan.FromMinutes(5);

  private static readonly JsonSerializerOptions StatusJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public async Task<ReconciliationResult<Restore>> ReconcileAsync(
    Restore entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";

    // Re-fetch conditions via raw API for accurate camelCase deserialization.
    entity.Status.Conditions = await FetchConditionsAsync(entity.Metadata.Name, ns, ct);

    var condSummary = entity.Status.Conditions == null
      ? "null"
      : string.Join(", ", entity.Status.Conditions.Select(c => $"{c.Type}={c.Status}"));
    logger.LogInformation("Reconciling Restore {Namespace}/{Name} conditions=[{Conditions}]",
      ns, entity.Metadata.Name, condSummary);

    // Terminal states.
    if (HasCondition(entity, Restore.ConditionType.Failed, "True"))
      return ReconciliationResult<Restore>.Success(entity, NormalRequeue);
    if (HasCondition(entity, Restore.ConditionType.Complete, "True"))
      return ReconciliationResult<Restore>.Success(entity, NormalRequeue);

    // Already in progress — poll Velero Restore status.
    if (HasCondition(entity, Restore.ConditionType.Restoring, "True") ||
        !string.IsNullOrEmpty(entity.Status.VeleroRestoreName))
      return await ReconcileInProgressAsync(entity, ns, ct);

    // Initial state — create the Velero Restore.
    return await ReconcileWaitingAsync(entity, ns, ct);
  }

  public Task<ReconciliationResult<Restore>> DeletedAsync(
    Restore entity, CancellationToken ct)
  {
    logger.LogInformation("Restore {Namespace}/{Name} deleted",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    return Task.FromResult(ReconciliationResult<Restore>.Success(entity));
  }

  // ─── Waiting ──────────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Restore>> ReconcileWaitingAsync(
    Restore entity, string ns, CancellationToken ct)
  {
    // Resolve the source Backup.
    var backup = await client.GetAsync<Backup>(entity.Spec.BackupRef.Name, ns, ct);
    if (backup == null)
      return await FailAsync(entity, $"Backup '{entity.Spec.BackupRef.Name}' not found", ct);

    if (string.IsNullOrEmpty(backup.Status.VeleroBackupName))
      return await FailAsync(entity, $"Backup '{entity.Spec.BackupRef.Name}' has no Velero Backup name recorded", ct);

    if (!HasCondition(backup, Backup.ConditionType.Complete, "True"))
      return await FailAsync(entity, $"Backup '{entity.Spec.BackupRef.Name}' is not yet Complete", ct);

    // Build the Velero Restore name.
    var veleroRestoreName = GetVeleroRestoreName(ns, entity.Metadata.Name);

    // Build namespace mapping.
    Dictionary<string, string>? nsMapping = entity.Spec.NamespaceMapping;
    if (nsMapping == null && entity.Spec.TargetClusterRef != null)
    {
      // If target cluster is specified and is in a different namespace, auto-map.
      var targetNs = entity.Spec.TargetClusterRef.Name; // same ns by convention unless mapping provided
      nsMapping = new Dictionary<string, string> { [ns] = ns };
    }

    await CreateVeleroRestoreAsync(entity, backup.Status.VeleroBackupName, veleroRestoreName, ns, nsMapping, ct);

    SetCondition(entity, Restore.ConditionType.Restoring, "True", "RestoreStarted", "Velero Restore is in progress");
    entity.Status.StartedAt ??= DateTime.UtcNow;
    entity.Status.VeleroRestoreName = veleroRestoreName;

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Restore>.Success(entity, ShortRequeue);
  }

  // ─── In-progress ──────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Restore>> ReconcileInProgressAsync(
    Restore entity, string ns, CancellationToken ct)
  {
    if (string.IsNullOrEmpty(entity.Status.VeleroRestoreName))
      return await ReconcileWaitingAsync(entity, ns, ct);

    var (phase, snapshot) = await GetVeleroRestorePhaseAsync(entity.Status.VeleroRestoreName, ct);

    if (phase == null)
    {
      logger.LogInformation("Restore {Namespace}/{Name}: Velero Restore not found; retrying", ns, entity.Metadata.Name);
      return ReconciliationResult<Restore>.Success(entity, ShortRequeue);
    }

    return phase switch
    {
      VeleroRestore.Phases.Completed => await CompleteRestoreAsync(entity, snapshot, ct),
      VeleroRestore.Phases.Failed
        or VeleroRestore.Phases.PartiallyFailed
        or VeleroRestore.Phases.FailedValidation => await FailAsync(entity,
          $"Velero Restore {phase}: {snapshot?.FailureReason ?? phase}", ct),
      _ => ReconciliationResult<Restore>.Success(entity, ShortRequeue),
    };
  }

  // ─── Completion ───────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Restore>> CompleteRestoreAsync(
    Restore entity, VeleroRestoreStatusSnapshot? snapshot, CancellationToken ct)
  {
    SetCondition(entity, Restore.ConditionType.Complete, "True", "RestoreComplete",
      "Restore completed successfully");
    SetCondition(entity, Restore.ConditionType.Restoring, "False", "RestoreComplete",
      "Restore completed successfully");
    entity.Status.CompletedAt ??= snapshot?.CompletionTimestamp ?? DateTime.UtcNow;
    entity.Status.Message = "Restore completed successfully";

    if (snapshot != null)
    {
      entity.Status.Warnings = snapshot.Warnings;
      entity.Status.Errors = snapshot.Errors;
    }

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Restore>.Success(entity, NormalRequeue);
  }

  // ─── Velero Restore creation ──────────────────────────────────────────────

  private async Task CreateVeleroRestoreAsync(
    Restore entity, string veleroBackupName, string veleroRestoreName,
    string sourceNs, Dictionary<string, string>? nsMapping, CancellationToken ct)
  {
    var nsMappingJson = nsMapping != null && nsMapping.Count > 0
      ? $",\"namespaceMapping\":{JsonSerializer.Serialize(nsMapping)}"
      : "";

    var restorePvs = (entity.Spec.RestorePVs ?? true) ? "true" : "false";

    var restoreJson = $$"""
      {
        "apiVersion": "velero.io/v1",
        "kind": "Restore",
        "metadata": {
          "name": "{{veleroRestoreName}}",
          "namespace": "{{VeleroNamespace}}",
          "labels": {
            "app.kubernetes.io/managed-by": "surrealdb-operator",
            "surrealdb.io/restore": "{{entity.Metadata.Name}}",
            "surrealdb.io/restore-namespace": "{{sourceNs}}"
          }
        },
        "spec": {
          "backupName": "{{veleroBackupName}}",
          "restorePVs": {{restorePvs}}{{nsMappingJson}}
        }
      }
      """;

    logger.LogInformation("Creating Velero Restore {Name} from Velero Backup {BackupName}",
      veleroRestoreName, veleroBackupName);
    try
    {
      await customObjects.CreateAsync(
        JsonSerializer.Deserialize<object>(restoreJson),
        "velero.io", "v1", VeleroNamespace, "restores",
        cancellationToken: ct);
      logger.LogInformation("Created Velero Restore {Name}", veleroRestoreName);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      logger.LogDebug("Velero Restore {Name} already exists", veleroRestoreName);
    }
  }

  private async Task<(string? Phase, VeleroRestoreStatusSnapshot? Snapshot)> GetVeleroRestorePhaseAsync(
    string veleroRestoreName, CancellationToken ct)
  {
    try
    {
      var raw = await customObjects.GetAsync(
        "velero.io", "v1", VeleroNamespace, "restores", veleroRestoreName,
        cancellationToken: ct);
      var json = raw.ToString() ?? "{}";
      using var doc = JsonDocument.Parse(json);
      if (!doc.RootElement.TryGetProperty("status", out var statusEl))
        return (null, null);

      var phase = statusEl.TryGetProperty("phase", out var phaseEl) && phaseEl.ValueKind != JsonValueKind.Null ? phaseEl.GetString() : null;
      var snapshot = new VeleroRestoreStatusSnapshot
      {
        Phase = phase,
        FailureReason = statusEl.TryGetProperty("failureReason", out var fr) && fr.ValueKind != JsonValueKind.Null ? fr.GetString() : null,
        Warnings = statusEl.TryGetProperty("warnings", out var w) && w.ValueKind != JsonValueKind.Null ? w.GetInt32() : null,
        Errors = statusEl.TryGetProperty("errors", out var e) && e.ValueKind != JsonValueKind.Null ? e.GetInt32() : null,
        CompletionTimestamp = statusEl.TryGetProperty("completionTimestamp", out var ts) && ts.ValueKind != JsonValueKind.Null ? ts.GetDateTime() : null,
      };
      return (phase, snapshot);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return (null, null);
    }
  }

  // ─── Name helpers ─────────────────────────────────────────────────────────

  /// <summary>Returns the Velero Restore name: "{sourceNs}-{restoreName}-rst".</summary>
  private static string GetVeleroRestoreName(string sourceNs, string restoreName) =>
    $"{sourceNs}-{restoreName}-rst".ToLowerInvariant();

  // ─── Status helpers ───────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Restore>> FailAsync(
    Restore entity, string message, CancellationToken ct)
  {
    logger.LogWarning("Restore {Namespace}/{Name} failed: {Message}",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name, message);
    SetCondition(entity, Restore.ConditionType.Failed, "True", "RestoreFailed", message);
    entity.Status.Message = message;
    entity.Status.CompletedAt ??= DateTime.UtcNow;
    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Restore>.Success(entity, NormalRequeue);
  }

  private async Task CommitStatusAsync(Restore entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    var statusJson = JsonSerializer.Serialize(entity.Status, StatusJsonOptions);
    var patchJson = $"{{\"status\":{statusJson}}}";
    logger.LogInformation("CommitStatus Restore {Namespace}/{Name}: {Json}", ns, name, patchJson);
    await customObjects.PatchStatusAsync(
      new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
      "surrealdb.io", "v1alpha1", ns, "restores", name,
      cancellationToken: ct);
  }

  private async Task<List<V1Condition>?> FetchConditionsAsync(
    string name, string ns, CancellationToken ct)
  {
    var raw = await customObjects.GetAsync(
      "surrealdb.io", "v1alpha1", ns, "restores", name,
      cancellationToken: ct);
    var json = raw.ToString() ?? "{}";
    using var doc = JsonDocument.Parse(json);
    if (!doc.RootElement.TryGetProperty("status", out var statusEl)) return null;
    if (!statusEl.TryGetProperty("conditions", out var condEl)) return null;
    if (condEl.ValueKind != JsonValueKind.Array) return null;
    return JsonSerializer.Deserialize<List<V1Condition>>(condEl.GetRawText(), StatusJsonOptions);
  }

  private static bool HasCondition(Restore entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static bool HasCondition(Backup entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(
    Restore entity, string type, string status, string reason, string message)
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
    if (idx >= 0)
      entity.Status.Conditions[idx] = condition;
    else
      entity.Status.Conditions.Add(condition);
  }

  // ─── Inner types ──────────────────────────────────────────────────────────

  private sealed class VeleroRestoreStatusSnapshot
  {
    public string? Phase { get; init; }
    public string? FailureReason { get; init; }
    public int? Warnings { get; init; }
    public int? Errors { get; init; }
    public DateTime? CompletionTimestamp { get; init; }
  }
}
