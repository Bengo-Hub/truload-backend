namespace TruLoad.Backend.Models.System;

/// <summary>
/// One row every five minutes per database, written by <c>HeartbeatJob</c> after a database round
/// trip. Monthly availability is the share of five minute slots that have a row: a missing slot
/// means the API, its job runner or that database was down. It cannot see network faults in front
/// of the API, which an external monitor would.
/// </summary>
public class ServiceHeartbeat
{
    public long Id { get; set; }

    /// <summary>UTC start of the five minute slot this heartbeat covers.</summary>
    public DateTime SlotStart { get; set; }

    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Round trip of a trivial query, in milliseconds.</summary>
    public int DbLatencyMs { get; set; }

    /// <summary>Pod or machine name that wrote the row.</summary>
    public string Instance { get; set; } = string.Empty;
}
