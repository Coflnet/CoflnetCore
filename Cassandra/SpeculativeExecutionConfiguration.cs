using System.Globalization;
using Cassandra;
using Microsoft.Extensions.Configuration;

namespace Coflnet.Cassandra;

/// <summary>
/// Opt-in speculative execution for a Cassandra session: a statement a replica has not answered
/// after <see cref="DelayMs"/> is also sent to the next host of the query plan, up to
/// <see cref="MaxExecutions"/> extra times.
/// </summary>
internal sealed record SpeculativeExecutionSettings(int DelayMs, int MaxExecutions)
{
    public ISpeculativeExecutionPolicy ToPolicy() => new ConstantSpeculativeExecutionPolicy(DelayMs, MaxExecutions);
}

/// <summary>
/// Reads the speculative execution settings of a Cassandra configuration section.
/// The driver only speculates on statements marked idempotent (<c>SetIdempotence(true)</c>);
/// the default idempotence stays false, so each service opts in per statement for safe reads.
/// </summary>
internal static class SpeculativeExecutionConfiguration
{
    public const string DelayKey = "SPECULATIVE_EXECUTION_DELAY_MS";
    public const string MaxKey = "SPECULATIVE_EXECUTION_MAX";
    public const int MinExecutions = 1;
    public const int MaxExecutions = 2;

    /// <summary>
    /// Returns the settings to apply, or null (driver default, no speculation) when
    /// <see cref="DelayKey"/> is unset or not positive.
    /// </summary>
    public static SpeculativeExecutionSettings? Read(IConfiguration section, string sectionName)
    {
        var delay = ParseOptionalInt(section, sectionName, DelayKey);
        if (delay is null or <= 0)
            return null;
        var max = ParseOptionalInt(section, sectionName, MaxKey) ?? MinExecutions;
        return new SpeculativeExecutionSettings(delay.Value, Math.Clamp(max, MinExecutions, MaxExecutions));
    }

    private static int? ParseOptionalInt(IConfiguration section, string sectionName, string key)
    {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        throw new InvalidOperationException($"{sectionName}:{key} must be a whole number, got '{value}'.");
    }
}
