using Cassandra;
using Coflnet.Cassandra;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace Coflnet.Core.Tests;

public class SpeculativeExecutionConfigurationTests
{
    private const string Section = "CASSANDRA";

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    [TestCase("0")]
    [TestCase("-5")]
    public void OffWhenDelayUnsetOrNotPositive(string? delay)
    {
        var settings = Read(delay, "2");

        Assert.That(settings, Is.Null);
    }

    [Test]
    public void OnWithDelayAndDefaultMax()
    {
        var settings = Read("80", null);

        Assert.That(settings, Is.EqualTo(new SpeculativeExecutionSettings(80, 1)));
    }

    [TestCase("0", 1)]
    [TestCase("-3", 1)]
    [TestCase("1", 1)]
    [TestCase("2", 2)]
    [TestCase("10", 2)]
    public void MaxIsClamped(string max, int expected)
    {
        var settings = Read("50", max);

        Assert.That(settings!.MaxExecutions, Is.EqualTo(expected));
    }

    [TestCase("abc", null)]
    [TestCase("1.5", null)]
    [TestCase("50ms", null)]
    [TestCase("50", "two")]
    public void InvalidValueThrows(string delay, string? max)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(delay, max));

        Assert.That(error!.Message, Does.StartWith($"{Section}:SPECULATIVE_EXECUTION_"));
    }

    [Test]
    public void ReadsTheNamedSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OLD_CASSANDRA:SPECULATIVE_EXECUTION_DELAY_MS"] = "30" })
            .Build();

        Assert.That(SpeculativeExecutionConfiguration.Read(configuration.GetSection("CASSANDRA"), "CASSANDRA"), Is.Null);
        Assert.That(SpeculativeExecutionConfiguration.Read(configuration.GetSection("OLD_CASSANDRA"), "OLD_CASSANDRA"),
            Is.EqualTo(new SpeculativeExecutionSettings(30, 1)));
    }

    [Test]
    public void PolicySchedulesMaxExecutionsAfterTheDelay()
    {
        var plan = new SpeculativeExecutionSettings(40, 2).ToPolicy()
            .NewPlan(null, new SimpleStatement("SELECT 1"));

        Assert.That(plan.NextExecution(null), Is.EqualTo(40));
        Assert.That(plan.NextExecution(null), Is.EqualTo(40));
        Assert.That(plan.NextExecution(null), Is.LessThanOrEqualTo(0));
    }

    private static SpeculativeExecutionSettings? Read(string? delay, string? max)
    {
        var values = new Dictionary<string, string?>
        {
            [$"{Section}:SPECULATIVE_EXECUTION_DELAY_MS"] = delay,
            [$"{Section}:SPECULATIVE_EXECUTION_MAX"] = max,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return SpeculativeExecutionConfiguration.Read(configuration.GetSection(Section), Section);
    }
}
