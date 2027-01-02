using System.ComponentModel.DataAnnotations;

namespace NetworkOptimizer.Storage.Models;

/// <summary>
/// One attempt to connect to a guest Wi-Fi network, successful or not. Kept here because the console drops them after
/// about two days.
/// </summary>
public class GuestWifiConnection
{
    [Key]
    public int Id { get; set; }

    /// <summary>The console's own event ID, which keeps an event read twice from being stored twice.</summary>
    [Required]
    [MaxLength(64)]
    public string EventId { get; set; } = "";

    /// <summary>When it happened, UTC.</summary>
    public DateTime At { get; set; }

    [Required]
    [MaxLength(20)]
    public string ClientMac { get; set; } = "";

    [MaxLength(128)]
    public string? ClientName { get; set; }

    [MaxLength(45)]
    public string? ClientIp { get; set; }

    [Required]
    [MaxLength(64)]
    public string WlanId { get; set; } = "";

    [MaxLength(20)]
    public string? ApMac { get; set; }

    [MaxLength(128)]
    public string? ApName { get; set; }

    /// <summary>The console's status: SUCCESS, or what failed.</summary>
    [Required]
    [MaxLength(48)]
    public string Status { get; set; } = "";

    public bool Success { get; set; }

    /// <summary>The security it used, as the Guests table names it. Null when nothing said which.</summary>
    [MaxLength(32)]
    public string? Security { get; set; }
}

/// <summary>One landing page sign-in, updated while its access lasts.</summary>
public class GuestWifiSignIn
{
    [Key]
    public int Id { get; set; }

    /// <summary>The console's ID for the sign-in.</summary>
    [Required]
    [MaxLength(64)]
    public string SignInId { get; set; } = "";

    [Required]
    [MaxLength(20)]
    public string ClientMac { get; set; } = "";

    [MaxLength(128)]
    public string? ClientName { get; set; }

    /// <summary>The guest network it was on. Null when nothing said which: the console records none.</summary>
    [MaxLength(64)]
    public string? WlanId { get; set; }

    [MaxLength(20)]
    public string? ApMac { get; set; }

    /// <summary>When the guest signed in, UTC.</summary>
    public DateTime StartedAt { get; set; }

    /// <summary>When the access ends or ended, UTC. Null when the console gave no end.</summary>
    public DateTime? EndsAt { get; set; }

    public long Bytes { get; set; }

    /// <summary>The console had seen this device sign in before.</summary>
    public bool IsReturning { get; set; }

    /// <summary>The security it used, as the Guests table names it. Null when nothing said which.</summary>
    [MaxLength(32)]
    public string? Security { get; set; }
}
