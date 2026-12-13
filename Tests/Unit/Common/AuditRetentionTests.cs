using FluentAssertions;
using TruLoad.Backend.Common;
using TruLoad.Backend.Services.BackgroundJobs;
using Xunit;

namespace Truload.Backend.Tests.Unit.Common;

public class AuditRetentionTests
{
    [Fact]
    public void Organisation_value_wins_then_platform_then_default()
    {
        AuditRetention.Resolve("{\"audit_retention_days\":\"90\"}", "730").Should().Be(90);
        AuditRetention.Resolve(null, "730").Should().Be(730);
        AuditRetention.Resolve(null, null).Should().Be(AuditRetention.DefaultDays);
    }

    [Fact]
    public void Zero_keeps_forever_and_out_of_range_values_are_ignored()
    {
        AuditRetention.Resolve("{\"audit_retention_days\":\"0\"}", "365").Should().Be(0);
        AuditRetention.Resolve("{\"audit_retention_days\":\"5\"}", "400").Should().Be(400);
        AuditRetention.IsValid(29).Should().BeFalse();
        AuditRetention.IsValid(30).Should().BeTrue();
        AuditRetention.IsValid(3651).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    public void Csv_fields_are_quoted_only_when_needed(string? input, string expected) =>
        AuditLogRetentionJob.Csv(input).Should().Be(expected);
}
