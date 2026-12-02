namespace DataMigration.Domain.TimeSeries;

/// <summary>
/// Quality flag for a measured <see cref="TimeSeriesPoint"/>. Xellent gives only
/// <see cref="MachineApprovedReading"/> (its raw value is 0, so keep that number). The market
/// qualities below come from Settl; add new members when other source values surface.
/// </summary>
public enum QualityOfValue
{
    /// <summary>Maskinelt indlæst, godkendt — automated reading, approved (Xellent).</summary>
    MachineApprovedReading = 0,

    /// <summary>Measured by the grid company.</summary>
    Measured = 100,

    /// <summary>Estimated by the grid company.</summary>
    Estimated = 101,

    /// <summary>Calculated by the grid company.</summary>
    Calculated = 102,

    /// <summary>No value available for the interval.</summary>
    NotAvailable = 103,
}
