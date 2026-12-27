namespace NetworkOptimizer.Storage.Models;

/// <summary>When a config change happened, and the snapshots on each side of it.</summary>
public sealed record ConfigChangeTime(DateTime OccurredAt, int? SnapshotId, int? PreviousSnapshotId);
