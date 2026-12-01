using System.ComponentModel.DataAnnotations;

namespace NetworkOptimizer.Storage.Models;

/// <summary>
/// A building containing one or more floor plans for RF coverage mapping.
/// </summary>
public class Building
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = "";

    /// <summary>Center latitude for initial map positioning</summary>
    public double CenterLatitude { get; set; }

    /// <summary>Center longitude for initial map positioning</summary>
    public double CenterLongitude { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The roof's shape on the 3D map: gable, lean-to, or flat; null = Auto (lean-to against another building).</summary>
    [MaxLength(20)]
    public string? RoofShape { get; set; }

    /// <summary>The roof's covering on the 3D map: shingles or glass; null = Auto (glass when every wall is glass).</summary>
    [MaxLength(20)]
    public string? RoofCovering { get; set; }

    /// <summary>Gutters and downspouts on the 3D map: on or off; null = Auto (on a residential exterior's roof).</summary>
    [MaxLength(10)]
    public string? Gutters { get; set; }

    /// <summary>Meters above the site datum (negative below it): floor 1 sits this high on the 3D map and in the heatmap; null = 0.</summary>
    public double? ElevationM { get; set; }

    public List<FloorPlan> Floors { get; set; } = new();
}
